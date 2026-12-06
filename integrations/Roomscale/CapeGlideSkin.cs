using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Rigidly pivots Batman's native stretched gliding cape wings from his shoulders
// to follow his IK-tracked arms (up/down, forward/back, wing tilt) via the
// rigid-rotation mode of akvr_cape_skin_publish, preserving 100% of the native
// bat-wing glider geometry with zero crumpling or deformation.
[Script]
public sealed unsafe class CapeGlideSkin : Script
{
    private const int Chains = 7, Links = 10, WordsPerChain = 18;
    private const uint RigidFlag = 0x80000000u;
    private static readonly FName LeftShoulder = new("Bip01_L_UpperArm");
    private static readonly FName RightShoulder = new("Bip01_R_UpperArm");
    private static readonly FName LeftHand = new("Bip01_L_Hand");
    private static readonly FName RightHand = new("Bip01_R_Hand");

    [StructLayout(LayoutKind.Sequential)]
    private struct Pose
    {
        public uint count, traceChain;
        public fixed int chain[Chains * WordsPerChain];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private delegate* unmanaged<nint, int> _bind;
    private delegate* unmanaged<nint, Pose*, void> _publish;
    private delegate* unmanaged<int> _gesturePhase;
    private long _nextResolve;
    private bool _resolved;

    private RPawnPlayerBm? _pawn;
    private RCapeComponent? _cape;
    private RCapeSkeletalMeshComponent? _mesh;
    private RCapeSkeletalMeshComponent.ECapeBoundsCalculationType _oldBounds;
    private float _oldRadius;
    private bool _hidden, _ownerHidden, _ignoreOwner, _ignoreList, _alwaysUpdate, _forceUpdate, _colorDisabled, _depthDisabled;
    private bool _active;
    private long _startedAt, _lastTick;
    private float _glideBlend;
    private Quaternion _smoothLeft = Quaternion.Identity, _smoothRight = Quaternion.Identity;
    private readonly Vector3[] _refChainLocal = new Vector3[Chains];
    private bool _haveRef;
    private Pose _pose;
    private readonly FName[] _rootNames = new FName[Chains];
    private readonly FName[] _midNames = new FName[Chains];
    private readonly FName[] _tipNames = new FName[Chains];

    public override void OnLoad() => End();
    public override void OnEnterMenu() => End();
    public override void OnEnterGame() => End();
    public override void OnUnload() => End();

    private void Resolve()
    {
        if (_resolved || Environment.TickCount64 < _nextResolve) return;
        _nextResolve = Environment.TickCount64 + 1000;
        if (!CapeStunPhysics.VerifyGame()) { _resolved = true; return; }
        foreach (var name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            var module = GetModuleHandleW(name);
            if (module == IntPtr.Zero) continue;
            var bind = GetProcAddress(module, "akvr_cape_skin_bind");
            var publish = GetProcAddress(module, "akvr_cape_skin_publish");
            if (bind == IntPtr.Zero || publish == IntPtr.Zero) continue;
            _bind = (delegate* unmanaged<nint, int>)bind;
            _publish = (delegate* unmanaged<nint, Pose*, void>)publish;
            var phase = GetProcAddress(module, "akvr_cape_gesture_phase");
            if (phase != IntPtr.Zero) _gesturePhase = (delegate* unmanaged<int>)phase;
            _resolved = true;
            Debug.Log("AKVR glide cape skin bridge ready.");
            break;
        }
    }

