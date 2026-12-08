using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// Drives the rendered cape during dashes and glide deployment, then returns
// steady flight to the existing arm-driven wing rotation.
[Script]
public sealed unsafe class CapeGlideSkin : Script
{
    private const int Chains = 7, Links = 10, WordsPerChain = 18;
    private const uint RigidFlag = 0x80000000u;
    private const float ShadowGlideIntroMs = 700f;
    private const float ShadowGlideHandoffMs = 155f;
    private const float ShadowDashReleaseMs = 115f;
    private const float ShadowDashWeight = 0.78f;
    private const string ShadowGuideFile = "akvr_shadow_cape_guides.json";
    private sealed record ShadowGuides(int Version, Dictionary<string, float[][]> Tracks);
    private static CapeGlideSkin? instance;
    private ShadowGuides? _shadow;
    private bool _shadowRead, _dash;
    private float[][]? _lastDashTrack;
    private float _lastDashPhase, _lastDashWeight;
    private long _dashReleaseAt;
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

    public override void Main() => instance = this;
    public override void OnLoad() { End(); instance = this; }
    public override void OnEnterMenu() => End();
    public override void OnEnterGame() => End();
    public override void OnUnload() { End(); if (instance == this) instance = null; }

    internal static void ReleaseForStun() => instance?.End();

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

