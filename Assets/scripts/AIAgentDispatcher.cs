using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using LLMUnity;

namespace GameAI.Core
{
    public enum NPCState
    {
        Sober,
        Drunk,
        Sleeping
    }

    public class AIAgentDispatcher : MonoBehaviour
    {
        public static AIAgentDispatcher Instance { get; private set; }

        [Header("LLMUnity References")]
        [SerializeField] private LLMAgent llmAgent;

        [Header("Context & Story Modules")]
        [SerializeField] private SystemContextSensor systemContextSensor;
        [SerializeField] private StoryPresetManager storyPresetManager;

        [Header("Debug")]
        [SerializeField] private bool logRawResponses = false;
        [SerializeField] private bool logConstructedPrompts = false;

        [Header("Anti-Loop Sampling Settings")]
        [SerializeField] private bool overrideRepeatPenalty = true;
        [SerializeField, Range(1.0f, 2.0f)] private float repeatPenalty = 1.2f;
        [SerializeField, Range(16, 512)] private int repeatLastN = 128;

        // События-хуки для ИИ №3 (Художник): блокируют текстовую очередь на время генерации картинок
        public event Action<string[]> OnBeforeImageGeneration;
        public event Action OnAfterImageGeneration;

        private readonly SemaphoreSlim _executionLock = new SemaphoreSlim(1, 1);
        private TaskCompletionSource<bool> _imageGenPauseTcs;
        private bool _isGeneratingImages;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            ApplySamplingOverrides();
        }

        private void OnDestroy()
        {
            _executionLock?.Dispose();
        }

        private void ApplySamplingOverrides(float? customRepeatPenalty = null)
        {
            if (llmAgent == null || !overrideRepeatPenalty) return;

            llmAgent.repeatPenalty = customRepeatPenalty ?? repeatPenalty;
            llmAgent.repeatLastN = repeatLastN;
        }

        #region Public API: 4 Текстовые Роли

