# displacer_llama

Keeps `llama-server` running, and **displaces** it (kills it, freeing the GPU)
the moment a game starts — then relaunches it when gaming stops.

Target machine: Windows 10, NVIDIA GTX 1060 6 GB (llama-server with `-ngl 99`
occupies ~4.7 GB, leaving a game almost nothing). Single-file, self-contained
.NET 8 app — no .NET runtime needed on the game PC.

## Detection: WMI only, no scans

There is **no process-list scanning, no GPU polling, no foreground hook, and
no periodic anything**. The daemon reacts to two WMI trace consumers:

| Event | What it gives |
|---|---|
| `Win32_ProcessStartTrace` | every process start, any session, ~instant |
| `Win32_ProcessStopTrace` | every process exit (clears game PIDs, evicts PID caches) |

Both require a high-integrity token. That is why the daemon runs as
**SYSTEM** from a scheduled task triggered **at system boot** (see below) —
it starts before any logon, needs no unlock, and sees starts in the
interactive desktop session too. (The previous logon-task build reported
"WMI active" yet missed an interactive-session launch; running as SYSTEM
fixes that — see validation below.)

If `Win32_ProcessStartTrace` cannot be registered, the daemon stays up but
**refuses to start llama-server** — blind detection must never leave a game
fighting the model over 6 GB.

Classification of a PID from a start event (first match wins):

1. **`games.txt`** — your own list (see below). Checked first.
2. `game_exes` / `game_roots` in `displacer.txt`.
3. Steam install dirs (optional, `use_steam_library` — loaded **once** at
   startup; detection does not depend on Steam).
4. Child of a known launcher (`steam.exe`, `Battle.net.exe`,
   `UbisoftGameLauncher64.exe`, `EpicGamesLauncher.exe`, …), excluding
   launcher helpers living next to the launcher (e.g. `steamwebhelper.exe`).

Path/parent lookups are single-PID WMI queries made only when a start event
arrives — never an enumeration. `games.txt` is hot-reloaded via
`FileSystemWatcher` (event-driven, not polling).

On a match, llama-server is killed with `Process.Kill(entireProcessTree)`
(TerminateProcess — a graceful shutdown would keep the CUDA context for
seconds). Relaunch happens after `relaunch_delay_seconds` (default 5 s) of
no game processes; `llama.txt` is re-read on every launch, and health is
confirmed via `GET /health` on the configured `--port`. The health check is
HTTP-only: it does not prove that the model is still using the GPU.

Every launch has a one-time `startup_delay_seconds` wait (default 15 s) so
the NVIDIA driver/GPU can finish initializing after boot or resume. This is
not GPU polling. On resume the supervisor kills any stale llama-server
process first, then launches a fresh one after that delay; llama-server
stdout/stderr is captured when `log_llama_output=true` so CUDA/model-load
errors are visible even with `verbose=false`.

## Sleep / shutdown

Hybrid sleep on the game PC (on by default) wrote RAM **plus GPU state**
to `hiberfil.sys` on every sleep — slow, and wears the SSD. Two fixes:

1. `install.ps1` disables hibernation and hybrid sleep (`powercfg
   /hibernate off`, hybrid-sleep AC+DC off), so sleep is pure S3 standby:
   RAM stays powered, **zero disk writes**. Re-enable with
   `powercfg /hibernate on` if ever wanted.
2. The daemon watches power events (event-driven only — `WM_POWERBROADCAST`
   hidden window + WMI `Win32_PowerManagementEvent`, plus console
   shutdown handlers) and **kills llama-server before suspend/shutdown**,
   so there is no GPU context left to preserve. VRAM does not survive
   resume anyway, so it **relaunches on resume** and waits until then
   (`kill_on_suspend` / `kill_on_shutdown` in `displacer.txt`).

Known limitation, accepted by design: a game already running when the
daemon starts produces no start event and is not seen. The boot task starts
before any logon, so in normal use this cannot happen.

## Files (next to the exe, `C:\ProgramData\displacer_llama\`)

- **`llama.txt`** — one command line: exe first, then llama-server arguments
  (seeded from `run_llama_gemma.bat`). **Absolute paths only** — as SYSTEM,
  `%USERPROFILE%` is the system profile, not Alan's. Re-read every relaunch.
- **`games.txt`** — your games, one entry per line, `#`/`;` comments:
  ```
  CrashBandicootNSaneTrilogy.exe                      # bare exe name, anywhere
  D:\Data\Crash Bandicoot N. Sane Trilogy by xatab\   # directory: any exe under it
  ```
  Seeded with Crash Bandicoot (hand-installed, not Steam) and
  *Keep Talking and Nobody Explodes*.
- **`displacer.txt`** — relaunch/startup delays, kill/health timeouts,
  `log_llama_output`, launcher lists, `steam_path` (explicit, because HKCU
  under SYSTEM is the system profile).
- **`displacer.log`** — everything the daemon does, including a WMI start-event
  counter (`#1`, `#10`, every 100th) so event delivery is provable from the log.

## Build / deploy / install

```powershell
dotnet publish -c Release -o publish   # 155 MB self-contained single file
python deploy.py                        # SFTP to alan@192.168.18.128 (C:\ProgramData\displacer_llama)
```

On the game PC (elevated):

```powershell
powershell -ExecutionPolicy Bypass -File C:\ProgramData\displacer_llama\install.ps1
```

This installs into `C:\ProgramData\displacer_llama` (Users get Modify, so
`games.txt`/`llama.txt` stay editable) and creates a scheduled task
**At system start up, run as SYSTEM, highest** — no logon required.

Modes: headless daemon (default; what the boot task runs), `--tray` (manual
interactive UI, same WMI-only detection), `--dry-run`, `--selftest`,
`--version`.

## Validated on the real PC

- `--selftest`: 16/16 pass (local and remote).
- SYSTEM build: interactive desktop-shortcut launch of Crash Bandicoot
  (PID 8724) → `GAME DETECTED via wmi-start` → llama-server killed,
  VRAM 4.6 GB → 1.25 GB; exit → relaunched and healthy again.
- Boot-without-logon: verified by rebooting the game PC and confirming the
  daemon + llama-server come up in session 0 with no user logged on.
