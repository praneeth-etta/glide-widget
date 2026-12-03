# Glider: resource measurements

Newest first. How the numbers are taken is in [README.md](README.md). Windows 11 (10.0.26200), 125% display
scaling, .NET 10.0.13, Release builds. Times are local.

## Columns

- **Private**: private bytes, memory only this process uses.
- **Working set**: memory currently in RAM, shared pages included.
- **Threads, Handles**: OS thread and handle counts.
- **GDI, USER**: GDI and USER object counts. Flat at idle means no leak.
- **CPU**: percent of one core while the step ran. Idle rows show CPU time used instead.

## Rows

- **Started**: 5 s after launch.
- **Island hovered N×**: after N hovers over the island. CPU is the average over all 60.
- **Hub opened 10×** and **Shelf opened 10×**: after opening and closing each 10 times.
  CPU is while in use.
- **Idle, first 60 s** and **Idle, next 5 min**: nothing touched. CPU time used in that window.

## Summary

| Date | Commit | Start | End | Hover CPU | Hub CPU | Shelf CPU | Idle (60 s / 5 min) |
|---|---|---|---|---|---|---|---|
| 2026-12-03 | 34b8259 | 70 MB | 93 MB | 7.7% | 16.6% | 10.3% | 0 / 0 ms |
| 2026-10-23 22:23 | 8bb229c + staged fixes (9dc8443) | 68 MB | 86 MB | 6.5% | 13.0% | 10.2% | 31 / 63 ms |
| 2026-10-23 22:40 | 8bb229c, same conditions | 132 MB | 237 MB | 12.2% | 9.2% | 19.7% | 125 / 234 ms |
| 2026-10-23 15:52 | 8bb229c | 117 MB | 245 MB | 13% | 11.3% | 19.9% | 0 / 0 ms |
| 2026-10-22 17:21 | 093b042 + uncommitted | 111 MB | 225 MB | 18% | 17.0% (agenda) | 16.0% | 16 / 0 ms |
| 2026-10-22 16:42 | 02018e8 | 130 MB | 236 MB | 25% | 18.7% (agenda) | 16.8% | 1,422 / 16 ms |
| 2026-10-22 12:44 | ec9028f (other script) | 107 MB | 115 MB | | | | 0 ms / 47 ms in 10 min |

Start and End are private bytes. Rows are not all like for like; see each run's note.

---

## 2026-12-03 · 34b8259

Clean tree. Outlook connected, nothing playing, no timer, hub tab Home.

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started | 70 MB | 145 MB | 18 | 625 | 70 | 38 | |
| Island hovered 20× | 80 MB | 159 MB | 18 | 631 | 72 | 39 | 7.7% |
| Island hovered 40× | 76 MB | 156 MB | 16 | 622 | 72 | 38 | |
| Island hovered 60× | 77 MB | 155 MB | 13 | 621 | 72 | 38 | |
| Hub opened 10× | 81 MB | 165 MB | 14 | 651 | 78 | 46 | 16.6% |
| Shelf opened 10× | 96 MB | 182 MB | 16 | 683 | 78 | 46 | 10.3% |
| Idle, first 60 s | 93 MB | 180 MB | 11 | 673 | 78 | 45 | 0 ms |
| Idle, next 5 min | 93 MB | 180 MB | 10 | 669 | 78 | 45 | 0 ms |

App's own count when ready: private 66.0 MB, working set 134.5 MB, GC heap 9.7 MB, 17 threads.

## 2026-10-23 22:23 · 8bb229c + staged fixes (9dc8443)

Paused media session, Outlook not running, no timer, hub tab Home.

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started | 68 MB | 146 MB | 20 | 661 | 70 | 39 | |
| Island hovered 20× | 78 MB | 159 MB | 19 | 657 | 72 | 40 | 6.5% |
| Island hovered 40× | 75 MB | 157 MB | 14 | 645 | 72 | 38 | |
| Island hovered 60× | 75 MB | 157 MB | 14 | 644 | 72 | 38 | |
| Hub opened 10× | 79 MB | 166 MB | 15 | 674 | 78 | 46 | 13.0% |
| Shelf opened 10× | 87 MB | 177 MB | 17 | 707 | 79 | 46 | 10.2% |
| Idle, first 60 s | 87 MB | 177 MB | 11 | 696 | 79 | 44 | 31 ms |
| Idle, next 5 min | 86 MB | 177 MB | 10 | 699 | 79 | 44 | 63 ms |

App's own count when ready: private 64.1 MB, working set 137.0 MB, GC heap 9.1 MB, 18 threads.

## 2026-10-23 22:40 · 8bb229c, same conditions as the run above

