// MKR M0 2026-12-10 (akvr_native/NOTES.md "MARKER REDESIGN PLAN MKR", "TEST PLAN MKR-0") - shared between AKVR (dinput8) and AKN
// (XINPUT9_1_0). Byte-identical in mine (akvr) and the fork (akvr_prmerge). AKVR fills one record per marker INSTANCE found in the
// Scaleform render tree (a "stays on its target" part: each visible child of a list part, or the single part's first branching node);
// AKN reads them with akvr_mkr_instances() and logs them beside every HUD draw of the census.
#pragma once
#include <stdint.h>

struct MkrInstOut
{
    uint64_t node;        // the instance's render-tree node
    uint64_t view;        // its movie view
    int      id;          // stable id while the node lives (1..63); the z-column mark encodes it
    int      part;        // index of the "stays on its target" part in AKVR's part list
    int      list;        // 1 = a child of a list part (Batmobile / objective lists), 0 = a single part
    int      kids;        // children of the instance
    int      marks;       // nodes carrying the z mark this frame (0 = mark off or 3D)
    int      shown;       // visible flag of the instance node
    int      is3d;        // the instance node is a 3D node (never marked)
    float    anchor[2];   // instance origin, HUD sheet NDC (rtW / rtH of the query)
    float    zexp[2];     // expected z column of every piece under a marked child, sheet NDC units (0 = not marked)
    float    zloc[2];     // the local z column written into the marked nodes (twips)
    float    m2[4];       // composed 2x2 of the instance (sheet px per twip) - size + turn of the marker
    uint32_t frame;       // AKVR tree frame counter at the last update
    char     key[64];     // the part's key (e.g. K2/0.0.0.0.1.0.0.0) + "#child"
};
