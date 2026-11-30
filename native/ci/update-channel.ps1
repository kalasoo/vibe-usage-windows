# Last round of chain.ps1, on its disposable runner with firewall auditing,
# local TLS, synthetic data and the published native app. No executable is served.
$updateBase = '/vibe-cafe/vibe-usage-windows/releases'
$internetSettings = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
$updateDir = New-DataDir 'update-channels' 'pause' @()
$prefs = Join-Path $updateDir 'roaming/update-preferences.json'
$uiDump = Join-Path $OutDir 'update-controls.txt'
New-Item -ItemType Directory -Force $updateFeed | Out-Null
Install-App
# This file was created by chain.ps1 solely to exercise the linked rounds.
Remove-Item (Join-Path $cfgDir 'config.json')

function Write-UpdateManifest([string]$Feed, [string]$Version) {
    @{ version = $Version; url = "https://github.com$updateBase/download/fixture/$Feed.exe"; sha256 = '0' * 64 } |
        ConvertTo-Json | Set-Content (Join-Path $updateFeed "$Feed.json") -Encoding utf8NoBOM
    Set-Content (Join-Path $updateFeed "$Feed.exe") 'synthetic bytes, intentionally wrong digest'
}
function Read-UpdateControls([string]$Window = 'Vibe Usage 设置') {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/ui-elements.ps1" -ProcessId $app.Id -WindowName $Window -OutFile $uiDump
    if ($LASTEXITCODE) { throw "Cannot inspect $Window" }
    return @(Get-Content $uiDump -Encoding utf8)
}
function Wait-UpdateControl([string]$Pattern, [string]$Window = 'Vibe Usage 设置') {
    $deadline = (Get-Date).AddSeconds(25)
    do {
        $controls = Read-UpdateControls $Window
        if ($controls -match $Pattern) { return }
        Pump 150
    } while ((Get-Date) -lt $deadline)
    throw "Missing $Pattern in $Window after 25 s: $controls"
}
function Press-UpdateControl([string]$Name) {
    if ((Invoke-Settings $Name) -notin 'selected','invoked','toggled') { throw "Cannot operate $Name" }
}
function Wait-InstallAction([string]$Version) {
    $name = [regex]::Escape("安装更新 $Version")
    Wait-UpdateControl "^Button\t$name\t(?:[^\t]+\t){4}True\t"
}
function Get-UpdateRequests([datetime]$From) {
    return @(Read-Jsonl $httpsLog $From | Where-Object { $_.sni -in 'github.com',$assetHost })
}
function Check-UpdateRoute([string]$Feed, [string]$Version, [bool]$ProxyOrigin, [bool]$ProxyAsset) {
    $from = Get-Date
    Press-UpdateControl '检查更新…'
    Wait-InstallAction $Version
    Press-UpdateControl "安装更新 $Version"
    Wait-UpdateControl '更新失败：安装包校验失败'
    $rows = @(Get-UpdateRequests $from)
    $expected = @("$updateBase/latest/download/$Feed.json", "/$Feed.json", "$updateBase/download/fixture/$Feed.exe", "/$Feed.exe")
    $tunnels = @(Read-Jsonl $proxyLog $from | Where-Object { $_.host -in 'github.com',$assetHost -and $_.pid -eq $app.Id })
    $via = @($ProxyOrigin, $ProxyAsset, $ProxyOrigin, $ProxyAsset)
    $proxied = @()
    $ok = $rows.Count -eq 4
    for ($i = 0; $i -lt 4 -and $ok; $i++) {
        $r = $rows[$i]
        $site = if ($i % 2) { $assetHost } else { 'github.com' }
        $sender = if ($via[$i]) { $proxied += $site; $proxy.Id } else { $app.Id }
        $ok = $r.path -ceq $expected[$i] -and $r.sni -eq $site -and $r.method -eq 'GET' -and
            $r.pid -eq $sender -and !$r.authorization -and !$r.account -and !$r.cookie
    }
    $ok = $ok -and (($tunnels.host -join ',') -eq ($proxied -join ','))
    Show-Rows "update $route $Feed" $rows
    Add-Result "更新 $route / $Feed 两次跳转逐跳目标、次数、路由和匿名头" $ok
}
function Open-UpdateSettings {
    Wait-UpdateControl 'Vibe Usage' 'Vibe Usage'
    Invoke-TrayMenu 3
    Wait-UpdateControl '^RadioButton\s+关于\s'
    Press-UpdateControl '关于'
    Wait-UpdateControl '^Button\s+检查更新…\s'
}

