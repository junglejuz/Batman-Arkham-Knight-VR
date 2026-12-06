# Cape grab physics trial

The native joint moved the cape outward and released it, but the edge fell short during a scripted chest wrap. The scripted trial establishes the physics baseline for the separate VR cape grab test.

## Live cape mapping

The default Batsuit's `Batman_BM3_V2_Skin_Cape` mesh had 78 render bones and seven nine-link chains in `BackwardIdle`. The mesh had neither an active APEX clothing object nor a UE3 physics asset. The cape component and state controller pointed to the same private Rocksteady solver. Its native records linked the rendered outer chains to PhysX dynamic bodies.

- The left edge is `Bone_Cape_1`. Native record 8, chain 0, link 2 maps to render bone 9, `Bone_Cape_1_03`.
- The right edge is `Bone_Cape_7`. Native record 40, chain 6, link 2 maps to render bone 41, `Bone_Cape_7_03`.
- The probe measures directions from the cape mesh's clavicle bones. Actor yaw gave a different frame in the test save.

## Trial results

Tested on foot in the Bleake Island save, on the executable and PhysX DLL identified by SHA-256 in the diagnostic sources. The game stayed running through each trial. Only a single right-side body was driven.

- Applying a capped spring force at link 1 gave a peak displacement of 0.011 PhysX units with a 0.180 target.
- A temporary PhysX D6 joint on link 1 reached 0.070. The same drive settings on link 2 reached 0.141 on the outward pull, with visible edge movement of 8.73 game units. The body returned to within 0.011 PhysX units of its starting lateral position after release.
- With link 2, the combined outward, forward and inward sweep missed its final target by 0.308 PhysX units. During the inward pass the forward displacement receded to 0.222 against a 0.450 target. After joint release, lateral displacement settled to 0.001 from the start. The test did not establish why forward travel fell off during the wrap.

## Reproducing the diagnostic

`tools/CapePhysicsProbe.cs` inventories the live cape without writing to it. `tools/CapePullTrial.cs` adds a separate one-shot script with a hash-gated native test. Place both in `BmGame/Scripts` for a diagnostic run only. Load the default suit while stationary on foot, then create the file `akvr-cape-pull.once` in the game's Windows temp directory. The trial consumes the file and logs target error and release to `Binaries/Win64/BmSDK.log`. Remove both diagnostic scripts after the game exits. The normal mod deployment does not include them.

The revised diagnostics captured an early release after a 187 ms frame gap. The cape moved 0.007 PhysX units in that sample. The trial waits for 600 ms of stable position and facing in an unpaused world before it consumes the signal. Create the file again to run a fresh trial in the same game session.

The wider wrap test used link 3 (`Bone_Cape_1_04` and `Bone_Cape_7_04`) and a slower arc around Batman's side. The first attempt stopped after a 453 ms gap while the edge had moved only 0.004 PhysX units. The foreground retry completed. The right edge moved 25.94 game units forward on the outside pass, then dropped to 10.77 as the target came inward. It released 0.490 PhysX units from the final target and settled within 2.35 game units of its starting lateral position. Moving the grab lower improved the outside approach. The cape still lost forward travel and failed to track across the chest.

## VR grab test

The test build enables the grab with `Binaries/Win64/akn/cape_grab.enable`. Enable **Track both arms**, stand on foot in the default suit, and reach back near one side of the waist. Squeeze that hand's grip near the cape edge. While held, the resolved palm drives the native joint. Release the grip to let the cape fall. Each hand can grab independently. A squeeze outside the pickup area continues to use the regular controls.

Start with a short outward pull and release on each side. Check that the cape catches and releases with the grip and that the right grip still grapples away from the cape. Then try moving the cape forward, along the waist, or around the torso. The mod does not play a scripted motion for the VR grab. Report which hand you used, whether the cape caught, and where it stopped following. Hold and release events appear under `AKVR cape grab` in `BmSDK.log`.

Remove `cape_grab.enable` to turn off the headset experiment. Run the separate scripted trial with the headset experiment off.
