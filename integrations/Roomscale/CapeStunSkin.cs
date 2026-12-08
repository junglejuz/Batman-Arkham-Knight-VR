using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;

namespace AKVRRoomscale;

internal sealed unsafe class CapeStunSkin
{
    private const int Chains = 7, Links = 10, WordsPerChain = 18;
    private static readonly FName[] Hand = { new("Bip01_L_Hand"), new("Bip01_R_Hand") };
    private static readonly FName LeftRoot = new("Bone_Cape_1_00"), RightRoot = new("Bone_Cape_7_00");
    private static CapeStunSkin? armGuide;
    internal static bool OwnsRenderGuide { get; private set; }
    private delegate* unmanaged<nint, int> bind;
    private delegate* unmanaged<nint, Pose*, void> publish;
    private delegate* unmanaged<Trace*, int> trace;
    private delegate* unmanaged<SpanTrace*, int> traceSpan;
    private delegate* unmanaged<nint, ContactPose*, int> readContact;
    private RPawnPlayerBm? pawn;
    private RCapeComponent? cape;
    private RCapeSkeletalMeshComponent? mesh;
    private RCapeSkeletalMeshComponent.ECapeBoundsCalculationType oldBounds;
    private float oldRadius;
    private bool hidden, ownerHidden, ignoreOwner, ignoreList, alwaysUpdate, forceUpdate, colorDisabled, depthDisabled;
    private bool modified, usingHand, reported, haveTrackedWrist;
    private int direction, lead, armSamples;
    private Vector3 eyeOffset, forward, right, wristStart, trackedStart, trackedWrist, wristTarget;
    private float nearScale, reachScale, armWeight, wristBank;
    private Quaternion wristEntry;
    private long armTick;
    private nint armMesh;
    private Pose pose;
    private Action<string>? write;
    private ulong lastSerial;
    private int uploads;
    private float maxPhysics, maxUploaded, maxHem, maxSpan, maxAngle;
    private readonly Vector3[] edgeEdits = new Vector3[Chains];
    private readonly Vector3[] ribEdits = new Vector3[Chains];
    private readonly bool[] ridgeEnabled = new bool[Chains];
    private readonly float[] tipFlares = new float[Chains];
    private float widthScale = 1f;
    private bool continuousRibs;

    [StructLayout(LayoutKind.Sequential)]
    private struct Pose
    {
        public uint count, traceChain;
        public fixed int chain[Chains * WordsPerChain];
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Trace
    {
        public ulong serial;
        public Vector3 root, middle, hem, uploadedRoot, uploadedMiddle, uploadedHem;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SpanTrace
    {
        public ulong serial;
        public Vector3 left, right;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ContactPose
    {
        public nint mesh;
        public long guideTick, sampleTick;
        public uint count;
        public fixed float points[Chains * 9];
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    internal void Bind(nint module)
    {
        if (sizeof(Pose) != 512 || sizeof(Trace) != 80 || !CapeStunPhysics.VerifyGame()) return;
        bind = (delegate* unmanaged<nint, int>)GetProcAddress(module, "akvr_cape_skin_bind");
        publish = (delegate* unmanaged<nint, Pose*, void>)GetProcAddress(module, "akvr_cape_skin_publish");
        trace = (delegate* unmanaged<Trace*, int>)GetProcAddress(module, "akvr_cape_skin_trace");
        traceSpan = (delegate* unmanaged<SpanTrace*, int>)GetProcAddress(module, "akvr_cape_skin_span");
        if (sizeof(ContactPose) == 280)
            readContact = (delegate* unmanaged<nint, ContactPose*, int>)GetProcAddress(module, "akvr_cape_skin_contact_v1");
    }

    internal bool TryReadContact(long now, long started, Span<Vector3> points, out long sampleTick)
    {
        sampleTick = 0;
        if (readContact == null || mesh is not { IsValid: true } current ||
            points.Length != CapeStunContact.PointCount) return false;
        ContactPose sample;
        if (readContact(current.Ptr, &sample) == 0 || sample.count != Chains ||
            sample.guideTick < started || sample.sampleTick < started ||
            now - sample.sampleTick is < 0 or > 80 || now - sample.guideTick is < 0 or > 100)
            return false;
        new ReadOnlySpan<Vector3>(sample.points, CapeStunContact.PointCount).CopyTo(points);
        foreach (var point in points)
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)) return false;
        sampleTick = sample.sampleTick;
        return true;
    }

    internal string Diagnostic => $"armSamples={armSamples} skinUploads={uploads} " +
        $"sourceFront={maxPhysics:F1} uploadedFront={maxUploaded:F1} uploadedHemFront={maxHem:F1} " +
        $"uploadedWidth={maxSpan:F1} uploadedWidthDegrees={maxAngle:F1}";

    internal bool Begin(RPawnPlayerBm owner, RCapeComponent native, RCapeSkeletalMeshComponent source,
        Vector3? eye, Vector3? look, float yaw, int swipe, float velocity, Action<string> log)
    {
        End();
        CapeGlideSkin.ReleaseForStun();
        uploads = armSamples = 0;
        maxPhysics = maxUploaded = maxHem = -999f;
        maxSpan = maxAngle = 0f;
        if (bind == null || publish == null || trace == null)
        {
            log("cape skin upload bridge unavailable");
            return false;
        }
        ReadShapePreset(log);
        var bones = source.SpaceBases;
        if (bones.Count is < 50 or > 512 || bones.Count > bones.Capacity || bones.Stride != 32) return false;
        pose = default;
        direction = swipe < 0 ? -1 : 1;
        lead = direction > 0 ? 0 : Chains-1;
        pose.count = Chains;
        pose.traceChain = (uint)lead;
        Span<bool> mapped = stackalloc bool[bones.Count];
        mapped.Clear();
        fixed (int* data = pose.chain)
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
                if (size < 7)
                {
                    log($"cape skin guide unavailable chain={chain+1} bones={size}");
                    return false;
                }
                row[Links] = size;
            }
        }

