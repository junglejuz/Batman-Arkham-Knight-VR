# VR gameplay features (reference)

Every VR gameplay feature the mod has today, taken from the code on 2026-11-30.
This is a reference for future in-game gameplay hints. Nothing here changes behaviour.
"Default" is the shipped install (`akvr_settings.ini` from the installer).

## 1. Basic controls (Quest Touch)

| Input | What it does | Notes |
|---|---|---|
| Left stick | Move | Follows where you look (head-oriented) |
| Right stick | Turn camera | |
| A (right) | Grapple / interact | |
| B (right) | Cape stun | |
| X (left) | Call Batmobile (on foot) | Acts as X when not on foot |
| Y (left) | Counter | |
| Menu (left) | Pause menu | |
| Click left stick | Sprint | Turns off when you let go of the stick |
| Click right stick | Crouch on/off | Only when standing on the ground |
| Left grip (off foot) | LB | On foot it is used only for gestures |
| LT / RT on foot | Muted | Used by holster gadgets and the chest Batarang instead |

## 2. System

| Action | How |
|---|---|
| Open / close VR menu | Hold both stick clicks for 0.6 s (or F8) |
| Navigate VR menu | Left stick, A = select, B = close |
| First person on/off | Double-click both sticks |
| Recenter | Hold headset Menu/Meta button (or F12) |
| Screenshot | F2 |

## 3. Body and movement

| Feature | How | What happens | Default |
|---|---|---|---|
| Head-oriented walking | Push left stick | Batman walks where you look | On |
| Roomscale steps | Physically step | Body follows once your head leaves a 7 cm lean zone | On |
| Body follow | Turn your head | Body turns after 35° of free neck turn | On |
| Physical crouch | Crouch for real | Legs bend after a 14 cm head drop | On |
| Lean | Lean for real | Torso leans with you (up to 30 cm) | On |
| No head bob | — | Walking bob removed from the view | On |

## 4. Hands

| Feature | How | What happens | Default |
|---|---|---|---|
| Finger posing | Grip / trigger / thumb rest | Grip curls 3 fingers, trigger curls index, thumb touch closes thumb | On |
| Hand collision | Put hand on a wall or object | Hands and forearms stop and slide on surfaces | On |
| Fingers wrap | Touch a surface | Fingers bend around it | On |
| Grab props | Grip within 14 cm of a loose object | Pick it up, carry with one or two hands | On |
| Throw props | Swing and release grip | Object is thrown with your hand speed | On |
| Grab enemy limbs | Grip a knocked-out enemy's arm, head or leg | Drag the ragdoll around | On |

## 5. Gadgets (hip holsters)

| Feature | How | What happens | Default |
|---|---|---|---|
| Draw / stow | Tap grip at a hip holster | Gadget eases into that hand; tap again to put back | On |
| Pull out | Hold grip at holster and pull away | Gadget follows hand; release grip anywhere to return it | On |
| Assign gadget | Hold grip at holster for 0.6 s | Gadget wheel opens; pick with that hand's stick | On |
| Swap rule | Pick a gadget already on the other hip | The two holsters swap | On |
| Stow marker | Bring the gadget hand back to its hip | Blue ring shows where to stow | On |
| Aim | Touch / lightly press the trigger | Aim with the gadget | On |
| Fire | Pull trigger fully | Gadget fires | On |
| Throw gadget | Swing and release grip (≥ 1.5 m/s) | Throws the gadget the way you swung | Per gadget, off |
| Hand or headset aim | VR menu > Gadgets | Aim from the hand or from your view | Per gadget, headset |
| Keep IK | VR menu > Gadgets | Arms stay yours while the gadget fires | Per gadget, off |

Only one gadget can be in your hands at a time. Either hand works.

## 6. Batarang

| Feature | How | What happens | Default |
|---|---|---|---|
| Draw | Squeeze grip at your chest emblem | Batarang appears in that hand | On |
| Throw | Swing at least 18 cm, fast (≥ 1.2 m/s), release grip | Thrown where you look; locks onto an enemy near view centre | On |
| Cancel | Release slowly | Batarang goes back to the belt | On |
| Curve | — | Flies in a boomerang arc toward the throwing side | On |

## 7. Detective mode

| Feature | How | What happens | Default |
|---|---|---|---|
| Detective mode | Tap a grip beside your headset (temple) | Toggles detective mode | On |