    private bool Begin(RPawnPlayerBm owner, RCapeComponent native, RCapeSkeletalMeshComponent source, long now)
    {
        End();
        if (_bind == null || _publish == null) return false;
        var bones = source.SpaceBases;
        if (bones.Count is < 50 or > 512 || bones.Count > bones.Capacity || bones.Stride != 32) return false;

        _pose = default;
        _pose.count = Chains;
        _pose.traceChain = RigidFlag;
        Span<bool> mapped = stackalloc bool[bones.Count];
        mapped.Clear();
        fixed (int* data = _pose.chain)
        {
            for (int chain = 0; chain < Chains; ++chain)
            {
                int* row = data + chain * WordsPerChain;
                int size = 0;
                for (int link = 0; link < Links; ++link)
                {
                    int index = source.MatchRefBone(new FName($"Bone_Cape_{chain + 1}_{link:00}"));
                    if (index < 0 || index >= bones.Count || mapped[index]) break;
                    mapped[index] = true;
                    row[size++] = index;
                }
                if (size < 7) return false;
                row[Links] = size;
                int tip = size - 1;
                int mid = (tip + 1) / 2;
                _rootNames[chain] = new FName($"Bone_Cape_{chain + 1}_00");
                _midNames[chain] = new FName($"Bone_Cape_{chain + 1}_{mid:00}");
                _tipNames[chain] = new FName($"Bone_Cape_{chain + 1}_{tip:00}");
            }
        }

        _pawn = owner;
        _cape = native;
        _mesh = source;
        _hidden = source.HiddenGame;
        _ownerHidden = source.bOwnerNoSee;
        _ignoreOwner = source.bIgnoreOwnerHidden;
        _ignoreList = source.bIgnoreHiddenActorsMembership;
        _alwaysUpdate = source.bUpdateSkelWhenNotRendered;
        _forceUpdate = source.bForceMeshObjectUpdate;
        _colorDisabled = source.bDisableColourWrites;
        _depthDisabled = native.bDisableDepthBias;
        _oldBounds = source.CapeBoundsCalculationType;
        _oldRadius = source.LooseCapeBoundsRadius;
        _active = true;
        _startedAt = now;
        _lastTick = now;
        _glideBlend = 0.15f;
        _smoothLeft = Quaternion.Identity;
        _smoothRight = Quaternion.Identity;
        _haveRef = false;

        source.bIgnoreHiddenActorsMembership = true;
        if (_ownerHidden) source.SetOwnerNoSee(false);
        if (!_ignoreOwner) source.SetIgnoreOwnerHidden(true);
        if (_hidden) source.SetHidden(false);
        if (_colorDisabled) source.SetDisableColourWrites(false);
        if (!_depthDisabled)
        {
            native.bDisableDepthBias = true;
            native.UpdateSkeletalMeshDepthBias();
        }
        source.bUpdateSkelWhenNotRendered = true;
        source.CapeBoundsCalculationType = RCapeSkeletalMeshComponent.ECapeBoundsCalculationType.CAPEBOUNDSCALCULATION_Loose;
        source.LooseCapeBoundsRadius = Math.Max(_oldRadius, 260f);
        source.ForceUpdate(bTransformOnly: false);
        source.bForceMeshObjectUpdate = true;

        if (_bind(source.Ptr) == 0)
        {
            End();
            return false;
        }
        return true;
    }

    private void End()
    {
        if (!_active) return;
        _active = false;
        if (_publish != null) _publish(0, null);
        try
        {
            if (_mesh is { IsValid: true } current)
            {
                current.bIgnoreHiddenActorsMembership = _ignoreList;
                current.SetOwnerNoSee(_ownerHidden);
                current.SetIgnoreOwnerHidden(_ignoreOwner);
                current.SetHidden(_hidden);
                current.SetDisableColourWrites(_colorDisabled);
                current.bUpdateSkelWhenNotRendered = _alwaysUpdate;
                current.bForceMeshObjectUpdate = _forceUpdate;
                current.CapeBoundsCalculationType = _oldBounds;
                current.LooseCapeBoundsRadius = _oldRadius;
            }
            if (_cape is { IsValid: true } native && !_depthDisabled)
            {
                native.bDisableDepthBias = false;
                native.UpdateSkeletalMeshDepthBias();
            }
        }
        catch { }
        _pawn = null;
        _cape = null;
        _mesh = null;
    }

    private static bool Finite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static Quaternion FromToClamped(Vector3 from, Vector3 to, float maxAngleRad)
    {
        float fLen = from.Length(), tLen = to.Length();
        if (fLen < 1e-4f || tLen < 1e-4f) return Quaternion.Identity;
        from /= fLen;
        to /= tLen;
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        float angle = MathF.Acos(dot);
        if (angle < 1e-4f) return Quaternion.Identity;
        Vector3 axis = Vector3.Cross(from, to);
        float axisLen = axis.Length();
        if (axisLen < 1e-4f) return Quaternion.Identity;
        return Quaternion.CreateFromAxisAngle(axis / axisLen, MathF.Min(angle, maxAngleRad));
    }

