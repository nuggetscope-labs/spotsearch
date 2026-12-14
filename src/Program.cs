using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

namespace SpotSearch
{
    public static class Program
    {
        // Must match AppMutex in the installer script.
        public const string MutexName = "SpotSearch.SingleInstance";

        private static string PipeName
        {
            get { return "SpotSearch.Wakeup." + Process.GetCurrentProcess().SessionId; }
        }

        public static string ExePath
        {
            get { return Process.GetCurrentProcess().MainModule.FileName; }
        }

        /// <summary>Running from a USB drive (portable): don't register auto-start.</summary>
        public static bool IsPortable
        {
            get
            {
                try
                {
                    var d = new DriveInfo(Path.GetPathRoot(ExePath));
                    return d.DriveType == DriveType.Removable || d.DriveType == DriveType.Network;
                }
                catch { return false; }
            }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                string shortName = new AssemblyName(e.Name).Name + ".dll";
                string candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                return null;
            };

            // Anything that still escapes is written to the log before Windows closes the app.
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("CRASH (unhandled)", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (s, e) => { Log.Error("background task", e.Exception); e.SetObserved(); };

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    SignalExistingInstance();
                    return;
                }
                Log.Info("start " + Assembly.GetExecutingAssembly().GetName().Version + (args != null && args.Length > 0 ? "  args: " + string.Join(" ", args) : ""));

                bool startMinimized = false;
                if (args != null)
                {
                    foreach (string a in args)
                    {
                        if (string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase))
                            startMinimized = true;
                    }
                }

                RunApplication(startMinimized);
                GC.KeepAlive(mutex);
            }
        }

        private static void SignalExistingInstance()
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(1000);
                    using (var sw = new StreamWriter(client))
                    {
                        sw.WriteLine("SHOW");
                        sw.Flush();
                    }
                }
            }
            catch { }
        }

        private static void RunApplication(bool startMinimized)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            // An error in the window (a click, a key, drawing a result) is logged and the app keeps running.
            app.DispatcherUnhandledException += (s, e) => { Log.Error("window", e.Exception); e.Handled = true; };
            var config = ConfigManager.Load();
            if (!IsPortable) config.StartWithWindows = ConfigManager.IsStartupRegistered();
            var usage = new UsageTracker();
            var index = new SearchIndex(usage);
            var hotkeys = new HotkeyManager();
            bool hotkeyOk = hotkeys.Register(config.HotkeyMode);
            var win = new SpotlightWindow(index, config, hotkeys, usage);

            Icon trayIco;
            try { trayIco = Icon.ExtractAssociatedIcon(ExePath); } catch { trayIco = SystemIcons.Application; }

            var trayMenu = new Forms.ContextMenuStrip();
            trayMenu.Items.Add("Open SpotSearch", null, (s, e) => win.ShowAndFocus(0));
            trayMenu.Items.Add("Folders & Settings", null, (s, e) => win.ShowAndFocus(2));
            trayMenu.Items.Add("Re-index Now", null, (s, e) => index.Reindex(config));
            trayMenu.Items.Add(new Forms.ToolStripSeparator());
            Action exitApp = () =>
            {
                win.ForceExit();
                app.Shutdown();
            };
            trayMenu.Items.Add("Exit", null, (s, e) => exitApp());
            hotkeys.QuitRequested += () => app.Dispatcher.BeginInvoke(exitApp);

            var trayIcon = new Forms.NotifyIcon
            {
                Text = "SpotSearch (" + HotkeyManager.LabelFor(config.HotkeyMode) + ")",
                Icon = trayIco,
                ContextMenuStrip = trayMenu,
                Visible = true
            };
            trayIcon.DoubleClick += (s, e) => win.ShowAndFocus(0);
            win.TrayIcon = trayIcon;

            hotkeys.HotkeyPressed += () =>
            {
                if (win.IsVisible) win.Hide();
                else win.ShowAndFocus(0);
            };
            hotkeys.DrivesChanged += () => index.NotifyDrivesChanged();

            // Wake-up listener: starting SpotSearch.exe again just shows the open window.
            var pipeCts = new CancellationTokenSource();
            Task.Run(() =>
            {
                while (!pipeCts.IsCancellationRequested)
                {
                    try
                    {
                        using (var server = new NamedPipeServerStream(PipeName, PipeDirection.In))
                        {
                            server.WaitForConnection();
                            using (var sr = new StreamReader(server))
                            {
                                if (sr.ReadLine() == "SHOW")
                                    win.Dispatcher.BeginInvoke(new Action(() => win.ShowAndFocus(0)));
                            }
                        }
                    }
                    catch (Exception ex) { Log.Error("wake-up pipe", ex); Thread.Sleep(1000); }
                }
            }, pipeCts.Token);

            index.Initialize(config);

            if (!startMinimized) win.ShowAndFocus(0);

            if (!hotkeyOk)
            {
                trayIcon.ShowBalloonTip(8000, "SpotSearch",
                    HotkeyManager.LabelFor(config.HotkeyMode) + " is already used by another app. Open SpotSearch from the tray icon and pick another shortcut in Folders & Settings.",
                    Forms.ToolTipIcon.Warning);
            }
            else if (!string.IsNullOrEmpty(ConfigManager.MigrationNotice))
            {
                trayIcon.ShowBalloonTip(8000, "SpotSearch updated", ConfigManager.MigrationNotice, Forms.ToolTipIcon.Info);
            }

            app.Run();
            Log.Info("exit");

            pipeCts.Cancel();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            hotkeys.Dispose();
            index.Dispose();
        }
    }
}
