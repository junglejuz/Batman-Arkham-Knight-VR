using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AkvrLauncher
{
    internal sealed class PlayPage : Grid, IPage
    {
        readonly MainWindow _w;
        readonly StackPanel _checks = new StackPanel();
        readonly SpacedText _state = new SpacedText { Size = 30, Spacing = 3, Weight = FontWeights.Bold };
        readonly TextBlock _stateNote = Ui.Text("", 13, Theme.B(Theme.TextDim));
        readonly WrapPanel _runtimes = new WrapPanel();
        readonly Button _play;
        readonly Button _cancel;
        readonly TextBlock _stage = Ui.Text("", 12.5, Theme.B(Theme.AccentLight));
        readonly StackPanel _running = new StackPanel { Visibility = Visibility.Collapsed };
        readonly TextBlock _runTime = Ui.Text("", 13.5, Theme.B(Theme.Text), FontWeights.SemiBold);
        readonly TextBlock _runState = Ui.Text("", 12.5, Theme.B(Theme.TextDim));
        readonly Button _endGame;
        readonly StackPanel _last = new StackPanel();
        readonly Button _refresh;
        HudFrame _runtimeFrame;

        public PlayPage(MainWindow w)
        {
            _w = w;
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 330 });

            // left: the checklist
            var left = new Grid();
            left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            left.Children.Add(Ui.Scroll(_checks));
            _refresh = Ui.Button("Refresh", async (s, e) => await _w.RefreshAsync(), "HudButtonSmall", "Check everything again");
            _refresh.HorizontalAlignment = HorizontalAlignment.Left;
            _refresh.Margin = new Thickness(0, 10, 0, 0);
            Grid.SetRow(_refresh, 1);
            left.Children.Add(_refresh);
            var leftFrame = new HudFrame { Caption = "System check", Child = left };
            Children.Add(leftFrame);

            // right: state, runtime, play
            var right = new Grid();
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(right, 2);

            var hero = new StackPanel();
            hero.Children.Add(_state);
            _stateNote.Margin = new Thickness(0, 6, 0, 18);
            hero.Children.Add(_stateNote);

            _play = Ui.Button("", async (s, e) => await _w.PlayAsync(false), "HudButtonPrimary");
            _play.Content = new SpacedText { Text = "PLAY IN VR", Size = 22, Spacing = 4, Weight = FontWeights.Bold, Foreground = Theme.B(Color.FromRgb(0x03, 0x12, 0x1A)) };
            _play.Height = 64;
            _play.HorizontalAlignment = HorizontalAlignment.Stretch;
            _play.IsEnabledChanged += (s, e) =>
            {
                var st = (SpacedText)_play.Content;
                st.Foreground = _play.IsEnabled ? Theme.B(Color.FromRgb(0x03, 0x12, 0x1A)) : Theme.B(Theme.TextFaint);
                st.InvalidateVisual();
            };
            hero.Children.Add(_play);

            var stageRow = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            stageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            stageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stageRow.Children.Add(_stage);
            _cancel = Ui.Button("Cancel", (s, e) => _w.CancelPlay(), "HudButtonSmall");
            _cancel.Visibility = Visibility.Collapsed;
            _cancel.VerticalAlignment = VerticalAlignment.Top;
            _cancel.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(_cancel, 1);
            stageRow.Children.Add(_cancel);
            hero.Children.Add(stageRow);

            // while the game runs
            _running.Margin = new Thickness(0, 4, 0, 0);
            _running.Children.Add(_runTime);
            _runState.Margin = new Thickness(0, 4, 0, 12);
            _running.Children.Add(_runState);
            var runButtons = new StackPanel { Orientation = Orientation.Horizontal };
            _endGame = Ui.Button("End game", (s, e) => _w.EndGame(), "HudButtonDanger");
            runButtons.Children.Add(_endGame);
            var live = Ui.Button("Live log", (s, e) => { _w.ShowPage(2); _w.Logs.SelectLive(); }, "HudButton");
            live.Margin = new Thickness(10, 0, 0, 0);
            runButtons.Children.Add(live);
            _running.Children.Add(runButtons);
            hero.Children.Add(_running);

            var heroFrame = new HudFrame { Caption = "Status", Child = hero, Inner = new Thickness(22, 40, 22, 22) };
            right.Children.Add(heroFrame);

            _runtimeFrame = new HudFrame { Caption = "VR runtime", Child = _runtimes, Margin = new Thickness(0, 14, 0, 0), Inner = new Thickness(18, 38, 12, 10) };
            Grid.SetRow(_runtimeFrame, 1);
            right.Children.Add(_runtimeFrame);

            var lastFrame = new HudFrame { Caption = "Last session", Child = _last, Margin = new Thickness(0, 14, 0, 0) };
            Grid.SetRow(lastFrame, 2);
            right.Children.Add(lastFrame);
            Children.Add(right);

            SetChecking();
        }

        public void OnShown() { }

        public void SetChecking()
        {
            if (_w.Env == null)
            {
                _state.Text = "CHECKING";
                _state.Foreground = Theme.B(Theme.TextDim);
                _state.InvalidateMeasure(); _state.InvalidateVisual();
            }
        }

        public void SetStage(string text)
        {
            _stage.Text = text ?? "";
            Log.Info("stage: " + text);
        }

        public void SetBusy(bool busy)
        {
            _play.IsEnabled = !busy && !_w.GameRunning;
            _refresh.IsEnabled = !busy;
            _cancel.Visibility = busy && !_w.GameRunning ? Visibility.Visible : Visibility.Collapsed;
            foreach (var c in _runtimes.Children.OfType<RadioButton>()) c.IsEnabled = !busy;
            foreach (var b in _checks.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<Button>())) b.IsEnabled = !busy;
        }

        public void FocusRuntime() { _runtimes.Children.OfType<RadioButton>().FirstOrDefault()?.Focus(); }

        public void Render()
        {
            var env = _w.Env;
            _checks.Children.Clear();
            if (env == null) { SetChecking(); return; }
            var list = env.Checks(_w.LastProbe);
            foreach (var c in list) _checks.Children.Add(Row(c));

            bool blocked = list.Any(c => c.Blocks && c.State == CheckState.Fail);
            bool notInstalled = list.Any(c => c.Id == "mod" && c.Fix == FixAction.Install);
            bool warn = list.Any(c => c.State == CheckState.Warn);
            if (_w.GameRunning) { /* ShowRunning owns the state text */ }
            else if (notInstalled && list.Count(c => c.Blocks && c.State == CheckState.Fail) == 1)
            {
                SetState("NOT INSTALLED", Theme.Warn, "The VR mod isn't in your game yet. Press Play to install it and start.");
            }
            else if (blocked) SetState("NEEDS ATTENTION", Theme.Bad, "Fix the red items on the left first.");
            else if (warn) SetState("READY", Theme.Warn, "You can play. Check the yellow items if something seems off.");
            else SetState("READY", Theme.Good, "Put your headset on, then press Play.");
            _play.IsEnabled = !_w.Busy && !_w.GameRunning && (!blocked || (notInstalled && list.Count(c => c.Blocks && c.State == CheckState.Fail) == 1));

            RenderRuntimes(env);
            RenderLast();
        }

        void SetState(string text, Color c, string note)
        {
            _state.Text = text;
            _state.Foreground = Theme.B(c);
            _state.InvalidateMeasure();
            _state.InvalidateVisual();
            _stateNote.Text = note;
        }

        Grid Row(Check c)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 2), MinHeight = 46 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var dot = Ui.Dot(c.State);
            dot.VerticalAlignment = VerticalAlignment.Top;
            dot.Margin = new Thickness(2, 5, 0, 0);
            g.Children.Add(dot);
            var text = new StackPanel { Margin = new Thickness(0, 0, 10, 10) };
            text.Children.Add(Ui.Text(c.Title, 13.5, null, FontWeights.SemiBold));
            var d = Ui.Text(c.Detail ?? "", 12, Theme.B(c.State == CheckState.Fail ? Color.FromRgb(0xFF, 0x9A, 0xA3) : Theme.TextDim));
            d.Margin = new Thickness(0, 2, 0, 0);
            text.Children.Add(d);
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            if (c.Fix != FixAction.None && !string.IsNullOrEmpty(c.FixText))
            {
                var b = Ui.Button(c.FixText, (s, e) => _w.DoFix(c), c.State == CheckState.Fail ? "HudButtonSmall" : "HudButtonSmall");
                b.VerticalAlignment = VerticalAlignment.Top;
                b.IsEnabled = !_w.Busy;
                Grid.SetColumn(b, 2);
                g.Children.Add(b);
            }
            g.Children.Add(new Border { Height = 1, Background = Theme.B(Theme.Line, 0.6), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(26, 0, 0, 0) });
            Grid.SetColumnSpan(g.Children[g.Children.Count - 1], 3);
            return g;
        }

        void RenderRuntimes(EnvSnapshot env)
        {
            _runtimes.Children.Clear();
            var active = env.Runtimes.FirstOrDefault(r => r.IsSystemActive);
            string pref = (_w.RuntimePref ?? "active").Trim();
            var options = new List<(string key, string label, string tip)>();
            options.Add(("active", "Windows default" + (active != null ? ": " + active.Display : ""), "Use the OpenXR runtime Windows has set as active (the normal VR shortcut)."));
            foreach (var r in env.Runtimes.Where(r => !r.IsSystemActive))
                options.Add((r.Kind == XrKind.SteamVR ? "steamvr" : r.Json, r.Display, "Use " + r.Display + " for this game only (sets XR_RUNTIME_JSON when it starts)."));
            bool any = false;
            foreach (var o in options)
            {
                bool sel = string.Equals(pref, o.key, StringComparison.OrdinalIgnoreCase) ||
                           (o.key == "steamvr" && pref.EndsWith("steamxr_win64.json", StringComparison.OrdinalIgnoreCase));
                any |= sel;
                var rb = new RadioButton { Content = o.label, GroupName = "rt", Style = Theme.Style("Choice"), IsChecked = sel, ToolTip = o.tip, IsEnabled = !_w.Busy };
                string key = o.key;
                rb.Checked += async (s, e) =>
                {
                    if (string.Equals(_w.RuntimePref, key, StringComparison.OrdinalIgnoreCase)) return;
                    _w.RuntimePref = key;
                    Prefs.Set(Prefs.Runtime, key);
                    _w.LastProbe = null;
                    await _w.RefreshAsync();
                };
                _runtimes.Children.Add(rb);
            }
            if (!any && _runtimes.Children.Count > 0 && env.Runtime == null)
                _runtimes.Children.Add(Ui.Dim("The saved choice is no longer installed: pick one."));
            if (options.Count == 1 && active == null)
                _runtimes.Children.Add(Ui.Dim("No OpenXR runtime found on this PC."));
        }

        void RenderLast()
        {
            _last.Children.Clear();
            var s = _w.LastSession;
            if (s != null)
            {
                var head = Ui.Text(s.ResultText, 14, Theme.B(s.Result == SessionResult.Closed ? Theme.Good : Theme.Bad), FontWeights.SemiBold);
                _last.Children.Add(head);
                var lines = new List<string> { $"{s.Start:ddd HH:mm} · played {Fmt.Duration(s.Uptime)}" + (s.Attempt > 1 ? " · 2nd attempt" : "") };
                if (!string.IsNullOrEmpty(s.FaultModule)) lines.Add("Stopped in " + s.FaultModule);
                if (s.IkStarted == false) lines.Add("VR arms (IK) did not start");
                _last.Children.Add(Ui.Dim(string.Join("\n", lines)));
                if (s.ReportDir != null)
                {
                    var b = Ui.Button("Open report", (o, e) => FileUtil.OpenFolder(s.ReportZip ?? s.ReportDir), "HudButtonSmall");
                    b.HorizontalAlignment = HorizontalAlignment.Left;
                    b.Margin = new Thickness(0, 10, 0, 0);
                    _last.Children.Add(b);
                }
                return;
            }
            var reports = GameRunner.Reports();
            if (reports.Count == 0) { _last.Children.Add(Ui.Dim("No sessions yet. Each time you play, the launcher keeps a report with the game's logs, so problems are easy to send to the developers.")); return; }
            var r = reports[0];
            string[] parts = r.Name.Split('_');
            DateTime when;
            DateTime.TryParseExact(parts[0], "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out when);
            string result = parts.Length > 1 ? parts[1] : "";
            var c = result == "closed" ? Theme.Good : Theme.Bad;
            string label = result == "closed" ? "Closed normally" : result == "crashed" ? "Crashed" : result == "endednotresponding" ? "Ended: not responding" : result == "failedtostart" ? "Did not start" : result;
            _last.Children.Add(Ui.Text(label, 14, Theme.B(c), FontWeights.SemiBold));
            _last.Children.Add(Ui.Dim(when == default ? r.Name : when.ToString("ddd d MMM, HH:mm") + " (" + Fmt.Ago(when) + ")"));
            var open = Ui.Button("Open report", (o, e) => FileUtil.OpenFolder(File.Exists(r.FullName + ".zip") ? r.FullName + ".zip" : r.FullName), "HudButtonSmall");
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.Margin = new Thickness(0, 10, 0, 0);
            _last.Children.Add(open);
        }

        // ---- while playing ------------------------------------------------------------------------------

        public void ShowRunning(GameSession s)
        {
            SetState("IN GAME", Theme.Accent, "The launcher watches the game and saves a report when it closes.");
            _play.Visibility = Visibility.Collapsed;
            _cancel.Visibility = Visibility.Collapsed;
            _running.Visibility = Visibility.Visible;
            _endGame.IsEnabled = true;
            UpdateRunning(s);
        }

        public void UpdateRunning(GameSession s)
        {
            if (s.Result != SessionResult.Running) return;
            _runTime.Text = "Playing for " + Fmt.Duration(s.Uptime) + " · " + (s.Runtime?.Display ?? "");
            if (s.Hung)
            {
                _runState.Text = $"Not responding for {(int)(DateTime.Now - s.HungSince.Value).TotalSeconds} s. Loading can look like this; if it stays, end the game and a report is saved.";
                _runState.Foreground = Theme.B(Theme.Warn);
            }
            else if (!s.WindowSeen.HasValue)
            {
                _runState.Text = "Starting…";
                _runState.Foreground = Theme.B(Theme.TextDim);
            }
            else
            {
                _runState.Text = "Running" + (s.ErrorDialog != null ? " · the game shows an error message" : "");
                _runState.Foreground = Theme.B(s.ErrorDialog != null ? Theme.Warn : Theme.TextDim);
            }
            _endGame.Content = s.Hung ? "End game (not responding)" : "End game";
        }

        public void ShowFinished(GameSession s)
        {
            _running.Visibility = Visibility.Collapsed;
            _play.Visibility = Visibility.Visible;
            RenderLast();
        }
    }
}
