using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Serialization;
using LLMUnity;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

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

        [Header("LLMUnity Agents (Shared LLM Core)")]
        [Tooltip("Агент 1 (Сценарист): генерит 3–4 бита (действия + реплики) и 2 выбора игрока.")]
        [SerializeField, FormerlySerializedAs("llmAgent")] private LLMAgent writerAgent;

        [Tooltip("Агент 2 (Постановщик визуала): по actionDescription задаёт позы манекена, зум камеры и artTags.")]
        [SerializeField] private LLMAgent directorAgent;

        [Header("Context & Story Modules")]
        [SerializeField] private SystemContextSensor systemContextSensor;
        [SerializeField] private StoryPresetManager storyPresetManager;

        [Header("Debug")]
        [SerializeField] private bool logRawResponses = false;
        [SerializeField] private bool logConstructedPrompts = false;

        [Header("Writer Sampling Settings")]
        [SerializeField] private bool overrideSamplingSettings = true;
        [SerializeField] private bool useGbnfGrammar = false;
        [SerializeField, Range(0.0f, 2.0f)] private float writerTemperature = 0.7f;
        [SerializeField, Range(0.0f, 1.0f)] private float writerTopP = 0.8f;
        [SerializeField, Range(1.0f, 2.0f)] private float writerRepeatPenalty = 1.15f;
        [SerializeField, Range(16, 512)] private int repeatLastN = 128;

        [Header("Director Sampling Settings")]
        [SerializeField, Range(0.0f, 1.5f)] private float directorTemperature = 0.35f;
        [SerializeField, Range(0.0f, 1.0f)] private float directorTopP = 0.9f;
        [SerializeField, Range(1.0f, 2.0f)] private float directorRepeatPenalty = 1.08f;

        [Header("Director DSL Instructions")]
        [Tooltip("Включает GBNF-грамматику для Director, жёстко требующую объект {\"beats\": [...]}.")]
        [SerializeField] private bool useDirectorGbnfGrammar = true;
        [Tooltip("Горячая клавиша в Unity Editor для перезагрузки Assets/StreamingAssets/instruct.json.")]
        [SerializeField] private KeyCode reloadInstructHotkey = KeyCode.F5;

        [Header("Background Image Generation")]
        [Tooltip("Если выключено (по умолчанию), фоновая генерация картинок sd-cli.exe не замораживает диалоги и запросы к LLM.")]
        [SerializeField] private bool pauseLlmDuringImageGeneration = false;

        // Имя внешнего справочника синтаксиса DSL-режиссуры в StreamingAssets
        private const string InstructFileName = "instruct.json";

        // GBNF-грамматика жёстко фиксирует корневой объект {"beats": [...]},
        // исключая сырые массивы [], [0] и текстовые списки у Qwen3-4B-Instruct.
        private const string DirectorBeatsGbnf = @"
root ::= ""{"" ws
  ""\""beats\"":"" ws beatlist ws
""}""

beatlist ::= ""["" ws beatdir ("","" ws beatdir)* ws ""]""

beatdir ::= ""{"" ws
  ""\""beatIndex\"":"" ws integer "","" ws
  ""\""headTilt\"":"" ws number "","" ws
  ""\""bodyLean\"":"" ws number "","" ws
  ""\""shakeIntensity\"":"" ws number "","" ws
  ""\""handPose\"":"" ws handposeenum "","" ws
  ""\""cameraZoom\"":"" ws number "","" ws
  ""\""artTags\"":"" ws taglist ws
""}""

