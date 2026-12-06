using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;
using static AKVRCapeDiagnostics.CapePhysicsProbe;
using Debug = BmSDK.Framework.Debug;

namespace AKVRCapeDiagnostics;

// One-shot native physics experiment. Install with CapePhysicsProbe.cs for a trial.
[Script]
public sealed unsafe class CapePullTrial : Script
{
    private const string CapeMesh = "Batman_Cape_BM3_V2_Mesh.Mesh.Batman_BM3_V2_Skin_Cape";
    private const string PhysxHash = "1FDEBCDCBCFF5035546BD4E06AAB0244BF5ED1412D954BA870E5CE28BC1CB131";
    private const int LeftRecord = 9, LeftMeshBone = 10, RightRecord = 41, RightMeshBone = 42, CapeLink = 3;
    private const float PullDistance = .30f;
    private const long OutwardEnd = 1200, ForwardEnd = 2800, WrapEnd = 4800, ReleaseAt = 5500;
    private const long SettleMilliseconds = 600;
    private static readonly string ArmFile = Path.Combine(Path.GetTempPath(), "akvr-cape-pull.once");
    private IntPtr _image, _physics, _solver, _rightActor, _joint, _jointTable, _scene;
    private Vector3 _startPosition, _direction, _initialMeshPosition;
    private Vector3 _settleOrigin, _pawnOrigin, _previousPosition;
    private IntPtr _settlePawn;
    private float _settleYaw, _pawnYaw;
    private long _settleSince;
    private long _start, _last;
    private int _lastStage;
    private float _peak, _peakMesh;
    private bool _attempted, _released;

    public override void OnEnterMenu() => Stop("menu");
    public override void OnEnterGame() => Stop("world changed");
    public override void OnUnload() => Stop("unload");

