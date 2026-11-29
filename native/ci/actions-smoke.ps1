# Exercise the panel's device link and update buttons through UI Automation.
# Scene numbers match PanelSnapshotTests.swift. The backend is entirely in memory.
param([string]$AppDir, [string]$OutDir, [string]$Tag)
. "$PSScriptRoot/common.ps1"
$script:Exe = Join-Path $AppDir 'vibe-usage-app.exe'
$shots = Join-Path $OutDir "actions-$Tag"
$logDir = Join-Path $shots 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$rect = Join-Path $shots 'panel.rect'
$elements = Join-Path $shots 'uia.txt'
Use-Log (Join-Path $logDir 'shell.log')

function Open-Scene([string]$Scene) {
    Stop-App
    Remove-Item $rect -ErrorAction SilentlyContinue
    $p = Start-App @("--test-demo=$Scene", '--test-pin', "--test-log-dir=$logDir", "--test-rect-file=$rect")
    $end = [DateTime]::UtcNow.AddSeconds(20)
    while (-not (Test-Path $rect) -and [DateTime]::UtcNow -lt $end) { Pump 200 }
    if (-not (Test-Path $rect)) { throw "$Scene did not open" }
    Pump 700
    return $p
}
function Press([string]$Name) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/uia-invoke.ps1" -ProcessId $proc.Id -WindowName 'Vibe Usage' -Name $Name
    if ($LASTEXITCODE -ne 0) { throw "Cannot invoke $Name" }
    Pump 350
}
function Expect-Panel([string]$Scene, [string[]]$Names, [string[]]$Absent = @(), [string]$Disabled = '') {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/ui-elements.ps1" -ProcessId $proc.Id -OutFile $elements
    if ($LASTEXITCODE -ne 0) { throw 'Could not read panel controls' }
    $rows = @(Get-Content $elements -Encoding utf8 | ForEach-Object {
        $f = $_.Split([char]9)
        [pscustomobject]@{ Name = $f[1]; Type = $f[0]; Enabled = $f[6] }
    })
    foreach ($name in $Names) { if ($rows.Name -notcontains $name) { throw "$Scene missing $name" } }
    foreach ($name in $Absent) { if ($rows.Name -contains $name) { throw "$Scene still shows $name" } }
    if ($Disabled -and -not ($rows | Where-Object { $_.Name -eq $Disabled -and $_.Type -eq 'Button' -and $_.Enabled -eq 'False' })) {
        throw "$Scene did not disable $Disabled"
    }
    $n = Read-Numbers $rect
    if (-not $n -or -not (Save-Window $n[0] $n[1..4] (Join-Path $shots "$Scene.png"))) { throw "Cannot capture $Scene" }
    Write-Host "PASS $Scene"
}
function Get-ButtonRect([string]$Name) {
    foreach ($line in Get-Content $elements -Encoding utf8) {
        $f = $line.Split([char]9)
        if ($f[0] -eq 'Button' -and $f[1] -eq $Name) { return [int[]]($f[2..5]) }
    }
    throw "Missing button $Name"
}
try {
    $proc = Open-Scene '136j'
    Expect-Panel '136j' @('订阅配额', '近期消耗', '登录后可以看用量', '登录并链接数据', '退出 Vibe Usage') @('展开详情', '筛选')
    Press '登录并链接数据'
    Expect-Panel '136k-asking' @('等待浏览器确认…', '浏览器里显示的验证码和下面一样，再点确认。', '取消，重新开始')
    Press '取消，重新开始'
    Press '登录并链接数据'
    # Starting the second attempt releases the first attempt's old reply.
    Expect-Panel '136k' @('验证码 WDJB-MJHT', '取消，重新开始') @('验证码 OLD-CODE')
    Key 0x1B
    if (-not (Wait-LogLine 'hide reason=esc')) { throw 'Esc did not hide the panel' }
    Start-App @('--fake-backend', "--test-log-dir=$logDir") | Out-Null
    if (-not (Wait-LogLine 'show source=Relaunch')) { throw 'Second launch did not reopen the panel' }
    Pump 500
    Expect-Panel '136k-reopened' @('验证码 WDJB-MJHT', '取消，重新开始')
    Press '取消，重新开始'
    Press '登录并链接数据'
    Expect-Panel '136l' @('登录没成功', '验证码已过期，请重新登录。', '重新登录')
    Press '重新登录'
    Expect-Panel 'linked' @('展开详情', '筛选') @('重新登录')

    Move-Cursor 0 0
    $proc = Open-Scene '136b'
    Expect-Panel '136b' @('发现更新')
    $offerHeight = (Read-Numbers $rect)[4]
    $offerButton = Get-ButtonRect '发现更新'
    Press '发现更新'
    Expect-Panel 'update-failed' @('重试更新') @('发现更新', '更新失败：安装包校验失败')
    $failedHeight = (Read-Numbers $rect)[4]
    if ($failedHeight -ne $offerHeight) { throw "Panel height changed from $offerHeight to $failedHeight px" }
    $retryButton = Get-ButtonRect '重试更新'
    if (($retryButton -join ',') -ne ($offerButton -join ',')) { throw "Update button moved or resized: $offerButton -> $retryButton" }
    $beforeHover = [VuNative]::VisibleWindows($proc.Id)
    Move-Cursor ($retryButton[0] + $retryButton[2] / 2) ($retryButton[1] + $retryButton[3] / 2)
    if (-not (Wait-LogLine 'panel tooltip update')) { throw 'Retry button did not show its tooltip' }
    Pump 250
    # WinUI shows the tooltip in a separate top-level window after the hover.
    $popups = @([VuNative]::VisibleWindows($proc.Id) | Where-Object { $_ -notin $beforeHover })
    if ($popups.Count -ne 1) { throw "Expected one tooltip window after hover, found $($popups.Count)" }
    $n = Read-Numbers $rect
    if (-not (Save-Window $n[0] $n[1..4] (Join-Path $shots 'update-failed-tooltip.png') -Popup $popups[0])) {
        throw 'Cannot capture the panel and its update tooltip'
    }
    Press '重试更新'
    Expect-Panel 'update-busy' @('正在下载更新…') @('发现更新', '重试更新') '正在下载更新…'
}
finally { Stop-App }
