# MCP by Inasoft - MCP server for Visual Components
# Copyright (C) 2026 Inasoft Systems GmbH
# SPDX-License-Identifier: AGPL-3.0-only
# Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

# Renders the MCP logo (src\VcMcp.Plugin\Icons\Mcp\mcpOpen.svg, a single SVG path) into the installer assets:
#   assets\VcMcp.ico            setup and uninstall icon (16 ... 256 px)
# and the Inasoft logo (assets\logo_master.png, full resolution, transparent) into the wizard images:
#   assets\WizardSmall<pct>.bmp Inno's page header image (150 x 58 at 100 %; hidden by [Code], replaced by HeaderLogo)
#   assets\HeaderLogo<pct>.bmp  enlarged page header logo (84 x 84 at 100 % ... 168 x 168 at 200 %, logo as designed)
#   assets\WizardLarge<pct>.bmp finish page background (164 x 314 at 100 % ... 328 x 628 at 200 %, white)
#   assets\FinishLogo<pct>.bmp  finish page logo (124 px wide at 100 %; [Code] aligns its top with the page title)
# One image per display scaling (100, 125, 150, 175, 200 %), so that Setup never stretches them.
# Uses WPF and GDI+ only, no extra tools.
param([string]$OutDir = (Join-Path $PSScriptRoot "assets"))

Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$ErrorActionPreference = "Stop"

$svg = Join-Path $PSScriptRoot "..\src\VcMcp.Plugin\Icons\Mcp\mcpOpen.svg"
$xml = [xml](Get-Content $svg -Raw)
$pathData = $xml.svg.path.d
$color = $xml.svg.path.fill
$geometry = [System.Windows.Media.Geometry]::Parse($pathData)
$brush = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($color))
New-Item -ItemType Directory -Force $OutDir | Out-Null

function New-LogoBitmap([int]$size, [bool]$whiteBackground, [double]$margin) {
    $visual = New-Object System.Windows.Media.DrawingVisual
    $dc = $visual.RenderOpen()
    if ($whiteBackground) { $dc.DrawRectangle([System.Windows.Media.Brushes]::White, $null, (New-Object System.Windows.Rect 0, 0, $size, $size)) }
    $scale = ($size - 2 * $margin) / 24.0
    $group = New-Object System.Windows.Media.TransformGroup
    $group.Children.Add((New-Object System.Windows.Media.ScaleTransform $scale, $scale))
    $group.Children.Add((New-Object System.Windows.Media.TranslateTransform $margin, $margin))
    $dc.PushTransform($group)
    $dc.DrawGeometry($brush, $null, $geometry)
    $dc.Pop()
    $dc.Close()
    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    return $bmp
}

function Get-EncodedBytes($bitmap, $encoder) {
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $ms = New-Object System.IO.MemoryStream
    $encoder.Save($ms)
    return $ms.ToArray()
}

# ICO with PNG-compressed entries (supported since Windows Vista)
$sizes = 16, 24, 32, 48, 64, 128, 256
$images = New-Object 'System.Collections.Generic.List[byte[]]'
foreach ($s in $sizes) {
    [byte[]]$png = Get-EncodedBytes (New-LogoBitmap $s $false ([Math]::Max(0.5, $s / 32.0))) (New-Object System.Windows.Media.Imaging.PngBitmapEncoder)
    $images.Add($png)
}
$ico = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $ico
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$images[$i].Length); $w.Write([UInt32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $OutDir "VcMcp.ico"), $ico.ToArray())

# ---------------------------------------------------------------- wizard images with the Inasoft logo
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System; using System.Drawing; using System.Drawing.Drawing2D; using System.Drawing.Imaging; using System.Collections.Generic;
public static class WizardLogo {
    // the logo as designed, only cut to its content: the distance between the stripes and the word mark is part of the
    // logo and must not change (an earlier version stacked the rows closer together and moved the stripes)
    public static Bitmap Trim(string master) {
        var src = new Bitmap(master);
        var data = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var px = new byte[data.Stride * src.Height];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, px.Length);
        src.UnlockBits(data);
        int x0 = src.Width, y0 = src.Height, x1 = -1, y1 = -1;
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
                if (px[y * data.Stride + x * 4 + 3] > 20) {
                    if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
                }
        var outB = src.Clone(new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1), PixelFormat.Format32bppArgb);
        src.Dispose();
        return outB;
    }

    public static void Blank(int width, int height, string path) {
        using (var b = new Bitmap(width, height, PixelFormat.Format24bppRgb))
        using (var g = Graphics.FromImage(b)) { g.Clear(Color.White); b.Save(path, ImageFormat.Bmp); }
    }

    // white image of the given size with the logo scaled into it (high-quality bicubic), alignX 0 = left, 0.5 = center, 1 = right
    public static void Render(Bitmap logo, int width, int height, double margin, double alignX, double top, string path) {
        double scale = Math.Min((width - 2 * margin) / logo.Width, (height - 2 * margin) / logo.Height);
        int w = (int)Math.Round(logo.Width * scale), h = (int)Math.Round(logo.Height * scale);
        int x = (int)Math.Round(margin + (width - 2 * margin - w) * alignX);
        int y = top >= 0 ? (int)Math.Round(top) : (height - h) / 2;
        using (var b = new Bitmap(width, height, PixelFormat.Format24bppRgb))
        using (var g = Graphics.FromImage(b)) {
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            using (var attr = new ImageAttributes()) {
                attr.SetWrapMode(WrapMode.TileFlipXY);   // no grey seam at the edges
                g.DrawImage(logo, new Rectangle(x, y, w, h), 0, 0, logo.Width, logo.Height, GraphicsUnit.Pixel, attr);
            }
            b.Save(path, ImageFormat.Bmp);
        }
    }
}
"@
$logo = [WizardLogo]::Trim((Join-Path $PSScriptRoot "assets\logo_master.png"))
foreach ($pct in 100, 125, 150, 175, 200) {
    $f = $pct / 100.0
    $r = { param($v) [int][Math]::Round($v * $f) }
    # page header: right-aligned over the full header height ([Code] LayoutHeaderLogo widens the box)
    [WizardLogo]::Render($logo, (& $r 150), (& $r 58), 6 * $f, 1.0, -1, (Join-Path $OutDir "WizardSmall$pct.bmp"))
    # enlarged page header ([Code] LayoutHeaderLogo): square logo, 84 px at 100 %
    [WizardLogo]::Render($logo, (& $r 84), (& $r 84), 2 * $f, 0.5, -1, (Join-Path $OutDir "HeaderLogo$pct.bmp"))
    # finish page: white background; the logo is a separate image ([Code] LayoutFinishLogo)
    [WizardLogo]::Blank((& $r 164), (& $r 314), (Join-Path $OutDir "WizardLarge$pct.bmp"))
    [WizardLogo]::Render($logo, (& $r 124), (& $r 125), 0, 0.5, 0, (Join-Path $OutDir "FinishLogo$pct.bmp"))
}
$logo.Dispose()
"Assets written to $OutDir"