        /// <summary>
        /// Роли ИИ №1 (Сценарист) + ИИ №5 (Постановщик).
        /// Автоматически подмешивает системный контекст и сеттинг истории.
        /// Не накапливает историю сырых JSON-ответов в LLMAgent: использует внешнее скользящее окно.
        /// </summary>
        public async Task<SceneDirectorResponse> RequestNarrativeAndScene(string sceneContext, string playerLastAction)
        {
            StringBuilder promptBuilder = new StringBuilder();

            promptBuilder.AppendLine(
                "Ты — Сценарист и Режиссёр-постановщик интерактивной игры от первого лица. " +
                "Продвинь сюжет вперёд на один шаг и верни ТОЛЬКО валидный JSON строго со следующими полями:\n" +
                "- dialogueText (1–3 предложения): РАЗДЕЛЕНИЕ РОЛЕЙ — основной текст сцены (dialogueText / beats) описывает исключительно обстановку, окружение и действия или слова других персонажей со стороны (что произошло, изменилось или что сделал/ответил NPC ПОСЛЕ выбора игрока). Не описывай здесь будущие действия игрока. " +
                "СТРОГИЙ ЗАПРЕТ НА КОПИПАСТ: категорически запрещено дословно повторять или перефразировать текст выбора игрока внутри dialogueText!\n" +
                "- speakerName: имя говорящего персонажа или \"Рассказчик\".\n" +
                "- emotion: neutral, angry, sad, scared или happy.\n" +
                "- durationTicks: целое число от 30 до 70 (10 тиков = 1 сек).\n" +
                "- headTilt: число от -30 до 30.\n" +
                "- isShaking, showMuteSign, zoomDialogue, cameraShake, worldShiftApocalypse, glitchBreak: true или false.\n" +
                "- artTags: массив ровно из 3 коротких тегов на английском для кадра.\n" +
                "- choiceLeft и choiceRight: каждый — объект {\"text\": \"короткое действие или реплика Главного Героя\", \"tone\": \"aggressive\" | \"kind\" | \"neutral\"}.\n" +
                "ЖЁСТКИЕ ПРАВИЛА ДЛЯ КНОПОК ВЫБОРА (choiceLeft и choiceRight):\n" +
                "1) ЗАКРЕПЛЕНИЕ РОЛИ ИГРОКА (1-Е ЛИЦО): оба варианта выбора (choiceLeft и choiceRight) — это ИСКЛЮЧИТЕЛЬНО действия или реплики самого Главного Героя (игрока) от первого лица как реакция на сцену (например: \"Сказать ей...\", \"Подойти к окну\", \"Налить себе чай\", \"Осмотреть внедорожник через бинокль\").\n" +
                "2) КАТЕГОРИЧЕСКИЙ ЗАПРЕТ: категорически запрещено генерировать в choiceLeft и choiceRight действия, мысли или решения от лица других персонажей (например, Ани или любых NPC). Кнопки выбора передают только реакцию игрока на обстановку и действия/слова других персонажей.\n" +
                "3) Это два НОВЫХ, разных и контрастных варианта реакции игрока (не длиннее 7–9 слов каждый).\n" +
                "4) СТРОГИЙ ЗАПРЕТ: текст choiceLeft.text и choiceRight.text не должен совпадать с dialogueText, повторять прошлый выбор игрока или дублировать друг друга."
            );

            if (storyPresetManager != null && !string.IsNullOrWhiteSpace(storyPresetManager.customSettingPrompt))
            {
                promptBuilder.AppendLine($"\n[СЕТТИНГ И ЖАНР МИРА]:\n{storyPresetManager.customSettingPrompt.Trim()}");
            }

            if (systemContextSensor != null)
            {
                string sensorData = systemContextSensor.GetContextForSceneDirector();
                if (!string.IsNullOrWhiteSpace(sensorData))
                {
                    promptBuilder.AppendLine($"\n[ТЕКУЩИЕ УСЛОВИЯ И СЕНСОРЫ]:\n{sensorData.Trim()}");
                }
            }

            string systemPrompt = promptBuilder.ToString();
            string cleanContext = string.IsNullOrWhiteSpace(sceneContext) ? "Начало истории." : sceneContext.Trim();
            string cleanAction = string.IsNullOrWhiteSpace(playerLastAction) ? "Осмотреться вокруг." : playerLastAction.Trim();

            string userPrompt =
                $"[КОНТЕКСТ И ИСТОРИЯ]:\n{cleanContext}\n\n" +
                $"[ТЕКУЩИЙ ВЫБОР ИГРОКА — ОПИШИ РЕАКЦИЮ МИРА НА НЕГО, НЕ КОПИРУЙ ЕГО В ОТВЕТ]:\n{cleanAction}";

            if (logConstructedPrompts)
            {
                Debug.Log($"[AIAgentDispatcher] SceneDirector SystemPrompt:\n{systemPrompt}\n\nUserPrompt:\n{userPrompt}");
            }

            string rawJson = await EnqueueLLMRequestAsync(systemPrompt, userPrompt, AIGrammars.SceneDirectorGbnf);
            SceneDirectorResponse response = ParseJsonSafe<SceneDirectorResponse>(rawJson);

            // Страховка для малых моделей (Qwen 2.5 3B): если модель всё же скопировала выбор в dialogueText или кнопки — 1 повторная генерация с усиленным штрафом
            if (IsTextLooping(response, cleanAction))
            {
                Debug.LogWarning("[AIAgentDispatcher] Обнаружен копипаст/зацикливание текста у LLM. Перегенерирую ответ с усиленным repeatPenalty...");
                string retryPrompt =
                    $"{userPrompt}\n\n" +
                    "[КРИТИЧЕСКАЯ ОШИБКА ПРЕДЫДУЩЕЙ ПОПЫТКИ]: Ты дословно скопировал текст выбора игрока или текст сцены в кнопки. " +
                    "Напиши СОВЕРШЕННО НОВУЮ реакцию мира/других персонажей в dialogueText и два НОВЫХ коротких действия или реплики самого Главного Героя от 1-го лица (до 7 слов, без действий других персонажей) в choiceLeft и choiceRight!";

                float boostedPenalty = Mathf.Clamp(repeatPenalty + 0.12f, 1.2f, 1.45f);
                string retryJson = await EnqueueLLMRequestAsync(systemPrompt, retryPrompt, AIGrammars.SceneDirectorGbnf, boostedPenalty);
                SceneDirectorResponse retryResponse = ParseJsonSafe<SceneDirectorResponse>(retryJson);

                if (retryResponse != null && !string.IsNullOrWhiteSpace(retryResponse.dialogueText))
                {
                    response = retryResponse;
                }
            }

            if (response != null && response.artTags != null && response.artTags.Length > 0)
            {
                TriggerImageGenerationHook(response.artTags);
            }

            return response;
        }

