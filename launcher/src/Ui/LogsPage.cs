using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AkvrLauncher
{
    /// <summary>Every log the mod, the game, SteamVR and the launcher write, readable live, plus the session reports.</summary>
    internal sealed class LogsPage : Grid, IPage
    {
        sealed class Source
        {
            public string Name, Path, Group;
            public bool Live;   // the launcher's own log (in memory)
            public override string ToString() => Name;
        }

        public sealed class Line   // bound by the item template: properties, not fields
        {
            public string Text { get; set; }
            public Brush Brush { get; set; }
        }

        readonly MainWindow _w;
        readonly ListBox _sources = new ListBox();
        readonly ListBox _lines = new ListBox();
        readonly TextBox _filter = new TextBox();
        readonly CheckBox _follow;
        readonly TextBlock _info = Ui.Dim("");
        readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        Source _current;
        long _lastLength = -1;
        DateTime _lastWrite;
        List<string> _all = new List<string>();
        string _partial = "";
        ObservableCollection<Line> _shown = new ObservableCollection<Line>();

        static readonly Brush ErrBrush = Theme.B(Color.FromRgb(0xFF, 0x8A, 0x94));
        static readonly Brush WarnBrush = Theme.B(Color.FromRgb(0xF4, 0xC8, 0x6A));
        static readonly Brush OkBrush = Theme.B(Color.FromRgb(0x7F, 0xE0, 0xA8));
        static readonly Brush NormBrush = Theme.B(Color.FromRgb(0xB8, 0xC6, 0xCF));

        public LogsPage(MainWindow w)
        {
            _w = w;
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // left: sources + reports
            var left = new Grid();
            left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _sources.ItemContainerStyle = Theme.Style("HudListItem");
            _sources.SelectionChanged += (s, e) => Open(_sources.SelectedItem is ListBoxItem li ? li.Tag as Source : null);
            left.Children.Add(_sources);
            var lb = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            var reports = Ui.Button("Session reports", (s, e) => FileUtil.OpenFolder(AppInfo.ReportsDir), "HudButtonSmall", "Every session's logs, zipped, ready to send");
            reports.HorizontalAlignment = HorizontalAlignment.Stretch;
            lb.Children.Add(reports);
            var newReport = Ui.Button("Save a report now", (s, e) => SaveReportNow(), "HudButtonSmall", "Collect the current logs into a zip (for problems you see without a crash)");
            newReport.HorizontalAlignment = HorizontalAlignment.Stretch;
            newReport.Margin = new Thickness(0, 8, 0, 0);
            lb.Children.Add(newReport);
            Grid.SetRow(lb, 1);
            left.Children.Add(lb);
            Children.Add(new HudFrame { Caption = "Logs", Child = left, Inner = new Thickness(10, 36, 10, 12) });

            // right: viewer
            var right = new Grid();
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var bar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _filter.ToolTip = "Show only lines containing this text";
            _filter.TextChanged += (s, e) => Rebuild(true);
            var filterHost = new Grid();
            var hint = Ui.Text("Filter lines…", 12, Theme.B(Theme.TextFaint));
            hint.IsHitTestVisible = false; hint.Margin = new Thickness(9, 5, 0, 0);
            _filter.TextChanged += (s, e) => hint.Visibility = _filter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            filterHost.Children.Add(_filter); filterHost.Children.Add(hint);
            bar.Children.Add(filterHost);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0) };
            _follow = new CheckBox { Style = Theme.Style("Switch"), Content = Ui.Text("Follow", 12.5), IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 0) };
            tools.Children.Add(_follow);
            foreach (var (label, act, tip) in new (string, Action, string)[]
            {
                ("Copy", Copy, "Copy the selected lines (or everything shown)"),
                ("Open", () => { if (_current?.Path != null) FileUtil.OpenFile(_current.Path); }, "Open in your text editor"),
                ("Folder", () => { if (_current?.Path != null) FileUtil.OpenFolder(_current.Path); }, "Show in Explorer"),
            })
            {
                var b = Ui.Button(label, (s, e) => act(), "HudButtonSmall", tip);
                b.Margin = new Thickness(6, 0, 0, 0);
                tools.Children.Add(b);
            }
            Grid.SetColumn(tools, 1);
            bar.Children.Add(tools);
            right.Children.Add(bar);

            _lines.ItemContainerStyle = Theme.Style("LogLine");
            _lines.FontFamily = Theme.Mono;
            _lines.FontSize = 12;
            _lines.SelectionMode = SelectionMode.Extended;
            _lines.Background = Theme.B(Color.FromRgb(0x06, 0x09, 0x0C));
            _lines.BorderBrush = Theme.B(Theme.Line);
            _lines.BorderThickness = new Thickness(1);
            _lines.Padding = new Thickness(0, 4, 0, 4);
            ScrollViewer.SetHorizontalScrollBarVisibility(_lines, ScrollBarVisibility.Auto);
            VirtualizingPanel.SetIsVirtualizing(_lines, true);
            VirtualizingPanel.SetVirtualizationMode(_lines, VirtualizationMode.Recycling);
            _lines.ItemTemplate = LineTemplate();
            _lines.KeyDown += (s, e) => { if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { Copy(); e.Handled = true; } };
            Grid.SetRow(_lines, 1);
            right.Children.Add(_lines);
            _info.Margin = new Thickness(0, 8, 0, 0);
            Grid.SetRow(_info, 2);
            right.Children.Add(_info);
            var rf = new HudFrame { Caption = "Viewer", Child = right, Inner = new Thickness(14, 36, 14, 12) };
            Grid.SetColumn(rf, 2);
            Children.Add(rf);

            _timer.Tick += (s, e) => Poll();
            IsVisibleChanged += (s, e) => { if (IsVisible) _timer.Start(); else _timer.Stop(); };
            Log.Line += line => { if (_current?.Live == true) Dispatcher.BeginInvoke(new Action(() => Append(line))); };
        }

        static DataTemplate LineTemplate()
        {
            var f = new FrameworkElementFactory(typeof(TextBlock));
            f.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text"));
            f.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Brush"));
            return new DataTemplate { VisualTree = f };
        }

        public void OnShown() => RefreshSources();

        public void SelectLive()
        {
            RefreshSources();
            // while playing, the mod's main log is the interesting one
            var want = new[] { "akn_log.txt", "akvr_startup_log.txt", "BmSDK.log", "launcher.log" };
            foreach (var n in want)
            {
                var item = _sources.Items.OfType<ListBoxItem>().FirstOrDefault(i => (i.Tag as Source)?.Name == n);
                if (item != null) { _sources.SelectedItem = item; return; }
            }
        }

        List<Source> Gather()
        {
            var list = new List<Source> { new Source { Name = "launcher.log", Path = Log.FilePath, Group = "Launcher", Live = true } };
            var g = _w.Env?.Game;
            if (g != null)
            {
                void Add(string path, string group)
                {
                    if (File.Exists(path)) list.Add(new Source { Name = System.IO.Path.GetFileName(path), Path = path, Group = group });
                }
                foreach (var n in new[] { "akvr_startup_log.txt", "akvr_mode_log.txt", "BmSDK.log" }) Add(System.IO.Path.Combine(g.Win64, n), "Mod");
                foreach (var n in new[] { "akn_log.txt", "akn_log_prev.txt" }) Add(System.IO.Path.Combine(g.Win64, "akn", n), "Mod (native)");
                try
                {
                    foreach (var f in Directory.GetFiles(g.Win64, "akvr_*.txt").Concat(Directory.GetFiles(g.Win64, "akvr_*.log")).OrderBy(x => x))
                        if (!list.Any(s => s.Path == f)) Add(f, "Mod");
                    string cap = System.IO.Path.Combine(g.Win64, "akvr_captures");
                    if (Directory.Exists(cap))
                        foreach (var f in Directory.GetFiles(cap, "*.txt").OrderByDescending(File.GetLastWriteTime).Take(8)) Add(f, "Mod captures");
                    if (Directory.Exists(g.LogsDir))
                        foreach (var f in Directory.GetFiles(g.LogsDir, "*.log").OrderByDescending(File.GetLastWriteTime).Take(6)) Add(f, "Game");
                }
                catch { }
                Add(System.IO.Path.Combine(g.Win64, "akvr_settings.ini"), "Mod settings");
            }
            string steam = GameLocator.SteamPath();
            if (steam != null)
                foreach (var n in new[] { "vrserver.txt", "vrcompositor.txt", "vrclient_BatmanAK.txt" })
                {
                    string p = System.IO.Path.Combine(steam, "logs", n);
                    if (File.Exists(p)) list.Add(new Source { Name = n, Path = p, Group = "SteamVR" });
                }
            if (File.Exists(System.IO.Path.Combine(AppInfo.LogsDir, "launcher.prev.log")))
                list.Add(new Source { Name = "launcher.prev.log", Path = System.IO.Path.Combine(AppInfo.LogsDir, "launcher.prev.log"), Group = "Launcher" });
            return list;
        }

        void RefreshSources()
        {
            string keep = _current?.Path;
            _sources.Items.Clear();
            string group = null;
            foreach (var s in Gather())
            {
                if (s.Group != group)
                {
                    group = s.Group;
                    var head = new ListBoxItem { Content = new SpacedText { Text = group.ToUpperInvariant(), Size = 10, Spacing = 2, Foreground = Theme.B(Theme.Accent, 0.8) }, IsEnabled = false, Margin = new Thickness(10, 10, 0, 2), Focusable = false };
                    _sources.Items.Add(head);
                }
                var sp = new StackPanel();
                sp.Children.Add(Ui.Text(s.Name, 12.5, null, FontWeights.SemiBold, wrap: TextWrapping.NoWrap));
                string meta = "";
                try { if (!s.Live || File.Exists(s.Path)) { var fi = new FileInfo(s.Path); meta = FileUtil.Size(fi.Length) + " · " + Fmt.Ago(fi.LastWriteTime); } } catch { }
                if (s.Live) meta = "this session · live";
                sp.Children.Add(Ui.Text(meta, 11, Theme.B(Theme.TextFaint), wrap: TextWrapping.NoWrap));
                var item = new ListBoxItem { Content = sp, Tag = s, ToolTip = s.Path };
                _sources.Items.Add(item);
                if (s.Path == keep) _sources.SelectedItem = item;
            }
            if (_sources.SelectedItem == null)
                _sources.SelectedItem = _sources.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is Source);
        }

        void Open(Source s)
        {
            _current = s;
            _lastLength = -1;
            _all = new List<string>();
            _partial = "";
            if (s == null) { _shown = new ObservableCollection<Line>(); _lines.ItemsSource = _shown; _info.Text = ""; return; }
            if (s.Live) { _all = Log.Snapshot().ToList(); _info.Text = s.Path; Rebuild(false); return; }
            Poll();
        }

        void Poll()
        {
            var s = _current;
            if (s == null || s.Live || s.Path == null) return;
            try
            {
                var fi = new FileInfo(s.Path);
                if (!fi.Exists) { _info.Text = "Not there (yet): " + s.Path; return; }
                if (fi.Length == _lastLength && fi.LastWriteTime == _lastWrite) return;
                if (_lastLength >= 0 && fi.Length > _lastLength && fi.Length - _lastLength < (8L << 20))
                {
                    // Only the new bytes: the mod's logs grow all session long.
                    using (var fs = new FileStream(s.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        fs.Position = _lastLength;
                        var buf = new byte[fi.Length - _lastLength];
                        int n = 0, r;
                        while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                        string chunk = _partial + Encoding.UTF8.GetString(buf, 0, n);
                        var parts = chunk.Replace("\r\n", "\n").Split('\n');
                        _partial = parts[parts.Length - 1];
                        for (int k = 0; k < parts.Length - 1; k++) Append(parts[k]);
                        _lastLength += n;
                    }
                }
                else
                {
                    string text = FileUtil.ReadShared(s.Path, 6L << 20);
                    _all = text.Replace("\r\n", "\n").Split('\n').ToList();
                    _partial = "";
                    if (_all.Count > 0 && _all[_all.Count - 1].Length == 0) _all.RemoveAt(_all.Count - 1);
                    _lastLength = fi.Length;
                    Rebuild(false);
                }
                _lastWrite = fi.LastWriteTime;
                _info.Text = $"{s.Path}   ·   {FileUtil.Size(fi.Length)}   ·   {_all.Count:N0} lines   ·   changed {Fmt.Ago(fi.LastWriteTime)}";
            }
            catch (Exception e) { _info.Text = "Can't read it right now: " + e.Message; }
        }

        static Brush BrushFor(string l)
        {
            string x = l.ToLowerInvariant();
            if (x.Contains("error") || x.Contains("fail") || x.Contains("exception") || x.Contains("crash") || x.Contains("fatal")) return ErrBrush;
            if (x.Contains("warn") || x.Contains("missing") || x.Contains("not found") || x.Contains("timed out")) return WarnBrush;
            if (x.Contains(" ok") || x.Contains("ready") || x.Contains("success") || x.Contains("akvr ik")) return OkBrush;
            return NormBrush;
        }

        void Rebuild(bool keepScroll)
        {
            string f = _filter.Text.Trim();
            var shown = string.IsNullOrEmpty(f) ? _all : _all.Where(l => l.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            _shown = new ObservableCollection<Line>(shown.Select(l => new Line { Text = l.Length > 2000 ? l.Substring(0, 2000) + " …" : l, Brush = BrushFor(l) }));
            _lines.ItemsSource = _shown;
            if (_follow.IsChecked == true && _shown.Count > 0) _lines.ScrollIntoView(_shown[_shown.Count - 1]);
        }

        void Append(string line)
        {
            _all.Add(line);
            string f = _filter.Text.Trim();
            if (f.Length > 0 && line.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0) return;
            var item = new Line { Text = line.Length > 2000 ? line.Substring(0, 2000) + " …" : line, Brush = BrushFor(line) };
            _shown.Add(item);
            if (_follow.IsChecked == true) _lines.ScrollIntoView(item);
        }

        void Copy()
        {
            var items = _lines.SelectedItems.Count > 0 ? _lines.SelectedItems.Cast<Line>() : _lines.Items.Cast<Line>();
            var sb = new StringBuilder();
            foreach (var l in items) sb.AppendLine(l.Text);
            try { Clipboard.SetText(sb.ToString()); } catch { }
        }

        void SaveReportNow()
        {
            if (_w.Env?.Game == null) return;
            var s = new GameSession { Game = _w.Env.Game, Runtime = _w.Env.Runtime, Probe = _w.LastProbe, Start = DateTime.Now.AddHours(-12), End = DateTime.Now, Result = SessionResult.Snapshot };
            s.Notes.Add("saved by hand from the Logs page (logs of the last 12 hours)");
            try
            {
                GameRunner.BuildReport(s);
                FileUtil.OpenFolder(s.ReportZip ?? s.ReportDir);
            }
            catch (Exception e) { HudDialog.Show(_w, "Report", e.Message, "OK"); }
        }
    }
}
