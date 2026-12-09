// Arkham Knight VR panel preview (KNIGHTPANEL 2026-12-09, after the Assassin's Creed and Batman City previews): draws the real
// in-headset panel (src/panel/knight_panel_ui.cpp + knight_panel_look.hpp) without the game, with sample values, into a 1440 x 1440
// BMP per section. usage: knight_panel_preview.exe <out_dir> <mine|fork> [focusRow]
//   fork: the fork's extra rows (motion controls, desktop window, PhysX, ...); mine: JJ's version.
//   focusRow > 0: move the gamepad cursor down that many rows (shows the focus look).
#include "panel/knight_panel_ui.hpp"
#include "panel/knight_panel_look.hpp"
#include <imgui.h>
#include <imgui_impl_dx11.h>
#include <imgui_internal.h>
#include <d3d11.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>
namespace P = ak::panel;

struct Fake : P::PanelApi {
    bool fork = false;
    bool bv[P::B_COUNT]{}; float fv[P::F_COUNT]{}; int iv[P::I_COUNT]{};
    char nt[160] = "CAPTURE SAVED";
    Fake(bool f) : fork(f) {
        for (P::B k : {P::B_HeadTracking, P::B_FirstPerson, P::B_KeepLevel, P::B_CamSwing, P::B_AimHead, P::B_MenuFit, P::B_AudioSync, P::B_ReconHistory,
                       P::B_ReconLf, P::B_ReconClean, P::B_VrLive, P::B_EngineStereo, P::B_HudLayer, P::B_DlssOn, P::B_MotionPad, P::B_PadMerge, P::B_PadInUse,
                       P::B_ArmTrack, P::B_HandGestures, P::B_Holsters, P::B_ForearmBeam, P::B_RoofAutoHide, P::B_RoofAnimate, P::B_CockpitRecenter, P::B_FpHead,
                       P::B_Screen3D, P::B_ScreenLean})
            bv[k] = true;
        fv[P::F_WorldScale] = 1.f; fv[P::F_ResScale] = 1.f; fv[P::F_FovScale] = .92f; fv[P::F_CamFwd] = -60; fv[P::F_CamUp] = 20;
        fv[P::F_StickHeight] = .5f; fv[P::F_PitchMax] = 45; fv[P::F_FpFwd] = 18; fv[P::F_FpLeanMin] = 15; fv[P::F_FpSmooth] = .12f; fv[P::F_FpTorsoRaise] = 60;
        fv[P::F_FpTorsoLift] = 4; fv[P::F_MarkerSize] = 1.2f; fv[P::F_HudScale] = .8f; fv[P::F_HudRaise] = -4; fv[P::F_HudDist] = 3;
        fv[P::F_VigStrength] = .6f; fv[P::F_VigClear] = 25; fv[P::F_FloatSize] = 70; fv[P::F_MenuSize] = 55; fv[P::F_MenuSide] = -120; fv[P::F_MenuBack] = 60;
        fv[P::F_MenuFeather] = 40; fv[P::F_MapSize] = 60; fv[P::F_PauseSize] = 60; fv[P::F_PauseDim] = 40; fv[P::F_SplashSize] = 50; fv[P::F_LoadSize] = 50;
        fv[P::F_LoadUp] = 0; fv[P::F_ScreenDist] = 0; fv[P::F_RoomLean] = 20; fv[P::F_WristL] = 4.5f; fv[P::F_WristR] = 4.0f;
        iv[P::I_Stereo] = 2; iv[P::I_AfwMode] = 3; iv[P::I_DlssMode] = 5; iv[P::I_DlssModel] = 0; iv[P::I_MipBias] = 1; iv[P::I_ResPreset] = 2860;
        iv[P::I_MirrorRate] = 30; iv[P::I_MoveDir] = 1;
    }
    bool has(P::K k, int id) override {
        if (fork) return !(k == P::K_F && id == P::F_FpLeanMin) && !(k == P::K_R && id == P::R_FrameRate);
        switch (k) {
        case P::K_B: return !(id >= P::B_Mirror && id <= P::B_RoofHide);
        case P::K_F: return !(id == P::F_FovScale || (id >= P::F_FpTorsoRaise && id <= P::F_FpTorsoLift) || (id >= P::F_CockpitFwd && id <= P::F_CockpitUp) || id >= P::F_RoomLean);
        case P::K_I: return id != P::I_MirrorRate && id != P::I_MoveDir;
        case P::K_A: return id < P::A_ChestPreset;
        case P::K_R: return id == P::R_HudParts;
        }
        return true;
    }
    bool b(P::B k) override { return bv[k]; } void set_b(P::B k, bool v) override { std::printf("SET_B %d = %d\n", int(k), int(v)); bv[k] = v; }
    float f(P::F k) override { return fv[k]; } void set_f(P::F k, float v) override { fv[k] = v; }
    int i(P::I k) override { return iv[k]; } void set_i(P::I k, int v) override { std::printf("SET_I %d = %d\n", int(k), v); iv[k] = v; }
    void act(P::A) override {}
    const char* text(P::T k) override {
        switch (k) {
        case P::T_Status: return "VR on"; case P::T_Rate: return "44 game frames, 88 eye pictures";
        case P::T_Version: return fork ? "0.3.1 fork + KNIGHTPANEL" : "0.4.0 + KNIGHTPANEL";
        case P::T_ResNow: return "2672 x 2860 per eye"; case P::T_ResNext: return "2672 x 2860 (7.6 million pixels per eye)";
        case P::T_DlssSize: return "The game draws 1336 x 1430 per eye; DLSS builds 2672 x 2860.";
        case P::T_FovInfo: return "92 %: 96 x 100 degrees, 27.8 pixels per degree";
        case P::T_FpStatus: return "first person: on foot"; case P::T_ArmStatus: return "arm profile: left 61 cm, right 62 cm";
        case P::T_CaptureLast: return "akvr_captures\\cap_0012"; default: return "";
        }
    }
    void draw_raw(P::R r) override {
        switch (r) {
        case P::R_HudParts: { ImGui::Button("Find the HUD parts (with the HUD on screen)"); ImGui::TextUnformatted("14 parts found in 3 containers");
            ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::TreeNode("HUD container 0  (health, combo)"); ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::TreeNode("HUD container 1  (gadget, ammo)"); break; }
        case P::R_Gadgets: { ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::TreeNode("Gadgets: aim and trigger per gadget"); break; }
        case P::R_Holsters: { ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::TreeNode("Holster places, chest emblem, smoke pellets"); break; }
        case P::R_ForearmPlace: { ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::TreeNode("Forearm launcher and hologram places"); break; }
        case P::R_ArmTuning: { ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::TreeNode("Wrist bend, elbow, forearm twist"); break; }
        case P::R_HandTuner: { ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::TreeNode("Hand pose tuner"); break; }
        default: ImGui::TextUnformatted("(plain controls)"); break;
        }
    }
    void draw_classic() override { ImGui::TextWrapped("(the old full list of drawers appears here: DLSS, STEREO RENDERING, VIEW, HUD, ... TROUBLESHOOTING)");
        ImGui::SetNextItemOpen(false, ImGuiCond_Always); ImGui::CollapsingHeader("TROUBLESHOOTING"); }
    float max_res_scale() override { return 2.0f; }
    char* note() override { return nt; } double time() override { return 12.5; }
};

