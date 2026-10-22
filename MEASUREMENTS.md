# Glide Widget: resource measurements

A log of measurements, newest first. Each entry has the date and time, the build and
commit, how it was measured, and the numbers. Compare new runs against earlier ones.

"Private" is private bytes (memory only this process uses). CPU % is of one core.
Times are local (IST). Machine: the user's work laptop, Windows 11 (10.0.26200),
125% display scaling, .NET 10.0.13.

---

## 2026-10-22 17:21–17:29 · Release · e37ed5f + uncommitted changes (solid panels, island window fitted)

**Changes since the previous run:** no Acrylic (solid `#202020` / `#F9F9F9` panels, solid
island); the island's window is resized to fit the island (200×18 px when idle instead
of 700×650 px); the island's drop shadow is removed.

**How:** same as below, `tools/measure-load.ps1` on the Release build, Outlook connected.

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

**How:** `tools/measure-load.ps1` on the Release build: start, hover the island 3×20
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