Rebuilt in a separate worktree. Hovers showed the media pill, not the peek, so hover CPU is
not comparable. A run at 22:31 was within a few MB and points of this one.

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started | 132 MB | 214 MB | 38 | 696 | 68 | 42 | |
| Island hovered 20× | 201 MB | 289 MB | 38 | 698 | 68 | 44 | 12.2% |
| Island hovered 40× | 202 MB | 290 MB | 32 | 681 | 68 | 41 | |
| Island hovered 60× | 200 MB | 289 MB | 33 | 683 | 68 | 41 | |
| Hub opened 10× | 235 MB | 329 MB | 33 | 710 | 74 | 49 | 9.2% |
| Shelf opened 10× | 246 MB | 344 MB | 35 | 756 | 77 | 50 | 19.7% |
| Idle, first 60 s | 238 MB | 338 MB | 34 | 724 | 74 | 49 | 125 ms |
| Idle, next 5 min | 237 MB | 338 MB | 30 | 734 | 74 | 48 | 234 ms |

App's own count when ready: private 112.4 MB, working set 188.5 MB, GC heap 9.1 MB, 37 threads.

## 2026-10-23 15:52 · 8bb229c

Outlook connected, nothing playing, no timer, hub tab Home. The first run under the current
conditions.

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started | 117 MB | 195 MB | 37 | 653 | 68 | 41 | |
| Island hovered 20× | 200 MB | 286 MB | 37 | 656 | 68 | 42 | 13% |
| Island hovered 40× | 202 MB | 288 MB | 32 | 649 | 68 | 42 | |
| Island hovered 60× | 193 MB | 278 MB | 33 | 651 | 68 | 42 | |
| Hub opened 10× | 226 MB | 317 MB | 33 | 678 | 74 | 50 | 11.3% |
| Shelf opened 10× | 245 MB | 342 MB | 35 | 716 | 75 | 52 | 19.9% |
| Idle, first 60 s | 245 MB | 342 MB | 31 | 705 | 75 | 49 | 0 ms |
| Idle, next 5 min | 245 MB | 342 MB | 30 | 700 | 75 | 49 | 0 ms |

App's own count when ready: private 113.5 MB, working set 185.7 MB, GC heap 9.0 MB.

## 2026-10-22 17:21 · 093b042 + uncommitted changes

Outlook connected. The agenda was the panel opened (the hub did not exist yet).

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started | 111 MB | 172 MB | 36 | 618 | 68 | 40 | |
| Island hovered 20× | 193 MB | 262 MB | 34 | 622 | 68 | 41 | 18% |
| Island hovered 40× | 200 MB | 269 MB | 31 | 622 | 68 | 41 | |
| Island hovered 60× | 188 MB | 256 MB | 31 | 621 | 68 | 41 | |
| Agenda opened 10× | 217 MB | 294 MB | 31 | 650 | 74 | 49 | 17.0% |
| Shelf opened 10× | 225 MB | 309 MB | 35 | 679 | 74 | 51 | 16.0% |
| Idle, first 60 s | 225 MB | 308 MB | 31 | 671 | 74 | 49 | 16 ms |
| Idle, next 5 min | 225 MB | 309 MB | 30 | 663 | 74 | 49 | 0 ms |

## 2026-10-22 16:42 · 02018e8

Outlook connected (4 calendars). The agenda was the panel opened.

| Step | Private | Working set | Threads | Handles | GDI | USER | CPU |
|---|---|---|---|---|---|---|---|
| Started | 130 MB | 193 MB | 36 | 618 | 69 | 40 | |
| Island hovered 20× | 212 MB | 281 MB | 34 | 620 | 69 | 41 | 25% |
| Island hovered 40× | 216 MB | 286 MB | 30 | 611 | 69 | 41 | |
| Island hovered 60× | 207 MB | 276 MB | 31 | 613 | 69 | 41 | |
| Agenda opened 10× | 238 MB | 315 MB | 31 | 642 | 75 | 49 | 18.7% |
| Shelf opened 10× | 242 MB | 325 MB | 35 | 677 | 75 | 51 | 16.8% |
| Idle, first 60 s | 243 MB | 326 MB | 33 | 676 | 75 | 49 | 1,422 ms |
| Idle, next 5 min | 236 MB | 298 MB | 29 | 661 | 75 | 48 | 16 ms |

A Debug build in normal use the same day: 236 MB private, 313 MB working set, 30 threads,
642 handles, GDI 79, USER 49.

## 2026-10-22 12:44 · ec9028f

Before the island and the shelf redesign. A different script (`tools/measure.ps1`, not in
this folder): top and left panels opened and closed 3 times, then idle. Not comparable
with the runs above.

| Step | Private | Working set | Threads | CPU |
|---|---|---|---|---|
| Ready (1.25 s after process start) | 107 MB | 160 MB | 32 | |
| After 3 open/close rounds | 116 MB | 187 MB | 32 | |
| Idle 60 s | 115 MB | 186 MB | 28 | 0 ms |
| Idle 10 min | 115 MB | 187 MB | 26 | 47 ms |

Hotkey to first frame: about 100 ms on the first open, 13–37 ms after.
