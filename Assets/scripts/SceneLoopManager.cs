using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using GameAI.Core;
using GameAI.UI;

namespace GameAI.Gameplay
{
    public class SceneLoopManager : MonoBehaviour
    {
        [Header("Core References")]
        [SerializeField] private AIAgentDispatcher aiDispatcher;
        [SerializeField] private DialogueBoxUI dialogueBox;
        [SerializeField] private ChoiceCrosshairUI choiceCrosshair;

        [Header("Optional Integrations")]
        [SerializeField] private SmoothCamera25D smoothCamera;
        [SerializeField] private StoryPresetManager storyPresetManager;

        [Header("Initial Scene Settings")]
        [TextArea(2, 4)]
        [SerializeField] private string startingSceneContext = "Ты просыпаешься в загородном доме. Снизу зовёт пить чай девушка Аня.";
        [SerializeField] private string startingAction = "Спуститься на кухню и поздороваться.";
        [SerializeField] private int defaultFallbackTicks = 40; // 4 секунды (10 тиков = 1 сек)
        [SerializeField] private int minSceneTicks = 20;
        [SerializeField] private int maxSceneTicks = 100;
        [SerializeField] private int maxHistoryEntries = 3;

        [Header("Player Inventory (for Reality Check)")]
        [SerializeField] private List<string> playerInventory = new List<string>();

        // Состояние тиков (10 тиков = 1.0 секунда)
        private float _tickAccumulator;
        private int _remainingTicks;
        private bool _isScenePlaying;
        private bool _isPausedForCustomInput;
        private bool _isTransitioning;

        // Текущая сцена и кэш предгенерации (Lookahead)
        private SceneDirectorResponse _currentScene;
        private SceneDirectorResponse _cachedLeftBranch;
        private SceneDirectorResponse _cachedRightBranch;
        private Task<SceneDirectorResponse> _leftBranchTask;
        private Task<SceneDirectorResponse> _rightBranchTask;
        private CancellationTokenSource _lookaheadCts;

        private readonly Queue<string> _storyHistory = new Queue<string>();

        private void Start()
        {
            if (aiDispatcher == null) aiDispatcher = AIAgentDispatcher.Instance;
            if (smoothCamera == null) smoothCamera = FindFirstObjectByType<SmoothCamera25D>();
            if (storyPresetManager == null) storyPresetManager = FindFirstObjectByType<StoryPresetManager>();

            if (choiceCrosshair != null)
            {
                choiceCrosshair.OnLeftChoiceSelected += HandleLeftChoice;
                choiceCrosshair.OnRightChoiceSelected += HandleRightChoice;
                choiceCrosshair.OnCustomPlanSubmitted += HandleCustomPlanSubmitted;
                choiceCrosshair.OnCustomPlanBypassedToStory += HandleCustomPlanBypassed;
                choiceCrosshair.HideChoices();
            }

            _storyHistory.Clear();

            Invoke(nameof(BeginFirstScene), 0.8f);
        }

        private void OnDestroy()
        {
            CancelLookahead();

            if (choiceCrosshair != null)
            {
                choiceCrosshair.OnLeftChoiceSelected -= HandleLeftChoice;
                choiceCrosshair.OnRightChoiceSelected -= HandleRightChoice;
                choiceCrosshair.OnCustomPlanSubmitted -= HandleCustomPlanSubmitted;
                choiceCrosshair.OnCustomPlanBypassedToStory -= HandleCustomPlanBypassed;
            }
        }

        private async void BeginFirstScene()
        {
            if (aiDispatcher == null)
            {
                Debug.LogError("[SceneLoopManager] AIAgentDispatcher не найден на сцене!");
                return;
            }

            if (dialogueBox != null)
            {
                dialogueBox.ShowDialogue("...", "Загружаю сцену...");
            }

            SceneDirectorResponse firstScene = await aiDispatcher.RequestNarrativeAndScene(
                BuildStoryContext(),
                startingAction
            );

            if (firstScene != null && !string.IsNullOrEmpty(firstScene.dialogueText))
            {
                PlayScene(firstScene);
            }
            else
            {
                Debug.LogWarning("[SceneLoopManager] Не удалось сгенерировать стартовую сцену. Проверь модель LLM.");
                if (dialogueBox != null)
                {
                    dialogueBox.ShowDialogue("Система", "Модель не ответила. Проверь настройки LLMUnity и перезапусти сцену.");
                }
            }
        }

