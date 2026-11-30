# Motion combat in the shared VR build

MotionCombat runs as a Roomscale script on the game thread. The test install enables it with the empty-or-text file `akvr_motion_combat.enabled` beside BatmanAK.exe. Move the marker away before launch to disable the experiment. The same switch enables the counter indicator.

Enter an active on-foot Freeflow fight with both hands free. Pull your hand back, squeeze grip outside the Batarang chest holster, then punch toward the enemy. The script requests the stock quick strike and release. Knight selects the strike target. To counter, release grip and trigger and reach toward the attacker during the cyan warning. The game selects the counter move. Gesture counters require a single qualifying attacker because the stock counter entry point accepts no target parameter.

The scripted action is restricted to active combat, tracked hand poses and a valid headset view. An equipped hand gadget suspends recognition. The detector rearms independently for each hand after retraction, and drops its motion history after a tracking or recenter interruption. Reach and speed thresholds still need calibration in the headset.

BmSDK.log records script activation, cue submissions, requested strikes and returned counter results. The VR mode log records the first counter cue draw in each eye. Shared deployment records under installation-backups identify the accompanying native binaries, backed-up settings and script hashes.
