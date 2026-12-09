using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AkvrLauncher
{
    /// <summary>Where Batman: Arkham Knight is installed.</summary>
    internal sealed class GameInfo
    {
        public string Win64;          // ...\Batman Arkham Knight\Binaries\Win64 (holds BatmanAK.exe)
        public string Root;           // ...\Batman Arkham Knight
        public string BuildId = "";   // Steam build id from appmanifest_208650.acf
        public string FoundBy = "";   // "settings", "steam", "picked", "argument"
        public string Exe => Path.Combine(Win64, AppInfo.GameExe);
        public string LogsDir => Path.Combine(Root, "BmGame", "Logs");
        public string ScriptsDir => Path.Combine(Root, "BmGame", "Scripts", "AKVRRoomscale");
    }

    internal static class GameLocator
    {
        public static string SteamPath()
        {
            foreach (var (hive, key, val) in new[]
            {
                (Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"),
            })
            {
                try
                {
                    using (var k = hive.OpenSubKey(key))
                    {
                        string p = k?.GetValue(val) as string;
                        if (!string.IsNullOrEmpty(p))
                        {
                            p = p.Replace('/', '\\');
                            if (Directory.Exists(p)) return p;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        public static List<string> SteamLibraries()
        {
            var libs = new List<string>();
            string steam = SteamPath();
            if (steam == null) return libs;
            libs.Add(steam);
            try
            {
                string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string p = m.Groups[1].Value.Replace("\\\\", "\\");
                        if (!libs.Any(l => string.Equals(l.TrimEnd('\\'), p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) libs.Add(p);
                    }
                }
            }
            catch { }
            return libs;
        }

        /// <summary>The Win64 folder for any folder the user (or Steam) points at: the game root, Binaries, Win64, or a parent.</summary>
        public static string ResolveWin64(string picked)
        {
            if (string.IsNullOrWhiteSpace(picked)) return null;
            try
            {
                picked = picked.Trim().Trim('"');
                if (File.Exists(picked) && Path.GetFileName(picked).Equals(AppInfo.GameExe, StringComparison.OrdinalIgnoreCase))
                    return Path.GetDirectoryName(picked);
                if (!Directory.Exists(picked)) return null;
                foreach (var rel in new[] { "", @"Binaries\Win64", "Win64", @"Batman Arkham Knight\Binaries\Win64", @"steamapps\common\Batman Arkham Knight\Binaries\Win64" })
                {
                    string d = Path.Combine(picked, rel);
                    if (File.Exists(Path.Combine(d, AppInfo.GameExe))) return Path.GetFullPath(d);
                }
            }
            catch { }
            return null;
        }

        public static GameInfo Make(string win64, string foundBy)
        {
            var g = new GameInfo { Win64 = Path.GetFullPath(win64).TrimEnd('\\'), FoundBy = foundBy };
            g.Root = Path.GetFullPath(Path.Combine(g.Win64, "..", ".."));
            // steamapps\common\<installdir>  ->  steamapps\appmanifest_208650.acf
            try
            {
                string common = Path.GetDirectoryName(g.Root);
                string steamapps = Path.GetDirectoryName(common);
                string acf = Path.Combine(steamapps ?? "", "appmanifest_" + AppInfo.SteamAppId + ".acf");
                if (File.Exists(acf))
                {
                    var m = Regex.Match(File.ReadAllText(acf), "\"buildid\"\\s+\"(\\d+)\"");
                    if (m.Success) g.BuildId = m.Groups[1].Value;
                }
            }
            catch { }
            return g;
        }

        /// <summary>Finds the game: --game, the saved folder, then every Steam library. Null if none of them has it.</summary>
        public static GameInfo Find(string argument)
        {
            string w;
            if ((w = ResolveWin64(argument)) != null) return Make(w, "argument");
            if ((w = ResolveWin64(Prefs.Get(Prefs.GameDir))) != null) return Make(w, "settings");
            foreach (var lib in SteamLibraries())
            {
                try
                {
                    string acf = Path.Combine(lib, "steamapps", "appmanifest_" + AppInfo.SteamAppId + ".acf");
                    string installdir = "Batman Arkham Knight";
                    if (File.Exists(acf))
                    {
                        var m = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]+)\"");
                        if (m.Success) installdir = m.Groups[1].Value;
                    }
                    string d = Path.Combine(lib, "steamapps", "common", installdir, "Binaries", "Win64");
                    if (File.Exists(Path.Combine(d, AppInfo.GameExe))) return Make(d, "steam");
                }
                catch { }
            }
            return null;
        }
    }

    /// <summary>What of AKVR is in the game folder, read from the files themselves (export names, not file names).</summary>
    internal sealed class ModState
    {
        public string RuntimeFile;          // dinput8Hooked.dll (behind Ultimate ASI Loader) or dinput8.dll
        public bool Ual;                    // dinput8.dll is Ultimate ASI Loader
        public bool Native;                 // XINPUT9_1_0.dll is AKVR's native stereo (exports akn_api_version)
        public bool OpenVrApi, Dlss, SettingsIni, BmSdkHost, BmSdk, ArmAsi, SprintAsi;
        public int Scripts;
        public string ForeignXinput, ForeignDinput, ForeignHooked, AkvrVersionDll;
        public List<string> Geo11 = new List<string>();
        public bool OldGeo11Install;        // the installer removes these itself
        public bool HasRecord;              // akvr_launcher_install.json: installed by the launcher
        public string RecordSource = "", RecordCommit = "", RecordWhen = "";
        public DateTime? InstalledAt;
        public bool Uninstaller;

        public bool Installed => RuntimeFile != null && Native;
        public bool RoomscaleReady => Ual && BmSdkHost && BmSdk && Scripts > 0;
        public bool AnyPart => RuntimeFile != null || Native || BmSdkHost || SettingsIni;
        public bool HasConflict => ForeignXinput != null || ForeignDinput != null || ForeignHooked != null || AkvrVersionDll != null;

        public string Summary
        {
            get
            {
                if (!Installed) return AnyPart ? "partly installed" : "not installed";
                string s = "installed";
                if (!string.IsNullOrEmpty(RecordCommit)) s += " · build " + RecordCommit;
                else if (InstalledAt.HasValue) s += " · " + InstalledAt.Value.ToString("yyyy-MM-dd");
                return s;
            }
        }

        public static ModState Read(GameInfo g)
        {
            var m = new ModState();
            if (g == null) return m;
            string W(string rel) => Path.Combine(g.Win64, rel);

            string dinput = W("dinput8.dll"), hooked = W("dinput8Hooked.dll"), xinput = W("XINPUT9_1_0.dll"), version = W("version.dll");
            var dinputExports = PeExports.Read(dinput);
            var hookedExports = PeExports.Read(hooked);
            m.Ual = dinputExports != null && dinputExports.Contains("IsUltimateASILoader");
            if (hookedExports != null && hookedExports.Contains("akvr_finalize_now")) m.RuntimeFile = "dinput8Hooked.dll";
            else if (dinputExports != null && dinputExports.Contains("akvr_finalize_now")) m.RuntimeFile = "dinput8.dll";
            if (File.Exists(hooked) && m.RuntimeFile != "dinput8Hooked.dll") m.ForeignHooked = "dinput8Hooked.dll";
            if (File.Exists(dinput) && !m.Ual && m.RuntimeFile != "dinput8.dll") m.ForeignDinput = "dinput8.dll";
            if (File.Exists(xinput))
            {
                if (PeExports.Has(xinput, "akn_api_version")) m.Native = true;
                else m.ForeignXinput = "XINPUT9_1_0.dll";
            }
            if (PeExports.Has(version, "akvr_finalize_now")) m.AkvrVersionDll = "version.dll";

            m.OpenVrApi = File.Exists(W("openvr_api.dll"));
            m.Dlss = File.Exists(W(@"akn\nvngx_dlss.dll"));
            m.SettingsIni = File.Exists(W("akvr_settings.ini"));
            m.BmSdkHost = File.Exists(W(@"plugins\BmSDK.Host.asi"));
            m.BmSdk = File.Exists(W(@"sdk\BmSDK.dll"));
            m.ArmAsi = File.Exists(W(@"plugins\AkvrArmRegistration.asi"));
            m.SprintAsi = File.Exists(W(@"plugins\AkvrSprintSteering.asi"));
            m.Uninstaller = File.Exists(W("Uninstall-AKVR.ps1"));
            try { m.Scripts = Directory.Exists(g.ScriptsDir) ? Directory.GetFiles(g.ScriptsDir, "*.cs").Length : 0; } catch { }

            // geo-11 / 3Dmigoto: its d3d11.dll stops the OpenXR runtime from reaching the headset (GEO11_PLAN.md,
            // milestone 4). Old AKVR versions installed it (geo11.dll, dxgi.dll.wrapmode); the installer removes those.
            bool geo = File.Exists(W("geo11.dll")) || File.Exists(W("dxgi.dll.wrapmode")) || File.Exists(W("d3dx.ini"));
            if (geo)
                foreach (var f in new[] { "geo11.dll", "dxgi.dll.wrapmode", "d3d11.dll", "dxgi.dll", "d3dx.ini", "nvapi64.dll" })
                    if (File.Exists(W(f))) m.Geo11.Add(f);
            m.OldGeo11Install = File.Exists(W("geo11.dll")) || File.Exists(W("dxgi.dll.wrapmode"));

            if (m.Installed)
            {
                try
                {
                    string rt = W(m.RuntimeFile);
                    m.InstalledAt = File.GetLastWriteTime(rt);
                }
                catch { }
            }
            string rec = W(AppInfo.InstallRecord);
            if (File.Exists(rec))
            {
                var j = Json.Parse(File.ReadAllText(rec));
                m.HasRecord = j != null;
                m.RecordSource = Json.Str(j, "source") ?? "";
                m.RecordCommit = Json.Str(j, "commit") ?? "";
                m.RecordWhen = Json.Str(j, "installed") ?? "";
            }
            return m;
        }

    }

    /// <summary>
    /// The mod's own settings file, Win64\akvr_settings.ini. The mod rewrites the whole file while the game runs,
    /// so the launcher only edits it while the game is closed, and only the few lines it owns.
    /// </summary>
    internal sealed class ModSettings
    {
        public static readonly string[] DlssNames = { "Off", "DLAA", "Ultra Quality", "Quality", "Balanced", "Performance" };
        public static readonly string[] RenderNames = { "Native stereo", "Alternate-frame (AFW)", "Fast (RECON)", "Mono (testing)" };
        public const float WorldScaleMin = 0.5f, WorldScaleMax = 2.0f, WorldScaleDefault = 0.8929f;

        readonly string _path;
        List<string> _lines = new List<string>();
        public bool Exists { get; private set; }

        public ModSettings(string win64) { _path = Path.Combine(win64, "akvr_settings.ini"); Reload(); }

        public void Reload()
        {
            Exists = File.Exists(_path);
            _lines = Exists ? File.ReadAllLines(_path).ToList() : new List<string>();
        }

        public string Get(string key)
        {
            foreach (var l in _lines)
                if (l.StartsWith(key + "=", StringComparison.Ordinal)) return l.Substring(key.Length + 1);
            return null;
        }

        int GetInt(string key, int def) => int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;

        public void Set(string key, string value)
        {
            for (int i = 0; i < _lines.Count; i++)
                if (_lines[i].StartsWith(key + "=", StringComparison.Ordinal)) { _lines[i] = key + "=" + value; return; }
            _lines.Add(key + "=" + value);
        }

        /// <summary>0 native, 1 AFW, 2 Fast (RECON), 3 mono — the order of the in-game panel's Rendering choice.</summary>
        public int Render
        {
            get
            {
                if (GetInt("monorender", 0) != 0) return 3;
                if ((Get("stereo") ?? "") == "recon") return 2;
                if (GetInt("afw", 0) != 0) return 1;
                return 0;
            }
            set
            {
                Set("monorender", value == 3 ? "1" : "0");
                Set("afw", value == 1 ? "1" : "0");
                Set("stereo", value == 2 ? "recon" : value == 1 ? "afw" : "native");
            }
        }

        public int Dlss { get => Math.Max(0, Math.Min(5, GetInt("dlss", 4))); set => Set("dlss", Math.Max(0, Math.Min(5, value)).ToString(CultureInfo.InvariantCulture)); }

        public float WorldScale
        {
            get => float.TryParse(Get("worldscale"), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : WorldScaleDefault;
            set => Set("worldscale", Math.Max(WorldScaleMin, Math.Min(WorldScaleMax, value)).ToString("0.0000", CultureInfo.InvariantCulture));
        }

        public bool FirstPerson { get => GetInt("first_person", 1) != 0; set => Set("first_person", value ? "1" : "0"); }

        public void Save()
        {
            if (ProcUtil.IsRunning(AppInfo.GameProcess)) throw new InvalidOperationException("The game is running. Its VR settings can be changed in-game, or here once it is closed.");
            if (Exists)
            {
                string bak = _path + ".launcher-bak";
                try { File.Copy(_path, bak, true); } catch { }
            }
            FileUtil.WriteAllTextAtomic(_path, string.Join("\n", _lines) + "\n", new UTF8Encoding(false));
            Log.Info("akvr_settings.ini saved by the launcher (backup: akvr_settings.ini.launcher-bak)");
            Reload();
        }
    }

    /// <summary>Feature switches the mod reads as marker files in the game folder (present = on).</summary>
    internal sealed class MarkerToggle
    {
        public string Rel, Title, Detail;
        public MarkerToggle(string rel, string title, string detail) { Rel = rel; Title = title; Detail = detail; }
        public static readonly MarkerToggle[] All =
        {
            new MarkerToggle("akvr_motion_combat.enabled", "Motion combat", "Strike with your hands: punches, counters and combos from real swings. On in the tested setup."),
            new MarkerToggle(@"akn\cape_stun_preview.enable", "Cape stun gesture", "Sweep an arm to cape-stun nearby enemies. On in the tested setup."),
            new MarkerToggle("akvr_imported_pose_preview.enabled", "Imported reaction clips", "Imported enemy hit reactions (F8 previews them on a thug). On in the tested setup."),
            new MarkerToggle(@"akn\wrist_hologram.enable", "Wrist hologram (in testing)", "Gadget wheel as a hologram on your forearm. Off in the tested setup."),
        };
        public bool IsOn(string win64) => File.Exists(Path.Combine(win64, Rel));
        public void Set(string win64, bool on)
        {
            string p = Path.Combine(win64, Rel);
            if (on)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                if (!File.Exists(p))
                {
                    if (File.Exists(p + ".off")) File.Move(p + ".off", p);
                    else File.WriteAllText(p, "");
                }
            }
            else if (File.Exists(p))
            {
                // Keep the file's contents (some markers carry settings): rename instead of deleting.
                string off = p + ".off";
                if (File.Exists(off)) File.Delete(off);
                File.Move(p, off);
            }
        }
    }
}
