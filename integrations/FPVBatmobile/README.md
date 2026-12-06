# Local FPVBatmobile camera bridge

FPVBatmobile 1.2.1 redirects `R3rdPersonCamera.UpdateCamera`, calls the original,
then replaces `CameraCache.POV`. This erases AKVR's already-applied rotation and
lean in pursuit mode. Battle Mode retains the native tracked rotation instead.

The optional `AkvrCameraBridge.cs` resolves `akvr_script_camera_finalize` in an
already-loaded AKVR DLL. After the original script writes both camera caches,
call it from the end of `OverrideFinalCamera`:

```csharp
AkvrCameraBridge.Apply(Owner.Ptr, UsesNativeBatmobileAim(controller, vehicle),
    vehicle.Rotation.Pitch, vehicle.Rotation.Yaw, vehicle.Rotation.Roll);
```

This is local integration guidance and our helper code; the Nexus mod itself is
not redistributed. Back up the original script outside BmGame before editing:
BmSDK scans .cs files recursively and a backup left there can compile twice.

The native bridge accepts only AKVR's live camera, with head tracking enabled,
a running headset session, and native stereo active. It snapshots the headset
rotation/lean, composes them after the script, and updates the base rotation and
pose matching used by HUD and CAMRESTORE. It leaves history free of headset
rotation and removes the old third-person positional corrections from restoration.
Battle Mode keeps the existing native rotation, avoiding two head rotations.

Pitch behavior requested for driving: stick/mouse look pitch lives in the head's
frame, so yaw stays level even looking up/down. The physical vehicle's pitch and
roll form the body frame, so actual jumps/slopes/banking still tilt the view. No
global pitch settings are changed, and stock cameras retain their existing path.

Validation: Release x64 DLL build, local script/helper compile against installed
BmSDK 0.21.0, and nine CTest checks including decoupled pitch at steep mouse look,
physical jump/bank, body-relative lean, pure restore base, and native aim rotation
preservation. In-game entry/exit, head tracking, head aiming, recenter, and headset
comfort remain unverified until the user tests this build.

The BmSDK log confirms a successful application once with:
`FPVBatmobile: AKVR head tracking active after script camera, with decoupled look pitch and physical chassis tilt.`

Updating the Nexus mod may replace the patched call; recheck integration after an update.
