using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AkvrLauncher
{
    internal enum SessionResult { Running, Closed, Crashed, EndedNotResponding, EndedByUser, FailedToStart, Snapshot }

    /// <summary>One run of the game started by the launcher.</summary>
    internal sealed class GameSession
    {
        public GameInfo Game;
        public XrRuntime Runtime;
        public bool RuntimeOverride;     // XR_RUNTIME_JSON set for this launch
        public ProbeResult Probe;
        public int Attempt = 1;
        public DateTime Start, End;
        public Process Proc;
        public int Pid;
        public DateTime? WindowSeen;
        public DateTime? HungSince;
        public string ErrorDialog;       // text of an error box the game showed
        public SessionResult Result = SessionResult.Running;
        public int ExitCode;
        public bool KillRequested;
        public bool KillWasHang;
        public string ReportDir, ReportZip;
        public string FaultModule = "";  // from Windows' Application Error event
        public string Crash = "";        // exception name for the exit code
        public bool? IkStarted;          // BmSDK.log has "AKVR IK" lines from this run
        public List<string> Notes = new List<string>();

        public TimeSpan Uptime => (Result == SessionResult.Running ? DateTime.Now : End) - Start;
        public bool Hung => HungSince.HasValue && (DateTime.Now - HungSince.Value).TotalSeconds >= 10;
        public bool EarlyCrash => Result == SessionResult.Crashed && Uptime.TotalSeconds < 90;

        public string ResultText
        {
            get
            {
                switch (Result)
                {
                    case SessionResult.Closed: return "Closed normally";
                    case SessionResult.Crashed: return "Crashed" + (string.IsNullOrEmpty(Crash) ? "" : " (" + Crash + ")");
                    case SessionResult.EndedNotResponding: return "Ended: not responding";
                    case SessionResult.EndedByUser: return "Ended from the launcher";
                    case SessionResult.FailedToStart: return "Did not start";
                    case SessionResult.Snapshot: return "Logs saved by hand";
                    default: return "Running";
                }
            }
        }

        /// <summary>What to tell the player after a run that did not end normally.</summary>
        public string Explanation
        {
            get
            {
                string where = string.IsNullOrEmpty(FaultModule) ? "" : "\nIt stopped in " + FaultModule + ".";
                switch (Result)
                {
                    case SessionResult.Crashed:
                        return $"The game crashed after {Fmt.Duration(Uptime)} ({Crash}).{where}\n\nA report with every log was saved. Send the zip to the mod's developers.";
                    case SessionResult.FailedToStart:
                        return "The game closed right away. If Steam restarted it, it came up without VR. Make sure Steam is running and signed in, then try again.\n\nA report was saved.";
                    case SessionResult.EndedNotResponding:
                        return "The game stopped responding and was ended. A report (with a snapshot of where it was stuck) was saved.";
                    default:
                        return "The game was ended from the launcher. A report was saved.";
                }
            }
        }
    }

    internal static class GameRunner
    {
        static readonly Dictionary<uint, string> Exceptions = new Dictionary<uint, string>
        {
            { 0xC0000005, "access violation" }, { 0xC0000409, "stack buffer overrun / fail-fast" }, { 0xC00000FD, "stack overflow" },
            { 0xC0000374, "heap corruption" }, { 0xC000001D, "illegal instruction" }, { 0xC0000094, "divide by zero" },
            { 0x80000003, "breakpoint" }, { 0xE06D7363, "C++ exception" }, { 0xC0000602, "fail-fast" }, { 0xC0000017, "out of memory" },
            { 0x887A0005, "GPU device removed" }, { 0x887A0006, "GPU device hung" }, { 0xC0000135, "a DLL is missing" },
            { 0xC0000142, "a DLL failed to initialise" }, { 0xC000007B, "a DLL has the wrong bitness" },
        };

        public static GameSession Start(GameInfo game, XrRuntime rt, ProbeResult probe, int attempt)
        {
            var s = new GameSession { Game = game, Runtime = rt, Probe = probe, Attempt = attempt, Start = DateTime.Now };
            var psi = new ProcessStartInfo(game.Exe, AppInfo.VrArgs)
            {
                UseShellExecute = false,
                WorkingDirectory = game.Win64,
            };
            // Exactly what install\AKVR-Launch-VR.bat sets: the game talks to the running Steam client as app 208650.
            psi.EnvironmentVariables["SteamAppId"] = AppInfo.SteamAppId;
            // AKVR-Launch-VR-SteamVR.bat picks SteamVR this way; the launcher does the same for any runtime that is not
            // the system's default, and clears a stale override when the default is wanted.
            if (rt != null && !rt.IsSystemActive)
            {
                psi.EnvironmentVariables["XR_RUNTIME_JSON"] = rt.Json;
                s.RuntimeOverride = true;
            }
            psi.EnvironmentVariables["AKVR_LAUNCHER"] = AppInfo.Version;
            Log.Info($"launch #{attempt}: \"{game.Exe}\" {AppInfo.VrArgs} (runtime: {rt?.Display ?? "none"}{(s.RuntimeOverride ? " via XR_RUNTIME_JSON" : "")})");
            s.Proc = Process.Start(psi);
            s.Pid = s.Proc.Id;
            return s;
        }

        /// <summary>Watches the game once a second until it exits. tick runs on a worker thread.</summary>
        public static async Task WatchAsync(GameSession s, Action<GameSession> tick)
        {
            while (true)
            {
                bool exited;
                try { exited = s.Proc.WaitForExit(0); } catch { exited = true; }
                if (exited) break;

                try
                {
                    var wins = Native.TopWindows(s.Pid);
                    if (wins.Count > 0 && !s.WindowSeen.HasValue)
                    {
                        s.WindowSeen = DateTime.Now;
                        Log.Info($"game window up after {(s.WindowSeen.Value - s.Start).TotalSeconds:0.0} s");
                    }
                    IntPtr main = wins.FirstOrDefault(w => Native.WindowClass(w) != "#32770");
                    if (main != IntPtr.Zero && Native.IsHungAppWindow(main))
                    {
                        if (!s.HungSince.HasValue) { s.HungSince = DateTime.Now; Log.Warn("game window stopped responding"); }
                    }
                    else if (s.HungSince.HasValue)
                    {
                        Log.Info($"game window responding again after {(DateTime.Now - s.HungSince.Value).TotalSeconds:0} s");
                        s.HungSince = null;
                    }
                    var box = wins.FirstOrDefault(w => Native.WindowClass(w) == "#32770");
                    if (box != IntPtr.Zero && s.ErrorDialog == null)
                    {
                        s.ErrorDialog = DialogText(box);
                        Log.Warn("the game shows a message box: " + s.ErrorDialog.Replace("\n", " | "));
                    }
                }
                catch { }
                tick?.Invoke(s);
                await Task.Delay(1000).ConfigureAwait(false);
            }

            s.End = DateTime.Now;
            try { s.ExitCode = s.Proc.ExitCode; } catch { s.ExitCode = int.MinValue; }
            uint code = unchecked((uint)s.ExitCode);
            if (s.KillRequested) s.Result = s.KillWasHang ? SessionResult.EndedNotResponding : SessionResult.EndedByUser;
            else if (code == 0) s.Result = SessionResult.Closed;
            else if (code >= 0xC0000000 || Exceptions.ContainsKey(code))
            {
                s.Result = SessionResult.Crashed;
                s.Crash = Exceptions.TryGetValue(code, out var n) ? n : "0x" + code.ToString("X8");
            }
            else
            {
                // Small non-zero codes are the game's own way out (e.g. it restarted itself through Steam).
                s.Result = s.Uptime.TotalSeconds < 20 && !s.WindowSeen.HasValue ? SessionResult.FailedToStart : SessionResult.Closed;
                s.Notes.Add($"exit code {s.ExitCode} (0x{code:X8})");
            }
            Log.Info($"game exited: {s.ResultText}, code 0x{code:X8}, after {Fmt.Duration(s.Uptime)}");
            tick?.Invoke(s);
        }

        public static void End(GameSession s, bool hung)
        {
            if (s?.Proc == null) return;
            s.KillRequested = true;
            s.KillWasHang = hung;
            if (hung)
            {
                // A small dump of the frozen game first: which threads are stuck where.
                try
                {
                    string dir = Path.Combine(AppInfo.ReportsDir, "pending");
                    Directory.CreateDirectory(dir);
                    string dmp = Path.Combine(dir, $"hang-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
                    using (var fs = new FileStream(dmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                        MiniDumpWriteDump(s.Proc.Handle, (uint)s.Pid, fs.SafeFileHandle.DangerousGetHandle(),
                            0x1 | 0x4 | 0x20 | 0x40 | 0x100 | 0x1000, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    s.Notes.Add("hang dump written");
                    Log.Info("hang dump: " + dmp);
                }
                catch (Exception e) { Log.Warn("hang dump failed: " + e.Message); }
            }
            Log.Warn(hung ? "ending the game: not responding" : "ending the game: asked from the launcher");
            try { s.Proc.Kill(); } catch (Exception e) { Log.Warn("could not end the game: " + e.Message); }
        }

        [DllImport("dbghelp.dll", SetLastError = true)]
        static extern bool MiniDumpWriteDump(IntPtr hProcess, uint pid, IntPtr hFile, uint type, IntPtr exc, IntPtr user, IntPtr callback);

        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, Native.EnumWindowsProc cb, IntPtr l);

        static string DialogText(IntPtr box)
        {
            var parts = new List<string> { Native.WindowText(box) };
            EnumChildWindows(box, (h, l) =>
            {
                string t = Native.WindowText(h);
                if (!string.IsNullOrWhiteSpace(t) && t.Length > 3) parts.Add(t.Trim());
                return true;
            }, IntPtr.Zero);
            return string.Join("\n", parts.Distinct());
        }

        // ---- after the game ---------------------------------------------------------------------------------

        /// <summary>Did the arms' IK come up this run? (BmSDK.log; null when the log says nothing either way)</summary>
        public static bool? CheckIk(GameSession s)
        {
            try
            {
                string log = Path.Combine(s.Game.Win64, "BmSDK.log");
                if (!File.Exists(log) || File.GetLastWriteTime(log) < s.Start) return null;
                string text = FileUtil.ReadShared(log, 16L << 20);
                if (text.Contains("AKVR IK") || text.Contains("AKVR clavicle registration")) return true;
                return s.Uptime.TotalSeconds > 120 ? false : (bool?)null;
            }
            catch { return null; }
        }

        /// <summary>Windows' own record of the crash: the faulting module and offset.</summary>
        static List<string> CrashEvents(DateTime since)
        {
            var list = new List<string>();
            try
            {
                long ms = (long)Math.Max(60000, (DateTime.Now - since).TotalMilliseconds + 60000);
                var q = new EventLogQuery("Application", PathType.LogName,
                    $"*[System[(EventID=1000 or EventID=1001 or EventID=1002 or EventID=1026) and TimeCreated[timediff(@SystemTime) <= {ms}]]]");
                using (var r = new EventLogReader(q))
                {
                    EventRecord e;
                    while ((e = r.ReadEvent()) != null)
                    {
                        using (e)
                        {
                            string text;
                            try { text = e.FormatDescription(); } catch { text = null; }
                            if (text == null) text = string.Join(" | ", e.Properties.Select(p => Convert.ToString(p.Value)));
                            if (text.IndexOf("BatmanAK", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            list.Add($"[{e.TimeCreated:yyyy-MM-dd HH:mm:ss}] {e.ProviderName} {e.Id}\r\n{text}\r\n");
                        }
                    }
                }
            }
            catch (Exception ex) { list.Add("(event log not readable: " + ex.Message + ")"); }
            return list;
        }

        static string FaultModuleOf(List<string> events)
        {
            foreach (var e in events)
            {
                var m = System.Text.RegularExpressions.Regex.Match(e, @"Faulting module name: ([^,\r\n]+)[^\r\n]*\r?\n?.*?Fault offset: (0x[0-9a-fA-F]+)", System.Text.RegularExpressions.RegexOptions.Singleline);
                if (m.Success) return m.Groups[1].Value.Trim() + " + " + m.Groups[2].Value;
                var p = e.Split('|').Select(x => x.Trim()).ToArray();
                if (p.Length > 7 && p[0].IndexOf("BatmanAK", StringComparison.OrdinalIgnoreCase) >= 0) return p[3] + " + 0x" + p[7].Replace("0x", "");
            }
            return "";
        }

        /// <summary>Collects everything worth sending to the mod's developers into one folder and one zip.</summary>
        public static void BuildReport(GameSession s, string extraNote = null)
        {
            string name = s.Start.ToString("yyyyMMdd-HHmmss") + "_" + s.Result.ToString().ToLowerInvariant();
            string dir = Path.Combine(AppInfo.ReportsDir, name);
            Directory.CreateDirectory(dir);
            string logs = Path.Combine(dir, "logs");
            Directory.CreateDirectory(logs);
            DateTime since = s.Start.AddSeconds(-30);
            var collected = new List<string>();

            void Take(string file, string label, bool always = false, long max = 8L << 20)
            {
                try
                {
                    if (!File.Exists(file)) return;
                    if (!always && File.GetLastWriteTime(file) < since) return;
                    string dst = Path.Combine(logs, FileUtil.Safe(label));
                    if (FileUtil.CopyShared(file, dst, max)) collected.Add(label);
                }
                catch { }
            }

            string w = s.Game.Win64;
            try
            {
                foreach (var f in Directory.GetFiles(w))
                {
                    string n = Path.GetFileName(f);
                    if (System.Text.RegularExpressions.Regex.IsMatch(n, @"^(akvr_.*\.(txt|log|ini|json)|BmSDK\.log)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        Take(f, n, n.Equals("akvr_settings.ini", StringComparison.OrdinalIgnoreCase) || n.Equals(AppInfo.InstallRecord, StringComparison.OrdinalIgnoreCase));
                }
                foreach (var sub in new[] { "akn", "akvr_captures" })
                {
                    string d = Path.Combine(w, sub);
                    if (!Directory.Exists(d)) continue;
                    foreach (var f in Directory.GetFiles(d).Where(x => x.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".log", StringComparison.OrdinalIgnoreCase)))
                    {
                        string n = Path.GetFileName(f);
                        Take(f, sub + "__" + n, n.StartsWith("akn_log", StringComparison.OrdinalIgnoreCase));
                    }
                }
                if (Directory.Exists(s.Game.LogsDir))
                    foreach (var f in Directory.GetFiles(s.Game.LogsDir).Where(x => x.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                        Take(f, "BmGame_Logs__" + Path.GetFileName(f));
                string steam = GameLocator.SteamPath();
                if (steam != null && Directory.Exists(Path.Combine(steam, "logs")))
                    foreach (var f in Directory.GetFiles(Path.Combine(steam, "logs"), "*.txt"))
                    {
                        string n = Path.GetFileName(f);
                        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"^(vrserver|vrcompositor|vrmonitor|vrclient_BatmanAK|xrclient_BatmanAK)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                            Take(f, "SteamVR__" + n, false, 2L << 20);
                    }
                Take(Log.FilePath, "launcher.log", true);
            }
            catch (Exception e) { Log.Warn("collecting logs: " + e.Message); }

            // Crash dumps: the engine's own, Windows Error Reporting's, and a hang dump the launcher wrote.
            var dumps = new List<string>();
            void TakeDump(string f)
            {
                try
                {
                    string dst = Path.Combine(dir, Path.GetFileName(f));
                    File.Copy(f, dst, true);
                    dumps.Add(Path.GetFileName(f));
                }
                catch { }
            }
            try
            {
                if (Directory.Exists(s.Game.LogsDir))
                    foreach (var f in Directory.GetFiles(s.Game.LogsDir, "*.dmp").Where(f => File.GetLastWriteTime(f) >= since)) TakeDump(f);
                string wer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps");
                if (Directory.Exists(wer))
                    foreach (var f in Directory.GetFiles(wer, "BatmanAK.exe*.dmp").Where(f => File.GetLastWriteTime(f) >= since)) TakeDump(f);
                string pending = Path.Combine(AppInfo.ReportsDir, "pending");
                if (Directory.Exists(pending))
                    foreach (var f in Directory.GetFiles(pending, "hang-*.dmp"))
                    {
                        TakeDump(f);
                        try { File.Delete(f); } catch { }
                    }
            }
            catch { }

            var events = s.Result == SessionResult.Running || s.Result == SessionResult.Closed ? new List<string>() : CrashEvents(s.Start);
            if (events.Count > 0) File.WriteAllText(Path.Combine(dir, "windows_events.txt"), string.Join("\r\n", events));
            s.FaultModule = FaultModuleOf(events);
            s.IkStarted = CheckIk(s);

            var mod = ModState.Read(s.Game);
            var settings = new ModSettings(s.Game.Win64);
            var sb = new StringBuilder();
            sb.AppendLine("AKVR session report");
            sb.AppendLine("===================");
            sb.AppendLine($"Result:        {s.ResultText}");
            sb.AppendLine($"Exit code:     0x{unchecked((uint)s.ExitCode):X8}");
            if (!string.IsNullOrEmpty(s.FaultModule)) sb.AppendLine($"Faulting at:   {s.FaultModule}");
            sb.AppendLine($"Started:       {s.Start:yyyy-MM-dd HH:mm:ss}  (attempt {s.Attempt})");
            sb.AppendLine($"Ran for:       {Fmt.Duration(s.Uptime)}");
            sb.AppendLine($"Window after:  {(s.WindowSeen.HasValue ? (s.WindowSeen.Value - s.Start).TotalSeconds.ToString("0.0") + " s" : "never appeared")}");
            if (s.ErrorDialog != null) sb.AppendLine($"Error box:     {s.ErrorDialog.Replace("\n", " | ")}");
            sb.AppendLine($"Arm IK:        {(s.IkStarted == true ? "started" : s.IkStarted == false ? "NOT started (no 'AKVR IK' lines in BmSDK.log)" : "unknown")}");
            foreach (var n in s.Notes) sb.AppendLine($"Note:          {n}");
            if (!string.IsNullOrEmpty(extraNote)) sb.AppendLine($"Note:          {extraNote}");
            sb.AppendLine();
            sb.AppendLine($"VR runtime:    {s.Runtime?.Display ?? "none"}  [{s.Runtime?.Json}]{(s.RuntimeOverride ? "  (XR_RUNTIME_JSON)" : "")}");
            sb.AppendLine($"Headset check: {(s.Probe == null ? "off" : s.Probe.Outcome + " - " + s.Probe.Summary + (string.IsNullOrEmpty(s.Probe.RuntimeName) ? "" : " - " + s.Probe.RuntimeName))}");
            sb.AppendLine($"Mod:           {mod.Summary}; runtime {mod.RuntimeFile ?? "missing"}; native {(mod.Native ? "ok" : "missing")}; UAL {(mod.Ual ? "yes" : "no")}; BmSDK {(mod.BmSdkHost && mod.BmSdk ? "yes" : "no")}; scripts {mod.Scripts}");
            if (mod.HasRecord) sb.AppendLine($"Installed:     {mod.RecordSource} {mod.RecordCommit} on {mod.RecordWhen}");
            sb.AppendLine($"Settings:      render {ModSettings.RenderNames[settings.Render]}; DLSS {ModSettings.DlssNames[settings.Dlss]}; world scale {settings.WorldScale:0.0000}; first person {(settings.FirstPerson ? "on" : "off")}");
            sb.AppendLine($"Features:      " + string.Join(", ", MarkerToggle.All.Select(m => m.Title + " " + (m.IsOn(w) ? "on" : "off"))));
            sb.AppendLine($"Game:          {s.Game.Win64}  (Steam build {s.Game.BuildId})");
            sb.AppendLine($"Launcher:      {AppInfo.VersionText}");
            sb.AppendLine($"Windows:       {SystemInfo.OsText()}");
            sb.AppendLine($"GPU:           {SystemInfo.GpuText()}");
            sb.AppendLine($"VC++ runtime:  {SystemInfo.VcRuntime()}");
            sb.AppendLine();
            sb.AppendLine("Files in this report:");
            foreach (var c in collected) sb.AppendLine("  logs\\" + c);
            foreach (var d in dumps) sb.AppendLine("  " + d);
            if (events.Count > 0) sb.AppendLine("  windows_events.txt");
            File.WriteAllText(Path.Combine(dir, "summary.txt"), sb.ToString(), Encoding.UTF8);

            string zip = dir + ".zip";
            try
            {
                if (File.Exists(zip)) File.Delete(zip);
                ZipFile.CreateFromDirectory(dir, zip, CompressionLevel.Optimal, false);
            }
            catch (Exception e) { Log.Warn("report zip failed: " + e.Message); zip = null; }
            s.ReportDir = dir;
            s.ReportZip = zip;
            Prefs.Set(Prefs.LastReport, dir);
            Log.Info("report: " + dir);
            PruneReports();
        }

        static void PruneReports()
        {
            try
            {
                var dirs = new DirectoryInfo(AppInfo.ReportsDir).GetDirectories().Where(d => d.Name != "pending").OrderByDescending(d => d.Name).ToList();
                foreach (var d in dirs.Skip(20))
                {
                    FileUtil.TryDeleteDir(d.FullName);
                    try { File.Delete(d.FullName + ".zip"); } catch { }
                }
            }
            catch { }
        }

        public static List<DirectoryInfo> Reports()
        {
            try { return new DirectoryInfo(AppInfo.ReportsDir).GetDirectories().Where(d => d.Name != "pending").OrderByDescending(d => d.Name).ToList(); }
            catch { return new List<DirectoryInfo>(); }
        }
    }
}
