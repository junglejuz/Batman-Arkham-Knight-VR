using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace AkvrLauncher
{
    /// <summary>Command line: no arguments opens the launcher; see Usage for the rest.</summary>
    internal sealed class Options
    {
        public bool Play;                 // --play: run the Play flow at once (the desktop "double-click and go" shortcut)
        public bool Direct;               // --direct: straight into VR, no launcher window (see DirectSession)
        public string Runtime;            // --runtime active|steamvr|<path to a runtime .json>: this launch only
        public string GameDir;            // --game <folder>: use this game folder
        public string XrProbeJson;        // --xr-probe <runtime json> <out file>: child process, see OpenXrProbe
        public string XrProbeOut;
        public string SelfTestOut;        // --selftest <out file>: headless environment report (no changes made)
        public string RenderPagesDir;     // --render-pages <folder>: save a PNG of every page (visual check, dev)
        public bool WithProbe;            // --with-probe: the self-test also asks the VR runtime for the headset

        public const string Usage =
            "AKVR-Launcher.exe [--play | --direct] [--runtime active|steamvr|<runtime.json>] [--game <folder>]\n" +
            "                  [--selftest <out.json> [--with-probe]] [--render-pages <folder>]";

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].Trim();
                string Next() => i + 1 < args.Length ? args[++i] : null;
                switch (a.ToLowerInvariant())
                {
                    case "--play": case "-play": case "/play": o.Play = true; break;
                    case "--direct": case "-direct": case "/direct": o.Direct = true; break;
                    case "--runtime": o.Runtime = Next(); break;
                    case "--game": o.GameDir = Next(); break;
                    case "--xr-probe": o.XrProbeJson = Next(); o.XrProbeOut = Next(); break;
                    case "--selftest": o.SelfTestOut = Next(); break;
                    case "--render-pages": o.RenderPagesDir = Next(); break;
                    case "--with-probe": o.WithProbe = true; break;
                }
            }
            return o;
        }
    }

    internal static class Program
    {
        const string MutexName = "Local\\AKVR_Launcher_Instance";
        const string ShowEventName = "Local\\AKVR_Launcher_Show";
        const string PlayEventName = "Local\\AKVR_Launcher_Play";

        [STAThread]
        static int Main(string[] args)
        {
            var opts = Options.Parse(args);

            // Child process modes: no window, no single-instance lock.
            if (opts.XrProbeJson != null) return OpenXrProbe.RunChild(opts.XrProbeJson, opts.XrProbeOut);

            // GitHub and Microsoft downloads need TLS 1.2+; an assembly built outside MSBuild may otherwise default lower.
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288 /* Tls13 */; }
            catch { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }

            Log.Init();
            Log.Info($"AKVR Launcher {AppInfo.VersionText} starting: {string.Join(" ", args)}");
            SelfUpdate.CleanupOldCopy();

            if (opts.SelfTestOut != null) return SelfTest.Run(opts);

            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
            using (var playEvent = new EventWaitHandle(false, EventResetMode.AutoReset, PlayEventName))
            {
                if (!created && opts.RenderPagesDir == null)
                {
                    // The direct shortcut while the game is already up: just bring the game forward.
                    if (opts.Direct && ProcUtil.IsRunning(AppInfo.GameProcess)) { DirectSession.FocusGame(); Log.Info("Game already running; brought it forward."); return 0; }
                    // Another launcher is open: bring it forward (and start playing if this was a Play shortcut).
                    (opts.Play || opts.Direct ? playEvent : showEvent).Set();
                    Log.Info("Another launcher is running; asked it to come forward.");
                    return 0;
                }

                // Direct play has no main window: the process ends when the run (and any launcher it opened) is done.
                var app = new Application { ShutdownMode = opts.Direct ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnMainWindowClose };
                app.DispatcherUnhandledException += (s, e) =>
                {
                    Log.Error("Unhandled UI exception: " + e.Exception);
                    e.Handled = true;
                    try { HudDialog.Show(app.MainWindow, "Something went wrong", e.Exception.Message + "\n\nDetails are in the launcher log (Logs page).", "OK"); }
                    catch { }
                };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("Unhandled exception: " + e.ExceptionObject);

                Theme.Load(app);
                Host.App = app;
                Host.Opts = opts;

                // Listen for a second launcher asking us to show / play.
                var stop = new ManualResetEvent(false);
                var listener = new Thread(() =>
                {
                    var handles = new WaitHandle[] { stop, showEvent, playEvent };
                    while (true)
                    {
                        int i = WaitHandle.WaitAny(handles);
                        if (i == 0) return;
                        bool play = i == 2;
                        app.Dispatcher.BeginInvoke(new Action(() => Host.Signal(play)));
                    }
                }) { IsBackground = true, Name = "instance-listener" };
                listener.Start();

                int code;
                if (opts.Direct)
                {
                    app.Startup += (s, e) => { Host.Direct = new DirectSession(opts); Host.Direct.Begin(); };
                    code = app.Run();
                }
                else
                {
                    var win = new MainWindow(opts);
                    Host.Main = win;
                    win.Closed += (s, e) => Host.Main = null;
                    code = app.Run(win);
                }
                stop.Set();
                Log.Info("Launcher closed.");
                Log.Flush();
                return code;
            }
        }
    }
}