        public async Task<SceneDirectorResponse> RequestNPCDialogue(
            string npcName,
            string narrowKnowledgeContext,
            NPCState state,
            int familiarityScore,
            string playerInput)
        {
            string stateInstruction = state switch
            {
                NPCState.Sober => "Ты абсолютно трезв и рассудителен.",
                NPCState.Drunk => "Ты сильно пьян: путаешь слова, говоришь сбивчиво, можешь сболтнуть лишнее.",
                NPCState.Sleeping => "Ты спишь: бормочешь сквозь сон обрывки фраз, ставь showMuteSign = true.",
                _ => ""
            };

            string systemPrompt =
                $"Ты — персонаж {npcName}. Твои знания строго ограничены этим контекстом: [{narrowKnowledgeContext}]. " +
                $"Не выдумывай факты вне контекста. Текущее состояние: {stateInstruction} " +
                $"Уровень доверия к игроку: {familiarityScore} из 100. " +
                "Сформируй ответ, мимику и 2 варианта реакции Главного Героя (игрока) в JSON. " +
                "РАЗДЕЛЕНИЕ РОЛЕЙ И 1-Е ЛИЦО: dialogueText — это твоя реакция и слова/действия персонажа со стороны (не повторяй реплику игрока дословно). " +
                "choiceLeft и choiceRight — это ИСКЛЮЧИТЕЛЬНО действия или реплики самого Главного Героя от первого лица в ответ на сцену (например: \"Сказать ей...\", \"Подойти к окну\", \"Налить себе чай\"); категорически запрещено генерировать в них действия от лица других персонажей (например, Ани). " +
                "Оба варианта должны быть короткими (до 7–9 слов) и не совпадать с dialogueText.";

            string userPrompt = $"Игрок говорит тебе: \"{playerInput}\"";

            string rawJson = await EnqueueLLMRequestAsync(systemPrompt, userPrompt, AIGrammars.SceneDirectorGbnf);
            return ParseJsonSafe<SceneDirectorResponse>(rawJson);
        }

        public async Task<RealityCheckResponse> EvaluateCustomPlan(
            string worldSituation,
            List<string> playerInventory,
            string customStepByStepPlan)
        {
            string inventoryList = playerInventory != null && playerInventory.Count > 0
                ? string.Join(", ", playerInventory)
                : "Пусто";

            string systemPrompt =
                "Ты — беспристрастный Судья игровой реальности и физики. " +
                "Проверь пошаговый план игрока на выполнимость. Игрок может использовать ТОЛЬКО предметы из своего инвентаря и окружения. " +
                "Записывай успешные шаги в completedSteps по порядку. Как только встретишь невозможный шаг (нет предмета, нарушение физики), " +
                "остановись, укажи причину в failReason и поставь isSuccess = false. Если все шаги реальны — failReason оставь пустым и ставь isSuccess = true.";

            string userPrompt =
                $"Ситуация: {worldSituation}\n" +
                $"Инвентарь игрока: [{inventoryList}]\n" +
                $"План игрока: {customStepByStepPlan}";

            string rawJson = await EnqueueLLMRequestAsync(systemPrompt, userPrompt, AIGrammars.RealityCheckGbnf);
            return ParseJsonSafe<RealityCheckResponse>(rawJson);
        }

        #endregion

        #region Очередь и управление паузой для ИИ №3 (Художник)

        public void NotifyImageGenerationStarted()
        {
            if (_isGeneratingImages) return;
            _isGeneratingImages = true;
            _imageGenPauseTcs = new TaskCompletionSource<bool>();
        }

        public void NotifyImageGenerationFinished()
        {
            if (!_isGeneratingImages) return;
            _isGeneratingImages = false;
            _imageGenPauseTcs?.TrySetResult(true);
            OnAfterImageGeneration?.Invoke();
        }

