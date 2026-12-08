"""Bake the Arkham Shadow Batarang reticle into two runtime PNGs.

  reticle_batarang_base.png    wings + centre ring (static)
  reticle_batarang_braces.png  the two "( )" braces at rest (rotated about the centre at runtime)

Both share one square canvas and centre. The wing tips touch the left/right edges, so the
ink width is exactly the canvas width (xr.cpp: kShadowReticleInkWidth = 1).

usage: python tools/bake_shadow_reticle.py [atlas.png] [--preview out.png]
"""
import argparse
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_ATLAS = (ROOT.parent / "references/arkham-shadow/350961/combat-indicators/png/"
                 "Reticles_V3_1_Atlas_UI_275a13b7_1015256943761909069.png")
OUT_DIR = ROOT / "assets/combat"

SIZE = 512
TINT = (217, 250, 255)            # HUD_Reticles_Batarang_Mat _Color (0.851, 0.980, 1.0)

# Atlas pieces (alpha bounds, inclusive-exclusive).
WING = (48, 255, 192, 336)         # left wing, tip pointing out
BRACE = (252, 241, 271, 356)       # left brace "("
RING = (719, 251, 759, 291)

# Layout in half-widths (1 = canvas edge), measured from the Shadow capture.
WING_INNER = 0.47                  # wing spans WING_INNER..1.0
WING_CENTRE_Y = -0.02              # negative = up
BRACE_CENTRE_X = 0.435


# The wing's alpha holds two layers (~128 membrane, ~176-207 body/outline); the Shadow capture shows both solid.
WING_LAYER_LO, WING_LAYER_HI = 48, 112


def wing_solid(img):
    alpha = img.getchannel("A").point(
        lambda a: max(0, min(255, round((a - WING_LAYER_LO) * 255 / (WING_LAYER_HI - WING_LAYER_LO)))))
    out = img.copy()
    out.putalpha(alpha)
    return out


def tinted(img):
    alpha = img.getchannel("A")
    out = Image.new("RGBA", img.size, TINT + (0,))
    out.putalpha(alpha)
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("atlas", nargs="?", default=str(DEFAULT_ATLAS))
    ap.add_argument("--preview")
    args = ap.parse_args()

    atlas = Image.open(args.atlas).convert("RGBA")
    half = SIZE / 2
    wing_src = wing_solid(atlas.crop(WING))
    wing_box = wing_src.getchannel("A").point(lambda a: 255 if a > 8 else 0).getbbox()
    wing_src = wing_src.crop(wing_box)
    scale = (1.0 - WING_INNER) * half / wing_src.width   # one scale for every piece

    def piece(rect):
        src = rect if isinstance(rect, Image.Image) else atlas.crop(rect)
        size = (max(1, round(src.width * scale)), max(1, round(src.height * scale)))
        return tinted(src.resize(size, Image.LANCZOS))

    def paste(canvas, img, cx, cy):
        canvas.alpha_composite(img, (round(half + cx * half - img.width / 2),
                                     round(half + cy * half - img.height / 2)))

    wing, brace, ring = piece(wing_src), piece(BRACE), piece(RING)
    wing_cx = 1.0 - wing.width / half / 2

    base = Image.new("RGBA", (SIZE, SIZE), TINT + (0,))
    paste(base, wing, -wing_cx, WING_CENTRE_Y)
    paste(base, wing.transpose(Image.FLIP_LEFT_RIGHT), wing_cx, WING_CENTRE_Y)
    paste(base, ring, 0.0, 0.0)

    braces = Image.new("RGBA", (SIZE, SIZE), TINT + (0,))
    paste(braces, brace, -BRACE_CENTRE_X, 0.0)
    paste(braces, brace.transpose(Image.FLIP_LEFT_RIGHT), BRACE_CENTRE_X, 0.0)

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    base.save(OUT_DIR / "reticle_batarang_base.png")
    braces.save(OUT_DIR / "reticle_batarang_braces.png")
    bbox = base.getchannel("A").point(lambda a: 255 if a > 8 else 0).getbbox()
    print(f"scale={scale:.3f} base ink bbox={bbox}")

    if args.preview:
        sheet = Image.new("RGBA", (SIZE * 3, SIZE), (0, 0, 0, 255))
        for i, angle in enumerate((13, 0, -13)):
            frame = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 255))
            frame.alpha_composite(base)
            frame.alpha_composite(braces.rotate(angle, resample=Image.BICUBIC))
            sheet.paste(frame, (i * SIZE, 0))
        sheet.convert("RGB").save(args.preview)


if __name__ == "__main__":
    main()
