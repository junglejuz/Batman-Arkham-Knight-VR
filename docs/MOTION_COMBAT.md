# Motion Freeflow (VR Rhythm Combat Mode)

The shared test install enables motion combat with the `akvr_motion_combat.enabled` marker beside `BatmanAK.exe`. Remove the marker before launch to disable motion combat.

Deploy the baked VR combat cue PNGs from `assets/combat/*.png` into `Binaries/Win64/akvr_assets/combat/` beside `dinput8Hooked.dll` so the stereo overlay renders the reticles, circles, boomerang swing arrows, and radial counter arcs.

## How it works (VR rhythm flow)

1. **Gaze Lock-On Reticle**: Look at an eligible enemy within 14 m and 34° to place the Punch-To Reticle (`UIMesh_Reticle_PunchTo`) on their chest.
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
- **Arrow swipes are judged over the whole stroke.** An arrow, uppercut or diagonal counts once the hand has travelled 15 cm along the arrow, the swing peaked at 2.0 m/s or more (`SwingMinSpeed`, measured only within the current same-direction run, so a fast wind-up the other way doesn't count), and the hand is still moving at least 1.2 m/s along the arrow (`SwingAlongMinSpeed`). Before this, the hand had to be moving 2.0 m/s along the arrow on the exact frame it passed 15 cm, which dropped real uppercuts and diagonals that were slightly off-axis or already slowing.
- **Indicator location matters, and sliding through it counts.** Combo arrows and circles are mostly about direction, but a full swing or punch only counts if its **slash line** came within `IndicatorLocationTolerance` (0.40 m) of the indicator on screen. The slash line runs from any point of the last 0.35 s of fist travel to the fist now, projected onto the screen plane through the indicator, so a big arcing swipe whose fist passes above the arrow still counts when the swipe cuts across it. A fist that physically slides through the indicator (`IndicatorPassRadius`, 0.22 m) lands with a shorter, lighter stroke: `PassThroughMinTravel` 7 cm at `SwingAlongMinSpeed` or more. Either way the motion must go along the arrow (within about 53° for a slide-through), so a `>>` swipe through a `<<` arrow, or a sideways swipe through an uppercut arrow, fails. Set `IndicatorLocationTolerance` to 0 to ignore location. Hit logs show `slideThrough=` and `locErr=` (the closest the fist looked to the indicator, in cm).
- **Rejected swings say why.** When a swing reaches full travel and near-full speed but still doesn't match the arrow within 250 ms, the log shows `AKVR arrow rejected … reason=location|peak|slowAtEnd|direction|forward` with the measured values.
- **Knockbacks follow the arrow.** For `>>`, `<<` and the four diagonals, the imported reaction clip's knockback is checked against the arrow's side when it starts. If the clip's own travel plus its tuned `turn` would throw the enemy the other way, the throw angle is mirrored onto the correct side (at least 15° off straight back). The log shows `AKVR reaction side fix: …` when this happens.
- **Slide-punch (Punch-To leap) never silently whiffs.** If the leap stalls on something in the path, Batman steers around it (±30°, then ±60°). If he's still blocked by another thug within reach in front, the strike lands on that thug, as in Arkham freeflow. Otherwise a short haptic tick marks the miss. The log shows `AKVR Freeflow leap blocked … reason=enemy|collision|height`.
- **Rhythm.** Combo steps need at least 0.31 s between them (0.08 s during beatdowns and countdowns).
- **Contact.** A recognised swing plays the woosh at once, but the hit lands when the fist decelerates (below 55 % of its peak speed, capped at 0.12 s). Openers toward distant enemies start the leap straight away, so arrival and fist extension coincide.
- **Impact.** Each hit dips world time along Shadow's curves (regular: full speed for 0.10 s, down to 0.30× at 0.20 s, back at 0.50 s; KO: down to 0.20× at 0.50 s, back at 1.20 s). Strength is set per hit type and scales with swing speed. Flurry steps before the finisher skip it, and it stands aside when the aerial vault, Batclaw or air tumble own time dilation. Rumble plays as a clip that holds, then fades.

All of these values live in `akvr_combat_tuning.json` beside `BatmanAK.exe` (source: `integrations/Roomscale/akvr_combat_tuning.json`). The game re-reads it every 0.5 s, so you can tune in the headset. The BmSDK log shows `AKVR combat tuning: …` when it loads, `AKVR strike contact …` when a hit lands, and `AKVR impact …` for each impact. When a prompt runs out on a live enemy, `AKVR combo expired prompt=… reason=… counterBlocked=… L[…] R[…]` lists each hand's best attempt: run along the arrow, peak speed, speed along the arrow, frames rejected for an open hand or for cooldown, and time since that hand's last hit. Use it to tell why a swing was not accepted.
