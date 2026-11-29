# Animated counterpart to panel-opening.ps1. Coordinates below come from
# desktop pixels; the rect file only supplies the settled reference and click.
param([int[]]$Rect, [double]$Scale, [int]$IconX, [int]$IconY, [string]$Prefix)

$workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$reference = [System.Drawing.Rectangle]::new($Rect[0], $Rect[1], $Rect[2], $Rect[3])
$area = [System.Drawing.Rectangle]::FromLTRB([Math]::Max($workArea.Left, $reference.Left - 16), $workArea.Top,
    $workArea.Right, $workArea.Bottom)
$back = [System.Windows.Forms.Form]::new()
$back.FormBorderStyle = 'None'
$back.StartPosition = 'Manual'
$back.ShowInTaskbar = $false
$back.Bounds = $area
$back.BackColor = [System.Drawing.Color]::RoyalBlue
$down = [Action]{ [VuNative]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero) }
$up = [Action]{ [VuNative]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero) }
$originalAnimations = 0
$restore = $false
try {
    if (-not [VuNative]::GetSystemParameter(0x1042, 0, [ref]$originalAnimations, 0)) { throw 'Cannot read animation setting' }
    if ($originalAnimations -eq 0) {
        $restore = [VuNative]::SetSystemParameter(0x1043, 0, [IntPtr]1, 2)
        if (-not $restore) { throw 'Cannot enable client animations' }
    }
    $back.Show()
    Pump 300
    $expandedTop = 0
    foreach ($step in 'open', 'expand', 'collapse', 'reverse', 'close') {
        if ($step -in 'expand', 'collapse') {
            Move-Cursor ($reference.X + [int](48 * $Scale)) ($reference.Bottom - [int](19 * $Scale))
        } else { Move-Cursor $IconX $IconY }
        $capture = [PanelFrameSampler]::new($area, $reference, $Scale)
        try {
            $capture.Tap($down, $up, ($step -eq 'reverse'))
            $last = $capture.Bounds[$capture.Bounds.Count - 1]
            $capture.Save("$Prefix-$step")
            Add-Result "动画 $step 采样期间无大面积白色、浅底或空黑框" (
                -not $capture.WhiteFrame -and -not $capture.BlackFrame -and $capture.PeakLuma -lt 110) @(
                "$($capture.Bounds.Count) samples, peak mean luma=$($capture.PeakLuma), last=$last")
            if ($step -in 'open', 'collapse', 'reverse') {
                $atReference = [Math]::Abs($last.Left - $reference.Left) -le 2 -and
                    [Math]::Abs($last.Top - $reference.Top) -le 2 -and
                    [Math]::Abs($last.Right - $reference.Right) -le 2 -and
                    [Math]::Abs($last.Bottom - $reference.Bottom) -le 2
                Add-Result "动画 $step 最后回到托盘面板原位" $atReference
            }
            if ($step -eq 'open') {
                Add-Result '可见终态距任务栏 6 DIP、距右边 8 DIP' (
                    [Math]::Abs($workArea.Bottom - $last.Bottom - [Math]::Round(6 * $Scale)) -le 2 -and
                    [Math]::Abs($workArea.Right - $last.Right - [Math]::Round(8 * $Scale)) -le 2)
                Add-Result '动画首张可见采样含标题及两张卡片文字' (
                    $capture.FirstHasInk(12, 34) -and $capture.FirstHasInk(128, 174) -and $capture.FirstHasInk(346, 391)) @(
                    "mouse-up to first detectable frame=$($capture.FirstVisibleMs - $capture.MouseUpMs) ms")
            }
            if ($step -in 'open', 'close') {
                $partial = @($capture.Alphas | Where-Object { $_ -gt .02 -and $_ -lt .97 } | Sort-Object -Unique)
                $scaled = @($capture.Bounds | Where-Object { -not $_.IsEmpty -and $_.Width -lt $reference.Width - 2 })
                Add-Result "动画 $step 有多帧透明度变化及缩放" ($partial.Count -ge 2 -and $scaled.Count -gt 0)
            }
            if ($step -eq 'expand') {
                $expandedTop = $last.Top
                Add-Result '展开终态向上长高' (-not $last.IsEmpty -and $expandedTop -lt $reference.Top - 3)
            }
            if ($step -in 'expand', 'collapse') {
                $intermediate = @($capture.Bounds | Where-Object { $_.Top -gt $expandedTop + 1 -and $_.Top -lt $reference.Top - 1 } |
                    ForEach-Object { $_.Top } | Sort-Object -Unique)
                $drift = @($capture.Bounds | Where-Object { $_.IsEmpty -or [Math]::Abs($_.Bottom - $reference.Bottom) -gt 2 })
                Add-Result "详情 $step 经过多个中间高度，每帧底边固定" ($intermediate.Count -ge 2 -and $drift.Count -eq 0)
            }
            if ($step -eq 'reverse') {
                $faded = @($capture.Alphas | Where-Object { $_ -lt .97 })
                Add-Result '关闭中再次点托盘，从可见画面反向打开' (
                    $faded.Count -gt 0 -and -not $capture.Bounds.Contains([System.Drawing.Rectangle]::Empty) -and
                    (Any (New-LogLines) 'reversed close'))
            }
            if ($step -eq 'close') { Add-Result '关闭终态露出桌面' $last.IsEmpty }
        } finally { $capture.Dispose() }
    }
} finally {
    if ($restore) { [VuNative]::SetSystemParameter(0x1043, 0, [IntPtr]::Zero, 2) | Out-Null }
    $back.Dispose()
}
