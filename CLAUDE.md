# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

Glider (project and exe: GlideWidget): a lightweight Windows 11 overlay (WPF, .NET 10, C#). A top "island" (Dynamic
Island style) plus side panels that glide in from screen edges; the left panel is a
pinned-folder file shelf. `PLAN.md` holds the milestones, decisions and their status;
`measurements/` holds the measurements log, the load test and the performance findings;
`IDEAS.md` is a menu of unplanned ideas.

## Environment and commands

Development happens in WSL; the app builds and runs on Windows with the per-user Windows
.NET SDK (the Linux SDK is not used, and there is no admin on this machine):

```bash
DOTNET=/mnt/c/Users/<you>/AppData/Local/Microsoft/dotnet/dotnet.exe
# The running app locks the exe, so stop it before building.
taskkill.exe /IM GlideWidget.exe /F
$DOTNET build src/GlideWidget/GlideWidget.csproj -c Debug
# Start detached; running the exe directly from WSL keeps the shell attached to it.
powershell.exe -NoProfile -Command "Start-Process 'C:\dev\glide-widget\src\GlideWidget\bin\Debug\net10.0-windows10.0.19041.0\GlideWidget.exe'"
```

- Run these from the repo root. Windows `dotnet.exe` reads a `/mnt/c/...` path as a
  switch (MSB1001 "Unknown switch"); use a relative path or a Windows one
  (`'C:\dev\glide-widget\src\GlideWidget\GlideWidget.csproj'`).
- If the exe says "You must install .NET": it only looks in `C:\Program Files\dotnet`.
  `DOTNET_ROOT` must point at the per-user folder; `powershell.exe` started from WSL may
  not see it, so set `$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"` inline
  before `Start-Process` (as `measurements/measure-load.ps1` does).
- Flags: `--island-demo` (sample meetings and a notification at start), `--slowmo N`
  (stretch animations N times), `--autostart` (only logged).
- Single instance (named mutex): a second start exits.
- No test project and no linter. Testing is the loop in `PLAN.md`: build, launch, read the
  log, the user tries it and reports. The tray menu has "Island: sample notification" and
  "Island: sample meeting in 4 min" for trying the island.
- Measurements: `measurements\measure-load.ps1` on a Release build. Follow
  `measurements/README.md` (conditions, commands, what to record) so runs compare; numbers
  go in `MEASUREMENTS.md`.
- `tools/make-icons.ps1` regenerates `Assets/*.ico`.
- `tools/release.ps1` builds the release downloads (zip and single exe) into `release\`;
  the whole process is in `docs/releasing.md`. The version is `<Version>` in the csproj.

Files the app writes:
- `%LOCALAPPDATA%\GlideWidget\log.txt`: read it after every run; it logs state changes,
  memory at start/ready, and warnings. It stays open while the app runs. `log.prev.txt`
  holds the previous run, or this run's first part once the log passed 5 MB.
- `%LOCALAPPDATA%\GlideWidget\state.json` (hub tab, Pomodoro lengths) and `todo.json`.
- `%LOCALAPPDATA%\GlideWidget\icons\`: the tray icons, written out by the single-file exe,
  which has no files beside it (`LoadImage` needs a file).
- `%APPDATA%\GlideWidget\config.json`: the user's settings, edited by hand and reloaded
  from the tray. The app never writes to it except to create it with defaults.

## Constraints that shape the code

- **No IT or Microsoft permissions**: no Graph/Entra consent, no code signing, no
  SentinelOne exclusion, so no package identity (no Windows notification listener). Only
  build on sources that need none of these.
- **SentinelOne**: a script-installed exe with a Run key was killed. No installers,
  Startup folder or Run keys; the app runs from `bin\`.
- **Stay light**: idle means no polling. Timers wake only for the next due event, and
  the one-second tick runs only while a time is visibly moving. Transparent windows are
  drawn on the CPU, so their size costs; see the window sizing notes below.

## Architecture

`App.xaml.cs` owns everything: an invisible `HwndSource` host window receives hotkey
(`Hotkeys`) and tray (`TrayIcon`) messages. `ApplyConfig` (also on tray reload) loads
`Config`, creates or destroys panels to match, and re-registers every hotkey. The Top
edge is the island (`Island/IslandWindow`), not a `PanelWindow`.

**Side panels** (`PanelWindow` + an `IPanelContent`): borderless topmost windows moved by
`GlideAnimator` on a background thread, one `SetWindowPos` step per `DwmFlush` (WPF's
animation clock stuttered). Content gets `Opened`/`Closed` and does work only while open.
The shelf (`Shelf/`) is the left panel's content.

**The island** is one transparent, topmost window at the top centre that takes focus only
while the hub is open:
- `IslandWindow.xaml.cs` is a state machine. `Choose()` picks a `View` by priority: hub
  open > notifications (compact, expanded on hover) > live meeting > timer/music glyph
  (hover shows its controls) > peek on hover > unseen dot > idle edge tab. `Update()`
  fills the view and `MorphTo()` animates the shell's size between views, fading
  content. A second small `Side` island shows the next live item beside a meeting or
  the media pill. Call `Update()` after any state change; it is the only place views
  switch.
- Partial classes split it by feature: `.Focus.cs` (timer, Pomodoro timeline, tick),
  `.Todo.cs`, `.Media.cs`, `.Bluetooth.cs`. Each has a `SetUpX()` called from the
  constructor and `FillX()` methods called from `Update()`/`FillHub()`.
- Sources live beside it and raise events on the UI thread: `OutlookSource` (classic
  Outlook over COM, on its own STA thread so a busy Outlook can't freeze the UI;
  attaches only to a running Outlook), `MediaSource` and `BluetoothSource` (WinRT, hence
  the `net10.0-windows10.0.19041.0` target), `FocusTimer`, `TodoStore`.
- Notifications are `IslandNotification` records: `Sticky` (stays until acted on),
  `Transient` (not kept as unseen), `Key` (lets a source `Withdraw` it), `Actions`.
- The hub (hotkey or click) has tabs Home/Today/Focus/Media; its window takes focus so
  Esc and typing work, and it closes on deactivate.
- Window sizing: the island window's width is fixed (620) and only its height follows the
  island; changing width meant moving the window too, which showed as a sideways jump.
  While the hub is open the height stays at least `HubWindowHeight`, so tab switches
  never resize the window.

**Theme**: `Theme.Apply` sets named brushes (`PanelForeground`, `Accent`, `IslandChip`,
`Ok`, ...) as window resources from the Windows light/dark setting and accent palette;
XAML uses them as `DynamicResource`. Add new colours there for both themes. Surfaces are
solid, no Acrylic or blur.

## Conventions

- UI text and comments are plain, short sentences; comments explain why, not what.
- Design comes from the user's Claude Design canvas ("Glide Widget", pages "Shell v1"
  and "Island v2"); match it with this codebase's own styles (`PillButton`,
  `CircleButton`, `TabButton`, `AddBox`, `SectionLabel` in `IslandWindow.xaml`).
- Glyphs are Segoe Fluent Icons code points; fonts are Segoe UI Variable.
- Commits: short imperative subject, optional body. The user often stages a finished
  step as a checkpoint and commits later; don't stage, unstage or commit unless asked.