Write-UpdateManifest latest '99.8.1'
Write-UpdateManifest preview '99.8.2'
Set-SystemProxy $true
$argsUpdate = @('--test-pin', "--test-data-dir=$updateDir", "--test-log-dir=$OutDir/logs-update")
$roundStart = Get-Date
try {
    $app = Start-App $argsUpdate
    Wait-UpdateControl '^Button\s+发现更新\s' 'Vibe Usage'
    Open-UpdateSettings
    Wait-InstallAction '99.8.1'
    Press-UpdateControl '自动检查更新'
    Press-UpdateControl '预览版'
    Wait-UpdateControl '同时接收公测版和正式版。'
    $saved = Get-Content $prefs -Raw | ConvertFrom-Json
    $startup = @(Get-UpdateRequests $roundStart)
    Add-Result '稳定启动只取一份清单，打开关于、关后台、切预览没有请求' (
        $startup.Count -eq 2 -and $startup[0].path -eq "$updateBase/latest/download/latest.json" -and
        $startup[1].path -eq '/latest.json' -and $saved.updateChannel -eq 'preview' -and $saved.autoCheckUpdates -eq $false)
    # Bring back the actual panel and prove it is populated before testing absence.
    Start-App $argsUpdate | Out-Null
    Wait-UpdateControl 'Vibe Usage' 'Vibe Usage'
    Add-Result '切换后设置和面板都撤掉安装入口' (
        -not ((Read-UpdateControls) -match '^Button\s+安装更新') -and
        -not ((Read-UpdateControls 'Vibe Usage') -match '^Button\s+发现更新\s'))

    # A delayed preview response crosses two switches, including back to the original channel.
    $hold = Join-Path $updateFeed 'hold-preview.json'
    New-Item -ItemType File $hold | Out-Null
    $from = Get-Date
    Press-UpdateControl '检查更新…'
    $deadline = (Get-Date).AddSeconds(10)
    while (-not (@(Get-UpdateRequests $from) | Where-Object path -eq '/preview.json')) {
        if ((Get-Date) -gt $deadline) { throw 'Preview request did not reach held asset' }
        Pump 100
    }
    Press-UpdateControl '稳定版'
    Wait-UpdateControl '保留当前版本，等更新的正式版。'
    Press-UpdateControl '预览版'
    Remove-Item $hold
    Pump 700
    Add-Result '旧预览响应晚到后两个安装入口仍为空' (
        -not ((Read-UpdateControls) -match '^Button\s+安装更新') -and
        -not ((Read-UpdateControls 'Vibe Usage') -match '^Button\s+发现更新\s'))
    Remove-Item (Join-Path $updateFeed 'preview.json')
    $from = Get-Date
    Press-UpdateControl '检查更新…'
    Wait-UpdateControl '预览更新清单暂不可用，请稍后重试'
    $missing = @(Get-UpdateRequests $from)
    Add-Result '预览 404 显示可重试，保持预览，只取预览清单' (
        $missing.Count -eq 2 -and $missing[1].path -eq '/preview.json')
    Write-UpdateManifest preview '99.8.2'
    Press-UpdateControl '检查更新…'
    Wait-InstallAction '99.8.2'
    $holdDownload = Join-Path $updateFeed 'hold-preview.exe'
    New-Item -ItemType File $holdDownload | Out-Null
    Press-UpdateControl '安装更新 99.8.2'
    Wait-UpdateControl '^RadioButton\s+稳定版\s+.*\sFalse\s'
    $downloading = Read-UpdateControls
    Add-Result '预览下载期间两档均不可操作' (
        @($downloading -match '^RadioButton\t(稳定版|预览版)\t[^\t]+\t[^\t]+\t[^\t]+\t[^\t]+\tFalse\t').Count -eq 2)
    Remove-Item $holdDownload
    Wait-UpdateControl '更新失败：安装包校验失败'

    foreach ($route in 'manual','pac','bypass','offline','environment') {
        $origin = $true
        $asset = $true
        switch ($route) {
            'pac' {
                Set-SystemProxy $false
                Set-ItemProperty $internetSettings -Name AutoConfigURL -Value 'http://127.0.0.1:18080/update.pac'
                $asset = $false
            }
            'bypass' {
                Set-SystemProxy $true
                Set-ItemProperty $internetSettings -Name ProxyOverride -Value 'github.com'
                $origin = $false
            }
            'environment' {
                Stop-App
                Set-SystemProxy $false
                $from = Get-Date
                $app = Start-Process -FilePath $script:Exe -ArgumentList $argsUpdate -PassThru -Environment @{
                    HTTPS_PROXY = "http://127.0.0.1:$ProxyPort"
                }
                Open-UpdateSettings
                Add-Result '关闭自动检查后重启和打开关于零请求' (@(Get-UpdateRequests $from).Count -eq 0)
            }
        }
        foreach ($choice in @(@('预览版','preview','99.8.2'), @('稳定版','latest','99.8.1'))) {
            Press-UpdateControl $choice[0]
            if ($route -eq 'offline') {
                Set-SystemProxy $true
                Press-UpdateControl '检查更新…'
                Wait-InstallAction $choice[2]
                Set-ItemProperty $internetSettings -Name ProxyServer -Value '127.0.0.1:1'
                $from = Get-Date
                Press-UpdateControl "安装更新 $($choice[2])"
                Wait-UpdateControl '更新失败：下载失败'
                Press-UpdateControl '检查更新…'
                Wait-UpdateControl '检查失败'
                Add-Result "失效代理 / $($choice[1]) 安装和检查均未直连或跨通道回退" (@(Get-UpdateRequests $from).Count -eq 0)
            } else {
                Check-UpdateRoute $choice[1] $choice[2] $origin $asset
            }
        }
    }
    Add-Result '更新验收整轮防火墙审计无外连' (@(Get-DirectConnections $roundStart).Count -eq 0)
} finally {
    Stop-App
}
