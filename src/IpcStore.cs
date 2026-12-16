using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GameTranslator
{
    public class ArchiveInfo
    {
        public string Name;
        public string FilePath;
        public DateTime LastWriteTime;
        public bool IsUnsavedNew;
        // Filled by ListRecentArchives only
        public string Game;
        public int LineCount;
        public string LastLine;
    }

    public class IpcStore
    {
        public string RootDir { get; private set; }
        public string StateDir { get; private set; }
        public string ArchivesDir { get; private set; }
        public string InboxDir { get; private set; }
        public string OutboxDir { get; private set; }
        public string SnipsDir { get; private set; }
        public string CurrentPath { get; private set; }
        public string HistoryPath { get; private set; }
        public string HistoryName { get { return Path.GetFileNameWithoutExtension(HistoryPath ?? ""); } }
        public string GameId { get { lock (_lock) { return _gameId; } } }
        public string GameName { get { lock (_lock) { return _gameName; } } }
        public string PinnedPath { get; private set; }
        public string PrefsPath { get; private set; }
        public string LogPath { get; private set; }
        public string StopFlagPath { get; private set; }

        private readonly object _lock = new object();
        private bool _activeHistoryExistsOnDisk;
        private int _nextEventId = 1;
        private int _nextPinId = 1;
        private PinnedItem _currentPinned;
        private readonly List<HistoryEntry> _history = new List<HistoryEntry>();
        private readonly Dictionary<int, HistoryEntry> _byId = new Dictionary<int, HistoryEntry>();
        private readonly HashSet<int> _deletedIds = new HashSet<int>();
        private HistoryEntry _currentDialogue;
        private HistoryEntry _currentChoices;
        private int _pendingEventId;
        private string _gameId;
        private string _gameName;
        private string _glossaryExtends;
        private string _status = "starting";
        private string _ocrEngine = "windows_ocr";
        private bool _ocrFallback;
        private string _ocrFallbackReason = "";
        private sealed class CachedTranslation
        {
            public string SpeakerZh;
            public string Zh;
            public string JpFixed;
            public List<string> ChoicesZh;
        }

        private const int TranslationCacheCapacity = 500;
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, CachedTranslation>>> _translationCache =
            new Dictionary<string, LinkedListNode<KeyValuePair<string, CachedTranslation>>>(StringComparer.Ordinal);
        private readonly LinkedList<KeyValuePair<string, CachedTranslation>> _translationCacheOrder =
            new LinkedList<KeyValuePair<string, CachedTranslation>>();

        private GlossaryFile _glossary = new GlossaryFile();
        private bool _glossaryLoaded;
        private DateTime _glossaryMtime = DateTime.MinValue;
        private DateTime _baseGlossaryMtime = DateTime.MinValue;
        private BackendOption _activeBackend;
        private readonly DirectLlmClient _directLlm = new DirectLlmClient();

        public event Action<TranslationReply> TranslationReceived;
        public event Action<ControlCommand> CommandReceived;
        public event Action<string> BackendError;
        public event Action ArchiveListChanged;

        public BackendOption ActiveBackend { get { lock (_lock) { return _activeBackend; } } }

        private FileSystemWatcher _outboxWatcher;
        private readonly HashSet<string> _processedOutbox = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public IpcStore(string rootDir, string gameId, string gameName, string glossaryExtends = "")
        {
            RootDir = rootDir;
            _gameId = gameId;
            _gameName = gameName;
            _glossaryExtends = glossaryExtends ?? "";

            StateDir = Path.Combine(rootDir, "state");
            ArchivesDir = Path.Combine(StateDir, "archives");
            InboxDir = Path.Combine(StateDir, "ipc", "inbox");
            OutboxDir = Path.Combine(StateDir, "ipc", "outbox");
            SnipsDir = Path.Combine(StateDir, "snips");
            CurrentPath = Path.Combine(StateDir, "current.json");
            PinnedPath = Path.Combine(StateDir, "pinned.json");
            PrefsPath = Path.Combine(StateDir, "ui_prefs.json");
            LogPath = Path.Combine(StateDir, "daemon.log");
            StopFlagPath = Path.Combine(StateDir, "ipc", "stop.flag");

            Directory.CreateDirectory(ArchivesDir);
            Directory.CreateDirectory(InboxDir);
            Directory.CreateDirectory(OutboxDir);
            Directory.CreateDirectory(SnipsDir);

            // Clean stale IPC inbox/outbox & stop flag from previous runs
            ClearDirectorySafe(InboxDir);
            ClearDirectorySafe(OutboxDir);
            try { if (File.Exists(StopFlagPath)) File.Delete(StopFlagPath); } catch { }

            lock (_lock)
            {
                MigrateLegacyHistoryLocked();
                PurgeEmptyArchivesLocked();
                ResetToNewLazyHistoryLocked();
            }
            SaveCurrentState();
            StartOutboxWatcher();
        }

        private void ClearDirectorySafe(string dir)
        {
            try
            {
                foreach (var f in Directory.GetFiles(dir))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        private static bool IsNonEmptyFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var fi = new FileInfo(path);
                if (fi.Length == 0) return false;
                string txt = File.ReadAllText(path, Encoding.UTF8);
                return !string.IsNullOrWhiteSpace(txt);
            }
            catch { return false; }
        }

        private void MigrateLegacyHistoryLocked()
        {
            string legacy = Path.Combine(StateDir, "history.jsonl");
            if (!File.Exists(legacy)) return;
            try
            {
                if (!IsNonEmptyFile(legacy))
                {
                    File.Delete(legacy);
                    return;
                }
                DateTime ts = File.GetLastWriteTime(legacy);
                string dest = MakeUniqueArchivePathLocked(string.Format("{0}_{1:yyyyMMdd_HHmmss}", _gameId, ts));
                File.Move(legacy, dest);
                Log("Migrated legacy history.jsonl -> " + Path.GetFileName(dest));
            }
            catch (Exception ex)
            {
                Log("MigrateLegacyHistory error: " + ex.Message);
            }
        }

        private void PurgeEmptyArchivesLocked()
        {
            try
            {
                foreach (var f in Directory.GetFiles(ArchivesDir, "*.jsonl"))
                {
                    if (!IsNonEmptyFile(f))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch { }
        }

        private string MakeUniqueArchivePathLocked(string baseName)
        {
            string candidate = Path.Combine(ArchivesDir, baseName + ".jsonl");
            int n = 2;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(ArchivesDir, string.Format("{0}_{1}.jsonl", baseName, n++));
            }
            return candidate;
        }

        private void ResetToNewLazyHistoryLocked()
        {
            _history.Clear();
            _byId.Clear();
            _deletedIds.Clear();
            lock (_processedOutbox) { _processedOutbox.Clear(); }
            _currentDialogue = null;
            _currentChoices = null;
            _pendingEventId = 0;
            _nextEventId = 1;
            PrepareNewHistoryPathLocked();
        }

        private void PrepareNewHistoryPathLocked()
        {
            string baseName = string.Format("{0}_{1:yyyyMMdd_HHmmss}", _gameId, DateTime.Now);
            HistoryPath = MakeUniqueArchivePathLocked(baseName);
            _activeHistoryExistsOnDisk = false;
        }

        private void LoadHistoryFromPathLocked(string path)
        {
            _history.Clear();
            _byId.Clear();
            _deletedIds.Clear();
            lock (_processedOutbox) { _processedOutbox.Clear(); }
            _currentDialogue = null;
            _currentChoices = null;
            _pendingEventId = 0;
            _nextEventId = 1;
            HistoryPath = path;
            _activeHistoryExistsOnDisk = File.Exists(path) && IsNonEmptyFile(path);

            try
            {
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                int maxId = 0;
                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var e = JsonUtil.Deserialize<HistoryEntry>(line);
                        if (e != null)
                        {
                            if (e.id > maxId) maxId = e.id;
                            _byId[e.id] = e;
                            bool updated = false;
                            for (int hi = _history.Count - 1; hi >= 0; hi--)
                            {
                                if (_history[hi].id == e.id) { _history[hi] = e; updated = true; break; }
                            }
                            if (!updated)
                            {
                                _history.Add(e);
                                if (_history.Count > 300) _history.RemoveAt(0);
                            }
                            if (e.type == "dialogue") _currentDialogue = e;
                            StoreCachedTranslationLocked(e);
                        }
                    }
                    catch { }
                }
                _nextEventId = maxId + 1;
            }
            catch (Exception ex)
            {
                Log("LoadHistoryFromPath error: " + ex.Message);
            }
        }

        private bool AppendHistoryLineLocked(HistoryEntry entry)
        {
            bool justCreated = !_activeHistoryExistsOnDisk;
            try
            {
                Directory.CreateDirectory(ArchivesDir);
                File.AppendAllText(HistoryPath, JsonUtil.Serialize(entry) + Environment.NewLine, new UTF8Encoding(false));
                _activeHistoryExistsOnDisk = true;
            }
            catch (Exception ex)
            {
                Log("AppendHistoryLine error: " + ex.Message);
                justCreated = false;
            }
            return justCreated;
        }

        /// <summary>
        /// Deletes a single entry from memory, translation cache, and the active archive jsonl file on disk.
        /// </summary>
        public bool DeleteEntry(int entryId)
        {
            if (entryId <= 0) return false;
            bool removedAny = false;
            bool archiveTouched = false;
            lock (_lock)
            {
                _deletedIds.Add(entryId);
                HistoryEntry removed;
                if (_byId.TryGetValue(entryId, out removed))
                {
                    _byId.Remove(entryId);
                    removedAny = true;
                    RemoveCachedTranslationLocked(removed);
                }

                for (int i = _history.Count - 1; i >= 0; i--)
                {
                    if (_history[i].id == entryId)
                    {
                        if (removed == null) RemoveCachedTranslationLocked(_history[i]);
                        _history.RemoveAt(i);
                        removedAny = true;
                    }
                }

                if (_currentDialogue != null && _currentDialogue.id == entryId)
                {
                    _currentDialogue = null;
                    for (int i = _history.Count - 1; i >= 0; i--)
                    {
                        if (_history[i].type == "dialogue") { _currentDialogue = _history[i]; break; }
                    }
                }
                if (_currentChoices != null && _currentChoices.id == entryId)
                    _currentChoices = null;
                if (_pendingEventId == entryId)
                    _pendingEventId = 0;

                if (_activeHistoryExistsOnDisk && !string.IsNullOrEmpty(HistoryPath) && File.Exists(HistoryPath))
                {
                    try
                    {
                        string[] lines = File.ReadAllLines(HistoryPath, Encoding.UTF8);
                        var kept = new List<string>(lines.Length);
                        bool fileChanged = false;
                        foreach (var line in lines)
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            bool drop = false;
                            try
                            {
                                var e = JsonUtil.Deserialize<HistoryEntry>(line);
                                if (e != null && e.id == entryId) drop = true;
                            }
                            catch { }
                            if (drop) { fileChanged = true; removedAny = true; }
                            else kept.Add(line);
                        }
                        if (fileChanged)
                        {
                            if (kept.Count == 0)
                            {
                                File.Delete(HistoryPath);
                                _activeHistoryExistsOnDisk = false;
                            }
                            else
                            {
                                JsonUtil.WriteAtomic(HistoryPath, string.Join(Environment.NewLine, kept.ToArray()) + Environment.NewLine);
                            }
                            archiveTouched = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("DeleteEntry disk rewrite error: " + ex.Message);
                    }
                }

                if (removedAny) SaveCurrentStateLocked();
            }

            if (archiveTouched)
            {
                var ah = ArchiveListChanged;
                if (ah != null) ah();
            }
            if (removedAny) Log("Deleted history entry #" + entryId);
            return removedAny;
        }

        public List<ArchiveInfo> ListArchives()
        {
            var list = new List<ArchiveInfo>();
            lock (_lock)
            {
                PurgeEmptyArchivesLocked();
                try
                {
                    var files = Directory.GetFiles(ArchivesDir, "*.jsonl");
                    foreach (var f in files)
                    {
                        if (!IsNonEmptyFile(f)) continue;
                        list.Add(new ArchiveInfo
                        {
                            Name = Path.GetFileNameWithoutExtension(f),
                            FilePath = f,
                            LastWriteTime = File.GetLastWriteTime(f),
                            IsUnsavedNew = false,
                            Game = ArchiveGameOf(f)
                        });
                    }
                }
                catch { }

                list.Sort(delegate(ArchiveInfo a, ArchiveInfo b) { return b.LastWriteTime.CompareTo(a.LastWriteTime); });

                if (!_activeHistoryExistsOnDisk && !string.IsNullOrEmpty(HistoryPath))
                {
                    list.Insert(0, new ArchiveInfo
                    {
                        Name = Path.GetFileNameWithoutExtension(HistoryPath),
                        FilePath = HistoryPath,
                        LastWriteTime = DateTime.Now,
                        IsUnsavedNew = true,
                        Game = _gameId
                    });
                }
            }
            return list;
        }

        /// <summary>Game id of an archive: the "game" field of its first entry, else the file-name prefix.</summary>
        private string ArchiveGameOf(string path)
        {
            try
            {
                using (var sr = new StreamReader(path, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var e = JsonUtil.Deserialize<HistoryEntry>(line);
                        if (e != null && !string.IsNullOrEmpty(e.game)) return e.game;
                        break;
                    }
                }
            }
            catch { }
            string name = Path.GetFileNameWithoutExtension(path);
            return name.StartsWith(_gameId + "_", StringComparison.OrdinalIgnoreCase) ? _gameId : "";
        }

        /// <summary>
        /// Saved archives with game / line count / last line, newest first. When allGames is false only
        /// archives of the current game are returned.
        /// </summary>
        public List<ArchiveInfo> ListRecentArchives(int max, bool allGames)
        {
            var list = new List<ArchiveInfo>();
            lock (_lock)
            {
                PurgeEmptyArchivesLocked();
                try
                {
                    foreach (var f in Directory.GetFiles(ArchivesDir, "*.jsonl"))
                    {
                        if (!IsNonEmptyFile(f)) continue;
                        list.Add(new ArchiveInfo { Name = Path.GetFileNameWithoutExtension(f), FilePath = f, LastWriteTime = File.GetLastWriteTime(f) });
                    }
                }
                catch { }
            }
            list.Sort(delegate(ArchiveInfo a, ArchiveInfo b) { return b.LastWriteTime.CompareTo(a.LastWriteTime); });

            var result = new List<ArchiveInfo>();
            foreach (var a in list)
            {
                if (max > 0 && result.Count >= max) break;
                var ids = new HashSet<int>();
                HistoryEntry last = null;
                string game = null;
                try
                {
                    foreach (var line in File.ReadAllLines(a.FilePath, Encoding.UTF8))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        HistoryEntry e = null;
                        try { e = JsonUtil.Deserialize<HistoryEntry>(line); } catch { }
                        if (e == null) continue;
                        if (game == null && !string.IsNullOrEmpty(e.game)) game = e.game;
                        ids.Add(e.id);
                        if (e.type == "dialogue" || e.type == "choices") last = e;
                    }
                }
                catch { continue; }
                a.Game = game ?? ArchiveGameOf(a.FilePath) ?? "";
                if (!allGames && !string.Equals(a.Game, GameId, StringComparison.OrdinalIgnoreCase)) continue;
                a.LineCount = ids.Count;
                if (last != null)
                {
                    string text;
                    if (last.type == "choices")
                    {
                        var cl = (last.choices_zh != null && last.choices_zh.Count > 0)
                            ? last.choices_zh
                            : (last.choices ?? new List<string>());
                        text = "［選項］" + string.Join(" / ", cl.ToArray());
                    }
                    else
                    {
                        text = !string.IsNullOrEmpty(last.zh)
                            ? last.zh
                            : (!string.IsNullOrEmpty(last.jp_fixed) ? last.jp_fixed : last.jp);
                    }
                    string spk = !string.IsNullOrEmpty(last.speaker_zh) ? last.speaker_zh : last.speaker;
                    if (last.type != "choices" && !string.IsNullOrEmpty(spk)) text = spk + "：" + text;
                    a.LastLine = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                }
                else
                {
                    a.LastLine = "";
                }
                result.Add(a);
            }
            return result;
        }

        public bool SwitchHistory(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            lock (_lock)
            {
                if (string.Equals(filePath, HistoryPath, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!File.Exists(filePath)) return false;
                LoadHistoryFromPathLocked(filePath);
                SaveCurrentStateLocked();
            }
            Log("Switched history -> " + Path.GetFileName(filePath));
            var h = ArchiveListChanged;
            if (h != null) h();
            return true;
        }

        private static bool SanitizeArchiveName(string rawName, out string clean, out string error)
        {
            clean = "";
            error = "";
            if (string.IsNullOrWhiteSpace(rawName))
            {
                error = "名稱不可為空白";
                return false;
            }
            clean = rawName.Trim();
            if (clean.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(0, clean.Length - 6).Trim();
            foreach (char bad in Path.GetInvalidFileNameChars())
                clean = clean.Replace(bad, '_');
            clean = clean.Trim().TrimEnd('.');
            if (string.IsNullOrEmpty(clean))
            {
                error = "名稱包含無效字元";
                return false;
            }
            return true;
        }

        public bool RenameCurrentHistory(string newName, out string error)
        {
            string clean;
            if (!SanitizeArchiveName(newName, out clean, out error))
                return false;

            string targetPath = Path.Combine(ArchivesDir, clean + ".jsonl");
            lock (_lock)
            {
                if (string.Equals(targetPath, HistoryPath, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (File.Exists(targetPath))
                {
                    error = "已有同名紀錄檔";
                    return false;
                }
                try
                {
                    if (_activeHistoryExistsOnDisk && File.Exists(HistoryPath))
                    {
                        File.Move(HistoryPath, targetPath);
                    }
                    HistoryPath = targetPath;
                    SaveCurrentStateLocked();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
            Log("Renamed history -> " + clean);
            var h = ArchiveListChanged;
            if (h != null) h();
            return true;
        }

        /// <summary>
        /// Archives the current non-empty history (kept in state\archives\) and prepares a brand-new lazy
        /// history file (not created on disk until the first entry is actually written).
        /// </summary>
        public bool ArchiveAndStartNew()
        {
            bool archivedExisting = false;
            lock (_lock)
            {
                archivedExisting = _activeHistoryExistsOnDisk && _history.Count > 0;
                ResetToNewLazyHistoryLocked();
                SaveCurrentStateLocked();
            }
            Log(archivedExisting ? "Archived current history and prepared new lazy session: " + HistoryName : "Reset empty session (no empty archive created)");
            var h = ArchiveListChanged;
            if (h != null) h();
            return archivedExisting;
        }

        /// <summary>
        /// Starts a brand-new lazy history file, optionally using a custom archive name.
        /// </summary>
        public bool StartNewHistory(string customName, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(customName))
            {
                ArchiveAndStartNew();
                return true;
            }
            string clean;
            if (!SanitizeArchiveName(customName, out clean, out error))
                return false;

            string targetPath = Path.Combine(ArchivesDir, clean + ".jsonl");
            lock (_lock)
            {
                if (File.Exists(targetPath) && IsNonEmptyFile(targetPath))
                {
                    error = "已有同名紀錄檔，請換個名稱或直接從下方清單點選接續";
                    return false;
                }
                _history.Clear();
                _byId.Clear();
                _deletedIds.Clear();
                lock (_processedOutbox) { _processedOutbox.Clear(); }
                _currentDialogue = null;
                _currentChoices = null;
                _pendingEventId = 0;
                _nextEventId = 1;
                HistoryPath = targetPath;
                _activeHistoryExistsOnDisk = false;
                SaveCurrentStateLocked();
            }
            Log("Prepared new lazy named session: " + clean);
            var h = ArchiveListChanged;
            if (h != null) h();
            return true;
        }

        public void Log(string msg)
        {
            lock (_lock)
            {
                try
                {
                    string line = string.Format("{0:HH:mm:ss.fff} {1}{2}", DateTime.Now, msg, Environment.NewLine);
                    File.AppendAllText(LogPath, line, new UTF8Encoding(false));
                }
                catch { }
            }
        }

        public void SetStatus(string status)
        {
            lock (_lock)
            {
                _status = status;
                SaveCurrentStateLocked();
            }
        }

        public void SetOcrInfo(string engine, bool isFallback, string reason)
        {
            lock (_lock)
            {
                _ocrEngine = string.IsNullOrEmpty(engine) ? "windows_ocr" : engine;
                _ocrFallback = isFallback;
                _ocrFallbackReason = reason ?? "";
                SaveCurrentStateLocked();
            }
            if (isFallback)
                Log(string.Format("OCR [FALLBACK] engine={0} reason={1}", _ocrEngine, _ocrFallbackReason));
            else
                Log(string.Format("OCR active engine={0}", _ocrEngine));
        }

        public void SetGame(string gameId, string gameName, string glossaryExtends = "")
        {
            bool gameChanged;
            lock (_lock)
            {
                gameChanged = !string.Equals(_gameId, gameId, StringComparison.OrdinalIgnoreCase);
                _gameId = gameId;
                _gameName = gameName;
                _glossaryExtends = glossaryExtends ?? "";
                if (gameChanged)
                {
                    ClearTranslationCacheLocked();
                    _glossaryLoaded = false;
                    _glossaryMtime = DateTime.MinValue;
                    _baseGlossaryMtime = DateTime.MinValue;
                }
                ReloadGlossaryLocked();
                if (gameChanged) ResetToNewLazyHistoryLocked();
                SaveCurrentStateLocked();
            }
            if (gameChanged)
            {
                Log("Game changed -> " + gameId + ", history -> " + HistoryName);
                var h = ArchiveListChanged;
                if (h != null) h();
            }
        }

        public BackendsConfig LoadBackendsConfig()
        {
            string path = Path.Combine(RootDir, "config", "backends.json");
            var cfg = JsonUtil.LoadFile<BackendsConfig>(path);
            if (cfg != null && cfg.backends != null && cfg.backends.Count > 0) return cfg;
            cfg = new BackendsConfig();
            cfg.backends.Add(new BackendOption { id = "subagent_lite", label = "Agent · 輕量 (flash_lite / haiku)", mode = "subagent", tier = "flash_lite" });
            return cfg;
        }

        public void SetBackend(BackendOption backend, bool emitSwitchIfSubagent)
        {
            if (backend == null) return;
            BackendOption prev;
            lock (_lock)
            {
                prev = _activeBackend;
                _activeBackend = backend;
                if (prev != null && !string.Equals(prev.id, backend.id, StringComparison.OrdinalIgnoreCase))
                    ClearTranslationCacheLocked();
                SaveCurrentStateLocked();
            }
            Log("Backend selected: " + backend.id + " (" + backend.mode + "/" + (backend.tier ?? backend.base_url) + ")");
            if (emitSwitchIfSubagent && backend.mode == "subagent")
            {
                string prevTier = (prev != null && prev.mode == "subagent") ? prev.tier : "";
                if (!string.IsNullOrEmpty(prevTier) && prevTier != backend.tier)
                {
                    EmitSwitchModelEvent(backend.tier);
                }
            }
        }

        public void EmitSwitchModelEvent(string targetTier)
        {
            OcrEvent ev;
            lock (_lock)
            {
                int id = _nextEventId++;
                ev = new OcrEvent
                {
                    id = id,
                    timestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                    game = _gameId,
                    type = "switch_model",
                    target_tier = targetTier
                };
                string path = Path.Combine(InboxDir, string.Format("event_{0:D6}.json", id));
                JsonUtil.WriteAtomic(path, JsonUtil.Serialize(ev));
            }
            Log("Emitted switch_model -> " + targetTier);
        }

        private string GetGlossaryPathLocked()
        {
            return Path.Combine(RootDir, "games", _gameId, "glossary.json");
        }

        private string GetBaseGlossaryPathLocked()
        {
            if (string.IsNullOrWhiteSpace(_glossaryExtends)) return "";
            if (string.Equals(_glossaryExtends.Trim(), _gameId, StringComparison.OrdinalIgnoreCase)) return "";
            return Path.Combine(RootDir, "games", _glossaryExtends.Trim(), "glossary.json");
        }

        private void ReloadGlossaryLocked()
        {
            try
            {
                string basePath = GetBaseGlossaryPathLocked();
                string ownPath = GetGlossaryPathLocked();
                bool hasBase = !string.IsNullOrEmpty(basePath) && File.Exists(basePath);
                bool hasOwn = File.Exists(ownPath);
                DateTime baseMt = hasBase ? File.GetLastWriteTimeUtc(basePath) : DateTime.MinValue;
                DateTime ownMt = hasOwn ? File.GetLastWriteTimeUtc(ownPath) : DateTime.MinValue;

                if (baseMt == _baseGlossaryMtime && ownMt == _glossaryMtime && _glossary != null) return;

                var merged = new GlossaryFile { game = _gameId };
                var noteParts = new List<string>();
                if (hasBase)
                {
                    var b = JsonUtil.LoadFile<GlossaryFile>(basePath);
                    if (b != null)
                    {
                        if (!string.IsNullOrWhiteSpace(b.notes)) noteParts.Add(b.notes.Trim());
                        if (b.terms != null)
                        {
                            foreach (var kv in b.terms) merged.terms[kv.Key] = kv.Value;
                        }
                    }
                }
                if (hasOwn)
                {
                    var own = JsonUtil.LoadFile<GlossaryFile>(ownPath);
                    if (own != null)
                    {
                        if (!string.IsNullOrWhiteSpace(own.notes)) noteParts.Add(own.notes.Trim());
                        if (own.terms != null)
                        {
                            foreach (var kv in own.terms) merged.terms[kv.Key] = kv.Value;
                        }
                    }
                }
                merged.notes = string.Join("\n", noteParts.ToArray());
                bool wasLoaded = _glossaryLoaded;
                _glossary = merged;
                _glossaryLoaded = true;
                _baseGlossaryMtime = baseMt;
                _glossaryMtime = ownMt;
                if (wasLoaded) ClearTranslationCacheLocked();
            }
            catch (Exception ex)
            {
                Log("ReloadGlossary error: " + ex.Message);
            }
        }

        public string GetGlossaryNotes()
        {
            lock (_lock)
            {
                ReloadGlossaryLocked();
                return (_glossary.notes ?? "").Trim();
            }
        }

        public Dictionary<string, string> GetGlossaryTerms()
        {
            lock (_lock)
            {
                ReloadGlossaryLocked();
                return new Dictionary<string, string>(_glossary.terms);
            }
        }

        public void AddGlossaryTerm(string jp, string zh)
        {
            if (string.IsNullOrWhiteSpace(jp) || string.IsNullOrWhiteSpace(zh)) return;
            jp = jp.Trim();
            zh = zh.Trim();
            lock (_lock)
            {
                string path = GetGlossaryPathLocked();
                var own = File.Exists(path) ? (JsonUtil.LoadFile<GlossaryFile>(path) ?? new GlossaryFile()) : new GlossaryFile();
                if (own.terms == null) own.terms = new Dictionary<string, string>();
                own.game = _gameId;
                own.terms[jp] = zh;
                JsonUtil.WriteAtomic(path, JsonUtil.Serialize(own));
                _glossaryMtime = DateTime.MinValue;
                ReloadGlossaryLocked();
                ClearTranslationCacheLocked();
            }
            Log(string.Format("Glossary added: {0} -> {1}", jp, zh));
        }

        private Dictionary<string, string> MatchGlossaryTermsLocked(string speaker, string jp, List<string> choices, string question)
        {
            ReloadGlossaryLocked();
            var matched = new Dictionary<string, string>();
            if (_glossary == null || _glossary.terms == null || _glossary.terms.Count == 0) return matched;

            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(speaker)) sb.AppendLine(speaker);
            if (!string.IsNullOrEmpty(jp)) sb.AppendLine(jp);
            if (!string.IsNullOrEmpty(question)) sb.AppendLine(question);
            if (choices != null)
            {
                foreach (var c in choices) sb.AppendLine(c);
            }
            string combined = sb.ToString();
            if (string.IsNullOrEmpty(combined)) return matched;
            string compact = combined.Replace("\r", "").Replace("\n", "").Replace(" ", "").Replace("\u3000", "");

            foreach (var kv in _glossary.terms)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                if (combined.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0
                    || compact.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0)
                    matched[kv.Key] = kv.Value;
            }
            return matched;
        }

        private static string NormalizeCacheText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) continue;
                if (c == '\u00B7' || c == '\u2022' || c == '\uFF65') c = '\u30FB';
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static string BuildTranslationCacheKey(string gameId, string type, string speaker, string jp, List<string> choices)
        {
            string g = (gameId ?? "").Trim().ToLowerInvariant();
            if (type == "dialogue")
            {
                string bodyKey = NormalizeCacheText(jp);
                if (string.IsNullOrEmpty(bodyKey)) return "";
                string spkKey = NormalizeCacheText(speaker);
                return string.Format("{0}|dialogue|{1}|{2}", g, spkKey, bodyKey);
            }
            if (type == "choices")
            {
                if (choices == null || choices.Count == 0) return "";
                var parts = new List<string>(choices.Count);
                bool anyNonEmpty = false;
                for (int i = 0; i < choices.Count; i++)
                {
                    string p = NormalizeCacheText(choices[i]);
                    if (!string.IsNullOrEmpty(p)) anyNonEmpty = true;
                    parts.Add(p);
                }
                if (!anyNonEmpty) return "";
                return string.Format("{0}|choices|{1}", g, string.Join("\u001F", parts.ToArray()));
            }
            return "";
        }

        private void ClearTranslationCacheLocked()
        {
            if (_translationCache.Count > 0)
            {
                _translationCache.Clear();
                _translationCacheOrder.Clear();
            }
        }

        private void RemoveCacheKeyLocked(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            LinkedListNode<KeyValuePair<string, CachedTranslation>> existing;
            if (_translationCache.TryGetValue(key, out existing))
            {
                _translationCacheOrder.Remove(existing);
                _translationCache.Remove(key);
            }
        }

        private void RemoveCachedTranslationLocked(HistoryEntry entry)
        {
            if (entry == null) return;
            string g = !string.IsNullOrEmpty(entry.game) ? entry.game : _gameId;
            if (entry.type == "dialogue")
            {
                RemoveCacheKeyLocked(BuildTranslationCacheKey(g, "dialogue", entry.speaker, entry.jp, null));
                if (!string.IsNullOrWhiteSpace(entry.jp_fixed))
                    RemoveCacheKeyLocked(BuildTranslationCacheKey(g, "dialogue", entry.speaker, entry.jp_fixed, null));
            }
            else if (entry.type == "choices" && entry.choices != null && entry.choices.Count > 0)
            {
                RemoveCacheKeyLocked(BuildTranslationCacheKey(g, "choices", "", "", entry.choices));
            }
        }

        private CachedTranslation TryGetCachedTranslationLocked(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            LinkedListNode<KeyValuePair<string, CachedTranslation>> node;
            if (!_translationCache.TryGetValue(key, out node)) return null;
            if (node != _translationCacheOrder.First)
            {
                _translationCacheOrder.Remove(node);
                _translationCacheOrder.AddFirst(node);
            }
            return node.Value.Value;
        }

        private void PutCachedTranslationLocked(string key, CachedTranslation value)
        {
            if (string.IsNullOrEmpty(key) || value == null) return;
            LinkedListNode<KeyValuePair<string, CachedTranslation>> existing;
            if (_translationCache.TryGetValue(key, out existing))
            {
                _translationCacheOrder.Remove(existing);
                _translationCache.Remove(key);
            }
            var node = new LinkedListNode<KeyValuePair<string, CachedTranslation>>(new KeyValuePair<string, CachedTranslation>(key, value));
            _translationCacheOrder.AddFirst(node);
            _translationCache[key] = node;

            while (_translationCache.Count > TranslationCacheCapacity && _translationCacheOrder.Last != null)
            {
                var last = _translationCacheOrder.Last;
                _translationCacheOrder.RemoveLast();
                _translationCache.Remove(last.Value.Key);
            }
        }

        private void StoreCachedTranslationLocked(HistoryEntry entry)
        {
            if (entry == null) return;
            string g = !string.IsNullOrEmpty(entry.game) ? entry.game : _gameId;
            if (entry.type == "dialogue")
            {
                if (string.IsNullOrWhiteSpace(entry.zh)) return;
                var val = new CachedTranslation
                {
                    SpeakerZh = entry.speaker_zh ?? "",
                    Zh = entry.zh.Trim(),
                    JpFixed = entry.jp_fixed ?? "",
                    ChoicesZh = null
                };
                string key = BuildTranslationCacheKey(g, "dialogue", entry.speaker, entry.jp, null);
                if (!string.IsNullOrEmpty(key)) PutCachedTranslationLocked(key, val);
                if (!string.IsNullOrWhiteSpace(entry.jp_fixed))
                {
                    string fixedKey = BuildTranslationCacheKey(g, "dialogue", entry.speaker, entry.jp_fixed, null);
                    if (!string.IsNullOrEmpty(fixedKey) && fixedKey != key)
                        PutCachedTranslationLocked(fixedKey, val);
                }
            }
            else if (entry.type == "choices")
            {
                if (entry.choices == null || entry.choices.Count == 0) return;
                if (entry.choices_zh == null || entry.choices_zh.Count != entry.choices.Count) return;
                for (int i = 0; i < entry.choices_zh.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(entry.choices_zh[i])) return;
                }
                string key = BuildTranslationCacheKey(g, "choices", "", "", entry.choices);
                if (string.IsNullOrEmpty(key)) return;
                var val = new CachedTranslation
                {
                    SpeakerZh = "",
                    Zh = "",
                    JpFixed = "",
                    ChoicesZh = new List<string>(entry.choices_zh)
                };
                PutCachedTranslationLocked(key, val);
            }
        }

        public OcrEvent EmitEvent(string type, string speaker, string jp, List<string> choices, string imagePath, string note, string question = "", bool skipTranslation = false, bool bypassCache = false)
        {
            OcrEvent ev;
            BackendOption backend;
            string glossaryNotes;
            bool cacheHit = false;
            bool cacheCreatedFile = false;
            string cacheLogZh = "";
            lock (_lock)
            {
                int id = _nextEventId++;
                var matched = MatchGlossaryTermsLocked(speaker, jp, choices, question);
                glossaryNotes = _glossary != null ? _glossary.notes : "";
                backend = _activeBackend;

                ev = new OcrEvent
                {
                    id = id,
                    timestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                    game = _gameId,
                    type = type,
                    speaker = speaker ?? "",
                    jp = jp ?? "",
                    choices = choices != null ? new List<string>(choices) : new List<string>(),
                    image_path = imagePath ?? "",
                    note = note ?? "",
                    question = question ?? "",
                    ocr_engine = _ocrEngine,
                    ocr_fallback = _ocrFallback,
                    ocr_fallback_reason = _ocrFallbackReason,
                    matched_terms = matched,
                    recent_context = BuildRecentContextLocked(8)
                };

                var entry = new HistoryEntry
                {
                    id = id,
                    timestamp = ev.timestamp,
                    game = _gameId,
                    type = type,
                    speaker = ev.speaker,
                    speaker_zh = "",
                    jp = ev.jp,
                    jp_fixed = "",
                    zh = "",
                    choices = new List<string>(ev.choices),
                    choices_zh = new List<string>(),
                    image_path = ev.image_path,
                    notes = skipTranslation ? "log_only" : ev.note
                };

                _byId[id] = entry;
                if (type == "dialogue") _currentDialogue = entry;
                else if (type == "choices") _currentChoices = entry;

                if (skipTranslation)
                {
                    // Log-only mode: record raw JP into history immediately, never queue for translation
                    _history.Add(entry);
                    if (_history.Count > 300) _history.RemoveAt(0);
                    cacheCreatedFile = AppendHistoryLineLocked(entry);
                    SaveCurrentStateLocked();
                }
                else
                {
                    string cacheKey = bypassCache ? "" : BuildTranslationCacheKey(_gameId, type, ev.speaker, ev.jp, ev.choices);
                    CachedTranslation cached = TryGetCachedTranslationLocked(cacheKey);
                if (cached != null)
                {
                    if (type == "dialogue")
                    {
                        entry.speaker_zh = cached.SpeakerZh ?? "";
                        entry.zh = cached.Zh ?? "";
                        entry.jp_fixed = cached.JpFixed ?? "";
                        cacheLogZh = entry.zh;
                    }
                    else if (type == "choices" && cached.ChoicesZh != null)
                    {
                        entry.choices_zh = new List<string>(cached.ChoicesZh);
                        cacheLogZh = string.Join(" / ", entry.choices_zh.ToArray());
                    }
                    if (string.IsNullOrEmpty(entry.notes)) entry.notes = "cache_hit";

                    _history.Add(entry);
                    if (_history.Count > 300) _history.RemoveAt(0);
                    cacheCreatedFile = AppendHistoryLineLocked(entry);
                    SaveCurrentStateLocked();
                    cacheHit = true;
                }
                else
                {
                    _pendingEventId = id;
                    SaveCurrentStateLocked();

                    if (backend == null || backend.mode == "subagent")
                    {
                        string path = Path.Combine(InboxDir, string.Format("event_{0:D6}.json", id));
                        JsonUtil.WriteAtomic(path, JsonUtil.Serialize(ev));
                    }
                }
                }
            }
            if (skipTranslation)
            {
                Log(string.Format("Logged #{0} [{1}] (translation paused) spk='{2}' jp='{3}'", ev.id, ev.type, ev.speaker, Truncate(ev.jp, 40)));
                if (cacheCreatedFile)
                {
                    var ah = ArchiveListChanged;
                    if (ah != null) ah();
                }
                return ev;
            }
            if (cacheHit)
            {
                Log(string.Format("Cache hit #{0} [{1}] spk='{2}' jp='{3}' -> zh='{4}'",
                    ev.id, ev.type, ev.speaker, Truncate(ev.jp, 40), Truncate(cacheLogZh, 40)));
                if (cacheCreatedFile)
                {
                    var ah = ArchiveListChanged;
                    if (ah != null) ah();
                }
                return ev;
            }
            Log(string.Format("Emit #{0} [{1}] backend={2} terms={3} spk='{4}' jp='{5}'",
                ev.id, ev.type, backend != null ? backend.id : "subagent", ev.matched_terms.Count, ev.speaker, Truncate(ev.jp, 40)));

            if (backend != null && backend.mode == "openai_http")
            {
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        var reply = _directLlm.Translate(backend, ev, glossaryNotes);
                        if (reply != null)
                        {
                            if (ApplyTranslation(reply) != null)
                            {
                                var h = TranslationReceived;
                                if (h != null) h(reply);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("DirectLlm error (" + backend.id + "): " + ex.Message);
                        var eh = BackendError;
                        if (eh != null) eh(backend.label + " 連線失敗：" + ex.Message);
                    }
                });
            }
            return ev;
        }

        /// <summary>
        /// Dispatches a previously logged (untranslated) history entry for on-demand single-line translation
        /// without unpausing auto-translation or backfilling other paused lines.
        /// </summary>
        public bool RequestTranslateEntry(int entryId)
        {
            OcrEvent ev;
            BackendOption backend;
            string glossaryNotes;
            lock (_lock)
            {
                HistoryEntry entry;
                if (!_byId.TryGetValue(entryId, out entry) || entry == null) return false;
                if (entry.notes == "log_only") entry.notes = "";

                var matched = MatchGlossaryTermsLocked(entry.speaker, entry.jp, entry.choices, "");
                glossaryNotes = _glossary != null ? _glossary.notes : "";
                backend = _activeBackend;

                // Build read-only plain-text context from entries immediately preceding entryId
                int pos = -1;
                for (int i = 0; i < _history.Count; i++)
                {
                    if (_history[i].id == entryId) { pos = i; break; }
                }
                int endIdx = pos >= 0 ? pos : _history.Count;
                var ctx = BuildRecentContextLocked(8, endIdx);

                ev = new OcrEvent
                {
                    id = entry.id,
                    timestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                    game = _gameId,
                    type = entry.type,
                    speaker = entry.speaker ?? "",
                    jp = entry.jp ?? "",
                    choices = entry.choices != null ? new List<string>(entry.choices) : new List<string>(),
                    image_path = entry.image_path ?? "",
                    note = "on_demand_translate",
                    question = "",
                    ocr_engine = _ocrEngine,
                    ocr_fallback = _ocrFallback,
                    ocr_fallback_reason = _ocrFallbackReason,
                    matched_terms = matched,
                    recent_context = ctx
                };

                _pendingEventId = entry.id;
                SaveCurrentStateLocked();

                if (backend == null || backend.mode == "subagent")
                {
                    string path = Path.Combine(InboxDir, string.Format("event_{0:D6}.json", entry.id));
                    JsonUtil.WriteAtomic(path, JsonUtil.Serialize(ev));
                }
            }
            Log(string.Format("On-demand translate #{0} [{1}] backend={2}", ev.id, ev.type, backend != null ? backend.id : "subagent"));

            if (backend != null && backend.mode == "openai_http")
            {
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        var reply = _directLlm.Translate(backend, ev, glossaryNotes);
                        if (reply != null)
                        {
                            if (ApplyTranslation(reply) != null)
                            {
                                var h = TranslationReceived;
                                if (h != null) h(reply);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("DirectLlm error (" + backend.id + "): " + ex.Message);
                        var eh = BackendError;
                        if (eh != null) eh(backend.label + " 連線失敗：" + ex.Message);
                    }
                });
            }
            return true;
        }

        public void ClearCurrentChoices()
        {
            lock (_lock)
            {
                if (_currentChoices != null)
                {
                    _currentChoices = null;
                    SaveCurrentStateLocked();
                }
            }
        }

        public HistoryEntry ApplyTranslation(TranslationReply reply)
        {
            if (reply == null) return null;
            HistoryEntry entry = null;
            bool createdFile = false;
            lock (_lock)
            {
                if (_deletedIds.Contains(reply.id))
                {
                    if (_pendingEventId == reply.id) _pendingEventId = 0;
                    return null;
                }
                if (!_byId.TryGetValue(reply.id, out entry))
                {
                    entry = new HistoryEntry
                    {
                        id = reply.id,
                        timestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                        game = _gameId,
                        type = (reply.choices_zh != null && reply.choices_zh.Count > 0) ? "choices" : "dialogue"
                    };
                    _byId[reply.id] = entry;
                }

                if (!string.IsNullOrWhiteSpace(reply.speaker_zh)) entry.speaker_zh = reply.speaker_zh.Trim();
                if (!string.IsNullOrWhiteSpace(reply.zh)) entry.zh = reply.zh.Trim();
                if (!string.IsNullOrWhiteSpace(reply.jp_fixed)) entry.jp_fixed = reply.jp_fixed.Trim();
                if (reply.choices_zh != null && reply.choices_zh.Count > 0) entry.choices_zh = new List<string>(reply.choices_zh);
                if (!string.IsNullOrWhiteSpace(reply.answer)) entry.notes = reply.answer.Trim();
                else if (!string.IsNullOrWhiteSpace(reply.notes)) entry.notes = reply.notes.Trim();

                if ((entry.type == "snip" || entry.type == "snip_qa") && _currentPinned != null && (_currentPinned.event_id == reply.id || _currentPinned.event_id == 0))
                {
                    if (!string.IsNullOrWhiteSpace(reply.zh)) _currentPinned.zh = reply.zh.Trim();
                    if (!string.IsNullOrWhiteSpace(reply.answer)) _currentPinned.answer = reply.answer.Trim();
                    else if (!string.IsNullOrWhiteSpace(reply.zh)) _currentPinned.answer = reply.zh.Trim();
                    JsonUtil.WriteAtomic(PinnedPath, JsonUtil.Serialize(_currentPinned));
                }

                if (_pendingEventId == reply.id) _pendingEventId = 0;

                // Append/update in history list & jsonl
                bool exists = false;
                for (int i = _history.Count - 1; i >= 0; i--)
                {
                    if (_history[i].id == entry.id) { _history[i] = entry; exists = true; break; }
                }
                if (!exists)
                {
                    _history.Add(entry);
                    if (_history.Count > 300) _history.RemoveAt(0);
                }

                StoreCachedTranslationLocked(entry);
                createdFile = AppendHistoryLineLocked(entry);
                SaveCurrentStateLocked();
            }
            if (createdFile)
            {
                var ah = ArchiveListChanged;
                if (ah != null) ah();
            }
            Log(string.Format("Applied translation #{0}: zh='{1}' choices_zh={2}", reply.id, Truncate(reply.zh, 40), reply.choices_zh != null ? reply.choices_zh.Count : 0));
            return entry;
        }

        /// <summary>
        /// Direct in-memory reply submission from AgentGateway (zero PollOutbox latency).
        /// </summary>
        public void SubmitDirectReply(TranslationReply reply)
        {
            if (reply == null || reply.id <= 0) return;
            if (ApplyTranslation(reply) != null)
            {
                var handler = TranslationReceived;
                if (handler != null) handler(reply);
            }
        }

        public void WritePinned(string kind, int eventId, string speaker, string ocrText, string zh, string question, string answer, string imagePath, int[] rect, bool consumed = false)
        {
            lock (_lock)
            {
                var pin = new PinnedItem
                {
                    pin_id = _nextPinId++,
                    consumed = consumed,
                    kind = kind,
                    timestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                    game = _gameId,
                    event_id = eventId,
                    speaker = speaker ?? "",
                    ocr_text = ocrText ?? "",
                    zh = zh ?? "",
                    question = question ?? "",
                    answer = answer ?? "",
                    image_path = imagePath ?? "",
                    rect = rect,
                    current_dialogue = _currentDialogue,
                    recent_history = BuildRecentContextLocked(8)
                };
                _currentPinned = pin;
                JsonUtil.WriteAtomic(PinnedPath, JsonUtil.Serialize(pin));
            }
            Log(string.Format("Pinned [{0}] id={1} q='{2}' text='{3}'", kind, _nextPinId - 1, Truncate(question, 30), Truncate(ocrText, 40)));
        }

        public void ClearPinned()
        {
            lock (_lock)
            {
                _currentPinned = null;
                try { if (File.Exists(PinnedPath)) File.Delete(PinnedPath); } catch { }
            }
        }

        public void ClearHistory()
        {
            ArchiveAndStartNew();
        }

        public void WriteStopFlag()
        {
            try { JsonUtil.WriteAtomic(StopFlagPath, DateTime.Now.ToString("o")); } catch { }
        }

        public UiPrefs LoadPrefs()
        {
            try
            {
                var p = JsonUtil.LoadFile<UiPrefs>(PrefsPath);
                if (p != null) return p;
            }
            catch { }
            return new UiPrefs();
        }

        public void SavePrefs(UiPrefs prefs)
        {
            try { JsonUtil.WriteAtomic(PrefsPath, JsonUtil.Serialize(prefs)); } catch { }
        }

        public List<HistoryEntry> GetHistorySnapshot()
        {
            lock (_lock) { return new List<HistoryEntry>(_history); }
        }

        public HistoryEntry GetEntryById(int id)
        {
            lock (_lock)
            {
                HistoryEntry e;
                return _byId.TryGetValue(id, out e) ? e : null;
            }
        }

        private List<string> BuildRecentContextLocked(int maxCount, int upToExclusive = -1)
        {
            var list = new List<string>();
            int end = (upToExclusive >= 0 && upToExclusive <= _history.Count) ? upToExclusive : _history.Count;
            for (int i = end - 1; i >= 0 && list.Count < maxCount; i--)
            {
                var h = _history[i];
                // Exclude snip/snip_qa from dialogue translation context so vocab Q&A never pollutes story lines
                if (h == null || h.type == "snip" || h.type == "snip_qa") continue;
                if (h.type == "choices")
                {
                    string cJp = h.choices != null ? string.Join(" / ", h.choices.ToArray()) : "";
                    string cZh = (h.choices_zh != null && h.choices_zh.Count > 0) ? string.Join(" / ", h.choices_zh.ToArray()) : "";
                    if (string.IsNullOrWhiteSpace(cJp)) continue;
                    list.Add(string.IsNullOrWhiteSpace(cZh)
                        ? string.Format("[選項] {0} (未翻譯)", cJp)
                        : string.Format("[選項] {0} => {1}", cJp, cZh));
                }
                else
                {
                    string jp = !string.IsNullOrWhiteSpace(h.jp_fixed) ? h.jp_fixed : (h.jp ?? "");
                    if (string.IsNullOrWhiteSpace(jp)) continue;
                    jp = jp.Replace("\r", " ").Replace("\n", " ");
                    string spk = !string.IsNullOrWhiteSpace(h.speaker_zh) ? h.speaker_zh : (!string.IsNullOrWhiteSpace(h.speaker) ? h.speaker : "旁白");
                    if (string.IsNullOrWhiteSpace(h.zh))
                        list.Add(string.Format("[{0}] {1} (未翻譯)", spk, jp));
                    else
                        list.Add(string.Format("[{0}] {1} => {2}", spk, jp, h.zh.Replace("\r", " ").Replace("\n", " ")));
                }
            }
            list.Reverse();
            return list;
        }

        private void SaveCurrentState()
        {
            lock (_lock) { SaveCurrentStateLocked(); }
        }

        private void SaveCurrentStateLocked()
        {
            var cur = new CurrentState
            {
                game = _gameId,
                game_name = _gameName,
                status = _status,
                backend_id = _activeBackend != null ? _activeBackend.id : "subagent_lite",
                backend_label = _activeBackend != null ? _activeBackend.label : "Agent · 輕量",
                ocr_engine = _ocrEngine,
                ocr_fallback = _ocrFallback,
                ocr_fallback_reason = _ocrFallbackReason,
                history_file = HistoryPath ?? "",
                history_name = HistoryName ?? "",
                updated_at = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                current_dialogue = _currentDialogue,
                current_choices = _currentChoices,
                pending_event_id = _pendingEventId,
                pid = System.Diagnostics.Process.GetCurrentProcess().Id
            };
            JsonUtil.WriteAtomic(CurrentPath, JsonUtil.Serialize(cur));
        }

        private void StartOutboxWatcher()
        {
            _outboxWatcher = new FileSystemWatcher(OutboxDir, "*.json");
            _outboxWatcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime;
            _outboxWatcher.Created += delegate(object s, FileSystemEventArgs e) { ProcessOutboxFile(e.FullPath); };
            _outboxWatcher.Renamed += delegate(object s, RenamedEventArgs e) { ProcessOutboxFile(e.FullPath); };
            _outboxWatcher.EnableRaisingEvents = true;
        }

        public void PollOutbox()
        {
            try
            {
                string[] files = Directory.GetFiles(OutboxDir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                    ProcessOutboxFile(f);
            }
            catch { }
        }

        private void ProcessOutboxFile(string path)
        {
            if (string.IsNullOrEmpty(path) || path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
            if (path.IndexOf(".tmp.", StringComparison.OrdinalIgnoreCase) >= 0) return;

            lock (_processedOutbox)
            {
                if (_processedOutbox.Contains(path)) return;
                _processedOutbox.Add(path);
            }

            string text = null;
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        lock (_processedOutbox) { _processedOutbox.Remove(path); }
                        return;
                    }
                    text = File.ReadAllText(path, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(text)) break;
                }
                catch { }
                System.Threading.Thread.Sleep(25);
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                lock (_processedOutbox) { _processedOutbox.Remove(path); }
                return;
            }

            string fileName = Path.GetFileName(path);
            try { File.Delete(path); } catch { }

            try
            {
                if (fileName.StartsWith("reply_", StringComparison.OrdinalIgnoreCase))
                {
                    var reply = JsonUtil.Deserialize<TranslationReply>(text);
                    if (reply != null && reply.id > 0)
                    {
                        if (ApplyTranslation(reply) != null)
                        {
                            var handler = TranslationReceived;
                            if (handler != null) handler(reply);
                        }
                    }
                }
                else if (fileName.StartsWith("cmd_", StringComparison.OrdinalIgnoreCase))
                {
                    var cmd = JsonUtil.Deserialize<ControlCommand>(text);
                    if (cmd != null && !string.IsNullOrEmpty(cmd.action))
                    {
                        var handler = CommandReceived;
                        if (handler != null) handler(cmd);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("ProcessOutboxFile error (" + fileName + "): " + ex.Message);
            }
        }

        public void Dispose()
        {
            try
            {
                if (_outboxWatcher != null)
                {
                    _outboxWatcher.EnableRaisingEvents = false;
                    _outboxWatcher.Dispose();
                }
            }
            catch { }
            WriteStopFlag();
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }
}
