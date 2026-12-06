// Optional local integration for J_axon's FPVBatmobile. Put beside the original
// script and call Apply only after its final camera/history writes. No effect
// without a running AKVR headset session; never LoadLibrary an arbitrary proxy.
using System;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.Framework;

namespace FPVBatmobile;

internal static class AkvrCameraBridge
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FinalizeCamera(IntPtr camera, int nativeAim,
        float vehiclePitch, float vehicleYaw, float vehicleRoll);

    private static FinalizeCamera? _finalize;
    private static bool _resolved, _confirmed;

    internal static void Apply(IntPtr camera, bool nativeAim, float vehiclePitch,
        float vehicleYaw, float vehicleRoll)
    {
        if (!_resolved)
        {
            _resolved = true;
            foreach (var name in new[] { "dinput8Hooked.dll", "dinput8.dll", "version.dll" })
            {
                var module = GetModuleHandleW(name);
                if (module == IntPtr.Zero) continue;
                var proc = GetProcAddress(module, "akvr_script_camera_finalize");
                if (proc == IntPtr.Zero) continue;
                _finalize = Marshal.GetDelegateForFunctionPointer<FinalizeCamera>(proc);
                break;
            }
            if (_finalize == null)
                Debug.Log("FPVBatmobile: optional AKVR camera bridge unavailable; using original camera.");
        }
        if (_finalize == null) return;
        if (_finalize(camera, nativeAim ? 1 : 0, vehiclePitch, vehicleYaw, vehicleRoll) != 0 && !_confirmed)
        {
            _confirmed = true;
            Debug.Log("FPVBatmobile: AKVR head tracking active after script camera, with decoupled look pitch and physical chassis tilt.");
        }
    }
}
