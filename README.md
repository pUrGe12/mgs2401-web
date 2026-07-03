# MGS2401 firmware coverage site

Upload a RISC-V firmware **ELF** → it boots on the Mindgrove **MGS2401** Renode
model and reports:

1. the real **UART0 console** output (what the firmware actually printed),
2. **what we modeled**: every peripheral the firmware touched, split into
   *modeled* (custom `Shakti_{UART,SPI,I2C}` models + Renode's CLINT/PLIC +
   memory) vs *stubbed* (a `Tag` that returns 0 and has no behaviour), and
3. a per-region **access log** (reads/writes, PLIC source, example register).

It's the interactive front-end to the "honest boundary" documented in
`docs/17-mgs2401-test-methodology.md`: it shows a user, for *their* firmware,
which parts of the SoC are real and which are stubs that could hang a poll.

## Run

```bash
cd mgs2401-web
pip3 install -r requirements.txt          # just Flask
python3 app.py                            # -> http://127.0.0.1:5000
# or a different port:  PORT=5055 python3 app.py
```

Then open the URL, drop an `.elf`, and click **Boot & analyze**.
Try `../renode/platforms/cpus/firmware/zephyr-hello_world-vision-soc.elf`
(prints `Hello World!`, touches UART0 + the stubbed GPIO bank).

## How it works

`app.py` (Flask) → `mgs2401_runner.analyze(elf)`:

1. validate the upload is a little-endian **RV64 ELF** (fast, clear errors),
2. generate a throwaway `.resc` that `include`s the three Shakti `.cs` models,
   loads `mgs2401.repl`, `LoadELF`s the firmware, file-backs UART0, turns on
   `sysbus LogAllPeripheralsAccess`, and `RunFor` a bounded sim window,
3. run the local `renode_portable` headless under a wall-clock timeout,
4. parse the UART capture + the access log and classify every touched region
   against `platform_map.parse_repl(mgs2401.repl)`.

Modeled accesses log as `uart0: [cpu: ..] WriteByte to 0x4 (TransmitData) ...`;
stubbed accesses log as `sysbus: (tag: 'PLL') Write... to non existing
peripheral at 0x..` — the two regexes in `mgs2401_runner.py`.

## Config (env vars)

| Var | Default | Meaning |
|---|---|---|
| `RENODE_BIN` | `…/renode_portable/renode` | Renode executable |
| `MGS2401_CPUS_DIR` | `…/renode/platforms/cpus` | dir with `mgs2401.repl` + the `.cs` |
| `MGS2401_RUNFOR` | `0.5` | emulated seconds to run |
| `MGS2401_TIMEOUT` | `90` | hard wall-clock kill (seconds) |
| `PORT` | `5000` | HTTP port |

## Notes / limits

- **Local dev tool.** The Flask server is single-threaded (`threaded=False`) so
  one emulation runs at a time; it shells out to the local Renode portable.
- Sandboxed by construction (Renode is an emulator), but it does execute
  uploaded firmware — run it on a machine you control.
- Bounded by `MGS2401_RUNFOR` sim-time and `MGS2401_TIMEOUT` wall-time; a
  firmware that hangs is stopped and still reported (partial console + log).
