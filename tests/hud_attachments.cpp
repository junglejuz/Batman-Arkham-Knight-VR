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
    load_line("hudattach=K2/1:8:1:0:0:50:0:0:0:1");
    RouteKey keys[slot_count]{};
    check(route_keys(keys) == 1 && std::strcmp(keys[0].key, "K1/0.2") == 0,
        "conflicting child and invalid anchor stay flat");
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
    latch_rig(83);
    RigPose evaluated{};
    check(read_rig(83, evaluated) && evaluated.bones[2].position[0] == 41.0f, "shown pair reads its evaluated hand pose");
    check(!read_rig(84, evaluated), "a different stereo pair cannot borrow the pose");
    akvr_hud_attachment_publish_rig(nullptr);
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
    return failures ? 1 : 0;
}