    public override void OnTick()
    {
        Resolve();
        if (_bind == null || _publish == null) return;

        try
        {
            RPlayerController? controller;
            try { controller = Game.GetPlayerController(0); }
            catch { End(); return; }

            if (controller is not { IsValid: true, bCinematicMode: false } ||
                controller.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0 } pawn ||
                !pawn.bGliding ||
                pawn.IsLineLaunching || controller.bInGlideKickPose ||
                pawn.Mesh is not { IsValid: true } body ||
                pawn.CapeComponent is not { IsValid: true } cape ||
                cape.ClothSkeletalMesh is not { IsValid: true } capeMesh)
            {
                End();
                return;
            }

            long now = Environment.TickCount64;
            if (!_active || _pawn?.Ptr != pawn.Ptr || _cape?.Ptr != cape.Ptr || _mesh?.Ptr != capeMesh.Ptr)
            {
                if (!Begin(pawn, cape, capeMesh, now)) return;
            }

            Vector3 lShoulder = body.GetBoneLocation(LeftShoulder);
            Vector3 rShoulder = body.GetBoneLocation(RightShoulder);
            Vector3 lHand = body.GetBoneLocation(LeftHand);
            Vector3 rHand = body.GetBoneLocation(RightHand);
            if (!Finite(lShoulder) || !Finite(rShoulder) || !Finite(lHand) || !Finite(rHand))
                return;

            Vector3 right = rShoulder - lShoulder;
            if (right.LengthSquared() < 1f) return;
            right = Vector3.Normalize(right);

            Span<Vector3> roots = stackalloc Vector3[Chains];
            Span<Vector3> nativeMid = stackalloc Vector3[Chains];
            Span<Vector3> nativeTip = stackalloc Vector3[Chains];
            for (int i = 0; i < Chains; ++i)
            {
                roots[i] = capeMesh.GetBoneLocation(_rootNames[i]);
                nativeMid[i] = capeMesh.GetBoneLocation(_midNames[i]);
                nativeTip[i] = capeMesh.GetBoneLocation(_tipNames[i]);
                if (!Finite(roots[i]) || !Finite(nativeMid[i]) || !Finite(nativeTip[i])) return;
            }

            bool chain0IsLeft = Vector3.Dot(roots[0] - roots[Chains - 1], right) < 0f;
            int leftChain = chain0IsLeft ? 0 : Chains - 1;
            int rightChain = chain0IsLeft ? Chains - 1 : 0;

            // Compute pure rigid shoulder-pivoted rotations in capeMesh component space.
            // Low-pass filter the native wing reference (200 ms) to ignore cloth wind
            // flutter and smooth the wing rotations (50 ms) for jitter-free flight.
            var capeAtom = capeMesh.LocalToWorldBoneAtom;
            Quaternion capeRot = new Quaternion(capeAtom.Rotation.X, capeAtom.Rotation.Y, capeAtom.Rotation.Z, capeAtom.Rotation.W);
            float rotLenSq = capeRot.LengthSquared();
            if (!float.IsFinite(rotLenSq) || rotLenSq < 0.9f || rotLenSq > 1.1f) return;
            Quaternion invCapeRot = Quaternion.Conjugate(Quaternion.Normalize(capeRot));

            Vector3 armLeftLocal = Vector3.Transform(lHand - lShoulder, invCapeRot);
            Vector3 armRightLocal = Vector3.Transform(rHand - rShoulder, invCapeRot);
            if (armLeftLocal.LengthSquared() < 1f || armRightLocal.LengthSquared() < 1f) return;

            float dtMs = Math.Clamp(now - _lastTick, 1f, 50f);
            _lastTick = now;
            float refAlpha = 1f - MathF.Exp(-dtMs / 250f);
            for (int i = 0; i < Chains; ++i)
            {
                Vector3 rawLocal = Vector3.Transform(nativeMid[i] - roots[i], invCapeRot);
                if (rawLocal.LengthSquared() < 1e-4f) return;
                rawLocal = Vector3.Normalize(rawLocal);
                _refChainLocal[i] = _haveRef
                    ? Vector3.Normalize(Vector3.Lerp(_refChainLocal[i], rawLocal, refAlpha))
                    : rawLocal;
            }
            _haveRef = true;

            const float maxWingAngle = 55f * MathF.PI / 180f;
            Quaternion rawLeft = FromToClamped(_refChainLocal[leftChain], armLeftLocal, maxWingAngle);
            Quaternion rawRight = FromToClamped(_refChainLocal[rightChain], armRightLocal, maxWingAngle);
            float smooth = 1f - MathF.Exp(-dtMs / 50f);
            _smoothLeft = Quaternion.Slerp(_smoothLeft, rawLeft, smooth);
            _smoothRight = Quaternion.Slerp(_smoothRight, rawRight, smooth);
            Quaternion qLeft = _smoothLeft;
            Quaternion qRight = _smoothRight;
            Quaternion qCenter = Quaternion.Slerp(Quaternion.Identity, Quaternion.Slerp(qLeft, qRight, 0.5f), 0.65f);

            bool diving = _gesturePhase != null && _gesturePhase() == 8;
            float blendTau = diving ? 90f : 110f;
            float blendAlpha = 1f - MathF.Exp(-dtMs / blendTau);
            _glideBlend += ((diving ? 0f : 1f) - _glideBlend) * blendAlpha;
            if (diving && _glideBlend < 0.02f)
            {
                _publish(0, null);
                return;
            }
            float ramp = Math.Clamp(_glideBlend, 0f, 1f);

            fixed (Pose* sample = &_pose)
            {
                for (int i = 0; i < Chains; ++i)
                {
                    float u = chain0IsLeft ? (i / 6f) : ((6 - i) / 6f);
                    Quaternion q = u <= 0.5f
                        ? Quaternion.Slerp(qLeft, qCenter, u * 2f)
                        : Quaternion.Slerp(qCenter, qRight, (u - 0.5f) * 2f);

                    Vector3 localDir = Vector3.Normalize(Vector3.Transform(_refChainLocal[i], q));

                    float* guide = (float*)(sample->chain + i * WordsPerChain + Links + 1);
                    guide[0] = localDir.X; guide[1] = localDir.Y; guide[2] = localDir.Z;
                    guide[3] = localDir.X; guide[4] = localDir.Y; guide[5] = localDir.Z;
                    guide[6] = ramp;
                }
                _publish(capeMesh.Ptr, sample);
            }
        }
        catch (Exception ex)
        {
            Debug.Log("AKVR glide cape skin stopped: " + ex.Message);
            End();
        }
    }
}
