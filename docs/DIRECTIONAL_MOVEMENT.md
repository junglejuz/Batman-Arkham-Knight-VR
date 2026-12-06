# Head-oriented movement

2026-11-10: the user confirmed the Touch-to-Xbox mapping works, requested it on
by default and selected head-oriented movement next. The runtime bridge now
defaults on when `motiongamepad` is absent; explicitly saved off values remain
respected. The tested installation already saves `motiongamepad=1`.

## Behavior and boundaries

Under **Motion controller gameplay**, select **Head-oriented movement (first person,
on foot)**. This new option defaults to native movement until headset acceptance,
saved as `motiondirection=0` (native) or `1` (head-oriented). First-person mode is
required. Native movement remains a selectable fallback.

The left stick rotates by the headset's horizontal heading relative to the
camera's existing yaw-only recenter reference. Forward follows horizontal look;
pitch and roll do not tilt motion or change speed. Right stick, triggers and
buttons retain their validated Xbox mapping. This adds no player/collider writes,
new engine offsets, IK, roomscale collision or physical combat.

The positive first-person/on-foot camera identification must be refreshed within
100 ms. Its flag/timestamp are atomic across engine/Present threads. Vehicles,
menus, stale/unavailable identification and the native head-aim path retain native
movement, avoiding a second correction where native aiming already receives the
head. This is a conservative gate, not a comprehensive new movement-state detector;
transition and low-FPS behavior require live confirmation.

Invalid head orientation or looking almost vertically leaves only the left stick
neutral inside active head-oriented mode. Other valid inputs remain usable. The
existing focus/session/stale-input safeguards still neutralize the whole virtual
pad. Recenter defines a new forward heading, matching the camera reference.

Publication now follows this frame's existing head locate and any due runtime
recenter. It uses the raw quaternion, not the camera-adjusted tilt. No additional
OpenXR call is made. The pure math preserves magnitude within the unit stick disk,
adds no extra deadzone, and allocates no heap memory.

## Verification and next headset test

The new test covers forward/strafe at 0, +/-90 and 180 degrees, nonzero recenter,
combined pitch/roll, vertical/nonfinite rejection, speed preservation, neutral
invalid-heading behavior and virtual-pad output. Offline tests cannot prove the
game's native movement basis in every camera state.

1. Confirm the Xbox mapping is enabled after launch. In a safe on-foot area,
   enable first person and select head-oriented movement; close the VR menu.
2. Tap forward facing straight ahead, then turn your head 90 degrees without the
   right stick and tap forward again. Report whether movement follows your look,
   stays on the old heading or turns the wrong way.
3. Test strafe/backward, right-stick turns and looking up/down. Stop, recenter,
   then check forward again. Verify opening the VR menu stops gameplay movement.
4. Check Batmobile entry/exit and native head aiming for unchanged steering and
   unexpected lateral input. Select **Native movement** if direction is wrong.

Head-oriented gameplay acceptance is pending. Do not advance to hand-oriented
movement or another mechanic before this increment is verified.

## Small-turn response follow-up

2026-11-10 live report: head-oriented movement works, but seems delayed and needs
large head turns. Inspection of installed `BmGame/Config/BmInput.ini` found
`DeadZone=0.3` on both XboxTypeS_LeftX/aStrafe and XboxTypeS_LeftY/aBaseY. The
same values appear in DefaultInput.ini. This supports a per-axis deadzone as a
likely cause: at full forward stick the rotated sideways component is below 0.3
until about 17.5 degrees; half stick requires about 36.9 degrees. No smoothing
was added by the mapper, so these thresholds can feel like delay.

The virtual output now defaults to 0.3 native-axis compensation in head-oriented
mode, saved as `motiondirection_deadzone`. It applies one radial physical-stick
center threshold, rotates the intended effective vector and inverts a normalized
per-axis deadzone response. This preserves straight-ahead analog input and avoids
injecting drift at center, while small heading components survive the configured
native threshold. No installed game input file was edited. Native, vehicle and
menu axes are not compensated; the VR menu is now explicitly excluded from the
orientation gate as well.

**Improve small head-turn response** toggles compensation for a headset comparison.
The inverse response is an assumption about native axis processing, not a new
measurement of the engine's processed movement vector. Tests verify the model at
every degree across three stick magnitudes, plus an actual XInput conversion at
5 degrees. Live acceptance is needed to confirm the game's final response. Try
5-10 degree head turns at full and half forward stick; also check slow walking,
straight movement, reversal and release-to-stop. If response overshoots, disable
the checkbox and report the difference rather than increasing heading gain.
