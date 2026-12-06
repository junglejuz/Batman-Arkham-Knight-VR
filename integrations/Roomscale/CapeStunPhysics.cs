using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace AKVRRoomscale;

internal static class CapeStunPhysics
{
    private const string GameHash = "2684B84DEC2C31E5A00BFF070B00AE41D4FED4FC4BADE51E0D5BC64BFE1B83DB";

    internal static bool VerifyGame()
    {
        using var process = Process.GetCurrentProcess();
        using var exe = File.OpenRead(process.MainModule!.FileName);
        return Convert.ToHexString(SHA256.HashData(exe)) == GameHash;
    }
}
