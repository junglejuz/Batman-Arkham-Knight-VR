using System;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BmSDK.BmScript;
using BmSDK.Engine;
using BmSDK.Framework;
using Debug = BmSDK.Framework.Debug;

namespace AKVRCapeDiagnostics;

// Standalone BmSDK diagnostic. Place in BmGame/Scripts only for a capture.
[Script]
public sealed class CapePhysicsProbe : Script
{
    private IntPtr _sampledMesh;
    private long _nextSample;
    private string? _lastStatus;

    public override void OnEnterGame() => _sampledMesh = IntPtr.Zero;

    public override void OnTick()
    {
        long now = Environment.TickCount64;
        if (now < _nextSample) return;
        _nextSample = now + 1000;

        try
        {
            var player = Game.GetPlayerController(0);
            if (player is not { IsValid: true, bCinematicMode: false } ||
                player.Pawn is not RPawnPlayerBm { IsValid: true, Health: > 0 } pawn ||
                pawn.Physics != Actor.EPhysics.PHYS_Walking || pawn.DrivenVehicle != null)
            {
                LogStatus("waiting for grounded Batman");
                return;
            }

            var cape = pawn.CapeComponent;
            var mesh = pawn.CapeSkeletalMesh;
            var state = cape?.CapeStateController;
            var config = cape?.CapeConfig;
            if (mesh is not { IsValid: true } || mesh.SkeletalMesh is not { IsValid: true } asset ||
                cape is not { IsValid: true } || config is not { IsValid: true } || state is not { IsValid: true })
            {
                LogStatus($"waiting for cape objects: mesh={mesh?.IsValid} asset={mesh?.SkeletalMesh?.IsValid} " +
                    $"cape={cape?.IsValid} config={config?.IsValid} state={state?.IsValid}");
                return;
            }
            if (mesh.Ptr == _sampledMesh) return;

            int boneCount = mesh.SpaceBases.Count;
            var chainLengths = config.NumBonesInChains;
            var boneStates = state.BoneStateCache;
            if (boneCount is < 1 or > 512 || boneCount > mesh.SpaceBases.Capacity)
            {
                LogStatus($"waiting for cape pose: mesh={asset.GetPathName()} bones={boneCount} capacity={mesh.SpaceBases.Capacity}");
                return;
            }

            var physicsAsset = mesh.PhysicsAsset;
            var instance = mesh.PhysicsAssetInstance;
            Debug.Log($"AKVR cape probe: mesh={asset.GetPathName()} component={mesh.GetFullName()} " +
                $"config={config.GetPathName()} state={state.CapeStateName} chains={config.NumChainsInCape} " +
                $"bones={boneCount} stateBones={boneStates.Count} initialized={state.IsInitialised} " +
                $"solver={cape.CapePhysics != IntPtr.Zero} solverRef={state.CapePhysicsRef != IntPtr.Zero} " +
                $"sharedPhysics={cape.CapePhysics != IntPtr.Zero && cape.CapePhysics == state.CapePhysicsRef} " +
                $"apexActive={mesh.ApexClothing != IntPtr.Zero} " +
                $"physicsAsset={physicsAsset?.GetPathName() ?? "none"} rigidBodies={instance?.Bodies.Count ?? 0}");

            if (chainLengths.Count is >= 0 and <= 64 && chainLengths.Count <= chainLengths.Capacity)
                for (int chain = 0; chain < chainLengths.Count; chain++)
                    Debug.Log($"AKVR cape probe: chain={chain} length={chainLengths[chain]}");

            if (cape.CapePhysics == state.CapePhysicsRef)
                InspectNativeBodies(cape.CapePhysics);

            var names = new BmSDK.FName[boneCount];
            int leftClavicle = -1, rightClavicle = -1;
            for (int index = 0; index < boneCount; index++)
            {
                names[index] = mesh.GetBoneName(index);
                switch (names[index].ToString())
                {
                    case "Bip01_L_Clavicle": leftClavicle = index; break;
                    case "Bip01_R_Clavicle": rightClavicle = index; break;
                }
            }

            _sampledMesh = mesh.Ptr;
            if (leftClavicle < 0 || rightClavicle < 0)
            {
                LogStatus("cape mesh does not expose both clavicle reference bones");
                return;
            }
            Vector3 leftShoulder = mesh.GetBoneLocation(names[leftClavicle], 0);
            Vector3 rightShoulder = mesh.GetBoneLocation(names[rightClavicle], 0);
            Vector3 torsoRight = rightShoulder - leftShoulder;
            torsoRight.Z = 0;
            float width = torsoRight.Length();
            if (!float.IsFinite(width) || width < 1f)
            {
                _sampledMesh = IntPtr.Zero;
                LogStatus("waiting for separated clavicle reference bones");
                return;
            }
            torsoRight /= width;
            Vector3 torsoForward = Vector3.Cross(torsoRight, Vector3.UnitZ);
            Vector3 origin = (rightShoulder + leftShoulder) * .5f;
            for (int index = 0; index < boneCount; index++)
            {
                var name = names[index];
                Vector3 delta = mesh.GetBoneLocation(name, 0) - origin;
                Debug.Log(string.Create(CultureInfo.InvariantCulture,
                    $"AKVR cape probe: bone={index} name={name} forward={Vector3.Dot(delta, torsoForward):F1} " +
                    $"right={Vector3.Dot(delta, torsoRight):F1} height={delta.Z:F1}"));
            }
        }
        catch (Exception error)
        {
            Debug.Log($"AKVR cape probe: {error.GetType().Name}: {error.Message}");
            _nextSample = now + 5000;
        }
    }

