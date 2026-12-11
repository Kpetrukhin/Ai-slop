using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace GameAI.Scene25D
{
    public static class AssetCategory
    {
        public const string Floor = "floor";
        public const string Wall = "wall";
        public const string Prop = "prop";

        public static string Normalize(string rawCategory)
        {
            if (string.IsNullOrWhiteSpace(rawCategory)) return Prop;

            return rawCategory.Trim().ToLowerInvariant() switch
            {
                Floor => Floor,
                Wall => Wall,
                _ => Prop
            };
        }
    }

    [Serializable]
    public class AssetCatalogEntry
    {
        public string assetId;
        public string category = AssetCategory.Prop; // "floor", "wall", "prop"
        public List<string> tags = new List<string>();
        public float defaultScale = 1.5f;
        public string filePath;
    }

    [Serializable]
    public class AssetCatalogDatabase
    {
        public List<AssetCatalogEntry> assets = new List<AssetCatalogEntry>();
    }

    /// <summary>
    /// Управляет каталогом базовых и сгенерированных 2D-ассетов (assets_catalog.json),
    /// кэширует загруженные Texture2D/Sprite и формирует компактную сводку для промпта Qwen 2.5 3B.
    /// </summary>
    public class AssetCatalogManager : MonoBehaviour
    {
        [Header("Catalog Storage")]
        [SerializeField] private string catalogFileName = "assets_catalog.json";
        [SerializeField] private string generatedSpritesFolder = "GeneratedAssets";

        [Header("Base Assets Seed (Optional)")]
        [Tooltip("Базовые ассеты из Инспектора, добавляются при первом запуске если отсутствуют в JSON.")]
        [SerializeField] private List<AssetCatalogEntry> initialBaseAssets = new List<AssetCatalogEntry>();

        [Header("Sprite Import Defaults")]
        [SerializeField] private float spritePixelsPerUnit = 100f;
        [SerializeField] private FilterMode textureFilterMode = FilterMode.Bilinear;

        [Header("Chroma Key Defaults")]
        [SerializeField] private bool applyChromaKeyOnLoad = false;
        [SerializeField, Range(0.01f, 0.5f)] private float chromaKeyTolerance = 0.12f;
        [SerializeField, Range(0.005f, 0.25f)] private float chromaKeyEdgeSoftness = 0.06f;

        [Header("Tag Matching Cache")]
        [SerializeField, Range(0.2f, 1.0f)] private float tagSimilarityThreshold = 0.5f;

        private static readonly HashSet<string> StopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "the", "of", "in", "on", "at", "with", "and", "or", "for", "to",
            "2d", "flat", "illustration", "bold", "black", "outline", "isolated", "solid",
            "bright", "green", "background", "moody", "lighting", "game", "asset", "sprite", "prop"
        };

        private readonly Dictionary<string, AssetCatalogEntry> _entriesById =
            new Dictionary<string, AssetCatalogEntry>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Texture2D> _textureCache =
            new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Sprite> _spriteCache =
            new Dictionary<string, Sprite>(StringComparer.OrdinalIgnoreCase);

        private AssetCatalogDatabase _database = new AssetCatalogDatabase();
        private bool _isCatalogLoaded;

        public string CatalogFilePath => Path.Combine(Application.persistentDataPath, catalogFileName);
        public string GeneratedSpritesDirectory => Path.Combine(Application.persistentDataPath, generatedSpritesFolder);

        private void Awake()
        {
            LoadCatalog();
        }

        private void OnDestroy()
        {
            ClearRuntimeCaches();
        }

        /// <summary>
        /// Загружает assets_catalog.json из persistentDataPath (или копирует seed из StreamingAssets),
        /// объединяет с initialBaseAssets и перестраивает индекс быстрого поиска.
        /// </summary>
        public void LoadCatalog()
        {
            _database = new AssetCatalogDatabase();

            if (File.Exists(CatalogFilePath))
            {
                TryReadDatabaseFromFile(CatalogFilePath, out _database);
            }
            else
            {
                string streamingCatalogPath = Path.Combine(Application.streamingAssetsPath, catalogFileName);
                if (File.Exists(streamingCatalogPath))
                {
                    TryReadDatabaseFromFile(streamingCatalogPath, out _database);
                }
            }

            if (_database == null) _database = new AssetCatalogDatabase();
            if (_database.assets == null) _database.assets = new List<AssetCatalogEntry>();

            RebuildIndex();

            bool modified = false;
            if (initialBaseAssets != null)
            {
                for (int i = 0; i < initialBaseAssets.Count; i++)
                {
                    AssetCatalogEntry baseEntry = initialBaseAssets[i];
                    if (baseEntry == null || string.IsNullOrWhiteSpace(baseEntry.assetId)) continue;

                    if (!_entriesById.ContainsKey(baseEntry.assetId))
                    {
                        RegisterAssetInternal(CloneEntry(baseEntry));
                        modified = true;
                    }
                }
            }

            if (modified || !File.Exists(CatalogFilePath))
            {
                SaveCatalog();
            }

            _isCatalogLoaded = true;
        }

        /// <summary>
        /// Сохраняет актуальный каталог в assets_catalog.json.
        /// </summary>
        public void SaveCatalog()
        {
            try
            {
                string dir = Path.GetDirectoryName(CatalogFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonUtility.ToJson(_database, true);
                File.WriteAllText(CatalogFilePath, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[AssetCatalogManager] Ошибка сохранения {catalogFileName}: {ex.Message}");
            }
        }

        public bool HasAsset(string assetId)
        {
            EnsureCatalogLoaded();
            return !string.IsNullOrWhiteSpace(assetId) && _entriesById.ContainsKey(assetId.Trim());
        }

        public bool TryGetAsset(string assetId, out AssetCatalogEntry entry)
        {
            EnsureCatalogLoaded();
            if (string.IsNullOrWhiteSpace(assetId))
            {
                entry = null;
                return false;
            }
            return _entriesById.TryGetValue(assetId.Trim(), out entry);
        }

        /// <summary>
        /// Ищет в каталоге уже существующий ассет той же категории по пересечению тегов (без вызова sd-cli.exe).
        /// </summary>
        public bool TryFindSimilarAssetByTags(
            string category,
            IReadOnlyList<string> queryTags,
            out AssetCatalogEntry bestMatch,
            float minMatchScore = -1f)
        {
            EnsureCatalogLoaded();
            bestMatch = null;

            HashSet<string> queryTokens = NormalizeTokenSet(queryTags);
            if (queryTokens.Count == 0 || _database?.assets == null || _database.assets.Count == 0)
            {
                return false;
            }

            string normalizedCategory = string.IsNullOrWhiteSpace(category)
                ? string.Empty
                : AssetCategory.Normalize(category);
            float threshold = minMatchScore > 0f ? minMatchScore : tagSimilarityThreshold;
            float bestScore = 0f;

            for (int i = 0; i < _database.assets.Count; i++)
            {
                AssetCatalogEntry candidate = _database.assets[i];
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.assetId)) continue;

                if (!string.IsNullOrEmpty(normalizedCategory) &&
                    !string.Equals(AssetCategory.Normalize(candidate.category), normalizedCategory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string resolvedPath = ResolveAssetFilePath(candidate.filePath);
                if (string.IsNullOrEmpty(resolvedPath) || !File.Exists(resolvedPath))
                {
                    continue;
                }

                HashSet<string> candidateTokens = NormalizeTokenSet(candidate.tags);
                AddTokenizedText(candidateTokens, candidate.assetId);
                if (candidateTokens.Count == 0) continue;

                int matches = 0;
                foreach (string token in queryTokens)
                {
                    if (candidateTokens.Contains(token))
                    {
                        matches++;
                    }
                }

                if (matches == 0) continue;

                // F1-подобная метрика пересечения токенов
                float score = (2f * matches) / (queryTokens.Count + candidateTokens.Count);
                if (score >= threshold && score > bestScore)
                {
                    bestScore = score;
                    bestMatch = candidate;
                }
            }

            return bestMatch != null;
        }

        /// <summary>
        /// Ищет похожий ассет по тегам и ключевым словам из промпта.
        /// </summary>
        public bool TryFindSimilarAssetForPrompt(
            string category,
            string prompt,
            IReadOnlyList<string> extraTags,
            out AssetCatalogEntry bestMatch,
            float minMatchScore = -1f)
        {
            List<string> combined = ExtractTagsFromText(prompt);
            if (extraTags != null)
            {
                for (int i = 0; i < extraTags.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(extraTags[i]))
                    {
                        combined.Add(extraTags[i]);
                    }
                }
            }

            return TryFindSimilarAssetByTags(category, combined, out bestMatch, minMatchScore);
        }

        /// <summary>
        /// Проверяет каталог по assetId и тегам: если похожий ассет уже есть, возвращает его мгновенно.
        /// Иначе запускает LocalImageGenerator, чистит зелёный фон (для пропсов/стен), сохраняет PNG и обновляет JSON.
        /// </summary>
        public async Task<AssetCatalogEntry> GetOrGenerateAssetAsync(
            string assetId,
            string category,
            string prompt,
            List<string> tags,
            LocalImageGenerator generator,
            float defaultScale = 0f,
            CancellationToken cancellationToken = default)
        {
            EnsureCatalogLoaded();
            string normalizedCategory = AssetCategory.Normalize(category);

            // 1. Точное совпадение по assetId
            if (!string.IsNullOrWhiteSpace(assetId) && TryGetAsset(assetId, out AssetCatalogEntry exactEntry))
            {
                string exactPath = ResolveAssetFilePath(exactEntry.filePath);
                if (!string.IsNullOrEmpty(exactPath) && File.Exists(exactPath))
                {
                    return exactEntry;
                }
            }

            // 2. Поиск похожего ассета по тегам без запуска sd-cli.exe
            if (TryFindSimilarAssetForPrompt(normalizedCategory, prompt, tags, out AssetCatalogEntry similarEntry))
            {
                Debug.Log($"[AssetCatalogManager] Найден похожий ассет '{similarEntry.assetId}' по тегам — генерация пропущена.");
                return similarEntry;
            }

            if (generator == null)
            {
                Debug.LogWarning("[AssetCatalogManager] LocalImageGenerator не задан, нечего генерировать.");
                return null;
            }

            bool isProp = ChromaKeyProcessor.ShouldApplyChromaKey(normalizedCategory);
            Texture2D generatedTex = await generator.GenerateImageAsync(prompt, isProp, cancellationToken);
            if (generatedTex == null)
            {
                return null;
            }

            if (isProp)
            {
                Texture2D cleaned = ChromaKeyProcessor.RemoveSolidBackground(
                    generatedTex,
                    chromaKeyTolerance,
                    chromaKeyEdgeSoftness
                );
                if (cleaned != generatedTex)
                {
                    DestroyUnityObject(generatedTex);
                    generatedTex = cleaned;
                }
            }

            List<string> finalTags = (tags != null && tags.Count > 0)
                ? new List<string>(tags)
                : ExtractTagsFromText(prompt);

            string finalAssetId = !string.IsNullOrWhiteSpace(assetId)
                ? assetId.Trim()
                : $"{normalizedCategory}_{string.Join("_", finalTags.GetRange(0, Math.Min(3, finalTags.Count)))}";

            return SaveGeneratedAssetAndRegister(
                finalAssetId,
                normalizedCategory,
                finalTags,
                defaultScale,
                generatedTex
            );
        }

        public async Task<Texture2D> GetOrGenerateTextureAsync(
            string assetId,
            string category,
            string prompt,
            List<string> tags,
            LocalImageGenerator generator,
            float defaultScale = 0f,
            CancellationToken cancellationToken = default)
        {
            AssetCatalogEntry entry = await GetOrGenerateAssetAsync(
                assetId, category, prompt, tags, generator, defaultScale, cancellationToken);
            return entry != null ? GetOrLoadTexture(entry.assetId) : null;
        }

        /// <summary>
        /// Регистрирует новый ассет или обновляет существующий, сбрасывая устаревший кэш и сохраняя JSON.
        /// </summary>
        public void RegisterOrUpdateAsset(AssetCatalogEntry entry, bool saveImmediately = true)
        {
            EnsureCatalogLoaded();
            if (entry == null || string.IsNullOrWhiteSpace(entry.assetId)) return;

            RegisterAssetInternal(entry);
            InvalidateAssetCache(entry.assetId);

            if (saveImmediately)
            {
                SaveCatalog();
            }
        }

        /// <summary>
        /// Сохраняет PNG-байты сгенерированного изображения на диск, регистрирует запись в каталоге
        /// и сразу помещает готовую Texture2D в кэш.
        /// </summary>
        public AssetCatalogEntry SaveGeneratedAssetAndRegister(
            string assetId,
            string category,
            List<string> tags,
            float defaultScale,
            Texture2D processedTexture)
        {
            if (string.IsNullOrWhiteSpace(assetId) || processedTexture == null) return null;

            string safeId = SanitizeFileName(assetId.Trim());
            string normalizedCategory = AssetCategory.Normalize(category);

            if (!Directory.Exists(GeneratedSpritesDirectory))
            {
                Directory.CreateDirectory(GeneratedSpritesDirectory);
            }

            string relativePath = Path.Combine(generatedSpritesFolder, safeId + ".png");
            string fullPath = Path.Combine(Application.persistentDataPath, relativePath);

            byte[] pngBytes = processedTexture.EncodeToPNG();
            File.WriteAllBytes(fullPath, pngBytes);

            ConfigureTextureSettings(processedTexture, normalizedCategory);

            AssetCatalogEntry entry = new AssetCatalogEntry
            {
                assetId = assetId.Trim(),
                category = normalizedCategory,
                tags = tags != null ? new List<string>(tags) : new List<string>(),
                defaultScale = defaultScale > 0f ? defaultScale : GetFallbackScale(normalizedCategory),
                filePath = relativePath.Replace('\\', '/')
            };

            RegisterOrUpdateAsset(entry, saveImmediately: true);
            _textureCache[entry.assetId] = processedTexture;

            return entry;
        }

        /// <summary>
        /// Формирует компактный список доступных assetId и их тегов для промпта Qwen 2.5 3B.
        /// </summary>
        public string GetCatalogSummaryForPrompt()
        {
            EnsureCatalogLoaded();
            if (_database == null || _database.assets == null || _database.assets.Count == 0)
            {
                return "[AVAILABLE_ASSETS]: (empty)";
            }

            StringBuilder floors = new StringBuilder(128);
            StringBuilder walls = new StringBuilder(128);
            StringBuilder props = new StringBuilder(256);

            for (int i = 0; i < _database.assets.Count; i++)
            {
                AssetCatalogEntry entry = _database.assets[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.assetId)) continue;

                string tagStr = (entry.tags != null && entry.tags.Count > 0)
                    ? string.Join(", ", entry.tags)
                    : "generic";

                string line = $"- {entry.assetId} [{tagStr}]";
                string cat = AssetCategory.Normalize(entry.category);

                switch (cat)
                {
                    case AssetCategory.Floor:
                        floors.AppendLine(line);
                        break;
                    case AssetCategory.Wall:
                        walls.AppendLine(line);
                        break;
                    default:
                        props.AppendLine(line);
                        break;
                }
            }

            StringBuilder sb = new StringBuilder(512);
            sb.AppendLine("[AVAILABLE_ASSETS]");
            if (floors.Length > 0)
            {
                sb.AppendLine("floor:");
                sb.Append(floors);
            }
            if (walls.Length > 0)
            {
                sb.AppendLine("wall:");
                sb.Append(walls);
            }
            if (props.Length > 0)
            {
                sb.AppendLine("prop:");
                sb.Append(props);
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Загружает Texture2D по assetId с диска (с использованием кэша).
        /// </summary>
        public Texture2D GetOrLoadTexture(string assetId)
        {
            if (!TryGetAsset(assetId, out AssetCatalogEntry entry))
            {
                return null;
            }

            if (_textureCache.TryGetValue(entry.assetId, out Texture2D cached) && cached != null)
            {
                return cached;
            }

            string resolvedPath = ResolveAssetFilePath(entry.filePath);
            if (string.IsNullOrEmpty(resolvedPath) || !File.Exists(resolvedPath))
            {
                Debug.LogWarning($"[AssetCatalogManager] Файл спрайта не найден для '{entry.assetId}': {entry.filePath}");
                return null;
            }

            byte[] bytes = File.ReadAllBytes(resolvedPath);
            Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true)
            {
                name = entry.assetId
            };

            if (!tex.LoadImage(bytes, markNonReadable: false))
            {
                DestroyUnityObject(tex);
                Debug.LogWarning($"[AssetCatalogManager] Не удалось декодировать PNG для '{entry.assetId}'");
                return null;
            }

            string normalizedCategory = AssetCategory.Normalize(entry.category);
            if (applyChromaKeyOnLoad && ChromaKeyProcessor.ShouldApplyChromaKey(normalizedCategory))
            {
                Texture2D cleaned = ChromaKeyProcessor.RemoveSolidBackground(tex, chromaKeyTolerance, chromaKeyEdgeSoftness);
                if (cleaned != tex)
                {
                    DestroyUnityObject(tex);
                    tex = cleaned;
                }
            }

            ConfigureTextureSettings(tex, normalizedCategory);
            _textureCache[entry.assetId] = tex;
            return tex;
        }

        /// <summary>
        /// Возвращает готовый Sprite (с pivot внизу по центру для 2.5D-расстановки на полу) из кэша или с диска.
        /// </summary>
        public Sprite GetOrLoadSprite(string assetId)
        {
            if (!TryGetAsset(assetId, out AssetCatalogEntry entry))
            {
                return null;
            }

            if (_spriteCache.TryGetValue(entry.assetId, out Sprite cachedSprite) && cachedSprite != null)
            {
                return cachedSprite;
            }

            Texture2D tex = GetOrLoadTexture(entry.assetId);
            if (tex == null) return null;

            Sprite sprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0f),
                spritePixelsPerUnit,
                0,
                SpriteMeshType.FullRect
            );
            sprite.name = entry.assetId;

            _spriteCache[entry.assetId] = sprite;
            return sprite;
        }

        public static float GetFallbackScale(string category)
        {
            return AssetCategory.Normalize(category) switch
            {
                AssetCategory.Floor => 3f,
                AssetCategory.Wall => 5f,
                _ => 1.5f
            };
        }

        public string ResolveAssetFilePath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;

            string trimmed = rawPath.Trim();
            if (Path.IsPathRooted(trimmed) && File.Exists(trimmed))
            {
                return trimmed;
            }

            string persistentCandidate = Path.Combine(Application.persistentDataPath, trimmed);
            if (File.Exists(persistentCandidate)) return persistentCandidate;

            string streamingCandidate = Path.Combine(Application.streamingAssetsPath, trimmed);
            if (File.Exists(streamingCandidate)) return streamingCandidate;

            string assetsCandidate = Path.Combine(Application.dataPath, trimmed);
            if (File.Exists(assetsCandidate)) return assetsCandidate;

            return persistentCandidate;
        }

        private void RegisterAssetInternal(AssetCatalogEntry entry)
        {
            string key = entry.assetId.Trim();
            entry.assetId = key;
            entry.category = AssetCategory.Normalize(entry.category);
            if (entry.defaultScale <= 0f)
            {
                entry.defaultScale = GetFallbackScale(entry.category);
            }
            if (entry.tags == null)
            {
                entry.tags = new List<string>();
            }

            if (_entriesById.TryGetValue(key, out AssetCatalogEntry existing))
            {
                existing.category = entry.category;
                existing.defaultScale = entry.defaultScale;
                existing.filePath = entry.filePath;
                existing.tags = new List<string>(entry.tags);
            }
            else
            {
                _database.assets.Add(entry);
                _entriesById[key] = entry;
            }
        }

        private void RebuildIndex()
        {
            _entriesById.Clear();
            if (_database?.assets == null) return;

            for (int i = _database.assets.Count - 1; i >= 0; i--)
            {
                AssetCatalogEntry entry = _database.assets[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.assetId))
                {
                    _database.assets.RemoveAt(i);
                    continue;
                }

                entry.assetId = entry.assetId.Trim();
                entry.category = AssetCategory.Normalize(entry.category);
                if (entry.defaultScale <= 0f)
                {
                    entry.defaultScale = GetFallbackScale(entry.category);
                }
                _entriesById[entry.assetId] = entry;
            }
        }

        private void ConfigureTextureSettings(Texture2D tex, string normalizedCategory)
        {
            if (tex == null) return;
            tex.filterMode = textureFilterMode;
            tex.wrapMode = normalizedCategory == AssetCategory.Floor
                ? TextureWrapMode.Repeat
                : TextureWrapMode.Clamp;
        }

        private void InvalidateAssetCache(string assetId)
        {
            if (string.IsNullOrWhiteSpace(assetId)) return;

            if (_spriteCache.TryGetValue(assetId, out Sprite oldSprite))
            {
                DestroyUnityObject(oldSprite);
                _spriteCache.Remove(assetId);
            }

            if (_textureCache.TryGetValue(assetId, out Texture2D oldTex))
            {
                DestroyUnityObject(oldTex);
                _textureCache.Remove(assetId);
            }
        }

        private void ClearRuntimeCaches()
        {
            foreach (Sprite sprite in _spriteCache.Values)
            {
                DestroyUnityObject(sprite);
            }
            _spriteCache.Clear();

            foreach (Texture2D tex in _textureCache.Values)
            {
                DestroyUnityObject(tex);
            }
            _textureCache.Clear();
        }

        private static void DestroyUnityObject(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isEditor && !Application.isPlaying)
            {
                DestroyImmediate(obj);
            }
            else
            {
                Destroy(obj);
            }
        }

        private static bool TryReadDatabaseFromFile(string path, out AssetCatalogDatabase db)
        {
            db = null;
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return false;
                db = JsonUtility.FromJson<AssetCatalogDatabase>(json);
                return db != null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AssetCatalogManager] Не удалось прочитать каталог '{path}': {ex.Message}");
                return false;
            }
        }

        private static AssetCatalogEntry CloneEntry(AssetCatalogEntry src)
        {
            return new AssetCatalogEntry
            {
                assetId = src.assetId,
                category = AssetCategory.Normalize(src.category),
                tags = src.tags != null ? new List<string>(src.tags) : new List<string>(),
                defaultScale = src.defaultScale,
                filePath = src.filePath
            };
        }

        private void EnsureCatalogLoaded()
        {
            if (!_isCatalogLoaded)
            {
                LoadCatalog();
            }
        }

        public static List<string> ExtractTagsFromText(string text)
        {
            List<string> result = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddTokenizedText(seen, text);
            result.AddRange(seen);
            return result;
        }

        private static HashSet<string> NormalizeTokenSet(IReadOnlyList<string> rawTags)
        {
            HashSet<string> tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rawTags == null) return tokens;

            for (int i = 0; i < rawTags.Count; i++)
            {
                AddTokenizedText(tokens, rawTags[i]);
            }

            return tokens;
        }

        private static void AddTokenizedText(HashSet<string> target, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;

            StringBuilder word = new StringBuilder(24);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsLetterOrDigit(c))
                {
                    word.Append(char.ToLowerInvariant(c));
                }
                else if (word.Length > 0)
                {
                    TryAddToken(target, word.ToString());
                    word.Clear();
                }
            }

            if (word.Length > 0)
            {
                TryAddToken(target, word.ToString());
            }
        }

        private static void TryAddToken(HashSet<string> target, string token)
        {
            if (token.Length >= 2 && !StopWords.Contains(token))
            {
                target.Add(token);
            }
        }

        private static string SanitizeFileName(string rawName)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(rawName.Length);
            for (int i = 0; i < rawName.Length; i++)
            {
                char c = rawName[i];
                bool isInvalid = Array.IndexOf(invalid, c) >= 0 || char.IsWhiteSpace(c);
                sb.Append(isInvalid ? '_' : c);
            }
            return sb.ToString();
        }
    }
}
