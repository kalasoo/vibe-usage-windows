# Opens the published app on the Actions runner with the fake backend's
# sample data and saves the panel at original size with PrintWindow, one
# image per state, for side-by-side comparison with the Mac new panel.
# Runner only (see common.ps1).
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$Tag = '100',
    [switch]$ClassicOnly
)

. "$PSScriptRoot/common.ps1"
$script:Exe = Join-Path $AppDir 'vibe-usage-app.exe'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$logDir = Join-Path $OutDir "logs-screenshot-$Tag"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

# Tall enough for more of the expanded panel when the runner allows it.
if (!$ClassicOnly) { Set-Resolution @('1920x1200', '1920x1080') }
Set-DarkTheme
Write-Host "os: $([Environment]::OSVersion.VersionString)"

$failed = 0
function Test-DismissButton([string]$Png, [int[]]$Visible, [int]$ProcessId) {
    $elements = [IO.Path]::ChangeExtension($Png, 'uia.txt')
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/ui-elements.ps1" -ProcessId $ProcessId -OutFile $elements
    if ($LASTEXITCODE -ne 0) { throw 'Could not read panel controls' }
    $settings = Get-ButtonRect $elements '设置'
    $button = Get-ButtonRect $elements '收起面板'
    $scale = $Visible[2] / 520.0
    if ($button[0] -le $settings[0] + $settings[2] -or
        $button[2] -lt 32 * $scale -or $button[3] -lt 32 * $scale) {
        throw "Dismiss target overlaps settings or is smaller than 32 DIP: $button"
    }
    # Look inside the hit target in the saved panel image: UIA alone would also find a blank button.
    $bmp = [Drawing.Bitmap]::new($Png)
    try {
        $cx = [int]($button[0] - $Visible[0] + $button[2] / 2)
        $cy = [int]($button[1] - $Visible[1] + $button[3] / 2)
        $radius = [int](7 * $scale)
        $ink = 0
        for ($y = $cy - $radius; $y -le $cy + $radius; $y++) {
            for ($x = $cx - $radius; $x -le $cx + $radius; $x++) {
                if ($bmp.GetPixel($x, $y).R -gt 80) { $ink++ }
            }
        }
        if ($ink -lt 5) { throw 'Dismiss glyph is missing from the panel screenshot' }
    } finally { $bmp.Dispose() }
}

# The 9 DIP disk has a dark check inside it. Count its antialiased green
# pixels in the 12 DIP icon slot, centered about 16 DIP above the bottom.
function Test-ClassicSyncDot([string]$Png, [double]$Scale) {
    $bmp = [Drawing.Bitmap]::new($Png)
    try {
        $green = 0
        for ($y = $bmp.Height - [int](23 * $Scale); $y -lt $bmp.Height - [int](9 * $Scale); $y++) {
            for ($x = [int](16 * $Scale); $x -lt 28 * $Scale; $x++) {
                $p = $bmp.GetPixel($x, $y)
                # #33CC80 blended with the dark footer still has G > B > R.
                if ($p.G - $p.B -ge 30 -and $p.B - $p.R -ge 25) { $green++ }
            }
        }
        $minimum = 40 * $Scale * $Scale
        if ($green -lt $minimum) { throw "Missing solid green sync dot in $Png ($green green pixels, expected at least $minimum)" }
    } finally { $bmp.Dispose() }
}

function Invoke-Case([string]$Name, [string[]]$Extra) {
    Stop-App
    $rect = Join-Path $OutDir "$Tag-$Name.rect.txt"
    Remove-Item $rect -ErrorAction SilentlyContinue
    $appArgs = @('--fake-backend', '--test-pin', "--test-rect-file=$rect", "--test-log-dir=$logDir") + $Extra
    $proc = Start-App $appArgs
    Start-Sleep -Seconds 8
    if ($proc.HasExited) { Write-Host "::warning::${Name}: app exited early, code $($proc.ExitCode)" }
    $n = Read-Numbers $rect
    if (-not $n) {
        Write-Host "::error::${Name}: the panel did not open (no rect file)"
        $script:failed++
    } else {
        $visible = @([int]$n[1], [int]$n[2], [int]$n[3], [int]$n[4])
        Write-Host "${Name}: panel visible rect $($visible -join ' ')"
        $png = Join-Path $OutDir "$Tag-$Name.png"
        if (Save-Window $n[0] $visible $png) {
            try {
                if ($Name -like 'classic*') {
                    if ([Math]::Abs($visible[2] - 520 * [int]$Tag / 100) -gt 1) { throw "Unexpected DPI in $png" }
                    $elements = [IO.Path]::ChangeExtension($png, 'uia.txt')
                    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/ui-elements.ps1" -ProcessId $proc.Id -OutFile $elements
                    $expected = if ($Name -eq 'classic-end') { '项目分布' } else { '预估费用' }
                    if ($LASTEXITCODE -ne 0) { throw "Could not read classic panel controls" }
                    $controls = Get-Content -Encoding utf8 -LiteralPath $elements
                    $inView = $controls | Where-Object {
                        $fields = $_ -split "`t"
                        $fields[1] -like "*$expected*" -and [int]$fields[3] -ge $visible[1] -and
                            ([int]$fields[3] + [int]$fields[5]) -le ($visible[1] + $visible[3])
                    }
                    if (!$inView) { throw "Missing visible $expected in $png" }
                    $scale = [int]$Tag / 100.0
                    Test-ClassicSyncDot $png $scale
                    if ($Name -eq 'classic-end') {
                        # This legend value sizes to its text: six 0.6 em advances at 11 DIP.
                        $mono = $controls | Where-Object {
                            $f = $_ -split "`t"
                            $f[0] -eq 'Text' -and $f[1] -eq '577.0K' -and
                                [Math]::Abs([int]$f[4] / $scale - 39.6) -le 3
                        }
                        if (!$mono) { throw "Expected a monospace 577.0K legend value in $png" }
                    }
                } else { Test-DismissButton $png $visible $proc.Id }
            }
            catch { Write-Host "::error::${Name}: $_"; $script:failed++ }
        } else { $script:failed++ }
        # The same area from the screen, in case PrintWindow and the composed screen ever differ.
        $full = Join-Path $OutDir "$Tag-$Name-screen-full.png"
        Save-Screen $full
    }
    Stop-App
}

# The Mac new panel's states (dark only, like the Mac panel).
if (!$ClassicOnly) {
    Invoke-Case '1-collapsed' @()
    Invoke-Case '2-expanded' @('--test-expand')
    Invoke-Case '3-expanded-end' @('--test-expand', '--test-scroll-end')
    Invoke-Case '4-single' @('--test-demo=single')
}
Invoke-Case 'classic' @('--test-demo=classic')
Invoke-Case 'classic-end' @('--test-demo=classic', '--test-scroll-end')

$log = Join-Path $logDir 'shell.log'
if (Test-Path $log) {
    Write-Host '----- shell.log -----'
    Get-Content $log -Encoding utf8 | ForEach-Object { Write-Host $_ }
}
if ($failed -gt 0) { exit 1 }