    private bool Begin(RPawnPlayerBm owner, RCapeComponent native, RCapeSkeletalMeshComponent source, long now, bool dash)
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
        _dash = dash;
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
        if (_publish != null && !CapeStunSkin.OwnsRenderGuide) _publish(0, null);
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
        _lastDashTrack = null;
        _dashReleaseAt = 0;
    }

    private static bool Finite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private float[][]? ShadowTrack(string name)
    {
        if (!_shadowRead)
        {
            _shadowRead = true;
            try
            {
                string? bin = Path.GetDirectoryName(Environment.ProcessPath);
                if (bin != null)
                {
                    var file = new FileInfo(Path.Combine(bin, ShadowGuideFile));
                    if (file.Exists && file.Length is > 0 and < 500_000)
                    {
                        using var stream = file.OpenRead();
                        var data = JsonSerializer.Deserialize<ShadowGuides>(stream);
                        if (data is { Version: 1, Tracks.Count: 4 })
                        {
                            foreach (var frames in data.Tracks.Values)
                            {
                                if (frames is not { Length: >= 2 and <= 90 }) return null;
                                foreach (var frame in frames)
                                    if (frame is not { Length: Chains * 6 } ||
                                        !Array.TrueForAll(frame, value => float.IsFinite(value) && MathF.Abs(value) <= 1.01f))
                                        return null;
                            }
                            _shadow = data;
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (JsonException) { }
        }
        return _shadow is { } library && library.Tracks.TryGetValue(name, out var track) ? track : null;
    }

    private static Vector3 Direction(float[] frame, int offset, Vector3 forward, Vector3 right, Vector3 up) =>
        forward * frame[offset] + right * frame[offset + 1] + up * frame[offset + 2];

    private static Vector3 UnitOr(Vector3 direction, Vector3 fallback) =>
        direction.LengthSquared() > 0.0001f ? Vector3.Normalize(direction) : fallback;

    private static float Smooth01(float value)
    {
        float t = Math.Clamp(value, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private void PublishDash(nint mesh, float[][] track, float phase, float weight, bool leftFirst, Vector3 right,
        ReadOnlySpan<Vector3> roots, ReadOnlySpan<Vector3> mids, ReadOnlySpan<Vector3> tips)
    {
        Vector3 forward = UnitOr(Vector3.Cross(right, Vector3.UnitZ), Vector3.UnitX);
        Vector3 up = Vector3.Normalize(Vector3.Cross(forward, right));
        float frame = phase * (track.Length - 1);
        int first = (int)frame;
        var a = track[first];
        var b = track[Math.Min(first + 1,track.Length - 1)];
        _pose.traceChain = 0;
        fixed (Pose* sample = &_pose)
        {
            for (int i = 0; i < Chains; ++i)
            {
                int index = (leftFirst ? i : Chains - 1 - i) * 6;
                Vector3 mid = SampleAim(a, b, index, frame - first, forward, right, up, mids[i] - roots[i]);
                Vector3 hem = SampleAim(a, b, index + 3, frame - first, forward, right, up, tips[i] - mids[i]);
                WriteGuide(sample, i, roots[i] + mid, roots[i] + mid + hem, weight * ShadowDashWeight);
            }
            _publish(mesh, sample);
        }
    }

    private static Vector3 SampleAim(float[] a, float[] b, int index, float fraction,
        Vector3 forward, Vector3 right, Vector3 up, Vector3 native) =>
        UnitOr(Vector3.Lerp(Direction(a, index, forward, right, up), Direction(b, index, forward, right, up), fraction),
            UnitOr(native, -up)) * native.Length();

    private static void WriteGuide(Pose* sample, int chain, Vector3 mid, Vector3 hem, float weight)
    {
        float* guide = (float*)(sample->chain + chain * WordsPerChain + Links + 1);
        guide[0] = mid.X; guide[1] = mid.Y; guide[2] = mid.Z;
        guide[3] = hem.X; guide[4] = hem.Y; guide[5] = hem.Z;
        guide[6] = weight;
    }

    private static Vector3 IntroSegment(float[] a, float[] b, float[] end, int index, float fraction,
        Vector3 forward, Vector3 right, Vector3 up, Vector3 target)
    {
        Vector3 terminal = Direction(end, index, forward, right, up);
        Vector3 authored = SampleAim(a, b, index, fraction, forward, right, up, target);
        var alignment = FromToClamped(terminal, target, MathF.PI);
        return Vector3.Transform(authored, alignment);
    }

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
                controller.IsPaused() || CapeStunSkin.OwnsRenderGuide ||
                controller.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0 } pawn ||
                pawn.IsLineLaunching || (controller.bInGlideKickPose && !EnemyGlideKick.Owns(pawn)) ||
                pawn.Mesh is not { IsValid: true } body ||
                pawn.CapeComponent is not { IsValid: true } cape ||
                cape.ClothSkeletalMesh is not { IsValid: true } capeMesh)
            {
                End();
                return;
            }

            bool dash = false;
            float[][]? dashTrack = null;
            float dashPhase = 0f, dashWeight = 0f;
            long now = Environment.TickCount64;
            bool releaseForKick = EnemyGlideKick.Owns(pawn);
            if (!pawn.bGliding && !(releaseForKick && _active && !_dash))
            {
                if (BatmanGestureAnimation.TryReadDodgeCape(pawn, out var direction, out dashPhase, out dashWeight))
                    dashTrack = ShadowTrack(direction switch
                    {
                        ReactionGesture.DodgeLeft => "DodgeLeft",
                        ReactionGesture.DodgeRight => "DodgeRight",
                        _ => "DodgeBack"
                    });
                if (dashTrack != null) _dashReleaseAt = 0;
                else if (_active && _dash && _pawn?.Ptr == pawn.Ptr && _mesh?.Ptr == capeMesh.Ptr &&
                    _lastDashTrack != null && _lastDashWeight > 0.008f)
                {
                    if (_dashReleaseAt == 0) _dashReleaseAt = now;
                    dashWeight = _lastDashWeight * (1f - Smooth01((now - _dashReleaseAt) / ShadowDashReleaseMs));
                    dashTrack = dashWeight > 0.001f ? _lastDashTrack : null;
                    dashPhase = _lastDashPhase;
                }
                if (dashTrack == null)
                {
                    End();
                    return;
                }
                dash = true;
            }

            if (!_active || _dash != dash || _pawn?.Ptr != pawn.Ptr || _cape?.Ptr != cape.Ptr || _mesh?.Ptr != capeMesh.Ptr)
            {
                if (!Begin(pawn, cape, capeMesh, now, dash)) return;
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
            if (dashTrack != null)
            {
                if (_dashReleaseAt == 0)
                {
                    _lastDashTrack = dashTrack;
                    _lastDashPhase = dashPhase;
                    _lastDashWeight = dashWeight;
                }
                PublishDash(capeMesh.Ptr, dashTrack, dashPhase, dashWeight, chain0IsLeft, right, roots, nativeMid, nativeTip);
                return;
            }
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

            bool diving = releaseForKick || (_gesturePhase != null && _gesturePhase() == 8);
            float blendTau = diving ? 90f : 110f;
            float blendAlpha = 1f - MathF.Exp(-dtMs / blendTau);
            _glideBlend += ((diving ? 0f : 1f) - _glideBlend) * blendAlpha;
            if (diving && _glideBlend < 0.02f)
            {
                _publish(0, null);
                return;
            }
            float ramp = Math.Clamp(_glideBlend, 0f, 1f);
            float intro = (now - _startedAt) / ShadowGlideIntroMs;
            var introTrack = !diving && intro < 1f ? ShadowTrack("GlideIntro") : null;
            float handoff = Smooth01((now - _startedAt - (ShadowGlideIntroMs - ShadowGlideHandoffMs)) / ShadowGlideHandoffMs);
            float frame = introTrack == null ? 0f : Math.Clamp(intro, 0f, 1f) * (introTrack.Length - 1);
            int first = (int)frame;
            Vector3 forward = UnitOr(Vector3.Cross(right, Vector3.UnitZ), Vector3.UnitX);
            Vector3 up = Vector3.Normalize(Vector3.Cross(forward, right));
            _pose.traceChain = introTrack == null ? RigidFlag : 0;

            fixed (Pose* sample = &_pose)
            {
                for (int i = 0; i < Chains; ++i)
                {
                    float u = chain0IsLeft ? (i / 6f) : ((6 - i) / 6f);
                    Quaternion q = u <= 0.5f
                        ? Quaternion.Slerp(qLeft, qCenter, u * 2f)
                        : Quaternion.Slerp(qCenter, qRight, (u - 0.5f) * 2f);

                    Vector3 localDir = Vector3.Normalize(Vector3.Transform(_refChainLocal[i], q));

                    if (introTrack == null)
                    {
                        WriteGuide(sample, i, localDir, localDir, ramp);
                        continue;
                    }
                    int index = (chain0IsLeft ? i : Chains - 1 - i) * 6;
                    var a = introTrack[first];
                    var b = introTrack[Math.Min(first + 1, introTrack.Length - 1)];
                    Vector3 midNative = nativeMid[i] - roots[i];
                    Vector3 hemNative = nativeTip[i] - nativeMid[i];
                    Vector3 worldDir = Vector3.Transform(localDir, Quaternion.Conjugate(invCapeRot));
                    var armTurn = FromToClamped(midNative, worldDir, 55f * MathF.PI / 180f);
                    Vector3 steadyMid = Vector3.Transform(midNative, armTurn);
                    Vector3 steadyHem = Vector3.Transform(hemNative, armTurn);
                    var mid = IntroSegment(a, b, introTrack[^1], index, frame-first, forward, right, up,
                        steadyMid);
                    var hem = IntroSegment(a, b, introTrack[^1], index+3, frame-first, forward, right, up,
                        steadyHem);
                    mid = Vector3.Lerp(mid, steadyMid, handoff);
                    hem = Vector3.Lerp(hem, steadyHem, handoff);
                    WriteGuide(sample, i, roots[i] + mid, roots[i] + mid + hem, Smooth01(intro * 10f) * ramp);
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
