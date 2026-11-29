# Dot-sourced by scenarios.ps1 on a disposable Actions VM (one route per VM).
# The old clients and their 600 s / 60 s production timeouts are unmodified.
$packages = Split-Path $Installers
$fixture = 'C:\vu\feed'
$repoCi = Join-Path $PSScriptRoot '..\..\ci'
$manifestPath = '/vibe-cafe/vibe-usage-windows/releases/latest/download/latest.json'
$curl = Join-Path ([Environment]::SystemDirectory) 'curl.exe'
# The feed only listens on IPv4. Keep localhost as the TLS certificate name.
$feedRoute = @('--disable', '--noproxy', '*', '--resolve', 'localhost:18443:127.0.0.1')
New-Item -ItemType Directory -Path $fixture | Out-Null

function Write-Stage([string]$Message) {
    $line = "[$Scenario] $Message"
    Write-Host $line
    Add-Content (Join-Path $OutDir 'progress.log') "$(Get-Date -Format o) $line"
}

function Wait-UiButton([int]$AppId, [string]$Window, [string]$Name, [switch]$Read) {
    $deadline = (Get-Date).AddSeconds(60)
    $target = "UI control '$Name' in '$Window' (pid $AppId)"
    Write-Stage "Waiting up to 60 s for $target"
    $argsForUi = @('-NoProfile', '-NonInteractive', '-File', "$repoCi/uia-invoke.ps1", '-ProcessId', $AppId, '-WindowName', $Window, '-Name', $Name)
    if ($Read) { $argsForUi += '-ReadButtonPrefix' }
    do {
        $remaining = [int][math]::Ceiling(($deadline - (Get-Date)).TotalSeconds)
        if ($remaining -le 0) { break }
        $code = Invoke-TimedCommand powershell.exe $argsForUi $remaining $target -AllowFailure
        if ($code -eq 0) { return }
        Start-Sleep -Seconds 1
    } while ((Get-Date) -lt $deadline)
    throw "Timed out after 60 s waiting for $target"
}

function Wait-InstalledApp($Meta, [int]$Timeout = 120) {
    $deadline = (Get-Date).AddSeconds($Timeout)
    Write-Stage "Waiting up to $Timeout s for registered $($Meta.version) and its built executable at $RelExe"
    do {
        $registered = (Get-ItemProperty "$UninstRoot\Vibe Usage" -ErrorAction SilentlyContinue).DisplayVersion
        if ($registered -eq $Meta.version) {
            $p = Get-ProcsAt $RelExe | Select-Object -First 1
            if ($p) {
                $hash = (Get-FileHash $RelExe).Hash
                if ($hash -ne $Meta.exeSha256) {
                    throw "Registered $registered, pid $($p.ProcessId) at $RelExe has SHA-256 $hash, expected $($Meta.exeSha256)"
                }
                if ($Meta.files) {
                    $pattern = "\[$($p.ProcessId)\] backend: native interface v\d+ version=$([regex]::Escape($Meta.version)) "
                    Write-Stage "Waiting up to 30 s for '$pattern' in $ShellLog"
                    if (-not (Wait-AppLine $ShellLog $pattern)) { throw "Timed out after 30 s waiting for '$pattern' in $ShellLog" }
                    Add-Result "真实原生后端已加载，报告版本 $($Meta.version)" $true
                } else {
                    Add-Result "Tauri 主程序版本资源为 $($Meta.version)" ((Get-Item $RelExe).VersionInfo.ProductVersion -eq $Meta.version)
                }
                return $p.ProcessId
            }
        }
        Start-Sleep -Seconds 1
    } while ((Get-Date) -lt $deadline)
    $hash = if (Test-Path -LiteralPath $RelExe) { (Get-FileHash $RelExe).Hash } else { 'missing' }
    $p = Get-ProcsAt $RelExe | Select-Object -First 1
    $manifestRemains = Test-Path (Join-Path $Rel 'install-manifest.txt')
    throw "Timed out after $Timeout s waiting for $($Meta.version) at $RelExe (registered='$registered', pid='$($p.ProcessId)', SHA-256=$hash, expected=$($Meta.exeSha256), native manifest present=$manifestRemains)"
}

