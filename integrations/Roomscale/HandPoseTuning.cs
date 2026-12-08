using System.Numerics;
using System.Text.Json;
using System.Runtime.InteropServices;
using BmSDK.Framework;

internal static class HandPoseFiles
{
    internal const int JointCount = 15;
    internal static string DirectoryFor(string gameBin) => Path.Combine(gameBin, "akn", "hand-poses");
    internal static T? Read<T>(string directory, string file) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(directory, file))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static void Write<T>(string directory, string file, T value)
    {
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, file);
        string temp = target + $".{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value));
            File.Move(temp, target, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

internal sealed class HandPoseLibrary
{
    public HandPoseLibrary() { }
    public const int Version = 1;
    internal const int GestureCount = 12, SmokeBomb = 8, LadderRung = 9, LadderRail = 10, EnemyHold = 11;
    public int Format { get; set; } = Version;
    public HandPosePreset?[] Presets { get; set; } = new HandPosePreset?[GestureCount];

    internal static HandPoseLibrary Load(string directory)
    {
        var library = HandPoseFiles.Read<HandPoseLibrary>(directory, "poses.json");
        if (library?.Format != Version || library.Presets?.Length is not (8 or 9 or 11 or GestureCount)) return new();
        if (library.Presets.Length < GestureCount)
        {
            var upgraded = new HandPosePreset?[GestureCount];
            library.Presets.CopyTo(upgraded, 0);
            library.Presets = upgraded;
        }
        for (int i = 0; i < library.Presets.Length; ++i)
            if (library.Presets[i] is { Valid: false }) library.Presets[i] = null;
        return library;
    }
}

internal sealed class HandPosePreset
{
    public HandPosePreset() { }
    public float[]? Capture { get; set; }
    public int CaptureFingers { get; set; } = 31;
    public int[]? BaseGestures { get; set; }
    public float[] Degrees { get; set; } = new float[HandPoseFiles.JointCount * 3];
    public int SourceHand { get; set; }

    internal bool Valid => SourceHand is 0 or 1 &&
        Degrees?.Length == HandPoseFiles.JointCount * 3 &&
        Degrees.All(value => float.IsFinite(value) && MathF.Abs(value) <= 180) &&
        (BaseGestures == null || (BaseGestures.Length == 5 && BaseGestures.All(gesture => gesture is >= 0 and < HandPoseLibrary.GestureCount))) &&
        CaptureFingers is >= 1 and <= 31 && (Capture == null || ValidCapture(Capture, CaptureFingers));

    internal bool HasBase => Capture != null || BaseGestures != null;
    internal bool HasCapture(int finger) => Capture != null && (CaptureFingers & (1 << finger)) != 0;

    internal static bool ValidCapture(float[] values, int fingers = 31)
    {
        if (values.Length != 2 * HandPoseFiles.JointCount * 4) return false;
        for (int i = 0; i < values.Length; i += 4)
            if ((fingers & (1 << ((i / 4 % HandPoseFiles.JointCount) / 3))) != 0 &&
                new Quaternion(values[i], values[i + 1], values[i + 2], values[i + 3]).LengthSquared() is not (>= .98f and <= 1.02f))
                return false;
        return true;
    }

    internal HandPosePreset Copy(int gesture) => new()
    {
        SourceHand = SourceHand,
        Capture = Capture?.ToArray(),
        CaptureFingers = CaptureFingers,
        BaseGestures = BaseGestures?.ToArray() ?? Enumerable.Repeat(gesture, 5).ToArray(),
        Degrees = Degrees.ToArray()
    };

    internal void PasteFinger(HandPosePreset source, int finger, int destinationGesture)
    {
        Array.Copy(source.Degrees, finger * 9, Degrees, finger * 9, 9);
        BaseGestures ??= Enumerable.Repeat(destinationGesture, 5).ToArray();
        BaseGestures[finger] = source.BaseGestures![finger];
        int otherFingers = Capture == null ? 0 : CaptureFingers & ~(1 << finger);
        if (source.HasCapture(finger))
        {
            Capture ??= new float[2 * HandPoseFiles.JointCount * 4];
            for (int side = 0; side < 2; ++side)
            {
                int start = (side * HandPoseFiles.JointCount + finger * 3) * 4;
                Array.Copy(source.Capture!, start, Capture, start, 12);
            }
            CaptureFingers = otherFingers | (1 << finger);
        }
        else if (otherFingers == 0)
        {
            Capture = null;
            CaptureFingers = 31;
        }
        else CaptureFingers = otherFingers;
    }
}

[Script]
public sealed unsafe class HandPoseTuning : Script
{
    private const uint NativeMode = 1, PreviewMode = 2, Waiting = 1;
    private static readonly string BatmanFolder = HandPoseFiles.DirectoryFor(Path.GetDirectoryName(Environment.ProcessPath)!);
    private static string Folder = BatmanFolder;
    private int _family;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ExchangeFamily(float* degrees, uint captured, out Editor outgoing);
    private ExchangeFamily? _exchange;
    private static readonly uint[] Revisions = new uint[HandPoseLibrary.GestureCount];
    private static readonly uint[] ClearRevisions = new uint[HandPoseLibrary.GestureCount];
    private static HandPoseLibrary _library = new();
    private static Editor _editor;
    private static long _saveDue;
    private const uint TrackedCapture = 0x80000000u;
    private uint _pendingTrackedCapture;
    private long _captureReadyAt;
    private static bool _dirty;
    private HandPosePreset? _clipboard;
    private int _clipboardFinger = -1;
    private sealed class SavedClipboard
    {
        public SavedClipboard() { }
        public int Finger { get; set; }
        public HandPosePreset? Pose { get; set; }
    }
    private delegate* unmanaged<uint,uint,void> _clipboardState;
    private void PublishClipboard()
    {
        if (_clipboardState != null) _clipboardState(_clipboard == null ? 0u : _clipboardFinger < 0 ? 1u : 2u,
            (uint)Math.Max(0, _clipboardFinger));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Editor
    {
        public uint Mode, Gesture, Hand, Capture, CaptureGesture, CaptureHand, Status, Captured;
        public uint ClipboardRequest, ClipboardAction, ClipboardGesture, ClipboardFinger, ClipboardStatus;
        public fixed uint Revisions[HandPoseLibrary.GestureCount];
        public fixed uint ClearRevisions[HandPoseLibrary.GestureCount];
        public fixed float Degrees[HandPoseLibrary.GestureCount * 45];
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadEditor(out Editor editor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LoadPreset(uint gesture, float* angles, uint captured);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReportCapture(uint request, uint status, uint gesture);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReportCaptured(uint mask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CompleteClipboard(uint request, uint status, uint gesture, float* angles, uint customBases);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    private ReadEditor? _read;
    private ReportCapture? _report;
    private ReportCaptured? _captured;
    private CompleteClipboard? _completeClipboard;
    private long _nextResolve;
    private readonly Dictionary<string, HandPoseLibrary> _pendingSaves = new();

    private void RetryPending()
    {
        foreach (var entry in _pendingSaves.ToArray())
        {
            try { HandPoseFiles.Write(entry.Key, "poses.json", entry.Value); _pendingSaves.Remove(entry.Key); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { BmSDK.Framework.Debug.Log("AKVR pending hand poses: " + error.Message); }
        }
    }

    private long _retryAfter;

    internal static bool NativeAnimation => (_editor.Mode & NativeMode) != 0;
    internal static int PreviewGesture => (_editor.Mode & (NativeMode | PreviewMode)) == PreviewMode ? (int)_editor.Gesture : -1;
    internal static HandPosePreset?[] Presets => _library.Presets;
    internal static bool HasPresets { get; private set; }

    private void Resolve(long now)
    {
        if (now < _nextResolve || sizeof(Editor) != 2308) return;
        _nextResolve = now + 1000;
        foreach (string name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            var module = GetModuleHandleW(name);
            if (module == 0) continue;
            var read = GetProcAddress(module, "akvr_hand_tuner_read_v6");
            var load = GetProcAddress(module, "akvr_hand_tuner_load");
            var report = GetProcAddress(module, "akvr_hand_tuner_result");
            var captured = GetProcAddress(module, "akvr_hand_tuner_captured");
            var clipboard = GetProcAddress(module, "akvr_hand_tuner_clipboard");
            if (read == 0 || load == 0 || report == 0 || captured == 0 || clipboard == 0) continue;
            _clipboardState = (delegate* unmanaged<uint,uint,void>)GetProcAddress(module, "akvr_hand_tuner_clipboard_state");
            var saved = HandPoseFiles.Read<SavedClipboard>(BatmanFolder, "clipboard.json");
            if (saved is { Finger: >= -1 and < 5, Pose: { Valid: true, BaseGestures: not null } })
            {
                _clipboard = saved.Pose;
                _clipboardFinger = saved.Finger;
            }
            PublishClipboard();
            var exchange = GetProcAddress(module, "akvr_hand_tuner_family_v6");
            if (exchange != 0) _exchange = Marshal.GetDelegateForFunctionPointer<ExchangeFamily>(exchange);
            _read = Marshal.GetDelegateForFunctionPointer<ReadEditor>(read);
            _report = Marshal.GetDelegateForFunctionPointer<ReportCapture>(report);
            _captured = Marshal.GetDelegateForFunctionPointer<ReportCaptured>(captured);
            _completeClipboard = Marshal.GetDelegateForFunctionPointer<CompleteClipboard>(clipboard);
            var loadPreset = Marshal.GetDelegateForFunctionPointer<LoadPreset>(load);
            _library = HandPoseLibrary.Load(Folder);
            var defaults = new float[45];
            for (uint gesture = 0; gesture < HandPoseLibrary.GestureCount; ++gesture)
            {
                var pose = _library.Presets[gesture];
                fixed (float* values = pose?.Degrees ?? defaults)
                    loadPreset(gesture, values, pose?.HasBase == true ? 1u : 0u);
            }
            HasPresets = _library.Presets.Take(HandPoseLibrary.LadderRung).Any(preset => preset != null);
            BmSDK.Framework.Debug.Log("AKVR hand pose tuner: VR editor connected");
            return;
        }
    }

    public override void OnTick()
    {
        long now = Environment.TickCount64;
        if (_pendingSaves.Count != 0 && now >= _retryAfter) { RetryPending(); _retryAfter = now + 2000; }
        if (_read == null) Resolve(now);
        if (_read == null) return;
        _read(out var editor);
        _editor = editor;
        ApplyEdits(editor,now);
        if (_family != AKVRRoomscale.PlayableCharacterProfile.Family && _exchange != null)
        {
            if (editor.ClipboardAction != 0) HandleClipboard(editor, now);
            if (_dirty && !Save()) return;
            int next = AKVRRoomscale.PlayableCharacterProfile.Family;
            string folder = next == 0 ? BatmanFolder : Path.Combine(BatmanFolder, AKVRRoomscale.PlayableCharacterProfile.Names[next]);
            var incoming = _pendingSaves.Remove(folder, out var pending) ? pending : HandPoseLibrary.Load(File.Exists(Path.Combine(folder, "poses.json")) ? folder : BatmanFolder);
            var angles = new float[HandPoseLibrary.GestureCount * 45];
            uint bases = 0;
            for (int g = 0; g < incoming.Presets.Length; ++g)
                if (incoming.Presets[g] is { } preset)
                {
                    preset.Degrees.CopyTo(angles,g * 45);
                    if (preset.HasBase) bases |= 1u << g;
                }
            fixed (float* buffer = angles) _exchange(buffer,bases,out editor);
            ApplyEdits(editor,now);
            if (_dirty && !Save()) _pendingSaves[Folder] = _library;
            _dirty = pending != null;
            _family = next;
            Folder = folder;
            _library = incoming;
            PublishClipboard();
            Array.Clear(Revisions);
            Array.Clear(ClearRevisions);
            _read(out _editor);
            HasPresets = incoming.Presets.Take(HandPoseLibrary.LadderRung).Any(preset => preset != null);
            return;
        }
        if (editor.ClipboardAction != 0) HandleClipboard(editor, now);
        if (_dirty && now >= _saveDue) Save();
        if (editor.Status != Waiting) return;
        bool tracked = (editor.CaptureHand & TrackedCapture) != 0;
        int hand = (int)(editor.CaptureHand & ~TrackedCapture);
        if (tracked)
        {
            if (_pendingTrackedCapture != editor.Capture || _captureReadyAt == 0)
            {
                _pendingTrackedCapture = editor.Capture;
                _captureReadyAt = now + 2000;
            }
            if (now < _captureReadyAt) return;
        }
        _captureReadyAt = 0;
        float[]? rotations = null;
        try
        {
            rotations = HandFingerRig.Active?.CaptureNativePose(hand, useTracking: tracked);
        }
        catch (InvalidOperationException) { }
        if (rotations == null)
        {
            _report?.Invoke(editor.Capture, 3, editor.CaptureGesture);
            return;
        }
        var captured = _library.Presets[editor.CaptureGesture] ??= new HandPosePreset();
        captured.Capture = rotations;
        captured.CaptureFingers = 31;
        captured.BaseGestures = null;
        captured.SourceHand = hand;
        HasPresets = _library.Presets.Take(HandPoseLibrary.LadderRung).Any(preset => preset != null);
        _dirty = true;
        _report?.Invoke(editor.Capture, Save() ? 2u : 4u, editor.CaptureGesture);
        BmSDK.Framework.Debug.Log($"AKVR hand pose tuner: captured gesture {editor.CaptureGesture} from hand {hand}");
    }

    private void ApplyEdits(Editor editor,long now)
    {
        for (int gesture = 0; gesture < HandPoseLibrary.GestureCount; ++gesture)
        {
            bool clear = editor.ClearRevisions[gesture] != ClearRevisions[gesture];
            if (!clear && editor.Revisions[gesture] == Revisions[gesture]) continue;
            Revisions[gesture] = editor.Revisions[gesture];
            ClearRevisions[gesture] = editor.ClearRevisions[gesture];
            var pose = _library.Presets[gesture] ??= new HandPosePreset();
            if (clear) { pose.Capture = null; pose.BaseGestures = null; pose.CaptureFingers = 31; }
            new ReadOnlySpan<float>(editor.Degrees + gesture * 45, 45).CopyTo(pose.Degrees);
            if (!pose.HasBase && pose.Degrees.All(angle => angle == 0)) _library.Presets[gesture] = null;
            HasPresets = _library.Presets.Take(HandPoseLibrary.LadderRung).Any(preset => preset != null);
            _dirty = true;
            _saveDue = now + 250;
            if (clear) _captured?.Invoke(CustomBaseMask());
        }
    }

    private void HandleClipboard(Editor editor, long now)
    {
        int gesture = (int)editor.ClipboardGesture;
        if (gesture is < 0 or >= HandPoseLibrary.GestureCount) return;
        float[]? angles = null;
        if (editor.ClipboardAction is 1 or 2)
        {
            _clipboard = (_library.Presets[gesture] ?? new HandPosePreset()).Copy(gesture);
            _clipboardFinger = editor.ClipboardAction == 2 ? (int)editor.ClipboardFinger : -1;
            try { HandPoseFiles.Write(BatmanFolder, "clipboard.json", new SavedClipboard { Finger = _clipboardFinger, Pose = _clipboard }); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { BmSDK.Framework.Debug.Log("AKVR hand clipboard: " + e.Message); }
        }
        else if (editor.ClipboardAction == 3 && _clipboard != null)
        {
            if (_clipboardFinger is >= 0 and < 5)
                (_library.Presets[gesture] ??= new HandPosePreset()).PasteFinger(_clipboard, _clipboardFinger, gesture);
            else _library.Presets[gesture] = _clipboard.Copy(gesture);
            angles = _library.Presets[gesture]!.Degrees;
            HasPresets = _library.Presets.Take(HandPoseLibrary.LadderRung).Any(preset => preset != null);
            _dirty = true;
            _saveDue = now + 250;
        }
        fixed (float* values = angles)
            _completeClipboard?.Invoke(editor.ClipboardRequest, _clipboard == null ? 0u : _clipboardFinger < 0 ? 1u : 2u,
                editor.ClipboardGesture, values, CustomBaseMask());
    }

    private uint CustomBaseMask()
    {
        uint mask = 0;
        for (int i = 0; i < _library.Presets.Length; ++i)
            if (_library.Presets[i]?.HasBase == true) mask |= 1u << i;
        return mask;
    }

    private static bool Save()
    {
        try
        {
            HandPoseFiles.Write(Folder, "poses.json", _library);
            _dirty = false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _saveDue = Environment.TickCount64 + 1000;
            BmSDK.Framework.Debug.Log("AKVR hand pose tuner: " + error.Message);
            return false;
        }
    }

    public override void OnUnload() { RetryPending(); if (_dirty) Save(); _editor = default; }
}
