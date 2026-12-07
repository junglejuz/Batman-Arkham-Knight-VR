using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;
using BmSDK.GFxUI;

namespace AKVRRoomscale;

internal enum ForearmMissionMode { MostWanted, ArChallenges }

[Script]
public sealed unsafe class ForearmMissionWheel : Script
{
    internal readonly record struct Selection(string? Wheel, string? Mission, int Extra = 0);
    private readonly record struct WheelItem(string Name, string Action, int Id, float Angle, bool Waypointed, bool Intel);
    private static readonly List<WheelItem> Items = new(16);
    private static RGFxMovieMissionWheel? _active;
    private static string _wheel = "";
    private static delegate* unmanaged<int, float*, float*, uint*, int> _readInput;
    private static bool _wasHeld;
    private static uint _lastConfirm;
    private static float _magnitude, _flashAngle;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);

    public override void Main()
    {
        foreach (var name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
        {
            var module = GetModuleHandleW(name);
            if (module != 0 && NativeLibrary.TryGetExport(module, "akvr_forearm_mission_input", out var export))
            {
                _readInput = (delegate* unmanaged<int, float*, float*, uint*, int>)export;
                break;
            }
        }
    }

    internal static Selection Sample(RGFxMovieMissionWheel movie, int hand)
    {
        if (_readInput == null || _active?.Ptr != movie.Ptr) return default;
        float x, y;
        uint confirm;
        bool held = _readInput(hand, &x, &y, &confirm) != 0;
        if (!held)
        {
            _wasHeld = false;
            _magnitude = 0;
            return default;
        }
        _magnitude = Math.Clamp(MathF.Sqrt(x*x + y*y), 0, 1);
        _flashAngle = WheelAngle(x, y);
        bool pressed = _wasHeld && confirm != _lastConfirm;
        _wasHeld = true;
        _lastConfirm = confirm;
        if (!pressed) return default;

        if (_magnitude <= .7f)
            return _wheel.StartsWith("AR_Sub_", StringComparison.Ordinal) ? new("AR_Category", null) : default;

        WheelItem selected = default;
        float closest = float.PositiveInfinity;
        foreach (var item in Items)
        {
            // Match OverMission's wrap and tie handling so the stick selects the displayed item.
            float distance = MathF.Min(MathF.Abs(_flashAngle - item.Angle), MathF.Abs(_flashAngle - (item.Angle + MathF.Tau)));
            if (distance >= closest) continue;
            selected = item;
            closest = distance;
        }
        if (selected.Action is null) return default;
        if (selected.Action.StartsWith("ExpandCategory|", StringComparison.Ordinal))
            return new($"AR_Sub_{selected.Action["ExpandCategory|".Length..]}{selected.Id}", null);
        if (!selected.Action.StartsWith("SetMission", StringComparison.Ordinal)) return default;
        string mission = selected.Name == "MainPath" ? "Game" : selected.Name;
        int extra = mission == "Penguin" && selected.Intel && !selected.Waypointed ? 1 : 0;
        return new(null, mission, extra);
    }

    private static float WheelAngle(float x, float y)
    {
        float angle = MathF.Atan2(x, y);
        return angle < 0 ? angle + MathF.Tau : angle;
    }

    internal static void Close(RGFxMovieMissionWheel movie)
    {
        if (_active?.Ptr != movie.Ptr) return;
        if (_readInput != null) _readInput(-1, null, null, null);
        _active = null;
        _magnitude = 0;
        _wasHeld = false;
        Items.Clear();
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.AddItems))]
    private static void AddItems(RGFxMovieMissionWheel movie, TArray<RGFxMovieMissionWheel.FMission_Data> items)
    {
        if (_active?.Ptr == movie.Ptr)
        {
            foreach (var item in items)
            {
                if (item.LayoutOnly || (!item.Unlocked && (_wheel == "MW" || _wheel == "MW_DLC"))) continue;
                Items.Add(new(item.Name.ToString(), item.Action.ToString(), item.Id, item.Angle * (MathF.PI / 180f), item.Waypointed, item.Intel));
            }
        }
        movie.AddItems(items);
    }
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

    internal static void Open(RGFxMovieMissionWheel movie, ForearmMissionMode mode, string? wheel)
    {
        _active = movie;
        _wheel = wheel ?? (mode == ForearmMissionMode.MostWanted ? "MW" : "AR_Category");
        Items.Clear();
        _magnitude = 0;
        _wasHeld = false;
        using var type = new FString(_wheel);
        using var wheels = new TArray<FString>(1) { type };
        var story = movie.SSMan;
        int knightfall = story is { IsValid: true } ? (int)story.GetKnightfallState() : 0;
        int mid = story is { IsValid: true } ? story.GetMidKnightfall() : 0;
        movie.InitFlash(type, wheels, knightfall, mid, false, false, false, false);
    }

    private static bool _committing;

    internal static void Commit(RGFxMovieMissionWheel movie, FString mission, int extra)
    {
        if (_active?.Ptr != movie.Ptr) return;
        _committing = true;
        try { movie.XI_ToggleMission(mission, extra); }
        finally { _committing = false; }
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
        using var axes = new TArray<float>(4) { _magnitude, MathF.Tau - _flashAngle, 0f, 0f };
        movie.SetVariableFloatArray(path, 0, axes);
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_bUsingDPad))]
    private static void UsePad(RGFxMovieMissionWheel movie, FString targetBase)
    {
        if (!IsPreview(movie))
        {
            movie.XI_bUsingDPad(targetBase);
            return;
        }
        using var path = new FString($"{targetBase}.bUsingDPad");
        movie.SetVariableBool(path, true);
    }

    [Redirect(typeof(RGFxMovieMissionWheel), nameof(RGFxMovieMissionWheel.XI_ToggleMission))]
    private static void SelectMission(RGFxMovieMissionWheel movie, FString mission, int extra)
    {
        if (!IsPreview(movie) || (_committing && _active?.Ptr == movie.Ptr))
            movie.XI_ToggleMission(mission, extra);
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
