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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadGrappleArmPhase(nint pawn);
    private ReadGrappleArmPhase? _readGrappleArmPhase;
    private long _nextGrappleSample;
    private nint _lastGrappleTraceMove;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate float ReadArmTuningDegrees(uint side);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadSetting(int index);
    private ReadSetting? _readSetting;
    private const int HandSmoothingSetting = 12;
    private ReadArmTuningDegrees? _readWristSideBend, _readCloseElbowSwivel;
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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ResetRegistrationWorld();
    private ResetRegistrationWorld? _resetRegistrationWorld;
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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadMovementState(out float right, out float forward);
    private ReadTorsoAnchor? _readTorsoAnchor;
    private ReadTorsoLean? _readTorsoLean;
    private ReadMovementState? _readMovementState;
    private SkelControlSingleBone? _registeredTorso;
    private SkelControlSingleBone? _registeredPelvis;
    private readonly SkelControlLimb?[] _registeredFeet = new SkelControlLimb?[2];
    private readonly int[] _footIndices = [-1, -1];
    private readonly int[] _kneeIndices = [-1, -1];
    private readonly int[] _thighIndices = [-1, -1];
    private readonly Vector3[] _plantedFeet = new Vector3[2];
    private readonly Vector3[] _kneeTargets = new Vector3[2];
    private bool _feetPlanted;
    private bool _legCrouch;
    private float _crouchDrop;
    private long? _feetSettledSince;
    private long _footPlantAt;
    private float _footPlantWeight;
    private Vector3 _pelvisShift;
    private Vector3 _backwardHipShift;
    private Vector3 _torsoShift;
    private bool _grappleTorsoWasActive, _grappleTorsoHasPose;
    private long _grappleTorsoReleaseAt, _grappleTorsoBlendAt;
    private const int RailSwingTorsoReleaseMs = 120;
    private const int RailSwingLandingMs = 350;
    private nint _railSwingPawn, _railSwingMove;
    private long _railSwingStartedAt, _railSwingLandingAt, _lastRailTorsoAt;
    private bool _railSwingLandingTorsoStarted;
    private Quaternion _grappleTorsoWorldCorrection;
    private Vector3 _grappleTorsoWorldShift;
    private Quaternion _torsoRotation = Quaternion.Identity;
    private float _torsoYaw;
    private float _torsoBlend;
    private float _crouchTorsoBlend;
    private float _torsoAppliedStrength;
    private long _torsoBlendAt;
    private float? _perchTorsoFacing;
    private float? _perchTorsoSmoothYaw;
    private float? _lastLowPoseControlYaw;
    private bool _railPelvisActive, _railTorsoWasActive, _railTorsoReleasePending;
    private Quaternion _railReleasePole = Quaternion.Identity;
    private Quaternion _pelvisRotation = Quaternion.Identity;
    private float _pelvisAppliedStrength;
    private Quaternion? _standingSpine;
    private Vector3 _standingChestOffset;
    private nint _ladderChestMesh;
    private float _ladderStandingChest;
    private long _nextLadderPelvisLog;
    private readonly float[] _standingShoulderHeight = new float[2];
    private float _sampledChestHeight, _locomotionUpperBodyWeight;
    private int _torsoSpineIndex = -1;
    private int _chestSpineIndex = -1;
    private int? _torsoPoseTick;
    private long? _torsoAnchorGapStart;
    private const int TorsoAnchorGraceMs = 100;
    // Grapple climb: apply the chest-pin correction at Bip01_Pelvis instead of the spine,
    // so hips, waist, spine and legs move as one rigid piece (no waist stretch).
    private static readonly bool CarryGrappleClimbOnPelvis = true;
    private bool _climbCarry;
    private Vector3 _climbCarryTranslation;
    private nint _climbCarryCheckedMesh;
    private bool _climbCarrySpineUnderPelvis;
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
    private long _nextRegistrationCheck;
    private readonly SkelControlLimb?[] _registeredLimbs = new SkelControlLimb?[2];
    private readonly SkelControlSingleBone?[] _registeredShoulders = new SkelControlSingleBone?[2];
    private AnimTree? _verifiedTree;
    private SkeletalMeshComponent? _verifiedMesh;
    private SkeletalMesh? _verifiedAsset;
    private PlayableRig _rig = null!;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BindArmBones(nint mesh, nint asset, int lu, int le, int lh, int ru, int re, int rh);
    private BindArmBones? _bindArmBones;
    private nint _verifiedPawn;
    private readonly PlayableRigCorrection[] _corrections = new PlayableRigCorrection[2];
    private readonly Quaternion[] _wristTrim = new Quaternion[2];
    private readonly ArmBinding?[] _armBindings = new ArmBinding?[2];
    private readonly WristCalibration?[] _onFootWristCalibration = new WristCalibration?[2];
    private readonly string[] _stopSamples = new string[192];
    private readonly string[] _stopArmRelease = new string[2];
    private bool _stopTraceArmed, _stopTraceSawMotion;
    private int _stopTraceCount;
    private long _nextStopTraceCheck, _stopTraceFinish;
    private static readonly string StopTraceFlag = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(TorsoTestFlag)!, "arm_stop.trace");
    private long _nextArmGapLog;
    private readonly long[] _nativeArmFadeStarted = new long[2];
    private readonly GripPose[] _trackingGrips = new GripPose[2];
    private readonly GripPose[] _ladderMenuGrips = new GripPose[2];
    private readonly BatmobileHandles _batmobileHandles = new();
    private readonly HandFingerRig _fingerRig = new();
    private readonly HandContactSolver _handContact = new();
    private readonly WorldPropGrab _worldPropGrab = new();
    private readonly CharacterContactGrab _characterContact = new();
    private Vector3 _lastHandPhysicsPawnPos;
    private long _lastHandPhysicsTick;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct GripPose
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
    internal struct ViewGripPose
    {
        public GripPose Grip;
        public Vector3 PawnLocation;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadGrip(uint side, out GripPose result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadViewGrip(uint side, nint pawn, out ViewGripPose result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishLimbPose(uint side, nint mesh, nint control, in CalibratedLimbPose pose);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishLimbPoseV2(uint side, nint mesh, nint control, in CalibratedLimbPose pose, float meshZ);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishLimbPoseV3(uint side, nint mesh, nint control, in CalibratedLimbPose pose, float meshZ, in Quaternion meshRot);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishLimbPoseV4(uint side, nint mesh, nint control, in CalibratedLimbPose pose,
        in Vector3 meshOrigin, in Quaternion meshRot);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishLadderLimbPose(uint side, nint mesh, nint control, in CalibratedLimbPose pose,
        in Vector3 meshOrigin, in Quaternion meshRot, nint pawn, in Vector3 meshOffset);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PublishGrappleLimbPose(uint side, nint mesh, nint control, in CalibratedLimbPose pose,
        in Vector3 meshOrigin, in Quaternion meshRot, nint pawn);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MatchEffector(nint control, in Vector3 target);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ReadStepRebases(uint side);
    private Active? _driveActive;
    private ReadGrip? _readGrip;
    private ManualLadder.ReadGrip? _readLadderGrip;
    private readonly ManualLadder _manualLadder = new();
    private readonly LadderLegPose _ladderLegs = new();
    private Vector3 _ladderShoulderSupport;
    private ReadViewGrip? _readViewGrip;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadCockpitGrip(uint side, nint driver, nint vehicle, float x, float y, float z,
        float pitch, float yaw, float roll, out GripPose result);
    private ReadCockpitGrip? _readCockpitGrip;
    private ReadCockpitGrip? _readBattleSwitchGrip;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadCrouchTorsoSettings(out float uprightFraction, out float liftCm);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadHeadHeading(out float degrees);
    private ReadCrouchTorsoSettings? _readCrouchTorsoSettings;
    private ReadHeadHeading? _readHeadHeading;
    private Active? _readFirstPersonLevel;
    private nint _armVehicle;
    private bool _airborneSmooth;
    private long _airborneSmoothUntil;
    private long _verticalStepSmoothUntil;
    private Vector3 _meshLocalOffset;
    private bool _hasMeshLocalOffset;
    private Vector3 _prevPawnLocation;
    private bool _hasPrevPawnLocation;
    private float _prevComponentZ = float.NaN;
    private PublishLimbPose? _publishLimbPose;
    private PublishLimbPoseV2? _publishLimbPoseV2;
    private PublishLimbPoseV3? _publishLimbPoseV3;
    private PublishLimbPoseV4? _publishLimbPoseV4;
    private PublishLadderLimbPose? _publishLadderLimbPose;
    private PublishGrappleLimbPose? _publishGrappleLimbPose;
    private MatchEffector? _matchEffector;
    private ReadStepRebases? _readStepRebases;
    private long _nextDriveStatus;
    private bool _driveFault;
    private const float ElbowBendReserve = .5f;

    private readonly record struct WristCalibrationKey(nint Tree, uint NeutralGripKind, Quaternion NeutralGrip,
        float Span, float GripForearm, float WristOffset, float UnitsPerMeter);

    private readonly record struct WristCalibration(WristCalibrationKey Key, Vector3 Position,
        Quaternion Rotation, Vector3 DorsalAxis, bool RotationCalibrated);

    private sealed class ArmBinding
    {
        public required AnimTree Tree;
        public required SkelControlLimb Limb;
        public SkelControlSingleBone? Clavicle;
        public Vector3 GripOrigin, WristOrigin, LocalGrip, GripToWristPosition, PoleOffset, OriginalEffector, OriginalPole, LastTarget, LastPole;
        public bool LadderHeld;
        public Vector3 LastLadderTarget;
        public nint GrapplePawn;
        public Quaternion GripToWrist, NeutralGrip, LastWrist;
        public SkelControlBase.EBoneControlSpace OriginalEffectorSpace, OriginalPoleSpace;
        public ArmTrackingReturn TrackingReturn;
        public long LastTick, NextLog;
        public float MinReach, MaxReach;
        public Vector3 ClavicleShift;
        public Vector3 StableClavicleShift;
        public Vector3 ShoulderExtension;
        public Vector3 WristDorsalAxis;
        public uint Generation;
        public VisualHandFilter VisualFilter;
        public bool CameraAnchored;
        public bool ComponentTargets;
        public bool GlideMode;
        public bool OriginalStretch;
        public GameObject.EAxis OriginalBoneAxis;
        public bool OriginalInvertBoneAxis;
    }
    private Active? _active;
    private Report? _report;
    private Evaluate? _evaluate;
    private SkeletalMeshComponent? _mesh;
    private AnimNode? _runtimeTree;
    private SkeletalMesh? _inventoryAsset;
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
        var resetEntry = GetProcAddress(module, "akvr_arm_registration_reset_world");
        if (resetEntry != IntPtr.Zero)
            _resetRegistrationWorld = Marshal.GetDelegateForFunctionPointer<ResetRegistrationWorld>(resetEntry);
        BmSDK.Framework.Debug.Log("AKVR IK inactive arm registration callback bound");
    }

    private void ResetForWorldChange(string reason, bool clearFaults)
    {
        ClearHudRig();
        _batmobileHandles.Reset();
        _battleMonitor.Reset();
        _handContact.Reset();
        _worldPropGrab.ReleaseAll();
        _characterContact.ReleaseAll();
        ReleaseArms(reason);
        Array.Clear(_onFootWristCalibration);
        _fingerRig.Unbind();
        ReleaseTorso();
        _registeredTorso = null;
        _registeredPelvis = null;
        Array.Clear(_registeredLimbs);
        Array.Clear(_registeredShoulders);
        Array.Clear(_registeredFeet);
        _standingSpine = null;
        _bindArmBones?.Invoke(0, 0, -1, -1, -1, -1, -1, -1);
        _verifiedTree = null;
        _nextRegistrationCheck = 0;
        _armVehicle = 0;
        _airborneSmooth = false;
        _airborneSmoothUntil = 0;
        _verticalStepSmoothUntil = 0;
        _meshLocalOffset = default;
        _hasMeshLocalOffset = false;
        _prevPawnLocation = default;
        _hasPrevPawnLocation = false;
        _prevComponentZ = float.NaN;
        _mesh = null;
        _runtimeTree = null;
        _mask = 0;
        _driveFault = false;
        if (clearFaults) _fault = false;
        _resetRegistrationWorld?.Invoke();
    }

    public override void OnUnload()
    {
        ResetForWorldChange("script unloaded", clearFaults: true);
        if (BatmobileHandles.Active == _batmobileHandles) BatmobileHandles.Active = null;
        if (_setRegistrationCallback?.Invoke(0) != 1)
            return;
        _setRegistrationCallback = null;
        _resetRegistrationWorld = null;
        _registrationCallback.Free();
    }

    private static PlayableRig ResolveRig(SkeletalMeshComponent mesh) => new(
        name => mesh.MatchRefBone(new FName(name)),
        (bone, parent) => mesh.GetParentBone(new FName(bone)) == new FName(parent),
        (bone, parent) => mesh.BoneIsChildOf(new FName(bone), new FName(parent)));

    // Add our control after the existing controls on the same bone.
    internal static bool AppendControl(AnimTree tree, FName bone, SkelControlBase control)
    {
        var lists = tree.SkelControlLists;
        if (lists.Count >= 2048 || control.Outer != tree || control.NextControl != null) return false;
        for (int i = 0; i < lists.Count; ++i)
        {
            if (lists[i].BoneName != bone) continue;
            var tail = lists[i].ControlHead;
            for (int depth = 0; depth < 64 && tail is { IsValid: true } && tail.Outer == tree; ++depth)
            {
                if (tail == control || tail.ControlName == control.ControlName) return false;
                if (tail.NextControl is not { } next) { tail.NextControl = control; return true; }
                tail = next;
            }
            return false;
        }
        lists.Add(new AnimTree.FSkelControlListHead { BoneName = bone, ControlHead = control });
        return true;
    }

    private unsafe void PrepareLimbs(nint meshPointer, nint treePointer)
    {
        try
        {
            var mesh = MarshalUtil.ToManaged<SkeletalMeshComponent>(&meshPointer);
            if (mesh.Outer is not (RPawnPlayer or RPawnPlayerFPS) ||
                mesh.IsClassDefaultObject || mesh.Animations is not AnimTree tree || tree.Ptr != treePointer ||
                mesh.AnimTreeTemplate is not { } template || template == tree)
                return;
            var rig = ResolveRig(mesh);
            if (!rig.Fits(8192)) return;
            PrepareLimb(mesh, tree, "L", rig.Hand[0], LeftLimbName);
            PrepareLimb(mesh, tree, "R", rig.Hand[1], RightLimbName);
            PrepareClavicle(mesh, tree, 0, rig.Clavicle[0]);
            PrepareClavicle(mesh, tree, 1, rig.Clavicle[1]);
            var spine = new FName(TorsoRootBone);
            if (mesh.BoneIsChildOf(new FName("Bip01_Spine3"), spine) &&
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
        if (tree.FindSkelControl(new FName(name)) != null) return;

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
            bApplyRotation = name == TorsoControlName || name == PelvisControlName,
            bAddRotation = name == TorsoControlName || name == PelvisControlName,
            BoneRotationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
            bRemoveMeshRotation = false,
            BoneTranslationSpace = SkelControlBase.EBoneControlSpace.BCS_ComponentSpace,
        };
        if (control.Outer == tree && control.NextControl == null)
            AppendControl(tree, bone, control);
    }

    private static void PrepareLimb(SkeletalMeshComponent mesh, AnimTree tree, string side, int wristIndex,
        string controlName)
    {
        var wrist = new FName($"Bip01_{side}_Hand");
        var forearm = new FName($"Bip01_{side}_Forearm");
        var upper = new FName($"Bip01_{side}_UpperArm");
        if (mesh.MatchRefBone(wrist) != wristIndex || !mesh.BoneIsChildOf(wrist, forearm) ||
            !mesh.BoneIsChildOf(forearm, upper) ||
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
        if (!AppendControl(tree, wrist, limb)) return;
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
            var ladderGrip=GetProcAddress(module,"akvr_read_ladder_grip_v2");
            if(ladderGrip!=IntPtr.Zero)
                _readLadderGrip=Marshal.GetDelegateForFunctionPointer<ManualLadder.ReadGrip>(ladderGrip);
            var active=GetProcAddress(module,"akvr_arm_ik_active");
            var report=GetProcAddress(module,"akvr_arm_ik_rig_report");
            var evaluate=GetProcAddress(module,"akvr_arm_ik_evaluate");
            if(version==IntPtr.Zero || active==IntPtr.Zero || report==IntPtr.Zero || evaluate==IntPtr.Zero || Marshal.GetDelegateForFunctionPointer<Active>(version)()!=1) continue;
            var ladderView=GetProcAddress(module,"akvr_fp_traversal_observe_v2");
            if(ladderView!=IntPtr.Zero)
                _manualLadder.PublishView=Marshal.GetDelegateForFunctionPointer<ManualLadder.ObserveView>(ladderView);
            var ladderMovement = GetProcAddress(module, "akvr_ladder_movement_observe");
            if (ladderMovement != 0)
                _manualLadder.PublishMovement = Marshal.GetDelegateForFunctionPointer<ManualLadder.ObserveMovement>(ladderMovement);
            _active=Marshal.GetDelegateForFunctionPointer<Active>(active);
            _report=Marshal.GetDelegateForFunctionPointer<Report>(report);
            _evaluate=Marshal.GetDelegateForFunctionPointer<Evaluate>(evaluate);
            var settings = GetProcAddress(module, "akvr_native_settings_get");
            if (settings != 0) _readSetting = Marshal.GetDelegateForFunctionPointer<ReadSetting>(settings);
            var wristSideBend = GetProcAddress(module, "akvr_wrist_side_bend_deg");
            if (wristSideBend != IntPtr.Zero)
                _readWristSideBend = Marshal.GetDelegateForFunctionPointer<ReadArmTuningDegrees>(wristSideBend);
            var closeElbowSwivel = GetProcAddress(module, "akvr_close_elbow_swivel_deg");
            if (closeElbowSwivel != 0)
                _readCloseElbowSwivel = Marshal.GetDelegateForFunctionPointer<ReadArmTuningDegrees>(closeElbowSwivel);
            var ladderPalm = GetProcAddress(module, "akvr_ladder_palm_offset");
            if (ladderPalm != 0)
                _manualLadder.PalmOffset = Marshal.GetDelegateForFunctionPointer<ManualLadder.ReadPalmOffset>(ladderPalm);
            var ladderAngles = GetProcAddress(module, "akvr_ladder_palm_angles");
            if (ladderAngles != 0)
                _manualLadder.PalmAngles = Marshal.GetDelegateForFunctionPointer<ManualLadder.ReadPalmOffset>(ladderAngles);
            var ladderMenu = GetProcAddress(module, "akvr_ladder_tuning_menu");
            if (ladderMenu != 0)
                _manualLadder.MenuOpen = Marshal.GetDelegateForFunctionPointer<ManualLadder.ReadMenu>(ladderMenu);
            _fingerRig.Resolve(module);
            ResolveHudRig(module);
            var torsoAnchor = GetProcAddress(module, "akvr_fp_torso_pose");
            if (torsoAnchor != IntPtr.Zero)
                _readTorsoAnchor = Marshal.GetDelegateForFunctionPointer<ReadTorsoAnchor>(torsoAnchor);
            var torsoLean = GetProcAddress(module, "akvr_fp_torso_lean");
            if (torsoLean != IntPtr.Zero)
                _readTorsoLean = Marshal.GetDelegateForFunctionPointer<ReadTorsoLean>(torsoLean);
            var crouchTorso = GetProcAddress(module, "akvr_fp_crouch_torso_settings");
            if (crouchTorso != IntPtr.Zero)
                _readCrouchTorsoSettings = Marshal.GetDelegateForFunctionPointer<ReadCrouchTorsoSettings>(crouchTorso);
            var headHeading = GetProcAddress(module, "akvr_body_follow_heading");
            if (headHeading != IntPtr.Zero)
                _readHeadHeading = Marshal.GetDelegateForFunctionPointer<ReadHeadHeading>(headHeading);
            var fpLevel = GetProcAddress(module, "akvr_fp_tracked_prompts");
            if (fpLevel != IntPtr.Zero)
                _readFirstPersonLevel = Marshal.GetDelegateForFunctionPointer<Active>(fpLevel);
            var grappleArmPhase = GetProcAddress(module, "akvr_fp_grapple_arm_phase");
            if (grappleArmPhase != IntPtr.Zero)
                _readGrappleArmPhase = Marshal.GetDelegateForFunctionPointer<ReadGrappleArmPhase>(grappleArmPhase);
            var movementState = GetProcAddress(module, "akvr_gameplay_movement_state");
            if (movementState != IntPtr.Zero)
                _readMovementState = Marshal.GetDelegateForFunctionPointer<ReadMovementState>(movementState);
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
            var switchGrip = GetProcAddress(module, "akvr_arm_ik_read_battle_switch_grip");
            if (switchGrip != IntPtr.Zero && Marshal.SizeOf<GripPose>() == 96)
                _readBattleSwitchGrip = Marshal.GetDelegateForFunctionPointer<ReadCockpitGrip>(switchGrip);
            if (viewGrip != IntPtr.Zero && Marshal.SizeOf<ViewGripPose>() == 108)
                _readViewGrip = Marshal.GetDelegateForFunctionPointer<ReadViewGrip>(viewGrip);
            var registration = GetModuleHandleW("AkvrArmRegistration.asi");
            var publish = registration != IntPtr.Zero ? GetProcAddress(registration, "akvr_arm_calibrated_pose_publish") : IntPtr.Zero;
            if (publish != IntPtr.Zero && Marshal.SizeOf<CalibratedLimbPose>() == 48)
                _publishLimbPose = Marshal.GetDelegateForFunctionPointer<PublishLimbPose>(publish);
            var publishV2 = registration != IntPtr.Zero ? GetProcAddress(registration, "akvr_arm_calibrated_pose_publish_v2") : IntPtr.Zero;
            var publishV3 = registration != IntPtr.Zero ? GetProcAddress(registration, "akvr_arm_calibrated_pose_publish_v3") : IntPtr.Zero;
            var matchEffector = registration != IntPtr.Zero ? GetProcAddress(registration, "akvr_arm_effector_matches") : IntPtr.Zero;
            if (publishV2 != IntPtr.Zero && matchEffector != IntPtr.Zero && _publishLimbPose != null)
            {
                _publishLimbPoseV2 = Marshal.GetDelegateForFunctionPointer<PublishLimbPoseV2>(publishV2);
                if (publishV3 != IntPtr.Zero)
                    _publishLimbPoseV3 = Marshal.GetDelegateForFunctionPointer<PublishLimbPoseV3>(publishV3);
                var publishV4 = GetProcAddress(registration, "akvr_arm_calibrated_pose_publish_v4");
                if (publishV4 != IntPtr.Zero)
                    _publishLimbPoseV4 = Marshal.GetDelegateForFunctionPointer<PublishLimbPoseV4>(publishV4);
                var publishLadder = GetProcAddress(registration, "akvr_arm_ladder_pose_publish");
                var observeLadderRoot = GetProcAddress(registration, "akvr_arm_ladder_root_observe");
                if (publishLadder != IntPtr.Zero && observeLadderRoot != IntPtr.Zero)
                {
                    _publishLadderLimbPose = Marshal.GetDelegateForFunctionPointer<PublishLadderLimbPose>(publishLadder);
                    _manualLadder.PublishArmRoot = Marshal.GetDelegateForFunctionPointer<ManualLadder.ObserveArmRoot>(observeLadderRoot);
                }
                var publishGrapple = GetProcAddress(registration, "akvr_arm_grapple_pose_publish");
                if (publishGrapple != IntPtr.Zero)
                    _publishGrappleLimbPose = Marshal.GetDelegateForFunctionPointer<PublishGrappleLimbPose>(publishGrapple);
                _matchEffector = Marshal.GetDelegateForFunctionPointer<MatchEffector>(matchEffector);
            }
            var stepRebases = registration != IntPtr.Zero ? GetProcAddress(registration, "akvr_arm_step_rebases") : IntPtr.Zero;
            if (stepRebases != IntPtr.Zero)
                _readStepRebases = Marshal.GetDelegateForFunctionPointer<ReadStepRebases>(stepRebases);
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
        if(count<=0 || count>8192) return;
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
        var pawn = (possessed as RVehicleBatmobileBase)?.Driver as RPawnPlayerAnim ??
            possessed as RPawnPlayerAnim;
        if (pawn is not (RPawnPlayer or RPawnPlayerFPS) || !pawn.IsValid || pawn.Mesh is not { } mesh || !mesh.IsValid ||
            mesh.Animations is not AnimTree tree || (pawn.Ptr == _verifiedPawn && tree == _verifiedTree && mesh == _verifiedMesh && mesh.SkeletalMesh == _verifiedAsset))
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
        ReleaseArms("playable rig changed");
        _handContact.Reset();
        _worldPropGrab.ReleaseAll();
        _characterContact.ReleaseAll();
        _ladderChestMesh = 0;
        _lastHandPhysicsTick = 0;
        _sampledChestHeight = 0f;
        Array.Clear(_standingShoulderHeight);
        _airborneSmoothUntil = _verticalStepSmoothUntil = 0;
        _hasMeshLocalOffset = _hasPrevPawnLocation = false;
        _prevComponentZ = float.NaN;
        _driveFault = false;
        Array.Clear(_onFootWristCalibration);
        _verifiedPawn = pawn.Ptr;
        _verifiedMesh = mesh;
        _verifiedAsset = mesh.SkeletalMesh;
        _rig = ResolveRig(mesh);
        _verifiedTree = tree;
        _bindArmBones?.Invoke(mesh.Ptr, _verifiedAsset?.Ptr ?? 0, _rig.Upper[0], _rig.Elbow[0], _rig.Hand[0],
            _rig.Upper[1], _rig.Elbow[1], _rig.Hand[1]);
        string character = pawn.Class.GetPathName(), outfit = _verifiedAsset?.GetPathName() ?? "";
        try
        {
            string directory = System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            PlayableRigCorrection.Load(System.IO.Path.Combine(directory, "akvr_ik_corrections.json"),
                character, outfit, _corrections);
        }
        catch (Exception error)
        {
            Array.Clear(_corrections);
            BmSDK.Framework.Debug.Log($"AKVR ignored invalid IK corrections: {error.Message}");
        }
        for (int side = 0; side < 2; ++side) _wristTrim[side] = _corrections[side].Rotation;
        BmSDK.Framework.Debug.Log($"AKVR playable IK bound class={character} mesh={outfit} wrists={_rig.Hand[0]}/{_rig.Hand[1]}");
        ReportRegistration(mesh, tree);
        _registeredLimbs[0] = VerifyLimb(tree, instances, ticks, _rig.Hand[0], LeftLimbName, "L");
        _registeredLimbs[1] = VerifyLimb(tree, instances, ticks, _rig.Hand[1], RightLimbName, "R");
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
            int side = instance.MainBone == _rig.Clavicle[0] ? 0 : instance.MainBone == _rig.Clavicle[1] ? 1 : -1;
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

    private bool CanCarryClimbOnPelvis(SkeletalMeshComponent mesh)
    {
        if (!CarryGrappleClimbOnPelvis || _railPelvisActive || _feetPlanted ||
            _registeredPelvis is not { IsValid: true } pelvis || pelvis.Outer != _verifiedTree ||
            _torsoSpineIndex < 0 || _rig.Pelvis < 0)
            return false;
        if (_climbCarryCheckedMesh != mesh.Ptr)
        {
            _climbCarryCheckedMesh = mesh.Ptr;
            _climbCarrySpineUnderPelvis = mesh.BoneIsChildOf(mesh.GetBoneName(_torsoSpineIndex), PelvisBone);
            BmSDK.Framework.Debug.Log($"AKVR grapple climb pelvis carry: spineUnderPelvis={_climbCarrySpineUnderPelvis}");
        }
        return _climbCarrySpineUnderPelvis;
    }

    // Hand the climb correction back to the spine control with the same spine pose.
    private void EndClimbCarry(SkelControlSingleBone? torso)
    {
        if (!_climbCarry) return;
        _climbCarry = false;
        _climbCarryTranslation = default;
        if (_registeredPelvis is { IsValid: true } pelvis)
        {
            pelvis.StrengthTarget = 0f;
            pelvis.ControlStrength = 0f;
            pelvis.BoneTranslation = default;
            pelvis.BoneRotation = default;
        }
        if (torso is { IsValid: true })
        {
            torso.BoneTranslation = _torsoShift;
            torso.BoneRotation = QuantizeTorsoRotation(ref _torsoRotation);
            torso.StrengthTarget = _torsoAppliedStrength;
            torso.ControlStrength = _torsoAppliedStrength;
        }
    }

    private void ReleaseRailPelvis()
    {
        if (!_railPelvisActive) return;
        _railPelvisActive = false;
        _pelvisRotation = Quaternion.Identity;
        _pelvisAppliedStrength = 0f;
        if (_registeredPelvis is { IsValid: true } pelvis)
        {
            pelvis.StrengthTarget = 0f;
            pelvis.ControlStrength = 0f;
            pelvis.BoneTranslation = default;
            pelvis.BoneRotation = default;
        }
    }

    private void ReleaseTorso()
    {
        EndClimbCarry(null);
        _locomotionUpperBodyWeight = 0f;
        ReleaseRailPelvis();
        ReleaseFeet();
        _legCrouch = false;
        _crouchDrop = 0f;
        _feetSettledSince = null;
        _footPlantAt = 0;
        _footPlantWeight = 0f;
        _pelvisShift = default;
        _backwardHipShift = default;
        if (_registeredTorso is { IsValid: true } torso)
        {
            torso.ControlStrength = 0f;
            torso.StrengthTarget = 0f;
            torso.BoneTranslation = default;
            torso.BoneRotation = default;
        }
        _torsoShift = default;
        _ladderShoulderSupport = default;
        _torsoRotation = Quaternion.Identity;
        _torsoYaw = 0f;
        _torsoBlend = 0f;
        _crouchTorsoBlend = 0f;
        _torsoAppliedStrength = 0f;
        _torsoBlendAt = 0;
        _perchTorsoFacing = null;
        _perchTorsoSmoothYaw = null;
        _lastLowPoseControlYaw = null;
        _torsoPoseTick = null;
        _grappleTorsoWasActive = _grappleTorsoHasPose = false;
        _railTorsoWasActive = _railTorsoReleasePending = false;
        _railReleasePole = Quaternion.Identity;
        _grappleTorsoReleaseAt = _grappleTorsoBlendAt = 0;
        _torsoAnchorGapStart = null;
    }

    private string? _lastLowPoseLog;

    private void ApplyCrouchTorsoRaise(RPawnPlayerAnim pawn, SkeletalMeshComponent mesh,
        SkelControlSingleBone torso, long now, int tick, bool isRailing, bool isPerched)
    {
        if (_readFirstPersonLevel != null && _readFirstPersonLevel() != 1)
        {
            FadeOutTorso(torso, now);
            _torsoPoseTick = tick;
            return;
        }
        if (_torsoPoseTick == tick) return;

        float uprightRatio = 0.70f;
        float liftCm = 4.0f;
        if (_readCrouchTorsoSettings != null && _readCrouchTorsoSettings(out float readUpright, out float readLift) == 1)
        {
            if (float.IsFinite(readUpright)) uprightRatio = Math.Clamp(readUpright, 0f, 1f);
            if (float.IsFinite(readLift)) liftCm = Math.Clamp(readLift, -10f, 20f);
        }
        if (isRailing)
        {
            uprightRatio *= 0.5f;
            liftCm = 0f;
        }
        bool followHeadOnPerch = isRailing || isPerched;
        if (!followHeadOnPerch && uprightRatio <= 0.001f && MathF.Abs(liftCm) <= 0.05f)
        {
            FadeOutTorso(torso, now);
            _torsoPoseTick = tick;
            return;
        }

        var component = mesh.LocalToWorldBoneAtom;
        float scale = float.IsFinite(component.Scale) && component.Scale > 0.1f ? component.Scale : 1f;

        ReleaseFeet();
        _legCrouch = false;
        _crouchDrop = 0f;
        _feetSettledSince = null;
        _footPlantWeight = 0f;
        _pelvisShift = default;
        _backwardHipShift = default;

        float dt = _torsoBlendAt == 0 ? 0.016f : Math.Clamp((now - _torsoBlendAt) * 0.001f, 0f, 0.05f);
        _torsoBlendAt = now;
        _crouchTorsoBlend = MathF.Min(1f, _crouchTorsoBlend + dt / 0.16f);
        float weight = SmoothCrouchWeight(_crouchTorsoBlend);

        // Pure open-loop component-space pitch-up + vertical lift on Bip01_Spine.
        // Avoids any SpaceBases pitch feedback loop so the crouched torso cannot shake.
        float pitchRad = (32f * MathF.PI / 180f) * uprightRatio * weight;
        Quaternion pitchRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -pitchRad);

        // Stabilize body yaw across railings, gargoyle perches, and crouched
        // wall-hug/cover animations by counter-rotating Bip01_Pelvis so the
        // animated chest (rawSpine) stays aligned with the HMD heading:
        // - Stationary (all low poses): +-35 deg HMD deadzone.
        // - Moving (railing or crouch): tracks HMD heading smoothly so walking
        //   backward on a rail or crouching near a wall never turns the body
        //   into the player or dislocates the tracked arms.
        Quaternion yawRot = Quaternion.Identity;
        bool directComponentRot = false;
        float headDeg = float.NaN;
        if (_readHeadHeading != null && _readHeadHeading(out float freshHead) == 1 && float.IsFinite(freshHead))
            headDeg = freshHead;

        if (float.IsFinite(headDeg))
        {
            const float degToRad = MathF.PI / 180f;
            float meshYaw = pawn.Rotation.Yaw;
            bool hasCompRot = TryReadPose(component, out var compRot);
            if (hasCompRot)
            {
                Vector3 fwd = Vector3.Transform(Vector3.UnitX, compRot);
                if (fwd.X * fwd.X + fwd.Y * fwd.Y > 0.01f)
                    meshYaw = MathF.Atan2(fwd.Y, fwd.X) * (180f / MathF.PI);
            }

            bool moving = !isPerched && pawn.Velocity.LengthSquared() > 25f;
            var pawnController = pawn.Controller;
            float controlYaw = pawnController is { IsValid: true } ? pawnController.Rotation.Yaw : float.NaN;
            float yawStep = _lastLowPoseControlYaw is float priorYaw && float.IsFinite(controlYaw)
                ? BodyFacingPolicy.Delta(controlYaw, priorYaw)
                : 0f;
            _lastLowPoseControlYaw = float.IsFinite(controlYaw) ? controlYaw : null;
            bool deliberateTurn = pawnController is RPlayerController turnRpc &&
                turnRpc.PlayerInput is RPlayerInput { IsValid: true } turnInput &&
                MathF.Abs(turnInput.aRawRHJoyRight) > 0.08f;

            if (moving)
            {
                _perchTorsoFacing = headDeg;
                if (deliberateTurn && _perchTorsoSmoothYaw.HasValue)
                    _perchTorsoSmoothYaw += yawStep;
                _perchTorsoSmoothYaw = BodyFacingPolicy.Track(_perchTorsoSmoothYaw ?? headDeg, headDeg, dt);
            }
            else
            {
                _perchTorsoFacing = BodyFacingPolicy.StandingHeading(
                    _perchTorsoFacing ?? meshYaw, headDeg, deliberateTurn ? yawStep : 0f);
                if (deliberateTurn && _perchTorsoSmoothYaw.HasValue)
                    _perchTorsoSmoothYaw += yawStep;
                _perchTorsoSmoothYaw = BodyFacingPolicy.Track(
                    _perchTorsoSmoothYaw ?? _perchTorsoFacing.Value, _perchTorsoFacing.Value, dt);
            }

            float targetYawDeg = _perchTorsoSmoothYaw.Value;
            float yawDeltaRad = BodyFacingPolicy.Delta(targetYawDeg, meshYaw) * degToRad;

            // When standing reference and SpaceBases are available, compute yaw
            // from rawSpine so internal animation twists (rail 180 deg turnarounds
            // and crouch-near-wall cover turns) are cancelled as well as actor yaw.
            var poses = mesh.SpaceBases;
            if (_standingSpine is Quaternion standing && hasCompRot &&
                poses.Stride == 32 && _rig.Fits(poses.Count) && poses.Count <= poses.Capacity &&
                _chestSpineIndex >= 0 && _chestSpineIndex < poses.Count &&
                TryReadPose(poses[_chestSpineIndex], out var spineRotation))
            {
                Quaternion effectiveTorso = _torsoAppliedStrength >= 0.999f
                    ? _torsoRotation
                    : Quaternion.Slerp(Quaternion.Identity, _torsoRotation, _torsoAppliedStrength);
                Quaternion effectivePelvis = _pelvisAppliedStrength >= 0.999f
                    ? _pelvisRotation
                    : Quaternion.Slerp(Quaternion.Identity, _pelvisRotation, _pelvisAppliedStrength);
                Quaternion rawSpine = Quaternion.Conjugate(effectiveTorso * effectivePelvis) * spineRotation;
                Quaternion inverse = Quaternion.Conjugate(compRot);
                Quaternion bodyHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, targetYawDeg * degToRad);
                Quaternion difference = inverse * bodyHeading * standing * Quaternion.Conjugate(rawSpine);
                if (difference.Z * difference.Z + difference.W * difference.W > 0.0025f)
                    yawDeltaRad = MathF.IEEERemainder(2f * MathF.Atan2(difference.Z, difference.W), 2f * MathF.PI);
                else
                    yawDeltaRad = 0f;
            }

            float appliedYawRad = yawDeltaRad * weight;
            if (_registeredPelvis is { IsValid: true } pelvis && pelvis.Outer == _verifiedTree)
            {
                var pelvisRot = Rotator.FromRuu(0, (int)MathF.Round(appliedYawRad * Rotator.RadiansToRuuFactor), 0);
                pelvis.BoneTranslation = default;
                pelvis.BoneRotation = pelvisRot;
                pelvis.StrengthTarget = 1f;
                pelvis.ControlStrength = 1f;
                _railPelvisActive = true;
                _pelvisRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, pelvisRot.Yaw * degToRad);
                _pelvisAppliedStrength = 1f;
                Vector3 pitchAxis = Vector3.Transform(Vector3.UnitY, _pelvisRotation);
                pitchRot = Quaternion.CreateFromAxisAngle(pitchAxis, -pitchRad);
                directComponentRot = true;
            }
            else
            {
                ReleaseRailPelvis();
                yawRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, appliedYawRad);
                directComponentRot = true;
            }
        }
        else
        {
            ReleaseRailPelvis();
            _perchTorsoFacing = null;
            _perchTorsoSmoothYaw = null;
        }

        Quaternion targetRot = Quaternion.Normalize(yawRot * pitchRot);
        Vector3 targetShift = new Vector3(0f, 0f, (liftCm * weight) / scale);

        Quaternion effectiveRotation = _torsoAppliedStrength >= 0.999f
            ? _torsoRotation
            : Quaternion.Slerp(Quaternion.Identity, _torsoRotation, _torsoAppliedStrength);
        float smooth = 1f - MathF.Exp(-dt / 0.06f);
        Vector3 nextShift = Vector3.Lerp(_torsoShift * _torsoAppliedStrength, targetShift, smooth);
        Quaternion applied = directComponentRot
            ? targetRot
            : Quaternion.Normalize(Quaternion.Slerp(effectiveRotation, targetRot, smooth));
        var rotator = QuantizeTorsoRotation(ref applied);

        _torsoShift = nextShift;
        _torsoRotation = applied;
        _torsoYaw = 0f;
        _torsoBlend = 1f;
        _torsoAppliedStrength = 1f;
        torso.BoneTranslation = _torsoShift;
        torso.BoneRotation = rotator;
        torso.StrengthTarget = 1f;
        torso.ControlStrength = 1f;
        _torsoPoseTick = tick;
    }

    private void FadeOutTorso(SkelControlSingleBone torso, long now)
    {
        if (_torsoBlend <= 0f)
        {
            ReleaseTorso();
            return;
        }
        float dt = _torsoBlendAt == 0 ? 0.016f : Math.Clamp((now - _torsoBlendAt) * 0.001f, 0f, 0.05f);
        _torsoBlendAt = now;
        _torsoBlend = MathF.Max(0f, _torsoBlend - dt / 0.12f);
        if (_torsoBlend <= 0.001f)
        {
            ReleaseTorso();
            return;
        }
        float strength = SmoothCrouchWeight(_torsoBlend);
        torso.StrengthTarget = strength;
        torso.ControlStrength = strength;
        _torsoAppliedStrength = strength;
        if (_railPelvisActive && _registeredPelvis is { IsValid: true } railPelvis)
        {
            railPelvis.StrengthTarget = strength;
            railPelvis.ControlStrength = strength;
            _pelvisAppliedStrength = strength;
        }
        if (_feetPlanted)
        {
            if (_registeredPelvis is { IsValid: true } pelvis)
            {
                pelvis.StrengthTarget = strength;
                pelvis.ControlStrength = strength;
            }
            foreach (var foot in _registeredFeet)
            {
                if (foot is not { IsValid: true }) continue;
                float footStrength = MathF.Min(foot.ControlStrength, strength);
                foot.StrengthTarget = footStrength;
                foot.ControlStrength = footStrength;
            }
        }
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
            pelvis.BoneRotation = default;
        }
    }

    private static float PhysicalCrouchDrop(float headHeight)
    {
        // Small changes from a nod or the headset moving on the face are not a squat.
        return Math.Clamp(-headHeight - 7f, 0f, 26f);
    }

    private const float LegCrouchStart = 14f;
    private static bool WantsLegCrouch(float headHeight, bool active) =>
        headHeight < (active ? -7f : -LegCrouchStart);

    private static float SmoothCrouchWeight(float amount)
    {
        float t = Math.Clamp(amount, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float StepCrouchDrop(float drop, float headHeight, bool engaged, float dt)
    {
        // Align the start of the curve with the entry threshold, so the first
        // crouch frame starts at zero rather than inheriting a 7-unit drop.
        const float full = 26f;
        float target = engaged ? full * SmoothCrouchWeight((-headHeight - LegCrouchStart) / (33f - LegCrouchStart)) : 0f;
        dt = Math.Clamp(dt, 0f, .05f);
        float delta = (target - drop) * (1f - MathF.Exp(-dt / .09f));
        float next = drop + Math.Clamp(delta, -55f * dt, 55f * dt);
        return target == 0f && next < .05f ? 0f : next;
    }

    private static float StepFootPlant(float weight, ref long? stillSince, long now, float dt, float speedSquared, bool neutral,
        bool crouching, out bool settled)
    {
        // Velocity can fall to zero before the native stride has settled.
        const float enterSpeedSquared = 5f * 5f;
        const float exitSpeedSquared = 12f * 12f;
        if (!neutral || speedSquared > (weight > 0f && stillSince.HasValue ? exitSpeedSquared : enterSpeedSquared))
            stillSince = null;
        else
            stillSince ??= now;

        settled = stillSince.HasValue && now - stillSince.Value >= 140;
        bool engage = settled && crouching;
        float step = Math.Clamp(dt, 0f, .05f) / (engage ? .16f : .10f);
        return Math.Clamp(weight + (engage ? step : -step), 0f, 1f);
    }

    private Vector3 PlanPelvis(TArray<GameObject.FBoneAtom> poses, Vector3 lean, float drop, AnimTree tree, Vector3 backwardHips)
    {
        float leanDistance = lean.Length();
        float hipTravel = Math.Clamp((leanDistance - 4f) * .28f, 0f, 6f) * SmoothCrouchWeight(drop / 7f);
        if ((drop <= .1f && hipTravel == 0f && backwardHips==Vector3.Zero) ||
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
        Vector3 hips = lean * (hipTravel / MathF.Max(1f, leanDistance)) + backwardHips;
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
        pelvis.BoneRotation = default;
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

    private static bool IsFreeFall(RPawnPlayer pawn, RSpecialMoveInstance? move) =>
        pawn.Physics == Actor.EPhysics.PHYS_Falling && (move is null or RSpecialMoveInstance_Falling) &&
        !pawn.IsGrappling && !pawn.IsLineLaunching && !pawn.bGliding &&
        pawn.CombatMove == null && pawn.RemovingCombatMove == null && !MotionCombat.IsAerialVaulting;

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
        var traversal = controller.Pawn as RPawnPlayer;
        if (controller.Pawn is not RPawnPlayerAnim pawn || !pawn.IsValid ||
            pawn.Health <= 0 || controller.bCinematicMode || (traversal != null && RoomscaleScript.IsFollowingLanding(traversal)) ||
            traversal?.bGliding == true || pawn.Mesh is not { IsValid: true } mesh ||
            !mesh.bEnableSkeletalMeshSkelControls || (pawn.Ptr != _verifiedPawn || mesh != _verifiedMesh || mesh.SkeletalMesh != _verifiedAsset || mesh.Animations != _verifiedTree) || torso.Outer != _verifiedTree)
        {
            _railSwingPawn = _railSwingMove = 0;
            _railSwingStartedAt = _railSwingLandingAt = _lastRailTorsoAt = 0;
            _railSwingLandingTorsoStarted = false;
            ReleaseTorso();
            return;
        }

        bool grapple = HeadsetGaze.TracksGrappleBody(pawn.Ptr) ||
            (traversal != null && RoomscaleScript.IsGrappleMantle(traversal) && _readFirstPersonLevel?.Invoke() == 1);
        bool railGrapnel = traversal != null && HeadsetGaze.IsStartingGrapnelFromRail(traversal);
        bool acceptedRailGrapnel = railGrapnel && HeadsetGaze.AcceptedRailGrapnel(traversal!);
        // The rail pose covers input before the game accepts a shot. Holding it
        // through the accepted fire animation makes the hands solve against a perched torso.
        bool railWindup = railGrapnel && !acceptedRailGrapnel && !grapple &&
            pawn.Physics == Actor.EPhysics.PHYS_Walking;
        long testNow = Environment.TickCount64;
        if (railWindup)
        {
            _grappleTorsoWasActive = false;
            _grappleTorsoReleaseAt = _grappleTorsoBlendAt = 0;
        }
        else if (grapple)
        {
            _grappleTorsoWasActive = true;
            _grappleTorsoReleaseAt = _grappleTorsoBlendAt = 0;
            _railTorsoWasActive = _railTorsoReleasePending = false;
            _railReleasePole = Quaternion.Identity;
        }
        else if (_grappleTorsoWasActive)
        {
            _grappleTorsoWasActive = false;
            if (_grappleTorsoHasPose && (torso.ControlStrength > 0f || _climbCarry))
                _grappleTorsoReleaseAt = testNow;
        }
        bool climbCarry = grapple && traversal != null && RoomscaleScript.IsGrappleMantle(traversal) &&
            CanCarryClimbOnPelvis(mesh);
        if (!climbCarry) EndClimbCarry(torso);

        if (DualTakedownGrab.IsNativeDualTakedownMove(pawn.CombatMove) ||
            DualTakedownGrab.IsNativeDualTakedownMove(pawn.RemovingCombatMove))
        {
            ReleaseTorso();
            return;
        }
        if (traversal?.IsGrappling == true && !grapple && !railWindup && !acceptedRailGrapnel)
        {
            ReleaseTorso();
            return;
        }

        bool isHanging = traversal != null && (traversal.IsHangingFromGarg() || traversal.GoingToHangFromVantagePoint || traversal.ClimbingBackToVantagePoint);
        bool isRailing = controller is RPlayerController rpc && rpc.IsRailingMode();
        bool isPerched = controller is RPlayerController ppc && ppc.CurrentHidePoint != null && !isHanging;
        bool isCrouched = pawn.bIsCrouched || (controller is RPlayerController cpc && cpc.bForceCrouch);
        bool manualLadder = ManualLadder.ControlsPawn(pawn);
        if (railGrapnel && !railWindup)
        {
            _railTorsoWasActive = _railTorsoReleasePending = false;
            _railReleasePole = Quaternion.Identity;
            ReleaseRailPelvis();
        }
        bool lowPose = !manualLadder && (railWindup || (!railGrapnel && (isCrouched || isPerched || isRailing)));
        if (_railTorsoWasActive && !isRailing && !railWindup)
        {
            _railTorsoWasActive = false;
            if (!lowPose && _torsoAppliedStrength > 0f)
            {
                _railTorsoReleasePending = true;
                _grappleTorsoReleaseAt = testNow;
                _grappleTorsoBlendAt = 0;
            }
        }
        if (lowPose && _railTorsoReleasePending)
        {
            _railTorsoReleasePending = false;
            _grappleTorsoReleaseAt = _grappleTorsoBlendAt = 0;
        }
        bool blockedPhysics = lowPose
            ? (pawn.Physics is Actor.EPhysics.PHYS_Driving or Actor.EPhysics.PHYS_Ladder or Actor.EPhysics.PHYS_Shimmying ||
               pawn.CombatMove != null)
            : (pawn.Physics is not (Actor.EPhysics.PHYS_Walking or Actor.EPhysics.PHYS_Falling) &&
               !(pawn.Physics == Actor.EPhysics.PHYS_Flying && MotionCombat.IsAerialVaulting));
        var torsoMove = pawn.CurrentSpecialMove;
        if (_railSwingPawn != pawn.Ptr)
        {
            _railSwingPawn = pawn.Ptr;
            _railSwingMove = 0;
            _railSwingStartedAt = _railSwingLandingAt = _lastRailTorsoAt = 0;
            _railSwingLandingTorsoStarted = false;
        }
        if (torsoMove is RSpecialMoveInstance_SwingToVantagePoint { IsValid: true } swing)
        {
            if (_railSwingMove != swing.Ptr)
            {
                _railSwingMove = swing.Ptr;
                _railSwingStartedAt = _lastRailTorsoAt != 0 && testNow - _lastRailTorsoAt < 900 ? testNow : 0;
                _railSwingLandingAt = 0;
                _railSwingLandingTorsoStarted = false;
            }
            if (_railSwingLandingAt == 0 && traversal != null && RoomscaleScript.IsReturningFromGrapple(traversal))
            {
                var land = swing.LandTransition;
                if (land.Id != RAnimNode_Pose.GetNullTransitionId().Id &&
                    traversal.IsInTransition(land, RAnimUtil.EFuzziness.FUZZ_Fuzzy))
                    _railSwingLandingAt = testNow;
            }
        }
        else if (torsoMove != null || _railSwingLandingAt == 0 || testNow - _railSwingLandingAt >= RailSwingLandingMs)
        {
            _railSwingMove = 0;
            _railSwingStartedAt = _railSwingLandingAt = 0;
            _railSwingLandingTorsoStarted = false;
        }
        bool freeFallTorso = traversal != null && IsFreeFall(traversal, torsoMove);
        if (!grapple && !railGrapnel && !freeFallTorso && torsoMove is not RSpecialMoveInstance_Land &&
            ((!GadgetPoseOverride.KeepIkActive && ((!manualLadder && blockedPhysics) || torsoMove != null)) ||
            (GadgetPoseOverride.KeepIkActive && torsoMove != null &&
                !GadgetPoseOverride.IsGadgetSpecialMove(torsoMove))))
        {
            if (torsoMove is RSpecialMoveInstance_SwingToVantagePoint)
            {
                // Fade the last applied correction into the native takeoff.
                // After the first few frames the swing owns the whole pose.
                if (_railSwingStartedAt != 0 && testNow - _railSwingStartedAt < RailSwingTorsoReleaseMs)
                    FadeOutTorso(torso, testNow);
                else
                    ReleaseTorso();
                return;
            }
            if (HoldTorsoWhileRailExitSettles(torso, testNow)) return;
            ReleaseTorso();
            return;
        }

        int tick = mesh.TickTag;
        // Diagnostic only. Keep the camera anchor and arm targets running in both samples.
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
                    _torsoTrace.AppendLine("ms,tick,controlTick,heading,meshQuatZ,meshQuatW,pelvisX,pelvisY,pelvisZ,spineX,spineY,spineZ,chestX,chestY,chestZ,targetX,targetY,targetZ,oldX,oldY,oldZ,oldYaw,newX,newY,newZ,newYaw,poseHeading,torsoHeading,speed,footPlant,pelvisShiftX,pelvisShiftY,pelvisShiftZ,headHeight,stickNeutral,legCrouch,feetPlanted");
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
        // During crouch, gargoyle perches, and railing balance, raise Batman's
        // hunched upper body toward upright while leaving pelvis and knees crouched.
        if (lowPose && (!grapple || railWindup))
        {
            string poseTag = $"crouch={isCrouched} perch={isPerched}({(controller as RPlayerController)?.CurrentHidePoint?.GetType().Name ?? "none"}) rail={isRailing} phys={pawn.Physics}";
            if (poseTag != _lastLowPoseLog)
            {
                _lastLowPoseLog = poseTag;
                BmSDK.Framework.Debug.Log("AKVR crouch torso pose: " + poseTag);
            }
            bool freshPose = _torsoPoseTick != tick;
            bool sourceRailPose = isRailing || railWindup;
            if (freshPose && isRailing && !_railSwingLandingTorsoStarted && _railSwingLandingAt != 0 &&
                testNow - _railSwingLandingAt < RailSwingLandingMs &&
                (torsoMove == null || torsoMove.Ptr == _railSwingMove) &&
                _readFirstPersonLevel?.Invoke() == 1)
            {
                // Enter the destination rail setup at zero correction and let
                // its existing crouch blend bring in the current headset yaw.
                _railSwingLandingTorsoStarted = true;
                _crouchTorsoBlend = 0f;
                _torsoBlendAt = testNow;
                _perchTorsoFacing = _perchTorsoSmoothYaw = _lastLowPoseControlYaw = null;
                _grappleTorsoReleaseAt = _grappleTorsoBlendAt = 0;
            }
            ApplyCrouchTorsoRaise(pawn, mesh, torso, testNow, tick, sourceRailPose, isPerched);
            if (freshPose && _torsoPoseTick == tick)
            {
                _railTorsoWasActive = sourceRailPose && _torsoAppliedStrength > 0f;
                if (_railTorsoWasActive) _lastRailTorsoAt = testNow;
                BlendGrappleTorsoRelease(mesh, torso, testNow, false);
            }
            return;
        }
        _lastLowPoseLog = null;
        if (!_railTorsoReleasePending) ReleaseRailPelvis();
        _perchTorsoFacing = null;
        _perchTorsoSmoothYaw = null;
        _lastLowPoseControlYaw = null;
        _crouchTorsoBlend = 0f;
        if (_readTorsoAnchor(mesh.Ptr, out var target, out float heading) != 1)
        {
            if (HoldTorsoWhileRailExitSettles(torso, testNow)) return;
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
        if (!manualLadder && pawn is RPawnPlayer dodgePawn && BatmanGestureAnimation.ClaimsTorso(dodgePawn, out float dodgeWeight))
        {
            // Yield spine translation & rotation smoothly to BatmanGestureAnimation during stick-dodge
            // so TickTorso never re-solves against gesture-rotated SpaceBases (eliminates chest jigger).
            float holdStrength = _torsoAppliedStrength > 0f ? Math.Clamp(1f - dodgeWeight, 0f, 1f) : 0f;
            torso.BoneTranslation = _torsoShift * holdStrength;
            torso.StrengthTarget = holdStrength;
            torso.ControlStrength = holdStrength;
            _torsoAppliedStrength = holdStrength;
            _torsoBlend = holdStrength;
            _torsoBlendAt = testNow;
            _locomotionUpperBodyWeight = 0f;
            ApplyPelvis(Vector3.Zero, 0f);
            _pelvisShift = Vector3.Zero;
            _torsoPoseTick = tick;
            return;
        }
        var poses = mesh.SpaceBases;
        var component = mesh.LocalToWorldBoneAtom;
        if (poses.Stride != 32 || !_rig.Fits(poses.Count) || poses.Count > poses.Capacity ||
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
        bool keepIkHold = grapple || manualLadder || GadgetPoseOverride.KeepIkBodyHold || MotionCombat.IsStabilizingBody || MotionCombat.IsAerialVaulting;
        bool walking = pawn.Physics == Actor.EPhysics.PHYS_Walking;
        bool falling = pawn.Physics == Actor.EPhysics.PHYS_Falling;
        bool shallowDrop = freeFallTorso && pawn.Velocity.Z is <= 0f and >= -250f;
        // Use the live anchor heading directly while grounded/falling/vaulting, and always
        // keep the first-person torso aligned with the headset's facing direction (within
        // +-35 deg natural neck range, or locked directly while stabilizing after a vault)
        // so the body can never rotate around to face the camera!
        float torsoHeading = (keepIkHold || walking || falling || shallowDrop) ? heading : poseHeading;
        if (_readHeadHeading != null && _readHeadHeading(out float liveHeadDeg) == 1 && float.IsFinite(liveHeadDeg))
        {
            float headRad = liveHeadDeg * (MathF.PI / 180f);
            float diff = MathF.IEEERemainder(torsoHeading - headRad, 2f * MathF.PI);
            float maxLag = MotionCombat.IsStabilizingBody ? 0f : (35f * MathF.PI / 180f);
            if (MathF.Abs(diff) > maxLag)
                torsoHeading = headRad + MathF.CopySign(maxLag, diff);
        }
        Quaternion headingDelta = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, torsoHeading - heading);
        target = pawnOrigin + Vector3.Transform(target - pawnOrigin, headingDelta);
        Quaternion inverse = Quaternion.Conjugate(rotation);
        Quaternion bodyHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, torsoHeading);
        Quaternion effectiveRotation = _torsoAppliedStrength >= 0.999f
            ? _torsoRotation
            : Quaternion.Slerp(Quaternion.Identity, _torsoRotation, _torsoAppliedStrength);
        Quaternion railPelvisRotation = _railTorsoReleasePending && _railPelvisActive
            ? Quaternion.Slerp(Quaternion.Identity, _pelvisRotation, _pelvisAppliedStrength)
            : Quaternion.Identity;
        Quaternion effectiveBodyRotation = railPelvisRotation == Quaternion.Identity
            ? effectiveRotation : effectiveRotation * railPelvisRotation;
        Quaternion undoRotation = Quaternion.Conjugate(effectiveBodyRotation);
        Quaternion rawSpine = undoRotation * spineRotation;
        Vector3 appliedShift = _torsoShift * _torsoAppliedStrength;
        Vector3 sampledSpinePosition = poses[_torsoSpineIndex].Translation;
        Vector3 spine = sampledSpinePosition - appliedShift - _pelvisShift;
        Vector3 rawPelvis = poses[_rig.Pelvis].Translation;
        if (_climbCarry)
        {
            // Undo last frame's pelvis carry: rotation about the raw pelvis, then its translation.
            Vector3 carried = _climbCarryTranslation * _torsoAppliedStrength;
            rawPelvis -= carried;
            spine = rawPelvis + Vector3.Transform(sampledSpinePosition - rawPelvis - carried, undoRotation);
        }
        Vector3 removedRailShift = default;
        if (railPelvisRotation != Quaternion.Identity)
        {
            // The rail pelvis rotates about the hip, while the walking solver
            // applies rotation at the spine. Carry the difference in origins.
            Vector3 pelvis = poses[_rig.Pelvis].Translation;
            Vector3 unrotatedSpine = pelvis + Vector3.Transform(spine - pelvis, Quaternion.Conjugate(railPelvisRotation));
            removedRailShift = spine - unrotatedSpine;
            spine = unrotatedSpine;
        }
        Vector3 chestFromSpine = Vector3.Transform(
            poses[_chestSpineIndex].Translation - sampledSpinePosition, undoRotation);
        Vector3 worldChest = component.Translation + Vector3.Transform((spine + chestFromSpine) * component.Scale, rotation);
        if (!IsFinite(worldChest))
        {
            ReleaseTorso();
            return;
        }

        float sampledChestHeight = WorldPosition(poses[_chestSpineIndex], component, rotation).Z;
        if (!manualLadder && walking && !pawn.bIsCrouched && !grapple && pawn.CurrentSpecialMove == null)
        {
            _ladderChestMesh = mesh.Ptr;
            _ladderStandingChest = sampledChestHeight - component.Translation.Z;
        }
        if (_standingSpine == null && !grapple && pawn.Physics == Actor.EPhysics.PHYS_Walking &&
            velocity.LengthSquared() < 100f)
        {
            Quaternion inverseHeading = Quaternion.Conjugate(bodyHeading);
            _standingSpine = Quaternion.Normalize(inverseHeading * rotation * rawSpine);
            _standingChestOffset = Vector3.Transform(worldChest - target, inverseHeading);
            for (int side = 0; side < 2; side++)
            {
                Vector3 previous = _armBindings[side]?.ClavicleShift ?? default;
                Vector3 upperArm = poses[_rig.Upper[side]].Translation - previous;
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
        float targetWeight = (walking || shallowDrop) && float.IsFinite(horizontalSpeed)
            ? Math.Clamp((horizontalSpeed - 10f) / 90f, 0f, 1f) : 0f;
        float elapsed = _footPlantAt == 0 ? 0f : (testNow - _footPlantAt) * .001f;
        // Ease upper-body tilt & shoulder stabilization down smoothly over ~220ms when stopping
        // from locomotion so the hands never visibly jump at stop-stride.
        float decay = MathF.Exp(-Math.Clamp(elapsed, 0f, .05f) / .22f);
        float locomotionWeight = walking || shallowDrop
            ? targetWeight + MathF.Max(0f, _locomotionUpperBodyWeight - targetWeight) * decay : 0f;
        if (locomotionWeight < .001f) locomotionWeight = 0f;
        if (keepIkHold || (freeFallTorso && !shallowDrop))
        {
            applied = Quaternion.Normalize(difference);
            rotator = QuantizeTorsoRotation(ref applied);
        }
        else if (locomotionWeight > 0f)
        {
            applied = CounterLocomotionTilt(difference, applied, locomotionWeight);
            rotator = QuantizeTorsoRotation(ref applied);
        }
        Vector3 lean = default;
        Vector3 hips = default;
        float headHeight = float.NaN;
        const int NeutralStick = 2;
        bool neutral = _readMovementState == null || _readMovementState(out _, out _) == NeutralStick;
        float speedSquared = velocity.LengthSquared();
        _footPlantAt = testNow;
        if (!grapple && pawn.Physics == Actor.EPhysics.PHYS_Walking &&
            _readTorsoLean?.Invoke(out var trackedLean) == 1 && IsFinite(trackedLean) && float.IsFinite(speedSquared))
        {
            const float maxPlanarLean = 30f;
            lean = new Vector3(trackedLean.X, trackedLean.Y, 0f);
            lean *= maxPlanarLean / MathF.Max(lean.Length(), maxPlanarLean);
            headHeight = trackedLean.Z;
            // Capture ankles only after the stride settles. Forward/side lean
            // and looking down alone never plant them; rearward hip support
            // uses the same settled/neutral gate as physical crouching.
            _legCrouch = WantsLegCrouch(headHeight, _legCrouch);
            bool upright=!_legCrouch && _crouchDrop<=.1f;
            Vector3 backwardTarget=upright && neutral && speedSquared<=25f
                ? TorsoLeanPolicy.BackwardHipShift(lean,torsoHeading) : Vector3.Zero;
            _backwardHipShift=TorsoLeanPolicy.StepHipShift(_backwardHipShift,backwardTarget,elapsed);
            _footPlantWeight = StepFootPlant(_footPlantWeight, ref _feetSettledSince, testNow, elapsed, speedSquared,
                neutral, _legCrouch || _crouchDrop > 0f || backwardTarget!=Vector3.Zero, out bool settled);
            _crouchDrop = StepCrouchDrop(_crouchDrop, headHeight, _legCrouch && settled, elapsed);
            if ((_crouchDrop > 0f || _backwardHipShift!=Vector3.Zero) && _footPlantWeight > 0f && (_feetPlanted || settled))
                hips = PlanPelvis(poses, lean, _crouchDrop, _verifiedTree!,upright?_backwardHipShift:Vector3.Zero) * _footPlantWeight;
            float torsoLength = MathF.Max(20f, chestFromSpine.Length() * component.Scale);
            rotator = TorsoLeanRotation(lean, inverse, torsoLength, rotator, ref applied);
        }
        else
        {
            _legCrouch = false;
            _crouchDrop = 0f;
            _feetSettledSince = null;
            _footPlantWeight = 0f;
            _backwardHipShift = default;
        }
        if ((grapple || freeFallTorso) && _readTorsoLean?.Invoke(out var airborneLean) == 1 && IsFinite(airborneLean))
        {
            lean = new Vector3(airborneLean.X, airborneLean.Y, 0f);
            lean *= 30f / MathF.Max(30f, lean.Length());
            float torsoLength = MathF.Max(20f, chestFromSpine.Length() * component.Scale);
            rotator = TorsoLeanRotation(lean, inverse, torsoLength, rotator, ref applied);
        }
        if (manualLadder && _ladderChestMesh == mesh.Ptr &&
            _registeredPelvis is { IsValid: true } && _registeredFeet[0] is { IsValid: true } &&
            _registeredFeet[1] is { IsValid: true })
        {
            // Recover the standing mesh-relative chest height through the
            // pelvis, whose translation reaches the torso and both shoulders.
            // worldChest already excludes the previous torso and pelvis shifts.
            float nativeChest = worldChest.Z - component.Translation.Z;
            hips.Z = Math.Clamp(_ladderStandingChest - nativeChest, 0f, 110f);
            if (hips.Z > 10f && testNow >= _nextLadderPelvisLog)
            {
                _nextLadderPelvisLog = testNow + 500;
                BmSDK.Framework.Debug.Log($"AKVR ladder pelvis: standing={_ladderStandingChest:F1} native={nativeChest:F1} lift={hips.Z:F1}");
            }
        }
        if (manualLadder)
        {
            Vector3 support = default;
            int heldHands = 0;
            for (int side = 0; side < 2; side++)
            {
                if (_armBindings[side] is not { } arm || !_manualLadder.TryGetHeldWrist(side, out var heldWrist))
                    continue;
                Vector3 shoulder = WorldPosition(poses[_rig.Upper[side]], component, rotation) -
                    Vector3.Transform(arm.ClavicleShift * component.Scale, rotation) - _ladderShoulderSupport;
                support += LadderGripMotion.ShoulderSupport(heldWrist - shoulder, arm.MaxReach);
                heldHands++;
            }
            // Move the torso into the reach so the clavicle can stay close
            // to its socket. This is skeletal only and never moves the pawn.
            float response = 1f - MathF.Exp(-Math.Clamp(elapsed, 0f, .05f) / .055f);
            _ladderShoulderSupport = Vector3.Lerp(_ladderShoulderSupport, support / Math.Max(1, heldHands), response);
            lean += _ladderShoulderSupport;
            Vector3 outward = _manualLadder.LadderOutward;
            if (_readTorsoLean?.Invoke(out var liveLean) == 1 && IsFinite(liveLean))
            {
                Vector3 planar = new(liveLean.X, liveLean.Y, 0f);
                planar *= 32f / MathF.Max(32f, planar.Length());
                lean += planar;
                rotator = TorsoLeanRotation(planar, inverse, MathF.Max(20f, chestFromSpine.Length() * component.Scale),
                    rotator, ref applied);
            }
            // Keep the chest below the eye. Yield the rearward clearance
            // when a held hand needs reach, so it does not cancel torso support.
            float room = 1f - Math.Clamp(support.Length() / 14f, 0f, 1f);
            lean += outward * (10f * room);
            lean.Z = -8f - 2f * room;
        }
        else
        {
            _ladderShoulderSupport = default;
            lean.Z = hips.Z;
        }
        float footWeight = _footPlantWeight * (_backwardHipShift!=Vector3.Zero && _crouchDrop<=.1f ? 1f : SmoothCrouchWeight(_crouchDrop / 7f));
        if (!manualLadder && pawn is RPawnPlayer gesturePawn && BatmanGestureAnimation.ClaimsLegs(gesturePawn))
        {
            hips = Vector3.Zero;
            footWeight = 0f;
            lean.Z = 0f;
        }
        Vector3 pelvisShift = Vector3.Transform(hips, inverse) / component.Scale;
        Vector3 predictedChest = spine + appliedShift + pelvisShift + Vector3.Transform(chestFromSpine, applied);
        Vector3 desiredChest = target + Vector3.Transform(_standingChestOffset, bodyHeading) + lean;
        {
            // Keep desiredChest.Z in component.Translation's exact current frame using mesh.Translation.Z
            // (never a stale world-space offset that snaps on stop!).
            float meshOffsetZ = mesh.Translation.Z * component.Scale;
            if (float.IsFinite(meshOffsetZ))
            {
                float pawnMeshDeltaZ = (pawnOrigin.Z + meshOffsetZ) - component.Translation.Z;
                if (float.IsFinite(pawnMeshDeltaZ) && MathF.Abs(pawnMeshDeltaZ) <= 60f)
                    desiredChest.Z -= pawnMeshDeltaZ;
            }
        }
        Vector3 delta;
        if (MotionCombat.IsAerialVaulting || GroundTakedownController.IsApproaching)
        {
            // During Aerial Vault hover and high-speed dive punch, MotionCombat owns root motion and camera.cpp
            // anchors directly to rendered mesh origin (org). Suppressing world-space spine translation stops
            // 1-tick pawn-vs-mesh lag from shaking the torso mid-air or pushing the chest +30cm into the camera.
            delta = Vector3.Zero;
        }
        else
        {
            delta = desiredChest - (component.Translation + Vector3.Transform(predictedChest * component.Scale, rotation));
            float invalidShift = grapple ? 180f : 100f;
            if (!IsFinite(delta) || delta.LengthSquared() > invalidShift * invalidShift)
            {
                ReleaseTorso();
                return;
            }
            // During steady turns the sampled chest moved about twice as far as
            // the previous translation changed. Keep 0.5x gain on horizontal X/Y
            // to avoid turn oscillation, while using 0.80x gain on vertical Z so
            // walking strides do not bob the shoulders and forearms up and down.
            Vector3 prevWorldShift = Vector3.Transform(appliedShift * component.Scale, rotation);
            delta = new Vector3(
                prevWorldShift.X + 0.5f * delta.X,
                prevWorldShift.Y + 0.5f * delta.Y,
                prevWorldShift.Z + 0.80f * delta.Z);
            float maxShift = grapple ? 65f : 30f;
            float horizontalDistance = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
            if (horizontalDistance > maxShift)
            {
                delta.X *= maxShift / horizontalDistance;
                delta.Y *= maxShift / horizontalDistance;
            }
            delta.Z = Math.Clamp(delta.Z, -maxShift, maxShift);
        }
        Vector3 shift = Vector3.Transform(delta, inverse) / component.Scale;
        if (_torsoTraceWaitForStanding)
        {
            _torsoTraceUntil = testNow + 8000;
            _torsoTraceWaitForStanding = false;
            BmSDK.Framework.Debug.Log($"AKVR torso crouch trace standing correction resumed at mesh tick {tick}");
        }
        if (_torsoTrace != null && testNow < _torsoTraceUntil)
        {
            Vector3 pelvis = poses[_rig.Pelvis].Translation;
            Vector3 sampledSpine = poses[_torsoSpineIndex].Translation;
            Vector3 sampledChest = poses[_chestSpineIndex].Translation;
            _torsoTrace.AppendLine(FormattableString.Invariant(
                $"{testNow},{tick},{torso.ControlTickTag},{heading:R},{rotation.Z:R},{rotation.W:R},{pelvis.X:R},{pelvis.Y:R},{pelvis.Z:R},{sampledSpine.X:R},{sampledSpine.Y:R},{sampledSpine.Z:R},{sampledChest.X:R},{sampledChest.Y:R},{sampledChest.Z:R},{target.X:R},{target.Y:R},{target.Z:R},{_torsoShift.X:R},{_torsoShift.Y:R},{_torsoShift.Z:R},{_torsoYaw:R},{shift.X:R},{shift.Y:R},{shift.Z:R},{yaw:R},{poseHeading:R},{torsoHeading:R},{MathF.Sqrt(speedSquared):R},{footWeight:R},{pelvisShift.X:R},{pelvisShift.Y:R},{pelvisShift.Z:R},{headHeight:R},{(neutral ? 1 : 0)},{(_legCrouch ? 1 : 0)},{(_feetPlanted ? 1 : 0)}"));
        }
        if (_railTorsoReleasePending)
        {
            // Switch controllers only after a valid standing solve. The first
            // blend frame reproduces the last rail pelvis and torso together.
            _grappleTorsoWorldCorrection = rotation * effectiveBodyRotation * inverse;
            _grappleTorsoWorldShift = Vector3.Transform(appliedShift + removedRailShift - pelvisShift, rotation);
            _grappleTorsoHasPose = true;
            _railTorsoReleasePending = false;
            _railReleasePole = _railPelvisActive ? _pelvisRotation : Quaternion.Identity;
            ReleaseRailPelvis();
        }
        ApplyPelvis(pelvisShift, footWeight);
        _pelvisShift = pelvisShift;
        _torsoShift = shift;
        _torsoRotation = applied;
        _torsoYaw = yaw;
        float blendDt = _torsoBlendAt == 0 ? 0.016f : Math.Clamp((testNow - _torsoBlendAt) * 0.001f, 0f, 0.05f);
        _torsoBlendAt = testNow;
        _torsoBlend = MathF.Min(1f, _torsoBlend + blendDt / 0.12f);
        float torsoStrength = SmoothCrouchWeight(_torsoBlend);
        if (climbCarry && _registeredPelvis is { IsValid: true } carryPelvis)
        {
            // Same spine result as the spine control, expressed at the pelvis:
            // rotate about the raw pelvis, then translate so the spine lands on spine + shift.
            _climbCarryTranslation = spine + shift - rawPelvis - Vector3.Transform(spine - rawPelvis, applied);
            carryPelvis.BoneTranslation = _climbCarryTranslation;
            carryPelvis.BoneRotation = rotator;
            carryPelvis.StrengthTarget = torsoStrength;
            carryPelvis.ControlStrength = torsoStrength;
            _climbCarry = true;
            torso.BoneTranslation = default;
            torso.BoneRotation = default;
            torso.StrengthTarget = 0f;
            torso.ControlStrength = 0f;
        }
        else
        {
            torso.BoneTranslation = _torsoShift;
            torso.BoneRotation = rotator;
            torso.StrengthTarget = torsoStrength;
            torso.ControlStrength = torsoStrength;
        }
        _torsoAppliedStrength = torsoStrength;
        _sampledChestHeight = sampledChestHeight;
        _locomotionUpperBodyWeight = locomotionWeight;
        _torsoPoseTick = tick;
        BlendGrappleTorsoRelease(mesh, torso, testNow, grapple);
    }

    private bool HoldTorsoWhileRailExitSettles(SkelControlSingleBone torso, long now)
    {
        if (_grappleTorsoReleaseAt == 0) return false;
        // Start the blend when the next solver actually produces a pose.
        if (now - _grappleTorsoReleaseAt >= 400) FadeOutTorso(torso, now);
        return true;
    }

    private void BlendGrappleTorsoRelease(SkeletalMeshComponent mesh, SkelControlSingleBone torso, long now, bool grapple)
    {
        if (grapple)
        {
            if (!TryReadPose(mesh.LocalToWorldBoneAtom, out var componentRotation)) return;
            Quaternion effective = Quaternion.Slerp(Quaternion.Identity, _torsoRotation, _torsoAppliedStrength);
            _grappleTorsoWorldCorrection = componentRotation * effective * Quaternion.Conjugate(componentRotation);
            _grappleTorsoWorldShift = Vector3.Transform(_torsoShift * _torsoAppliedStrength, componentRotation);
            _grappleTorsoHasPose = true;
            return;
        }
        if (_grappleTorsoReleaseAt == 0 || !TryReadPose(mesh.LocalToWorldBoneAtom, out var component)) return;

        long dt = _grappleTorsoBlendAt == 0 ? 0 : Math.Clamp(now - _grappleTorsoBlendAt, 0, 40);
        _grappleTorsoBlendAt = now;
        Quaternion inverse = Quaternion.Conjugate(component);
        Quaternion previous = inverse * _grappleTorsoWorldCorrection * component;
        Quaternion target = Quaternion.Slerp(Quaternion.Identity, _torsoRotation, _torsoAppliedStrength);
        Vector3 previousShift = Vector3.Transform(_grappleTorsoWorldShift, inverse);
        Vector3 targetShift = _torsoShift * _torsoAppliedStrength;
        // Advance from the last applied correction on each fresh mesh pose.
        // A late walking sample cannot skip the end of the transition.
        float weight = 1f - MathF.Exp(-dt / 76f);
        _torsoRotation = Quaternion.Normalize(Quaternion.Slerp(previous, target, weight));
        _torsoShift = Vector3.Lerp(previousShift, targetShift, weight);
        _railReleasePole = Quaternion.Slerp(_railReleasePole, Quaternion.Identity, weight);
        if (dt > 0 && Vector3.DistanceSquared(_torsoShift, targetShift) < .25f * .25f &&
            MathF.Abs(Quaternion.Dot(_torsoRotation, target)) > .99999f && MathF.Abs(_railReleasePole.W) > .99999f)
        {
            _grappleTorsoReleaseAt = _grappleTorsoBlendAt = 0;
            _grappleTorsoHasPose = false;
            _torsoRotation = target;
            _torsoShift = targetShift;
            _railReleasePole = Quaternion.Identity;
        }
        torso.BoneRotation = QuantizeTorsoRotation(ref _torsoRotation);
        torso.BoneTranslation = _torsoShift;
        torso.ControlStrength = torso.StrengthTarget = _torsoAppliedStrength = 1f;
        _grappleTorsoWorldCorrection = component * _torsoRotation * inverse;
        _grappleTorsoWorldShift = Vector3.Transform(_torsoShift, component);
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
        _handContact.ResetHand(side);
        _worldPropGrab.Release(side);
        _characterContact.Release(side);
        var binding = _armBindings[side];
        if (binding != null && _stopTraceArmed)
            _stopArmRelease[side] = reason;
        bool nativeFade = _nativeArmFadeStarted[side] != 0;
        _nativeArmFadeStarted[side] = 0;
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
        if (limb.ControlStrength == 1f || nativeFade)
            limb.ControlStrength = 0f;
        if (limb.StrengthTarget == 1f || nativeFade)
            limb.StrengthTarget = 0f;
        if (EffectorMatches(binding))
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

    private void FadeArmToNativePose(int side, SkeletalMeshComponent mesh, AnimTree tree,
        GameObject.FBoneAtom component, Quaternion rotation, long now, string reason, float fadeMs = 120f)
    {
        var binding = _armBindings[side];
        if (binding == null) return;
        var limb = binding.Limb;
        if (!limb.IsValid || limb.Outer != tree || !EffectorMatches(binding) ||
            limb.JointTargetLocation != binding.LastPole)
        {
            ReleaseArm(side, "native arm binding changed");
            return;
        }
        if (_nativeArmFadeStarted[side] == 0) _nativeArmFadeStarted[side] = now;
        float t = Math.Clamp((now - _nativeArmFadeStarted[side]) / MathF.Max(1f, fadeMs), 0f, 1f);
        if (t >= 1f)
        {
            ReleaseArm(side, reason);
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

    private void ReleaseArms(string reason, bool waitForLadderRig = false)
    {
        if (!waitForLadderRig || !_manualLadder.CanWaitForRig(Environment.TickCount64))
            _manualLadder.Cancel();
        _ladderLegs.Unbind();
        Array.Clear(_ladderMenuGrips);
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
            if (vehicle?.Driver is { IsValid: true } driver && _readBattleSwitchGrip != null)
            {
                Span<Vector3> positions = stackalloc Vector3[2];
                Span<float> scales = stackalloc float[2];
                Span<bool> valid = stackalloc bool[2];
                uint generation = 0;
                var location = vehicle.Location;
                var chassis = vehicle.Rotation;
                for (uint side = 0; side < 2; side++)
                {
                    valid[(int)side] = _readBattleSwitchGrip(side, driver.Ptr, vehicle.Ptr,
                        location.X, location.Y, location.Z, chassis.Pitch, chassis.Yaw, chassis.Roll, out var grip) == 1;
                    positions[(int)side] = grip.Position;
                    scales[(int)side] = grip.UnitsPerMeter;
                    if (valid[(int)side]) generation = grip.Generation;
                }
                _batmobileHandles.UpdateBattleSwitch(controller, vehicle, positions, valid, scales, generation);
            }
            ReleaseArms("exterior Battle Mode");
            _armVehicle = 0;
            return;
        }
        bool seated = vehicle?.IsValid == true && _readCockpitGrip != null &&
            !vehicle.bRemoteDrive && (_batmobileHandles.UsesCockpitBattle(vehicle.Ptr, vehicle.Driver?.Ptr ?? 0) ||
                (!vehicle.ArmouredMode && !vehicle.bBattleModeControlled &&
                 !controller.bAimingBatmobile && !controller.bShowingBatmobileAim));
        nint vehicleId = seated ? vehicle!.Ptr : 0;
        if (_armVehicle != vehicleId)
        {
            ReleaseArms("arm reference changed");
            _armVehicle = vehicleId;
        }
        var pawn = (seated ? vehicle!.Driver : controller.Pawn) as RPawnPlayerAnim;
        var traversal = pawn as RPawnPlayer;
        if (!seated && traversal is { IsValid: true } && RoomscaleScript.IsFollowingLanding(traversal))
        {
            ReleaseArms("native landing recovery");
            return;
        }
        if (!seated && traversal is { IsValid: true } && EnemyGrabHandler.IsPlayerGrabbed)
        {
            ReleaseArms("enemy grab native animation");
            return;
        }
        bool ladderIk = !seated && _readLadderGrip != null && pawn is { IsValid: true } &&
            pawn is BmSDK.BmGame.RPawnPlayer ladderPawn &&
            (_manualLadder.OwnsHold(controller, ladderPawn) || ManualLadder.IsHanging(controller, ladderPawn));
        bool nativeCrouch = !seated && pawn is { IsValid: true } && HandFingerRig.IsFreeCrouch(controller, pawn);
        int grapplePhase = !seated && pawn is { IsValid: true } ? _readGrappleArmPhase?.Invoke(pawn.Ptr) ?? 0 : 0;
        bool grapplePull = grapplePhase == 1 || (grapplePhase == 0 && !seated && traversal is { IsValid: true } &&
            (traversal.IsGrappling || traversal.CurrentSpecialMove is RSpecialMoveInstance_FireGrapple or RSpecialMoveInstance_VantageGrapple) &&
            _readFirstPersonLevel?.Invoke() == 1);
        bool grappleLaunch = !seated && traversal is { IsValid: true } && HeadsetGaze.IsTrackedGrapnelLaunch(traversal);
        bool grappleMantle = !seated && traversal is { IsValid: true } &&
            _readFirstPersonLevel?.Invoke() == 1 && RoomscaleScript.IsGrappleMantle(traversal);
        bool grappleIk = grappleMantle || grappleLaunch || grapplePull || grapplePhase == 2 ||
            (!seated && pawn is { IsValid: true } && HeadsetGaze.TracksGrappleBody(pawn.Ptr));
        bool keepGadgetIk = !seated && traversal is { IsValid: true } && GadgetPoseOverride.KeepIkActive &&
            !traversal.IsGrappling && !traversal.bGliding && !traversal.GoingToHangFromVantagePoint &&
            !traversal.ClimbingBackToVantagePoint && !traversal.bClimbingToShimmy && !traversal.IsHangingFromGarg() &&
            (traversal.CurrentSpecialMove is not { } km || GadgetPoseOverride.IsGadgetSpecialMove(km));
        bool glideIk = !seated && traversal is { IsValid: true } && traversal.bGliding &&
            !traversal.IsLineLaunching && !controller.bInGlideKickPose;
        bool shortLanding = !seated && traversal?.CurrentSpecialMove is RSpecialMoveInstance_Land;
        bool railDeparture = !seated && traversal?.CurrentSpecialMove is RSpecialMoveInstance_DiveOverRailing &&
            traversal.Physics is Actor.EPhysics.PHYS_Walking or Actor.EPhysics.PHYS_Falling or Actor.EPhysics.PHYS_Flying;
        bool groundedGrappleArrival = !seated && traversal is { Physics: Actor.EPhysics.PHYS_Walking } &&
            traversal.CurrentSpecialMove is RSpecialMoveInstance_CatchLedge or
                RSpecialMoveInstance_JumpToPerchLedge or RSpecialMoveInstance_SwingToLedge;
        bool observedGrappleArrival = !seated && traversal != null && RoomscaleScript.IsReturningFromGrapple(traversal);
        // LandTransition can go false before the rail has taken over. Keep
        // the same binding through that gap once native landing has begun.
        var arrivalMove = traversal?.CurrentSpecialMove;
        bool swingLanding = !seated && traversal is { IsValid: true, bGliding: false } &&
            traversal.Ptr == _railSwingPawn && _railSwingLandingAt != 0 &&
            now - _railSwingLandingAt is >= 0 and < RailSwingLandingMs &&
            (arrivalMove is RSpecialMoveInstance_SwingToVantagePoint && arrivalMove.Ptr == _railSwingMove ||
             arrivalMove == null && controller is RPlayerController railController && railController.IsRailingMode());
        bool grappleArrival = grappleMantle || observedGrappleArrival || swingLanding || groundedGrappleArrival || grapplePhase == 2;
        bool trackedTraversal = shortLanding || railDeparture || groundedGrappleArrival || observedGrappleArrival || swingLanding;
        bool falling = !seated && !shortLanding && pawn is { IsValid: true } && pawn.Physics == Actor.EPhysics.PHYS_Falling;
        bool freeFallIk = falling && traversal != null && IsFreeFall(traversal, traversal.CurrentSpecialMove);
        bool inAir = falling || (!seated && pawn is { IsValid: true } && MotionCombat.IsAerialVaulting);
        // Only hold the 350ms post-air smoothing tail for true PHYS_Falling drops; an Aerial Vault lands
        // directly in PHYS_Walking with a -24cm landing crouch where 30ms arm lag feels like reprojection.
        if (falling) _airborneSmoothUntil = now + 350;
        else if (shortLanding || MotionCombat.IsAerialVaulting) _airborneSmoothUntil = 0;
        _airborneSmooth = inAir || (!seated && now < _airborneSmoothUntil);
        bool nativeDualTakedown = !seated && traversal is { IsValid: true } &&
            (DualTakedownGrab.IsNativeDualTakedownMove(traversal.CombatMove) ||
             DualTakedownGrab.IsNativeDualTakedownMove(traversal.RemovingCombatMove));
        if (pawn == null || !pawn.IsValid || pawn.Health <= 0 || controller.bCinematicMode ||
            // GADGETKEEPIK: per-gadget choice between keeping tracked IK arms (even during PHYS_Custom special moves)
            // or handing off to the native trigger animation.
            (!seated && !ladderIk && !grappleIk && !keepGadgetIk && !glideIk && !freeFallIk && !trackedTraversal && !EnemyGlideKick.Owns(pawn) && !MotionCombat.IsAerialVaulting && !nativeDualTakedown && ((!nativeCrouch && pawn.Physics != Actor.EPhysics.PHYS_Walking) ||
                pawn.CurrentSpecialMove != null)) ||
            pawn.Mesh is not { } mesh || !mesh.IsValid || !mesh.bEnableSkeletalMeshSkelControls ||
            mesh.Animations is not AnimTree tree || (pawn.Ptr != _verifiedPawn || tree != _verifiedTree || mesh != _verifiedMesh || mesh.SkeletalMesh != _verifiedAsset))
        {
            _batmobileHandles.ResetCockpitInputs();
            string reason = (_armBindings[0] != null || _armBindings[1] != null) &&
                pawn is { Health: > 0 } && pawn.Ptr == _verifiedPawn &&
                pawn.Mesh == _verifiedMesh && pawn.CurrentSpecialMove is { } move
                ? $"native traversal {move.GetType().Name}, physics={pawn.Physics}" : "player mesh unavailable";
            ReleaseArms(reason, waitForLadderRig: ladderIk &&
                pawn is { Health: > 0, CurrentSpecialMove: null } && !controller.bCinematicMode);
            if (logStatus) BmSDK.Framework.Debug.Log("AKVR arm IK waiting for a registered player mesh");
            return;
        }

        var poses = mesh.SpaceBases;
        var component = mesh.LocalToWorldBoneAtom;
        if (poses.Stride != 32 || !_rig.Fits(poses.Count) || poses.Count > poses.Capacity ||
            !TryReadPose(component, out var rotation))
        {
            _batmobileHandles.ResetCockpitInputs();
            ReleaseArms("mesh pose unavailable", waitForLadderRig: ladderIk);
            return;
        }

        Vector3 head = WorldPosition(poses[_rig.Head], component, rotation);
        if (!IsFinite(head))
        {
            _batmobileHandles.ResetCockpitInputs();
            ReleaseArms("head pose unavailable", waitForLadderRig: ladderIk);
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
        // Exact pawn position that component.Translation was built from (yaw-invariant & frame-exact!):
        // component.Translation == meshPawnPos + Rotate(component.Rotation, mesh.Translation * component.Scale).
        // Zero 1-frame velocity error during locomotion/falling, and zero snap when stopping!
        Vector3 meshPawnPos = pawnLocation;
        bool hasExactMeshPawnPos = false;
        if (!seated && TryReadPose(component, out var compRot))
        {
            Vector3 localMeshTrans = mesh.Translation * component.Scale;
            if (IsFinite(localMeshTrans))
            {
                Vector3 candidate = component.Translation - Vector3.Transform(localMeshTrans, compRot);
                if (IsFinite(candidate))
                {
                    meshPawnPos = candidate;
                    hasExactMeshPawnPos = true;
                }
            }
        }
        bool grappleTransit = grappleMantle || grappleLaunch || (grappleIk && grapplePhase != 2 && !grappleArrival);
        bool captureGrapple = (grappleIk || grappleArrival) && WorldIndicatorCapture.Sampling && now >= _nextGrappleSample;
        if (captureGrapple && traversal != null)
        {
            _nextGrappleSample = now + 25;
            var nativeMove = traversal.CurrentSpecialMove;
            nint movePtr = nativeMove?.Ptr ?? 0;
            if (movePtr != _lastGrappleTraceMove)
            {
                _lastGrappleTraceMove = movePtr;
                WorldIndicatorCapture.Record("grapple_move/" + (nativeMove?.GetPathName() ?? "none"),
                    traversal.Ptr, HeadsetGaze.GrapnelShot);
            }
            WorldIndicatorCapture.Record("grapple_phase", traversal.Ptr, HeadsetGaze.GrapnelShot,
                pawnLocation, traversal.Velocity, new Vector3(grapplePhase, (int)traversal.Physics, grappleArrival ? 1 : 0));
        }
        bool logViewSync = logStatus;
        bool ladderTuning = ladderIk && _manualLadder.IsHolding && _manualLadder.MenuOpen?.Invoke() == 1;
        bool dualHoldTuning = !seated && DualTakedownGrab.IsHoldingEnemy && _manualLadder.MenuOpen?.Invoke() == 1;
        for (uint side = 0; side < 2; side++)
        {
            if (((ladderTuning && _manualLadder.HasGrip((int)side)) || dualHoldTuning) && _ladderMenuGrips[side].CameraAnchored != 0)
            {
                // Overlay interaction can interrupt the camera's controller view.
                // Keep exercising the held arm solve as its palm trims change.
                grips[side] = _ladderMenuGrips[side];
                gripValid[(int)side] = componentTargets[(int)side] = true;
                continue;
            }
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
                // Rebase viewGrip into component.Translation's exact current world frame using the
                // yaw-invariant meshPawnPos so walking, turning, falling, and stopping have ZERO
                // 1-frame velocity lag or stop-snap!
                // The grapple pose can move the mesh independently of the pawn and camera.
                // Rebase the view-space grip only by pawn travel during the launch and pull.
                Vector3 meshCarry = hasExactMeshPawnPos && !ladderIk && !grappleIk
                    ? meshPawnPos - viewGrip.PawnLocation
                    : carry;
                // When walking onto a curb/step (<= 24 cm), LocomotionBob smooths the camera's
                // eye.Z over 65 ms instead of jumping immediately. Suppress meshCarry.Z on those
                // small walking steps so the arms stay aligned with the smoothed camera height.
                if (!grappleIk && pawn.Physics == Actor.EPhysics.PHYS_Walking && !_airborneSmooth && MathF.Abs(meshCarry.Z) <= 24f)
                    meshCarry.Z = 0f;
                grips[side] = viewGrip.Grip;
                if (ladderIk && side == 0)
                    _manualLadder.ObserveCamera(in viewGrip.Grip);
                grips[side].Position += meshCarry;
                float maxCarry = (glideIk || _airborneSmooth) ? 600f : (grappleIk || grappleArrival) ? 300f : 150f;
                gripValid[(int)side] = IsFinite(carry) && IsFinite(meshCarry) && carry.LengthSquared() <= maxCarry * maxCarry;
                if (logViewSync)
                {
                    BmSDK.Framework.Debug.Log($"AKVR arm view sync: side={side} pawnDelta={carry} meshCarry={meshCarry} accepted={gripValid[(int)side]}");
                    logViewSync = false;
                }
            }
            else
                gripValid[(int)side] = result == -1 && _readGrip(side, out grips[side]) == 1;
            if (!ladderTuning && !dualHoldTuning && gripValid[(int)side] && componentTargets[(int)side])
                _ladderMenuGrips[side] = grips[side];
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
        else _batmobileHandles.ResetCockpitInputs();
        uint ladderHands = 0;
        uint ladderRails = 0;
        if (!seated && _readLadderGrip != null && pawn is BmSDK.BmGame.RPawnPlayer climbingPawn)
        {
            _manualLadder.Update(controller, climbingPawn, _readLadderGrip, grips, gripValid, now);
            for (int side = 0; side < 2; side++)
            {
                if (!_manualLadder.HasGrip(side)) continue;
                ladderHands |= 1u << side;
                if (_manualLadder.IsRailGrip(side)) ladderRails |= 1u << side;
            }
        }
        _ladderLegs.Update(mesh, tree, ladderHands != 0 ? _manualLadder : null, poses, component, rotation, now);
        bool dodgeArms = !seated && pawn is RPawnPlayer dodgeArmPawn && BatmanGestureAnimation.ClaimsArms(dodgeArmPawn);
        if (dodgeArms || nativeDualTakedown) nativePose[0] = nativePose[1] = true;
        bool handPhysicsAllowed = !seated && !dodgeArms && !nativeDualTakedown && !ladderIk && !grappleIk && !keepGadgetIk && !GadgetPoseOverride.GadgetInUse() &&
            !DualTakedownGrab.IsHoldingEnemy &&
            pawn.Physics != Actor.EPhysics.PHYS_Falling && !MotionCombat.IsAerialVaulting &&
            pawn.CurrentSpecialMove == null && pawn.CombatMove == null && pawn.RemovingCombatMove == null &&
            traversal?.IsGrappling != true && traversal?.bGliding != true && traversal?.GoingToHangFromVantagePoint != true &&
            traversal?.ClimbingBackToVantagePoint != true && traversal?.bClimbingToShimmy != true && traversal?.IsHangingFromGarg() != true;
        if (handPhysicsAllowed)
        {
            _characterContact.RefreshCapsules(pawn);
            _handContact.SetCharacterCapsules(_characterContact.Capsules);
            _handContact.BeginFrame(pawn, _rig, poses, component, rotation, now);
        }
        else
        {
            _handContact.Reset();
            _worldPropGrab.ReleaseAll();
            _characterContact.ReleaseAll();
            _lastHandPhysicsTick = 0;
        }
        for (int side = 0; side < 2; side++)
        {
            if (nativePose[side])
            {
                FadeArmToNativePose(side, mesh, tree, component, rotation, now,
                    nativeDualTakedown ? "dual takedown animation" : dodgeArms ? "dodge gesture animation" : "Batmobile steering wheel",
                    nativeDualTakedown ? 140f : dodgeArms ? 80f : 120f);
                continue;
            }
            if (_nativeArmFadeStarted[side] != 0)
                ReleaseArm(side, "tracked grip regained during blend");
            var grip = grips[side];
            if (!gripValid[side] || !IsFinite(grip.Position) ||
                !float.IsFinite(grip.Rotation.LengthSquared()) || grip.Rotation.LengthSquared() < .98f || grip.Rotation.LengthSquared() > 1.02f)
            {
                if (_armBindings[side] is { } previous) previous.VisualFilter = default;
                // A late camera sample or a brief one-hand dropout can miss a
                // tick. Keep the target only within the same tracking generation.
                bool canHoldGrip = grappleIk || grappleArrival ||
                    ((pawn.Physics == Actor.EPhysics.PHYS_Walking || freeFallIk || glideIk || trackedTraversal) &&
                     controller.CurrentHidePoint == null && traversal?.IsGrappling != true && traversal?.IsLineLaunching != true &&
                     (traversal?.bGliding != true || glideIk) && pawn.CombatMove == null && pawn.RemovingCombatMove == null);
                if (viewUnavailable[side] && canHoldGrip &&
                    _armBindings[side] is { CameraAnchored: true, ComponentTargets: true } binding &&
                    binding.Tree == tree && now >= binding.LastTick &&
                    now - binding.LastTick <= (grappleTransit ? 90 : 45) &&
                    binding.Limb is { IsValid: true, ControlStrength: 1f, StrengthTarget: 1f } limb &&
                    limb.Outer == tree && EffectorMatches(binding) &&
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

            int upper = _rig.Upper[side];
            Vector3 shoulder = WorldPosition(poses[upper], component, rotation);
            Vector3 elbow = WorldPosition(poses[_rig.Elbow[side]], component, rotation);
            var wristPose = poses[_rig.Hand[side]];
            Vector3 wrist = WorldPosition(wristPose, component, rotation);
            if (!IsFinite(shoulder) || !IsFinite(elbow) || !IsFinite(wrist) || !TryReadPose(wristPose, out var wristRotation))
            {
                ReleaseArm(side, "arm pose unavailable");
                continue;
            }

            Vector3 clavicle = WorldPosition(poses[_rig.Clavicle[side]], component, rotation);
            UpdateArm(side, mesh, tree, poses, component, rotation, head, clavicle, shoulder, elbow, wrist,
                wristRotation, in grip, componentTargets[side], now, handPhysicsAllowed ? pawn : null,
                glideIk, grappleArrival, grappleTransit ? pawn.Ptr : 0, captureGrapple);
        }
        if (handPhysicsAllowed)
        {
            float dtPawn = _lastHandPhysicsTick > 0 ? Math.Clamp((now - _lastHandPhysicsTick) / 1000f, 0.004f, 0.05f) : 0.011f;
            Vector3 pawnVel = _lastHandPhysicsTick > 0 && Vector3.DistanceSquared(pawnLocation, _lastHandPhysicsPawnPos) < 100f * 100f
                ? (pawnLocation - _lastHandPhysicsPawnPos) / dtPawn
                : Vector3.Zero;
            _lastHandPhysicsPawnPos = pawnLocation;
            _lastHandPhysicsTick = now;

            var lh = _handContact.GetHandState(0);
            var rh = _handContact.GetHandState(1);
            Span<Vector3> handPositions = [lh.ConstrainedPos, rh.ConstrainedPos];
            Span<Quaternion> handRotations = [lh.ConstrainedRot, rh.ConstrainedRot];

            Vector3 pelvisWorld = WorldPosition(poses[_rig.Spine], component, rotation);
            Span<float> gripValues = [_fingerRig.LastGrip(0), _fingerRig.LastGrip(1)];
            Span<bool> propEligible =
            [
                _armBindings[0] != null && lh.Active && !HandFingerRig.HoldLeft && !_characterContact.IsHolding(0) &&
                    Vector3.DistanceSquared(handPositions[0], pelvisWorld) > 26f * 26f,
                _armBindings[1] != null && rh.Active && !HandFingerRig.HoldRight && !_characterContact.IsHolding(1) &&
                    Vector3.DistanceSquared(handPositions[1], pelvisWorld) > 26f * 26f,
            ];
            _worldPropGrab.Update(pawn, handPositions, handRotations, gripValues, propEligible, pawnVel, now);

            Span<bool> charEligible =
            [
                propEligible[0] && !_worldPropGrab.IsHolding(0),
                propEligible[1] && !_worldPropGrab.IsHolding(1),
            ];
            _characterContact.UpdateGrab(handPositions, handRotations, gripValues, charEligible, now);
        }
        uint trackedArms = (_armBindings[0] != null ? 1u : 0u) | (_armBindings[1] != null ? 2u : 0u);
        bool physicalCrouch = !seated && controller.CurrentHidePoint == null &&
            _readTorsoLean?.Invoke(out var trackedLean) == 1 && IsFinite(trackedLean) && PhysicalCrouchDrop(trackedLean.Z) > 0;
        // Fresh finger input can drive a free hand during a crouch even if its arm solve is rebuilding.
        uint gestureHands = (dodgeArms || nativeDualTakedown)
            ? 0u
            : seated
            ? (gripValid[0] ? 1u : 0u) | (gripValid[1] ? 2u : 0u)
            : nativeCrouch || physicalCrouch ? 3u : trackedArms;
        try
        {
            _fingerRig.Update(controller, pawn, mesh, seated ? vehicle : null, _batmobileHandles,
                gestureHands, 3u, now,
                handPhysicsAllowed ? _handContact : null, ladderHands, ladderRails, _manualLadder);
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
        nint bind = GetProcAddress(module, "akvr_bind_playable_arm_bones");
        if (bind != 0) _bindArmBones = Marshal.GetDelegateForFunctionPointer<BindArmBones>(bind);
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
            int upper = _rig.Upper[side];
            for (int bone = 0; bone < 3; ++bone)
            {
                var atom = poses[bone == 0 ? upper : bone == 1 ? _rig.Elbow[side] : _rig.Hand[side]];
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
        bool componentTargets, long now, RPawnPlayerAnim? contactPawn = null, bool glideIk = false,
        bool grappleArrival = false, nint grapplePawn = 0, bool captureGrapple = false)
    {
        bool grappleTransit = grapplePawn != 0;
        Quaternion inverse = Quaternion.Conjugate(rotation);
        Quaternion localGripRotation = Quaternion.Normalize(inverse * grip.Rotation);
        bool cameraAnchored = grip.CameraAnchored != 0;
        Vector3 localGrip = cameraAnchored ? Vector3.Zero : Vector3.Transform(grip.Position, inverse);
        var binding = _armBindings[side];
        if (binding != null)
        {
            var existing = binding.Limb;
            string? releaseReason = binding.Tree != tree || !existing.IsValid || existing.Outer != tree ? "mesh or limb changed" :
                grip.Generation != binding.Generation ? "tracking reference reset" :
                componentTargets != binding.ComponentTargets ? "target space changed" :
                binding.CameraAnchored != cameraAnchored ? "position reference changed" :
                now - binding.LastTick > 250 ? "script tick gap" :
                existing.ControlStrength != 1f || existing.StrengthTarget != 1f ? "limb strength changed" :
                !EffectorMatches(binding) || existing.JointTargetLocation != binding.LastPole ? "limb target changed" : null;
            if (releaseReason != null)
            {
                ReleaseArm(side, releaseReason);
                binding = null;
            }
        }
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
            Vector3 pole = bend.LengthSquared() >= 1f
                ? elbow + Vector3.Normalize(bend) * 15f
                : shoulder + Vector3.Transform(new Vector3(-10f, side == 0 ? -12f : 12f, -24f) * component.Scale, rotation);
            float upperLength = upper.Length();
            float lowerLength = Vector3.Distance(elbow, wrist);
            var boneAxis = limb.BoneAxis;
            bool invertBoneAxis = limb.bInvertBoneAxis;
            int upperIndex = _rig.Upper[side];
            if (TryGetLimbAxis(poses[upperIndex], poses[_rig.Elbow[side]], poses[_rig.Hand[side]],
                out var measuredAxis, out bool measuredInvert))
            {
                boneAxis = measuredAxis;
                invertBoneAxis = measuredInvert;
            }
            bool calibrated = _publishLimbPose != null && grip.Span > 0 && grip.GripForearm > 0 && grip.UnitsPerMeter > 0;
            bool onFootGrip = cameraAnchored && _armVehicle == 0 && !glideIk;
            var calibrationKey = new WristCalibrationKey(tree.Ptr, grip.HasNeutralGrip, grip.NeutralGrip,
                grip.Span, grip.GripForearm, grip.WristOffset, grip.UnitsPerMeter);
            WristCalibration wristCalibration;
            bool reused = onFootGrip && _onFootWristCalibration[side] is { } previousCalibration &&
                previousCalibration.Key == calibrationKey;
            if (reused)
            {
                wristCalibration = _onFootWristCalibration[side]!.Value;
            }
            else
            {
                Quaternion gripToWrist = Quaternion.Identity;
                Vector3 wristDorsalAxis = default;
                bool rotationCalibrated = calibrated && grip.HasNeutralGrip != 0 &&
                    TryCalibrateWristRotation(side, mesh, poses, wristRotation, grip.NeutralGrip,
                        grip.HasNeutralGrip == 2, out gripToWrist, out wristDorsalAxis);
                if (!rotationCalibrated)
                    gripToWrist = Quaternion.Normalize(Quaternion.Conjugate(localGripRotation) * wristRotation);
                float wristOffset = calibrated ? grip.WristOffset * grip.UnitsPerMeter : 5f;
                Vector3 gripToWristPosition = rotationCalibrated
                    ? Vector3.Transform((grip.HasNeutralGrip == 2 ? -Vector3.UnitX :
                        side == 0 ? Vector3.UnitY : -Vector3.UnitY) * wristOffset, Quaternion.Conjugate(grip.NeutralGrip))
                    : Vector3.Transform(Vector3.Normalize(elbow - wrist) * wristOffset, Quaternion.Conjugate(grip.Rotation));
                wristCalibration = new WristCalibration(calibrationKey, gripToWristPosition, gripToWrist,
                    wristDorsalAxis, rotationCalibrated);
            }
            binding = new ArmBinding
            {
                Tree = tree, Limb = limb, Generation = grip.Generation, CameraAnchored = cameraAnchored,
                ComponentTargets = componentTargets, GlideMode = glideIk, GrapplePawn = grapplePawn,
                GripOrigin = localGrip, LocalGrip = localGrip, WristOrigin = Vector3.Transform(wrist - head, inverse),
                GripToWristPosition = wristCalibration.Position,
                GripToWrist = wristCalibration.Rotation,
                WristDorsalAxis = wristCalibration.DorsalAxis,
                NeutralGrip = localGripRotation, LastWrist = wristRotation,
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
                TrackingReturn = new ArmTrackingReturn(now, ComponentPosition(wrist, component, inverse), wristRotation,
                    ComponentPosition(pole, component, inverse), ComponentPosition(shoulder, component, inverse), grappleArrival),
                LastTick = now, NextLog = now + 500,
            };
            if (!IsFinite(binding.WristOrigin) || !IsFinite(binding.GripToWristPosition) || binding.MaxReach <= binding.MinReach)
                return;

            _armBindings[side] = binding;
            if (onFootGrip) _onFootWristCalibration[side] = wristCalibration;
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
                $"poseHook={poseHook} rotationCalibrated={wristCalibration.RotationCalibrated} preservedCalibration={reused} upperLength={upperLength} lowerLength={lowerLength} " +
                $"maxReach={binding.MaxReach} clavicle={binding.Clavicle != null} boneAxis={boneAxis} inverted={invertBoneAxis} componentTargets={componentTargets}");
            // A fresh ladder latch needs a planted target on this evaluation,
            // even if the arm binding was also created this tick.
            if (!_manualLadder.HasGrip(side)) return;
        }

        var active = binding.Limb;
        if (binding.GlideMode != glideIk) { binding.GlideMode = glideIk; active.EffectorLocation = binding.LastTarget; }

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
        Quaternion desiredWrist = Quaternion.Normalize(localGripRotation * binding.GripToWrist);
        var correction = _corrections[side];
        if (correction.WristCm != Vector3.Zero)
            desired += Vector3.Transform(correction.WristCm * component.Scale, rotation * desiredWrist);
        if (_wristTrim[side] != Quaternion.Identity)
            desiredWrist = Quaternion.Normalize(desiredWrist * _wristTrim[side]);
        Quaternion worldGripWrist = Quaternion.Normalize(rotation * desiredWrist);
        bool ladderWrist = _manualLadder.ApplyWristGrip(side, now, wrist, Quaternion.Normalize(rotation * wristRotation),
            _fingerRig.PalmFacingLocal(side), _fingerRig.PalmForwardLocal(side),
            _fingerRig.PalmCenterLocal(side) * component.Scale,
            ref desired, ref worldGripWrist);
        bool dualShoulderWrist = !ladderWrist && DualTakedownGrab.TryApplyShoulderHandGrip(
            side, now, wrist, Quaternion.Normalize(rotation * wristRotation),
            _fingerRig.PalmFacingLocal(side), _fingerRig.PalmForwardLocal(side),
            _fingerRig.PalmCenterLocal(side) * component.Scale,
            ref desired, ref worldGripWrist);
        bool pinnedWrist = ladderWrist || dualShoulderWrist;
        binding.GrapplePawn = pinnedWrist ? 0 : grapplePawn;
        if (pinnedWrist)
            desiredWrist = Quaternion.Normalize(inverse * worldGripWrist);
        float sideBend = _armVehicle == 0 && !pinnedWrist ? _readWristSideBend?.Invoke((uint)side) ?? 0f : 0f;
        if (sideBend != 0f)
        {
            // A wrist-local palm normal keeps the bend in the plane of the hand as it rolls.
            Vector3 dorsalAxis = binding.WristDorsalAxis;
            if (dorsalAxis == Vector3.Zero)
                dorsalAxis = -_fingerRig.PalmFacingLocal(side);
            if (dorsalAxis.LengthSquared() <= .25f)
                dorsalAxis = side == 0 ? Vector3.UnitZ : -Vector3.UnitZ;
            desiredWrist = Quaternion.Normalize(desiredWrist * Quaternion.CreateFromAxisAngle(
                Vector3.Normalize(dorsalAxis), sideBend * (MathF.PI / 180f)));
        }
        float capeArmWeight = CapeStunSkin.FollowCape(mesh.Ptr, side, inverse, now, ref desired, ref desiredWrist);
        bool freeHand = false;
        if (!pinnedWrist && contactPawn != null && capeArmWeight <= 0.01f)
        {
            Quaternion worldWrist = Quaternion.Normalize(rotation * desiredWrist);
            if (_handContact.ResolveHand(side, contactPawn, shoulder, elbow, ref desired, ref worldWrist,
                _fingerRig.PalmFacingLocal(side), _fingerRig.PalmForwardLocal(side), allowSelfBody: true, now,
                _fingerRig.LastGrip(side), wrist))
            {
                desiredWrist = Quaternion.Normalize(inverse * worldWrist);
            }
            else
            {
                freeHand = !_handContact.GetHandState(side).IsTouching(now) &&
                    !_worldPropGrab.IsHolding(side) && !_characterContact.IsHolding(side) &&
                    !(side == 0 ? HandFingerRig.HoldLeft : HandFingerRig.HoldRight) &&
                    !GadgetHolsters.HasDrawnGadget;
            }
        }
        // Contact and grab solvers have already consumed the original target.
        int smoothing = freeHand && cameraAnchored && componentTargets && !_airborneSmooth && !glideIk
            ? _readSetting?.Invoke(HandSmoothingSetting) ?? 0 : 0;
        if (smoothing > 0 && float.IsFinite(grip.UnitsPerMeter) && grip.UnitsPerMeter > 0)
        {
            Vector3 local = Vector3.Transform(desired - component.Translation, inverse) / grip.UnitsPerMeter;
            if (binding.VisualFilter.Apply(ref local, ref desiredWrist, System.Diagnostics.Stopwatch.GetTimestamp(), smoothing))
                desired = component.Translation + Vector3.Transform(local * grip.UnitsPerMeter, rotation);
        }
        else binding.VisualFilter = default;
        Vector3 displacement = desired - shoulder;
        float distance = displacement.Length();
        if (!float.IsFinite(distance) || distance < 1f)
        {
            ReleaseArm(side, "invalid arm target");
            return;
        }

        // The ladder starts from the rendered wrist and owns its own transition.
        // Let the ordinary tracking return finish underneath the planted grip.
        bool advancingReturn = binding.TrackingReturn.Weight < 1f;
        bool returning = !ladderWrist && advancingReturn;
        float returnWeight = advancingReturn ? binding.TrackingReturn.Advance(now,
            ComponentPosition(desired, component, inverse), desiredWrist, binding.MaxReach / component.Scale) : 1f;
        if (ladderWrist) returnWeight = 1f;
        float requestedReach = distance;
        if (binding.Clavicle is { IsValid: true } shoulderControl && shoulderControl.Outer == tree && IsFinite(clavicle))
        {
            // SpaceBases includes the previous additive control. Remove its
            // displacement before calculating this frame's reach budget.
            Vector3 previousShift = Vector3.Transform(binding.ClavicleShift * component.Scale, rotation);
            Vector3 neutralShoulder = shoulder - previousShift;
            Vector3 stableShift = default;
            if (_armVehicle == 0 && binding.ComponentTargets && _locomotionUpperBodyWeight > 0f && !MotionCombat.IsAerialVaulting)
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
            // Keep clavicle shift tight during glide and aerial vault so the shoulder socket stays
            // sealed and does not pull into the first-person near plane during high-speed dives.
            float maxClavicle = MotionCombat.IsAerialVaulting
                ? 3f * component.Scale
                : Math.Clamp((glideIk ? 3f : 18f) + correction.ShoulderCm, 0f, 60f) * component.Scale;
            float lead = 6f * component.Scale;
            float excess = requestedReach - binding.MaxReach;
            // Keep the shoulder close to the torso when the torso can carry
            // the reach. Leave enough travel for a planted wrist at full reach.
            if (ladderWrist) maxClavicle = Math.Min(maxClavicle, Math.Max(9f * component.Scale, excess));
            float onset = Math.Clamp((excess + lead) / lead, 0f, 1f);
            float extension = Math.Min(maxClavicle,
                .5f * lead * onset * onset + MathF.Max(0f, excess));
            Vector3 shift = extension > 0f ? fromNeutral * (extension / requestedReach) : Vector3.Zero;
            float blend = 1f - MathF.Exp(-(now - binding.LastTick) / 70f);
            binding.ShoulderExtension = Vector3.Lerp(binding.ShoulderExtension,
                Vector3.Transform(shift, inverse) / component.Scale, blend);
            Vector3 targetStableShift = Vector3.Transform(stableShift, inverse) / component.Scale;
            binding.StableClavicleShift = Vector3.Lerp(binding.StableClavicleShift, targetStableShift, blend);
            var baseShoulder = shoulder - previousShift;
            var trackedShift = binding.StableClavicleShift + binding.ShoulderExtension;
            binding.ClavicleShift = returnWeight < 1f
                ? Vector3.Lerp(binding.TrackingReturn.Shoulder - ComponentPosition(baseShoulder, component, inverse),
                    trackedShift, returnWeight)
                : trackedShift;
            shoulderControl.BoneTranslation = binding.ClavicleShift;
            shoulderControl.StrengthTarget = 1f;
            shoulderControl.ControlStrength = 1f;
            shoulder = returnWeight < 1f
                ? baseShoulder + Vector3.Transform(binding.ClavicleShift * component.Scale, rotation)
                : neutralShoulder + Vector3.Transform(binding.ShoulderExtension * component.Scale, rotation);
            displacement = desired - shoulder;
            distance = displacement.Length();
        }
        if (!(distance > 0.001f) || !float.IsFinite(distance))
        {
            ReleaseArm(side, "invalid shoulder-adjusted arm target");
            return;
        }

        float elbowSwivel = _readCloseElbowSwivel?.Invoke((uint)side) ?? 0f;
        float appliedElbowSwivel = _armVehicle == 0 && !glideIk
            ? elbowSwivel * (1f - capeArmWeight)
            : 0f;
        if (now >= binding.NextLog)
        {
            float orientationError = MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(wristRotation, binding.LastWrist)), 0f, 1f)) * 114.59156f;
            Vector3 shoulderInBody = Vector3.Transform(shoulder - component.Translation, inverse) / component.Scale;
            float wristError = binding.LadderHeld ? Vector3.Distance(wrist, binding.LastLadderTarget) :
                binding.ComponentTargets
                    ? Vector3.Distance(poses[_rig.Hand[side]].Translation, binding.LastTarget) * component.Scale
                    : Vector3.Distance(wrist, binding.LastTarget);
            BmSDK.Framework.Debug.Log($"AKVR arm IK pose: side={side} wristError={wristError} " +
                (binding.LadderHeld ? $"heldRebases={_readStepRebases?.Invoke((uint)side) ?? 0} " : "") +
                $"rotationErrorDeg={orientationError} requestedReach={requestedReach} maxReach={binding.MaxReach} " +
                $"reachShortfall={MathF.Max(0, distance - binding.MaxReach)} clavicleShift={binding.ClavicleShift.Length() * component.Scale} cameraAnchored={cameraAnchored} " +
                $"elbowSwivelDeg={elbowSwivel:F1} appliedElbowSwivelDeg={appliedElbowSwivel:F1} " +
                $"shoulderLocal={shoulderInBody} shoulder={shoulder} elbow={elbow} wrist={wrist}");
            binding.NextLog = now + 500;
        }
        bool smoothTraversal = !returning && !ladderWrist && binding.ComponentTargets && (glideIk || grappleTransit);
        float dtArmMs = Math.Clamp(now - binding.LastTick, 1f, 50f);
        float traversalSmooth = smoothTraversal ? 1f - MathF.Exp(-dtArmMs / (glideIk ? 45f : 30f)) : 1f;
        // Let the native world-space solve reach for the bar directly. A
        // target clipped against the sampled shoulder moves with that shoulder.
        Vector3 nextTargetWorld = ladderWrist ? desired :
            shoulder + displacement * (Math.Clamp(distance, binding.MinReach, binding.MaxReach) / distance);
        if (captureGrapple)
            WorldIndicatorCapture.Record(side == 0 ? "grapple_left" : "grapple_right", mesh.Ptr,
                HeadsetGaze.GrapnelShot, grip.CameraCenter, grip.Position, desired, nextTargetWorld,
                new Vector3(requestedReach, binding.MaxReach, MathF.Max(0, distance - binding.MaxReach)));
        Quaternion nextWrist = ladderWrist ? desiredWrist : binding.TrackingReturn.BlendRotation(desiredWrist);
        binding.LastWrist = smoothTraversal && !grappleTransit
            ? Quaternion.Slerp(binding.LastWrist, nextWrist, traversalSmooth) : nextWrist;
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
        Quaternion poleCorrection = grappleTransit ? Quaternion.Identity :
            _railPelvisActive ? _pelvisRotation : _railReleasePole;
        Quaternion poleRotation = poleCorrection == Quaternion.Identity
            ? rotation : Quaternion.Normalize(rotation * poleCorrection);
        Vector3 nextPoleWorld = shoulder + Vector3.Transform(steeredPole, poleRotation);
        if (appliedElbowSwivel != 0f)
        {
            // The bend radius already shrinks as the arm straightens.
            float angle = (side == 0 ? -appliedElbowSwivel : appliedElbowSwivel) * (MathF.PI / 180f);
            nextPoleWorld = shoulder + Vector3.Transform(nextPoleWorld - shoulder,
                Quaternion.CreateFromAxisAngle(displacement / distance, angle));
        }
        nextPoleWorld.Z -= 20f * capeArmWeight;
        if (returnWeight < 1f)
        {
            Vector3 target = binding.TrackingReturn.BlendTarget(ComponentPosition(nextTargetWorld, component, inverse));
            Vector3 pole = binding.TrackingReturn.BlendPole(ComponentPosition(nextPoleWorld, component, inverse),
                ComponentPosition(shoulder, component, inverse), target);
            nextTargetWorld = component.Translation + Vector3.Transform(target * component.Scale, rotation);
            nextPoleWorld = component.Translation + Vector3.Transform(pole * component.Scale, rotation);
        }
        if (binding.ComponentTargets)
        {
            Vector3 nextTargetComp = ComponentPosition(nextTargetWorld, component, inverse);
            Vector3 nextPoleComp = ComponentPosition(nextPoleWorld, component, inverse);
            // Do not average tracked wrists across changing grapple mesh frames.
            // Keep damping on the animated shoulder's elbow pole.
            float moveSmooth = grappleTransit ? 1f : traversalSmooth;
            if (!returning && !ladderWrist && !grappleTransit && !smoothTraversal && _armVehicle == 0 && _airborneSmooth)
            {
                // Smooth airborne/falling vertical phase jitter during Aerial Vault & drops while
                // bypassing immediately on fast hand swings (mid-air punches) for zero combat latency.
                float compDelta = Vector3.Distance(nextTargetComp, binding.LastTarget) * component.Scale;
                float punchBypass = Math.Clamp((compDelta - 2.5f) / 3.5f, 0f, 1f);
                float airAlpha = 1f - MathF.Exp(-Math.Clamp(now - binding.LastTick, 1f, 50f) / 30f);
                moveSmooth = MathF.Max(airAlpha, punchBypass);
            }
            binding.LastTarget = moveSmooth < 0.999f ? Vector3.Lerp(binding.LastTarget, nextTargetComp, moveSmooth) : nextTargetComp;
            float poleSmooth = grappleTransit ? traversalSmooth : moveSmooth;
            binding.LastPole = poleSmooth < 0.999f ? Vector3.Lerp(binding.LastPole, nextPoleComp, poleSmooth) : nextPoleComp;
        }
        else
        {
            binding.LastTarget = nextTargetWorld;
            binding.LastPole = nextPoleWorld;
        }
        binding.LastTick = now;
        if (ladderWrist)
        {
            binding.LastLadderTarget = nextTargetWorld;
            active.EffectorLocationSpace = SkelControlBase.EBoneControlSpace.BCS_WorldSpace;
            active.EffectorLocation = binding.LastLadderTarget;
        }
        else
        {
            if (binding.LadderHeld)
                active.EffectorLocationSpace = binding.ComponentTargets ? SkelControlBase.EBoneControlSpace.BCS_ComponentSpace :
                    SkelControlBase.EBoneControlSpace.BCS_WorldSpace;
            binding.LadderHeld = false;
            if (!UsesStepRebase(binding)) active.EffectorLocation = binding.LastTarget;
        }
        binding.LadderHeld = ladderWrist;
        active.JointTargetLocation = binding.LastPole;
        PublishPose(side, mesh, binding, component, inverse);
    }

    internal static bool TryGetLimbAxis(GameObject.FBoneAtom upper, GameObject.FBoneAtom joint, GameObject.FBoneAtom end,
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

    private bool TryCalibrateWristRotation(int side, SkeletalMeshComponent mesh, TArray<GameObject.FBoneAtom> poses,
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
        Vector3 origin = poses[_rig.Hand[side]].Translation;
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

    private bool UsesStepRebase(ArmBinding binding) =>
        (_publishLimbPoseV3 != null || (_publishLimbPoseV2 != null && RebaseHeight(binding))) &&
        _armVehicle == 0 && !binding.GlideMode && binding.ComponentTargets &&
        (binding.CameraAnchored || binding.LadderHeld);

    private bool RebaseHeight(ArmBinding binding) =>
        binding.LadderHeld || (!_airborneSmooth && _torsoAppliedStrength > 0.5f);

    private bool EffectorMatches(ArmBinding binding)
    {
        Vector3 target = binding.LadderHeld ? binding.LastLadderTarget : binding.LastTarget;
        return (binding.LadderHeld || UsesStepRebase(binding)) && _matchEffector != null
            ? _matchEffector(binding.Limb.Ptr, in target) == 1
            : binding.Limb.EffectorLocation == target;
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
        long now = Environment.TickCount64;
        bool cycleTwist = false;
        if (!binding.LadderHeld && _armVehicle == 0 && !binding.GlideMode &&
            BatarangHandThrow.TryCycleWristTwist(mesh.Ptr, (uint)side, now, out var twist))
        {
            if (binding.TrackingReturn.Weight < 1f)
                twist = Quaternion.Slerp(Quaternion.Identity, twist, binding.TrackingReturn.Weight);
            pose.Orientation = Quaternion.Normalize(pose.Orientation * twist);
            cycleTwist = true;
        }
        int Finish(int result) => cycleTwist
            ? BatarangHandThrow.ConfirmCycleWristTwist(mesh.Ptr, (uint)side, now, result) : result;

        if (UsesStepRebase(binding))
        {
            // Only rebase vertical floor steps when LocomotionBob is actively smoothing camera Z;
            // always rebase mesh rotation (meshRot) so per-frame combat meshYaw jitter never shakes the hands!
            if (binding.GrapplePawn != 0 && _publishGrappleLimbPose != null && TryReadPose(component, out var grappleMeshRot))
            {
                Vector3 origin = component.Translation;
                return Finish(_publishGrappleLimbPose((uint)side, mesh.Ptr, binding.Limb.Ptr, in pose,
                    in origin, in grappleMeshRot, binding.GrapplePawn));
            }
            if (binding.LadderHeld && TryReadPose(component, out var ladderMeshRot))
            {
                Vector3 origin = component.Translation;
                nint ladderPawn = _manualLadder.HeldArmPawn;
                if (ladderPawn != 0 && _publishLadderLimbPose != null)
                {
                    Vector3 meshOffset = mesh.Translation;
                    var ladderPose = pose;
                    ladderPose.Target = binding.LastLadderTarget;
                    if (_publishLadderLimbPose((uint)side, mesh.Ptr, binding.Limb.Ptr, in ladderPose,
                        in origin, in ladderMeshRot, ladderPawn, in meshOffset) == 1)
                        return Finish(1);
                }
                if (_publishLimbPoseV4 != null)
                    return Finish(_publishLimbPoseV4((uint)side, mesh.Ptr, binding.Limb.Ptr, in pose, in origin, in ladderMeshRot));
            }
            float meshZ = RebaseHeight(binding) ? component.Translation.Z : float.NaN;
            if (_publishLimbPoseV3 != null && TryReadPose(component, out var meshRot))
                return Finish(_publishLimbPoseV3((uint)side, mesh.Ptr, binding.Limb.Ptr, in pose, meshZ, in meshRot));
            if (float.IsFinite(meshZ) && _publishLimbPoseV2 != null)
                return Finish(_publishLimbPoseV2((uint)side, mesh.Ptr, binding.Limb.Ptr, in pose, meshZ));
        }
        return Finish(_publishLimbPose((uint)side, mesh.Ptr, binding.Limb.Ptr, in pose));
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

    internal static bool TryReadPose(GameObject.FBoneAtom atom, out Quaternion rotation)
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

    public override void OnEnterGame() => ResetForWorldChange("world changed", clearFaults: true);
    public override void OnEnterMenu() => ResetForWorldChange("menu entered", clearFaults: false);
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
        if (controller.Pawn is not RPawnPlayer { IsValid: true } pawn ||
            pawn.Mesh is not { IsValid: true } mesh || (pawn.Ptr != _verifiedPawn || mesh != _verifiedMesh || mesh.SkeletalMesh != _verifiedAsset || mesh.Animations != _verifiedTree) ||
            !_rig.Fits(mesh.SpaceBases.Count) || pawn.bIsCrouched || pawn.CurrentSpecialMove != null)
            return;
        Vector3 velocity = pawn.Velocity;
        float speedSquared = velocity.X * velocity.X + velocity.Y * velocity.Y;
        if (speedSquared > 60f * 60f)
        {
            _stopTraceSawMotion = true;
            _stopTraceFinish = 0;
        }
        if (!_stopTraceSawMotion) return;
        if (speedSquared < 20f * 20f && _stopTraceFinish == 0)
            _stopTraceFinish = now + 600;
        var poses = mesh.SpaceBases;
        var root = pawn.Location;
        var component = mesh.LocalToWorldBoneAtom;
        var left = poses[_rig.Hand[0]].Translation;
        var right = poses[_rig.Hand[1]].Translation;
        var leftTarget = _armBindings[0]?.LastTarget ?? default;
        var rightTarget = _armBindings[1]?.LastTarget ?? default;
        var leftEye = _trackingGrips[0].CameraCenter;
        var rightEye = _trackingGrips[1].CameraCenter;
        Vector3 leftInView = new(float.NaN), rightInView = new(float.NaN);
        if (TryReadPose(component, out var meshRotation))
        {
            if (_armBindings[0]?.CameraAnchored == true)
                leftInView = WorldPosition(poses[_rig.Hand[0]], component, meshRotation) - leftEye;
            if (_armBindings[1]?.CameraAnchored == true)
                rightInView = WorldPosition(poses[_rig.Hand[1]], component, meshRotation) - rightEye;
        }
        _stopSamples[_stopTraceCount++ % _stopSamples.Length] = FormattableString.Invariant(
            $"{now},{mesh.TickTag},{pawn.Physics},{MathF.Sqrt(speedSquared):R},{root.X:R},{root.Y:R},{root.Z:R},{controller.Rotation.Yaw:R},{pawn.Rotation.Yaw:R},{mesh.GetRotation().Yaw:R},{_torsoYaw:R},{_torsoShift.X:R},{_torsoShift.Y:R},{_torsoShift.Z:R},{_pelvisShift.X:R},{_pelvisShift.Y:R},{_pelvisShift.Z:R},{_footPlantWeight:R},{left.X:R},{left.Y:R},{left.Z:R},{right.X:R},{right.Y:R},{right.Z:R},{leftTarget.X:R},{leftTarget.Y:R},{leftTarget.Z:R},{rightTarget.X:R},{rightTarget.Y:R},{rightTarget.Z:R},{_armBindings[0] != null},{_armBindings[1] != null},{_stopArmRelease[0]},{_stopArmRelease[1]},{component.Translation.Z:R},{leftEye.Z:R},{leftInView.X:R},{leftInView.Y:R},{leftInView.Z:R},{rightInView.X:R},{rightInView.Y:R},{rightInView.Z:R},{_readStepRebases?.Invoke(0) ?? 0},{_readStepRebases?.Invoke(1) ?? 0}");
        Array.Clear(_stopArmRelease);
        if (_stopTraceFinish == 0 || now < _stopTraceFinish) return;
        _stopTraceArmed = false;
        var trace = new StringBuilder("ms,meshTick,physics,speed,x,y,z,controllerYaw,pawnYaw,meshYaw,torsoYaw,torsoX,torsoY,torsoZ,pelvisX,pelvisY,pelvisZ,footPlant,leftWristX,leftWristY,leftWristZ,rightWristX,rightWristY,rightWristZ,leftTargetX,leftTargetY,leftTargetZ,rightTargetX,rightTargetY,rightTargetZ,leftBound,rightBound,leftRelease,rightRelease,meshZ,cameraZ,leftViewX,leftViewY,leftViewZ,rightViewX,rightViewY,rightViewZ,leftStepRebases,rightStepRebases");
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
        BatmanGestureAnimation.ApplyBeforeArmIk();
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
            var pawn=controller.Pawn as RPawnPlayerAnim;
            if(pawn==null || !pawn.IsValid || controller.bCinematicMode || pawn.Health<=0 || (pawn.Physics!=Actor.EPhysics.PHYS_Walking && !MotionCombat.IsAerialVaulting) || pawn.CurrentSpecialMove!=null) { _report!(0); return; }
            var mesh=pawn.Mesh;
            if(mesh==null || !mesh.IsValid || mesh.IsClassDefaultObject) { _report!(0); return; }
            if(_mesh!=mesh || !_mesh.IsValid || _runtimeTree!=mesh.Animations || _inventoryAsset!=mesh.SkeletalMesh) {
                if(Environment.TickCount64<_nextInventory) { _report!(0); return; }
                _nextInventory=Environment.TickCount64+1000;
                _inventoryAsset = mesh.SkeletalMesh;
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