        pawn = owner;
        cape = native;
        mesh = source;
        write = log;
        hidden = source.HiddenGame;
        ownerHidden = source.bOwnerNoSee;
        ignoreOwner = source.bIgnoreOwnerHidden;
        ignoreList = source.bIgnoreHiddenActorsMembership;
        alwaysUpdate = source.bUpdateSkelWhenNotRendered;
        forceUpdate = source.bForceMeshObjectUpdate;
        colorDisabled = source.bDisableColourWrites;
        depthDisabled = native.bDisableDepthBias;
        oldBounds = source.CapeBoundsCalculationType;
        oldRadius = source.LooseCapeBoundsRadius;
        modified = true;
        source.bIgnoreHiddenActorsMembership = true;
        if (ownerHidden) source.SetOwnerNoSee(false);
        if (!ignoreOwner) source.SetIgnoreOwnerHidden(true);
        if (hidden) source.SetHidden(false);
        if (colorDisabled) source.SetDisableColourWrites(false);
        if (!depthDisabled)
        {
            native.bDisableDepthBias = true;
            native.UpdateSkeletalMeshDepthBias();
        }
        source.bUpdateSkelWhenNotRendered = true;
        source.CapeBoundsCalculationType = RCapeSkeletalMeshComponent.ECapeBoundsCalculationType.CAPEBOUNDSCALCULATION_Loose;
        source.LooseCapeBoundsRadius = Math.Max(oldRadius, 225f);
        source.ForceUpdate(bTransformOnly: false);
        source.bForceMeshObjectUpdate = true;
        if (bind(source.Ptr) == 0)
        {
            log($"cape skin upload bind unavailable meshObject={(source.MeshObject != 0)}");
            End();
            return false;
        }

        float heading = yaw * MathF.PI / 180f;
        forward = new Vector3(MathF.Cos(heading), MathF.Sin(heading), 0f);
        right = Vector3.Cross(Vector3.UnitZ, forward);
        eyeOffset = eye is { } origin ? origin-owner.Location : new Vector3(0,0,68f)+forward*12f;
        // Bring the shoulder-height sheet a little closer when the player is
        // looking down. Keep its height independent of the gaze pitch.
        nearScale = 1f - .23f*Math.Clamp(-(look?.Z ?? 0f),0f,1f);
        armMesh = owner.Mesh?.Ptr ?? 0;
        haveTrackedWrist = false;
        wristStart = default;
        bool hasHand = ReadHand(owner, out wristStart);
        usingHand = swipe != 0 && hasHand;
        if (hasHand && armMesh != 0) armGuide = this;
        reachScale = float.IsFinite(velocity) ? Math.Clamp((velocity-1.2f)/3f,0f,1f) : 0f;
        Trace prior;
        lastSerial = trace(&prior) != 0 ? prior.serial : 0;
        reported = false;
        OwnsRenderGuide = true;
        log($"cape procedural sweep asset={source.SkeletalMesh?.GetPathName()} arm={(hasHand ? (direction > 0 ? "left" : "right") : "none")} " +
            $"lead={lead+1} trackedHand={usingHand} headsetView={eye.HasValue} parentPose={source.ParentAnimComponent != null}");
        return true;
    }