        private void Update()
        {
            if (!_isScenePlaying || _isPausedForCustomInput) return;

            float speed = dialogueBox != null ? dialogueBox.SpeedMultiplier : 1f;
            // 10 тиков в секунду с учётом множителя скорости (1x или 2x)
            _tickAccumulator += Time.unscaledDeltaTime * 10f * speed;

            while (_tickAccumulator >= 1f && _remainingTicks > 0)
            {
                _tickAccumulator -= 1f;
                _remainingTicks--;

                if (_remainingTicks <= 0)
                {
                    OnSceneTicksCompleted();
                    break;
                }
            }
        }

        public void PlayScene(SceneDirectorResponse scene)
        {
            if (scene == null) return;

            _currentScene = scene;
            _isPausedForCustomInput = false;
            _isTransitioning = false;
            _tickAccumulator = 0f;
            _remainingTicks = scene.durationTicks > 0
                ? Mathf.Clamp(scene.durationTicks, minSceneTicks, maxSceneTicks)
                : defaultFallbackTicks;
            _isScenePlaying = true;

            if (choiceCrosshair != null)
            {
                choiceCrosshair.HideChoices();
            }

            ApplySceneDirection(scene);

            if (dialogueBox != null)
            {
                dialogueBox.ShowDialogue(scene.speakerName, scene.dialogueText);
            }

            // Запускаем фоновую предгенерацию обеих веток, пока игрок читает текст
            StartLookaheadPreGeneration(scene);
        }

        private void ApplySceneDirection(SceneDirectorResponse scene)
        {
            if (smoothCamera != null)
            {
                smoothCamera.SetDialogueMode(scene.zoomDialogue);
                if (scene.cameraShake)
                {
                    smoothCamera.ShakeCamera();
                }
            }
        }

        private void OnSceneTicksCompleted()
        {
            _isScenePlaying = false;

            if (dialogueBox != null && dialogueBox.IsTyping)
            {
                dialogueBox.SkipToFullText();
            }

            ShowCurrentChoices();
        }

        private void ShowCurrentChoices()
        {
            if (choiceCrosshair != null && _currentScene != null)
            {
                choiceCrosshair.ShowChoices(_currentScene.choiceLeft, _currentScene.choiceRight);
            }
        }

        private void AppendHistory(SceneDirectorResponse completedScene, string chosenAction)
        {
            if (completedScene == null && string.IsNullOrWhiteSpace(chosenAction)) return;

            string briefOutcome = completedScene != null
                ? FormatSceneSummary(completedScene)
                : string.Empty;
            string briefAction = CompressToSentences(chosenAction, 1, 90);

            string summaryEntry;
            if (!string.IsNullOrEmpty(briefOutcome) && !string.IsNullOrEmpty(briefAction))
            {
                summaryEntry = $"{briefOutcome} Игрок решил: {briefAction}.";
            }
            else if (!string.IsNullOrEmpty(briefOutcome))
            {
                summaryEntry = briefOutcome;
            }
            else
            {
                summaryEntry = $"Игрок решил: {briefAction}.";
            }

            _storyHistory.Enqueue(summaryEntry);

            int windowLimit = Mathf.Clamp(maxHistoryEntries, 2, 3);
            while (_storyHistory.Count > windowLimit)
            {
                _storyHistory.Dequeue();
            }
        }

        private string BuildStoryContext(SceneDirectorResponse activeScene = null)
        {
            StringBuilder sb = new StringBuilder(512);

            if (!string.IsNullOrWhiteSpace(startingSceneContext))
            {
                sb.Append("Стартовый сеттинг: ");
                sb.AppendLine(CompressToSentences(startingSceneContext, 2, 220));
            }

            int windowLimit = Mathf.Clamp(maxHistoryEntries, 2, 3);
            bool hasActiveScene = activeScene != null && !string.IsNullOrWhiteSpace(activeScene.dialogueText);
            int maxPastEvents = hasActiveScene ? Mathf.Max(1, windowLimit - 1) : windowLimit;

            string[] pastEvents = _storyHistory.ToArray();
            int startIndex = Mathf.Max(0, pastEvents.Length - maxPastEvents);

            if (startIndex < pastEvents.Length || hasActiveScene)
            {
                sb.AppendLine("Последние ключевые события:");
                int stepNumber = 1;

                for (int i = startIndex; i < pastEvents.Length; i++)
                {
                    sb.Append(stepNumber++);
                    sb.Append(". ");
                    sb.AppendLine(pastEvents[i]);
                }

                if (hasActiveScene)
                {
                    sb.Append(stepNumber);
                    sb.Append(". Сейчас: ");
                    sb.AppendLine(FormatSceneSummary(activeScene));
                }
            }

            return sb.ToString().Trim();
        }

