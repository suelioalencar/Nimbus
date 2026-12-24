# Builds PearHook64.dll (the part of PearUI's window buttons that runs inside other apps) into windows\native\PearHook\out.
#
# Needs the Visual Studio Build Tools with the "Desktop development with C++" workload:
#   winget install Microsoft.VisualStudio.2022.BuildTools --override "--passive --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
# The GitHub release workflow (windows-latest) already has them.
#
#   powershell -ExecutionPolicy Bypass -File windows\native\PearHook\build.ps1 [-OutDir path]
#
# The DLL is built without the C runtime (/NODEFAULTLIB): a small, plain DLL that only uses Windows' own libraries.

param([string]$OutDir)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) { $OutDir = Join-Path $here 'out' }
New-Item -ItemType Directory -Force $OutDir | Out-Null

# Find vcvars64.bat through vswhere, which both Build Tools and a full Visual Studio install.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw 'Visual Studio Build Tools were not found. See the top of this file for the install command.' }
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'The C++ tools are missing. Install the "Desktop development with C++" workload.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'

$obj = Join-Path $OutDir 'obj'
New-Item -ItemType Directory -Force $obj | Out-Null

# /O2 /GS- /Gy: small and fast, no stack-cookie calls into the runtime. /Brepro: the same source gives the same bytes.
$compile = @"
"$vcvars" >nul && rc /nologo /fo "$obj\PearHook.res" "$here\PearHook.rc" && cl /nologo /utf-8 /LD /O2 /GS- /Gy /W4 /WX /EHs-c- /GR- /Zl /DUNICODE /D_UNICODE /Fo"$obj\\" /Fe"$OutDir\PearHook64.dll" "$here\PearHook.cpp" "$obj\PearHook.res" /link /NODEFAULTLIB kernel32.lib user32.lib gdi32.lib dwmapi.lib comctl32.lib advapi32.lib /ENTRY:DllMain /DYNAMICBASE /NXCOMPAT /Brepro /OPT:REF /OPT:ICF
"@
cmd /c $compile
if ($LASTEXITCODE -ne 0) { throw 'Compiling PearHook failed.' }
Write-Host "Built $OutDir\PearHook64.dll ($([math]::Round((Get-Item "$OutDir\PearHook64.dll").Length / 1KB, 1)) KB)" -ForegroundColor Green
