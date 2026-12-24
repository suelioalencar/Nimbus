# Builds and runs the PearHook tests (native\PearHook\tests) into windows\native\PearHook\out\tests.
# Needs the same Visual Studio C++ Build Tools as build.ps1.
#
#   powershell -ExecutionPolicy Bypass -File windows\native\PearHook\test.ps1

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$out = Join-Path $here 'out\tests'
New-Item -ItemType Directory -Force $out | Out-Null

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw 'Visual Studio Build Tools were not found. See the top of build.ps1 for the install command.' }
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'The C++ tools are missing. Install the "Desktop development with C++" workload.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'

$exe = Join-Path $out 'TitleBarHeightTests.exe'
cmd /c "`"$vcvars`" >nul && cl /nologo /utf-8 /EHsc /W4 /WX /Fo`"$out\\`" /Fe`"$exe`" `"$here\tests\TitleBarHeightTests.cpp`""
if ($LASTEXITCODE -ne 0) { throw 'Compiling the PearHook tests failed.' }

& $exe (Join-Path $here 'tests\fixtures')
if ($LASTEXITCODE -ne 0) { throw 'PearHook tests failed.' }
