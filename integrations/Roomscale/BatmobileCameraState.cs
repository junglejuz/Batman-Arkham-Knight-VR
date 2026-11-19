using System;
using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace AKVRRoomscale;

internal static class BatmobileCameraState
{
    internal static RVehicleBatmobileBase? Vehicle(RPlayerController controller, R3rdPersonCamera camera)
    {
        if (controller.Pawn is RVehicleBatmobileBase { IsValid: true } possessed) return possessed;
        if (controller.CombatPawn?.DrivenVehicle is RVehicleBatmobileBase { IsValid: true } driven) return driven;
        if (controller.BatmobilePawn is { IsValid: true } assigned) return assigned;
        return (camera.WorldInfo?.Game as RGameInfo)?.Batmobile;
    }

    internal static RPawnPlayerBm? Batman(RPlayerController controller, RVehicleBatmobileBase? vehicle) =>
        controller.CombatPawn as RPawnPlayerBm ??
        controller.Pawn as RPawnPlayerBm ??
        vehicle?.Driver as RPawnPlayerBm;

    internal static bool IsSeated(RPlayerController controller, RVehicleBatmobileBase? vehicle,
        RPawnPlayerBm? batman) =>
        vehicle?.IsValid == true && batman?.IsValid == true &&
        controller.Pawn?.Ptr == vehicle.Ptr && vehicle.Driver?.Ptr == batman.Ptr;

    internal static bool IsBatmobileAnimation(RPawnPlayerBm? batman, RVehicleBatmobileBase? vehicle,
        bool cockpitReady)
    {
        if (batman?.IsValid != true || vehicle is not RVehicleBatmobile car || !car.IsValid)
            return false;
        var move = batman.CurrentSpecialMove?.Config;
        if (move?.IsValid != true) return false;

        var id = move.Ptr;
        // Standing entry can remain the driver's current move for the entire drive.
        return !cockpitReady && (move is RSpecialMoveConfig_DriveCar ||
            id == car.GetInMove?.Ptr || id == car.GlideInMove?.Ptr ||
            id == car.GlideBoostInMove?.Ptr || id == car.FallInMove?.Ptr ||
            id == car.GetInRemoteMoveFront?.Ptr || id == car.GetInRemoteMoveBack?.Ptr ||
            id == car.JumpInBatmobileSkidStopMove?.Ptr || id == car.GetInWhenBatmbileVerticalMove?.Ptr ||
            id == car.SwingInBatmobileAbseilingMove?.Ptr || id == car.GetInOnSideMove?.Ptr ||
            id == car.HighSpeedPickupMove?.Ptr);
    }

    internal static bool IsDeparture(RSpecialMoveConfig? move, RVehicleBatmobileBase? vehicle)
    {
        if (move?.IsValid != true || vehicle?.IsValid != true) return false;
        if (vehicle is RVehicleBatmobile car)
        {
            var id = move.Ptr;
            if (id == car.GetOutMove?.Ptr || id == car.GetOutToStandFastMove?.Ptr ||
                id == car.GetOutOnTopMove?.Ptr || id == car.GetOutOnTopOnSteepInclineMove?.Ptr ||
                id == car.GetOutOnSideMove?.Ptr || id == car.EjectUpMove?.Ptr ||
                id == car.EjectForwardMove?.Ptr || id == car.EjectWhenBatmobileVerticalMove?.Ptr ||
                id == car.EjectUpWhenBatmobileVerticalMove?.Ptr || id == car.EjectToSpotMove?.Ptr)
                return true;
        }
        string path = move.GetPathName();
        return path.StartsWith("Batman_Batmobile_Moves.Eject.", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("Batman_Batmobile_Moves.Get_Out", StringComparison.OrdinalIgnoreCase);
    }

    private static FName? _headBone;

    internal static bool TryApplyEye(R3rdPersonCamera camera, RPawnPlayerBm batman,
        bool departing, ref Vector3? lastHeadOffset)
    {
        var mesh = batman.Mesh;
        var root = batman.Location;
        if (mesh?.IsValid == true)
        {
            var bone = _headBone ??= new FName("Bip01_Head");
            if (mesh.MatchRefBone(bone) >= 0)
            {
                var head = mesh.GetBoneLocation(bone);
                float distance = Vector3.DistanceSquared(head, root);
                if (float.IsFinite(distance) && distance > 1f && distance <= 400f * 400f)
                {
                    lastHeadOffset = head - root;
                    return BatmobileCameraNative.AnimationEye(camera.Ptr, head, batman.Rotation.Yaw);
                }
            }
        }
        // The mesh may not have ticked yet on the possession-change frame.
        if (!departing) return false;
        float eyeHeight = batman.BaseEyeHeight;
        var offset = lastHeadOffset ??
            (eyeHeight is >= 10f and <= 200f ? new Vector3(0, 0, eyeHeight) : (Vector3?)null);
        return offset is { } fallback &&
            BatmobileCameraNative.AnimationEye(camera.Ptr, root + fallback, batman.Rotation.Yaw);
    }
}

