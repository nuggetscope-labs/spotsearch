using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SpotSearch;

// Renders the SpotSearch window to PNG files without touching the real desktop. Usage: UiShot.exe <fixtureDir> <outDir>
class UiShot
{
    [STAThread]
    static void Main(string[] args)
    {
        string fixture = args[0], outDir = args[1];
        Directory.CreateDirectory(outDir);
        var cfg = new AppConfig { ConfigVersion = 2, IncludeAllDrives = false, IncludeRemovableDrives = false, SearchRoots = new List<string> { fixture } };
        var usage = new UsageTracker();
        var idx = new SearchIndex(usage);
        idx.Initialize(cfg);
        var hot = new HotkeyManager();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var win = new SpotlightWindow(idx, cfg, hot, usage);
        win.ShowActivated = false;
        win.Left = -5000; win.Top = -5000; // off-screen
        win.Show();

        var box = (TextBox)typeof(SpotlightWindow).GetField("_searchBox", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(win);
        var steps = new List<Action>();
        steps.Add(() => Snap(win, Path.Combine(outDir, "0-empty.png")));
        steps.Add(() => box.Text = "Trading");
        steps.Add(() => Snap(win, Path.Combine(outDir, "1-files.png")));
        steps.Add(() => box.Text = "notepad");
        steps.Add(() => Snap(win, Path.Combine(outDir, "2-apps.png")));
        steps.Add(() => box.Text = "12*18%+5");
        steps.Add(() => Snap(win, Path.Combine(outDir, "3-calc.png")));
        steps.Add(() => { box.Text = "p"; box.Text = ""; }); // type then clear at once: must show the empty state only
        steps.Add(() => Snap(win, Path.Combine(outDir, "3b-cleared.png")));
        steps.Add(() => box.Text = "invoice");
        steps.Add(() => Snap(win, Path.Combine(outDir, "3c-content.png")));
        steps.Add(() => win.ShowAndFocus(2));
        steps.Add(() => { win.Left = -5000; Snap(win, Path.Combine(outDir, "4-settings.png")); });
        steps.Add(() => win.ShowAndFocus(1));
        steps.Add(() => { win.Left = -5000; Snap(win, Path.Combine(outDir, "5-organize.png")); });
        steps.Add(() => { win.ForceExit(); idx.Dispose(); app.Shutdown(); });

        int i = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        t.Tick += (s, e) => { if (i < steps.Count) steps[i++](); };
        t.Start();
        app.Run();
    }

    static void Snap(Window w, string path)
    {
        var el = (FrameworkElement)w;
        var src = PresentationSource.FromVisual(w);
        double dpi = src != null ? 96.0 * src.CompositionTarget.TransformToDevice.M11 : 96.0;
        var rtb = new RenderTargetBitmap((int)(el.ActualWidth * dpi / 96), (int)(el.ActualHeight * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(40, 44, 52)), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
        rtb.Render(bg);
        rtb.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(path)) enc.Save(fs);
        Console.WriteLine("saved " + path);
    }
}
