# Builds the Nimbus installer: dist\Nimbus-Setup-<version>.exe
#
# Needs: .NET 10 SDK and Inno Setup 6 (winget install JRSoftware.InnoSetup). The GitHub release workflow runs this.
#
#   powershell -ExecutionPolicy Bypass -File windows\installer\build-installer.ps1 [-Version 1.0.0]
#
# With no -Version, the newest git tag (v1.2.0 -> 1.2.0) is used, so the installer, the app's About page and the
# GitHub release always carry the same number.
#
# The app is published self-contained (users don't need .NET installed) and ReadyToRun-compiled for a fast start.

param([string]$Version, [switch]$BundleSnowAir, [switch]$SkipSnowAir)

$ErrorActionPreference = 'Stop'
$root    = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$project = Join-Path $root 'src\Nimbus\Nimbus.csproj'
$publish = Join-Path $root 'dist\publish'

if (-not $Version) { $Version = (git -C $root describe --tags --abbrev=0 --match 'v*' 2>$null) }
if (-not $Version) { throw 'No version: pass -Version 1.2.3 or create a git tag such as v1.2.3.' }
$Version = $Version.TrimStart('v')
Write-Host "Building Nimbus $Version" -ForegroundColor Cyan

$iscc = @("$env:ProgramFiles\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found. Install it with: winget install JRSoftware.InnoSetup' }

# The native part of the window buttons (needs the Visual Studio C++ build tools; the GitHub runner has them).
& (Join-Path $root 'native\PearHook\build.ps1')
if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) { throw 'Building PearHook failed.' }

Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true `
    -p:Version=$Version -p:NimbusVersionLocked=true -p:DebugType=none -p:DebugSymbols=false -o $publish --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# The number inside the program must be the one on the release.
$built = (Get-Item (Join-Path $publish 'Nimbus.exe')).VersionInfo.FileVersion
if (-not $built.StartsWith($Version.Split('-')[0])) { throw "Version mismatch: asked for $Version but Nimbus.exe is $built." }

# SnowAir Lite goes inside the installer, to {app}\SnowAir\SnowAir-Lite.exe: one setup installs everything, and Nimbus always uses this copy.
# (-BundleSnowAir is still accepted; bundling is the default now. -SkipSnowAir builds an installer without it.)
# The download is kept in dist\snowair-cache, so a build without internet reuses the last one.
if (-not $SkipSnowAir) {
    $cacheDir = Join-Path $root 'dist\snowair-cache'
    $cached   = Join-Path $cacheDir 'SnowAir-Lite.exe'
    try {
        Write-Host 'Downloading latest SnowAir Lite release from CM-idea/SnowAir...' -ForegroundColor Cyan
        $headers = @{ 'User-Agent' = 'Nimbus-Builder'; 'Accept' = 'application/vnd.github+json' }
        $rel = Invoke-RestMethod -Uri 'https://api.github.com/repos/CM-idea/SnowAir/releases/latest' -Headers $headers -TimeoutSec 30
        $asset = $rel.assets | Where-Object { $_.name -match 'SnowAir.*Lite.*\.exe$' } | Select-Object -First 1
        if (-not $asset) { $asset = $rel.assets | Where-Object { $_.name -like '*.exe' } | Select-Object -First 1 }
        if ($asset) {
            New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
            Invoke-WebRequest -Uri $asset.browser_download_url -Headers @{ 'User-Agent' = 'Nimbus-Builder' } -OutFile $cached -TimeoutSec 120
            Write-Host "Downloaded $($asset.name) ($($rel.tag_name))" -ForegroundColor Green
        } else {
            Write-Warning 'No .exe asset found in latest CM-idea/SnowAir release.'
        }
    } catch {
        Write-Warning "Could not download SnowAir Lite: $_"
    }
    if (-not (Test-Path $cached)) { throw 'SnowAir Lite is not available (the download failed and there is no cached copy). Fix the connection, or build without it with -SkipSnowAir.' }
    $snowDir = Join-Path $publish 'SnowAir'
    New-Item -ItemType Directory -Force -Path $snowDir | Out-Null
    Copy-Item $cached (Join-Path $snowDir 'SnowAir-Lite.exe') -Force
    Write-Host "Bundled SnowAir Lite into $snowDir" -ForegroundColor Green
}

# qlite (Space preview, with PDFium) goes to {app}\qlite. Taken from the local build in %LOCALAPPDATA%\qlite, if there is one.
$qliteSrc = @((Join-Path $env:LOCALAPPDATA 'Programs\qlite'), (Join-Path $env:LOCALAPPDATA 'qlite')) |
    Where-Object { Test-Path (Join-Path $_ 'qlite.exe') } | Select-Object -First 1
if (-not $qliteSrc) { $qliteSrc = Join-Path $env:LOCALAPPDATA 'Programs\qlite' }
if (Test-Path (Join-Path $qliteSrc 'qlite.exe')) {
    $qliteDir = Join-Path $publish 'qlite'
    New-Item -ItemType Directory -Force $qliteDir | Out-Null
    Get-ChildItem $qliteSrc -File | Copy-Item -Destination $qliteDir -Force
    Write-Host "Bundled qlite into $qliteDir" -ForegroundColor Green
} else {
    Write-Warning 'qlite not found in %LOCALAPPDATA%\qlite: the installer will use Nimbus''s own preview.'
}

& $iscc "/DAppVersion=$Version" "/DAppVersionNumeric=$($Version.Split('-')[0])" "/DSourceDir=$publish" (Join-Path $root 'installer\Nimbus.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed.' }

$out = Join-Path $root "dist\Nimbus-Setup-$Version.exe"
Write-Host ''
Write-Host "Installer: $out ($([math]::Round((Get-Item $out).Length / 1MB, 1)) MB)" -ForegroundColor Green
