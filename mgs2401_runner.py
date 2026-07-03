"""
mgs2401_runner.py - boot an uploaded firmware ELF on the MGS2401 Renode model
and report what it exercised, split into "modeled" vs "stubbed".

Pipeline:
  1. validate the upload is an RV64 ELF (fail fast with a clear message)
  2. generate a throwaway .resc that includes the 3 Shakti .cs models, loads
     mgs2401.repl, LoadELFs the firmware, file-backs UART0, logs all peripheral
     access, and RunFor a bounded sim window
  3. run the local renode_portable headless under a wall-clock timeout
  4. parse UART0 capture (the real console) + the access log
  5. classify every touched region against platform_map -> the coverage report
"""

import os
import re
import shutil
import struct
import subprocess
import tempfile
import time
from pathlib import Path

from platform_map import parse_repl, region_for_address, CATEGORY_META, CAT_STUBBED

# --- config (env-overridable) -------------------------------------------------
BASE = "/home/purge/Desktop/fauvido/Stuff_new"
RENODE_BIN = os.environ.get("RENODE_BIN", f"{BASE}/renode_portable/renode")
CPUS_DIR = os.environ.get("MGS2401_CPUS_DIR", f"{BASE}/renode/platforms/cpus")
REPL = f"{CPUS_DIR}/mgs2401.repl"
MODELS = [f"{CPUS_DIR}/Shakti_UART.cs",
          f"{CPUS_DIR}/Shakti_I2C.cs",
          f"{CPUS_DIR}/Shakti_SPI.cs"]

SIM_SECONDS = os.environ.get("MGS2401_RUNFOR", "0.5")   # bounded emulated time
WALL_TIMEOUT = int(os.environ.get("MGS2401_TIMEOUT", "90"))  # hard kill (seconds)
MAX_LOG_ROWS = 400        # cap access-log rows sent to the browser
MAX_CONSOLE = 20000       # cap console chars sent to the browser

# --- log line parsers ---------------------------------------------------------
# modeled: "[INFO] uart0: [cpu: 0x..] WriteByte to 0x4 (TransmitData), value 0x2A"
#          "[INFO] uart0: [cpu: 0x..] ReadUInt16 from 0xC (Status), returned 0x601"
_ACCESS_RE = re.compile(
    r"\]\s+(?P<name>[A-Za-z_]\w*):\s+\[cpu:\s*0x[0-9A-Fa-f]+\]\s+"
    r"(?P<op>Read|Write)\w*\s+(?:to|from)\s+0x(?P<off>[0-9A-Fa-f]+)\s+"
    r"\((?P<reg>[^)]*)\)"
)
# stubbed: "[WARNING] sysbus: [cpu: 0x..] (tag: 'PLL') WriteDoubleWord to non existing peripheral at 0x100000, value 0x1"
_TAG_RE = re.compile(
    r"\(tag:\s*'(?P<label>[^']*)'\)\s+(?P<op>Read|Write)\w*\s+to\s+non existing "
    r"peripheral at 0x(?P<addr>[0-9A-Fa-f]+)"
)


class FirmwareError(ValueError):
    """Bad upload - message is safe to show the user."""


def validate_elf(path):
    """Raise FirmwareError unless `path` is a little-endian RV64 ELF."""
    with open(path, "rb") as f:
        head = f.read(20)
    if len(head) < 20 or head[:4] != b"\x7fELF":
        raise FirmwareError("Not an ELF file (bad magic). Upload a Renode-loadable .elf.")
    ei_class = head[4]   # 1=32-bit, 2=64-bit
    ei_data = head[5]    # 1=little-endian
    e_machine = struct.unpack_from("<H", head, 18)[0]
    if ei_class != 2:
        raise FirmwareError("This is a 32-bit ELF; the MGS2401 core is RV64. Expected a 64-bit ELF.")
    if ei_data != 1:
        raise FirmwareError("Big-endian ELF; RISC-V is little-endian.")
    if e_machine != 0xF3:  # EM_RISCV
        raise FirmwareError(f"ELF machine is 0x{e_machine:x}, not RISC-V (0xF3). Wrong architecture.")
    return True


def _write_resc(work, elf_path, uart_path):
    lines = [f"include @{m}" for m in MODELS]
    lines += [
        'mach create "mgs2401"',
        f"machine LoadPlatformDescription @{REPL}",
        "logLevel 0",
        "sysbus LogAllPeripheralsAccess true",
        f"sysbus LoadELF @{elf_path}",
        f"sysbus.uart0 CreateFileBackend @{uart_path} true",
        f'emulation RunFor "{SIM_SECONDS}"',
        "quit",
    ]
    resc = Path(work) / "run.resc"
    resc.write_text("\n".join(lines) + "\n")
    return str(resc)


def _run_renode(resc_path):
    """Run headless; return (stdout_text, timed_out, returncode)."""
    proc = subprocess.Popen(
        [RENODE_BIN, "--console", "--disable-xwt", resc_path],
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT, text=True,
    )
    try:
        out, _ = proc.communicate(timeout=WALL_TIMEOUT)
        return out, False, proc.returncode
    except subprocess.TimeoutExpired:
        proc.kill()
        out, _ = proc.communicate()
        return out, True, None


