# Contributing

Thanks for helping improve Batman: Arkham Knight VR. Changes to the runtime,
input, camera, installer and diagnostics are welcome. Start with the project
boundaries in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md), then read the
specific feature contract and acceptance criteria before changing that area.

## What to check out

Use `Batman-Arkham-Knight-VR` as the collaboration repository. It contains the
mod source, tests, installer, documentation and optional FPVBatmobile integration.
The build also expects a sibling `references` directory containing MinHook,
OpenXR-SDK-Source, Dear ImGui and OpenVR. These are separate upstream projects;
see the pinned revisions and links in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
Keep those checkouts beside this repository so the relative `../references`
paths resolve. Do not commit their generated build output into this repository.

The top-level `F:\Coding\Batman` workspace is a local development layout, not
the collaboration repository. In particular, do not add `BmSDK-AK`,
`installation-backups`, game files, local build directories, or the broad
`references` tree as contents of the mod repository. The optional integration
uses the separately installed BmSDK API and is not required to build AKVR.

## Build

Requirements: Windows, Visual Studio C++ x64 build tools, CMake 3.20 or newer,
Python 3, and the four sibling dependency checkouts listed above. From the
`Batman-Arkham-Knight-VR` directory, configure and build the runtime without
copying it to a game installation:

```powershell
cmake -S . -B build-controller-baseline -G "Visual Studio 18 2026" -A x64 `
  -DAKVR_PROXY=dinput8 -DAKVR_GAME_DIR=
cmake --build build-controller-baseline --config Release --target akvr --parallel
```

Use the Visual Studio generator installed on your machine if it differs from
the example. `AKVR_GAME_DIR` is intentionally empty: builds should not deploy
to a game directory automatically.

## Offline tests

Configure the isolated test project, build it, and run its CTest suite:

```powershell
cmake -S tests -B build-controller-tests -G "Visual Studio 18 2026" -A x64
cmake --build build-controller-tests --config Release --parallel
ctest --test-dir build-controller-tests -C Release --output-on-failure
```

The CMake project also offers `tools/validate_input.ps1` for the broader input
validation workflow. Tests use fixtures and simulated OpenXR paths; passing them
does not establish in-game or headset acceptance. Follow the feature's acceptance
steps in `docs/` and record hardware/runtime details for live results. Do not use
deployment scripts or install a build as part of ordinary review.

## Change and review process

- Keep changes focused and preserve established behavior outside the feature
  being changed.
- For game hooks and memory assumptions, document the executable identity,
  signature or address, ABI, ownership, failure behavior and evidence in the
  relevant engineering note. Mark assumptions and unverified behavior clearly.
- Add or update an offline test for deterministic behavior when practical. Keep
  test fixtures isolated from game-specific hooks and system runtime settings.
- Separate build/test results from in-game and headset results. Never describe an
  offline pass as headset acceptance.
- Include a concise summary, the commands and results observed, and any live
  validation still needed in a pull request.
- Keep upstream license and attribution files with their corresponding code.

## Sharing the project

For ordinary code collaboration, share the `Batman-Arkham-Knight-VR` repository
and its history. A contributor needs the repository plus the four sibling
dependency checkouts to build from source. Share `BmSDK-AK` only when someone is
working specifically on that separate SDK; it is not an AKVR dependency to bundle
or mirror. Never share game binaries, personal installation paths, captured
screenshots/logs, or the contents of `installation-backups` as source files.
