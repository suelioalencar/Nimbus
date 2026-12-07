# Builds the PearUI installer: dist\PearUI-Setup-<version>.exe
#
# Needs: .NET 10 SDK and Inno Setup 6 (winget install JRSoftware.InnoSetup). The GitHub release workflow runs this.
#
#   powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 [-Version 1.0.0]
#
# With no -Version, the newest git tag (v1.2.0 -> 1.2.0) is used, so the installer, the app's About page and the
# GitHub release always carry the same number.
#
# The app is published self-contained (users don't need .NET installed) and ReadyToRun-compiled for a fast start.

param([string]$Version, [switch]$BundleSnowAir)

$ErrorActionPreference = 'Stop'
$root    = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$project = Join-Path $root 'src\PearUI\PearUI.csproj'
$publish = Join-Path $root 'dist\publish'

if (-not $Version) { $Version = (git -C $root describe --tags --abbrev=0 --match 'v*' 2>$null) }
if (-not $Version) { throw 'No version: pass -Version 1.2.3 or create a git tag such as v1.2.3.' }
$Version = $Version.TrimStart('v')
Write-Host "Building PearUI $Version" -ForegroundColor Cyan

$iscc = @("$env:ProgramFiles\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found. Install it with: winget install JRSoftware.InnoSetup' }

# The native part of the window buttons (needs the Visual Studio C++ build tools; the GitHub runner has them).
& (Join-Path $root 'native\PearHook\build.ps1')
if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) { throw 'Building PearHook failed.' }

Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true `
    -p:Version=$Version -p:PearUIVersionLocked=true -p:DebugType=none -p:DebugSymbols=false -o $publish --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# The number inside the program must be the one on the release.
$built = (Get-Item (Join-Path $publish 'PearUI.exe')).VersionInfo.FileVersion
if (-not $built.StartsWith($Version.Split('-')[0])) { throw "Version mismatch: asked for $Version but PearUI.exe is $built." }

if ($BundleSnowAir) {
    try {
        Write-Host 'Downloading latest SnowAir Lite release from CM-idea/SnowAir...' -ForegroundColor Cyan
        $headers = @{ 'User-Agent' = 'PearUI-Builder'; 'Accept' = 'application/vnd.github+json' }
        $rel = Invoke-RestMethod -Uri 'https://api.github.com/repos/CM-idea/SnowAir/releases/latest' -Headers $headers -TimeoutSec 30
        $asset = $rel.assets | Where-Object { $_.name -match 'SnowAir.*Lite.*\.exe$' } | Select-Object -First 1
        if (-not $asset) { $asset = $rel.assets | Where-Object { $_.name -like '*.exe' } | Select-Object -First 1 }
        if ($asset) {
            $snowDir = Join-Path $publish 'SnowAir'
            New-Item -ItemType Directory -Force -Path $snowDir | Out-Null
            $snowExe = Join-Path $snowDir 'SnowAir-Lite.exe'
            Invoke-WebRequest -Uri $asset.browser_download_url -Headers @{ 'User-Agent' = 'PearUI-Builder' } -OutFile $snowExe -TimeoutSec 120
            Write-Host "Bundled $($asset.name) ($($rel.tag_name)) into $snowExe" -ForegroundColor Green
        } else {
            Write-Warning 'No .exe asset found in latest CM-idea/SnowAir release; skipping SnowAir bundling.'
        }
    } catch {
        Write-Warning "Could not bundle SnowAir Lite (continuing without it): $_"
    }
}

& $iscc "/DAppVersion=$Version" "/DAppVersionNumeric=$($Version.Split('-')[0])" "/DSourceDir=$publish" (Join-Path $root 'installer\PearUI.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed.' }

$out = Join-Path $root "dist\PearUI-Setup-$Version.exe"
Write-Host ''
Write-Host "Installer: $out ($([math]::Round((Get-Item $out).Length / 1MB, 1)) MB)" -ForegroundColor Green
