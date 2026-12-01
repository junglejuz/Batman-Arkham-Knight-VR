# Crash watcher and run reports

Tools for finding out why a test run crashed, hung or ran slowly. They run **outside the game**.
They only read the game folder and never change mod behaviour or gameplay.

## Every test run

Open a PowerShell window in this checkout and start the watcher before launching the game:

```powershell
powershell -ExecutionPolicy Bypass -File tools\akvr_watch.ps1 -Loop
```

- It waits for `BatmanAK.exe`, then samples the process every ~2–3 s into `perf.csv`: CPU, memory,
  handles, threads, GPU 3D %, dedicated VRAM, and whether the window is responding.
- If the game stops responding for 8 s (`-HangSeconds`), it writes one minidump of the hung process.
- When the game exits, it writes a bundle to `..\run-reports\<start time>_<result>\`. The result is
  `clean`, `crash`, `hang`, `exitN` or `unknown`. It then writes `report.md` in that bundle.
- `-Loop` keeps watching for the next launch. Only the newest 30 bundles are kept (`-Keep`).

To tell Claude about a crash, give the bundle folder name, or say "look at the latest run report".

If the watcher wasn't running, collect what the last run left behind (logs rotate on the next launch,
so do this before relaunching):

```powershell
powershell -ExecutionPolicy Bypass -File tools\akvr_watch.ps1 -CollectSince '2026-12-01 18:00'
```

## What a bundle contains

| File | Content |
|---|---|
| `session.json` | Start and end time, exit code, hangs, command line, SHA256 of every installed mod file, symbol status, Windows events |
| `perf.csv` | The watcher's samples |
| `logs\` | Logs modified during the run: `akn\*`, `akvr_*`, `akvr_captures\*.txt`, `BmSDK.log`, the engine's `UE3AutoReportDump*.txt`, SteamVR `vrserver`/`vrcompositor`/`vrclient_BatmanAK`. Files are cut to the last 5 MB. |
| `unreal-*.dmp`, `hang-*.dmp` | The engine's small crash dump (copied) and the watcher's hang dump |
| `report.md` | Triage output (see below) |

Windows' full crash dumps (`%LOCALAPPDATA%\CrashDumps\BatmanAK.exe.<pid>.dmp`, about 250 MB) are
referenced by path, not copied.

## Triage report

Re-run the triage on a bundle with `python tools\akvr_triage.py <bundle>`, or use `--latest`.
`--dump <file>` analyses a single dump.

- **Engine crash report:** the engine's own call stack, rebuilt to `module+offset`. Frames in our
  DLLs are marked `<-- ours`.
- **Dumps:**
  - Exception code, faulting module and offset, and the access-violation target. A near-null
    target means a null pointer plus a field offset.
  - A heuristic list of return addresses, and our modules' PDB IDs.
  - With WinDbg installed, `cdb` adds a symbolised `!analyze -v` and a stack for every thread
    (`cdb_*.txt`). Install it with `winget install Microsoft.WinDbg`, or set `AKVR_CDB` to a `cdb.exe`.
- **Windows events:**
  - Application Error 1000 and WER 1001 entries.
  - .NET 1026, which means a managed BmSDK script killed the process.
  - Display-driver errors (`nvlddmkm`, TDR 4101).
- **Log findings:** the native `CRASH RECORDER` lines, OpenXR session loss, device removed,
  engine fatal errors, managed exceptions and out-of-memory errors.
- **Performance:**
  - From `akn_log.txt` (gameplay seconds only): game fps against headset fps, VR submit and HUD
    CPU ms, DLSS GPU ms, sampler swaps, GPU busy %, VRAM and slow seconds.
  - From `perf.csv`: process CPU, GPU 3D %, VRAM and memory trend (leak check).
  - A verdict: GPU-bound, CPU/pacing-bound, or keeping up.

## Symbols

Release builds of the runtime (`dinput8.dll`, installed as `dinput8Hooked.dll`) and of the native
module (`XINPUT9_1_0.dll`) also write a `.pdb` (`CRASHSYMS` in both `CMakeLists.txt`). This doesn't
change the generated code.

At each run start, the watcher compares the installed DLLs with `builds\current\...`. When the
hashes match, it archives the DLL and PDB to `..\symbols\<dll>\<sha12>\`. Dumps from that build
stay readable after later rebuilds. Deploy as usual; no step is needed.

## Comparing two runs

`python tools\akvr_compare.py --last2` (or two bundle paths) compares the two runs side by side, split by
activity: on foot, glide and vehicle. It also lists the settings that differ between them. See
[PERFORMANCE.md](PERFORMANCE.md).

## Deep performance capture (optional)

To capture a stutter, run this from an **Administrator** PowerShell while it happens:

```powershell
powershell -ExecutionPolicy Bypass -File tools\akvr_perf_trace.ps1 -Seconds 20 -DelaySeconds 20
```

- It beeps high when recording starts and low when it stops.
- It records sampled CPU with call stacks (`tools\akvr_cpu_sampling.wprp`), kept in memory. Its temp files and
  the Windows symbol cache stay on the workspace drive (`..\run-reports\perf-traces\tmp`, `..\symcache`), never C:.
- It saves the trace to `..\run-reports\perf-traces\` and writes a `-cpu.txt` summary of BatmanAK.exe by module.
- Open the `.etl` in Windows Performance Analyzer for call stacks.
