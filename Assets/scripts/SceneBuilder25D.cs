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
    }

    [Serializable]
    public class MissingAssetRequest
    {
        public string assetId;
        public string category = AssetCategory.Prop; // "floor", "wall", "prop"
        public string imagePrompt;
        public List<string> tags = new List<string>();
        public float defaultScale;
    }

    [Serializable]
    public class SceneLayoutResponse
    {
        public string floorId;
        public string wallId;
        public List<PropPlacementData> props = new List<PropPlacementData>();
        public List<MissingAssetRequest> missingAssetsToGenerate = new List<MissingAssetRequest>();
    }

    #endregion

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
  ""\""wallId\"":"" ws string "","" ws
  ""\""props\"":"" ws proplist "","" ws
  ""\""missingAssetsToGenerate\"":"" ws missinglist ws
""}""

proplist ::= ""["" ws (propobj ("","" ws propobj)*)? ws ""]""
propobj ::= ""{"" ws
  ""\""assetId\"":"" ws string "","" ws
  ""\""posX\"":"" ws number "","" ws
  ""\""posZ\"":"" ws number "","" ws
  ""\""scaleMultiplier\"":"" ws number ws
""}""

missinglist ::= ""["" ws (missingobj ("","" ws missingobj)*)? ws ""]""
missingobj ::= ""{"" ws
  ""\""assetId\"":"" ws string "","" ws
  ""\""category\"":"" ws catenum "","" ws
  ""\""imagePrompt\"":"" ws string "","" ws
  ""\""tags\"":"" ws stringlist ws
""}""

