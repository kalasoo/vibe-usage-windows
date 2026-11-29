# Animated counterpart to panel-opening.ps1. Coordinates below come from
# desktop pixels; the rect file only supplies the settled reference and click.
param([int[]]$Rect, [IntPtr]$PanelHandle, [double]$Scale, [int]$IconX, [int]$IconY, [string]$Prefix)

$workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$reference = [System.Drawing.Rectangle]::new($Rect[0], $Rect[1], $Rect[2], $Rect[3])
$wr = [VuNative]::Rect($PanelHandle)
if (-not $wr) { throw 'Cannot read the panel HWND bounds' }
$hostRect = [System.Drawing.Rectangle]::FromLTRB($wr[0], $wr[1], $wr[2], $wr[3])
$area = [System.Drawing.Rectangle]::FromLTRB([Math]::Max($workArea.Left, $hostRect.Left - 8), $workArea.Top,
    $workArea.Right, $workArea.Bottom)
$back = [System.Windows.Forms.Form]::new()
$back.FormBorderStyle = 'None'
$back.StartPosition = 'Manual'
$back.ShowInTaskbar = $false
$back.Bounds = $area
$back.BackColor = [System.Drawing.Color]::RoyalBlue
$back.Add_MouseClick({ param($sender, $eventArgs) $sender.Tag = $sender.PointToScreen($eventArgs.Location) })
$hidden = [System.Drawing.Bitmap]::new($area.Width, $area.Height)
$down = [Action]{ [VuNative]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero) }
$up = [Action]{ [VuNative]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero) }
$pumpEvents = [Action]{ [System.Windows.Forms.Application]::DoEvents() }
$originalAnimations = Get-ClientAnimations
try {
    Set-ClientAnimations 1
    $back.Show()
    Pump 300
    $graphics = [System.Drawing.Graphics]::FromImage($hidden)
    try { $graphics.CopyFromScreen($area.Location, [System.Drawing.Point]::Empty, $area.Size) }
    finally { $graphics.Dispose() }
    $hidden.Save("$Prefix-desktop.png", [System.Drawing.Imaging.ImageFormat]::Png)
    $expandedTop = 0
    foreach ($step in 'open', 'expand', 'collapse', 'reverse', 'close', 'snap-open', 'snap-close') {
        if ($step -eq 'snap-open') { Set-ClientAnimations 0 }
        New-LogLines | Out-Null
        if ($step -in 'expand', 'collapse') {
            Move-Cursor ($reference.X + [int](48 * $Scale)) ($reference.Bottom - [int](19 * $Scale))
        } else { Move-Cursor $IconX $IconY }
        $capture = [PanelFrameSampler]::new($area, $reference, $Scale, $hostRect, $hidden)
        try {
            $capture.Tap($down, $up, ($step -eq 'reverse'), $pumpEvents)
            $last = $capture.Bounds[$capture.Bounds.Count - 1]
            $capture.Save("$Prefix-$step")
            Add-Result "动画 $step 宿主四边没有连续亮线" (-not $capture.EdgeLine) @("HWND=$hostRect $($capture.EdgeLine)")
            Add-Result "动画 $step 采样期间无大面积白色、浅底或空黑框" (
                -not $capture.Flashed) @(
                "$($capture.Bounds.Count) samples, peak mean luma=$($capture.PeakLuma), last=$last")
            if ($step -in 'open', 'collapse', 'reverse') {
                $atReference = [Math]::Abs($last.Left - $reference.Left) -le 2 -and
                    [Math]::Abs($last.Top - $reference.Top) -le 2 -and
                    [Math]::Abs($last.Right - $reference.Right) -le 2 -and
                    [Math]::Abs($last.Bottom - $reference.Bottom) -le 2
                Add-Result "动画 $step 最后回到托盘面板原位" $atReference @("visible=$last expected=$reference HWND=$hostRect")
            }
            if ($step -eq 'open') {
                $c = [VuNative]::ClientRectOnScreen($PanelHandle)
                if (-not $c) { throw 'Cannot read the panel client bounds' }
                $client = [System.Drawing.Rectangle]::FromLTRB($c[0], $c[1], $c[2], $c[3])
                $rgn = [VuNative+RECT]::new()
                $hasRegion = [VuNative]::GetWindowRgnBox($PanelHandle, [ref]$rgn) -gt 1
                $outline = [System.Drawing.Rectangle]::FromLTRB($wr[0] + $rgn.Left, $wr[1] + $rgn.Top, $wr[0] + $rgn.Right, $wr[1] + $rgn.Bottom)
                Add-Result '打开终态的窗口区域包含卡片且完全位于客户区内' (
                    $hasRegion -and $outline.Contains($reference) -and $client.Contains($outline)
                ) @("HWND=$hostRect client=$client region=$outline card=$reference")
                Add-Result '卡片左侧仍有面板自己的柔和阴影' ($capture.HasSettledShadow())
                Add-Result '可见终态距任务栏 6 DIP、距右边 8 DIP' (
                    [Math]::Abs($workArea.Bottom - $last.Bottom - [Math]::Round(6 * $Scale)) -le 2 -and
                    [Math]::Abs($workArea.Right - $last.Right - [Math]::Round(8 * $Scale)) -le 2) @(
                    "visible=$last work=$workArea scale=$Scale")
                Add-Result '动画首张至少半透明的采样含标题及两张卡片文字' (
                    $capture.ReadableHasInk(12, 34) -and $capture.ReadableHasInk(128, 174) -and $capture.ReadableHasInk(346, 391)) @(
                    "mouse-up to first detectable frame=$($capture.FirstVisibleMs - $capture.MouseUpMs) ms")
            }
            if ($step -in 'open', 'close') {
                $partial = @($capture.Alphas | Where-Object { $_ -gt .02 -and $_ -lt .97 } | Sort-Object -Unique)
                $scaled = @($capture.Bounds | Where-Object { -not $_.IsEmpty -and $_.Width -lt $reference.Width - 2 })
                $transition = if ($step -eq 'open') { 'show source=TrayMouse.*animations=True' } else { 'hide reason=.*animations=True' }
                $enabled = Any (New-LogLines) $transition
                Add-Result "动画 $step 有多帧透明度变化及缩放" ($enabled -and $partial.Count -ge 2 -and $scaled.Count -gt 0) @(
                    "app enabled=$enabled partial alpha=$($partial -join ',') scaled frames=$($scaled.Count)")
            }
            if ($step -eq 'expand') {
                $expandedTop = $last.Top
                Add-Result '展开终态向上长高' (-not $last.IsEmpty -and $expandedTop -lt $reference.Top - 3)
            }
            if ($step -in 'expand', 'collapse') {
                $intermediate = @($capture.Bounds | Where-Object { $_.Top -gt $expandedTop + 1 -and $_.Top -lt $reference.Top - 1 } |
                    ForEach-Object { $_.Top } | Sort-Object -Unique)
                $drift = @($capture.Bounds | Where-Object { $_.IsEmpty -or [Math]::Abs($_.Bottom - $reference.Bottom) -gt 2 })
                Add-Result "详情 $step 经过多个中间高度，每帧底边固定" ($intermediate.Count -ge 2 -and $drift.Count -eq 0) @(
                    "intermediate top=$($intermediate -join ',') drift frames=$($drift.Count) reference bottom=$($reference.Bottom)")
                Add-Result "详情 $step 每帧顶边保留柔和阴影" ($capture.HardTopY -eq -1) @("first hard edge y=$($capture.HardTopY)")
                $detailY = [int](($expandedTop + $reference.Top) / 2)
                $target = [VuNative]::RootAt(($reference.X + [int]($reference.Width / 2)), $detailY)
                $expected = if ($step -eq 'expand') { $PanelHandle } else { $back.Handle }
                Add-Result "详情 $step 原上方空白的命中窗口随卡片变化" ($target -eq $expected) @("y=$detailY root=$target expected=$expected")
            }
            if ($step -eq 'reverse') {
                $faded = @($capture.Alphas | Where-Object { $_ -lt .97 })
                Add-Result '关闭中再次点托盘，从可见画面反向打开' (
                    $faded.Count -gt 0 -and -not $capture.Bounds.Contains([System.Drawing.Rectangle]::Empty) -and
                    (Any (New-LogLines) 'reversed close'))
            }
            if ($step -eq 'close') { Add-Result '关闭终态露出桌面' $last.IsEmpty }
            if ($step -in 'snap-open', 'snap-close') {
                $opening = $step -eq 'snap-open'
                $first = $capture.Bounds[0]
                $intermediate = 0
                $changes = 0
                $wasHidden = $first.IsEmpty
                for ($i = 0; $i -lt $capture.Bounds.Count; $i++) {
                    $b = $capture.Bounds[$i]
                    if ($b.IsEmpty -ne $wasHidden) { $changes++; $wasHidden = $b.IsEmpty }
                    if ($b.IsEmpty -and $capture.Alphas[$i] -eq 0) { continue }
                    if ($b -ne $reference -or $capture.Alphas[$i] -lt .98) { $intermediate++ }
                }
                $transition = if ($opening) { 'show source=TrayMouse.*animations=False' } else { 'hide reason=.*animations=False' }
                $endpoints = if ($opening) { $first.IsEmpty -and $last -eq $reference } else { $first -eq $reference -and $last.IsEmpty }
                Add-Result "系统关闭动画时 $step 直接到终态" (
                    $endpoints -and $changes -eq 1 -and $intermediate -eq 0 -and (Any (New-LogLines) $transition)
                ) @("first=$first last=$last visibility changes=$changes intermediate frames=$intermediate")
            }
        } finally { $capture.Dispose() }
    }
    # Probe the clear strip inside the HWND beyond the 6 DIP shadow, plus the
    # space reserved for details. A dismissal alone cannot prove delivery.
    Set-ClientAnimations 1
    $points = @(
        [System.Drawing.Point]::new(($reference.Left - [int](8 * $Scale)), ($reference.Bottom - [int](60 * $Scale)))
        [System.Drawing.Point]::new(($reference.Left + [int](40 * $Scale)), ($reference.Top - [int](8 * $Scale)))
        [System.Drawing.Point]::new($reference.X + [int]($reference.Width / 2), [int](($hostRect.Top + $reference.Top) / 2))
    )
    foreach ($point in $points) {
        $under = [VuNative]::RootAt($point.X, $point.Y)
        $back.Tag = $null
        Click $point.X $point.Y
        Pump 150
        $baseline = $back.Tag
        Move-Cursor $IconX $IconY
        $capture = [PanelFrameSampler]::new($area, $reference, $Scale, $hostRect, $hidden)
        try {
            $capture.Tap($down, $up, $false, $pumpEvents)
            $settled = $capture.Bounds[$capture.Bounds.Count - 1] -eq $reference -and $capture.Alphas[$capture.Alphas.Count - 1] -ge .98
        } finally { $capture.Dispose() }
        $back.Tag = $null
        $shown = [VuNative]::IsWindowVisible($PanelHandle)
        $rgn = [VuNative+RECT]::new()
        $hasRegion = [VuNative]::GetWindowRgnBox($PanelHandle, [ref]$rgn) -gt 1
        $outline = [System.Drawing.Rectangle]::FromLTRB($wr[0] + $rgn.Left, $wr[1] + $rgn.Top, $wr[0] + $rgn.Right, $wr[1] + $rgn.Bottom)
        $hit = [VuNative]::HitAt($point.X, $point.Y)
        $cardTarget = [VuNative]::RootAt(($reference.Left + 40), ($reference.Top + 40))
        Click $point.X $point.Y
        $deadline = [DateTime]::UtcNow.AddSeconds(2)
        do { Pump 50 } while ([VuNative]::IsWindowVisible($PanelHandle) -and [DateTime]::UtcNow -lt $deadline)
        $stillShown = [VuNative]::IsWindowVisible($PanelHandle)
        $delivered = $settled -and $shown -and $cardTarget -eq $PanelHandle -and $under -eq $back.Handle -and $baseline -eq $point -and
            $hostRect.Contains($point) -and $hasRegion -and $outline.Contains($reference) -and -not $outline.Contains($point) -and
            $back.Tag -eq $point -and -not $stillShown
        Add-Result "面板余量 $point 的第一次点击到达下层窗口" $delivered @(
            "back=$($back.Handle) hiddenTarget=$under baseline=$baseline shownTarget=$hit cardTarget=$cardTarget panel=$PanelHandle region=$outline received=$($back.Tag) settled=$settled shown=$shown stillShown=$stillShown")
        if (-not $delivered) { Save-Screen "$Prefix-gutter-$($point.X)-$($point.Y).png" }
        if ($stillShown) { Click $IconX $IconY; Pump 1500 }
    }
} finally {
    $back.Dispose()
    $hidden.Dispose()
    Set-ClientAnimations $originalAnimations
}
