# Measuring Glider

`measure-load.ps1` drives the app by itself and samples it from outside. Results go in
[MEASUREMENTS.md](MEASUREMENTS.md). Runs are comparable only if they are prepared the same way.

## Before a run

1. **Commit first**, so the entry can name an exact commit (or say what is uncommitted).
2. **Same conditions every time:**
   - Nothing playing in any app (music changes the island's view and what hovering shows).
   - No focus timer running (its one-second tick keeps idle CPU above zero). A fresh start
     has none.
   - The hub's saved tab is **Home**: set `"HubTab":"Home"` in
     `%LOCALAPPDATA%\GlideWidget\state.json`, as Ctrl+Alt+Down reopens the last tab. Put
     your tab back afterwards.
   - Classic Outlook running, as on a normal day. Note it if it isn't.
3. **Release build.** Stop the app first, it locks the exe:
   ```
   taskkill /IM GlideWidget.exe /F
   dotnet build src/GlideWidget/GlideWidget.csproj -c Release
   ```

## The run

About 8 minutes. Don't touch the mouse or keyboard meanwhile.

```
powershell -NoProfile -ExecutionPolicy Bypass -File measurements\measure-load.ps1 -Exe <path to Release GlideWidget.exe>
```

It starts the app (stopping any running copy) and samples at 5 s, hovers the island 60
times (sampling every 20), opens and closes the hub with Ctrl+Alt+Down 10 times and the
shelf with Ctrl+Alt+Left 10 times (CPU % while in use), then idles 60 s and 5 more minutes
(CPU time used). Each sample is private bytes, working set, threads, handles, and GDI and
USER objects.

## After a run

1. Check `%LOCALAPPDATA%\GlideWidget\log.txt`: 60 × `Idle -> Peek` for the hovers, 10 hub
   opens, no media or glyph view, no warnings. Note the app's own "memory when ready" line.
2. Add a section at the top of `MEASUREMENTS.md`: heading `date · commit`, one line of
   conditions, the table, and a row in the summary.
3. The app is left running from the Release folder; restart your usual build.
