using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace SpotSearch
{
    public static class ConfigManager
    {
        public const int CurrentConfigVersion = 2;
        private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppRunName = "SpotSearch";

        /// <summary>Set when an old config was upgraded this launch (e.g. Win+Space -> Alt+Space).</summary>
        public static string MigrationNotice { get; private set; }

        public static string DataDir
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SpotSearch");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string ConfigPath { get { return Path.Combine(DataDir, "config.json"); } }
        public static string IndexPath { get { return Path.Combine(DataDir, "index.bin"); } }
        public static string UsagePath { get { return Path.Combine(DataDir, "usage.json"); } }
        public static string CrashGuardPath { get { return Path.Combine(DataDir, "extracting.txt"); } }
        public static string SkipListPath { get { return Path.Combine(DataDir, "skip-files.txt"); } }

        public static AppConfig Load()
        {
            AppConfig cfg = null;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var serializer = new JavaScriptSerializer();
                    cfg = serializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath));
                }
            }
            catch
            {
                cfg = null;
            }

            if (cfg == null)
            {
                cfg = CreateDefault();
                Save(cfg);
                return cfg;
            }

            bool changed = false;
            if (cfg.ConfigVersion < CurrentConfigVersion)
            {
                Migrate(cfg);
                changed = true;
            }

            if (cfg.SearchRoots == null) { cfg.SearchRoots = new List<string>(); changed = true; }
            if (cfg.ExcludedFolders == null) { cfg.ExcludedFolders = new List<string>(); changed = true; }
            if (!HotkeyManager.IsKnownMode(cfg.HotkeyMode)) { cfg.HotkeyMode = "AltSpace"; changed = true; }
            if (cfg.MaxContentFileSizeMB <= 0) { cfg.MaxContentFileSizeMB = 50; changed = true; }
            if (string.IsNullOrWhiteSpace(cfg.WebSearchUrl) || cfg.WebSearchUrl.IndexOf("{0}", StringComparison.Ordinal) < 0)
            {
                cfg.WebSearchUrl = "https://www.google.com/search?q={0}";
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(cfg.DownloadsFolder)) { cfg.DownloadsFolder = GetDefaultDownloadsFolder(); changed = true; }
            if (string.IsNullOrWhiteSpace(cfg.DocumentsDocsFolder)) { cfg.DocumentsDocsFolder = GetDefaultDocumentsDocsFolder(); changed = true; }
            if (!cfg.IncludeAllDrives && cfg.SearchRoots.Count == 0)
            {
                cfg.IncludeAllDrives = true;
                changed = true;
            }

            if (changed) Save(cfg);
            return cfg;
        }

        /// <summary>Upgrades a version 1 config (hard-coded D:\ paths, Win+Space hook, fixed-drive list).</summary>
        private static void Migrate(AppConfig cfg)
        {
            var notices = new List<string>();

            if (cfg.HotkeyMode == "WinSpace" || !HotkeyManager.IsKnownMode(cfg.HotkeyMode))
            {
                cfg.HotkeyMode = "AltSpace";
                notices.Add("The shortcut is now Alt + Space (Win + Space needed a keyboard hook that antivirus tools flag). Change it in Folders & Settings.");
            }

            // v1 stored every fixed drive as a root. Drives are now added automatically; keep only custom folders.
            if (cfg.SearchRoots != null)
            {
                cfg.SearchRoots = cfg.SearchRoots
                    .Where(r => !string.IsNullOrWhiteSpace(r) && !IsDriveRoot(r))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            cfg.IncludeAllDrives = true;
            cfg.IncludeRemovableDrives = true;
            if (cfg.ExcludedFolders == null) cfg.ExcludedFolders = new List<string>();
            cfg.IndexOldOfficeFiles = true;
            if (cfg.MaxContentFileSizeMB < 50) cfg.MaxContentFileSizeMB = 50;

            // Keep the old organizer folders only if they really exist on this PC.
            if (!string.IsNullOrWhiteSpace(cfg.DownloadsFolder) && !Directory.Exists(cfg.DownloadsFolder))
                cfg.DownloadsFolder = GetDefaultDownloadsFolder();
            if (!string.IsNullOrWhiteSpace(cfg.DocumentsDocsFolder))
            {
                string parent = Path.GetDirectoryName(cfg.DocumentsDocsFolder.TrimEnd('\\'));
                if (!Directory.Exists(cfg.DocumentsDocsFolder) && (parent == null || !Directory.Exists(parent)))
                    cfg.DocumentsDocsFolder = GetDefaultDocumentsDocsFolder();
            }

            cfg.ConfigVersion = CurrentConfigVersion;
            MigrationNotice = notices.Count > 0 ? string.Join(" ", notices) : null;
        }

        private static bool IsDriveRoot(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetPathRoot(full);
                return string.Equals(full.TrimEnd('\\'), (root ?? string.Empty).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static string GetDefaultDownloadsFolder()
        {
            string known = NativeMethods.GetKnownFolder(NativeMethods.FOLDERID_Downloads);
            if (!string.IsNullOrEmpty(known)) return known;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        public static string GetDefaultDocumentsDocsFolder()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Downloads-Docs");
        }

        public static AppConfig CreateDefault()
        {
            var cfg = new AppConfig();
            cfg.ConfigVersion = CurrentConfigVersion;
            cfg.DownloadsFolder = GetDefaultDownloadsFolder();
            cfg.DocumentsDocsFolder = GetDefaultDocumentsDocsFolder();
            return cfg;
        }

        /// <summary>Drives searched right now: fixed drives, plus USB/SD drives when enabled.</summary>
        public static List<string> GetDriveRoots(AppConfig cfg)
        {
            var roots = new List<string>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    if (d.DriveType == DriveType.Fixed || (cfg.IncludeRemovableDrives && d.DriveType == DriveType.Removable))
                        roots.Add(d.RootDirectory.FullName);
                }
                catch { }
            }
            return roots;
        }

        public static bool IsRemovableRoot(string root)
        {
            try
            {
                var d = new DriveInfo(Path.GetPathRoot(root));
                return d.DriveType == DriveType.Removable;
            }
            catch { return false; }
        }

        /// <summary>All folders to index: drives (if enabled) plus custom folders, without duplicates or nesting.</summary>
        public static List<string> GetEffectiveRoots(AppConfig cfg)
        {
            var all = new List<string>();
            if (cfg.IncludeAllDrives) all.AddRange(GetDriveRoots(cfg));
            foreach (var r in cfg.SearchRoots)
            {
                if (!string.IsNullOrWhiteSpace(r) && Directory.Exists(r)) all.Add(r);
            }
            if (all.Count == 0) all.Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            var normalized = all
                .Select(p => { try { return Path.GetFullPath(p); } catch { return p; } })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p.Length)
                .ToList();

            var result = new List<string>();
            foreach (var p in normalized)
            {
                bool nested = result.Any(parent => IsUnder(p, parent));
                if (!nested) result.Add(p);
            }
            return result;
        }

        public static bool IsUnder(string path, string parent)
        {
            string a = path.TrimEnd('\\') + "\\";
            string b = parent.TrimEnd('\\') + "\\";
            return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
        }

        public static void Save(AppConfig cfg)
        {
            try
            {
                var serializer = new JavaScriptSerializer();
                string tmp = ConfigPath + ".tmp";
                File.WriteAllText(tmp, serializer.Serialize(cfg));
                if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
                File.Move(tmp, ConfigPath);
            }
            catch { }
        }

        /// <summary>True when the "start with Windows" entry exists (set by the installer or by Settings).</summary>
        public static bool IsStartupRegistered()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegKey, false))
                    return key != null && key.GetValue(AppRunName) != null;
            }
            catch { return false; }
        }

        public static void ApplyStartupSetting(bool enabled, string exePath)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegKey, true))
                {
                    if (key == null) return;
                    if (enabled)
                        key.SetValue(AppRunName, "\"" + exePath + "\" --minimized");
                    else
                        key.DeleteValue(AppRunName, false);
                }
            }
            catch { }
        }
    }
}
