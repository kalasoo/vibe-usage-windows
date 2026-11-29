# Dot-sourced by scenarios.ps1 on a disposable Actions VM (one route per VM).
# The old clients and their 600 s / 60 s production timeouts are unmodified.
$packages = Split-Path $Installers
$fixture = 'C:\vu\feed'
$repoCi = Join-Path $PSScriptRoot '..\..\ci'
$manifestPath = '/vibe-cafe/vibe-usage-windows/releases/latest/download/latest.json'
New-Item -ItemType Directory -Path $fixture | Out-Null

function Wait-UiButton([int]$AppId, [string]$Window, [string]$Name, [switch]$Read) {
    $deadline = (Get-Date).AddSeconds(60)
    $argsForUi = @('-NoProfile', '-File', "$repoCi/uia-invoke.ps1", '-ProcessId', $AppId, '-WindowName', $Window, '-Name', $Name)
    if ($Read) { $argsForUi += '-ReadButtonPrefix' }
    do {
        $reply = & powershell.exe @argsForUi
        if ($LASTEXITCODE -eq 0) { Write-Host "UI: $reply"; return }
        Start-Sleep -Seconds 1
    } while ((Get-Date) -lt $deadline)
    throw "UI control '$Name' unavailable in '$Window'"
}

function Wait-InstalledApp($Meta, [int]$Timeout = 120) {
    $deadline = (Get-Date).AddSeconds($Timeout)
    do {
        $registered = (Get-ItemProperty "$UninstRoot\Vibe Usage").DisplayVersion
        if ($registered -eq $Meta.version) {
            $p = Wait-ProcAt $RelExe 30
            if ($p -and (Get-FileHash $RelExe).Hash -eq $Meta.exeSha256) {
                if ($Meta.files) {
                    $line = Wait-BackendLine 0 $p.ProcessId
                    Add-Result "真实原生后端已加载，报告版本 $($Meta.version)" ("$line".Contains("version=$($Meta.version) "))
                } else {
                    Add-Result "Tauri 主程序版本资源为 $($Meta.version)" ((Get-Item $RelExe).VersionInfo.ProductVersion -eq $Meta.version)
                }
                return $p.ProcessId
            }
        }
        Start-Sleep -Seconds 1
    } while ((Get-Date) -lt $deadline)
    throw "Expected $($Meta.version) registered and its built executable running at $RelExe"
}

function Start-Feed([string]$Asset, $Meta, [int]$Seconds) {
    $p = Start-Process python -ArgumentList @("$PSScriptRoot/update_feed.py", $Asset, $Meta.version, $Seconds,
        "$fixture/test.crt", "$fixture/test.key") -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput "$OutDir/feed-$($Meta.version).log" -RedirectStandardError "$OutDir/requests-$($Meta.version).log"
    $deadline = (Get-Date).AddSeconds(20)
    do {
        if ($p.HasExited) { throw "test feed exited: $($p.ExitCode)" }
        try {
            $m = Invoke-RestMethod -NoProxy "https://localhost:18443$manifestPath"
            if ($m.version -eq $Meta.version -and $m.sha256 -eq $Meta.installerSha256) { return $p }
        } catch { } # The socket may not be listening yet.
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit() }
    throw 'test feed not ready or its manifest does not match the candidate'
}