function Stop-FixtureProcess($Process) {
    if ($Process -and -not $Process.HasExited) {
        $Process.Kill()
        if (-not $Process.WaitForExit(5000)) { throw "Timed out after 5 s stopping fixture pid $($Process.Id)" }
    }
}

function Wait-SlowTransfer([string]$Log, [long]$From, [long]$Size, [int]$Timeout, [switch]$Cutoff) {
    $target = if ($Cutoff) { '0.7.10 disconnect near 600 s' } else { "all $Size bytes after more than 600 s" }
    Write-Stage "Waiting up to $Timeout s for $target in $Log"
    $line = Wait-AppLine $Log '^\{.*\}$' $From $Timeout
    if (-not $line) { throw "Timed out after $Timeout s waiting for $target in $Log" }
    $transfer = $line | ConvertFrom-Json
    $ok = if ($Cutoff) {
        $transfer.sent -gt 0 -and $transfer.sent -lt $Size -and $transfer.seconds -ge 595 -and $transfer.seconds -lt 620
    } else { $transfer.sent -eq $Size -and $transfer.seconds -gt 600 }
    if (-not $ok -or $transfer.size -ne $Size) { throw "Expected $target in $Log, got $line" }
    Add-Result "$target ($line)" $true
}

function Start-Feed([string]$Asset, $Meta, [int]$Seconds) {
    Write-Stage "Starting localhost:18443 feed for $($Meta.version) ($Seconds s per download)"
    $requests = "$OutDir/requests-$($Meta.version).log"
    $p = Start-Process python -ArgumentList @("$PSScriptRoot/update_feed.py", $Asset, $Meta.version, $Seconds,
        "$fixture/test.crt", "$fixture/test.key") -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput "$OutDir/feed-$($Meta.version).log" -RedirectStandardError $requests
    try {
        $ready = Wait-AppLine $requests '^Listening on 127\.0\.0\.1:18443 ' 0 20
        if (-not $ready) {
            $state = if ($p.HasExited) { "exited $($p.ExitCode)" } else { 'still running' }
            $detail = (Get-Content $requests -Tail 4) -join ' '
            throw "Feed pid $($p.Id) $state without reporting a listener within 20 s: $detail"
        }
        Write-Stage "Feed pid $($p.Id): $ready"
        $trace = "$OutDir/probe-$($Meta.version).log"
        $manifest = "$fixture/manifest.json"
        $probe = $feedRoute + @('--silent', '--show-error', '--verbose', '--stderr', $trace, '--fail', '--connect-timeout', '5', '--max-time', '12',
            '--output', $manifest, "https://localhost:18443$manifestPath")
        $code = Invoke-TimedCommand $curl $probe 15 "probing HTTPS manifest ($trace)" -AllowFailure
        if ($code) {
            $reason = Get-Content $trace | Where-Object { $_ -like 'curl:*' } | Select-Object -Last 1
            throw "HTTPS manifest probe failed (curl $code): $reason (see $trace)"
        }
        $m = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
        if ($m.version -ne $Meta.version -or $m.sha256 -ne $Meta.installerSha256) {
            throw "Manifest returned '$($m.version)' SHA-256 '$($m.sha256)', expected '$($Meta.version)' SHA-256 '$($Meta.installerSha256)'"
        }
        Write-Stage "HTTPS manifest verified for $($m.version) SHA-256 $($m.sha256)"
        return $p
    } catch {
        Stop-FixtureProcess $p
        throw
    }
}

