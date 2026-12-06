using System;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;
using BmSDK.GFxUI;

namespace AKVRRoomscale;

internal enum ForearmMissionMode { MostWanted, ArChallenges }

[Script]
public sealed class ForearmMissionWheel : Script
{
    internal static SwfMovie? FindMovie(RPlayerController pc)
    {
        if (pc.MissionWheelMovie?.MovieInfo is { IsValid: true } loaded) return loaded;
        using var path = new FString("MissionWheel.MissionWheel");
        var asset = GameObject.DynamicLoadObject(path, SwfMovie.StaticClass(), true) as SwfMovie;
        if (asset is { IsValid: true }) return asset;
        using var cookedPath = new FString("BmGame.MissionWheel.MissionWheel");
        return GameObject.DynamicLoadObject(cookedPath, SwfMovie.StaticClass(), true) as SwfMovie;
    }

    internal static void Initialize(RGFxMovieMissionWheel movie, RPlayerController pc, ForearmMissionMode mode)
    {
        var rgi = pc.GetRGI();
        var gri = pc.GetGRI();
        var flags = pc.GetFlagManager();
        if (rgi is not { IsValid: true } || gri is not { IsValid: true } || flags is not { IsValid: true })
            throw new InvalidOperationException("mission wheel game data unavailable");
        using var availability = new FString(mode == ForearmMissionMode.MostWanted
            ? "MostWantedWheelAvailable" : "ChallengeWheelAvailable");
        if (!flags.GetGlobalFlag(availability)) throw new InvalidOperationException("wheel has not unlocked");

        // The stock Init also changes world audio, pause state, and the controller's menu ownership.
        movie.RGI = rgi;
        movie.GRI = gri;
        movie.CMan = rgi.ChallengeManager;
        movie.SSMan = rgi.GetSideStoryManager();
        movie.FlagMan = flags;
        movie.bIsPC = true;
        movie.SetTimingMode(GFxMoviePlayer.GFxTimingMode.TM_Real);
    }

    internal static void Open(RGFxMovieMissionWheel movie, ForearmMissionMode mode)
    {
        using var type = new FString(mode == ForearmMissionMode.MostWanted ? "MW" : "AR_Category");
        using var wheels = new TArray<FString>(1) { type };
        var story = movie.SSMan;
        int knightfall = story is { IsValid: true } ? (int)story.GetKnightfallState() : 0;
        int mid = story is { IsValid: true } ? story.GetMidKnightfall() : 0;
        movie.InitFlash(type, wheels, knightfall, mid, false, false, false, false);
    }

    private static bool IsPreview(RGFxMovieMissionWheel movie) => movie.Outer is RGauntletProjector;

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_GetStickAngMag))]
    private static void ReadStick(RGFxMovieMissionWheel movie, FString targetBase)
    {
        if (!IsPreview(movie))
        {
            movie.XI_GetStickAngMag(targetBase);
            return;
        }
        using var path = new FString($"{targetBase}.m_aStickAngMag");
        using var neutral = new TArray<float>(4) { 0f, 0f, 0f, 0f };
        movie.SetVariableFloatArray(path, 0, neutral);
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_ToggleMission))]
    private static void SelectMission(RGFxMovieMissionWheel movie, FString mission, int extra)
    {
        if (!IsPreview(movie)) movie.XI_ToggleMission(mission, extra);
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_RequestClose))]
    private static void RequestClose(RGFxMovieMissionWheel movie)
    {
        if (!IsPreview(movie)) movie.XI_RequestClose();
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_LastHighlight))]
    private static void SaveHighlight(RGFxMovieMissionWheel movie, FString type, FString mission)
    {
        if (!IsPreview(movie)) movie.XI_LastHighlight(type, mission);
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_SetMWWheelDefaultType))]
    private static void SaveDefaultWheel(RGFxMovieMissionWheel movie, FString type)
    {
        if (!IsPreview(movie)) movie.XI_SetMWWheelDefaultType(type);
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_ClearNewFlag))]
    private static void ClearNewFlag(RGFxMovieMissionWheel movie, FString mission, bool oneShot)
    {
        if (!IsPreview(movie)) movie.XI_ClearNewFlag(mission, oneShot);
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_ClearCompleteAnim))]
    private static void ClearComplete(RGFxMovieMissionWheel movie, FString mission)
    {
        if (!IsPreview(movie)) movie.XI_ClearCompleteAnim(mission);
    }
}
