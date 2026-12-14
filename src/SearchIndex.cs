using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SpotSearch
{
    public sealed class SearchIndex : IDisposable
    {
        private const int IndexSchemaVersion = 2;

        private readonly object _lock = new object();
        private Dictionary<string, IndexedItem> _items = new Dictionary<string, IndexedItem>(StringComparer.OrdinalIgnoreCase);
        private List<IndexedItem> _virtualItems = new List<IndexedItem>();
        private IndexedItem[] _snapshot = new IndexedItem[0];
        private long _version;
        private long _snapshotVersion = -1;

        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private readonly UsageTracker _usage;
        private CancellationTokenSource _cts;
        private AppConfig _config;
        private List<string> _activeRoots = new List<string>();
        private volatile bool _dirty;
        private volatile bool _disposed;

        // Watcher events are batched so a burst of changes is handled once.
        private readonly ConcurrentDictionary<string, DateTime> _pendingUpserts = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _pendingDeletes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _changedDuringRebuild = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private Timer _pendingTimer;
        private Timer _saveTimer;
        private Timer _removableTimer;
        private Timer _rebuildDebounce;
        private Timer _drivesDebounce;

        // Background text extraction.
        private readonly ConcurrentQueue<IndexedItem> _contentQueue = new ConcurrentQueue<IndexedItem>();
        private int _activeContentWorkers;
        private int _contentDone;
        private readonly HashSet<string> _skipFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public event Action<string> StatusChanged;

        public bool IsIndexing { get; private set; }

        /// <summary>Files still waiting for their text to be read.</summary>
        public int PendingContentCount
        {
            get { return _contentQueue.Count + Volatile.Read(ref _activeContentWorkers); }
        }

        public int Count
        {
            get { lock (_lock) { return _items.Count; } }
        }

        public SearchIndex(UsageTracker usage)
        {
            _usage = usage;
        }

        private static readonly HashSet<string> DefaultSkippedDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$Recycle.Bin", "System Volume Information", "Windows", "WinSxS",
            "WindowsApps", "Recovery", "PerfLogs", "MSOCache", "Config.Msi", "$WinREAgent", "$SysReset",
            "node_modules", ".git", "__pycache__", ".venv", "venv",
            ".gradle", ".android", "Packages", "WinGet"
        };

        private static readonly string[] DefaultSkippedPathFragments =
        {
            @"\AppData\Local\Temp",
            @"\AppData\Local\Google\Chrome",
            @"\AppData\Local\BraveSoftware",
            @"\AppData\Local\Microsoft\Edge",
            @"\AppData\Local\Mozilla\Firefox",
            @"\AppData\Local\Packages",
            @"\AppData\Local\SpotSearch",
            @"\ProgramData\Microsoft",
            @"\ProgramData\Package Cache"
        };

        // Files under these folders are still found by NAME, but the text inside them is not read
        // or kept in memory. They hold program internals (app caches, SDKs, Office/Blender/Acrobat
        // resources, drivers): most of the 4 GB of RAM SpotSearch used was their .js/.py/.xml text.
        private static readonly string[] ContentSkippedPathFragments =
        {
            @"\AppData\", @"\Program Files\", @"\Program Files (x86)\", @"\ProgramData\",
            @":\Windows\", @":\DRIVER\", @":\Drivers\", @"\Temp\", @"\site-packages\", @"\dist-packages\"
        };

        public static bool IsContentSkippedPath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            foreach (var frag in ContentSkippedPathFragments)
            {
                if (fullPath.IndexOf(frag, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        public static ItemKind ClassifyExtension(string ext, bool isFolder)
        {
            if (isFolder) return ItemKind.Folder;
            if (string.IsNullOrEmpty(ext)) return ItemKind.Other;
            switch (ext.ToLowerInvariant())
            {
                case ".pdf":
                    return ItemKind.Pdf;
                case ".doc": case ".docx": case ".docm": case ".dot": case ".odt": case ".rtf": case ".txt": case ".md": case ".epub": case ".mobi":
                case ".ppt": case ".pptx": case ".pptm": case ".pps": case ".odp": case ".msg":
                    return ItemKind.Document;
                case ".xls": case ".xlsx": case ".xlsm": case ".xlt": case ".csv": case ".ods": case ".tsv":
                    return ItemKind.Spreadsheet;
                case ".jpg": case ".jpeg": case ".png": case ".gif": case ".webp": case ".bmp": case ".heic": case ".svg": case ".ico": case ".tif": case ".tiff":
                    return ItemKind.Image;
                case ".mp4": case ".mov": case ".mkv": case ".avi": case ".webm": case ".flv": case ".wmv": case ".m4v": case ".insv": case ".insp":
                    return ItemKind.Video;
                case ".mp3": case ".wav": case ".m4a": case ".flac": case ".aac": case ".ogg": case ".wma":
                    return ItemKind.Audio;
                case ".exe": case ".msi": case ".apk": case ".appx": case ".msix": case ".lnk":
                    return ItemKind.Program;
                case ".zip": case ".rar": case ".7z": case ".tar": case ".gz": case ".tgz": case ".txz": case ".xz":
                    return ItemKind.Archive;
                case ".py": case ".ps1": case ".bat": case ".cmd": case ".vbs": case ".sh": case ".js": case ".ts": case ".cs": case ".json": case ".xml":
                case ".html": case ".htm": case ".css": case ".sql": case ".java": case ".cpp": case ".c": case ".h": case ".go": case ".rs":
                    return ItemKind.Code;
                default:
                    return ItemKind.Other;
            }
        }

        // ------------------------------------------------------------------ lifecycle

        public void Initialize(AppConfig config)
        {
            _config = config;
            LoadSkipList();
            LoadFromDisk();
            Task.Run(() => LoadVirtualItems());
            StartRebuild();
            // Timer callbacks run on background threads, where an unhandled error closes the whole app,
            // so every one of them goes through Log.Guard.
            _pendingTimer = new Timer(_ => Log.Guard("file changes", ProcessPending), null, 1000, 1000);
            _saveTimer = new Timer(_ => Log.Guard("save index", () => { if (_dirty && !IsIndexing) SaveToDisk(); }), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
            _removableTimer = new Timer(_ => Log.Guard("USB rescan", RescanRemovableRoots), null, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(20));
        }

        public void Reindex(AppConfig config)
        {
            _config = config;
            StartRebuild();
        }

        public void ReloadApps()
        {
            Task.Run(() => LoadVirtualItems());
        }

        /// <summary>Called when a drive is plugged in or removed (debounced).</summary>
        public void NotifyDrivesChanged()
        {
            if (_drivesDebounce != null) _drivesDebounce.Dispose();
            _drivesDebounce = new Timer(_ => Log.Guard("drive change", ApplyDriveChanges), null, 3000, Timeout.Infinite);
        }

        private void ScheduleRebuild(int delayMs)
        {
            if (_rebuildDebounce != null) _rebuildDebounce.Dispose();
            _rebuildDebounce = new Timer(_ => Log.Guard("scheduled re-index", StartRebuild), null, delayMs, Timeout.Infinite);
        }

        private void RaiseStatus(string msg)
        {
            var handler = StatusChanged;
            if (handler != null) handler(msg);
        }

        private void Touch()
        {
            Interlocked.Increment(ref _version);
            _dirty = true;
        }

        private void LoadVirtualItems()
        {
            var list = new List<IndexedItem>();
            try { list.AddRange(AppProvider.LoadApps()); } catch { }
            try { list.AddRange(SettingsProvider.LoadSettings()); } catch { }
            lock (_lock) { _virtualItems = list; }
            Interlocked.Increment(ref _version);
        }

        // ------------------------------------------------------------------ full rebuild

        private void StartRebuild()
        {
            if (_disposed || _config == null) return;
            if (_cts != null) { try { _cts.Cancel(); } catch { } }
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var cfg = _config;

            int gen = Interlocked.Increment(ref _rebuildGeneration);
            Task.Run(() =>
            {
                IsIndexing = true;
                _changedDuringRebuild.Clear();
                IndexedItem dummy;
                while (_contentQueue.TryDequeue(out dummy)) { }
                try
                {
                    var roots = ConfigManager.GetEffectiveRoots(cfg);
                    Log.Info("index scan started: " + string.Join(", ", roots));
                    RaiseStatus("Scanning "+ string.Join(", ", roots.Take(4)) + (roots.Count > 4 ? "..." : "") + " ...");

                    Dictionary<string, IndexedItem> oldMap;
                    lock (_lock) { oldMap = new Dictionary<string, IndexedItem>(_items, StringComparer.OrdinalIgnoreCase); }

                    var started = DateTime.UtcNow;
                    var newMap = new Dictionary<string, IndexedItem>(Math.Max(1024, oldMap.Count), StringComparer.OrdinalIgnoreCase);
                    var needContent = new List<IndexedItem>();
                    ScanInto(roots, cfg, p => { IndexedItem it; oldMap.TryGetValue(p, out it); return it; }, newMap, needContent, token,
                        n => RaiseStatus(string.Format("Scanning... {0:N0} items found", n)));
                    if (token.IsCancellationRequested) return;

                    lock (_lock)
                    {
                        _items = newMap;
                        _activeRoots = roots;
                    }
                    Touch();
                    if (gen == Volatile.Read(ref _rebuildGeneration)) IsIndexing = false; // scanning done; text extraction runs on
                    SetupWatchers(roots);

                    // Re-apply anything that changed while the scan was running.
                    foreach (var p in _changedDuringRebuild.Keys.ToList())
                    {
                        if (File.Exists(p) || Directory.Exists(p)) _pendingUpserts[p] = DateTime.MinValue;
                        else _pendingDeletes[p] = 0;
                    }
                    _changedDuringRebuild.Clear();

                    double secs = (DateTime.UtcNow - started).TotalSeconds;
                    RaiseStatus(string.Format("Indexed {0:N0} items in {1:N0}s", newMap.Count, secs));
                    Log.Info(string.Format("index scan done: {0:N0} items in {1:N1} s, {2:N0} files to read", newMap.Count, secs, needContent.Count));

                    if (cfg.IndexContent)
                    {
                        Interlocked.Exchange(ref _contentDone, 0);
                        foreach (var it in needContent) _contentQueue.Enqueue(it);
                        RunContentWorkers(token);
                    }
                    else
                    {
                        // Content search turned off: drop stored text to free memory.
                        foreach (var it in newMap.Values) { it.Content = string.Empty; it.ContentIndexed = false; }
                    }

                    if (!token.IsCancellationRequested)
                    {
                        SaveToDisk();
                        oldMap = null;
                        needContent = null;
                        // Hand the memory used by the previous index back to Windows (once per rebuild).
                        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect();
                        RaiseStatus(string.Format("Ready • {0:N0} files & folders indexed", Count));
                        Log.Info(string.Format("index ready: {0:N0} items, memory {1:N0} MB", Count, System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576));
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("index scan", ex);
                    RaiseStatus("Index warning: " + ex.Message);
                }
                finally
                {
                    if (gen == Volatile.Read(ref _rebuildGeneration)) IsIndexing = false;
                }
            }, token);
        }

        private int _rebuildGeneration;

        /// <summary>Forces text to be read again for matching files (after turning on OCR or old Office files).</summary>
        public void InvalidateContent(Func<IndexedItem, bool> matches)
        {
            lock (_lock)
            {
                foreach (var it in _items.Values)
                {
                    if (!it.IsFolder && matches(it)) { it.ContentIndexed = false; it.Content = string.Empty; }
                }
            }
            Touch();
        }

        /// <summary>True when the folder holding this path is indexed (or is a searched root).</summary>
        private bool IsParentIndexed(string fullPath)
        {
            string parent;
            try { parent = Path.GetDirectoryName(fullPath); } catch { return false; }
            if (string.IsNullOrEmpty(parent)) return false;
            lock (_lock)
            {
                if (_items.ContainsKey(parent)) return true;
                string p = parent.TrimEnd('\\');
                foreach (var r in _activeRoots)
                    if (string.Equals(r.TrimEnd('\\'), p, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// Walks the given roots with several threads. Uses the directory listing data directly, so
        /// no extra disk call is made per file.
        /// </summary>
        private void ScanInto(
            List<string> roots,
            AppConfig cfg,
            Func<string, IndexedItem> previous,
            Dictionary<string, IndexedItem> target,
            List<IndexedItem> needContent,
            CancellationToken token,
            Action<int> progress)
        {
            var queue = new ConcurrentQueue<string>();
            int pending = 0;
            int found = 0;
            foreach (var r in roots)
            {
                if (Directory.Exists(r)) { Interlocked.Increment(ref pending); queue.Enqueue(r); }
            }

            var excluded = (cfg.ExcludedFolders ?? new List<string>()).Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
            int workers = Math.Max(2, Math.Min(6, Environment.ProcessorCount));
            var results = new ConcurrentBag<KeyValuePair<List<IndexedItem>, List<IndexedItem>>>();
            var threads = new List<Thread>();
            var lastReport = DateTime.UtcNow;

            for (int w = 0; w < workers; w++)
            {
                var th = new Thread(() =>
                {
                    var local = new List<IndexedItem>(4096);
                    var localContent = new List<IndexedItem>();
                    while (!token.IsCancellationRequested)
                    {
                        string dir;
                        if (!queue.TryDequeue(out dir))
                        {
                            if (Volatile.Read(ref pending) == 0) break;
                            Thread.Sleep(1);
                            continue;
                        }
                        try
                        {
                            ScanOneDirectory(dir, cfg, excluded, previous, local, localContent, queue, ref pending);
                        }
                        catch { }
                        finally
                        {
                            Interlocked.Decrement(ref pending);
                        }

                        int n = Interlocked.Add(ref found, 0);
                        if (progress != null && local.Count % 2000 == 0 && (DateTime.UtcNow - lastReport).TotalMilliseconds > 700)
                        {
                            lastReport = DateTime.UtcNow;
                            progress(n + local.Count);
                        }
                    }
                    Interlocked.Add(ref found, local.Count);
                    results.Add(new KeyValuePair<List<IndexedItem>, List<IndexedItem>>(local, localContent));
                });
                th.IsBackground = true;
                th.Priority = ThreadPriority.BelowNormal;
                th.Start();
                threads.Add(th);
            }
            foreach (var th in threads) th.Join();

            foreach (var pair in results)
            {
                foreach (var it in pair.Key) target[it.FullPath] = it;
                needContent.AddRange(pair.Value);
            }
        }

        private void ScanOneDirectory(
            string dir,
            AppConfig cfg,
            List<string> excluded,
            Func<string, IndexedItem> previous,
            List<IndexedItem> local,
            List<IndexedItem> localContent,
            ConcurrentQueue<string> queue,
            ref int pending)
        {
            var di = new DirectoryInfo(dir);
            foreach (var entry in di.EnumerateFileSystemInfos())
            {
                try
                {
                    var attrs = entry.Attributes;
                    var sub = entry as DirectoryInfo;
                    if (sub != null)
                    {
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue; // junctions/symlinks: avoid loops and duplicates
                        if (!cfg.IncludeHiddenAndSystem && (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        if (ShouldSkipDirectory(sub.FullName, sub.Name, cfg, excluded)) continue;

                        var prevFolder = previous(sub.FullName);
                        if (prevFolder != null && prevFolder.IsFolder && string.Equals(prevFolder.Name, sub.Name, StringComparison.Ordinal))
                        {
                            prevFolder.LastWriteTicks = sub.LastWriteTimeUtc.Ticks;   // known folder: keep its entry
                            local.Add(prevFolder);
                        }
                        else local.Add(new IndexedItem
                        {
                            FullPath = sub.FullName,
                            Name = sub.Name,
                            DirectoryPath = dir,
                            Extension = string.Empty,
                            IsFolder = true,
                            Kind = ItemKind.Folder,
                            LastWriteTicks = sub.LastWriteTimeUtc.Ticks,
                            Content = string.Empty,
                            ContentIndexed = true
                        });
                        Interlocked.Increment(ref pending);
                        queue.Enqueue(prevFolder != null && prevFolder.IsFolder ? prevFolder.FullPath : sub.FullName);
                        continue;
                    }

                    var fi = (FileInfo)entry;
                    if (!cfg.IncludeHiddenAndSystem && (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    var item = MakeFileItem(fi, dir, previous(fi.FullName), cfg);
                    local.Add(item);
                    if (!item.ContentIndexed && cfg.IndexContent && !TextExtractor.IsCloudOnly(attrs) && TextExtractor.IsContentSupported(item.Extension, cfg))
                        localContent.Add(item);
                }
                catch { }
            }
        }

        private IndexedItem MakeFileItem(FileInfo fi, string dirPath, IndexedItem prev, AppConfig cfg)
        {
            long ticks = fi.LastWriteTimeUtc.Ticks;
            long len = fi.Length;
            string ext = PoolExtension(fi.Extension.ToLowerInvariant());
            // Program/system folders and build output: searchable by name only, so no text is read or kept for them.
            bool skip = IsSkipped(fi.FullName) || IsContentSkippedPath(fi.FullName) || (TextExtractor.IsCodeOrData(ext) && IsBuildOutputPath(fi.FullName));
            bool unchanged = prev != null && !prev.IsFolder && prev.LastWriteTicks == ticks && prev.SizeBytes == len;
            bool reuse = !skip && unchanged && prev.ContentIndexed;

            // Unchanged file: keep the existing entry instead of building a copy. A re-scan then
            // creates almost nothing new, so memory does not double while it runs.
            bool supported = cfg.IndexContent && TextExtractor.IsContentSupported(ext, cfg);
            bool keepAsIs = unchanged
                && string.Equals(prev.Name, fi.Name, StringComparison.Ordinal)
                && !TextExtractor.NeedsCap(prev.TextBytes, ext)
                && (skip ? !prev.HasText : (!supported || prev.ContentIndexed));
            if (keepAsIs)
            {
                prev.Kind = ClassifyExtension(ext, false);
                prev.Extension = ext;
                if (skip) prev.ContentIndexed = true;
                return prev;
            }

            var item = new IndexedItem
            {
                FullPath = fi.FullName,
                Name = fi.Name,
                DirectoryPath = dirPath ?? fi.DirectoryName ?? string.Empty,
                Extension = ext,
                IsFolder = false,
                Kind = ClassifyExtension(ext, false),
                SizeBytes = len,
                LastWriteTicks = ticks,
                ContentIndexed = reuse || skip
            };
            if (reuse)
            {
                if (TextExtractor.NeedsCap(prev.TextBytes, ext)) item.Content = TextExtractor.CapForExtension(prev.Content, ext);
                else item.ShareTextFrom(prev);
            }
            return item;
        }

        // ".png", ".pdf"... one shared string per extension instead of one per file.
        private static readonly ConcurrentDictionary<string, string> ExtensionPool = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        private static string PoolExtension(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return string.Empty;
            return ExtensionPool.GetOrAdd(ext, ext);
        }

        // Generated build output (Android/Gradle, .NET, web bundles): the text of its code and data
        // files is a copy of the project's own sources, so only the names are kept.
        private static readonly string[] BuildOutputFragments =
        {
            @"\build\intermediates\", @"\build\generated\", @"\build\tmp\", @"\build\outputs\",
            @"\obj\Debug\", @"\obj\Release\", @"\bin\Debug\", @"\bin\Release\",
            @"\.next\", @"\.nuxt\", @"\.dart_tool\", @"\.angular\"
        };

        public static bool IsBuildOutputPath(string fullPath)
        {
            foreach (var frag in BuildOutputFragments)
                if (fullPath.IndexOf(frag, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private bool ShouldSkipDirectory(string dirPath, string dirName, AppConfig cfg, List<string> excluded)
        {
            if (DefaultSkippedDirNames.Contains(dirName)) return true;
            if (!cfg.IncludePhoneFiles && IsPhonePath(dirPath + "\\")) return true;
            foreach (var ex in excluded)
            {
                if (ConfigManager.IsUnder(dirPath, ex)) return true;
            }
            if (!cfg.IncludeHiddenAndSystem)
            {
                if (dirName.Length > 1 && dirName[0] == '.') return true; // .cache, .vscode, etc.
                foreach (var frag in DefaultSkippedPathFragments)
                {
                    if (dirPath.IndexOf(frag, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            return false;
        }

        // ------------------------------------------------------------------ text extraction

        private void RunContentWorkers(CancellationToken token)
        {
            int total = _contentQueue.Count;
            if (total == 0) return;
            int workers = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
            var threads = new List<Thread>();
            for (int w = 0; w < workers; w++)
            {
                int workerId = w;
                var th = new Thread(() => ContentWorkerLoop(workerId, token, total));
                th.IsBackground = true;
                th.Priority = ThreadPriority.Lowest;
                th.Start();
                threads.Add(th);
            }
            foreach (var th in threads) th.Join();
        }

        /// <summary>Extracts text for single files changed after the full scan.</summary>
        private void EnsureContentWorker()
        {
            if (Interlocked.CompareExchange(ref _activeContentWorkers, 0, 0) > 0) return;
            var th = new Thread(() => ContentWorkerLoop(99, CancellationToken.None, 0));
            th.IsBackground = true;
            th.Priority = ThreadPriority.Lowest;
            th.Start();
        }

        private void ContentWorkerLoop(int workerId, CancellationToken token, int total)
        {
            Interlocked.Increment(ref _activeContentWorkers);
            string guard = ConfigManager.CrashGuardPath + "." + workerId;
            try
            {
                var cfg = _config;
                var opt = TextExtractor.OptionsFrom(cfg);
                IndexedItem item;
                while (!token.IsCancellationRequested && !_disposed && _contentQueue.TryDequeue(out item))
                {
                    if (IsSkipped(item.FullPath)) { item.ContentIndexed = true; continue; }
                    // Online-only cloud file: leave it unread (no download). It is picked up once it is on this PC.
                    if (TextExtractor.IsCloudOnly(item.FullPath)) continue;

                    // If a broken file crashes the app, the next start skips it (see LoadSkipList).
                    try { File.WriteAllText(guard, item.FullPath); } catch { }
                    string text = TextExtractor.Extract(item.FullPath, opt);
                    item.Content = text;
                    item.ContentIndexed = true;
                    _dirty = true;

                    int done = Interlocked.Increment(ref _contentDone);
                    if (total > 0 && (done % 50 == 0 || done == total))
                        RaiseStatus(string.Format("Reading inside files: {0:N0} / {1:N0}  ({2:N0} items indexed)", Math.Min(done, total), total, Count));
                }
            }
            catch (Exception ex)
            {
                Log.Error("reading inside files", ex);
            }
            finally
            {
                try { if (File.Exists(guard)) File.Delete(guard); } catch { }
                Interlocked.Decrement(ref _activeContentWorkers);
            }
        }

        private void LoadSkipList()
        {
            try
            {
                if (File.Exists(ConfigManager.SkipListPath))
                    foreach (var l in File.ReadAllLines(ConfigManager.SkipListPath)) if (!string.IsNullOrWhiteSpace(l)) _skipFiles.Add(l.Trim());

                // A guard file left behind means the app stopped while reading that file: skip it from now on.
                var guards = Directory.GetFiles(ConfigManager.DataDir, Path.GetFileName(ConfigManager.CrashGuardPath) + ".*");
                foreach (var g in guards)
                {
                    try
                    {
                        string p = File.ReadAllText(g).Trim();
                        if (!string.IsNullOrEmpty(p) && _skipFiles.Add(p))
                            File.AppendAllText(ConfigManager.SkipListPath, p + Environment.NewLine);
                        File.Delete(g);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private bool IsSkipped(string path)
        {
            return _skipFiles.Count > 0 && _skipFiles.Contains(path);
        }

        // ------------------------------------------------------------------ live updates

        private void SetupWatchers(List<string> roots)
        {
            lock (_watchers)
            {
                foreach (var w in _watchers)
                {
                    try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
                }
                _watchers.Clear();

                foreach (string root in roots)
                {
                    // No watcher on USB drives: an open watcher stops Windows from safely ejecting them.
                    // They are rescanned when plugged in and every 20 minutes instead.
                    if (ConfigManager.IsRemovableRoot(root)) continue;
                    if (!Directory.Exists(root)) continue;
                    try
                    {
                        var fsw = new FileSystemWatcher(root)
                        {
                            IncludeSubdirectories = true,
                            InternalBufferSize = 64 * 1024,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                        };
                        // Watcher callbacks run on thread-pool threads, where any unhandled exception
                        // kills the whole app. Reading e.FullPath / e.OldFullPath throws
                        // PathTooLongException for paths over 260 chars, so guard every handler.
                        fsw.Created += (s, e) => SafeWatch(() => QueueUpsert(e.FullPath));
                        fsw.Changed += (s, e) => SafeWatch(() => QueueUpsert(e.FullPath));
                        fsw.Deleted += (s, e) => SafeWatch(() => QueueDelete(e.FullPath));
                        fsw.Renamed += (s, e) =>
                        {
                            SafeWatch(() => QueueDelete(e.OldFullPath));
                            SafeWatch(() => QueueUpsert(e.FullPath));
                        };
                        string watchedRoot = root;
                        fsw.Error += (s, e) => SafeWatch(() =>
                        {
                            // Too many changes at once (buffer overflow): rescan to be safe.
                            var err = e.GetException();
                            Log.Info("watcher on " + watchedRoot + " lost track (" + (err != null ? err.Message : "unknown") + "), re-indexing in 15 s");
                            RaiseStatus("Many file changes detected — refreshing index...");
                            ScheduleRebuild(15000);
                        });
                        fsw.EnableRaisingEvents = true;
                        _watchers.Add(fsw);
                    }
                    catch (Exception ex) { Log.Error("watch " + root, ex); }
                }
            }
        }

        private static void SafeWatch(Action handler)
        {
            try { handler(); }
            catch (PathTooLongException) { /* path too long to index; skip it */ }
            catch (Exception ex) { Log.Error("file event", ex); /* never let one file event crash the app */ }
        }

        private bool IsIgnoredPath(string fullPath)
        {
            foreach (var frag in DefaultSkippedPathFragments)
            {
                if (fullPath.IndexOf(frag, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            string dataDir = ConfigManager.DataDir;
            return fullPath.StartsWith(dataDir, StringComparison.OrdinalIgnoreCase);
        }

        private void QueueUpsert(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || IsIgnoredPath(fullPath)) return;
            byte b;
            _pendingDeletes.TryRemove(fullPath, out b);
            _pendingUpserts[fullPath] = DateTime.UtcNow;
            if (IsIndexing) _changedDuringRebuild[fullPath] = 0;
        }

        private void QueueDelete(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || IsIgnoredPath(fullPath)) return;
            DateTime d;
            _pendingUpserts.TryRemove(fullPath, out d);
            _pendingDeletes[fullPath] = 0;
            if (IsIndexing) _changedDuringRebuild[fullPath] = 0;
        }

        private int _processing;

        private void ProcessPending()
        {
            if (_disposed || _config == null) return;
            if (Interlocked.Exchange(ref _processing, 1) == 1) return;
            try
            {
                // 1) Deletions, including everything inside deleted or renamed folders, in one pass.
                if (!_pendingDeletes.IsEmpty)
                {
                    var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var k in _pendingDeletes.Keys.ToList())
                    {
                        byte b;
                        if (_pendingDeletes.TryRemove(k, out b)) deleted.Add(k.TrimEnd('\\'));
                    }
                    RemovePathsAndChildren(deleted);
                }

                // 2) Creations/changes, once a path has been quiet for 1.5 s (files still being written).
                var now = DateTime.UtcNow;
                var ready = _pendingUpserts.Where(kv => (now - kv.Value).TotalMilliseconds >= 1500).Select(kv => kv.Key).ToList();
                bool queuedContent = false;
                foreach (var p in ready)
                {
                    DateTime d;
                    if (!_pendingUpserts.TryRemove(p, out d)) continue;
                    try
                    {
                        if (Directory.Exists(p)) UpsertDirectory(p);
                        else if (File.Exists(p)) queuedContent |= UpsertFile(p);
                    }
                    catch { }
                }
                if (queuedContent) EnsureContentWorker();
            }
            finally
            {
                Interlocked.Exchange(ref _processing, 0);
            }
        }

        private void RemovePathsAndChildren(HashSet<string> paths)
        {
            if (paths.Count == 0) return;
            lock (_lock)
            {
                bool anyFolder = false;
                foreach (var p in paths)
                {
                    IndexedItem it;
                    if (_items.TryGetValue(p, out it))
                    {
                        if (it.IsFolder) anyFolder = true;
                        _items.Remove(p);
                    }
                }
                if (anyFolder)
                {
                    var doomed = new List<string>();
                    foreach (var kv in _items)
                    {
                        // Walk up the item's parent folders and check whether one was deleted.
                        string dir = kv.Value.DirectoryPath;
                        while (!string.IsNullOrEmpty(dir))
                        {
                            if (paths.Contains(dir.TrimEnd('\\'))) { doomed.Add(kv.Key); break; }
                            int cut = dir.LastIndexOf('\\');
                            if (cut <= 2) break;
                            dir = dir.Substring(0, cut);
                        }
                    }
                    foreach (var k in doomed) _items.Remove(k);
                }
            }
            Touch();
        }

        private void UpsertDirectory(string path)
        {
            var di = new DirectoryInfo(path);
            if (!IsParentIndexed(di.FullName)) return; // inside a skipped or hidden folder
            if (!_config.IncludeHiddenAndSystem && (di.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return;
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0) return;
            if (ShouldSkipDirectory(di.FullName, di.Name, _config, _config.ExcludedFolders ?? new List<string>())) return;
            bool known;
            lock (_lock) { known = _items.ContainsKey(di.FullName); }

            if (known)
            {
                // Only the folder's timestamp changed (a file inside it changed); files report their own events.
                lock (_lock)
                {
                    IndexedItem it;
                    if (_items.TryGetValue(di.FullName, out it)) it.LastWriteTicks = di.LastWriteTimeUtc.Ticks;
                }
                return;
            }

            // New, moved-in or renamed folder: Windows only reports the folder itself, so scan its contents.
            MergeSubtree(di.FullName, true);
        }

        /// <summary>Returns true when the file was queued for text extraction.</summary>
        private bool UpsertFile(string path)
        {
            var fi = new FileInfo(path);
            if (!IsParentIndexed(fi.FullName)) return false; // inside a skipped or hidden folder
            if (!_config.IncludeHiddenAndSystem && (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return false;
            IndexedItem prev;
            lock (_lock) { _items.TryGetValue(fi.FullName, out prev); }
            var item = MakeFileItem(fi, fi.DirectoryName, prev, _config);
            lock (_lock) { _items[fi.FullName] = item; }
            Touch();
            if (!item.ContentIndexed && _config.IndexContent && !TextExtractor.IsCloudOnly(fi.Attributes) && TextExtractor.IsContentSupported(item.Extension, _config))
            {
                _contentQueue.Enqueue(item);
                return true;
            }
            return false;
        }

        /// <summary>Scans one folder or drive and replaces its part of the index.</summary>
        private void MergeSubtree(string root, bool includeRootItself)
        {
            var part = new Dictionary<string, IndexedItem>(StringComparer.OrdinalIgnoreCase);
            var needContent = new List<IndexedItem>();
            ScanInto(new List<string> { root }, _config,
                p => { IndexedItem it; lock (_lock) { _items.TryGetValue(p, out it); } return it; },
                part, needContent, CancellationToken.None, null);

            lock (_lock)
            {
                string prefix = root.TrimEnd('\\') + "\\";
                var doomed = _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var k in doomed) _items.Remove(k);
                foreach (var kv in part) _items[kv.Key] = kv.Value;

                if (includeRootItself)
                {
                    var di = new DirectoryInfo(root);
                    _items[di.FullName] = new IndexedItem
                    {
                        FullPath = di.FullName,
                        Name = di.Name,
                        DirectoryPath = di.Parent != null ? di.Parent.FullName : di.Root.FullName,
                        Extension = string.Empty,
                        IsFolder = true,
                        Kind = ItemKind.Folder,
                        LastWriteTicks = di.LastWriteTimeUtc.Ticks,
                        Content = string.Empty,
                        ContentIndexed = true
                    };
                }
            }
            Touch();

            if (_config.IndexContent && needContent.Count > 0)
            {
                foreach (var it in needContent) _contentQueue.Enqueue(it);
                EnsureContentWorker();
            }
        }

        private void ApplyDriveChanges()
        {
            if (_disposed || _config == null) return;
            if (IsIndexing) { NotifyDrivesChanged(); return; } // try again once the current scan finishes
            try
            {
                var roots = ConfigManager.GetEffectiveRoots(_config);
                List<string> old;
                lock (_lock) { old = _activeRoots.ToList(); }

                var added = roots.Where(r => !old.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                var removed = old.Where(r => !roots.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                if (added.Count == 0 && removed.Count == 0) return;

                foreach (var r in removed)
                {
                    string prefix = r.TrimEnd('\\') + "\\";
                    lock (_lock)
                    {
                        foreach (var k in _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                            _items.Remove(k);
                    }
                }
                foreach (var r in added)
                {
                    RaiseStatus("New drive found: indexing " + r + " ...");
                    MergeSubtree(r, false);
                }
                lock (_lock) { _activeRoots = roots; }
                Touch();
                SetupWatchers(roots);
                Log.Info("drives changed: added " + string.Join(", ", added) + "; removed " + string.Join(", ", removed));
                RaiseStatus(string.Format("Ready • {0:N0} files & folders indexed", Count));
            }
            catch (Exception ex) { Log.Error("drive change", ex); }
        }

        private void RescanRemovableRoots()
        {
            if (_disposed || _config == null || IsIndexing) return;
            List<string> roots;
            lock (_lock) { roots = _activeRoots.Where(ConfigManager.IsRemovableRoot).ToList(); }
            foreach (var r in roots)
            {
                try { if (Directory.Exists(r)) MergeSubtree(r, false); } catch { }
            }
        }

        // ------------------------------------------------------------------ search

        private IndexedItem[] GetSnapshot()
        {
            long v = Interlocked.Read(ref _version);
            if (v == Interlocked.Read(ref _snapshotVersion)) return _snapshot;
            lock (_lock)
            {
                var arr = new IndexedItem[_items.Count + _virtualItems.Count];
                _virtualItems.CopyTo(arr, 0);
                _items.Values.CopyTo(arr, _virtualItems.Count);
                _snapshot = arr;
                Interlocked.Exchange(ref _snapshotVersion, v);
                return arr;
            }
        }

        public List<SearchResult> Search(string rawQuery, string filterMode, int maxResults, CancellationToken token)
        {
            var results = new List<SearchResult>();
            string q = (rawQuery ?? string.Empty).Trim();
            bool noFilter = string.IsNullOrEmpty(filterMode) || filterMode == "All";
            if (q.Length == 0 && noFilter) return results;

            // Calculator
            string calc;
            if (noFilter && Calculator.TryEvaluate(q, out calc))
            {
                results.Add(new SearchResult
                {
                    Score = int.MaxValue,
                    Item = new IndexedItem
                    {
                        Name = "= " + calc,
                        FullPath = "calc:" + calc,
                        DirectoryPath = q + "   •   Enter copies the result",
                        Kind = ItemKind.Calculator,
                        Extension = string.Empty,
                        Content = string.Empty,
                        LaunchTarget = calc
                    }
                });
            }

            string inlineType = null, inlinePath = null;
            var tokens = new List<string>();
            foreach (string part in q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("type:", StringComparison.OrdinalIgnoreCase)) inlineType = part.Substring(5).Trim().ToLowerInvariant();
                else if (part.StartsWith("ext:", StringComparison.OrdinalIgnoreCase)) inlineType = part.Substring(4).Trim().TrimStart('.').ToLowerInvariant();
                else if (part.StartsWith("in:", StringComparison.OrdinalIgnoreCase)) inlinePath = part.Substring(3).Trim();
                else tokens.Add(part);
            }

            bool contentOnly = string.Equals(filterMode, "ContentOnly", StringComparison.OrdinalIgnoreCase);
            bool appsOnly = string.Equals(filterMode, "Apps", StringComparison.OrdinalIgnoreCase);
            string phrase = string.Join(" ", tokens);
            var snapshot = GetSnapshot();

            var textTokens = tokens.Select(t => new TextToken(t)).ToList();
            var found = Score(snapshot, tokens, textTokens, phrase, filterMode, inlineType, inlinePath, contentOnly, false, token);

            // Few hits: try again allowing one typo per word (e.g. "invioce" -> "invoice").
            if (found.Count < 8 && !contentOnly && tokens.Count > 0 && tokens.Any(t => t.Length >= 4))
            {
                var seen = new HashSet<IndexedItem>(found.Select(r => r.Item));
                var fuzzy = Score(snapshot, tokens, textTokens, phrase, filterMode, inlineType, inlinePath, false, true, token);
                foreach (var r in fuzzy) if (!seen.Contains(r.Item)) found.Add(r);
            }
            token.ThrowIfCancellationRequested();

            results.AddRange(found
                .OrderByDescending(r => r.Score)
                .ThenByDescending(r => r.Item.LastWriteTicks)
                .Take(maxResults));

            if (noFilter && q.Length > 0 && !appsOnly && _config != null)
            {
                string url;
                try { url = string.Format(_config.WebSearchUrl, Uri.EscapeDataString(q)); }
                catch { url = "https://www.google.com/search?q=" + Uri.EscapeDataString(q); }
                results.Add(new SearchResult
                {
                    Score = -1,
                    Item = new IndexedItem
                    {
                        Name = "Search the web for “" + q + "”",
                        FullPath = url,
                        DirectoryPath = "Opens your default browser",
                        Kind = ItemKind.WebSearch,
                        Extension = string.Empty,
                        Content = string.Empty,
                        LaunchTarget = url
                    }
                });
            }
            return results;
        }

        private List<SearchResult> Score(
            IndexedItem[] snapshot, List<string> tokens, List<TextToken> textTokens, string phrase, string filterMode,
            string inlineType, string inlinePath, bool contentOnly, bool fuzzy, CancellationToken token)
        {
            var bag = new ConcurrentBag<List<SearchResult>>();
            if (snapshot.Length == 0) return new List<SearchResult>();
            var po = new ParallelOptions { CancellationToken = token };
            int chunk = Math.Max(2048, snapshot.Length / (Environment.ProcessorCount * 4) + 1);

            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, snapshot.Length, chunk), po, range =>
            {
                var local = new List<SearchResult>();
                for (int i = range.Item1; i < range.Item2; i++)
                {
                    if ((i & 1023) == 0 && token.IsCancellationRequested) return;
                    var item = snapshot[i];
                    if (!MatchesFilter(item, filterMode, inlineType, inlinePath)) continue;
                    var r = fuzzy ? ScoreFuzzy(item, tokens) : ScoreItem(item, tokens, textTokens, phrase, contentOnly);
                    if (r != null) local.Add(r);
                }
                if (local.Count > 0) bag.Add(local);
            });

            var all = new List<SearchResult>();
            foreach (var l in bag) all.AddRange(l);
            bool hidePhone = _config != null && !_config.IncludePhoneFiles;
            if (hidePhone) all.RemoveAll(r => IsPhonePath(r.Item.FullPath));
            foreach (var r in all)
            {
                int boost = _usage != null ? _usage.GetBoost(r.Item.FullPath) : 0;
                r.Score += boost;
                // Copies of phone files (Phone Link) and duplicates set aside for review come after the
                // originals on this PC, unless opened often or pinned.
                if (boost < 40 && (IsPhonePath(r.Item.FullPath) || IsDuplicateCopyPath(r.Item.FullPath))) r.Score -= 100;
            }
            return all;
        }

        /// <summary>Folders where tidy-up tools park duplicate copies (Disk Space Radar, SpotSearch's old organizer).</summary>
        public static bool IsDuplicateCopyPath(string fullPath)
        {
            return fullPath != null && (fullPath.IndexOf(@"\_Duplicates_Review\", StringComparison.OrdinalIgnoreCase) >= 0
                || fullPath.IndexOf(@"\_Duplicates\", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>Files Windows mirrors from a phone through Phone Link: ...\CrossDevice\&lt;phone&gt;\...</summary>
        public static bool IsPhonePath(string fullPath)
        {
            return fullPath != null && fullPath.IndexOf(@"\CrossDevice\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>"My Phone\Pictures\Telegram" for a mirrored phone path, otherwise null.</summary>
        public static string PhoneDisplayPath(string fullPath)
        {
            if (fullPath == null) return null;
            int i = fullPath.IndexOf(@"\CrossDevice\", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            string rest = fullPath.Substring(i + @"\CrossDevice\".Length);       // "<phone>\storage\Pictures\Telegram"
            int slash = rest.IndexOf('\\');
            if (slash < 0) return rest;
            string phone = rest.Substring(0, slash);
            string inner = rest.Substring(slash + 1);
            if (inner.StartsWith(@"storage\", StringComparison.OrdinalIgnoreCase)) inner = inner.Substring(8);
            else if (inner.Equals("storage", StringComparison.OrdinalIgnoreCase)) inner = string.Empty;
            return inner.Length == 0 ? phone : phone + "\\" + inner;
        }

        private static SearchResult ScoreItem(IndexedItem item, List<string> tokens, List<TextToken> textTokens, string phrase, bool contentOnly)
        {
            if (tokens.Count == 0)
                return new SearchResult { Item = item, Score = item.IsFolder ? 20 : 10, Snippet = string.Empty };

            int score = 0;
            bool matchedContent = false;
            string snippet = string.Empty;
            bool hasText = item.HasText;

            if (contentOnly)
            {
                if (!hasText || item.IsVirtual) return null;
                foreach (var tt in textTokens)
                {
                    int idx = item.FindText(tt);
                    if (idx < 0) return null;
                    score += 25;
                    if (snippet.Length == 0) snippet = item.TextSnippet(idx, tt.ByteLength);
                }
                return new SearchResult { Item = item, Score = score, Snippet = snippet, MatchedInContent = true };
            }

            string name = item.Name;
            if (name.Equals(phrase, StringComparison.OrdinalIgnoreCase)) score += 200;
            else if (name.StartsWith(phrase, StringComparison.OrdinalIgnoreCase)) score += 120;
            else if (name.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0) score += 80;

            bool isVirtual = item.IsVirtual;
            for (int ti = 0; ti < tokens.Count; ti++)
            {
                string tok = tokens[ti];
                bool inName = name.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0;
                bool inDir = !isVirtual && item.DirectoryPath.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0;
                int inContentIdx = -1;
                if (!inName && hasText)
                    inContentIdx = item.FindText(textTokens[ti]);

                bool initials = false;
                if (!inName && !inDir && inContentIdx < 0)
                {
                    // Apps and settings also match by initials or letters in order ("vsc" -> Visual Studio Code).
                    if (isVirtual && tok.Length >= 2 && (MatchesInitials(name, tok) || IsSubsequence(name, tok))) initials = true;
                    else return null;
                }

                if (inName) score += WordStart(name, tok) ? 60 : 50;
                else if (initials) score += 35;
                else if (inDir) score += 15;
                if (inContentIdx >= 0)
                {
                    score += item.Kind == ItemKind.Setting ? 30 : 20;
                    if (item.Kind != ItemKind.Setting)
                    {
                        matchedContent = true;
                        if (snippet.Length == 0) snippet = item.TextSnippet(inContentIdx, textTokens[ti].ByteLength);
                    }
                }
            }

            if (item.Kind == ItemKind.App) score += 45;
            else if (item.Kind == ItemKind.Setting) score += 15;
            else if (item.IsFolder) score += 10;

            return new SearchResult { Item = item, Score = score, Snippet = snippet, MatchedInContent = matchedContent };
        }

        /// <summary>Allows one typo (insert, delete, swap or change a letter) per word, against words in the name.</summary>
        private static SearchResult ScoreFuzzy(IndexedItem item, List<string> tokens)
        {
            string name = item.Name;
            int score = 0;
            bool anyFuzzy = false;
            foreach (string tok in tokens)
            {
                if (name.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0) { score += 40; continue; }
                if (tok.Length < 4) return null;
                bool ok = false;
                int start = 0;
                for (int i = 0; i <= name.Length; i++)
                {
                    if (i == name.Length || !char.IsLetterOrDigit(name[i]))
                    {
                        int len = i - start;
                        if (len >= tok.Length - 1 && len <= tok.Length + 1 && WithinOneEdit(name, start, len, tok)) { ok = true; break; }
                        start = i + 1;
                    }
                }
                if (!ok) return null;
                anyFuzzy = true;
                score += 25;
            }
            if (!anyFuzzy) return null;
            if (item.Kind == ItemKind.App) score += 30;
            return new SearchResult { Item = item, Score = score, Snippet = string.Empty };
        }

        private static bool WithinOneEdit(string s, int start, int len, string t)
        {
            // Optimal string alignment distance <= 1, case-insensitive.
            int n = len, m = t.Length;
            if (Math.Abs(n - m) > 1) return false;
            int i = 0, j = 0, edits = 0;
            while (i < n && j < m)
            {
                char a = char.ToLowerInvariant(s[start + i]), b = char.ToLowerInvariant(t[j]);
                if (a == b) { i++; j++; continue; }
                if (++edits > 1) return false;
                if (n == m)
                {
                    // swap of two neighbouring letters?
                    if (i + 1 < n && j + 1 < m && char.ToLowerInvariant(s[start + i + 1]) == b && char.ToLowerInvariant(t[j + 1]) == a) { i += 2; j += 2; continue; }
                    i++; j++;
                }
                else if (n > m) i++;
                else j++;
            }
            edits += (n - i) + (m - j);
            return edits <= 1;
        }

        private static bool WordStart(string name, string tok)
        {
            int idx = name.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
            return idx == 0 || (idx > 0 && !char.IsLetterOrDigit(name[idx - 1]));
        }

        private static bool MatchesInitials(string name, string tok)
        {
            var initials = new System.Text.StringBuilder();
            bool newWord = true;
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c))
                {
                    if (newWord || char.IsUpper(c)) initials.Append(char.ToLowerInvariant(c));
                    newWord = false;
                }
                else newWord = true;
            }
            return initials.ToString().StartsWith(tok.ToLowerInvariant(), StringComparison.Ordinal);
        }

        private static bool IsSubsequence(string name, string tok)
        {
            int j = 0;
            for (int i = 0; i < name.Length && j < tok.Length; i++)
                if (char.ToLowerInvariant(name[i]) == char.ToLowerInvariant(tok[j])) j++;
            return j == tok.Length && tok.Length >= 3;
        }

        private static bool MatchesFilter(IndexedItem item, string filterMode, string inlineType, string inlinePath)
        {
            if (!string.IsNullOrEmpty(inlinePath))
            {
                if (item.IsVirtual) return false;
                if (item.DirectoryPath.IndexOf(inlinePath, StringComparison.OrdinalIgnoreCase) < 0
                    && item.FullPath.IndexOf(inlinePath, StringComparison.OrdinalIgnoreCase) < 0)
                    return false;
            }

            if (!string.IsNullOrEmpty(inlineType))
            {
                if (inlineType == "folder" || inlineType == "dir") { if (!item.IsFolder) return false; }
                else if (inlineType == "app" || inlineType == "apps") { if (item.Kind != ItemKind.App) return false; }
                else if (inlineType == "setting" || inlineType == "settings") { if (item.Kind != ItemKind.Setting) return false; }
                else if (inlineType == "pdf") { if (item.Kind != ItemKind.Pdf) return false; }
                else if (inlineType == "doc" || inlineType == "docs") { if (item.Kind != ItemKind.Document && item.Kind != ItemKind.Pdf) return false; }
                else if (inlineType == "sheet" || inlineType == "excel") { if (item.Kind != ItemKind.Spreadsheet) return false; }
                else if (inlineType == "image" || inlineType == "img") { if (item.Kind != ItemKind.Image) return false; }
                else if (inlineType == "video") { if (item.Kind != ItemKind.Video) return false; }
                else if (inlineType == "audio" || inlineType == "music") { if (item.Kind != ItemKind.Audio) return false; }
                else if (inlineType == "code") { if (item.Kind != ItemKind.Code) return false; }
                else if (inlineType == "zip" && item.Kind == ItemKind.Archive) { }
                else if (item.Extension == null || !item.Extension.TrimStart('.').Equals(inlineType, StringComparison.OrdinalIgnoreCase)) return false;
            }

            if (string.IsNullOrEmpty(filterMode) || filterMode == "All") return true;
            if (filterMode == "ContentOnly") return !item.IsVirtual;
            switch (filterMode)
            {
                case "Apps": return item.Kind == ItemKind.App || item.Kind == ItemKind.Setting;
                case "Folders": return item.IsFolder;
                case "PDF": return item.Kind == ItemKind.Pdf;
                case "Docs": return item.Kind == ItemKind.Document || item.Kind == ItemKind.Pdf;
                case "Sheets": return item.Kind == ItemKind.Spreadsheet;
                case "Images": return item.Kind == ItemKind.Image;
                case "Videos": return item.Kind == ItemKind.Video;
                case "Programs": return item.Kind == ItemKind.Program;
                default: return true;
            }
        }

        // ------------------------------------------------------------------ persistence

        public void SaveToDisk()
        {
            try
            {
                List<IndexedItem> copy;
                lock (_lock) { copy = _items.Values.ToList(); }

                string tmp = ConfigManager.IndexPath + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                using (var bw = new BinaryWriter(fs))
                {
                    bw.Write(IndexSchemaVersion);
                    bw.Write(copy.Count);
                    foreach (var it in copy)
                    {
                        bw.Write(it.FullPath ?? string.Empty);
                        bw.Write(it.Name ?? string.Empty);
                        bw.Write(it.DirectoryPath ?? string.Empty);
                        bw.Write(it.Extension ?? string.Empty);
                        bw.Write(it.IsFolder);
                        bw.Write((int)it.Kind);
                        bw.Write(it.SizeBytes);
                        bw.Write(it.LastWriteTicks);
                        bw.Write(it.ContentIndexed);
                        bw.Write(it.Content ?? string.Empty);
                    }
                }
                // Swap in one step so a crash can never leave no index at all
                // (the old delete-then-move could lose it and force a full rebuild).
                if (File.Exists(ConfigManager.IndexPath)) File.Replace(tmp, ConfigManager.IndexPath, null);
                else File.Move(tmp, ConfigManager.IndexPath);
                _dirty = false;
            }
            catch (Exception ex) { Log.Error("save index", ex); }
        }

        private void LoadFromDisk()
        {
            try
            {
                if (!File.Exists(ConfigManager.IndexPath)) return;
                var loaded = new Dictionary<string, IndexedItem>(StringComparer.OrdinalIgnoreCase);
                var dirPool = new Dictionary<string, string>(StringComparer.Ordinal);
                using (var fs = new FileStream(ConfigManager.IndexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                using (var br = new BinaryReader(fs))
                {
                    int ver = br.ReadInt32();
                    if (ver != 1 && ver != IndexSchemaVersion) return;
                    int count = br.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        var it = new IndexedItem
                        {
                            FullPath = br.ReadString(),
                            Name = br.ReadString(),
                            DirectoryPath = br.ReadString(),
                            Extension = br.ReadString(),
                            IsFolder = br.ReadBoolean(),
                            Kind = (ItemKind)br.ReadInt32(),
                            SizeBytes = br.ReadInt64(),
                            LastWriteTicks = br.ReadInt64(),
                            ContentIndexed = br.ReadBoolean(),
                            Content = br.ReadString()
                        };
                        // Share one string per folder path to save memory.
                        string pooled;
                        if (dirPool.TryGetValue(it.DirectoryPath, out pooled)) it.DirectoryPath = pooled;
                        else dirPool[it.DirectoryPath] = it.DirectoryPath;
                        it.Extension = PoolExtension(it.Extension);
                        if (it.IsFolder)
                        {
                            // A folder's own path is also the "DirectoryPath" of everything inside it: share it.
                            if (dirPool.TryGetValue(it.FullPath, out pooled)) it.FullPath = pooled;
                            else dirPool[it.FullPath] = it.FullPath;
                        }
                        loaded[it.FullPath] = it;
                    }
                }
                lock (_lock) { _items = loaded; }
                Interlocked.Increment(ref _version);
                // Reading the file made a lot of short-lived strings: hand that memory back now.
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect();
                RaiseStatus(string.Format("Loaded {0:N0} cached items — refreshing...", loaded.Count));
                Log.Info(string.Format("loaded saved index: {0:N0} items", loaded.Count));
            }
            catch (Exception ex) { Log.Error("load saved index (a full scan follows)", ex); }
        }

        public void Dispose()
        {
            _disposed = true;
            if (_cts != null) { try { _cts.Cancel(); } catch { } }
            foreach (var t in new[] { _pendingTimer, _saveTimer, _removableTimer, _rebuildDebounce, _drivesDebounce })
            {
                if (t != null) { try { t.Dispose(); } catch { } }
            }
            lock (_watchers)
            {
                foreach (var w in _watchers) { try { w.Dispose(); } catch { } }
                _watchers.Clear();
            }
            if (_dirty && !IsIndexing) SaveToDisk();
        }
    }
}
