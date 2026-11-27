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

## Choosing the right part

A mark is written on one node, but Scaleform composes that colour transform into every descendant's draw, so an attachment captures the selected part's **whole subtree**. The HUD tree now shows how large that is: a row ends in `[N parts]` when it covers more than itself, and `(single)` when it is a leaf. A container row with hundreds of parts will move everything under it, which is usually not what was meant.

The attachment wizard shows the same information before you apply anything:

- `N parts in this part's subtree` - how much the selection covers.
- `N draws captured` - draws that reached the capture texture this frame.
- A cluster warning when the captured pixels form more than one connected group in a 64x64 grid over the sheet. That is a strong hint that the selection holds two widgets, such as a compass plus a neighbouring icon. It is a hint, not a verdict: one widget with widely separated pieces also produces several clusters.

**Solo** takes the selection off the HUD sheet and draws only the captured pixels, in gold, where they were. A piece the capture missed disappears, which is the fastest way to confirm that the whole widget was captured and nothing else was. Solo is diagnostic only; it is never saved.

**Narrow to a child part** lists the selected part's children with their own part counts. Choosing one switches the wizard to that child without leaving the panel, which is the quick way down from a broad container to the single widget inside it.

### One part, two widgets

Sometimes the tree cannot help: a single draw call carries two widgets, so no child part separates them. The compass strip and the grapple icon are the known case. The wizard then lists the capture's connected pieces:

- `The capture holds N separate pieces` appears when the measured capture splits into more than one group.
- Each `use piece N` button shows that piece's size and position on the sheet. Attaching one piece moves only its pixels to the anchor and returns every other captured pixel to the flat HUD, so the neighbour stays exactly where it was.
- **Use the whole part** goes back to attaching everything the capture owns.

A piece is stored as the grid cells it occupied (`hudpiece=<key>:<row>:<cells>...`). On load, and whenever the capture is measured again, those cells are matched against the live capture before they are used. If the layout has moved too far to match, the entry stays on the whole part for that measurement and tries again on the next one; the saved selection is not discarded.

The F2 dump (`akvr_captures\<stamp>\hudlayers.txt`) now carries a `parts` column for the same reason.
