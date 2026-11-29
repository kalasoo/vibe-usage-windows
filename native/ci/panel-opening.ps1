# Part of tray-smoke.ps1. Sample the desktop through the real mouse-up that
# opens the panel. PrintWindow can render on demand and miss the flash.
param([int[]]$Rect, [IntPtr]$PanelHandle, [double]$Scale, [int]$IconX, [int]$IconY, [string]$Prefix, [switch]$Animated)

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
    # The backing Form shares this thread with the sampler. Keep it responsive
    # while Explorer delivers tray input, including during the rapid reopens.
    [System.Windows.Forms.Application]::DoEvents()
    $graphics.CopyFromScreen($Rect[0], $Rect[1], 0, 0, $frame.Size)
    return [PanelFrameSampler]::OpeningProbe($frame, $Scale)
}

function Wait-OpeningBaseline {
    # A tray press may reach the app late. Wait for both the actual HWND hide
    # and its presentation before timing the next open from mouse-up.
    $wait = [System.Diagnostics.Stopwatch]::StartNew()
    do {
        if (-not [VuNative]::IsWindowVisible($PanelHandle) -and (Measure-Frame).Hidden) { return $true }
        Pump 15
    } while ($wait.ElapsedMilliseconds -lt 5000)
    return $false
}

$animations = Get-ClientAnimations
$settled = $null
$sampledFade = $false
try {
    Set-ClientAnimations ([int]$Animated.IsPresent)
    $back.Show()
    Pump 300
    for ($open = 1; $open -le 6; $open++) {
        $rapid = $open -gt 3
        Move-Cursor $IconX $IconY
        $ready = Wait-OpeningBaseline
        Add-Result "F$open 点击前面板已隐藏，采样区可见蓝色底板" $ready
        if (-not $ready) {
            Save-Screen "$Prefix-$open-before-open-timeout.png"
            break
        }

        [VuNative]::mouse_event(0x02, 0, 0, 0, [UIntPtr]::Zero)
        Pump 60
        $first = $readable = $bad = $null
        $firstMs = $readableMs = $null
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        [VuNative]::mouse_event(0x04, 0, 0, 0, [UIntPtr]::Zero)
        try {
            do {
                $probe = Measure-Frame
                if ($probe.Alpha -gt .02 -and $probe.Alpha -lt .97) { $sampledFade = $true }
                if (-not $bad -and $probe.Flash) { $bad = $frame.Clone() }
                if (-not $first -and -not $probe.Hidden) {
                    $first = $frame.Clone()
                    $firstMs = $clock.ElapsedMilliseconds
                }
                if ($first -and -not $readable -and (-not $Animated -or $probe.Alpha -ge [PanelFrameProbe]::ReadableAlpha)) {
                    $readable = $frame.Clone()
                    $readableMs = $clock.ElapsedMilliseconds
                }
                # Still flag a late open at 2 s. Allow input to catch up before
                # sending a close so an outstanding open is never toggled blindly.
            } while ($clock.ElapsedMilliseconds -lt 5000 -and (-not $readable -or
                (-not $rapid -and $clock.ElapsedMilliseconds -lt $readableMs + 300)))

            if ($rapid -and $readable) {
                [VuNative]::mouse_event(0x02, 0, 0, 0, [UIntPtr]::Zero)
                Pump 60
                [VuNative]::mouse_event(0x04, 0, 0, 0, [UIntPtr]::Zero)
            }
            $png = [System.Drawing.Imaging.ImageFormat]::Png
            if ($first) { $first.Save("$Prefix-$open-first.png", $png) }
            if ($readable) { $readable.Save("$Prefix-$open-readable.png", $png) }
            if ($bad) { $bad.Save("$Prefix-$open-flash.png", $png) }
            if (-not $readable) { $frame.Save("$Prefix-$open-timeout.png", $png) }
            $ink = if ($readable) { [PanelFrameSampler]::OpeningProbe($readable, $Scale) }
            $ref = if (-not $rapid) { $probe } elseif ($settled) { [PanelFrameSampler]::OpeningProbe($settled, $Scale) }
            Add-Result "F$open 两秒内显示卡片，打开期间无浅色帧或空黑框" (
                $readable -and $readableMs -le 2000 -and -not $bad -and ($rapid -or $probe.Alpha -ge .98)) @(
                "firstMs=$firstMs readableMs=$readableMs flash=$([bool]$bad) lastAlpha=$($probe.Alpha) lastMean=$($probe.Mean)")
            $header = $ink -and $ink.HasInk($ref, 12, 34, $Animated.IsPresent)
            $quota = $ink -and $ink.HasInk($ref, 128, 174, $Animated.IsPresent)
            $usage = $ink -and $ink.HasInk($ref, 346, 391, $Animated.IsPresent)
            $sample = if ($Animated) { '首张至少半透明的采样' } else { '首张可见采样' }
            Add-Result "F$open ${sample}已有面板标题和两张卡片" ($header -and $quota -and $usage) @(
                "title=$header quota=$quota usage=$usage alpha=$($ink.Alpha)")
            # The rapid opens close before settling. Keep a verified reference
            # from a long open; a missing F3 must never become their baseline.
            if (-not $rapid -and -not $settled -and -not $bad -and $header -and $quota -and $usage) {
                $settled = $frame.Clone()
            }
            if (-not $readable) { break }
        } finally {
            if ($first) { $first.Dispose() }
            if ($readable) { $readable.Dispose() }
            if ($bad) { $bad.Dispose() }
        }
        if (-not $rapid) {
            Pump ([Math]::Max(0, 1000 - $clock.ElapsedMilliseconds))
            Click $IconX $IconY
            if ($open -lt 3) { Pump 1000 }
        }
    }
    $lastCloseReady = $open -eq 7 -and (Wait-OpeningBaseline)
} finally {
    if ($settled) { $settled.Dispose() }
    $graphics.Dispose()
    $frame.Dispose()
    $back.Dispose()
    Set-ClientAnimations $animations
}
