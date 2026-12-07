using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace AkvrLauncher
{
    internal enum CheckState { Ok, Info, Warn, Fail, Busy }

    internal enum FixAction { None, LocateGame, Install, Repair, StartSteam, StartVrApp, GetVcRuntime, GameRuntimes, CheckHeadset, CloseGame, MoveGeo11, OpenGameFolder, PickRuntime, FixShortcuts }

    internal sealed class Check
    {
        public string Id, Title, Detail;
        public CheckState State;
        public bool Blocks;            // Play cannot start while this fails
        public FixAction Fix;
        public string FixText;
    }

    /// <summary>Everything the launcher knows about this PC at one moment. Built off the UI thread.</summary>
    internal sealed class EnvSnapshot
    {
        public GameInfo Game;
        public ModState Mod = new ModState();
        public bool SteamInstalled, SteamRunning, SteamSignedIn;
        public XrRuntime Runtime;              // the one Play will use
        public List<XrRuntime> Runtimes = new List<XrRuntime>();
        public bool? VrAppRunning;
        public Version Vc;
        public List<string> GameRuntimesMissing = new List<string>();
        public bool GameRunning;
        public bool ShortcutsOk;
        public DateTime Taken = DateTime.Now;

        public static EnvSnapshot Take(string gameArg, string runtimePref)
        {
            var e = new EnvSnapshot();
            e.Game = GameLocator.Find(gameArg);
            e.Mod = ModState.Read(e.Game);
            e.SteamInstalled = Steam.Exe != null;
            e.SteamRunning = Steam.Running;
            e.SteamSignedIn = e.SteamRunning && Steam.SignedIn;
            e.Runtimes = VrRuntimes.All();
            e.Runtime = VrRuntimes.Resolve(runtimePref);
            e.VrAppRunning = VrRuntimes.AppRunning(e.Runtime);
            e.Vc = SystemInfo.VcRuntime();
            e.GameRuntimesMissing = SystemInfo.GameRuntimesMissing(e.Game);
            e.GameRunning = ProcUtil.IsRunning(AppInfo.GameProcess);
            e.ShortcutsOk = e.Game != null && e.Mod.Installed && LauncherSetup.ShortcutsOk(e.Game);
            return e;
        }

        public List<Check> Checks(ProbeResult lastProbe)
        {
            var list = new List<Check>();

            // 1. the game
            if (Game == null)
                list.Add(new Check { Id = "game", Title = "Batman: Arkham Knight", State = CheckState.Fail, Blocks = true, Fix = FixAction.LocateGame, FixText = "Locate…",
                    Detail = "Not found in your Steam libraries. Point the launcher at the game's folder." });
            else
                list.Add(new Check { Id = "game", Title = "Batman: Arkham Knight", State = CheckState.Ok,
                    Detail = Game.Root + (string.IsNullOrEmpty(Game.BuildId) ? "" : "  ·  Steam build " + Game.BuildId), Fix = FixAction.OpenGameFolder, FixText = "Open" });

            // 2. the mod
            if (Game != null)
            {
                if (Mod.HasConflict)
                {
                    string who = Mod.ForeignXinput ?? Mod.ForeignHooked ?? Mod.ForeignDinput ?? Mod.AkvrVersionDll;
                    string why = Mod.AkvrVersionDll != null ? "An old AKVR version.dll is installed. Remove it from the game folder, then install."
                        : who + " in the game folder belongs to another mod. AKVR needs that file name; move the other mod out first.";
                    list.Add(new Check { Id = "mod", Title = "AKVR mod", State = CheckState.Fail, Blocks = true, Detail = why, Fix = FixAction.OpenGameFolder, FixText = "Show files" });
                }
                else if (!Mod.Installed)
                    list.Add(new Check { Id = "mod", Title = "AKVR mod", State = CheckState.Fail, Blocks = true,
                        Detail = Mod.AnyPart ? "Partly installed: some of the mod's files are missing." : "Not installed yet.",
                        Fix = FixAction.Install, FixText = Mod.AnyPart ? "Repair" : "Install" });
                else
                {
                    var missing = new List<string>();
                    if (!Mod.Dlss) missing.Add("DLSS");
                    if (!Mod.SettingsIni) missing.Add("VR settings");
                    if (!Mod.OpenVrApi) missing.Add("openvr_api.dll");
                    list.Add(new Check { Id = "mod", Title = "AKVR mod", State = missing.Count == 0 ? CheckState.Ok : CheckState.Warn,
                        Detail = (missing.Count == 0 ? Mod.Summary : "Missing " + string.Join(", ", missing) + ". Repair puts them back.") + (Mod.HasRecord && !string.IsNullOrEmpty(Mod.RecordSource) ? "  ·  " + Mod.RecordSource : ""),
                        Fix = FixAction.Repair, FixText = missing.Count == 0 ? "Update" : "Repair" });

                    list.Add(new Check { Id = "hands", Title = "VR hands & motion combat", State = Mod.RoomscaleReady ? CheckState.Ok : CheckState.Warn,
                        Detail = Mod.RoomscaleReady ? $"BmSDK ready · {Mod.Scripts} scripts" + (Mod.ArmAsi ? " · arm registration" : "")
                            : !Mod.Ual ? "Ultimate ASI Loader is missing, so the hands, holsters and combat scripts will not load. Repair installs it."
                            : !(Mod.BmSdkHost && Mod.BmSdk) ? "BmSDK is missing, so the hands and combat scripts will not load. Repair installs it."
                            : "The Roomscale scripts are missing. Repair installs them.",
                        Fix = Mod.RoomscaleReady ? FixAction.None : FixAction.Repair, FixText = "Repair" });
                }

                if (Mod.Geo11.Count > 0)
                    list.Add(new Check { Id = "geo11", Title = "Old 3D fix (geo-11)", State = CheckState.Fail, Blocks = true,
                        Detail = "Found " + string.Join(", ", Mod.Geo11) + ". geo-11 stops the game from reaching the headset." +
                                 (Mod.OldGeo11Install ? " Repair removes it." : " Move these files out of the game folder."),
                        Fix = Mod.OldGeo11Install ? FixAction.Repair : FixAction.MoveGeo11, FixText = Mod.OldGeo11Install ? "Repair" : "Move aside" });
            }

            // 3. system
            if (Vc == null || Vc < SystemInfo.VcMinimum)
                list.Add(new Check { Id = "vc", Title = "Microsoft C++ runtime", State = CheckState.Fail, Blocks = true, Fix = FixAction.GetVcRuntime, FixText = "Get it",
                    Detail = (Vc == null ? "Not installed." : "Version " + Vc + " is too old.") + " The mod needs 14.40 or newer (the Visual C++ 2015–2022 x64 redistributable)." });
            else
                list.Add(new Check { Id = "vc", Title = "Microsoft C++ runtime", State = CheckState.Ok, Detail = "Version " + Vc });

            if (Game != null)
            {
                if (GameRuntimesMissing.Count > 0)
                    list.Add(new Check { Id = "gameruntimes", Title = "The game's runtimes", State = CheckState.Fail, Blocks = true, Fix = FixAction.GameRuntimes, FixText = "Install",
                        Detail = string.Join(" and ", GameRuntimesMissing) + (GameRuntimesMissing.Count > 1 ? " are" : " is") +
                                 " missing. Steam installs them the first time the game starts from Steam; without them it cannot start." });
                else
                    list.Add(new Check { Id = "gameruntimes", Title = "The game's runtimes", State = CheckState.Ok, Detail = "Visual C++ 2010 · DirectX (June 2010)" });
            }

            if (!SteamInstalled)
                list.Add(new Check { Id = "steam", Title = "Steam", State = CheckState.Fail, Blocks = true, Detail = "Steam is not installed. The game needs it." });
            else if (SteamRunning && SteamSignedIn)
                list.Add(new Check { Id = "steam", Title = "Steam", State = CheckState.Ok, Detail = "Running and signed in" });
            else
                list.Add(new Check { Id = "steam", Title = "Steam", State = Prefs.Flag(Prefs.StartSteam) ? CheckState.Info : CheckState.Warn,
                    Detail = (SteamRunning ? "Running, not signed in yet." : "Not running.") + (Prefs.Flag(Prefs.StartSteam) ? " Play starts it and waits for it." : " Start Steam before playing."),
                    Fix = FixAction.StartSteam, FixText = "Start" });

            // 4. VR
            if (Runtime == null)
            {
                bool wantedOther = !string.Equals(Prefs.Get(Prefs.Runtime), "active", StringComparison.OrdinalIgnoreCase);
                list.Add(new Check { Id = "runtime", Title = "VR runtime (OpenXR)", State = CheckState.Fail, Blocks = true,
                    Detail = wantedOther ? "The runtime picked below is not installed any more. Pick another."
                        : "No OpenXR runtime is set up. Install Virtual Desktop (Streamer), SteamVR or the Meta Quest Link app and make it the active OpenXR runtime.",
                    Fix = FixAction.PickRuntime, FixText = "Choose" });
            }
            else if (!Runtime.Exists)
                list.Add(new Check { Id = "runtime", Title = "VR runtime (OpenXR)", State = CheckState.Fail, Blocks = true,
                    Detail = Runtime.Display + " is registered but its files are missing (" + Runtime.Json + "). Reinstall it or pick another.", Fix = FixAction.PickRuntime, FixText = "Choose" });
            else
            {
                string d = Runtime.Display + (Runtime.IsSystemActive ? " (Windows' active runtime)" : " (just for this game)");
                if (VrAppRunning == false)
                    list.Add(new Check { Id = "runtime", Title = "VR runtime (OpenXR)", State = Runtime.Kind == XrKind.SteamVR ? CheckState.Info : CheckState.Warn,
                        Detail = d + ". " + VrRuntimes.AppName(Runtime) + " is not running" + (Runtime.Kind == XrKind.SteamVR ? "; it starts with the game." : (Runtime.Kind == XrKind.VirtualDesktop && Prefs.Flag(Prefs.StartVrApp) ? "; Play starts it." : ".")),
                        Fix = Runtime.Kind == XrKind.Oculus ? FixAction.None : FixAction.StartVrApp, FixText = "Start" });
                else
                    list.Add(new Check { Id = "runtime", Title = "VR runtime (OpenXR)", State = CheckState.Ok, Detail = d });

                if (!Prefs.Flag(Prefs.HeadsetCheck))
                    list.Add(new Check { Id = "headset", Title = "Headset", State = CheckState.Info, Detail = "Not checked (turned off in Settings).", Fix = FixAction.CheckHeadset, FixText = "Check now" });
                else if (lastProbe == null)
                    list.Add(new Check { Id = "headset", Title = "Headset", State = CheckState.Info, Detail = "Checked when you press Play.", Fix = FixAction.CheckHeadset, FixText = "Check now" });
                else
                    list.Add(new Check
                    {
                        Id = "headset", Title = "Headset",
                        State = lastProbe.Outcome == ProbeOutcome.Ready ? CheckState.Ok : lastProbe.Outcome == ProbeOutcome.NoHeadset ? CheckState.Warn : CheckState.Warn,
                        Detail = lastProbe.Outcome == ProbeOutcome.Ready ? lastProbe.Summary + (string.IsNullOrEmpty(lastProbe.RuntimeName) ? "" : "  ·  " + lastProbe.RuntimeName)
                            : lastProbe.Outcome == ProbeOutcome.NoHeadset ? HeadsetHint(Runtime) : "Could not ask the runtime: " + lastProbe.Summary + ".",
                        Fix = FixAction.CheckHeadset, FixText = "Check again",
                    });
            }

            // 5. shortcuts (after an install made by the old .bat installer they still start the .bat)
            if (Game != null && Mod.Installed && !ShortcutsOk)
                list.Add(new Check { Id = "shortcuts", Title = "Desktop shortcut", State = CheckState.Info,
                    Detail = "\"" + AppInfo.ShortcutPlay + "\" does not start this launcher yet.", Fix = FixAction.FixShortcuts, FixText = "Set up" });

            if (GameRunning)
                list.Add(new Check { Id = "running", Title = "Game already running", State = CheckState.Warn, Blocks = true,
                    Detail = "BatmanAK.exe is running. Close it first, or end it from here.", Fix = FixAction.CloseGame, FixText = "End it" });

            return list;
        }

        public static string HeadsetHint(XrRuntime rt)
        {
            switch (rt?.Kind)
            {
                case XrKind.VirtualDesktop: return "No headset connected to Virtual Desktop. Put the headset on and connect to your PC in the Virtual Desktop app.";
                case XrKind.SteamVR: return "SteamVR sees no headset. Connect it (Link / Air Link / Steam Link / cable) and wait until SteamVR shows it.";
                case XrKind.Oculus: return "No headset on Quest Link. Connect with Link or Air Link from the headset.";
                default: return "The VR runtime sees no headset. Connect it and try again.";
            }
        }
    }
}
