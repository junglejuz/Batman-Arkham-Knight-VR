using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;
using Debug = BmSDK.Framework.Debug;

namespace AKVRRoomscale;

[Script]
public sealed unsafe class CapeGrab : Script
{
    // Supported retail game and library. The cape actors are private to the game.
    private const string GameHash = "2684B84DEC2C31E5A00BFF070B00AE41D4FED4FC4BADE51E0D5BC64BFE1B83DB";
    private const string PhysXHash = "1FDEBCDCBCFF5035546BD4E06AAB0244BF5ED1412D954BA870E5CE28BC1CB131";
    private const string CapeAsset = "Batman_Cape_BM3_V2_Mesh.Mesh.Batman_BM3_V2_Skin_Cape";
    private const float PhysicsUnits = .02f;
    private const float Reach = 24f;
    private const float MaxPull = 1.45f;
    private const float MaxTargetSpeed = 4.0f;

    [StructLayout(LayoutKind.Sequential)]
    private struct GripPose { public Vector3 Position; public Quaternion Rotation; public uint Generation; }
    private readonly record struct Edge(int Record, IntPtr Actor, Vector3 Position);
    private sealed class Hold
    {
        public IntPtr Joint, Table, Actor;
        public int Record;
        public Vector3 Target, PickupCape, PickupTorso;
        public long NextReport;
        public uint Generation;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int ReadProcessMemory(IntPtr process, IntPtr address, void* buffer, nuint size, out nuint bytesRead);

    private readonly Hold?[] _holds = new Hold?[2];
    private IntPtr _image, _physics, _pawn, _solver, _scene, _sceneTable;
    private delegate* unmanaged<IntPtr, uint, uint, void> _offer;
    private delegate* unmanaged<IntPtr, uint> _readGrab;
    private delegate* unmanaged<uint, GripPose*, int> _readGrip;
    private string? _gameFlag;
    private long _nextFlagCheck, _lastSample;
    private bool _enabled, _faulted;

    public override void OnEnterMenu() => EndSession();
    public override void OnEnterGame() { _faulted = false; EndSession(); }
    public override void OnUnload() => EndSession();

    public override void OnTick()
    {
        long now = Environment.TickCount64;
        try
        {
            if (now >= _nextFlagCheck)
            {
                _nextFlagCheck = now + 250;
                _gameFlag ??= GameFlagPath();
                _enabled = File.Exists(_gameFlag);
            }
            if (!_enabled || _faulted) { EndSession(); return; }
            RPlayerController? player;
            try { player = Game.GetPlayerController(0); }
            catch { EndSession(); return; }
            if (player is not { IsValid: true, bCinematicMode: false } ||
                player.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0 } pawn ||
                pawn.WorldInfo is not { IsValid: true, Pauser: null } ||
                pawn.Physics != Actor.EPhysics.PHYS_Walking || pawn.DrivenVehicle != null ||
                pawn.CurrentSpecialMove != null || pawn.CombatMove != null || pawn.RemovingCombatMove != null ||
                pawn.bGliding || pawn.IsGrappling || pawn.IsLineLaunching ||
                pawn.Mesh is not { IsValid: true } body ||
                pawn.CapeSkeletalMesh is not { IsValid: true } mesh ||
                mesh.SkeletalMesh?.GetPathName() != CapeAsset ||
                pawn.CapeComponent is not { IsValid: true } cape ||
                cape.CapeStateController is not { IsValid: true, IsInitialised: true } state ||
                cape.CapePhysics == IntPtr.Zero || cape.CapePhysics != state.CapePhysicsRef ||
                !Read(cape.CapePhysics + 0x84, out IntPtr scene) || scene == IntPtr.Zero ||
                !Read(scene, out IntPtr sceneTable) || sceneTable == IntPtr.Zero)
            {
                EndSession();
                return;
            }

            if (_offer == null && !Bind())
            {
                _faulted = true;
                Debug.Log("AKVR cape grab disabled: unsupported game or runtime build");
                return;
            }

            if (_pawn != IntPtr.Zero && (_pawn != pawn.Ptr || _solver != cape.CapePhysics || _scene != scene ||
                now - _lastSample > 125))
            {
                EndSession();
                return;
            }

            float dt = _lastSample == 0 ? .016f : Math.Clamp((now - _lastSample) * .001f, 0f, .05f);
            _lastSample = now;
            _pawn = pawn.Ptr;
            _solver = cape.CapePhysics;
            _scene = scene;
            _sceneTable = sceneTable;

            var leftClavicle = body.GetBoneLocation(new FName("Bip01_L_Clavicle"));
            var rightClavicle = body.GetBoneLocation(new FName("Bip01_R_Clavicle"));
            var torsoRight = rightClavicle - leftClavicle;
            torsoRight.Z = 0f;
            if (!Finite(torsoRight) || torsoRight.LengthSquared() < 1f) { EndSession(); return; }
            torsoRight = Vector3.Normalize(torsoRight);
            var forward = Vector3.Cross(torsoRight, Vector3.UnitZ);
            var torso = (leftClavicle + rightClavicle) * .5f;
            uint requested = _readGrab(_pawn);
            uint eligible = 0, near = 0;
            var token = Lock(scene);
            try
            {
                for (int side = 0; side < 2; ++side)
                {
                    uint bit = 1u << side;
                    GripPose pose = default;
                    if (_readGrip((uint)side, &pose) == 0 || !TryPalm(body, side, out Vector3 palm))
                    {
                        Release(side);
                        continue;
                    }

                    var hold = _holds[side];
                    if (hold != null)
                    {
                        if ((requested & bit) == 0 || pose.Generation != hold.Generation ||
                            !TryEdge(mesh, hold.Record, side, out var current) || current.Actor != hold.Actor)
                        {
                            Release(side);
                            continue;
                        }
                        MoveJoint(hold, palm, torso, current.Position, dt, now, side);
                        eligible |= bit;
                        continue;
                    }

                    if (!FindNearEdge(mesh, side, palm, torso, torsoRight, forward, out var edge)) continue;
                    eligible |= bit;
                    near |= bit;
                    if ((requested & bit) != 0 && !Create(side, edge, torso, pose.Generation, mesh))
                    {
                        eligible &= ~bit;
                        near &= ~bit;
                    }
                }
            }
            finally { Unlock(&token); }
            _offer(_pawn, eligible, near);
        }
        catch (Exception error)
        {
            _faulted = true;
            EndSession();
            Debug.Log($"AKVR cape grab disabled: {error.GetType().Name}: {error.Message}");
        }
    }

