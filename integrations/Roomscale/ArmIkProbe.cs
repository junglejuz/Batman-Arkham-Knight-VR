using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate void PublishHudRig(float* pose);
    private Active? _hudBonesRequested;
    private PublishHudRig? _publishHudRig;
    private bool _hudRigPublished;
    private bool _hudRigPublishedThisTick;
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
    private const string TorsoControlName = "AkvrFirstPersonTorso";
    private const string PelvisControlName = "AkvrFirstPersonPelvis";
    private static readonly string[] FootControlNames = ["AkvrLeftFootPlant", "AkvrRightFootPlant"];
    private static FName PelvisBone => new("Bip01_Pelvis");
    // The abdomen is weighted to this bone and Spine1, below the chest.
    private const string TorsoRootBone = "Bip01_Spine";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadTorsoAnchor(nint mesh, out Vector3 position, out float heading);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadTorsoLean(out Vector3 position);
    private ReadTorsoAnchor? _readTorsoAnchor;
    private ReadTorsoLean? _readTorsoLean;
    private SkelControlSingleBone? _registeredTorso;
    private SkelControlSingleBone? _registeredPelvis;
    private readonly SkelControlLimb?[] _registeredFeet = new SkelControlLimb?[2];
    private readonly int[] _footIndices = [-1, -1];
    private readonly int[] _kneeIndices = [-1, -1];
    private readonly int[] _thighIndices = [-1, -1];
    private readonly Vector3[] _plantedFeet = new Vector3[2];
    private readonly Vector3[] _kneeTargets = new Vector3[2];
    private bool _feetPlanted;
    private long? _feetSettledSince;
    private long _footPlantAt;
    private float _footPlantWeight;
    private Vector3 _pelvisShift;
    private Vector3 _torsoShift;
    private Quaternion _torsoRotation = Quaternion.Identity;
    private float _torsoYaw;
    private Quaternion? _standingSpine;
    private Vector3 _standingChestOffset;
    private readonly float[] _standingShoulderHeight = new float[2];
    private float _sampledChestHeight, _locomotionUpperBodyWeight;
    private int _torsoSpineIndex = -1;
    private int _chestSpineIndex = -1;
    private int? _torsoPoseTick;
    private long? _torsoAnchorGapStart;
    private const int TorsoAnchorGraceMs = 100;
    private static readonly string TorsoTestFlag = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
        "akn", "torso_ab_off.txt");
    private long _nextTorsoTestCheck;
    private bool _torsoTestOff;
    private static readonly string TorsoTraceFlag = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(TorsoTestFlag)!, "torso_pose.trace");
    private static readonly string TorsoCrouchTraceFlag = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(TorsoTestFlag)!, "torso_crouch.trace");
    private StringBuilder? _torsoTrace;
    private long _torsoTraceUntil;
    private bool _torsoTraceIsCrouch;
    private bool _torsoTraceWaitForStanding;
    private SetRegistrationCallback? _setRegistrationCallback;
    private GCHandle _registrationCallback;
    private AnimTree? _lastRegistrationTree;
    private long _nextRegistrationCheck;
    private readonly SkelControlLimb?[] _registeredLimbs = new SkelControlLimb?[2];
    private readonly SkelControlSingleBone?[] _registeredShoulders = new SkelControlSingleBone?[2];
    private AnimTree? _verifiedTree;
    private readonly ArmBinding?[] _armBindings = new ArmBinding?[2];
    private readonly string[] _stopSamples = new string[192];
    private readonly string[] _stopArmRelease = new string[2];
    private bool _stopTraceArmed, _stopTraceSawMotion;
    private int _stopTraceCount;
    private long _nextStopTraceCheck, _stopTraceFinish;
    private static readonly string StopTraceFlag = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(TorsoTestFlag)!, "arm_stop.trace");
    private long _nextArmGapLog;
    private readonly long[] _wheelFadeStarted = new long[2];
    private readonly GripPose[] _trackingGrips = new GripPose[2];
    private readonly BatmobileHandles _batmobileHandles = new();
    private readonly HandFingerRig _fingerRig = new();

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
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ViewGripPose
    {
        public GripPose Grip;
        public Vector3 PawnLocation;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadGrip(uint side, out GripPose result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadViewGrip(uint side, nint pawn, out ViewGripPose result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishLimbPose(uint side, nint mesh, nint control, in CalibratedLimbPose pose);
    private Active? _driveActive;
    private ReadGrip? _readGrip;
    private ReadViewGrip? _readViewGrip;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadCockpitGrip(uint side, nint driver, nint vehicle, float x, float y, float z,
        float pitch, float yaw, float roll, out GripPose result);
    private ReadCockpitGrip? _readCockpitGrip;
    private nint _armVehicle;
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
        public Vector3 ShoulderExtension;
        public Vector3 WristDorsalAxis;
        public uint Generation;
        public bool CameraAnchored;
        public bool ComponentTargets;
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
        ClearHudRig();
        _batmobileHandles.Reset();
        if (BatmobileHandles.Active == _batmobileHandles) BatmobileHandles.Active = null;
        ReleaseArms("script unloaded");
        _fingerRig.Unbind();
        ReleaseTorso();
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
            if (mesh.Outer is not BmSDK.BmScript.RPawnPlayerBm pawn ||
                mesh.IsClassDefaultObject || mesh.Animations is not AnimTree tree || tree.Ptr != treePointer ||
                mesh.AnimTreeTemplate is not { } template || template == tree ||
                template.GetPathName() != "AnimTree_Generic.PlayerCharacter" || tree == _lastRegistrationTree)
                return;

            // The pawn can publish its Mesh pointer after this registration call.
            // Identify the incoming rig by its wrist and clavicle slots instead.
            if (mesh.MatchRefBone(new FName("Bip01_L_Hand")) != 106 ||
                mesh.MatchRefBone(new FName("Bip01_R_Hand")) != 163 ||
                mesh.MatchRefBone(new FName("Bip01_L_Clavicle")) != 103 ||
                mesh.MatchRefBone(new FName("Bip01_R_Clavicle")) != 160)
                return;

            if (pawn.Mesh != mesh)
                BmSDK.Framework.Debug.Log("AKVR IK verified incoming Batman rig before pawn mesh assignment");
            _lastRegistrationTree = tree;
            PrepareLimb(mesh, tree, "L", 106, "LeftHandIk", LeftLimbName);
            PrepareLimb(mesh, tree, "R", 163, "RightHandIK", RightLimbName);
            PrepareClavicle(mesh, tree, 0, 103);
            PrepareClavicle(mesh, tree, 1, 160);
            var spine = new FName(TorsoRootBone);
            if (mesh.BoneIsChildOf(new FName("Bip01_Spine3"), spine) &&
                mesh.BoneIsChildOf(new FName("Bip01_Head"), spine) &&
                mesh.BoneIsChildOf(new FName("Bip01_L_Clavicle"), spine) &&
                mesh.BoneIsChildOf(new FName("Bip01_R_Clavicle"), spine))
            {
                PrepareTranslationControl(mesh, tree, spine, mesh.MatchRefBone(spine), TorsoControlName);
                if (mesh.BoneIsChildOf(spine, PelvisBone))
                {
                    PrepareTranslationControl(mesh, tree, PelvisBone, mesh.MatchRefBone(PelvisBone), PelvisControlName);
                    PrepareFoot(mesh, tree, 0);
                    PrepareFoot(mesh, tree, 1);
                }
            }
            HandFingerRig.Prepare(mesh, tree);
            DirectHeadTracking.Prepare(mesh, tree);
        }
        catch (Exception error)
        {
            BmSDK.Framework.Debug.Log("AKVR IK inactive arm registration stopped: " + error.Message);
        }
    }

    private static void PrepareClavicle(SkeletalMeshComponent mesh, AnimTree tree, int side, int index)
    {
        var bone = new FName(side == 0 ? "Bip01_L_Clavicle" : "Bip01_R_Clavicle");
        PrepareTranslationControl(mesh, tree, bone, index, ShoulderControlNames[side]);
    }

    private static void PrepareTranslationControl(SkeletalMeshComponent mesh, AnimTree tree, FName bone,
        int index, string name)
    {
        var lists = tree.SkelControlLists;
        if (index < 0 || mesh.MatchRefBone(bone) != index || lists.Count <= 0 || lists.Count >= 2048)
            return;
        for (int i = 0; i < lists.Count; i++)
            if (lists[i].BoneName == bone)
                return;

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
            bApplyRotation = name == TorsoControlName,
            bAddRotation = name == TorsoControlName,
            BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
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

    private static FName FootBone(int side) => new(side == 0 ? "Bip01_L_Foot" : "Bip01_R_Foot");

    private static void PrepareFoot(SkeletalMeshComponent mesh, AnimTree tree, int side)
    {
        var foot = FootBone(side);
        var lists = tree.SkelControlLists;
        if (mesh.MatchRefBone(foot) < 0 || !mesh.BoneIsChildOf(foot, PelvisBone) ||
            lists.Count <= 0 || lists.Count >= 2048) return;
        for (int i = 0; i < lists.Count; i++)
            if (lists[i].BoneName == foot) return;

        string name = FootControlNames[side];
        var control = new SkelControlLimb(tree, name)
        {
            ControlName = new FName(name),
            ControlStrength = 0f,
            StrengthTarget = 0f,
            BlendTimeToGo = 0f,
            bSetStrengthFromAnimNode = false,
            bControlledByAnimMetada = false,
            EffectorLocationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
            JointTargetLocationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
            bTakeRotationFromEffectorSpace = false,
            bMaintainEffectorRelRot = false,
            bAllowStretching = false,
            StretchRollBoneName = FName.None,
        };
        if (control.Outer == tree && control.NextControl == null)
            lists.Add(new AnimTree.FSkelControlListHead { BoneName = foot, ControlHead = control });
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
            _fingerRig.Resolve(module);
            ResolveHudRig(module);
            var torsoAnchor = GetProcAddress(module, "akvr_fp_torso_pose");
            if (torsoAnchor != IntPtr.Zero)
                _readTorsoAnchor = Marshal.GetDelegateForFunctionPointer<ReadTorsoAnchor>(torsoAnchor);
            var torsoLean = GetProcAddress(module, "akvr_fp_torso_lean");
            if (torsoLean != IntPtr.Zero)
                _readTorsoLean = Marshal.GetDelegateForFunctionPointer<ReadTorsoLean>(torsoLean);
            var drive = GetProcAddress(module, "akvr_arm_ik_drive_active");
            var grip = GetProcAddress(module, "akvr_arm_ik_read_calibrated_grip_v3");
            if (drive != IntPtr.Zero && grip != IntPtr.Zero && Marshal.SizeOf<GripPose>() == 96)
            {
                _driveActive = Marshal.GetDelegateForFunctionPointer<Active>(drive);
                _readGrip = Marshal.GetDelegateForFunctionPointer<ReadGrip>(grip);
            }
            var viewGrip = GetProcAddress(module, "akvr_arm_ik_read_calibrated_grip_v4");
            var cockpitGrip = GetProcAddress(module, "akvr_arm_ik_read_batmobile_grip");
            if (cockpitGrip != IntPtr.Zero && Marshal.SizeOf<GripPose>() == 96)
                _readCockpitGrip = Marshal.GetDelegateForFunctionPointer<ReadCockpitGrip>(cockpitGrip);
            if (viewGrip != IntPtr.Zero && Marshal.SizeOf<ViewGripPose>() == 108)
                _readViewGrip = Marshal.GetDelegateForFunctionPointer<ReadViewGrip>(viewGrip);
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

        var possessed = Game.GetPlayerController(0).Pawn;
        var pawn = (possessed as RVehicleBatmobileBase)?.Driver as BmSDK.BmScript.RPawnPlayerBm ??
            possessed as BmSDK.BmScript.RPawnPlayerBm;
        if (pawn == null || !pawn.IsValid || pawn.Mesh is not { } mesh || !mesh.IsValid ||
            mesh.Animations is not AnimTree tree || tree == _verifiedTree)
            return;

        var instances = mesh.SkelControlInstances;
        var ticks = mesh.SkelControlTickArray;
        if (instances.Count <= 0 || instances.Count > 2048 || ticks.Count > 2048)
            return;
        ReleaseTorso();
        _registeredTorso = null;
        _registeredPelvis = null;
        Array.Clear(_registeredFeet);
        _standingSpine = null;
        _verifiedTree = tree;
        ReportRegistration(mesh, tree);
        _registeredLimbs[0] = VerifyLimb(tree, instances, ticks, 106, LeftLimbName, "L");
        _registeredLimbs[1] = VerifyLimb(tree, instances, ticks, 163, RightLimbName, "R");
        Array.Clear(_registeredShoulders);
        int spine = mesh.MatchRefBone(new FName(TorsoRootBone));
        int pelvis = mesh.MatchRefBone(PelvisBone);
        for (int side = 0; side < 2; side++)
        {
            var foot = FootBone(side);
            _footIndices[side] = mesh.MatchRefBone(foot);
            var knee = _footIndices[side] >= 0 ? mesh.GetParentBone(foot) : FName.None;
            _kneeIndices[side] = mesh.MatchRefBone(knee);
            _thighIndices[side] = _kneeIndices[side] >= 0 ? mesh.MatchRefBone(mesh.GetParentBone(knee)) : -1;
            if (_thighIndices[side] >= 0)
                _registeredFeet[side] = VerifyLimb(tree, instances, ticks, _footIndices[side],
                    FootControlNames[side], side == 0 ? "left foot" : "right foot");
        }
        _torsoSpineIndex = spine;
        _chestSpineIndex = mesh.MatchRefBone(new FName("Bip01_Spine3"));
        for (int i = 0; i < instances.Count; i++)
        {
            var instance = instances[i];
            int side = instance.MainBone == 103 ? 0 : instance.MainBone == 160 ? 1 : -1;
            bool torso = spine >= 0 && instance.MainBone == spine;
            bool hips = pelvis >= 0 && instance.MainBone == pelvis;
            if ((!torso && !hips && side < 0) || instance.Control is not SkelControlSingleBone shoulder || shoulder.Outer != tree ||
                shoulder.ControlName.ToString() != (torso ? TorsoControlName : hips ? PelvisControlName : ShoulderControlNames[side]) || shoulder.ControlStrength != 0f ||
                shoulder.StrengthTarget != 0f || !string.IsNullOrEmpty(shoulder.InitErrors.ToString()))
                continue;
            int entries = 0;
            for (int j = 0; j < ticks.Count; j++)
                if (ticks[j] == shoulder) entries++;
            if (entries == 1)
            {
                if (torso) _registeredTorso = shoulder;
                else if (hips) _registeredPelvis = shoulder;
                else _registeredShoulders[side] = shoulder;
            }
        }
        BmSDK.Framework.Debug.Log($"AKVR clavicle registration: left={_registeredShoulders[0] != null} right={_registeredShoulders[1] != null}");
        BmSDK.Framework.Debug.Log($"AKVR first-person torso registration: {_registeredTorso != null}");
        BmSDK.Framework.Debug.Log($"AKVR physical crouch registration: pelvis={_registeredPelvis != null} leftFoot={_registeredFeet[0] != null} rightFoot={_registeredFeet[1] != null}");
        try { _fingerRig.Verify(mesh, tree); }
        catch (Exception error) { BmSDK.Framework.Debug.Log("AKVR hand gesture registration: " + error.Message); }
    }

    private void ReleaseTorso()
    {
        _locomotionUpperBodyWeight = 0f;
        ReleaseFeet();
        _feetSettledSince = null;
        _footPlantAt = 0;
        _footPlantWeight = 0f;
        _pelvisShift = default;
        if (_registeredTorso is { IsValid: true } torso)
        {
            torso.ControlStrength = 0f;
            torso.StrengthTarget = 0f;
            torso.BoneTranslation = default;
            torso.BoneRotation = default;
        }
        _torsoShift = default;
        _torsoRotation = Quaternion.Identity;
        _torsoYaw = 0f;
        _torsoPoseTick = null;
        _torsoAnchorGapStart = null;
    }

    private void ReleaseFeet()
    {
        if (!_feetPlanted) return;
        _feetPlanted = false;
        foreach (var foot in _registeredFeet)
        {
            if (foot is not { IsValid: true }) continue;
            foot.StrengthTarget = 0f;
            foot.ControlStrength = 0f;
        }
        if (_registeredPelvis is { IsValid: true } pelvis)
        {
            pelvis.StrengthTarget = 0f;
            pelvis.ControlStrength = 0f;
            pelvis.BoneTranslation = default;
        }
    }

    private static float PhysicalCrouchDrop(float headHeight)
    {
        // Small changes from a nod or the headset moving on the face are not a squat.
        return Math.Clamp(-headHeight - 7f, 0f, 26f);
    }

    private static float StepFootPlant(float weight, ref long? stillSince, long now, float dt, float speedSquared,
        out bool settled)
    {
        // Velocity can fall to zero before the native stride has settled.
        const float enterSpeedSquared = 5f * 5f;
        const float exitSpeedSquared = 12f * 12f;
        if (speedSquared > (weight > 0f && stillSince.HasValue ? exitSpeedSquared : enterSpeedSquared))
            stillSince = null;
        else
            stillSince ??= now;

        settled = stillSince.HasValue && now - stillSince.Value >= 140;
        float step = Math.Clamp(dt, 0f, .05f) / (settled ? .16f : .10f);
        return Math.Clamp(weight + (settled ? step : -step), 0f, 1f);
    }

    private Vector3 PlanPelvis(TArray<GameObject.FBoneAtom> poses, Vector3 lean, float drop, AnimTree tree)
    {
        float leanDistance = lean.Length();
        float hipTravel = Math.Clamp((leanDistance - 4f) * .28f, 0f, 6f);
        if ((drop <= .1f && hipTravel == 0f) ||
            _registeredPelvis is not { IsValid: true } pelvis || pelvis.Outer != tree)
            return default;
        for (int side = 0; side < 2; side++)
        {
            if (_registeredFeet[side] is not { IsValid: true } foot || foot.Outer != tree ||
                (uint)_footIndices[side] >= (uint)poses.Count || (uint)_kneeIndices[side] >= (uint)poses.Count ||
                (uint)_thighIndices[side] >= (uint)poses.Count)
                return default;
            if (_feetPlanted) continue;
            var thigh = poses[_thighIndices[side]];
            var knee = poses[_kneeIndices[side]];
            var ankle = poses[_footIndices[side]];
            if (!TryGetLimbAxis(thigh, knee, ankle, out var axis, out bool inverted)) return default;
            foot.BoneAxis = axis;
            foot.bInvertBoneAxis = inverted;
            _plantedFeet[side] = ankle.Translation;
            _kneeTargets[side] = knee.Translation + 30f * Vector3.UnitX;
        }
        Vector3 hips = lean * (hipTravel / MathF.Max(1f, leanDistance));
        hips.Z = -drop;
        return hips;
    }

    private void ApplyPelvis(Vector3 shift, float footWeight)
    {
        if (shift == Vector3.Zero)
        {
            ReleaseFeet();
            return;
        }
        _feetPlanted = true;
        var pelvis = _registeredPelvis!;
        pelvis.BoneTranslation = shift;
        pelvis.StrengthTarget = 1f;
        pelvis.ControlStrength = 1f;
        for (int side = 0; side < 2; side++)
        {
            var foot = _registeredFeet[side]!;
            foot.EffectorLocation = _plantedFeet[side];
            foot.JointTargetLocation = _kneeTargets[side];
            foot.StrengthTarget = footWeight;
            foot.ControlStrength = footWeight;
        }
    }

    private static float LocomotionTorsoHeading(float cameraHeading, float poseHeading)
    {
        // Allow ordinary one-frame pose lag, then fade it out as the sprint
        // animation diverges. Large turns use the eye anchor's heading exactly.
        const float tolerance = 6f * MathF.PI / 180f;
        float lag = MathF.IEEERemainder(poseHeading - cameraHeading, 2f * MathF.PI);
        float magnitude = MathF.Abs(lag);
        float allowedLag = MathF.Min(magnitude, MathF.Max(0f, 2f * tolerance - magnitude));
        return cameraHeading + MathF.CopySign(allowedLag, lag);
    }

    private static Rotator TorsoLeanRotation(Vector3 lean, Quaternion inverseComponent, float torsoLength,
        Rotator yawOnly, ref Quaternion applied)
    {
        float distance = MathF.Sqrt(lean.X * lean.X + lean.Y * lean.Y);
        if (distance < .01f) return yawOnly;

        // Bend around the waist in the direction of physical translation.
        Vector3 worldAxis = new Vector3(-lean.Y, lean.X, 0f) / distance;
        Vector3 axis = Vector3.Transform(worldAxis, inverseComponent);
        const float maxAngle = 10f * MathF.PI / 180f;
        float angle = MathF.Min(maxAngle, .65f * MathF.Atan2(distance, torsoLength));
        applied = Quaternion.CreateFromAxisAngle(axis, angle) * applied;
        return QuantizeTorsoRotation(ref applied);
    }

    private static Rotator QuantizeTorsoRotation(ref Quaternion applied)
    {
        Vector3 forward = Vector3.Transform(Vector3.UnitX, applied);
        Vector3 right = Vector3.Transform(Vector3.UnitY, applied);
        Vector3 up = Vector3.Transform(Vector3.UnitZ, applied);
        float pitch = MathF.Atan2(forward.Z, MathF.Sqrt(forward.X * forward.X + forward.Y * forward.Y));
        float yaw = MathF.Atan2(forward.Y, forward.X);
        float roll = MathF.Atan2(-right.Z, up.Z);
        var rotator = Rotator.FromRuu(
            (int)MathF.Round(pitch * Rotator.RadiansToRuuFactor),
            (int)MathF.Round(yaw * Rotator.RadiansToRuuFactor),
            (int)MathF.Round(roll * Rotator.RadiansToRuuFactor));
        const float toRadians = MathF.PI / 180f;
        applied = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rotator.Yaw * toRadians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, -rotator.Pitch * toRadians) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -rotator.Roll * toRadians);
        return rotator;
    }

    private static Quaternion CounterLocomotionTilt(Quaternion difference, Quaternion yawOnly, float weight)
    {
        Quaternion tilt = Quaternion.Normalize(difference * Quaternion.Conjugate(yawOnly));
        if (tilt.W < 0f) tilt = Quaternion.Negate(tilt);
        float angle = 2f * MathF.Acos(Math.Clamp(tilt.W, 0f, 1f));
        const float maxTilt = 25f * MathF.PI / 180f;
        float blend = weight * (angle > maxTilt ? maxTilt / angle : 1f);
        return Quaternion.Slerp(Quaternion.Identity, tilt, blend) * yawOnly;
    }

    private void TickTorso()
    {
        if (_readTorsoAnchor == null || _registeredTorso is not { IsValid: true } torso)
            return;
        var controller = Game.GetPlayerController(0);
        if (controller.Pawn is not BmSDK.BmScript.RPawnPlayerBm pawn || !pawn.IsValid ||
            pawn.Health <= 0 || controller.bCinematicMode ||
            pawn.Physics is not (Actor.EPhysics.PHYS_Walking or Actor.EPhysics.PHYS_Falling) ||
            pawn.CurrentSpecialMove != null || pawn.Mesh is not { IsValid: true } mesh ||
            !mesh.bEnableSkeletalMeshSkelControls || mesh.Animations != _verifiedTree || torso.Outer != _verifiedTree)
        {
            ReleaseTorso();
            return;
        }

        int tick = mesh.TickTag;
        bool lowPose = pawn.bIsCrouched || (controller is RPlayerController player &&
            (player.bForceCrouch || player.CurrentHidePoint != null));
        // Diagnostic only. Keep the camera anchor and arm targets running in both samples.
        long testNow = Environment.TickCount64;
        if (testNow >= _nextTorsoTestCheck)
        {
            _nextTorsoTestCheck = testNow + 250;
            bool testOff = System.IO.File.Exists(TorsoTestFlag);
            bool turnTrace = System.IO.File.Exists(TorsoTraceFlag);
            if (_torsoTrace == null && (turnTrace || (lowPose && System.IO.File.Exists(TorsoCrouchTraceFlag))))
            {
                try
                {
                    System.IO.File.Delete(turnTrace ? TorsoTraceFlag : TorsoCrouchTraceFlag);
                    _torsoTrace = new StringBuilder(65536);
                    _torsoTrace.AppendLine("ms,tick,controlTick,heading,meshQuatZ,meshQuatW,pelvisX,pelvisY,pelvisZ,spineX,spineY,spineZ,chestX,chestY,chestZ,targetX,targetY,targetZ,oldX,oldY,oldZ,oldYaw,newX,newY,newZ,newYaw,poseHeading,torsoHeading,speed,footPlant,pelvisShiftX,pelvisShiftY,pelvisShiftZ");
                    _torsoTraceIsCrouch = !turnTrace;
                    _torsoTraceWaitForStanding = _torsoTraceIsCrouch;
                    _torsoTraceUntil = testNow + (turnTrace ? 8000 : 60000);
                    BmSDK.Framework.Debug.Log(turnTrace ? "AKVR torso trace armed for eight seconds" :
                        $"AKVR torso crouch trace saw low pose at mesh tick {tick}; waiting for standing anchor");
                }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
                {
                    BmSDK.Framework.Debug.Log("AKVR torso trace could not start: " + error.Message);
                }
            }
            if (_torsoTrace != null && testNow >= _torsoTraceUntil)
            {
                var trace = _torsoTrace;
                _torsoTrace = null;
                string flag = _torsoTraceIsCrouch ? TorsoCrouchTraceFlag : TorsoTraceFlag;
                _torsoTraceWaitForStanding = false;
                string path = System.IO.Path.ChangeExtension(flag, ".csv");
                try
                {
                    System.IO.File.WriteAllText(path, trace.ToString());
                    BmSDK.Framework.Debug.Log("AKVR torso trace saved to " + path);
                }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
                {
                    BmSDK.Framework.Debug.Log("AKVR torso trace could not save: " + error.Message);
                }
            }
            if (testOff != _torsoTestOff)
            {
                _torsoTestOff = testOff;
                BmSDK.Framework.Debug.Log($"AKVR torso A/B correction {(testOff ? "off" : "on")} at mesh tick {tick}");
            }
        }
        if (_torsoTestOff)
        {
            ReleaseTorso();
            _torsoPoseTick = tick;
            return;
        }
        // An intentional low pose hands the camera to the native animation.
        // Holding the last standing correction is only for a missing sample.
        if (lowPose)
        {
            ReleaseTorso();
            _torsoPoseTick = tick;
            return;
        }
        if (_readTorsoAnchor(mesh.Ptr, out var target, out float heading) != 1)
        {
            if (torso.ControlStrength > 0f)
            {
                long now = Environment.TickCount64;
                long gap = now - (_torsoAnchorGapStart ??= now);
                if (gap < TorsoAnchorGraceMs) return;
                BmSDK.Framework.Debug.Log($"AKVR torso anchor missing for {gap} ms at mesh tick {tick}");
            }
            ReleaseTorso();
            // SpaceBases can still contain the previous control's output until the next mesh update.
            _torsoPoseTick = tick;
            return;
        }
        _torsoAnchorGapStart = null;
        if (_torsoPoseTick == tick) return;
        var poses = mesh.SpaceBases;
        var component = mesh.LocalToWorldBoneAtom;
        if (poses.Stride != 32 || poses.Count != 473 || poses.Count > poses.Capacity ||
            _torsoSpineIndex < 0 || _torsoSpineIndex >= poses.Count ||
            _chestSpineIndex < 0 || _chestSpineIndex >= poses.Count ||
            !TryReadPose(component, out var rotation) || !IsFinite(target) || !float.IsFinite(heading) ||
            !TryReadPose(poses[_chestSpineIndex], out var spineRotation))
        {
            ReleaseTorso();
            return;
        }
        // The skeletal sample is typically one tick behind the pawn. During a
        // hard sprint turn the mesh can also swing away from the camera.
        Vector3 meshForward = Vector3.Transform(Vector3.UnitX, rotation);
        Vector3 pawnOrigin = pawn.Location;
        if (!IsFinite(pawnOrigin) || meshForward.X * meshForward.X + meshForward.Y * meshForward.Y < .01f)
        {
            ReleaseTorso();
            return;
        }
        float poseHeading = MathF.Atan2(meshForward.Y, meshForward.X);
        Vector3 velocity = pawn.Velocity;
        float torsoHeading = pawn.Physics == Actor.EPhysics.PHYS_Walking
            ? LocomotionTorsoHeading(heading, poseHeading) : poseHeading;
        Quaternion headingDelta = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, torsoHeading - heading);
        target = pawnOrigin + Vector3.Transform(target - pawnOrigin, headingDelta);
        Quaternion inverse = Quaternion.Conjugate(rotation);
        Quaternion bodyHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, torsoHeading);
        Quaternion undoRotation = Quaternion.Conjugate(_torsoRotation);
        Quaternion rawSpine = undoRotation * spineRotation;
        Vector3 spine = poses[_torsoSpineIndex].Translation - _torsoShift - _pelvisShift;
        Vector3 chestFromSpine = Vector3.Transform(
            poses[_chestSpineIndex].Translation - poses[_torsoSpineIndex].Translation, undoRotation);
        Vector3 worldChest = component.Translation + Vector3.Transform((spine + chestFromSpine) * component.Scale, rotation);
        if (!IsFinite(worldChest))
        {
            ReleaseTorso();
            return;
        }

        float sampledChestHeight = WorldPosition(poses[_chestSpineIndex], component, rotation).Z;
        if (_standingSpine == null && pawn.Physics == Actor.EPhysics.PHYS_Walking &&
            velocity.LengthSquared() < 100f)
        {
            Quaternion inverseHeading = Quaternion.Conjugate(bodyHeading);
            _standingSpine = Quaternion.Normalize(inverseHeading * rotation * rawSpine);
            _standingChestOffset = Vector3.Transform(worldChest - target, inverseHeading);
            for (int side = 0; side < 2; side++)
            {
                Vector3 previous = _armBindings[side]?.ClavicleShift ?? default;
                Vector3 upperArm = poses[side == 0 ? 104 : 161].Translation - previous;
                _standingShoulderHeight[side] = (component.Translation + Vector3.Transform(upperArm * component.Scale, rotation)).Z -
                    sampledChestHeight;
            }
        }
        if (_standingSpine is not Quaternion standing) return;

        float yaw = 0f;
        Quaternion difference = inverse * bodyHeading * standing * Quaternion.Conjugate(rawSpine);
        const float fullTurn = 2f * MathF.PI;
        if (difference.Z * difference.Z + difference.W * difference.W > .0025f)
            yaw = MathF.IEEERemainder(2f * MathF.Atan2(difference.Z, difference.W), fullTurn);

        var rotator = Rotator.FromRuu(0, (int)(yaw * Rotator.RadiansToRuuFactor), 0);
        yaw = rotator.Yaw * Rotator.RuuToRadiansFactor;
        Quaternion applied = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw);
        float horizontalSpeed = new Vector2(velocity.X, velocity.Y).Length();
        float locomotionWeight = pawn.Physics == Actor.EPhysics.PHYS_Walking && float.IsFinite(horizontalSpeed)
            ? Math.Clamp((horizontalSpeed - 10f) / 90f, 0f, 1f) : 0f;
        if (locomotionWeight > 0f)
        {
            applied = CounterLocomotionTilt(difference, applied, locomotionWeight);
            rotator = QuantizeTorsoRotation(ref applied);
        }
        Vector3 lean = default;
        Vector3 hips = default;
        float speedSquared = velocity.LengthSquared();
        float elapsed = _footPlantAt == 0 ? 0f : (testNow - _footPlantAt) * .001f;
        _footPlantAt = testNow;
        if (pawn.Physics == Actor.EPhysics.PHYS_Walking &&
            _readTorsoLean?.Invoke(out var trackedLean) == 1 && IsFinite(trackedLean) && float.IsFinite(speedSquared))
        {
            const float maxPlanarLean = 30f;
            lean = new Vector3(trackedLean.X, trackedLean.Y, 0f);
            lean *= maxPlanarLean / MathF.Max(lean.Length(), maxPlanarLean);
            _footPlantWeight = StepFootPlant(_footPlantWeight, ref _feetSettledSince, testNow, elapsed, speedSquared, out bool settled);
            if (_footPlantWeight > 0f && (_feetPlanted || settled))
                hips = PlanPelvis(poses, lean, PhysicalCrouchDrop(trackedLean.Z), _verifiedTree!) * _footPlantWeight;
            float torsoLength = MathF.Max(20f, chestFromSpine.Length() * component.Scale);
            rotator = TorsoLeanRotation(lean, inverse, torsoLength, rotator, ref applied);
        }
        else
        {
            _feetSettledSince = null;
            _footPlantWeight = 0f;
        }
        lean.Z = hips.Z;
        Vector3 pelvisShift = Vector3.Transform(hips, inverse) / component.Scale;
        Vector3 predictedChest = poses[_torsoSpineIndex].Translation - _pelvisShift + pelvisShift +
            Vector3.Transform(chestFromSpine, applied);
        Vector3 desiredChest = target + Vector3.Transform(_standingChestOffset, bodyHeading) + lean;
        Vector3 delta = desiredChest - (component.Translation + Vector3.Transform(predictedChest * component.Scale, rotation));
        if (!IsFinite(delta) || delta.LengthSquared() > 100f * 100f)
        {
            ReleaseTorso();
            return;
        }
        // During steady turns the sampled chest moved about twice as far as
        // the previous translation changed. Correct the remaining pose error
        // with half gain to avoid alternating around the target.
        delta = Vector3.Transform(_torsoShift * component.Scale, rotation) + 0.5f * delta;
        const float maxShift = 30f;
        float horizontalDistance = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
        if (horizontalDistance > maxShift)
        {
            delta.X *= maxShift / horizontalDistance;
            delta.Y *= maxShift / horizontalDistance;
        }
        delta.Z = Math.Clamp(delta.Z, -maxShift, maxShift);
        Vector3 shift = Vector3.Transform(delta, inverse) / component.Scale;
        if (_torsoTraceWaitForStanding)
        {
            _torsoTraceUntil = testNow + 8000;
            _torsoTraceWaitForStanding = false;
            BmSDK.Framework.Debug.Log($"AKVR torso crouch trace standing correction resumed at mesh tick {tick}");
        }
        if (_torsoTrace != null && testNow < _torsoTraceUntil)
        {
            Vector3 pelvis = poses[1].Translation;
            Vector3 sampledSpine = poses[_torsoSpineIndex].Translation;
            Vector3 sampledChest = poses[_chestSpineIndex].Translation;
            _torsoTrace.AppendLine(FormattableString.Invariant(
                $"{testNow},{tick},{torso.ControlTickTag},{heading:R},{rotation.Z:R},{rotation.W:R},{pelvis.X:R},{pelvis.Y:R},{pelvis.Z:R},{sampledSpine.X:R},{sampledSpine.Y:R},{sampledSpine.Z:R},{sampledChest.X:R},{sampledChest.Y:R},{sampledChest.Z:R},{target.X:R},{target.Y:R},{target.Z:R},{_torsoShift.X:R},{_torsoShift.Y:R},{_torsoShift.Z:R},{_torsoYaw:R},{shift.X:R},{shift.Y:R},{shift.Z:R},{yaw:R},{poseHeading:R},{torsoHeading:R},{MathF.Sqrt(speedSquared):R},{_footPlantWeight:R},{pelvisShift.X:R},{pelvisShift.Y:R},{pelvisShift.Z:R}"));
        }
        ApplyPelvis(pelvisShift, _footPlantWeight);
        _pelvisShift = pelvisShift;
        _torsoShift = shift;
        _torsoRotation = applied;
        _torsoYaw = yaw;
        torso.BoneTranslation = _torsoShift;
        torso.BoneRotation = rotator;
        torso.StrengthTarget = 1f;
        torso.ControlStrength = 1f;
        _sampledChestHeight = sampledChestHeight;
        _locomotionUpperBodyWeight = locomotionWeight;
        _torsoPoseTick = tick;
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
        if (binding != null && _stopTraceArmed)
            _stopArmRelease[side] = reason;
        bool wheelFade = _wheelFadeStarted[side] != 0;
        _wheelFadeStarted[side] = 0;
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
        if (limb.ControlStrength == 1f || wheelFade)
            limb.ControlStrength = 0f;
        if (limb.StrengthTarget == 1f || wheelFade)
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

    private void FadeArmToWheel(int side, SkeletalMeshComponent mesh, AnimTree tree,
        GameObject.FBoneAtom component, Quaternion rotation, long now)
    {
        var binding = _armBindings[side];
        if (binding == null) return;
        var limb = binding.Limb;
        if (!limb.IsValid || limb.Outer != tree || limb.EffectorLocation != binding.LastTarget ||
            limb.JointTargetLocation != binding.LastPole)
        {
            ReleaseArm(side, "wheel arm binding changed");
            return;
        }
        if (_wheelFadeStarted[side] == 0) _wheelFadeStarted[side] = now;
        float t = Math.Clamp((now - _wheelFadeStarted[side]) / 120f, 0f, 1f);
        if (t >= 1f)
        {
            ReleaseArm(side, "Batmobile steering wheel");
            return;
        }
        float strength = 1f - t * t * (3f - 2f * t);
        limb.StrengthTarget = strength;
        limb.ControlStrength = strength;
        if (binding.Clavicle is { IsValid: true } clavicle && clavicle.Outer == tree)
        {
            clavicle.StrengthTarget = strength;
            clavicle.ControlStrength = strength;
        }
        PublishPose(side, mesh, binding, component, Quaternion.Conjugate(rotation));
    }

    private void ReleaseArms(string reason)
    {
        _fingerRig.Release(0);
        _fingerRig.Release(1);
        ReleaseArm(0, reason);
        ReleaseArm(1, reason);
    }

    private void TickArmTracking()
    {
        _batmobileHandles.Resolve();
        if (_driveActive?.Invoke() != 1 || _readGrip == null)
        {
            _battleMonitor.Reset();
            _batmobileHandles.Reset();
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
        var vehicle = controller.Pawn as RVehicleBatmobileBase;
        _batmobileHandles.TickBattle(controller, vehicle);
        _battleMonitor.Tick(controller, vehicle, _batmobileHandles.ExteriorBattle);
        if (_batmobileHandles.ExteriorBattle)
        {
            ReleaseArms("exterior Battle Mode");
            _armVehicle = 0;
            return;
        }
        bool seated = vehicle?.IsValid == true && _readCockpitGrip != null &&
            !vehicle.bRemoteDrive && !vehicle.ArmouredMode && !vehicle.bBattleModeControlled &&
            !controller.bAimingBatmobile && !controller.bShowingBatmobileAim;
        nint vehicleId = seated ? vehicle!.Ptr : 0;
        if (_armVehicle != vehicleId)
        {
            ReleaseArms("arm reference changed");
            _armVehicle = vehicleId;
        }
        var pawn = (seated ? vehicle!.Driver : controller.Pawn) as BmSDK.BmScript.RPawnPlayerBm;
        bool nativeCrouch = !seated && pawn is { IsValid: true } && HandFingerRig.IsFreeCrouch(controller, pawn);
        if (pawn == null || !pawn.IsValid || pawn.Health <= 0 || controller.bCinematicMode ||
            (!seated && ((!nativeCrouch && pawn.Physics != Actor.EPhysics.PHYS_Walking) || pawn.CurrentSpecialMove != null)) ||
            pawn.Mesh is not { } mesh || !mesh.IsValid || !mesh.bEnableSkeletalMeshSkelControls ||
            mesh.Animations is not AnimTree tree || tree != _verifiedTree)
        {
            _batmobileHandles.Reset();
            ReleaseArms("Batman mesh unavailable");
            if (logStatus) BmSDK.Framework.Debug.Log("AKVR arm IK waiting for a registered Batman mesh");
            return;
        }

        var poses = mesh.SpaceBases;
        var component = mesh.LocalToWorldBoneAtom;
        if (poses.Stride != 32 || poses.Count != 473 || poses.Count > poses.Capacity ||
            !TryReadPose(component, out var rotation))
        {
            _batmobileHandles.Reset();
            ReleaseArms("mesh pose unavailable");
            return;
        }

        Vector3 head = WorldPosition(poses[7], component, rotation);
        if (!IsFinite(head))
        {
            _batmobileHandles.Reset();
            ReleaseArms("head pose unavailable");
            return;
        }
        var grips = _trackingGrips;
        Span<bool> gripValid = stackalloc bool[2];
        Span<bool> componentTargets = stackalloc bool[2];
        Span<bool> viewUnavailable = stackalloc bool[2];
        viewUnavailable.Clear();
        Span<bool> nativePose = stackalloc bool[2];
        nativePose.Clear();
        Vector3 pawnLocation = pawn.Location;
        bool logViewSync = logStatus;
        for (uint side = 0; side < 2; side++)
        {
            if (seated)
            {
                var car = vehicle!;
                var location = car.Location;
                var chassis = car.Rotation;
                gripValid[(int)side] = _readCockpitGrip!(side, pawn.Ptr, car.Ptr,
                    location.X, location.Y, location.Z, chassis.Pitch, chassis.Yaw, chassis.Roll,
                    out grips[side]) == 1;
                componentTargets[(int)side] = gripValid[(int)side];
                continue;
            }
            ViewGripPose viewGrip = default;
            int result = _readViewGrip?.Invoke(side, pawn.Ptr, out viewGrip) ?? -1;
            componentTargets[(int)side] = result == 1;
            viewUnavailable[(int)side] = result == 0;
            if (result == 1)
            {
                Vector3 carry = pawnLocation - viewGrip.PawnLocation;
                grips[side] = viewGrip.Grip;
                grips[side].Position += carry;
                gripValid[(int)side] = IsFinite(carry) && carry.LengthSquared() <= 150f * 150f;
                if (logViewSync)
                {
                    BmSDK.Framework.Debug.Log($"AKVR arm view sync: side={side} pawnDelta={carry} accepted={gripValid[(int)side]}");
                    logViewSync = false;
                }
            }
            else
                gripValid[(int)side] = result == -1 && _readGrip(side, out grips[side]) == 1;
        }
        if (seated)
        {
            Span<Vector3> positions = stackalloc Vector3[] { grips[0].Position, grips[1].Position };
            Span<Quaternion> rotations = stackalloc Quaternion[] { grips[0].Rotation, grips[1].Rotation };
            Span<float> scales = stackalloc float[] { grips[0].UnitsPerMeter, grips[1].UnitsPerMeter };
            Span<Vector3> targets = stackalloc Vector3[2];
            Span<Quaternion> angles = stackalloc Quaternion[2];
            Span<bool> latched = stackalloc bool[2];
            latched.Clear();
            for (int side = 0; side < 2; side++)
                gripValid[side] &= IsFinite(positions[side]) && float.IsFinite(scales[side]) && scales[side] > 0 &&
                    rotations[side].LengthSquared() is >= .98f and <= 1.02f;
            _batmobileHandles.TrackGeneration(grips[0].Generation, grips[1].Generation);
            _batmobileHandles.Update(controller, vehicle!, positions, rotations, gripValid, scales, targets, angles, latched, nativePose);
            if (_batmobileHandles.ExitPending)
            {
                ReleaseArms("Batmobile exit");
                return;
            }
            for (int side = 0; side < 2; side++)
            {
                if (!latched[side]) continue;
                grips[side].Position = targets[side];
                grips[side].Rotation = angles[side];
            }
        }
        else _batmobileHandles.Reset();
        for (int side = 0; side < 2; side++)
        {
            if (nativePose[side])
            {
                _fingerRig.Release(side);
                FadeArmToWheel(side, mesh, tree, component, rotation, now);
                continue;
            }
            if (_wheelFadeStarted[side] != 0)
                ReleaseArm(side, "wheel grip released during blend");
            var grip = grips[side];
            if (!gripValid[side] || !IsFinite(grip.Position) ||
                !float.IsFinite(grip.Rotation.LengthSquared()) || grip.Rotation.LengthSquared() < .98f || grip.Rotation.LengthSquared() > 1.02f)
            {
                // A late camera sample or a brief one-hand dropout can miss a
                // tick. Keep the target only within the same tracking generation.
                if (viewUnavailable[side] && pawn.Physics == Actor.EPhysics.PHYS_Walking &&
                    controller.CurrentHidePoint == null && !pawn.IsGrappling && !pawn.IsLineLaunching &&
                    !pawn.bGliding && pawn.CombatMove == null && pawn.RemovingCombatMove == null &&
                    _armBindings[side] is { CameraAnchored: true, ComponentTargets: true } binding &&
                    binding.Tree == tree && now - binding.LastTick is >= 0 and <= 45 &&
                    binding.Limb is { IsValid: true, ControlStrength: 1f, StrengthTarget: 1f } limb &&
                    limb.Outer == tree && limb.EffectorLocation == binding.LastTarget &&
                    limb.JointTargetLocation == binding.LastPole &&
                    (HasFreshGrip((uint)side, binding.Generation) ||
                     HasFreshGrip((uint)(1 - side), binding.Generation)))
                {
                    if (now >= _nextArmGapLog)
                    {
                        _nextArmGapLog = now + 2000;
                        BmSDK.Framework.Debug.Log($"AKVR arm IK: held side={side} through a short pose gap ({now - binding.LastTick} ms)");
                    }
                    continue;
                }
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
                wristRotation, in grip, componentTargets[side], now);
        }
        uint trackedArms = (_armBindings[0] != null ? 1u : 0u) | (_armBindings[1] != null ? 2u : 0u);
        bool physicalCrouch = !seated && controller.CurrentHidePoint == null &&
            _readTorsoLean?.Invoke(out var trackedLean) == 1 && IsFinite(trackedLean) && PhysicalCrouchDrop(trackedLean.Z) > 0;
        // Fresh finger input can drive a free hand during a crouch even if its arm solve is rebuilding.
        uint gestureHands = nativeCrouch || physicalCrouch ? 3u : trackedArms;
        try
        {
            _fingerRig.Update(controller, pawn, mesh, seated ? vehicle : null, _batmobileHandles,
                gestureHands, seated ? _batmobileHandles.FreeGestureHands : 3u, now);
        }
        catch (Exception error)
        {
            _fingerRig.Unbind();
            BmSDK.Framework.Debug.Log("AKVR hand gestures disabled for this rig: " + error.Message);
        }
        if (_hudBonesRequested?.Invoke() == 1)
            PublishHudBones(poses, component, rotation,
                nativePose[0] || _armBindings[0] != null, nativePose[1] || _armBindings[1] != null);
    }

    private bool HasFreshGrip(uint side, uint generation) =>
        _readGrip?.Invoke(side, out var grip) == 1 && grip.Generation == generation;

    private unsafe void ResolveHudRig(nint module)
    {
        nint requested = GetProcAddress(module, "akvr_hud_attachment_bones_requested");
        nint publish = GetProcAddress(module, "akvr_hud_attachment_publish_rig");
        if (requested == 0 || publish == 0) return;
        _hudBonesRequested = Marshal.GetDelegateForFunctionPointer<Active>(requested);
        _publishHudRig = Marshal.GetDelegateForFunctionPointer<PublishHudRig>(publish);
    }

    private unsafe void PublishHudBones(TArray<GameObject.FBoneAtom> poses,
        GameObject.FBoneAtom component, Quaternion componentRotation, bool left, bool right)
    {
        if (_publishHudRig == null) return;
        float* data = stackalloc float[43];
        new Span<float>(data, 43).Clear();
        uint mask = 0;
        for (int side = 0; side < 2; ++side)
        {
            if (side == 0 ? !left : !right) continue;
            int upper = side == 0 ? 104 : 161;
            for (int bone = 0; bone < 3; ++bone)
            {
                var atom = poses[upper + bone];
                if (!TryReadPose(atom, out var localRotation)) continue;
                var position = WorldPosition(atom, component, componentRotation);
                if (!IsFinite(position)) continue;
                var worldRotation = Quaternion.Normalize(componentRotation * localRotation);
                int index = side * 3 + bone;
                int offset = index * 7;
                data[offset] = position.X;
                data[offset + 1] = position.Y;
                data[offset + 2] = position.Z;
                data[offset + 3] = worldRotation.X;
                data[offset + 4] = worldRotation.Y;
                data[offset + 5] = worldRotation.Z;
                data[offset + 6] = worldRotation.W;
                mask |= 1u << index;
            }
        }
        if (mask == 0) return;
        ((uint*)data)[42] = mask;
        _publishHudRig(data);
        _hudRigPublishedThisTick = _hudRigPublished = true;
    }

    private unsafe void ClearHudRig()
    {
        if (_hudRigPublished) _publishHudRig?.Invoke(null);
        _hudRigPublished = false;
    }

    private static Vector3 WorldPosition(GameObject.FBoneAtom bone, GameObject.FBoneAtom component, Quaternion rotation) =>
        component.Translation + Vector3.Transform(bone.Translation * component.Scale, rotation);

    private static Vector3 ComponentPosition(Vector3 world, GameObject.FBoneAtom component, Quaternion inverse) =>
        Vector3.Transform(world - component.Translation, inverse) / component.Scale;

    private void UpdateArm(int side, SkeletalMeshComponent mesh, AnimTree tree, TArray<GameObject.FBoneAtom> poses,
        GameObject.FBoneAtom component, Quaternion rotation, Vector3 head,
        Vector3 clavicle, Vector3 shoulder, Vector3 elbow, Vector3 wrist, Quaternion wristRotation, in GripPose grip,
        bool componentTargets, long now)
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
            int upperIndex = side == 0 ? 104 : 161;
            if (TryGetLimbAxis(poses[upperIndex], poses[upperIndex + 1], poses[upperIndex + 2],
                out var measuredAxis, out bool measuredInvert))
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
                ComponentTargets = componentTargets,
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
                LastTarget = componentTargets ? ComponentPosition(wrist, component, inverse) : wrist,
                LastPole = componentTargets ? ComponentPosition(pole, component, inverse) : pole,
                StartTick = now, LastTick = now, NextLog = now + 500,
            };
            if (!IsFinite(binding.WristOrigin) || !IsFinite(binding.GripToWristPosition) || binding.MaxReach <= binding.MinReach)
                return;

            _armBindings[side] = binding;
            var space = componentTargets ? SkelControlBase.EBoneControlSpace.BCS_ComponentSpace :
                SkelControlBase.EBoneControlSpace.BCS_WorldSpace;
            limb.EffectorLocationSpace = space;
            limb.JointTargetLocationSpace = space;
            limb.EffectorLocation = binding.LastTarget;
            limb.JointTargetLocation = binding.LastPole;
            limb.BoneAxis = boneAxis;
            limb.bInvertBoneAxis = invertBoneAxis;
            limb.StrengthTarget = 1f;
            limb.ControlStrength = 1f;
            limb.bAllowStretching = false;
            int poseHook = PublishPose(side, mesh, binding, component, inverse);
            BmSDK.Framework.Debug.Log($"AKVR arm IK active: side={side} wrist={wrist} grip={grip.Position} cameraAnchored={cameraAnchored} " +
                $"poseHook={poseHook} rotationCalibrated={rotationCalibrated} upperLength={upperLength} lowerLength={lowerLength} " +
                $"maxReach={binding.MaxReach} clavicle={binding.Clavicle != null} boneAxis={boneAxis} inverted={invertBoneAxis} componentTargets={componentTargets}");
            return;
        }

        var active = binding.Limb;
        string? releaseReason = binding.Tree != tree || !active.IsValid || active.Outer != tree ? "mesh or limb changed" :
            grip.Generation != binding.Generation ? "tracking reference reset" :
            componentTargets != binding.ComponentTargets ? "target space changed" :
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
            Vector3 stableShift = default;
            if (_armVehicle == 0 && binding.ComponentTargets && _locomotionUpperBodyWeight > 0f)
            {
                float error = _sampledChestHeight + _standingShoulderHeight[side] - neutralShoulder.Z;
                if (float.IsFinite(error))
                    stableShift.Z = Math.Clamp(error, -10f * component.Scale, 10f * component.Scale) *
                        _locomotionUpperBodyWeight;
                neutralShoulder += stableShift;
            }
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
            binding.ShoulderExtension = Vector3.Lerp(binding.ShoulderExtension,
                Vector3.Transform(shift, inverse) / component.Scale, blend);
            binding.ClavicleShift = Vector3.Transform(stableShift, inverse) / component.Scale + binding.ShoulderExtension;
            shoulderControl.BoneTranslation = binding.ClavicleShift;
            shoulderControl.StrengthTarget = 1f;
            shoulderControl.ControlStrength = 1f;
            shoulder = neutralShoulder + Vector3.Transform(binding.ShoulderExtension * component.Scale, rotation);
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
            float wristError = binding.ComponentTargets
                ? Vector3.Distance(poses[side == 0 ? 106 : 163].Translation, binding.LastTarget) * component.Scale
                : Vector3.Distance(wrist, binding.LastTarget);
            BmSDK.Framework.Debug.Log($"AKVR arm IK pose: side={side} wristError={wristError} " +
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
        if (binding.ComponentTargets)
        {
            binding.LastTarget = ComponentPosition(binding.LastTarget, component, inverse);
            binding.LastPole = ComponentPosition(binding.LastPole, component, inverse);
        }
        binding.LastTick = now;
        active.EffectorLocation = binding.LastTarget;
        active.JointTargetLocation = binding.LastPole;
        PublishPose(side, mesh, binding, component, inverse);
    }

    private static bool TryGetLimbAxis(GameObject.FBoneAtom upper, GameObject.FBoneAtom joint, GameObject.FBoneAtom end,
        out GameObject.EAxis axis, out bool inverted)
    {
        axis = GameObject.EAxis.AXIS_NONE;
        inverted = false;
        if (!TryReadPose(upper, out var upperRotation) || !TryReadPose(joint, out var jointRotation))
            return false;
        Vector3 upperLocal = Vector3.Transform(Vector3.Normalize(joint.Translation - upper.Translation),
            Quaternion.Conjugate(upperRotation));
        Vector3 lowerLocal = Vector3.Transform(Vector3.Normalize(end.Translation - joint.Translation),
            Quaternion.Conjugate(jointRotation));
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
        var pose = new CalibratedLimbPose
        {
            Orientation = binding.LastWrist,
            Target = binding.ComponentTargets ? binding.LastTarget : ComponentPosition(binding.LastTarget, component, inverse),
            Pole = binding.ComponentTargets ? binding.LastPole : ComponentPosition(binding.LastPole, component, inverse),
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

    public override void OnEnterGame() { ClearHudRig(); ReleaseArms("world changed"); _fingerRig.Unbind(); ReleaseTorso(); _registeredTorso=null; _standingSpine=null; _verifiedTree=null; Array.Clear(_registeredLimbs); _mesh=null; _runtimeTree=null; _fault=false; }
    public override void OnEnterMenu() { ClearHudRig(); ReleaseArms("menu entered"); _fingerRig.Unbind(); ReleaseTorso(); _registeredTorso=null; _standingSpine=null; _verifiedTree=null; Array.Clear(_registeredLimbs); _mesh=null; _runtimeTree=null; _mask=0; }
    private readonly BatmobileBattleMonitor _battleMonitor = new();

    private void CaptureArmStop()
    {
        long now = Environment.TickCount64;
        if (!_stopTraceArmed)
        {
            if (now < _nextStopTraceCheck) return;
            _nextStopTraceCheck = now + 500;
            if (!System.IO.File.Exists(StopTraceFlag)) return;
            System.IO.File.Delete(StopTraceFlag);
            _stopTraceArmed = true;
            _stopTraceSawMotion = false;
            _stopTraceCount = 0;
            _stopTraceFinish = 0;
            Array.Clear(_stopArmRelease);
        }
        var controller = Game.GetPlayerController(0);
        if (controller.Pawn is not BmSDK.BmScript.RPawnPlayerBm { IsValid: true } pawn ||
            pawn.Mesh is not { IsValid: true } mesh || mesh.Animations != _verifiedTree ||
            mesh.SpaceBases.Count <= 163 || pawn.bIsCrouched || pawn.CurrentSpecialMove != null)
            return;
        Vector3 velocity = pawn.Velocity;
        float speedSquared = velocity.X * velocity.X + velocity.Y * velocity.Y;
        if (speedSquared > 120f * 120f)
        {
            _stopTraceSawMotion = true;
            _stopTraceFinish = 0;
        }
        if (!_stopTraceSawMotion) return;
        if (speedSquared < 20f * 20f && _stopTraceFinish == 0)
            _stopTraceFinish = now + 600;
        var poses = mesh.SpaceBases;
        var root = pawn.Location;
        var left = poses[106].Translation;
        var right = poses[163].Translation;
        var leftTarget = _armBindings[0]?.LastTarget ?? default;
        var rightTarget = _armBindings[1]?.LastTarget ?? default;
        _stopSamples[_stopTraceCount++ % _stopSamples.Length] = FormattableString.Invariant(
            $"{now},{mesh.TickTag},{pawn.Physics},{MathF.Sqrt(speedSquared):R},{root.X:R},{root.Y:R},{root.Z:R},{controller.Rotation.Yaw:R},{pawn.Rotation.Yaw:R},{mesh.GetRotation().Yaw:R},{_torsoYaw:R},{_torsoShift.X:R},{_torsoShift.Y:R},{_torsoShift.Z:R},{_pelvisShift.X:R},{_pelvisShift.Y:R},{_pelvisShift.Z:R},{_footPlantWeight:R},{left.X:R},{left.Y:R},{left.Z:R},{right.X:R},{right.Y:R},{right.Z:R},{leftTarget.X:R},{leftTarget.Y:R},{leftTarget.Z:R},{rightTarget.X:R},{rightTarget.Y:R},{rightTarget.Z:R},{_armBindings[0] != null},{_armBindings[1] != null},{_stopArmRelease[0]},{_stopArmRelease[1]}");
        Array.Clear(_stopArmRelease);
        if (_stopTraceFinish == 0 || now < _stopTraceFinish) return;
        _stopTraceArmed = false;
        var trace = new StringBuilder("ms,meshTick,physics,speed,x,y,z,controllerYaw,pawnYaw,meshYaw,torsoYaw,torsoX,torsoY,torsoZ,pelvisX,pelvisY,pelvisZ,footPlant,leftWristX,leftWristY,leftWristZ,rightWristX,rightWristY,rightWristZ,leftTargetX,leftTargetY,leftTargetZ,rightTargetX,rightTargetY,rightTargetZ,leftBound,rightBound,leftRelease,rightRelease");
        trace.AppendLine();
        for (int i = Math.Max(0, _stopTraceCount - _stopSamples.Length); i < _stopTraceCount; i++)
            trace.AppendLine(_stopSamples[i % _stopSamples.Length]);
        string path = System.IO.Path.ChangeExtension(StopTraceFlag, ".csv");
        System.IO.File.WriteAllText(path, trace.ToString());
        BmSDK.Framework.Debug.Log("AKVR arm stop trace saved to " + path);
    }

    public override void OnTick()
    {
        Resolve();
        try { VerifyInactiveRegistration(); TickTorso(); }
        catch (InvalidOperationException) { ReleaseTorso(); }
        catch (Exception error) {
            ReleaseTorso();
            _registeredTorso = null;
            BmSDK.Framework.Debug.Log("AKVR first-person torso control: " + error.Message);
        }
        _hudRigPublishedThisTick = false;
        try { TickArmTracking(); }
        catch (InvalidOperationException) { _battleMonitor.Reset(); _batmobileHandles.Reset(); ReleaseArms("world unavailable"); }
        catch (Exception error) {
            _battleMonitor.Reset();
            _batmobileHandles.Reset();
            ReleaseArms("driver error");
            _driveFault = true;
            BmSDK.Framework.Debug.Log("AKVR arm IK driver: " + error.Message);
        }
        if (!_hudRigPublishedThisTick) ClearHudRig();
        try { CaptureArmStop(); }
        catch (InvalidOperationException) { }
        catch (Exception error)
        {
            _stopTraceArmed = false;
            BmSDK.Framework.Debug.Log("AKVR arm stop trace unavailable: " + error.Message);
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
