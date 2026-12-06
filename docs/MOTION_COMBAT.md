# Motion Freeflow (Arkham Shadow Rhythm Mode)

The shared test install enables motion combat with the `akvr_motion_combat.enabled` marker beside `BatmanAK.exe`. Remove the marker before launch to disable motion combat.

Deploy the baked Arkham Shadow combat cue PNGs from `assets/combat/*.png` into `Binaries/Win64/akvr_assets/combat/` beside `dinput8Hooked.dll` so the stereo overlay renders the exact Arkham Shadow reticles, circles, boomerang swing arrows, and radial counter arcs.

## How it works (1-to-1 Arkham Shadow rhythm flow)

1. **Gaze Lock-On Reticle**: Look at an eligible enemy within 14 m and 34° to place the Arkham Shadow Punch-To Reticle (`UIMesh_Reticle_PunchTo`) on their chest.
2. **Freeflow Leap Opener**: Make a fist and throw a full punch while looking at the locked-on enemy. Batman zips to melee range and lands the opener strike.
3. **Rhythm Combo Prompts**:
   - **Golden Circle (`punch_ring`)**: Straight punch with **either hand**.
   - **Golden Boomerang Chevrons (`swing_left` / `swing_right`)**: **Hand-specific** inward hook (left hand sweeps right for `>>`, right hand sweeps left for `<<`).
   - **Golden Upward Chevron (`swing_uppercut`)**: Upward punch with either hand.
   - **Critical Strikes**: Punches at 3.2 m/s or faster on prompted hits deal extra damage, add `+2` combo, and get a deeper impact slow-down.
   - **Target Switch**: Look at another enemy mid-combo and throw a straight punch to leap to them without dropping your combo.
   - **Beatdown**: Rapid alternating straight punches on a stunned enemy.
4. **Counter & Off-Screen Counter**: Cyan radial spikes mark normal counterable attacks, yellow marks blade attacks, and red marks unblockable attacks. Peripheral cyan spikes with the Batman arm icon mark off-screen threats. Open your hand and reach toward the attacker (or straight to the side for a no-look counter).
5. **Evade**: Click Left or Right thumbstick while pushing the left stick sideways or backwards to dash out of danger.

## Weight and rhythm (Shadow PunchDetector / IsGoodPunch / PlayerCombatSlomo)

- **Full swings only.** A punch or arrow swipe counts after at least 15 cm of travel while the hand is still moving at 2.0 m/s or more (1.8 m/s for beatdowns). Swing travel only builds while the hand moves faster than 0.8 m/s. Flicks and slow pushes are ignored. Real punches measure 3–6 m/s; slow pushes measure 1–1.7 m/s. Each hand then cools down for 0.5 s.
- **Rhythm.** Combo steps need at least 0.31 s between them (0.08 s during beatdowns and countdowns).
- **Contact.** A recognised swing plays the woosh at once, but the hit lands when the fist decelerates (below 55 % of its peak speed, capped at 0.12 s). Openers toward distant enemies start the leap straight away, so arrival and fist extension coincide.
- **Impact.** Each hit dips world time along Shadow's curves (regular: full speed for 0.10 s, down to 0.30× at 0.20 s, back at 0.50 s; KO: down to 0.20× at 0.50 s, back at 1.20 s). Strength is set per hit type and scales with swing speed. Flurry steps before the finisher skip it, and it stands aside when the aerial vault, Batclaw or air tumble own time dilation. Rumble plays as a clip that holds, then fades.

All of these values live in `akvr_combat_tuning.json` beside `BatmanAK.exe` (source: `integrations/Roomscale/akvr_combat_tuning.json`). The game re-reads it every 0.5 s, so you can tune in the headset. The BmSDK log shows `AKVR combat tuning: …` when it loads, `AKVR strike contact …` when a hit lands, and `AKVR impact …` for each impact.
