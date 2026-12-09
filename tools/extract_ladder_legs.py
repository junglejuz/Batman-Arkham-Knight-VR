"""Build the local ladder leg track from an ActorX export of stock BM_Ladder."""
import math
from pathlib import Path
import struct
import sys

sys.path.insert(0, str(Path(__file__).parent / "EnemyReactionTuner"))
from psa import read_psa

JOINTS = [f"Bip01_{side}_{joint}" for side in ("L", "R") for joint in ("Thigh", "Calf", "Foot")]


def write_tracks(source, output):
    skeleton, animations, read_frame = read_psa(source)
    clips = {clip["name"]: clip for clip in animations}
    idle = clips["Ladder_Idle"]
    climb = clips["Ladder_Walk_Jump_512"]
    # The middle frames contain the alternating boot plants. Skip the
    # approach and leap at the start and the landing/recovery at the end.
    first, last = 16, 32
    if climb["frames"] <= last:
        raise ValueError("The native ladder climb is missing its step frames")
    indices = [next(i for i, bone in enumerate(skeleton) if bone["name"] == joint) for joint in JOINTS]
    frames = [read_frame(idle, 0)] + [read_frame(climb, i) for i in range(first, last + 1)]
    data = bytearray(struct.pack("<4sI", b"AKLL", len(frames) - 1))
    for frame in frames:
        for index in indices:
            x, y, z, w = frame[index][3:7]
            # Undo ActorX's mirror in addition to the non-root quaternion
            # conjugation already handled by the PSA reader.
            q = (-x, y, -z, w)
            n = math.sqrt(sum(v * v for v in q))
            if not math.isfinite(n) or n < .5:
                raise ValueError("Invalid ladder leg quaternion")
            data.extend(struct.pack("<4f", *(v / n for v in q)))
    Path(output).write_bytes(data)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: extract_ladder_legs.py BM_Ladder.psa akvr_ladder_legs.bin")
    write_tracks(sys.argv[1], sys.argv[2])
