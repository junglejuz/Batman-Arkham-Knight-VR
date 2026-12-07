using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AkvrLauncher
{
    internal static class Steam
    {
        public static bool Running => ProcUtil.IsRunning("steam");

        /// <summary>Steam writes the signed-in account here while it runs (0 when nobody is signed in).</summary>
        public static bool SignedIn
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess"))
                    {
                        object v = k?.GetValue("ActiveUser");
                        return v is int i && i != 0;
                    }
                }
                catch { return false; }
            }
        }

        public static string Exe
        {
            get
            {
                string p = GameLocator.SteamPath();
                p = p == null ? null : Path.Combine(p, "steam.exe");
                return p != null && File.Exists(p) ? p : null;
            }
        }

        /// <summary>
        /// The game is started directly (like the VR .bat files do) so it gets the VR arguments. Steam must already be
        /// running and signed in: otherwise steam_api restarts the game through Steam WITHOUT those arguments, and it
        /// comes up flat. So: start Steam if needed and wait until it has signed in.
        /// </summary>
        public static async Task<bool> EnsureReadyAsync(Action<string> status, CancellationToken ct, int timeoutSec = 150)
        {
            if (Running && SignedIn) return true;
            if (!Running)
            {
                string exe = Exe;
                if (exe == null) { Log.Warn("Steam is not installed (steam.exe not found)"); return false; }
                status?.Invoke("Starting Steam…");
                Log.Info("starting Steam: " + exe + " -silent");
                try { Process.Start(new ProcessStartInfo(exe, "-silent") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) }); }
                catch (Exception e) { Log.Warn("could not start Steam: " + e.Message); return false; }
            }
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSec)
            {
                ct.ThrowIfCancellationRequested();
                if (Running && SignedIn)
                {
                    // Signed in is set early; give Steam a moment to finish starting before a game asks it for things.
                    if (sw.Elapsed.TotalSeconds > 1) { status?.Invoke("Steam is up. Giving it a few seconds…"); await Task.Delay(6000, ct); }
                    Log.Info($"Steam ready after {sw.Elapsed.TotalSeconds:0} s");
                    return true;
                }
                status?.Invoke(Running ? $"Waiting for Steam to sign in… {sw.Elapsed.TotalSeconds:0}s" : $"Waiting for Steam to start… {sw.Elapsed.TotalSeconds:0}s");
                await Task.Delay(1000, ct);
            }
            Log.Warn("Steam did not become ready in time");
            return false;
        }
    }

    internal static class SystemInfo
    {
        /// <summary>The Microsoft C++ runtime the mod's DLLs link against (they are built with /MD by Visual Studio 2022).</summary>
        public static Version VcRuntime()
        {
            try
            {
                string dll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msvcp140.dll");
                if (File.Exists(dll))
                {
                    var fv = FileVersionInfo.GetVersionInfo(dll);
                    return new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart, Math.Max(0, fv.FilePrivatePart));
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 14.40 changed std::mutex: a DLL built with Visual Studio 2022 17.10+ crashes on first lock when an older
        /// msvcp140.dll is loaded. Older runtimes are common on gaming PCs (games bundle their own old installers).
        /// </summary>
        public static readonly Version VcMinimum = new Version(14, 40, 0, 0);

        public const string VcRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe";

        /// <summary>
        /// The game's own runtimes, which Steam installs the first time the game is started from Steam ("first-time
        /// setup"). BatmanAK.exe imports MSVCP100/MSVCR100 (Visual C++ 2010 x64) and its audio uses XAudio2_7 (DirectX
        /// June 2010). A fresh install started straight into VR never went through Steam's setup, so they can be missing:
        /// then Windows refuses to start the game at all ("MSVCP100.dll was not found").
        /// </summary>
        public static List<string> GameRuntimesMissing(GameInfo game)
        {
            var missing = new List<string>();
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            bool Have(string dll) => File.Exists(Path.Combine(sys, dll)) || (game != null && File.Exists(Path.Combine(game.Win64, dll)));
            if (!Have("msvcr100.dll") || !Have("msvcp100.dll")) missing.Add("Visual C++ 2010");
            if (!File.Exists(Path.Combine(sys, "XAudio2_7.dll"))) missing.Add("DirectX (June 2010)");
            return missing;
        }

        /// <summary>Steam's copies of those installers (Steamworks Shared\_CommonRedist), or null.</summary>
        public static string CommonRedist()
        {
            foreach (var lib in GameLocator.SteamLibraries())
            {
                string d = Path.Combine(lib, "steamapps", "common", "Steamworks Shared", "_CommonRedist");
                if (Directory.Exists(d)) return d;
            }
            return null;
        }

        /// <summary>
        /// Installs the missing game runtimes from Steam's _CommonRedist (Windows asks for permission: they install for
        /// the whole PC). Returns false when they are not there or the player said no.
        /// </summary>
        public static async Task<bool> InstallGameRuntimesAsync(GameInfo game, Action<string> say)
        {
            string cr = CommonRedist();
            var missing = GameRuntimesMissing(game);
            var jobs = new List<Tuple<string, string, string>>();
            if (cr != null && missing.Contains("Visual C++ 2010")) jobs.Add(Tuple.Create("Visual C++ 2010", Path.Combine(cr, @"vcredist\2010\vcredist_x64.exe"), "/passive /norestart"));
            if (cr != null && missing.Contains("DirectX (June 2010)")) jobs.Add(Tuple.Create("DirectX (June 2010)", Path.Combine(cr, @"DirectX\Jun2010\DXSETUP.exe"), "/silent"));
            if (jobs.Count == 0 || jobs.Any(j => !File.Exists(j.Item2))) return false;
            foreach (var j in jobs)
            {
                say("Installing " + j.Item1 + "…");
                Log.Info("runtime installer: " + j.Item2 + " " + j.Item3);
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo(j.Item2, j.Item3) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(j.Item2) }))
                    {
                        await Task.Run(() => p.WaitForExit());
                        Log.Info("runtime installer exit " + p.ExitCode);
                    }
                }
                catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) { say("Cancelled (Windows asked for permission and it was not given)."); return false; }
            }
            return GameRuntimesMissing(game).Count == 0;
        }

        public static string OsText()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    string name = k?.GetValue("ProductName") as string ?? "Windows";
                    string build = k?.GetValue("CurrentBuild") as string ?? "";
                    if (int.TryParse(build, out int b) && b >= 22000) name = name.Replace("Windows 10", "Windows 11");
                    return $"{name} ({k?.GetValue("DisplayVersion") ?? ""}, build {build})";
                }
            }
            catch { return Environment.OSVersion.ToString(); }
        }

        public static string GpuText()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (k == null) return "";
                    var names = new System.Collections.Generic.List<string>();
                    foreach (var sub in k.GetSubKeyNames())
                    {
                        if (!sub.StartsWith("0")) continue;
                        try
                        {
                            using (var s = k.OpenSubKey(sub))
                            {
                                string d = s?.GetValue("DriverDesc") as string;
                                string v = s?.GetValue("DriverVersion") as string;
                                if (!string.IsNullOrEmpty(d) && !names.Contains(d + " (" + v + ")")) names.Add(d + " (" + v + ")");
                            }
                        }
                        catch { }
                    }
                    return string.Join("; ", names);
                }
            }
            catch { return ""; }
        }
    }
}
