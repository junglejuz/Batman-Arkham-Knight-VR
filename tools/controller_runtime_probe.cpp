// Autonomous real-loader/runtime validation. No game injection or registry edits.
#define XR_USE_GRAPHICS_API_D3D11
#define XR_USE_PLATFORM_WIN32
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <openxr/openxr.h>
#include <openxr/openxr_platform.h>
#include "../src/input/openxr_input.h"
#include <cstdio>
#include <cstring>

namespace {
bool report(const char* operation, XrResult result) {
    printf("%s: %d\n", operation, result); fflush(stdout);
    return XR_SUCCEEDED(result);
}
}
int main() {
    XrInstance instance = XR_NULL_HANDLE;
    XrInstanceCreateInfo info{XR_TYPE_INSTANCE_CREATE_INFO};
    strcpy_s(info.applicationInfo.applicationName, "AKVR controller validation");
    info.applicationInfo.apiVersion = XR_API_VERSION_1_0;
    const char* extensions[] = {XR_KHR_D3D11_ENABLE_EXTENSION_NAME};
    info.enabledExtensionCount = 1; info.enabledExtensionNames = extensions;
    if (!report("xrCreateInstance", xrCreateInstance(&info, &instance))) return 1;
    XrInstanceProperties properties{XR_TYPE_INSTANCE_PROPERTIES};
    if (report("xrGetInstanceProperties", xrGetInstanceProperties(instance, &properties)))
        printf("Runtime: %s version %u.%u.%u\n", properties.runtimeName,
            XR_VERSION_MAJOR(properties.runtimeVersion), XR_VERSION_MINOR(properties.runtimeVersion),
            XR_VERSION_PATCH(properties.runtimeVersion));
    akvr::input::Dispatch api{};
#define AKVR_PROBE_LOAD(name) api.name = &xr##name;
    AKVR_INPUT_FUNCTIONS(AKVR_PROBE_LOAD)
#undef AKVR_PROBE_LOAD
    akvr::input::OpenXRInput input(api);
    if (!input.prepare_instance(instance)) {
        report("Production action/binding setup FAILED", input.snapshot().result);
        input.release_instance(); xrDestroyInstance(instance); return 1;
    }
    puts("PASS: production action set, 13 actions, 26 Touch binding suggestions accepted by real runtime.");
    XrSystemGetInfo systemInfo{XR_TYPE_SYSTEM_GET_INFO};
    systemInfo.formFactor = XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY;
    XrSystemId system = XR_NULL_SYSTEM_ID;
    const XrResult systemResult = xrGetSystem(instance, &systemInfo, &system);
    report("xrGetSystem", systemResult);
    if (XR_FAILED(systemResult)) {
        puts("Session/tracking validation unavailable: no usable HMD system. Action setup passed; this is NOT a tracking pass.");
        input.release_instance(); xrDestroyInstance(instance);
        return systemResult == XR_ERROR_FORM_FACTOR_UNAVAILABLE ? 2 : 1;
    }
    PFN_xrGetD3D11GraphicsRequirementsKHR requirementsFn = nullptr;
    XrResult result = xrGetInstanceProcAddr(instance, "xrGetD3D11GraphicsRequirementsKHR",
        reinterpret_cast<PFN_xrVoidFunction*>(&requirementsFn));
    XrGraphicsRequirementsD3D11KHR requirements{XR_TYPE_GRAPHICS_REQUIREMENTS_D3D11_KHR};
    if (XR_SUCCEEDED(result)) result = requirementsFn(instance, system, &requirements);
    if (!report("D3D11 graphics requirements", result)) {
        input.release_instance(); xrDestroyInstance(instance); return 1;
    }
    IDXGIFactory1* factory = nullptr; IDXGIAdapter1* adapter = nullptr;
    ID3D11Device* device = nullptr; ID3D11DeviceContext* context = nullptr;
    HRESULT graphics = CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory));
    if (SUCCEEDED(graphics)) {
        for (UINT n = 0; factory->EnumAdapters1(n, &adapter) == S_OK; ++n) {
            DXGI_ADAPTER_DESC1 desc{}; adapter->GetDesc1(&desc);
            if (desc.AdapterLuid.HighPart == requirements.adapterLuid.HighPart &&
                desc.AdapterLuid.LowPart == requirements.adapterLuid.LowPart) break;
            adapter->Release(); adapter = nullptr;
        }
        if (adapter) graphics = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0,
            &requirements.minFeatureLevel, 1, D3D11_SDK_VERSION, &device, nullptr, &context);
        else graphics = E_FAIL;
    }
    int exitCode = 1;
    if (SUCCEEDED(graphics)) {
        XrGraphicsBindingD3D11KHR binding{XR_TYPE_GRAPHICS_BINDING_D3D11_KHR}; binding.device = device;
        XrSessionCreateInfo sessionInfo{XR_TYPE_SESSION_CREATE_INFO};
        sessionInfo.next = &binding; sessionInfo.systemId = system;
        XrSession session = XR_NULL_HANDLE;
        if (report("xrCreateSession", xrCreateSession(instance, &sessionInfo, &session))) {
            if (input.initialize(instance, session)) {
                puts("PASS: production action spaces and session attachment accepted. No physical tracking tested.");
                exitCode = 0;
            } else report("Production session input FAILED", input.snapshot().result);
            input.release_session(); xrDestroySession(session);
        }
    } else printf("D3D11 device creation failed: 0x%08lx\n", static_cast<unsigned long>(graphics));
    input.release_instance(); xrDestroyInstance(instance);
    if (context) context->Release();
    if (device) device->Release();
    if (adapter) adapter->Release();
    if (factory) factory->Release();
    return exitCode;
}
