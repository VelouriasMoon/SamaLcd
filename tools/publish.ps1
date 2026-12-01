# Builds SamaLcd into dist\SamaLcd.
# If SamaLcd is running, the build is staged in dist\SamaLcd-update instead; the running app
# notices it within ~15 s, exits, installs it and restarts itself (still elevated, no prompt).
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$install = Join-Path $root 'dist\SamaLcd'
$running = [bool](Get-Process SamaLcd -ErrorAction SilentlyContinue)
$target = if ($running) { "$install-update" } else { $install }

if ($running -and (Test-Path $target)) { Remove-Item $target -Recurse -Force }

dotnet publish "$root\src\SamaLcd.App\SamaLcd.App.csproj" -c Release `
    -p:OutDir="$root\out\publish-build\" -o $target --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'app publish failed' }

dotnet build "$root\src\TurthemeExport\TurthemeExport.csproj" -c Release `
    -o "$target\tools\TurthemeExport" --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'exporter build failed' }

# bundled demo themes (installed into %APPDATA%\SamaLcd\themes on first run)
Copy-Item (Join-Path $root 'themes') (Join-Path $target 'themes') -Recurse -Force

if ($running) {
    Set-Content -Path (Join-Path $target 'ready') -Value (Get-Date -Format o)
    Write-Host "Staged update in $target; the running SamaLcd will install it and restart."
} else {
    Write-Host "Published to $target"
}
