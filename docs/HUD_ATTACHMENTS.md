# HUD attachments

In stereo gameplay, open the VR overlay and expand **HUD parts (move, resize, attach)** in the HUD section. Use **Find the HUD parts** while the element you want is visible. Open its row and choose **Attach…**. The selected element highlights gold. Choose an anchor and tune its position, rotation, and scale. The wizard saves each adjustment when you finish editing it, and closing the overlay saves the current placement. **Apply** saves and closes the wizard. **Cancel** restores the placement you had when you opened the wizard. **Reset Adjustments** restores the current anchor’s defaults. **Flat HUD** returns the element to its original layout and retains the adjustment for each anchor.

Give a HUD part a **Widget name** in the attachment wizard. The name appears in the HUD tree and is stored alongside the part’s existing key. You can rename a widget without changing its placement. The headset anchor starts at 65 cm. The arm and hand anchors require the tracked Batman arms and are local to the animated bone. A parent and one of its descendants share the same draw group, so only one can own that group at a time. World markers, reticles, detective scan callouts, and the menu HUD retain their normal paths.

## Runtime integration

The attachment path uses the existing Scaleform tree tags on the engine-stereo HUD sheet. The runtime maps each supported vertex shader to its original DXBC color inputs and separates mixed batches using their per-piece color and position rows. For example, `9938094af96353c0` reads color rows 12 and 13. Live captures showed a stale tag in unread row 14. The verified filter paste shader can inherit ownership from texture slot 0 after a transparent clear, when all observed writes in the same HUD sequence have the same owner. A write of unknown origin or a second widget invalidates that ownership. Draws without a verified owner stay flat. Shaders that receive color only via vertex data need additional ownership information from the game before their pieces can be attached. The active anchor and saved adjustments use the existing AKVR settings file, keyed by the discovered part’s persistent ID.

The roomscale helper reads the verified Batman rig’s `SpaceBases` and `LocalToWorldBoneAtom` using the same bone indices as arm IK. The native renderer latches the snapshot with the camera-finalize stamp used by the stereo pair. Both eyes project the character attachment using that pair’s world-to-eye matrices. The headset attachment uses the head pose and eye FOV used by the gameplay HUD pass.

## Headset acceptance

1. Select a visible flat HUD group, such as a compass or status group. Check the gold highlight, switch to **Headset**, and adjust depth. Verify that the entire group moves once and that adjacent elements stay in place.
2. Try both hands, forearms, and upper arms from a calibrated first-person stance. Turn the wrist, bend the elbow, and turn the head while the arm is still. Check that the group follows the visible character and remains aligned in both eyes. Repeat with seated tracked arms if available.
3. Apply two independent attachments. Cancel an edit, restart to check persistence, then set one group back to **Flat HUD**. Confirm that the other group retains its placement.
4. Check tracking loss, pause, the map, and a loading transition. Compare aiming reticles, world markers, detective callouts, and GPU frame time with the baseline.

The offline suite covers settings, selection, fallback gating, rig stamps, and projection. In-game draw coverage, bone registration, and GPU frame time still require headset validation.
