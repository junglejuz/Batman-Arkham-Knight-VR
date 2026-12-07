using System;
using System.IO;
using System.Reflection;
using System.Runtime.Versioning;

[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyTitle("AKVR Launcher")]
[assembly: AssemblyDescription("Launcher for Batman: Arkham Knight VR (AKVR)")]
[assembly: AssemblyProduct("Batman Arkham Knight VR")]
[assembly: AssemblyVersion(AkvrLauncher.AppInfo.Version)]
[assembly: AssemblyFileVersion(AkvrLauncher.AppInfo.Version)]
[assembly: AssemblyInformationalVersion(AkvrLauncher.AppInfo.Version + "-" + AkvrLauncher.BuildStamp.Commit)]

namespace AkvrLauncher
{
    internal static class AppInfo
    {
        public const string Version = "0.1.0.0";
        public const string Channel = "test";   // "test" while the mod is in testing; the Tools page is on by default
        public static string VersionText => "v" + Version.Substring(0, Version.LastIndexOf('.')) + " " + Channel + (BuildStamp.Commit == "dev" ? "" : " (" + BuildStamp.Commit + ")");

        public const string ExeName = "AKVR-Launcher.exe";
        public const string Repo = "andyalpa/Batman-Arkham-Knight-VR";
        public const string ArtifactName = "AKVR-ArkhamKnight";
        public const string SteamAppId = "208650";
        public const string GameExe = "BatmanAK.exe";
        public const string GameProcess = "BatmanAK";
        public const string VrArgs = "-akvr -akn -aknstereo";       // exactly as install\AKVR-Launch-VR.bat
        public const string InstallRecord = "akvr_launcher_install.json";

        public const string ShortcutPlay = "Batman Arkham Knight (VR)";
        public const string ShortcutPlaySteamVr = "Batman Arkham Knight (VR, SteamVR)";
        public const string ShortcutLauncher = "Batman Arkham Knight VR Launcher";
        public const string ShortcutDirect = "Batman Arkham Knight (VR, Direct)";   // --direct: no launcher window

        public static string ExePath => Assembly.GetExecutingAssembly().Location;
        public static string ExeDir => Path.GetDirectoryName(ExePath);

        /// <summary>%LOCALAPPDATA%\AKVR-Launcher: settings, logs, downloads, reports. Never inside the game folder.</summary>
        public static string DataDir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AKVR-Launcher");
                Directory.CreateDirectory(d);
                return d;
            }
        }
        public static string LogsDir => Sub("logs");
        public static string ReportsDir => Sub("reports");
        public static string PackagesDir => Sub("packages");
        public static string SettingsFile => Path.Combine(DataDir, "launcher.ini");

        static string Sub(string name)
        {
            string d = Path.Combine(DataDir, name);
            Directory.CreateDirectory(d);
            return d;
        }
    }
}
