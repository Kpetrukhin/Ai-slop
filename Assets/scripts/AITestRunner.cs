using System.Collections.Generic;
using UnityEngine;
using GameAI.Core;
using GameAI.UI;

public class AITestRunner : MonoBehaviour
{
    [Header("Links")]
    [SerializeField] private ChoiceCrosshairUI crosshairUI;

    [Header("Test State")]
    [SerializeField] private List<string> testInventory = new List<string> { "Ржавый ключ", "Фонарик" };
    private string _currentSituation = "Ты стоишь перед запертой железной дверью в тёмном коридоре. Рядом дремлет охранник.";

    private void Start()
    {
        if (crosshairUI != null)
        {
            crosshairUI.OnLeftChoiceSelected += choice => HandleChoice(choice?.text);
            crosshairUI.OnRightChoiceSelected += choice => HandleChoice(choice?.text);
            crosshairUI.OnCustomPlanSubmitted += HandleCustomPlan;
            crosshairUI.OnAuthorEchoTriggered += () => Debug.Log("<color=yellow>[Эхо автора]: Нажата верхняя кнопка!</color>");
        }

        // Небольшая задержка 1 сек, чтобы LLMUnity успел инициализировать модель при старте
        Invoke(nameof(StartFirstScene), 1.0f);
    }

    private async void StartFirstScene()
    {
        Debug.Log("<color=cyan>[Тест]: Запрашиваю первую сцену у ИИ...</color>");
        await GenerateNextTurn("Игрок только что вошёл в коридор.");
    }

    private async void HandleChoice(string actionText)
    {
        if (string.IsNullOrEmpty(actionText)) return;
        Debug.Log($"<color=white>[Игрок выбрал]: {actionText}</color>");
        await GenerateNextTurn(actionText);
    }

    private async void HandleCustomPlan(string planText)
    {
        Debug.Log($"<color=cyan>[Свой план игрока]: {planText}</color>");

        // 1. Сначала проверяем план через ИИ-Судью реальности
        RealityCheckResponse check = await AIAgentDispatcher.Instance.EvaluateCustomPlan(
            _currentSituation,
            testInventory,
            planText
        );

        if (check.isSuccess)
        {
            Debug.Log("<color=green>[Судья реальности]: План возможен! Продвигаем сюжет...</color>");
            await GenerateNextTurn(planText);
        }
        else
        {
            Debug.Log($"<color=red>[Судья реальности]: Провал! Причина: {check.failReason}</color>");
        }
    }

    private async System.Threading.Tasks.Task GenerateNextTurn(string playerAction)
    {
        SceneDirectorResponse scene = await AIAgentDispatcher.Instance.RequestNarrativeAndScene(
            _currentSituation,
            playerAction
        );

        if (scene == null || string.IsNullOrEmpty(scene.dialogueText))
        {
            Debug.LogWarning("[Тест]: Пустой ответ от ИИ. Проверь, загружена ли модель в компоненте LLM.");
            return;
        }

        _currentSituation = scene.dialogueText;

        Debug.Log($"<b>[{scene.speakerName} | Эмоция: {scene.emotion}]</b>: {scene.dialogueText}");
        Debug.Log($"Теги для картинок: {string.Join(", ", scene.artTags ?? new string[0])}");
        Debug.Log($"Левый выбор ({scene.choiceLeft?.tone}): {scene.choiceLeft?.text} | Правый выбор ({scene.choiceRight?.tone}): {scene.choiceRight?.text}");

        // Обновляем тексты и цвета левой и правой кнопок крестовины
        if (crosshairUI != null)
        {
            crosshairUI.ApplyChoicesFromAI(scene.choiceLeft, scene.choiceRight);
        }
    }
}
