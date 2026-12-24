# Builds the Microsoft Store package: dist\Nimbus-<version>.msix
#
# Needs: .NET 10 SDK, the Windows 10/11 SDK (makeappx.exe, signtool.exe) and the Visual Studio C++ build tools for the native hook.
#
#   powershell -ExecutionPolicy Bypass -File windows\packaging\build-msix.ps1 `
#       -IdentityName "12345Publisher.Nimbus" -Publisher "CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX" -PublisherDisplayName "Guru Swarupa"
#
# Take the three identity values from Partner Center (the product's "Product identity" page). The package is left UNSIGNED: upload it to
# Partner Center and Microsoft signs it for free after certification. To try it on your own PC, sign it with a test certificate whose
# subject equals -Publisher (-PfxPath/-PfxPassword), trust that certificate, and install the .msix.
#
# The version comes from the newest git tag (v1.6.5 -> 1.6.5.0) or -Version. The Store reserves the last number (it must be 0).

param(
    [string]$IdentityName         = 'Nimbus',
    [string]$Publisher            = 'CN=Nimbus',
    [string]$PublisherDisplayName = 'Nimbus',
    [string]$Version,
    [string]$PfxPath,
    [string]$PfxPassword,
    [switch]$SkipNative
)

$ErrorActionPreference = 'Stop'
$here    = Split-Path -Parent $MyInvocation.MyCommand.Path
$root    = Split-Path -Parent $here
$project = Join-Path $root 'src\Nimbus\Nimbus.csproj'
$layout  = Join-Path $root 'dist\msix-layout'

if (-not $Version) { $Version = (git -C $root describe --tags --abbrev=0 --match 'v*' 2>$null) }
if (-not $Version) { throw 'No version: pass -Version 1.2.3 or create a git tag such as v1.2.3.' }
$Version = $Version.TrimStart('v').Split('-')[0]
$parts = $Version.Split('.')
if ($parts.Count -gt 3) { throw "Pass a three-part version (1.2.3); the Store build adds the final .0 itself." }
while ($parts.Count -lt 3) { $parts += '0' }
$msixVersion = ($parts -join '.') + '.0'
$appVersion  = $parts -join '.'
Write-Host "Building Nimbus $msixVersion as an MSIX package" -ForegroundColor Cyan

# Tools from the newest installed Windows SDK.
$kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$sdk  = Get-ChildItem $kits -Directory -ErrorAction SilentlyContinue | Where-Object { Test-Path (Join-Path $_.FullName 'x64\makeappx.exe') } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw 'makeappx.exe was not found. Install the Windows 10/11 SDK (winget install Microsoft.WindowsSDK.10.0.26100).' }
$makeappx = Join-Path $sdk.FullName 'x64\makeappx.exe'
$signtool = Join-Path $sdk.FullName 'x64\signtool.exe'

# The native part of the window buttons.
if ($SkipNative) { Write-Warning 'Skipping the native hook build: using native\PearHook\out\PearHook64.dll as it is.' }
else
{
    & (Join-Path $root 'native\PearHook\build.ps1')
    if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) { throw 'Building PearHook failed.' }
}
if (-not (Test-Path (Join-Path $root 'native\PearHook\out\PearHook64.dll'))) { throw 'PearHook64.dll is missing: the window buttons would not work.' }

Remove-Item $layout -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true `
    -p:Version=$appVersion -p:NimbusVersionLocked=true -p:DebugType=none -p:DebugSymbols=false -o $layout --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$built = (Get-Item (Join-Path $layout 'Nimbus.exe')).VersionInfo.FileVersion
if (-not $built.StartsWith($appVersion)) { throw "Version mismatch: asked for $appVersion but Nimbus.exe is $built." }
if (-not (Test-Path (Join-Path $layout 'PearHook64.dll'))) { throw 'PearHook64.dll did not reach the package folder.' }

# Logos and manifest.
New-Item -ItemType Directory -Force (Join-Path $layout 'Assets') | Out-Null
Copy-Item (Join-Path $here 'Assets\*') (Join-Path $layout 'Assets') -Recurse -Force   # beside the app's own Assets folder
$manifest = Get-Content (Join-Path $here 'AppxManifest.template.xml') -Raw -Encoding UTF8
$manifest = $manifest.Replace('{{IDENTITY_NAME}}', $IdentityName).Replace('{{PUBLISHER}}', $Publisher).
    Replace('{{PUBLISHER_DISPLAY_NAME}}', $PublisherDisplayName).Replace('{{VERSION}}', $msixVersion)
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest, (New-Object Text.UTF8Encoding $false))

$out = Join-Path $root "dist\Nimbus-$msixVersion.msix"
Remove-Item $out -ErrorAction SilentlyContinue
& $makeappx pack /d $layout /p $out /o
if ($LASTEXITCODE -ne 0) { throw 'makeappx failed.' }

if ($PfxPath)
{
    & $signtool sign /fd SHA256 /f $PfxPath /p $PfxPassword $out
    if ($LASTEXITCODE -ne 0) { throw 'signtool failed.' }
    Write-Host 'Signed with the test certificate (for trying it on this PC only).' -ForegroundColor Yellow
}

Write-Host ''
Write-Host "Package: $out ($([math]::Round((Get-Item $out).Length / 1MB, 1)) MB)" -ForegroundColor Green
if (-not $PfxPath) { Write-Host 'Unsigned: upload it to Partner Center, which signs it after certification.' }
