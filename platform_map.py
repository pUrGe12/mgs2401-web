"""
platform_map.py - parse mgs2401.repl into a structured region map.

The whole point of the site is to tell a user, for their firmware, *what we
actually modeled*. That answer lives in mgs2401.repl:

  - `name: TYPE @ sysbus 0xADDR`  -> a real node (CPU / interrupt fabric /
    memory / one of our custom Shakti_{UART,SPI,I2C} models)
  - `Tag <0xBASE 0xSIZE> "LABEL"` -> an UNMODELED region: reads return 0,
    writes are dropped (it only exists so firmware doesn't fault).

We parse it (rather than hardcode) so this stays in sync with the .repl as the
provenance work continues (see docs/15, docs/16).
"""

import re
from pathlib import Path

# Categories, in the order we like to present them.
CAT_CUSTOM = "custom-model"      # our hand-written Shakti models - the headline
CAT_BUILTIN = "builtin-model"    # Renode stock models (CLINT/PLIC) - real behaviour
CAT_CPU = "cpu"
CAT_MEMORY = "memory"            # real RAM/ROM
CAT_STUBBED = "stubbed"          # Tag - returns 0, no behaviour

CATEGORY_META = {
    CAT_CUSTOM:  {"label": "Modeled (custom Shakti model)", "modeled": True},
    CAT_BUILTIN: {"label": "Modeled (built-in)",            "modeled": True},
    CAT_CPU:     {"label": "CPU core",                       "modeled": True},
    CAT_MEMORY:  {"label": "Memory (real RAM/ROM)",          "modeled": True},
    CAT_STUBBED: {"label": "Stubbed (Tag - returns 0)",      "modeled": False},
}

# Friendly one-liners keyed by node name (nice-to-have; parsing gives the rest).
NODE_DESC = {
    "cpu":     "Shakti C-Class, RV64GC single hart",
    "clint":   "Core-Local Interruptor (mtime / software IRQ)",
    "plic":    "Platform-Level Interrupt Controller (81 sources)",
    "bootrom": "Secure boot-ROM window (8 KB)",
    "ocsram":  "On-chip SRAM (128 KB) - firmware usually links here",
    "xip0":    "QSPI0 execute-in-place flash window",
    "xip1":    "QSPI1 execute-in-place flash window",
    "uart0":   "UART0 - console",
    "uart1":   "UART1",
    "uart2":   "UART2",
    "uart3":   "UART3",
    "uart4":   "UART4",
    "spi0":    "SSPI0 master",
    "spi1":    "SSPI1 master",
    "spi2":    "SSPI2 master",
    "spi3":    "SSPI3 master",
    "i2c0":    "I2C0 master (PCF8584-style)",
    "i2c1":    "I2C1 master (PCF8584-style)",
}

_NODE_RE = re.compile(
    r"^(?P<name>[A-Za-z_][\w]*)\s*:\s*(?P<type>[\w.]+)\s*@\s*sysbus"
    r"(?:\s+(?P<base>0x[0-9A-Fa-f]+))?"
)
_TAG_RE = re.compile(
    r'Tag\s*<\s*(?P<base>0x[0-9A-Fa-f]+)\s+(?P<size>0x[0-9A-Fa-f]+)\s*>\s*"(?P<label>[^"]*)"'
)
_SIZE_RE = re.compile(r"^\s*size:\s*(0x[0-9A-Fa-f]+)")
_IRQ_RE = re.compile(r"IRQ\s*->\s*plic@(\d+)")
_PLIC_IN_LABEL_RE = re.compile(r"PLIC:\s*([\d./]+)")


def _category_for_type(node_type):
    if node_type.startswith(("UART.Shakti", "SPI.Shakti", "I2C.Shakti")):
        return CAT_CUSTOM
    if node_type.startswith("IRQControllers"):
        return CAT_BUILTIN
    if node_type.startswith("CPU"):
        return CAT_CPU
    if node_type.startswith("Memory"):
        return CAT_MEMORY
    return CAT_BUILTIN  # any other real node counts as modeled behaviour


def _clean_tag_label(raw):
    """'GPIO 0..31  PLIC:1..32' -> ('GPIO 0..31', '1..32')."""
    m = _PLIC_IN_LABEL_RE.search(raw)
    plic = m.group(1) if m else None
    label = _PLIC_IN_LABEL_RE.sub("", raw).strip()
    return label, plic


def parse_repl(repl_path):
    """Return {'regions': [...], 'by_name': {...}} parsed from a .repl file."""
    text = Path(repl_path).read_text()
    lines = text.splitlines()
    regions = []
    by_name = {}

    current = None  # the node whose indented body we're inside
    for line in lines:
        stripped = line.strip()
        if not stripped or stripped.startswith(("//", "#")):
            # still allow a comment line to close nothing; keep current
            pass

        node_m = _NODE_RE.match(line)
        if node_m:
            name = node_m.group("name")
            ntype = node_m.group("type")
            base = node_m.group("base")
            cat = _category_for_type(ntype)
            region = {
                "name": name,
                "type": ntype,
                "kind": "peripheral" if cat in (CAT_CUSTOM, CAT_BUILTIN) else cat,
                "base": int(base, 16) if base else None,
                "size": None,
                "plic": None,
                "category": cat,
                "modeled": CATEGORY_META[cat]["modeled"],
                "label": NODE_DESC.get(name, name),
                "source": "node",
            }
            regions.append(region)
            by_name[name] = region
            current = region
            continue

        # size: / IRQ -> plic@N attach to the current node's body
        if current is not None:
            sm = _SIZE_RE.match(line)
            if sm and current["size"] is None:
                current["size"] = int(sm.group(1), 16)
            im = _IRQ_RE.search(line)
            if im and current["plic"] is None:
                current["plic"] = im.group(1)

        # Tags (inside the sysbus init block)
        tag_m = _TAG_RE.search(line)
        if tag_m:
            raw_label = tag_m.group("label")
            label, plic = _clean_tag_label(raw_label)
            base = int(tag_m.group("base"), 16)
            regions.append({
                "name": label,
                "type": "Tag",
                "kind": "tag",
                "base": base,
                "size": int(tag_m.group("size"), 16),
                "plic": plic,
                "category": CAT_STUBBED,
                "modeled": False,
                "label": label,
                "source": "tag",
            })
            # do not change `current`; tags have no indented body we track

    return {"regions": regions, "by_name": by_name}


def region_for_address(regions, addr):
    """Find the region whose [base, base+size) contains addr (for tag hits)."""
    for r in regions:
        base, size = r.get("base"), r.get("size")
        if base is not None and size:
            if base <= addr < base + size:
                return r
    return None


if __name__ == "__main__":
    import json, sys
    repl = sys.argv[1] if len(sys.argv) > 1 else \
        "/home/purge/Desktop/fauvido/Stuff_new/renode/platforms/cpus/mgs2401.repl"
    data = parse_repl(repl)
    for r in data["regions"]:
        base = f"0x{r['base']:08x}" if r["base"] is not None else "    -     "
        print(f"{base}  {r['category']:13}  {r['name']}")
    print(f"\n{len(data['regions'])} regions")
