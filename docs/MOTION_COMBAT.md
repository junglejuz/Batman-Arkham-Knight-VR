# Motion Freeflow (Arkham Shadow Rhythm Mode)

The shared test install enables motion combat with the `akvr_motion_combat.enabled` marker beside `BatmanAK.exe`. Remove the marker before launch to disable motion combat.

Deploy the baked Arkham Shadow combat cue PNGs from `assets/combat/*.png` into `Binaries/Win64/akvr_assets/combat/` beside `dinput8Hooked.dll` so the stereo overlay renders the exact Arkham Shadow reticles, circles, boomerang swing arrows, and radial counter arcs.

## How it works (1-to-1 Arkham Shadow rhythm flow)

1. **Gaze Lock-On Reticle**: Look at an eligible enemy within 6.5m to place the Arkham Shadow Punch-To Reticle (`UIMesh_Reticle_PunchTo`) on their chest.
2. **Freeflow Leap Opener**: Make a fist (`grip >= 0.70`) and throw a punch while looking at the locked-on enemy. Batman zips directly to melee range and lands the opener strike with a golden impact flash — no physical body-capsule sweep required.
3. **Rhythm Combo Prompts**:
   - **Golden Circle (`punch_ring`)**: Straight punch with **either hand**.
   - **Golden Boomerang Chevrons (`swing_left` / `swing_right`)**: **Hand-specific** inward hook (left hand sweeps right for `>>`, right hand sweeps left for `<<`).
   - **Golden Upward Chevron (`swing_uppercut`)**: Upward punch with either hand.
   - **Critical Strikes**: High-velocity punches on prompted hits deal extra damage, add `+2` combo, and trigger the fiery Critical Strike flash.
   - **Target Switch**: Look at another enemy mid-combo and throw a straight punch to leap to them without dropping your combo.
   - **Beatdown**: Rapid alternating straight punches on a stunned enemy.
4. **Counter & Off-Screen Counter**: Cyan radial spikes mark normal counterable attacks, yellow marks blade attacks, and red marks unblockable attacks. Peripheral cyan spikes with the Batman arm icon mark off-screen threats. Open your hand and reach toward the attacker (or straight to the side for a no-look counter).
5. **Evade**: Click Left or Right thumbstick while pushing the left stick sideways or backwards to dash out of danger.
