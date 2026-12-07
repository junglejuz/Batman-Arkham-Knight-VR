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
    internal enum XrKind { VirtualDesktop, SteamVR, Oculus, WindowsMR, Other }

    /// <summary>One installed OpenXR runtime (its manifest .json).</summary>
    internal sealed class XrRuntime
    {
        public string Json;           // full path of the runtime manifest
        public string Name = "";      // runtime.name from the manifest
        public string Library = "";   // runtime.library_path, resolved
        public XrKind Kind;
        public bool IsSystemActive;   // the one Windows' OpenXR loader uses by default

        public string Display
        {
            get
            {
                switch (Kind)
                {
                    case XrKind.VirtualDesktop: return "Virtual Desktop";
                    case XrKind.SteamVR: return "SteamVR";
                    case XrKind.Oculus: return "Meta Quest Link (Oculus)";
                    case XrKind.WindowsMR: return "Windows Mixed Reality";
                    default: return string.IsNullOrEmpty(Name) ? Path.GetFileNameWithoutExtension(Json) : Name;
                }
            }
        }

        public bool Exists => File.Exists(Json) && File.Exists(Library);
    }

    internal static class VrRuntimes
    {
        const string KhronosKey = @"SOFTWARE\Khronos\OpenXR\1";

        public static XrRuntime FromJson(string json, bool active = false)
        {
            var rt = new XrRuntime { Json = json, IsSystemActive = active };
            try
            {
                if (File.Exists(json))
                {
                    var j = Json.Parse(File.ReadAllText(json));
                    var r = Json.Get(j, "runtime");
                    rt.Name = Json.Str(r, "name") ?? "";
                    string lib = Json.Str(r, "library_path") ?? "";
                    if (lib.Length > 0)
                        rt.Library = Path.IsPathRooted(lib) ? lib : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(json), lib));
                }
            }
            catch { }
            string s = (json + " " + rt.Name).ToLowerInvariant();
            rt.Kind = s.Contains("virtualdesktop") || s.Contains("virtual desktop") ? XrKind.VirtualDesktop
                : s.Contains("steamxr") || s.Contains("steamvr") ? XrKind.SteamVR
                : s.Contains("oculus") ? XrKind.Oculus
                : s.Contains("mixedreality") || s.Contains("mixed reality") ? XrKind.WindowsMR
                : XrKind.Other;
            return rt;
        }

        static RegistryKey Hklm64() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        /// <summary>XR_RUNTIME_JSON set for the whole user overrides Windows' choice for every OpenXR app, the game included.</summary>
        public static string EnvOverride
        {
            get
            {
                string e = Environment.GetEnvironmentVariable("XR_RUNTIME_JSON");
                return !string.IsNullOrWhiteSpace(e) && File.Exists(e.Trim().Trim('"')) ? e.Trim().Trim('"') : null;
            }
        }

        public static XrRuntime Active()
        {
            if (EnvOverride != null) return FromJson(EnvOverride, true);
            try
            {
                using (var k = Hklm64().OpenSubKey(KhronosKey))
                {
                    string json = k?.GetValue("ActiveRuntime") as string;
                    if (!string.IsNullOrEmpty(json)) return FromJson(Environment.ExpandEnvironmentVariables(json), true);
                }
            }
            catch { }
            return null;
        }

        /// <summary>Every runtime Windows knows about, plus SteamVR found through Steam (its registration can be missing).</summary>
        public static List<XrRuntime> All()
        {
            var active = Active();
            var paths = new List<string>();
            try
            {
                using (var k = Hklm64().OpenSubKey(KhronosKey + @"\AvailableRuntimes"))
                    if (k != null) paths.AddRange(k.GetValueNames());
            }
            catch { }
            string steam = GameLocator.SteamPath();
            if (steam != null) paths.Add(Path.Combine(steam, @"steamapps\common\SteamVR\steamxr_win64.json"));
            foreach (var lib in GameLocator.SteamLibraries()) paths.Add(Path.Combine(lib, @"steamapps\common\SteamVR\steamxr_win64.json"));
            if (active != null) paths.Insert(0, active.Json);

            var list = new List<XrRuntime>();
            foreach (var p in paths)
            {
                if (!File.Exists(p) || list.Any(r => string.Equals(r.Json, p, StringComparison.OrdinalIgnoreCase))) continue;
                bool isActive = active != null && string.Equals(active.Json, p, StringComparison.OrdinalIgnoreCase);
                var rt = FromJson(p, isActive);
                if (rt.Kind == XrKind.SteamVR && list.Any(r => r.Kind == XrKind.SteamVR)) continue;
                list.Add(rt);
            }
            return list;
        }

        /// <summary>The runtime a launch will use: "active" (Windows' choice), "steamvr", or a manifest path.</summary>
        public static XrRuntime Resolve(string pref)
        {
            pref = (pref ?? "active").Trim();
            if (pref.Length == 0 || pref.Equals("active", StringComparison.OrdinalIgnoreCase)) return Active();
            var all = All();
            if (pref.Equals("steamvr", StringComparison.OrdinalIgnoreCase)) return all.FirstOrDefault(r => r.Kind == XrKind.SteamVR);
            if (pref.Equals("vd", StringComparison.OrdinalIgnoreCase) || pref.Equals("virtualdesktop", StringComparison.OrdinalIgnoreCase))
                return all.FirstOrDefault(r => r.Kind == XrKind.VirtualDesktop);
            if (pref.Equals("oculus", StringComparison.OrdinalIgnoreCase)) return all.FirstOrDefault(r => r.Kind == XrKind.Oculus);
            return File.Exists(pref) ? FromJson(pref, string.Equals(Active()?.Json, pref, StringComparison.OrdinalIgnoreCase)) : null;
        }

        // ---- the PC VR app behind each runtime -------------------------------------------------------------

        public static string VirtualDesktopStreamerExe()
        {
            foreach (var p in new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Virtual Desktop Streamer", "VirtualDesktop.Streamer.exe"),
                @"C:\Program Files\Virtual Desktop Streamer\VirtualDesktop.Streamer.exe",
            })
                if (File.Exists(p)) return p;
            return null;
        }

        /// <summary>Is the PC side of this runtime running? (null: nothing to check for this runtime)</summary>
        public static bool? AppRunning(XrRuntime rt)
        {
            if (rt == null) return null;
            switch (rt.Kind)
            {
                case XrKind.VirtualDesktop: return ProcUtil.IsRunning("VirtualDesktop.Streamer");
                case XrKind.Oculus: return ProcUtil.IsRunning("OVRServer_x64");
                case XrKind.SteamVR: return ProcUtil.IsRunning("vrserver");
                default: return null;
            }
        }

        public static string AppName(XrRuntime rt)
        {
            switch (rt?.Kind)
            {
                case XrKind.VirtualDesktop: return "Virtual Desktop Streamer";
                case XrKind.Oculus: return "the Meta Quest Link app (Oculus service)";
                case XrKind.SteamVR: return "SteamVR";
                default: return "your VR software";
            }
        }

        /// <summary>Starts the PC side of a runtime when it is not running. SteamVR starts with the headset check anyway.</summary>
        public static async Task<bool> StartAppAsync(XrRuntime rt, Action<string> status, CancellationToken ct)
        {
            if (rt == null) return false;
            if (AppRunning(rt) == true) return true;
            try
            {
                if (rt.Kind == XrKind.VirtualDesktop)
                {
                    string exe = VirtualDesktopStreamerExe();
                    if (exe == null) return false;
                    status?.Invoke("Starting Virtual Desktop Streamer…");
                    Log.Info("starting " + exe);
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
                    for (int i = 0; i < 30 && !ct.IsCancellationRequested; i++)
                    {
                        if (AppRunning(rt) == true) { await Task.Delay(3000, ct); return true; }
                        await Task.Delay(1000, ct);
                    }
                    return AppRunning(rt) == true;
                }
                if (rt.Kind == XrKind.SteamVR)
                {
                    string steam = GameLocator.SteamPath();
                    if (steam == null) return false;
                    status?.Invoke("Starting SteamVR…");
                    Log.Info("starting SteamVR via steam://rungameid/250820");
                    Process.Start(new ProcessStartInfo("steam://rungameid/250820") { UseShellExecute = true });
                    for (int i = 0; i < 60 && !ct.IsCancellationRequested; i++)
                    {
                        if (AppRunning(rt) == true) { await Task.Delay(4000, ct); return true; }
                        await Task.Delay(1000, ct);
                    }
                    return AppRunning(rt) == true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log.Warn("could not start the VR app: " + e.Message); }
            return false;
        }
    }
}