        private void TriggerImageGenerationHook(string[] tags)
        {
            NotifyImageGenerationStarted();
            OnBeforeImageGeneration?.Invoke(tags);
            if (OnBeforeImageGeneration == null)
            {
                NotifyImageGenerationFinished();
            }
        }

        private async Task<string> EnqueueLLMRequestAsync(
            string systemPrompt,
            string userMessage,
            string gbnfGrammar,
            float? customRepeatPenalty = null)
        {
            if (llmAgent == null)
            {
                Debug.LogError("[AIAgentDispatcher] Не назначен компонент LLMAgent!");
                return string.Empty;
            }

            await _executionLock.WaitAsync();
            try
            {
                if (_isGeneratingImages && _imageGenPauseTcs != null)
                {
                    await _imageGenPauseTcs.Task;
                }

                // Не накапливаем сырые JSON-ответы в истории LLMAgent — используем только внешнее сжатое окно
                llmAgent.chat.Clear();
                llmAgent.systemPrompt = systemPrompt;
                llmAgent.grammar = gbnfGrammar;
                ApplySamplingOverrides(customRepeatPenalty);

                string result = await llmAgent.Chat(userMessage, null, null, false);

                if (logRawResponses)
                {
                    Debug.Log($"[AIAgentDispatcher] Raw Output:\n{result}");
                }

                return result;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[AIAgentDispatcher] Ошибка инференса LLM: {ex.Message}");
                return string.Empty;
            }
            finally
            {
                ApplySamplingOverrides();
                _executionLock.Release();
            }
        }

        #endregion

        #region Проверка на зацикливание текста

        private static bool IsTextLooping(SceneDirectorResponse response, string playerAction)
        {
            if (response == null || string.IsNullOrWhiteSpace(response.dialogueText))
            {
                return false;
            }

            string dialogueNorm = NormalizeForComparison(response.dialogueText);
            string actionNorm = NormalizeForComparison(playerAction);
            string leftNorm = NormalizeForComparison(response.choiceLeft?.text);
            string rightNorm = NormalizeForComparison(response.choiceRight?.text);

            if (IsNearDuplicate(dialogueNorm, actionNorm))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(leftNorm) &&
                (IsNearDuplicate(leftNorm, dialogueNorm) || IsNearDuplicate(leftNorm, actionNorm)))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(rightNorm) &&
                (IsNearDuplicate(rightNorm, dialogueNorm) || IsNearDuplicate(rightNorm, actionNorm)))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(leftNorm) && !string.IsNullOrEmpty(rightNorm) &&
                IsNearDuplicate(leftNorm, rightNorm))
            {
                return true;
            }

            return false;
        }

        private static string NormalizeForComparison(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            string cleaned = Regex.Replace(text.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}\s]+", " ");
            return Regex.Replace(cleaned, @"\s+", " ").Trim();
        }

        private static bool IsNearDuplicate(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (a == b) return true;

            int minLen = Mathf.Min(a.Length, b.Length);
            int maxLen = Mathf.Max(a.Length, b.Length);
            if (minLen >= 12 && (a.Contains(b) || b.Contains(a)) && (float)minLen / maxLen >= 0.75f)
            {
                return true;
            }

            return false;
        }

        #endregion

        #region Надежный парсер JSON

        private T ParseJsonSafe<T>(string rawOutput) where T : new()
        {
            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                return new T();
            }

            string cleanedJson = CleanMarkdownJson(rawOutput);

            try
            {
                return JsonUtility.FromJson<T>(cleanedJson);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AIAgentDispatcher] Ошибка парсинга JSON: {ex.Message}\nОчищенный текст: {cleanedJson}");
                return new T();
            }
        }

        private string CleanMarkdownJson(string text)
        {
            string trimmed = text.Trim();

            trimmed = Regex.Replace(trimmed, @"^```(?:json)?\s*", "", RegexOptions.IgnoreCase);
            trimmed = Regex.Replace(trimmed, @"\s*```$", "");

            int startIndex = trimmed.IndexOf('{');
            int endIndex = trimmed.LastIndexOf('}');

            if (startIndex >= 0 && endIndex > startIndex)
            {
                trimmed = trimmed.Substring(startIndex, endIndex - startIndex + 1);
            }

            return trimmed.Trim();
        }

        #endregion
    }
}