        private static string FormatSceneSummary(SceneDirectorResponse scene)
        {
            if (scene == null || string.IsNullOrWhiteSpace(scene.dialogueText))
            {
                return string.Empty;
            }

            string speaker = string.IsNullOrWhiteSpace(scene.speakerName) ? "Сцена" : scene.speakerName.Trim();
            string briefText = CompressToSentences(scene.dialogueText, 2, 160);
            return $"{speaker}: {briefText}";
        }

        private static string CompressToSentences(string rawText, int maxSentences, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

            // Убираем переносы строк и лишние пробелы
            string normalized = rawText
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("\t", " ")
                .Trim();

            while (normalized.Contains("  "))
            {
                normalized = normalized.Replace("  ", " ");
            }

            // Оставляем не более 1–2 предложений
            int sentenceCount = 0;
            int cutIndex = normalized.Length;

            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if (c == '.' || c == '!' || c == '?' || c == '…')
                {
                    // Пропускаем подряд идущие знаки (например, "..." или "?!")
                    while (i + 1 < normalized.Length &&
                           (normalized[i + 1] == '.' || normalized[i + 1] == '!' || normalized[i + 1] == '?' || normalized[i + 1] == '…'))
                    {
                        i++;
                    }

                    sentenceCount++;
                    if (sentenceCount >= maxSentences)
                    {
                        cutIndex = i + 1;
                        break;
                    }
                }
            }

            string result = normalized.Substring(0, cutIndex).Trim();

            if (result.Length > maxChars)
            {
                int safeCut = result.LastIndexOf(' ', maxChars);
                if (safeCut < maxChars / 2) safeCut = maxChars;
                result = result.Substring(0, safeCut).TrimEnd(',', ';', ':', '-', ' ') + "...";
            }

            return result;
        }

        #region Lookahead Pre-Generation

        private void StartLookaheadPreGeneration(SceneDirectorResponse baseScene)
        {
            CancelLookahead();
            _cachedLeftBranch = null;
            _cachedRightBranch = null;
            _leftBranchTask = null;
            _rightBranchTask = null;

            _lookaheadCts = new CancellationTokenSource();
            _ = PreGenerateBranchesAsync(baseScene, _lookaheadCts.Token);
        }

        private async Task PreGenerateBranchesAsync(SceneDirectorResponse baseScene, CancellationToken token)
        {
            string baseStory = BuildStoryContext(baseScene);

            // 1. Предгенерируем левую ветку (очередь в AIAgentDispatcher защитит модель от перегрузки)
            if (baseScene.choiceLeft != null && !string.IsNullOrWhiteSpace(baseScene.choiceLeft.text))
            {
                if (token.IsCancellationRequested) return;

                Task<SceneDirectorResponse> leftTask = aiDispatcher.RequestNarrativeAndScene(baseStory, baseScene.choiceLeft.text);
                _leftBranchTask = leftTask;
                SceneDirectorResponse leftResult = await leftTask;

                if (!token.IsCancellationRequested && _leftBranchTask == leftTask)
                {
                    _cachedLeftBranch = leftResult;
                }
            }

            // 2. Предгенерируем правую ветку
            if (baseScene.choiceRight != null && !string.IsNullOrWhiteSpace(baseScene.choiceRight.text))
            {
                if (token.IsCancellationRequested) return;

                Task<SceneDirectorResponse> rightTask = aiDispatcher.RequestNarrativeAndScene(baseStory, baseScene.choiceRight.text);
                _rightBranchTask = rightTask;
                SceneDirectorResponse rightResult = await rightTask;

                if (!token.IsCancellationRequested && _rightBranchTask == rightTask)
                {
                    _cachedRightBranch = rightResult;
                }
            }
        }

        private void CancelLookahead()
        {
            if (_lookaheadCts != null)
            {
                _lookaheadCts.Cancel();
                _lookaheadCts.Dispose();
                _lookaheadCts = null;
            }
        }

        #endregion

        #region Choice Handlers

        private async void HandleLeftChoice(ChoiceOption option)
        {
            if (option == null || _isTransitioning) return;
            await TransitionToBranchAsync(option.text, _cachedLeftBranch, _leftBranchTask);
        }

        private async void HandleRightChoice(ChoiceOption option)
        {
            if (option == null || _isTransitioning) return;
            await TransitionToBranchAsync(option.text, _cachedRightBranch, _rightBranchTask);
        }