    internal void Sample(float phase)
    {
        if (pawn is not { IsValid: true } owner || cape is not { IsValid: true } native ||
            mesh is not { IsValid: true } current || owner.CapeComponent?.Ptr != native.Ptr ||
            native.ClothSkeletalMesh?.Ptr != current.Ptr)
        {
            End();
            return;
        }
        var eye = owner.Location + eyeOffset;
        float shoulder = (current.GetBoneLocation(LeftRoot).Z + current.GetBoneLocation(RightRoot).Z) * .5f;
        if (!float.IsFinite(shoulder) || shoulder < eye.Z-70f || shoulder > eye.Z+20f) shoulder = eye.Z-18f;
        ReadTrace(eye, shoulder, phase);
        var shoulderLine = new Vector3(eye.X, eye.Y, shoulder);
        var handBias = Vector3.Zero;
        if (usingHand && haveTrackedWrist)
        {
            var travel = trackedWrist-trackedStart;
            handBias = right*Math.Clamp(Vector3.Dot(travel,right)*.44f,-15f,15f) +
                       Vector3.UnitZ*Math.Clamp(travel.Z*.28f,-7f,7f) +
                       forward*Math.Clamp(Vector3.Dot(travel,forward)*.28f,-8f,9f);
        }

        float deploy = EaseOut(Phase(phase,0f,.27f));
        float cross = Ease(Phase(phase,.12f,.60f));
        float tuck = Ease(Phase(phase,.62f,.97f));
        float open = deploy*(1f-tuck);
        var root = current.GetBoneLocation(direction > 0 ? LeftRoot : RightRoot);
        if (Vector3.DistanceSquared(root,eye)>130f*130f)
            root = shoulderLine-right*(direction*21f)-forward*12f;
        var outer = right*direction;
        var edge = root + forward*(17f+(39f+8f*reachScale)*deploy) +
                   outer*(-15f+44f*cross) + Vector3.UnitZ*(-20f+27f*deploy) + handBias*open;
        var ribPivot = edge;
        // The hand leads the reverse pass back to its starting side. The
        // cloth follows the same arc with the hem delayed behind the wrist.
        edge += ReturnArc(outer,forward,tuck,66f,65f,46f);
        float takeArm = Ease(Phase(phase,0f,.20f))*(1f-Ease(Phase(phase,.92f,1f)));
        var wrist = edge + forward*4f - Vector3.UnitZ*(28f+7f*tuck);
        wristTarget = Vector3.Lerp(owner.Location+wristStart,wrist,deploy);
        armWeight = takeArm;
        armTick = Environment.TickCount64;
        wristBank = direction*(.18f+.8f*cross)*(1f-.55f*tuck);

        fixed (Pose* sample = &pose)
        {
            for (int i=0; i<Chains; ++i)
            {
                float lag = MathF.Abs(i-lead)/6f;
                float unfold = EaseOut(Phase(phase-.075f*lag,0f,.28f));
                float returnCloth = Ease(Phase(phase,.635f+.026f*lag,.98f));
                float returnHem = Ease(Phase(phase,.663f+.026f*lag,.995f));
                float spread = unfold*(1f-Ease(Phase(phase,.86f,1f)));
                float rib = (i-3f)/3f;
                int presetChain = direction > 0 ? i : Chains-1-i;
                float dip = ridgeEnabled[presetChain] ? 0f : 1f;
                float interior = 1f-MathF.Abs(rib);
                float sweepSide = rib*direction;
                float ridge = 1f-dip;
                float middleFold = (ridge*(6f+24f*interior+9f*sweepSide)-12f*dip)*spread;
                float hemFold = (ridge*(18f+38f*interior+15f*sweepSide)-9f*dip)*spread;
                float swing = 2f*cross-1f;
                float tail = 2f*Ease(Phase(phase-.055f,.12f,.59f))-1f;
                float edgeDepth = 1f-.27f*MathF.Abs(rib)*spread;
                float forwardStretch = (17f+34f*(1f-rib*rib))*spread;
                var middle = shoulderLine + forward*((36f+(48f+8f*reachScale)*spread)*nearScale*edgeDepth+
                    forwardStretch+8f*dip*spread) +
                    outer*(swing*(35f-9f*spread)) + right*(rib*(23f+101f*spread*widthScale)) +
                    Vector3.UnitZ*(-32f+36f*spread) + handBias*spread;
                // Couple the nearby ribs to glove height but keep their
                // forward and lateral reach.
                float wristInfluence = Math.Max(0f,1f-MathF.Abs(Vector3.Dot(middle-edge,right))/72f)*.40f;
                float middleHeight = middle.Z + (edge.Z-middle.Z)*wristInfluence*(1f-returnCloth) + middleFold;
                var hem = shoulderLine + forward*((57f+(46f+11f*reachScale)*spread)*nearScale*edgeDepth+
                    forwardStretch*1.68f+12f*spread) +
                    outer*(tail*(34f-5f*spread)) + right*(rib*(38f+110f*spread*widthScale)) +
                    Vector3.UnitZ*(-90f+50f*spread) + handBias*(.65f*spread);
                // Recess the trough in depth while keeping the cape's span.
                // Lift the tips independently so the lower panels remain open.
                hem -= forward*(Vector3.Dot(hem-ribPivot,forward)*.34f*dip*spread);
                var edit = edgeEdits[presetChain]*spread;
                var ribEdit = ribEdits[presetChain]*spread;
                float flare = ridge*tipFlares[presetChain]*spread;
                middle += forward*(edit.X*.45f+ribEdit.X) + right*(direction*ribEdit.Z);
                middle.Z = Math.Min(middleHeight+edit.Y*.5f+ribEdit.Y, eye.Z-5f);
                hem += forward*(edit.X+36f*flare) + right*(direction*edit.Z);
                // Give the tip its own forward extension and upward pitch.
                // The extra height opens only at a comfortable view depth.
                float tipClearance = 12f*flare*Ease(Phase(Vector3.Dot(hem-eye,forward),60f,130f));
                hem.Z = Math.Min(hem.Z+hemFold+edit.Y+22f*flare, eye.Z-5f+tipClearance);
                middle += ReturnArc(outer,forward,returnCloth,103f,125f,92f);
                hem += ReturnArc(outer,forward,returnHem,119f,155f,108f);
                if (continuousRibs)
                {
                    // Keep the middle along the wrist-to-hem span even when
                    // the hem recesses into a scallop or curls on the return.
                    var span = hem-wrist;
                    float spanSquared = span.LengthSquared();
                    if (spanSquared > 1f)
                    {
                        float along = Vector3.Dot(middle-wrist,span)/spanSquared;
                        middle += span*((Math.Clamp(along,.18f,.82f)-along)*spread);
                        middle.Z = Math.Min(middle.Z,eye.Z-5f);
                    }
                }
                if (flare > 0f) middle.Z = Math.Min(middle.Z,hem.Z-16f*flare);
                var guide = (float*)(sample->chain+i*WordsPerChain+Links+1);
                guide[0]=middle.X; guide[1]=middle.Y; guide[2]=middle.Z;
                guide[3]=hem.X; guide[4]=hem.Y; guide[5]=hem.Z;
                guide[6]=spread;
            }
            publish(current.Ptr,sample);
        }
        current.bForceMeshObjectUpdate = true;
    }

