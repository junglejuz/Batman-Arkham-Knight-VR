using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AkvrLauncher
{
    /// <summary>The windows of one launcher process: the full launcher and/or a direct-play run.</summary>
    internal static class Host
    {
        public static Application App;
        public static Options Opts;
        public static MainWindow Main;          // the full launcher, when open
        public static DirectSession Direct;     // a --direct run in progress

        /// <summary>Another start of the launcher asked this one to show (or to play).</summary>
        public static void Signal(bool play)
        {
            if (Main != null) { Main.BringForward(play); return; }
            if (Direct != null)
            {
                if (play && Direct.GameUp) { DirectSession.FocusGame(); return; }
                if (play) return;               // still starting: the splash is on screen
            }
            OpenLauncher(play);
        }

        /// <summary>Opens the full launcher from a direct-play process (something needs fixing, or the player asked).</summary>
        public static void OpenLauncher(bool play)
        {
            if (Main != null) { Main.BringForward(play); return; }
            var w = new MainWindow(new Options { Play = play, Runtime = Opts?.Runtime, GameDir = Opts?.GameDir });
            Main = w;
            App.MainWindow = w;
            w.Closed += (s, e) =>
            {
                Main = null;
                if (Direct == null) App.Shutdown();   // a direct run still watching the game keeps the process
            };
            w.Show();
            w.Activate();
        }

        public static void DirectFinished()
        {
            Direct = null;
            if (Main == null) App.Shutdown();
        }
    }

    /// <summary>
    /// --direct (the "Batman Arkham Knight (VR, Direct)" shortcut): straight into the game in VR with no launcher window.
    /// It does what Play does with the launcher's saved settings (Steam, VR app, headset, runtime, retry, reports), but
    /// shows only a small "starting" card that goes away when the game's window appears, and never stops to ask: no
    /// headset yet just starts the game (the mod finds it when it connects). Anything that would stop Play (mod not
    /// installed, a conflict, the game's runtimes missing, Steam not signed in) opens the full launcher instead.
    /// </summary>
    internal sealed class DirectSession
    {
        readonly Options _o;
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        DirectSplash _splash;
        bool _wantLauncher;                     // "Open launcher" pressed before the game started
        bool _started;                          // BatmanAK.exe has been started
        public volatile bool GameUp;            // the game's window is on screen

        public DirectSession(Options o) { _o = o; }

        public async void Begin()
        {
            bool openLauncher = false;
            try { openLauncher = await RunAsync(_cts.Token); }
            catch (OperationCanceledException) { Log.Info("direct: cancelled"); }
            catch (Exception e)
            {
                Log.Error("direct play failed: " + e);
                CloseSplash();
                int c = HudDialog.Show(null, "Batman Arkham Knight VR", "The game could not be started: " + e.Message + "\n\nThe details are in the launcher log.", "Open launcher", "Close");
                openLauncher = c == 0;
            }
            finally { CloseSplash(); }
            if (openLauncher) Host.OpenLauncher(false);
            Host.DirectFinished();
        }

        void Say(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            _splash?.Dispatcher.BeginInvoke(new Action(() => _splash?.SetStage(text)));
        }

        void CloseSplash()
        {
            if (_splash == null) return;
            try { _splash.Close(); } catch { }
            _splash = null;
        }

        /// <summary>Returns true when the full launcher should open (cancelled from the card, or something to fix).</summary>
        async Task<bool> RunAsync(CancellationToken ct)
        {
            Log.Info("direct play: straight into VR with the launcher's settings");
            ShowSplash();
            _splash.SetStage("Checking your setup…");

            string pref = string.IsNullOrWhiteSpace(_o.Runtime) ? Prefs.Get(Prefs.Runtime) : _o.Runtime;
            var env = await Task.Run(() => EnvSnapshot.Take(_o.GameDir, pref));
            try
            {
                ct.ThrowIfCancellationRequested();
                if (env.GameRunning)
                {
                    Log.Info("direct: the game is already running; bringing it forward");
                    FocusGame();
                    return false;
                }
                var blockers = env.Checks(null).Where(c => c.Blocks && c.State == CheckState.Fail).ToList();
                if (blockers.Count > 0)
                {
                    Log.Info("direct: the launcher is needed first: " + string.Join("; ", blockers.Select(b => b.Title + ": " + b.Detail)));
                    CloseSplash();
                    Host.OpenLauncher(true);   // its Play explains it and offers the fix (install, runtimes, …)
                    return false;
                }

                // Steam: the game must not restart itself through Steam, or it loses its VR arguments.
                if (!(env.SteamRunning && env.SteamSignedIn))
                {
                    if (!Prefs.Flag(Prefs.StartSteam) || !await Steam.EnsureReadyAsync(Say, ct))
                    {
                        Log.Info("direct: Steam is not ready; opening the launcher");
                        CloseSplash();
                        Host.OpenLauncher(true);
                        return false;
                    }
                }

                var rt = env.Runtime;
                if (rt.Kind == XrKind.VirtualDesktop && VrRuntimes.AppRunning(rt) == false && Prefs.Flag(Prefs.StartVrApp))
                    await VrRuntimes.StartAppAsync(rt, Say, ct);

                ProbeResult probe = null;
                if (Prefs.Flag(Prefs.HeadsetCheck))
                {
                    Say(rt.Kind == XrKind.SteamVR && VrRuntimes.AppRunning(rt) != true ? "Starting SteamVR…" : "Looking for your headset…");
                    probe = await OpenXrProbe.RunAsync(rt, rt.Kind == XrKind.SteamVR ? 90000 : 12000, ct);
                    if (probe.Outcome == ProbeOutcome.Ready) Say("Headset ready: " + probe.Summary);
                    else
                    {
                        Log.Info("direct: headset not ready (" + probe.Outcome + ": " + probe.Summary + "); starting anyway");
                        Say("No headset yet. The game picks it up as soon as it connects.");
                        await Task.Delay(1500, ct);
                    }
                    await Task.Delay(1500, ct);   // let the runtime fully release the check's connection
                }

                ct.ThrowIfCancellationRequested();
                await PlayLoopAsync(env.Game, rt, probe, ct);
                return false;
            }
            catch (OperationCanceledException) when (_wantLauncher) { return true; }
        }

        void ShowSplash()
        {
            if (_splash != null) return;
            _splash = new DirectSplash(() => _cts.Cancel(), OnOpenLauncher);
            _splash.Show();
        }

        void OnOpenLauncher()
        {
            if (_started) { CloseSplash(); Host.OpenLauncher(false); return; }   // the game keeps starting; this keeps watching it
            _wantLauncher = true;
            _cts.Cancel();
        }

        async Task PlayLoopAsync(GameInfo game, XrRuntime rt, ProbeResult probe, CancellationToken ct)
        {
            bool fresh = !string.IsNullOrEmpty(Prefs.Get("fresh_install"));
            for (int attempt = 1; ; attempt++)
            {
                _started = false;
                ShowSplash();
                _splash.SetStage(attempt == 1
                    ? (fresh ? "Starting the game. The first start after an install takes longer while the mod sets up." : "Starting the game…")
                    : "Starting the game again…");
                _splash.GameStarting();
                var s = GameRunner.Start(game, rt, probe, attempt);
                _started = true;
                GameUp = false;
                await GameRunner.WatchAsync(s, ss =>
                {
                    if (!GameUp && ss.WindowSeen.HasValue && ss.Result == SessionResult.Running)
                    {
                        GameUp = true;
                        _splash?.Dispatcher.BeginInvoke(new Action(CloseSplash));   // the game is on screen: get out of the way
                    }
                });
                GameUp = false;
                await Task.Run(() => GameRunner.BuildReport(s));

                if (s.EarlyCrash && attempt == 1 && Prefs.Flag(Prefs.AutoRetry) && !s.KillRequested)
                {
                    Log.Warn("direct: crashed during startup; starting once more (auto retry)");
                    _started = false;
                    ShowSplash();
                    _splash.SetStage("The game crashed while starting. Trying once more…");
                    await Task.Delay(4000, ct);
                    continue;
                }
                Prefs.Set("fresh_install", "");
                CloseSplash();

                if (s.Result == SessionResult.Closed)
                {
                    if (s.IkStarted == false && Prefs.Flag(Prefs.IkCheck)
                        && HudDialog.Show(null, "VR arms didn't start",
                            "Your VR arms (IK) didn't start this time. After a fresh install this can happen once while the mod generates its config. Starting the game again usually fixes it.",
                            "Play again", "Later") == 0)
                    { attempt = 0; continue; }
                    return;
                }
                int c = HudDialog.Show(null, s.ResultText, s.Explanation, "Open report", "Play again", "Open launcher", "Close");
                if (c == 0) FileUtil.OpenFolder(s.ReportZip ?? s.ReportDir);
                else if (c == 1) { attempt = 0; continue; }
                else if (c == 2) Host.OpenLauncher(false);
                return;
            }
        }

        /// <summary>Brings the running game's window to the front.</summary>
        public static void FocusGame()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(AppInfo.GameProcess))
                {
                    var w = Native.TopWindows(p.Id).FirstOrDefault(h => Native.WindowClass(h) != "#32770");
                    if (w == IntPtr.Zero) continue;
                    if (Native.IsIconic(w)) Native.ShowWindow(w, 9 /* SW_RESTORE */);
                    Native.SetForegroundWindow(w);
                    return;
                }
            }
            catch { }
        }
    }

    /// <summary>The small card shown while a direct-play run gets the game going.</summary>
    internal sealed class DirectSplash : Window
    {
        readonly TextBlock _stage = Ui.Text("", 13, Theme.B(Theme.TextDim));
        readonly Button _cancel;
        readonly Action _onCancel;

        public DirectSplash(Action cancel, Action openLauncher)
        {
            _onCancel = cancel;
            Title = "Batman Arkham Knight VR";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            Topmost = true;
            FontFamily = Theme.Body;
            Foreground = Theme.B(Theme.Text);
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            try { Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(System.Drawing.Icon.ExtractAssociatedIcon(AppInfo.ExePath).Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); } catch { }

            var body = new StackPanel { Width = 470 };
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new Emblem { Width = 40, Height = 40, Margin = new Thickness(0, 0, 16, 0), Fill = Theme.B(Theme.Accent), VerticalAlignment = VerticalAlignment.Center });
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var t1 = new StackPanel { Orientation = Orientation.Horizontal };
            t1.Children.Add(new SpacedText { Text = "ARKHAM KNIGHT", Size = 20, Spacing = 3.2, Weight = FontWeights.Bold, Foreground = Theme.B(Theme.Text) });
            var vr = new Border { Background = Theme.B(Theme.Accent), Margin = new Thickness(10, 1, 0, 1), Padding = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            vr.Child = new SpacedText { Text = "VR", Size = 17, Spacing = 1.5, Weight = FontWeights.Bold, Foreground = Theme.B(Theme.Bg0) };
            t1.Children.Add(vr);
            titles.Children.Add(t1);
            titles.Children.Add(new SpacedText { Text = "BATMAN  ·  STARTING IN VR", Size = 10, Spacing = 2.6, Foreground = Theme.B(Theme.TextDim), Margin = new Thickness(1, 3, 0, 0) });
            head.Children.Add(titles);
            body.Children.Add(head);

            _stage.Margin = new Thickness(0, 18, 0, 10);
            _stage.MinHeight = 36;
            body.Children.Add(_stage);
            body.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, Style = Theme.Style("HudProgress") });

            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var open = Ui.Button("Open launcher", (s, e) => openLauncher(), "HudButtonSmall");
            _cancel = Ui.Button("Cancel", (s, e) => cancel(), "HudButtonSmall");
            _cancel.Margin = new Thickness(10, 0, 0, 0);
            row.Children.Add(open);
            row.Children.Add(_cancel);
            body.Children.Add(row);

            var frame = new HudFrame { Caption = "Direct play", Child = body, Fill = Theme.B(Theme.Bg1, 0.98), Inner = new Thickness(24, 42, 24, 20) };
            Content = new Border { Child = frame, Margin = new Thickness(14), Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.8, Color = Colors.Black } };
            MouseLeftButtonDown += (s, e) => { try { DragMove(); } catch { } };
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape && _cancel.Visibility == Visibility.Visible) { e.Handled = true; _onCancel(); } };
        }

        public void SetStage(string text) => _stage.Text = text;

        /// <summary>The game is starting: nothing left to cancel, and the game's window should come up on top.</summary>
        public void GameStarting()
        {
            _cancel.Visibility = Visibility.Collapsed;
            Topmost = false;
        }
    }
}
