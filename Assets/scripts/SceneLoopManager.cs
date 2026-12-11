using System;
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

        [Header("Initial Scene Settings")]
        [TextArea(2, 4)]
        [SerializeField] private string startingSceneContext = "Ты просыпаешься в загородном доме. Снизу зовёт пить чай девушка Аня.";
        [SerializeField] private string startingAction = "Спуститься на кухню и поздороваться.";
        [SerializeField] private int defaultFallbackTicks = 40; // 4 секунды (10 тиков = 1 сек)

        // Состояние тиков (10 тиков = 1.0 секунда)
        private float _tickAccumulator;
        private int _remainingTicks;
        private bool _isScenePlaying;
        private bool _isPausedForCustomInput;

        // Текущая сцена и кэш предгенерации (Lookahead)
        private SceneDirectorResponse _currentScene;
        private SceneDirectorResponse _cachedLeftBranch;
        private SceneDirectorResponse _cachedRightBranch;
        private Task _lookaheadTask;
        private CancellationTokenSource _lookaheadCts;

        private string _accumulatedStoryContext;

        private void Start()
        {
            if (aiDispatcher == null) aiDispatcher = AIAgentDispatcher.Instance;

            if (choiceCrosshair != null)
            {
                choiceCrosshair.OnLeftChoiceSelected += HandleLeftChoice;
                choiceCrosshair.OnRightChoiceSelected += HandleRightChoice;
                choiceCrosshair.OnCustomPlanSubmitted += HandleCustomPlanSubmitted;
                choiceCrosshair.OnCustomPlanBypassedToStory += HandleCustomPlanSubmitted;
                choiceCrosshair.HideChoices();
            }

            _accumulatedStoryContext = startingSceneContext;
            Invoke(nameof(BeginFirstScene), 0.8f);
        }

        private void OnDestroy()
        {
            CancelLookahead();
        }

        private async void BeginFirstScene()
        {
            SceneDirectorResponse firstScene = await aiDispatcher.RequestNarrativeAndScene(
                _accumulatedStoryContext,
                startingAction
            );

            if (firstScene != null && !string.IsNullOrEmpty(firstScene.dialogueText))
            {
                PlayScene(firstScene);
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
            _tickAccumulator = 0f;
            _remainingTicks = scene.durationTicks > 0 ? scene.durationTicks : defaultFallbackTicks;
            _isScenePlaying = true;

            if (choiceCrosshair != null)
            {
                choiceCrosshair.HideChoices();
            }

            if (dialogueBox != null)
            {
                dialogueBox.ShowDialogue(scene.speakerName, scene.dialogueText);
            }

            // Запускаем фоновую предгенерацию обеих веток, пока игрок читает текст
            StartLookaheadPreGeneration(scene);
        }

        private void OnSceneTicksCompleted()
        {
            _isScenePlaying = false;

            if (dialogueBox != null && dialogueBox.IsTyping)
            {
                dialogueBox.SkipToFullText();
            }

            if (choiceCrosshair != null && _currentScene != null)
            {
                choiceCrosshair.ShowChoices(_currentScene.choiceLeft, _currentScene.choiceRight);
            }
        }
        #region Lookahead Pre-Generation

        private void StartLookaheadPreGeneration(SceneDirectorResponse baseScene)
        {
            CancelLookahead();
            _cachedLeftBranch = null;
            _cachedRightBranch = null;

            _lookaheadCts = new CancellationTokenSource();
            _lookaheadTask = PreGenerateBranchesAsync(baseScene, _lookaheadCts.Token);
        }

        private async Task PreGenerateBranchesAsync(SceneDirectorResponse baseScene, CancellationToken token)
        {
            string baseStory = $"{_accumulatedStoryContext}\n{baseScene.speakerName}: {baseScene.dialogueText}";

            // 1. Предгенерируем левую ветку (очередь в AIAgentDispatcher защитит модель от перегрузки)
            if (baseScene.choiceLeft != null && !string.IsNullOrWhiteSpace(baseScene.choiceLeft.text))
            {
                if (token.IsCancellationRequested) return;
                _cachedLeftBranch = await aiDispatcher.RequestNarrativeAndScene(baseStory, baseScene.choiceLeft.text);
            }

            // 2. Предгенерируем правую ветку
            if (baseScene.choiceRight != null && !string.IsNullOrWhiteSpace(baseScene.choiceRight.text))
            {
                if (token.IsCancellationRequested) return;
                _cachedRightBranch = await aiDispatcher.RequestNarrativeAndScene(baseStory, baseScene.choiceRight.text);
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
            if (option == null) return;
            await TransitionToBranchAsync(option.text, _cachedLeftBranch);
        }

        private async void HandleRightChoice(ChoiceOption option)
        {
            if (option == null) return;
            await TransitionToBranchAsync(option.text, _cachedRightBranch);
        }

        private async Task TransitionToBranchAsync(string chosenActionText, SceneDirectorResponse preGeneratedBranch)
        {
            CancelLookahead();

            if (_currentScene != null)
            {
                _accumulatedStoryContext = $"{_currentScene.speakerName}: {_currentScene.dialogueText}\nИгрок: {chosenActionText}";
            }

            // Если Lookahead уже успел сгенерировать ветку — запускаем её мгновенно!
            if (preGeneratedBranch != null && !string.IsNullOrEmpty(preGeneratedBranch.dialogueText))
            {
                PlayScene(preGeneratedBranch);
                return;
            }

            // Если игрок кликнул быстрее, чем закончилась предгенерация — ждём генерацию напрямую
            if (choiceCrosshair != null) choiceCrosshair.HideChoices();
            if (dialogueBox != null) dialogueBox.ShowDialogue("...", "...");

            SceneDirectorResponse nextScene = await aiDispatcher.RequestNarrativeAndScene(
                _accumulatedStoryContext,
                chosenActionText
            );

            if (nextScene != null)
            {
                PlayScene(nextScene);
            }
        }

        private async void HandleCustomPlanSubmitted(string customPlanText)
        {
            if (string.IsNullOrWhiteSpace(customPlanText)) return;

            // Ставим цикл на паузу на время генерации кастомной ветки
            _isPausedForCustomInput = true;
            CancelLookahead();

            if (choiceCrosshair != null) choiceCrosshair.HideChoices();
            if (dialogueBox != null) dialogueBox.ShowDialogue("Судьба", "Оцениваю твоё действие...");

            if (_currentScene != null)
            {
                _accumulatedStoryContext = $"{_currentScene.speakerName}: {_currentScene.dialogueText}\nСвоё действие игрока: {customPlanText}";
            }

            // Заглушка-продолжение через Qwen (позже сюда подключим aiDispatcher.EvaluateCustomPlan)
            SceneDirectorResponse customBranch = await aiDispatcher.RequestNarrativeAndScene(
                _accumulatedStoryContext,
                $"Игрок совершает нестандартное действие: {customPlanText}"
            );

            _isPausedForCustomInput = false;

            if (customBranch != null)
            {
                PlayScene(customBranch);
            }
        }

        #endregion
    }
}
