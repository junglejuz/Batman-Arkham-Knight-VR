using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AkvrLauncher
{
    /// <summary>The launcher's own log: %LOCALAPPDATA%\AKVR-Launcher\logs\launcher.log (previous run kept as launcher.prev.log).</summary>
    internal static class Log
    {
        static readonly object Gate = new object();
        static StreamWriter _w;
        static readonly List<string> Recent = new List<string>();
        public static string FilePath { get; private set; }
        public static event Action<string> Line;

        public static void Init()
        {
            try
            {
                FilePath = Path.Combine(AppInfo.LogsDir, "launcher.log");
                string prev = Path.Combine(AppInfo.LogsDir, "launcher.prev.log");
                // Start a fresh log (keeping the last one) only when no other launcher process has it open. Another one
                // may be watching a game right now (a direct-play run, or the window): rotating would delete its live log.
                bool inUse = false;
                if (File.Exists(FilePath))
                {
                    try { using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
                    catch (IOException) { inUse = true; }
                }
                if (File.Exists(FilePath) && !inUse)
                {
                    try { File.Copy(FilePath, prev, true); File.Delete(FilePath); } catch { }
                }
                // Append-only access: Windows puts every write at the current end of the file, so two launcher processes
                // writing at once (one signalling the other) never overwrite each other's lines.
                var fs = new FileStream(FilePath, FileMode.Append, System.Security.AccessControl.FileSystemRights.AppendData,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
                _w = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch { _w = null; }
        }

        public static void Info(string msg) => Write("INFO ", msg);
        public static void Warn(string msg) => Write("WARN ", msg);
        public static void Error(string msg) => Write("ERROR", msg);

        static void Write(string level, string msg)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}";
            lock (Gate)
            {
                try { _w?.WriteLine(line); } catch { }
                Recent.Add(line);
                if (Recent.Count > 2000) Recent.RemoveRange(0, 500);
            }
            try { Line?.Invoke(line); } catch { }
        }

        public static string[] Snapshot() { lock (Gate) return Recent.ToArray(); }
        public static void Flush() { lock (Gate) { try { _w?.Flush(); } catch { } } }
    }
}