catenum ::= ""\""floor\"""" | ""\""wall\"""" | ""\""prop\""""
stringlist ::= ""["" ws (string ("","" ws string)*)? ws ""]""
string ::= ""\"""" ([^""\\\x7F\x00-\x1F] | ""\\"" ([""\\/bfnrt] | ""u"" [0-9a-fA-F]{4}))* ""\""""
number ::= ""-""? ([0-9] | [1-9] [0-9]*) (""."" [0-9]+)?
ws ::= [ \t\n\r]*";
        }

        [Header("Core References")]
        [SerializeField] private AssetCatalogManager catalogManager;
        [SerializeField] private LocalImageGenerator localImageGenerator;
        [SerializeField] private Transform sceneContainer;

        [Header("2.5D Layout Settings (X & Z Plane)")]
        [SerializeField] private Vector2 floorWorldSize = new Vector2(24f, 14f);
        [SerializeField] private float wallPosZ = 6.5f;
        [SerializeField] private bool stretchWallToFloorWidth = true;
        [SerializeField] private float spriteTiltAngle = 20f;
        [SerializeField] private Vector2 propBoundsX = new Vector2(-10f, 10f);
        [SerializeField] private Vector2 propBoundsZ = new Vector2(-4.5f, 5.5f);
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
        [SerializeField] private int generatedImageSize = 512;
        [SerializeField, Range(1, 20)] private int inferenceSteps = 6;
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

        public event Action<SceneLayoutResponse> OnSceneLayoutApplied;
        public event Action<AssetCatalogEntry> OnMissingAssetGeneratedAndSpawned;

        private MeshRenderer _floorRenderer;
        private Material _runtimeFloorMaterial;
        private SpriteRenderer _wallRenderer;
        private Transform _propsRoot;

        private string _pendingFloorId;
        private string _pendingWallId;
        private readonly Dictionary<string, List<PropPlacementData>> _pendingPropsByAssetId =
            new Dictionary<string, List<PropPlacementData>>(StringComparer.OrdinalIgnoreCase);

        private readonly Queue<MissingAssetRequest> _generationQueue = new Queue<MissingAssetRequest>();
        private readonly HashSet<string> _queuedOrActiveAssetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _isProcessingQueue;
        private CancellationTokenSource _lifetimeCts;
        private CancellationTokenSource _sceneDirectorBuildCts;

        private void Awake()
        {
            _lifetimeCts = new CancellationTokenSource();

            if (catalogManager == null)
            {
                catalogManager = FindFirstObjectByType<AssetCatalogManager>();
            }
            if (localImageGenerator == null)
            {
                localImageGenerator = FindFirstObjectByType<LocalImageGenerator>();
            }

            EnsureSceneHierarchy();
        }

        private void OnDestroy()
        {
            if (_sceneDirectorBuildCts != null)
            {
                _sceneDirectorBuildCts.Cancel();
                _sceneDirectorBuildCts.Dispose();
                _sceneDirectorBuildCts = null;
            }

            if (_lifetimeCts != null)
            {
                _lifetimeCts.Cancel();
                _lifetimeCts.Dispose();
                _lifetimeCts = null;
            }

            if (_runtimeFloorMaterial != null)
            {
                Destroy(_runtimeFloorMaterial);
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

            return $"{catalogSummary}\n" +
                   $"[SCENE_BOUNDS]: posX in [{propBoundsX.x:0.#}, {propBoundsX.y:0.#}], posZ in [{propBoundsZ.x:0.#}, {propBoundsZ.y:0.#}], wallZ={wallPosZ:0.#}.";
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
            if (scene == null) return;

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

            if (_sceneDirectorBuildCts != null)
            {
                _sceneDirectorBuildCts.Cancel();
                _sceneDirectorBuildCts.Dispose();
                _sceneDirectorBuildCts = null;
            }

            if (_lifetimeCts == null)
            {
                _lifetimeCts = new CancellationTokenSource();
            }

            _sceneDirectorBuildCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _ = BuildSceneFromDirectorAsync(scene, storyContext, _sceneDirectorBuildCts.Token);
        }

        /// <summary>
        /// Собирает 2.5D-сцену из распарсенной схемы SceneLayoutResponse.
        /// </summary>
        public void BuildScene(SceneLayoutResponse layout)
        {
            if (layout == null) return;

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

            // 1. Индексируем явно заказанные недостающие ассеты из missingAssetsToGenerate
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
                        EnqueueAssetGeneration(req);
                    }
                }
            }

            // 2. Пол (floorId)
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
                    _pendingFloorId = floorId;
                    EnsureQueuedIfUnlisted(floorId, AssetCategory.Floor, missingLookup);
                }
            }

            // 3. Задняя стена (wallId)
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
                    _pendingWallId = wallId;
                    EnsureQueuedIfUnlisted(wallId, AssetCategory.Wall, missingLookup);
                }
            }

            // 4. Пропсы (props) на плоскости X и Z
            if (layout.props != null)
            {
                for (int i = 0; i < layout.props.Count; i++)
                {
                    PropPlacementData prop = layout.props[i];
                    if (prop == null || string.IsNullOrWhiteSpace(prop.assetId)) continue;

                    prop.assetId = prop.assetId.Trim();
                    if (catalogManager.HasAsset(prop.assetId))
                    {
                        SpawnProp(prop);
                    }
                    else if (TryResolveSimilarAssetId(prop.assetId, AssetCategory.Prop, reusedByTagLookup, out string matchedPropId))
                    {
                        prop.assetId = matchedPropId;
                        SpawnProp(prop);
                    }
                    else
                    {
                        if (!_pendingPropsByAssetId.TryGetValue(prop.assetId, out List<PropPlacementData> list))
                        {
                            list = new List<PropPlacementData>();
                            _pendingPropsByAssetId[prop.assetId] = list;
                        }
                        list.Add(prop);
                        EnsureQueuedIfUnlisted(prop.assetId, AssetCategory.Prop, missingLookup);
                    }
                }
            }

            OnSceneLayoutApplied?.Invoke(layout);

            if (_generationQueue.Count > 0 && !_isProcessingQueue)
            {
                CancellationToken queueToken = _lifetimeCts != null ? _lifetimeCts.Token : CancellationToken.None;
                _ = ProcessGenerationQueueAsync(queueToken);
            }
        }

        private async Task BuildSceneFromDirectorAsync(
            SceneDirectorResponse scene,
            string storyContext,
            CancellationToken token)
        {
            try
            {
                if (requestLayoutFromLlmWhenMissing && AIAgentDispatcher.Instance != null)
                {
                    string sceneSummary = BuildDirectorSceneSummary(scene, storyContext);
                    string promptContext = BuildScenePromptContext();

                    string rawLayoutJson = await AIAgentDispatcher.Instance.RequestSceneLayoutJsonAsync(
                        sceneSummary,
                        promptContext,
                        Scene25DGrammars.SceneLayoutGbnf
                    );

                    if (token.IsCancellationRequested) return;

                    SceneLayoutResponse llmLayout = ParseLayoutJsonSafe(rawLayoutJson);
                    if (HasAnyLayoutData(llmLayout))
                    {
                        scene.sceneLayoutJson = rawLayoutJson;
                        BuildScene(llmLayout);
                        return;
                    }
                }

                if (token.IsCancellationRequested) return;

                SceneLayoutResponse fallbackLayout = BuildFallbackLayoutFromDirector(scene);
                if (HasAnyLayoutData(fallbackLayout))
                {
                    BuildScene(fallbackLayout);
                }
            }
            catch (OperationCanceledException)
            {
                // Сцена сменилась до завершения раскладки — игнорируем устаревший результат
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SceneBuilder25D] Ошибка сборки сцены из SceneDirectorResponse: {ex.Message}");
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

            mat.mainTexture = floorTex;
            mat.mainTextureScale = tiling;

            if (mat.HasProperty("_BaseMap"))
            {
                mat.SetTexture("_BaseMap", floorTex);
                mat.SetTextureScale("_BaseMap", tiling);
            }

            _floorRenderer.gameObject.name = $"Floor_{floorId}";
        }

        private void ApplyWallAsset(string wallId)
        {
            if (_wallRenderer == null || catalogManager == null) return;
            if (!catalogManager.TryGetAsset(wallId, out AssetCatalogEntry entry)) return;

            Sprite wallSprite = catalogManager.GetOrLoadSprite(wallId);
            if (wallSprite == null) return;

            _wallRenderer.sprite = wallSprite;
            _wallRenderer.gameObject.name = $"Wall_{wallId}";

            float spriteHeight = wallSprite.rect.height / wallSprite.pixelsPerUnit;
            float spriteWidth = wallSprite.rect.width / wallSprite.pixelsPerUnit;
            if (spriteHeight <= 0.001f || spriteWidth <= 0.001f) return;

            float targetHeight = entry.defaultScale > 0.05f ? entry.defaultScale : 5f;
            float scaleY = targetHeight / spriteHeight;
            float scaleX = stretchWallToFloorWidth
                ? floorWorldSize.x / spriteWidth
                : scaleY;

            _wallRenderer.transform.localPosition = new Vector3(0f, 0f, wallPosZ);
            _wallRenderer.transform.localScale = new Vector3(scaleX, scaleY, 1f);
        }

        private void SpawnProp(PropPlacementData placement)
        {
            if (placement == null || catalogManager == null) return;
            if (!catalogManager.TryGetAsset(placement.assetId, out AssetCatalogEntry entry)) return;

            Sprite propSprite = catalogManager.GetOrLoadSprite(placement.assetId);
            if (propSprite == null) return;

            float clampedX = Mathf.Clamp(placement.posX, propBoundsX.x, propBoundsX.y);
            float clampedZ = Mathf.Clamp(placement.posZ, propBoundsZ.x, propBoundsZ.y);
            float multiplier = placement.scaleMultiplier > 0.05f ? placement.scaleMultiplier : 1f;
            float targetHeight = (entry.defaultScale > 0.05f ? entry.defaultScale : 1.5f) * multiplier;

            float spriteHeightUnits = propSprite.rect.height / propSprite.pixelsPerUnit;
            float spriteWidthUnits = propSprite.rect.width / propSprite.pixelsPerUnit;
            float uniformScale = spriteHeightUnits > 0.001f ? targetHeight / spriteHeightUnits : 1f;

            GameObject propGo = new GameObject($"Prop_{placement.assetId}");
            propGo.transform.SetParent(_propsRoot, false);
            propGo.transform.localPosition = new Vector3(clampedX, 0f, clampedZ);
            propGo.transform.localRotation = Quaternion.Euler(spriteTiltAngle, 0f, 0f);
            propGo.transform.localScale = new Vector3(uniformScale, uniformScale, 1f);

            SpriteRenderer sr = propGo.AddComponent<SpriteRenderer>();
            sr.sprite = propSprite;
            if (spriteMaterialOverride != null)
            {
                sr.sharedMaterial = spriteMaterialOverride;
            }
            // Чем ближе к камере (меньше Z), тем выше sortingOrder
            sr.sortingOrder = Mathf.RoundToInt(-clampedZ * 100f);

            if (addBoxCollidersToProps)
            {
                BoxCollider col = propGo.AddComponent<BoxCollider>();
                col.center = new Vector3(0f, spriteHeightUnits * 0.5f, 0f);
                col.size = new Vector3(spriteWidthUnits * 0.8f, spriteHeightUnits * 0.9f, 0.35f);
            }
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

        private void EnsureQueuedIfUnlisted(
            string assetId,
            string category,
            Dictionary<string, MissingAssetRequest> explicitRequests)
        {
            if (!autoQueueUnlistedMissingAssets || explicitRequests.ContainsKey(assetId)) return;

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

            _queuedOrActiveAssetIds.Add(req.assetId);
            _generationQueue.Enqueue(req);
        }

        private async Task ProcessGenerationQueueAsync(CancellationToken token)
        {
            if (_isProcessingQueue) return;
            _isProcessingQueue = true;

            // Блокируем очередь LLM на время работы диффузионной модели, чтобы не перегрузить VRAM
            AIAgentDispatcher.Instance?.NotifyImageGenerationStarted();

            try
            {
                while (_generationQueue.Count > 0 && !token.IsCancellationRequested)
                {
                    MissingAssetRequest request = _generationQueue.Dequeue();
                    if (request == null || string.IsNullOrWhiteSpace(request.assetId)) continue;

                    try
                    {
                        string category = AssetCategory.Normalize(request.category);
                        AssetCatalogEntry savedEntry = null;

                        if (CustomImageGeneratorAsync == null && preferLocalCliGenerator && localImageGenerator != null)
                        {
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

                        if (token.IsCancellationRequested) break;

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

                        savedEntry = catalogManager.SaveGeneratedAssetAndRegister(
                            request.assetId,
                            category,
                            request.tags,
                            request.defaultScale,
                            generatedTex
                        );

                        if (savedEntry != null)
                        {
                            SpawnPendingOccurrences(request.assetId, savedEntry.assetId);
                            OnMissingAssetGeneratedAndSpawned?.Invoke(savedEntry);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[SceneBuilder25D] Ошибка генерации '{request.assetId}': {ex.Message}");
                    }
                    finally
                    {
                        _queuedOrActiveAssetIds.Remove(request.assetId);
                    }
                }
            }
            finally
            {
                _isProcessingQueue = false;
                AIAgentDispatcher.Instance?.NotifyImageGenerationFinished();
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

            if (_pendingPropsByAssetId.TryGetValue(requestedAssetId, out List<PropPlacementData> pendingList))
            {
                _pendingPropsByAssetId.Remove(requestedAssetId);
                for (int i = 0; i < pendingList.Count; i++)
                {
                    pendingList[i].assetId = resolvedAssetId;
                    SpawnProp(pendingList[i]);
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
                Debug.LogWarning($"[SceneBuilder25D] HTTP {webRequest.responseCode} от Z-Image-Turbo: {webRequest.error}");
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

        private void EnsureSceneHierarchy()
        {
            if (sceneContainer == null)
            {
                GameObject containerGo = new GameObject("GeneratedScene25D");
                sceneContainer = containerGo.transform;
            }

            if (_floorRenderer == null)
            {
                GameObject floorGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
                floorGo.name = "Floor";
                floorGo.transform.SetParent(sceneContainer, false);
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
                wallGo.transform.SetParent(sceneContainer, false);
                wallGo.transform.localPosition = new Vector3(0f, 0f, wallPosZ);
                wallGo.transform.localRotation = Quaternion.identity;

                _wallRenderer = wallGo.AddComponent<SpriteRenderer>();
                _wallRenderer.sortingOrder = -1000;
                if (spriteMaterialOverride != null)
                {
                    _wallRenderer.sharedMaterial = spriteMaterialOverride;
                }
            }

            if (_propsRoot == null)
            {
                GameObject propsGo = new GameObject("Props");
                propsGo.transform.SetParent(sceneContainer, false);
                _propsRoot = propsGo.transform;
            }
        }

        private void ClearDynamicPropsAndPending()
        {
            _pendingFloorId = null;
            _pendingWallId = null;
            _pendingPropsByAssetId.Clear();

            if (_propsRoot == null) return;
            for (int i = _propsRoot.childCount - 1; i >= 0; i--)
            {
                Destroy(_propsRoot.GetChild(i).gameObject);
            }
        }

        private static SceneLayoutResponse ParseLayoutJsonSafe(string rawOutput)
        {
            if (string.IsNullOrWhiteSpace(rawOutput)) return null;

            string trimmed = Regex.Replace(rawOutput, @"<think>[\s\S]*?(</think>|$)", "", RegexOptions.IgnoreCase).Trim();
            trimmed = Regex.Replace(trimmed, @"^```(?:json)?\s*", "", RegexOptions.IgnoreCase);
            trimmed = Regex.Replace(trimmed, @"\s*```$", "");

            int start = trimmed.IndexOf('{');
            int end = trimmed.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                trimmed = trimmed.Substring(start, end - start + 1);
            }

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
