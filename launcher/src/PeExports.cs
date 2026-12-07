using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AkvrLauncher
{
    /// <summary>
    /// Reads the export names of a PE file without loading it (the same test install\ModLoader.ps1 uses to tell
    /// AKVR's dinput8.dll from Ultimate ASI Loader's and from other mods').
    /// </summary>
    internal static class PeExports
    {
        public static bool Has(string path, string export)
        {
            var names = Read(path);
            return names != null && names.Contains(export);
        }

        public static HashSet<string> Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length < 0x200) return null;
                    if (br.ReadUInt16() != 0x5A4D) return null;               // MZ
                    fs.Position = 0x3C;
                    int pe = br.ReadInt32();
                    if (pe <= 0 || pe > fs.Length - 0x108) return null;
                    fs.Position = pe;
                    if (br.ReadUInt32() != 0x00004550) return null;           // PE\0\0
                    fs.Position = pe + 6;
                    int sections = br.ReadUInt16();
                    fs.Position = pe + 20;
                    int optSize = br.ReadUInt16();
                    int opt = pe + 24;
                    fs.Position = opt;
                    ushort magic = br.ReadUInt16();
                    int dirOffset = magic == 0x20B ? opt + 112 : magic == 0x10B ? opt + 96 : -1;
                    if (dirOffset < 0) return null;
                    fs.Position = dirOffset;
                    uint expRva = br.ReadUInt32();
                    uint expSize = br.ReadUInt32();
                    var result = new HashSet<string>(StringComparer.Ordinal);
                    if (expRva == 0 || expSize == 0) return result;

                    int secTable = opt + optSize;
                    var secs = new List<(uint va, uint vsize, uint raw, uint rawSize)>();
                    for (int i = 0; i < sections; i++)
                    {
                        fs.Position = secTable + i * 40 + 8;
                        uint vsize = br.ReadUInt32(), va = br.ReadUInt32(), rawSize = br.ReadUInt32(), raw = br.ReadUInt32();
                        secs.Add((va, vsize, raw, rawSize));
                    }
                    long Off(uint rva)
                    {
                        foreach (var s in secs)
                        {
                            uint size = Math.Max(s.vsize, s.rawSize);
                            if (rva >= s.va && rva < s.va + size) return (long)rva - s.va + s.raw;
                        }
                        return -1;
                    }
                    long exp = Off(expRva);
                    if (exp < 0) return result;
                    fs.Position = exp + 24;
                    uint numNames = br.ReadUInt32();
                    fs.Position = exp + 32;
                    uint namesRva = br.ReadUInt32();
                    long names = Off(namesRva);
                    if (names < 0 || numNames > 100000) return result;
                    for (uint i = 0; i < numNames; i++)
                    {
                        fs.Position = names + i * 4;
                        long nameOff = Off(br.ReadUInt32());
                        if (nameOff < 0) continue;
                        fs.Position = nameOff;
                        var sb = new StringBuilder();
                        int c;
                        while ((c = fs.ReadByte()) > 0 && sb.Length < 512) sb.Append((char)c);
                        result.Add(sb.ToString());
                    }
                    return result;
                }
            }
            catch { return null; }
        }

        /// <summary>FileVersion string of a binary, or "" (Windows' own version resource reader).</summary>
        public static string FileVersion(string path)
        {
            try
            {
                if (!File.Exists(path)) return "";
                var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                return (v.FileVersion ?? "").Trim();
            }
            catch { return ""; }
        }
    }
}