    private string GameFlagPath()
    {
        using var process = Process.GetCurrentProcess();
        string? dir = Path.GetDirectoryName(process.MainModule?.FileName);
        return Path.Combine(dir ?? AppContext.BaseDirectory, "akn", "cape_grab.enable");
    }

    private bool Bind()
    {
        using var process = Process.GetCurrentProcess();
        var game = process.MainModule!;
        using var executable = File.OpenRead(game.FileName);
        if (Convert.ToHexString(SHA256.HashData(executable)) != GameHash) return false;
        foreach (ProcessModule module in process.Modules)
        {
            if (!string.Equals(module.ModuleName, "PhysX3_x64.dll", StringComparison.OrdinalIgnoreCase)) continue;
            using var library = File.OpenRead(module.FileName);
            if (Convert.ToHexString(SHA256.HashData(library)) != PhysXHash) return false;
            _physics = module.BaseAddress;
            break;
        }
        if (_physics == IntPtr.Zero) return false;
        var runtime = GetModuleHandleW("dinput8Hooked.dll");
        if (runtime == IntPtr.Zero) return false;
        _readGrab = (delegate* unmanaged<IntPtr, uint>)GetProcAddress(runtime, "akvr_cape_grab_hands");
        _readGrip = (delegate* unmanaged<uint, GripPose*, int>)GetProcAddress(runtime, "akvr_arm_ik_read_grip_pose");
        if (_readGrab == null || _readGrip == null) return false;
        _offer = (delegate* unmanaged<IntPtr, uint, uint, void>)GetProcAddress(runtime, "akvr_cape_grab_offer");
        _image = game.BaseAddress;
        return _offer != null;
    }

    private static bool TryPalm(SkeletalMeshComponent body, int side, out Vector3 palm)
    {
        string prefix = side == 0 ? "Bip01_L_" : "Bip01_R_";
        var wrist = body.GetBoneLocation(new FName(prefix + "Hand"));
        if (!Finite(wrist)) { palm = default; return false; }
        var middle = new FName(prefix + "Finger2");
        var ring = new FName(prefix + "Finger3");
        if (body.MatchRefBone(middle) >= 0 && body.MatchRefBone(ring) >= 0)
        {
            var knuckles = (body.GetBoneLocation(middle) + body.GetBoneLocation(ring)) * .5f;
            float length = Vector3.DistanceSquared(knuckles, wrist);
            if (float.IsFinite(length) && length is >= 4f and <= 324f)
            {
                palm = Vector3.Lerp(wrist, knuckles, .60f);
                return true;
            }
        }
        var elbow = body.GetBoneLocation(new FName(prefix + "Forearm"));
        Vector3 axis = wrist - elbow;
        palm = wrist;
        if (!Finite(axis) || axis.LengthSquared() < 1f) return false;
        palm += Vector3.Normalize(axis) * 5f;
        return true;
    }