    public override void OnTick()
    {
        if (_start == 0 && (_joint != IntPtr.Zero || !File.Exists(ArmFile))) return;

        try
        {
            var player = Game.GetPlayerController(0);
            if (player is not { IsValid: true, bCinematicMode: false } ||
                player.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0 } pawn ||
                pawn.Physics != Actor.EPhysics.PHYS_Walking || pawn.DrivenVehicle != null ||
                pawn.Velocity.LengthSquared() > 1f ||
                pawn.CapeSkeletalMesh is not { IsValid: true } mesh ||
                pawn.CapeComponent is not { IsValid: true } cape ||
                cape.CapeStateController is not { IsValid: true, IsInitialised: true } state ||
                !state.CapeStateName.ToString().EndsWith("Idle", StringComparison.Ordinal) ||
                cape.CapePhysics == IntPtr.Zero || cape.CapePhysics != state.CapePhysicsRef)
            {
                _settleSince = 0;
                Stop("idle state ended");
                return;
            }
            if (pawn.WorldInfo is not { IsValid: true, Pauser: null })
            {
                _settleSince = 0;
                Stop("world paused or unavailable");
                return;
            }

            long now = Environment.TickCount64;
            if (_start == 0)
            {
                if (!IsSettled(pawn, now)) return;
                File.Delete(ArmFile);
                _attempted = true;
                if (mesh.SkeletalMesh?.GetPathName() != CapeMesh || !BindModules())
                {
                    Stop("unsupported mesh or binary");
                    return;
                }
                _solver = cape.CapePhysics;
                _pawnOrigin = pawn.Location;
                _pawnYaw = pawn.Rotation.Yaw;
            }
            else if (pawn.Ptr != _settlePawn ||
                Vector3.DistanceSquared(pawn.Location, _pawnOrigin) > 4f ||
                YawDifference(pawn.Rotation.Yaw, _pawnYaw) > 5f)
            {
                Stop($"Batman moved: distance={Vector3.Distance(pawn.Location, _pawnOrigin):F2} " +
                    $"yawDegrees={YawDifference(pawn.Rotation.Yaw, _pawnYaw):F2}");
                return;
            }

            if (cape.CapePhysics != _solver || !Read(_solver + 0x84, out IntPtr scene) || scene == IntPtr.Zero ||
                !FindBody(LeftRecord, 0, CapeLink, LeftMeshBone, out IntPtr left) ||
                !FindBody(RightRecord, 6, CapeLink, RightMeshBone, out IntPtr right) ||
                (_rightActor != IntPtr.Zero && (_rightActor != right || _scene != scene)))
            {
                Stop("cape physics identity changed");
                return;
            }

            _rightActor = right;
            _scene = scene;
            var meshPosition = mesh.GetBoneLocation(mesh.GetBoneName(RightMeshBone), 0);
            IntPtr locked = IntPtr.Zero;
            var lockWrite = (delegate* unmanaged<IntPtr*, IntPtr, IntPtr>)(_image + 0x88BAC0);
            var unlockWrite = (delegate* unmanaged<IntPtr*, void>)(_image + 0x88BAF0);
            lockWrite(&locked, scene);
            try { Sample(now, left, right, scene, meshPosition); }
            finally { unlockWrite(&locked); }
        }
        catch (Exception error)
        {
            _attempted = true;
            Stop(error.GetType().Name);
        }
    }

    private bool IsSettled(RPawnPlayerBm pawn, long now)
    {
        Vector3 location = pawn.Location;
        float yaw = pawn.Rotation.Yaw;
        if (_settleSince == 0 || _settlePawn != pawn.Ptr ||
            Vector3.DistanceSquared(location, _settleOrigin) > 1f || YawDifference(yaw, _settleYaw) > 2.5f)
        {
            _settleSince = now;
            _settlePawn = pawn.Ptr;
            _settleOrigin = location;
            _settleYaw = yaw;
        }
        return now - _settleSince >= SettleMilliseconds;
    }

    private static float YawDifference(float first, float second) => MathF.Abs(MathF.IEEERemainder(first - second, 360f));

    private bool BindModules()
    {
        using var process = Process.GetCurrentProcess();
        var main = process.MainModule!;
        using var image = File.OpenRead(main.FileName);
        if (Convert.ToHexString(SHA256.HashData(image)) != InspectedExeHash) return false;
        foreach (ProcessModule module in process.Modules)
        {
            if (!string.Equals(module.ModuleName, "PhysX3_x64.dll", StringComparison.OrdinalIgnoreCase)) continue;
            using var physics = File.OpenRead(module.FileName);
            if (Convert.ToHexString(SHA256.HashData(physics)) != PhysxHash) return false;
            _image = main.BaseAddress;
            _physics = module.BaseAddress;
            return true;
        }
        return false;
    }

    private bool FindBody(int index, int chain, int link, int bone, out IntPtr actor)
    {
        actor = IntPtr.Zero;
        if (!Read(_solver + 0x18, out IntPtr records) || !Read(_solver + 0x20, out int count) ||
            count <= index || count > 512 || records == IntPtr.Zero) return false;
        IntPtr record = records + index * 0xC0;
        return Read(record + 0x28, out IntPtr owner) && owner == _solver &&
            Read(record + 0x34, out int actualChain) && actualChain == chain &&
            Read(record + 0x38, out int actualLink) && actualLink == link &&
            Read(record + 0x44, out int actualBone) && actualBone == bone &&
            Read(record + 0x48, out actor) && actor != IntPtr.Zero &&
            Read(actor, out IntPtr table) && table == _physics + 0x27ECC0;
    }

    private void Sample(long now, IntPtr left, IntPtr right, IntPtr scene, Vector3 meshPosition)
    {
        var table = (IntPtr*)(_physics + 0x27ECC0);
        var getScene = (delegate* unmanaged<IntPtr, IntPtr>)table[0x30 / 8];
        var getPose = (delegate* unmanaged<IntPtr, float*, IntPtr>)table[0xA0 / 8];
        var isKinematic = (delegate* unmanaged<IntPtr, int>)(_image + 0x9EC070);
        if (getScene(right) != scene || getScene(left) != scene || isKinematic(right) != 0)
        {
            ReleaseLocked();
            Stop("edge body unavailable or kinematic");
            return;
        }

        float* pose = stackalloc float[8];
        getPose(right, pose);
        var position = new Vector3(pose[4], pose[5], pose[6]);
        if (_start == 0)
        {
            getPose(left, pose);
            var lateral = position - new Vector3(pose[4], pose[5], pose[6]);
            lateral.Z = 0f;
            float width = lateral.Length();
            if (!float.IsFinite(width) || width < .1f || width > 3f)
            {
                Stop("invalid physical span");
                return;
            }
            _start = _last = now;
            _startPosition = position;
            _previousPosition = position;
            _initialMeshPosition = meshPosition;
            _direction = lateral / width;
            if (!CreateJoint(right, position))
            {
                ReleaseLocked();
                Stop("joint creation failed");
                return;
            }
            Debug.Log($"AKVR cape trial: right edge armed, link={CapeLink}, target={PullDistance:F3}, physical span={width:F3}");
            return;
        }

        long elapsed = now - _start;
        float displacement = Vector3.Dot(position - _startPosition, _direction);
        float meshDisplacement = Vector3.Dot(meshPosition - _initialMeshPosition, _direction);
        Vector3 forward = Vector3.Cross(_direction, Vector3.UnitZ);
        Vector3 outToSide = _direction * PullDistance;
        Vector3 outInFront = outToSide + forward * .55f + Vector3.UnitZ * .22f;
        Vector3 acrossChest = outInFront - _direction * .65f;
        if (elapsed >= ReleaseAt + 1200)
        {
            Debug.Log($"AKVR cape trial: peak={_peak:F3}, peakMesh={_peakMesh:F2}, " +
                $"settled={displacement:F3}, settledMesh={meshDisplacement:F2}");
            Stop("complete");
            return;
        }
        if (elapsed >= ReleaseAt)
        {
            if (!_released)
            {
                ReleaseLocked();
                Vector3 actual = position - _startPosition;
                Debug.Log($"AKVR cape trial: released error={Vector3.Distance(actual, acrossChest):F3} " +
                    $"lateral={displacement:F3} forward={Vector3.Dot(actual, forward):F3} up={actual.Z:F3}");
            }
            _released = true;
            return;
        }

        long sampleGap = now - _last;
        if (sampleGap == 0) return;
        float sampleStep = Vector3.Distance(position, _previousPosition);
        float travel = Vector3.Distance(position, _startPosition);
        string? failure = sampleGap is < 0 or > 125 ? "physics sample gap" :
            !float.IsFinite(travel) || !float.IsFinite(sampleStep) ? "non-finite physics sample" :
            sampleStep > .25f ? "cape position jump" :
            travel > .80f ? "cape moved beyond the trial envelope" : null;
        if (failure != null)
        {
            ReleaseLocked();
            Stop($"{failure}: gapMs={sampleGap} step={sampleStep:F3} travel={travel:F3} lateral={displacement:F3}");
            return;
        }
        _peak = MathF.Max(_peak, displacement);
        _peakMesh = MathF.Max(_peakMesh, meshDisplacement);
        Vector3 offset = elapsed < OutwardEnd ? Blend(Vector3.Zero, outToSide, elapsed, 0, OutwardEnd) :
            elapsed < ForwardEnd ? Blend(outToSide, outInFront, elapsed, OutwardEnd, ForwardEnd) :
            Blend(outInFront, acrossChest, elapsed, ForwardEnd, WrapEnd);
        int stage = elapsed < OutwardEnd ? 0 : elapsed < ForwardEnd ? 1 : elapsed < WrapEnd ? 2 : 3;
        if (stage != _lastStage)
        {
            Vector3 actual = position - _startPosition;
            Vector3 meshDelta = meshPosition - _initialMeshPosition;
            Debug.Log($"AKVR cape trial: stage={stage} error={Vector3.Distance(actual, offset):F3} " +
                $"lateral={displacement:F3} forward={Vector3.Dot(actual, forward):F3} up={actual.Z:F3} " +
                $"meshForward={Vector3.Dot(meshDelta, forward):F2}");
            _lastStage = stage;
        }
        float* targetFrame = stackalloc float[7] { 0, 0, 0, 1, offset.X, offset.Y, offset.Z };
        var setDriveTarget = (delegate* unmanaged<IntPtr, float*, void>)((IntPtr*)_jointTable)[0x150 / 8];
        setDriveTarget(_joint, targetFrame);
        _last = now;
        _previousPosition = position;
    }

    private static Vector3 Blend(Vector3 from, Vector3 to, long elapsed, long start, long end)
    {
        float t = Math.Clamp((float)(elapsed - start) / (end - start), 0f, 1f);
        return Vector3.Lerp(from, to, t * t * (3f - 2f * t));
    }

    private bool CreateJoint(IntPtr actor, Vector3 position)
    {
        // These are the factory and virtual methods used by the game's cape D6 drive.
        if (!Read(_image + 0x311DB68, out IntPtr physics) || physics == IntPtr.Zero ||
            !Read(_solver + 0x18, out IntPtr records) ||
            !Read(records + RightRecord * 0xC0 + 0x74, out IntPtr nativeDrive) || nativeDrive == IntPtr.Zero ||
            !Read(nativeDrive, out _jointTable) || _jointTable == IntPtr.Zero)
            return false;

        float* world = stackalloc float[7] { 0, 0, 0, 1, position.X, position.Y, position.Z };
        float* local = stackalloc float[7] { 0, 0, 0, 1, 0, 0, 0 };
        var create = (delegate* unmanaged<IntPtr, IntPtr, float*, IntPtr, float*, IntPtr>)(_image + 0x16B6D40);
        _joint = create(physics, IntPtr.Zero, world, actor, local);
        if (_joint == IntPtr.Zero) return false;
        if (!Read(_joint, out IntPtr table) || table != _jointTable) return false;

        var setMotion = (delegate* unmanaged<IntPtr, int, int, void>)((IntPtr*)table)[0xE8 / 8];
        for (int axis = 0; axis < 6; ++axis) setMotion(_joint, axis, 2);
        var setDrive = (delegate* unmanaged<IntPtr, int, float*, void>)((IntPtr*)table)[0x140 / 8];
        float* drive = stackalloc float[4] { 1200, 70, 180, BitConverter.Int32BitsToSingle(1) };
        for (int axis = 0; axis < 3; ++axis) setDrive(_joint, axis, drive);
        return true;
    }

    private void ReleaseLocked()
    {
        if (_joint == IntPtr.Zero) return;
        if (Read(_joint, out IntPtr table) && table == _jointTable)
        {
            var release = (delegate* unmanaged<IntPtr, void>)(*(IntPtr*)table);
            release(_joint);
        }
        _joint = IntPtr.Zero;
    }

    private void Stop(string reason)
    {
        if (_start == 0 && !_attempted) return;
        if (_joint != IntPtr.Zero && Read(_solver + 0x84, out IntPtr scene) && scene == _scene)
        {
            IntPtr locked = IntPtr.Zero;
            var lockWrite = (delegate* unmanaged<IntPtr*, IntPtr, IntPtr>)(_image + 0x88BAC0);
            var unlockWrite = (delegate* unmanaged<IntPtr*, void>)(_image + 0x88BAF0);
            lockWrite(&locked, _scene);
            try { ReleaseLocked(); }
            finally { unlockWrite(&locked); }
        }
        Debug.Log($"AKVR cape trial: stopped ({reason})");
        _start = 0;
        _settleSince = 0;
        _lastStage = 0;
        _peak = _peakMesh = 0f;
        _attempted = _released = false;
        _rightActor = _scene = IntPtr.Zero;
    }
}
