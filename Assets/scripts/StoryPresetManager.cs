using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

public class StoryPresetManager : MonoBehaviour
{
    [Header("Настройки новой игры")]
    [TextArea(3, 6)]
    [Tooltip("Стартовый сеттинг/завязка перед началом игры")]
    public string customSettingPrompt = "20-летний Фриск и Санс в современном городе";

    [Tooltip("Сид мира (если пусто — сгенерируется автоматически)")]
    public string worldSeed = "";

    [Header("Файл реплея")]
    [SerializeField] private string replayFileName = "story_replay.txt";

    // Список ключевых выборов за текущую сессию
    private readonly List<string> _keyChoices = new List<string>();

    // Режим «Эхо автора» (активируется при загрузке реплея)
    public bool IsAuthorEchoMode { get; private set; } = false;
    private int _echoStepIndex = 0;

    public string ReplayFilePath => Path.Combine(Application.persistentDataPath, replayFileName);

    /// <summary>
    /// Инициализирует новую игровую сессию с заданным сеттингом и сидом.
    /// </summary>
    public void StartNewStory(string userPrompt, string seedInput = "")
    {
        if (!string.IsNullOrWhiteSpace(userPrompt))
        {
            customSettingPrompt = userPrompt.Trim();
        }

        worldSeed = string.IsNullOrWhiteSpace(seedInput)
            ? UnityEngine.Random.Range(100000, 999999).ToString()
            : seedInput.Trim();

        _keyChoices.Clear();
        IsAuthorEchoMode = false;
        _echoStepIndex = 0;

        // Синхронизируем генератор случайных чисел Unity с сидом
        UnityEngine.Random.InitState(worldSeed.GetHashCode());
    }

    /// <summary>
    /// Записывает очередной выбор игрока в историю сессии.
    /// </summary>
    public void RecordChoice(string choiceText)
    {
        if (!string.IsNullOrWhiteSpace(choiceText))
        {
            _keyChoices.Add(choiceText.Trim());
        }
    }

    /// <summary>
    /// Возвращает следующий записанный выбор для режима «Эхо автора» (верхняя кнопка крестовины).
    /// </summary>
    public string GetNextAuthorEchoChoice()
    {
        if (!IsAuthorEchoMode || _echoStepIndex >= _keyChoices.Count)
            return null;

        string choice = _keyChoices[_echoStepIndex];
        _echoStepIndex++;
        return choice;
    }

    /// <summary>
    /// Экспортирует сеттинг, Seed и все выборы в компактный story_replay.txt.
    /// </summary>
    public bool ExportReplayToFile()
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== STORY REPLAY ===");
            sb.AppendLine($"SEED: {worldSeed}");
            sb.AppendLine("PROMPT:");
            sb.AppendLine(customSettingPrompt.Replace("\r", "").Replace("\n", " "));
            sb.AppendLine("CHOICES:");

            for (int i = 0; i < _keyChoices.Count; i++)
            {
                sb.AppendLine($"{i + 1}. {_keyChoices[i]}");
            }

            File.WriteAllText(ReplayFilePath, sb.ToString(), Encoding.UTF8);
            Debug.Log($"[StoryPresetManager] Реплей сохранён: {ReplayFilePath}");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError($"[StoryPresetManager] Ошибка сохранения реплея: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Загружает story_replay.txt и активирует режим «Эхо автора».
    /// </summary>
    public bool LoadReplayForAuthorEcho()
    {
        if (!File.Exists(ReplayFilePath))
        {
            Debug.LogWarning($"[StoryPresetManager] Файл реплея не найден: {ReplayFilePath}");
            return false;
        }

        try
        {
            string[] lines = File.ReadAllLines(ReplayFilePath, Encoding.UTF8);
            _keyChoices.Clear();
            bool readingPrompt = false;
            bool readingChoices = false;

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("===")) continue;

                if (line.StartsWith("SEED:"))
                {
                    worldSeed = line.Substring("SEED:".Length).Trim();
                    readingPrompt = false;
                    readingChoices = false;
                }
                else if (line == "PROMPT:")
                {
                    readingPrompt = true;
                    readingChoices = false;
                }
                else if (line == "CHOICES:")
                {
                    readingPrompt = false;
                    readingChoices = true;
                }
                else if (readingPrompt)
                {
                    customSettingPrompt = line;
                }
                else if (readingChoices)
                {
                    // Убираем префикс нумерации "1. "
                    int dotIndex = line.IndexOf('.');
                    string cleanChoice = (dotIndex > 0 && dotIndex + 1 < line.Length)
                        ? line.Substring(dotIndex + 1).Trim()
                        : line;
                    _keyChoices.Add(cleanChoice);
                }
            }

            UnityEngine.Random.InitState(worldSeed.GetHashCode());
            IsAuthorEchoMode = true;
            _echoStepIndex = 0;

            Debug.Log($"[StoryPresetManager] Режим «Эхо автора» загружен. Сид: {worldSeed}, шагов: {_keyChoices.Count}");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError($"[StoryPresetManager] Ошибка чтения реплея: {e.Message}");
            return false;
        }
    }
}
