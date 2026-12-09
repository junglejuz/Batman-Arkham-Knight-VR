#pragma once
// vr_panel_kit.hpp - the shared VR panel kit (2026-11-26; source of truth VR_Modding/shared/, copied into each mod).
// BATMAN COPY CHANGES (2026-11-26, Arkham panels): Look gains (1) stepF / stepI - the mod's ONESTEP slider (one displayed
// step per D-pad press, JJ 2026-10-09) drawn in place of ImGui's slider; (2) select - the game's own focus treatment in place
// of the gold gradient bar; (3) closeHint - the footer's open / close words; (4) navNumbers - section numbers on / off. Born as AC4VR's
// "Animus Data Card" (JJ: "use some professional design skills ... in keeping with the game's design aesthetic, easy to navigate").
// Widgets, layout, navigation and the offline preview are common; each game supplies a LOOK: palette, typefaces, tracking, the
// backdrop and the watermark ornament, and the selection style - taken from that game's OWN menus. Every control is a real ImGui
// item (D-pad / thumbstick navigation, A to choose); a focused row gets the game's selection treatment.
#include <imgui.h>
#include <imgui_internal.h>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <type_traits>

namespace vrpanel {

inline ImU32 rgba(int r, int g, int b, int a = 255) { return IM_COL32(r, g, b, a); }
inline ImVec4 v4(int r, int g, int b, float a = 1.0f) { return ImVec4(r / 255.0f, g / 255.0f, b / 255.0f, a); }
// The look a game supplies (see each mod's *_panel_look.hpp). Colours are RGB 0-255.
struct Look {
    int bgTop[3]{6, 15, 18}, bgLow[3]{12, 36, 41}, card[3]{5, 14, 17}, text[3]{232, 237, 233}, dim[3]{136, 160, 160};
    int hair[3]{150, 205, 205}, accent[3]{228, 184, 92}, accentDk[3]{150, 106, 40}, glow[3]{104, 214, 208};
    const char* faceFile = "C:\\Windows\\Fonts\\bahnschrift.ttf";   // body face
    const char* displayFile = nullptr;                                   // titles (nullptr = body face)
    float titleTrack = 6.0f, labelTrack = 5.0f, navTrack = 3.5f;          // letter spacing of the uppercase elements
    bool upperTitle = true;                                              // the big title in capitals (as given)
    int cardAlpha = 190;                                                 // card fill opacity over the backdrop
    float corner = 22.0f;                                                // corner bracket length (0 = plain frame)
    // the game's ornaments: drawn behind everything / as the watermark in the empty part of the section list
    void (*backdrop)(ImDrawList*, ImVec2 p, ImVec2 s, double t) = nullptr;
    void (*watermark)(ImDrawList*, ImVec2 c, float r, int alpha) = nullptr;
    // the game's selection treatment (nullptr = the gold gradient bar); strength 1 = selected, ~.5 = focused row
    void (*select)(ImDrawList*, ImVec2 a, ImVec2 b, float strength) = nullptr;
    // slider drawing with the mod's own stepping (nullptr = ImGui's slider). fmt is the value format (its decimals set the step).
    bool (*stepF)(const char* id, float* v, float lo, float hi, const char* fmt) = nullptr;
    bool (*stepI)(const char* id, int* v, int lo, int hi, const char* fmt) = nullptr;
    const char* closeHint = "BOTH STICKS  CLOSE";
    bool navNumbers = true;
};
inline Look& L() { static Look l; return l; }
#define kBgTop L().bgTop
#define kBgLow L().bgLow
#define kCard L().card
#define kText L().text
#define kDim L().dim
#define kHair L().hair
#define kGold L().accent
#define kGoldDk L().accentDk
#define kCyan L().glow
inline ImU32 col(const int c[3], int a = 255) { return rgba(c[0], c[1], c[2], a); }

struct Fonts { ImFont* face = nullptr; ImFont* display = nullptr; };
inline Fonts& fonts() { static Fonts f; return f; }
constexpr float kTitle = 50.0f, kHead = 38.0f, kLabel = 28.0f, kValue = 26.0f, kDesc = 21.0f, kSmall = 19.0f, kNav = 24.0f;

inline void apply(ImGuiIO& io) {
    Fonts& f = fonts();
    f.face = io.Fonts->AddFontFromFileTTF(L().faceFile, kLabel);
    if (!f.face) f.face = io.Fonts->AddFontFromFileTTF("C:\\Windows\\Fonts\\segoeui.ttf", kLabel);
    if (!f.face) f.face = io.Fonts->AddFontDefault();
    f.display = L().displayFile ? io.Fonts->AddFontFromFileTTF(L().displayFile, kTitle) : nullptr;
    if (!f.display) f.display = f.face;
    io.FontDefault = f.face;
    ImGuiStyle& st = ImGui::GetStyle();
    ImGui::StyleColorsDark();
    st.FontSizeBase = kLabel;
    st.WindowPadding = ImVec2(0, 0); st.FramePadding = ImVec2(12, 8); st.ItemSpacing = ImVec2(12, 10); st.ItemInnerSpacing = ImVec2(10, 6);
    st.GrabMinSize = 14; st.ScrollbarSize = 10; st.WindowBorderSize = 0; st.ChildBorderSize = 0; st.FrameBorderSize = 0;
    st.WindowRounding = 0; st.ChildRounding = 0; st.FrameRounding = 2; st.GrabRounding = 2; st.ScrollbarRounding = 4;
    ImVec4* c = st.Colors;   // raw ImGui widgets (TESTS page) in the same palette
    c[ImGuiCol_Text] = v4(kText[0], kText[1], kText[2]);            c[ImGuiCol_TextDisabled] = v4(kDim[0], kDim[1], kDim[2]);
    c[ImGuiCol_WindowBg] = v4(kBgTop[0], kBgTop[1], kBgTop[2]);     c[ImGuiCol_ChildBg] = ImVec4(0, 0, 0, 0);
    c[ImGuiCol_Border] = v4(kHair[0], kHair[1], kHair[2], .22f);
    c[ImGuiCol_FrameBg] = v4(kHair[0], kHair[1], kHair[2], .08f);  c[ImGuiCol_FrameBgHovered] = v4(kGold[0], kGold[1], kGold[2], .18f);
    c[ImGuiCol_FrameBgActive] = v4(kGold[0], kGold[1], kGold[2], .28f);
    c[ImGuiCol_CheckMark] = v4(kGold[0], kGold[1], kGold[2]);       c[ImGuiCol_SliderGrab] = v4(kGold[0], kGold[1], kGold[2]);
    c[ImGuiCol_SliderGrabActive] = v4(255, 214, 130);
    c[ImGuiCol_Button] = v4(kHair[0], kHair[1], kHair[2], .10f);   c[ImGuiCol_ButtonHovered] = v4(kGold[0], kGold[1], kGold[2], .25f);
    c[ImGuiCol_ButtonActive] = v4(kGold[0], kGold[1], kGold[2], .45f);
    c[ImGuiCol_Header] = v4(kGold[0], kGold[1], kGold[2], .18f);   c[ImGuiCol_HeaderHovered] = v4(kGold[0], kGold[1], kGold[2], .28f);
    c[ImGuiCol_HeaderActive] = v4(kGold[0], kGold[1], kGold[2], .40f);
    c[ImGuiCol_Separator] = v4(kHair[0], kHair[1], kHair[2], .18f);
    c[ImGuiCol_ScrollbarBg] = ImVec4(0, 0, 0, 0);                  c[ImGuiCol_ScrollbarGrab] = v4(kHair[0], kHair[1], kHair[2], .30f);
    c[ImGuiCol_ScrollbarGrabHovered] = v4(kGold[0], kGold[1], kGold[2], .6f); c[ImGuiCol_ScrollbarGrabActive] = v4(kGold[0], kGold[1], kGold[2]);
    c[ImGuiCol_NavCursor] = ImVec4(0, 0, 0, 0);   // our own gold selection bar marks focus
}

// ---- text helpers --------------------------------------------------------------------------------------------------------
inline ImFont* F() { return fonts().face; }
inline float text_w(float size, const char* s) { return F()->CalcTextSizeA(size, 1e9f, 0.0f, s).x; }
// Letter-spaced uppercase-style text; returns the width drawn.
inline float spaced_f(ImDrawList* dl, ImFont* font, float size, ImVec2 pos, ImU32 c, const char* s, float track) {
    float x = pos.x; char one[5]{};
    for (const char* p = s; *p;) {
        const int n = (static_cast<unsigned char>(*p) < 0x80) ? 1 : (static_cast<unsigned char>(*p) < 0xE0 ? 2 : 3);
        std::memcpy(one, p, n); one[n] = 0; dl->AddText(font, size, ImVec2(x, pos.y), c, one);
        x += font->CalcTextSizeA(size, 1e9f, 0.0f, one).x + track; p += n;
    }
    return x - pos.x - track;
}
inline float spaced(ImDrawList* dl, float size, ImVec2 pos, ImU32 c, const char* s, float track) { return spaced_f(dl, F(), size, pos, c, s, track); }
inline float spaced_w(float size, const char* s, float track) {
    float w = 0; int n = 0; char one[5]{};
    for (const char* p = s; *p; ++n) { const int k = (static_cast<unsigned char>(*p) < 0x80) ? 1 : (static_cast<unsigned char>(*p) < 0xE0 ? 2 : 3);
        std::memcpy(one, p, k); one[k] = 0; w += F()->CalcTextSizeA(size, 1e9f, 0.0f, one).x; p += k; }
    return w + track * (n > 0 ? n - 1 : 0);
}
inline void bold(ImDrawList* dl, float size, ImVec2 p, ImU32 c, const char* s) { dl->AddText(F(), size, p, c, s); dl->AddText(F(), size, ImVec2(p.x + .7f, p.y), c, s); }
inline void bold_display(ImDrawList* dl, float size, ImVec2 p, ImU32 c, const char* s) { dl->AddText(fonts().display, size, p, c, s); dl->AddText(fonts().display, size, ImVec2(p.x + .7f, p.y), c, s); }
// Button glyph as the game shows them: a ring with the letter (A, B) or a rounded key (LB, RB).
inline float glyph(ImDrawList* dl, ImVec2 p, const char* k, float h = 30.0f) {
    const float fs = h * .58f, tw = text_w(fs, k); const bool round = std::strlen(k) == 1;
    const float w = round ? h : tw + h * .7f;
    const ImVec2 a(p.x, p.y), b(p.x + w, p.y + h);
    if (round) dl->AddCircle(ImVec2(p.x + h * .5f, p.y + h * .5f), h * .46f, col(kGold, 230), 28, 1.6f);
    else dl->AddRect(a, b, col(kGold, 230), h * .35f, 0, 1.6f);
    dl->AddText(F(), fs, ImVec2(p.x + (w - tw) * .5f, p.y + (h - fs) * .5f - 1), col(kText), k);
    return w;
}
// Gold L-shaped brackets at the four corners of a rectangle (the Animus card frame).
inline void brackets(ImDrawList* dl, ImVec2 a, ImVec2 b, float len, ImU32 c, float th = 2.0f) {
    dl->AddLine(a, ImVec2(a.x + len, a.y), c, th); dl->AddLine(a, ImVec2(a.x, a.y + len), c, th);
    dl->AddLine(ImVec2(b.x, a.y), ImVec2(b.x - len, a.y), c, th); dl->AddLine(ImVec2(b.x, a.y), ImVec2(b.x, a.y + len), c, th);
    dl->AddLine(ImVec2(a.x, b.y), ImVec2(a.x + len, b.y), c, th); dl->AddLine(ImVec2(a.x, b.y), ImVec2(a.x, b.y - len), c, th);
    dl->AddLine(b, ImVec2(b.x - len, b.y), c, th); dl->AddLine(b, ImVec2(b.x, b.y - len), c, th);
}
// The game's selection bar: gold gradient (faint left, strong right), gold edge lines, optional glyph at the right end.
inline void select_bar(ImDrawList* dl, ImVec2 a, ImVec2 b, float strength, const char* glyphKey = nullptr) {
    if (L().select) { L().select(dl, a, b, strength);
        if (glyphKey) { const float h = (b.y - a.y) * .56f; glyph(dl, ImVec2(b.x - h - 16, (a.y + b.y - h) * .5f), glyphKey, h); }
        return; }
    const int lo = int(18 * strength), hi = int(120 * strength);
    dl->AddRectFilledMultiColor(a, b, col(kGold, lo), col(kGold, hi), col(kGold, hi), col(kGold, lo));
    dl->AddLine(a, ImVec2(b.x, a.y), col(kGold, int(200 * strength)), 1.4f);
    dl->AddLine(ImVec2(a.x, b.y), b, col(kGold, int(200 * strength)), 1.4f);
    dl->AddRectFilled(ImVec2(b.x - 4, a.y), b, col(kGold, int(255 * strength)));
    if (glyphKey) { const float h = (b.y - a.y) * .56f; glyph(dl, ImVec2(b.x - h - 16, (a.y + b.y - h) * .5f), glyphKey, h); }
}

// ---- backdrop: glass, data dust, hologram floor -------------------------------------------------------------------------
inline float hash01(uint32_t i) { i = (i ^ 61u) ^ (i >> 16); i *= 9u; i ^= i >> 4; i *= 0x27d4eb2du; i ^= i >> 15; return (i & 0xFFFFFF) / float(0x1000000); }
inline void backdrop(ImVec2 p, ImVec2 s, double t) {
    ImDrawList* dl = ImGui::GetWindowDrawList();
    dl->AddRectFilledMultiColor(p, ImVec2(p.x + s.x, p.y + s.y), col(kBgTop, 246), col(kBgTop, 246), col(kBgLow, 246), col(kBgLow, 246));
    if (L().backdrop) L().backdrop(dl, p, s, t);   // the game's own atmosphere
    dl->AddRect(ImVec2(p.x + 14, p.y + 14), ImVec2(p.x + s.x - 14, p.y + s.y - 14), col(kHair, 40), 0, 0, 1.0f);
    if (L().corner > 0) brackets(dl, ImVec2(p.x + 14, p.y + 14), ImVec2(p.x + s.x - 14, p.y + s.y - 14), L().corner * 1.55f, col(kGold, 220), 2.0f);
}
// ---- layout -------------------------------------------------------------------------------------------------------------
constexpr float kMargin = 54.0f, kHeadH = 168.0f, kFootH = 84.0f, kNavW = 330.0f, kGap = 34.0f, kNavItemH = 66.0f;
struct Chip { const char* text; bool lit; };

inline void header(ImVec2 p, float w, const char* kicker, const char* title, const Chip* chips, int nChips) {
    ImDrawList* dl = ImGui::GetWindowDrawList();
    const float x = p.x + kMargin, y = p.y + 44;
    spaced(dl, kSmall, ImVec2(x + 2, y), col(kGold, 210), kicker, 5.0f);
    const float tw = spaced_f(dl, fonts().display, kTitle, ImVec2(x, y + 26), col(kText), title, L().titleTrack);
    spaced_f(dl, fonts().display, kTitle, ImVec2(x + .8f, y + 26), col(kText), title, L().titleTrack);
    (void)tw;
    // status chips at the right
    float cx = p.x + w - kMargin;
    for (int i = nChips - 1; i >= 0; --i) {
        const float cw = spaced_w(kSmall, chips[i].text, 3.0f) + 44, ch = 40;
        cx -= cw; const ImVec2 a(cx, y + 36), b(cx + cw, y + 36 + ch);
        if (chips[i].lit) dl->AddRectFilled(a, b, col(kGold, 40));
        dl->AddRect(a, b, chips[i].lit ? col(kGold, 230) : col(kHair, 90), 0, 0, 1.4f);
        dl->AddCircleFilled(ImVec2(a.x + 16, (a.y + b.y) * .5f), 4.5f, chips[i].lit ? col(kGold) : col(kDim));
        spaced(dl, kSmall, ImVec2(a.x + 30, a.y + (ch - kSmall) * .5f), chips[i].lit ? col(kText) : col(kDim), chips[i].text, 3.0f);
        cx -= 14;
    }
    const float ly = p.y + kHeadH - 18;
    dl->AddLine(ImVec2(p.x + kMargin, ly), ImVec2(p.x + w - kMargin, ly), col(kHair, 55), 1.0f);
    dl->AddLine(ImVec2(p.x + kMargin, ly), ImVec2(p.x + kMargin + 160, ly), col(kGold, 220), 2.0f);
}

// Section list (left). Items from `dimFrom` on are the quiet ones (tests). Returns true when the tab changed.
inline bool nav(const char* const* tabs, int count, int dimFrom, int& tab, float h) {
    ImGui::BeginChild("nav", ImVec2(kNavW, h), ImGuiChildFlags_NavFlattened, ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoBackground);
    ImDrawList* dl = ImGui::GetWindowDrawList();
    bool changed = false;
    for (int i = 0; i < count; ++i) {
        const bool quiet = i >= dimFrom;
        if (quiet && i == dimFrom) ImGui::SetCursorPosY(h - kNavItemH * (count - dimFrom) - 6);
        char id[24]; std::snprintf(id, sizeof id, "##nav%d", i);
        const ImVec2 p = ImGui::GetCursorScreenPos();
        const float ih = quiet ? kNavItemH * .78f : kNavItemH;
        if (ImGui::InvisibleButton(id, ImVec2(kNavW, ih))   /* NAVFIX: section list stays out of D-pad nav (LB / RB) */ && tab != i) { tab = i; changed = true; }
        const bool hot = ImGui::IsItemHovered() || ImGui::IsItemFocused(), sel = tab == i;
        const ImVec2 a(p.x, p.y + 4), b(p.x + kNavW, p.y + ih - 4);
        if (sel) select_bar(dl, a, b, 1.0f, hot ? "A" : nullptr);
        else if (hot) select_bar(dl, a, b, .45f, "A");
        char num[8]; std::snprintf(num, sizeof num, "%02d", i + 1);
        const float fs = quiet ? kSmall : kNav, ty = (a.y + b.y - fs) * .5f;
        if (L().navNumbers) dl->AddText(F(), kSmall, ImVec2(a.x + 16, (a.y + b.y - kSmall) * .5f), sel ? col(kGold) : col(kDim, quiet ? 120 : 200), num);
        spaced(dl, fs, ImVec2(a.x + (L().navNumbers ? 58 : 24), ty), sel ? col(kText) : col(kText, quiet ? 120 : (hot ? 240 : 185)), tabs[i], 3.5f);
        if (!quiet) ImGui::Dummy(ImVec2(0, 2));
    }
    {   // watermark between the sections and the quiet item
        const ImVec2 wp = ImGui::GetWindowPos(); const float top = wp.y + kNavItemH * dimFrom + 40, bottom = wp.y + h - kNavItemH * (count - dimFrom) - 30;
        if (bottom - top > 200) { const float r = std::fmin(kNavW * .40f, (bottom - top) * .42f); if (L().watermark) L().watermark(dl, ImVec2(wp.x + kNavW * .5f, (top + bottom) * .5f + 14), r, 38); }
    }
    ImGui::EndChild();
    return changed;
}

// The content card (right): caption, title, a hairline frame with gold brackets; rows go inside.
inline void begin_card(float w, float h, const char* caption, const char* title, const char* line) {
    ImGui::BeginChild("card", ImVec2(w, h), ImGuiChildFlags_NavFlattened, ImGuiWindowFlags_NoBackground);
    ImDrawList* dl = ImGui::GetWindowDrawList();
    const ImVec2 p = ImGui::GetWindowPos(), s = ImGui::GetWindowSize();
    ImGui::PushClipRect(p, ImVec2(p.x + s.x, p.y + s.y), false);
    dl->AddRectFilled(p, ImVec2(p.x + s.x, p.y + s.y), col(kCard, L().cardAlpha));
    dl->AddRect(p, ImVec2(p.x + s.x, p.y + s.y), col(kHair, 50), 0, 0, 1.0f);
    if (L().corner > 0) brackets(dl, p, ImVec2(p.x + s.x - 1, p.y + s.y - 1), L().corner, col(kGold, 230), 2.0f);
    ImGui::PopClipRect();
    ImGui::SetCursorPos(ImVec2(40, 30 + ImGui::GetScrollY() * 0));
    const ImVec2 c = ImGui::GetCursorScreenPos();
    spaced(dl, kSmall, c, col(kGold, 200), caption, 5.0f);
    bold_display(dl, kHead, ImVec2(c.x, c.y + 26), col(kGold), title);
    float y = c.y + 26 + kHead + 8;
    if (line && *line) { dl->AddText(F(), kDesc, ImVec2(c.x, y), col(kDim), line); y += kDesc + 6; }
    ImGui::SetCursorScreenPos(ImVec2(c.x, y + 14));
    ImGui::Indent(40);
}
inline void end_card() { ImGui::Dummy(ImVec2(0, 30)); ImGui::Unindent(40); ImGui::EndChild(); }

inline float row_w() { return ImGui::GetContentRegionAvail().x - 40; }
inline void group(const char* label) {
    ImDrawList* dl = ImGui::GetWindowDrawList();
    ImGui::Dummy(ImVec2(0, 14));
    const ImVec2 p = ImGui::GetCursorScreenPos();
    const float w = spaced(dl, kSmall, p, col(kGold, 215), label, 5.0f);
    dl->AddLine(ImVec2(p.x + w + 16, p.y + kSmall * .55f), ImVec2(p.x + row_w(), p.y + kSmall * .55f), col(kHair, 45), 1.0f);
    ImGui::Dummy(ImVec2(0, kSmall + 6));
}

// A setting row: label + explanation at the left, the control at the right; focus / hover draws the selection bar behind it.
struct Row { ImVec2 start; float w, leftW, labelH, ctrlX; ImDrawList* dl; };
// PANELLOG 2026-12-10: the name of the row (or tile) the controller cursor is on, for the mod's panel log.
inline const char*& dbg_label() { static const char* s = nullptr; return s; }
inline char* dbg_hot() { static char s[96] = ""; return s; }
inline Row row_begin(const char* label, const char* desc) {
    dbg_label() = label;
    Row r{}; r.dl = ImGui::GetWindowDrawList(); r.start = ImGui::GetCursorScreenPos(); r.w = row_w();
    r.leftW = r.w * .50f; r.ctrlX = r.start.x + r.w * .54f;
    r.dl->ChannelsSplit(2); r.dl->ChannelsSetCurrent(1);
    r.dl->AddText(F(), kLabel, ImVec2(r.start.x + 18, r.start.y + 12), col(kText), label);
    float h = 12 + kLabel + 4;
    if (desc && *desc) {
        const ImVec2 ds = F()->CalcTextSizeA(kDesc, 1e9f, r.leftW - 18, desc);
        r.dl->AddText(F(), kDesc, ImVec2(r.start.x + 18, r.start.y + h), col(kDim), desc, nullptr, r.leftW - 18);
        h += ds.y;
    }
    r.labelH = h + 12;
    return r;
}
inline void row_end(Row& r, float ctrlH, bool hot) {
    const float h = (r.labelH > ctrlH + 24 ? r.labelH : ctrlH + 24);
    r.dl->ChannelsSetCurrent(0);
    if (hot) select_bar(r.dl, ImVec2(r.start.x, r.start.y + 2), ImVec2(r.start.x + r.w, r.start.y + h - 2), .55f);
    r.dl->AddLine(ImVec2(r.start.x, r.start.y + h), ImVec2(r.start.x + r.w, r.start.y + h), col(kHair, 22), 1.0f);
    r.dl->ChannelsMerge();
    ImGui::SetCursorScreenPos(ImVec2(r.start.x, r.start.y + h + 2));
    ImGui::Dummy(ImVec2(r.w, 0));
}
// FOCUSFIX (2026-11-26, from the shared kit): a new section puts the gamepad cursor on its FIRST row. ImGui's
// SetKeyboardFocusHere() tabs, and tabbing skips the kit's toggles / buttons / tiles (InvisibleButton), so it landed on the first
// SLIDER of the page. request_focus() arms a flag; the next kit control claims the nav focus itself (item_hot runs after each one).
// NAVFIX (2026-11-26, JJ: "a lot of options in the VR panel that I can't access through the D-pad"): hold the claim for 3 frames, so
// ImGui's own "first item" pick when the panel window appears cannot move the cursor somewhere else afterwards.
inline int& focus_flag() { static int f = 0; return f; }
inline void request_focus() { focus_flag() = 3; }
inline void claim_focus() {
    if (focus_flag() <= 0) return;
    --focus_flag();
    ImGui::SetFocusID(ImGui::GetItemID(), ImGui::GetCurrentWindow());
    ImGui::SetNavCursorVisible(true);
    ImGui::SetScrollY(0.0f);
}
inline bool item_hot() {
    claim_focus();
    const bool foc = ImGui::IsItemFocused();
    if (foc && dbg_label()) std::snprintf(dbg_hot(), 96, "%s", dbg_label());
    return ImGui::IsItemHovered() || foc || ImGui::IsItemActive();
}

// ON / OFF switch.
inline bool toggle_row(const char* id, const char* label, const char* desc, bool* v) {
    Row r = row_begin(label, desc);
    const float tw = 92, th = 40;
    ImGui::SetCursorScreenPos(ImVec2(r.start.x + r.w - tw - 18, r.start.y + 10));
    const ImVec2 p = ImGui::GetCursorScreenPos();
    const bool pressed = ImGui::InvisibleButton(id, ImVec2(tw, th), ImGuiButtonFlags_EnableNav);
    if (pressed) *v = !*v;
    const bool hot = item_hot();
    ImDrawList* dl = r.dl;
    const ImVec2 a = p, b(p.x + tw, p.y + th);
    if (*v) dl->AddRectFilled(a, b, col(kGold, 70), th * .5f);
    dl->AddRect(a, b, *v ? col(kGold) : col(kHair, hot ? 150 : 90), th * .5f, 0, 1.6f);
    const float kx = *v ? b.x - th * .5f : a.x + th * .5f;
    dl->AddCircleFilled(ImVec2(kx, p.y + th * .5f), th * .36f, *v ? col(kGold) : col(kDim, 200), 24);
    if (*v) dl->AddCircleFilled(ImVec2(kx, p.y + th * .5f), th * .12f, col(kCard), 12);
    const char* st = *v ? "ON" : "OFF";
    spaced(dl, kSmall, ImVec2(a.x - spaced_w(kSmall, st, 3.0f) - 16, p.y + (th - kSmall) * .5f), *v ? col(kGold) : col(kDim), st, 3.0f);
    row_end(r, th, hot);
    return pressed;
}

// Hairline slider with a gold fill and a diamond handle; the value in gold at the right.
template <typename T>
inline bool slider_core(const char* id, T* v, T lo, T hi, const char* valueText, float w, const char* stepFmt) {
    ImGui::PushStyleColor(ImGuiCol_FrameBg, ImVec4(0, 0, 0, 0)); ImGui::PushStyleColor(ImGuiCol_FrameBgHovered, ImVec4(0, 0, 0, 0));
    ImGui::PushStyleColor(ImGuiCol_FrameBgActive, ImVec4(0, 0, 0, 0)); ImGui::PushStyleColor(ImGuiCol_SliderGrab, ImVec4(0, 0, 0, 0));
    ImGui::PushStyleColor(ImGuiCol_SliderGrabActive, ImVec4(0, 0, 0, 0));
    ImGui::PushStyleVar(ImGuiStyleVar_FramePadding, ImVec2(0, 10));
    ImGui::SetNextItemWidth(w);
    bool ch;
    ImGui::PushStyleColor(ImGuiCol_Text, ImVec4(0, 0, 0, 0));   // the value is drawn at the right, not inside the track
    if constexpr (std::is_same_v<T, float>) ch = L().stepF ? L().stepF(id, v, lo, hi, stepFmt) : ImGui::SliderFloat(id, v, lo, hi, "", ImGuiSliderFlags_NoInput);
    else ch = L().stepI ? L().stepI(id, v, lo, hi, stepFmt) : ImGui::SliderInt(id, v, lo, hi, "", ImGuiSliderFlags_NoInput);
    ImGui::PopStyleVar(); ImGui::PopStyleColor(6);
    const bool hot = item_hot();
    const ImVec2 a = ImGui::GetItemRectMin(), b = ImGui::GetItemRectMax();
    ImDrawList* dl = ImGui::GetWindowDrawList();
    const float cy = (a.y + b.y) * .5f, t = float(*v - lo) / float(hi - lo > 0 ? hi - lo : 1), x = a.x + 10 + (b.x - a.x - 20) * (t < 0 ? 0 : t > 1 ? 1 : t);
    dl->AddLine(ImVec2(a.x + 10, cy), ImVec2(b.x - 10, cy), col(kHair, 80), 2.0f);
    for (int k = 0; k <= 10; ++k) { const float tx = a.x + 10 + (b.x - a.x - 20) * k / 10.0f; dl->AddLine(ImVec2(tx, cy - (k % 5 ? 3 : 6)), ImVec2(tx, cy + (k % 5 ? 3 : 6)), col(kHair, 60), 1.0f); }
    dl->AddLine(ImVec2(a.x + 10, cy), ImVec2(x, cy), col(kGold), 3.0f);
    const float d = hot ? 11.0f : 9.0f; const ImVec2 dm[4] = {ImVec2(x, cy - d), ImVec2(x + d, cy), ImVec2(x, cy + d), ImVec2(x - d, cy)};
    dl->AddConvexPolyFilled(dm, 4, col(kGold)); dl->AddPolyline(dm, 4, col(kCard), ImDrawFlags_Closed, 1.5f);
    dl->AddText(F(), kValue, ImVec2(b.x + 16, cy - kValue * .5f - 1), col(kGold), valueText);
    return ch;
}
inline bool slider_row(const char* id, const char* label, const char* desc, int* v, int lo, int hi, const char* fmt) {
    Row r = row_begin(label, desc);
    char vt[32]; std::snprintf(vt, sizeof vt, fmt, *v);
    const float vw = 120, sw = r.start.x + r.w - 18 - vw - r.ctrlX - 16;
    ImGui::SetCursorScreenPos(ImVec2(r.ctrlX, r.start.y + 8));
    ImGui::PushID(id); const bool ch = slider_core<int>("##s", v, lo, hi, vt, sw, fmt); const bool hot = item_hot(); ImGui::PopID();
    row_end(r, 40, hot);
    return ch;
}
inline bool slider_row(const char* id, const char* label, const char* desc, float* v, float lo, float hi, const char* fmt) {
    Row r = row_begin(label, desc);
    char vt[32]; std::snprintf(vt, sizeof vt, fmt, *v);
    const float vw = 120, sw = r.start.x + r.w - 18 - vw - r.ctrlX - 16;
    ImGui::SetCursorScreenPos(ImVec2(r.ctrlX, r.start.y + 8));
    ImGui::PushID(id); const bool ch = slider_core<float>("##s", v, lo, hi, vt, sw, fmt); const bool hot = item_hot(); ImGui::PopID();
    row_end(r, 40, hot);
    return ch;
}

// A choice among a few: tiles across the full row under the label (title + small second line each).
inline bool choice_row(const char* id, const char* label, const char* desc, const char* const* names, const char* const* subs, int n, int* sel) {
    ImDrawList* dl = ImGui::GetWindowDrawList();
    const ImVec2 start = ImGui::GetCursorScreenPos(); const float w = row_w();
    dl->AddText(F(), kLabel, ImVec2(start.x + 18, start.y + 12), col(kText), label);
    float y = start.y + 12 + kLabel + 4;
    if (desc && *desc) { const ImVec2 ds = F()->CalcTextSizeA(kDesc, 1e9f, w - 36, desc); dl->AddText(F(), kDesc, ImVec2(start.x + 18, y), col(kDim), desc, nullptr, w - 36); y += ds.y; }
    y += 12;
    const float gap = 12, tw = (w - 36 - gap * (n - 1)) / n, th = subs ? 76.0f : 56.0f;
    bool changed = false;
    ImGui::PushID(id);
    for (int i = 0; i < n; ++i) {
        const ImVec2 a(start.x + 18 + i * (tw + gap), y), b(a.x + tw, y + th);
        ImGui::SetCursorScreenPos(a);
        char tid[16]; std::snprintf(tid, sizeof tid, "##c%d", i);
        if (ImGui::InvisibleButton(tid, ImVec2(tw, th), ImGuiButtonFlags_EnableNav) && *sel != i) { *sel = i; changed = true; }
        static char s_tile[96]; std::snprintf(s_tile, sizeof s_tile, "%s: %s", label, names[i]); dbg_label() = s_tile;
        const bool hot = item_hot(), on = *sel == i;
        if (on) dl->AddRectFilledMultiColor(a, b, col(kGold, 70), col(kGold, 70), col(kGold, 22), col(kGold, 22));
        else if (hot) dl->AddRectFilled(a, b, col(kGold, 26));
        dl->AddRect(a, b, on ? col(kGold) : col(kHair, hot ? 160 : 70), 0, 0, on ? 1.8f : 1.2f);
        if (on) dl->AddRectFilled(a, ImVec2(b.x, a.y + 4), col(kGold));
        const float ty = subs ? a.y + 14 : (a.y + b.y - kValue) * .5f;
        const float nw = text_w(kValue, names[i]);
        const float nx = a.x + (tw - nw) * .5f;
        if (on) bold(dl, kValue, ImVec2(nx, ty), col(kText), names[i]); else dl->AddText(F(), kValue, ImVec2(nx, ty), col(kText, hot ? 255 : 200), names[i]);
        if (subs && subs[i] && *subs[i]) { const float sw = text_w(kSmall, subs[i]); dl->AddText(F(), kSmall, ImVec2(a.x + (tw - sw) * .5f, ty + kValue + 6), on ? col(kGold) : col(kDim), subs[i]); }
    }
    ImGui::PopID();
    const float h = y + th + 18 - start.y;
    dl->AddLine(ImVec2(start.x, start.y + h), ImVec2(start.x + w, start.y + h), col(kHair, 22), 1.0f);
    ImGui::SetCursorScreenPos(ImVec2(start.x, start.y + h + 2)); ImGui::Dummy(ImVec2(w, 0));
    return changed;
}

// An action: a framed button at the right of the row with the A glyph.
inline bool button_row(const char* id, const char* label, const char* desc, const char* action) {
    Row r = row_begin(label, desc);
    const float bw = text_w(kValue, action) + 92, bh = 46;
    ImGui::SetCursorScreenPos(ImVec2(r.start.x + r.w - bw - 18, r.start.y + 8));
    const ImVec2 p = ImGui::GetCursorScreenPos();
    const bool pressed = ImGui::InvisibleButton(id, ImVec2(bw, bh), ImGuiButtonFlags_EnableNav);
    const bool hot = item_hot(), held = ImGui::IsItemActive();
    const ImVec2 a = p, b(p.x + bw, p.y + bh);
    r.dl->AddRectFilled(a, b, held ? col(kGold, 110) : hot ? col(kGold, 50) : col(kHair, 14));
    r.dl->AddRect(a, b, hot ? col(kGold) : col(kGold, 140), 0, 0, 1.6f);
    glyph(r.dl, ImVec2(a.x + 14, a.y + (bh - 28) * .5f), "A", 28);
    r.dl->AddText(F(), kValue, ImVec2(a.x + 56, a.y + (bh - kValue) * .5f - 1), col(kText), action);
    row_end(r, bh, hot);
    return pressed;
}

// Read-only facts.
inline void info_row(const char* label, const char* value) {
    ImDrawList* dl = ImGui::GetWindowDrawList(); const ImVec2 p = ImGui::GetCursorScreenPos(); const float w = row_w();
    dl->AddText(F(), kDesc + 2, ImVec2(p.x + 18, p.y + 6), col(kDim), label);
    const float vw = text_w(kDesc + 2, value);
    dl->AddText(F(), kDesc + 2, ImVec2(p.x + w - 18 - vw, p.y + 6), col(kText, 230), value);
    ImGui::Dummy(ImVec2(w, kDesc + 16));
}
inline void note(const char* fmt, ...) {
    char buf[320]; va_list ap; va_start(ap, fmt); std::vsnprintf(buf, sizeof buf, fmt, ap); va_end(ap);
    ImDrawList* dl = ImGui::GetWindowDrawList(); const ImVec2 p = ImGui::GetCursorScreenPos(); const float w = row_w() - 36;
    const ImVec2 ts = F()->CalcTextSizeA(kDesc, 1e9f, w, buf);
    dl->AddRectFilled(ImVec2(p.x + 18, p.y + 4), ImVec2(p.x + 21, p.y + 8 + ts.y), col(kGold, 160));
    dl->AddText(F(), kDesc, ImVec2(p.x + 34, p.y + 6), col(kDim), buf, nullptr, w - 16);
    ImGui::Dummy(ImVec2(w, ts.y + 18));
}

// Whole panel. begin() draws the frame, header and section list and opens the card; end() closes it and draws the footer.
inline void begin(const char* kicker, const char* title, const Chip* chips, int nChips, const char* const* tabs, int count, int dimFrom,
                  int& tab, bool& tabChanged, double t) {
    const ImVec2 ds = ImGui::GetIO().DisplaySize;
    ImGui::SetNextWindowPos(ImVec2(0, 0)); ImGui::SetNextWindowSize(ds);
    ImGui::Begin("VR panel", nullptr, ImGuiWindowFlags_NoTitleBar | ImGuiWindowFlags_NoResize | ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoCollapse |
                 ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoBackground | ImGuiWindowFlags_NoScrollWithMouse);
    const ImVec2 p = ImGui::GetWindowPos();
    backdrop(p, ds, t);
    header(p, ds.x, kicker, title, chips, nChips);
    const float h = ds.y - kHeadH - kFootH - 12;
    ImGui::SetCursorPos(ImVec2(kMargin, kHeadH + 6));
    tabChanged = nav(tabs, count, dimFrom, tab, h);
    ImGui::SameLine(0, kGap);
    ImGui::SetCursorPosY(kHeadH + 6);
}
inline void end(const char* note) {
    end_card();
    ImDrawList* dl = ImGui::GetWindowDrawList();
    const ImVec2 p = ImGui::GetWindowPos(), s = ImGui::GetWindowSize();
    const float y = p.y + s.y - kFootH + 6;
    dl->AddLine(ImVec2(p.x + kMargin, y), ImVec2(p.x + s.x - kMargin, y), col(kHair, 45), 1.0f);
    float x = p.x + kMargin; const float gy = y + 22;
    auto item = [&](const char* k1, const char* k2, const char* text) {
        x += glyph(dl, ImVec2(x, gy), k1) + 6; if (k2) x += glyph(dl, ImVec2(x, gy), k2) + 6;
        x += 6; x += spaced(dl, kSmall, ImVec2(x, gy + 6), col(kDim), text, 2.5f) + 34;
    };
    item("LB", "RB", "SECTION"); item("A", nullptr, "CHOOSE"); item("B", nullptr, "BACK");
    x += spaced(dl, kSmall, ImVec2(x, gy + 6), col(kDim), L().closeHint, 2.5f);
    if (note && *note) { const float nw = spaced_w(kSmall, note, 2.0f); spaced(dl, kSmall, ImVec2(p.x + s.x - kMargin - nw, gy + 6), col(kGold), note, 2.0f); }
    ImGui::End();
}
inline float card_w() { return ImGui::GetIO().DisplaySize.x - kMargin - kNavW - kGap - kMargin; }
inline float card_h() { return ImGui::GetIO().DisplaySize.y - kHeadH - kFootH - 12; }

} // namespace vrpanel
