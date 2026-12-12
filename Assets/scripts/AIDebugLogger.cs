using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace GameAI.Core
{
    /// <summary>
    /// Лёгкий отладочный логгер запросов и полных неотрезанных ответов LLM.
    /// Пишет в Application.persistentDataPath/ai_debug_log.txt (очищая файл при каждом новом запуске игры)
    /// и выводит скроллящийся OnGUI-оверлей по нажатию клавиши F1.
    /// </summary>
    public class AIDebugLogger : MonoBehaviour
    {
        public static AIDebugLogger Instance { get; private set; }

        private const string LogFileName = "ai_debug_log.txt";
        private const int MaxOverlayEntries = 80;
        private const int MaxGuiChunkChars = 3000;

        private sealed class LogEntry
        {
            public int Id;
            public string Timestamp;
            public string AgentRole;
            public string AgentName;
            public string SystemPrompt;
            public string UserPrompt;
            public string RawResponse;
            public string ErrorMessage;
            public double ElapsedSeconds;
            public bool IsCompleted;
        }

        private static bool _fileInitializedForRun;

        private readonly object _sync = new object();
        private readonly List<LogEntry> _entries = new List<LogEntry>();

        private string _logFilePath;
        private int _nextId = 1;
        private int _lastSeenCount;

        // Состояние OnGUI-оверлея
        private bool _isVisible;
        private bool _showPrompts = true;
        private bool _autoScroll = true;
        private bool _onlyProblems;
        private Vector2 _scrollPosition;

        // Ленивые стили (инициализируются строго внутри OnGUI)
        private bool _stylesInitialized;
        private GUIStyle _backdropStyle;
        private GUIStyle _cardStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _metaStyle;
        private GUIStyle _sectionLabelStyle;
        private GUIStyle _textBlockStyle;
        private GUIStyle _statusOkStyle;
        private GUIStyle _statusWarnStyle;
        private GUIStyle _statusErrorStyle;
        private Texture2D _backdropTex;
        private Texture2D _cardTex;
        private Texture2D _textBgTex;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            Instance = null;
            _fileInitializedForRun = false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoBootstrap()
        {
            EnsureInstance();
        }

        public static AIDebugLogger EnsureInstance()
        {
            if (Instance != null)
            {
                return Instance;
            }

            AIDebugLogger existing = FindFirstObjectByType<AIDebugLogger>();
            if (existing != null)
            {
                Instance = existing;
                existing.InitializeFileIfNeeded();
                return existing;
            }

            GameObject go = new GameObject("AIDebugLogger");
            AIDebugLogger created = go.AddComponent<AIDebugLogger>();
            return created;
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);
            InitializeFileIfNeeded();
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }

            if (_backdropTex != null) Destroy(_backdropTex);
            if (_cardTex != null) Destroy(_cardTex);
            if (_textBgTex != null) Destroy(_textBgTex);
        }

        private void Update()
        {
            if (WasF1PressedThisFrame())
            {
                _isVisible = !_isVisible;
            }
        }

        private static bool WasF1PressedThisFrame()
        {
#if ENABLE_INPUT_SYSTEM
            if (Keyboard.current != null && Keyboard.current.f1Key.wasPressedThisFrame)
            {
                return true;
            }
#endif
#if ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetKeyDown(KeyCode.F1))
            {
                return true;
            }
#endif
            return false;
        }

        private void InitializeFileIfNeeded()
        {
            lock (_sync)
            {
                if (string.IsNullOrEmpty(_logFilePath))
                {
                    _logFilePath = Path.Combine(Application.persistentDataPath, LogFileName);
                }

                if (_fileInitializedForRun)
                {
                    return;
                }

                _fileInitializedForRun = true;

                try
                {
                    string directory = Path.GetDirectoryName(_logFilePath);
                    if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    string header =
                        $"=== AI DEBUG LOG | Session started at {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}" +
                        $"Log file: {_logFilePath}{Environment.NewLine}" +
                        $"======================================================================{Environment.NewLine}{Environment.NewLine}";

                    File.WriteAllText(_logFilePath, header, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[AIDebugLogger] Не удалось инициализировать файл лога: {ex.Message}");
                }
            }
        }

        public int BeginRequest(string agentRole, string agentName, string systemPrompt, string userPrompt)
        {
            lock (_sync)
            {
                if (string.IsNullOrEmpty(_logFilePath))
                {
                    // Если вызывается до Awake (на главном потоке путь уже должен быть задан, но на всякий случай страхуемся)
                    return -1;
                }

                int id = _nextId++;
                string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");

                LogEntry entry = new LogEntry
                {
                    Id = id,
                    Timestamp = timestamp,
                    AgentRole = string.IsNullOrWhiteSpace(agentRole) ? "UnknownRole" : agentRole,
                    AgentName = string.IsNullOrWhiteSpace(agentName) ? "null" : agentName,
                    SystemPrompt = systemPrompt ?? string.Empty,
                    UserPrompt = userPrompt ?? string.Empty,
                    RawResponse = string.Empty,
                    ErrorMessage = string.Empty,
                    ElapsedSeconds = 0d,
                    IsCompleted = false
                };

                _entries.Add(entry);
                if (_entries.Count > MaxOverlayEntries)
                {
                    _entries.RemoveAt(0);
                }

                StringBuilder sb = new StringBuilder(1024);
                sb.AppendLine($"---------------- REQUEST #{id} | {timestamp} ----------------");
                sb.AppendLine($"Role: {entry.AgentRole} | Agent: {entry.AgentName}");
                sb.AppendLine("[SYSTEM PROMPT]");
                sb.AppendLine(entry.SystemPrompt);
                sb.AppendLine("[USER PROMPT]");
                sb.AppendLine(entry.UserPrompt);
                sb.AppendLine();

                AppendToFileUnsafe(sb.ToString());
                return id;
            }
        }

        public void CompleteRequest(int requestId, string rawResponse, double elapsedSeconds, string errorMessage = null)
        {
            lock (_sync)
            {
                LogEntry target = null;
                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    if (_entries[i].Id == requestId)
                    {
                        target = _entries[i];
                        break;
                    }
                }

                string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
                string safeRaw = rawResponse ?? string.Empty;
                string safeError = errorMessage ?? string.Empty;

                if (target != null)
                {
                    target.RawResponse = safeRaw;
                    target.ElapsedSeconds = elapsedSeconds;
                    target.ErrorMessage = safeError;
                    target.IsCompleted = true;
                }

                string roleLabel = target != null ? target.AgentRole : "UnknownRole";
                StringBuilder sb = new StringBuilder(1024);
                sb.AppendLine($"---------------- RESPONSE #{requestId} | {timestamp} | Role: {roleLabel} | {elapsedSeconds:F2}s ----------------");
                if (!string.IsNullOrEmpty(safeError))
                {
                    sb.AppendLine($"[ERROR]: {safeError}");
                }
                sb.AppendLine($"[RAW OUTPUT ({safeRaw.Length} chars)]");
                sb.AppendLine(safeRaw);
                sb.AppendLine("======================================================================");
                sb.AppendLine();

                AppendToFileUnsafe(sb.ToString());
            }
        }

        private void AppendToFileUnsafe(string content)
        {
            if (string.IsNullOrEmpty(_logFilePath)) return;

            try
            {
                File.AppendAllText(_logFilePath, content, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AIDebugLogger] Ошибка записи в файл лога: {ex.Message}");
            }
        }

        private void OnGUI()
        {
            if (!_isVisible)
            {
                return;
            }

            EnsureGuiStyles();

            int previousDepth = GUI.depth;
            GUI.depth = -1000;

            float margin = 20f;
            Rect panelRect = new Rect(
                margin,
                margin,
                Mathf.Max(320f, Screen.width - margin * 2f),
                Mathf.Max(240f, Screen.height - margin * 2f)
            );

            GUILayout.BeginArea(panelRect, _backdropStyle);

            DrawToolbar();

            List<LogEntrySnapshot> snapshot = CaptureSnapshot(out int totalCount);
            if (_autoScroll && totalCount != _lastSeenCount)
            {
                _scrollPosition.y = float.MaxValue;
                _lastSeenCount = totalCount;
            }

            _scrollPosition = GUILayout.BeginScrollView(_scrollPosition, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));

            if (snapshot.Count == 0)
            {
                GUILayout.Label("Логи запросов LLM пока пусты. Запросы появятся здесь автоматически.", _metaStyle);
            }
            else
            {
                for (int i = 0; i < snapshot.Count; i++)
                {
                    DrawEntry(snapshot[i]);
                }
            }

            GUILayout.EndScrollView();
            GUILayout.EndArea();

            GUI.depth = previousDepth;
        }

        private void DrawToolbar()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("<b>AI Debug Log</b> [F1]", _headerStyle, GUILayout.Width(170f));

            _showPrompts = GUILayout.Toggle(_showPrompts, " Показывать промпты", GUILayout.Width(155f));
            _autoScroll = GUILayout.Toggle(_autoScroll, " Автоскролл", GUILayout.Width(115f));
            _onlyProblems = GUILayout.Toggle(_onlyProblems, " Только сбои / [0]", GUILayout.Width(145f));

            GUILayout.FlexibleSpace();

            if (GUILayout.Button("Копировать всё", GUILayout.Width(120f), GUILayout.Height(24f)))
            {
                GUIUtility.systemCopyBuffer = BuildClipboardDump();
            }

            if (GUILayout.Button("Очистить экран", GUILayout.Width(120f), GUILayout.Height(24f)))
            {
                lock (_sync)
                {
                    _entries.Clear();
                    _lastSeenCount = 0;
                }
            }

            if (GUILayout.Button("Закрыть [F1]", GUILayout.Width(105f), GUILayout.Height(24f)))
            {
                _isVisible = false;
            }
            GUILayout.EndHorizontal();

            GUILayout.Label($"Файл: {_logFilePath}", _metaStyle);
            GUILayout.Space(6f);
        }

        private void DrawEntry(LogEntrySnapshot entry)
        {
            bool hasProblem = IsProblematicResponse(entry);
            if (_onlyProblems && !hasProblem)
            {
                return;
            }

            GUILayout.BeginVertical(_cardStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"<b>#{entry.Id}</b> [{entry.Timestamp}] <b>{entry.AgentRole}</b> (LLMAgent: {entry.AgentName})", _headerStyle);
            GUILayout.FlexibleSpace();

            if (!entry.IsCompleted)
            {
                GUILayout.Label("PENDING...", _statusWarnStyle);
            }
            else if (!string.IsNullOrEmpty(entry.ErrorMessage))
            {
                GUILayout.Label($"ERROR ({entry.ElapsedSeconds:F2}s)", _statusErrorStyle);
            }
            else if (hasProblem)
            {
                GUILayout.Label($"SUSPECT ({entry.ElapsedSeconds:F2}s, {entry.RawResponse.Length} chars)", _statusWarnStyle);
            }
            else
            {
                GUILayout.Label($"OK ({entry.ElapsedSeconds:F2}s, {entry.RawResponse.Length} chars)", _statusOkStyle);
            }
            GUILayout.EndHorizontal();

            if (_showPrompts)
            {
                GUILayout.Label("SYSTEM PROMPT:", _sectionLabelStyle);
                DrawChunkedSelectableText(entry.SystemPrompt);

                GUILayout.Label("USER PROMPT:", _sectionLabelStyle);
                DrawChunkedSelectableText(entry.UserPrompt);
            }

            if (!string.IsNullOrEmpty(entry.ErrorMessage))
            {
                GUILayout.Label($"ERROR: {entry.ErrorMessage}", _statusErrorStyle);
            }

            GUILayout.Label("RAW RESPONSE (Qwen 3):", _sectionLabelStyle);
            if (!entry.IsCompleted)
            {
                GUILayout.Label("<Ожидание ответа модели...>", _metaStyle);
            }
            else if (string.IsNullOrEmpty(entry.RawResponse))
            {
                GUILayout.Label("<Пустая строка>", _statusWarnStyle);
            }
            else
            {
                DrawChunkedSelectableText(entry.RawResponse);
            }

            GUILayout.EndVertical();
            GUILayout.Space(6f);
        }

        private void DrawChunkedSelectableText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                GUILayout.Label("<пусто>", _metaStyle);
                return;
            }

            if (text.Length <= MaxGuiChunkChars)
            {
                GUILayout.TextArea(text, _textBlockStyle, GUILayout.ExpandWidth(true));
                return;
            }

            // Разбиваем сверхдлинные ответы на чанки, чтобы не превысить лимит вершин Unity IMGUI
            int offset = 0;
            while (offset < text.Length)
            {
                int remaining = text.Length - offset;
                int length = Mathf.Min(MaxGuiChunkChars, remaining);
                if (length < remaining)
                {
                    int newlineIdx = text.LastIndexOf('\n', offset + length - 1, length);
                    if (newlineIdx > offset + 256)
                    {
                        length = newlineIdx - offset + 1;
                    }
                }

                string chunk = text.Substring(offset, length);
                GUILayout.TextArea(chunk, _textBlockStyle, GUILayout.ExpandWidth(true));
                offset += length;
            }
        }

        private static bool IsProblematicResponse(LogEntrySnapshot entry)
        {
            if (!entry.IsCompleted) return false;
            if (!string.IsNullOrEmpty(entry.ErrorMessage)) return true;
            if (string.IsNullOrWhiteSpace(entry.RawResponse)) return true;

            string trimmed = entry.RawResponse.Trim();
            if (trimmed == "[0]" || trimmed.StartsWith("[0]", StringComparison.Ordinal)) return true;
            if (!trimmed.Contains("{")) return true;

            return false;
        }

        private struct LogEntrySnapshot
        {
            public int Id;
            public string Timestamp;
            public string AgentRole;
            public string AgentName;
            public string SystemPrompt;
            public string UserPrompt;
            public string RawResponse;
            public string ErrorMessage;
            public double ElapsedSeconds;
            public bool IsCompleted;
        }

        private List<LogEntrySnapshot> CaptureSnapshot(out int totalCount)
        {
            lock (_sync)
            {
                totalCount = _nextId - 1;
                List<LogEntrySnapshot> copy = new List<LogEntrySnapshot>(_entries.Count);
                for (int i = 0; i < _entries.Count; i++)
                {
                    LogEntry e = _entries[i];
                    copy.Add(new LogEntrySnapshot
                    {
                        Id = e.Id,
                        Timestamp = e.Timestamp,
                        AgentRole = e.AgentRole,
                        AgentName = e.AgentName,
                        SystemPrompt = e.SystemPrompt,
                        UserPrompt = e.UserPrompt,
                        RawResponse = e.RawResponse,
                        ErrorMessage = e.ErrorMessage,
                        ElapsedSeconds = e.ElapsedSeconds,
                        IsCompleted = e.IsCompleted
                    });
                }
                return copy;
            }
        }

        private string BuildClipboardDump()
        {
            List<LogEntrySnapshot> snapshot = CaptureSnapshot(out _);
            StringBuilder sb = new StringBuilder(4096);
            for (int i = 0; i < snapshot.Count; i++)
            {
                LogEntrySnapshot e = snapshot[i];
                sb.AppendLine($"=== #{e.Id} [{e.Timestamp}] Role: {e.AgentRole} | Agent: {e.AgentName} | {e.ElapsedSeconds:F2}s ===");
                sb.AppendLine("[SYSTEM PROMPT]");
                sb.AppendLine(e.SystemPrompt);
                sb.AppendLine("[USER PROMPT]");
                sb.AppendLine(e.UserPrompt);
                if (!string.IsNullOrEmpty(e.ErrorMessage))
                {
                    sb.AppendLine($"[ERROR]: {e.ErrorMessage}");
                }
                sb.AppendLine("[RAW RESPONSE]");
                sb.AppendLine(e.RawResponse);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        private void EnsureGuiStyles()
        {
            if (_stylesInitialized) return;
            _stylesInitialized = true;

            _backdropTex = MakeSolidTexture(new Color(0.05f, 0.06f, 0.09f, 0.94f));
            _cardTex = MakeSolidTexture(new Color(0.11f, 0.13f, 0.18f, 0.96f));
            _textBgTex = MakeSolidTexture(new Color(0.03f, 0.04f, 0.06f, 0.96f));

            _backdropStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(12, 12, 10, 10)
            };
            _backdropStyle.normal.background = _backdropTex;

            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(10, 10, 8, 8)
            };
            _cardStyle.normal.background = _cardTex;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true,
                fontSize = 13,
                wordWrap = false
            };
            _headerStyle.normal.textColor = new Color(0.95f, 0.96f, 1f);

            _metaStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                wordWrap = true
            };
            _metaStyle.normal.textColor = new Color(0.68f, 0.73f, 0.82f);

            _sectionLabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold
            };
            _sectionLabelStyle.normal.textColor = new Color(0.55f, 0.82f, 1f);

            _textBlockStyle = new GUIStyle(GUI.skin.textArea)
            {
                fontSize = 12,
                wordWrap = true,
                richText = false
            };
            _textBlockStyle.normal.background = _textBgTex;
            _textBlockStyle.focused.background = _textBgTex;
            _textBlockStyle.normal.textColor = new Color(0.92f, 0.94f, 0.97f);
            _textBlockStyle.focused.textColor = new Color(0.92f, 0.94f, 0.97f);

            _statusOkStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold
            };
            _statusOkStyle.normal.textColor = new Color(0.35f, 0.92f, 0.55f);

            _statusWarnStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold
            };
            _statusWarnStyle.normal.textColor = new Color(1f, 0.78f, 0.25f);

            _statusErrorStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                wordWrap = true
            };
            _statusErrorStyle.normal.textColor = new Color(1f, 0.35f, 0.35f);
        }

        private static Texture2D MakeSolidTexture(Color color)
        {
            Texture2D tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }
    }
}
