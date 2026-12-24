# Regenerates the MSIX tile and logo images in packaging\Assets from ..\docs\icon.png.
#   powershell -ExecutionPolicy Bypass -File windows\packaging\generate-assets.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$src  = [System.Drawing.Image]::FromFile((Join-Path (Split-Path -Parent $root) 'docs\icon.png'))
$out  = Join-Path $root 'packaging\Assets'
New-Item -ItemType Directory -Force $out | Out-Null

function Save-Tile($name, $w, $h, $iconSize) {
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.DrawImage($src, [int](($w - $iconSize) / 2), [int](($h - $iconSize) / 2), $iconSize, $iconSize)
    $g.Dispose()
    $bmp.Save((Join-Path $out $name), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

Save-Tile 'StoreLogo.png'          50  50  50
Save-Tile 'Square44x44Logo.png'    44  44  44
Save-Tile 'Square71x71Logo.png'    71  71  71
Save-Tile 'Square150x150Logo.png'  150 150 150
Save-Tile 'Square310x310Logo.png'  310 310 310
Save-Tile 'Wide310x150Logo.png'    310 150 130
$src.Dispose()
Write-Host "Wrote the logo images to $out"
