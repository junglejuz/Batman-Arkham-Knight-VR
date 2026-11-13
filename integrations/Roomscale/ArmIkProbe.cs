using System;
using System.Numerics;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace AKVRRoomscale;

// The registration diagnostic links inactive controls during normal
// mesh initialization. The preview and observation paths only read poses.
[Script]
public sealed class ArmIkProbe : Script
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)] private static extern IntPtr GetProcAddress(IntPtr module,string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Active();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Report(uint mask);
    [StructLayout(LayoutKind.Sequential,Pack=4)] private struct Rig { public Vector3 shoulder,elbow,hand,head,pole; }
    [StructLayout(LayoutKind.Sequential,Pack=4)] private struct Evaluation { public Vector3 shoulder,elbow,hand; public Quaternion orientation; public uint clamped; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Evaluate(uint side,in Rig rig,out Evaluation result);
    [StructLayout(LayoutKind.Sequential)]
    private struct Registration
    {
        public nint Template, TreeAfter;
        public uint Caller, Thread, TicksBefore, InstancesBefore, TicksAfter, InstancesAfter, OtherMeshRecords, Dropped;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int LookupRegistration(nint mesh, nint tree, out Registration result, uint bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BeforeRegistration(nint mesh, nint tree);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetRegistrationCallback(nint callback);
    private const string LeftLimbName = "AkvrLeftLimbRegistration";
    private const string RightLimbName = "AkvrRightLimbRegistration";
    private static readonly string[] ShoulderControlNames = ["AkvrLeftClavicle", "AkvrRightClavicle"];
    private SetRegistrationCallback? _setRegistrationCallback;
    private GCHandle _registrationCallback;
    private AnimTree? _lastRegistrationTree;
    private long _nextRegistrationCheck;
    private readonly SkelControlLimb?[] _registeredLimbs = new SkelControlLimb?[2];
    private readonly SkelControlSingleBone?[] _registeredShoulders = new SkelControlSingleBone?[2];
    private AnimTree? _verifiedTree;
    private readonly ArmBinding?[] _armBindings = new ArmBinding?[2];
    private readonly GripPose[] _trackingGrips = new GripPose[2];

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct GripPose
    {
        public Vector3 Position;
        public Quaternion Rotation;
        public uint Generation, CameraAnchored;
        public float Span, GripForearm, WristOffset, UnitsPerMeter;
        public Quaternion NeutralGrip;
        public uint HasNeutralGrip;
        public Vector3 ForwardGrip, CameraCenter;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct CalibratedLimbPose
    {
        public Quaternion Orientation;
        public Vector3 Target, Pole;
        public float UpperLength, LowerLength;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadGrip(uint side, out GripPose result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishLimbPose(uint side, nint mesh, nint control, in CalibratedLimbPose pose);
    private Active? _driveActive;
    private ReadGrip? _readGrip;
    private PublishLimbPose? _publishLimbPose;
    private long _nextDriveStatus;
    private bool _driveFault;
    private const float ElbowBendReserve = .5f;

    private sealed class ArmBinding
    {
        public required AnimTree Tree;
        public required SkelControlLimb Limb;
        public SkelControlSingleBone? Clavicle;
        public Vector3 GripOrigin, WristOrigin, LocalGrip, GripToWristPosition, PoleOffset, OriginalEffector, OriginalPole, LastTarget, LastPole;
        public Quaternion GripToWrist, NeutralGrip, StartWrist, LastWrist;
        public SkelControlBase.EBoneControlSpace OriginalEffectorSpace, OriginalPoleSpace;
        public long StartTick, LastTick, NextLog, PositionChangedAt;
        public float MinReach, MaxReach;
        public Vector3 ClavicleShift;
        public Vector3 WristDorsalAxis;
        public uint Generation;
        public bool CameraAnchored;
        public bool OriginalStretch;
        public GameObject.EAxis OriginalBoneAxis;
        public bool OriginalInvertBoneAxis;
    }
    private Active? _active;
    private Report? _report;
    private Evaluate? _evaluate;
    private SkeletalMeshComponent? _mesh;
    private AnimNode? _runtimeTree;
    private readonly FName[] _bones=new FName[6];
    private readonly bool[] _found=new bool[6];
    private readonly SkelControl_CCD_IK?[] _wristControls = new SkelControl_CCD_IK?[2];
    private readonly int[] _wristBoneIndices = new int[2];
    private const int WristSampleCount = 24;
    private long _nextWristSample;
    private int _wristSamplesRemaining;
    private int _lastSampledMeshTick;
    private FName _head;
    private bool _haveHead,_fault;
    private uint _mask;
    private long _nextResolve;
    private long _nextInventory;
    private long _nextPreview;

    public override void Main() => BindRegistrationCallback();
    public override void OnLoad() => BindRegistrationCallback();

    private void BindRegistrationCallback()
    {
        if (_registrationCallback.IsAllocated)
            return;
        var module = GetModuleHandleW("AkvrArmRegistration.asi");
        if (module == IntPtr.Zero)
            return;
        var entry = GetProcAddress(module, "akvr_arm_registration_set_callback");
        if (entry == IntPtr.Zero)
            return;

        var setter = Marshal.GetDelegateForFunctionPointer<SetRegistrationCallback>(entry);
        BeforeRegistration callback = PrepareLimbs;
        var handle = GCHandle.Alloc(callback);
        if (setter(Marshal.GetFunctionPointerForDelegate(callback)) != 1)
        {
            handle.Free();
            return;
        }
        _setRegistrationCallback = setter;
        _registrationCallback = handle;
        BmSDK.Framework.Debug.Log("AKVR IK inactive arm registration callback bound");
    }

    public override void OnUnload()
    {
        ReleaseArms("script unloaded");
        if (_setRegistrationCallback?.Invoke(0) != 1)
            return;
        _setRegistrationCallback = null;
        _registrationCallback.Free();
    }

    private unsafe void PrepareLimbs(nint meshPointer, nint treePointer)
    {
        try
        {
            var mesh = MarshalUtil.ToManaged<SkeletalMeshComponent>(&meshPointer);
            if (mesh.Outer is not BmSDK.BmScript.RPawnPlayerBm pawn || pawn.Mesh != mesh ||
                mesh.IsClassDefaultObject || mesh.Animations is not AnimTree tree || tree.Ptr != treePointer ||
                mesh.AnimTreeTemplate is not { } template || template == tree ||
                template.GetPathName() != "AnimTree_Generic.PlayerCharacter" || tree == _lastRegistrationTree)
                return;

            _lastRegistrationTree = tree;
            PrepareLimb(mesh, tree, "L", 106, "LeftHandIk", LeftLimbName);
            PrepareLimb(mesh, tree, "R", 163, "RightHandIK", RightLimbName);
            PrepareClavicle(mesh, tree, 0, 103);
            PrepareClavicle(mesh, tree, 1, 160);
        }
        catch (Exception error)
        {
            BmSDK.Framework.Debug.Log("AKVR IK inactive arm registration stopped: " + error.Message);
        }
    }

    private static void PrepareClavicle(SkeletalMeshComponent mesh, AnimTree tree, int side, int index)
    {
        var bone = new FName(side == 0 ? "Bip01_L_Clavicle" : "Bip01_R_Clavicle");
        var lists = tree.SkelControlLists;
        if (mesh.MatchRefBone(bone) != index || lists.Count <= 0 || lists.Count >= 2048)
            return;
        for (int i = 0; i < lists.Count; i++)
            if (lists[i].BoneName == bone)
                return;

        string name = ShoulderControlNames[side];
        var control = new SkelControlSingleBone(tree, name)
        {
            ControlName = new FName(name),
            ControlStrength = 0f,
            StrengthTarget = 0f,
            BlendTimeToGo = 0f,
            bSetStrengthFromAnimNode = false,
            bControlledByAnimMetada = false,
            bApplyTranslation = true,
            bAddTranslation = true,
            bApplyRotation = false,
            bRemoveMeshRotation = false,
            BoneTranslationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
        };
        if (control.Outer == tree && control.NextControl == null)
            lists.Add(new AnimTree.FSkelControlListHead { BoneName = bone, ControlHead = control });
    }

    private static void PrepareLimb(SkeletalMeshComponent mesh, AnimTree tree, string side, int wristIndex,
        string anchorName, string controlName)
    {
        var wrist = new FName($"Bip01_{side}_Hand");
        var forearm = new FName($"Bip01_{side}_Forearm");
        var upper = new FName($"Bip01_{side}_UpperArm");
        if (mesh.MatchRefBone(wrist) != wristIndex || !mesh.BoneIsChildOf(wrist, forearm) ||
            !mesh.BoneIsChildOf(forearm, upper) ||
            tree.FindSkelControl(new FName(anchorName)) is not SkelControl_CCD_IK anchor ||
            anchor.Outer != tree || anchor.NextControl != null ||
            anchor.ControlStrength != 0f || anchor.StrengthTarget != 0f ||
            tree.FindSkelControl(new FName(controlName)) != null)
        {
            BmSDK.Framework.Debug.Log($"AKVR IK inactive arm registration skipped: side={side} wrist chain or control list differs");
            return;
        }

        var limb = new SkelControlLimb(tree, controlName);
        limb.ControlName = new FName(controlName);
        limb.ControlStrength = 0f;
        limb.StrengthTarget = 0f;
        limb.BlendTimeToGo = 0f;
        limb.bSetStrengthFromAnimNode = false;
        limb.bControlledByAnimMetada = false;
        limb.bTakeRotationFromEffectorSpace = false;
        limb.bMaintainEffectorRelRot = true;
        limb.bAllowStretching = true;
        limb.StretchLimits = new Vector2(.95f, 1.12f);
        limb.StretchRollBoneName = FName.None;
        if (limb.Outer != tree || limb.NextControl != null)
        {
            BmSDK.Framework.Debug.Log($"AKVR IK inactive arm registration skipped: side={side} new control ownership differs");
            return;
        }

        // InitSkelControls follows NextControl and builds the per-mesh caches.
        anchor.NextControl = limb;
        BmSDK.Framework.Debug.Log($"AKVR IK inactive arm control linked before native registration: side={side}");
    }
    private void Resolve()
    {
        if(_active!=null || Environment.TickCount64<_nextResolve) return;
        _nextResolve=Environment.TickCount64+1000;
        if(Marshal.SizeOf<Rig>()!=60 || Marshal.SizeOf<Evaluation>()!=56) { _fault=true; return; }
        foreach(string name in new[]{"dinput8Hooked.dll","dinput8.dll","version.dll"}) {
            var module=GetModuleHandleW(name); if(module==IntPtr.Zero) continue;
            var version=GetProcAddress(module,"akvr_arm_ik_api_version");
            var active=GetProcAddress(module,"akvr_arm_ik_active");
            var report=GetProcAddress(module,"akvr_arm_ik_rig_report");
            var evaluate=GetProcAddress(module,"akvr_arm_ik_evaluate");
            if(version==IntPtr.Zero || active==IntPtr.Zero || report==IntPtr.Zero || evaluate==IntPtr.Zero || Marshal.GetDelegateForFunctionPointer<Active>(version)()!=1) continue;
            _active=Marshal.GetDelegateForFunctionPointer<Active>(active);
            _report=Marshal.GetDelegateForFunctionPointer<Report>(report);
            _evaluate=Marshal.GetDelegateForFunctionPointer<Evaluate>(evaluate);
            var drive = GetProcAddress(module, "akvr_arm_ik_drive_active");
            var grip = GetProcAddress(module, "akvr_arm_ik_read_calibrated_grip_v3");
            if (drive != IntPtr.Zero && grip != IntPtr.Zero && Marshal.SizeOf<GripPose>() == 96)
            {
                _driveActive = Marshal.GetDelegateForFunctionPointer<Active>(drive);
                _readGrip = Marshal.GetDelegateForFunctionPointer<ReadGrip>(grip);
            }
            var registration = GetModuleHandleW("AkvrArmRegistration.asi");
            var publish = registration != IntPtr.Zero ? GetProcAddress(registration, "akvr_arm_calibrated_pose_publish") : IntPtr.Zero;
            if (publish != IntPtr.Zero && Marshal.SizeOf<CalibratedLimbPose>() == 48)
                _publishLimbPose = Marshal.GetDelegateForFunctionPointer<PublishLimbPose>(publish);
            break;
        }
    }
    private void Inventory(SkeletalMeshComponent mesh)
    {
        _mask=0; _haveHead=false; Array.Clear(_found);
        Array.Clear(_wristControls);
        _wristSamplesRemaining = 0;
        // GetBoneNames(out TArray) returns an ephemeral wrapper in this SDK.
        // Use the stable component-owned header solely for count, then value names.
        int count=mesh.SpaceBases.Count;
        if(count<=0 || count>512) return;
        var tree=mesh.Animations;
        BmSDK.Framework.Debug.Log($"AKVR IK rig: mesh={mesh.GetPathName()} bones={count} runtimeTree={tree?.GetPathName()} treeOuter={tree?.Outer?.GetPathName()} template={mesh.AnimTreeTemplate?.GetPathName()}");
        ReportRegistration(mesh, tree);
        for(int i=0;i<count;++i) {
            FName bone=mesh.GetBoneName(i);
            string raw=bone.ToString(),name=raw.ToLowerInvariant();
            if(!_haveHead && name.Contains("head") && !name.Contains("end") && !name.Contains("eye")) { _head=bone; _haveHead=true; }
            bool left=name.Contains("_l_")||name.EndsWith("_l")||name.StartsWith("l_")||name.Contains("left");
            bool right=name.Contains("_r_")||name.EndsWith("_r")||name.StartsWith("r_")||name.Contains("right");
            if (left != right && (name.Contains("arm") || name.Contains("wrist")) &&
                (name.Contains("twist") || name.Contains("roll")))
                BmSDK.Framework.Debug.Log($"AKVR IK arm twist bone: side={(left ? "L" : "R")} index={i} name={raw} parent={mesh.GetParentBone(bone)}");
            if (left != right && (name.Contains("finger") || name.Contains("thumb") || name.Contains("pinky")))
                BmSDK.Framework.Debug.Log($"AKVR IK finger bone: side={(left ? "L" : "R")} index={i} name={raw} parent={mesh.GetParentBone(bone)}");
            int part=name.Contains("upperarm")||name.Contains("upper_arm")?0:name.Contains("forearm")||name.Contains("lowerarm")||name.Contains("lower_arm")?1:name.EndsWith("hand")||name.Contains("hand_l")||name.Contains("hand_r")?2:-1;
            bool relevant=part>=0 || name.Contains("clav") || name.Contains("head");
            if(relevant) BmSDK.Framework.Debug.Log($"AKVR IK bone: {i} {raw} parent={mesh.GetParentBone(bone)}");
            if(part<0 || left==right || name.Contains("twist")||name.Contains("roll")) continue;
            int slot=(right?3:0)+part;
            if(!_found[slot]) { _found[slot]=true; _bones[slot]=bone; }
        }
        // Read top-level cached instance wrappers only during inventory. Never
        // retain nested-array wrappers from copied explicit-layout structs.
        var controls=mesh.SkelControlInstances;
        int n=Math.Min(controls.Count,128);
        BmSDK.Framework.Debug.Log($"AKVR IK controls: instances={controls.Count} tickArray={mesh.SkelControlTickArray.Count} meshControlsEnabled={mesh.bEnableSkeletalMeshSkelControls}");
        for(int i=0;i<n;++i) {
            var instance=controls[i]; var control=instance.Control;
            if(control!=null && control.IsValid) BmSDK.Framework.Debug.Log($"AKVR IK control: {control.GetFullName()} outer={control.Outer?.GetPathName()} bone={instance.MainBone} strength={control.ControlStrength} tick={control.ControlTickTag} errors={control.InitErrors}");
        }
        for(int side=0;side<2;++side) {
            int b=side*3;
            if(!_haveHead||!_found[b]||!_found[b+1]||!_found[b+2]) continue;
            // Require actual ancestry instead of trusting similar-looking names.
            if(!mesh.BoneIsChildOf(_bones[b+1],_bones[b])||!mesh.BoneIsChildOf(_bones[b+2],_bones[b+1])) continue;
            _mask|=1u<<side;
            BmSDK.Framework.Debug.Log($"AKVR IK mapped: side={side} upper={_bones[b]} lower={_bones[b+1]} wrist={_bones[b+2]} (ancestry verified; no writes)");
            InventoryWristControl(mesh, side);
        }
        InventoryLimbControls(mesh, tree as AnimTree);
        _runtimeTree = tree;
        _mesh=mesh;
        _lastSampledMeshTick = mesh.TickTag;
        _wristSamplesRemaining = WristSampleCount;
        _nextWristSample = 0;
    }

    private static void ReportRegistration(SkeletalMeshComponent mesh, AnimNode? tree)
    {
        if (tree == null || !tree.IsValid)
            return;
        var module = GetModuleHandleW("AkvrArmRegistration.asi");
        if (module == IntPtr.Zero)
            return;
        var entry = GetProcAddress(module, "akvr_arm_registration_lookup");
        if (entry == IntPtr.Zero || Marshal.SizeOf<Registration>() != 48)
        {
            BmSDK.Framework.Debug.Log("AKVR IK registration observer ABI unavailable");
            return;
        }

        var lookup = Marshal.GetDelegateForFunctionPointer<LookupRegistration>(entry);
        int state = lookup(mesh.Ptr, tree.Ptr, out var result, 48);
        if (state != 1)
        {
            BmSDK.Framework.Debug.Log($"AKVR IK registration observer: status={state} otherMeshRecords={result.OtherMeshRecords} dropped={result.Dropped}");
            return;
        }

        BmSDK.Framework.Debug.Log(
            $"AKVR IK registration: caller=0x{result.Caller:X} thread={result.Thread} " +
            $"sameTreeAfter={result.TreeAfter == tree.Ptr} distinctTemplate={result.Template != 0 && result.Template != tree.Ptr} " +
            $"templateMatchesCurrent={result.Template == (mesh.AnimTreeTemplate?.Ptr ?? 0)} " +
            $"ticks={result.TicksBefore}->{result.TicksAfter} instances={result.InstancesBefore}->{result.InstancesAfter} " +
            $"liveTicks={mesh.SkelControlTickArray.Count} liveInstances={mesh.SkelControlInstances.Count} " +
            $"otherMeshRecords={result.OtherMeshRecords} dropped={result.Dropped}");
    }

    private void VerifyInactiveRegistration()
    {
        if (!_registrationCallback.IsAllocated ||
            Environment.TickCount64 < _nextRegistrationCheck)
            return;
        _nextRegistrationCheck = Environment.TickCount64 + 1000;

        var pawn = Game.GetPlayerController(0).Pawn as BmSDK.BmScript.RPawnPlayerBm;
        if (pawn == null || !pawn.IsValid || pawn.Mesh is not { } mesh || !mesh.IsValid ||
            mesh.Animations is not AnimTree tree || tree == _verifiedTree)
            return;

        var instances = mesh.SkelControlInstances;
        var ticks = mesh.SkelControlTickArray;
        if (instances.Count <= 0 || instances.Count > 2048 || ticks.Count > 2048)
            return;
        _verifiedTree = tree;
        ReportRegistration(mesh, tree);
        _registeredLimbs[0] = VerifyLimb(tree, instances, ticks, 106, LeftLimbName, "L");
        _registeredLimbs[1] = VerifyLimb(tree, instances, ticks, 163, RightLimbName, "R");
        Array.Clear(_registeredShoulders);
        for (int i = 0; i < instances.Count; i++)
        {
            var instance = instances[i];
            int side = instance.MainBone == 103 ? 0 : instance.MainBone == 160 ? 1 : -1;
            if (side < 0 || instance.Control is not SkelControlSingleBone shoulder || shoulder.Outer != tree ||
                shoulder.ControlName.ToString() != ShoulderControlNames[side] || shoulder.ControlStrength != 0f ||
                shoulder.StrengthTarget != 0f || !string.IsNullOrEmpty(shoulder.InitErrors.ToString()))
                continue;
            int entries = 0;
            for (int j = 0; j < ticks.Count; j++)
                if (ticks[j] == shoulder) entries++;
            if (entries == 1) _registeredShoulders[side] = shoulder;
        }
        BmSDK.Framework.Debug.Log($"AKVR clavicle registration: left={_registeredShoulders[0] != null} right={_registeredShoulders[1] != null}");
    }

    private static SkelControlLimb? VerifyLimb(AnimTree tree,
        TArray<RSkeletalMeshComponent_Export.FSkelControlInstance> instances, TArray<SkelControlBase> ticks,
        int wristIndex, string controlName, string side)
    {
        int wristInstances = 0, tickEntries = 0;
        SkelControlLimb? limb = null;
        for (int i = 0; i < instances.Count; i++)
        {
            var instance = instances[i];
            if (instance.MainBone == wristIndex && instance.Control is SkelControlLimb candidate &&
                candidate.Outer == tree && candidate.ControlName.ToString() == controlName)
            {
                limb = candidate;
                wristInstances++;
            }
        }
        for (int i = 0; i < ticks.Count; i++)
            if (limb != null && ticks[i] == limb)
                tickEntries++;

        BmSDK.Framework.Debug.Log(
            $"AKVR IK inactive arm registration result: side={side} wristInstances={wristInstances} tickEntries={tickEntries} " +
            $"strength={limb?.ControlStrength} strengthTarget={limb?.StrengthTarget} errors={limb?.InitErrors}");
        return wristInstances == 1 && tickEntries == 1 && limb != null &&
            limb.ControlStrength == 0f && limb.StrengthTarget == 0f && string.IsNullOrEmpty(limb.InitErrors.ToString()) ? limb : null;
    }

    private void ReleaseArm(int side, string reason)
    {
        var binding = _armBindings[side];
        _armBindings[side] = null;
        if (binding != null)
            _publishLimbPose?.Invoke((uint)side, 0, 0, default);
        if (binding?.Clavicle is { IsValid: true } clavicle && clavicle.Outer == binding.Tree)
        {
            clavicle.ControlStrength = 0f;
            clavicle.StrengthTarget = 0f;
            clavicle.BoneTranslation = default;
        }
        if (binding == null || !binding.Limb.IsValid || binding.Limb.Outer != binding.Tree)
            return;

        var limb = binding.Limb;
        limb.bAllowStretching = binding.OriginalStretch;
        limb.BoneAxis = binding.OriginalBoneAxis;
        limb.bInvertBoneAxis = binding.OriginalInvertBoneAxis;
        if (limb.ControlStrength == 1f)
            limb.ControlStrength = 0f;
        if (limb.StrengthTarget == 1f)
            limb.StrengthTarget = 0f;
        if (limb.EffectorLocation == binding.LastTarget)
        {
            limb.EffectorLocation = binding.OriginalEffector;
            limb.EffectorLocationSpace = binding.OriginalEffectorSpace;
        }
        if (limb.JointTargetLocation == binding.LastPole)
        {
            limb.JointTargetLocation = binding.OriginalPole;
            limb.JointTargetLocationSpace = binding.OriginalPoleSpace;
        }
        BmSDK.Framework.Debug.Log($"AKVR arm IK released: side={side} reason={reason} strength={limb.ControlStrength} target={limb.StrengthTarget}");
    }

    private void ReleaseArms(string reason)
    {
        ReleaseArm(0, reason);
        ReleaseArm(1, reason);
    }

    private void TickArmTracking()
    {
        if (_driveActive?.Invoke() != 1 || _readGrip == null)
        {
            ReleaseArms("disabled");
            _nextDriveStatus = 0;
            _driveFault = false;
            return;
        }
        if (_driveFault)
            return;

        long now = Environment.TickCount64;
        bool logStatus = now >= _nextDriveStatus;
        if (logStatus)
            _nextDriveStatus = now + 2000;

        var controller = Game.GetPlayerController(0);
        var pawn = controller.Pawn as BmSDK.BmScript.RPawnPlayerBm;
        if (pawn == null || !pawn.IsValid || pawn.Health <= 0 || controller.bCinematicMode ||
            pawn.Physics != Actor.EPhysics.PHYS_Walking || pawn.CurrentSpecialMove != null ||
            pawn.Mesh is not { } mesh || !mesh.IsValid || !mesh.bEnableSkeletalMeshSkelControls ||
            mesh.Animations is not AnimTree tree || tree != _verifiedTree)
        {
            ReleaseArms("walking Batman mesh unavailable");
            if (logStatus) BmSDK.Framework.Debug.Log("AKVR arm IK waiting for a registered walking Batman mesh");
            return;
        }

        var poses = mesh.SpaceBases;
        var component = mesh.LocalToWorldBoneAtom;
        if (poses.Stride != 32 || poses.Count != 473 || poses.Count > poses.Capacity ||
            !TryReadPose(component, out var rotation))
        {
            ReleaseArms("mesh pose unavailable");
            return;
        }

        Vector3 head = WorldPosition(poses[7], component, rotation);
        if (!IsFinite(head))
        {
            ReleaseArms("head pose unavailable");
            return;
        }
        var grips = _trackingGrips;
        Span<bool> gripValid = stackalloc bool[2];
        for (uint side = 0; side < 2; side++)
            gripValid[(int)side] = _readGrip(side, out grips[side]) == 1;
        for (int side = 0; side < 2; side++)
        {
            var grip = grips[side];
            if (!gripValid[side] || !IsFinite(grip.Position) ||
                !float.IsFinite(grip.Rotation.LengthSquared()) || grip.Rotation.LengthSquared() < .98f || grip.Rotation.LengthSquared() > 1.02f)
            {
                ReleaseArm(side, "tracking unavailable");
                if (logStatus) BmSDK.Framework.Debug.Log($"AKVR arm IK waiting for a fresh grip: side={side}");
                continue;
            }

            int upper = side == 0 ? 104 : 161;
            Vector3 shoulder = WorldPosition(poses[upper], component, rotation);
            Vector3 elbow = WorldPosition(poses[upper + 1], component, rotation);
            var wristPose = poses[upper + 2];
            Vector3 wrist = WorldPosition(wristPose, component, rotation);
            if (!IsFinite(shoulder) || !IsFinite(elbow) || !IsFinite(wrist) || !TryReadPose(wristPose, out var wristRotation))
            {
                ReleaseArm(side, "arm pose unavailable");
                continue;
            }

            Vector3 clavicle = WorldPosition(poses[upper - 1], component, rotation);
            UpdateArm(side, mesh, tree, poses, component, rotation, head, clavicle, shoulder, elbow, wrist,
                wristRotation, in grip, now);
        }
    }

    private static Vector3 WorldPosition(GameObject.FBoneAtom bone, GameObject.FBoneAtom component, Quaternion rotation) =>
        component.Translation + Vector3.Transform(bone.Translation * component.Scale, rotation);

    private void UpdateArm(int side, SkeletalMeshComponent mesh, AnimTree tree, TArray<GameObject.FBoneAtom> poses,
        GameObject.FBoneAtom component, Quaternion rotation, Vector3 head,
        Vector3 clavicle, Vector3 shoulder, Vector3 elbow, Vector3 wrist, Quaternion wristRotation, in GripPose grip, long now)
    {
        Quaternion inverse = Quaternion.Conjugate(rotation);
        Quaternion localGripRotation = Quaternion.Normalize(inverse * grip.Rotation);
        bool cameraAnchored = grip.CameraAnchored != 0;
        Vector3 localGrip = cameraAnchored ? Vector3.Zero : Vector3.Transform(grip.Position, inverse);
        var binding = _armBindings[side];
        if (binding == null)
        {
            var limb = _registeredLimbs[side];
            if (limb == null || !limb.IsValid || limb.Outer != tree || limb.ControlStrength != 0f ||
                limb.StrengthTarget != 0f || limb.BlendTimeToGo != 0f ||
                limb.bSetStrengthFromAnimNode || limb.bControlledByAnimMetada)
                return;

            Vector3 arm = wrist - shoulder;
            Vector3 upper = elbow - shoulder;
            if (arm.LengthSquared() < 100f)
                return;
            Vector3 axis = Vector3.Normalize(arm);
            Vector3 bend = upper - Vector3.Dot(upper, axis) * axis;
            if (bend.LengthSquared() < 1f)
                return;
            Vector3 pole = elbow + Vector3.Normalize(bend) * 15f;
            float upperLength = upper.Length();
            float lowerLength = Vector3.Distance(elbow, wrist);
            var boneAxis = limb.BoneAxis;
            bool invertBoneAxis = limb.bInvertBoneAxis;
            if (TryGetLimbAxis(side, poses, out var measuredAxis, out bool measuredInvert))
            {
                boneAxis = measuredAxis;
                invertBoneAxis = measuredInvert;
            }
            bool calibrated = _publishLimbPose != null && grip.Span > 0 && grip.GripForearm > 0 && grip.UnitsPerMeter > 0;
            Quaternion gripToWrist = Quaternion.Normalize(Quaternion.Conjugate(localGripRotation) * wristRotation);
            Vector3 wristDorsalAxis = default;
            bool rotationCalibrated = calibrated && grip.HasNeutralGrip != 0 &&
                TryCalibrateWristRotation(side, mesh, poses, wristRotation, grip.NeutralGrip,
                    grip.HasNeutralGrip == 2, out gripToWrist, out wristDorsalAxis);
            if (!rotationCalibrated)
                gripToWrist = Quaternion.Normalize(Quaternion.Conjugate(localGripRotation) * wristRotation);
            float wristOffset = calibrated ? grip.WristOffset * grip.UnitsPerMeter : 5f;
            binding = new ArmBinding
            {
                Tree = tree, Limb = limb, Generation = grip.Generation, CameraAnchored = cameraAnchored,
                GripOrigin = localGrip, LocalGrip = localGrip, WristOrigin = Vector3.Transform(wrist - head, inverse),
                GripToWristPosition = rotationCalibrated
                    ? Vector3.Transform((grip.HasNeutralGrip == 2 ? -Vector3.UnitX :
                        side == 0 ? Vector3.UnitY : -Vector3.UnitY) * wristOffset, Quaternion.Conjugate(grip.NeutralGrip))
                    : Vector3.Transform(Vector3.Normalize(elbow - wrist) * wristOffset, Quaternion.Conjugate(grip.Rotation)),
                GripToWrist = gripToWrist,
                WristDorsalAxis = wristDorsalAxis,
                NeutralGrip = localGripRotation, StartWrist = wristRotation, LastWrist = wristRotation,
                PoleOffset = cameraAnchored ? new Vector3(-10f, side == 0 ? -12f : 12f, -24f) * component.Scale
                    : Vector3.Transform(pole - shoulder, inverse),
                Clavicle = cameraAnchored && IsFinite(clavicle) &&
                    Vector3.DistanceSquared(shoulder, clavicle) is > 1f and < 1600f ? _registeredShoulders[side] : null,
                MinReach = MathF.Abs(upperLength - lowerLength) + 1f,
                MaxReach = upperLength + lowerLength - ElbowBendReserve,
                OriginalEffector = limb.EffectorLocation, OriginalPole = limb.JointTargetLocation,
                OriginalEffectorSpace = limb.EffectorLocationSpace, OriginalPoleSpace = limb.JointTargetLocationSpace,
                OriginalStretch = limb.bAllowStretching,
                OriginalBoneAxis = limb.BoneAxis, OriginalInvertBoneAxis = limb.bInvertBoneAxis,
                LastTarget = wrist, LastPole = pole, StartTick = now, LastTick = now, NextLog = now + 500,
            };
            if (!IsFinite(binding.WristOrigin) || !IsFinite(binding.GripToWristPosition) || binding.MaxReach <= binding.MinReach)
                return;

            _armBindings[side] = binding;
            limb.EffectorLocationSpace = SkelControlBase.EBoneControlSpace.BCS_WorldSpace;
            limb.JointTargetLocationSpace = SkelControlBase.EBoneControlSpace.BCS_WorldSpace;
            limb.EffectorLocation = wrist;
            limb.JointTargetLocation = pole;
            limb.BoneAxis = boneAxis;
            limb.bInvertBoneAxis = invertBoneAxis;
            limb.StrengthTarget = 1f;
            limb.ControlStrength = 1f;
            limb.bAllowStretching = false;
            int poseHook = PublishPose(side, mesh, binding, component, inverse);
            BmSDK.Framework.Debug.Log($"AKVR arm IK active: side={side} wrist={wrist} grip={grip.Position} cameraAnchored={cameraAnchored} " +
                $"poseHook={poseHook} rotationCalibrated={rotationCalibrated} upperLength={upperLength} lowerLength={lowerLength} " +
                $"maxReach={binding.MaxReach} clavicle={binding.Clavicle != null} boneAxis={boneAxis} inverted={invertBoneAxis}");
            return;
        }

        var active = binding.Limb;
        string? releaseReason = binding.Tree != tree || !active.IsValid || active.Outer != tree ? "mesh or limb changed" :
            grip.Generation != binding.Generation ? "tracking reference reset" :
            now - binding.LastTick > 250 ? "script tick gap" :
            active.ControlStrength != 1f || active.StrengthTarget != 1f ? "limb strength changed" :
            active.EffectorLocation != binding.LastTarget || active.JointTargetLocation != binding.LastPole ? "limb target changed" : null;
        if (releaseReason != null)
        {
            ReleaseArm(side, releaseReason);
            return;
        }
        if (binding.CameraAnchored != cameraAnchored)
        {
            if (binding.PositionChangedAt == 0)
                binding.PositionChangedAt = now;
            else if (now - binding.PositionChangedAt >= 100)
                ReleaseArm(side, "position reference changed");
            return;
        }
        binding.PositionChangedAt = 0;

        Vector3 gripStep = localGrip - binding.LocalGrip;
        float stepLength = gripStep.Length();
        float maxStep = Math.Clamp((now - binding.LastTick) * .7f, 8f, 35f);
        if (!float.IsFinite(stepLength))
        {
            ReleaseArm(side, "invalid grip movement");
            return;
        }
        binding.LocalGrip += stepLength > maxStep ? gripStep * (maxStep / stepLength) : gripStep;
        Vector3 desired = cameraAnchored
            ? grip.Position + Vector3.Transform(binding.GripToWristPosition, grip.Rotation)
            : head + Vector3.Transform(binding.WristOrigin + binding.LocalGrip - binding.GripOrigin, rotation);
        Vector3 start = head + Vector3.Transform(binding.WristOrigin, rotation);
        desired = Vector3.Lerp(start, desired, Math.Clamp((now - binding.StartTick) / 250f, 0f, 1f));
        Vector3 displacement = desired - shoulder;
        float distance = displacement.Length();
        if (!float.IsFinite(distance) || distance < 1f)
        {
            ReleaseArm(side, "invalid arm target");
            return;
        }

        float requestedReach = distance;
        if (binding.Clavicle is { IsValid: true } shoulderControl && shoulderControl.Outer == tree && IsFinite(clavicle))
        {
            // SpaceBases includes the previous additive control. Remove its
            // displacement before calculating this frame's reach budget.
            Vector3 previousShift = Vector3.Transform(binding.ClavicleShift * component.Scale, rotation);
            Vector3 neutralShoulder = shoulder - previousShift;
            Vector3 fromNeutral = desired - neutralShoulder;
            requestedReach = fromNeutral.Length();
            // Ease the shoulder in over the last 6 cm of reach. Beyond that
            // zone, move with the hand until the clavicle travel limit.
            float lead = 6f * component.Scale;
            float excess = requestedReach - binding.MaxReach;
            float onset = Math.Clamp((excess + lead) / lead, 0f, 1f);
            float extension = Math.Min(18f * component.Scale,
                .5f * lead * onset * onset + MathF.Max(0f, excess));
            Vector3 shift = extension > 0f ? fromNeutral * (extension / requestedReach) : Vector3.Zero;
            float blend = 1f - MathF.Exp(-(now - binding.LastTick) / 70f);
            binding.ClavicleShift = Vector3.Lerp(binding.ClavicleShift,
                Vector3.Transform(shift, inverse) / component.Scale, blend);
            shoulderControl.BoneTranslation = binding.ClavicleShift;
            shoulderControl.StrengthTarget = 1f;
            shoulderControl.ControlStrength = 1f;
            shoulder = neutralShoulder + Vector3.Transform(binding.ClavicleShift * component.Scale, rotation);
            displacement = desired - shoulder;
            distance = displacement.Length();
        }
        if (!(distance > 0.001f) || !float.IsFinite(distance))
        {
            ReleaseArm(side, "invalid shoulder-adjusted arm target");
            return;
        }

        if (now >= binding.NextLog)
        {
            float orientationError = MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(wristRotation, binding.LastWrist)), 0f, 1f)) * 114.59156f;
            Vector3 shoulderInBody = Vector3.Transform(shoulder - component.Translation, inverse) / component.Scale;
            BmSDK.Framework.Debug.Log($"AKVR arm IK pose: side={side} wristError={Vector3.Distance(wrist, binding.LastTarget)} " +
                $"rotationErrorDeg={orientationError} requestedReach={requestedReach} maxReach={binding.MaxReach} " +
                $"reachShortfall={MathF.Max(0, distance - binding.MaxReach)} clavicleShift={binding.ClavicleShift.Length() * component.Scale} cameraAnchored={cameraAnchored} " +
                $"shoulderLocal={shoulderInBody} shoulder={shoulder} elbow={elbow} wrist={wrist}");
            binding.NextLog = now + 500;
        }
        binding.LastTarget = shoulder + displacement * (Math.Clamp(distance, binding.MinReach, binding.MaxReach) / distance);
        Quaternion desiredWrist = Quaternion.Normalize(localGripRotation * binding.GripToWrist);
        binding.LastWrist = Quaternion.Slerp(binding.StartWrist, desiredWrist,
            Math.Clamp((now - binding.StartTick) / 250f, 0f, 1f));
        Quaternion gripDelta = localGripRotation * Quaternion.Conjugate(binding.NeutralGrip);
        Vector3 steeredPole = cameraAnchored ? binding.PoleOffset :
            Vector3.Lerp(binding.PoleOffset, Vector3.Transform(binding.PoleOffset, gripDelta), .30f);
        if (cameraAnchored && binding.WristDorsalAxis != Vector3.Zero)
        {
            Vector3 reachAxis = Vector3.Transform(displacement / distance, inverse);
            Vector3 dorsal = Vector3.Transform(binding.WristDorsalAxis, binding.LastWrist);
            // The sine stays continuous even when the hand turns past 180°.
            // Near vertical the body's up axis gives progressively less steering.
            float roll = Vector3.Dot(Vector3.Cross(Vector3.UnitZ, dorsal), reachAxis);
            float bendWeight = Math.Clamp((binding.MaxReach - distance) / (12f * component.Scale), 0f, 1f);
            float elbowFollow = .55f * roll * (.35f + .65f * bendWeight);
            steeredPole = Vector3.Transform(steeredPole, Quaternion.CreateFromAxisAngle(reachAxis, elbowFollow));
        }
        binding.LastPole = shoulder + Vector3.Transform(steeredPole, rotation);
        binding.LastTick = now;
        active.EffectorLocation = binding.LastTarget;
        active.JointTargetLocation = binding.LastPole;
        PublishPose(side, mesh, binding, component, inverse);
    }

    private static bool TryGetLimbAxis(int side, TArray<GameObject.FBoneAtom> poses,
        out GameObject.EAxis axis, out bool inverted)
    {
        axis = GameObject.EAxis.AXIS_NONE;
        inverted = false;
        int upperIndex = side == 0 ? 104 : 161;
        var upper = poses[upperIndex];
        var forearm = poses[upperIndex + 1];
        var hand = poses[upperIndex + 2];
        if (!TryReadPose(upper, out var upperRotation) || !TryReadPose(forearm, out var forearmRotation))
            return false;
        Vector3 upperLocal = Vector3.Transform(Vector3.Normalize(forearm.Translation - upper.Translation),
            Quaternion.Conjugate(upperRotation));
        Vector3 lowerLocal = Vector3.Transform(Vector3.Normalize(hand.Translation - forearm.Translation),
            Quaternion.Conjugate(forearmRotation));
        if (!IsFinite(upperLocal) || !IsFinite(lowerLocal))
            return false;

        // UE3 uses one signed long axis for both segments. Change it only
        // when both bones independently agree on the same signed axis.
        for (int i = 0; i < 3; i++)
        {
            float a = i == 0 ? upperLocal.X : i == 1 ? upperLocal.Y : upperLocal.Z;
            float b = i == 0 ? lowerLocal.X : i == 1 ? lowerLocal.Y : lowerLocal.Z;
            if (MathF.Abs(a) < .95f || MathF.Abs(b) < .95f || a * b <= 0f) continue;
            axis = i == 0 ? GameObject.EAxis.AXIS_X : i == 1 ? GameObject.EAxis.AXIS_Y : GameObject.EAxis.AXIS_Z;
            inverted = a < 0f;
            return true;
        }
        return false;
    }

    private static bool TryCalibrateWristRotation(int side, SkeletalMeshComponent mesh, TArray<GameObject.FBoneAtom> poses,
        Quaternion wristRotation, Quaternion capturedGrip, bool forwardPose, out Quaternion gripToWrist,
        out Vector3 wristDorsalAxis)
    {
        gripToWrist = Quaternion.Identity;
        wristDorsalAxis = default;
        string name = side == 0 ? "L" : "R";
        int thumb = mesh.MatchRefBone(new FName($"Bip01_{name}_Finger0"));
        int middle = mesh.MatchRefBone(new FName($"Bip01_{name}_Finger2"));
        if (thumb < 0 || thumb >= poses.Count || middle < 0 || middle >= poses.Count)
            return false;
        Vector3 origin = poses[side == 0 ? 106 : 163].Translation;
        Vector3 fingers = poses[middle].Translation - origin;
        Vector3 thumbDirection = poses[thumb].Translation - origin;
        if (!IsFinite(fingers) || !IsFinite(thumbDirection) || fingers.LengthSquared() < 1f)
            return false;
        fingers = Vector3.Normalize(fingers);
        thumbDirection -= fingers * Vector3.Dot(fingers, thumbDirection);
        if (thumbDirection.LengthSquared() < .25f)
            return false;
        thumbDirection = Vector3.Normalize(thumbDirection);

        Quaternion currentHand = HandAxes(fingers, thumbDirection);
        Quaternion handToAnatomy = Quaternion.Conjugate(wristRotation) * currentHand;
        Quaternion referenceHand = forwardPose
            ? HandAxes(Vector3.UnitX, side == 0 ? Vector3.UnitY : -Vector3.UnitY)
            : HandAxes(side == 0 ? -Vector3.UnitY : Vector3.UnitY, Vector3.UnitX);
        Quaternion referenceWrist = referenceHand * Quaternion.Conjugate(handToAnatomy);
        gripToWrist = Quaternion.Normalize(Quaternion.Conjugate(capturedGrip) * referenceWrist);
        if (!float.IsFinite(gripToWrist.LengthSquared())) return false;
        wristDorsalAxis = Vector3.Transform(Vector3.Cross(fingers, thumbDirection) * (side == 0 ? 1f : -1f),
            Quaternion.Conjugate(wristRotation));
        return true;
    }

    private static Quaternion HandAxes(Vector3 fingers, Vector3 thumb)
    {
        Vector3 normal = Vector3.Cross(fingers, thumb);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            fingers.X, fingers.Y, fingers.Z, 0,
            thumb.X, thumb.Y, thumb.Z, 0,
            normal.X, normal.Y, normal.Z, 0,
            0, 0, 0, 1)));
    }

    private int PublishPose(int side, SkeletalMeshComponent mesh, ArmBinding binding,
        GameObject.FBoneAtom component, Quaternion inverse)
    {
        if (_publishLimbPose == null)
            return 0;
        float inverseScale = 1f / component.Scale;
        var pose = new CalibratedLimbPose
        {
            Orientation = binding.LastWrist,
            Target = Vector3.Transform(binding.LastTarget - component.Translation, inverse) * inverseScale,
            Pole = Vector3.Transform(binding.LastPole - component.Translation, inverse) * inverseScale,
        };
        return _publishLimbPose((uint)side, mesh.Ptr, binding.Limb.Ptr, in pose);
    }

    private void InventoryLimbControls(SkeletalMeshComponent mesh, AnimTree? tree)
    {
        var instances = mesh.SkelControlInstances;
        var ticks = mesh.SkelControlTickArray;
        const int maxEntries = 2048;
        if (instances.Count > maxEntries || ticks.Count > maxEntries)
        {
            BmSDK.Framework.Debug.Log($"AKVR IK limb scan skipped: instances={instances.Count} ticks={ticks.Count}");
            return;
        }

        Span<int> armIndices = stackalloc int[6];
        for (int i = 0; i < armIndices.Length; i++)
            armIndices[i] = (_mask & (1u << (i / 3))) != 0 ? mesh.MatchRefBone(_bones[i]) : -1;

        int total = 0;
        int armMatches = 0;
        for (int i = 0; i < instances.Count; i++)
        {
            var instance = instances[i];
            if (instance.Control is not SkelControlLimb control || !control.IsValid)
                continue;
            total++;

            int armSlot = instance.MainBone >= 0 ? armIndices.IndexOf(instance.MainBone) : -1;
            if (armSlot < 0)
                continue;
            armMatches++;

            int tickMatches = 0;
            for (int j = 0; j < ticks.Count; j++)
                if (ticks[j] == control)
                    tickMatches++;

            var template = mesh.AnimTreeTemplate;
            bool runtimeMatch = tree != null && tree.FindSkelControl(control.ControlName) == control;
            bool templateMatch = template != null && template.FindSkelControl(control.ControlName) == control;
            BmSDK.Framework.Debug.Log(
                $"AKVR IK arm limb: side={armSlot / 3} bone={_bones[armSlot]} mainBone={instance.MainBone} " +
                $"instance={i} control={control.GetPathName()} tickMatches={tickMatches} " +
                $"outerIsRuntimeTree={tree != null && control.Outer == tree} runtimeNameMatch={runtimeMatch} templateNameMatch={templateMatch} " +
                $"strength={control.ControlStrength} strengthTarget={control.StrengthTarget} errors={control.InitErrors} " +
                $"effectorSpace={control.EffectorLocationSpace} jointSpace={control.JointTargetLocationSpace} " +
                $"rotateJoint={control.bRotateJoint} preserveWristRotation={control.bMaintainEffectorRelRot} " +
                $"rotateFromEffectorSpace={control.bTakeRotationFromEffectorSpace}");
        }
        BmSDK.Framework.Debug.Log($"AKVR IK limb scan: instances={instances.Count} limbInstances={total} armMatches={armMatches} mappedArms={_mask}");
    }

    private void InventoryWristControl(SkeletalMeshComponent mesh, int side)
    {
        int wristBone = mesh.MatchRefBone(_bones[side * 3 + 2]);
        var instances = mesh.SkelControlInstances;
        var ticks = mesh.SkelControlTickArray;
        const int maxEntries = 2048;
        if (wristBone < 0 || instances.Count > maxEntries || ticks.Count > maxEntries)
        {
            BmSDK.Framework.Debug.Log($"AKVR IK wrist skipped: side={side} bone={wristBone} instances={instances.Count} ticks={ticks.Count}");
            return;
        }

        int candidates = 0;
        for (int i = 0; i < instances.Count; i++)
        {
            var instance = instances[i];
            if (instance.MainBone != wristBone || instance.Control is not SkelControl_CCD_IK control || !control.IsValid)
                continue;

            int tickIndex = -1;
            int tickMatches = 0;
            for (int j = 0; j < ticks.Count; j++)
            {
                if (ticks[j] != control)
                    continue;
                if (tickMatches++ == 0)
                    tickIndex = j;
            }

            var tree = mesh.Animations as AnimTree;
            var template = mesh.AnimTreeTemplate;
            bool runtimeMatch = tree != null && tree.FindSkelControl(control.ControlName) == control;
            bool templateMatch = template != null && template.FindSkelControl(control.ControlName) == control;
            BmSDK.Framework.Debug.Log(
                $"AKVR IK wrist control: side={side} bone={wristBone} control={control.GetPathName()} name={control.ControlName} " +
                $"instance={i} tickIndex={tickIndex} tickMatches={tickMatches} outerIsRuntimeTree={control.Outer == tree && tree != null} " +
                $"runtimeNameMatch={runtimeMatch} templateNameMatch={templateMatch} " +
                $"space={control.EffectorLocationSpace} spaceBone={control.EffectorSpaceBoneName} " +
                $"boneTranslation={control.EffectorTranslationFromBone} componentOffset={control.ComponentOffsetEnabled} local={control.Localspace} " +
                $"chainBones={control.NumBones} ignoredBones={control.IgnoreNumBones} tailFirst={control.bStartFromTail} " +
                $"iterations={control.IterationsCount} perBone={control.MaxPerBoneIterations} precision={control.Precision} maxAngleStep={control.MaxAngleSteps} " +
                $"postPhysics={control.bPostPhysicsController} scriptTick={control.bShouldTickInScript} ownerTick={control.bShouldTickOwner} " +
                $"animNodeStrength={control.bSetStrengthFromAnimNode} metadataStrength={control.bControlledByAnimMetada} " +
                $"strength={control.ControlStrength} strengthTarget={control.StrengthTarget} blendRemaining={control.BlendTimeToGo}");
            _wristControls[side] = control;
            candidates++;
        }
        if (candidates != 1)
        {
            _wristControls[side] = null;
            BmSDK.Framework.Debug.Log($"AKVR IK wrist unresolved: side={side} bone={wristBone} ccdInstances={candidates}");
        }
        _wristBoneIndices[side] = wristBone;
    }

    private static bool IsFinite(Vector3 position) =>
        float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);

    private static bool TryReadPose(GameObject.FBoneAtom atom, out Quaternion rotation)
    {
        var value = atom.Rotation;
        rotation = new Quaternion(value.X, value.Y, value.Z, value.W);
        float lengthSquared = rotation.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 0.98f || lengthSquared > 1.02f ||
            !IsFinite(atom.Translation) || !float.IsFinite(atom.Scale) || atom.Scale <= 0f)
            return false;

        rotation = Quaternion.Normalize(rotation);
        return true;
    }

    private static string DescribeWristRotation(SkeletalMeshComponent mesh, int bone, Vector3 worldPosition)
    {
        // Copy a current component-owned pose value. GetBoneQuaternion dispatches
        // through ProcessEvent and previously crashed on Knight's loading transition.
        var poses = mesh.SpaceBases;
        int count = poses.Count;
        if (bone < 0 || bone >= count || count > 512 || count > poses.Capacity || poses.Stride != 32)
            return $"componentRotation=unavailable poseCount={count}";

        var wrist = poses[bone];
        if (!TryReadPose(wrist, out var componentRotation))
            return "componentRotation=invalid";

        // Check the component-to-world frame against the established position getter.
        // This residual helps identify stale or mismatched transforms on the live build.
        var component = mesh.LocalToWorldBoneAtom;
        if (!TryReadPose(component, out var componentToWorld) || !IsFinite(worldPosition))
            return $"componentRotation={componentRotation} worldPositionError=unavailable";

        Vector3 expectedWorld = component.Translation +
            Vector3.Transform(wrist.Translation * component.Scale, componentToWorld);
        float error = Vector3.Distance(expectedWorld, worldPosition);
        return $"componentRotation={componentRotation} worldPositionError={error}";
    }

    private void SampleWrist(SkeletalMeshComponent mesh, int side, long now, int meshTick)
    {
        var control = _wristControls[side];
        if (control == null || !control.IsValid)
            return;

        FName wrist = _bones[side * 3 + 2];
        Vector3 position = mesh.GetBoneLocation(wrist);
        string pose = DescribeWristRotation(mesh, _wristBoneIndices[side], position);
        BmSDK.Framework.Debug.Log(
            $"AKVR IK wrist OnTick: ms={now} side={side} meshTick={meshTick} meshTickAfter={mesh.TickTag} controlTick={control.ControlTickTag} " +
            $"strength={control.ControlStrength} strengthTarget={control.StrengthTarget} blendRemaining={control.BlendTimeToGo} " +
            $"effector={control.EffectorLocation} wristPosition={position} {pose}");
    }

    public override void OnEnterGame() { ReleaseArms("world changed"); _verifiedTree=null; Array.Clear(_registeredLimbs); _mesh=null; _runtimeTree=null; _fault=false; }
    public override void OnEnterMenu() { ReleaseArms("menu entered"); _verifiedTree=null; Array.Clear(_registeredLimbs); _mesh=null; _runtimeTree=null; _mask=0; }
    public override void OnTick()
    {
        Resolve();
        try { VerifyInactiveRegistration(); TickArmTracking(); }
        catch (InvalidOperationException) { ReleaseArms("world unavailable"); }
        catch (Exception error) {
            ReleaseArms("driver error");
            _driveFault = true;
            BmSDK.Framework.Debug.Log("AKVR arm IK driver: " + error.Message);
        }
        if (_active == null || _fault) return;
        if (_active() == 0)
        {
            _mesh = null;
            _runtimeTree = null;
            Array.Clear(_wristControls);
            return;
        }
        try {
            var controller=Game.GetPlayerController(0);
            var pawn=controller.Pawn as RPawnPlayer;
            if(pawn==null || !pawn.IsValid || controller.bCinematicMode || pawn.Health<=0 || pawn.Physics!=Actor.EPhysics.PHYS_Walking || pawn.CurrentSpecialMove!=null) { _report!(0); return; }
            var mesh=pawn.Mesh;
            if(mesh==null || !mesh.IsValid || mesh.IsClassDefaultObject) { _report!(0); return; }
            if(_mesh!=mesh || !_mesh.IsValid || _runtimeTree!=mesh.Animations) {
                if(Environment.TickCount64<_nextInventory) { _report!(0); return; }
                _nextInventory=Environment.TickCount64+1000;
                Inventory(mesh);
            }
            _report!(_mask);
            if(!_haveHead) return;
            // Diagnostic solves need no full-rate repeated bone queries. The
            // native target mailbox still receives every normal XR input sample.
            long now=Environment.TickCount64;
            if (_wristSamplesRemaining > 0 && now >= _nextWristSample)
            {
                _nextWristSample = now + 250;
                int meshTick = mesh.TickTag;
                if (meshTick != _lastSampledMeshTick)
                {
                    _lastSampledMeshTick = meshTick;
                    _wristSamplesRemaining--;
                    SampleWrist(mesh, 0, now, meshTick);
                    SampleWrist(mesh, 1, now, meshTick);
                }
            }
            if(now<_nextPreview) return;
            _nextPreview=now+50;
            Vector3 head=mesh.GetBoneLocation(_head);
            for(uint side=0;side<2;++side) {
                if((_mask&(1u<<(int)side))==0) continue;
                int b=(int)side*3;
                var sample=new Rig { shoulder=mesh.GetBoneLocation(_bones[b]),elbow=mesh.GetBoneLocation(_bones[b+1]),
                    hand=mesh.GetBoneLocation(_bones[b+2]),head=head,pole=new Vector3(-.2f,side==0?-1:1,-.5f) };
                _evaluate!(side,in sample,out _); // solver preview only; result is never assigned to bones
            }
        } catch(InvalidOperationException) { _report?.Invoke(0); } // viewport/world not ready: retry
        catch(Exception error) { _fault=true; _report?.Invoke(0); BmSDK.Framework.Debug.Log("AKVR IK read-only probe stopped: "+error.Message); }
    }
}
