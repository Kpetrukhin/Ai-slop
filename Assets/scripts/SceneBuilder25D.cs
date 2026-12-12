using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GameAI.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace GameAI.Scene25D
{
    #region Модели JSON для Qwen 2.5 3B

    [Serializable]
    public class PropPlacementData
    {
        public string assetId;
        public float posX;
        public float posZ;
        public float scaleMultiplier = 1f;
        public string placeholderColor;
    }

    [Serializable]
    public class MissingAssetRequest
    {
        public string assetId;
        public string category = AssetCategory.Prop; // "floor", "wall", "prop"
        public string imagePrompt;
        public List<string> tags = new List<string>();
        public float defaultScale;
        public string placeholderColor;
    }

    [Serializable]
    public class SceneLayoutResponse
    {
        public string floorId;
        public string floorPlaceholderColor;
        public string wallId;
        public string wallPlaceholderColor;
        public List<PropPlacementData> props = new List<PropPlacementData>();
        public List<MissingAssetRequest> missingAssetsToGenerate = new List<MissingAssetRequest>();
    }

    #endregion

    public enum GraphicsDetailLevel
    {
        Minimum_3Layers = 0,
        Ultra_7Layers = 1
    }

    /// <summary>
    /// Сборщик 2.5D-сцены из JSON-схемы Qwen 2.5 3B.
    /// Проверяет наличие floor/wall/props в AssetCatalogManager, заказывает недостающие ассеты
    /// в очередь локального генератора изображений (Z-Image-Turbo), чистит фон через ChromaKeyProcessor
    /// и автоматически спавнит готовые объекты по осям X и Z.
    /// </summary>
    public class SceneBuilder25D : MonoBehaviour
    {
        public enum ZImagePayloadMode
        {
            SimplePromptJson,
            Automatic1111SdApi
        }

        public static class Scene25DGrammars
        {
            public const string SceneLayoutGbnf = @"
root ::= ""{"" ws
  ""\""floorId\"":"" ws string "","" ws
  ""\""floorPlaceholderColor\"":"" ws hexcolor "","" ws
  ""\""wallId\"":"" ws string "","" ws
  ""\""wallPlaceholderColor\"":"" ws hexcolor "","" ws
  ""\""props\"":"" ws proplist "","" ws
  ""\""missingAssetsToGenerate\"":"" ws missinglist ws
""}""

proplist ::= ""["" ws (propobj ("","" ws propobj)*)? ws ""]""
propobj ::= ""{"" ws
  ""\""assetId\"":"" ws string "","" ws
  ""\""posX\"":"" ws number "","" ws
  ""\""posZ\"":"" ws number "","" ws
  ""\""scaleMultiplier\"":"" ws number "","" ws
  ""\""placeholderColor\"":"" ws hexcolor ws
""}""

missinglist ::= ""["" ws (missingobj ("","" ws missingobj)*)? ws ""]""
missingobj ::= ""{"" ws
  ""\""assetId\"":"" ws string "","" ws
  ""\""category\"":"" ws catenum "","" ws
  ""\""imagePrompt\"":"" ws string "","" ws
  ""\""tags\"":"" ws stringlist "","" ws
  ""\""placeholderColor\"":"" ws hexcolor ws
""}""

catenum ::= ""\""floor\"""" | ""\""wall\"""" | ""\""prop\""""
hexcolor ::= ""\""#"" [0-9a-fA-F]{6} ""\""""
stringlist ::= ""["" ws (string ("","" ws string)*)? ws ""]""
string ::= ""\"""" ([^""\\\x7F\x00-\x1F] | ""\\"" ([""\\/bfnrt] | ""u"" [0-9a-fA-F]{4}))* ""\""""
number ::= ""-""? ([0-9] | [1-9] [0-9]*) (""."" [0-9]+)?
ws ::= [ \t\n\r]*";
        }

        [Header("Core References")]
        [SerializeField] private AssetCatalogManager catalogManager;
        [SerializeField] private LocalImageGenerator localImageGenerator;

        [Header("Scene Anchors (Auto-Created in Awake)")]
        [SerializeField] private Transform floorAnchor;
        [SerializeField] private Transform wallAnchor;
        [SerializeField] private Transform propsContainer;

        [Header("Graphics Detail & Layering")]
        [SerializeField] private GraphicsDetailLevel detailLevel = GraphicsDetailLevel.Ultra_7Layers;
        [SerializeField, Min(1)] private int minimumModeMaxProps = 2;
        [SerializeField] private Vector2 foregroundLayerBoundsZ = new Vector2(-4f, -1f);
        [SerializeField] private bool createAmbientParticlesInUltra = true;
        [Tooltip("Опциональные объекты с частицами, активные только в режиме Ultra_7Layers.")]
        [SerializeField] private GameObject[] ultraOnlyParticleObjects;

        [Header("2.5D Layout Settings (X & Z Plane)")]
        [SerializeField] private Vector2 floorWorldSize = new Vector2(16f, 10f);
        [SerializeField] private float wallPosZ = 5f;
        [SerializeField] private bool overrideLegacyRoomSizeWithCompact = true;
        [SerializeField] private bool stretchWallToFloorWidth = true;
        [SerializeField] private float spriteTiltAngle = 20f;
        [SerializeField] private Vector2 propBoundsX = new Vector2(-7f, 7f);
        [SerializeField] private Vector2 propBoundsZ = new Vector2(-3.5f, 4f);
        [SerializeField] private bool addBoxCollidersToProps = true;

        [Header("URP Rendering")]
        [Tooltip("Опциональный URP-материал для пола (иначе создаётся URP Lit/Unlit автоматически).")]
        [SerializeField] private Material floorMaterialOverride;
        [Tooltip("Опциональный URP Sprite-Lit/Unlit материал для стен и пропсов.")]
        [SerializeField] private Material spriteMaterialOverride;

        [Header("Z-Image-Turbo Local Generator")]
        [SerializeField] private bool preferLocalCliGenerator = true;
        [SerializeField] private string zImageEndpoint = "http://127.0.0.1:7860/sdapi/v1/txt2img";
        [SerializeField] private ZImagePayloadMode payloadMode = ZImagePayloadMode.Automatic1111SdApi;
        [SerializeField] private int generatedImageSize = 256;
        [SerializeField, Range(1, 20)] private int inferenceSteps = 4;
        [SerializeField] private bool overrideLegacy512WithFast256 = true;
        [SerializeField, Range(1, 5)] private int maxGeneratedImagesPerScene = 3;
        [SerializeField] private float requestTimeoutSeconds = 90f;
        [SerializeField] private bool autoQueueUnlistedMissingAssets = true;
        [SerializeField] private bool requestLayoutFromLlmWhenMissing = true;

        [Header("Chroma Key Settings")]
        [SerializeField, Range(0.01f, 0.5f)] private float chromaTolerance = 0.12f;
        [SerializeField, Range(0.005f, 0.25f)] private float chromaSoftness = 0.06f;

        /// <summary>
        /// Опциональный внешний делегат генерации PNG-байтов (для кастомного Python/IPC моста вместо HTTP).
        /// </summary>
        public Func<MissingAssetRequest, CancellationToken, Task<byte[]>> CustomImageGeneratorAsync { get; set; }

        public GraphicsDetailLevel DetailLevel
        {
            get => detailLevel;
            set => SetDetailLevel(value, rebuildCurrentScene: false);
        }

        public event Action<SceneLayoutResponse> OnSceneLayoutApplied;
        public event Action<AssetCatalogEntry> OnMissingAssetGeneratedAndSpawned;

        private class PendingPropInstance
        {
            public PropPlacementData placement;
            public GameObject gameObject;
            public SpriteRenderer renderer;
            public BoxCollider collider;
            public bool isForegroundLayer;
        }

        private MeshRenderer _floorRenderer;
        private Material _runtimeFloorMaterial;
        private SpriteRenderer _wallRenderer;
        private Transform _propsRoot;
        private ParticleSystem _ambientParticles;
        private Material _runtimeParticleMaterial;
        private Texture2D _runtimeParticleTexture;
        private Texture2D _placeholderTexture;
        private Sprite _placeholderSprite;
        private SceneLayoutResponse _lastAppliedLayout;
        private int _spawnedPropsThisScene;
        private int _queuedGenerationsThisScene;

        private string _pendingFloorId;
        private string _pendingWallId;
        private readonly Dictionary<string, List<PendingPropInstance>> _pendingPropsByAssetId =
            new Dictionary<string, List<PendingPropInstance>>(StringComparer.OrdinalIgnoreCase);

        private readonly Queue<MissingAssetRequest> _generationQueue = new Queue<MissingAssetRequest>();
        private readonly HashSet<string> _queuedOrActiveAssetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _generationQueueLock = new SemaphoreSlim(1, 1);
        private string _currentlyGeneratingAssetId;
        private bool _isProcessingQueue;
        private volatile bool _isDestroyed;
        private int _activeAsyncOperations;
        private int _lifetimeCtsDisposed;
        private CancellationTokenSource _lifetimeCts;
        private CancellationTokenSource _sceneDirectorBuildCts;

        private void Awake()
        {
            _isDestroyed = false;
            _lifetimeCtsDisposed = 0;
            _lifetimeCts = new CancellationTokenSource();

            ApplyLegacyFastSettingsIfNeeded();

            if (catalogManager == null)
            {
                catalogManager = FindFirstObjectByType<AssetCatalogManager>();
            }
            if (localImageGenerator == null)
            {
                localImageGenerator = FindFirstObjectByType<LocalImageGenerator>();
            }

            EnsureAnchors();
            EnsureSceneHierarchy();
            ApplyGraphicsDetailEffects();
        }

        private void ApplyLegacyFastSettingsIfNeeded()
        {
            if (overrideLegacy512WithFast256)
            {
                if (generatedImageSize == 512)
                {
                    generatedImageSize = 256;
                }

                if (inferenceSteps == 6)
                {
                    inferenceSteps = 4;
                }
            }

            if (overrideLegacyRoomSizeWithCompact)
            {
                if (Mathf.Approximately(floorWorldSize.x, 24f) && Mathf.Approximately(floorWorldSize.y, 14f))
                {
                    floorWorldSize = new Vector2(16f, 10f);
                }

                if (Mathf.Approximately(wallPosZ, 8f))
                {
                    wallPosZ = 5f;
                }

                if (Mathf.Approximately(propBoundsX.x, -10f) && Mathf.Approximately(propBoundsX.y, 10f))
                {
                    propBoundsX = new Vector2(-7f, 7f);
                }

                if (Mathf.Approximately(propBoundsZ.x, -4.5f) && Mathf.Approximately(propBoundsZ.y, 5.5f))
                {
                    propBoundsZ = new Vector2(-3.5f, 4f);
                }
            }
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
            Thread.MemoryBarrier();
            _generationQueue.Clear();
            _queuedOrActiveAssetIds.Clear();

            // Сначала отменяем активные CTS до освобождения ресурсов/семафоров в дочерних вызовах
            CancelCts(_sceneDirectorBuildCts);
            CancelCts(_lifetimeCts);
            TryDisposeLifetimeCts();

            if (_runtimeFloorMaterial != null)
            {
                Destroy(_runtimeFloorMaterial);
            }

            if (_runtimeParticleMaterial != null)
            {
                Destroy(_runtimeParticleMaterial);
            }

            if (_runtimeParticleTexture != null)
            {
                Destroy(_runtimeParticleTexture);
            }

            if (_placeholderSprite != null)
            {
                Destroy(_placeholderSprite);
            }

            if (_placeholderTexture != null)
            {
                Destroy(_placeholderTexture);
            }
        }

        /// <summary>
        /// Переключает качество детализации сцены (Minimum_3Layers / Ultra_7Layers) и при необходимости перестраивает текущую сцену.
        /// </summary>
        public void SetDetailLevel(GraphicsDetailLevel newLevel, bool rebuildCurrentScene = true)
        {
            detailLevel = newLevel;
            ApplyGraphicsDetailEffects();

            if (rebuildCurrentScene && _lastAppliedLayout != null)
            {
                BuildScene(_lastAppliedLayout);
            }
        }

        /// <summary>
        /// Возвращает компактный блок системного промпта для Qwen 2.5 3B со списком ассетов из каталога.
        /// </summary>
        public string BuildScenePromptContext()
        {
            string catalogSummary = catalogManager != null
                ? catalogManager.GetCatalogSummaryForPrompt()
                : "[AVAILABLE_ASSETS]: (catalog unavailable)";

            float effectiveWallZ = wallAnchor != null ? wallAnchor.localPosition.z : wallPosZ;
            float minPromptZ = detailLevel == GraphicsDetailLevel.Minimum_3Layers
                ? Mathf.Max(0f, propBoundsZ.x)
                : Mathf.Min(propBoundsZ.x, foregroundLayerBoundsZ.x);

            string detailHint = detailLevel == GraphicsDetailLevel.Minimum_3Layers
                ? $"[DETAIL_LEVEL]: Minimum_3Layers (spawn only floor, back wall, and up to {Mathf.Max(1, minimumModeMaxProps)} key props at posZ >= 0; NO foreground Z < 0 props; NO particles)."
                : $"[DETAIL_LEVEL]: Ultra_7Layers (spawn all props including foreground framing layer at posZ in [{foregroundLayerBoundsZ.x:0.#}, {foregroundLayerBoundsZ.y:0.#}] in front of player).";

            return $"{catalogSummary}\n" +
                   $"[SCENE_BOUNDS]: posX in [{propBoundsX.x:0.#}, {propBoundsX.y:0.#}], posZ in [{minPromptZ:0.#}, {propBoundsZ.y:0.#}], wallZ={effectiveWallZ:0.#}.\n" +
                   detailHint;
        }

        /// <summary>
        /// Принимает JSON от Qwen 2.5 3B, расставляет готовые ассеты из каталога и ставит недостающие в очередь генерации.
        /// </summary>
        public void BuildSceneFromJson(string qwenJson)
        {
            if (string.IsNullOrWhiteSpace(qwenJson))
            {
                Debug.LogWarning("[SceneBuilder25D] Получен пустой JSON от Qwen.");
                return;
            }

            SceneLayoutResponse layout = ParseLayoutJsonSafe(qwenJson);
            if (layout == null)
            {
                Debug.LogWarning("[SceneBuilder25D] Не удалось распарсить JSON локации.");
                return;
            }

            BuildScene(layout);
        }

        /// <summary>
        /// Запускает сборку 2.5D-сцены из SceneDirectorResponse при старте новой сцены в SceneLoopManager.
        /// Использует готовую JSON-схему, запрос раскладки через AIAgentDispatcher или безопасный fallback по каталогу.
        /// </summary>
        public void BuildSceneFromDirector(SceneDirectorResponse scene, string storyContext = null)
        {
            if (scene == null || _isDestroyed) return;

            if (catalogManager == null)
            {
                catalogManager = FindFirstObjectByType<AssetCatalogManager>();
            }
            if (localImageGenerator == null)
            {
                localImageGenerator = FindFirstObjectByType<LocalImageGenerator>();
            }

            if (catalogManager == null)
            {
                Debug.LogWarning("[SceneBuilder25D] AssetCatalogManager не найден — сборка 2.5D-сцены пропущена.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(scene.sceneLayoutJson))
            {
                SceneLayoutResponse directLayout = ParseLayoutJsonSafe(scene.sceneLayoutJson);
                if (HasAnyLayoutData(directLayout))
                {
                    BuildScene(directLayout);
                    return;
                }
            }

            CancelCts(_sceneDirectorBuildCts);
            _sceneDirectorBuildCts = null;

            if (_isDestroyed) return;

            if (_lifetimeCts == null)
            {
                _lifetimeCtsDisposed = 0;
                _lifetimeCts = new CancellationTokenSource();
            }

            try
            {
                CancellationTokenSource buildCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
                _sceneDirectorBuildCts = buildCts;
                _ = BuildSceneFromDirectorAsync(scene, storyContext, buildCts);
            }
            catch (ObjectDisposedException)
            {
                // Объект уже уничтожается при выходе из Play Mode
            }
        }

        /// <summary>
        /// Собирает 2.5D-сцену из распарсенной схемы SceneLayoutResponse.
        /// </summary>
        public void BuildScene(SceneLayoutResponse layout)
        {
            if (layout == null || _isDestroyed) return;

            _lastAppliedLayout = layout;

            if (catalogManager == null)
            {
                catalogManager = FindFirstObjectByType<AssetCatalogManager>();
            }
            if (localImageGenerator == null)
            {
                localImageGenerator = FindFirstObjectByType<LocalImageGenerator>();
            }
            if (catalogManager == null) return;

            EnsureSceneHierarchy();
            ClearDynamicPropsAndPending();
            ApplyGraphicsDetailEffects();

            List<PropPlacementData> selectedProps = SelectPropsForDetailLevel(layout.props);
            HashSet<string> activeAssetIds = CollectRequiredAssetIds(layout.floorId, layout.wallId, selectedProps);

            // 1. Индексируем явно заказанные недостающие ассеты из missingAssetsToGenerate (без немедленного запуска, чтобы соблюсти приоритет и лимит)
            Dictionary<string, MissingAssetRequest> missingLookup =
                new Dictionary<string, MissingAssetRequest>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> reusedByTagLookup =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (layout.missingAssetsToGenerate != null)
            {
                for (int i = 0; i < layout.missingAssetsToGenerate.Count; i++)
                {
                    MissingAssetRequest req = layout.missingAssetsToGenerate[i];
                    if (req == null || string.IsNullOrWhiteSpace(req.assetId)) continue;

                    req.assetId = req.assetId.Trim();
                    req.category = AssetCategory.Normalize(req.category);

                    // В режиме Minimum_3Layers не тратим время на генерацию отфильтрованных пропсов/частиц
                    if (detailLevel == GraphicsDetailLevel.Minimum_3Layers && !activeAssetIds.Contains(req.assetId))
                    {
                        continue;
                    }

                    if (catalogManager.HasAsset(req.assetId)) continue;

                    if (catalogManager.TryFindSimilarAssetForPrompt(
                            req.category,
                            req.imagePrompt ?? req.assetId.Replace('_', ' '),
                            req.tags,
                            out AssetCatalogEntry similar))
                    {
                        reusedByTagLookup[req.assetId] = similar.assetId;
                        continue;
                    }

                    if (!missingLookup.ContainsKey(req.assetId))
                    {
                        missingLookup[req.assetId] = req;
                    }
                }
            }

            // 2. Пол (floorId) — сразу ставим цветную заглушку, если текстуры ещё нет
            if (!string.IsNullOrWhiteSpace(layout.floorId))
            {
                string floorId = layout.floorId.Trim();
                if (catalogManager.HasAsset(floorId))
                {
                    ApplyFloorAsset(floorId);
                }
                else if (TryResolveSimilarAssetId(floorId, AssetCategory.Floor, reusedByTagLookup, out string matchedFloorId))
                {
                    ApplyFloorAsset(matchedFloorId);
                }
                else
                {
                    missingLookup.TryGetValue(floorId, out MissingAssetRequest floorReq);
                    Color floorColor = ResolvePlaceholderColor(
                        layout.floorPlaceholderColor,
                        floorReq?.placeholderColor,
                        floorId,
                        AssetCategory.Floor
                    );
                    ApplyFloorPlaceholder(floorId, floorColor);

                    _pendingFloorId = floorId;
                    TryQueueMissingAsset(floorId, AssetCategory.Floor, missingLookup);
                }
            }

            // 3. Задняя стена (wallId) — сразу ставим цветную заглушку, если текстуры ещё нет
            if (!string.IsNullOrWhiteSpace(layout.wallId))
            {
                string wallId = layout.wallId.Trim();
                if (catalogManager.HasAsset(wallId))
                {
                    ApplyWallAsset(wallId);
                }
                else if (TryResolveSimilarAssetId(wallId, AssetCategory.Wall, reusedByTagLookup, out string matchedWallId))
                {
                    ApplyWallAsset(matchedWallId);
                }
                else
                {
                    missingLookup.TryGetValue(wallId, out MissingAssetRequest wallReq);
                    Color wallColor = ResolvePlaceholderColor(
                        layout.wallPlaceholderColor,
                        wallReq?.placeholderColor,
                        wallId,
                        AssetCategory.Wall
                    );
                    ApplyWallPlaceholder(wallId, wallColor);

                    _pendingWallId = wallId;
                    TryQueueMissingAsset(wallId, AssetCategory.Wall, missingLookup);
                }
            }

            // 4. Пропсы (props) на плоскости X и Z с цветными заглушками и лимитом фоновой генерации
            for (int i = 0; i < selectedProps.Count; i++)
            {
                PropPlacementData prop = selectedProps[i];
                if (prop == null || string.IsNullOrWhiteSpace(prop.assetId)) continue;

                prop.assetId = prop.assetId.Trim();
                if (catalogManager.HasAsset(prop.assetId))
                {
                    SpawnProp(prop);
                }
                else if (TryResolveSimilarAssetId(prop.assetId, AssetCategory.Prop, reusedByTagLookup, out string matchedPropId))
                {
                    SpawnProp(new PropPlacementData
                    {
                        assetId = matchedPropId,
                        posX = prop.posX,
                        posZ = prop.posZ,
                        scaleMultiplier = prop.scaleMultiplier,
                        placeholderColor = prop.placeholderColor
                    });
                }
                else
                {
                    missingLookup.TryGetValue(prop.assetId, out MissingAssetRequest propReq);
                    Color propColor = ResolvePlaceholderColor(
                        prop.placeholderColor,
                        propReq?.placeholderColor,
                        prop.assetId,
                        AssetCategory.Prop
                    );
                    float propDefaultScale = propReq != null && propReq.defaultScale > 0.05f
                        ? propReq.defaultScale
                        : AssetCatalogManager.GetFallbackScale(AssetCategory.Prop);

                    PendingPropInstance placeholder = SpawnPropPlaceholder(prop, propColor, propDefaultScale);
                    if (placeholder != null)
                    {
                        if (!_pendingPropsByAssetId.TryGetValue(prop.assetId, out List<PendingPropInstance> list))
                        {
                            list = new List<PendingPropInstance>();
                            _pendingPropsByAssetId[prop.assetId] = list;
                        }
                        list.Add(placeholder);
                    }

                    TryQueueMissingAsset(prop.assetId, AssetCategory.Prop, missingLookup);
                }
            }

            OnSceneLayoutApplied?.Invoke(layout);

            if (!_isDestroyed && _generationQueue.Count > 0 && !_isProcessingQueue)
            {
                CancellationToken queueToken;
                try
                {
                    queueToken = _lifetimeCts != null ? _lifetimeCts.Token : CancellationToken.None;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (!queueToken.IsCancellationRequested)
                {
                    _ = ProcessGenerationQueueAsync(queueToken);
                }
            }
        }

        private async Task BuildSceneFromDirectorAsync(
            SceneDirectorResponse scene,
            string storyContext,
            CancellationTokenSource buildCts)
        {
            Interlocked.Increment(ref _activeAsyncOperations);
            CancellationToken token = buildCts != null ? buildCts.Token : CancellationToken.None;

            try
            {
                if (_isDestroyed || token.IsCancellationRequested) return;

                if (requestLayoutFromLlmWhenMissing && AIAgentDispatcher.Instance != null)
                {
                    string sceneSummary = BuildDirectorSceneSummary(scene, storyContext);
                    string promptContext = BuildScenePromptContext();

                    string rawLayoutJson = await AIAgentDispatcher.Instance.RequestSceneLayoutJsonAsync(
                        sceneSummary,
                        promptContext,
                        Scene25DGrammars.SceneLayoutGbnf,
                        token
                    );

                    if (_isDestroyed || token.IsCancellationRequested) return;

                    SceneLayoutResponse llmLayout = ParseLayoutJsonSafe(rawLayoutJson);
                    if (HasAnyLayoutData(llmLayout))
                    {
                        scene.sceneLayoutJson = rawLayoutJson;
                        BuildScene(llmLayout);
                        return;
                    }
                }

                if (_isDestroyed || token.IsCancellationRequested) return;

                SceneLayoutResponse fallbackLayout = BuildFallbackLayoutFromDirector(scene);
                if (HasAnyLayoutData(fallbackLayout))
                {
                    BuildScene(fallbackLayout);
                }
            }
            catch (OperationCanceledException)
            {
                // Сцена сменилась или Play Mode остановлен — игнорируем устаревший результат
            }
            catch (ObjectDisposedException)
            {
                // Семафор/токен уже освобождён при выходе из Play Mode
            }
            catch (Exception ex)
            {
                if (!_isDestroyed && !token.IsCancellationRequested && !IsExpectedShutdownException(ex))
                {
                    Debug.LogWarning($"[SceneBuilder25D] Ошибка сборки сцены из SceneDirectorResponse: {ex.Message}");
                }
            }
            finally
            {
                if (ReferenceEquals(_sceneDirectorBuildCts, buildCts))
                {
                    _sceneDirectorBuildCts = null;
                }

                try
                {
                    buildCts?.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }

                if (Interlocked.Decrement(ref _activeAsyncOperations) == 0 && _isDestroyed)
                {
                    TryDisposeLifetimeCts();
                }
            }
        }

        private SceneLayoutResponse BuildFallbackLayoutFromDirector(SceneDirectorResponse scene)
        {
            SceneLayoutResponse layout = new SceneLayoutResponse();
            if (scene == null || catalogManager == null) return layout;

            List<string> queryTags = new List<string>();
            if (scene.beats != null)
            {
                for (int i = 0; i < scene.beats.Count; i++)
                {
                    SceneBeat beat = scene.beats[i];
                    if (beat == null) continue;

                    if (beat.artTags != null)
                    {
                        for (int j = 0; j < beat.artTags.Length; j++)
                        {
                            if (!string.IsNullOrWhiteSpace(beat.artTags[j]))
                            {
                                queryTags.Add(beat.artTags[j]);
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(beat.actionDescription))
                    {
                        queryTags.AddRange(AssetCatalogManager.ExtractTagsFromText(beat.actionDescription));
                    }
                }
            }

            if (queryTags.Count > 0)
            {
                if (catalogManager.TryFindSimilarAssetByTags(AssetCategory.Floor, queryTags, out AssetCatalogEntry floorEntry, 0.15f))
                {
                    layout.floorId = floorEntry.assetId;
                }
                if (catalogManager.TryFindSimilarAssetByTags(AssetCategory.Wall, queryTags, out AssetCatalogEntry wallEntry, 0.15f))
                {
                    layout.wallId = wallEntry.assetId;
                }
            }

            return layout;
        }

        private static string BuildDirectorSceneSummary(SceneDirectorResponse scene, string storyContext)
        {
            StringBuilder sb = new StringBuilder(384);
            if (!string.IsNullOrWhiteSpace(storyContext))
            {
                sb.AppendLine(storyContext.Trim());
            }

            if (scene?.beats != null)
            {
                for (int i = 0; i < scene.beats.Count; i++)
                {
                    SceneBeat beat = scene.beats[i];
                    if (beat == null) continue;

                    if (!string.IsNullOrWhiteSpace(beat.actionDescription))
                    {
                        sb.Append("- ").AppendLine(beat.actionDescription.Trim());
                    }
                    if (beat.artTags != null && beat.artTags.Length > 0)
                    {
                        sb.Append("  tags: ").AppendLine(string.Join(", ", beat.artTags));
                    }
                }
            }

            return sb.ToString().Trim();
        }

        private static bool HasAnyLayoutData(SceneLayoutResponse layout)
        {
            if (layout == null) return false;
            return !string.IsNullOrWhiteSpace(layout.floorId) ||
                   !string.IsNullOrWhiteSpace(layout.wallId) ||
                   (layout.props != null && layout.props.Count > 0) ||
                   (layout.missingAssetsToGenerate != null && layout.missingAssetsToGenerate.Count > 0);
        }

        #region Спавн пола, стены и пропсов в 2.5D

        private void ApplyFloorPlaceholder(string floorId, Color placeholderColor)
        {
            if (_floorRenderer == null) return;
            Material mat = _floorRenderer.sharedMaterial;
            if (mat == null) return;

            mat.mainTexture = null;
            mat.mainTextureScale = Vector2.one;
            if (mat.HasProperty("_BaseMap"))
            {
                mat.SetTexture("_BaseMap", null);
                mat.SetTextureScale("_BaseMap", Vector2.one);
            }

            SetMaterialColor(mat, placeholderColor);
            _floorRenderer.gameObject.name = $"FloorPlaceholder_{floorId}";
        }

        private void ApplyFloorAsset(string floorId)
        {
            if (_floorRenderer == null || catalogManager == null) return;
            if (!catalogManager.TryGetAsset(floorId, out AssetCatalogEntry entry)) return;

            Texture2D floorTex = catalogManager.GetOrLoadTexture(floorId);
            if (floorTex == null) return;

            Material mat = _floorRenderer.sharedMaterial;
            if (mat == null) return;

            float tileUnit = entry.defaultScale > 0.05f ? entry.defaultScale : 3f;
            Vector2 tiling = new Vector2(floorWorldSize.x / tileUnit, floorWorldSize.y / tileUnit);

            SetMaterialColor(mat, Color.white);
            mat.mainTexture = floorTex;
            mat.mainTextureScale = tiling;

            if (mat.HasProperty("_BaseMap"))
            {
                mat.SetTexture("_BaseMap", floorTex);
                mat.SetTextureScale("_BaseMap", tiling);
            }

            _floorRenderer.gameObject.name = $"Floor_{floorId}";
        }

        private void ApplyWallPlaceholder(string wallId, Color placeholderColor)
        {
            if (_wallRenderer == null) return;

            Sprite placeholderSprite = EnsurePlaceholderSprite();
            if (placeholderSprite == null) return;

            _wallRenderer.sprite = placeholderSprite;
            _wallRenderer.color = placeholderColor;
            _wallRenderer.gameObject.name = $"WallPlaceholder_{wallId}";

            float targetHeight = AssetCatalogManager.GetFallbackScale(AssetCategory.Wall);
            float scaleX = stretchWallToFloorWidth ? floorWorldSize.x : targetHeight;
            _wallRenderer.transform.localPosition = Vector3.zero;
            _wallRenderer.transform.localScale = new Vector3(scaleX, targetHeight, 1f);
        }

        private void ApplyWallAsset(string wallId)
        {
            if (_wallRenderer == null || catalogManager == null) return;
            if (!catalogManager.TryGetAsset(wallId, out AssetCatalogEntry entry)) return;

            Sprite wallSprite = catalogManager.GetOrLoadSprite(wallId);
            if (wallSprite == null) return;

            _wallRenderer.sprite = wallSprite;
            _wallRenderer.color = Color.white;
            _wallRenderer.gameObject.name = $"Wall_{wallId}";

            float spriteHeight = wallSprite.rect.height / wallSprite.pixelsPerUnit;
            float spriteWidth = wallSprite.rect.width / wallSprite.pixelsPerUnit;
            if (spriteHeight <= 0.001f || spriteWidth <= 0.001f) return;

            float targetHeight = entry.defaultScale > 0.05f ? entry.defaultScale : 5f;
            float scaleY = targetHeight / spriteHeight;
            float scaleX = stretchWallToFloorWidth
                ? floorWorldSize.x / spriteWidth
                : scaleY;

            _wallRenderer.transform.localPosition = Vector3.zero;
            _wallRenderer.transform.localScale = new Vector3(scaleX, scaleY, 1f);
        }

        private PendingPropInstance SpawnPropPlaceholder(
            PropPlacementData placement,
            Color placeholderColor,
            float defaultScale)
        {
            if (placement == null) return null;
            if (detailLevel == GraphicsDetailLevel.Minimum_3Layers)
            {
                int maxProps = Mathf.Clamp(minimumModeMaxProps, 0, 2);
                if (placement.posZ < 0f || _spawnedPropsThisScene >= maxProps)
                {
                    return null;
                }
            }

            Sprite placeholderSprite = EnsurePlaceholderSprite();
            if (placeholderSprite == null) return null;

            float minZ = detailLevel == GraphicsDetailLevel.Minimum_3Layers
                ? Mathf.Max(0f, propBoundsZ.x)
                : Mathf.Min(propBoundsZ.x, foregroundLayerBoundsZ.x);
            float maxZ = Mathf.Max(minZ, propBoundsZ.y);

            float clampedX = Mathf.Clamp(placement.posX, propBoundsX.x, propBoundsX.y);
            float clampedZ = Mathf.Clamp(placement.posZ, minZ, maxZ);
            bool isForegroundLayer = detailLevel == GraphicsDetailLevel.Ultra_7Layers && clampedZ < 0f;

            float multiplier = placement.scaleMultiplier > 0.05f ? placement.scaleMultiplier : 1f;
            float baseScale = defaultScale > 0.05f ? defaultScale : AssetCatalogManager.GetFallbackScale(AssetCategory.Prop);
            float targetHeight = baseScale * multiplier;

            string prefix = isForegroundLayer ? "ForegroundProp" : "Prop";
            GameObject propGo = new GameObject($"{prefix}Placeholder_{placement.assetId}");
            propGo.transform.SetParent(_propsRoot, false);
            propGo.transform.localPosition = new Vector3(clampedX, 0f, clampedZ);
            propGo.transform.localRotation = Quaternion.Euler(spriteTiltAngle, 0f, 0f);
            propGo.transform.localScale = new Vector3(targetHeight * 0.85f, targetHeight, 1f);

            SpriteRenderer sr = propGo.AddComponent<SpriteRenderer>();
            sr.sprite = placeholderSprite;
            sr.color = placeholderColor;
            if (spriteMaterialOverride != null)
            {
                sr.sharedMaterial = spriteMaterialOverride;
            }
            sr.sortingOrder = Mathf.RoundToInt(-clampedZ * 100f);

            BoxCollider col = null;
            if (addBoxCollidersToProps)
            {
                col = propGo.AddComponent<BoxCollider>();
                col.center = new Vector3(0f, 0.5f, 0f);
                col.size = new Vector3(0.8f, 0.9f, 0.35f);
                col.isTrigger = isForegroundLayer;
            }

            _spawnedPropsThisScene++;

            return new PendingPropInstance
            {
                placement = placement,
                gameObject = propGo,
                renderer = sr,
                collider = col,
                isForegroundLayer = isForegroundLayer
            };
        }

        private void SpawnProp(PropPlacementData placement)
        {
            if (placement == null || catalogManager == null) return;
            if (detailLevel == GraphicsDetailLevel.Minimum_3Layers)
            {
                int maxProps = Mathf.Clamp(minimumModeMaxProps, 0, 2);
                if (placement.posZ < 0f || _spawnedPropsThisScene >= maxProps)
                {
                    return;
                }
            }

            if (!catalogManager.TryGetAsset(placement.assetId, out AssetCatalogEntry entry)) return;

            Sprite propSprite = catalogManager.GetOrLoadSprite(placement.assetId);
            if (propSprite == null) return;

            float minZ = detailLevel == GraphicsDetailLevel.Minimum_3Layers
                ? Mathf.Max(0f, propBoundsZ.x)
                : Mathf.Min(propBoundsZ.x, foregroundLayerBoundsZ.x);
            float maxZ = Mathf.Max(minZ, propBoundsZ.y);

            float clampedX = Mathf.Clamp(placement.posX, propBoundsX.x, propBoundsX.y);
            float clampedZ = Mathf.Clamp(placement.posZ, minZ, maxZ);
            bool isForegroundLayer = detailLevel == GraphicsDetailLevel.Ultra_7Layers && clampedZ < 0f;

            float multiplier = placement.scaleMultiplier > 0.05f ? placement.scaleMultiplier : 1f;
            float targetHeight = (entry.defaultScale > 0.05f ? entry.defaultScale : 1.5f) * multiplier;

            float spriteHeightUnits = propSprite.rect.height / propSprite.pixelsPerUnit;
            float spriteWidthUnits = propSprite.rect.width / propSprite.pixelsPerUnit;
            float uniformScale = spriteHeightUnits > 0.001f ? targetHeight / spriteHeightUnits : 1f;

            string prefix = isForegroundLayer ? "ForegroundProp" : "Prop";
            GameObject propGo = new GameObject($"{prefix}_{placement.assetId}");
            propGo.transform.SetParent(_propsRoot, false);
            propGo.transform.localPosition = new Vector3(clampedX, 0f, clampedZ);
            propGo.transform.localRotation = Quaternion.Euler(spriteTiltAngle, 0f, 0f);
            propGo.transform.localScale = new Vector3(uniformScale, uniformScale, 1f);

            SpriteRenderer sr = propGo.AddComponent<SpriteRenderer>();
            sr.sprite = propSprite;
            sr.color = Color.white;
            if (spriteMaterialOverride != null)
            {
                sr.sharedMaterial = spriteMaterialOverride;
            }
            // Чем ближе к камере (меньше Z), тем выше sortingOrder (передний план Z от -4 до -1 поверх игрока)
            sr.sortingOrder = Mathf.RoundToInt(-clampedZ * 100f);

            if (addBoxCollidersToProps)
            {
                BoxCollider col = propGo.AddComponent<BoxCollider>();
                col.center = new Vector3(0f, spriteHeightUnits * 0.5f, 0f);
                col.size = new Vector3(spriteWidthUnits * 0.8f, spriteHeightUnits * 0.9f, 0.35f);
                col.isTrigger = isForegroundLayer;
            }

            _spawnedPropsThisScene++;
        }

        private List<PropPlacementData> SelectPropsForDetailLevel(List<PropPlacementData> sourceProps)
        {
            List<PropPlacementData> result = new List<PropPlacementData>();
            if (sourceProps == null || sourceProps.Count == 0) return result;

            if (detailLevel == GraphicsDetailLevel.Ultra_7Layers)
            {
                for (int i = 0; i < sourceProps.Count; i++)
                {
                    PropPlacementData prop = sourceProps[i];
                    if (prop == null || string.IsNullOrWhiteSpace(prop.assetId)) continue;
                    result.Add(prop);
                }
                return result;
            }

            // Minimum_3Layers: отсеиваем передний план (Z < 0) и эффекты частиц, оставляем не более 2 ключевых пропсов
            List<(PropPlacementData prop, int index)> candidates = new List<(PropPlacementData prop, int index)>();
            for (int i = 0; i < sourceProps.Count; i++)
            {
                PropPlacementData prop = sourceProps[i];
                if (prop == null || string.IsNullOrWhiteSpace(prop.assetId)) continue;
                if (prop.posZ < 0f) continue;
                if (IsParticleLikeAssetId(prop.assetId)) continue;

                candidates.Add((prop, i));
            }

            candidates.Sort((a, b) =>
            {
                float scaleA = a.prop.scaleMultiplier > 0.05f ? a.prop.scaleMultiplier : 1f;
                float scaleB = b.prop.scaleMultiplier > 0.05f ? b.prop.scaleMultiplier : 1f;
                int scaleCmp = scaleB.CompareTo(scaleA);
                return scaleCmp != 0 ? scaleCmp : a.index.CompareTo(b.index);
            });

            int limit = Mathf.Clamp(minimumModeMaxProps, 0, 2);
            int takeCount = Mathf.Min(limit, candidates.Count);
            for (int i = 0; i < takeCount; i++)
            {
                result.Add(candidates[i].prop);
            }

            return result;
        }

        private static HashSet<string> CollectRequiredAssetIds(
            string floorId,
            string wallId,
            List<PropPlacementData> props)
        {
            HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(floorId))
            {
                ids.Add(floorId.Trim());
            }
            if (!string.IsNullOrWhiteSpace(wallId))
            {
                ids.Add(wallId.Trim());
            }
            if (props != null)
            {
                for (int i = 0; i < props.Count; i++)
                {
                    if (props[i] != null && !string.IsNullOrWhiteSpace(props[i].assetId))
                    {
                        ids.Add(props[i].assetId.Trim());
                    }
                }
            }

            return ids;
        }

        private static bool IsParticleLikeAssetId(string assetId)
        {
            if (string.IsNullOrWhiteSpace(assetId)) return false;
            string lower = assetId.Trim().ToLowerInvariant();
            return lower.StartsWith("particle_") ||
                   lower.StartsWith("vfx_") ||
                   lower.Contains("_particle") ||
                   lower.Contains("_vfx");
        }

        #endregion

        #region Очередь генерации недостающих ассетов (Z-Image-Turbo)

        private bool TryResolveSimilarAssetId(
            string requestedAssetId,
            string category,
            Dictionary<string, string> reusedByTagLookup,
            out string matchedAssetId)
        {
            if (reusedByTagLookup.TryGetValue(requestedAssetId, out matchedAssetId))
            {
                return true;
            }

            if (catalogManager != null &&
                catalogManager.TryFindSimilarAssetForPrompt(
                    category,
                    requestedAssetId.Replace('_', ' '),
                    null,
                    out AssetCatalogEntry similar))
            {
                matchedAssetId = similar.assetId;
                return true;
            }

            matchedAssetId = null;
            return false;
        }

        private void TryQueueMissingAsset(
            string assetId,
            string category,
            Dictionary<string, MissingAssetRequest> explicitRequests)
        {
            if (string.IsNullOrWhiteSpace(assetId)) return;

            if (explicitRequests.TryGetValue(assetId, out MissingAssetRequest explicitReq))
            {
                EnqueueAssetGeneration(explicitReq);
                return;
            }

            if (!autoQueueUnlistedMissingAssets) return;

            string readableName = assetId.Replace('_', ' ');
            MissingAssetRequest fallbackReq = new MissingAssetRequest
            {
                assetId = assetId,
                category = category,
                imagePrompt = readableName,
                tags = AssetCatalogManager.ExtractTagsFromText(readableName)
            };
            EnqueueAssetGeneration(fallbackReq);
        }

        private void EnqueueAssetGeneration(MissingAssetRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.assetId)) return;
            if (_queuedOrActiveAssetIds.Contains(req.assetId)) return;

            int sceneLimit = Mathf.Clamp(maxGeneratedImagesPerScene, 1, 5);
            if (_queuedGenerationsThisScene >= sceneLimit)
            {
                return;
            }

            _queuedOrActiveAssetIds.Add(req.assetId);
            _generationQueue.Enqueue(req);
            _queuedGenerationsThisScene++;
        }

        private async Task ProcessGenerationQueueAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _activeAsyncOperations);
            bool lockAcquired = false;
            bool notifiedDispatcher = false;

            try
            {
                if (_isDestroyed || token.IsCancellationRequested)
                {
                    return;
                }

                await _generationQueueLock.WaitAsync(token);
                lockAcquired = true;

                if (_isDestroyed || token.IsCancellationRequested || _generationQueue.Count == 0)
                {
                    return;
                }

                _isProcessingQueue = true;

                // Уведомляем диспетчер о фоновой генерации (без блокировки диалогов при pauseLlmDuringImageGeneration=false)
                AIAgentDispatcher.Instance?.NotifyImageGenerationStarted();
                notifiedDispatcher = true;

                while (_generationQueue.Count > 0 && !token.IsCancellationRequested && !_isDestroyed)
                {
                    MissingAssetRequest request = _generationQueue.Dequeue();
                    if (request == null || string.IsNullOrWhiteSpace(request.assetId)) continue;

                    _currentlyGeneratingAssetId = request.assetId;
                    try
                    {
                        string category = AssetCategory.Normalize(request.category);
                        AssetCatalogEntry savedEntry = null;

                        if (CustomImageGeneratorAsync == null && preferLocalCliGenerator && localImageGenerator != null)
                        {
                            if (catalogManager == null) break;

                            string prompt = !string.IsNullOrWhiteSpace(request.imagePrompt)
                                ? request.imagePrompt.Trim()
                                : request.assetId.Replace('_', ' ');

                            savedEntry = await catalogManager.GetOrGenerateAssetAsync(
                                request.assetId,
                                category,
                                prompt,
                                request.tags,
                                localImageGenerator,
                                request.defaultScale,
                                token
                            );

                            if (token.IsCancellationRequested || _isDestroyed) break;

                            if (savedEntry != null)
                            {
                                SpawnPendingOccurrences(request.assetId, savedEntry.assetId);
                                OnMissingAssetGeneratedAndSpawned?.Invoke(savedEntry);
                            }
                            continue;
                        }

                        byte[] rawPng = CustomImageGeneratorAsync != null
                            ? await CustomImageGeneratorAsync(request, token)
                            : await RequestImageFromZImageTurboAsync(request, token);

                        if (token.IsCancellationRequested || _isDestroyed) break;

                        if (rawPng == null || rawPng.Length == 0)
                        {
                            Debug.LogWarning($"[SceneBuilder25D] Генератор изображений вернул пустые данные для '{request.assetId}'.");
                            continue;
                        }

                        Texture2D generatedTex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true)
                        {
                            name = request.assetId
                        };

                        if (!generatedTex.LoadImage(rawPng, markNonReadable: false))
                        {
                            Destroy(generatedTex);
                            Debug.LogWarning($"[SceneBuilder25D] Не удалось декодировать изображение '{request.assetId}'.");
                            continue;
                        }

                        if (ChromaKeyProcessor.ShouldApplyChromaKey(category))
                        {
                            Texture2D cleaned = ChromaKeyProcessor.RemoveSolidBackground(
                                generatedTex,
                                chromaTolerance,
                                chromaSoftness
                            );
                            if (cleaned != generatedTex)
                            {
                                Destroy(generatedTex);
                                generatedTex = cleaned;
                            }
                        }

                        if (token.IsCancellationRequested || _isDestroyed || catalogManager == null)
                        {
                            Destroy(generatedTex);
                            break;
                        }

                        savedEntry = catalogManager.SaveGeneratedAssetAndRegister(
                            request.assetId,
                            category,
                            request.tags,
                            request.defaultScale,
                            generatedTex
                        );

                        if (savedEntry != null && !_isDestroyed && !token.IsCancellationRequested)
                        {
                            SpawnPendingOccurrences(request.assetId, savedEntry.assetId);
                            OnMissingAssetGeneratedAndSpawned?.Invoke(savedEntry);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (_isDestroyed || token.IsCancellationRequested || IsExpectedShutdownException(ex))
                        {
                            break;
                        }
                        Debug.LogError($"[SceneBuilder25D] Ошибка генерации '{request.assetId}': {ex.Message}");
                    }
                    finally
                    {
                        _currentlyGeneratingAssetId = null;
                        _queuedOrActiveAssetIds.Remove(request.assetId);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Остановка Play Mode или уничтожение объекта
            }
            catch (ObjectDisposedException)
            {
                // Семафор/токен уже освобождён при выходе из Play Mode
            }
            finally
            {
                _isProcessingQueue = false;
                if (notifiedDispatcher)
                {
                    AIAgentDispatcher.Instance?.NotifyImageGenerationFinished();
                }

                if (lockAcquired)
                {
                    try
                    {
                        _generationQueueLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                if (!_isDestroyed && _generationQueue.Count > 0 && !token.IsCancellationRequested)
                {
                    _ = ProcessGenerationQueueAsync(token);
                }

                if (Interlocked.Decrement(ref _activeAsyncOperations) == 0 && _isDestroyed)
                {
                    TryDisposeLifetimeCts();
                }
            }
        }

        private void SpawnPendingOccurrences(string requestedAssetId, string resolvedAssetId)
        {
            if (string.Equals(_pendingFloorId, requestedAssetId, StringComparison.OrdinalIgnoreCase))
            {
                _pendingFloorId = null;
                ApplyFloorAsset(resolvedAssetId);
            }

            if (string.Equals(_pendingWallId, requestedAssetId, StringComparison.OrdinalIgnoreCase))
            {
                _pendingWallId = null;
                ApplyWallAsset(resolvedAssetId);
            }

            if (_pendingPropsByAssetId.TryGetValue(requestedAssetId, out List<PendingPropInstance> pendingList))
            {
                _pendingPropsByAssetId.Remove(requestedAssetId);
                AssetCatalogEntry entry = null;
                bool hasEntry = catalogManager != null && catalogManager.TryGetAsset(resolvedAssetId, out entry);
                Sprite propSprite = catalogManager != null ? catalogManager.GetOrLoadSprite(resolvedAssetId) : null;

                for (int i = 0; i < pendingList.Count; i++)
                {
                    PendingPropInstance pending = pendingList[i];
                    if (pending == null || pending.placement == null) continue;

                    if (pending.gameObject != null && pending.renderer != null && propSprite != null && hasEntry)
                    {
                        float multiplier = pending.placement.scaleMultiplier > 0.05f ? pending.placement.scaleMultiplier : 1f;
                        float targetHeight = (entry.defaultScale > 0.05f ? entry.defaultScale : 1.5f) * multiplier;
                        float spriteHeightUnits = propSprite.rect.height / propSprite.pixelsPerUnit;
                        float spriteWidthUnits = propSprite.rect.width / propSprite.pixelsPerUnit;
                        float uniformScale = spriteHeightUnits > 0.001f ? targetHeight / spriteHeightUnits : 1f;

                        pending.renderer.sprite = propSprite;
                        pending.renderer.color = Color.white;
                        pending.gameObject.transform.localScale = new Vector3(uniformScale, uniformScale, 1f);
                        string prefix = pending.isForegroundLayer ? "ForegroundProp" : "Prop";
                        pending.gameObject.name = $"{prefix}_{resolvedAssetId}";

                        if (pending.collider != null)
                        {
                            pending.collider.center = new Vector3(0f, spriteHeightUnits * 0.5f, 0f);
                            pending.collider.size = new Vector3(spriteWidthUnits * 0.8f, spriteHeightUnits * 0.9f, 0.35f);
                        }
                    }
                    else if (pending.gameObject == null)
                    {
                        pending.placement.assetId = resolvedAssetId;
                        SpawnProp(pending.placement);
                    }
                }
            }
        }

        private async Task<byte[]> RequestImageFromZImageTurboAsync(MissingAssetRequest req, CancellationToken token)
        {
            string enhancedPrompt = BuildGeneratorPrompt(req);
            string jsonPayload = payloadMode == ZImagePayloadMode.Automatic1111SdApi
                ? BuildA1111Payload(enhancedPrompt, req.category)
                : BuildSimplePayload(enhancedPrompt);

            byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonPayload);

            using UnityWebRequest webRequest = new UnityWebRequest(zImageEndpoint, UnityWebRequest.kHttpVerbPOST);
            webRequest.uploadHandler = new UploadHandlerRaw(bodyRaw);
            webRequest.downloadHandler = new DownloadHandlerBuffer();
            webRequest.SetRequestHeader("Content-Type", "application/json");
            webRequest.timeout = Mathf.CeilToInt(requestTimeoutSeconds);

            UnityWebRequestAsyncOperation op = webRequest.SendWebRequest();
            while (!op.isDone)
            {
                if (token.IsCancellationRequested)
                {
                    webRequest.Abort();
                    token.ThrowIfCancellationRequested();
                }
                await Task.Yield();
            }

            if (webRequest.result != UnityWebRequest.Result.Success)
            {
                if (!token.IsCancellationRequested && !_isDestroyed)
                {
                    Debug.LogWarning($"[SceneBuilder25D] HTTP {webRequest.responseCode} от Z-Image-Turbo: {webRequest.error}");
                }
                return null;
            }

            byte[] data = webRequest.downloadHandler.data;
            if (data == null || data.Length == 0) return null;

            // Если сервер отдал бинарный PNG напрямую (заголовок 0x89 P N G)
            if (IsPngSignature(data))
            {
                return data;
            }

            string responseText = webRequest.downloadHandler.text;
            return ExtractBase64ImageFromJson(responseText);
        }

        private static string BuildGeneratorPrompt(MissingAssetRequest req)
        {
            string basePrompt = !string.IsNullOrWhiteSpace(req.imagePrompt)
                ? req.imagePrompt.Trim()
                : req.assetId.Replace('_', ' ');

            string cat = AssetCategory.Normalize(req.category);
            if (cat == AssetCategory.Floor)
            {
                return $"{basePrompt}, seamless top-down texture, tileable, flat even lighting";
            }

            if (basePrompt.IndexOf("background", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return basePrompt;
            }

            return $"{basePrompt}, centered single object, isolated on solid bright green #00FF00 background, 2d flat illustration, bold black outline, crisp silhouette";
        }

        private string BuildSimplePayload(string prompt)
        {
            string escaped = EscapeJsonString(prompt);
            return $"{{\"prompt\":\"{escaped}\",\"width\":{generatedImageSize},\"height\":{generatedImageSize},\"steps\":{inferenceSteps}}}";
        }

        private string BuildA1111Payload(string prompt, string category)
        {
            string escapedPrompt = EscapeJsonString(prompt);
            string negative = AssetCategory.Normalize(category) == AssetCategory.Floor
                ? "perspective, horizon, objects, text, watermark"
                : "cluttered background, multiple objects, drop shadow, gradient background, text, frame";

            return $"{{\"prompt\":\"{escapedPrompt}\",\"negative_prompt\":\"{negative}\",\"steps\":{inferenceSteps},\"width\":{generatedImageSize},\"height\":{generatedImageSize},\"cfg_scale\":1.5}}";
        }

        [Serializable]
        private class ZImageResponseDto
        {
            public string image;
            public string image_base64;
            public string[] images;
        }

        private static byte[] ExtractBase64ImageFromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            try
            {
                ZImageResponseDto dto = JsonUtility.FromJson<ZImageResponseDto>(json);
                string base64 = null;

                if (dto != null)
                {
                    if (dto.images != null && dto.images.Length > 0 && !string.IsNullOrWhiteSpace(dto.images[0]))
                    {
                        base64 = dto.images[0];
                    }
                    else if (!string.IsNullOrWhiteSpace(dto.image_base64))
                    {
                        base64 = dto.image_base64;
                    }
                    else if (!string.IsNullOrWhiteSpace(dto.image))
                    {
                        base64 = dto.image;
                    }
                }

                if (string.IsNullOrWhiteSpace(base64)) return null;

                int commaIdx = base64.IndexOf(',');
                if (commaIdx >= 0 && base64.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    base64 = base64.Substring(commaIdx + 1);
                }

                return Convert.FromBase64String(base64.Trim());
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SceneBuilder25D] Ошибка декодирования Base64 от Z-Image-Turbo: {ex.Message}");
                return null;
            }
        }

        private static bool IsPngSignature(byte[] bytes)
        {
            return bytes.Length >= 8 &&
                   bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        }

        #endregion

        #region Инициализация иерархии сцены и утилиты

        private void EnsureAnchors()
        {
            if (floorAnchor == null)
            {
                GameObject floorAnchorGo = new GameObject("FloorAnchor");
                floorAnchorGo.transform.SetParent(transform, false);
                floorAnchorGo.transform.localPosition = new Vector3(0f, 0f, 0f);
                floorAnchorGo.transform.localRotation = Quaternion.identity;
                floorAnchorGo.transform.localScale = Vector3.one;
                floorAnchor = floorAnchorGo.transform;
            }

            if (wallAnchor == null)
            {
                GameObject wallAnchorGo = new GameObject("WallAnchor");
                wallAnchorGo.transform.SetParent(transform, false);
                wallAnchorGo.transform.localPosition = new Vector3(0f, 0f, wallPosZ);
                wallAnchorGo.transform.localRotation = Quaternion.identity;
                wallAnchorGo.transform.localScale = Vector3.one;
                wallAnchor = wallAnchorGo.transform;
            }

            if (propsContainer == null)
            {
                GameObject propsGo = new GameObject("PropsContainer");
                propsGo.transform.SetParent(transform, false);
                propsGo.transform.localPosition = Vector3.zero;
                propsGo.transform.localRotation = Quaternion.identity;
                propsGo.transform.localScale = Vector3.one;
                propsContainer = propsGo.transform;
            }

            _propsRoot = propsContainer;
        }

        private void EnsureSceneHierarchy()
        {
            EnsureAnchors();

            if (_floorRenderer == null)
            {
                GameObject floorGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
                floorGo.name = "Floor";
                floorGo.transform.SetParent(floorAnchor, false);
                floorGo.transform.localPosition = Vector3.zero;
                floorGo.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                floorGo.transform.localScale = new Vector3(floorWorldSize.x, floorWorldSize.y, 1f);

                _floorRenderer = floorGo.GetComponent<MeshRenderer>();
                if (floorMaterialOverride != null)
                {
                    _runtimeFloorMaterial = new Material(floorMaterialOverride);
                }
                else
                {
                    Shader shader = Shader.Find("Universal Render Pipeline/Lit")
                                 ?? Shader.Find("Universal Render Pipeline/Unlit")
                                 ?? Shader.Find("Unlit/Texture");
                    _runtimeFloorMaterial = new Material(shader);
                    if (_runtimeFloorMaterial.HasProperty("_Smoothness"))
                    {
                        _runtimeFloorMaterial.SetFloat("_Smoothness", 0.08f);
                    }
                }
                _floorRenderer.sharedMaterial = _runtimeFloorMaterial;
            }

            if (_wallRenderer == null)
            {
                GameObject wallGo = new GameObject("BackWall");
                wallGo.transform.SetParent(wallAnchor, false);
                wallGo.transform.localPosition = Vector3.zero;
                wallGo.transform.localRotation = Quaternion.identity;

                _wallRenderer = wallGo.AddComponent<SpriteRenderer>();
                _wallRenderer.sortingOrder = -1000;
                if (spriteMaterialOverride != null)
                {
                    _wallRenderer.sharedMaterial = spriteMaterialOverride;
                }
            }

            _propsRoot = propsContainer;
        }

        private void ApplyGraphicsDetailEffects()
        {
            bool enableParticles = detailLevel == GraphicsDetailLevel.Ultra_7Layers;

            if (enableParticles && createAmbientParticlesInUltra)
            {
                EnsureAmbientParticles();
            }

            if (_ambientParticles != null)
            {
                if (enableParticles && createAmbientParticlesInUltra)
                {
                    _ambientParticles.gameObject.SetActive(true);
                    if (!_ambientParticles.isPlaying)
                    {
                        _ambientParticles.Play(true);
                    }
                }
                else
                {
                    _ambientParticles.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    _ambientParticles.gameObject.SetActive(false);
                }
            }

            if (ultraOnlyParticleObjects != null)
            {
                for (int i = 0; i < ultraOnlyParticleObjects.Length; i++)
                {
                    if (ultraOnlyParticleObjects[i] != null)
                    {
                        ultraOnlyParticleObjects[i].SetActive(enableParticles);
                    }
                }
            }

            ParticleSystem[] childParticles = GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < childParticles.Length; i++)
            {
                ParticleSystem ps = childParticles[i];
                if (ps == null || ps == _ambientParticles) continue;

                if (enableParticles)
                {
                    ps.gameObject.SetActive(true);
                    if (!ps.isPlaying)
                    {
                        ps.Play(true);
                    }
                }
                else
                {
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    ps.gameObject.SetActive(false);
                }
            }
        }

        private void EnsureAmbientParticles()
        {
            if (_ambientParticles != null) return;

            GameObject particleGo = new GameObject("AmbientDustParticles");
            particleGo.transform.SetParent(transform, false);
            particleGo.transform.localPosition = new Vector3(0f, 2.2f, 1.5f);

            _ambientParticles = particleGo.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = _ambientParticles.main;
            main.loop = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(4f, 7f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.08f, 0.28f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.05f, 0.14f);
            main.startColor = new Color(1f, 0.97f, 0.9f, 0.24f);
            main.maxParticles = 80;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;

            ParticleSystem.EmissionModule emission = _ambientParticles.emission;
            emission.rateOverTime = 12f;

            ParticleSystem.ShapeModule shape = _ambientParticles.shape;
            shape.shapeType = ParticleSystemShapeType.Box;
            float depth = Mathf.Max(4f, (wallAnchor != null ? wallAnchor.localPosition.z : wallPosZ) - foregroundLayerBoundsZ.x);
            shape.scale = new Vector3(Mathf.Max(6f, floorWorldSize.x * 0.85f), 4f, depth);

            ParticleSystemRenderer renderer = particleGo.GetComponent<ParticleSystemRenderer>();
            renderer.sortingOrder = 500;

            if (_runtimeParticleTexture == null)
            {
                _runtimeParticleTexture = CreateSoftCircleTexture(32);
            }

            if (_runtimeParticleMaterial == null)
            {
                Shader particleShader = Shader.Find("Sprites/Default")
                                     ?? Shader.Find("Universal Render Pipeline/Particles/Unlit")
                                     ?? Shader.Find("Particles/Standard Unlit");
                _runtimeParticleMaterial = new Material(particleShader);
                _runtimeParticleMaterial.mainTexture = _runtimeParticleTexture;
            }

            renderer.sharedMaterial = _runtimeParticleMaterial;
        }

        private static Texture2D CreateSoftCircleTexture(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false)
            {
                name = "SoftDustParticle",
                wrapMode = TextureWrapMode.Clamp
            };

            float half = (size - 1) * 0.5f;
            Color32[] pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float dy = (y - half) / half;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float alpha = Mathf.Clamp01(1f - dist);
                    alpha *= alpha;
                    byte a = (byte)Mathf.RoundToInt(alpha * 255f);
                    pixels[y * size + x] = new Color32(255, 255, 255, a);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private Sprite EnsurePlaceholderSprite()
        {
            if (_placeholderSprite != null) return _placeholderSprite;

            if (_placeholderTexture == null)
            {
                _placeholderTexture = new Texture2D(4, 4, TextureFormat.RGBA32, mipChain: false)
                {
                    name = "PlaceholderWhiteTex",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };

                Color32[] pixels = new Color32[16];
                for (int i = 0; i < pixels.Length; i++)
                {
                    pixels[i] = new Color32(255, 255, 255, 255);
                }
                _placeholderTexture.SetPixels32(pixels);
                _placeholderTexture.Apply();
            }

            _placeholderSprite = Sprite.Create(
                _placeholderTexture,
                new Rect(0f, 0f, _placeholderTexture.width, _placeholderTexture.height),
                new Vector2(0.5f, 0f),
                _placeholderTexture.width,
                0,
                SpriteMeshType.FullRect
            );
            _placeholderSprite.name = "PlaceholderSprite1x1";
            return _placeholderSprite;
        }

        private static void SetMaterialColor(Material mat, Color color)
        {
            if (mat == null) return;
            mat.color = color;
            if (mat.HasProperty("_BaseColor"))
            {
                mat.SetColor("_BaseColor", color);
            }
            if (mat.HasProperty("_Color"))
            {
                mat.SetColor("_Color", color);
            }
        }

        private static Color ResolvePlaceholderColor(
            string primaryHex,
            string secondaryHex,
            string assetId,
            string category)
        {
            if (TryParseHexColor(primaryHex, out Color parsed)) return parsed;
            if (TryParseHexColor(secondaryHex, out parsed)) return parsed;

            string id = (assetId ?? string.Empty).ToLowerInvariant();
            if (id.Contains("grass") || id.Contains("lawn") || id.Contains("moss") || id.Contains("forest") || id.Contains("bush") || id.Contains("tree"))
            {
                return new Color(0.137f, 0.231f, 0.133f, 1f); // #233B22
            }
            if (id.Contains("road") || id.Contains("asphalt") || id.Contains("street") || id.Contains("concrete") || id.Contains("pavement") || id.Contains("stone"))
            {
                return new Color(0.165f, 0.176f, 0.204f, 1f); // #2A2D34
            }
            if (id.Contains("wood") || id.Contains("plank") || id.Contains("cabin") || id.Contains("table") || id.Contains("door") || id.Contains("chair") || id.Contains("barrel"))
            {
                return new Color(0.231f, 0.157f, 0.118f, 1f); // #3B281E
            }
            if (id.Contains("water") || id.Contains("river") || id.Contains("lake") || id.Contains("rain") || id.Contains("night") || id.Contains("sky"))
            {
                return new Color(0.118f, 0.208f, 0.282f, 1f); // #1E3548
            }
            if (id.Contains("brick") || id.Contains("rust") || id.Contains("blood"))
            {
                return new Color(0.322f, 0.169f, 0.141f, 1f); // #522B24
            }

            return AssetCategory.Normalize(category) switch
            {
                AssetCategory.Floor => new Color(0.18f, 0.19f, 0.22f, 1f),
                AssetCategory.Wall => new Color(0.23f, 0.16f, 0.12f, 1f),
                _ => new Color(0.29f, 0.26f, 0.23f, 1f)
            };
        }

        private static bool TryParseHexColor(string rawHex, out Color color)
        {
            color = Color.white;
            if (string.IsNullOrWhiteSpace(rawHex)) return false;

            string trimmed = rawHex.Trim();
            if (!trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                if (trimmed.Length == 6 || trimmed.Length == 8)
                {
                    trimmed = "#" + trimmed;
                }
                else
                {
                    return false;
                }
            }

            return ColorUtility.TryParseHtmlString(trimmed, out color);
        }

        private void ClearDynamicPropsAndPending()
        {
            _pendingFloorId = null;
            _pendingWallId = null;
            _pendingPropsByAssetId.Clear();
            _spawnedPropsThisScene = 0;
            _queuedGenerationsThisScene = 0;

            _generationQueue.Clear();
            _queuedOrActiveAssetIds.Clear();
            if (!string.IsNullOrEmpty(_currentlyGeneratingAssetId))
            {
                _queuedOrActiveAssetIds.Add(_currentlyGeneratingAssetId);
            }

            if (_propsRoot == null) return;
            for (int i = _propsRoot.childCount - 1; i >= 0; i--)
            {
                Destroy(_propsRoot.GetChild(i).gameObject);
            }
        }

        private static void CancelCts(CancellationTokenSource cts)
        {
            if (cts == null) return;

            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void TryDisposeLifetimeCts()
        {
            if (!_isDestroyed || Volatile.Read(ref _activeAsyncOperations) > 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lifetimeCtsDisposed, 1, 0) != 0)
            {
                return;
            }

            try
            {
                _generationQueueLock.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            CancellationTokenSource local = _lifetimeCts;
            _lifetimeCts = null;
            if (local == null) return;

            try
            {
                local.Dispose();
            }
            catch (ObjectDisposedException)
            {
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

        private static SceneLayoutResponse ParseLayoutJsonSafe(string rawOutput)
        {
            if (string.IsNullOrWhiteSpace(rawOutput)) return null;

            string trimmed = Regex.Replace(rawOutput, @"<think\b[^>]*>[\s\S]*?</think>", string.Empty, RegexOptions.IgnoreCase);
            trimmed = Regex.Replace(trimmed, @"^[\s\S]*?</think>", string.Empty, RegexOptions.IgnoreCase);
            trimmed = Regex.Replace(trimmed, @"<think\b[^>]*>[\s\S]*$", string.Empty, RegexOptions.IgnoreCase);
            trimmed = Regex.Replace(trimmed, @"```(?:json)?", string.Empty, RegexOptions.IgnoreCase).Trim();

            int start = trimmed.IndexOf('{');
            if (start < 0) return null;

            int end = FindMatchingJsonObjectEnd(trimmed, start);
            if (end <= start)
            {
                end = trimmed.LastIndexOf('}');
            }
            if (end <= start)
            {
                return null;
            }

            trimmed = trimmed.Substring(start, end - start + 1).Trim();

            try
            {
                return JsonUtility.FromJson<SceneLayoutResponse>(trimmed);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SceneBuilder25D] Ошибка парсинга JSON: {ex.Message}");
                return null;
            }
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

        private static string EscapeJsonString(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            return input
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", " ")
                .Replace("\n", " ");
        }

        #endregion
    }
}