    private bool FindNearEdge(SkeletalMeshComponent mesh, int side, Vector3 palm, Vector3 torso,
        Vector3 right, Vector3 forward, out Edge edge)
    {
        edge = default;
        Vector3 relative = palm - torso;
        if (Vector3.Dot(relative, forward) > 5f || Vector3.Dot(relative, right) * (side == 0 ? -1f : 1f) < 9f ||
            relative.Z is < -115f or > -40f) return false;
        float best = Reach * Reach;
        int first = side == 0 ? 8 : 40;
        for (int record = first; record <= first + 1; ++record)
        {
            if (!TryEdge(mesh, record, side, out Edge candidate)) continue;
            float distance = Vector3.DistanceSquared(palm, candidate.Position);
            if (distance > best) continue;
            edge = candidate;
            best = distance;
        }
        return edge.Actor != IntPtr.Zero;
    }

    private bool TryEdge(SkeletalMeshComponent mesh, int index, int side, out Edge edge)
    {
        edge = default;
        if (!Read(_solver + 0x18, out IntPtr records) || records == IntPtr.Zero ||
            !Read(_solver + 0x20, out int count) || count <= index || count > 512) return false;
        IntPtr record = records + index * 0xC0;
        int expectedLink = index - (side == 0 ? 6 : 38);
        if (!Read(record + 0x28, out IntPtr owner) || owner != _solver ||
            !Read(record + 0x34, out int chain) || chain != (side == 0 ? 0 : 6) ||
            !Read(record + 0x38, out int link) || link != expectedLink ||
            !Read(record + 0x44, out int bone) || bone != index + 1 ||
            !Read(record + 0x48, out IntPtr actor) || actor == IntPtr.Zero ||
            !Read(actor, out IntPtr table) || table != _physics + 0x27ECC0) return false;
        var getScene = (delegate* unmanaged<IntPtr, IntPtr>)((IntPtr*)table)[0x30 / 8];
        var isKinematic = (delegate* unmanaged<IntPtr, int>)(_image + 0x9EC070);
        if (getScene(actor) != _scene || isKinematic(actor) != 0 || mesh.SpaceBases.Count <= bone) return false;
        Vector3 position = mesh.GetBoneLocation(mesh.GetBoneName(bone));
        if (!Finite(position)) return false;
        edge = new Edge(index, actor, position);
        return true;
    }

    private bool Create(int side, Edge edge, Vector3 torso, uint generation, SkeletalMeshComponent mesh)
    {
        if (!Read(_image + 0x311DB68, out IntPtr physics) || physics == IntPtr.Zero ||
            !Read(_solver + 0x18, out IntPtr records) ||
            !Read(records + edge.Record * 0xC0 + 0x74, out IntPtr nativeDrive) || nativeDrive == IntPtr.Zero ||
            !Read(nativeDrive, out IntPtr table) || table == IntPtr.Zero) return false;

        var getPose = (delegate* unmanaged<IntPtr, float*, IntPtr>)((IntPtr*)(_physics + 0x27ECC0))[0xA0 / 8];
        float* pose = stackalloc float[8];
        getPose(edge.Actor, pose);
        Vector3 position = new(pose[4], pose[5], pose[6]);
        if (!Finite(position)) return false;
        Quaternion rotation = new(pose[0], pose[1], pose[2], pose[3]);
        float rotationLength = rotation.LengthSquared();
        if (!float.IsFinite(rotationLength) || rotationLength is < .95f or > 1.05f) return false;
        rotation = Quaternion.Normalize(rotation);

        // Use the actual edge point on the body when both poses agree in world space.
        // Keep the confirmed actor-center attachment if the cape scene uses a different origin.
        Vector3 physicsEdge = edge.Position * PhysicsUnits;
        float anchorDistance = Vector3.Distance(physicsEdge, position);
        bool edgeAnchor = float.IsFinite(anchorDistance) && anchorDistance <= .36f;
        Vector3 anchor = edgeAnchor ? physicsEdge : position;
        Vector3 localAnchor = Vector3.Transform(anchor - position, Quaternion.Conjugate(rotation));
        float* world = stackalloc float[7] { 0, 0, 0, 1, anchor.X, anchor.Y, anchor.Z };
        float* local = stackalloc float[7] { 0, 0, 0, 1, localAnchor.X, localAnchor.Y, localAnchor.Z };
        var create = (delegate* unmanaged<IntPtr, IntPtr, float*, IntPtr, float*, IntPtr>)(_image + 0x16B6D40);
        IntPtr joint = create(physics, IntPtr.Zero, world, edge.Actor, local);
        if (joint == IntPtr.Zero || !Read(joint, out IntPtr createdTable) || createdTable != table) return false;

        _holds[side] = new Hold { Joint = joint, Table = table, Actor = edge.Actor, Record = edge.Record,
            Generation = generation, PickupCape = edge.Position, PickupTorso = torso,
            NextReport = Environment.TickCount64 + 300 };
        var setMotion = (delegate* unmanaged<IntPtr, int, int, void>)((IntPtr*)table)[0xE8 / 8];
        for (int axis = 0; axis < 6; ++axis) setMotion(joint, axis, 2);
        var setDrive = (delegate* unmanaged<IntPtr, int, float*, void>)((IntPtr*)table)[0x140 / 8];
        float* drive = stackalloc float[4] { 1200, 70, 180, BitConverter.Int32BitsToSingle(1) };
        for (int axis = 0; axis < 3; ++axis) setDrive(joint, axis, drive);
        Debug.Log($"AKVR cape grab: held side={(side == 0 ? "left" : "right")} " +
            $"link={edge.Record - (side == 0 ? 6 : 38)} edgeAnchor={edgeAnchor} anchorDistance={anchorDistance:F3} " +
            $"ownerNoSee={mesh.bOwnerNoSee} hiddenGame={mesh.HiddenGame}");
        return true;
    }

