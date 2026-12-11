# Releasing

How to make a release that people download from the GitHub Releases page.

## What a release has

- `Glider-<version>-win-x64.zip`: the app folder, self-contained (.NET included).
- `Glider-<version>-win-x64.exe`: the same app as one file. Not compressed: compressed,
  its code would be unpacked into private memory on every start. Memory matches the
  folder build (2026-12-11: 69 MB private vs 70 MB).
- `SHA256SUMS.txt`.
- Release notes from `docs/release-notes/<version>.md`.

## Steps

1. Set `<Version>` in `src/GlideWidget/GlideWidget.csproj`. It shows in the tray menu and
   the log's first line.
2. Write `docs/release-notes/<version>.md`.
3. Commit, so the build's version carries the commit (`0.1.0+<commit>` in the log).
4. Build the downloads (from the repo root, in Windows PowerShell):
   `powershell -NoProfile -ExecutionPolicy Bypass -File tools\release.ps1`
   They land in `release\<version>\`, which git ignores.
5. Try both on this machine: extract the zip somewhere else and run it, then run the exe.
   Check the log's first line, the tray icon and the tray menu's version line. Only one
   copy runs at a time, so exit each before the next.
6. Tag and create a draft release (from WSL, as `praneeth-etta`):

   ```sh
   git tag v<version> && git push origin v<version>
   GH_TOKEN=$(gh auth token --user praneeth-etta) gh release create v<version> --draft \
     --title "Glider <version>" --notes-file docs/release-notes/<version>.md \
     release/<version>/Glider-<version>-win-x64.zip \
     release/<version>/Glider-<version>-win-x64.exe \
     release/<version>/SHA256SUMS.txt
   ```

7. Check the draft on GitHub, then publish it.

## Notes

- The NuGet cache once held half-extracted runtime packs (native DLLs missing, from
  2026-10-22), which broke the self-contained publish with MSB3030 "could not copy".
  Delete the broken folder under `%USERPROFILE%\.nuget\packages\` and publish again.
- Builds made on this machine carry no download mark, so SmartScreen's "Windows protected
  your PC" only shows once they are downloaded from GitHub.