function Start-UpdatingApp {
    # Only this process tree uses the test proxy. The runner and gh keep their normal route.
    $child = @{ HTTP_PROXY = 'http://127.0.0.1:18888'; HTTPS_PROXY = 'http://127.0.0.1:18888';
        NO_PROXY = '127.0.0.1,localhost'; WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--force-renderer-accessibility' }
    return Start-Process $RelExe -Environment $child -PassThru
}

$feed = $null
$proxy = $null
$thumbprint = $null
$certutil = Join-Path ([Environment]::SystemDirectory) 'certutil.exe'
try {
    $slow = $Scenario.StartsWith('slow-')
    Write-Stage 'Installing and checking baseline'
    if ($slow) {
        $old = $Scenario.Substring(5)
        Install-Tauri $old
    } else {
        $r = Invoke-Setup $Setup '/S'
        if ($r.Code) { throw "initial native install exited $($r.Code)" }
        Assert-Installed '回退前' 'Vibe Usage' $Version
    }
    Remove-Item Env:GH_TOKEN -ErrorAction SilentlyContinue
    Write-Stage 'Writing synthetic user data'
    Set-FakeUserData -Approved disabled
    Write-Stage 'Reading back synthetic user data'
    $before = Get-UserData

    # A one-day end-entity certificate for the private feed (no signing CA).
    # The current user's protected Root store can open a Windows confirmation dialog.
    # Use the disposable hosted VM's machine store, as in native/ci/chain.ps1.
    Write-Stage 'Generating one-day test leaf (30 s)'
    $env:MSYS_NO_PATHCONV = '1'
    Invoke-TimedCommand openssl @('req', '-batch', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
        '-subj', '/CN=github.com', '-addext', 'subjectAltName=DNS:github.com,DNS:localhost',
        '-addext', 'basicConstraints=critical,CA:FALSE', '-addext', 'extendedKeyUsage=serverAuth',
        '-keyout', "$fixture/test.key", '-out', "$fixture/test.crt") 30 'generating the test leaf'
    $thumbprint = [Security.Cryptography.X509Certificates.X509Certificate2]::new("$fixture/test.crt").Thumbprint
    Write-Stage "Trusting test leaf $thumbprint in disposable VM machine Root (30 s)"
    Invoke-TimedCommand $certutil @('-f', '-addstore', 'Root', "$fixture/test.crt") 30 'trusting the test leaf'
    Write-Stage 'Starting loopback proxy (15 s)'
    $proxyLog = "$OutDir/proxy.jsonl"
    $proxy = Start-Process python -ArgumentList @("$repoCi/logging_proxy.py", '--port', '18888', '--log', $proxyLog,
        '--tunnel', 'github.com=18443') -PassThru -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(15)
    while (-not (Test-Path $proxyLog)) {
        if ($proxy.HasExited -or (Get-Date) -gt $deadline) { throw "Expected proxy listening on localhost:18888 within 15 s ($proxyLog)" }
        Start-Sleep -Milliseconds 250
    }

    if ($slow) {
        $feed = Start-Feed $Setup $Expected 620
        $transferLog = Join-Path $OutDir "feed-$Version.log"
        $size = (Get-Item $Setup).Length
        $app = Start-UpdatingApp
        $mark = Get-LogMark 'Vibe Usage'
        Wait-UiButton $app.Id 'Vibe Usage' '发现更新'
        $requests = Join-Path $OutDir "requests-$Version.log"
        Write-Stage "Waiting up to 30 s for GET /candidate.exe in $requests"
        if (-not (Wait-AppLine $requests 'GET /candidate\.exe HTTP/.*" 200' 0 30)) {
            throw "Timed out after 30 s waiting for the app's GET /candidate.exe in $requests"
        }
        if ($old -eq '0.7.10') {
            Wait-SlowTransfer $transferLog 0 $size 650 -Cutoff
            Wait-UiButton $app.Id 'Vibe Usage' '更新失败：下载失败' -Read
            $reg = (Get-ItemProperty "$UninstRoot\Vibe Usage").DisplayVersion
            $partialExe = Join-Path $env:TEMP "VibeUsage-$Version-Setup.exe"
            if ($app.HasExited -or $reg -ne $old -or (Test-Path $partialExe) -or (Get-LogMark 'Vibe Usage') -ne $mark) {
                throw "Expected v$old still running with no installer after the failed download (registered: $reg)"
            }
            Add-Result "0.7.10 下载失败，仍运行旧版本 ($reg)，没有启动安装" $true
            # Same candidate, same 620-second transfer, this time outside the app.
            $manual = "$fixture/manual-setup.exe"
            $retryMark = Get-FileMark $transferLog
            Write-Stage 'Downloading the same package manually over 620 s (750 s limit)'
            $download = $feedRoute + @('--fail', '--silent', '--show-error', '--output', $manual, 'https://localhost:18443/candidate.exe')
            Invoke-TimedCommand $curl $download 750 '620 s manual candidate download'
            if ((Get-FileHash $manual).Hash -ne $Expected.installerSha256) { throw 'manual download hash mismatch' }
            Wait-SlowTransfer $transferLog $retryMark $size 10
            Write-Stage 'Installing the verified manual download without arguments (240 s)'
            $r = Invoke-Setup $manual
            Add-Result '手动下载后无参数运行，接管覆盖安装' ($r.Code -eq 0 -and (Any $r.Log 'update 1, relaunch 1, takeover 1'))
        } else {
            Write-Stage 'Waiting up to 45 s for the Tauri .part file to grow'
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
            if (-not $growing) { throw 'Timed out after 45 s waiting for VibeUsage-??????.part to grow' }
            Wait-SlowTransfer $transferLog 0 $size 660
        }
        $newId = Wait-InstalledApp $Expected
        $expectedRequests = if ($old -eq '0.7.10') { 2 } else { 1 }
        Add-Result "限速服务记录 $expectedRequests 次传输" (@(Get-Content $transferLog).Count -eq $expectedRequests)
        if ($old -eq '0.7.11') {
            Add-Result '0.7.11 从 App 内启动原生安装包' (Any (Read-NewLog 'Vibe Usage' $mark) 'update 1, relaunch 1, takeover 0')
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
            Wait-UiButton $app.Id 'Vibe Usage' '发现更新'
        } else {
            Write-Stage "Starting the no-argument fallback installer for $($fallback.version)"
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
        if ((Get-ProcsAt $RelExe).Count) { throw "Timed out after 10 s waiting for $RelExe to stop before recovery" }
        Stop-FixtureProcess $feed
        $folder = Join-Path $packages 'rehearse-recovered'
        $Expected = Get-Content "$folder/expected.json" -Raw | ConvertFrom-Json
        $feed = Start-Feed (Join-Path $folder $Expected.release) $Expected 0
        $app = Start-UpdatingApp
        Wait-UiButton $app.Id 'Vibe Usage' '发现更新'
        $newId = Wait-InstalledApp $Expected
        Assert-Installed "再次升回原生，进程 $newId" 'Vibe Usage' $Expected.version
        Assert-UserData $before '再次升回原生'
    }
} catch {
    Write-Stage "Failed: $($_.Exception.Message)"
    throw
} finally {
    try {
        Stop-FixtureProcess $feed
        Stop-FixtureProcess $proxy
    } finally {
        try {
            $storePath = "Cert:\LocalMachine\Root\$thumbprint"
            if ($thumbprint -and (Test-Path $storePath)) {
                Write-Stage "Removing test leaf $thumbprint from machine Root (30 s)"
                Invoke-TimedCommand $certutil @('-delstore', 'Root', $thumbprint) 30 'removing the test leaf'
                if (Test-Path $storePath) { throw "Test leaf still present at $storePath after cleanup" }
            }
        } finally { Remove-Item $fixture -Recurse -Force }
    }
}
