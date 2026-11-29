# Saves the settings window at original size (PrintWindow) for every state
# in src/VibeUsage.App/State/DemoSettings.cs: the whole window with its title
# bar, and the client area beside the Mac new-style render of the same state
# (vibe-usage-app SettingsRenderTests, 「modern-<id>.png」, when -MacDir has
# it) for the side-by-side comparison. One app start per state, on the
# in-memory fake backend: no network, no credentials, no user data.
# Runner only (see common.ps1).
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$Tag = '100',
    [string]$MacDir = '',
    [string]$Only = ''
)

. "$PSScriptRoot/common.ps1"
$script:Exe = Join-Path $AppDir 'vibe-usage-app.exe'
$shots = Join-Path $OutDir "settings-$Tag"
$client = Join-Path $shots 'client'
$compare = Join-Path $OutDir "settings-compare-$Tag"
$logDir = Join-Path $OutDir "logs-settings-$Tag"
New-Item -ItemType Directory -Force -Path $shots, $client, $compare, $logDir | Out-Null

Set-Resolution @('1920x1200', '1920x1080')
Set-DarkTheme
Write-Host "os: $([Environment]::OSVersion.VersionString)"

$source = Join-Path $PSScriptRoot '../src/VibeUsage.App/State/DemoSettings.cs'
$scenes = @(Select-String -Path $source -Encoding utf8 -Pattern '^\s*new\("([^"]+)", "([^"]+)", "([^"]+)"' | ForEach-Object {
    [pscustomobject]@{ Id = $_.Matches[0].Groups[1].Value; Title = $_.Matches[0].Groups[2].Value; Page = $_.Matches[0].Groups[3].Value }
})
if ($Only) { $wanted = $Only.Split(','); $scenes = @($scenes | Where-Object { $wanted -contains $_.Id }) }
Write-Host "$($scenes.Count) settings states"

