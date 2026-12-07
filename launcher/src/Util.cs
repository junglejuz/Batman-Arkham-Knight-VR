using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AkvrLauncher
{
    /// <summary>The launcher's own preferences (launcher.ini, key=value). Never the mod's akvr_settings.ini.</summary>
    internal static class Prefs
    {
        static readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly object Gate = new object();
        static bool _loaded;

        // Keys and their defaults.
        public const string GameDir = "game_dir";               // the Binaries\Win64 folder
        public const string Runtime = "runtime";                // "active" | "steamvr" | full path of a runtime .json
        public const string AutoRetry = "auto_retry";           // relaunch once if the game crashes during startup
        public const string HeadsetCheck = "headset_check";     // ask the OpenXR runtime for the headset before launching
        public const string StartSteam = "start_steam";         // start Steam if it is not running
        public const string StartVrApp = "start_vr_app";        // start Virtual Desktop Streamer / SteamVR if needed
        public const string WhilePlaying = "while_playing";     // "minimize" | "stay" | "close"
        public const string CloseAfterPlay = "close_after";     // the Play shortcut closes the launcher after a clean exit
        public const string DevTools = "dev_tools";             // show the Tools page
        public const string IkCheck = "ik_check";               // after a session, say if arm IK never started
        public const string LastReport = "last_report";

        static readonly Dictionary<string, string> Defaults = new Dictionary<string, string>
        {
            { Runtime, "active" }, { AutoRetry, "1" }, { HeadsetCheck, "1" }, { StartSteam, "1" }, { StartVrApp, "1" },
            { WhilePlaying, "minimize" }, { CloseAfterPlay, "1" }, { DevTools, AppInfo.Channel == "test" ? "1" : "0" }, { IkCheck, "1" },
        };

        static void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(AppInfo.SettingsFile)) return;
                foreach (var raw in File.ReadAllLines(AppInfo.SettingsFile, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0 || raw.TrimStart().StartsWith(";") || raw.TrimStart().StartsWith("#")) continue;
                    Values[raw.Substring(0, eq).Trim()] = raw.Substring(eq + 1).Trim();
                }
            }
            catch (Exception e) { Log.Warn("launcher.ini unreadable: " + e.Message); }
        }

        public static string Get(string key)
        {
            lock (Gate)
            {
                Load();
                if (Values.TryGetValue(key, out var v)) return v;
                return Defaults.TryGetValue(key, out var d) ? d : "";
            }
        }

        public static bool Flag(string key) => Get(key) == "1";

        public static void Set(string key, string value)
        {
            lock (Gate)
            {
                Load();
                Values[key] = value ?? "";
                try
                {
                    var sb = new StringBuilder("; AKVR Launcher settings. Safe to delete: the launcher starts over with its defaults.\r\n");
                    foreach (var kv in Values.OrderBy(k => k.Key)) sb.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
                    FileUtil.WriteAllTextAtomic(AppInfo.SettingsFile, sb.ToString());
                }
                catch (Exception e) { Log.Warn("launcher.ini not saved: " + e.Message); }
            }
        }

        public static void SetFlag(string key, bool on) => Set(key, on ? "1" : "0");
    }

    internal static class Json
    {
        static JavaScriptSerializer S() => new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024, RecursionLimit = 64 };
        public static object Parse(string text) { try { return S().DeserializeObject(text); } catch { return null; } }
        public static string Write(object o) => S().Serialize(o);

        public static Dictionary<string, object> Obj(object o) => o as Dictionary<string, object>;
        public static object[] Arr(object o) => o as object[];
        public static string Str(object o, string key) => Obj(o) != null && Obj(o).TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        public static object Get(object o, string key) => Obj(o) != null && Obj(o).TryGetValue(key, out var v) ? v : null;

        /// <summary>Indented JSON for files people read (reports, records).</summary>
        public static string Pretty(object o)
        {
            var sb = new StringBuilder();
            Pretty(o, sb, 0);
            return sb.ToString();
        }

        static void Pretty(object o, StringBuilder sb, int depth)
        {
            string pad = new string(' ', depth * 2), pad2 = new string(' ', (depth + 1) * 2);
            if (o is IDictionary<string, object> d)
            {
                if (d.Count == 0) { sb.Append("{}"); return; }
                sb.Append("{\n");
                int i = 0;
                foreach (var kv in d)
                {
                    sb.Append(pad2).Append(Write(kv.Key)).Append(": ");
                    Pretty(kv.Value, sb, depth + 1);
                    sb.Append(++i < d.Count ? ",\n" : "\n");
                }
                sb.Append(pad).Append('}');
            }
            else if (o is System.Collections.IEnumerable e && !(o is string))
            {
                var items = e.Cast<object>().ToList();
                if (items.Count == 0) { sb.Append("[]"); return; }
                sb.Append("[\n");
                for (int i = 0; i < items.Count; i++)
                {
                    sb.Append(pad2);
                    Pretty(items[i], sb, depth + 1);
                    sb.Append(i + 1 < items.Count ? ",\n" : "\n");
                }
                sb.Append(pad).Append(']');
            }
            else sb.Append(Write(o));
        }
    }

    internal static class FileUtil
    {
        public static void WriteAllTextAtomic(string path, string text, Encoding enc = null)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, enc ?? new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        /// <summary>Reads a file another process is writing (the game keeps its logs open).</summary>
        public static string ReadShared(string path, long maxBytes = long.MaxValue)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, fs.Length - maxBytes);
                fs.Position = start;
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    string s = sr.ReadToEnd();
                    if (start > 0)
                    {
                        int nl = s.IndexOf('\n');
                        if (nl >= 0 && nl < 4096) s = s.Substring(nl + 1);
                        s = $"[... first {start / 1024} KB not shown ...]\n" + s;
                    }
                    return s;
                }
            }
        }

        public static bool TryReadShared(string path, out string text, long maxBytes = long.MaxValue)
        {
            try { text = ReadShared(path, maxBytes); return true; }
            catch { text = null; return false; }
        }

        /// <summary>Copies a file that may be open elsewhere; big files keep only their last maxBytes.</summary>
        public static bool CopyShared(string src, string dst, long maxBytes = 8L << 20)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                using (var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var o = new FileStream(dst, FileMode.Create, FileAccess.Write))
                {
                    if (fs.Length > maxBytes)
                    {
                        fs.Position = fs.Length - maxBytes;
                        var note = Encoding.UTF8.GetBytes($"[AKVR Launcher: file was {fs.Length / 1024} KB, only the last {maxBytes / 1024} KB kept]\r\n");
                        o.Write(note, 0, note.Length);
                    }
                    fs.CopyTo(o);
                }
                try { File.SetLastWriteTime(dst, File.GetLastWriteTime(src)); } catch { }
                return true;
            }
            catch { return false; }
        }

        public static string Size(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1073741824.0).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
        }

        public static void OpenFolder(string path)
        {
            try
            {
                if (File.Exists(path)) Process.Start("explorer.exe", "/select,\"" + path + "\"");
                else if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
            }
            catch (Exception e) { Log.Warn("open folder failed: " + e.Message); }
        }

        public static void OpenFile(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch
            {
                try { Process.Start("notepad.exe", "\"" + path + "\""); } catch (Exception e) { Log.Warn("open file failed: " + e.Message); }
            }
        }

        public static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        /// <summary>A file name that is safe on Windows.</summary>
        public static string Safe(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }
    }

    internal sealed class ProcResult
    {
        public int ExitCode = -1;
        public string Output = "";
        public bool TimedOut;
        public string Error;
    }

    internal static class ProcUtil
    {
        /// <summary>Runs a console program hidden, streams its lines, and returns its output when it ends.</summary>
        public static Task<ProcResult> RunAsync(string exe, string args, string workDir = null, Action<string> onLine = null,
            int timeoutMs = Timeout.Infinite, Encoding encoding = null, IDictionary<string, string> env = null, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                var res = new ProcResult();
                var all = new StringBuilder();
                try
                {
                    var psi = new ProcessStartInfo(exe, args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = workDir ?? Environment.CurrentDirectory,
                    };
                    if (encoding != null) { psi.StandardOutputEncoding = encoding; psi.StandardErrorEncoding = encoding; }
                    if (env != null) foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
                    using (var p = new Process { StartInfo = psi })
                    {
                        DataReceivedEventHandler h = (s, e) =>
                        {
                            if (e.Data == null) return;
                            lock (all) all.AppendLine(e.Data);
                            try { onLine?.Invoke(e.Data); } catch { }
                        };
                        p.OutputDataReceived += h;
                        p.ErrorDataReceived += h;
                        p.Start();
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        var sw = Stopwatch.StartNew();
                        while (!p.WaitForExit(200))
                        {
                            if (ct.IsCancellationRequested || (timeoutMs != Timeout.Infinite && sw.ElapsedMilliseconds > timeoutMs))
                            {
                                res.TimedOut = !ct.IsCancellationRequested;
                                try { p.Kill(); } catch { }
                                break;
                            }
                        }
                        p.WaitForExit(5000);
                        try { res.ExitCode = p.ExitCode; } catch { }
                    }
                }
                catch (Exception e) { res.Error = e.Message; }
                lock (all) res.Output = all.ToString();
                return res;
            });
        }

        public static string FindOnPath(string exe)
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    if (dir.Trim().Length == 0) continue;
                    string p = Path.Combine(dir.Trim().Trim('"'), exe);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        public static bool IsRunning(string processName) => Process.GetProcessesByName(processName).Any(p => { try { return !p.HasExited; } catch { return true; } });

        /// <summary>Quote a value for a Windows command line.</summary>
        public static string Quote(string s) => s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 && s.Length > 0 ? s : "\"" + s.Replace("\"", "\\\"") + "\"";
    }

    internal static class Fmt
    {
        public static string Duration(TimeSpan t)
        {
            if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
            if (t.TotalMinutes >= 1) return $"{t.Minutes}m {t.Seconds:00}s";
            return $"{t.Seconds}s";
        }

        public static string Ago(DateTime when)
        {
            var t = DateTime.Now - when;
            if (t.TotalSeconds < 60) return "just now";
            if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes} min ago";
            if (t.TotalHours < 24) return $"{(int)t.TotalHours} h ago";
            if (t.TotalDays < 30) return $"{(int)t.TotalDays} d ago";
            return when.ToString("yyyy-MM-dd");
        }
    }
}
