# First gameplay mapping: Touch to Xbox

The user confirmed this mapping in game on 2026-11-10. It now defaults on.
The next optional increment is [head-oriented movement](DIRECTIONAL_MOVEMENT.md),
which has its own pending headset acceptance.

The user confirmed live input/touch detection, reported the tracking/recovery
checks as passing and authorized this next increment on 2026-11-10. This is a
standard gamepad mapping, not physical combat, controller aiming, IK, roomscale
collision, or a new HMD/hand-oriented locomotion system. Real game acceptance
of the initial mapping was confirmed by the user on 2026-11-10.

## Enable and test

Deploy the Release build with `tools/deploy_input.ps1` while Batman is closed.
Launch the usual VR shortcut, press F8, expand **Motion controller gameplay** and
check **Use OpenXR controllers as gamepad**. This setting now defaults on and is
saved as `motiongamepad=0/1` in AKVR's existing settings. Enabling it also enables
controller sampling. Turn off Virtual Desktop's gamepad emulation for this test
if it is currently enabled, so a separate emulation path cannot mask the result.
An existing explicitly saved off setting is respected; the current tested
installation already has `motiongamepad=1`. The off switch remains available.

- Quest A/B/X/Y map to Xbox A/B/X/Y.
- Left stick maps to native movement; right stick maps to native camera input.
- Left/right triggers map to Xbox LT/RT.
- Left/right grip squeeze maps to LB/RB: press at 0.65, release below 0.45.
- Stick clicks map to L3/R3. Existing both-stick-click hold opens the VR menu;
  both clicks together are hidden from gameplay. The existing double-tap gesture
  for first-person mode remains unchanged. F8 is always the keyboard fallback.
- Pause, map and D-pad shortcuts are not included in this first test. Use the
  game's existing keyboard controls for those until this mapping is verified.

First confirm movement and release-to-stop, camera input, the four face buttons,
both triggers and both grips. Next open/close the VR menu: it must navigate without
moving Batman. Open/close the Quest dashboard and check that no control remains
held. Finally turn the new mode off and verify the previous gamepad path returns.
Record which actions fail, whether the diagnostics still change, and any stuck or
duplicate input. Rendering/camera/vehicle regression acceptance is still separate.

## Implementation and safety

`GameplayPad` maps fixed-size observations to a virtual Xbox state. All publication
payload fields are atomic; bounded sequence reads avoid data races and blocking
locks between the Present producer and game/menu readers. Analog values are
finite-checked, clamped and converted to the full XInput ranges. The mapper adds
no extra stick deadzone; the game's existing XInput deadzone remains authoritative.
Touch states alone never generate game presses. Partial inactive/failed actions
neutralize independently. Buttons do not require position tracking to be valid.

When enabled, the game's existing IAT and system XInputGetState seams return only
virtual pad 0; slots 1..3 are disconnected. The underlying emulated/physical pad
state is replaced, not merged. Disabling the mode returns to normal forwarding.
The existing menu filter blanks gameplay while its raw virtual state navigates
ImGui and drives the menu chord. Menu blanking changes the synthetic packet identity
so held input is released even if the underlying state has not changed.

Focus/session loss, failed frame start, disabled sampling, invalid snapshots, and
samples older than 250 ms yield a neutral connected virtual pad, never a fallback
to stale VD emulation. Packet numbers stay stable for unchanged mapped state.
Startup/off-to-on transitions wait for a fresh publication and reset grip hysteresis.
The code allocates no heap memory or additional OpenXR objects/calls in mapping.
No game binary offsets, keyboard injection or new exported DLL ABI were added.

Offline tests cover assignments, analog endpoints, inactive/nonfinite input,
grip hysteresis, stale/focus/suspend behavior, packet stability and 100,000 concurrent
publications. The real-loader simulated-runtime host also routes its 23,600 sampled
frames through the production mapper, checking neutral focus/failure states and
independent left/right trigger/button output. The actual game's poll route and
gameplay behavior still need the next live test.