        private async Task TransitionToBranchAsync(
            string chosenActionText,
            SceneDirectorResponse preGeneratedBranch,
            Task<SceneDirectorResponse> inFlightBranchTask)
        {
            _isTransitioning = true;

            // Отменяем запуск невыбранной фоновой ветки, но если выбранная ветка уже в работе — дожидаемся её
            CancelLookahead();

            // 1. Если Lookahead уже успел завершить эту ветку — фиксируем выбор и запускаем мгновенно
            if (preGeneratedBranch != null && !string.IsNullOrEmpty(preGeneratedBranch.dialogueText))
            {
                RecordStepHistory(chosenActionText);
                PlayScene(preGeneratedBranch);
                return;
            }

            if (choiceCrosshair != null) choiceCrosshair.HideChoices();
            if (dialogueBox != null) dialogueBox.ShowDialogue("...", "...");

            // 2. Если выбранная ветка уже находится в очереди/генерации — ждём её без дублирующего запроса
            if (inFlightBranchTask != null)
            {
                SceneDirectorResponse awaitedBranch = await inFlightBranchTask;
                if (awaitedBranch != null && !string.IsNullOrEmpty(awaitedBranch.dialogueText))
                {
                    RecordStepHistory(chosenActionText);
                    PlayScene(awaitedBranch);
                    return;
                }
            }

            // 3. Если генерация выбранной ветки ещё не начиналась — запрашиваем напрямую без дублирования chosenActionText в контексте
            SceneDirectorResponse nextScene = await aiDispatcher.RequestNarrativeAndScene(
                BuildStoryContext(_currentScene),
                chosenActionText
            );

            if (nextScene != null && !string.IsNullOrEmpty(nextScene.dialogueText))
            {
                RecordStepHistory(chosenActionText);
                PlayScene(nextScene);
            }
            else
            {
                _isTransitioning = false;
                if (dialogueBox != null) dialogueBox.ShowDialogue("Система", "Не удалось получить продолжение. Выбери действие снова.");
                ShowCurrentChoices();
            }
        }

        private void RecordStepHistory(string chosenActionText)
        {
            AppendHistory(_currentScene, chosenActionText);

            if (storyPresetManager != null)
            {
                storyPresetManager.RecordChoice(chosenActionText);
            }
        }

        private async void HandleCustomPlanSubmitted(string customPlanText)
        {
            if (string.IsNullOrWhiteSpace(customPlanText) || _isTransitioning) return;

            _isTransitioning = true;
            _isPausedForCustomInput = true;
            CancelLookahead();

            if (choiceCrosshair != null) choiceCrosshair.HideChoices();
            if (dialogueBox != null) dialogueBox.ShowDialogue("Судьба", "Оцениваю реальность твоего плана...");

            string situationContext = BuildStoryContext(_currentScene);

            RealityCheckResponse check = await aiDispatcher.EvaluateCustomPlan(
                situationContext,
                playerInventory,
                customPlanText
            );

            if (check == null || !check.isSuccess)
            {
                string reason = !string.IsNullOrWhiteSpace(check?.failReason)
                    ? check.failReason
                    : "В текущей обстановке этот план невыполним.";

                _isPausedForCustomInput = false;
                _isTransitioning = false;

                if (dialogueBox != null)
                {
                    dialogueBox.ShowDialogue("Судьба (Провал)", reason);
                }

                ShowCurrentChoices();
                return;
            }

            string stepsSummary = check.completedSteps != null && check.completedSteps.Count > 0
                ? string.Join(" -> ", check.completedSteps)
                : customPlanText;

            await ExecuteCustomStoryActionAsync(customPlanText, $"Игрок успешно выполнил план: {stepsSummary}");
        }

        private async void HandleCustomPlanBypassed(string customPlanText)
        {
            if (string.IsNullOrWhiteSpace(customPlanText) || _isTransitioning) return;

            _isTransitioning = true;
            _isPausedForCustomInput = true;
            CancelLookahead();

            if (choiceCrosshair != null) choiceCrosshair.HideChoices();
            if (dialogueBox != null) dialogueBox.ShowDialogue("Судьба", "Воплощаю твоё действие...");

            await ExecuteCustomStoryActionAsync(customPlanText, $"Игрок совершает нестандартное действие: {customPlanText}");
        }

        private async Task ExecuteCustomStoryActionAsync(string rawPlayerAction, string promptAction)
        {
            SceneDirectorResponse customBranch = await aiDispatcher.RequestNarrativeAndScene(
                BuildStoryContext(_currentScene),
                promptAction
            );

            _isPausedForCustomInput = false;

            if (customBranch != null && !string.IsNullOrEmpty(customBranch.dialogueText))
            {
                RecordStepHistory(rawPlayerAction);
                PlayScene(customBranch);
            }
            else
            {
                _isTransitioning = false;
                if (dialogueBox != null) dialogueBox.ShowDialogue("Система", "Не удалось сгенерировать сцену. Попробуй другое действие.");
                ShowCurrentChoices();
            }
        }

        #endregion
    }
}
