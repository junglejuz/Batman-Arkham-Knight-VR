using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AkvrLauncher
{
    /// <summary>Choose where the mod comes from, then download (if needed) and run its installer, showing every line.</summary>
    internal sealed class InstallOverlay : Grid
    {
        readonly MainWindow _w;
        readonly bool _playAfter;
        readonly StackPanel _choices = new StackPanel();
        readonly TextBlock _searching = Ui.Dim("Looking for packages…");
        readonly Button _install;
        readonly Button _pick;
        readonly Button _close;
        readonly ProgressBar _progress = new ProgressBar { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };
        readonly TextBox _log = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        readonly TextBlock _stage = Ui.Text("", 13, Theme.B(Theme.AccentLight), FontWeights.SemiBold);
        readonly Grid _runPanel = new Grid { Visibility = Visibility.Collapsed };
        readonly StackPanel _choosePanel = new StackPanel();
        readonly List<PackageRef> _found = new List<PackageRef>();
        PackageRef _selected;
        CancellationTokenSource _cts;
        bool _running;

        public InstallOverlay(MainWindow w, bool playAfter)
        {
            _w = w;
            _playAfter = playAfter;
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // choose
            string target = w.Env?.Game?.Win64 ?? "";
            _choosePanel.Children.Add(Ui.Text("Install the VR mod into", 13, Theme.B(Theme.TextDim)));
            var tgt = Ui.Text(target, 14, Theme.B(Theme.Text), FontWeights.SemiBold);
            tgt.Margin = new Thickness(0, 2, 0, 18);
            _choosePanel.Children.Add(tgt);
            _choosePanel.Children.Add(Ui.Section("Package"));
            _choosePanel.Children.Add(_searching);
            _choosePanel.Children.Add(_choices);
            var note = Ui.Dim("The mod's own installer does the work: it backs up every file it replaces and your graphics settings, and Uninstall puts them back. Your saves are never touched.");
            note.Margin = new Thickness(0, 14, 0, 18);
            _choosePanel.Children.Add(note);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            _install = Ui.Button("Install", async (s, e) => await RunAsync(), "HudButtonPrimary");
            _install.MinWidth = 180; _install.Height = 40; _install.IsEnabled = false;
            _pick = Ui.Button("Use a zip or folder…", (s, e) => Pick(), "HudButton");
            _pick.Margin = new Thickness(10, 0, 0, 0);
            _close = Ui.Button("Cancel", (s, e) => Close(), "HudButton");
            _close.Margin = new Thickness(10, 0, 0, 0);
            buttons.Children.Add(_install); buttons.Children.Add(_pick); buttons.Children.Add(_close);
            _choosePanel.Children.Add(buttons);
            root.Children.Add(Ui.Scroll(_choosePanel));

            // run
            _runPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _runPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _runPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _runPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _stage.Margin = new Thickness(0, 0, 0, 10);
            _runPanel.Children.Add(_stage);
            _progress.Style = Theme.Style("HudProgress");
            Grid.SetRow(_progress, 1);
            _runPanel.Children.Add(_progress);
            _log.FontFamily = Theme.Mono; _log.FontSize = 11.5;
            _log.Foreground = Theme.B(Color.FromRgb(0xB8, 0xC6, 0xCF));
            Grid.SetRow(_log, 2);
            _runPanel.Children.Add(_log);
            root.Children.Add(_runPanel);

            Children.Add(new HudFrame { Caption = "Install AKVR", Child = root, Inner = new Thickness(24, 42, 24, 22) });
            Loaded += async (s, e) => await FindAsync();
        }

        async Task FindAsync()
        {
            _found.Clear();
            _found.AddRange(await Task.Run(() => Packages.FindLocal()));
            Render();
            bool tester = Prefs.Flag(Prefs.DevTools);
            var rel = await Packages.FindReleaseAsync(tester);
            if (rel != null) _found.Add(rel);
            Render();
            var ci = tester ? await Packages.FindCiBuildAsync() : null;
            if (ci != null) _found.Add(ci);
            _searching.Text = _found.Count == 0
                ? "No package found. Download AKVR-ArkhamKnight.zip from the mod's GitHub page, then use \"Use a zip or folder…\"."
                : "";
            _searching.Visibility = _found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Render();
        }

        void Render()
        {
            _choices.Children.Clear();
            if (_found.Count == 0) return;
            if (_selected == null || !_found.Contains(_selected))
            {
                // Next to the launcher wins (the launcher came in that package); otherwise the newest.
                _selected = _found.FirstOrDefault(p => p.Kind == PackageKind.Folder && p.Label.StartsWith("Package next to"))
                    ?? _found.OrderByDescending(p => p.When ?? DateTime.MinValue).First();
            }
            foreach (var p in _found)
            {
                var sp = new StackPanel();
                var head = new StackPanel { Orientation = Orientation.Horizontal };
                head.Children.Add(Ui.Text(p.Label, 13.5, null, FontWeights.SemiBold, wrap: TextWrapping.NoWrap));
                string kind = p.Kind == PackageKind.Release ? "GITHUB RELEASE" : p.Kind == PackageKind.CiBuild ? "DEV BUILD" : p.Kind == PackageKind.Zip ? "ZIP" : "FOLDER";
                var tag = new Border { BorderBrush = Theme.B(Theme.LineHi), BorderThickness = new Thickness(1), Padding = new Thickness(5, 0, 5, 1), Margin = new Thickness(10, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                tag.Child = new SpacedText { Text = kind, Size = 9.5, Spacing = 1.5, Foreground = Theme.B(Theme.TextDim) };
                head.Children.Add(tag);
                sp.Children.Add(head);
                string detail = p.Kind == PackageKind.CiBuild ? "The newest build of the main branch (uses the GitHub CLI you're signed in to)"
                    : p.Kind == PackageKind.Release ? "From github.com/" + AppInfo.Repo + (p.ViaGh ? " (with the GitHub CLI)" : "")
                    : p.Path;
                var parts = new List<string> { detail };
                if (p.When.HasValue) parts.Add(p.When.Value.ToString("yyyy-MM-dd HH:mm"));
                if (p.Size > 0) parts.Add((p.NeedsDownload ? "download " : "") + FileUtil.Size(p.Size));
                var d = Ui.Text(string.Join("  ·  ", parts), 11.5, Theme.B(Theme.TextDim), wrap: TextWrapping.NoWrap);
                d.Margin = new Thickness(0, 2, 0, 0);
                sp.Children.Add(d);
                var rb = new RadioButton { Content = sp, GroupName = "pkg", Style = Theme.Style("Choice"), IsChecked = p == _selected, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 0, 0, 8) };
                var pp = p;
                rb.Checked += (s, e) => { _selected = pp; UpdateButton(); };
                _choices.Children.Add(rb);
            }
            UpdateButton();
        }

        void UpdateButton()
        {
            _install.IsEnabled = _selected != null && !_running;
            _install.Content = _selected == null ? "Install" : _selected.NeedsDownload ? "Download & install" + (_selected.Size > 0 ? " (" + FileUtil.Size(_selected.Size) + ")" : "") : "Install";
        }

        void Pick()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "AKVR package (*.zip)|*.zip|Installer (Install-AKVR.ps1)|Install-AKVR.ps1", Title = "Pick AKVR-ArkhamKnight.zip, or Install-AKVR.ps1 in an extracted package" };
            if (dlg.ShowDialog(_w) != true) return;
            string f = dlg.FileName;
            PackageRef p;
            if (f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                p = new PackageRef { Kind = PackageKind.Zip, Path = f, Label = Path.GetFileName(f), Size = new FileInfo(f).Length, When = File.GetLastWriteTime(f) };
            else
            {
                string dir = Path.GetDirectoryName(f);
                string err = Packages.Validate(dir);
                if (err != null) { HudDialog.Show(_w, "Not a complete package", "That folder is " + err + ". Extract the whole zip and try again.", "OK"); return; }
                p = new PackageRef { Kind = PackageKind.Folder, Path = dir, Label = Path.GetFileName(dir), When = File.GetLastWriteTime(f) };
            }
            _found.Insert(0, p);
            _selected = p;
            _searching.Visibility = Visibility.Collapsed;
            Render();
        }

        void Say(string line)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _log.AppendText(line + "\n");
                _log.ScrollToEnd();
            }));
        }

        async Task RunAsync()
        {
            var p = _selected;
            var game = _w.Env?.Game;
            if (p == null || game == null || _running) return;
            if (ProcUtil.IsRunning(AppInfo.GameProcess)) { HudDialog.Show(_w, "Install AKVR", "Close the game first.", "OK"); return; }
            _running = true;
            _w.SetBusyExternal(true);
            _choosePanel.Visibility = Visibility.Collapsed;
            _runPanel.Visibility = Visibility.Visible;
            _cts = new CancellationTokenSource();
            bool ok = false;
            try
            {
                _stage.Text = p.NeedsDownload ? "Downloading…" : "Preparing…";
                _progress.Visibility = p.NeedsDownload ? Visibility.Visible : Visibility.Collapsed;
                Log.Info("install from: " + p.Kind + " " + (p.Path ?? p.Url ?? p.RunId.ToString()));
                string pkg = await Packages.PrepareAsync(p, l => { Log.Info("package: " + l); Say(l); },
                    v => Dispatcher.BeginInvoke(new Action(() => _progress.Value = v)), _cts.Token);
                _progress.Visibility = Visibility.Collapsed;
                _stage.Text = "Installing into the game…";
                ok = await ModInstaller.InstallAsync(pkg, p, game, Say, CancellationToken.None);   // never stop the installer halfway
                Packages.Cleanup();
            }
            catch (OperationCanceledException) { Say("Cancelled."); }
            catch (Exception e) { Log.Error("install failed: " + e); Say("STOPPED: " + e.Message); }
            finally
            {
                _running = false;
                _w.SetBusyExternal(false);
            }
            await _w.RefreshAsync();
            bool installed = _w.Env?.Mod.Installed == true;
            _stage.Text = ok && installed ? "AKVR is installed." : "The install did not finish. The lines above say why.";
            _stage.Foreground = Theme.B(ok && installed ? Theme.Good : Theme.Bad);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            if (ok && installed)
            {
                var play = Ui.Button(_playAfter ? "Play in VR" : "Done", async (s, e) => { Close(); if (_playAfter) await _w.PlayAsync(_w.Opts.Play); }, "HudButtonPrimary");
                play.MinWidth = 160; play.Height = 40;
                row.Children.Add(play);
                if (!_playAfter)
                {
                    var pl = Ui.Button("Play in VR", async (s, e) => { Close(); await _w.PlayAsync(false); }, "HudButton");
                    pl.Margin = new Thickness(10, 0, 0, 0);
                    row.Children.Add(pl);
                }
                Say("");
                Say("First start after an install takes a little longer while the mod prepares its scripts.");
            }
            else
            {
                row.Children.Add(Ui.Button("Back", (s, e) => { _runPanel.Visibility = Visibility.Collapsed; _choosePanel.Visibility = Visibility.Visible; _log.Clear(); UpdateButton(); }, "HudButton"));
                var c = Ui.Button("Close", (s, e) => Close(), "HudButton");
                c.Margin = new Thickness(10, 0, 0, 0);
                row.Children.Add(c);
            }
            Grid.SetRow(row, 3);
            _runPanel.Children.Add(row);
        }

        void Close()
        {
            if (_running)
            {
                if (HudDialog.Show(_w, "Install AKVR", "Stop the download? (The installer itself is never stopped halfway.)", "Stop", "Keep going") != 0) return;
                _cts?.Cancel();
                return;
            }
            _w.HideOverlay();
            _ = _w.RefreshAsync();
        }
    }
}