def _summarize(regions, touched):
    """Group touched regions by category, plus totals for the whole platform."""
    order = ["custom-model", "builtin-model", "cpu", "memory", "stubbed"]
    groups = {c: {"label": CATEGORY_META[c]["label"],
                  "modeled": CATEGORY_META[c]["modeled"],
                  "touched": [], "total": 0} for c in order}
    for r in regions:
        groups[r["category"]]["total"] += 1
    for t in touched.values():
        groups[t["category"]]["touched"].append(t)
    for g in groups.values():
        g["touched"].sort(key=lambda x: (x["base"] if x["base"] is not None else 0))
    return [{"category": c, **groups[c]} for c in order]


def analyze(elf_path):
    """Full pipeline. Returns a JSON-able report dict."""
    validate_elf(elf_path)
    plat = parse_repl(REPL)
    regions, by_name = plat["regions"], plat["by_name"]

    work = tempfile.mkdtemp(prefix="mgs2401-run-")
    uart_path = os.path.join(work, "uart0.txt")
    t0 = time.time()
    try:
        resc = _write_resc(work, elf_path, uart_path)
        stdout, timed_out, rc = _run_renode(resc)
        console = ""
        if os.path.exists(uart_path):
            console = Path(uart_path).read_text(errors="replace")
    finally:
        shutil.rmtree(work, ignore_errors=True)
    wall = round(time.time() - t0, 2)

    # accumulate accesses per region
    touched = {}   # key -> region dict + counters

    def bump(region, key, op, addr, reg_name):
        t = touched.get(key)
        if t is None:
            t = {**region, "reads": 0, "writes": 0, "hits": 0,
                 "first_addr": addr, "example_reg": reg_name}
            touched[key] = t
        t["hits"] += 1
        if op == "Read":
            t["reads"] += 1
        else:
            t["writes"] += 1
        if reg_name and t.get("example_reg") in (None, ""):
            t["example_reg"] = reg_name

    for line in stdout.splitlines():
        m = _ACCESS_RE.search(line)
        if m:
            name = m.group("name")
            region = by_name.get(name)
            if region is None:
                continue  # e.g. 'sysbus' meta lines
            bump(region, name, m.group("op"),
                 region["base"], m.group("reg"))
            continue
        tm = _TAG_RE.search(line)
        if tm:
            addr = int(tm.group("addr"), 16)
            region = region_for_address(regions, addr)
            if region is None:
                region = {"name": tm.group("label"), "type": "Tag", "kind": "tag",
                          "base": addr, "size": None, "plic": None,
                          "category": CAT_STUBBED, "modeled": False,
                          "label": tm.group("label")}
            bump(region, region["name"], tm.group("op"), addr, None)

    summary = _summarize(regions, touched)

    # a plain-language verdict
    booted = "*** Booting Zephyr" in console or bool(console.strip())
    stub_hits = [t for t in touched.values() if t["category"] == CAT_STUBBED]
    verdict = _verdict(console, booted, touched, stub_hits, timed_out)

    # flat access log for the table (capped)
    access_rows = sorted(
        touched.values(),
        key=lambda x: (0 if x["category"] != CAT_STUBBED else 1,
                       x["base"] if x["base"] is not None else 0),
    )[:MAX_LOG_ROWS]

    return {
        "ok": True,
        "timed_out": timed_out,
        "wall_seconds": wall,
        "sim_seconds": SIM_SECONDS,
        "console": console[:MAX_CONSOLE],
        "console_truncated": len(console) > MAX_CONSOLE,
        "booted": booted,
        "verdict": verdict,
        "summary": summary,
        "access": [{
            "name": r["name"], "label": r.get("label", r["name"]),
            "category": r["category"], "modeled": r["modeled"],
            "base": r["base"], "plic": r.get("plic"),
            "reads": r["reads"], "writes": r["writes"], "hits": r["hits"],
            "example_reg": r.get("example_reg"),
        } for r in access_rows],
        "counts": {
            "regions_total": len(regions),
            "regions_touched": len(touched),
            "modeled_touched": sum(1 for t in touched.values() if t["modeled"]),
            "stubbed_touched": len(stub_hits),
        },
    }


def _verdict(console, booted, touched, stub_hits, timed_out):
    used_uart = any(t["name"].startswith("uart") for t in touched.values())
    lines = []
    if console.strip():
        lines.append(f"Console output captured on UART0 ({len(console.strip())} chars) - "
                     "the UART model is driving real output.")
    elif used_uart:
        lines.append("Firmware wrote to a UART but produced no console text yet.")
    else:
        lines.append("No UART console output was produced in the run window.")
    if stub_hits:
        names = ", ".join(sorted({t["label"] for t in stub_hits}))
        n = len(stub_hits)
        word = "region" if n == 1 else "regions"
        lines.append(f"Touched {n} stubbed {word} (return 0, no behaviour): {names}. "
                     "If your firmware polls one of these for a 'ready' bit, it can hang.")
    else:
        lines.append("No stubbed regions were touched - everything it hit is modeled.")
    if timed_out:
        lines.append(f"Hit the {WALL_TIMEOUT}s wall-clock cap (still running when stopped).")
    return lines


if __name__ == "__main__":
    import json, sys
    elf = sys.argv[1] if len(sys.argv) > 1 else \
        f"{CPUS_DIR}/firmware/zephyr-hello_world-vision-soc.elf"
    print(json.dumps(analyze(elf), indent=2))
