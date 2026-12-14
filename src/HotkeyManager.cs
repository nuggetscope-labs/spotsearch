using System;
using System.Windows.Interop;

namespace SpotSearch
{
    /// <summary>
    /// Registers the global shortcut with the standard Windows RegisterHotKey API and listens for
    /// drives being plugged in or removed. Unlike a low-level keyboard hook, this never sees other
    /// keystrokes, which is what antivirus tools expect from a well-behaved app.
    /// </summary>
    public sealed class HotkeyManager : IDisposable
    {
        private const int HotkeyId = 0x5353; // "SS"
        private HwndSource _source;
        private bool _registered;

        public string Mode { get; private set; }
        public bool IsRegistered { get { return _registered; } }

        public event Action HotkeyPressed;
        public event Action DrivesChanged;
        public event Action QuitRequested;

        public static readonly string[] Modes = { "AltSpace", "CtrlSpace", "CtrlAltSpace", "ShiftAltSpace", "CtrlShiftSpace" };
        public static readonly string[] ModeLabels = { "Alt + Space", "Ctrl + Space", "Ctrl + Alt + Space", "Shift + Alt + Space", "Ctrl + Shift + Space" };

        public HotkeyManager()
        {
            // A hidden top-level window: receives WM_HOTKEY and the WM_DEVICECHANGE broadcast.
            var p = new HwndSourceParameters("SpotSearchMessageWindow")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _source = new HwndSource(p);
            _source.AddHook(WndProc);
        }

        public static string LabelFor(string mode)
        {
            for (int i = 0; i < Modes.Length; i++)
                if (Modes[i] == mode) return ModeLabels[i];
            return ModeLabels[0];
        }

        public static bool IsKnownMode(string mode)
        {
            return Array.IndexOf(Modes, mode) >= 0;
        }

        /// <summary>Registers the shortcut. Returns false if another app already owns it.</summary>
        public bool Register(string mode)
        {
            Unregister();
            if (!IsKnownMode(mode)) mode = Modes[0];
            Mode = mode;

            uint mods = NativeMethods.MOD_NOREPEAT;
            switch (mode)
            {
                case "CtrlSpace": mods |= NativeMethods.MOD_CONTROL; break;
                case "CtrlAltSpace": mods |= NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT; break;
                case "ShiftAltSpace": mods |= NativeMethods.MOD_SHIFT | NativeMethods.MOD_ALT; break;
                case "CtrlShiftSpace": mods |= NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT; break;
                default: mods |= NativeMethods.MOD_ALT; break;
            }

            _registered = NativeMethods.RegisterHotKey(_source.Handle, HotkeyId, mods, NativeMethods.VK_SPACE);
            return _registered;
        }

        public void Unregister()
        {
            if (_registered)
            {
                NativeMethods.UnregisterHotKey(_source.Handle, HotkeyId);
                _registered = false;
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                var h = HotkeyPressed;
                if (h != null) h();
                handled = true;
            }
            else if (msg == 0x0010) // WM_CLOSE: sent by the uninstaller/updater to ask SpotSearch to quit cleanly
            {
                var q = QuitRequested;
                if (q != null) q();
                handled = true;
            }
            else if (msg == NativeMethods.WM_DEVICECHANGE)
            {
                int ev = wParam.ToInt32();
                if (ev == NativeMethods.DBT_DEVICEARRIVAL || ev == NativeMethods.DBT_DEVICEREMOVECOMPLETE)
                {
                    var d = DrivesChanged;
                    if (d != null) d();
                }
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            Unregister();
            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source.Dispose();
                _source = null;
            }
        }
    }
}
