using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpotSearch
{
    /// <summary>Installed apps (desktop and Store), read from the Start menu's Apps folder.</summary>
    public static class AppProvider
    {
        public static List<IndexedItem> LoadApps()
        {
            var apps = new List<IndexedItem>();
            Exception error = null;

            // Shell COM objects need an STA thread.
            var t = new Thread(() =>
            {
                try { LoadFromAppsFolder(apps); }
                catch (Exception ex) { error = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            t.Join(30000);

            if (apps.Count == 0) LoadFromStartMenuFolders(apps);

            return apps
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        private static void LoadFromAppsFolder(List<IndexedItem> apps)
        {
            Type shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType);
            dynamic folder = shell.NameSpace("shell:AppsFolder");
            if (folder == null) return;
            foreach (dynamic item in folder.Items())
            {
                try
                {
                    string name = item.Name;
                    string parsing = item.Path;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(parsing)) continue;
                    if (name.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    apps.Add(new IndexedItem
                    {
                        FullPath = "shell:AppsFolder\\" + parsing,
                        Name = name,
                        DirectoryPath = "Installed app",
                        Extension = string.Empty,
                        Kind = ItemKind.App,
                        Content = string.Empty,
                        ContentIndexed = true,
                        LaunchTarget = "shell:AppsFolder\\" + parsing
                    });
                }
                catch { }
            }
        }

        private static void LoadFromStartMenuFolders(List<IndexedItem> apps)
        {
            var dirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };
            foreach (string dir in dirs)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                try
                {
                    foreach (string f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext != ".lnk" && ext != ".url" && ext != ".appref-ms") continue;
                        string name = Path.GetFileNameWithoutExtension(f);
                        if (name.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        apps.Add(new IndexedItem
                        {
                            FullPath = f,
                            Name = name,
                            DirectoryPath = "Installed app",
                            Extension = ext,
                            Kind = ItemKind.App,
                            Content = string.Empty,
                            ContentIndexed = true,
                            LaunchTarget = f
                        });
                    }
                }
                catch { }
            }
        }
    }

    /// <summary>Windows Settings pages, opened through ms-settings: links.</summary>
    public static class SettingsProvider
    {
        private static readonly string[,] Pages =
        {
            { "Display settings", "ms-settings:display", "screen resolution brightness scale monitor night light" },
            { "Sound settings", "ms-settings:sound", "audio volume speaker microphone output input" },
            { "Notifications", "ms-settings:notifications", "alerts focus do not disturb" },
            { "Power & battery", "ms-settings:powersleep", "sleep battery saver power mode energy" },
            { "Storage settings", "ms-settings:storagesense", "disk space cleanup storage sense" },
            { "Multitasking", "ms-settings:multitasking", "snap windows virtual desktops alt tab" },
            { "Clipboard settings", "ms-settings:clipboard", "clipboard history copy paste" },
            { "About this PC", "ms-settings:about", "system info specs rename pc windows version" },
            { "Bluetooth & devices", "ms-settings:bluetooth", "bluetooth pair headphones mouse keyboard" },
            { "Printers & scanners", "ms-settings:printers", "printer scanner print" },
            { "Mouse settings", "ms-settings:mousetouchpad", "mouse pointer speed scroll" },
            { "Touchpad settings", "ms-settings:devices-touchpad", "touchpad gestures trackpad" },
            { "Wi-Fi settings", "ms-settings:network-wifi", "wifi wireless network internet" },
            { "Network & internet", "ms-settings:network", "ethernet internet status proxy" },
            { "VPN settings", "ms-settings:network-vpn", "vpn" },
            { "Airplane mode", "ms-settings:network-airplanemode", "flight mode" },
            { "Mobile hotspot", "ms-settings:network-mobilehotspot", "hotspot tethering share internet" },
            { "Personalization", "ms-settings:personalization", "theme wallpaper colors" },
            { "Background", "ms-settings:personalization-background", "wallpaper desktop picture" },
            { "Colors / dark mode", "ms-settings:colors", "dark mode light mode accent color" },
            { "Lock screen", "ms-settings:lockscreen", "lock screen picture" },
            { "Taskbar settings", "ms-settings:taskbar", "taskbar icons" },
            { "Start menu settings", "ms-settings:personalization-start", "start menu" },
            { "Fonts", "ms-settings:fonts", "fonts typeface" },
            { "Installed apps", "ms-settings:appsfeatures", "uninstall programs apps features remove" },
            { "Default apps", "ms-settings:defaultapps", "default browser default program open with" },
            { "Startup apps", "ms-settings:startupapps", "startup boot programs" },
            { "Optional features", "ms-settings:optionalfeatures", "features add" },
            { "Your account", "ms-settings:yourinfo", "account profile picture microsoft account" },
            { "Sign-in options", "ms-settings:signinoptions", "password pin windows hello fingerprint face" },
            { "Date & time", "ms-settings:dateandtime", "clock time zone date" },
            { "Language & region", "ms-settings:regionlanguage", "language region keyboard input" },
            { "Typing settings", "ms-settings:typing", "autocorrect spelling keyboard" },
            { "Gaming settings", "ms-settings:gaming-gamebar", "game bar xbox capture" },
            { "Accessibility", "ms-settings:easeofaccess", "ease of access narrator magnifier contrast" },
            { "Privacy & security", "ms-settings:privacy", "privacy permissions camera microphone location" },
            { "Windows Security", "ms-settings:windowsdefender", "antivirus defender firewall virus protection" },
            { "Windows Update", "ms-settings:windowsupdate", "update upgrade patches" },
            { "Recovery", "ms-settings:recovery", "reset this pc restore advanced startup" },
            { "Activation", "ms-settings:activation", "product key license activate" },
            { "Developer settings", "ms-settings:developers", "developer mode" },
            { "Camera settings", "ms-settings:camera", "webcam camera" },
            { "Night light", "ms-settings:nightlight", "blue light warm screen" },
            { "Focus", "ms-settings:quiethours", "focus assist do not disturb" }
        };

        public static List<IndexedItem> LoadSettings()
        {
            var list = new List<IndexedItem>();
            for (int i = 0; i < Pages.GetLength(0); i++)
            {
                list.Add(new IndexedItem
                {
                    FullPath = Pages[i, 1],
                    Name = Pages[i, 0],
                    DirectoryPath = "Windows Settings",
                    Extension = string.Empty,
                    Kind = ItemKind.Setting,
                    Content = Pages[i, 2],
                    ContentIndexed = true,
                    LaunchTarget = Pages[i, 1]
                });
            }
            return list;
        }
    }

    /// <summary>Small math evaluator: + - * / % ^, parentheses, sqrt sin cos tan log ln abs round, pi, e.</summary>
    public static class Calculator
    {
        public static bool TryEvaluate(string input, out string result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(input)) return false;
            string s = input.Trim();
            if (s.StartsWith("=")) s = s.Substring(1);
            s = s.Replace("×", "*").Replace("÷", "/").Replace(",", "");

            // Must contain a digit and an operator or function, otherwise it is just a search.
            bool hasDigit = s.Any(char.IsDigit) || s.IndexOf("pi", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasOp = s.IndexOfAny(new[] { '+', '-', '*', '/', '^', '%', '(' }) >= 0;
            if (!hasDigit || !hasOp) return false;
            foreach (char c in s)
            {
                if (!(char.IsDigit(c) || char.IsLetter(c) || c == '.' || c == ' ' || "+-*/^%()".IndexOf(c) >= 0)) return false;
            }

            try
            {
                var p = new Parser(s);
                double v = p.ParseExpression();
                p.SkipSpaces();
                if (!p.AtEnd || double.IsNaN(v) || double.IsInfinity(v)) return false;
                result = FormatNumber(v);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string FormatNumber(double v)
        {
            if (Math.Abs(v - Math.Round(v)) < 1e-10 && Math.Abs(v) < 1e15)
                return Math.Round(v).ToString("#,0", CultureInfo.InvariantCulture);
            return v.ToString("#,0.##########", CultureInfo.InvariantCulture);
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _i;

            public Parser(string s) { _s = s; }
            public bool AtEnd { get { return _i >= _s.Length; } }

            public void SkipSpaces() { while (_i < _s.Length && _s[_i] == ' ') _i++; }

            private bool Accept(char c)
            {
                SkipSpaces();
                if (_i < _s.Length && _s[_i] == c) { _i++; return true; }
                return false;
            }

            private bool _termIsPercent;

            public double ParseExpression()
            {
                double v = ParseTerm();
                while (true)
                {
                    // "200 + 10%" means 200 plus 10% of 200 = 220, like a pocket calculator.
                    if (Accept('+')) { double t = ParseTerm(); v = _termIsPercent ? v * (1 + t) : v + t; }
                    else if (Accept('-')) { double t = ParseTerm(); v = _termIsPercent ? v * (1 - t) : v - t; }
                    else return v;
                }
            }

            private double ParseTerm()
            {
                _lastWasPercent = false;
                double v = ParsePower();
                bool single = true;
                while (true)
                {
                    if (Accept('*')) { v *= ParsePower(); single = false; }
                    else if (Accept('/')) { v /= ParsePower(); single = false; }
                    else if (Accept('%')) { v %= ParsePower(); single = false; } // "17 % 5" = remainder
                    else break;
                }
                _termIsPercent = single && _lastWasPercent;
                return v;
            }

            private bool _lastWasPercent;

            // A '%' right after a number, followed by the end, an operator or ')', means percent: 18% = 0.18.
            private double ApplyPercent(double v)
            {
                SkipSpaces();
                if (_i < _s.Length && _s[_i] == '%')
                {
                    int j = _i + 1;
                    while (j < _s.Length && _s[j] == ' ') j++;
                    if (j >= _s.Length || "+-*/^)".IndexOf(_s[j]) >= 0)
                    {
                        _i++;
                        _lastWasPercent = true;
                        return v / 100.0;
                    }
                }
                return v;
            }

            private double ParsePower()
            {
                double b = ParseUnary();
                if (Accept('^')) return Math.Pow(b, ParsePower());
                return b;
            }

            private double ParseUnary()
            {
                if (Accept('-')) return -ParseUnary();
                if (Accept('+')) return ParseUnary();
                return ApplyPercent(ParsePrimary());
            }

            private double ParsePrimary()
            {
                SkipSpaces();
                if (Accept('('))
                {
                    double v = ParseExpression();
                    if (!Accept(')')) throw new FormatException();
                    return v;
                }
                if (_i < _s.Length && char.IsLetter(_s[_i]))
                {
                    int start = _i;
                    while (_i < _s.Length && char.IsLetter(_s[_i])) _i++;
                    string name = _s.Substring(start, _i - start).ToLowerInvariant();
                    if (name == "pi") return Math.PI;
                    if (name == "e") return Math.E;
                    if (!Accept('(')) throw new FormatException();
                    double a = ParseExpression();
                    if (!Accept(')')) throw new FormatException();
                    switch (name)
                    {
                        case "sqrt": return Math.Sqrt(a);
                        case "sin": return Math.Sin(a * Math.PI / 180.0);
                        case "cos": return Math.Cos(a * Math.PI / 180.0);
                        case "tan": return Math.Tan(a * Math.PI / 180.0);
                        case "log": return Math.Log10(a);
                        case "ln": return Math.Log(a);
                        case "abs": return Math.Abs(a);
                        case "round": return Math.Round(a);
                        default: throw new FormatException();
                    }
                }
                int s0 = _i;
                while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
                if (s0 == _i) throw new FormatException();
                return double.Parse(_s.Substring(s0, _i - s0), CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>Remembers what you open, so frequently and recently used results rank higher.</summary>
    public sealed class UsageTracker
    {
        public sealed class Entry
        {
            public int Count { get; set; }
            public long LastUsedTicks { get; set; }
            public bool Pinned { get; set; }
        }

        public const int PinBoost = 1000;

        public bool IsPinned(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            Entry e;
            lock (_lock) { return _data.TryGetValue(key, out e) && e.Pinned; }
        }

        public void SetPinned(string key, bool pinned)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_lock)
            {
                Entry e;
                if (!_data.TryGetValue(key, out e)) { e = new Entry(); _data[key] = e; }
                e.Pinned = pinned;
                Save();
            }
        }

        /// <summary>How often and when it was last opened through SpotSearch (null if never).</summary>
        public Entry GetEntry(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            Entry e;
            lock (_lock) { return _data.TryGetValue(key, out e) ? e : null; }
        }

        private void Save()
        {
            try { File.WriteAllText(ConfigManager.UsagePath, new JavaScriptSerializer().Serialize(_data)); } catch { }
        }

        private readonly object _lock = new object();
        private Dictionary<string, Entry> _data = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public UsageTracker()
        {
            try
            {
                if (File.Exists(ConfigManager.UsagePath))
                {
                    var loaded = new JavaScriptSerializer().Deserialize<Dictionary<string, Entry>>(File.ReadAllText(ConfigManager.UsagePath));
                    if (loaded != null) _data = new Dictionary<string, Entry>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
        }

        public void RecordUse(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_lock)
            {
                Entry e;
                if (!_data.TryGetValue(key, out e)) { e = new Entry(); _data[key] = e; }
                e.Count++;
                e.LastUsedTicks = DateTime.UtcNow.Ticks;

                // Keep the file small: drop the least used entries.
                if (_data.Count > 3000)
                {
                    foreach (var k in _data.Where(kv => !kv.Value.Pinned).OrderBy(kv => kv.Value.LastUsedTicks).Take(500).Select(kv => kv.Key).ToList())
                        _data.Remove(k);
                }
                Save();
            }
        }

        /// <summary>Score bonus: up to 60 for frequent use, up to 40 for recent use.</summary>
        public int GetBoost(string key)
        {
            Entry e;
            lock (_lock)
            {
                if (!_data.TryGetValue(key, out e)) return 0;
            }
            if (e.Pinned) return PinBoost;
            if (e.Count == 0) return 0;
            int freq = Math.Min(60, e.Count * 12);
            double days = (DateTime.UtcNow - new DateTime(e.LastUsedTicks, DateTimeKind.Utc)).TotalDays;
            int recency = days < 1 ? 40 : days < 7 ? 25 : days < 30 ? 10 : 0;
            return freq + recency;
        }
    }
}
