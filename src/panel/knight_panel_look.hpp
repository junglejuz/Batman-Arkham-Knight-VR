#pragma once
// Arkham Knight VR panel look - "Knight" (KNIGHTPANEL 2026-12-09, from the 2026-11-26 proposal in akvr_native/NOTES.md). Arkham Knight's
// own menus are clean graphite and white with a cold steel-cyan accent and an angular, military-tech frame (the Batmobile HUD and the
// suit's visor read-outs): hard chamfered corners, thin angled grid lines, no warm colours. Gotham is a modern city of glass towers under
// constant rain. So: graphite glass with rain running down it, a tall-tower skyline with cold lit windows along the floor, the
// Batmobile HUD's thin perspective grid under it; chamfered corner marks on the frame; the watermark is a scanner rosette (rings, ticks,
// a sweep and two blips - abstract, no emblem); the selection is a lit steel plate with a hard white edge and a chamfered corner.
// Fonts: Bahnschrift (a condensed DIN-style face close to the game's own) for body and titles, titles widely tracked. Both ship with
// Windows; the kit falls back to Segoe UI. Original procedural art, no game assets.
#include "vr_panel_kit.hpp"

namespace ak::panel_look {
using namespace vrpanel;

inline void knight_backdrop(ImDrawList* dl, ImVec2 p, ImVec2 s, double t) {
    const float floorY = p.y + s.y * .84f;
    // cold sky glow behind the towers (city light on low cloud), 1-alpha steps so it never bands
    const ImVec2 gc(p.x + s.x * .55f, floorY + s.y * .10f);
    for (int k = 0; k < 40; ++k) dl->AddCircleFilled(gc, s.x * .75f * (1.0f - k / 44.0f), col(kCyan, 1), 96);
    // the Batmobile HUD's perspective grid on the ground
    const ImVec2 vp(p.x + s.x * .5f, floorY - 40);
    for (int i = -14; i <= 14; ++i) dl->AddLine(ImVec2(vp.x + i * 18.0f, floorY), ImVec2(vp.x + i * 160.0f, p.y + s.y), col(kGold, 16), 1.0f);
    for (int k = 0; k < 7; ++k) { const float f = (k + 1) / 7.0f, y = floorY + (p.y + s.y - floorY) * f * f; dl->AddLine(ImVec2(p.x, y), ImVec2(p.x + s.x, y), col(kGold, 12 + 3 * k), 1.0f); }
    // Gotham towers: tall glass blocks, some with stepped tops and a mast, cold lit windows
    float x = p.x - 10;
    for (int i = 0; x < p.x + s.x; ++i) {
        const float w = 34 + 70 * hash01(i * 13 + 3), r = hash01(i * 13 + 4);
        const float h = 60 + 300 * r * r * (0.55f + 0.45f * std::sin(i * .9f) * std::sin(i * .9f));
        dl->AddRectFilled(ImVec2(x, floorY - h), ImVec2(x + w, floorY + 1), col(kBgTop, 255));
        if (r > .55f) { dl->AddRectFilled(ImVec2(x + w * .2f, floorY - h - 30), ImVec2(x + w * .8f, floorY - h), col(kBgTop, 255));
            dl->AddLine(ImVec2(x + w * .5f, floorY - h - 30), ImVec2(x + w * .5f, floorY - h - 80), col(kBgTop, 255), 2.0f);
            dl->AddCircleFilled(ImVec2(x + w * .5f, floorY - h - 80), 2.2f, rgba(220, 60, 60, int(90 + 80 * std::sin(float(t) * 1.6f + i))), 8); }
        for (float wy = floorY - h + 14; wy < floorY - 8; wy += 13)
            for (float wx = x + 6; wx < x + w - 6; wx += 9)
                if (hash01(uint32_t(wx * 7 + wy * 13 + i)) > .86f) dl->AddRectFilled(ImVec2(wx, wy), ImVec2(wx + 3, wy + 5), col(kHair, 40 + int(40 * hash01(uint32_t(wx + wy)))));
        x += w + 2;
    }
    dl->AddRectFilledMultiColor(ImVec2(p.x, floorY - 120), ImVec2(p.x + s.x, floorY), col(kBgLow, 0), col(kBgLow, 0), col(kBgLow, 120), col(kBgLow, 120));
    dl->AddLine(ImVec2(p.x, floorY), ImVec2(p.x + s.x, floorY), col(kGold, 50), 1.0f);
    // rain on the glass: fast thin streaks and a few running drops
    for (uint32_t i = 0; i < 240; ++i) {
        const float u = hash01(i * 5 + 1), v = hash01(i * 5 + 2), w = hash01(i * 5 + 3);
        const float len = 16 + 34 * w, sp = 300 + 420 * w;
        const float y = p.y + float(std::fmod(double(v) * s.y + t * sp, double(s.y)));
        const float xx = p.x + float(std::fmod(double(u) * s.x + (y - p.y) * .10, double(s.x)));
        dl->AddLine(ImVec2(xx, y), ImVec2(xx + len * .10f, y + len), col(kHair, int(10 + 26 * w)), 1.0f);
    }
    for (uint32_t i = 0; i < 40; ++i) {
        const float u = hash01(i * 7 + 21), v = hash01(i * 7 + 22), w = hash01(i * 7 + 23);
        const float y = p.y + float(std::fmod(double(v) * s.y + t * (6 + 24 * w), double(s.y))), xx = p.x + u * s.x;
        dl->AddLine(ImVec2(xx, y - 24 - 40 * w), ImVec2(xx, y), col(kHair, 8), 1.0f);
        dl->AddCircleFilled(ImVec2(xx, y), 1.4f + 1.8f * w, col(kHair, int(26 + 40 * w)), 8);
    }
    // chamfered corner marks on the outer frame (the suit visor's read-out corners)
    const float m = 14, c = 26, l = 70; const ImU32 cc = col(kGold, 200);
    const ImVec2 a(p.x + m, p.y + m), b(p.x + s.x - m, p.y + s.y - m);
    dl->AddLine(ImVec2(a.x, a.y + c + l), ImVec2(a.x, a.y + c), cc, 2.0f); dl->AddLine(ImVec2(a.x, a.y + c), ImVec2(a.x + c, a.y), cc, 2.0f); dl->AddLine(ImVec2(a.x + c, a.y), ImVec2(a.x + c + l, a.y), cc, 2.0f);
    dl->AddLine(ImVec2(b.x, b.y - c - l), ImVec2(b.x, b.y - c), cc, 2.0f); dl->AddLine(ImVec2(b.x, b.y - c), ImVec2(b.x - c, b.y), cc, 2.0f); dl->AddLine(ImVec2(b.x - c, b.y), ImVec2(b.x - c - l, b.y), cc, 2.0f);
    dl->AddLine(ImVec2(b.x - l, a.y), ImVec2(b.x, a.y), col(kGold, 120), 1.0f); dl->AddLine(ImVec2(a.x, b.y), ImVec2(a.x + l, b.y), col(kGold, 120), 1.0f);
    // a thin angled tab over the content card's top edge
    const float cx0 = p.x + kMargin + kNavW + kGap, cy0 = p.y + kHeadH + 6;
    const ImVec2 tab[4] = {ImVec2(cx0, cy0), ImVec2(cx0, cy0 - 8), ImVec2(cx0 + 200, cy0 - 8), ImVec2(cx0 + 208, cy0)};
    dl->AddConvexPolyFilled(tab, 4, col(kGold, 200));
}

// A scanner rosette: rings with ticks, a sweep wedge, a cross-hair and two blips.
inline void knight_scanner(ImDrawList* dl, ImVec2 c, float r, int a) {
    dl->AddCircle(c, r, col(kGold, a), 96, 2.0f);
    for (int k = 1; k <= 3; ++k) dl->AddCircle(c, r * k / 4.0f, col(kHair, a / 2), 96, 1.0f);
    for (int i = 0; i < 72; ++i) { const float g = i * .0872665f; const ImVec2 d(std::cos(g), std::sin(g)); const float in = (i % 6 == 0) ? .90f : .95f;
        dl->AddLine(ImVec2(c.x + d.x * r * in, c.y + d.y * r * in), ImVec2(c.x + d.x * r, c.y + d.y * r), col(kGold, a), 1.0f); }
    for (int k = 0; k < 24; ++k) {   // sweep: a fading wedge behind a bright leading edge
        const float g0 = -1.10f - k * .03f, g1 = g0 - .03f;
        dl->AddTriangleFilled(c, ImVec2(c.x + std::cos(g0) * r, c.y + std::sin(g0) * r), ImVec2(c.x + std::cos(g1) * r, c.y + std::sin(g1) * r), col(kGold, (a * (24 - k)) / 60));
    }
    dl->AddLine(c, ImVec2(c.x + std::cos(-1.10f) * r, c.y + std::sin(-1.10f) * r), col(kText, a * 2), 1.4f);
    dl->AddLine(ImVec2(c.x - r, c.y), ImVec2(c.x + r, c.y), col(kHair, a / 2), 1.0f); dl->AddLine(ImVec2(c.x, c.y - r), ImVec2(c.x, c.y + r), col(kHair, a / 2), 1.0f);
    dl->AddCircleFilled(ImVec2(c.x + r * .30f, c.y - r * .42f), 3.5f, col(kText, a * 3), 12);
    dl->AddCircle(ImVec2(c.x - r * .55f, c.y + r * .20f), 5.0f, rgba(220, 70, 70, a * 3), 12, 1.4f);
}

// Selection: a lit steel plate, a hard white edge at the left and a chamfered top-right corner outline.
inline void knight_select(ImDrawList* dl, ImVec2 a, ImVec2 b, float k) {
    dl->AddRectFilledMultiColor(a, b, col(kCyan, int(120 * k)), col(kCyan, int(40 * k)), col(kCyan, int(40 * k)), col(kCyan, int(120 * k)));
    dl->AddRectFilled(a, ImVec2(a.x + 5, b.y), col(kText, int(255 * k)));
    const float c = 14;
    const ImVec2 o[5] = {ImVec2(a.x, a.y), ImVec2(b.x - c, a.y), ImVec2(b.x, a.y + c), ImVec2(b.x, b.y), ImVec2(a.x, b.y)};
    dl->AddPolyline(o, 5, col(kGold, int(220 * k)), ImDrawFlags_Closed, k > .7f ? 1.8f : 1.2f);
}

// stepF / stepI: the mod's ONESTEP sliders (SliderStep in hooks.cpp), nullptr in the preview.
inline void style(ImGuiIO& io, bool (*stepF)(const char*, float*, float, float, const char*), bool (*stepI)(const char*, int*, int, int, const char*)) {
    Look& l = L();
    const int bgTop[3]{6, 9, 12}, bgLow[3]{16, 23, 30}, card[3]{9, 13, 17}, text[3]{236, 242, 246}, dim[3]{144, 160, 172};
    const int hair[3]{150, 178, 198}, steel[3]{118, 204, 236}, steelDk[3]{40, 104, 134}, plate[3]{58, 120, 152};
    for (int i = 0; i < 3; ++i) { l.bgTop[i] = bgTop[i]; l.bgLow[i] = bgLow[i]; l.card[i] = card[i]; l.text[i] = text[i]; l.dim[i] = dim[i];
        l.hair[i] = hair[i]; l.accent[i] = steel[i]; l.accentDk[i] = steelDk[i]; l.glow[i] = plate[i]; }
    l.faceFile = "C:\\Windows\\Fonts\\bahnschrift.ttf"; l.displayFile = "C:\\Windows\\Fonts\\bahnschrift.ttf";
    l.titleTrack = 9.0f; l.corner = 0.0f; l.cardAlpha = 222;
    l.backdrop = &knight_backdrop; l.watermark = &knight_scanner; l.select = &knight_select;
    l.stepF = stepF; l.stepI = stepI; l.closeHint = "HOLD BOTH STICKS  CLOSE"; l.navNumbers = true;
    vrpanel::apply(io);
}

} // namespace ak::panel_look