handposeenum ::= ""\""idle\"""" | ""\""defensive\"""" | ""\""crossed\"""" | ""\""reaching\"""" | ""\""facepalm\"""" | ""\""point_camera\"""" | ""\""hold_sign\""""
taglist ::= ""["" ws string "","" ws string "","" ws string ws ""]""
string ::= ""\"""" ([^""\\\x7F\x00-\x1F] | ""\\"" ([""\\/bfnrt] | ""u"" [0-9a-fA-F]{4}))* ""\""""
integer ::= [0-9]+
number ::= ""-""? ([0-9] | [1-9] [0-9]*) (""."" [0-9]+)?
ws ::= [ \t\n\r]*";

        [Serializable]
        private class DirectorBeatsEnvelope
        {
            public List<DirectorBeatCommand> beats = new List<DirectorBeatCommand>();
        }

        // События-хуки для ИИ №3 (Художник): блокируют текстовую очередь на время генерации картинок
        public event Action<string[]> OnBeforeImageGeneration;
        public event Action OnAfterImageGeneration;

        private readonly SemaphoreSlim _executionLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();
        private TaskCompletionSource<bool> _imageGenPauseTcs;
        private int _imageGenActiveCount;
        private int _activeRequestCount;
        private int _syncPrimitivesDisposed;
        private volatile bool _isDisposed;
        private bool _isGeneratingImages => _imageGenActiveCount > 0;
        public bool IsGeneratingImages => _imageGenActiveCount > 0;
        private string _directorInstructFilePath;
        private string _directorInstructText;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            // Загружаем актуальный справочник DSL из Assets/StreamingAssets/instruct.json при старте
            LoadDirectorInstructFile(logStatus: true);
            ApplySamplingOverrides(writerAgent, writerTemperature, writerTopP, writerRepeatPenalty);
            ApplySamplingOverrides(directorAgent, directorTemperature, directorTopP, directorRepeatPenalty);
            AIDebugLogger.EnsureInstance();
        }

#if UNITY_EDITOR
        private void Update()
        {
            // Горячая перезагрузка instruct.json в Play Mode без перезапуска сцены
            if (WasReloadHotkeyPressedThisFrame())
            {
                ReloadDirectorInstructFromDisk();
            }
        }
#endif

        [ContextMenu("Reload instruct.json")]
        public void ReloadDirectorInstructFromDisk()
        {
            LoadDirectorInstructFile(logStatus: true);
        }

        private void LoadDirectorInstructFile(bool logStatus)
        {
            // Читаем правила режиссуры и DSL-схему с диска
            _directorInstructFilePath = Path.Combine(Application.streamingAssetsPath, InstructFileName);

            try
            {
                if (File.Exists(_directorInstructFilePath))
                {
                    string content = File.ReadAllText(_directorInstructFilePath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        _directorInstructText = content.Trim();
                        if (logStatus)
                        {
                            Debug.Log($"[AIAgentDispatcher] Загружен справочник Director ({_directorInstructText.Length} симв.) из {_directorInstructFilePath}");
                        }
                        return;
                    }

                    Debug.LogWarning($"[AIAgentDispatcher] Файл {_directorInstructFilePath} пуст. Использую встроенный fallback-промт Director.");
                }
                else
                {
                    Debug.LogWarning($"[AIAgentDispatcher] Файл не найден: {_directorInstructFilePath}. Использую встроенный fallback-промт Director.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AIAgentDispatcher] Ошибка чтения {_directorInstructFilePath}: {ex.Message}. Использую встроенный fallback-промт Director.");
            }

            _directorInstructText = BuildFallbackDirectorInstructPrompt();
        }

        private bool WasReloadHotkeyPressedThisFrame()
        {
#if ENABLE_INPUT_SYSTEM
            if (Keyboard.current != null && TryMapKeyCodeToInputSystemKey(reloadInstructHotkey, out Key inputSystemKey))
            {
                var keyControl = Keyboard.current[inputSystemKey];
                if (keyControl != null && keyControl.wasPressedThisFrame)
                {
                    return true;
                }
            }
#endif
#if ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetKeyDown(reloadInstructHotkey))
            {
                return true;
            }
#endif
            return false;
        }

#if ENABLE_INPUT_SYSTEM
        private static bool TryMapKeyCodeToInputSystemKey(KeyCode keyCode, out Key key)
        {
            switch (keyCode)
            {
                case KeyCode.F1: key = Key.F1; return true;
                case KeyCode.F2: key = Key.F2; return true;
                case KeyCode.F3: key = Key.F3; return true;
                case KeyCode.F4: key = Key.F4; return true;
                case KeyCode.F5: key = Key.F5; return true;
                case KeyCode.F6: key = Key.F6; return true;
                case KeyCode.F7: key = Key.F7; return true;
                case KeyCode.F8: key = Key.F8; return true;
                case KeyCode.F9: key = Key.F9; return true;
                case KeyCode.F10: key = Key.F10; return true;
                case KeyCode.F11: key = Key.F11; return true;
                case KeyCode.F12: key = Key.F12; return true;
                case KeyCode.R: key = Key.R; return true;
                case KeyCode.L: key = Key.L; return true;
                default:
                    return Enum.TryParse(keyCode.ToString(), true, out key) && key != Key.None;
            }
        }
#endif

        private void OnDestroy()
        {
            _isDisposed = true;
            Thread.MemoryBarrier();
            if (Instance == this)
            {
                Instance = null;
            }

            _imageGenPauseTcs?.TrySetCanceled();

            // Сначала отменяем токены, чтобы ожидающие задачи вышли из SemaphoreSlim.WaitAsync
            try
            {
                if (!_lifetimeCts.IsCancellationRequested)
                {
                    _lifetimeCts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }

            // Освобождаем SemaphoreSlim и CTS только когда активные задачи уже размотались
            TryDisposeSyncPrimitives();
        }

        private void TryDisposeSyncPrimitives()
        {
            if (!_isDisposed || Volatile.Read(ref _activeRequestCount) > 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _syncPrimitivesDisposed, 1, 0) != 0)
            {
                return;
            }

            try
            {
                _executionLock.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                _lifetimeCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ApplySamplingOverrides(
            LLMAgent agent,
            float targetTemp,
            float targetTopP,
            float targetRepeatPenalty)
        {
            if (agent == null || !overrideSamplingSettings) return;

            agent.temperature = targetTemp;
            agent.topP = targetTopP;
            agent.repeatPenalty = targetRepeatPenalty;
            agent.repeatLastN = repeatLastN;
        }

        #region Public API: Двухэтапная генерация (Сценарист + Постановщик визуала) + Судья

        /// <summary>
        /// Этап 1: writerAgent генерит 3–4 SceneBeat (действия и прямая речь без Рассказчика) + 2 выбора от 1-го лица.
        /// Этап 2: directorAgent по actionDescription расставляет позы манекена, зум камеры и artTags.
        /// </summary>
        public async Task<SceneDirectorResponse> RequestNarrativeAndScene(string sceneContext, string playerLastAction)
        {
            string writerSystemPrompt = BuildWriterSystemPrompt();
            string cleanContext = string.IsNullOrWhiteSpace(sceneContext) ? "Начало истории." : sceneContext.Trim();
            string cleanAction = string.IsNullOrWhiteSpace(playerLastAction) ? "Осмотреться вокруг." : playerLastAction.Trim();

            string writerUserPrompt =
                $"[КОНТЕКСТ И ИСТОРИЯ]:\n{cleanContext}\n\n" +
                $"[ПОСЛЕДНЕЕ ДЕЙСТВИЕ ИГРОКА — ПРОДОЛЖИ СЦЕНУ СЕРИАЛА, НЕ КОПИРУЙ ЭТУ ФРАЗУ]:\n{cleanAction}";

            if (logConstructedPrompts)
            {
                Debug.Log($"[AIAgentDispatcher] Writer SystemPrompt:\n{writerSystemPrompt}\n\nUserPrompt:\n{writerUserPrompt}");
            }

            string rawWriterJson = await EnqueueLLMRequestAsync(
                writerAgent,
                "Writer",
                writerSystemPrompt,
                writerUserPrompt,
                AIGrammars.WriterGbnf,
                writerTemperature,
                writerTopP,
                writerRepeatPenalty
            );

            WriterResponse writerResponse = ParseJsonSafe<WriterResponse>(rawWriterJson);

            // Страховка для малых моделей (Qwen 2.5 3B): повторная генерация при копипасте
            if (IsTextLooping(writerResponse, cleanAction))
            {
                Debug.LogWarning("[AIAgentDispatcher] Обнаружен копипаст/зацикливание текста у Сценариста. Перегенерирую с усиленным repeatPenalty...");
                string retryPrompt =
                    $"{writerUserPrompt}\n\n" +
                    "[ПОВТОР — ОШИБКА]: Не копируй текст игрока! Напиши 3–4 новых кадра-бита (чередуй безмолвные действия и прямую речь персонажей без Рассказчика) и 2 новых контрастных выбора СТРОГО от 1-го лица игрока (до 7 слов, например: \"Я спрашиваю...\", \"Я подхожу к окну\", без действий за NPC).";

                float boostedPenalty = Mathf.Clamp(writerRepeatPenalty + 0.12f, 1.2f, 1.45f);
                string retryJson = await EnqueueLLMRequestAsync(
                    writerAgent,
                    "Writer (Retry)",
                    writerSystemPrompt,
                    retryPrompt,
                    AIGrammars.WriterGbnf,
                    writerTemperature,
                    writerTopP,
                    boostedPenalty
                );

                WriterResponse retryResponse = ParseJsonSafe<WriterResponse>(retryJson);
                if (retryResponse != null && retryResponse.beats != null && retryResponse.beats.Count > 0)
                {
                    writerResponse = retryResponse;
                }
            }

            SanitizeWriterResponse(writerResponse);

            if (writerResponse == null || writerResponse.beats == null || writerResponse.beats.Count == 0)
            {
                return new SceneDirectorResponse();
            }

            // Этап 2: Постановщик визуала проставляет позы манекена, зум и artTags
            SceneDirectorResponse finalScene = await EnrichWithDirectorVisualAsync(writerResponse);

            string[] collectedTags = CollectUniqueArtTags(finalScene);
            if (collectedTags.Length > 0)
            {
                TriggerImageGenerationHook(collectedTags);
            }

            return finalScene;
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
                NPCState.Sleeping => "Ты спишь: бормочешь сквозь сон обрывки фраз или молчишь.",
                _ => ""
            };

            string systemPrompt =
                $"Ты сценарист диалога с персонажем {npcName} в интерактивном триллере. " +
                $"Персонаж знает только: [{narrowKnowledgeContext}]. Состояние: {stateInstruction} Доверие: {familiarityScore}/100.\n" +
                "Верни ТОЛЬКО JSON со структурой из 3–4 битов (beats) и 2 выборов (choiceLeft, choiceRight):\n" +
                "- Чередуй немые кадры действия (speakerName=\"\", dialogueLine=\"\") и живые реплики персонажа (speakerName=\"" + npcName + "\", dialogueLine=\"прямая речь\"). Запрещён \"Рассказчик\".\n" +
                "- actionDescription: скрытое описание действия в кадре.\n" +
                "- durationTicks: целое 40–50.\n" +
                "- choiceLeft, choiceRight: {\"text\": \"...\", \"tone\": \"aggressive\" | \"kind\" | \"neutral\"} — 2 коротких (до 7 слов) контрастных ответа/действия СТРОГО от 1-го лица игрока (например: \"Я спрашиваю...\", \"Я подхожу к окну\"), без действий за NPC и без 3-го лица.";

            string userPrompt = $"Игрок говорит {npcName}: \"{playerInput}\"";

            string rawJson = await EnqueueLLMRequestAsync(
                writerAgent,
                "NPCDialogue",
                systemPrompt,
                userPrompt,
                AIGrammars.WriterGbnf,
                writerTemperature,
                writerTopP,
                writerRepeatPenalty
            );

            WriterResponse writerResponse = ParseJsonSafe<WriterResponse>(rawJson);
            SanitizeWriterResponse(writerResponse);

            if (writerResponse == null || writerResponse.beats == null || writerResponse.beats.Count == 0)
            {
                return new SceneDirectorResponse();
            }

            return await EnrichWithDirectorVisualAsync(writerResponse);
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

            LLMAgent judgeAgent = writerAgent != null ? writerAgent : directorAgent;
            string rawJson = await EnqueueLLMRequestAsync(
                judgeAgent,
                "RealityJudge",
                systemPrompt,
                userPrompt,
                AIGrammars.RealityCheckGbnf,
                directorTemperature,
                directorTopP,
                directorRepeatPenalty
            );
            return ParseJsonSafe<RealityCheckResponse>(rawJson);
        }

        /// <summary>
        /// Запрашивает у Постановщика визуала (directorAgent) JSON-раскладку 2.5D-сцены (floorId, wallId, props, missingAssetsToGenerate).
        /// </summary>
        public async Task<string> RequestSceneLayoutJsonAsync(
            string sceneSummary,
            string availableAssetsContext,
            string sceneLayoutGbnf,
            CancellationToken cancellationToken = default)
        {
            LLMAgent layoutAgent = directorAgent != null ? directorAgent : writerAgent;
            if (layoutAgent == null)
            {
                return string.Empty;
            }

            string systemPrompt =
                "Ты — архитектор 2.5D-сцены. По описанию текущей сцены и списку доступных ассетов верни ТОЛЬКО валидный JSON:\n" +
                "- floorId: строковый ID текстуры пола (желательно из [AVAILABLE_ASSETS] floor, или новый snake_case ID).\n" +
                "- floorPlaceholderColor: HEX-цвет пола по смыслу (например \"#233B22\" для травы, \"#2A2D34\" для дороги, \"#3B281E\" для деревянного пола).\n" +
                "- wallId: строковый ID задней стены (желательно из [AVAILABLE_ASSETS] wall, или новый snake_case ID).\n" +
                "- wallPlaceholderColor: HEX-цвет стены по смыслу (например \"#3B281E\" для деревянной стены, \"#464B53\" для бетона).\n" +
                "- props: массив 2–4 объектов {\"assetId\": \"...\", \"posX\": число, \"posZ\": число, \"scaleMultiplier\": 1.0, \"placeholderColor\": \"#HEX\"} строго в границах [SCENE_BOUNDS], где placeholderColor — осмысленный HEX-цвет пропса.\n" +
                "- missingAssetsToGenerate: ТОЛЬКО для тех assetId, которых НЕТ в [AVAILABLE_ASSETS] (максимум 2–3 ключевых ассета на сцену), добавь {\"assetId\": \"...\", \"category\": \"floor\"|\"wall\"|\"prop\", \"imagePrompt\": \"короткое описание на английском\", \"tags\": [\"tag1\", \"tag2\"], \"placeholderColor\": \"#HEX\"}.";

            string userPrompt =
                $"{(string.IsNullOrWhiteSpace(availableAssetsContext) ? "[AVAILABLE_ASSETS]: (empty)" : availableAssetsContext.Trim())}\n\n" +
                $"[СЦЕНА]:\n{(string.IsNullOrWhiteSpace(sceneSummary) ? "Комната в триллере." : sceneSummary.Trim())}";

            if (logConstructedPrompts)
            {
                Debug.Log($"[AIAgentDispatcher] Layout SystemPrompt:\n{systemPrompt}\n\nUserPrompt:\n{userPrompt}");
            }

            bool layoutUsesGbnf = useDirectorGbnfGrammar || useGbnfGrammar;
            return await EnqueueLLMRequestAsync(
                layoutAgent,
                "SceneLayout",
                systemPrompt,
                userPrompt,
                sceneLayoutGbnf,
                directorTemperature,
                directorTopP,
                directorRepeatPenalty,
                cancellationToken,
                layoutUsesGbnf
            );
        }

        #endregion

        #region Промпты и постановка визуала (Агент 1 и Агент 2)

        private string BuildWriterSystemPrompt()
        {
            StringBuilder promptBuilder = new StringBuilder();

            promptBuilder.AppendLine(
                "Ты — сценарист интерактивного сериала-триллера от 1-го лица. Верни ТОЛЬКО валидный JSON:\n" +
                "- beats: массив из 3–4 последовательных кадров (битов), чередующих визуальное действие и прямую речь персонажей.\n" +
                "  В КАЖДОМ бите:\n" +
                "  * actionDescription: скрытое режиссёрское описание действия в кадре (например: \"Аня резко оборачивается к окну и хмурится\").\n" +
                "  * speakerName: имя говорящего персонажа (например: \"Аня\") или пустая строка \"\", если кадр без слов.\n" +
                "  * dialogueLine: ТОЛЬКО живая прямая речь персонажа для субтитров (без кавычек, без автора и без описания действий), либо \"\" для немого кадра.\n" +
                "  * emotion: neutral | angry | sad | scared | happy.\n" +
                "  * durationTicks: целое от 40 до 50.\n" +
                "  ЗАПРЕЩЕНО: использовать \"Рассказчик\", \"Narrator\" или выводить описание действий в dialogueLine.\n" +
                "- choiceLeft, choiceRight: {\"text\": \"...\", \"tone\": \"aggressive\" | \"kind\" | \"neutral\"} — 2 коротких (до 7 слов) контрастных действия или реплики СТРОГО от 1-го лица игрока (от слова \"Я\" или прямой речи игрока, например: \"Я спрашиваю...\", \"Я подхожу к окну\"). ЗАПРЕЩЕНО писать действия за NPC или от 3-го лица (например: \"Аня уходит\", \"Он достаёт нож\")."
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

            return promptBuilder.ToString();
        }

        private async Task<SceneDirectorResponse> EnrichWithDirectorVisualAsync(WriterResponse writerResponse)
        {
            SceneDirectorResponse finalScene = new SceneDirectorResponse
            {
                beats = new List<SceneBeat>(writerResponse.beats.Count),
                choiceLeft = writerResponse.choiceLeft,
                choiceRight = writerResponse.choiceRight
            };

            for (int i = 0; i < writerResponse.beats.Count; i++)
            {
                WriterBeat wb = writerResponse.beats[i];
                finalScene.beats.Add(new SceneBeat
                {
                    actionDescription = wb.actionDescription ?? string.Empty,
                    speakerName = wb.speakerName ?? string.Empty,
                    dialogueLine = wb.dialogueLine ?? string.Empty,
                    emotion = string.IsNullOrWhiteSpace(wb.emotion) ? "neutral" : wb.emotion.Trim().ToLowerInvariant(),
                    durationTicks = wb.durationTicks
                });
            }

            LLMAgent visualAgent = directorAgent;
            if (visualAgent == null)
            {
                Debug.LogWarning("[AIAgentDispatcher] Не назначен directorAgent (Постановщик визуала)! Применяю позы по умолчанию или fallback на writerAgent.");
                visualAgent = writerAgent;
            }

            DirectorVisualResponse visualResponse = null;
            if (visualAgent != null)
            {
                string directorSystemPrompt = BuildDirectorSystemPrompt();

                StringBuilder directorUserPrompt = new StringBuilder(384);
                directorUserPrompt.AppendLine($"Direct camera, pose, and 3 English artTags for {finalScene.beats.Count} scene beats.");
                directorUserPrompt.AppendLine("Return ONLY a single JSON object matching {\"beats\": [ ... ]}. Never output [] or a plain list.");
                for (int i = 0; i < finalScene.beats.Count; i++)
                {
                    SceneBeat beat = finalScene.beats[i];
                    string speechMark = string.IsNullOrWhiteSpace(beat.dialogueLine)
                        ? "silent"
                        : $"speech by {beat.speakerName}";
                    directorUserPrompt.AppendLine($"Beat {i} ({beat.emotion}, {speechMark}): {beat.actionDescription}");
                }

                if (logConstructedPrompts)
                {
                    Debug.Log($"[AIAgentDispatcher] Director SystemPrompt:\n{directorSystemPrompt}\n\nUserPrompt:\n{directorUserPrompt}");
                }

                bool directorUsesGbnf = useDirectorGbnfGrammar || useGbnfGrammar;
                string rawDirectorJson = await EnqueueLLMRequestAsync(
                    visualAgent,
                    "Director",
                    directorSystemPrompt,
                    directorUserPrompt.ToString(),
                    DirectorBeatsGbnf,
                    directorTemperature,
                    directorTopP,
                    directorRepeatPenalty,
                    CancellationToken.None,
                    directorUsesGbnf
                );

                visualResponse = ParseDirectorVisualResponse(rawDirectorJson, out bool isValidBeatsObject);

                // Если модель всё же выдала сырой список [] / [0] или невалидный объект (например при отключённой GBNF), повторяем с принудительной GBNF-грамматикой
                if (!isValidBeatsObject && !string.IsNullOrWhiteSpace(rawDirectorJson))
                {
                    Debug.LogWarning($"[AIAgentDispatcher] Director вернул невалидный формат вместо {{\"beats\": [...]}}. Повторяю запрос с принудительной GBNF-грамматикой.\nСырой ответ: {rawDirectorJson}");

                    string retryDirectorUserPrompt =
                        $"{directorUserPrompt}\n" +
                        "CRITICAL: Your previous output was invalid. Output ONLY {\"beats\": [ { \"beatIndex\": 0, ... } ]}.";

                    string retryRawDirectorJson = await EnqueueLLMRequestAsync(
                        visualAgent,
                        "Director (Retry)",
                        directorSystemPrompt,
                        retryDirectorUserPrompt,
                        DirectorBeatsGbnf,
                        Mathf.Min(directorTemperature, 0.2f),
                        directorTopP,
                        directorRepeatPenalty,
                        CancellationToken.None,
                        true
                    );

                    DirectorVisualResponse retryVisual = ParseDirectorVisualResponse(retryRawDirectorJson, out bool retryValid);
                    if (retryValid)
                    {
                        visualResponse = retryVisual;
                    }
                }
            }

            ApplyDirectorCommandsToBeats(finalScene.beats, visualResponse);
            return finalScene;
        }

        private string BuildDirectorSystemPrompt()
        {
            if (string.IsNullOrWhiteSpace(_directorInstructText))
            {
                LoadDirectorInstructFile(logStatus: false);
            }

            return !string.IsNullOrWhiteSpace(_directorInstructText)
                ? _directorInstructText
                : BuildFallbackDirectorInstructPrompt();
        }

        private static string BuildFallbackDirectorInstructPrompt()
        {
            return
                "{\n" +
                "  \"role\": \"Visual Director for a 2.5D interactive thriller. Return ONLY a JSON object {\\\"beats\\\": [...]}.\",\n" +
                "  \"requiredRoot\": \"{\\\"beats\\\": [{\\\"beatIndex\\\":0,\\\"headTilt\\\":0.0,\\\"bodyLean\\\":0.0,\\\"shakeIntensity\\\":0.0,\\\"handPose\\\":\\\"idle\\\",\\\"cameraZoom\\\":1.0,\\\"artTags\\\":[\\\"tag1\\\",\\\"tag2\\\",\\\"tag3\\\"]}]}\",\n" +
                "  \"ranges\": {\n" +
                "    \"headTilt\": \"-30..30\",\n" +
                "    \"bodyLean\": \"-20..20\",\n" +
                "    \"shakeIntensity\": \"0.0..1.0\",\n" +
                "    \"handPose\": [\"idle\", \"defensive\", \"crossed\", \"reaching\", \"facepalm\", \"point_camera\", \"hold_sign\"],\n" +
                "    \"cameraZoom\": \"0.8..2.0\",\n" +
                "    \"artTags\": \"exactly 3 short English tags\"\n" +
                "  }\n" +
                "}";
        }

        private static void ApplyDirectorCommandsToBeats(List<SceneBeat> beats, DirectorVisualResponse visualResponse)
        {
            Dictionary<int, DirectorBeatCommand> byIndex = new Dictionary<int, DirectorBeatCommand>();
            List<DirectorBeatCommand> commands = visualResponse?.beatDirections;

            if (commands != null)
            {
                for (int i = 0; i < commands.Count; i++)
                {
                    DirectorBeatCommand cmd = commands[i];
                    if (cmd == null) continue;

                    int key = (cmd.beatIndex >= 0 && cmd.beatIndex < beats.Count && !byIndex.ContainsKey(cmd.beatIndex))
                        ? cmd.beatIndex
                        : i;

                    if (!byIndex.ContainsKey(key))
                    {
                        byIndex[key] = cmd;
                    }
                }
            }

            for (int i = 0; i < beats.Count; i++)
            {
                SceneBeat beat = beats[i];
                if (byIndex.TryGetValue(i, out DirectorBeatCommand cmd) && cmd != null)
                {
                    beat.headTilt = Mathf.Clamp(cmd.headTilt, -30f, 30f);
                    beat.bodyLean = Mathf.Clamp(cmd.bodyLean, -20f, 20f);
                    beat.shakeIntensity = Mathf.Clamp01(cmd.shakeIntensity);
                    beat.handPose = NormalizeHandPose(cmd.handPose);
                    beat.cameraZoom = cmd.cameraZoom > 0.1f ? Mathf.Clamp(cmd.cameraZoom, 0.8f, 2.0f) : 1.25f;
                    beat.artTags = NormalizeArtTags(cmd.artTags, beat);
                }
                else
                {
                    ApplyFallbackVisualDirection(beat);
                }
            }
        }

        private static void ApplyFallbackVisualDirection(SceneBeat beat)
        {
            string emotion = (beat.emotion ?? "neutral").ToLowerInvariant();
            bool hasSpeech = !string.IsNullOrWhiteSpace(beat.dialogueLine);

            switch (emotion)
            {
                case "angry":
                    beat.headTilt = -8f;
                    beat.bodyLean = 12f;
                    beat.shakeIntensity = 0.35f;
                    beat.handPose = "point_camera";
                    beat.cameraZoom = hasSpeech ? 1.6f : 1.35f;
                    break;
                case "scared":
                    beat.headTilt = 10f;
                    beat.bodyLean = -12f;
                    beat.shakeIntensity = 0.55f;
                    beat.handPose = "defensive";
                    beat.cameraZoom = hasSpeech ? 1.65f : 1.2f;
                    break;
                case "sad":
                    beat.headTilt = -14f;
                    beat.bodyLean = -6f;
                    beat.shakeIntensity = 0.1f;
                    beat.handPose = "facepalm";
                    beat.cameraZoom = hasSpeech ? 1.55f : 1.15f;
                    break;
                case "happy":
                    beat.headTilt = 6f;
                    beat.bodyLean = 5f;
                    beat.shakeIntensity = 0f;
                    beat.handPose = "reaching";
                    beat.cameraZoom = hasSpeech ? 1.4f : 1.1f;
                    break;
                default:
                    beat.headTilt = hasSpeech ? 3f : 0f;
                    beat.bodyLean = 0f;
                    beat.shakeIntensity = 0f;
                    beat.handPose = hasSpeech ? "idle" : "crossed";
                    beat.cameraZoom = hasSpeech ? 1.45f : 1.05f;
                    break;
            }

            beat.artTags = BuildFallbackArtTags(beat);
        }

        private static string NormalizeHandPose(string rawPose)
        {
            if (string.IsNullOrWhiteSpace(rawPose)) return "idle";

            return rawPose.Trim().ToLowerInvariant() switch
            {
                "idle" => "idle",
                "defensive" => "defensive",
                "crossed" => "crossed",
                "reaching" => "reaching",
                "facepalm" => "facepalm",
                "point_camera" => "point_camera",
                "hold_sign" => "hold_sign",
                // Алиасы обратной совместимости
                "pointing" => "point_camera",
                "head_hold" => "facepalm",
                _ => "idle"
            };
        }

        private static string[] NormalizeArtTags(string[] rawTags, SceneBeat beat)
        {
            List<string> cleaned = new List<string>(3);
            if (rawTags != null)
            {
                for (int i = 0; i < rawTags.Length && cleaned.Count < 3; i++)
                {
                    string tag = rawTags[i]?.Trim();
                    if (!string.IsNullOrEmpty(tag))
                    {
                        cleaned.Add(tag);
                    }
                }
            }

            if (cleaned.Count < 3)
            {
                string[] fallback = BuildFallbackArtTags(beat);
                for (int i = 0; i < fallback.Length && cleaned.Count < 3; i++)
                {
                    if (!cleaned.Contains(fallback[i]))
                    {
                        cleaned.Add(fallback[i]);
                    }
                }
                while (cleaned.Count < 3)
                {
                    cleaned.Add("thriller scene");
                }
            }

            return cleaned.ToArray();
        }

        private static string[] BuildFallbackArtTags(SceneBeat beat)
        {
            string moodTag = string.IsNullOrWhiteSpace(beat.emotion) ? "tense" : beat.emotion.Trim().ToLowerInvariant();
            string shotTag = !string.IsNullOrWhiteSpace(beat.dialogueLine) ? "medium close-up" : "cinematic wide shot";
            return new[] { "thriller scene", moodTag, shotTag };
        }

        private static string[] CollectUniqueArtTags(SceneDirectorResponse scene)
        {
            if (scene == null || scene.beats == null) return Array.Empty<string>();

            List<string> tags = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < scene.beats.Count; i++)
            {
                string[] beatTags = scene.beats[i]?.artTags;
                if (beatTags == null) continue;

                for (int j = 0; j < beatTags.Length; j++)
                {
                    string tag = beatTags[j]?.Trim();
                    if (!string.IsNullOrEmpty(tag) && seen.Add(tag))
                    {
                        tags.Add(tag);
                    }
                }
            }

            return tags.ToArray();
        }

        private static void SanitizeWriterResponse(WriterResponse response)
        {
            if (response == null || response.beats == null) return;

            for (int i = response.beats.Count - 1; i >= 0; i--)
            {
                WriterBeat beat = response.beats[i];
                if (beat == null)
                {
                    response.beats.RemoveAt(i);
                    continue;
                }

                beat.actionDescription = beat.actionDescription?.Trim() ?? string.Empty;
                beat.speakerName = beat.speakerName?.Trim() ?? string.Empty;
                beat.dialogueLine = TrimSurroundingQuotes(beat.dialogueLine?.Trim() ?? string.Empty);
                beat.emotion = string.IsNullOrWhiteSpace(beat.emotion) ? "neutral" : beat.emotion.Trim().ToLowerInvariant();
                beat.durationTicks = beat.durationTicks <= 0 ? 45 : Mathf.Clamp(beat.durationTicks, 40, 50);

                // Исключаем "Рассказчика" из субтитров: переносим текст в скрытое actionDescription
                if (IsForbiddenNarratorName(beat.speakerName))
                {
                    if (!string.IsNullOrWhiteSpace(beat.dialogueLine))
                    {
                        if (string.IsNullOrWhiteSpace(beat.actionDescription))
                        {
                            beat.actionDescription = beat.dialogueLine;
                        }
                        beat.dialogueLine = string.Empty;
                    }
                    beat.speakerName = string.Empty;
                }

                // Если указана реплика, но пустой говорящий — не выводим безымянного рассказчика, если это не персонаж
                if (string.IsNullOrWhiteSpace(beat.dialogueLine))
                {
                    beat.speakerName = string.Empty;
                }

                // Если в бите совсем пусто — удаляем мусорный бит
                if (string.IsNullOrWhiteSpace(beat.actionDescription) && string.IsNullOrWhiteSpace(beat.dialogueLine))
                {
                    response.beats.RemoveAt(i);
                }
            }
        }

        private static bool IsForbiddenNarratorName(string speaker)
        {
            if (string.IsNullOrWhiteSpace(speaker)) return false;

            string norm = speaker.Trim().ToLowerInvariant();
            return norm == "рассказчик" ||
                   norm == "narrator" ||
                   norm == "автор" ||
                   norm == "система" ||
                   norm == "ведущий";
        }

        private static string TrimSurroundingQuotes(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length < 2) return text;

            if ((text.StartsWith("\"") && text.EndsWith("\"")) ||
                (text.StartsWith("«") && text.EndsWith("»")) ||
                (text.StartsWith("'") && text.EndsWith("'")))
            {
                return text.Substring(1, text.Length - 2).Trim();
            }

            return text;
        }

        #endregion

        #region Очередь и управление паузой для ИИ №3 (Художник)

        public void NotifyImageGenerationStarted()
        {
            _imageGenActiveCount++;
            if (_imageGenActiveCount == 1)
            {
                _imageGenPauseTcs = new TaskCompletionSource<bool>();
            }
        }

        public void NotifyImageGenerationFinished()
        {
            if (_imageGenActiveCount <= 0) return;

            _imageGenActiveCount--;
            if (_imageGenActiveCount == 0)
            {
                _imageGenPauseTcs?.TrySetResult(true);
                OnAfterImageGeneration?.Invoke();
            }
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
            LLMAgent targetAgent,
            string agentRole,
            string systemPrompt,
            string userMessage,
            string gbnfGrammar,
            float targetTemp,
            float targetTopP,
            float targetRepeatPenalty,
            CancellationToken cancellationToken = default,
            bool? overrideUseGbnf = null)
        {
            Interlocked.Increment(ref _activeRequestCount);
            bool lockAcquired = false;
            AIDebugLogger debugLogger = null;
            int debugRequestId = -1;
            System.Diagnostics.Stopwatch stopwatch = null;

            try
            {
                if (_isDisposed || cancellationToken.IsCancellationRequested)
                {
                    return string.Empty;
                }

                if (targetAgent == null)
                {
                    Debug.LogError("[AIAgentDispatcher] Не назначен компонент LLMAgent (writerAgent / directorAgent)!");
                    return string.Empty;
                }

                CancellationTokenSource linkedCts;
                try
                {
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
                }
                catch (ObjectDisposedException)
                {
                    return string.Empty;
                }

                using (linkedCts)
                {
                    await _executionLock.WaitAsync(linkedCts.Token);
                    lockAcquired = true;

                    if (_isDisposed || linkedCts.IsCancellationRequested)
                    {
                        return string.Empty;
                    }

                    TaskCompletionSource<bool> pauseTcs = _imageGenPauseTcs;
                    if (pauseLlmDuringImageGeneration && _isGeneratingImages && pauseTcs != null)
                    {
                        TaskCompletionSource<bool> cancelWaiter =
                            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        using (linkedCts.Token.Register(() => cancelWaiter.TrySetCanceled()))
                        {
                            Task completed = await Task.WhenAny(pauseTcs.Task, cancelWaiter.Task);
                            await completed;
                        }
                    }

                    if (_isDisposed || linkedCts.IsCancellationRequested || targetAgent == null)
                    {
                        return string.Empty;
                    }

                    // Не накапливаем внутреннюю историю LLMAgent между независимыми вызовами:
                    // каждый вызов (Writer, Director, RealityJudge, Lookahead) получает чистый старт.
                    bool applyGrammar = overrideUseGbnf ?? useGbnfGrammar;
                    targetAgent.systemPrompt = systemPrompt;
                    targetAgent.grammar = (applyGrammar && !string.IsNullOrEmpty(gbnfGrammar)) ? gbnfGrammar : string.Empty;
                    ApplySamplingOverrides(targetAgent, targetTemp, targetTopP, targetRepeatPenalty);

                    await targetAgent.ClearHistory();

                    if (_isDisposed || linkedCts.IsCancellationRequested || targetAgent == null)
                    {
                        return string.Empty;
                    }

                    debugLogger = AIDebugLogger.Instance;
                    if (debugLogger != null)
                    {
                        debugRequestId = debugLogger.BeginRequest(agentRole, targetAgent.name, systemPrompt, userMessage);
                    }
                    stopwatch = System.Diagnostics.Stopwatch.StartNew();

                    string result = await targetAgent.Chat(userMessage, null, null, addToHistory: false);

                    stopwatch.Stop();
                    if (debugLogger != null && debugRequestId > 0)
                    {
                        debugLogger.CompleteRequest(debugRequestId, result, stopwatch.Elapsed.TotalSeconds);
                    }

                    if (logRawResponses)
                    {
                        Debug.Log($"[AIAgentDispatcher] Raw Output ({agentRole} | {targetAgent.name}):\n{result}");
                    }

                    return result;
                }
            }
            catch (OperationCanceledException)
            {
                if (debugLogger != null && debugRequestId > 0)
                {
                    double elapsed = stopwatch != null ? stopwatch.Elapsed.TotalSeconds : 0d;
                    debugLogger.CompleteRequest(debugRequestId, string.Empty, elapsed, "OperationCanceledException");
                }
                return string.Empty;
            }
            catch (ObjectDisposedException)
            {
                if (debugLogger != null && debugRequestId > 0)
                {
                    double elapsed = stopwatch != null ? stopwatch.Elapsed.TotalSeconds : 0d;
                    debugLogger.CompleteRequest(debugRequestId, string.Empty, elapsed, "ObjectDisposedException");
                }
                return string.Empty;
            }
            catch (Exception ex)
            {
                if (debugLogger != null && debugRequestId > 0)
                {
                    double elapsed = stopwatch != null ? stopwatch.Elapsed.TotalSeconds : 0d;
                    debugLogger.CompleteRequest(debugRequestId, string.Empty, elapsed, ex.Message);
                }

                if (_isDisposed || cancellationToken.IsCancellationRequested || IsExpectedShutdownException(ex))
                {
                    return string.Empty;
                }

                string agentName = targetAgent != null ? targetAgent.name : "null";
                Debug.LogError($"[AIAgentDispatcher] Ошибка инференса LLM ({agentName}): {ex.Message}");
                return string.Empty;
            }
            finally
            {
                if (lockAcquired)
                {
                    try
                    {
                        _executionLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                if (Interlocked.Decrement(ref _activeRequestCount) == 0 && _isDisposed)
                {
                    TryDisposeSyncPrimitives();
                }
            }
        }

        private static bool IsExpectedShutdownException(Exception ex)
        {
            while (ex != null)
            {
                if (ex is ObjectDisposedException || ex is OperationCanceledException)
                {
                    return true;
                }

                if (ex is AggregateException agg)
                {
                    foreach (Exception inner in agg.Flatten().InnerExceptions)
                    {
                        if (IsExpectedShutdownException(inner))
                        {
                            return true;
                        }
                    }
                    return false;
                }

                ex = ex.InnerException;
            }

            return false;
        }

        #endregion

        #region Проверка на зацикливание текста

        private static bool IsTextLooping(WriterResponse response, string playerAction)
        {
            if (response == null || response.beats == null || response.beats.Count == 0)
            {
                return false;
            }

            string actionNorm = NormalizeForComparison(playerAction);
            string leftNorm = NormalizeForComparison(response.choiceLeft?.text);
            string rightNorm = NormalizeForComparison(response.choiceRight?.text);

            StringBuilder combinedSceneText = new StringBuilder();
            for (int i = 0; i < response.beats.Count; i++)
            {
                WriterBeat beat = response.beats[i];
                if (beat == null) continue;

                string lineNorm = NormalizeForComparison(beat.dialogueLine);
                string descNorm = NormalizeForComparison(beat.actionDescription);

                if (!string.IsNullOrEmpty(lineNorm) && IsNearDuplicate(lineNorm, actionNorm)) return true;
                if (!string.IsNullOrEmpty(descNorm) && IsNearDuplicate(descNorm, actionNorm)) return true;

                if (!string.IsNullOrEmpty(lineNorm)) combinedSceneText.Append(lineNorm).Append(' ');
                if (!string.IsNullOrEmpty(descNorm)) combinedSceneText.Append(descNorm).Append(' ');
            }

            string sceneNorm = combinedSceneText.ToString().Trim();

            if (!string.IsNullOrEmpty(leftNorm) &&
                (IsNearDuplicate(leftNorm, sceneNorm) || IsNearDuplicate(leftNorm, actionNorm)))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(rightNorm) &&
                (IsNearDuplicate(rightNorm, sceneNorm) || IsNearDuplicate(rightNorm, actionNorm)))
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

        private DirectorVisualResponse ParseDirectorVisualResponse(string rawOutput, out bool isValidBeatsObject)
        {
            isValidBeatsObject = false;
            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                return null;
            }

            string stripped = StripThinkAndCodeFences(rawOutput);
            if (string.IsNullOrWhiteSpace(stripped) || stripped.TrimStart().StartsWith("["))
            {
                // Жёстко отсекаем сырые списки [] / [0] / [{...}] без корневого объекта {"beats": ...}
                return null;
            }

            string cleanedJson = CleanMarkdownJson(rawOutput);
            if (string.IsNullOrWhiteSpace(cleanedJson))
            {
                Debug.LogWarning($"[AIAgentDispatcher] Director: в ответе модели не найден валидный JSON-объект {{\"beats\": [...]}}.\nСырой ответ: {rawOutput}");
                return null;
            }

            try
            {
                DirectorBeatsEnvelope envelope = JsonUtility.FromJson<DirectorBeatsEnvelope>(cleanedJson);
                if (envelope != null && envelope.beats != null && envelope.beats.Count > 0)
                {
                    isValidBeatsObject = true;
                    return new DirectorVisualResponse { beatDirections = envelope.beats };
                }

                // Совместимость со старым полем beatDirections, если кто-то вернул его вручную
                DirectorVisualResponse legacy = JsonUtility.FromJson<DirectorVisualResponse>(cleanedJson);
                if (legacy != null && legacy.beatDirections != null && legacy.beatDirections.Count > 0)
                {
                    isValidBeatsObject = true;
                    return legacy;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AIAgentDispatcher] Director: ошибка парсинга JSON {{\"beats\": [...]}}: {ex.Message}\nОчищенный текст: {cleanedJson}");
            }

            return null;
        }

        private T ParseJsonSafe<T>(string rawOutput) where T : new()
        {
            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                return new T();
            }

            string cleanedJson = CleanMarkdownJson(rawOutput);
            if (string.IsNullOrWhiteSpace(cleanedJson))
            {
                Debug.LogWarning($"[AIAgentDispatcher] В ответе модели не найден валидный JSON-объект.\nСырой ответ: {rawOutput}");
                return new T();
            }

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

        private static string StripThinkAndCodeFences(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            // 1. Вырезаем блоки размышлений <think>...</think> (включая оборванный префикс до </think> или незакрытый <think>)
            string trimmed = Regex.Replace(text, @"<think\b[^>]*>[\s\S]*?</think>", string.Empty, RegexOptions.IgnoreCase);
            trimmed = Regex.Replace(trimmed, @"^[\s\S]*?</think>", string.Empty, RegexOptions.IgnoreCase);
            trimmed = Regex.Replace(trimmed, @"<think\b[^>]*>[\s\S]*$", string.Empty, RegexOptions.IgnoreCase);

            // 2. Убираем markdown-обёртку кода (```json ... ```)
            return Regex.Replace(trimmed, @"```(?:json)?", string.Empty, RegexOptions.IgnoreCase).Trim();
        }

        private string CleanMarkdownJson(string text)
        {
            string trimmed = StripThinkAndCodeFences(text);
            if (string.IsNullOrWhiteSpace(trimmed)) return string.Empty;

            // 3. Ищем первую открывающую { и соответствующую (или последнюю) закрывающую }, игнорируя [0] и текст до/после объекта
            int startIndex = trimmed.IndexOf('{');
            if (startIndex < 0) return string.Empty;

            int endIndex = FindMatchingJsonObjectEnd(trimmed, startIndex);
            if (endIndex <= startIndex)
            {
                endIndex = trimmed.LastIndexOf('}');
            }

            if (endIndex > startIndex)
            {
                return trimmed.Substring(startIndex, endIndex - startIndex + 1).Trim();
            }

            return string.Empty;
        }

        private static int FindMatchingJsonObjectEnd(string text, int startIndex)
        {
            int depth = 0;
            bool inString = false;
            bool isEscaped = false;

            for (int i = startIndex; i < text.Length; i++)
            {
                char c = text[i];

                if (inString)
                {
                    if (isEscaped)
                    {
                        isEscaped = false;
                    }
                    else if (c == '\\')
                    {
                        isEscaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        #endregion
    }
}