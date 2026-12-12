using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GameAI.Core;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace GameAI.Scene25D
{
    /// <summary>
    /// Локальный генератор 2D-ассетов на базе stable-diffusion.cpp (sd-cli.exe),
    /// оптимизированный под 16 ГБ ОЗУ и GTX 1650 (4 ГБ VRAM).
    /// </summary>
    public class LocalImageGenerator : MonoBehaviour
    {
        private const string PropStyleSuffix =
            "2D flat illustration, bold black outline, isolated on solid bright green #00FF00 background";
        private const string BackgroundStyleSuffix =
            "2D flat illustration, bold black outline, moody lighting";

        [Header("SD-Engine Paths (relative to Project Root)")]
        [SerializeField] private string engineFolderName = "SD-Engine";
        [SerializeField] private string executableName = "sd-cli.exe";
        [SerializeField] private string diffusionModelFileName = "z_image_turbo-Q2_K.gguf";
        [SerializeField] private string vaeFileName = "ae.safetensors";
        [SerializeField] private string llmNameContains = "Qwen3";

        [Header("Generation Settings (GTX 1650 / 4GB VRAM)")]
        [SerializeField] private int imageWidth = 256;
        [SerializeField] private int imageHeight = 256;
        [SerializeField, Range(1, 20)] private int steps = 4;
        [SerializeField] private bool overrideLegacy512WithFast256 = true;
        [SerializeField] private float cfgScale = 1.0f;
        [SerializeField] private float processTimeoutSeconds = 180f;
        [SerializeField] private bool logCliCommand = false;

        [Header("Editor Test")]
        [SerializeField] private string testPrompt = "old wooden tavern table";
        [SerializeField] private bool testIsProp = true;
        [SerializeField] private bool testApplyChromaKey = true;
        [SerializeField] private bool testSaveToCatalog = true;
        [SerializeField] private Texture2D lastGeneratedPreview;

        private static readonly SemaphoreSlim _globalProcessLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _generationLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();
        private int _activeGenerationCount;
        private int _syncPrimitivesDisposed;
        private volatile bool _isDisposed;

        private void Awake()
        {
            ApplyLegacyFastSettingsIfNeeded();
        }

        private void ApplyLegacyFastSettingsIfNeeded()
        {
            if (!overrideLegacy512WithFast256) return;

            if (imageWidth == 512 && imageHeight == 512)
            {
                imageWidth = 256;
                imageHeight = 256;
            }

            if (steps == 6)
            {
                steps = 4;
            }
        }

        private void OnDestroy()
        {
            _isDisposed = true;
            Thread.MemoryBarrier();

            // Сначала отменяем CTS, чтобы ожидающие задачи корректно вышли из WaitAsync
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

            TryDisposeSyncPrimitives();
        }

        private void TryDisposeSyncPrimitives()
        {
            if (!_isDisposed || Volatile.Read(ref _activeGenerationCount) > 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _syncPrimitivesDisposed, 1, 0) != 0)
            {
                return;
            }

            try
            {
                _generationLock.Dispose();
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

        /// <summary>
        /// Асинхронно генерирует 2D-изображение через sd-cli.exe и возвращает готовую Texture2D.
        /// Для пропсов дописывает стиль с зелёным фоном #00FF00, для фонов — moody lighting.
        /// </summary>
        public Task<Texture2D> GenerateImageAsync(string prompt, bool isProp)
        {
            return GenerateImageAsync(prompt, isProp, CancellationToken.None);
        }

        public async Task<Texture2D> GenerateImageAsync(
            string prompt,
            bool isProp,
            CancellationToken cancellationToken)
        {
            if (_isDisposed || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(prompt))
            {
                Debug.LogWarning("[LocalImageGenerator] Получен пустой промпт для генерации.");
                return null;
            }

            ApplyLegacyFastSettingsIfNeeded();

            // Все обращения к Application.* выполняем строго в главном потоке Unity
            DirectoryInfo projectRoot = Directory.GetParent(Application.dataPath);
            if (projectRoot == null)
            {
                Debug.LogError("[LocalImageGenerator] Не удалось определить корневую папку проекта.");
                return null;
            }

            string engineDir = Path.Combine(projectRoot.FullName, engineFolderName);
            string exePath = Path.Combine(engineDir, executableName);
            string diffusionModelPath = Path.Combine(engineDir, diffusionModelFileName);
            string vaePath = Path.Combine(engineDir, vaeFileName);
            string llmPath = FindQwenLlmPath(Application.streamingAssetsPath, llmNameContains);

            if (!ValidateRequiredFiles(exePath, diffusionModelPath, vaePath, llmPath))
            {
                return null;
            }

            string fullPrompt = BuildStyledPrompt(prompt, isProp);
            string tempDir = Application.temporaryCachePath;
            if (!Directory.Exists(tempDir))
            {
                Directory.CreateDirectory(tempDir);
            }

            string tempOutputPath = Path.Combine(tempDir, $"sd_gen_{Guid.NewGuid():N}.png");
            string arguments = BuildCliArguments(
                diffusionModelPath,
                vaePath,
                llmPath,
                fullPrompt,
                tempOutputPath
            );

            if (logCliCommand)
            {
                Debug.Log($"[LocalImageGenerator] Запуск: \"{exePath}\" {arguments}");
            }

            Interlocked.Increment(ref _activeGenerationCount);
            bool lockAcquired = false;
            bool globalLockAcquired = false;
            bool notifiedDispatcher = false;
            try
            {
                if (_isDisposed || cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                CancellationTokenSource linkedCts;
                try
                {
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancellationToken);
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }

                using (linkedCts)
                {
                    await _generationLock.WaitAsync(linkedCts.Token);
                    lockAcquired = true;

                    await _globalProcessLock.WaitAsync(linkedCts.Token);
                    globalLockAcquired = true;

                    if (_isDisposed || linkedCts.IsCancellationRequested)
                    {
                        return null;
                    }

                    AIAgentDispatcher.Instance?.NotifyImageGenerationStarted();
                    notifiedDispatcher = true;

                    bool success = await RunSdProcessAsync(exePath, engineDir, arguments, linkedCts.Token);
                    if (!success || _isDisposed || linkedCts.IsCancellationRequested)
                    {
                        return null;
                    }

                    if (!File.Exists(tempOutputPath))
                    {
                        Debug.LogError($"[LocalImageGenerator] sd-cli.exe завершился без создания файла: {tempOutputPath}");
                        return null;
                    }

                    byte[] pngBytes = File.ReadAllBytes(tempOutputPath);
                    if (pngBytes == null || pngBytes.Length == 0)
                    {
                        Debug.LogError("[LocalImageGenerator] Сгенерированный PNG-файл пуст.");
                        return null;
                    }

                    Texture2D texture = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true)
                    {
                        name = $"SD_{SanitizeTag(prompt)}",
                        filterMode = FilterMode.Bilinear,
                        wrapMode = isProp ? TextureWrapMode.Clamp : TextureWrapMode.Repeat
                    };

                    if (!texture.LoadImage(pngBytes, markNonReadable: false))
                    {
                        DestroyUnityObject(texture);
                        Debug.LogError("[LocalImageGenerator] Не удалось декодировать PNG в Texture2D.");
                        return null;
                    }

                    return texture;
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            catch (Exception ex)
            {
                if (_isDisposed || cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                Debug.LogError($"[LocalImageGenerator] Ошибка генерации: {ex.Message}");
                return null;
            }
            finally
            {
                TryDeleteFile(tempOutputPath);
                if (notifiedDispatcher)
                {
                    AIAgentDispatcher.Instance?.NotifyImageGenerationFinished();
                }

                if (globalLockAcquired)
                {
                    _globalProcessLock.Release();
                }

                if (lockAcquired)
                {
                    try
                    {
                        _generationLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                if (Interlocked.Decrement(ref _activeGenerationCount) == 0 && _isDisposed)
                {
                    TryDisposeSyncPrimitives();
                }
            }
        }

        [ContextMenu("Test Generate Image")]
        private async void TestGenerateImageContext()
        {
            Debug.Log($"[LocalImageGenerator] Тестовая генерация запущена: \"{testPrompt}\" (isProp={testIsProp})...");

            Texture2D generated = await GenerateImageAsync(testPrompt, testIsProp);
            if (generated == null)
            {
                Debug.LogWarning("[LocalImageGenerator] Тестовая генерация завершилась без результата.");
                return;
            }

            if (testIsProp && testApplyChromaKey)
            {
                Texture2D cleaned = ChromaKeyProcessor.RemoveSolidBackground(generated);
                if (cleaned != generated)
                {
                    DestroyUnityObject(generated);
                    generated = cleaned;
                }
            }

            lastGeneratedPreview = generated;

            if (testSaveToCatalog)
            {
                AssetCatalogManager catalog = FindFirstObjectByType<AssetCatalogManager>();
                if (catalog != null)
                {
                    string assetId = $"test_{SanitizeTag(testPrompt)}_{DateTime.Now:HHmmss}";
                    string category = testIsProp ? AssetCategory.Prop : AssetCategory.Floor;
                    var tags = AssetCatalogManager.ExtractTagsFromText(testPrompt);
                    AssetCatalogEntry entry = catalog.SaveGeneratedAssetAndRegister(
                        assetId,
                        category,
                        tags,
                        AssetCatalogManager.GetFallbackScale(category),
                        generated
                    );
                    if (entry != null)
                    {
                        Debug.Log($"[LocalImageGenerator] Тестовый ассет сохранён в каталог: {entry.assetId} ({entry.filePath})");
                    }
                }
            }

            Debug.Log($"[LocalImageGenerator] Тестовая генерация успешно завершена ({generated.width}x{generated.height}).");
        }

        public static string BuildStyledPrompt(string basePrompt, bool isProp)
        {
            string cleaned = basePrompt.Trim().TrimEnd(',', ' ');
            string suffix = isProp ? PropStyleSuffix : BackgroundStyleSuffix;
            return $"{cleaned}, {suffix}";
        }

        private string BuildCliArguments(
            string diffusionModelPath,
            string vaePath,
            string llmPath,
            string fullPrompt,
            string outputPath)
        {
            string escapedPrompt = fullPrompt
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("\"", "\\\"");

            string cfgText = cfgScale.ToString("0.0##", CultureInfo.InvariantCulture);

            return $"--diffusion-model \"{diffusionModelPath}\" " +
                   $"--vae \"{vaePath}\" " +
                   $"--llm \"{llmPath}\" " +
                   $"-p \"{escapedPrompt}\" " +
                   $"-o \"{outputPath}\" " +
                   $"-W {imageWidth} -H {imageHeight} " +
                   $"--steps {steps} " +
                   $"--cfg-scale {cfgText} " +
                   $"--offload-to-cpu --diffusion-fa --clip-on-cpu --vae-tiling";
        }

        private async Task<bool> RunSdProcessAsync(
            string exePath,
            string workingDir,
            string arguments,
            CancellationToken cancellationToken)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using Process process = new Process
            {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            StringBuilder stderrBuffer = new StringBuilder(512);
            TaskCompletionSource<int> exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    lock (stderrBuffer)
                    {
                        if (stderrBuffer.Length < 4096)
                        {
                            stderrBuffer.AppendLine(e.Data);
                        }
                    }
                }
            };
            // Вычитываем stdout, чтобы буфер пайпа никогда не переполнился
            process.OutputDataReceived += (_, _) => { };
            process.Exited += (_, _) =>
            {
                try
                {
                    exitTcs.TrySetResult(process.ExitCode);
                }
                catch
                {
                    exitTcs.TrySetResult(-1);
                }
            };

            if (!process.Start())
            {
                Debug.LogError($"[LocalImageGenerator] Не удалось запустить процесс: {exePath}");
                return false;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (process.HasExited)
            {
                exitTcs.TrySetResult(process.ExitCode);
            }

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (processTimeoutSeconds > 0f)
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(processTimeoutSeconds));
            }

            using (timeoutCts.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch
                {
                    // Игнорируем ошибку при завершении уже остановленного процесса
                }
                exitTcs.TrySetCanceled();
            }))
            {
                int exitCode;
                try
                {
                    exitCode = await exitTcs.Task;
                }
                catch (TaskCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    Debug.LogError($"[LocalImageGenerator] Таймаут генерации ({processTimeoutSeconds} сек).");
                    return false;
                }

                if (exitCode != 0)
                {
                    string errText;
                    lock (stderrBuffer)
                    {
                        errText = stderrBuffer.ToString().Trim();
                    }
                    Debug.LogError($"[LocalImageGenerator] sd-cli.exe завершился с кодом {exitCode}.\n{errText}");
                    return false;
                }

                return true;
            }
        }

        private static string FindQwenLlmPath(string streamingAssetsPath, string nameFilter)
        {
            if (string.IsNullOrEmpty(streamingAssetsPath) || !Directory.Exists(streamingAssetsPath))
            {
                return string.Empty;
            }

            const string requiredQwen3Substring = "Qwen3";
            string customFilter = string.IsNullOrWhiteSpace(nameFilter) ? requiredQwen3Substring : nameFilter.Trim();

            string[] ggufFiles = Directory.GetFiles(streamingAssetsPath, "*.gguf", SearchOption.AllDirectories);
            Array.Sort(ggufFiles, StringComparer.OrdinalIgnoreCase);

            string fallbackQwen3Path = string.Empty;
            for (int i = 0; i < ggufFiles.Length; i++)
            {
                string fullPath = ggufFiles[i];
                if (!string.Equals(Path.GetExtension(fullPath), ".gguf", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fileName = Path.GetFileName(fullPath);
                if (fileName.IndexOf(requiredQwen3Substring, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                if (fileName.IndexOf(customFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return fullPath;
                }

                if (string.IsNullOrEmpty(fallbackQwen3Path))
                {
                    fallbackQwen3Path = fullPath;
                }
            }

            return fallbackQwen3Path;
        }

        private static bool ValidateRequiredFiles(
            string exePath,
            string diffusionModelPath,
            string vaePath,
            string llmPath)
        {
            if (!File.Exists(exePath))
            {
                Debug.LogError($"[LocalImageGenerator] Не найден sd-cli.exe: {exePath}");
                return false;
            }
            if (!File.Exists(diffusionModelPath))
            {
                Debug.LogError($"[LocalImageGenerator] Не найдена модель диффузии: {diffusionModelPath}");
                return false;
            }
            if (!File.Exists(vaePath))
            {
                Debug.LogError($"[LocalImageGenerator] Не найден VAE файл: {vaePath}");
                return false;
            }
            if (string.IsNullOrEmpty(llmPath) || !File.Exists(llmPath))
            {
                Debug.LogError($"[LocalImageGenerator] Не найден .gguf энкодер с Qwen3 в имени внутри StreamingAssets ({Application.streamingAssetsPath}).");
                return false;
            }

            return true;
        }

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Игнорируем ошибку удаления временного файла
            }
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

        private static string SanitizeTag(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "asset";
            StringBuilder sb = new StringBuilder(24);
            for (int i = 0; i < raw.Length && sb.Length < 24; i++)
            {
                char c = raw[i];
                sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
            }
            return sb.ToString().Trim('_');
        }
    }
}