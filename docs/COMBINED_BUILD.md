# Combined development build

Use the `Batman-Arkham-Knight-VR` checkout as the source for combined testing.
The normal build directory is the sibling `builds/current`. Each target gets
its own subdirectory there. Use a separate output directory for experimental
worktrees because CMake caches the source path.

## Offline validation

Use Visual Studio C++ x64 build tools, CMake, Python, PowerShell 7, .NET 10, and
the dependencies in [Contributing](../CONTRIBUTING.md). Run these commands from
the source checkout.

```powershell
rtk proxy pwsh -NoProfile -File tools/validate_input.ps1
rtk proxy cmake -S native -B ../builds/current/native -G "Visual Studio 18 2026" -A x64
rtk proxy cmake --build ../builds/current/native --config Release --target akn --parallel
rtk proxy cmake -S tools/arm_registration -B ../builds/current/arm-registration -G "Visual Studio 18 2026" -A x64
rtk proxy cmake --build ../builds/current/arm-registration --config Release --parallel
rtk proxy cmake -S tools/sprint_steering -B ../builds/current/sprint-steering -G "Visual Studio 18 2026" -A x64
rtk proxy cmake --build ../builds/current/sprint-steering --config Release --parallel
rtk proxy ctest --test-dir ../builds/current/sprint-steering -C Release --output-on-failure
```

Native stereo needs the NVIDIA NGX SDK under `native/third_party/ngx`. To also
compile the managed scripts, set `$BmSdkDll` to the DLL installed by BmSDK under
the game's `Binaries/Win64/sdk`.

```powershell
rtk proxy dotnet build integrations/Roomscale/Roomscale.csproj -c Release "-p:BmSdkDll=$BmSdkDll" --artifacts-path ../builds/current/managed
```

`tools/validate_input.ps1` accepts `-BuildRoot` for an isolated test directory
and `-UalFixture` for a local Ultimate ASI Loader DLL. Its report under
`runtime/input-validation.json` records source fingerprints and test results.

## Test installation

- The combined UAL/BmSDK layout uses the runtime `dinput8.dll` as
  `dinput8Hooked.dll`, the native stereo `XINPUT9_1_0.dll`, the arm registration
  and sprint steering ASIs, and the source scripts in `integrations/Roomscale`.
  `tools/deploy_roomscale.ps1` updates the runtime and its roomscale scripts.
  `tools/deploy_batmobile_camera.ps1` handles migration from the old external
  FPVBatmobile mod to the integrated cockpit camera.
- Before changing the shared game install, compare the latest compatible changes
  and deployment records. Back up the active files and settings, verify replaced
  and preserved files by hash, and check which build the next load log describes.
  Record in-game and headset acceptance separately from compiled or offline results.
- `rtk proxy python tools/make_package.py` builds the standalone installer ZIP
  under `builds/current/packages`. The ZIP carries the runtime and native stereo.
  The combined BmSDK test also requires the scripts and ASIs listed above.
