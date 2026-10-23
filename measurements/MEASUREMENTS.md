# Glide Widget: resource measurements

A log of measurements, newest first. Each entry has the date and time, the build and
commit, how it was measured, and the numbers. Compare new runs against earlier ones.

"Private" is private bytes (memory only this process uses). CPU % is of one core.
Times are local (IST). Machine: the user's work laptop, Windows 11 (10.0.26200),
125% display scaling, .NET 10.0.13.

## How to measure

The standard test is `measurements/measure-load.ps1`: it drives the app by itself and samples it
from outside. Runs are only comparable when they're prepared the same way.

1. **Commit first**, so the entry can name an exact commit (or list what's uncommitted).
2. **Same conditions every time:**
   - Nothing playing in any app (music bars change the island's view and what hovering shows).
   - No focus timer running (its one-second tick keeps idle CPU above zero). A fresh start
     has none, since the timer isn't saved.
   - The hub's saved tab is **Home**: set `"HubTab":"Home"` in
     `%LOCALAPPDATA%\GlideWidget\state.json` before the run, as Ctrl+Alt+Down reopens the
     last tab. Put the user's tab back afterwards.
   - Outlook running (classic), as on a normal day. Note it if it isn't.
3. **Release build** (stop the app first, it locks the exe), from the repo root in WSL:
   ```bash
   taskkill.exe /IM GlideWidget.exe /F
   /mnt/c/Users/<you>/AppData/Local/Microsoft/dotnet/dotnet.exe build src/GlideWidget/GlideWidget.csproj -c Release
   ```
4. **Run it** (about 8 minutes; nobody may touch the mouse or keyboard meanwhile):
   ```bash
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'measurements\measure-load.ps1' -Exe 'C:\dev\glide-widget\src\GlideWidget\bin\Release\net10.0-windows10.0.19041.0\GlideWidget.exe'
   ```
   What it does: starts the app (stopping any running copy), samples at 5 s, hovers the
   island 60 times (sampling every 20), opens and closes the hub with Ctrl+Alt+Down 10
   times and the shelf with Ctrl+Alt+Left 10 times (CPU % while in use), then idles 60 s
   and 5 more minutes (CPU time used). Each sample: private bytes, working set, threads,
   handles, GDI and USER objects.
5. **Write the entry** at the top of the log below: date and time (IST), build and commit,
   what changed since the previous run, how it was run if anything differed, the table, and
   findings compared with the previous entry. Also copy the app's own "memory when ready"
   line from `%LOCALAPPDATA%\GlideWidget\log.txt`.
6. **Afterwards**, the app is left running from the Release folder; restart the Debug
   build if that's the one in use.

---

## 2026-10-23 22:23–22:48 · Release · e439557 + staged changes (performance fixes), against e439557

**Changes since the previous run:** the staged fixes from `FINDINGS.md`: software
rendering for the whole process (F2), concurrent GC and TieredPGO off (F12), `MorphTo`
skips same view and size (F1), media handlers and Outlook COM objects released (F4, F5),
hub lists rebuilt only on change (F8), `_seen` cleanup (F9), `Destroy` stops everything
(F10), one open log writer with rotation (F11), cached subfolder counts (F13).

**How:** the steps in "How to measure", with two differences from the 15:52 baseline:
- Conditions: a **paused** Brave media session (not "nothing playing") and **Outlook not
  running**, so the 60 s Outlook retry was active.
- Since conditions changed, e439557 was rebuilt in a separate worktree and run again under
  the same conditions, twice (22:31 and 22:40). The script was the same for all runs.

The current build stayed Idle and hovers showed the peek (60 × `Idle -> Peek`). In both
e439557 runs the island showed the music glyph for the first ~2 minutes, so its hovers
showed the media pill (60 × `Glyph -> Media`) instead of the peek. The 22:31 run also went
back to the glyph at 22:34 after a full-screen app closed. Both e439557 runs logged a
full-screen app, and the Brave session ended at 22:44. Most likely Brave reported playing
for a while; the staged changes don't touch that. So hover CPU isn't like for like;
memory, threads and the other steps are.

App's own count when ready: private 64.1 MB, working set 137.0 MB, GC heap 9.1 MB,
18 threads (e439557: 112.4 MB, 188.5 MB, 9.1 MB, 37 threads).

Current build (22:23–22:31):

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started (5 s) | 68 MB | 146 MB | 20 | 661 | 70 | 39 | |
| Island hovered 20× | 78 MB | 159 MB | 19 | 657 | 72 | 40 | ~6.5% over the 60 hovers |
| Island hovered 40× | 75 MB | 157 MB | 14 | 645 | 72 | 38 | |
| Island hovered 60× | 75 MB | 157 MB | 14 | 644 | 72 | 38 | |
| Hub opened 10× | 79 MB | 166 MB | 15 | 674 | 78 | 46 | 13.0% while in use |
| Shelf opened 10× | 87 MB | 177 MB | 17 | 707 | 79 | 46 | 10.2% while in use |
| Idle, first 60 s | 87 MB | 177 MB | 11 | 696 | 79 | 44 | 31 ms in 60 s |
| Idle, next 5 min | 86 MB | 177 MB | 10 | 699 | 79 | 44 | 63 ms in 5 min |

e439557 under the same conditions (22:40–22:48; the 22:31 run is within a few MB and
points):

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started (5 s) | 132 MB | 214 MB | 38 | 696 | 68 | 42 | |
| Island hovered 20× | 201 MB | 289 MB | 38 | 698 | 68 | 44 | ~12.2% over the 60 hovers (22:31: ~14.1%) |
| Island hovered 40× | 202 MB | 290 MB | 32 | 681 | 68 | 41 | |
| Island hovered 60× | 200 MB | 289 MB | 33 | 683 | 68 | 41 | |
| Hub opened 10× | 235 MB | 329 MB | 33 | 710 | 74 | 49 | 9.2% while in use (22:31: 11.9%) |
| Shelf opened 10× | 246 MB | 344 MB | 35 | 756 | 77 | 50 | 19.7% while in use (22:31: 20.8%) |
| Idle, first 60 s | 238 MB | 338 MB | 34 | 724 | 74 | 49 | 125 ms in 60 s (22:31: 141 ms) |
| Idle, next 5 min | 237 MB | 338 MB | 30 | 734 | 74 | 48 | 234 ms in 5 min (22:31: 94 ms) |

**Findings (current against e439557, same conditions):**
- **Memory: 151 MB less at the end (86 vs 237 MB private, −64%)**, working set 177 vs
  338 MB. Peak 87 vs 246 MB, now well under the 200 MB tripwire (PLAN.md 11b). Start is
  64 MB lower (68 vs 132 MB). The first hover now adds ~10 MB, not ~68 MB. This matches
  the F2 investigation (87 MB in software).
- **Threads halved:** 10–20 against 30–38, as WPF's Direct3D threads are gone.
- **Shelf CPU about halved** (10.2% vs ~20%). Hover CPU is about half (6.5% vs 12–14%),
  but e439557 hovered the media pill, so that part isn't a clean comparison; the F2
  investigation measured 10.4 → 7.3% on the same view.
- **Hub CPU somewhat higher** (13.0% vs 9.2–11.9%), as expected for software rendering
  (F2 measured 10.1 → 11.1%). One run each, so ±2 points of noise.
- **Idle is low but not zero in either build** (31 ms and 63 ms against 125–234 ms). The
  15:52 baseline was 0 ms with Outlook connected. Here Outlook was closed, and both builds
  logged "island has 0 meetings today" and ran `Update()` every 60 s (F6, still open). That
  is the likely source; confirm once F6 is fixed.
- Handles, GDI and USER objects flat at idle in both: no leak. GDI is 79 vs 74 objects,
  slightly higher in software rendering.
- **Not covered by this test:** F1 (needs a running timer or playing music), F4, F5, F9
  (need a soak or gcdump test), and the 15:52 conditions (Outlook connected, no media
  session). Re-run with those for a like-for-like entry against 15:52.

---

## 2026-10-23 15:52–16:00 · Release · e439557 (baseline before optimizing)

**Changes since the previous run:** island v2 (hub with Home, Today, Focus and Media tabs;
focus timer and to-do; now playing and Bluetooth sources, which brought the WinRT target
`net10.0-windows10.0.19041.0`); the island window is now a fixed 620 px wide (only its
height follows the island; was fitted to the island, about 200×18 px when idle); the hub
keeps its window at least 760 px tall while open. Ctrl+Alt+Down now opens the hub (on
Home), where the previous runs opened the agenda.

**How:** the steps in "How to measure" above, the first run to follow them. Nothing
playing, no timer, hub tab Home, Outlook connected (2 meetings today), 4 Bluetooth
devices paired and none connected. The log confirms 60 hovers showed the peek and the hub
opened 10 times on Home. App's own count when ready: private 113.5 MB, working set
185.7 MB, GC heap 9.0 MB.

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started (5 s) | 117 MB | 195 MB | 37 | 653 | 68 | 41 | |
| Island hovered 20× | 200 MB | 286 MB | 37 | 656 | 68 | 42 | ~13% over the 60 hovers |
| Island hovered 40× | 202 MB | 288 MB | 32 | 649 | 68 | 42 | |
| Island hovered 60× | 193 MB | 278 MB | 33 | 651 | 68 | 42 | |
| Hub opened 10× | 226 MB | 317 MB | 33 | 678 | 74 | 50 | 11.3% while in use |
| Shelf opened 10× | 245 MB | 342 MB | 35 | 716 | 75 | 52 | 19.9% while in use |
| Idle, first 60 s | 245 MB | 342 MB | 31 | 705 | 75 | 49 | 0 ms in 60 s |
| Idle, next 5 min | 245 MB | 342 MB | 30 | 700 | 75 | 49 | 0 ms in 5 min |

**Findings (against 2026-10-22 17:21):**
- Start is 6 MB higher (117 vs 111 MB), matching the WinRT media and Bluetooth sources.
- The first hover still adds ~83 MB (117 to 200 MB). The GC heap stays small all run (7
  to 18 MB in the log), so nearly all of the app's memory is native, not .NET objects:
  most likely WPF's rendering of the transparent windows. That's the biggest target.
- The end is 20 MB higher (245 vs 225 MB), nearly all of it in the shelf step (+20 MB
  this time against +8 MB before). Not explained yet; worth checking whether it repeats.
- Hover CPU is lower (~13% vs ~18%) despite the wider window, so the fixed 620 px width
  costs no CPU worth noting. The hub's 11.3% isn't comparable with the agenda's 17.0%
  (different view).
- Idle is flat zero: 0 ms in the first minute and 0 ms over 5 minutes, with Outlook,
  media and Bluetooth sources all attached.
- No leak: threads settle back to 30, handles, GDI and USER objects stay flat at idle.

---

## 2026-10-22 17:21–17:29 · Release · e37ed5f + uncommitted changes (solid panels, island window fitted)

**Changes since the previous run:** no Acrylic (solid `#202020` / `#F9F9F9` panels, solid
island); the island's window is resized to fit the island (200×18 px when idle instead
of 700×650 px); the island's drop shadow is removed.

**How:** same as below, `measurements/measure-load.ps1` on the Release build, Outlook connected.

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started (5 s) | 111 MB | 172 MB | 36 | 618 | 68 | 40 | |
| Island hovered 20× | 193 MB | 262 MB | 34 | 622 | 68 | 41 | ~18% while animating |
| Island hovered 40× | 200 MB | 269 MB | 31 | 622 | 68 | 41 | |
| Island hovered 60× | 188 MB | 256 MB | 31 | 621 | 68 | 41 | |
| Agenda opened 10× | 217 MB | 294 MB | 31 | 650 | 74 | 49 | 17.0% while in use |
| Shelf opened 10× | 225 MB | 309 MB | 35 | 679 | 74 | 51 | 16.0% while in use |
| Idle, first 60 s | 225 MB | 308 MB | 31 | 671 | 74 | 49 | 16 ms in 60 s |
| Idle, next 5 min | 225 MB | 309 MB | 30 | 663 | 74 | 49 | 0 ms in 5 min |

**Findings:**
- About 20 MB less at every step; ~25% less CPU while the island animates.
- Idle is now flat zero: 16 ms in the first minute (was 1,422 ms) and 0 ms in 5 minutes.
- The first island hover still adds ~80 MB, so the window's size was not the main cause.
  Something is set up the first time the island draws; to find out (next run).
- Still no leak; handles, GDI and USER objects flat.

---

## 2026-10-22 16:42–16:51 · Release · fee3c07 (island with Outlook, edge tab)

**How:** `measurements/measure-load.ps1` on the Release build: start, hover the island 3×20
times, open and close the agenda 10 times and the shelf 10 times, then 60 s and 5 min
of idle. Outlook running and connected (4 calendars).

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started (5 s) | 130 MB | 193 MB | 36 | 618 | 69 | 40 | |
| Island hovered 20× | 212 MB | 281 MB | 34 | 620 | 69 | 41 | ~25% while animating |
| Island hovered 40× | 216 MB | 286 MB | 30 | 611 | 69 | 41 | |
| Island hovered 60× | 207 MB | 276 MB | 31 | 613 | 69 | 41 | |
| Agenda opened 10× | 238 MB | 315 MB | 31 | 642 | 75 | 49 | 18.7% while in use |
| Shelf opened 10× | 242 MB | 325 MB | 35 | 677 | 75 | 51 | 16.8% while in use |
| Idle, first 60 s | 243 MB | 326 MB | 33 | 676 | 75 | 49 | 1,422 ms in 60 s |
| Idle, next 5 min | 236 MB | 298 MB | 29 | 661 | 75 | 48 | 16 ms in 5 min |

Same day, Debug build in normal use (16:36–16:41, island peeks and agenda only):
236 MB private, 313 MB working set, 30 threads, 642 handles, GDI 79, USER 49.

**Findings:**
- Idle is effectively zero CPU (16 ms in 5 minutes): nothing polls.
- No leak: memory jumps on first use, then stays flat across repeats and drops slightly
  when idle. Handles, GDI and USER objects are flat.
- The island roughly doubles memory: the app levelled off at ~116 MB before it, ~240 MB
  now. Cause: the island is one large transparent window (560×520 DIP, 700×650 px), which
  WPF draws on the CPU and copies to the screen on every frame. That costs the extra
  drawing buffers and ~20–25% of a core while it animates.
- The shelf (Acrylic panel) adds only ~4 MB.
- The 200 MB tripwire from PLAN.md (11b) is crossed.

**Next:** shrink the island's window to fit the island, try without its drop shadow,
then re-measure with the same script.

---

## 2026-10-22 12:44 · Release · 9435e3d (before the island and the shelf redesign)

**How:** `tools/measure.ps1`: start, open and close the top and left panels 3 times,
then 60 s and 10 min of idle.

| Step | Private | Working set | Threads | CPU |
|---|---|---|---|---|
| Ready (1.25 s after process start) | 107 MB | 160 MB | 32 | |
| After 3 open/close rounds | 116 MB | 187 MB | 32 | |
| Idle 60 s | 115 MB | 186 MB | 28 | 0 ms |
| Idle 10 min | 115 MB | 187 MB | 26 | 47 ms in 10 min |

Hotkey to first frame: ~100 ms on the first open, 13–37 ms after. Managed (GC) heap
5–7 MB; the rest is WPF, its render thread and DirectX. A Debug build had grown to
243 MB private after about an hour of real use. Details in PLAN.md, milestone 11a.
