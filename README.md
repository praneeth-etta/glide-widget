# Glider

A lightweight overlay for Windows 11. A small "island" hangs from the top edge of the
screen and morphs to show what matters right now; a file shelf glides in from the left
edge when you want it. Nothing to install, no admin rights, and almost no CPU at rest.

## What it does

### The island

At rest the island is a thin tab flush with the top edge of the screen:

<p align="center"><img src="docs/images/island-idle.png" alt="The island at rest, a thin tab at the top centre of the screen" width="640"></p>

It grows only when there is something to show:

- **Alerts** for new Outlook mail (with *Mark read* and *Delete*), reminders, new
  screenshots, Bluetooth devices connecting, a track changing, and a finished timer.
  Hover to expand one; alerts you missed show as a dot on the tab.
- **Meeting countdown** with a *Join* button for Teams meetings, shown beside the timer.
- **Focus timer** with a whole-cycle Pomodoro timeline, and a **to-do list** you can edit
  in place. Times like "tomorrow 15:00" in a task become its due time.
- **Now playing** controls for whatever app is playing media.

### The hub

Click the island or press `Ctrl+Alt+Down` to open the hub. It has tabs for Home, Today,
Focus, Media and Screenshots.

**Home** shows the next meeting, the focus timer and your to-do list:

<p align="center"><img src="docs/images/mock-home.png" alt="The Home tab: next meeting, focus timer and to-do" width="640"></p>

**Focus** shows the whole Pomodoro cycle as a timeline, with the next break and settings:

<p align="center"><img src="docs/images/focus.png" alt="The Focus tab with a running Pomodoro cycle" width="640"></p>

**Screenshots** is a grid of your recent screenshots, grouped by day. Select several and
drag them out together, or copy, show or delete them:

<p align="center"><img src="docs/images/mock-screenshots.png" alt="The Screenshots tab with two screenshots selected" width="640"></p>

### The shelf

A panel that glides in from the left edge with your pinned folders: filter, group by
date, drag files out, multi-select, rename and delete. Open it with `Ctrl+Alt+Left`.

<p align="center"><img src="docs/images/mock-shelf.png" alt="The file shelf showing the Downloads folder" width="380"></p>

Some images are mockups with made-up content (sources in [`docs/mockups`](docs/mockups)).

## Hotkeys

| Keys            | Action                                       |
| --------------- | -------------------------------------------- |
| `Ctrl+Alt+Down` | Open or close the hub (reopens the last tab) |
| `Ctrl+Alt+Left` | Open or close the file shelf                 |
| `Esc`           | Close the hub                                |

Hotkeys and panel sizes are set in `%APPDATA%\GlideWidget\config.json`, which is created
with defaults on first start. Edit it, then choose **Reload config** from the tray menu.

## Light by design

It draws on the CPU, polls nothing, and wakes only for the next due event.

|                                       |                     |
| ------------------------------------- | ------------------- |
| Memory after startup                  | about 70 MB private |
| After hovering and opening everything | about 95 MB private |
| CPU while idle                        | 0 ms over 5 minutes |

Run history is in [`measurements/MEASUREMENTS.md`](measurements/MEASUREMENTS.md), and
[`measurements/README.md`](measurements/README.md) says how to repeat it.

## Download

Get the latest version from the
[Releases page](https://github.com/praneeth-etta/glide-widget/releases/latest). There are
two downloads, the same app either way, and neither needs .NET or admin rights:

- **The zip** (recommended): extract it somewhere permanent, such as
  `%LOCALAPPDATA%\Programs\Glider`, and run `GlideWidget.exe`.
- **The exe**: one file; move it somewhere permanent and run it.

Glider isn't signed, so Windows says "Windows protected your PC" the first time: click
*More info*, then *Run anyway*. To update, exit Glider from the tray and replace the folder
or exe; your settings are kept.

## Build and run

You need Windows 11 and the .NET 10 SDK. The repository is `glide-widget`, and the project
and executable are still named `GlideWidget`.

```powershell
dotnet build src/GlideWidget/GlideWidget.csproj -c Release
src\GlideWidget\bin\Release\net10.0-windows10.0.19041.0\GlideWidget.exe
```

It runs from the build folder, with no installer. Only one copy runs at a time.

Options:

- `--island-demo`: start with sample meetings and a notification, to try the island.
- `--slowmo N`: stretch animations N times, to watch them.

The log is at `%LOCALAPPDATA%\GlideWidget\log.txt`.

## Limits

- Windows 11 only.
- Outlook support needs **classic Outlook** running (it talks to it over COM); the new
  Outlook and Microsoft 365 web are not supported.
- It cannot read Windows notifications, since that needs a packaged (signed) app.
- Your to-do list and timer settings are stored locally in `%LOCALAPPDATA%\GlideWidget`.
