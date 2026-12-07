using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace AkvrLauncher
{
    internal sealed class MainWindow : Window
    {
        public readonly Options Opts;
        public EnvSnapshot Env;
        public ProbeResult LastProbe;
        public GameSession Session;        // the running game, if any
        public GameSession LastSession;
        public string RuntimePref;          // this run's runtime choice (--runtime wins over the saved one)

        readonly Grid _root = new Grid();
        readonly Grid _content = new Grid();
        readonly Grid _overlayHost = new Grid { Visibility = Visibility.Collapsed };
        readonly TextBlock _statusLeft = Ui.Text("", 11.5, Theme.B(Theme.TextDim), wrap: TextWrapping.NoWrap);
        readonly TextBlock _statusRight = Ui.Text("", 11.5, Theme.B(Theme.TextFaint), wrap: TextWrapping.NoWrap);
        readonly List<Button> _nav = new List<Button>();
        public readonly PlayPage Play;
        public readonly SettingsPage SettingsPg;
        public readonly LogsPage Logs;
        public readonly ToolsPage Tools;
        readonly FrameworkElement[] _pages;
        Button _toolsNav;
        bool _busy;
        CancellationTokenSource _cts;
        bool _closeWhenDone;
        int _playAgain;                     // after this run: 1 play again, 2 play again as from the Play shortcut

        public bool Busy => _busy;
        public bool GameRunning => Session != null && Session.Result == SessionResult.Running;

        public MainWindow(Options opts)
        {
            Opts = opts;
            RuntimePref = string.IsNullOrWhiteSpace(opts.Runtime) ? Prefs.Get(Prefs.Runtime) : opts.Runtime;
            Title = "Batman Arkham Knight VR";
            Width = 1120; Height = 700; MinWidth = 980; MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            Background = Theme.B(Theme.Bg0);
            FontFamily = Theme.Body;
            Foreground = Theme.B(Theme.Text);
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 64, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false });
            try { Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(System.Drawing.Icon.ExtractAssociatedIcon(AppInfo.ExePath).Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); } catch { }

            Play = new PlayPage(this);
            SettingsPg = new SettingsPage(this);
            Logs = new LogsPage(this);
            Tools = new ToolsPage(this);
            _pages = new FrameworkElement[] { Play, SettingsPg, Logs, Tools };

            BuildShell();
            Content = _root;
            StateChanged += (s, e) => _root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            Loaded += async (s, e) => await OnLoadedAsync();
            Closing += OnClosing;
        }

        // ---- shell --------------------------------------------------------------------------------------------

        void BuildShell()
        {
            _root.Background = Backdrop();
            _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(64) });
            _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // header
            var header = new Grid { Background = new LinearGradientBrush(Color.FromArgb(0xF0, 0x08, 0x0C, 0x11), Color.FromArgb(0xC0, 0x08, 0x0C, 0x11), 90) };
            Grid.SetColumnSpan(header, 2);
            var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            brand.Children.Add(new Emblem { Width = 34, Height = 34, Margin = new Thickness(0, 0, 14, 0), Fill = Theme.B(Theme.Accent) });
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var t1 = new StackPanel { Orientation = Orientation.Horizontal };
            t1.Children.Add(new SpacedText { Text = "ARKHAM KNIGHT", Size = 20, Spacing = 3.2, Weight = FontWeights.Bold, Foreground = Theme.B(Theme.Text) });
            var vr = new Border { Background = Theme.B(Theme.Accent), Margin = new Thickness(10, 1, 0, 1), Padding = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            vr.Child = new SpacedText { Text = "VR", Size = 17, Spacing = 1.5, Weight = FontWeights.Bold, Foreground = Theme.B(Theme.Bg0) };
            t1.Children.Add(vr);
            titles.Children.Add(t1);
            titles.Children.Add(new SpacedText { Text = "BATMAN  ·  LAUNCHER  ·  " + (AppInfo.Channel == "test" ? "TEST BUILD" : "RELEASE"), Size = 10, Spacing = 2.6, Foreground = Theme.B(Theme.TextDim), Margin = new Thickness(1, 3, 0, 0) });
            brand.Children.Add(titles);
            header.Children.Add(brand);

            var caption = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            var ver = Ui.Text(AppInfo.VersionText, 11, Theme.B(Theme.TextFaint), wrap: TextWrapping.NoWrap);
            ver.VerticalAlignment = VerticalAlignment.Center; ver.Margin = new Thickness(0, 0, 14, 0);
            caption.Children.Add(ver);
            var min = new Button { Content = "", Style = Theme.Style("CaptionButton"), ToolTip = "Minimize" };
            min.Click += (s, e) => WindowState = WindowState.Minimized;
            var max = new Button { Content = "", Style = Theme.Style("CaptionButton"), ToolTip = "Maximize" };
            max.Click += (s, e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            var close = new Button { Content = "", Style = Theme.Style("CaptionClose"), ToolTip = "Close" };
            close.Click += (s, e) => Close();
            foreach (var b in new[] { min, max, close }) { WindowChrome.SetIsHitTestVisibleInChrome(b, true); caption.Children.Add(b); }
            header.Children.Add(caption);
            header.Children.Add(new Border { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Background = new LinearGradientBrush(Color.FromArgb(0xAA, 0x3E, 0xC6, 0xFF), Color.FromArgb(0x10, 0x3E, 0xC6, 0xFF), 0) });
            _root.Children.Add(header);

            // navigation
            var nav = new Grid { Background = Theme.B(Color.FromArgb(0xB0, 0x07, 0x0A, 0x0E)) };
            Grid.SetRow(nav, 1);
            var navList = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
            string[] names = { "PLAY", "SETTINGS", "LOGS", "TOOLS" };
            for (int i = 0; i < names.Length; i++)
            {
                int idx = i;
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new TextBlock { Text = (i + 1).ToString("00"), FontFamily = Theme.Display, FontSize = 11, Foreground = Theme.B(Theme.Accent, 0.7), Margin = new Thickness(0, 3, 12, 0) });
                sp.Children.Add(new SpacedText { Text = names[i], Size = 14.5, Spacing = 2.4, Foreground = Theme.B(Theme.Text) });
                var b = new Button { Content = sp, Style = Theme.Style("NavButton") };
                b.Click += (s, e) => ShowPage(idx);
                _nav.Add(b);
                navList.Children.Add(b);
                if (i == 3) _toolsNav = b;
            }
            nav.Children.Add(navList);
            var navFoot = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(22, 0, 16, 16) };
            navFoot.Children.Add(Ui.Text("Made for the AKVR mod by Andy Alpa and contributors.", 10.5, Theme.B(Theme.TextFaint)));
            nav.Children.Add(navFoot);
            nav.Children.Add(new Border { Width = 1, HorizontalAlignment = HorizontalAlignment.Right, Background = Theme.B(Theme.Line) });
            _root.Children.Add(nav);

            // pages
            Grid.SetRow(_content, 1); Grid.SetColumn(_content, 1);
            _content.Margin = new Thickness(26, 22, 26, 14);
            foreach (var p in _pages) { p.Visibility = Visibility.Collapsed; _content.Children.Add(p); }
            _root.Children.Add(_content);
            Grid.SetRow(_overlayHost, 1); Grid.SetColumn(_overlayHost, 1);
            _overlayHost.Background = Theme.B(Theme.Bg0, 0.94);
            _root.Children.Add(_overlayHost);

            // status bar
            var bar = new Grid { Background = Theme.B(Color.FromArgb(0xE0, 0x06, 0x09, 0x0C)) };
            Grid.SetRow(bar, 2); Grid.SetColumnSpan(bar, 2);
            bar.Children.Add(new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Background = Theme.B(Theme.Line) });
            _statusLeft.Margin = new Thickness(22, 0, 0, 0); _statusLeft.VerticalAlignment = VerticalAlignment.Center;
            _statusRight.Margin = new Thickness(0, 0, 16, 0); _statusRight.VerticalAlignment = VerticalAlignment.Center; _statusRight.HorizontalAlignment = HorizontalAlignment.Right;
            bar.Children.Add(_statusLeft);
            bar.Children.Add(_statusRight);
            _root.Children.Add(bar);

            ApplyDevTools();
            ShowPage(0);
        }

        static Brush Backdrop()
        {
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Theme.B(Theme.Bg0), null, new RectangleGeometry(new Rect(0, 0, 1, 1))));
            var glow = new RadialGradientBrush(Color.FromArgb(0x30, 0x3E, 0xC6, 0xFF), Color.FromArgb(0x00, 0x3E, 0xC6, 0xFF)) { Center = new Point(0.82, 0.0), GradientOrigin = new Point(0.82, 0.0), RadiusX = 0.6, RadiusY = 0.9 };
            group.Children.Add(new GeometryDrawing(glow, null, new RectangleGeometry(new Rect(0, 0, 1, 1))));
            var low = new RadialGradientBrush(Color.FromArgb(0x18, 0x1E, 0x5A, 0x80), Color.FromArgb(0x00, 0x1E, 0x5A, 0x80)) { Center = new Point(0.1, 1.0), GradientOrigin = new Point(0.1, 1.0), RadiusX = 0.5, RadiusY = 0.6 };
            group.Children.Add(new GeometryDrawing(low, null, new RectangleGeometry(new Rect(0, 0, 1, 1))));
            return new DrawingBrush(group) { Stretch = Stretch.Fill };
        }

        public void ApplyDevTools()
        {
            if (_toolsNav != null) _toolsNav.Visibility = Prefs.Flag(Prefs.DevTools) ? Visibility.Visible : Visibility.Collapsed;
        }

        public void ShowPage(int idx)
        {
            for (int i = 0; i < _pages.Length; i++)
            {
                _pages[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
                _nav[i].Tag = i == idx ? "sel" : null;
            }
            if (_pages[idx] is IPage p) p.OnShown();
        }

        public void ShowOverlay(FrameworkElement el)
        {
            _overlayHost.Children.Clear();
            var host = new Border { Margin = new Thickness(26, 22, 26, 14), Child = el };
            _overlayHost.Children.Add(host);
            _overlayHost.Visibility = Visibility.Visible;
        }

        public void HideOverlay()
        {
            _overlayHost.Children.Clear();
            _overlayHost.Visibility = Visibility.Collapsed;
        }

        public bool OverlayOpen => _overlayHost.Visibility == Visibility.Visible;

        public void SetStatus()
        {
            if (Env?.Game == null) _statusLeft.Text = "Game not found";
            else _statusLeft.Text = "Game: " + Env.Game.Win64 + "   ·   Mod: " + Env.Mod.Summary;
            _statusRight.Text = "Logs and reports: " + AppInfo.DataDir;
        }

        // ---- startup -------------------------------------------------------------------------------------------

        async Task OnLoadedAsync()
        {
            await RefreshAsync();
            if (Opts.RenderPagesDir != null) { await RenderPagesAsync(Opts.RenderPagesDir); return; }
            if (Opts.Play) await PlayAsync(true);
        }

        public async Task RefreshAsync()
        {
            Play.SetChecking();
            string gameArg = Opts.GameDir;
            string pref = RuntimePref;
            try { Env = await Task.Run(() => EnvSnapshot.Take(gameArg, pref)); }
            catch (Exception e) { Log.Error("environment check failed: " + e); }
            if (Env?.Game != null && Opts.GameDir == null && Env.Game.FoundBy == "steam") Prefs.Set(Prefs.GameDir, Env.Game.Win64);
            SetStatus();
            Play.Render();
            SettingsPg.Reload();
            Tools.Render();
        }

        public void BringForward(bool play)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
            Topmost = true; Topmost = false;
            if (play && !_busy && !GameRunning) _ = PlayAsync(true);
        }

        void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_busy && !GameRunning && Opts.RenderPagesDir == null)
            {
                if (HudDialog.Show(this, "Close the launcher", "The launcher is in the middle of something. Stop it and close?", "Stop and close", "Keep it open") != 0) { e.Cancel = true; return; }
                _cts?.Cancel();
            }
            if (GameRunning && !_closeWhenDone)
            {
                int c = HudDialog.Show(this, "The game is running",
                    "If the launcher closes now, it can't save a report if the game crashes. The game keeps running either way.",
                    "Keep the launcher", "Close it anyway");
                if (c != 1) { e.Cancel = true; WindowState = WindowState.Minimized; }
            }
        }

        // ---- play ----------------------------------------------------------------------------------------------

        void SetBusy(bool b)
        {
            _busy = b;
            Play.SetBusy(b);
            Tools.SetBusy(b);
            SettingsPg.SetBusy(b || GameRunning);
        }

        public void Stage(string text) => Play.SetStage(text);

        public void CancelPlay() { _cts?.Cancel(); }

        /// <summary>The whole "click and play": checks, Steam, VR runtime, headset, launch, watch, report.</summary>
        public async Task PlayAsync(bool fromShortcut)
        {
            if (_busy || GameRunning) return;
            SetBusy(true);
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            try
            {
                Stage("Checking your setup…");
                await RefreshAsync();
                if (Env == null) { Stage("The launcher could not check this PC. See the Logs page."); return; }
                var checks = Env.Checks(LastProbe);
                var blockers = checks.Where(c => c.Blocks && c.State == CheckState.Fail).ToList();

                // A fresh game install never started from Steam lacks the game's own runtimes: install them, carry on.
                var runtimes = blockers.FirstOrDefault(b => b.Id == "gameruntimes");
                if (runtimes != null)
                {
                    Restore();
                    if (HudDialog.Show(this, "The game's runtimes", runtimes.Detail + "\n\nInstall them now? Windows asks for permission for each one.", "Install", "Not now") != 0) { Stage(""); return; }
                    bool ok = await SystemInfo.InstallGameRuntimesAsync(Env.Game, Stage);
                    Stage("");
                    if (!ok) { OfferSteamFirstRun(); return; }
                    blockers.Remove(runtimes);
                }

                // Not installed yet: the launcher installs it, then carries on.
                if (blockers.Count == 1 && blockers[0].Id == "mod" && blockers[0].Fix == FixAction.Install)
                {
                    Restore();
                    Stage("");
                    if (HudDialog.Show(this, "Install AKVR", "The VR mod is not installed in your game yet. Install it now? The launcher will start the game when it's done.", "Install", "Not now") == 0)
                    {
                        SetBusy(false);
                        ShowInstall(playAfter: true);
                    }
                    return;
                }
                if (blockers.Count > 0)
                {
                    Restore();
                    Stage("");
                    string list = string.Join("\n", blockers.Select(b => "•  " + b.Title + ": " + b.Detail));
                    HudDialog.Show(this, "Not ready yet", "Fix this first (the buttons on the Play page help):\n\n" + list, "OK");
                    return;
                }

                // Steam (the game must not restart itself through Steam, or it loses the VR arguments)
                if (!(Env.SteamRunning && Env.SteamSignedIn))
                {
                    if (!Prefs.Flag(Prefs.StartSteam))
                    {
                        Restore();
                        HudDialog.Show(this, "Steam", "Start Steam and sign in, then press Play.", "OK");
                        return;
                    }
                    bool ok = await Steam.EnsureReadyAsync(Stage, ct);
                    if (!ok)
                    {
                        Restore();
                        HudDialog.Show(this, "Steam", Steam.Running ? "Steam is running but not signed in. Sign in, then press Play." : "Steam did not start. Start it yourself, sign in, then press Play.", "OK");
                        return;
                    }
                }

                var rt = Env.Runtime;
                if (rt.Kind == XrKind.VirtualDesktop && VrRuntimes.AppRunning(rt) == false && Prefs.Flag(Prefs.StartVrApp))
                    await VrRuntimes.StartAppAsync(rt, Stage, ct);

                // Headset
                ProbeResult probe = null;
                if (Prefs.Flag(Prefs.HeadsetCheck))
                {
                    while (true)
                    {
                        Stage(rt.Kind == XrKind.SteamVR && VrRuntimes.AppRunning(rt) != true ? "Starting SteamVR and looking for your headset…" : "Looking for your headset…");
                        probe = await OpenXrProbe.RunAsync(rt, rt.Kind == XrKind.SteamVR ? 90000 : 25000, ct);
                        LastProbe = probe;
                        Play.Render();
                        if (probe.Outcome == ProbeOutcome.Ready) break;
                        Restore();
                        string msg = probe.Outcome == ProbeOutcome.NoHeadset
                            ? EnvSnapshot.HeadsetHint(rt) + "\n\nThe game can start without it and finds the headset once it connects, but connecting first is smoother."
                            : rt.Display + " did not answer the headset check (" + probe.Summary + ").\n\nMake sure " + VrRuntimes.AppName(rt) + " is running, then try again.";
                        int c = HudDialog.Show(this, "Headset", msg, "Try again", "Launch anyway", "Cancel");
                        if (c == 0) continue;
                        if (c == 1) break;
                        Stage("");
                        return;
                    }
                    Stage("Headset ready" + (probe?.Outcome == ProbeOutcome.Ready ? ": " + probe.Summary : "") + ".");
                    await Task.Delay(1500, ct);   // let the runtime fully release the check's connection
                }

                await RunGameAsync(rt, probe, fromShortcut, ct);
            }
            catch (OperationCanceledException) { Stage("Cancelled."); }
            catch (Exception e)
            {
                Log.Error("play failed: " + e);
                Restore();
                HudDialog.Show(this, "Something went wrong", e.Message + "\n\nThe details are in the launcher log (Logs page).", "OK");
                Stage("");
            }
            finally
            {
                SetBusy(false);
                Play.Render();
                if (_closeWhenDone) Close();
                else if (_playAgain != 0)
                {
                    bool again = _playAgain == 2;
                    _playAgain = 0;
                    _ = Dispatcher.BeginInvoke(new Action(() => { var _ = PlayAsync(again); }));
                }
            }
        }

        async Task RunGameAsync(XrRuntime rt, ProbeResult probe, bool fromShortcut, CancellationToken ct)
        {
            bool fresh = !string.IsNullOrEmpty(Prefs.Get("fresh_install"));
            GameSession s = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                Stage(attempt == 1 ? (fresh ? "Starting the game. The first start after an install takes longer while the mod sets up its scripts." : "Starting the game…") : "Starting the game again…");
                try { s = GameRunner.Start(Env.Game, rt, probe, attempt); }
                catch (Exception e)
                {
                    Log.Error("could not start the game: " + e);
                    Restore();
                    HudDialog.Show(this, "Could not start the game", "BatmanAK.exe did not start: " + e.Message, "OK");
                    return;
                }
                Session = s;
                SettingsPg.SetBusy(true);
                Play.ShowRunning(s);
                bool minimized = false;
                string whilePlaying = Prefs.Get(Prefs.WhilePlaying);
                await GameRunner.WatchAsync(s, ss => Dispatcher.BeginInvoke(new Action(() =>
                {
                    Play.UpdateRunning(ss);
                    if (!minimized && ss.WindowSeen.HasValue && ss.Result == SessionResult.Running)
                    {
                        minimized = true;
                        if (whilePlaying == "minimize") WindowState = WindowState.Minimized;
                        else if (whilePlaying == "close") { Log.Info("closing the launcher while playing (setting)"); _closeWhenDone = true; Close(); }
                    }
                })));
                Stage("Saving the session report…");
                await Task.Run(() => GameRunner.BuildReport(s));
                Session = null;
                LastSession = s;
                Play.ShowFinished(s);
                if (s.EarlyCrash && attempt == 1 && Prefs.Flag(Prefs.AutoRetry) && !s.KillRequested)
                {
                    Log.Warn("crashed during startup: starting once more (auto retry)");
                    Stage("The game crashed while starting. Trying once more…");
                    await Task.Delay(4000, ct);
                    continue;
                }
                break;
            }
            Prefs.Set("fresh_install", "");
            SettingsPg.SetBusy(false);
            await AfterSessionAsync(s, fromShortcut);
        }

        async Task AfterSessionAsync(GameSession s, bool fromShortcut)
        {
            Stage("");
            await RefreshAsync();
            Play.ShowFinished(s);
            if (s.Result == SessionResult.Closed)
            {
                if (s.IkStarted == false && Prefs.Flag(Prefs.IkCheck))
                {
                    Restore();
                    if (HudDialog.Show(this, "VR arms didn't start",
                        "Your VR arms (IK) didn't start this time. After a fresh install this can happen once while the mod generates its config. Starting the game again usually fixes it.",
                        "Play again", "Later") == 0)
                    { _playAgain = fromShortcut ? 2 : 1; }
                    return;
                }
                if (fromShortcut && Prefs.Flag(Prefs.CloseAfterPlay)) { _closeWhenDone = true; return; }
                Restore();
                return;
            }
            Restore();
            try { Native.FlashWindow(new WindowInteropHelper(this).Handle, true); } catch { }
            int c = HudDialog.Show(this, s.ResultText, s.Explanation, "Open report", "Play again", "Close");
            if (c == 0) FileUtil.OpenFolder(s.ReportZip ?? s.ReportDir);
            else if (c == 1) _playAgain = fromShortcut ? 2 : 1;
        }

        public void EndGame()
        {
            var s = Session;
            if (s == null) return;
            bool hung = s.Hung;
            string msg = hung ? "The game is not responding. End it and save a report?" : "End the game now? Anything not saved in the game is lost.";
            if (HudDialog.Show(this, "End the game", msg, "End it", "Cancel") == 0) GameRunner.End(s, hung);
        }

        public void Restore()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (!IsVisible) Show();
            Activate();
        }

        // ---- install -------------------------------------------------------------------------------------------

        public void ShowInstall(bool playAfter)
        {
            if (Env?.Game == null) { LocateGame(); if (Env?.Game == null) return; }
            ShowOverlay(new InstallOverlay(this, playAfter));
        }

        public void LocateGame()
        {
            var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Pick the Batman Arkham Knight folder (the one with BmGame and Binaries inside).",
                ShowNewFolderButton = false,
            };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            string w = GameLocator.ResolveWin64(dlg.SelectedPath);
            if (w == null) { HudDialog.Show(this, "Not the game folder", "BatmanAK.exe is not in that folder or the folders inside it.", "OK"); return; }
            Prefs.Set(Prefs.GameDir, w);
            _ = RefreshAsync();
        }

        public async Task<bool> RunToolAsync(string what, Func<Action<string>, CancellationToken, Task<bool>> job)
        {
            if (_busy) return false;
            SetBusy(true);
            _cts = new CancellationTokenSource();
            try { return await job(l => Log.Info(what + ": " + l), _cts.Token); }
            catch (Exception e) { Log.Error(what + " failed: " + e); HudDialog.Show(this, what, e.Message, "OK"); return false; }
            finally { SetBusy(false); await RefreshAsync(); }
        }

        public void SetBusyExternal(bool b) => SetBusy(b);

        // ---- fixes from the checklist ---------------------------------------------------------------------

        public async void DoFix(Check c)
        {
            try
            {
                switch (c.Fix)
                {
                    case FixAction.LocateGame: LocateGame(); break;
                    case FixAction.Install: case FixAction.Repair: ShowInstall(false); break;
                    case FixAction.OpenGameFolder: if (Env?.Game != null) FileUtil.OpenFolder(Env.Game.Win64); break;
                    case FixAction.GetVcRuntime:
                        Process.Start(new ProcessStartInfo(SystemInfo.VcRedistUrl) { UseShellExecute = true });
                        HudDialog.Show(this, "Microsoft C++ runtime", "Your browser is downloading vc_redist.x64.exe from Microsoft. Run it, then press Refresh.", "OK");
                        break;
                    case FixAction.GameRuntimes:
                    {
                        bool ok = await RunToolAsync("The game's runtimes", async (say, ct) => await SystemInfo.InstallGameRuntimesAsync(Env.Game, Stage));
                        Stage("");
                        if (!ok) OfferSteamFirstRun();
                        break;
                    }
                    case FixAction.StartSteam:
                        await RunToolAsync("Start Steam", async (say, ct) => { await Steam.EnsureReadyAsync(Stage, ct); Stage(""); return true; });
                        break;
                    case FixAction.StartVrApp:
                        await RunToolAsync("Start VR app", async (say, ct) => { await VrRuntimes.StartAppAsync(Env.Runtime, Stage, ct); Stage(""); return true; });
                        break;
                    case FixAction.CheckHeadset:
                        await CheckHeadsetAsync();
                        break;
                    case FixAction.CloseGame:
                        foreach (var p in Process.GetProcessesByName(AppInfo.GameProcess))
                            if (HudDialog.Show(this, "End the game", "End BatmanAK.exe (process " + p.Id + ")? Anything not saved in the game is lost.", "End it", "Cancel") == 0)
                                try { p.Kill(); p.WaitForExit(5000); } catch { }
                        await RefreshAsync();
                        break;
                    case FixAction.MoveGeo11: MoveGeo11(); break;
                    case FixAction.PickRuntime: Play.FocusRuntime(); break;
                    case FixAction.FixShortcuts:
                        LauncherSetup.Apply(Env.Game, l => Log.Info("shortcuts: " + l));
                        await RefreshAsync();
                        break;
                }
            }
            catch (Exception e) { Log.Error("fix failed: " + e); HudDialog.Show(this, c.Title, e.Message, "OK"); }
        }

        /// <summary>When the game's runtimes could not be installed from here: Steam's own first-time setup does it.</summary>
        void OfferSteamFirstRun()
        {
            if (Env?.Game == null || SystemInfo.GameRuntimesMissing(Env.Game).Count == 0) return;
            if (HudDialog.Show(this, "The game's runtimes",
                    "They could not be installed from here. Steam installs them itself the first time the game starts from Steam " +
                    "(\"Performing first-time setup\"); the game then opens normally, not in VR.\n\nStart it from Steam now? Close it when it reaches the menu, then press Play here.",
                    "Start from Steam", "Cancel") == 0)
                Process.Start(new ProcessStartInfo("steam://rungameid/" + AppInfo.SteamAppId) { UseShellExecute = true });
        }

        public async Task CheckHeadsetAsync()
        {
            if (_busy || Env?.Runtime == null) return;
            SetBusy(true);
            _cts = new CancellationTokenSource();
            try
            {
                Stage("Looking for your headset…");
                LastProbe = await OpenXrProbe.RunAsync(Env.Runtime, Env.Runtime.Kind == XrKind.SteamVR ? 90000 : 25000, _cts.Token);
                Stage("");
            }
            catch (OperationCanceledException) { Stage("Cancelled."); }
            finally { SetBusy(false); Play.Render(); }
        }

        void MoveGeo11()
        {
            var g = Env.Game;
            string dest = Path.Combine(g.Win64, "akvr_moved_aside_" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            if (HudDialog.Show(this, "Move geo-11 aside", "Move " + string.Join(", ", Env.Mod.Geo11) + " into\n" + dest + "?\n\nNothing is deleted: move them back to undo.", "Move", "Cancel") != 0) return;
            Directory.CreateDirectory(dest);
            foreach (var f in Env.Mod.Geo11)
                try { File.Move(Path.Combine(g.Win64, f), Path.Combine(dest, f)); Log.Info("moved aside: " + f); } catch (Exception e) { Log.Warn("could not move " + f + ": " + e.Message); }
            _ = RefreshAsync();
        }

        // ---- page snapshots (for checking the look without a person) ----------------------------------------

        async Task RenderPagesAsync(string dir)
        {
            Directory.CreateDirectory(dir);
            await Task.Delay(300);
            for (int i = 0; i < _pages.Length; i++)
            {
                ShowPage(i);
                await Task.Delay(400);
                Snap(Path.Combine(dir, $"page{i + 1}.png"));
            }
            ShowPage(0);
            ShowInstall(false);
            await Task.Delay(2500);
            Snap(Path.Combine(dir, "install.png"));
            HideOverlay();
            Log.Info("pages rendered to " + dir);
            Close();
        }

        void Snap(string file)
        {
            UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(this);
            var rtb = new RenderTargetBitmap((int)(ActualWidth * dpi.DpiScaleX), (int)(ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(_root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(file)) enc.Save(fs);
        }
    }

    internal interface IPage { void OnShown(); }
}