static bool save_bmp(const char* path, const unsigned char* bgra, int w, int h, int pitch) {
    FILE* f = nullptr; if (fopen_s(&f, path, "wb") || !f) return false;
    const int row = w * 3, pad = (4 - row % 4) % 4, size = 54 + (row + pad) * h;
    unsigned char hd[54]{'B', 'M'}; auto put = [&](int o, int v) { std::memcpy(hd + o, &v, 4); };
    put(2, size); put(10, 54); put(14, 40); put(18, w); put(22, h); hd[26] = 1; hd[28] = 24; fwrite(hd, 1, 54, f);
    std::vector<unsigned char> line(row + pad);
    for (int y = h - 1; y >= 0; --y) { const unsigned char* s = bgra + y * pitch; for (int x = 0; x < w; ++x) { line[x * 3] = s[x * 4 + 2]; line[x * 3 + 1] = s[x * 4 + 1]; line[x * 3 + 2] = s[x * 4]; } fwrite(line.data(), 1, line.size(), f); }
    fclose(f); return true;
}

int main(int argc, char** argv) {
    const char* out = argc > 1 ? argv[1] : ".";
    const bool fork = argc > 2 && !std::strcmp(argv[2], "fork");
    const int focusRow = argc > 3 ? atoi(argv[3]) : -1;
    const int S = 1440;
    ID3D11Device* dev = nullptr; ID3D11DeviceContext* ctx = nullptr; D3D_FEATURE_LEVEL fl{};
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, &fl, &ctx)) &&
        FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, &fl, &ctx))) { std::puts("no D3D11 device"); return 1; }
    D3D11_TEXTURE2D_DESC td{}; td.Width = td.Height = S; td.MipLevels = td.ArraySize = 1; td.Format = DXGI_FORMAT_R8G8B8A8_UNORM; td.SampleDesc.Count = 1;
    td.BindFlags = D3D11_BIND_RENDER_TARGET; ID3D11Texture2D* rt = nullptr; dev->CreateTexture2D(&td, nullptr, &rt);
    ID3D11RenderTargetView* rtv = nullptr; dev->CreateRenderTargetView(rt, nullptr, &rtv);
    D3D11_TEXTURE2D_DESC sd = td; sd.BindFlags = 0; sd.Usage = D3D11_USAGE_STAGING; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ; ID3D11Texture2D* st = nullptr; dev->CreateTexture2D(&sd, nullptr, &st);

    ImGui::CreateContext(); ImGuiIO& io = ImGui::GetIO(); io.IniFilename = nullptr;
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableGamepad | ImGuiConfigFlags_NavEnableKeyboard; io.BackendFlags |= ImGuiBackendFlags_HasGamepad;
    ak::panel_look::style(io, nullptr, nullptr);
    ImGui_ImplDX11_Init(dev, ctx);
    io.DisplaySize = ImVec2(float(S), float(S)); io.DeltaTime = 1.f / 60;
    Fake api(fork);
    const int count = fork ? 9 : 8;
    for (int tab = 0; tab < count; ++tab) {
        const bool press = getenv("PRESS") != nullptr;   // KNIGHTPANEL debug: press A on the focused row afterwards
        const int frames = 4 + (focusRow > 0 ? focusRow * 2 : 0) + (press ? 14 : 0);
        for (int frame = 0; frame < frames; ++frame) {
            const bool down = focusRow > 0 && frame >= 3 && frame < 3 + focusRow * 2 && (frame - 3) % 2 == 0;
            io.AddKeyEvent(ImGuiKey_DownArrow, down);
            const int pf = frames - 8; const bool a = press && frame >= pf && frame < pf + 3;
            io.AddKeyEvent(ImGuiKey_GamepadFaceDown, a);
            { const int nl = getenv("LEFT") ? atoi(getenv("LEFT")) : 0; const int k = frame - (pf - 2 * nl - 1); io.AddKeyEvent(ImGuiKey_GamepadDpadLeft, nl > 0 && k >= 0 && k < 2 * nl && k % 2 == 0); }
            if (press && tab == 0) std::printf("frame %d A=%d stereo=%d navid=%08x\n", frame, a, api.iv[P::I_Stereo], ImGui::GetCurrentContext() ? ImGui::GetCurrentContext()->NavId : 0);
            ImGui_ImplDX11_NewFrame(); ImGui::NewFrame();
            P::draw(api, 0, frame == 0 ? tab : -1);
            ImGui::Render();
            const float clear[4] = {0, 0, 0, 1}; ctx->OMSetRenderTargets(1, &rtv, nullptr); ctx->ClearRenderTargetView(rtv, clear);
            D3D11_VIEWPORT vp{0, 0, float(S), float(S), 0, 1}; ctx->RSSetViewports(1, &vp);
            ImGui_ImplDX11_RenderDrawData(ImGui::GetDrawData());
        }
        ctx->CopyResource(st, rt); D3D11_MAPPED_SUBRESOURCE m{};
        if (SUCCEEDED(ctx->Map(st, 0, D3D11_MAP_READ, 0, &m))) {
            char path[512]; std::snprintf(path, sizeof path, "%s\\%s_%d%s.bmp", out, fork ? "fork" : "mine", tab, focusRow > 0 ? "_focus" : "");
            std::printf("%s %s\n", path, save_bmp(path, static_cast<unsigned char*>(m.pData), S, S, int(m.RowPitch)) ? "ok" : "FAILED");
            ctx->Unmap(st, 0);
        }
    }
    ImGui_ImplDX11_Shutdown(); ImGui::DestroyContext();
    return 0;
}
