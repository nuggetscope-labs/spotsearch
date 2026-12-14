using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace SpotSearch
{
    public sealed class SpotlightWindow : Window
    {
        private readonly SearchIndex _index;
        private readonly AppConfig _config;
        private readonly HotkeyManager _hotkeys;
        private readonly UsageTracker _usage;

        public Forms.NotifyIcon TrayIcon { get; set; }

        // Header
        private Grid _searchHeader;
        private Grid _pageHeader;
        private TextBlock _pageTitle;
        private TextBox _searchBox;
        private TextBlock _placeholder;
        private TextBlock _hotkeyBadge;
        private Border _chipsRow;

        // Search page
        private Grid _searchPanel;
        private ColumnDefinition _dividerCol;
        private ColumnDefinition _previewCol;
        private FrameworkElement _keyHints;
        private ListBox _resultsList;
        private FrameworkElement _emptyState;
        private TextBlock _noResults;
        private TextBlock _statusText;
        private DispatcherTimer _searchDebounce;
        private DispatcherTimer _previewDebounce;
        private CancellationTokenSource _searchCts;
        private int _searchSeq;
        private string _activeFilter = "All";
        private readonly List<Button> _filterButtons = new List<Button>();
        private readonly Dictionary<string, BitmapSource> _iconCache = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);

        // Preview
        private Border _previewPane;
        private Image _previewImage;
        private Border _previewGlyph;
        private TextBlock _previewTitle;
        private TextBlock _previewKind;
        private StackPanel _previewInfo;
        private Border _previewTextBox;
        private TextBlock _previewText;
        private StackPanel _previewActions;

        // Other pages
        private FrameworkElement _settingsPanel;
        private int _currentTab;


        // Settings
        private StackPanel _placesPanel;
        private List<Button> _hotkeyChoices;
        private List<Button> _webChoices;
        private int _hotkeyIdx;
        private int _webIdx;
        private TextBox _maxSizeBox;
        private CheckBox _chkAllDrives;
        private CheckBox _chkRemovable;
        private CheckBox _chkStartup;
        private CheckBox _chkContent;
        private CheckBox _chkOldOffice;
        private CheckBox _chkOcr;
        private CheckBox _chkHidden;
        private CheckBox _chkPhone;
        private Border _listFade;
        private Grid _imgHost;
        private DispatcherTimer _trimTimer;
        private bool _resultsReleased;

        private bool _allowClose;
        private bool _contextMenuOpen;

        private static readonly string[,] WebEngines =
        {
            { "Google", "https://www.google.com/search?q={0}" },
            { "Bing", "https://www.bing.com/search?q={0}" },
            { "DuckDuckGo", "https://duckduckgo.com/?q={0}" }
        };

        public SpotlightWindow(SearchIndex index, AppConfig config, HotkeyManager hotkeys, UsageTracker usage)
        {
            _index = index;
            _config = config;
            _hotkeys = hotkeys;
            _usage = usage;

            Theme.Install();
            Width = 1000;
            Height = 620;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            Title = "SpotSearch";
            FontFamily = Theme.UiFont;
            Foreground = Theme.Text;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

            _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _searchDebounce.Tick += (s, e) => { _searchDebounce.Stop(); RunSearch(); };
            _previewDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _previewDebounce.Tick += (s, e) => { _previewDebounce.Stop(); UpdatePreview(); };

            BuildUi();
            _statusText.Text = _index.IsIndexing ? "Indexing…" : "Ready • " + _index.Count.ToString("N0") + " files & folders indexed";

            _index.StatusChanged += msg => Dispatcher.BeginInvoke(new Action(() => { if (_statusText != null) _statusText.Text = msg; }));

            // Most of the time the window is hidden. A few seconds after it hides, let go of the result rows,
            // icons and preview pictures and give the memory back to Windows; reopening rebuilds them in a moment.
            _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _trimTimer.Tick += (s, e) => { _trimTimer.Stop(); if (!IsVisible) Log.Guard("free memory", ReleaseWhileHidden); };
            IsVisibleChanged += (s, e) => { if (!IsVisible) { _trimTimer.Stop(); _trimTimer.Start(); } };

            Closing += (s, e) => { if (!_allowClose) { e.Cancel = true; Hide(); } };
            Deactivated += (s, e) =>
            {
                if (_currentTab == 0 && IsVisible && !_contextMenuOpen) Hide();
            };
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    if (_currentTab != 0) SwitchTab(0);
                    else Hide();
                    e.Handled = true;
                }
            };
        }

        public void ForceExit()
        {
            _allowClose = true;
            Close();
        }

        private void ReleaseWhileHidden()
        {
            if (_resultsList.Items.Count == 0 && _iconCache.Count == 0 && !_resultsReleased) return;
            _resultsList.Items.Clear();
            _previewImage.Source = null;
            _previewPane.Visibility = Visibility.Hidden;
            _iconCache.Clear();
            _resultsReleased = true;
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if ((DateTime.UtcNow - _lastMemoryLog).TotalMinutes >= 60)
            {
                _lastMemoryLog = DateTime.UtcNow;
                Log.Info(string.Format("memory {0:N0} MB (window hidden, results released)", Process.GetCurrentProcess().PrivateMemorySize64 / 1048576));
            }
        }

        private DateTime _lastMemoryLog = DateTime.MinValue;

        public void ShowAndFocus(int tabIndex)
        {
            _trimTimer.Stop();
            PositionNearTopCenter();
            SwitchTab(tabIndex);
            if (_resultsReleased && tabIndex == 0)
            {
                _resultsReleased = false;
                RunSearch();   // bring back the results for the text still in the box
            }
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            try { NativeMethods.SetForegroundWindow(new WindowInteropHelper(this).Handle); } catch { }
            if (tabIndex == 0)
            {
                _searchBox.Focus();
                _searchBox.SelectAll();
            }
        }

        private void PositionNearTopCenter()
        {
            var wa = SystemParameters.WorkArea;
            Width = Math.Min(1000, wa.Width - 20);
            Height = Math.Min(620, wa.Height - 20);
            Left = wa.Left + (wa.Width - Width) / 2.0;
            Top = wa.Top + Math.Max(10, Math.Min(wa.Height * 0.12, wa.Height - Height - 10));
        }

        // ================================================================== small builders

        private static TextBlock T(string text, double size, Brush fg, FontWeight weight)
        {
            return new TextBlock { Text = text, FontSize = size, Foreground = fg, FontWeight = weight, VerticalAlignment = VerticalAlignment.Center };
        }

        private static TextBlock Glyph(string code, double size, Brush fg)
        {
            return new TextBlock { Text = code, FontFamily = Theme.IconFont, FontSize = size, Foreground = fg, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        }

        private static Border Pill(string text, Brush color)
        {
            Color c = ((SolidColorBrush)color).Color;
            var bg = new SolidColorBrush(Color.FromArgb(0x33, c.R, c.G, c.B));
            bg.Freeze();
            return new Border
            {
                Background = bg, CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 0, 5, 1),
                Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = color }
            };
        }

        private static string ShortDate(long utcTicks)
        {
            var d = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
            if (d.Date == DateTime.Today) return "Today " + d.ToString("HH:mm");
            if (d.Date == DateTime.Today.AddDays(-1)) return "Yesterday";
            return d.Year == DateTime.Today.Year ? d.ToString("d MMM") : d.ToString("d MMM yyyy");
        }

        /// <summary>
        /// Shows a long path shortened in the middle, keeping the drive and the last folders, which are the
        /// parts that tell similar results apart:  C:\Users\…\media\org.telegram.messenger\Telegram Images
        /// </summary>
        private static void FitPathText(TextBlock tb, string path)
        {
            SizeChangedEventHandler fit = null;
            fit = (s, e) =>
            {
                double width = tb.ActualWidth;
                if (width <= 1) return;
                string shown = MiddleTrimPath(path, width, tb);
                if (tb.Text != shown) tb.Text = shown;
            };
            tb.SizeChanged += fit;
        }

        private static string MiddleTrimPath(string path, double width, TextBlock tb)
        {
            double ppd = 1.0;
            try { ppd = VisualTreeHelper.GetDpi(tb).PixelsPerDip; } catch { }
            var face = new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch);
            Func<string, bool> fits = s => new FormattedText(s, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                face, tb.FontSize, Brushes.White, ppd).WidthIncludingTrailingWhitespace <= width - 2;
            if (fits(path)) return path;
            var parts = path.Split('\\');
            if (parts.Length < 3) return path;
            string head = parts[0];
            if (head.Length == 2 && head[1] == ':' && parts.Length > 4) head = head + "\\" + parts[1];   // C:\Users
            int firstTail = head.Contains("\\") ? 2 : 1;
            for (int k = firstTail + 1; k < parts.Length; k++)
            {
                string candidate = head + "\\…\\" + string.Join("\\", parts, k, parts.Length - k);
                if (fits(candidate)) return candidate;
            }
            return "…\\" + parts[parts.Length - 1];   // still too long: the end is trimmed with "…" as before
        }

        private static Button Btn(string style, object content)
        {
            return new Button { Style = Theme.S(style), Content = content };
        }

        private static Button IconBtn(string glyph, string tip)
        {
            var b = Btn("IconButton", glyph);
            b.ToolTip = tip;
            return b;
        }

        private static Border HLine()
        {
            return new Border { Height = 1, Background = Theme.Divider };
        }

        private static Border KeyCap(string key)
        {
            return new Border
            {
                Background = Theme.KeyCap, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 2),
                Margin = new Thickness(14, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = T(key, 11, Theme.TextMuted, FontWeights.SemiBold)
            };
        }

        // ================================================================== layout

        private void BuildUi()
        {
            var outer = new Border
            {
                Margin = new Thickness(18),
                CornerRadius = new CornerRadius(14),
                Background = Theme.WindowBg,
                BorderBrush = Theme.Make("#FF34343D"),
                BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 30, ShadowDepth = 8, Opacity = 0.55 }
            };

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(62) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });

            var headerHost = new Grid { Background = Brushes.Transparent };
            headerHost.MouseLeftButtonDown += (s, e) =>
            {
                if (!(e.OriginalSource is TextBox) && !(e.OriginalSource is Button)) { try { DragMove(); } catch { } }
            };
            _searchHeader = BuildSearchHeader();
            _pageHeader = BuildPageHeader();
            headerHost.Children.Add(_searchHeader);
            headerHost.Children.Add(_pageHeader);
            Grid.SetRow(headerHost, 0);
            root.Children.Add(headerHost);

            _chipsRow = BuildChipsRow();
            Grid.SetRow(_chipsRow, 1);
            root.Children.Add(_chipsRow);

            var line1 = HLine();
            Grid.SetRow(line1, 2);
            root.Children.Add(line1);

            var body = new Grid();
            _searchPanel = BuildSearchPanel();
            _settingsPanel = BuildSettingsPanel();
            body.Children.Add(_searchPanel);
            body.Children.Add(_settingsPanel);
            Grid.SetRow(body, 3);
            root.Children.Add(body);

            var line2 = HLine();
            Grid.SetRow(line2, 4);
            root.Children.Add(line2);

            var footer = BuildFooter();
            Grid.SetRow(footer, 5);
            root.Children.Add(footer);

            outer.Child = root;
            Content = outer;
            SwitchTab(0);
            ShowResults(new List<SearchResult>(), true);
        }

        private Grid BuildSearchHeader()
        {
            var g = new Grid { Margin = new Thickness(20, 0, 12, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = Glyph("", 18, Theme.TextMuted);
            icon.Margin = new Thickness(0, 0, 14, 0);
            g.Children.Add(icon);

            var boxHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
            _placeholder = T("Search apps, files, folders and settings", 20, Theme.TextFaint, FontWeights.Normal);
            _placeholder.IsHitTestVisible = false;
            _placeholder.Margin = new Thickness(2, 0, 0, 0);
            _searchBox = new TextBox { Style = Theme.S("Bare"), FontSize = 20 };
            _searchBox.TextChanged += (s, e) =>
            {
                _placeholder.Visibility = _searchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
                _searchDebounce.Stop();
                _searchDebounce.Start();
            };
            _searchBox.PreviewKeyDown += OnSearchBoxKeyDown;
            boxHost.Children.Add(_placeholder);
            boxHost.Children.Add(_searchBox);
            Grid.SetColumn(boxHost, 1);
            g.Children.Add(boxHost);

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _hotkeyBadge = T(HotkeyManager.LabelFor(_config.HotkeyMode), 11, Theme.TextMuted, FontWeights.SemiBold);
            right.Children.Add(new Border
            {
                Background = Theme.KeyCap, CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2, 7, 3),
                Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Child = _hotkeyBadge,
                ToolTip = "Shortcut to open SpotSearch"
            });
            var setBtn = IconBtn("", "Folders & Settings");
            setBtn.Click += (s, e) => SwitchTab(2);
            var closeBtn = IconBtn("", "Close (Esc)");
            closeBtn.FontSize = 12;
            closeBtn.Click += (s, e) => Hide();
            right.Children.Add(setBtn);
            right.Children.Add(closeBtn);
            Grid.SetColumn(right, 2);
            g.Children.Add(right);
            return g;
        }

        private Grid BuildPageHeader()
        {
            var g = new Grid { Margin = new Thickness(12, 0, 12, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var back = IconBtn("", "Back to search (Esc)");
            back.Click += (s, e) => SwitchTab(0);
            g.Children.Add(back);
            _pageTitle = T("", 16, Theme.Text, FontWeights.SemiBold);
            _pageTitle.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(_pageTitle, 1);
            g.Children.Add(_pageTitle);
            var closeBtn = IconBtn("", "Close");
            closeBtn.FontSize = 12;
            closeBtn.Click += (s, e) => Hide();
            Grid.SetColumn(closeBtn, 2);
            g.Children.Add(closeBtn);
            return g;
        }

        private Border BuildChipsRow()
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 0, 16, 12) };
            string[,] filters =
            {
                { "All", "All" }, { "Apps", "Apps" }, { "Folders", "Folders" }, { "PDF", "PDF" }, { "Docs", "Documents" },
                { "Sheets", "Spreadsheets" }, { "Images", "Images" }, { "Videos", "Videos" }, { "ContentOnly", "Text inside files" }
            };
            for (int i = 0; i < filters.GetLength(0); i++)
            {
                var fb = Btn("Chip", filters[i, 1]);
                fb.Uid = filters[i, 0];
                fb.Click += (s, e) =>
                {
                    _activeFilter = ((Button)s).Uid;
                    PaintFilterChips();
                    RunSearch();
                    _searchBox.Focus();
                };
                _filterButtons.Add(fb);
                sp.Children.Add(fb);
            }
            PaintFilterChips();
            return new Border { Child = sp };
        }

        private void PaintFilterChips()
        {
            foreach (var b in _filterButtons)
            {
                bool sel = b.Uid == _activeFilter;
                b.Background = sel ? Theme.Accent : Theme.KeyCap;
                b.Foreground = sel ? Brushes.White : Theme.TextMuted;
            }
        }

        private Grid BuildFooter()
        {
            var g = new Grid { Margin = new Thickness(20, 0, 18, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _statusText = T("Starting…", 11.5, Theme.TextMuted, FontWeights.Normal);
            _statusText.TextTrimming = TextTrimming.CharacterEllipsis;
            g.Children.Add(_statusText);

            var hints = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string[,] keys = { { "Enter", "Open" }, { "Ctrl+Enter", "Open file" }, { "Right-click", "More" }, { "Esc", "Close" } };
            for (int i = 0; i < keys.GetLength(0); i++)
            {
                hints.Children.Add(KeyCap(keys[i, 0]));
                hints.Children.Add(T(keys[i, 1], 11.5, Theme.TextMuted, FontWeights.Normal));
            }
            Grid.SetColumn(hints, 1);
            g.Children.Add(hints);
            _keyHints = hints;
            return g;
        }

        private void SwitchTab(int tabIdx)
        {
            _currentTab = tabIdx;
            _searchPanel.Visibility = tabIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
            _settingsPanel.Visibility = tabIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
            _searchHeader.Visibility = tabIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
            _pageHeader.Visibility = tabIdx == 0 ? Visibility.Collapsed : Visibility.Visible;
            _chipsRow.Visibility = tabIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
            _keyHints.Visibility = tabIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
            _pageTitle.Text = "Folders & Settings";
            if (tabIdx == 2) RefreshSettingsUi();
            if (tabIdx == 0 && IsVisible) _searchBox.Focus();
        }

        // ================================================================== search page

        private Grid BuildSearchPanel()
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _dividerCol = new ColumnDefinition { Width = new GridLength(1) };
            _previewCol = new ColumnDefinition { Width = new GridLength(320) };
            g.ColumnDefinitions.Add(_dividerCol);
            g.ColumnDefinitions.Add(_previewCol);

            var left = new Grid();
            _resultsList = new ListBox { Margin = new Thickness(8, 8, 12, 8) };
            VirtualizingPanel.SetIsVirtualizing(_resultsList, true);
            _resultsList.SelectionChanged += (s, e) => { _previewDebounce.Stop(); _previewDebounce.Start(); };
            _resultsList.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    var sel = GetSelectedSearchResult();
                    if (sel != null) { ActivateResult(sel, Ctrl()); e.Handled = true; }
                }
            };
            left.Children.Add(_resultsList);

            // Soft fade at the bottom while more results are below, so a half-cut row reads as "scroll for more".
            var bg = ((SolidColorBrush)Theme.WindowBg).Color;
            var fadeBrush = new LinearGradientBrush(Color.FromArgb(0, bg.R, bg.G, bg.B), bg, 90);
            fadeBrush.Freeze();
            _listFade = new Border
            {
                Height = 44, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 24, 8),
                Background = fadeBrush, IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            left.Children.Add(_listFade);
            _resultsList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((s, e) =>
            {
                var sv = e.OriginalSource as ScrollViewer;
                if (sv == null) return;
                bool more = sv.ScrollableHeight > 0.5 && sv.VerticalOffset < sv.ScrollableHeight - 0.5;
                _listFade.Visibility = more && _resultsList.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
            }));

            _emptyState = BuildEmptyState();
            left.Children.Add(_emptyState);

            _noResults = T("No matching files. Try fewer words, or the “Text inside files” filter.", 13, Theme.TextMuted, FontWeights.Normal);
            _noResults.HorizontalAlignment = HorizontalAlignment.Center;
            _noResults.VerticalAlignment = VerticalAlignment.Center;
            _noResults.Visibility = Visibility.Collapsed;
            left.Children.Add(_noResults);
            g.Children.Add(left);

            var vline = new Border { Background = Theme.Divider };
            Grid.SetColumn(vline, 1);
            g.Children.Add(vline);

            _previewPane = BuildPreviewPane();
            Grid.SetColumn(_previewPane, 2);
            g.Children.Add(_previewPane);
            return g;
        }

        private FrameworkElement BuildEmptyState()
        {
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24) };
            sp.Children.Add(new Border
            {
                Width = 56, Height = 56, CornerRadius = new CornerRadius(16), Background = Theme.AccentSoft,
                HorizontalAlignment = HorizontalAlignment.Center, Child = Glyph("", 24, Theme.Accent)
            });
            var title = T("Search everything on this PC", 17, Theme.Text, FontWeights.SemiBold);
            title.HorizontalAlignment = HorizontalAlignment.Center;
            title.Margin = new Thickness(0, 16, 0, 6);
            sp.Children.Add(title);
            var sub = new TextBlock
            {
                Text = "Apps, settings, files and folders on every drive, including USB drives,\nand the words inside your documents.",
                FontSize = 12.5, Foreground = Theme.TextMuted, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, LineHeight = 19
            };
            sp.Children.Add(sub);

            var tryLbl = T("TRY", 10.5, Theme.TextFaint, FontWeights.SemiBold);
            tryLbl.HorizontalAlignment = HorizontalAlignment.Center;
            tryLbl.Margin = new Thickness(0, 22, 0, 8);
            sp.Children.Add(tryLbl);
            var chips = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 600 };
            string[,] samples =
            {
                { "type:pdf invoice", "type:pdf invoice" }, { "ext:xlsx", "ext:xlsx " }, { "in:Downloads", "in:Downloads " },
                { "bluetooth", "bluetooth" }, { "12*18% + 5", "12*18%+5" }
            };
            for (int i = 0; i < samples.GetLength(0); i++)
            {
                string fill = samples[i, 1];
                var c = Btn("Chip", samples[i, 0]);
                c.Background = Theme.KeyCap;
                c.Margin = new Thickness(3);
                c.Click += (s, e) => { _searchBox.Text = fill; _searchBox.CaretIndex = fill.Length; _searchBox.Focus(); };
                chips.Children.Add(c);
            }
            sp.Children.Add(chips);
            return sp;
        }

        private Border BuildPreviewPane()
        {
            var pane = new Border { Background = Theme.PanelBg, Padding = new Thickness(20, 20, 20, 16), Visibility = Visibility.Hidden, CornerRadius = new CornerRadius(0) };
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var sp = new StackPanel();
            var imgHost = new Grid { Height = 128, Margin = new Thickness(0, 4, 0, 16) };
            _imgHost = imgHost;
            _previewGlyph = new Border { Width = 88, Height = 88, CornerRadius = new CornerRadius(22), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _previewImage = new Image { Stretch = Stretch.Uniform, MaxHeight = 128, HorizontalAlignment = HorizontalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(_previewImage, BitmapScalingMode.HighQuality);
            imgHost.Children.Add(_previewGlyph);
            imgHost.Children.Add(_previewImage);
            sp.Children.Add(imgHost);

            _previewTitle = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Theme.Text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
            _previewKind = new TextBlock { FontSize = 12, Foreground = Theme.TextMuted, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 4, 0, 18), TextWrapping = TextWrapping.Wrap };
            sp.Children.Add(_previewTitle);
            sp.Children.Add(_previewKind);
            _previewInfo = new StackPanel();
            sp.Children.Add(_previewInfo);
            _previewText = new TextBlock { FontSize = 12, Foreground = Theme.TextMuted, TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
            _previewTextBox = new Border
            {
                Background = Theme.CardBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 12, 0, 0), Child = _previewText
            };
            sp.Children.Add(_previewTextBox);
            sv.Content = sp;
            g.Children.Add(sv);

            _previewActions = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            Grid.SetRow(_previewActions, 1);
            g.Children.Add(_previewActions);
            pane.Child = g;
            return pane;
        }

        private static bool Ctrl() { return (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control; }

        private SearchResult GetSelectedSearchResult()
        {
            var lbi = _resultsList.SelectedItem as ListBoxItem;
            if (lbi == null && _resultsList.Items.Count > 0) lbi = _resultsList.Items[0] as ListBoxItem;
            return lbi != null ? lbi.Tag as SearchResult : null;
        }

        private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Down || e.Key == Key.Up)
            {
                int count = _resultsList.Items.Count;
                if (count > 0)
                {
                    int idx = _resultsList.SelectedIndex;
                    idx = e.Key == Key.Down ? Math.Min(count - 1, idx + 1) : Math.Max(0, idx - 1);
                    _resultsList.SelectedIndex = idx;
                    _resultsList.ScrollIntoView(_resultsList.SelectedItem);
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                var sel = GetSelectedSearchResult();
                if (sel != null) { ActivateResult(sel, Ctrl()); e.Handled = true; }
            }
        }

        private void RunSearch()
        {
            string q = _searchBox.Text ?? string.Empty;
            if (_searchCts != null) _searchCts.Cancel();
            int seq = ++_searchSeq; // any search still running is now out of date and its results are dropped

            if (string.IsNullOrWhiteSpace(q) && _activeFilter == "All")
            {
                ShowResults(new List<SearchResult>(), true);
                return;
            }

            var cts = new CancellationTokenSource();
            _searchCts = cts;
            string filter = _activeFilter;
            Task.Run(() =>
            {
                try { return _index.Search(q, filter, 80, cts.Token); }
                catch (OperationCanceledException) { return null; }
                catch { return new List<SearchResult>(); }
            }).ContinueWith(t =>
            {
                if (t.Result == null || seq != _searchSeq) return;
                ShowResults(t.Result, false);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void ShowResults(List<SearchResult> results, bool idle)
        {
            _resultsList.Items.Clear();
            var iconJobs = new List<KeyValuePair<IndexedItem, Image>>();
            foreach (var r in results)
            {
                Image img;
                _resultsList.Items.Add(BuildResultRow(r, out img));
                if (img != null) iconJobs.Add(new KeyValuePair<IndexedItem, Image>(r.Item, img));
            }
            // Only one of these three is ever visible, so nothing can overlap.
            _emptyState.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
            if (idle || results.Count == 0) _listFade.Visibility = Visibility.Collapsed;
            _resultsList.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
            _dividerCol.Width = new GridLength(idle ? 0 : 1);
            _previewCol.Width = new GridLength(idle ? 0 : 320);
            _noResults.Visibility = !idle && results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_resultsList.Items.Count > 0)
            {
                _resultsList.SelectedIndex = 0;
                _resultsList.ScrollIntoView(_resultsList.Items[0]);
            }
            else
            {
                _previewPane.Visibility = Visibility.Hidden;
            }
            LoadIconsLater(iconJobs, _searchSeq);
        }

        // Real Windows icons, loaded a few at a time after the list is on screen so typing stays instant.
        private void LoadIconsLater(List<KeyValuePair<IndexedItem, Image>> jobs, int seq)
        {
            if (jobs.Count == 0) return;
            int i = 0;
            Action step = null;
            step = () =>
            {
                if (seq != _searchSeq) return;
                int end = Math.Min(jobs.Count, i + 6);
                for (; i < end; i++)
                {
                    var src = GetListIcon(jobs[i].Key);
                    if (src == null) continue;
                    var img = jobs[i].Value;
                    img.Source = src;
                    img.Visibility = Visibility.Visible;
                    var tile = img.Tag as UIElement;
                    if (tile != null) tile.Visibility = Visibility.Hidden;
                }
                if (i < jobs.Count) Dispatcher.BeginInvoke(step, DispatcherPriority.Background);
            };
            Dispatcher.BeginInvoke(step, DispatcherPriority.Background);
        }

        private BitmapSource GetListIcon(IndexedItem item)
        {
            string ext = (item.Extension ?? string.Empty).ToLowerInvariant();
            string key;
            if (item.Kind == ItemKind.App) key = item.FullPath;
            else if (item.IsFolder) key = "<folder>";
            else if (ext == ".exe" || ext == ".lnk" || ext == ".ico" || ext == ".url" || ext == ".appref-ms" || ext == "") key = item.FullPath;
            else key = ext;
            BitmapSource src;
            if (_iconCache.TryGetValue(key, out src)) return src;
            src = GetShellImage(item.FullPath, 32, NativeMethods.SIIGBF.IconOnly);
            if (_iconCache.Count > 2000) _iconCache.Clear();
            _iconCache[key] = src;
            return src;
        }

        private ListBoxItem BuildResultRow(SearchResult r, out Image iconImage)
        {
            var item = r.Item;
            var lbi = new ListBoxItem { Tag = r };
            lbi.MouseDoubleClick += (s, e) => ActivateResult(r, Ctrl());
            lbi.ContextMenu = BuildContextMenu(r);

            var g = new Grid { Margin = new Thickness(10, 7, 14, 7) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconHost = new Grid { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            var tile = KindTile(item.Kind, 32, 15);
            iconHost.Children.Add(tile);
            iconImage = null;
            if (HasShellImage(item))
            {
                var img = new Image { Width = 32, Height = 32, Visibility = Visibility.Hidden, Tag = tile };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconHost.Children.Add(img);
                iconImage = img;
            }
            g.Children.Add(iconHost);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = T(item.Name, 13.5, Theme.Text, FontWeights.SemiBold);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(name);
            string sub = item.IsFolder && !item.IsVirtual ? item.FullPath : item.DirectoryPath;
            if (!string.IsNullOrEmpty(sub))
            {
                var line = new Grid { Margin = new Thickness(0, 1, 0, 0) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                string phoneSub = item.IsVirtual ? null : SearchIndex.PhoneDisplayPath(sub);
                if (phoneSub != null)
                {
                    line.Children.Add(Pill("Phone", Theme.Accent));
                    sub = phoneSub;
                }
                else if (!item.IsVirtual && SearchIndex.IsDuplicateCopyPath(item.FullPath))
                    line.Children.Add(Pill("Duplicate", Theme.Amber));
                var subT = T(sub, 11.5, Theme.TextMuted, FontWeights.Normal);
                subT.TextTrimming = TextTrimming.CharacterEllipsis;
                if (!item.IsVirtual) FitPathText(subT, sub);
                Grid.SetColumn(subT, 1);
                line.Children.Add(subT);
                text.Children.Add(line);
            }
            if (r.MatchedInContent && !string.IsNullOrEmpty(r.Snippet))
            {
                var sn = T("“" + r.Snippet.Trim() + "”", 11.5, Theme.Amber, FontWeights.Normal);
                sn.TextTrimming = TextTrimming.CharacterEllipsis;
                sn.Margin = new Thickness(0, 2, 0, 0);
                text.Children.Add(sn);
            }
            Grid.SetColumn(text, 1);
            g.Children.Add(text);

            // Right side: facts the icon doesn't already show. Files: size and date; settings/calculator/web: what they are.
            string right;
            if (item.Kind == ItemKind.App || item.IsFolder) right = string.Empty;
            else if (item.IsVirtual) right = KindLabel(item);
            else right = FormatBytes(item.SizeBytes) + (item.LastWriteTicks > 0 ? "  ·  " + ShortDate(item.LastWriteTicks) : string.Empty);
            var meta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
            if (!item.IsVirtual || item.Kind == ItemKind.App)
            {
                if (_usage.IsPinned(item.FullPath))
                {
                    var pin = Glyph("", 11, Theme.Accent);
                    pin.Margin = new Thickness(0, 0, right.Length > 0 ? 8 : 0, 0);
                    pin.ToolTip = "Pinned";
                    meta.Children.Add(pin);
                }
            }
            if (right.Length > 0) meta.Children.Add(T(right, 11.5, Theme.TextMuted, FontWeights.Normal));
            Grid.SetColumn(meta, 2);
            g.Children.Add(meta);

            lbi.Content = g;
            return lbi;
        }

        // Files, folders and installed apps have real Windows icons; settings, calculator and web use our own.
        private static bool HasShellImage(IndexedItem item)
        {
            return !item.IsVirtual || item.Kind == ItemKind.App;
        }

        private static Border KindTile(ItemKind kind, double size, double glyphSize)
        {
            Color c = ((SolidColorBrush)KindBrush(kind)).Color;
            var bg = new SolidColorBrush(Color.FromArgb(0x2E, c.R, c.G, c.B));
            bg.Freeze();
            return new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(size / 4), Background = bg,
                Child = Glyph(KindGlyph(kind), glyphSize, KindBrush(kind))
            };
        }

        private ContextMenu BuildContextMenu(SearchResult r)
        {
            var item = r.Item;
            var menu = new ContextMenu();
            menu.Opened += (s, e) => _contextMenuOpen = true;
            menu.Closed += (s, e) => _contextMenuOpen = false;
            Action<string, Action> add = (header, act) =>
            {
                var mi = new MenuItem { Header = header };
                mi.Click += (s, e) => act();
                menu.Items.Add(mi);
            };
            Action sep = () => menu.Items.Add(new Separator { Style = Theme.S("MenuSep") });

            if (item.Kind == ItemKind.Calculator) { add("Copy result", () => ActivateResult(r, false)); return menu; }
            if (item.Kind == ItemKind.WebSearch || item.Kind == ItemKind.Setting) { add("Open", () => ActivateResult(r, false)); return menu; }
            if (item.Kind == ItemKind.App)
            {
                add("Open", () => ActivateResult(r, false));
                string exe = ResolveAppFile(item);
                if (exe != null)
                {
                    add("Run as administrator", () => LaunchElevated(exe));
                    add("Open file location", () => ShowInExplorer(exe));
                }
                sep();
                add(_usage.IsPinned(item.FullPath) ? "Unpin" : "Pin to top", () => TogglePin(item));
                return menu;
            }

            if (!item.IsFolder) add("Open file", () => OpenFileDirect(item));
            add(item.IsFolder ? "Open folder" : "Show in folder", () => OpenContainingFolder(item));
            string ext = (item.Extension ?? string.Empty).ToLowerInvariant();
            if (ext == ".exe" || ext == ".lnk" || ext == ".bat" || ext == ".cmd" || ext == ".msi")
                add("Run as administrator", () => LaunchElevated(item.FullPath));
            sep();
            add("Copy full path", () => CopyText(item.FullPath));
            add("Copy name", () => CopyText(item.Name));
            if (!item.IsFolder) add("Copy folder path", () => CopyText(item.DirectoryPath));
            sep();
            add(_usage.IsPinned(item.FullPath) ? "Unpin" : "Pin to top", () => TogglePin(item));
            add("Properties", () => ShowProperties(item.FullPath));
            return menu;
        }

        // ================================================================== preview

        private void UpdatePreview()
        {
            var r = GetSelectedSearchResult();
            if (r == null || _currentTab != 0 || _resultsList.Visibility != Visibility.Visible) { _previewPane.Visibility = Visibility.Hidden; return; }
            var item = r.Item;
            _previewPane.Visibility = Visibility.Visible;
            _previewTitle.Text = item.Name;
            _previewKind.Text = KindLabel(item);
            _previewInfo.Children.Clear();
            _previewActions.Children.Clear();
            _previewText.Text = string.Empty;
            _previewTextBox.Visibility = Visibility.Collapsed;

            BitmapSource thumb = null;
            bool cloudOnly = !item.IsVirtual && TextExtractor.IsCloudOnly(item.FullPath);
            // Pictures and videos get a big preview; everything else a modest icon, so the details get the room.
            bool bigPicture = !cloudOnly && (item.Kind == ItemKind.Image || item.Kind == ItemKind.Video || item.Kind == ItemKind.Pdf);
            // A thumbnail of an online-only file would download it, so show its icon instead.
            if (HasShellImage(item)) thumb = bigPicture ? GetPreviewPicture(item) : GetShellImage(item.FullPath, 96, NativeMethods.SIIGBF.IconOnly);
            _imgHost.Height = bigPicture && thumb != null ? 150 : 72;
            _imgHost.Margin = new Thickness(0, 2, 0, 12);
            _previewImage.MaxHeight = bigPicture ? 150 : 64;
            _previewImage.Source = thumb;
            _previewImage.Visibility = thumb != null ? Visibility.Visible : Visibility.Collapsed;
            _previewGlyph.Visibility = thumb != null ? Visibility.Collapsed : Visibility.Visible;
            if (thumb == null)
            {
                var tile = KindTile(item.Kind, 64, 28);
                _previewGlyph.Width = _previewGlyph.Height = 64;
                _previewGlyph.CornerRadius = new CornerRadius(16);
                _previewGlyph.Background = tile.Background;
                _previewGlyph.Child = Glyph(KindGlyph(item.Kind), 28, KindBrush(item.Kind));
            }

            switch (item.Kind)
            {
                case ItemKind.Calculator:
                    _previewTitle.Text = item.LaunchTarget;
                    _previewTitle.FontSize = 26;
                    _previewKind.Text = (_searchBox.Text ?? "").Trim();
                    AddAction("Copy result", true, () => ActivateResult(r, false));
                    return;
                case ItemKind.WebSearch:
                    AddInfo("Opens", item.LaunchTarget);
                    AddAction("Search the web", true, () => ActivateResult(r, false));
                    return;
                case ItemKind.Setting:
                    _previewKind.Text = "Windows Settings";
                    AddAction("Open setting", true, () => ActivateResult(r, false));
                    return;
                case ItemKind.App:
                {
                    _previewTitle.FontSize = 16;
                    string exe = ResolveAppFile(item);
                    bool store = exe == null && item.LaunchTarget != null && item.LaunchTarget.IndexOf('!') >= 0;
                    _previewKind.Text = store ? "Microsoft Store app" : "App";
                    if (exe != null)
                    {
                        AddInfo("Location", Path.GetDirectoryName(exe));
                        try
                        {
                            var vi = FileVersionInfo.GetVersionInfo(exe);
                            if (!string.IsNullOrWhiteSpace(vi.ProductVersion)) AddInfo("Version", vi.ProductVersion.Trim());
                            if (!string.IsNullOrWhiteSpace(vi.CompanyName)) AddInfo("Publisher", vi.CompanyName.Trim());
                        }
                        catch { }
                    }
                    string family = null;
                    if (store)
                    {
                        // "shell:AppsFolder\Publisher.App_hash!Entry" -> package family "Publisher.App_hash"
                        string t = item.LaunchTarget.Substring(item.LaunchTarget.LastIndexOf('\\') + 1);
                        family = t.Substring(0, t.IndexOf('!'));
                        int us = family.LastIndexOf('_');
                        string pkg = us > 0 ? family.Substring(0, us) : family;
                        AddInfo("Package", pkg, false);
                    }
                    AddUsageInfo(item);
                    AddAction("Open", true, () => ActivateResult(r, false));
                    if (exe != null)
                    {
                        AddAction("Run as administrator", false, () => LaunchElevated(exe));
                        AddAction("Open file location", false, () => ShowInExplorer(exe));
                    }
                    if (family != null)
                    {
                        string fam = family;
                        AddAction("App settings (reset, uninstall)", false, () => Launch("ms-settings:appsfeatures-app?" + fam, null));
                    }
                    AddPinAction(item);
                    return;
                }
            }
            _previewTitle.FontSize = 16;

            if (!item.IsFolder) AddInfo("Size", FormatBytes(item.SizeBytes));
            if (item.LastWriteTicks > 0) AddInfo("Modified", new DateTime(item.LastWriteTicks, DateTimeKind.Utc).ToLocalTime().ToString("d MMM yyyy, HH:mm"));
            string where = item.IsFolder ? item.FullPath : item.DirectoryPath;
            string phoneWhere = SearchIndex.PhoneDisplayPath(where);
            AddInfo("Where", phoneWhere != null ? "Phone (Phone Link): " + phoneWhere : where);
            AddUsageInfo(item);

            string content = item.Content ?? string.Empty;
            if (content.Length > 0)
            {
                _previewText.Text = content.Length > 1200 ? content.Substring(0, 1200) + "…" : content;
                _previewTextBox.Visibility = Visibility.Visible;
            }
            else if (cloudOnly && !item.IsFolder)
            {
                _previewText.Text = "This file is online-only (stored in the cloud). SpotSearch doesn't download it; its text is searchable once it's on this PC.";
                _previewTextBox.Visibility = Visibility.Visible;
            }
            else if (!item.IsFolder && TextExtractor.IsContentSupported(item.Extension, _config) && !item.ContentIndexed)
            {
                _previewText.Text = "The text inside this file is still being read.";
                _previewTextBox.Visibility = Visibility.Visible;
            }

            if (item.IsFolder)
            {
                AddAction("Open folder", true, () => OpenContainingFolder(item));
            }
            else
            {
                AddAction("Open", true, () => OpenFileDirect(item));
                AddAction("Show in folder", false, () => OpenContainingFolder(item));
            }
            AddAction("Copy path", false, () => { CopyText(item.FullPath); _statusText.Text = "Path copied to the clipboard"; });
            AddPinAction(item);
        }

        private void AddUsageInfo(IndexedItem item)
        {
            var e = _usage.GetEntry(item.FullPath);
            if (e == null || e.Count <= 0 || e.LastUsedTicks <= 0) return;
            AddInfo("Opened", (e.Count == 1 ? "once" : e.Count + " times") + ", last " + ShortDate(e.LastUsedTicks).Replace("Today ", "today ").Replace("Yesterday", "yesterday"));
        }

        private void AddPinAction(IndexedItem item)
        {
            bool pinned = _usage.IsPinned(item.FullPath);
            AddAction(pinned ? "Unpin" : "Pin to top", false, () => TogglePin(item));
        }

        private void TogglePin(IndexedItem item)
        {
            bool pin = !_usage.IsPinned(item.FullPath);
            _usage.SetPinned(item.FullPath, pin);
            _statusText.Text = pin ? "Pinned: " + item.Name + " now comes first when it matches" : "Unpinned " + item.Name;
            RunSearch();
        }

        private static void ShowInExplorer(string file)
        {
            try { Process.Start("explorer.exe", "/select,\"" + file + "\""); } catch { }
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHGetKnownFolderPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out string path);

        /// <summary>The program file behind an installed app (null for Store apps or when it can't be found).</summary>
        private static string ResolveAppFile(IndexedItem item)
        {
            try
            {
                string t = item.LaunchTarget ?? item.FullPath ?? string.Empty;
                const string prefix = "shell:AppsFolder\\";
                if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) t = t.Substring(prefix.Length);
                if (t.Length > 3 && t[1] == ':' && File.Exists(t)) return t;
                // "{known-folder-guid}\Telegram Desktop\Telegram.exe"
                if (t.StartsWith("{") && t.IndexOf("}\\", StringComparison.Ordinal) > 0)
                {
                    int close = t.IndexOf("}\\", StringComparison.Ordinal);
                    Guid id;
                    string root;
                    if (Guid.TryParse(t.Substring(1, close - 1), out id) && SHGetKnownFolderPath(id, 0, IntPtr.Zero, out root) == 0 && root != null)
                    {
                        string full = Path.Combine(root, t.Substring(close + 2));
                        if (File.Exists(full)) return full;
                    }
                }
            }
            catch { }
            return null;
        }

        private void AddInfo(string label, string value)
        {
            AddInfo(label, value, true);
        }

        /// <param name="wrap">false for one long word (a package name): cut with "…" instead of breaking mid-word.</param>
        private void AddInfo(string label, string value, bool wrap)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var l = new TextBlock { Text = label, FontSize = 12, Foreground = Theme.TextFaint };
            g.Children.Add(l);
            var v = new TextBlock { Text = value, FontSize = 12, Foreground = Theme.Text, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
            if (!wrap) { v.TextTrimming = TextTrimming.CharacterEllipsis; v.ToolTip = value; }
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            _previewInfo.Children.Add(g);
        }

        private void AddAction(string label, bool primary, Action act)
        {
            var b = Btn(primary ? "Primary" : "Subtle", label);
            b.Margin = new Thickness(0, 0, 0, 6);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.Click += (s, e) => act();
            _previewActions.Children.Add(b);
        }

        private static readonly HashSet<string> SelfDecodedPictures = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".jfif", ".bmp", ".gif", ".tif", ".tiff", ".ico" };

        /// <summary>
        /// A big preview without loading other programs' thumbnail plugins into SpotSearch (some bring
        /// 100+ MB of image libraries that never unload): common pictures are decoded here, and for
        /// videos, PDFs and other types only a thumbnail Windows already has in its cache is used.
        /// </summary>
        private static BitmapSource GetPreviewPicture(IndexedItem item)
        {
            string path = item.FullPath;
            if (item.Kind == ItemKind.Image && SelfDecodedPictures.Contains(item.Extension ?? string.Empty) && item.SizeBytes < 60L * 1024 * 1024)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        // Phone photos are often stored sideways with an EXIF note saying how to turn them.
                        int angle = 0;
                        try
                        {
                            var frame = BitmapFrame.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                            var meta = frame.Metadata as BitmapMetadata;
                            object o = meta != null && meta.ContainsQuery("/app1/ifd/{ushort=274}") ? meta.GetQuery("/app1/ifd/{ushort=274}") : null;
                            if (o is ushort)
                            {
                                ushort orient = (ushort)o;
                                angle = orient == 3 ? 180 : orient == 6 ? 90 : orient == 8 ? 270 : 0;
                            }
                        }
                        catch { }
                        fs.Position = 0;

                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.StreamSource = fs;
                        bi.DecodePixelWidth = 300;
                        bi.CacheOption = BitmapCacheOption.OnLoad;            // read now, don't keep the file open
                        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                        bi.EndInit();
                        bi.Freeze();
                        if (angle == 0) return bi;
                        var turned = new TransformedBitmap(bi, new RotateTransform(angle));
                        turned.Freeze();
                        return turned;
                    }
                }
                catch { }
            }
            return GetShellImage(path, 256, NativeMethods.SIIGBF.BiggerSizeOk | NativeMethods.SIIGBF.InCacheOnly)
                ?? GetShellImage(path, 96, NativeMethods.SIIGBF.IconOnly);
        }

        private static BitmapSource GetShellImage(string path, int size, NativeMethods.SIIGBF flags)
        {
            if (string.IsNullOrEmpty(path)) return null;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                NativeMethods.IShellItemImageFactory factory;
                NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(NativeMethods.IShellItemImageFactory).GUID, out factory);
                if (factory == null) return null;
                int hr = factory.GetImage(new NativeMethods.SIZE(size, size), flags, out hbm);
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(factory); } catch { }
                if (hr != 0 || hbm == IntPtr.Zero) return null;
                var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            catch { return null; }
            finally { if (hbm != IntPtr.Zero) NativeMethods.DeleteObject(hbm); }
        }

        // ================================================================== actions

        private void ActivateResult(SearchResult r, bool ctrl)
        {
            if (r == null) return;
            var item = r.Item;
            switch (item.Kind)
            {
                case ItemKind.Calculator:
                    CopyText(item.LaunchTarget);
                    _statusText.Text = "Copied " + item.LaunchTarget + " to the clipboard";
                    return;
                case ItemKind.WebSearch:
                case ItemKind.Setting:
                case ItemKind.App:
                    Launch(item.LaunchTarget, item.FullPath);
                    return;
            }
            if (item.IsFolder || !ctrl) OpenContainingFolder(item);
            else OpenFileDirect(item);
        }

        private void Launch(string target, string usageKey)
        {
            try
            {
                if (target.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + target + "\"") { UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                _usage.RecordUse(usageKey);
                Hide();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open:\n" + ex.Message, "SpotSearch", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void LaunchElevated(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" });
                Hide();
            }
            catch (System.ComponentModel.Win32Exception) { /* No on the UAC prompt */ }
            catch (Exception ex)
            {
                MessageBox.Show("Could not run as administrator:\n" + ex.Message, "SpotSearch", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OpenContainingFolder(IndexedItem item)
        {
            if (item == null) return;
            try
            {
                if (item.Kind == ItemKind.App && !File.Exists(item.FullPath)) { Launch(item.LaunchTarget, item.FullPath); return; }
                if (item.IsFolder)
                {
                    if (!Directory.Exists(item.FullPath)) { ShowMissing(); return; }
                    Process.Start("explorer.exe", "\"" + item.FullPath + "\"");
                }
                else
                {
                    if (!File.Exists(item.FullPath)) { ShowMissing(); return; }
                    Process.Start("explorer.exe", "/select,\"" + item.FullPath + "\"");
                }
                _usage.RecordUse(item.FullPath);
                Hide();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open folder:\n" + ex.Message, "SpotSearch", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OpenFileDirect(IndexedItem item)
        {
            if (item == null) return;
            try
            {
                if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath)) { ShowMissing(); return; }
                Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
                _usage.RecordUse(item.FullPath);
                Hide();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open file:\n" + ex.Message, "SpotSearch", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ShowMissing()
        {
            _statusText.Text = "That item was moved or deleted. The index updates automatically.";
        }

        private void CopyText(string text)
        {
            try { Clipboard.SetText(text ?? string.Empty); } catch { }
        }

        private void ShowProperties(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "properties" }); }
            catch { OpenContainingFolder(new IndexedItem { FullPath = path, IsFolder = Directory.Exists(path) }); }
        }

        // ================================================================== page helpers

        private static ScrollViewer Page(UIElement content)
        {
            var host = new StackPanel { MaxWidth = 780, Margin = new Thickness(28, 16, 28, 24) };
            host.Children.Add(content);
            return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = host };
        }

        private static TextBlock SectionTitle(string text)
        {
            var t = T(text, 13, Theme.Text, FontWeights.SemiBold);
            t.Margin = new Thickness(2, 20, 0, 8);
            return t;
        }

        private static Border Card(params UIElement[] rows)
        {
            var sp = new StackPanel();
            for (int i = 0; i < rows.Length; i++)
            {
                if (i > 0) sp.Children.Add(HLine());
                sp.Children.Add(rows[i]);
            }
            return new Border { Background = Theme.CardBg, CornerRadius = new CornerRadius(10), Child = sp };
        }

        private static FrameworkElement Row(UIElement child)
        {
            return new Border { Padding = new Thickness(16, 12, 16, 12), Child = child };
        }

        private static CheckBox Toggle(string title, string desc)
        {
            var sp = new StackPanel();
            sp.Children.Add(T(title, 13, Theme.Text, FontWeights.Normal));
            sp.Children.Add(new TextBlock { Text = desc ?? "", FontSize = 11.5, Foreground = Theme.TextMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            return new CheckBox { Content = sp };
        }

        private static void SetToggleText(CheckBox cb, string title, string desc)
        {
            var sp = (StackPanel)cb.Content;
            ((TextBlock)sp.Children[0]).Text = title;
            ((TextBlock)sp.Children[1]).Text = desc;
        }

        private static Grid LabeledRow(string title, string desc, UIElement control)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(T(title, 13, Theme.Text, FontWeights.Normal));
            if (!string.IsNullOrEmpty(desc))
                sp.Children.Add(new TextBlock { Text = desc, FontSize = 11.5, Foreground = Theme.TextMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 16, 0) });
            g.Children.Add(sp);
            Grid.SetColumn(control, 1);
            g.Children.Add(control);
            return g;
        }

        private static List<Button> Choices(Panel host, string[] labels, Action<int> onPick)
        {
            var list = new List<Button>();
            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                var b = Btn("Chip", labels[i]);
                b.Margin = new Thickness(6, 3, 0, 3);
                b.Click += (s, e) => onPick(idx);
                list.Add(b);
                host.Children.Add(b);
            }
            return list;
        }

        private static void PaintChoices(List<Button> list, int selected)
        {
            for (int i = 0; i < list.Count; i++)
            {
                list[i].Background = i == selected ? Theme.Accent : Theme.KeyCap;
                list[i].Foreground = i == selected ? Brushes.White : Theme.TextMuted;
            }
        }

        // ================================================================== settings page

        private FrameworkElement BuildSettingsPanel()
        {
            var sp = new StackPanel();

            var first = SectionTitle("Where to search");
            first.Margin = new Thickness(2, 4, 0, 8);
            sp.Children.Add(first);
            _chkAllDrives = Toggle("All internal drives", "C:, D: and other fixed drives are searched automatically");
            _chkRemovable = Toggle("USB drives and SD cards", "Searched while plugged in. They can still be safely ejected.");
            _chkHidden = Toggle("Hidden and system folders", "Usually not needed, and makes the index larger");
            _chkPhone = Toggle("Phone files (Phone Link)", "Your phone's photos and downloads that Windows shows on this PC. They are listed after PC files.");
            sp.Children.Add(Card(Row(_chkAllDrives), Row(_chkRemovable), Row(_chkPhone), Row(_chkHidden)));

            sp.Children.Add(SectionTitle("Places"));
            _placesPanel = new StackPanel();
            var placeButtons = new WrapPanel { Margin = new Thickness(16, 12, 16, 12) };
            var addBtn = Btn("Subtle", "Add folder…");
            addBtn.Click += (s, e) =>
            {
                string p = PickFolder("Choose a folder or network location to search");
                if (p != null && !_config.SearchRoots.Any(r => r.Equals(p, StringComparison.OrdinalIgnoreCase)))
                {
                    _config.SearchRoots.Add(p);
                    ConfigManager.Save(_config);
                    RefreshSettingsUi();
                    _index.Reindex(_config);
                }
            };
            var exBtn = Btn("Subtle", "Exclude folder…");
            exBtn.Margin = new Thickness(8, 0, 0, 0);
            exBtn.Click += (s, e) =>
            {
                string p = PickFolder("Choose a folder SpotSearch should skip");
                if (p != null && !_config.ExcludedFolders.Any(r => r.Equals(p, StringComparison.OrdinalIgnoreCase)))
                {
                    _config.ExcludedFolders.Add(p);
                    ConfigManager.Save(_config);
                    RefreshSettingsUi();
                    _index.Reindex(_config);
                }
            };
            var reBtn = Btn("Ghost", "Re-index now");
            reBtn.Margin = new Thickness(8, 0, 0, 0);
            reBtn.Click += (s, e) => { _index.Reindex(_config); _index.ReloadApps(); _statusText.Text = "Re-indexing in the background…"; };
            placeButtons.Children.Add(addBtn);
            placeButtons.Children.Add(exBtn);
            placeButtons.Children.Add(reBtn);
            var placesWrap = new StackPanel();
            placesWrap.Children.Add(_placesPanel);
            placesWrap.Children.Add(placeButtons);
            sp.Children.Add(new Border { Background = Theme.CardBg, CornerRadius = new CornerRadius(10), Child = placesWrap });

            sp.Children.Add(SectionTitle("Search inside files"));
            _chkContent = Toggle("Words inside documents", "PDF, Word, Excel, PowerPoint, OpenDocument, EPUB, text and code files");
            _chkOldOffice = Toggle("Older Office files", ".doc, .xls, .ppt, .rtf and Outlook .msg");
            _chkOcr = Toggle("Text in pictures and scanned PDFs", "Uses the OCR engine built into Windows. Slower; reads in the background.");
            if (!OcrHelper.IsAvailable)
            {
                _chkOcr.IsEnabled = false;
                SetToggleText(_chkOcr, "Text in pictures and scanned PDFs", "Not available: no Windows OCR language is installed");
            }
            _maxSizeBox = new TextBox { Style = Theme.S("Field"), Width = 80, TextAlignment = TextAlignment.Center };
            sp.Children.Add(Card(Row(_chkContent), Row(_chkOldOffice), Row(_chkOcr),
                Row(LabeledRow("Skip files larger than (MB)", "Very large files take long to read", _maxSizeBox))));

            sp.Children.Add(SectionTitle("General"));
            var hk = new WrapPanel { MaxWidth = 440, HorizontalAlignment = HorizontalAlignment.Right };
            _hotkeyChoices = Choices(hk, HotkeyManager.ModeLabels, i => { _hotkeyIdx = i; PaintChoices(_hotkeyChoices, i); AutoSave(); });
            var web = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var engineNames = new string[WebEngines.GetLength(0)];
            for (int i = 0; i < engineNames.Length; i++) engineNames[i] = WebEngines[i, 0];
            _webChoices = Choices(web, engineNames, i => { _webIdx = i; PaintChoices(_webChoices, i); AutoSave(); });
            _chkStartup = Toggle("Start with Windows", "So the shortcut always works");
            if (Program.IsPortable)
            {
                _chkStartup.IsEnabled = false;
                SetToggleText(_chkStartup, "Start with Windows", "Not available when running from a USB drive. Install SpotSearch to use this.");
            }
            sp.Children.Add(Card(
                Row(LabeledRow("Shortcut", "Opens SpotSearch from anywhere", hk)),
                Row(LabeledRow("Web search", "Used by the last result in the list", web)),
                Row(_chkStartup)));

            // Every change is saved the moment it is made.
            foreach (var cb in new[] { _chkAllDrives, _chkRemovable, _chkPhone, _chkHidden, _chkContent, _chkOldOffice, _chkOcr, _chkStartup })
            {
                cb.Checked += (s, e) => AutoSave();
                cb.Unchecked += (s, e) => AutoSave();
            }
            _maxSizeBox.LostKeyboardFocus += (s, e) => AutoSave();
            _maxSizeBox.KeyDown += (s, e) => { if (e.Key == Key.Enter) { AutoSave(); e.Handled = true; } };

            sp.Children.Add(SectionTitle("About"));
            string ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            var openLog = Btn("Subtle", "Open log file");
            openLog.Click += (s, e) =>
            {
                try { if (File.Exists(Log.FilePath)) Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); else _statusText.Text = "No log entries yet."; }
                catch { }
            };
            var site = Btn("Subtle", "Project page");
            site.Margin = new Thickness(8, 0, 0, 0);
            site.Click += (s, e) => { try { Process.Start(new ProcessStartInfo(ProjectUrl) { UseShellExecute = true }); Hide(); } catch { } };
            var aboutButtons = new StackPanel { Orientation = Orientation.Horizontal };
            aboutButtons.Children.Add(openLog);
            aboutButtons.Children.Add(site);
            sp.Children.Add(Card(Row(LabeledRow("SpotSearch " + ver,
                "Free and open source (MIT). Everything stays on this PC. Changes on this page are saved automatically.", aboutButtons))));
            return Page(sp);
        }

        private const string ProjectUrl = "https://github.com/nuggetscope-labs/spotsearch";
        private bool _loadingSettings;

        private void AutoSave()
        {
            if (_loadingSettings || _currentTab != 2) return;
            SaveSettings();
        }

        private string PickFolder(string description)
        {
            _contextMenuOpen = true;
            try
            {
                using (var dlg = new Forms.FolderBrowserDialog())
                {
                    dlg.Description = description;
                    dlg.ShowNewFolderButton = false;
                    return dlg.ShowDialog() == Forms.DialogResult.OK ? dlg.SelectedPath : null;
                }
            }
            finally { _contextMenuOpen = false; }
        }

        private UIElement PlaceRow(string glyph, string path, string note, Brush noteBrush, Action onRemove)
        {
            var g = new Grid { Margin = new Thickness(16, 8, 10, 8), MinHeight = 28 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            var gl = Glyph(glyph, 15, Theme.TextMuted);
            gl.HorizontalAlignment = HorizontalAlignment.Left;
            g.Children.Add(gl);
            var p = T(path, 13, Theme.Text, FontWeights.Normal);
            p.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(p, 1);
            g.Children.Add(p);
            var n = T(note, 11.5, noteBrush, FontWeights.Normal);
            n.Margin = new Thickness(10, 0, 6, 0);
            Grid.SetColumn(n, 2);
            g.Children.Add(n);
            if (onRemove != null)
            {
                var x = IconBtn("", "Remove");
                x.FontSize = 10;
                x.Width = 28;
                x.Height = 28;
                x.Click += (s, e) => onRemove();
                Grid.SetColumn(x, 3);
                g.Children.Add(x);
            }
            return g;
        }

        private void RefreshSettingsUi()
        {
            bool wasLoading = _loadingSettings;
            _loadingSettings = true;
            try { FillSettingsUi(); }
            finally { _loadingSettings = wasLoading; }
        }

        private void FillSettingsUi()
        {
            _placesPanel.Children.Clear();
            var rows = new List<UIElement>();
            if (_config.IncludeAllDrives)
            {
                foreach (var d in ConfigManager.GetDriveRoots(_config))
                {
                    bool usb = ConfigManager.IsRemovableRoot(d);
                    rows.Add(PlaceRow(usb ? "" : "", d, usb ? "USB drive · automatic" : "Drive · automatic", Theme.TextFaint, null));
                }
            }
            foreach (var r in _config.SearchRoots)
            {
                string path = r;
                rows.Add(PlaceRow("", path, "Folder", Theme.TextMuted, () =>
                {
                    _config.SearchRoots.RemoveAll(x => x.Equals(path, StringComparison.OrdinalIgnoreCase));
                    ConfigManager.Save(_config); RefreshSettingsUi(); _index.Reindex(_config);
                }));
            }
            foreach (var r in _config.ExcludedFolders)
            {
                string path = r;
                rows.Add(PlaceRow("", path, "Skipped", Theme.Amber, () =>
                {
                    _config.ExcludedFolders.RemoveAll(x => x.Equals(path, StringComparison.OrdinalIgnoreCase));
                    ConfigManager.Save(_config); RefreshSettingsUi(); _index.Reindex(_config);
                }));
            }
            for (int i = 0; i < rows.Count; i++)
            {
                if (i > 0) _placesPanel.Children.Add(HLine());
                _placesPanel.Children.Add(rows[i]);
            }
            if (rows.Count > 0) _placesPanel.Children.Add(HLine());

            _hotkeyIdx = Math.Max(0, Array.IndexOf(HotkeyManager.Modes, _config.HotkeyMode));
            PaintChoices(_hotkeyChoices, _hotkeyIdx);
            _webIdx = 0;
            for (int i = 0; i < WebEngines.GetLength(0); i++) if (WebEngines[i, 1] == _config.WebSearchUrl) _webIdx = i;
            PaintChoices(_webChoices, _webIdx);
            _chkAllDrives.IsChecked = _config.IncludeAllDrives;
            _chkRemovable.IsChecked = _config.IncludeRemovableDrives;
            _chkContent.IsChecked = _config.IndexContent;
            _chkOldOffice.IsChecked = _config.IndexOldOfficeFiles;
            _chkOcr.IsChecked = _config.OcrImages && OcrHelper.IsAvailable;
            _chkHidden.IsChecked = _config.IncludeHiddenAndSystem;
            _chkPhone.IsChecked = _config.IncludePhoneFiles;
            _chkStartup.IsChecked = _config.StartWithWindows && !Program.IsPortable;
            _maxSizeBox.Text = _config.MaxContentFileSizeMB.ToString();
        }

        private void SaveSettings()
        {
            string oldMode = _config.HotkeyMode;
            string newMode = HotkeyManager.Modes[Math.Max(0, Math.Min(_hotkeyIdx, HotkeyManager.Modes.Length - 1))];
            if (newMode != oldMode || !_hotkeys.IsRegistered)
            {
                if (_hotkeys.Register(newMode)) _config.HotkeyMode = newMode;
                else
                {
                    _hotkeys.Register(oldMode);
                    MessageBox.Show(HotkeyManager.LabelFor(newMode) + " is already used by another app. Please choose a different shortcut.",
                        "SpotSearch", MessageBoxButton.OK, MessageBoxImage.Warning);
                    RefreshSettingsUi();
                    return;
                }
            }
            _hotkeyBadge.Text = HotkeyManager.LabelFor(_config.HotkeyMode);
            if (TrayIcon != null) TrayIcon.Text = "SpotSearch (" + HotkeyManager.LabelFor(_config.HotkeyMode) + ")";

            bool turnedOnOldOffice = !_config.IndexOldOfficeFiles && _chkOldOffice.IsChecked == true;
            bool turnedOnOcr = !_config.OcrImages && _chkOcr.IsChecked == true;
            int oldMaxMb = _config.MaxContentFileSizeMB;
            int maxMb;
            if (!int.TryParse(_maxSizeBox.Text, out maxMb) || maxMb <= 0) maxMb = oldMaxMb;
            maxMb = Math.Min(maxMb, 2000);

            bool needReindex = _config.IndexContent != (_chkContent.IsChecked == true)
                || _config.IncludeHiddenAndSystem != (_chkHidden.IsChecked == true)
                || _config.IncludePhoneFiles != (_chkPhone.IsChecked == true)
                || _config.IncludeAllDrives != (_chkAllDrives.IsChecked == true)
                || _config.IncludeRemovableDrives != (_chkRemovable.IsChecked == true)
                || maxMb > oldMaxMb || turnedOnOldOffice || turnedOnOcr;

            _config.IndexContent = _chkContent.IsChecked == true;
            _config.IndexOldOfficeFiles = _chkOldOffice.IsChecked == true;
            _config.OcrImages = _chkOcr.IsChecked == true;
            _config.IncludeHiddenAndSystem = _chkHidden.IsChecked == true;
            _config.IncludePhoneFiles = _chkPhone.IsChecked == true;
            _config.IncludeAllDrives = _chkAllDrives.IsChecked == true;
            _config.IncludeRemovableDrives = _chkRemovable.IsChecked == true;
            _config.MaxContentFileSizeMB = maxMb;
            _config.WebSearchUrl = WebEngines[Math.Max(0, Math.Min(_webIdx, WebEngines.GetLength(0) - 1)), 1];
            if (!Program.IsPortable) _config.StartWithWindows = _chkStartup.IsChecked == true;
            if (!_config.IncludeAllDrives && _config.SearchRoots.Count == 0)
            {
                MessageBox.Show("Add at least one folder, or keep 'All internal drives' on.", "SpotSearch", MessageBoxButton.OK, MessageBoxImage.Information);
                _config.IncludeAllDrives = true;
            }

            ConfigManager.Save(_config);
            if (!Program.IsPortable) ConfigManager.ApplyStartupSetting(_config.StartWithWindows, Program.ExePath);

            if (turnedOnOldOffice || turnedOnOcr || maxMb > oldMaxMb)
            {
                var cfg = _config;
                long oldLimit = (long)oldMaxMb * 1024L * 1024L;
                _index.InvalidateContent(it =>
                {
                    string ext = it.Extension ?? string.Empty;
                    if (turnedOnOldOffice && (ext == ".doc" || ext == ".xls" || ext == ".ppt" || ext == ".rtf" || ext == ".msg" || ext == ".dot" || ext == ".xlt" || ext == ".pps" || ext == ".pot" || ext == ".vsd")) return true;
                    if (turnedOnOcr && TextExtractor.OcrImageExts.Contains(ext)) return true;
                    if (turnedOnOcr && ext == ".pdf" && (it.Content ?? string.Empty).Length < 50) return true;
                    if (it.SizeBytes > oldLimit && TextExtractor.IsContentSupported(ext, cfg)) return true;
                    return false;
                });
            }
            if (needReindex) _index.Reindex(_config);
            RefreshSettingsUi();
            _statusText.Text = needReindex ? "Saved. Refreshing the index in the background…" : "Saved.";
        }

        // ================================================================== kind helpers

        private static string KindLabel(IndexedItem item)
        {
            switch (item.Kind)
            {
                case ItemKind.Folder: return "Folder";
                case ItemKind.Pdf: return "PDF";
                case ItemKind.Document: return "Document";
                case ItemKind.Spreadsheet: return "Spreadsheet";
                case ItemKind.Image: return "Image";
                case ItemKind.Video: return "Video";
                case ItemKind.Audio: return "Audio";
                case ItemKind.Program: return "Program";
                case ItemKind.Archive: return "Archive";
                case ItemKind.Code: return "Code";
                case ItemKind.App: return "Application";
                case ItemKind.Setting: return "Setting";
                case ItemKind.Calculator: return "Calculator";
                case ItemKind.WebSearch: return "Web";
                default:
                    string ext = (item.Extension ?? "").TrimStart('.').ToUpperInvariant();
                    return ext.Length > 0 ? ext + " file" : "File";
            }
        }

        private static string KindGlyph(ItemKind kind)
        {
            switch (kind)
            {
                case ItemKind.Folder: return "";
                case ItemKind.Pdf: return "";
                case ItemKind.Document: return "";
                case ItemKind.Spreadsheet: return "";
                case ItemKind.Image: return "";
                case ItemKind.Video: return "";
                case ItemKind.Audio: return "";
                case ItemKind.Program: return "";
                case ItemKind.Archive: return "";
                case ItemKind.Code: return "";
                case ItemKind.App: return "";
                case ItemKind.Setting: return "";
                case ItemKind.Calculator: return "";
                case ItemKind.WebSearch: return "";
                default: return "";
            }
        }

        private static Brush KindBrush(ItemKind kind)
        {
            switch (kind)
            {
                case ItemKind.Folder: return Theme.Make("#FFF6C552");
                case ItemKind.Pdf: return Theme.Make("#FFF87171");
                case ItemKind.Document: return Theme.Make("#FF60A5FA");
                case ItemKind.Spreadsheet: return Theme.Make("#FF4ADE80");
                case ItemKind.Image: return Theme.Make("#FFC084FC");
                case ItemKind.Video: return Theme.Make("#FFFB923C");
                case ItemKind.Audio: return Theme.Make("#FFF472B6");
                case ItemKind.Archive: return Theme.Make("#FFFACC15");
                case ItemKind.Code: return Theme.Make("#FF2DD4BF");
                case ItemKind.App: return Theme.Make("#FF38BDF8");
                case ItemKind.Calculator: return Theme.Make("#FF34D399");
                case ItemKind.WebSearch: return Theme.Make("#FFA78BFA");
                default: return Theme.Make("#FF9CA3AF");
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F0") + " KB";
            if (bytes < 1024L * 1024L * 1024L) return (bytes / (1024.0 * 1024.0)).ToString("F1") + " MB";
            return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("F2") + " GB";
        }
    }
}
