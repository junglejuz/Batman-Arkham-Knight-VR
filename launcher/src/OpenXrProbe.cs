using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AkvrLauncher
{
    internal enum ProbeOutcome { Ready, NoHeadset, RuntimeError, TimedOut, Skipped }

    internal sealed class ProbeResult
    {
        public ProbeOutcome Outcome;
        public string Stage = "";        // how far the check got
        public int XrResult;             // last OpenXR result code
        public string RuntimeName = "";  // as the runtime reports itself
        public string SystemName = "";   // the headset, e.g. "Oculus Quest 3"
        public string Detail = "";
        public long Ms;

        public string Summary
        {
            get
            {
                switch (Outcome)
                {
                    case ProbeOutcome.Ready: return string.IsNullOrEmpty(SystemName) ? "headset found" : SystemName;
                    case ProbeOutcome.NoHeadset: return "no headset connected";
                    case ProbeOutcome.TimedOut: return "the VR runtime did not answer (" + Stage + ")";
                    case ProbeOutcome.Skipped: return "not checked";
                    default: return OpenXrProbe.ResultName(XrResult) + " at " + Stage;
                }
            }
        }
    }

    /// <summary>
    /// Asks the OpenXR runtime the game will use whether a headset is there, the way the game's own loader does:
    /// load the runtime from its manifest, xrCreateInstance, xrGetSystem(HMD), then destroy. No session, no rendering.
    /// It runs in a child process (this exe with --xr-probe) so a runtime that hangs or crashes cannot take the
    /// launcher down, and so nothing of the runtime stays loaded in the launcher while the game runs.
    /// </summary>
    internal static class OpenXrProbe
    {
        const int XR_SUCCESS = 0;
        const int XR_ERROR_EXTENSION_NOT_PRESENT = -9;
        const int XR_ERROR_FORM_FACTOR_UNAVAILABLE = -35;
        const int XR_TYPE_INSTANCE_CREATE_INFO = 3, XR_TYPE_SYSTEM_GET_INFO = 4, XR_TYPE_SYSTEM_PROPERTIES = 5, XR_TYPE_INSTANCE_PROPERTIES = 32;
        const int XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY = 1;
        static ulong XrVersion(ulong major, ulong minor, ulong patch) => (major << 48) | (minor << 32) | patch;

        static readonly Dictionary<int, string> Names = new Dictionary<int, string>
        {
            { 0, "XR_SUCCESS" }, { -1, "XR_ERROR_VALIDATION_FAILURE" }, { -2, "XR_ERROR_RUNTIME_FAILURE" }, { -3, "XR_ERROR_OUT_OF_MEMORY" },
            { -4, "XR_ERROR_API_VERSION_UNSUPPORTED" }, { -6, "XR_ERROR_INITIALIZATION_FAILED" }, { -7, "XR_ERROR_FUNCTION_UNSUPPORTED" },
            { -9, "XR_ERROR_EXTENSION_NOT_PRESENT" }, { -13, "XR_ERROR_INSTANCE_LOST" }, { -34, "XR_ERROR_FORM_FACTOR_UNSUPPORTED" },
            { -35, "XR_ERROR_FORM_FACTOR_UNAVAILABLE" }, { -51, "XR_ERROR_RUNTIME_UNAVAILABLE" },
        };
        public static string ResultName(int r) => Names.TryGetValue(r, out var n) ? n : "XrResult " + r;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int NegotiateFn(IntPtr loaderInfo, IntPtr runtimeRequest);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetInstanceProcAddrFn(ulong instance, IntPtr name, out IntPtr function);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateInstanceFn(IntPtr createInfo, out ulong instance);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetSystemFn(ulong instance, IntPtr getInfo, out ulong systemId);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetSystemPropertiesFn(ulong instance, ulong systemId, IntPtr properties);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetInstancePropertiesFn(ulong instance, IntPtr properties);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DestroyInstanceFn(ulong instance);

        // ---- parent side -----------------------------------------------------------------------------------

        public static async Task<ProbeResult> RunAsync(XrRuntime rt, int timeoutMs, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            string outFile = Path.Combine(Path.GetTempPath(), "akvr-xrprobe-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
            var res = new ProbeResult { Outcome = ProbeOutcome.RuntimeError, Stage = "start" };
            if (rt == null || !File.Exists(rt.Json)) { res.Detail = "no OpenXR runtime manifest"; return res; }
            try
            {
                var psi = new ProcessStartInfo(AppInfo.ExePath, "--xr-probe " + ProcUtil.Quote(rt.Json) + " " + ProcUtil.Quote(outFile))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(rt.Json),
                };
                using (var p = Process.Start(psi))
                {
                    while (!p.WaitForExit(100))
                    {
                        if (ct.IsCancellationRequested || sw.ElapsedMilliseconds > timeoutMs)
                        {
                            try { p.Kill(); } catch { }
                            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                            res = ReadOut(outFile) ?? res;
                            res.Outcome = ProbeOutcome.TimedOut;
                            res.Ms = sw.ElapsedMilliseconds;
                            Log.Warn($"headset check timed out after {res.Ms} ms at stage '{res.Stage}'");
                            return res;
                        }
                        await Task.Delay(150);
                    }
                    var r = ReadOut(outFile);
                    if (r == null)
                    {
                        res.Detail = "the check stopped without an answer (exit code 0x" + p.ExitCode.ToString("X8") + ")";
                        res.Ms = sw.ElapsedMilliseconds;
                        return res;
                    }
                    r.Ms = sw.ElapsedMilliseconds;
                    Log.Info($"headset check: {r.Outcome} ({r.Summary}; runtime '{r.RuntimeName}'; {r.Ms} ms)");
                    return r;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { res.Detail = e.Message; return res; }
            finally { try { File.Delete(outFile); } catch { } }
        }

        static ProbeResult ReadOut(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                var j = Json.Parse(File.ReadAllText(file));
                if (j == null) return null;
                var r = new ProbeResult
                {
                    Stage = Json.Str(j, "stage") ?? "",
                    RuntimeName = Json.Str(j, "runtime") ?? "",
                    SystemName = Json.Str(j, "system") ?? "",
                    Detail = Json.Str(j, "detail") ?? "",
                };
                int.TryParse(Json.Str(j, "xr") ?? "0", out r.XrResult);
                switch (Json.Str(j, "outcome"))
                {
                    case "ready": r.Outcome = ProbeOutcome.Ready; break;
                    case "noheadset": r.Outcome = ProbeOutcome.NoHeadset; break;
                    default: r.Outcome = ProbeOutcome.RuntimeError; break;
                }
                return r;
            }
            catch { return null; }
        }

        // ---- child side (AKVR-Launcher.exe --xr-probe <manifest> <out>) --------------------------------------

        static string _out;
        static readonly Dictionary<string, object> State = new Dictionary<string, object> { { "outcome", "error" }, { "stage", "start" }, { "xr", "0" } };

        static void Save(string stage = null)
        {
            if (stage != null) State["stage"] = stage;
            try { if (_out != null) File.WriteAllText(_out, Json.Write(State)); } catch { }
        }

        public static int RunChild(string manifest, string outFile)
        {
            _out = outFile;
            Native.SetErrorMode(Native.SEM_FAILCRITICALERRORS | Native.SEM_NOGPFAULTERRORBOX);
            var allocs = new List<IntPtr>();
            IntPtr A(int size) { IntPtr p = Marshal.AllocHGlobal(size); for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0); allocs.Add(p); return p; }
            IntPtr Ansi(string s) { IntPtr p = Marshal.StringToHGlobalAnsi(s); allocs.Add(p); return p; }
            void WriteChars(IntPtr basePtr, int offset, string s, int max)
            {
                var b = Encoding.UTF8.GetBytes(s);
                int n = Math.Min(b.Length, max - 1);
                Marshal.Copy(b, 0, basePtr + offset, n);
            }
            string ReadChars(IntPtr basePtr, int offset, int max)
            {
                var b = new byte[max];
                Marshal.Copy(basePtr + offset, b, 0, max);
                int n = Array.IndexOf(b, (byte)0);
                return Encoding.UTF8.GetString(b, 0, n < 0 ? max : n);
            }

            try
            {
                Save("manifest");
                var j = Json.Parse(File.ReadAllText(manifest));
                string lib = Json.Str(Json.Get(j, "runtime"), "library_path");
                if (string.IsNullOrEmpty(lib)) { State["detail"] = "manifest has no library_path"; Save(); return 1; }
                if (!Path.IsPathRooted(lib)) lib = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manifest)), lib));

                Save("load runtime");
                Native.SetDllDirectoryW(Path.GetDirectoryName(lib));
                IntPtr module = Native.LoadLibraryExW(lib, IntPtr.Zero, Native.LOAD_WITH_ALTERED_SEARCH_PATH);
                if (module == IntPtr.Zero) { State["detail"] = "could not load " + lib + " (error " + Marshal.GetLastWin32Error() + ")"; Save(); return 1; }

                Save("negotiate");
                GetInstanceProcAddrFn gipa = null;
                IntPtr negPtr = Native.GetProcAddress(module, "xrNegotiateLoaderRuntimeInterface");
                if (negPtr != IntPtr.Zero)
                {
                    var neg = Marshal.GetDelegateForFunctionPointer<NegotiateFn>(negPtr);
                    IntPtr info = A(40), req = A(40);
                    Marshal.WriteInt32(info, 0, 1);              // XR_LOADER_INTERFACE_STRUCT_LOADER_INFO
                    Marshal.WriteInt32(info, 4, 1);              // XR_LOADER_INFO_STRUCT_VERSION
                    Marshal.WriteInt64(info, 8, 40);             // structSize
                    Marshal.WriteInt32(info, 16, 1);             // minInterfaceVersion
                    Marshal.WriteInt32(info, 20, 1);             // maxInterfaceVersion (XR_CURRENT_LOADER_RUNTIME_VERSION)
                    Marshal.WriteInt64(info, 24, (long)XrVersion(1, 0, 0));
                    Marshal.WriteInt64(info, 32, (long)XrVersion(1, 0x3ff, 0xfff));
                    Marshal.WriteInt32(req, 0, 3);               // XR_LOADER_INTERFACE_STRUCT_RUNTIME_REQUEST
                    Marshal.WriteInt32(req, 4, 1);               // XR_RUNTIME_INFO_STRUCT_VERSION
                    Marshal.WriteInt64(req, 8, 40);
                    int nr = neg(info, req);
                    State["xr"] = nr.ToString();
                    if (nr != XR_SUCCESS) { State["detail"] = "the runtime refused the loader handshake"; Save(); return 1; }
                    IntPtr g = Marshal.ReadIntPtr(req, 32);
                    if (g != IntPtr.Zero) gipa = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrFn>(g);
                }
                if (gipa == null)
                {
                    IntPtr g = Native.GetProcAddress(module, "xrGetInstanceProcAddr");
                    if (g == IntPtr.Zero) { State["detail"] = "not an OpenXR runtime (no xrNegotiateLoaderRuntimeInterface)"; Save(); return 1; }
                    gipa = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrFn>(g);
                }

                T Fn<T>(ulong inst, string name) where T : class
                {
                    IntPtr n = Ansi(name);
                    int r = gipa(inst, n, out IntPtr f);
                    return r == XR_SUCCESS && f != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(f) : null;
                }

                var create = Fn<CreateInstanceFn>(0, "xrCreateInstance");
                if (create == null) { State["detail"] = "xrCreateInstance missing"; Save(); return 1; }

                // XrInstanceCreateInfo, laid out by hand (x64): see openxr.h
                IntPtr ci = A(328);
                Marshal.WriteInt32(ci, 0, XR_TYPE_INSTANCE_CREATE_INFO);
                WriteChars(ci, 24, "AKVR Launcher headset check", 128);     // applicationInfo.applicationName
                Marshal.WriteInt32(ci, 152, 1);                              // applicationVersion
                WriteChars(ci, 156, "AKVR", 128);                            // engineName
                Marshal.WriteInt32(ci, 284, 1);                              // engineVersion
                Marshal.WriteInt64(ci, 288, (long)XrVersion(1, 0, 0));       // apiVersion
                IntPtr ext = A(8);
                Marshal.WriteIntPtr(ext, 0, Ansi("XR_KHR_D3D11_enable"));    // what the game asks for too
                Marshal.WriteInt32(ci, 312, 1);
                Marshal.WriteIntPtr(ci, 320, ext);

                Save("xrCreateInstance");
                int cr = create(ci, out ulong instance);
                if (cr == XR_ERROR_EXTENSION_NOT_PRESENT)
                {
                    Marshal.WriteInt32(ci, 312, 0);
                    Marshal.WriteIntPtr(ci, 320, IntPtr.Zero);
                    cr = create(ci, out instance);
                    State["d3d11"] = "missing";
                }
                State["xr"] = cr.ToString();
                if (cr != XR_SUCCESS) { State["detail"] = "xrCreateInstance failed"; Save(); return 1; }

                try
                {
                    var instProps = Fn<GetInstancePropertiesFn>(instance, "xrGetInstanceProperties");
                    if (instProps != null)
                    {
                        IntPtr ip = A(256);
                        Marshal.WriteInt32(ip, 0, XR_TYPE_INSTANCE_PROPERTIES);
                        if (instProps(instance, ip) == XR_SUCCESS)
                        {
                            ulong v = (ulong)Marshal.ReadInt64(ip, 16);
                            State["runtime"] = ReadChars(ip, 24, 128) + $" {v >> 48}.{(v >> 32) & 0xffff}.{v & 0xffffffff}";
                        }
                    }

                    var getSystem = Fn<GetSystemFn>(instance, "xrGetSystem");
                    if (getSystem == null) { State["detail"] = "xrGetSystem missing"; Save(); return 1; }
                    IntPtr gi = A(24);
                    Marshal.WriteInt32(gi, 0, XR_TYPE_SYSTEM_GET_INFO);
                    Marshal.WriteInt32(gi, 16, XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY);
                    Save("xrGetSystem");
                    int sr = getSystem(instance, gi, out ulong system);
                    State["xr"] = sr.ToString();
                    if (sr == XR_ERROR_FORM_FACTOR_UNAVAILABLE) { State["outcome"] = "noheadset"; Save(); return 2; }
                    if (sr != XR_SUCCESS) { State["detail"] = "xrGetSystem failed"; Save(); return 1; }

                    var props = Fn<GetSystemPropertiesFn>(instance, "xrGetSystemProperties");
                    if (props != null)
                    {
                        IntPtr sp = A(512);
                        Marshal.WriteInt32(sp, 0, XR_TYPE_SYSTEM_PROPERTIES);
                        if (props(instance, system, sp) == XR_SUCCESS)
                        {
                            State["system"] = ReadChars(sp, 28, 256);
                            State["vendor"] = Marshal.ReadInt32(sp, 24).ToString("X");
                            State["max_swapchain"] = Marshal.ReadInt32(sp, 288) + "x" + Marshal.ReadInt32(sp, 284);
                        }
                    }
                    State["outcome"] = "ready";
                    Save("done");
                    return 0;
                }
                finally
                {
                    try { Fn<DestroyInstanceFn>(instance, "xrDestroyInstance")?.Invoke(instance); } catch { }
                    Save();
                }
            }
            catch (Exception e)
            {
                State["detail"] = e.GetType().Name + ": " + e.Message;
                Save();
                return 1;
            }
            finally
            {
                foreach (var p in allocs) Marshal.FreeHGlobal(p);
            }
        }
    }
}
