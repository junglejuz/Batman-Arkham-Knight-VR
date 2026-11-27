using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRMovementDiagnostics;

[Script]
public sealed class SprintSteeringProbe : Script
{
    private const string Header = "ms,controllerYaw,pawnYaw,meshYaw,rawLeftX,rawLeftY,rawRightX,baseY,forward,strafe,turn,runInput,running,x,y,z,vx,vy,vz,ax,ay,az,hmdWorldYaw,rootMode,previousRootMode,desiredRotation,autonomous,vrRight,vrForward,desiredWorldYaw,viewBaseYaw";
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet=CharSet.Ansi, ExactSpelling=true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadPose(out float heading);
    private ReadPose? _readPose;
    private ReadPose? _readViewBase;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadIntent(out float right,out float forward);
    private ReadIntent? _readIntent;
    private float? _lastHmdYaw;
    private long _nextHeadResolve;
    private readonly Queue<string> _leadIn = new();
    private StringBuilder? _capture;
    private long _until, _nextSample, _lastSprint;
    private int _saved;
    private bool _savedWalk, _savedRun, _savedHandoff;
    private string _captureKind = "";
    private float? _lastYaw;
    private nint _pawn;

    public override void OnTick()
    {
        long now = Environment.TickCount64;
        if (_saved >= 3 || now < _nextSample) return;
        _nextSample = now + 16;
        try
        {
            if (_capture != null && now >= _until) Save();
            if (_saved >= 3) return;
            if (Game.GetPlayerController(0) is not RPlayerController { IsValid: true, bCinematicMode: false } player ||
                player.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0 } pawn ||
                pawn.Physics != Actor.EPhysics.PHYS_Walking || pawn.CurrentSpecialMove != null ||
                player.PlayerInput is not RPlayerInput { IsValid: true } input)
            {
                ResetSample();
                return;
            }
            if (pawn.Ptr != _pawn) { ResetSample(); _pawn = pawn.Ptr; }
            float yaw = player.Rotation.Yaw;
            float yawStep = _lastYaw is float prior ? MathF.IEEERemainder(yaw - prior, 360f) : 0f;
            _lastYaw = yaw;
            var location = pawn.Location;
            var velocity = pawn.Velocity;
            var acceleration = pawn.Acceleration;
            bool running = player.IsActuallyRunning();
            if (running) _lastSprint = now;
            bool moving = velocity.X * velocity.X + velocity.Y * velocity.Y >= 100f;
            if (_capture == null && !running && !moving)
            {
                _leadIn.Clear();
                return;
            }
            float meshYaw = pawn.Mesh is { IsValid: true } mesh ? mesh.GetRotation().Yaw : float.NaN;
            float hmdYaw = ReadHmdYaw(now);
            float viewYaw = _readViewBase != null && _readViewBase(out float baseYaw) == 1
                ? MathF.IEEERemainder(baseYaw, 360f) : float.NaN;
            float vrRight=float.NaN, vrForward=float.NaN, desiredWorldYaw=float.NaN;
            if(_readIntent!=null && _readIntent(out float right,out float ahead)==1) {
                vrRight=right; vrForward=ahead;
                float travelBase = float.IsFinite(viewYaw) ? viewYaw : yaw;
                desiredWorldYaw=MathF.IEEERemainder(travelBase+MathF.Atan2(right,ahead)*(180/MathF.PI),360);
            }
            float headStep=_lastHmdYaw is float oldHead && float.IsFinite(hmdYaw)
                ? MathF.IEEERemainder(hmdYaw-oldHead,360) : 0;
            _lastHmdYaw=float.IsFinite(hmdYaw)?hmdYaw:null;
            int rootMode = pawn.Mesh is { IsValid: true } rootMesh ? (int)rootMesh.RootMotionMode : -1;
            int previousRootMode = pawn.Mesh is { IsValid: true } previousMesh ? (int)previousMesh.PreviousRMM : -1;
            string row = FormattableString.Invariant(
                $"{now},{yaw:R},{pawn.Rotation.Yaw:R},{meshYaw:R},{input.aRawLHJoyRight:R},{input.aRawLHJoyUp:R},{input.aRawRHJoyRight:R},{input.aBaseY:R},{input.aForward:R},{input.aStrafe:R},{input.aTurn:R},{player.bRun},{(running ? 1 : 0)},{location.X:R},{location.Y:R},{location.Z:R},{velocity.X:R},{velocity.Y:R},{velocity.Z:R},{acceleration.X:R},{acceleration.Y:R},{acceleration.Z:R},{hmdYaw:R},{rootMode},{previousRootMode},{(pawn.bDesiredRotationSet ? 1 : 0)},{(pawn.bDoingAutonmousMovement ? 1 : 0)}");

            row += FormattableString.Invariant($",{vrRight:R},{vrForward:R},{desiredWorldYaw:R},{viewYaw:R}");
            bool steering = MathF.Abs(yawStep) > .15f || MathF.Abs(input.aStrafe) > .15f || MathF.Abs(headStep) > .15f;
            bool captureRun = !_savedRun && running && (steering || vrForward < -.3f);
            bool captureWalk = !_savedWalk && !running && player.bRun == 0 && moving && float.IsFinite(desiredWorldYaw);
            bool captureHandoff = !_savedHandoff && !running && player.bRun == 0 && _lastSprint != 0 &&
                now - _lastSprint < 4000 && float.IsFinite(desiredWorldYaw);
            if (captureHandoff && _capture != null && _captureKind != "handoff") Save();
            if (_capture == null && (captureHandoff || captureRun || captureWalk))
            {
                _captureKind = captureHandoff ? "handoff" : captureRun ? "sprint" : "walk";
                _capture = new StringBuilder(65536).AppendLine(Header);
                foreach (string previous in _leadIn) _capture.AppendLine(previous);
                _until = now + 5000;
                _leadIn.Clear();
            }
            if (_capture != null) _capture.AppendLine(row);
            else
            {
                if (_leadIn.Count == 48) _leadIn.Dequeue();
                _leadIn.Enqueue(row);
            }
        }
        catch (Exception error)
        {
            ResetSample();
            if (_capture == null && error is not IOException and not UnauthorizedAccessException) return;
            _capture = null;
            _saved = 3;
            BmSDK.Framework.Debug.Log("AKVR sprint steering trace stopped: " + error.Message);
        }
    }

    private void ResetSample() { _lastYaw = null; _lastHmdYaw=null; _lastSprint=0; _leadIn.Clear(); }

    private float ReadHmdYaw(long now)
    {
        if (_readPose == null && now >= _nextHeadResolve)
        {
            _nextHeadResolve = now + 1000;
            foreach (string name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
            {
                var module = GetModuleHandleW(name);
                var entry = module != IntPtr.Zero ? GetProcAddress(module, "akvr_body_follow_heading") : IntPtr.Zero;
                if (entry == IntPtr.Zero) continue;
                _readPose = Marshal.GetDelegateForFunctionPointer<ReadPose>(entry);
                var view=GetProcAddress(module,"akvr_fp_view_base_yaw");
                if(view!=IntPtr.Zero) _readViewBase=Marshal.GetDelegateForFunctionPointer<ReadPose>(view);
                var intent=GetProcAddress(module,"akvr_gameplay_movement_intent");
                if(intent!=IntPtr.Zero) _readIntent=Marshal.GetDelegateForFunctionPointer<ReadIntent>(intent);
                break;
            }
        }
        return _readPose != null && _readPose(out float heading) == 1
            ? MathF.IEEERemainder(heading, 360f) : float.NaN;
    }

    private void Save()
    {
        if (_capture == null) return;
        string directory = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "akn");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{_captureKind}_steering_{Environment.ProcessId}_{++_saved}.csv");
        File.WriteAllText(path, _capture.ToString());
        if (_captureKind == "handoff") _savedHandoff = true;
        else if (_captureKind == "sprint") _savedRun = true;
        else _savedWalk = true;
        _capture = null;
        BmSDK.Framework.Debug.Log("AKVR locomotion trace saved to " + path);
    }
}
