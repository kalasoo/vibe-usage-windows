# Part of tray-smoke.ps1. Sample the desktop through the real mouse-up that
# opens the panel. PrintWindow can render on demand and miss the flash.
param([int[]]$Rect, [double]$Scale, [int]$IconX, [int]$IconY, [string]$Prefix)

# A solid blue window behind the expected panel distinguishes "still hidden"
# from a dark panel or a white flash, independently of the runner's wallpaper.
$back = [System.Windows.Forms.Form]::new()
$back.FormBorderStyle = 'None'
$back.ShowInTaskbar = $false
$back.StartPosition = 'Manual'
$back.Bounds = [System.Drawing.Rectangle]::new($Rect[0], $Rect[1], $Rect[2], $Rect[3])
$back.BackColor = [System.Drawing.Color]::RoyalBlue
$frame = [System.Drawing.Bitmap]::new($Rect[2], $Rect[3])
$graphics = [System.Drawing.Graphics]::FromImage($frame)

function Measure-Frame {
    $graphics.CopyFromScreen($Rect[0], $Rect[1], 0, 0, $frame.Size)
    $blue = 0
    $luma = 0
    # Sample the interior, away from text-sized details, shadows and corners.
    foreach ($y in 1..5) {
        foreach ($x in 1..7) {
            $c = $frame.GetPixel([int]($frame.Width * $x / 8), [int]($frame.Height * $y / 6))
            if ($c.ToArgb() -eq $back.BackColor.ToArgb()) { $blue++ }
            $luma += 0.2126 * $c.R + 0.7152 * $c.G + 0.0722 * $c.B
        }
    }
    return $blue, ($luma / 35)
}

function Test-InkAtOpen($FirstFrame, $SettledFrame, [int]$TopDip, [int]$BottomDip) {
    # The header and both cards align their text at x=28 DIP. Use the ink
    # from this open once settled, so an empty dark surface fails.
    $ink = $present = 0
    for ($y = [int]($TopDip * $Scale); $y -lt [int]($BottomDip * $Scale); $y++) {
        for ($x = [int](28 * $Scale); $x -lt [int](96 * $Scale); $x++) {
            if ($SettledFrame.GetPixel($x, $y).R -ge 155) {
                $ink++
                if ($FirstFrame.GetPixel($x, $y).R -ge 120) { $present++ }
            }
        }
    }
    return $ink -ge 12 -and $present -ge 0.75 * $ink
}

$animations = 0
$restoreAnimations = $false
try {
    if (-not [VuNative]::GetSystemParameter(0x1042, 0, [ref]$animations, 0)) { throw 'Cannot read client animation setting' }
    if ($animations -eq 0) {
        $restoreAnimations = [VuNative]::SetSystemParameter(0x1043, 0, [IntPtr]1, 2)
        if (-not $restoreAnimations) { throw 'Cannot enable client animations' }
    }
    $back.Show()
    Pump 300
    for ($open = 1; $open -le 3; $open++) {
        Move-Cursor $IconX $IconY
        $hidden, $null = Measure-Frame
        Add-Result "F$open 点击前采样区可见蓝色底板" ($hidden -eq 35)
        # Explorer sends NIN_SELECT on release. Do no file IO in the capture loop.
        [VuNative]::mouse_event(0x02, 0, 0, 0, [UIntPtr]::Zero)
        Pump 60
        $first = $brightest = $null
        $peak = -1
        $firstMs = $null
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        [VuNative]::mouse_event(0x04, 0, 0, 0, [UIntPtr]::Zero)
        try {
            do {
                $blue, $mean = Measure-Frame
                if ($blue -lt 18) {
                    if ($null -eq $first) {
                        $firstMs = $clock.ElapsedMilliseconds
                        $first = $frame.Clone()
                    }
                    if ($mean -gt $peak) {
                        $peak = $mean
                        if ($brightest) { $brightest.Dispose() }
                        $brightest = $frame.Clone()
                    }
                }
            } while ($clock.ElapsedMilliseconds -lt 2000 -and ($null -eq $firstMs -or $clock.ElapsedMilliseconds -lt $firstMs + 300))
            if ($first) {
                $first.Save("$Prefix-$open-first.png", [System.Drawing.Imaging.ImageFormat]::Png)
                $brightest.Save("$Prefix-$open-brightest.png", [System.Drawing.Imaging.ImageFormat]::Png)
            }
            # The panel base is #131619, the cards are around #202428.
            # Allow for text and charts, but fail on a light frame or no panel.
            Add-Result "F$open 打开时无浅色帧" ($first -and $peak -lt 110 -and $blue -eq 0 -and $mean -gt 5 -and $mean -lt 80) @(
                "first sample showing panel at ${firstMs}ms, peak mean luma $([Math]::Round($peak,1)), final $([Math]::Round($mean,1))")
            $header = $first -and (Test-InkAtOpen $first $frame 12 34)
            # Large quota count and usage cost in the collapsed fake-backend scene.
            $quota = $first -and (Test-InkAtOpen $first $frame 128 174)
            $usage = $first -and (Test-InkAtOpen $first $frame 346 391)
            Add-Result "F$open 首张可见采样已有面板标题和两张卡片" ($header -and $quota -and $usage) @(
                "title=$header quota=$quota usage=$usage")
        } finally {
            if ($first) { $first.Dispose() }
            if ($brightest) { $brightest.Dispose() }
        }
        Pump ([Math]::Max(0, 1000 - $clock.ElapsedMilliseconds))
        Click $IconX $IconY
        Pump 1000
    }
} finally {
    if ($restoreAnimations) { [VuNative]::SetSystemParameter(0x1043, 0, [IntPtr]::Zero, 2) | Out-Null }
    $graphics.Dispose()
    $frame.Dispose()
    $back.Dispose()
}
