# Renders the mockups to ../images with headless Edge (2x). Usage: powershell -File render.ps1
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
$here = $PSScriptRoot
$out = Join-Path $here '..\images'
$pages = @(
  @{ Name = 'screenshots'; W = 656; H = 520 },
  @{ Name = 'home';        W = 656; H = 440 },
  @{ Name = 'shelf';       W = 380; H = 800 }
)
foreach ($p in $pages) {
  $png = [IO.Path]::GetFullPath((Join-Path $out ("mock-$($p.Name).png")))
  & $edge --headless=new --disable-gpu --hide-scrollbars --force-device-scale-factor=2 `
    --window-size="$($p.W),$($p.H)" --screenshot="$png" "file:///$($here.Replace('\','/'))/$($p.Name).html" 2>$null | Out-Null
  Write-Host $png
}
