#!/usr/bin/env python3
"""AKVR crash/run triage: turns a run bundle from tools/akvr_watch.ps1 into report.md.

    python tools/akvr_triage.py <bundle-dir>
    python tools/akvr_triage.py --latest            # newest bundle in <workspace>/run-reports
    python tools/akvr_triage.py --dump <file.dmp>   # just analyse one dump (prints to stdout)

Uses cdb.exe (WinDbg) when it can find it for symbolised stacks; otherwise a built-in minidump
reader gives the exception, faulting module+offset, per-thread instruction pointers and a
heuristic return-address scan. Standard library only. Read-only on everything except the bundle.
"""
from __future__ import annotations

import argparse
import datetime as dt
import glob
import json
import os
import re
import shutil
import statistics
import struct
import subprocess
import sys
from pathlib import Path

WORKSPACE = Path(__file__).resolve().parents[2]
REPORTS = WORKSPACE / "run-reports"
SYMBOLS = WORKSPACE / "symbols"
OUR_MODULES = {"dinput8hooked.dll", "xinput9_1_0.dll", "akvrarmregistration.asi", "akvrsprintsteering.asi",
               "bmsdk.host.asi", "dinput8.dll"}

EXCEPTIONS = {
    0xC0000005: "ACCESS_VIOLATION", 0xC0000409: "STACK_BUFFER_OVERRUN / fail-fast", 0xC00000FD: "STACK_OVERFLOW",
    0xC0000374: "HEAP_CORRUPTION", 0xC000001D: "ILLEGAL_INSTRUCTION", 0xC0000094: "INT_DIVIDE_BY_ZERO",
    0x80000003: "BREAKPOINT", 0xE06D7363: "C++ exception", 0xC0000602: "FAIL_FAST", 0xC0000017: "NO_MEMORY",
    0x887A0005: "DXGI_ERROR_DEVICE_REMOVED", 0x887A0006: "DXGI_ERROR_DEVICE_HUNG", 0xE0434352: ".NET exception",
}


