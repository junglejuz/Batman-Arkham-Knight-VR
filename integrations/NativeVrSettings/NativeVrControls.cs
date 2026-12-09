using System;
using System.Reflection;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;
using Debug = BmSDK.Framework.Debug;

namespace AKVRNativeSettings;

public sealed class NativeVrControls : ScriptComponent<RGFxMovieUI_PauseOptionsGame>
{
    private const int Ready = 32000;
    private const int FirstSetting = 32001;
    private const int HandSmoothing = 12;
    private const int DualTakedownCamera = 13;
    private const int BlueHighlight = 14;
    private const int SettingCount = BlueHighlight + 1;
    private const int FirstSliderReadout = 32020;
    private const int FirstSlider = 1;
    private readonly int[] _initial = new int[SettingCount];
    private readonly int[] _sliderEdits = { -1, -1, -1, -1 };
    private bool _acceptEdits;
    private GetSetting? _get;
    private RequestSetting? _request;
    private ReadSlider? _readSlider;
    private static bool _registered;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetSetting(int setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RequestSetting(int setting, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadSlider(int setting, int position);

    internal static bool AttachToSettingsPage(RGFxMovieUI_PauseOptionsGame page)
    {
        if (!_registered)
        {
            // These three stock functions already contain UnrealScript bytecode.
            // Register only when the verified VR page exists, without changing function flags.
            var manager = typeof(Script).Assembly.GetType("BmSDK.Framework.Redirection.RedirectManager");
            var local = manager?.GetField("Local", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var cache = local?.GetType().GetMethod("CacheRedirectors", new[] { typeof(Type), typeof(Type) });
            if (cache == null) return false;
            cache.Invoke(local, new object[] { typeof(NativeVrControls), typeof(RGFxMovieUI_PauseOptionsGame) });
            _registered = true;
        }
        if (!page.HasScriptComponent<NativeVrControls>()) page.AttachScriptComponent<NativeVrControls>();
        return true;
    }

    public override void OnAttach()
    {
        nint runtime = GetModuleHandleW("dinput8Hooked.dll");
        if (runtime == 0 ||
            !NativeLibrary.TryGetExport(runtime, "akvr_native_settings_version", out var version) ||
            Marshal.GetDelegateForFunctionPointer<GetVersion>(version)() != 2 ||
            !NativeLibrary.TryGetExport(runtime, "akvr_native_settings_get", out var get) ||
            !NativeLibrary.TryGetExport(runtime, "akvr_native_settings_request", out var request))
        {
            Debug.Log("AKVR VR Settings: settings runtime ABI unavailable");
            return;
        }
        _get = Marshal.GetDelegateForFunctionPointer<GetSetting>(get);
        _request = Marshal.GetDelegateForFunctionPointer<RequestSetting>(request);
        if (NativeLibrary.TryGetExport(runtime, "akvr_native_settings_slider_readout", out var readSlider))
            _readSlider = Marshal.GetDelegateForFunctionPointer<ReadSlider>(readSlider);
        Debug.Log("AKVR VR Settings: native setting controls connected");
    }

    [ComponentRedirect(nameof(RGFxMovieUI_PauseOptionsGame.XI_Get))]
    private int ReadSetting(int id, FString type)
    {
        if (id == Ready)
        {
            if (_get == null || _get(DualTakedownCamera) < 0) return 0;
            _acceptEdits = false;
            Array.Fill(_sliderEdits, -1);
            for (int i = 0; i < SettingCount; ++i) _initial[i] = i == BlueHighlight ? TakedownHighlight.Setting : _get(i);
            return 1;
        }
        int slider = id - FirstSliderReadout;
        if (slider >= 0 && slider < 3)
            return _readSlider?.Invoke(slider + FirstSlider, _sliderEdits[slider]) ?? -1;
        int setting = id - FirstSetting;
        if (setting == BlueHighlight) return TakedownHighlight.Setting;
        return setting >= 0 && setting < SettingCount
            ? Math.Max(0, _get?.Invoke(setting) ?? 0) : Owner.XI_Get(id, type);
    }

    [ComponentRedirect(nameof(RGFxMovieUI_PauseOptionsGame.XI_GetDefault))]
    private int ReadOpeningValue(int id, FString type)
    {
        int setting = id - FirstSetting;
        return setting >= 0 && setting < SettingCount ? _initial[setting] : Owner.XI_GetDefault(id, type);
    }

    [ComponentRedirect(nameof(RGFxMovieUI_PauseOptionsGame.XI_Set))]
    private void WriteSetting(int id, FString type, int value)
    {
        if (id == Ready)
        {
            _acceptEdits = (value == 1 && _request != null);
            return;
        }
        int setting = id - FirstSetting;
        if (setting < 0 || setting >= SettingCount)
        {
            Owner.XI_Set(id, type, value);
            return;
        }
        // The native slider sends its opening value once while constructing its handle.
        if (!_acceptEdits) return;

        if (setting == BlueHighlight)
        {
            TakedownHighlight.SetEnabled(value == 1);
            return;
        }

        int slider = setting == HandSmoothing ? 3 : setting - FirstSlider;
        if (setting == HandSmoothing || slider is >= 0 and < 3)
        {
            int previous = _sliderEdits[slider];
            if (value == (previous < 0 ? _initial[setting] : previous)) return;
            if (_request?.Invoke(setting, value) == 1) _sliderEdits[slider] = value;
            return;
        }
        _request?.Invoke(setting, value);
    }
}