    private static void MoveJoint(Hold hold, Vector3 palm, Vector3 torso, Vector3 capeEdge, float dt, long now, int side)
    {
        Vector3 bodyTravel = (torso - hold.PickupTorso) * PhysicsUnits;
        Vector3 handTravel = (palm - hold.PickupCape) * PhysicsUnits - bodyTravel;
        Vector3 desired = bodyTravel + Limit(handTravel, MaxPull);
        hold.Target += Limit(desired - hold.Target, dt * MaxTargetSpeed);
        var v = hold.Target;
        float* target = stackalloc float[7] { 0, 0, 0, 1, v.X, v.Y, v.Z };
        var move = (delegate* unmanaged<IntPtr, float*, void>)((IntPtr*)hold.Table)[0x150 / 8];
        move(hold.Joint, target);
        if (now >= hold.NextReport)
        {
            hold.NextReport = now + 500;
            Debug.Log($"AKVR cape grab: side={side} handGap={Vector3.Distance(palm, capeEdge):F1} " +
                $"targetGap={Vector3.Distance(desired, hold.Target) / PhysicsUnits:F1} " +
                $"reachLimited={handTravel.LengthSquared() > MaxPull * MaxPull}");
        }
    }

    private static Vector3 Limit(Vector3 value, float max)
    {
        float length = value.Length();
        return length > max ? value * (max / length) : value;
    }

    private void Release(int side)
    {
        var hold = _holds[side];
        _holds[side] = null;
        if (hold == null || !Read(hold.Joint, out IntPtr table) || table != hold.Table) return;
        var release = (delegate* unmanaged<IntPtr, void>)(*(IntPtr*)table);
        release(hold.Joint);
        Debug.Log($"AKVR cape grab: released side={(side == 0 ? "left" : "right")}");
    }

    private void EndSession()
    {
        if (_pawn != IntPtr.Zero && _offer != null) _offer(IntPtr.Zero, 0, 0);
        if (_holds[0] != null || _holds[1] != null)
        {
            if (Read(_scene, out IntPtr table) && table == _sceneTable &&
                Read(_solver + 0x84, out IntPtr scene) && scene == _scene)
            {
                var token = Lock(_scene);
                try { Release(0); Release(1); }
                finally { Unlock(&token); }
            }
            else
            {
                Array.Clear(_holds);
                _faulted = true;
                Debug.Log("AKVR cape grab disabled after the physics scene changed during a hold");
            }
        }
        _pawn = _solver = _scene = _sceneTable = IntPtr.Zero;
        _lastSample = 0;
    }

    private IntPtr Lock(IntPtr scene)
    {
        IntPtr token = IntPtr.Zero;
        var f = (delegate* unmanaged<IntPtr*, IntPtr, IntPtr>)(_image + 0x88BAC0);
        f(&token, scene);
        return token;
    }

    private void Unlock(IntPtr* token)
    {
        var f = (delegate* unmanaged<IntPtr*, void>)(_image + 0x88BAF0);
        f(token);
    }

    private static bool Read<T>(IntPtr address, out T value) where T : unmanaged
    {
        T copy = default;
        nuint size = (nuint)sizeof(T);
        bool ok = ReadProcessMemory(new IntPtr(-1), address, &copy, size, out nuint read) != 0 && read == size;
        value = ok ? copy : default;
        return ok;
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