    private void LogStatus(string status)
    {
        if (status == _lastStatus) return;
        _lastStatus = status;
        Debug.Log($"AKVR cape probe: {status}");
    }

    internal const string InspectedExeHash = "2684B84DEC2C31E5A00BFF070B00AE41D4FED4FC4BADE51E0D5BC64BFE1B83DB";

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe int ReadProcessMemory(IntPtr process, IntPtr address, void* buffer,
        nuint size, out nuint bytesRead);

    internal static unsafe bool Read<T>(IntPtr address, out T value) where T : unmanaged
    {
        T copy = default;
        nuint size = (nuint)sizeof(T);
        bool ok = ReadProcessMemory(new IntPtr(-1), address, &copy, size, out nuint read) != 0 && read == size;
        value = ok ? copy : default;
        return ok;
    }

    private static void InspectNativeBodies(IntPtr solver)
    {
        if (solver == IntPtr.Zero) return;
        using var process = Process.GetCurrentProcess();
        using var executable = File.OpenRead(process.MainModule!.FileName);
        if (Convert.ToHexString(SHA256.HashData(executable)) != InspectedExeHash) return;

        // BatmanAK.exe RVA 0xFEA00 builds these records and creates their actors at 0xFEE10.
        if (!Read(solver + 0x18, out IntPtr records) || !Read(solver + 0x20, out int count) ||
            !Read(solver + 0x24, out int capacity) || count is < 1 or > 512 || count > capacity)
            return;

        ProcessModule? physics = null;
        foreach (ProcessModule module in process.Modules)
            if (string.Equals(module.ModuleName, "PhysX3_x64.dll", StringComparison.OrdinalIgnoreCase))
            {
                physics = module;
                break;
            }
        if (physics == null) return;

        Debug.Log($"AKVR cape probe: nativeRecords={count}");
        for (int index = 0; index < count; ++index)
        {
            IntPtr record = records + index * 0xC0;
            if (!Read(record + 0x28, out IntPtr owner) || owner != solver ||
                !Read(record + 0x34, out int chain) || !Read(record + 0x38, out int link) ||
                !Read(record + 0x3C, out int sourceBone) || sourceBone != index ||
                !Read(record + 0x44, out int capeBone) || !Read(record + 0x48, out IntPtr actor) ||
                actor == IntPtr.Zero || !Read(actor, out IntPtr table))
                continue;
            long tableRva = table.ToInt64() - physics.BaseAddress.ToInt64();
            if (tableRva >= 0 && tableRva < physics.ModuleMemorySize)
                Debug.Log($"AKVR cape probe: nativeRecord={index} chain={chain} link={link} " +
                    $"mappedBone={capeBone} physxVtableRva={tableRva:X}");
        }
    }
}
