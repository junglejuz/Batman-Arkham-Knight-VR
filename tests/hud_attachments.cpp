#include "../src/hud_attachments.h"

#include <cstdio>
#include <cstring>

using namespace hud_attachments;

extern "C" void akvr_hud_attachment_publish_rig(const RigPose*);
extern "C" int akvr_hud_attachment_request(int);

int main() {
    int failures = 0;
    auto check = [&](bool result, const char* message) {
        if (!result) { std::fprintf(stderr, "%s\n", message); ++failures; }
    };
    check(overlaps("K1/0.2", "K1/0.2.7"), "parent and child overlap");
    check(!overlaps("K1/0.2", "K1/0.20"), "IDs match on path boundaries");
    check(!overlaps("K1/0.2", "K2/0.2"), "movies have distinct identities");
    for (int slot = 0; slot < slot_count; ++slot) check(is_tag(tag(slot)), "attachment tag is recognized");
    check(!is_tag(-1.0f / 512.0f) && !is_tag(-2.0f / 512.0f) && !is_tag(-0.0047131f), "legacy HUD tags remain distinct");
    float reused_buffer[16 * 4]{};
    reused_buffer[12 * 4] = tag(1);
    reused_buffer[14 * 4] = tag(0);
    const auto single = draw_layout(0x9938094af96353c0ull);
    check(single && single.pieces == 1 && single.add_row(reused_buffer, 0)[0] == tag(1),
        "health slot left in unread row 14 cannot take ownership from slot 1");
    check(draw_layout(0x05154232f7872d0dull).stride == 6 && draw_layout(0x05154232f7872d0dull).pieces == 32,
        "verified Scaleform batch separates ownership per piece");
    check(!draw_layout(0x599bd060016570bbull), "vertex-color-only draws have no attachment color input");
    FilterProvenance filter;
    filter.record(15, 1);
    check(!filter.owner(15), "a scratch write without a known clear has no verified ownership");
    filter.clear(15);
    filter.record(15, 1);
    filter.record(15, 1);
    check(filter.owner(15) == 1 && !filter.owner(16), "same-widget writes can only establish ownership in their HUD sequence");
    filter.record(15, 2);
    check(!filter.owner(15), "a second widget invalidates ownership of the whole scratch texture");
    filter.clear(15);
    filter.record(15, 0);
    filter.record(15, 2);
    check(!filter.owner(15), "a later tagged write cannot claim earlier unknown pixels");
    filter.clear(15);
    filter.record(15, 2);
    check(filter.owner(15) == 2, "a fresh clear removes previous owners");
    LayoutReference reference;
    reference.sample({100, 200, 225, 275});
    reference.sample({10, 200, 225, 275});
    check(!reference.ready(), "a stray pixel resets layout qualification");
    reference.sample({100, 200, 225, 275});
    reference.sample({102, 200, 225, 275});
    reference.sample({100, 200, 225, 275});
    reference.sample({0, 0, 900, 900});
    check(reference.ready() && reference.bounds.left == 100 && reference.bounds.right == 225,
        "an accepted layout remains fixed as captured content changes");
    check(!any_routes(), "legacy settings start with the HUD on its normal path");

    Placement placement;
    placement.select(Anchor::Headset);
    check(placement.current().position[2] == 65.0f, "initial HMD depth");
    placement.current().position[2] = 50.0f;
    placement.select(Anchor::LeftHand);
    placement.current().position[2] = 8.0f;
    placement.select(Anchor::Headset);
    check(placement.current().position[2] == 50.0f, "per-anchor adjustment retained");
    placement.reset();
    check(placement.current().position[2] == 65.0f, "reset uses the active anchor defaults");
    placement.select(Anchor::LeftHand);
    check(placement.current().position[2] == 8.0f, "reset leaves other anchors intact");

    constexpr char parent[] = "hudattach=K1/0.2:4:4:1:2:3:0:15:90:1.25";
    constexpr char hmd[] = "hudattach=K1/0.2:4:1:0:0:56:0:0:0:1";
    load_line(parent);
    load_line(hmd);
    load_line("hudpartname=K1/0.2:Health and XP");
    char display_name[64]{};
    check(widget_name("K1/0.2", display_name) && std::strcmp(display_name, "Health and XP") == 0,
        "custom widget names are tied to the stable part key");
    load_line("hudattach=K1/0.2.0:1:1:0:0:50:0:0:0:1");
    load_line("hudattach=K2/1:99:1:0:0:50:0:0:0:1");
    RouteKey keys[slot_count]{};
    check(route_keys(keys) == 1 && std::strcmp(keys[0].key, "K1/0.2") == 0,
        "conflicting child and invalid anchor stay flat");
    Placement dash_placement;
    dash_placement.select(Anchor::BatmobileDashboard);
    check(dash_placement.anchor == Anchor::BatmobileDashboard && dash_placement.current().scale == 1.0f,
        "batmobile dashboard anchor selects cleanly with default scale");
    Placement raycast_placement;
    raycast_placement.select(Anchor::BatmobileRaycast);
    check(raycast_placement.anchor == Anchor::BatmobileRaycast && raycast_placement.current().scale == 1.0f &&
        raycast_placement.current().position[2] == 0.0f,
        "batmobile raycast anchor selects cleanly with zero default offset");
    Placement gadget_hand_placement;
    gadget_hand_placement.select(Anchor::EquippedGadgetHand);
    set_equipped_gadget_hand(0);
    check(gadget_hand_placement.anchor == Anchor::EquippedGadgetHand && equipped_gadget_hand() == 0,
        "equipped gadget hand tracks left hand");
    set_equipped_gadget_hand(1);
    check(equipped_gadget_hand() == 1, "equipped gadget hand tracks right hand");
    const int slot = keys[0].slot;
    Route item;
    check(route(slot, item) && item.placement.anchor == Anchor::LeftHand && item.placement.current().scale == 1.25f,
        "saved anchor and transform load");
    begin("K1/0.2", "HUD test");
    check(editing("K1/0.2") && route(slot, item) && item.highlight, "selection highlights the saved attachment");
    cancel();
    check(!editing("K1/0.2") && route(slot, item) && !item.highlight && item.placement.current().rotation[2] == 90.0f,
        "cancel restores saved routing");
    begin("K3/2", "Temporary selection");
    check(route_keys(keys) == 2, "flat selection is captured for highlighting");
    cancel();
    check(route_keys(keys) == 1, "cancelling a flat preview drops its capture");

    // Hover highlight and anchor query
    check(attached_anchor("K1/0.2") == Anchor::LeftHand, "attached_anchor reports saved anchor");
    check(attached_anchor("K3/2") == Anchor::Flat, "unattached part reports Flat");
    set_hover("K3/2");
    check(route_keys(keys) == 2, "hovering an unattached part routes it for gold highlight");
    Route hovered{};
    int hover_slot = -1;
    for (int i = 0; i < 2; ++i) if (std::strcmp(keys[i].key, "K3/2") == 0) hover_slot = keys[i].slot;
    check(hover_slot >= 0 && route(hover_slot, hovered) && hovered.highlight && hovered.placement.anchor == Anchor::Flat,
        "hovered part stays flat and highlights gold");
    set_hover(nullptr);
    check(route_keys(keys) == 1, "clearing hover drops the temporary highlight route");

    FILE* file = nullptr;
    if (tmpfile_s(&file) == 0 && file) {
        save(file);
        std::rewind(file);
        char line[256];
        bool saw_parent = false, saw_hmd = false, saw_name = false;
        while (std::fgets(line, sizeof(line), file)) {
            line[std::strcspn(line, "\r\n")] = '\0';
            saw_parent |= std::strcmp(line, parent) == 0;
            saw_hmd |= std::strcmp(line, hmd) == 0;
            saw_name |= std::strcmp(line, "hudpartname=K1/0.2:Health and XP") == 0;
        }
        std::fclose(file);
        check(saw_parent && saw_hmd && saw_name, "settings preserve widget names and per-anchor adjustments");
    } else check(false, "temporary settings stream");

    // COVERAGE: the 64x64 occupancy grid of a capture separates two widgets from one.
    {
        CellRow cells[grid]{};
        check(cluster_count(cells) == 0, "an empty capture has no clusters");
        cells[10] = CellRow(1) << 10;
        check(cluster_count(cells) == 1, "one occupied cell is one cluster");
        cells[10] |= CellRow(1) << 11;
        check(cluster_count(cells) == 1, "adjacent cells join one cluster");
        cells[28] = CellRow(1) << 2;
        check(cluster_count(cells) == 2, "a distant group is a second cluster");
        cells[10] |= CellRow(1) << 33;
        check(cluster_count(cells) == 3, "columns past 32 are their own cells");
        for (auto& row : cells) row = ~CellRow(0);
        check(cluster_count(cells) == 1, "a full sheet is one cluster");
    }

    // PIECES: a capture that holds two widgets can hand one of them to the attachment.
    {
        CellRow cells[grid]{};
        cells[4] = (CellRow(1) << 4) | (CellRow(1) << 40);   // one cell on each side of the sheet
        Piece found[8];
        check(split_pieces(cells, found, 8) == 2, "two distant cells are two pieces");
        check(found[0].filled == 1 && found[1].filled == 1 && found[0].left == 4 && found[1].left == 40,
            "pieces come back largest first");
        report_layout(slot, cells, 1280, 720, true);
        check(piece_index("K1/0.2") == -1, "a capture with no saved piece uses the whole part");
        check(use_piece("K1/0.2", 1) && piece_index("K1/0.2") == 1, "a piece can be attached by index");
        Route masked;
        check(route(slot, masked) && masked.masked && masked.piece.left == 40u * 1280 / grid,
            "a routed piece carries its sheet bounds");
        check(use_whole("K1/0.2") && route(slot, masked) && !masked.masked, "the whole part can be restored");

        // The selection is saved as the piece's cells and matched again on load, not trusted blind.
        check(use_piece("K1/0.2", 0), "a piece can be selected for saving");
        char piece_line[256]{};
        FILE* file = nullptr;
        if (tmpfile_s(&file) == 0 && file) {
            save(file);
            std::rewind(file);
            char line[256];
            while (std::fgets(line, sizeof(line), file)) {
                line[std::strcspn(line, "\r\n")] = '\0';
                if (std::strncmp(line, "hudpiece=K1/0.2:", 16) == 0) std::strcpy(piece_line, line);
            }
            std::fclose(file);
        }
        check(piece_line[0] != '\0', "a selected piece is saved with its part key");
        use_whole("K1/0.2");
        load_line(piece_line);
        check(route(slot, masked) && masked.masked && masked.piece.left == 4u * 1280 / grid,
            "a loaded piece is matched against the capture before it is used");
    }

    // SOLO: a flat selection leaves the sheet only after its layout is measured.
    check(capture_mode(true, Anchor::Flat, false, true) == 1, "solo waits for the measured layout");
    check(capture_mode(true, Anchor::Flat, true, true) == 2, "solo detaches a measured flat selection");
    check(capture_mode(true, Anchor::Flat, true, false) == 1, "a flat selection stays on the sheet without solo");
    check(capture_mode(true, Anchor::Headset, true, false) == 2, "a prepared anchor still detaches");

    set_frame_available(true);
    check(akvr_hud_attachment_request(slot) == 1, "flat draw is kept while the destination is unprepared");
    allow_detach(slot, true);
    check(akvr_hud_attachment_request(slot) == 2, "prepared anchor can detach the source draw");
    set_frame_available(false);
    check(akvr_hud_attachment_request(slot) == 0, "unavailable stereo renderer keeps HUD on the normal path");

    RigPose pose{};
    pose.mask = 1u << 2;
    pose.bones[2].position[0] = 41.0f;
    akvr_hud_attachment_publish_rig(&pose);
    check(tracked_bones_mask() == (1u << 2), "tracked_bones_mask reports live published bones");
    latch_rig(83);
    RigPose evaluated{};
    check(read_rig(83, evaluated) && evaluated.bones[2].position[0] == 41.0f, "shown pair reads its evaluated hand pose");
    check(read_rig(84, evaluated) && evaluated.bones[2].position[0] == 41.0f, "fresh rig falls back when stamp skews");
    akvr_hud_attachment_publish_rig(nullptr);
    check(tracked_bones_mask() == 0, "clearing rig clears tracked_bones_mask");
    check(!read_rig(83, evaluated), "tracking loss invalidates latched poses");

    const float matrix[16] = {1,0,0,0, 0,1,0,0, 0,0,0,1, 1,0,0,0};
    float clip[4]{};
    check(clip_point(matrix, 2, 1, 4, clip) && clip[0] == 3 && clip[1] == 1 && clip[2] == 2 && clip[3] == 4,
        "character anchor uses the supplied world-to-eye matrix");
    check(!clip_point(matrix, 2, 1, -4, clip), "a card behind the eye falls back to the sheet");
    float card[16] = {-1, 1, 1, 2, 1, 1, 1, 2, -1, -1, 1, 2, 1, -1, 1, 2};
    expand_clip_to_sheet(card, 0.25f, 0.25f, 0.75f, 0.75f);
    check(card[0] == -2 && card[1] == 2 && card[12] == 2 && card[13] == -2 && card[15] == 2,
        "new pixels outside the previous bounds retain their original UV placement");

    load_line("hudraycast=1.5:-2.25:-0.5:1.2");
    const auto ro = batmobile_raycast_offset();
    check(ro.right_deg == 1.5f && ro.up_deg == -2.25f && ro.depth_m == -0.5f && ro.scale == 1.2f,
        "hudraycast settings load group angular offset and scale");
    set_batmobile_raycast_offset({});
    load_line("hudattach=mod/RadialGadgetSelect:9:9:7:-4:9.5:180:-71:-112:0.25");
    bool wheel_found = false;
    for (int i = 0, count = route_keys(keys); i < count; ++i) {
        Route entry;
        if (!route(keys[i].slot, entry)) continue;
        const bool wheel = std::string_view(keys[i].key) == "mod/RadialGadgetSelect";
        check(entry.gadget_wheel == wheel, "only the gadget wheel uses the menu-layer fallback");
        wheel_found |= wheel;
        if (wheel) check(entry.placement.anchor == Anchor::EquippedGadgetHand,
            "the saved gadget wheel attachment is retained");
    }
    check(wheel_found, "gadget wheel route loaded from saved settings");
    return failures ? 1 : 0;
}