function Start-UpdatingApp {
    # Only this process tree uses the test proxy. The runner and gh keep their normal route.
    $child = @{ HTTP_PROXY = 'http://127.0.0.1:18888'; HTTPS_PROXY = 'http://127.0.0.1:18888';
        NO_PROXY = '127.0.0.1,localhost'; WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--force-renderer-accessibility' }
    return Start-Process $RelExe -Environment $child -PassThru
}

$feed = $null
$proxy = $null
$cert = $null
try {
    $slow = $Scenario.StartsWith('slow-')
    if ($slow) {
        $old = $Scenario.Substring(5)
        Install-Tauri $old
    } else {
        $r = Invoke-Setup $Setup '/S'
        if ($r.Code) { throw "initial native install exited $($r.Code)" }
        Assert-Installed '回退前' 'Vibe Usage' $Version
    }
    Remove-Item Env:GH_TOKEN -ErrorAction SilentlyContinue
    Set-FakeUserData -Approved disabled
    $before = Get-UserData

    # A one-day end-entity certificate for the private feed (no signing CA).
    # No hosts-file or system-proxy change. The proxy has no external upstream.
    $env:MSYS_NO_PATHCONV = '1'
    & openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=github.com' `
        -addext 'subjectAltName=DNS:github.com,DNS:localhost' -addext 'basicConstraints=critical,CA:FALSE' `
        -addext 'extendedKeyUsage=serverAuth' -keyout "$fixture/test.key" -out "$fixture/test.crt" 2>$null
    if ($LASTEXITCODE) { throw 'test leaf creation failed' }
    $cert = Import-Certificate -FilePath "$fixture/test.crt" -CertStoreLocation Cert:\CurrentUser\Root
    $proxyLog = "$OutDir/proxy.jsonl"
    $proxy = Start-Process python -ArgumentList @("$repoCi/logging_proxy.py", '--port', '18888', '--log', $proxyLog,
        '--tunnel', 'github.com=18443') -PassThru -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(15)
    while (-not (Test-Path $proxyLog)) {
        if ($proxy.HasExited -or (Get-Date) -gt $deadline) { throw 'test proxy not ready' }
        Start-Sleep -Milliseconds 250
    }

    if ($slow) {
        $feed = Start-Feed $Setup $Expected 620
        $app = Start-UpdatingApp
        $mark = Get-LogMark 'Vibe Usage'
        $timer = [Diagnostics.Stopwatch]::StartNew()
        Wait-UiButton $app.Id 'Vibe Usage' '发现更新'
        if ($old -eq '0.7.10') {
            Start-Sleep -Seconds 580
            Wait-UiButton $app.Id 'Vibe Usage' '更新失败：下载失败' -Read
            $reg = (Get-ItemProperty "$UninstRoot\Vibe Usage").DisplayVersion
            $partialExe = Join-Path $env:TEMP "VibeUsage-$Version-Setup.exe"
            Add-Result "0.7.10 下载失败，仍运行旧版本 ($reg)，没有启动安装" `
                (-not $app.HasExited -and $reg -eq $old -and -not (Test-Path $partialExe) -and (Get-LogMark 'Vibe Usage') -eq $mark)
            # Same candidate, same 620-second transfer, this time outside the app.
            $manual = "$fixture/manual-setup.exe"
            Invoke-WebRequest -NoProxy 'https://localhost:18443/candidate.exe' -OutFile $manual -TimeoutSec 750
            if ((Get-FileHash $manual).Hash -ne $Expected.installerSha256) { throw 'manual download hash mismatch' }
            $r = Invoke-Setup $manual
            Add-Result '手动下载后无参数运行，接管覆盖安装' ($r.Code -eq 0 -and (Any $r.Log 'update 1, relaunch 1, takeover 1'))
        } else {
            $first = 0
            $growing = $false
            $deadline = (Get-Date).AddSeconds(45)
            do {
                $part = Get-ChildItem $env:TEMP -Filter 'VibeUsage-??????.part' -File | Select-Object -First 1
                if ($part -and $part.Length -gt 0) {
                    if ($first -and $part.Length -gt $first) { $growing = $true; break }
                    $first = $part.Length
                }
                Start-Sleep -Seconds 2
            } while ((Get-Date) -lt $deadline)
            Add-Result "0.7.11 下载期间临时文件从 $first 增至 $($part.Length) 字节" $growing
        }
        $newId = Wait-InstalledApp $Expected 710
        $transfers = @(Get-Content "$OutDir/feed-$Version.log" | ForEach-Object { $_ | ConvertFrom-Json })
        # The HTTPS server measures each request from first byte to disconnect/completion.
        $size = (Get-Item $Setup).Length
        $complete = @($transfers | Where-Object { $_.sent -eq $size -and $_.seconds -gt 600 })
        Add-Result '同一限速下载完整传输超过 600 秒' ($complete.Count -eq 1)
        if ($old -eq '0.7.10') {
            $cut = @($transfers | Where-Object { $_.sent -gt 0 -and $_.sent -lt $size -and $_.seconds -ge 595 -and $_.seconds -lt 620 })
            Add-Result '0.7.10 在约 600 秒连接中止，未收完整包' ($cut.Count -eq 1)
        } else {
            Add-Result '0.7.11 超过 600 秒后从 App 内启动原生安装包' ($timer.Elapsed.TotalSeconds -gt 600 -and
                (Any (Read-NewLog 'Vibe Usage' $mark) 'update 1, relaunch 1, takeover 0'))
        }
        Assert-Installed "从 $old 升级，原生进程 $newId" 'Vibe Usage' $Version
        Assert-UserData $before "从 $old 升级"
    } else {
        $folder = Join-Path $packages 'rehearse-fallback'
        $fallback = Get-Content "$folder/expected.json" -Raw | ConvertFrom-Json
        $asset = Join-Path $folder $fallback.release
        if ((Get-FileHash $asset).Hash -ne $fallback.installerSha256) { throw 'fallback artifact hash mismatch' }
        $keep = 'installer-ci-unlisted.txt'
        $Marker | Set-Content (Join-Path $Rel $keep)
        if ($Scenario -eq 'fallback-in-app') {
            $feed = Start-Feed $asset $fallback 0
            $app = Start-UpdatingApp
            Wait-UiButton $app.Id 'Vibe Usage' '设置'
            Wait-UiButton $app.Id 'Vibe Usage 设置' '关于'
            Wait-UiButton $app.Id 'Vibe Usage 设置' '检查更新…'
            Wait-UiButton $app.Id 'Vibe Usage 设置' "安装更新 $($fallback.version)"
        } else {
            Add-Result '原生版仍安装着，未启动 App 即可双击回退' (-not (Get-ProcsAt $RelExe).Count)
            $r = Invoke-Setup $asset
            if ($r.Code) { throw "no-argument fallback exited $($r.Code)" }
        }
        # No-argument Tauri NSIS starts a second installer and exits immediately.
        # Wait for its registration, cleanup and restarted Tauri executable.
        $fallbackId = Wait-InstalledApp $fallback
        $wanted = @('cli-bootstrap.mjs', 'node\node.exe', 'THIRD_PARTY_NOTICES.md', 'vibe-usage-app.exe', 'uninstall.exe', $keep)
        $diff = @(Compare-Object $wanted (Get-RelFiles $Rel))
        Add-Result "回退版 $($fallback.version) 已重开 ($fallbackId)，原生专属文件和清单已清理" ($diff.Count -eq 0)
        Add-Result '回退保留安装目录中未列入清单的文件' ((Get-Content (Join-Path $Rel $keep)) -eq $Marker)
        Assert-UserData $before '回退后'
        Remove-Item -LiteralPath (Join-Path $Rel $keep)

        # Check the newly installed Tauri updater too. Restart it against the
        # next offer to trigger its normal startup check (otherwise every 24 h).
        Stop-ProcsAt $RelExe
        if ($feed) { $feed.Kill(); $feed.WaitForExit() }
        $folder = Join-Path $packages 'rehearse-recovered'
        $Expected = Get-Content "$folder/expected.json" -Raw | ConvertFrom-Json
        $feed = Start-Feed (Join-Path $folder $Expected.release) $Expected 0
        $app = Start-UpdatingApp
        Wait-UiButton $app.Id 'Vibe Usage' '发现更新'
        $newId = Wait-InstalledApp $Expected
        Assert-Installed "再次升回原生，进程 $newId" 'Vibe Usage' $Expected.version
        Assert-UserData $before '再次升回原生'
    }
} finally {
    foreach ($p in $feed, $proxy) { if ($p -and -not $p.HasExited) { $p.Kill(); $p.WaitForExit() } }
    if ($cert) { Remove-Item "Cert:\CurrentUser\Root\$($cert.Thumbprint)" }
    Remove-Item $fixture -Recurse -Force
}