    private void ReadTrace(Vector3 eye, float shoulder, float phase)
    {
        Trace sample;
        if (trace(&sample) == 0 || sample.serial == lastSerial) return;
        lastSerial = sample.serial;
        SpanTrace span;
        if (traceSpan != null && traceSpan(&span) != 0 && span.serial == sample.serial)
        {
            maxSpan = Math.Max(maxSpan,MathF.Abs(Vector3.Dot(span.right-span.left,right)));
            var left = span.left-eye;
            var rightEdge = span.right-eye;
            float leftDepth = Vector3.Dot(left,forward), rightDepth = Vector3.Dot(rightEdge,forward);
            if (leftDepth > 16f && rightDepth > 16f)
            {
                float angle = MathF.Abs(MathF.Atan2(Vector3.Dot(rightEdge,right),rightDepth) -
                    MathF.Atan2(Vector3.Dot(left,right),leftDepth));
                maxAngle = Math.Max(maxAngle,angle*(180f/MathF.PI));
            }
        }
        ++uploads;
        maxPhysics = Math.Max(maxPhysics,Vector3.Dot(sample.middle-eye,forward));
        maxUploaded = Math.Max(maxUploaded,Vector3.Dot(sample.uploadedMiddle-eye,forward));
        maxHem = Math.Max(maxHem,Vector3.Dot(sample.uploadedHem-eye,forward));
        if (!reported && phase is >= .43f and <= .61f)
        {
            reported = true;
            write?.Invoke($"cape upload midpoint eye={eye} sourceRoot={sample.root} " +
                $"sourceMiddle={sample.middle} sourceHem={sample.hem} skinRoot={sample.uploadedRoot} " +
                $"skinMiddle={sample.uploadedMiddle} skinHem={sample.uploadedHem} " +
                $"middleVsShoulder={sample.uploadedMiddle.Z-shoulder:F1} " +
                $"hemVsShoulder={sample.uploadedHem.Z-shoulder:F1} rootDelta={Vector3.Distance(sample.root,sample.uploadedRoot):F2}");
        }
    }

