using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.GFxUI;
using Debug = BmSDK.Framework.Debug;

namespace AKVRNativeSettings;

internal sealed class PackagedPauseMenu(byte[] blankMovie)
{
    private const string RootHash = "A157D8F42816541FCEBCF118C6A468679B04204E04D4398C7F0E40DA9A02307D";
    // 2026-12-04: + the PICTURE SHARPENING (LIVE) row (id 32012, under DLSS MODEL); the two disabled rows moved to 32013 / 32014
    private const string SettingsMovieHash = "9DA000B2422192DCF3A75B40F075078D6E26A4BF3B0040D57FB7054A80DB46FC";
    private const long SettingsMovieBytes = 30449;
    private const string GameOptionsHash = "106EC43FC95C362AF66D16660A0F95C9C710419C8F65DB28FF4A387FCBE40F88";
    private const int VrSettingsButton = 31001;
    private const int GameOptionsButton = 3;
    private const int GameOptionsScreen = 1;
    private const int VrSettingsScreen = 4;
    private SwfMovie? _blankAsset;
    private bool _cloneAttempted;
    private nint _verifiedRoot;
    private int _previousStockButton;

    internal static PackagedPauseMenu? Load(string directory)
    {
        var file = new FileInfo(Path.Combine(directory, "akn", "br-options", "VrSettings.gfx"));
        if (!file.Exists || file.Length != SettingsMovieBytes)
        {
            Debug.Log("AKVR VR Settings: blank native page asset missing or invalid");
            return null;
        }
        byte[] payload = File.ReadAllBytes(file.FullName);
        if (!HasHash(payload, SettingsMovieHash)) return null;
        return new PackagedPauseMenu(payload);
    }

    internal void OnPauseMovieChanged(RGFxMovieUI_PauseBase? movie)
    {
        _verifiedRoot = 0;
        _previousStockButton = 0;
        if (movie?.MovieInfo is not { IsValid: true } asset) return;
        if (_blankAsset is { IsValid: true } blank && blank.Ptr == asset.Ptr)
        {
            if (movie is RGFxMovieUI_PauseOptionsGame options &&
                !NativeVrControls.AttachToSettingsPage(options))
                Debug.Log("AKVR VR Settings: local settings callbacks could not be registered");
            movie.SetPrompts(RGFxMovieUI.UIPromptType.UIPT_OptionAB);
            Debug.Log("AKVR VR Settings: native settings page opened");
            return;
        }
        if (movie is RGFxMovieUI_Pause && HasHash(asset.RawData.AsSpan(), RootHash))
            _verifiedRoot = movie.Ptr;
    }

    internal void ObserveSelection(RGFxMovieUI_Pause pause)
    {
        if (_verifiedRoot != pause.Ptr) return;
        int selected = pause.SavedButtonId;
        if (selected != VrSettingsButton)
        {
            _previousStockButton = selected;
            return;
        }
        pause.SavedButtonId = _previousStockButton;
        OpenBlankPage(pause);
    }

    private void OpenBlankPage(RGFxMovieUI_Pause pause)
    {
        var screens = pause.PauseScreens;
        if (screens.Count != 7 || pause.GoSubScreen > 0)
        {
            Debug.Log("AKVR VR Settings: stock pause screen table or transition changed");
            return;
        }

        var stock = screens[GameOptionsScreen];
        var slot = screens[VrSettingsScreen];
        if (stock.TheMovieInstance is not { IsValid: true } template ||
            stock.TheClass is not { IsValid: true } pageClass ||
            pageClass.Ptr != RGFxMovieUI_PauseOptionsGame.StaticClass().Ptr ||
            (slot.TheMovieInstance is { IsValid: true } && slot.TheMovieInstance.Ptr != _blankAsset?.Ptr) ||
            (slot.TheClass is { IsValid: true } && slot.TheClass.Ptr != pageClass.Ptr) ||
            !PreparePage(template))
        {
            Debug.Log("AKVR VR Settings: could not prepare the independent blank page");
            return;
        }

        screens[VrSettingsScreen] = new RGFxMovieUI_PauseBase.FScreenDef
        {
            TheClass = pageClass,
            TheMovieInstance = _blankAsset!
        };

        // Use the stock Game Options outro and its confirmation sound. Redirect
        // the pending screen index before the GS movie's XI_OnOut opens it.
        pause.XI_OnClicked(GameOptionsButton);
        if (pause.IsValid && pause.GoSubScreen == GameOptionsScreen)
        {
            pause.GoSubScreen = VrSettingsScreen;
            Debug.Log("AKVR VR Settings: queued the blank page through the native options transition");
        }
        else
        {
            Debug.Log("AKVR VR Settings: stock options transition did not queue the expected screen");
        }
    }

    private bool PreparePage(SwfMovie template)
    {
        if (_blankAsset is { IsValid: true }) return true;
        if (_cloneAttempted) return false;
        var stock = template.RawData.AsSpan();
        if (!HasHash(stock, GameOptionsHash)) return false;

        _cloneAttempted = true;
        var asset = new SwfMovie(template.Outer, "AKVRBlankVRSettings", Template: template);
        var raw = asset.RawData;
        var target = raw.AsSpan();
        if (!HasHash(target, GameOptionsHash) ||
            Unsafe.AreSame(ref stock[0], ref target[0])) return false;

        if (raw.Count < blankMovie.Length)
            raw.Push(new byte[blankMovie.Length - raw.Count]);
        else
            raw.Pop(raw.Count - blankMovie.Length);
        blankMovie.AsSpan().CopyTo(raw.AsSpan());
        asset.AddToRoot();
        _blankAsset = asset;
        return true;
    }

    private static bool HasHash(ReadOnlySpan<byte> bytes, string expected) =>
        Convert.ToHexString(SHA256.HashData(bytes)) == expected;
}
