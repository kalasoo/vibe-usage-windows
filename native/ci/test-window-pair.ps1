# Regression test for the panel and tooltip capture. Run on a Windows Actions runner.
. "$PSScriptRoot/common.ps1"

$shot = Join-Path ([System.IO.Path]::GetTempPath()) ("window-pair-" + [Guid]::NewGuid() + ".png")
function Show-TestWindow([int]$X, [int]$Y, [int]$Width, [int]$Height, [System.Drawing.Color]$Color) {
    $form = New-Object System.Windows.Forms.Form
    $form.FormBorderStyle = 'None'
    $form.StartPosition = 'Manual'
    $form.Bounds = [System.Drawing.Rectangle]::new($X, $Y, $Width, $Height)
    $form.BackColor = $Color
    $form.ShowInTaskbar = $false
    $form.Show()
    return $form
}

$panel = Show-TestWindow 32 48 80 60 Red
$tip = Show-TestWindow 96 92 48 32 Blue
try {
    Pump 150
    if (-not (Save-Window $panel.Handle.ToInt64() @(32, 48, 80, 60) $shot -Popup $tip.Handle.ToInt64())) {
        throw 'Window pair capture failed'
    }
    $image = [System.Drawing.Bitmap]::new($shot)
    try {
        if ($image.Width -ne 120 -or $image.Height -ne 84) { throw 'Expected the padded union of both windows' }
        if ($image.GetPixel(10, 10).ToArgb() -ne [System.Drawing.Color]::Red.ToArgb()) { throw 'Panel pixels are missing' }
        if ($image.GetPixel(80, 55).ToArgb() -ne [System.Drawing.Color]::Blue.ToArgb()) { throw 'Tooltip must overlay the panel' }
        if ($image.GetPixel(95, 65).ToArgb() -ne [System.Drawing.Color]::Blue.ToArgb()) { throw 'Tooltip pixels outside the panel are missing' }
        if ($image.GetPixel(0, 0).A -ne 0 -or $image.GetPixel(110, 20).A -ne 0) { throw 'Margin and gap must be transparent' }
        Write-Host 'PASS padded window union, popup overlap, and transparent gaps'
    } finally { $image.Dispose() }
} finally {
    $tip.Dispose()
    $panel.Dispose()
    Remove-Item $shot -ErrorAction SilentlyContinue
}