    internal void End()
    {
        if (modified) OwnsRenderGuide = false;
        if (publish != null) publish(0,null);
        if (armGuide == this) armGuide = null;
        armWeight = 0f;
        armMesh = 0;
        if (modified && mesh is { IsValid: true } current && cape is { IsValid: true } native &&
            native.ClothSkeletalMesh?.Ptr == current.Ptr)
        {
            current.bForceMeshObjectUpdate = forceUpdate;
            current.bUpdateSkelWhenNotRendered = alwaysUpdate;
            current.CapeBoundsCalculationType = oldBounds;
            current.LooseCapeBoundsRadius = oldRadius;
            current.bIgnoreHiddenActorsMembership = ignoreList;
            if (ownerHidden) current.SetOwnerNoSee(true);
            if (!ignoreOwner) current.SetIgnoreOwnerHidden(false);
            if (!native.IsCapeHiddenGame && current.HiddenGame != hidden) current.SetHidden(hidden);
            if (colorDisabled) current.SetDisableColourWrites(true);
            if (!depthDisabled)
            {
                native.bDisableDepthBias = false;
                native.UpdateSkeletalMeshDepthBias();
            }
            current.ForceUpdate(bTransformOnly: false);
        }
        modified=false;
        pawn=null;
        cape=null;
        mesh=null;
        write=null;
    }

