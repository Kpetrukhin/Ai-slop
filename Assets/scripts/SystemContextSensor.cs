using System;
using System.Text;
using UnityEngine;

public class SystemContextSensor : MonoBehaviour
{
    [Header("Настройки защиты от спама")]
    [Tooltip("Минимальное количество сцен между разрешёнными сломами 4-й стены")]
    [SerializeField] private int minScenesBetweenBreaks = 15;

    private int _altTabCount = 0;
    private int _scenesSinceLastBreak = 15; // На старте разрешаем при подходящем моменте
    private readonly StringBuilder _sb = new StringBuilder(256);

    // Событие Unity: срабатывает при сворачивании игры на ПК или уходе в фон на Android
    private void OnApplicationFocus(bool hasFocus)
    {
        if (!hasFocus)
        {
            _altTabCount++;
        }
    }

    /// <summary>
    /// Вызывай этот метод при каждой генерации новой сцены.
    /// Возвращает компактный блок контекста для системного промпта ИИ-Сценариста.
    /// </summary>
    public string GetContextForSceneDirector()
    {
        _scenesSinceLastBreak++;
        _sb.Clear();

        // 1. Системное время и время суток
        DateTime now = DateTime.Now;
        string timeOfDay = now.Hour switch
        {
            >= 0 and < 5 => "ночи",
            >= 5 and < 12 => "утра",
            >= 12 and < 18 => "дня",
            _ => "вечера"
        };
        string timeStr = $"{now:HH:mm} {timeOfDay}";

        // 2. Заряд батареи (на ПК без АКБ возвращает -1)
        float battery = SystemInfo.batteryLevel;
        string batteryStr = battery < 0f
            ? "стационарное питание (ПК)"
            : $"{Mathf.RoundToInt(battery * 100f)}%" +
              (SystemInfo.batteryStatus == BatteryStatus.Charging ? " (заряжается)" : "");

        // 3. Статус сети
        string netStr = Application.internetReachability switch
        {
            NetworkReachability.NotReachable => "офлайн",
            NetworkReachability.ReachableViaCarrierDataNetwork => "мобильная сеть",
            NetworkReachability.ReachableViaLocalAreaNetwork => "Wi-Fi / кабель",
            _ => "неизвестно"
        };

        // 4. Состояние звука в игре
        bool isMuted = AudioListener.pause || AudioListener.volume <= 0.01f;
        string audioStr = isMuted ? "звук выключен" : "звук включён";

        // Формируем компактную сводку (минимум токенов для Qwen 3B)
        _sb.AppendLine($"[СИСТЕМНЫЙ КОНТЕКСТ ИГРОКА: время {timeStr}; батарея: {batteryStr}; сеть: {netStr}; {audioStr}; сворачиваний окна: {_altTabCount}.]");

        // Жёсткая инструкция с учётом кулдауна сцен
        if (_scenesSinceLastBreak >= minScenesBetweenBreaks)
        {
            _sb.Append("ИНСТРУКЦИЯ: Используй эти данные для слома 4-й стены ТОЛЬКО в редкие, драматически подходящие моменты (не чаще 1 раза за 15–20 сцен), когда это реально усилит погружение. В остальное время игнорируй их.");
        }
        else
        {
            _sb.Append("ИНСТРУКЦИЯ: Игнорируй системный контекст игрока в этой сцене. Не ломай 4-ю стену.");
        }

        return _sb.ToString();
    }

    /// <summary>
    /// Вызови этот метод, если ИИ-Сценарист всё же использовал слом 4-й стены,
    /// чтобы сбросить таймер на следующие 15-20 сцен.
    /// </summary>
    public void RegisterFourthWallBreak()
    {
        _scenesSinceLastBreak = 0;
    }

    public void ResetSessionStats()
    {
        _altTabCount = 0;
        _scenesSinceLastBreak = minScenesBetweenBreaks;
    }
}
