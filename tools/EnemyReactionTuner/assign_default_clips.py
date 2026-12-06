"""Writes the recommended real-clip assignment into a reactions JSON, keeping every other tuned value.

Chosen from analyze_clips.py measurements (thug starts facing Batman; 'toBR' + = toward Batman's right).
Most Arkham Knight reactions drift toward Batman's LEFT, so right-hand directions use the mirrored clip (":M").
Usage: python -I assign_default_clips.py <reactions.json> [ak_anim_library.js]
"""
import json
import sys

ASSIGN = {
    # gesture: (main clip, to Batman's left, to Batman's right)       measured: back / sideways / peak / ends
    "Straight":          ("Beatdown_HitReaction_02", "", ""),          # 0.2 m back, standing flinch, 0.7 s
    "FlurryHit":         ("Beatdown_HitReaction_01", "", ""),          # 0.1 m back, quick standing flinch, 0.7 s
    "FlurryFinisher":    ("Beatdown_Strike_End_05", "", ""),           # 1.7 m back, knocked flat
    "SwingLeft":         ("Counter_Arm_Front_07:M", "", ""),           # >> 1.2 m back, 1.2 m to Batman's right, spin, down
    "SwingRight":        ("Counter_Arm_Front_07", "", ""),             # << 1.2 m back, 1.2 m to Batman's left, spin, down
    "Uppercut":          ("Beatdown_Strike_End_01", "", ""),           # ^^ pelvis launched to 2.4 m, mostly vertical
    "HammerDown":        ("Counter_Leg_Back_03", "", ""),              # vv dropped straight down in place, flat
    "DiagUpRight":       ("Throw_Counter_Leg_Front_01:M", "", ""),     # up 1.7 m + 3.6 m back + to Batman's right, flip
    "DiagUpLeft":        ("Throw_Counter_Leg_Front_01", "", ""),       # same, toward Batman's left
    "DiagDownRight":     ("Counter_Leg_Front_09", "", ""),             # driven down + 1.0 m to Batman's right, flat
    "DiagDownLeft":      ("Counter_Leg_Front_09:M", "", ""),           # same, toward Batman's left
    "ParryStagger":      ("Counter_Arm_Front_Weak_02", "", ""),        # 1.4 m back, stays standing
    "ParryKnockdown":    ("Counter_Leg_Front_05", "", ""),             # 1.7 m back, knocked flat
    "CapeStun":          ("CapeHitReaction_Right",                     # button stun: 1.3 m back, dazed
                          "CapeHitReaction_Left",                      # right hand sweeping left: spins toward Batman's left
                          "CapeHitReaction_Left:M"),                   # left hand sweeping right: mirrored
    "BatclawHook":       ("Generic_Hit_Reaction", "", ""),             # short jolt as the claw bites
    "BatclawPull":       ({"clip": "BatClaw_React_01", "mirror": False, # the real yanked stumble, turned 37 deg so it
                           "start": 0.3, "end": 1.5, "turn": 37}, "", ""),  # comes straight at Batman, cut to stop ~1.6 m away
    "BatclawLaunch":     ("Beatdown_Strike_End_01", "", ""),           # vertical launch; the mod adds the slow-mo flip
    "BatclawSlowMoSlam": ("Ground_Slam_01", "", ""),                   # the real Batclaw ground slam, ends flat
}


def main(path, library=None):
    doc = json.load(open(path, encoding="utf-8"))
    names = None
    if library:
        text = open(library, encoding="utf-8").read()
        lib = json.loads(text[text.index("=") + 1:text.rindex(";")])
        names = {c["name"] for s in lib["sets"] for c in s["clips"]}
    for gesture, (main_clip, left, right) in ASSIGN.items():
        if names is not None:
            for spec in (main_clip, left, right):
                spec = spec["clip"] if isinstance(spec, dict) else spec
                clip = spec[:-2] if spec.endswith(":M") else spec
                if clip and clip not in names:
                    raise SystemExit(f"{gesture}: clip {clip} is not in the library")
        g = doc["gestures"].setdefault(gesture, {})
        out = {}
        for k, v in g.items():
            if k in ("animation", "animationToLeft", "animationToRight"):
                continue
            out[k] = v
            if k == "targetBone":
                out.update(animation=main_clip, animationToLeft=left, animationToRight=right)
        if "animation" not in out:
            out.update(animation=main_clip, animationToLeft=left, animationToRight=right)
        doc["gestures"][gesture] = out
    open(path, "w", encoding="utf-8", newline="\n").write(json.dumps(doc, indent=2) + "\n")
    print(f"assigned clips to {len(ASSIGN)} gestures in {path}")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2] if len(sys.argv) > 2 else None)
