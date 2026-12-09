using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using BmSDK.Framework;

namespace AKVRRoomscale;

[Script]
public sealed class WorldIndicatorCapture : Script
{
    private const int Capacity = 8192;
    private const int WindowMs = 15000;
    private const string CaptureFormat = "yyyyMMdd_HHmmss_fff";
    private static readonly object Gate = new();
    private static readonly Sample[] Samples = new Sample[Capacity];
    private static int _next, _count;
    private static long _nextView;
    private static volatile bool _ready;
    private static ReadFrame? _readFrame;
    private static ReadStick? _readLeft, _readRight;

    private record struct Sample(long Tick, ulong Frame, string Kind, ulong Actor, uint Flags,
        Vector3 A, Vector3 B, Vector3 C, Vector3 D, Vector3 E);
    private Timer? _timer;
    private string? _captureRoot, _lastFolder;
    private int _polling;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ReadFrame();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadStick(out float x, out float y);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string module);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    public override void Main()
    {
        var directory = Path.GetDirectoryName(Environment.ProcessPath);
        if (directory == null) return;
        _captureRoot = Path.Combine(directory, "akvr_captures");
        // Leave all captures from earlier sessions untouched.
        _lastFolder = DateTime.Now.AddMilliseconds(-1).ToString(CaptureFormat, CultureInfo.InvariantCulture);
        foreach (var name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            var module = GetModuleHandleW(name);
            if (module == 0) continue;
            var finalize = GetProcAddress(module, "akvr_finalize_now");
            if (finalize == 0) continue;
            _readFrame = Marshal.GetDelegateForFunctionPointer<ReadFrame>(finalize);
            var left = GetProcAddress(module, "akvr_gameplay_movement_state");
            var right = GetProcAddress(module, "akvr_combat_right_stick_read");
            if (left != 0) _readLeft = Marshal.GetDelegateForFunctionPointer<ReadStick>(left);
            if (right != 0) _readRight = Marshal.GetDelegateForFunctionPointer<ReadStick>(right);
            break;
        }
        _ready = true;
        _timer = new Timer(PollCaptures, null, 200, 200);
    }

    public override void OnUnload()
    {
        _ready = false;
        _timer?.Dispose();
        _timer = null;
    }

    internal static bool Sampling => _ready;

    internal static bool TryBeginViewSample()
    {
        long now = Environment.TickCount64;
        if (!_ready || now < _nextView) return false;
        _nextView = now + 25;
        return true;
    }

    internal static void View(Vector3 eye, Vector3 forward, Vector3 cacheEye, Vector3 cacheAngles, Vector3 stockAngles)
    {
        Record("view", 0, 0, eye, forward, cacheEye, cacheAngles, stockAngles);
        float leftX = 0, leftY = 0, rightX = 0, rightY = 0;
        int leftState = _readLeft?.Invoke(out leftX, out leftY) ?? 0;
        int rightAvailable = _readRight?.Invoke(out rightX, out rightY) ?? 0;
        Record("sticks", 0, ((uint)leftState & 255u) | ((uint)rightAvailable << 8),
            new Vector3(leftX, leftY, 0), new Vector3(rightX, rightY, 0));
    }

    internal static void Record(string kind, nint actor, uint flags,
        Vector3 a = default, Vector3 b = default, Vector3 c = default,
        Vector3 d = default, Vector3 e = default)
    {
        if (!_ready) return;
        var row = new Sample(Environment.TickCount64, _readFrame?.Invoke() ?? 0,
            kind, (ulong)actor, flags, a, b, c, d, e);
        lock (Gate)
        {
            Samples[_next] = row;
            _next = (_next + 1) % Capacity;
            _count = Math.Min(_count + 1, Capacity);
        }
    }

    private void PollCaptures(object? _)
    {
        if (!_ready || _captureRoot == null || Interlocked.Exchange(ref _polling, 1) != 0) return;
        try
        {
            if (!Directory.Exists(_captureRoot)) return;
            var folders = Directory.GetDirectories(_captureRoot);
            Array.Sort(folders, StringComparer.Ordinal);
            foreach (var folder in folders)
            {
                var name = Path.GetFileName(folder);
                if (string.CompareOrdinal(name, _lastFolder) <= 0 ||
                    !DateTime.TryParseExact(name, CaptureFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeLocal, out var time))
                    continue;
                // The native F2 writer creates the directory before copying its trace.
                // Give it a moment to finish, then attach the buffered managed evidence.
                if (!File.Exists(Path.Combine(folder, "camera.csv")) &&
                    DateTime.Now - time < TimeSpan.FromSeconds(2)) continue;
                var file = Path.Combine(folder, "world_indicators_managed.csv");
                if (!File.Exists(file)) WriteCapture(file, time.ToUniversalTime());
                _lastFolder = name;
            }
        }
        catch (IOException) { }       // Retry on the next poll if a capture is still being written.
        catch (UnauthorizedAccessException) { }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private static void WriteCapture(string path, DateTime captureTime)
    {
        long now = Environment.TickCount64;
        long end = now - (long)Math.Max(0, (DateTime.UtcNow - captureTime).TotalMilliseconds) + 150;
        var rows = new Sample[Capacity];
        int written = 0;
        lock (Gate)
        {
            for (int i = 0; i < _count; i++)
            {
                int index = (_next + Capacity - _count + i) % Capacity;
                var row = Samples[index];
                if (row.Tick >= end - WindowMs && row.Tick <= end) rows[written++] = row;
            }
        }

        var temp = path + ".tmp";
        using (var stream = new StreamWriter(temp))
        {
            stream.WriteLine("# view: eye, forward, camera cache eye, cache pitch/yaw/roll, stock pitch/yaw/roll");
            stream.WriteLine("# sticks: left movement intent, right stick; flags low byte=movement state, bit 8=right sample present");
            stream.WriteLine("# grapple_marker: anchor, pawn position; flags=icon visible");
            stream.WriteLine("# grapple_cone, grapple_query and grapple_prerender: original position/angles, then effective position/angles");
            stream.WriteLine("# grapple_hud: native HUD X,Y,Depth; attack: enemy, above-head anchor, HMD forward, ActualCamera forward, controller forward. Flags: low byte=cue+1, bit 8=attacking FX requested, 9=HeadPSC exists, 10=active, 11=hidden in game.");
            stream.WriteLine("# punch: impact position; flags=critical/KO/throw. Native billboard draw matrices and native-only cone arguments are outside this capture.");
            stream.WriteLine("tick_ms,camera_write,kind,actor_hex,flags,ax,ay,az,bx,by,bz,cx,cy,cz,dx,dy,dz,ex,ey,ez");
            for (int i = 0; i < written; i++)
            {
                var r = rows[i];
                stream.WriteLine(FormattableString.Invariant(
                    $"{r.Tick},{r.Frame},{r.Kind},{r.Actor:X},{r.Flags},{r.A.X:R},{r.A.Y:R},{r.A.Z:R},{r.B.X:R},{r.B.Y:R},{r.B.Z:R},{r.C.X:R},{r.C.Y:R},{r.C.Z:R},{r.D.X:R},{r.D.Y:R},{r.D.Z:R},{r.E.X:R},{r.E.Y:R},{r.E.Z:R}"));
            }
        }
        File.Move(temp, path, true);
    }
}
