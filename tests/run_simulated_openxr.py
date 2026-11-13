"""Run only the test runtime in one child process; never write runtime registry."""
import json
import os
from pathlib import Path
import subprocess
import sys
import winreg


def runtime_registry():
    result = {}
    for name, hive in (("machine", winreg.HKEY_LOCAL_MACHINE), ("user", winreg.HKEY_CURRENT_USER)):
        try:
            with winreg.OpenKey(hive, r"SOFTWARE\Khronos\OpenXR\1") as key:
                result[name] = winreg.QueryValueEx(key, "ActiveRuntime")[0]
        except FileNotFoundError:
            result[name] = None
    return result


def main():
    host, library, manifest = map(lambda value: str(Path(value).resolve()), sys.argv[1:4])
    definition = json.loads(Path(manifest).read_text())
    if Path(definition["runtime"]["library_path"]).resolve() != Path(library):
        raise RuntimeError("Manifest does not point to the supplied test DLL")
    if Path(library).name != "akvr_simulated_runtime.dll":
        raise RuntimeError("Refusing to select anything except the isolated fixture")
    before = runtime_registry()
    environment = os.environ.copy()
    environment["XR_RUNTIME_JSON"] = manifest
    environment["XR_ENABLE_API_LAYERS"] = ""
    environment["XR_API_LAYER_PATH"] = ""
    environment.pop("AKVR_SIM_TRACE_PATH", None)
    if sys.argv[4:] == ["--trace"]:
        environment["AKVR_SIM_TRACE_PATH"] = str(Path(manifest).parent / "simulated-input.aktrace")
    # Disable installed implicit layers using their declared controls, only in
    # the child environment. No registry/API-layer files are changed.
    for hive in (winreg.HKEY_LOCAL_MACHINE, winreg.HKEY_CURRENT_USER):
        try:
            key = winreg.OpenKey(hive, r"SOFTWARE\Khronos\OpenXR\1\ApiLayers\Implicit")
        except FileNotFoundError:
            continue
        with key:
            for index in range(winreg.QueryInfoKey(key)[1]):
                filename, disabled, _ = winreg.EnumValue(key, index)
                if disabled:
                    continue
                try:
                    layer = json.loads(Path(filename).read_text(encoding="utf-8-sig"))["api_layer"]
                except FileNotFoundError:
                    continue  # Stale entry: the loader cannot load this manifest.
                variable = layer["disable_environment"]
                if not isinstance(variable, str) or variable.upper() in {
                    "XR_RUNTIME_JSON", "PATH", "SYSTEMROOT", "WINDIR"
                }:
                    raise RuntimeError("Unexpected implicit-layer disable control")
                environment[variable] = "1"
    try:
        run = subprocess.run([host, library], env=environment, text=True, capture_output=True, timeout=45)
    finally:
        if runtime_registry() != before:
            raise RuntimeError("ActiveRuntime registry changed during test; no restoration was attempted")
    print(run.stdout, end="")
    print(run.stderr, end="", file=sys.stderr)
    print("Runtime registry unchanged; override and layer controls were child-process-only.")
    return run.returncode


if __name__ == "__main__":
    raise SystemExit(main())