# Left: the Mac render scaled to the Windows client width (the Mac draws 700 pt; the client is 700 DIP). Right: Windows.
function Compose([string]$MacFile, [string]$WinFile, [string]$OutFile, [string]$Title) {
    $win = [System.Drawing.Image]::FromFile($WinFile)
    $mac = [System.Drawing.Image]::FromFile($MacFile)
    try {
        $scale = $win.Width / 700.0
        $mw = $win.Width
        $mh = [int][Math]::Round($mac.Height * $win.Width / $mac.Width)
        $gap = [int](24 * $scale); $head = [int](30 * $scale)
        $bmp = New-Object System.Drawing.Bitmap ($mw + $gap + $win.Width), ($head + [Math]::Max($mh, $win.Height))
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.Clear([System.Drawing.Color]::FromArgb(255, 8, 9, 11))
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
        $font = New-Object System.Drawing.Font('Microsoft YaHei UI', [float](11 * $scale), [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
        $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 160, 166, 172))
        $g.DrawString("Mac 新版 · $Title", $font, $brush, [float](4 * $scale), [float](8 * $scale))
        $g.DrawString("Windows 原生 · $Tag%", $font, $brush, [float]($mw + $gap + 4 * $scale), [float](8 * $scale))
        $g.DrawImage($mac, 0, $head, $mw, $mh)
        $g.DrawImage($win, $mw + $gap, $head, $win.Width, $win.Height)
        $g.Dispose()
        $bmp.Save($OutFile, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        Write-Host "compared $OutFile"
    } finally {
        $win.Dispose(); $mac.Dispose()
    }
}

# On the full-window capture, the light plate is the first continuous band
# of ink columns. A blank gap separates it from the English and Chinese title.
function Test-CaptionAlignment([string]$File, [double]$Scale) {
    $bmp = [Drawing.Bitmap]::new($File)
    try {
        $top = @(10000, 10000); $bottom = @(-1, -1); $width = @(0, 0)
        $part = 0
        for ($x = [int](4 * $Scale); $x -lt 180 * $Scale; $x++) {
            $found = $false
            for ($y = [int](3 * $Scale); $y -lt 30 * $Scale; $y++) {
                if ($bmp.GetPixel($x, $y).G -le 128) { continue }
                $found = $true
                $top[$part] = [Math]::Min($top[$part], $y)
                $bottom[$part] = [Math]::Max($bottom[$part], $y)
            }
            if ($found) { $width[$part]++ }
            elseif ($width[0] -gt 0) { $part = 1 }
        }
        $delta = ($top[0] + $bottom[0] - $top[1] - $bottom[1]) / 2
        Write-Host "caption plate y=$($top[0])..$($bottom[0]) width=$($width[0]); title y=$($top[1])..$($bottom[1]) ink columns=$($width[1]); delta=$delta physical px at scale $Scale"
        return $width[0] -ge 10 * $Scale -and $width[0] -le 18 * $Scale -and $width[1] -gt 30 * $Scale -and [Math]::Abs($delta) -le 1
    } finally { $bmp.Dispose() }
}

$failed = 0
$manifest = New-Object System.Collections.Generic.List[object]
foreach ($s in $scenes) {
    Stop-App
    $rect = Join-Path $shots "$($s.Id).rect.txt"
    Remove-Item $rect -ErrorAction SilentlyContinue
    $proc = Start-App @("--test-settings=$($s.Id)", "--test-settings-rect-file=$rect", "--test-log-dir=$logDir")
    $end = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Path $rect) -and [DateTime]::UtcNow -lt $end) { Start-Sleep -Milliseconds 200 }
    # Layout, the icon decode, the CLI-free reads of the fake backend, the menu's entrance.
    Start-Sleep -Milliseconds 2500
    $n = Read-Numbers $rect
    if (-not $n) {
        Write-Host "::error::$($s.Id): the settings window did not open (no rect file)"
        $failed++
        continue
    }
    $file = "$($s.Id).png"
    $full = @([int]$n[5], [int]$n[6], [int]$n[7], [int]$n[8])
    $inside = @([int]$n[1], [int]$n[2], [int]$n[3], [int]$n[4])
    $ok = Save-Window $n[0] $full (Join-Path $shots $file)
    $ok = (Save-Window $n[0] $inside (Join-Path $client $file)) -and $ok
    if (-not $ok) { $failed++; continue }
    if ($s.Id -eq 'general' -and -not (Test-CaptionAlignment (Join-Path $shots $file) ($inside[2] / 700.0))) {
        Write-Host "::error::the settings caption needs a visible plate and title with centers within one physical pixel"
        $failed++
    }
    $mac = if ($MacDir) { Join-Path $MacDir "modern-$($s.Id).png" } else { '' }
    $compared = $false
    if ($mac -and (Test-Path $mac)) {
        Compose $mac (Join-Path $client $file) (Join-Path $compare $file) $s.Title
        $compared = $true
    } elseif ($s.Id -notmatch '^win-') {
        Write-Host "::warning::$($s.Id): no Mac render to compare with"
    }
    $manifest.Add([pscustomobject]@{ id = $s.Id; title = $s.Title; page = $s.Page; file = $file; width = $full[2]; height = $full[3]; clientWidth = $inside[2]; clientHeight = $inside[3]; compared = $compared })
    Remove-Item $rect -ErrorAction SilentlyContinue
}
Stop-App
$manifest | ConvertTo-Json | Set-Content (Join-Path $shots 'scenes.json') -Encoding utf8
Write-Host "saved $($manifest.Count) of $($scenes.Count); compared $(@($manifest | Where-Object { $_.compared }).Count)"
$logs = @('shell.old.log', 'shell.log') | ForEach-Object { Join-Path $logDir $_ } | Where-Object { Test-Path $_ }
if ($logs) {
    $lines = @($logs | ForEach-Object { Get-Content $_ -Encoding utf8 })
    $bad = @($lines | Where-Object { $_ -match 'unhandled|launch failed|backend start failed|backend: native|settings scene .*: unknown' })
    if ($bad) { $bad | ForEach-Object { Write-Host "::error::$_" }; $failed++ }
    $fake = @($lines | Where-Object { $_ -match 'backend: fake \(.*settings ' }).Count
    Write-Host "fake backend starts with a settings state: $fake"
    $rolled = $logs.Count -gt 1
    if ($fake -eq 0 -or (-not $rolled -and $fake -lt $manifest.Count)) { Write-Host "::error::only $fake of $($manifest.Count) states logged the fake backend"; $failed++ }
}
if ($failed -gt 0) { exit 1 }