# ----------------------------------------------------------------------------- minidump reader
class Minidump:
    """Minimal x64 minidump reader (exception, modules, threads, memory)."""

    def __init__(self, path: Path):
        self.path = path
        self.f = open(path, "rb")
        sig, _ver, n, rva = struct.unpack("<4sIII", self.f.read(16))
        if sig != b"MDMP":
            raise ValueError("not a minidump")
        self.streams: dict[int, tuple[int, int]] = {}
        self.f.seek(rva)
        for _ in range(n):
            t, size, r = struct.unpack("<III", self.f.read(12))
            self.streams.setdefault(t, (size, r))
        self.modules = self._modules()
        self.threads = self._threads()
        self.exception = self._exception()
        self.memory = self._memory()

    def close(self):
        self.f.close()

    def _read(self, rva: int, size: int) -> bytes:
        self.f.seek(rva)
        return self.f.read(size)

    def _string(self, rva: int) -> str:
        (n,) = struct.unpack("<I", self._read(rva, 4))
        return self._read(rva + 4, n).decode("utf-16-le", "replace")

    def _modules(self):
        out = []
        if 4 not in self.streams:
            return out
        _, rva = self.streams[4]
        (n,) = struct.unpack("<I", self._read(rva, 4))
        for i in range(n):
            raw = self._read(rva + 4 + i * 108, 108)
            base, size, _ck, stamp, name_rva = struct.unpack_from("<QIIII", raw, 0)
            cv_size, cv_rva = struct.unpack_from("<II", raw, 24 + 52)
            name = self._string(name_rva)
            pdb = ""
            if cv_size >= 24:
                cv = self._read(cv_rva, cv_size)
                if cv[:4] == b"RSDS":
                    guid = cv[4:20]
                    (age,) = struct.unpack_from("<I", cv, 20)
                    g = struct.unpack("<IHH8s", guid)
                    pdb = "%s %08X%04X%04X%s%X" % (cv[24:].split(b"\0")[0].decode(errors="replace"),
                                                   g[0], g[1], g[2], g[3].hex().upper(), age)
            out.append({"base": base, "size": size, "name": name, "leaf": os.path.basename(name),
                        "stamp": stamp, "pdb": pdb})
        return out

    def _threads(self):
        out = []
        if 3 not in self.streams:
            return out
        _, rva = self.streams[3]
        (n,) = struct.unpack("<I", self._read(rva, 4))
        for i in range(n):
            tid, _s, _pc, _p, _teb, st_start, st_size, st_rva, ctx_size, ctx_rva = struct.unpack(
                "<IIIIQQIIII", self._read(rva + 4 + i * 48, 48))
            rip = rsp = 0
            if ctx_size >= 0x100:
                ctx = self._read(ctx_rva, 0x100)
                (rsp,) = struct.unpack_from("<Q", ctx, 0x98)
                (rip,) = struct.unpack_from("<Q", ctx, 0xF8)
            out.append({"tid": tid, "rip": rip, "rsp": rsp, "stack": (st_start, st_size, st_rva)})
        return out

    def _exception(self):
        if 6 not in self.streams:
            return None
        _, rva = self.streams[6]
        raw = self._read(rva, 8 + 152 + 8)
        tid = struct.unpack_from("<I", raw, 0)[0]
        code, flags, _rec, addr, nparams = struct.unpack_from("<IIQQI", raw, 8)
        params = struct.unpack_from("<15Q", raw, 8 + 32)[:nparams]
        ctx_size, ctx_rva = struct.unpack_from("<II", raw, 8 + 152)
        rip = rsp = 0
        if ctx_size >= 0x100:
            ctx = self._read(ctx_rva, 0x100)
            (rsp,) = struct.unpack_from("<Q", ctx, 0x98)
            (rip,) = struct.unpack_from("<Q", ctx, 0xF8)
        return {"tid": tid, "code": code, "flags": flags, "address": addr, "params": list(params),
                "rip": rip, "rsp": rsp}

    def _memory(self):
        ranges = []  # (start, size, file_offset)
        if 9 in self.streams:
            _, rva = self.streams[9]
            n, base_rva = struct.unpack("<QQ", self._read(rva, 16))
            off = base_rva
            data = self._read(rva + 16, n * 16)
            for i in range(n):
                start, size = struct.unpack_from("<QQ", data, i * 16)
                ranges.append((start, size, off))
                off += size
        if 5 in self.streams:
            _, rva = self.streams[5]
            (n,) = struct.unpack("<I", self._read(rva, 4))
            data = self._read(rva + 4, n * 16)
            for i in range(n):
                start, size, r = struct.unpack_from("<QII", data, i * 16)
                ranges.append((start, size, r))
        ranges.sort()
        return ranges

    def read_mem(self, addr: int, size: int) -> bytes:
        for start, rsize, off in self.memory:
            if start <= addr < start + rsize:
                n = min(size, start + rsize - addr)
                return self._read(off + addr - start, n)
        return b""

    def module_at(self, addr: int):
        for m in self.modules:
            if m["base"] <= addr < m["base"] + m["size"]:
                return m
        return None

    def sym(self, addr: int) -> str:
        m = self.module_at(addr)
        if not m:
            return "0x%X (no module)" % addr
        return "%s+0x%X" % (m["leaf"], addr - m["base"])

    def stack_scan(self, rsp: int, words: int = 1024, limit: int = 24):
        """Return addresses on the stack that fall inside module images (heuristic call stack)."""
        data = self.read_mem(rsp, words * 8)
        out = []
        for i in range(len(data) // 8):
            (v,) = struct.unpack_from("<Q", data, i * 8)
            m = self.module_at(v)
            if m and v - m["base"] > 0x1000:
                out.append(v)
                if len(out) >= limit:
                    break
        return out


def describe_exception(md: Minidump) -> list[str]:
    e = md.exception
    if not e:
        return ["No exception record (hang or manual dump)."]
    name = EXCEPTIONS.get(e["code"], "")
    lines = ["Exception 0x%08X %s at %s (thread %d)" % (e["code"], name, md.sym(e["address"]), e["tid"])]
    if e["code"] == 0xC0000005 and len(e["params"]) >= 2:
        kind = {0: "read", 1: "write", 8: "execute (DEP)"}.get(e["params"][0], str(e["params"][0]))
        target = e["params"][1]
        lines.append("Access violation: %s of 0x%X%s" % (kind, target,
                     "  (near-null: likely a null pointer + field offset)" if target < 0x10000 else ""))
    m = md.module_at(e["address"])
    if m and m["leaf"].lower() in OUR_MODULES:
        lines.append("Faulting module is OURS: %s" % m["leaf"])
    return lines


# ----------------------------------------------------------------------------- cdb
def find_cdb() -> str | None:
    env = os.environ.get("AKVR_CDB")
    if env and os.path.exists(env):
        return env
    for name in ("cdb.exe", "cdbX64.exe"):
        p = shutil.which(name)
        if p:
            return p
    pf86 = os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")
    pf = os.environ.get("ProgramFiles", r"C:\Program Files")
    cands = [os.path.join(pf86, r"Windows Kits\10\Debuggers\x64\cdb.exe")]
    cands += sorted(glob.glob(os.path.join(pf, r"WindowsApps\Microsoft.WinDbg_*\amd64\cdb.exe")), reverse=True)
    cands += sorted(glob.glob(os.path.join(os.environ.get("LOCALAPPDATA", ""), r"Microsoft\WindowsApps\Microsoft.WinDbg_*\cdb*.exe")))
    for c in cands:
        if os.path.exists(c):
            return c
    return None


def symbol_path() -> str:
    dirs = [str(p) for p in SYMBOLS.glob("*/*") if p.is_dir()] if SYMBOLS.exists() else []
    return ";".join(dirs + [r"srv*C:\symbols*https://msdl.microsoft.com/download/symbols"])


def run_cdb(cdb: str, dump: Path, out: Path, extra: list[str], timeout: int = 900) -> str:
    cmds = [".symopt+ 0x40", ".reload", "!analyze -v", ".ecxr", "kn 60"] + extra + ["~*kn 25", "lm", "q"]
    args = [cdb, "-z", str(dump), "-y", symbol_path(), "-i", ";".join(str(p) for p in SYMBOLS.glob("*/*")) or ".",
            "-c", "; ".join(cmds)]
    try:
        r = subprocess.run(args, capture_output=True, text=True, errors="replace", timeout=timeout)
        text = r.stdout + r.stderr
    except subprocess.TimeoutExpired:
        text = "cdb timed out after %d s" % timeout
    except OSError as e:
        text = "cdb failed to start: %s" % e
    out.write_text(text, encoding="utf-8")
    return text


def cdb_summary(text: str) -> list[str]:
    keep = []
    for key in ("EXCEPTION_CODE_STR", "FAULTING_IP", "FAILURE_BUCKET_ID", "SYMBOL_NAME", "MODULE_NAME",
                "IMAGE_NAME", "FAULTING_THREAD", "PROCESS_NAME", "ERROR_CODE", "EXCEPTION_PARAMETER"):
        for line in text.splitlines():
            if line.startswith(key):
                keep.append(line.strip())
                break
    m = re.search(r"STACK_TEXT:\s*\n(.*?)\n\s*\n", text, re.S)
    if m:
        keep.append("STACK_TEXT:")
        keep += ["  " + l.strip()[:220] for l in m.group(1).splitlines()[:30]]
    return keep


# ----------------------------------------------------------------------------- UE3 crash text
def parse_ue3_report(path: Path):
    raw = path.read_bytes()
    text = raw.decode("utf-16-le", "replace") if raw[:200].count(b"\0") > 40 else raw.decode("utf-8", "replace")
    text = text.replace("\r", "")
    head = text.split("\n")[0]
    stamp = re.search(r"(\d{4}\.\d\d\.\d\d-\d\d\.\d\d\.\d\d)", head)
    kind = re.search(r"(Rendering thread exception|Fatal error!?|Assertion failed[^\n]*|General protection fault[^\n]*)", text)
    frames = re.findall(r"Address = 0x([0-9a-fA-F]+) \(([^)]*)\) \[in ([^\]]+)\]", text)
    return {"stamp": stamp.group(1) if stamp else "", "kind": kind.group(1) if kind else "", "head": head.strip(),
            "frames": [(int(a, 16), fn, os.path.basename(mod)) for a, fn, mod in frames], "text": text}


def resolve_frames(frames, md: Minidump | None):
    """UE3 reports truncate addresses to 32 bits; rebuild them from the module bases in the dump."""
    out = []
    for a32, fn, leaf in frames:
        label = "%s+?? (0x%08X)" % (leaf, a32)
        full = None
        if md:
            for m in md.modules:
                if m["leaf"].lower() == leaf.lower():
                    off = (a32 - (m["base"] & 0xFFFFFFFF)) & 0xFFFFFFFF
                    if off < m["size"]:
                        full = m["base"] + off
                        label = "%s+0x%X" % (m["leaf"], off)
                    break
        if fn and fn != "filename not found":
            label += "  " + fn
        out.append((label, full))
    return out


# ----------------------------------------------------------------------------- logs
PATTERNS = [
    ("native crash recorder", r"CRASH RECORDER"),
    ("OpenXR error / session loss", r"XR_ERROR|SESSION_LOSS|LOSS_PENDING|xrGetSystem failed"),
    ("GPU device removed / hung", r"DEVICE_REMOVED|DEVICE_HUNG|DEVICE_RESET|(?-i:TDR)"),
    ("engine fatal", r"Critical:|Assertion failed|appError|Fatal error|General protection fault"),
    ("managed script exception", r"Exception:|Unhandled exception|NullReferenceException|InvalidOperationException|IndexOutOfRange|observer stopped"),
    ("out of memory", r"out of memory|E_OUTOFMEMORY|Ran out of|allocation failed"),
    ("SteamVR compositor problem", r"Compositor.*(timeout|lost|fail)|vrcompositor.*crash|Dropped frame"),
]
KEY_TAILS = ["akn_log.txt", "BmSDK.log", "akvr_startup_log.txt", "akvr_mode_log.txt", "akvr_input.txt",
             "vrserver.txt", "vrclient_BatmanAK.txt", "xrclient_BatmanAK.txt"]


def read_text(p: Path) -> list[str]:
    raw = p.read_bytes()
    if raw[:2] in (b"\xff\xfe", b"\xfe\xff") or raw[:200].count(b"\0") > 40:
        return raw.decode("utf-16", "replace").splitlines()
    return raw.decode("utf-8", "replace").splitlines()


def scan_logs(logdir: Path):
    hits, tails = [], {}
    for p in sorted(logdir.glob("*")):
        try:
            lines = read_text(p)
        except OSError:
            continue
        for label, rx in PATTERNS:
            r = re.compile(rx, re.I)
            found = [l for l in lines if r.search(l)]
            if found:
                hits.append((p.name, label, len(found), found[:3], found[-3:] if len(found) > 3 else []))
        short = p.name.split("__")[-1]
        if short in KEY_TAILS:
            tails[p.name] = lines[-60:]
    return hits, tails


# ----------------------------------------------------------------------------- perf
def stats(values):
    v = sorted(x for x in values if x is not None)
    if not v:
        return None
    pick = lambda q: v[min(len(v) - 1, int(q * (len(v) - 1) + 0.5))]
    return {"n": len(v), "mean": statistics.fmean(v), "p5": pick(0.05), "p50": pick(0.5), "p95": pick(0.95),
            "max": v[-1], "min": v[0]}


def fmt(s, unit="", digits=1):
    if not s:
        return "n/a"
    f = "%%.%df" % digits
    return ("mean " + f + "%s | p5 " + f + " | median " + f + " | p95 " + f + " | max " + f + "  (n=%d)") % (
        s["mean"], unit, s["p5"], s["p50"], s["p95"], s["max"], s["n"])


RX_SEC = re.compile(r"^(\d\d:\d\d:\d\d\.\d+) 1s [\d.]+s \| frames/s ([\d.]+) .*CPU (\d+)% of one core")
RX_VR = re.compile(r"^(\d\d:\d\d:\d\d\.\d+)\s+VR frame \(processor\): submit ([\d.]+) ms \| HUD in the eyes ([\d.]+) ms.*\| (\d+) frames")
RX_DLSS = re.compile(r"graphics card ms per evaluate ([\d.]+) \| mip bias \d+: sampler swaps/s (\d+)")
RX_GPU = re.compile(r"^(\d\d:\d\d:\d\d\.\d+) 1s GPU busy ([\d.]+)% \| clock (\d+) MHz .*VRAM (\d+) MB")


def seconds_from_akn(lines: list[str]) -> list[dict]:
    """One record per logged second: fps, GPU busy, VR submit ms, game draws/s and what Batman was doing.

    State comes from the first-person line: 'not on foot' rising with head frames still counting = gliding or
    falling; 'not on foot' rising with no head frames = vehicle (or a cutscene/camera actor); else on foot.
    """
    recs, cur = [], None
    for l in lines:
        m = re.match(r"^(\d\d:\d\d:\d\d)\.\d+ 1s [\d.]+s \| frames/s ([\d.]+)", l)
        if m:
            cur = {"t": m.group(1), "fps": float(m.group(2))}
            recs.append(cur)
            continue
        if cur is None:
            continue
        m = re.search(r"recorded draws (\d+) dispatches", l)
        if m:
            cur["rec"] = int(m.group(1))
        m = re.search(r"head frames (\d+), not on foot (\d+), skeleton searches (\d+)", l)
        if m:
            cur["head"], cur["nof"], cur["scan"] = (int(x) for x in m.groups())
        m = re.search(r"submit ([\d.]+) ms \| HUD in the eyes", l)
        if m:
            cur["submit"] = float(m.group(1))
        m = re.search(r"1s GPU busy ([\d.]+)%", l)
        if m:
            cur["gpu"] = float(m.group(1))
    out = []
    for a, b in zip(recs, recs[1:]):
        if b["fps"] < 5 or not all(k in a and k in b for k in ("rec", "nof", "head")):
            continue
        dn, dh = b["nof"] - a["nof"], b["head"] - a["head"]
        b["draws"] = b["rec"] - a["rec"]
        b["state"] = "vehicle" if dn > 0 and dh == 0 else "glide/fall" if dn > 0 else "on foot"
        out.append(b)
    return out


def activity_lines(secs: list[dict]) -> list[str]:
    out = []
    for state in ("on foot", "glide/fall", "vehicle"):
        v = [s for s in secs if s["state"] == state]
        if not v:
            continue
        f = stats([s["fps"] for s in v])
        g = stats([s.get("gpu") for s in v])
        out.append("- %s: %d s | fps mean %.1f, p5 %.1f, seconds below 66: %d | GPU busy median %s | draws/s median %d" % (
            state, len(v), f["mean"], f["p5"], sum(s["fps"] < 66 for s in v), "%.0f%%" % g["p50"] if g else "n/a",
            sorted(s["draws"] for s in v)[len(v) // 2]))
    dips = [s for s in secs if s["fps"] < 66]
    cpu_dips = [s for s in dips if s.get("gpu") is not None and s["gpu"] < 75]
    if dips:
        out.append("- Seconds below 66 fps: %d, of which %d with GPU under 75%% busy (CPU-bound)" % (len(dips), len(cpu_dips)))
    return out


def perf_from_akn(lines: list[str]):
    sec, vr, dlss, gpu = [], [], [], []
    for l in lines:
        m = RX_SEC.match(l)
        if m:
            sec.append((m.group(1), float(m.group(2)), int(m.group(3))))
            continue
        m = RX_VR.match(l)
        if m:
            vr.append((float(m.group(2)), float(m.group(3)), int(m.group(4))))
            continue
        m = RX_DLSS.search(l)
        if m:
            dlss.append((float(m.group(1)), int(m.group(2))))
            continue
        m = RX_GPU.match(l)
        if m:
            gpu.append((m.group(1), float(m.group(2)), int(m.group(3)), int(m.group(4))))
    return sec, vr, dlss, gpu


def perf_section(bundle: Path, logdir: Path) -> list[str]:
    out = ["## Performance", ""]
    akn = next((p for p in logdir.glob("*akn__akn_log.txt")), None)
    verdict = []
    if akn:
        akn_lines = read_text(akn)
        sec, vr, dlss, gpu = perf_from_akn(akn_lines)
        by_activity = activity_lines(seconds_from_akn(akn_lines))
        playing = [s for s in sec if s[1] >= 5]
        if playing:
            fps = stats([s[1] for s in playing])
            out.append("From `akn_log.txt` (%d gameplay seconds with >= 5 game frames/s):" % len(playing))
            out.append("- Game frames/s: " + fmt(fps))
            out.append("- Native module CPU (% of one core): " + fmt(stats([s[2] for s in playing]), "%", 0))
            vr_live = [v for v in vr if v[2] > 0]
            if vr_live:
                out.append("- VR submit CPU ms: " + fmt(stats([v[0] for v in vr_live]), " ms", 2))
                out.append("- HUD-in-eyes CPU ms: " + fmt(stats([v[1] for v in vr_live]), " ms", 2))
                hz = stats([v[2] for v in vr_live])
                out.append("- Headset frames/s (VR frames): " + fmt(hz, "", 0))
            live_dlss = [d for d in dlss if d[0] > 0]
            if live_dlss:
                out.append("- DLSS GPU ms per eye evaluate: " + fmt(stats([d[0] for d in live_dlss]), " ms", 2))
                out.append("- Mip-bias sampler swaps/s: " + fmt(stats([d[1] for d in live_dlss]), "", 0))
            g = stats([x[1] for x in gpu if x[1] > 20])
            if g:
                out.append("- GPU busy % (NVML, loaded seconds): " + fmt(g, "%"))
                out.append("- VRAM MB: " + fmt(stats([x[3] for x in gpu]), " MB", 0))
            med = fps["p50"]
            spikes = [s for s in playing if s[1] < 0.75 * med]
            if spikes:
                out.append("- Slow seconds (< 75%% of median %.0f fps): %d, e.g. %s" % (
                    med, len(spikes), ", ".join("%s (%.0f)" % (s[0][:8], s[1]) for s in spikes[:10])))
            if by_activity:
                out += ["", "By activity (from the per-second first-person line):"] + by_activity
            if vr_live and g:
                target = hz["p50"]
                if g["p50"] >= 90:
                    verdict.append("GPU-bound: GPU busy median %.0f%%. Gains come from render cost (DLSS mode, resolution, effects)." % g["p50"])
                elif med < 0.9 * target:
                    verdict.append("Game below headset rate (%.0f vs %.0f fps) with GPU at %.0f%%: CPU/game-thread or pacing bound." % (med, target, g["p50"]))
                else:
                    verdict.append("Keeping up: game %.0f fps vs headset %.0f, GPU median %.0f%%." % (med, target, g["p50"]))
        else:
            out.append("`akn_log.txt` has no gameplay seconds (native module not in -akn mode, or the run ended in menus).")
    perf = bundle / "perf.csv"
    if perf.exists():
        rows = []
        with open(perf, encoding="utf-8-sig") as f:
            hdr = f.readline().strip().split(",")
            for line in f:
                parts = line.strip().split(",")
                if len(parts) == len(hdr):
                    rows.append(dict(zip(hdr, parts)))
        num = lambda r, k: float(r[k]) if r.get(k) not in (None, "") else None
        if rows:
            out.append("")
            out.append("From the watcher (`perf.csv`, %d samples):" % len(rows))
            out.append("- Process CPU (% of all cores): " + fmt(stats([num(r, "cpu_pct") for r in rows]), "%"))
            out.append("- GPU 3D engine %: " + fmt(stats([num(r, "gpu3d_pct") for r in rows]), "%"))
            out.append("- Dedicated VRAM MB: " + fmt(stats([num(r, "vram_mb") for r in rows]), "", 0))
            out.append("- Private memory MB: " + fmt(stats([num(r, "private_mb") for r in rows]), "", 0))
            pts = [(num(r, "uptime_s"), num(r, "private_mb")) for r in rows]
            pts = [p for p in pts if p[0] is not None and p[1] is not None and p[0] > 300]
            if len(pts) > 30:
                n = len(pts)
                mx = sum(p[0] for p in pts) / n
                my = sum(p[1] for p in pts) / n
                sxx = sum((p[0] - mx) ** 2 for p in pts)
                slope = sum((p[0] - mx) * (p[1] - my) for p in pts) / sxx * 60 if sxx else 0
                out.append("- Memory trend after the first 5 min (loading excluded): %+.1f MB/min%s" % (
                    slope, "  **possible leak**" if slope > 20 else ""))
                if slope > 20:
                    verdict.append("Private memory grows %.0f MB/min: check for a leak (textures/buffers created per frame?)." % slope)
            nr = [r for r in rows if r.get("responding") == "0"]
            if nr:
                out.append("- Not-responding samples: %d (first at %s)" % (len(nr), nr[0]["time"]))
    if verdict:
        out += ["", "**Verdict:** " + " ".join(verdict)]
    return out + [""]


# ----------------------------------------------------------------------------- report
def analyse_dump(path: Path, cdb: str | None, outdir: Path | None, extra_cdb=None) -> list[str]:
    lines = ["### %s (%.1f MB)" % (path.name, path.stat().st_size / 1e6), ""]
    md = None
    try:
        md = Minidump(path)
        lines += ["- " + l for l in describe_exception(md)]
        e = md.exception
        if e and e["rsp"]:
            scan = md.stack_scan(e["rsp"])
            if scan:
                lines.append("- Return addresses on the faulting stack (heuristic, top first):")
                lines += ["    - " + md.sym(a) for a in scan]
        ours = [m for m in md.modules if m["leaf"].lower() in OUR_MODULES]
        if ours:
            lines.append("- Our modules in the dump: " + "; ".join(
                "%s @0x%X %s" % (m["leaf"], m["base"], m["pdb"] or "(no PDB id)") for m in ours))
        tops = {}
        for t in md.threads:
            if t["rip"]:
                tops.setdefault(md.sym(t["rip"]).split("+")[0], []).append(t["tid"])
        lines.append("- Threads by current module: " + ", ".join("%s x%d" % (k, len(v)) for k, v in
                                                                   sorted(tops.items(), key=lambda kv: -len(kv[1]))[:10]))
        if not md.exception:
            # Hang dump: where is each interesting thread waiting? Heuristic return addresses from each thread's stack.
            interesting = ("batmanak.exe", "dinput8hooked.dll", "xinput9_1_0.dll", "d3d11.dll", "nvwgf2umx.dll", "dxgi.dll",
                           "virtualdesktop-openxr.dll", "virtualdesktop.libovrrt64_1.dll", "bmsdk.dll", "coreclr.dll")
            shown = 0
            lines.append("- Thread stacks (hang dump; current instruction, then return addresses found on the stack):")
            for t in md.threads:
                if not t["rsp"] or shown >= 40:
                    continue
                scan = md.stack_scan(t["rsp"], words=2048, limit=16)
                mods = {(md.module_at(a) or {}).get("leaf", "").lower() for a in scan}
                if not mods & set(interesting):
                    continue
                shown += 1
                lines.append("    - thread %d at %s: %s" % (t["tid"], md.sym(t["rip"]), "  <  ".join(md.sym(a) for a in scan)))
    except Exception as ex:  # noqa: BLE001 - report whatever we can
        lines.append("- Built-in reader failed: %s" % ex)
    if cdb and outdir:
        out = outdir / ("cdb_" + path.stem + ".txt")
        text = run_cdb(cdb, path, out, extra_cdb or [])
        lines += ["", "cdb (`%s`):" % out.name, "```"] + cdb_summary(text) + ["```"]
    elif not cdb:
        lines.append("- cdb not found: install WinDbg (`winget install Microsoft.WinDbg`) for symbolised stacks.")
    if md:
        md.close()
    return lines + [""]


def triage(bundle: Path) -> Path:
    session = {}
    sj = bundle / "session.json"
    if sj.exists():
        session = json.loads(sj.read_text(encoding="utf-8-sig"))
    logdir = bundle / "logs"
    cdb = find_cdb()
    rep = ["# AKVR run report: %s" % bundle.name, ""]
    result = session.get("result", "?")
    dumps = session.get("dumps") or []
    if dumps and result not in ("crash", "hang"):
        result += " (dumps were written during the run: treat as a crash)"
    rep += ["- Result: **%s**  exit code %s %s" % (result, session.get("exitCode", "?"), session.get("exitName", "")),
            "- Run: %s -> %s (%s s)" % (session.get("start", session.get("since", "?")), session.get("end", "?"),
                                         session.get("durationSeconds", "?")),
            "- Command line: `%s`" % session.get("commandLine", ""),
            "- Hangs: %s" % (session.get("hangs") or "none"),
            "- Symbols: " + "; ".join("%s %s" % (s["module"], s["status"]) for s in session.get("symbols") or []),
            "- Debugger: %s" % (cdb or "not installed (built-in reader only)"), ""]

    # Engine crash text (UE3AutoReportDump*.txt) matched to the Unreal dump with the same timestamp.
    ue3 = sorted(logdir.glob("*UE3AutoReportDump*.txt")) if logdir.exists() else []
    # Unreal dumps are copied into the bundle, which is renamed after session.json is written.
    for d in dumps:
        if d.get("kind") in ("unreal", "hang"):
            d["path"] = str(bundle / os.path.basename(d["path"]))
    unreal_dumps = {d["path"]: d for d in dumps if d.get("kind") == "unreal"}
    if ue3:
        rep += ["## Engine crash report", ""]
        for p in ue3:
            info = parse_ue3_report(p)
            # The dump is written a few seconds before the text report: pick the closest stamp (<= 3 min).
            md = None
            best = None
            if info["stamp"]:
                t = dt.datetime.strptime(info["stamp"], "%Y.%m.%d-%H.%M.%S")
                for path in unreal_dumps:
                    m = re.search(r"(\d{4}\.\d\d\.\d\d-\d\d\.\d\d\.\d\d)", os.path.basename(path))
                    if m:
                        gap = abs((dt.datetime.strptime(m.group(1), "%Y.%m.%d-%H.%M.%S") - t).total_seconds())
                        if gap <= 180 and (best is None or gap < best[0]):
                            best = (gap, path)
            if best:
                try:
                    md = Minidump(Path(best[1]))
                except Exception:  # noqa: BLE001
                    md = None
            rep.append("### %s: %s %s" % (p.name.split("__")[-1], info["kind"], info["stamp"]))
            for label, _full in resolve_frames(info["frames"], md)[:30]:
                mark = "  <-- ours" if label.split("+")[0].lower() in OUR_MODULES else ""
                rep.append("    " + label + mark)
            rep.append("")
            if md:
                md.close()

    if dumps:
        rep += ["## Dumps", ""]
        seen_kinds = set()
        for d in sorted(dumps, key=lambda d: {"wer": 0, "unreal": 1, "hang": 2}.get(d.get("kind"), 3)):
            p = Path(d["path"])
            if not p.exists():
                rep.append("- %s missing: %s" % (d.get("kind"), p))
                continue
            use_cdb = cdb if d.get("kind") not in seen_kinds else None  # cdb once per kind (slow on full dumps)
            seen_kinds.add(d.get("kind"))
            rep += analyse_dump(p, use_cdb, bundle)

    events = session.get("events") or []
    if events:
        rep += ["## Windows events", ""]
        for e in events[:20]:
            msg = re.sub(r"\s+", " ", str(e.get("message", "")))[:3000 if e.get("id") == 1026 else 600]
            rep.append("- %s %s %s/%s: %s" % (e.get("time"), e.get("log"), e.get("source"), e.get("id"), msg))
        rep.append("")

    if logdir.exists():
        hits, tails = scan_logs(logdir)
        if hits:
            rep += ["## Log findings", ""]
            for name, label, n, first, last in hits:
                rep.append("- **%s** in `%s`: %d line(s)" % (label, name.split("__")[-1], n))
                for l in first + last:
                    rep.append("    - `%s`" % l.strip()[:300].replace("`", "'"))
            rep.append("")
        rep += perf_section(bundle, logdir)
        if tails:
            rep += ["## Last lines of key logs", ""]
            for name, lines in tails.items():
                rep += ["### %s" % name.split("__")[-1], "```"] + [l[:300] for l in lines] + ["```", ""]
    out = bundle / "report.md"
    out.write_text("\n".join(rep).replace("\0", ""), encoding="utf-8")
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("bundle", nargs="?")
    ap.add_argument("--latest", action="store_true")
    ap.add_argument("--dump")
    ap.add_argument("--no-cdb", action="store_true")
    a = ap.parse_args()
    if a.no_cdb:
        globals()["find_cdb"] = lambda: None
    if a.dump:
        p = Path(a.dump)
        print("\n".join(analyse_dump(p, find_cdb(), p.parent if find_cdb() else None)))
        return
    if a.latest or not a.bundle:
        dirs = sorted((d for d in REPORTS.glob("*") if d.is_dir()), key=lambda d: d.name)
        if not dirs:
            sys.exit("no bundles in %s" % REPORTS)
        bundle = dirs[-1]
    else:
        bundle = Path(a.bundle)
    out = triage(bundle)
    print(out)


if __name__ == "__main__":
    main()
