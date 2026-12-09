using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AkvrLauncher
{
    /// <summary>
    /// AKVR-Launcher.exe --selftest out.json [--with-probe]: everything the launcher detects, without changing anything
    /// (no install, no Steam start, no game start). --with-probe also runs the headset check.
    /// </summary>
    internal static class SelfTest
    {
        public static int Run(Options o)
        {
            try
            {
                var env = EnvSnapshot.Take(o.GameDir, string.IsNullOrWhiteSpace(o.Runtime) ? Prefs.Get(Prefs.Runtime) : o.Runtime);
                ProbeResult probe = null;
                if (o.WithProbe && env.Runtime != null)
                    probe = OpenXrProbe.RunAsync(env.Runtime, env.Runtime.Kind == XrKind.SteamVR ? 90000 : 25000, CancellationToken.None).GetAwaiter().GetResult();
                var checks = env.Checks(probe);
                var local = Packages.FindLocal();
                var d = new Dictionary<string, object>
                {
                    { "launcher", AppInfo.VersionText },
                    { "game", env.Game == null ? null : new Dictionary<string, object> { { "win64", env.Game.Win64 }, { "build", env.Game.BuildId }, { "found_by", env.Game.FoundBy } } },
                    { "mod", new Dictionary<string, object>
                        {
                            { "installed", env.Mod.Installed }, { "summary", env.Mod.Summary }, { "runtime_file", env.Mod.RuntimeFile }, { "native", env.Mod.Native },
                            { "ual", env.Mod.Ual }, { "bmsdk_host", env.Mod.BmSdkHost }, { "bmsdk", env.Mod.BmSdk }, { "scripts", env.Mod.Scripts },
                            { "dlss", env.Mod.Dlss }, { "settings_ini", env.Mod.SettingsIni }, { "geo11", env.Mod.Geo11 }, { "conflict", env.Mod.HasConflict },
                        } },
                    { "steam", new Dictionary<string, object> { { "installed", env.SteamInstalled }, { "running", env.SteamRunning }, { "signed_in", env.SteamSignedIn }, { "path", GameLocator.SteamPath() } } },
                    { "runtime", env.Runtime == null ? null : new Dictionary<string, object> { { "name", env.Runtime.Display }, { "json", env.Runtime.Json }, { "library", env.Runtime.Library }, { "active", env.Runtime.IsSystemActive }, { "app_running", env.VrAppRunning } } },
                    { "runtimes", env.Runtimes.Select(r => r.Display + (r.IsSystemActive ? " (active)" : "") + " = " + r.Json).ToList() },
                    { "vc_runtime", env.Vc?.ToString() },
                    { "game_running", env.GameRunning },
                    { "shortcuts_ok", env.ShortcutsOk },
                    { "probe", probe == null ? null : new Dictionary<string, object> { { "outcome", probe.Outcome.ToString() }, { "summary", probe.Summary }, { "runtime", probe.RuntimeName }, { "stage", probe.Stage }, { "xr", probe.XrResult }, { "detail", probe.Detail }, { "ms", probe.Ms } } },
                    { "checks", checks.Select(c => new Dictionary<string, object> { { "id", c.Id }, { "state", c.State.ToString() }, { "blocks", c.Blocks }, { "title", c.Title }, { "detail", c.Detail }, { "fix", c.Fix.ToString() } }).ToList() },
                    { "local_packages", local.Select(p => p.Kind + ": " + p.Describe() + " = " + p.Path).ToList() },
                    { "os", SystemInfo.OsText() },
                    { "gpu", SystemInfo.GpuText() },
                };
                File.WriteAllText(o.SelfTestOut, Json.Pretty(d), new UTF8Encoding(false));
                Log.Info("selftest written: " + o.SelfTestOut);
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(o.SelfTestOut, "{\"error\": " + Json.Write(e.ToString()) + "}"); } catch { }
                return 1;
            }
        }

        public static string Describe(EnvSnapshot env, ProbeResult probe)
        {
            var sb = new StringBuilder();
            sb.AppendLine("AKVR Launcher " + AppInfo.VersionText + " - environment " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Windows: " + SystemInfo.OsText());
            sb.AppendLine("GPU: " + SystemInfo.GpuText());
            if (env == null) { sb.AppendLine("(not checked yet)"); return sb.ToString(); }
            sb.AppendLine("Game: " + (env.Game?.Win64 ?? "not found") + (env.Game != null ? " (build " + env.Game.BuildId + ", found by " + env.Game.FoundBy + ")" : ""));
            var m = env.Mod;
            sb.AppendLine($"Mod: {m.Summary}; runtime {m.RuntimeFile ?? "-"}; native {m.Native}; UAL {m.Ual}; BmSDK host {m.BmSdkHost}; BmSDK {m.BmSdk}; scripts {m.Scripts}; DLSS {m.Dlss}; settings {m.SettingsIni}; geo11 [{string.Join(",", m.Geo11)}]");
            sb.AppendLine($"Steam: installed {env.SteamInstalled}, running {env.SteamRunning}, signed in {env.SteamSignedIn}");
            sb.AppendLine("Runtime: " + (env.Runtime == null ? "none" : env.Runtime.Display + " = " + env.Runtime.Json + (env.Runtime.IsSystemActive ? " (active)" : "")) + "; app running: " + env.VrAppRunning);
            foreach (var r in env.Runtimes) sb.AppendLine("  available: " + r.Display + " = " + r.Json);
            if (VrRuntimes.EnvOverride != null) sb.AppendLine("XR_RUNTIME_JSON (user environment): " + VrRuntimes.EnvOverride);
            sb.AppendLine("VC++ runtime: " + env.Vc);
            if (probe != null) sb.AppendLine($"Headset check: {probe.Outcome} - {probe.Summary} - {probe.RuntimeName} - stage {probe.Stage}, xr {probe.XrResult}, {probe.Ms} ms {probe.Detail}");
            sb.AppendLine();
            foreach (var c in env.Checks(probe)) sb.AppendLine($"[{c.State,-4}] {c.Title}: {c.Detail}");
            return sb.ToString();
        }
    }
}