## 8. Cape

| Feature | How | What happens | Default |
|---|---|---|---|
| Cape stun | Hold trigger, sweep hand across your chest (or press B) | Cape sweep stuns enemies in front | On |
| Glide | Hold both triggers, arms raised and spread, while falling / from a perch | Batman glides | On |
| Edge launch | Same pose at a ledge or rooftop edge | Steps off into a glide | On |
| Steer glide | Right / left stick, or turn your head | Banks the glide | On |
| Dive bomb | While gliding, drop or tuck your arms | Dives; raise and spread arms to stop | On |
| Cape grab | Grip behind your hip near the cape edge | Hold and move the cape | Off (experimental) |

## 9. Motion combat (Arkham Shadow style)

Opt-in: needs the file `akvr_motion_combat.enabled` next to `BatmanAK.exe`.

| Feature | How | What happens |
|---|---|---|
| Lock-on | Look at an enemy (up to 9.2 m) | Reticle on the enemy's chest |
| Leap opener | Make a fist and punch | Batman leaps to the enemy and strikes |
| Golden circle | Straight punch, either hand | Combo hit |
| Hook chevrons | Hook with the matching hand (left `>>`, right `<<`) | Combo hit |
| Up chevron | Uppercut | Combo hit |
| Down chevron | Hammer-fist downward | Combo hit (always critical) |
| Critical strike | Punch a prompt very fast (≥ 3.2 m/s) | Extra damage, +2 combo |
| Target switch | Look at another enemy and punch | Leap to them, combo kept |
| Beatdown | Rapid punches on a stunned enemy (numbered rings) | Flurry |
| Counter | Reach toward the attacker (open hand or fist) | Counter hit |
| Off-screen counter | Reach out to the side of an unseen attacker | Counter hit |
| Threat colours | — | Cyan = counter, yellow = blade, red = unblockable |
| Evade | Click a stick while pushing the left stick | Dash away (back if stick centred) |

## 10. Batmobile

| Feature | How | What happens | Default |
|---|---|---|---|
| Cockpit view | Drive in first person | Seated cockpit camera | On with first person |
| Handles / wheel | Grip the calibrated handles or wheel rim and turn | Steer by hand | After calibration (VR menu > Developer) |
| Exit | Pull one handle up | Leave the car | After calibration |
| Eject | Pull both handles up | Eject | After calibration |
| Battle Mode | Grip the dash switch (cockpit) or click right stick | Switch to Battle Mode | After calibration |
| Battle monitor | — | Dash screen shows the outside camera | Off |

## 11. HUD and screens

| Feature | How | Default |
|---|---|---|
| HUD attachments | VR menu > HUD > HUD parts: pin parts to head, arm, hand, dashboard or gadget hand | Off until set up |
| Map on forearm | VR menu > Menus and screens | Off |
| Wrist hologram | VR menu > Menus and screens (test card) | Off |

## Notes

**Where older docs or menu text disagree with the code**
- README says "Call Batmobile = left grip"; on foot it is left X.
- README says glide is "grips near your waist"; it is both triggers with arms raised and spread.
- README says the VR menu hold is 0.5 s; it is 0.6 s.
- README lists "Attack = X"; X is not a strike on foot, so attacking needs motion combat.
- MOTION_COMBAT.md says fist at grip 0.70 and lock-on 6.5 m; the code uses 0.65 and 9.2 m.
- BATARANG_HAND_THROW.md still says "plan only"; the throw is implemented.
- VR menu text still says "grips LB/RB", "Pause not mapped yet" and "Starts with 25 cm" (shipped value is 7 cm).

**Main thresholds**
- Grip / trigger counts as pressed at 0.65 and released below 0.45 (props and ragdolls: 0.72 / 0.35).
- Holster zone 15 cm; tap = press and release inside it; wheel after holding 0.6 s inside it.
- Chest Batarang zone: 18 cm radius around the sternum.
- Detective mode: hand within 31 cm of the head, at least 10 cm to the side.
- Cape stun: trigger, sweep at least 25 cm across within 350 ms, ≥ 1.2 m/s.
- Glide: hands no lower than 46 cm below the head and at least 28 cm apart.
- Punch: fist + at least 14 cm travel at ≥ 0.9 m/s. Counter: 22 cm reach toward the attacker (41 cm sideways for off-screen).