    private bool ReadHand(RPawnPlayerBm owner, out Vector3 relative)
    {
        relative=default;
        var name = Hand[direction>0 ? 0 : 1];
        if (owner.Mesh is not { IsValid: true } body || body.MatchRefBone(name)<0) return false;
        relative=body.GetBoneLocation(name)-owner.Location;
        return relative.LengthSquared()<250f*250f;
    }
    internal static float FollowCape(nint body, int side, Quaternion worldToComponent, long now,
        ref Vector3 liveWrist, ref Quaternion liveRotation)
    {
        var guide = armGuide;
        if (guide == null || guide.armMesh != body || side != (guide.direction > 0 ? 0 : 1) ||
            guide.pawn is not { IsValid: true } owner || now-guide.armTick is < 0 or > 100 ||
            !float.IsFinite(liveWrist.LengthSquared())) return 0f;
        var relative = liveWrist-owner.Location;
        if (!guide.haveTrackedWrist)
        {
            guide.trackedStart = guide.trackedWrist = relative;
            guide.wristEntry = liveRotation;
            guide.haveTrackedWrist = true;
        }
        else
            guide.trackedWrist = Vector3.Lerp(guide.trackedWrist,relative,.25f);
        if (guide.armWeight <= 0) return 0f;
        var axis = Vector3.Transform(guide.forward,worldToComponent);
        var rotation = Quaternion.CreateFromAxisAngle(axis,guide.wristBank)*guide.wristEntry;
        liveWrist = Vector3.Lerp(liveWrist,guide.wristTarget,guide.armWeight);
        liveRotation = Quaternion.Slerp(liveRotation,rotation,guide.armWeight);
        ++guide.armSamples;
        return guide.armWeight;
    }
    private static Vector3 ReturnArc(Vector3 sweep, Vector3 forward, float t, float lateral, float depth, float drop)
    {
        float curl = t*t;
        return -sweep*(lateral*t) + forward*(13f*MathF.Sin(MathF.PI*t)-depth*curl) -
            Vector3.UnitZ*(drop*curl);
    }
    private void ReadShapePreset(Action<string> log)
    {
        Array.Clear(edgeEdits);
        Array.Clear(ribEdits);
        Array.Clear(tipFlares);
        for (int i=0; i<Chains; ++i) ridgeEnabled[i] = (i%2 == 0);
        widthScale = 1f;
        continuousRibs = false;
        string path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
            "akn", "cape_shape.json");
        if (!File.Exists(path)) return;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 4096) throw new JsonException("Preset exceeds 4 KB.");
            using var document = JsonDocument.Parse(file);
            var data = document.RootElement;
            if (data.GetProperty("version").GetInt32() != 1)
                throw new JsonException("Expected a version 1 cape preset.");
            float width = ReadBounded(data.GetProperty("width"), .8f, 1.15f);
            Span<Vector3> edges = stackalloc Vector3[Chains];
            Span<Vector3> ribs = stackalloc Vector3[Chains];
            Span<float> flares = stackalloc float[Chains];
            ribs.Clear();
            flares.Clear();
            ReadShapePoints(data.GetProperty("edge"), edges);
            if (data.TryGetProperty("ribs", out var ribPoints)) ReadShapePoints(ribPoints, ribs);
            if (data.TryGetProperty("tipFlares", out var tipValues))
            {
                if (tipValues.GetArrayLength() != Chains) throw new JsonException("Expected seven tip flare values.");
                for (int i=0; i<Chains; ++i) flares[i] = ReadBounded(tipValues[i],0f,1f);
            }
            bool continuous = data.TryGetProperty("continuousRibs", out var setting) && setting.GetBoolean();
            if (data.TryGetProperty("ridges", out var ridges))
            {
                if (ridges.GetArrayLength() != Chains) throw new JsonException("Expected seven ridge settings.");
                Span<bool> enabled = stackalloc bool[Chains];
                for (int i=0; i<Chains; ++i) enabled[i] = ridges[i].GetBoolean();
                enabled.CopyTo(ridgeEnabled);
            }
            edges.CopyTo(edgeEdits);
            ribs.CopyTo(ribEdits);
            flares.CopyTo(tipFlares);
            widthScale = width;
            continuousRibs = continuous;
            log($"cape shape preset loaded width={width:P0} continuousRibs={continuous}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or FormatException or System.Collections.Generic.KeyNotFoundException)
        {
            log($"cape shape preset ignored: {error.Message}");
        }
    }

    private static void ReadShapePoints(JsonElement points, Span<Vector3> edits)
    {
        if (points.GetArrayLength() != edits.Length) throw new JsonException("Expected seven cape points.");
        for (int i=0; i<edits.Length; ++i)
        {
            var point = points[i];
            int count = point.GetArrayLength();
            if (count is < 2 or > 3) throw new JsonException("Expected reach, height and an optional side offset.");
            edits[i] = new Vector3(ReadBounded(point[0],-32f,32f), ReadBounded(point[1],-32f,32f),
                count == 3 ? ReadBounded(point[2],-14f,14f) : 0f);
        }
    }

    private static float ReadBounded(JsonElement value, float min, float max)
    {
        if (!value.TryGetSingle(out float number) || !float.IsFinite(number) || number < min || number > max)
            throw new JsonException("A cape adjustment is outside its supported range.");
        return number;
    }
    private static float Phase(float phase,float start,float end) => Math.Clamp((phase-start)/(end-start),0f,1f);
    private static float EaseOut(float t) => 1f-(1f-t)*(1f-t)*(1f-t);
    private static float Ease(float t) => t*t*(3f-2f*t);
}
