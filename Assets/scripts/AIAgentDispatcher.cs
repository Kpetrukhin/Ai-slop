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
        }

        private void OnDestroy()
        {
            _executionLock?.Dispose();
        }

        #region Public API: 4 Текстовые Роли

        /// <summary>
        /// Роли ИИ №1 (Сценарист) + ИИ №5 (Постановщик).
        /// Автоматически подмешивает системный контекст и сеттинг истории.
        /// </summary>
        public async Task<SceneDirectorResponse> RequestNarrativeAndScene(string sceneContext, string playerLastAction)
        {
            StringBuilder promptBuilder = new StringBuilder();

            promptBuilder.AppendLine(
              "Ты — Сценарист и Режиссер-постановщик интерактивной игры. " +
              "Продвинь сюжет на основе контекста и верни JSON строго со следующими полями: " +
              "dialogueText (реплика персонажа или описание сцены), speakerName (имя говорящего), " +
              "emotion (neutral, angry, sad, scared, happy), durationTicks (длительность чтения в тиках от 30 до 70, где 10 тиков = 1 сек), " +
              "headTilt (от -30 до 30), isShaking (bool), showMuteSign (bool), " +
              "artTags (ровно 3 тега на английском для генерации кадра), " +
              "zoomDialogue (bool), cameraShake (bool), worldShiftApocalypse (bool), glitchBreak (bool), " +
              "choiceLeft и choiceRight — каждый является объектом {\"text\": \"короткое действие\", \"tone\": \"aggressive\" | \"kind\" | \"neutral\"}."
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
            string userPrompt = $"Контекст сцены: {sceneContext}\nПоследнее действие игрока: {playerLastAction}";

            if (logConstructedPrompts)
            {
                Debug.Log($"[AIAgentDispatcher] SceneDirector SystemPrompt:\n{systemPrompt}");
            }

            string rawJson = await EnqueueLLMRequestAsync(systemPrompt, userPrompt, AIGrammars.SceneDirectorGbnf);
            SceneDirectorResponse response = ParseJsonSafe<SceneDirectorResponse>(rawJson);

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
                "Сформируй ответ, мимику и 2 варианта ответа игрока в JSON.";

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

        private async Task<string> EnqueueLLMRequestAsync(string systemPrompt, string userMessage, string gbnfGrammar)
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

                llmAgent.chat.Clear();
                llmAgent.systemPrompt = systemPrompt;
                llmAgent.grammar = gbnfGrammar;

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
                _executionLock.Release();
            }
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
