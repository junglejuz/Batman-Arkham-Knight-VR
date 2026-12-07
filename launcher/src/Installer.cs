using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AkvrLauncher
{
    internal enum PackageKind { Folder, Zip, Release, CiBuild }

    /// <summary>Somewhere an AKVR package (the AKVR-ArkhamKnight.zip contents) can come from.</summary>
    internal sealed class PackageRef
    {
        public PackageKind Kind;
        public string Path;          // Folder / Zip
        public string Url;           // Release asset
        public string Tag;           // Release tag
        public string Asset;         // Release asset file name
        public bool ViaGh;           // Release found through the GitHub CLI (private repo): downloaded with it too
        public long RunId;           // CiBuild
        public string Label = "";    // what the user sees
        public string Commit = "";   // short commit, when known
        public long Size;
        public DateTime? When;

        public bool NeedsDownload => Kind == PackageKind.Release || Kind == PackageKind.CiBuild;

        public string Describe()
        {
            string s = Label;
            if (When.HasValue) s += " · " + When.Value.ToString("yyyy-MM-dd HH:mm");
            if (Size > 0) s += " · " + FileUtil.Size(Size);
            return s;
        }
    }

    internal static class Packages
    {
        static readonly string[] Required =
        {
            "Install-AKVR.ps1", "ModLoader.ps1", "dinput8.dll", "XINPUT9_1_0.dll", "openvr_api.dll",
            @"files\nvngx_dlss.dll", @"files\akvr_settings.ini", "AKVR-Launch-VR.bat", "AKVR-Launch-VR-SteamVR.bat",
        };

        /// <summary>Null when the folder is a complete package, else what is missing.</summary>
        public static string Validate(string dir)
        {
            if (dir == null || !Directory.Exists(dir)) return "folder not found";
            var missing = Required.Where(r => !File.Exists(Path.Combine(dir, r))).ToList();
            return missing.Count == 0 ? null : "missing " + string.Join(", ", missing);
        }

        /// <summary>A package folder at or inside dir (a zip extracted by Windows gets an extra folder level).</summary>
        public static string FindPackageDir(string dir, int depth = 3)
        {
            if (dir == null || !Directory.Exists(dir)) return null;
            if (File.Exists(Path.Combine(dir, "Install-AKVR.ps1"))) return dir;
            if (depth == 0) return null;
            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith("vrmod_", StringComparison.OrdinalIgnoreCase)) continue;
                    var f = FindPackageDir(sub, depth - 1);
                    if (f != null) return f;
                }
            }
            catch { }
            return null;
        }

        static string Downloads()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders"))
                {
                    string d = k?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) return d;
                }
            }
            catch { }
            string p = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(p) ? p : null;
        }

        /// <summary>Packages already on this PC: next to the launcher, in Downloads, or extracted before by the launcher.</summary>
        public static List<PackageRef> FindLocal()
        {
            var list = new List<PackageRef>();
            void AddFolder(string dir, string label)
            {
                string pkg = FindPackageDir(dir, 1);
                if (pkg == null || Validate(pkg) != null) return;
                if (list.Any(p => string.Equals(p.Path, pkg, StringComparison.OrdinalIgnoreCase))) return;
                list.Add(new PackageRef { Kind = PackageKind.Folder, Path = pkg, Label = label, When = File.GetLastWriteTime(System.IO.Path.Combine(pkg, "dinput8.dll")), Commit = ReadCommit(pkg) });
            }
            AddFolder(AppInfo.ExeDir, "Package next to the launcher");
            string dl = Downloads();
            if (dl != null)
            {
                try
                {
                    foreach (var z in new DirectoryInfo(dl).GetFiles("AKVR-ArkhamKnight*.zip").OrderByDescending(f => f.LastWriteTime).Take(3))
                        list.Add(new PackageRef { Kind = PackageKind.Zip, Path = z.FullName, Label = "Downloads\\" + z.Name, Size = z.Length, When = z.LastWriteTime });
                    foreach (var d in new DirectoryInfo(dl).GetDirectories("AKVR-ArkhamKnight*").OrderByDescending(f => f.LastWriteTime).Take(3))
                        AddFolder(d.FullName, "Downloads\\" + d.Name);
                }
                catch { }
            }
            try
            {
                foreach (var d in new DirectoryInfo(AppInfo.PackagesDir).GetDirectories().OrderByDescending(f => f.LastWriteTime).Take(2))
                    AddFolder(d.FullName, "Downloaded before: " + d.Name);
            }
            catch { }
            return list;
        }

        static string ReadCommit(string pkg)
        {
            try
            {
                string f = System.IO.Path.Combine(pkg, "akvr_package.json");
                if (File.Exists(f)) return Json.Str(Json.Parse(File.ReadAllText(f)), "commit") ?? "";
            }
            catch { }
            return "";
        }

        // ---- online ---------------------------------------------------------------------------------------

        static HttpWebRequest Request(string url)
        {
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.UserAgent = "AKVR-Launcher/" + AppInfo.Version;
            r.Accept = "application/vnd.github+json";
            r.Timeout = 20000;
            r.ReadWriteTimeout = 60000;
            return r;
        }

        static string GetText(string url)
        {
            using (var resp = (HttpWebResponse)Request(url).GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        /// <summary>
        /// The newest GitHub release of the mod that carries a package zip (pre-releases only for testers). Asked
        /// anonymously first (a public repo); while the repo is private GitHub answers 404 to that, and the GitHub CLI,
        /// when it is installed and signed in to an account with access, is asked instead.
        /// </summary>
        public static async Task<PackageRef> FindReleaseAsync(bool includePrerelease)
        {
            string path = $"repos/{AppInfo.Repo}/releases?per_page=15";
            try
            {
                string json = await Task.Run(() => GetText("https://api.github.com/" + path));
                return PickRelease(json, includePrerelease, false);
            }
            catch (Exception e) { Log.Info("GitHub releases (anonymous): " + e.Message); }

            string gh = GhExe();
            if (gh == null) return null;
            var r = await ProcUtil.RunAsync(gh, "api \"" + path + "\"", timeoutMs: 30000, encoding: Encoding.UTF8);
            if (r.ExitCode != 0) { Log.Warn("GitHub releases (gh): " + (r.Error ?? r.Output.Trim())); return null; }
            try { return PickRelease(r.Output, includePrerelease, true); }
            catch (Exception e) { Log.Warn("GitHub releases (gh): " + e.Message); return null; }
        }

        static PackageRef PickRelease(string json, bool includePrerelease, bool viaGh)
        {
            foreach (var rel in Json.Arr(Json.Parse(json)) ?? new object[0])
            {
                if (Json.Get(rel, "draft") is bool d && d) continue;
                bool pre = Json.Get(rel, "prerelease") is bool p && p;
                if (pre && !includePrerelease) continue;
                foreach (var asset in Json.Arr(Json.Get(rel, "assets")) ?? new object[0])
                {
                    string name = Json.Str(asset, "name") ?? "";
                    if (!Regex.IsMatch(name, @"^AKVR-ArkhamKnight.*\.zip$", RegexOptions.IgnoreCase)) continue;
                    long.TryParse(Json.Str(asset, "size") ?? "0", out long size);
                    DateTime.TryParse(Json.Str(asset, "updated_at") ?? Json.Str(rel, "published_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when);
                    string tag = Json.Str(rel, "tag_name") ?? "";
                    string body = Json.Str(rel, "body") ?? "";
                    var cm = Regex.Match(body, @"\b([0-9a-f]{7,40})\b");
                    return new PackageRef
                    {
                        Kind = PackageKind.Release,
                        Url = Json.Str(asset, "browser_download_url"),
                        Tag = tag, Asset = name, ViaGh = viaGh,
                        Label = (pre ? "Test build " : "Release ") + tag,
                        Size = size,
                        When = when == default ? (DateTime?)null : when.ToLocalTime(),
                        Commit = cm.Success ? cm.Groups[1].Value.Substring(0, 7) : "",
                    };
                }
            }
            return null;
        }

        public static string GhExe()
        {
            string p = ProcUtil.FindOnPath("gh.exe");
            if (p != null) return p;
            foreach (var c in new[] { @"C:\Program Files\GitHub CLI\gh.exe", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\GitHub CLI\gh.exe") })
                if (File.Exists(c)) return c;
            return null;
        }

        /// <summary>
        /// The newest successful CI build of the main branch (developers and testers: needs the GitHub CLI signed in,
        /// because GitHub only hands build artifacts to signed-in accounts).
        /// </summary>
        public static async Task<PackageRef> FindCiBuildAsync()
        {
            string gh = GhExe();
            if (gh == null) return null;
            var r = await ProcUtil.RunAsync(gh, $"run list -R {AppInfo.Repo} -b main -s success -L 5 --json databaseId,headSha,createdAt,event,workflowName", timeoutMs: 30000, encoding: Encoding.UTF8);
            if (r.ExitCode != 0) { Log.Warn("gh run list failed: " + r.Output.Trim()); return null; }
            var runs = Json.Arr(Json.Parse(r.Output));
            foreach (var run in runs ?? new object[0])
            {
                if (!(Json.Str(run, "workflowName") ?? "").StartsWith("Build", StringComparison.OrdinalIgnoreCase)) continue;
                long.TryParse(Json.Str(run, "databaseId"), out long id);
                var a = await ProcUtil.RunAsync(gh, $"api repos/{AppInfo.Repo}/actions/runs/{id}/artifacts", timeoutMs: 30000, encoding: Encoding.UTF8);
                if (a.ExitCode != 0) continue;
                foreach (var art in Json.Arr(Json.Get(Json.Parse(a.Output), "artifacts")) ?? new object[0])
                {
                    if (Json.Str(art, "name") != AppInfo.ArtifactName || (Json.Get(art, "expired") is bool ex && ex)) continue;
                    long.TryParse(Json.Str(art, "size_in_bytes") ?? "0", out long size);
                    DateTime.TryParse(Json.Str(run, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when);
                    string sha = Json.Str(run, "headSha") ?? "";
                    return new PackageRef
                    {
                        Kind = PackageKind.CiBuild, RunId = id, Size = size, When = when.ToLocalTime(),
                        Commit = sha.Length >= 7 ? sha.Substring(0, 7) : sha,
                        Label = "Latest dev build (main " + (sha.Length >= 7 ? sha.Substring(0, 7) : sha) + ")",
                    };
                }
            }
            return null;
        }

        // ---- getting a package folder ----------------------------------------------------------------------

        /// <summary>Downloads / extracts as needed and returns a validated package folder.</summary>
        public static async Task<string> PrepareAsync(PackageRef p, Action<string> say, Action<double> progress, CancellationToken ct)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            switch (p.Kind)
            {
                case PackageKind.Folder:
                {
                    string err = Validate(p.Path);
                    if (err != null) throw new InvalidOperationException("That package is incomplete (" + err + "). Download it again and extract all of it.");
                    return p.Path;
                }
                case PackageKind.Zip:
                    return await ExtractAsync(p.Path, System.IO.Path.Combine(AppInfo.PackagesDir, "zip_" + stamp), say, ct);
                case PackageKind.Release:
                {
                    string dir = System.IO.Path.Combine(AppInfo.PackagesDir, "release_" + stamp);
                    Directory.CreateDirectory(dir);
                    string zip;
                    if (p.ViaGh)
                    {
                        say($"Downloading {p.Label} ({FileUtil.Size(p.Size)}) with the GitHub CLI…");
                        await GhDownloadAsync($"release download \"{p.Tag}\" -R {AppInfo.Repo} -p \"{p.Asset}\" -D \"{dir}\" --clobber", dir, p.Size, say, progress, ct);
                        zip = System.IO.Path.Combine(dir, p.Asset);
                        if (!File.Exists(zip)) throw new InvalidOperationException("The download finished but " + p.Asset + " is not there.");
                    }
                    else
                    {
                        zip = System.IO.Path.Combine(dir, "AKVR-ArkhamKnight.zip");
                        say("Downloading " + p.Label + "…");
                        await DownloadAsync(p.Url, zip, p.Size, progress, ct);
                    }
                    string pkg = await ExtractAsync(zip, System.IO.Path.Combine(dir, "pkg"), say, ct);
                    TryDelete(zip);
                    WriteSource(pkg, p);
                    return pkg;
                }
                case PackageKind.CiBuild:
                {
                    string dir = System.IO.Path.Combine(AppInfo.PackagesDir, "ci_" + p.Commit + "_" + stamp);
                    Directory.CreateDirectory(dir);
                    say($"Downloading {p.Label} ({FileUtil.Size(p.Size)}) with the GitHub CLI…");
                    await GhDownloadAsync($"run download {p.RunId} -R {AppInfo.Repo} -n {AppInfo.ArtifactName} -D \"{dir}\"", dir, p.Size, say, progress, ct);
                    string pkg = FindPackageDir(dir);
                    if (pkg == null)
                    {
                        var inner = Directory.GetFiles(dir, "*.zip", SearchOption.AllDirectories).FirstOrDefault();
                        if (inner == null) throw new InvalidOperationException("The build artifact has no package in it.");
                        pkg = await ExtractAsync(inner, System.IO.Path.Combine(dir, "pkg"), say, ct);
                        TryDelete(inner);
                    }
                    WriteSource(pkg, p);
                    return pkg;
                }
            }
            throw new InvalidOperationException("Unknown package source");
        }

        /// <summary>Runs a GitHub CLI download into dir, reporting progress from the bytes that have landed there.</summary>
        static async Task GhDownloadAsync(string args, string dir, long expected, Action<string> say, Action<double> progress, CancellationToken ct)
        {
            string gh = GhExe() ?? throw new InvalidOperationException("The GitHub CLI (gh) is needed for this download. Install it and sign in (gh auth login), or pick a zip you downloaded.");
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watch = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        long have = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
                        if (expected > 0) progress?.Invoke(Math.Min(0.99, have / (double)expected));
                    }
                    catch { }
                    try { await Task.Delay(500, cts.Token); } catch { }
                }
            });
            var r = await ProcUtil.RunAsync(gh, args, onLine: l => say("  " + l), timeoutMs: 30 * 60 * 1000, encoding: Encoding.UTF8, ct: ct);
            cts.Cancel();
            try { await watch; } catch { }
            ct.ThrowIfCancellationRequested();
            if (r.TimedOut) throw new InvalidOperationException("The download took over 30 minutes and was stopped.");
            if (r.ExitCode != 0) throw new InvalidOperationException("The download failed: " + (r.Error ?? r.Output.Trim()));
            progress?.Invoke(1);
        }

        static void WriteSource(string pkg, PackageRef p)
        {
            try
            {
                var d = new Dictionary<string, object>
                {
                    { "source", p.Kind.ToString() }, { "label", p.Label }, { "commit", p.Commit },
                    { "run_id", p.RunId }, { "url", p.Url ?? "" }, { "downloaded", DateTime.Now.ToString("s") },
                };
                File.WriteAllText(System.IO.Path.Combine(pkg, "akvr_launcher_source.json"), Json.Pretty(d));
            }
            catch { }
        }

        static void TryDelete(string f) { try { File.Delete(f); } catch { } }

        static async Task<string> ExtractAsync(string zip, string dest, Action<string> say, CancellationToken ct)
        {
            say("Extracting " + System.IO.Path.GetFileName(zip) + "…");
            FileUtil.TryDeleteDir(dest);
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, dest), ct);
            string pkg = FindPackageDir(dest);
            string err = pkg == null ? "no Install-AKVR.ps1 inside" : Validate(pkg);
            if (err != null) throw new InvalidOperationException("That zip is not a complete AKVR package (" + err + ").");
            return pkg;
        }

        static async Task DownloadAsync(string url, string file, long expected, Action<double> progress, CancellationToken ct)
        {
            string part = file + ".part";
            var req = Request(url);
            req.Accept = "application/octet-stream";
            req.AllowAutoRedirect = true;
            using (ct.Register(() => { try { req.Abort(); } catch { } }))
            using (var resp = (HttpWebResponse)await req.GetResponseAsync())
            using (var src = resp.GetResponseStream())
            using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write))
            {
                long total = resp.ContentLength > 0 ? resp.ContentLength : expected;
                var buf = new byte[1 << 16];
                long have = 0;
                int n;
                while ((n = await src.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                {
                    await dst.WriteAsync(buf, 0, n, ct);
                    have += n;
                    if (total > 0) progress?.Invoke(have / (double)total);
                }
            }
            if (File.Exists(file)) File.Delete(file);
            File.Move(part, file);
        }

        /// <summary>Removes old extracted packages, keeping the newest two.</summary>
        public static void Cleanup()
        {
            try
            {
                foreach (var d in new DirectoryInfo(AppInfo.PackagesDir).GetDirectories().OrderByDescending(f => f.CreationTime).Skip(2))
                    FileUtil.TryDeleteDir(d.FullName);
            }
            catch { }
        }
    }

    internal static class ModInstaller
    {
        static string PowerShellExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");

        static Encoding ConsoleEncoding()
        {
            try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
            catch { return Encoding.Default; }
        }

        /// <summary>Runs the package's own Install-AKVR.ps1 (the same installer the .bat runs), unattended.</summary>
        public static async Task<bool> InstallAsync(string pkg, PackageRef source, GameInfo game, Action<string> say, CancellationToken ct)
        {
            if (ProcUtil.IsRunning(AppInfo.GameProcess)) throw new InvalidOperationException("The game is running. Close it first.");
            string ps1 = Path.Combine(pkg, "Install-AKVR.ps1");
            say("Running Install-AKVR.ps1 from " + pkg);
            Log.Info("install: " + ps1 + " -> " + game.Win64);
            var r = await ProcUtil.RunAsync(PowerShellExe,
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{ps1}\" -GameDir \"{game.Win64}\" -Yes",
                workDir: pkg, onLine: l => { Log.Info("  installer: " + l); say(l); }, timeoutMs: 20 * 60 * 1000, encoding: ConsoleEncoding(), ct: ct);
            if (r.Error != null) { say("Could not run PowerShell: " + r.Error); return false; }
            if (r.TimedOut) { say("The installer took too long and was stopped."); return false; }
            if (r.ExitCode != 0) { say($"The installer stopped (exit code {r.ExitCode}). Its last lines are above."); return false; }

            var mod = ModState.Read(game);
            if (!mod.Installed) { say("The installer finished, but the mod's files are not where they should be."); return false; }

            // What was installed, for the status line and for reports.
            string commit = source?.Commit ?? "";
            string label = source?.Label ?? Path.GetFileName(pkg);
            try
            {
                string srcFile = Path.Combine(pkg, "akvr_launcher_source.json");
                if (File.Exists(srcFile))
                {
                    var j = Json.Parse(File.ReadAllText(srcFile));
                    if (string.IsNullOrEmpty(commit)) commit = Json.Str(j, "commit") ?? "";
                    label = Json.Str(j, "label") ?? label;
                }
                var rec = new Dictionary<string, object>
                {
                    { "source", label }, { "commit", commit }, { "package", pkg },
                    { "installed", DateTime.Now.ToString("s") }, { "launcher", AppInfo.Version },
                };
                File.WriteAllText(Path.Combine(game.Win64, AppInfo.InstallRecord), Json.Pretty(rec));
                // The tested settings, kept for "Reset to tested settings" on the Settings page.
                File.Copy(Path.Combine(pkg, @"files\akvr_settings.ini"), Path.Combine(AppInfo.DataDir, "tested_akvr_settings.ini"), true);
            }
            catch (Exception e) { Log.Warn("install record not written: " + e.Message); }

            LauncherSetup.Apply(game, say);
            Prefs.Set(Prefs.GameDir, game.Win64);
            Prefs.Set("fresh_install", DateTime.Now.ToString("s"));
            return true;
        }

        public static async Task<bool> UninstallAsync(GameInfo game, Action<string> say, CancellationToken ct)
        {
            if (ProcUtil.IsRunning(AppInfo.GameProcess)) throw new InvalidOperationException("The game is running. Close it first.");
            string ps1 = Path.Combine(game.Win64, "Uninstall-AKVR.ps1");
            if (!File.Exists(ps1)) { say("Uninstall-AKVR.ps1 is not in the game folder. Reinstall first, then uninstall."); return false; }
            var r = await ProcUtil.RunAsync(PowerShellExe,
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{ps1}\" -GameDir \"{game.Win64}\" -Yes",
                workDir: game.Win64, onLine: l => { Log.Info("  uninstaller: " + l); say(l); }, timeoutMs: 10 * 60 * 1000, encoding: ConsoleEncoding(), ct: ct);
            if (r.ExitCode != 0) { say($"The uninstaller stopped (exit code {r.ExitCode})."); return false; }
            LauncherSetup.Remove(game, say);
            LauncherSetup.DeleteSelfOnExit(game);
            return true;
        }
    }

    /// <summary>Puts the launcher in the game folder and points the VR shortcuts at it.</summary>
    internal static class LauncherSetup
    {
        public static string InstalledExe(GameInfo g) => Path.Combine(g.Win64, AppInfo.ExeName);

        public static void Apply(GameInfo game, Action<string> say)
        {
            string target = InstalledExe(game);
            try
            {
                if (!string.Equals(Path.GetFullPath(AppInfo.ExePath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)
                    && !KeepInstalledCopy(target))
                {
                    if (File.Exists(target))
                    {
                        string old = target + ".old";
                        try { if (File.Exists(old)) File.Delete(old); } catch { }
                        try { File.Move(target, old); } catch { }   // a running copy can be renamed, not overwritten
                    }
                    File.Copy(AppInfo.ExePath, target, true);
                    say("Launcher copied into the game folder (" + AppInfo.ExeName + ")");
                }
            }
            catch (Exception e)
            {
                say("Could not copy the launcher into the game folder: " + e.Message);
                target = AppInfo.ExePath;   // shortcuts then point at this copy
            }

            int made = 0;
            foreach (var place in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
            {
                if (string.IsNullOrEmpty(place)) continue;
                try
                {
                    Shortcut.Create(Path.Combine(place, AppInfo.ShortcutPlay + ".lnk"), target, "--play", game.Win64,
                        Path.Combine(game.Win64, AppInfo.GameExe) + ",0", "Play Batman: Arkham Knight in VR (checks your setup, then starts the game)");
                    Shortcut.Create(Path.Combine(place, AppInfo.ShortcutPlaySteamVr + ".lnk"), target, "--play --runtime steamvr", game.Win64,
                        Path.Combine(game.Win64, AppInfo.GameExe) + ",0", "Play Batman: Arkham Knight in VR through SteamVR");
                    Shortcut.Create(Path.Combine(place, AppInfo.ShortcutLauncher + ".lnk"), target, "", game.Win64,
                        target + ",0", "AKVR launcher: settings, logs, install and repair");
                    made++;
                }
                catch (Exception e) { say("Could not make shortcuts in " + place + ": " + e.Message); }
            }
            if (made > 0) say("Shortcuts ready: \"" + AppInfo.ShortcutPlay + "\" and \"" + AppInfo.ShortcutLauncher + "\" on your desktop and in the Start menu");
            // A direct shortcut made earlier now points at this copy too.
            if (DirectExists()) { try { CreateDirect(game); } catch (Exception e) { Log.Warn("direct shortcut not updated: " + e.Message); } }
        }

        static string[] ShortcutPlaces() => new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs) }
            .Where(p => !string.IsNullOrEmpty(p)).ToArray();

        /// <summary>Is the direct shortcut ("Batman Arkham Knight (VR, Direct)") on the desktop?</summary>
        public static bool DirectExists()
        {
            try { return File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppInfo.ShortcutDirect + ".lnk")); }
            catch { return false; }
        }

        /// <summary>
        /// Makes the direct shortcut on the desktop and in the Start menu: AKVR-Launcher.exe --direct, which starts the game
        /// in VR with no launcher window, using the launcher's saved settings. Points at the copy in the game folder when
        /// there is one (it survives this copy being moved or deleted), otherwise at this exe.
        /// </summary>
        public static void CreateDirect(GameInfo game)
        {
            string target = game != null && File.Exists(InstalledExe(game)) ? InstalledExe(game) : AppInfo.ExePath;
            string workDir = game?.Win64 ?? Path.GetDirectoryName(target);
            string icon = game != null && File.Exists(game.Exe) ? game.Exe + ",0" : target + ",0";
            foreach (var place in ShortcutPlaces())
                Shortcut.Create(Path.Combine(place, AppInfo.ShortcutDirect + ".lnk"), target, "--direct", workDir, icon,
                    "Straight into Batman: Arkham Knight in VR with your launcher settings (the launcher opens only if something needs fixing)");
            Log.Info("direct shortcut made: " + target + " --direct");
        }

        public static void RemoveDirect()
        {
            foreach (var place in ShortcutPlaces())
                try { File.Delete(Path.Combine(place, AppInfo.ShortcutDirect + ".lnk")); } catch { }
            Log.Info("direct shortcut removed");
        }

        /// <summary>
        /// The package's installer has just put its own launcher in the game folder. Keep that copy when it is this
        /// one byte for byte or a newer version; replace it when this launcher is newer (or a different build of the
        /// same version, i.e. the one the player is using).
        /// </summary>
        static bool KeepInstalledCopy(string target)
        {
            try
            {
                if (!File.Exists(target)) return false;
                var a = new FileInfo(target);
                var b = new FileInfo(AppInfo.ExePath);
                if (a.Length == b.Length && File.ReadAllBytes(target).SequenceEqual(File.ReadAllBytes(AppInfo.ExePath))) return true;
                var installed = new Version(FileVersionInfo.GetVersionInfo(target).FileVersion ?? "0.0");
                return installed > new Version(AppInfo.Version);
            }
            catch { return false; }
        }

        /// <summary>After an uninstall started from the copy in the game folder: delete it once this process has exited.</summary>
        public static void DeleteSelfOnExit(GameInfo game)
        {
            if (!string.Equals(Path.GetFullPath(AppInfo.ExePath), Path.GetFullPath(InstalledExe(game)), StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                int pid = Process.GetCurrentProcess().Id;
                string exe = AppInfo.ExePath;
                // Waits for this process to end (up to ~60 s), then deletes the exe and any .old copy.
                string ps = $"$p = Get-Process -Id {pid} -ErrorAction SilentlyContinue; if ($p) {{ [void]$p.WaitForExit(60000) }}; " +
                            $"Start-Sleep -Milliseconds 500; Remove-Item -LiteralPath '{exe.Replace("'", "''")}', '{(exe + ".old").Replace("'", "''")}' -Force -ErrorAction SilentlyContinue";
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
                    "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + ps.Replace("\"", "\\\"") + "\"")
                    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() });
                Log.Info("The launcher in the game folder deletes itself when it closes.");
            }
            catch (Exception e) { Log.Warn("self-delete not scheduled: " + e.Message); }
        }

        public static void Remove(GameInfo game, Action<string> say)
        {
            foreach (var place in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
                foreach (var name in new[] { AppInfo.ShortcutPlay, AppInfo.ShortcutPlaySteamVr, AppInfo.ShortcutLauncher, AppInfo.ShortcutDirect })
                {
                    try { File.Delete(Path.Combine(place, name + ".lnk")); } catch { }
                }
            try { File.Delete(Path.Combine(game.Win64, AppInfo.InstallRecord)); } catch { }
            // The copy in the game folder (an older package's uninstaller leaves it); this one, if it is that copy,
            // goes when it closes (DeleteSelfOnExit).
            string installed = InstalledExe(game);
            if (!string.Equals(Path.GetFullPath(AppInfo.ExePath), Path.GetFullPath(installed), StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(installed)) File.Delete(installed); } catch (Exception e) { Log.Warn("launcher copy not removed: " + e.Message); }
                try { if (File.Exists(installed + ".old")) File.Delete(installed + ".old"); } catch { }
            }
            say("Launcher shortcuts removed");
        }

        /// <summary>Do the desktop shortcuts start this launcher? (false also when they still run the old .bat files)</summary>
        public static bool ShortcutsOk(GameInfo game)
        {
            try
            {
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppInfo.ShortcutPlay + ".lnk");
                if (!File.Exists(lnk)) return false;
                string t = Shortcut.Target(lnk);
                return t != null && t.EndsWith(AppInfo.ExeName, StringComparison.OrdinalIgnoreCase) && File.Exists(t);
            }
            catch { return false; }
        }
    }

    internal static class Shortcut
    {
        public static void Create(string lnk, string target, string args, string workDir, string icon, string description)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(t);
            try
            {
                dynamic s = shell.CreateShortcut(lnk);
                s.TargetPath = target;
                s.Arguments = args;
                s.WorkingDirectory = workDir;
                s.IconLocation = icon;
                s.Description = description;
                s.WindowStyle = 1;
                s.Save();
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(s);
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }

        public static string Target(string lnk)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(t);
            try
            {
                dynamic s = shell.CreateShortcut(lnk);
                string target = s.TargetPath;
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(s);
                return target;
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
    }

    /// <summary>A copy of the launcher replaced while it was running is left as .old; remove it next time.</summary>
    internal static class SelfUpdate
    {
        public static void CleanupOldCopy()
        {
            try
            {
                string old = AppInfo.ExePath + ".old";
                if (File.Exists(old)) File.Delete(old);
            }
            catch { }
        }
    }
}
