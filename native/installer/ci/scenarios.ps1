# Installer scenarios for the native app (#93), one per Actions runner:
# upgrades from the Tauri 0.7.x releases through every way the installer is
# started, first install, repair, upgrade and downgrade between native
# versions, a file held open, interrupted installs, refusal on an unsupported
# Windows, and the external-test build next to the release. Each checks the
# installer's exit code and log, the installed files against the manifest,
# the registration and shortcuts, which processes were ended or started, and
# that settings, sign-in, credentials and the autostart entry are kept.
#
# Only made-up data: a fake settings file, a fake CLI sign-in pointing at a
# closed local port, fake ZCode keys in Credential Manager. The installed
# apps' and their Node's outbound traffic is blocked by firewall rules.
# Runner only: it installs and uninstalls per-user software, changes the
# firewall and the runner account's Credential Manager.
param(
    [Parameter(Mandatory = $true)][string]$Scenario,
    [Parameter(Mandatory = $true)][string]$Installers,
    [Parameter(Mandatory = $true)][string]$OutDir
)

$rehearsal = $Scenario -in 'slow-0.7.10', 'slow-0.7.11', 'fallback-in-app', 'fallback-manual'
if ($rehearsal -and $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Run the upgrade rehearsal on a disposable GitHub-hosted Windows runner.'
}
. "$PSScriptRoot/../../ci/common.ps1"
. "$PSScriptRoot/timed-command.ps1"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

if (-not ('VuInst' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class VuInst {
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, StringBuilder l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint SuspendThread(IntPtr thread);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    // Make only the runner's designated app stop dispatching tray messages.
    public static void HangTray(IntPtr window, int expectedPid) {
        uint tid = GetWindowThreadProcessId(window, out uint owner);
        if (tid == 0 || owner != expectedPid) throw new InvalidOperationException("Wrong tray window");
        IntPtr thread = OpenThread(2, false, tid); // THREAD_SUSPEND_RESUME
        if (thread == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        try {
            if (SuspendThread(thread) == uint.MaxValue) throw new System.ComponentModel.Win32Exception();
        } finally { CloseHandle(thread); }
    }

    public static IntPtr[] Windows(int pid) {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
        return list.ToArray();
    }
    public static string Class(IntPtr h) { var s = new StringBuilder(256); GetClassNameW(h, s, 256); return s.ToString(); }
    public static string Text(IntPtr h) {
        var s = new StringBuilder(2048); IntPtr r;
        SendMessageTimeoutW(h, 0x000D, (IntPtr)2048, s, 2, 2000, out r); // WM_GETTEXT, SMTO_ABORTIFHUNG
        return s.ToString();
    }
    // Title and every visible static or button text under the window.
    public static string AllText(IntPtr h) {
        var parts = new List<string> { Text(h) };
        EnumChildWindows(h, (c, l) => {
            if (IsWindowVisible(c)) { var cls = Class(c); if (cls == "Static" || cls == "Button") { var t = Text(c); if (t.Length > 0) parts.Add(t); } }
            return true;
        }, IntPtr.Zero);
        return string.Join(" | ", parts);
    }
    public static IntPtr FindChild(IntPtr h, string pattern) {
        var re = new System.Text.RegularExpressions.Regex(pattern);
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(h, (c, l) => { if (found == IntPtr.Zero && re.IsMatch(Text(c))) found = c; return true; }, IntPtr.Zero);
        return found;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDENTIAL {
        public uint Flags; public uint Type; public string TargetName; public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize; public IntPtr CredentialBlob; public uint Persist;
        public uint AttributeCount; public IntPtr Attributes; public string TargetAlias; public string UserName;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWriteW(ref CREDENTIAL c, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredReadW(string target, uint type, uint flags, out IntPtr c);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr p);
    public static void CredWrite(string target, string value) {
        var bytes = Encoding.UTF8.GetBytes(value);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, blob, bytes.Length);
        var c = new CREDENTIAL { Type = 1, TargetName = target, CredentialBlobSize = (uint)bytes.Length, CredentialBlob = blob, Persist = 2, UserName = "installer-ci" };
        try { if (!CredWriteW(ref c, 0)) throw new System.ComponentModel.Win32Exception(); } finally { Marshal.FreeHGlobal(blob); }
    }
    public static string CredRead(string target) {
        IntPtr p;
        if (!CredReadW(target, 1, 0, out p)) return null;
        try {
            var c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
            var bytes = new byte[c.CredentialBlobSize];
            Marshal.Copy(c.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        } finally { CredFree(p); }
    }
}
"@
}

$Expected = Get-Content (Join-Path $Installers 'expected.json') -Raw | ConvertFrom-Json
$Version = $Expected.version
$NextVersion = $Expected.nextVersion
$Setup = Join-Path $Installers $Expected.release
$TestSetup = if ($Expected.externalTest) { Join-Path $Installers $Expected.externalTest }
$NextSetup = Join-Path $Installers 'ci-next-version.exe'
$ExitAfterUnpack = Join-Path $Installers 'ci-exit-after-unpack.exe'
$ExitAfterMoves = Join-Path $Installers 'ci-exit-after-moves.exe'
$MinBuildSetup = Join-Path $Installers 'ci-min-build.exe'
$UnpackAbortSetup = Join-Path $Installers 'ci-unpack-abort.exe'
$NoSpaceSetup = Join-Path $Installers 'ci-no-space.exe'
$Extra = 'vu-ci-extra\only-in-next.txt'

$Rel = Join-Path $env:LOCALAPPDATA 'Vibe Usage'
$Tst = Join-Path $env:LOCALAPPDATA 'Vibe Usage Test'
$RelExe = Join-Path $Rel 'vibe-usage-app.exe'
$TstExe = Join-Path $Tst 'vibe-usage-app.exe'
$UninstRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$ApprovedKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$DisabledApproval = [byte[]](3, 0, 0, 0, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0xd0, 0x01)
$Roaming = Join-Path $env:APPDATA 'ai.vibecafe.vibe-usage.windows'
$LocalData = Join-Path $env:LOCALAPPDATA 'ai.vibecafe.vibe-usage.windows'
$CliConfig = Join-Path $env:USERPROFILE '.vibe-usage\config.json'
$StartMenu = [Environment]::GetFolderPath('Programs')
$Desktop = [Environment]::GetFolderPath('Desktop')
$ShellLog = Join-Path $LocalData 'logs\shell.log'
$TestShellLog = Join-Path "$LocalData.external-test" 'logs\shell.log'
$Logs = @{ 'Vibe Usage' = (Join-Path $env:TEMP 'VibeUsage-Setup.log'); 'Vibe Usage Test' = (Join-Path $env:TEMP 'VibeUsage-Test-Setup.log') }
$Marker = [guid]::NewGuid().ToString()
$CredTargets = @('ai.vibecafe.vibe-usage.windows/zcode/bigmodel', 'ai.vibecafe.vibe-usage.windows/zcode/zai')
$script:Shot = 0

# --- environment ---------------------------------------------------------------
function Block-Outbound {
    Set-NetFirewallProfile -Profile Domain, Private, Public -Enabled True
    foreach ($dir in $Rel, $Tst) {
        foreach ($p in 'vibe-usage-app.exe', 'node\node.exe') {
            New-NetFirewallRule -DisplayName "installer-ci block $(Join-Path $dir $p)" -Direction Outbound -Action Block -Program (Join-Path $dir $p) | Out-Null
        }
    }
    Write-Host 'outbound blocked for both installations (app and node)'
}

# $RunForm: quoted (current), plain (legacy unquoted), or bare (legacy without
# --autostart). $Approved: the Task Manager on/off entry.
function Set-FakeUserData([string]$RunForm = 'quoted', [string]$Exe = $RelExe, [string]$RunName = 'Vibe Usage', [string]$Approved = 'enabled') {
    New-Item -ItemType Directory -Force -Path $Roaming, $LocalData, (Split-Path $CliConfig) | Out-Null
    [ordered]@{
        showCostInTray = $false; showTokensInTray = $true; codexRateLimitEnabled = $false; claudeRateLimitEnabled = $true
        selectedQuotaProductIds = @('zcode'); quotaProductOrder = @('zcode'); quotaSelectionInitialized = $true
        zCodeQuotaRegion = 'zAI'; egressMode = 'pause'
    } | ConvertTo-Json | Set-Content (Join-Path $Roaming 'settings.json') -Encoding utf8
    "installer-ci $Marker" | Set-Content (Join-Path $Roaming 'installer-ci-marker.txt') -Encoding ascii
    "installer-ci $Marker" | Set-Content (Join-Path $LocalData 'installer-ci-marker.txt') -Encoding ascii
    [ordered]@{ apiKey = 'vu_installer_ci_not_a_real_key'; apiUrl = 'http://127.0.0.1:9'; hostname = 'installer-ci' } |
        ConvertTo-Json | Set-Content $CliConfig -Encoding utf8
    [VuInst]::CredWrite($CredTargets[0], 'fake-bigmodel-key-installer-ci')
    [VuInst]::CredWrite($CredTargets[1], 'fake-zai-key-installer-ci')
    Set-RunValue $RunName $Exe $RunForm
    if (-not (Test-Path $ApprovedKey)) { New-Item -Path $ApprovedKey -Force | Out-Null }
    $bytes = if ($Approved -eq 'disabled') { $DisabledApproval } else { [byte[]](2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0) }
    Set-ItemProperty $ApprovedKey -Name $RunName -Value $bytes -Type Binary
    Write-Host "fake settings, CLI sign-in, two credentials, Run '$RunName' ($RunForm, $Approved in Task Manager) written"
}

function Set-RunValue([string]$Name, [string]$Exe, [string]$Form = 'quoted') {
    $value = switch ($Form) {
        'plain'  { "$Exe --autostart" }
        'bare'   { "$Exe " }
        default  { "`"$Exe`" --autostart" }
    }
    Set-ItemProperty $RunKey -Name $Name -Value $value
}
function Get-RunValue([string]$Name) { return (Get-ItemProperty $RunKey -Name $Name -ErrorAction SilentlyContinue).$Name }

function Get-UserData {
    $s = Get-Content (Join-Path $Roaming 'settings.json') -Raw | ConvertFrom-Json
    $c = Get-Content $CliConfig -Raw | ConvertFrom-Json
    $approved = (Get-ItemProperty $ApprovedKey -Name 'Vibe Usage' -ErrorAction SilentlyContinue).'Vibe Usage'
    return [ordered]@{
        '设置' = "showCostInTray=$($s.showCostInTray) showTokensInTray=$($s.showTokensInTray) codexRateLimitEnabled=$($s.codexRateLimitEnabled) claudeRateLimitEnabled=$($s.claudeRateLimitEnabled)"
        '漫游目录标记' = (Get-Content (Join-Path $Roaming 'installer-ci-marker.txt') -Raw).Trim()
        '本地目录标记' = (Get-Content (Join-Path $LocalData 'installer-ci-marker.txt') -Raw).Trim()
        'CLI 登录' = "$($c.apiKey) $($c.apiUrl)"
        '凭据 bigmodel' = [VuInst]::CredRead($CredTargets[0])
        '凭据 zai' = [VuInst]::CredRead($CredTargets[1])
        '开机自启 Run' = Get-RunValue 'Vibe Usage'
        '任务管理器启用项' = $(if ($approved) { ($approved | ForEach-Object { $_.ToString('x2') }) -join '' } else { $null })
    }
}

# -RunMigrated: the backend rewrites the old Run value on startup. The Task
# Manager entry should still match the snapshot.
function Assert-UserData($Before, [string]$Label, [switch]$RunRemoved, [switch]$RunMigrated) {
    $after = Get-UserData
    foreach ($key in $Before.Keys) {
        $want = if ($RunRemoved -and $key -eq '开机自启 Run') { $null } else { $Before[$key] }
        $what = if ($RunRemoved -and $key -eq '开机自启 Run') { '已删除' } else { '保留' }
        if ($RunMigrated -and $key -eq '开机自启 Run') {
            $want = "`"$RelExe`" --autostart"
            $what = '已迁移'
        }
        Add-Result "$Label：$key $what（$($after[$key])）" ($after[$key] -eq $want)
    }
}

# --- processes -------------------------------------------------------------------
function Get-ProcsAt([string]$Path) {
    return @(Get-CimInstance Win32_Process -Filter "Name='vibe-usage-app.exe' OR Name='node.exe'" |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath -ieq $Path })
}
function Wait-ProcAt([string]$Path, [int]$TimeoutSec = 20) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    do {
        $p = Get-ProcsAt $Path | Select-Object -First 1
        if ($p) { return $p }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    return $null
}
function Stop-ProcsAt([string]$Path) {
    foreach ($p in Get-ProcsAt $Path) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-ProcsAt $Path).Count -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
}
function Start-AppAt([string]$Exe, [string]$Label) {
    $p = Start-Process -FilePath $Exe -PassThru
    Start-Sleep -Seconds 4
    $alive = Get-ProcsAt $Exe | Where-Object { $_.ProcessId -eq $p.Id }
    Add-Result "$Label：从 $Exe 启动，4 秒后仍在运行（pid $($p.Id)）" ([bool]$alive)
    return $p.Id
}

function Assert-SecondStart([string]$Exe, [int]$FirstId, [string]$AppLog) {
    if (-not (Wait-AppLine $AppLog "\[$FirstId\] warm-up done")) { throw "App $FirstId did not finish startup" }
    $mark = Get-FileMark $AppLog
    $second = Start-Process $Exe -PassThru
    $exited = $second.WaitForExit(10000)
    $received = Wait-AppLine $AppLog "\[$FirstId\] open request from a second start" $mark 10
    Add-Result "再次启动 $Exe：新进程退出，原进程 $FirstId 收到打开面板消息" ($exited -and $received)
}

function Assert-GracefulExit([string[]]$SetupLog, [string]$AppLog, [int]$AppId) {
    $shellClosed = Any (Read-FileFrom $AppLog 0) "\[$AppId\] quit: backend closed in"
    Add-Result "进程 $AppId 收到退出请求、关闭后端并自行退出" (
        (Any $SetupLog "^requested quit from pid $AppId$") -and $shellClosed -and
        (Any $SetupLog "^pid $AppId exited before forced termination$") -and -not (Any $SetupLog "^ended pid $AppId "))
}

# --- running the installer --------------------------------------------------------
# Lines appended to a log since $From (the writer keeps it open, hence the sharing).
function Read-FileFrom([string]$Path, [long]$From) {
    if (-not (Test-Path $Path)) { return @() }
    $fs = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
    try { $bytes = New-Object byte[] $fs.Length; [void]$fs.Read($bytes, 0, $bytes.Length) } finally { $fs.Dispose() }
    if ($bytes.Length -le $From) { return @() }
    return ([Text.Encoding]::Default.GetString($bytes, [int]$From, $bytes.Length - [int]$From)) -split "`r?`n" | Where-Object { $_ }
}
function Get-FileMark([string]$Path) { if (Test-Path $Path) { return (Get-Item $Path).Length } else { return 0 } }
function Read-NewLog([string]$Product, [long]$From) { return Read-FileFrom $Logs[$Product] $From }
function Get-LogMark([string]$Product) { return Get-FileMark $Logs[$Product] }

function Wait-AppLine([string]$Path, [string]$Pattern, [long]$From = 0, [int]$TimeoutSec = 30) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    do {
        $line = Read-FileFrom $Path $From | Where-Object { $_ -match $Pattern } | Select-Object -First 1
        if ($line) { return $line }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    return $null
}

function Start-Setup([string]$Exe, [string]$Arguments, [string]$TempDir) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($Exe, $Arguments)
    $psi.UseShellExecute = $false
    if ($TempDir) {
        $psi.Environment['TMP'] = $TempDir
        $psi.Environment['TEMP'] = $TempDir
    }
    return [System.Diagnostics.Process]::Start($psi)
}

# Runs the installer to the end. An empty $Arguments gives it a command line
# with no arguments at all, as the 0.7.5-and-earlier updaters and a
# double-click do.
function Invoke-Setup([string]$Exe, [string]$Arguments = '', [string]$Product = 'Vibe Usage', [int]$TimeoutSec = 240, [string]$TempDir) {
    $logPath = $Logs[$Product]
    if ($TempDir) { $logPath = Join-Path $TempDir (Split-Path $logPath -Leaf) }
    $mark = Get-FileMark $logPath
    Write-Host "Waiting up to $TimeoutSec s for setup $Exe [$Arguments] to exit"
    $t = Get-Date
    $p = Start-Setup $Exe $Arguments $TempDir
    if (-not $p.WaitForExit($TimeoutSec * 1000)) {
        Save-Screen (Join-Path $OutDir "timeout-$(Split-Path $Exe -LeafBase).png")
        $p.Kill()
        throw "setup $Exe [$Arguments] did not finish in $TimeoutSec s"
    }
    $secs = [math]::Round(((Get-Date) - $t).TotalSeconds, 1)
    $lines = Read-FileFrom $logPath $mark
    Write-Host "----- $(Split-Path $Exe -Leaf) [$Arguments]: exit $($p.ExitCode) after $secs s; setup log:"
    $lines | ForEach-Object { Write-Host "      $_" }
    return [pscustomobject]@{ Code = $p.ExitCode; Seconds = $secs; Log = $lines }
}

function Save-Dialog([IntPtr]$Hwnd, [string]$Name) {
    $script:Shot++
    $r = [VuNative]::Rect($Hwnd)
    if ($r) { Save-Window ([long]$Hwnd) @($r[0], $r[1], ($r[2] - $r[0]), ($r[3] - $r[1])) (Join-Path $OutDir ("{0:d2}-{1}.png" -f $script:Shot, $Name)) | Out-Null }
}

# Waits for a visible window of the setup process; returns its handle and text.
function Wait-SetupWindow([System.Diagnostics.Process]$Proc, [int]$TimeoutSec = 30, [string]$Must = $null, [IntPtr]$Except = [IntPtr]::Zero) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    do {
        if ($Proc.HasExited) { return $null }
        foreach ($h in [VuInst]::Windows($Proc.Id)) {
            if ($h -eq $Except) { continue }
            $text = [VuInst]::AllText($h)
            if (-not $Must -or $text -match $Must) { return [pscustomobject]@{ Hwnd = $h; Text = $text } }
        }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    return $null
}
function Close-Dialog([IntPtr]$Hwnd, [int]$Id) { [VuInst]::PostMessageW($Hwnd, 0x0111, [IntPtr]$Id, [IntPtr]::Zero) | Out-Null } # WM_COMMAND IDOK=1 IDCANCEL=2
# The single OK button of an MB_OK message box has the IDCANCEL id.
function Close-MessageBox([IntPtr]$Hwnd, [System.Diagnostics.Process]$Proc) {
    foreach ($id in 2, 1) {
        Close-Dialog $Hwnd $id
        if ($Proc.WaitForExit(3000)) { return }
    }
}

# A run that must stop at the wizard (not be taken over): the setup is still
# running with its window up after a few seconds and nothing was installed.
function Assert-Wizard([string]$Exe, [string]$Label, [string]$Must, [string]$Product = 'Vibe Usage') {
    $mark = Get-LogMark $Product
    $before = Get-InstallFingerprint $Product
    $p = Start-Setup $Exe ''
    $w = Wait-SetupWindow $p 30 $Must
    Start-Sleep -Seconds 2
    $alive = -not $p.HasExited
    if ($w) { Save-Dialog $w.Hwnd "wizard-$Label" }
    if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
    $lines = Read-NewLog $Product $mark
    $lines | ForEach-Object { Write-Host "      $_" }
    Add-Result "$Label：不带参数运行停在完整向导，没有被接管（窗口：$($w.Text)）" ($alive -and $w -and -not (Any $lines 'takeover 1'))
    Add-Result "$Label：向导开着时什么都没改" ((Get-InstallFingerprint $Product) -eq $before)
}

# --- installed state ----------------------------------------------------------------
function Get-RelFiles([string]$Dir) {
    if (-not (Test-Path $Dir)) { return @() }
    return @(Get-ChildItem $Dir -Recurse -File -Force | ForEach-Object { $_.FullName.Substring($Dir.Length + 1) })
}
function Get-InstallFingerprint([string]$Product, [switch]$SkipStaging) {
    $dir = if ($Product -eq 'Vibe Usage') { $Rel } else { $Tst }
    $reg = Get-ItemProperty "$UninstRoot\$Product" -ErrorAction SilentlyContinue
    # Size and modification time: a file replaced by the installer gets the
    # unpacked copy's time. (Reading contents would fail on a file held open on purpose.)
    $files = Get-RelFiles $dir | Where-Object { -not ($SkipStaging -and $_.StartsWith('.install-staging\')) } | Sort-Object | ForEach-Object { $i = Get-Item -LiteralPath (Join-Path $dir $_) -Force; "$_=$($i.Length):$($i.LastWriteTimeUtc.Ticks)" }
    return "$($reg.DisplayVersion)|$($files -join ';')"
}

function Assert-Installed([string]$Label, [string]$Product, [string]$Ver, [string[]]$ExtraFiles = @()) {
    $dir = if ($Product -eq 'Vibe Usage') { $Rel } else { $Tst }
    $reg = Get-ItemProperty "$UninstRoot\$Product" -ErrorAction SilentlyContinue
    Add-Result "$Label：登记版本 $Ver（实际 $($reg.DisplayVersion)）" ($reg.DisplayVersion -eq $Ver)
    $regOk = $reg -and $reg.DisplayName -eq $Product -and $reg.UninstallString -eq "`"$dir\uninstall.exe`"" -and $reg.InstallLocation -eq "`"$dir`"" -and
        $reg.DisplayIcon -eq "`"$dir\vibe-usage-app.exe`"" -and $reg.Publisher -eq 'vibecafe' -and $reg.MainBinaryName -eq 'vibe-usage-app.exe' -and
        $reg.NoModify -eq 1 -and $reg.NoRepair -eq 1 -and $reg.EstimatedSize -gt 0
    Add-Result "$Label：卸载登记和 Tauri 版格式一致、指向 $dir" $regOk
    Add-Result "$Label：HKCU\Software\vibecafe\$Product 记安装目录" ((Get-ItemProperty "HKCU:\Software\vibecafe\$Product" -ErrorAction SilentlyContinue).'(default)' -eq $dir)
    $want = @($Expected.files) + $ExtraFiles
    $have = Get-RelFiles $dir
    $missing = @($want + 'install-manifest.txt', 'uninstall.exe' | Where-Object { $have -notcontains $_ })
    $stray = @($have | Where-Object { ($want + 'install-manifest.txt', 'uninstall.exe') -notcontains $_ })
    Add-Result "$Label：安装目录正好是清单上的文件（$($have.Count) 个，缺 $($missing.Count)，多 $($stray.Count)）" ($missing.Count -eq 0 -and $stray.Count -eq 0) ($missing + $stray | Select-Object -First 20)
    $listed = @(Get-Content (Join-Path $dir 'install-manifest.txt') -ErrorAction SilentlyContinue | Where-Object { $_ -and -not $_.StartsWith('#') })
    $diff = if ($listed.Count) { @(Compare-Object ($listed | Sort-Object) ($want | Sort-Object)) } else { @($want | ForEach-Object { [pscustomobject]@{ SideIndicator = '=>'; InputObject = $_ } }) }
    Add-Result "$Label：已装清单列出 $($listed.Count) 个文件，和这一版的文件一致" ($diff.Count -eq 0) ($diff | Select-Object -First 10 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" })
    $exe = (Get-FileHash (Join-Path $dir 'vibe-usage-app.exe') -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash
    $ffi = (Get-FileHash (Join-Path $dir 'vibe_ffi.dll') -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash
    $isTest = $Product -eq 'Vibe Usage Test'
    $wantExe = if ($isTest) { $Expected.testExeSha256 } else { $Expected.exeSha256 }
    $wantFfi = if ($isTest) { $Expected.testFfiSha256 } else { $Expected.ffiSha256 }
    Add-Result "$Label：主程序和后端 DLL 与本身份的构建一致" ($exe -eq $wantExe -and $ffi -eq $wantFfi)
    Add-Result "$Label：没有留下暂存目录" (-not (Test-Path (Join-Path $dir '.install-staging')))
}

function Assert-Shortcuts([string]$Label, [string]$Product, [bool]$StartMenuWanted, [bool]$DesktopWanted) {
    $dir = if ($Product -eq 'Vibe Usage') { $Rel } else { $Tst }
    $sh = New-Object -ComObject WScript.Shell
    foreach ($item in @(@('开始菜单', (Join-Path $StartMenu "$Product.lnk"), $StartMenuWanted), @('桌面', (Join-Path $Desktop "$Product.lnk"), $DesktopWanted))) {
        $exists = Test-Path $item[1]
        if ($item[2]) {
            $s = if ($exists) { $sh.CreateShortcut($item[1]) } else { $null }
            Add-Result "$Label：$($item[0])快捷方式指向 $dir\vibe-usage-app.exe" ($exists -and $s.TargetPath -ieq "$dir\vibe-usage-app.exe" -and $s.WorkingDirectory -ieq $dir)
        } else {
            Add-Result "$Label：没有新建$($item[0])快捷方式" (-not $exists)
        }
    }
}

# uninstall.exe copies itself to %TEMP% and runs from there; the copy is the
# stub's child.
function Get-UninstallerCopy([int]$StubId) {
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $child = Get-CimInstance Win32_Process -Filter "ParentProcessId=$StubId" | Select-Object -First 1
        if ($child) {
            Write-Host "uninstaller copy: $($child.ExecutablePath) (pid $($child.ProcessId))"
            return Get-Process -Id $child.ProcessId -ErrorAction SilentlyContinue
        }
        Start-Sleep -Milliseconds 200
    } while ((Get-Date) -lt $deadline)
    return $null
}

function Invoke-Uninstall([string]$Product, [int]$TimeoutSec = 90) {
    $dir = if ($Product -eq 'Vibe Usage') { $Rel } else { $Tst }
    $mark = Get-LogMark $Product
    # As Windows Settings does: the uninstaller copies itself to %TEMP% and
    # runs from there, so wait for that copy and the registration to go.
    $p = Start-Process (Join-Path $dir 'uninstall.exe') -ArgumentList '/S' -PassThru
    $p.WaitForExit()
    $copy = Get-UninstallerCopy $p.Id
    if ($copy) { $copy.WaitForExit($TimeoutSec * 1000) | Out-Null }
    $deadline = (Get-Date).AddSeconds(10)
    while ((Test-Path "$UninstRoot\$Product") -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
    $lines = Read-NewLog $Product $mark
    Write-Host "----- uninstall $Product; setup log:"
    $lines | ForEach-Object { Write-Host "      $_" }
    return $lines
}

# The uninstaller's pages, as a user clicks through them from Settings: the
# copy in %TEMP% shows them. Optionally ticks「同时删除设置和本地数据」.
function Invoke-UninstallWizard([string]$Product, [switch]$DeleteData) {
    $dir = if ($Product -eq 'Vibe Usage') { $Rel } else { $Tst }
    $mark = Get-LogMark $Product
    $stub = Start-Process (Join-Path $dir 'uninstall.exe') -PassThru
    $stub.WaitForExit()
    $copy = Get-UninstallerCopy $stub.Id
    $boxText = '(同时删除设置和本地数据|Also delete settings and local data)'
    $w = if ($copy) { Wait-SetupWindow $copy 30 $boxText } else { $null }
    if (-not $w) { Save-Screen (Join-Path $OutDir 'uninstall-no-window.png'); return @() }
    if ($DeleteData) { [VuInst]::PostMessageW([VuInst]::FindChild($w.Hwnd, $boxText), 0x00F1, [IntPtr]1, [IntPtr]::Zero) | Out-Null } # BM_SETCHECK
    Start-Sleep -Milliseconds 800
    Save-Dialog $w.Hwnd 'uninstall-confirm'
    Close-Dialog $w.Hwnd 1 # 「卸载」
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Any (Read-NewLog $Product $mark) '^uninstalled') -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    $deadline = (Get-Date).AddSeconds(30)
    while (-not $copy.HasExited -and (Get-Date) -lt $deadline) { Close-Dialog $w.Hwnd 1; Start-Sleep -Seconds 1 } # 「关闭」
    $lines = Read-NewLog $Product $mark
    Write-Host "----- uninstall wizard $Product (delete data: $DeleteData); setup log:"
    $lines | ForEach-Object { Write-Host "      $_" }
    return $lines
}

function Assert-Uninstalled([string]$Label, [string]$Product, [string[]]$Log) {
    $dir = if ($Product -eq 'Vibe Usage') { $Rel } else { $Tst }
    Add-Result "$Label：卸载程序记录完成、无需重启（$(($Log | Select-Object -Last 1))）" (Any $Log 'uninstalled$')
    Add-Result "$Label：安装目录已删除" (-not (Test-Path $dir)) (Get-RelFiles $dir | Select-Object -First 20)
    Add-Result "$Label：卸载登记和 HKCU\Software\vibecafe\$Product 已删除" (-not (Test-Path "$UninstRoot\$Product") -and -not (Test-Path "HKCU:\Software\vibecafe\$Product"))
    Add-Result "$Label：开始菜单和桌面快捷方式已删除" (-not (Test-Path (Join-Path $StartMenu "$Product.lnk")) -and -not (Test-Path (Join-Path $Desktop "$Product.lnk")))
}

# --- baselines ---------------------------------------------------------------------
function Install-Tauri([string]$V) {
    $dir = "C:\vu\baseline\$V"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Write-Host "Downloading baseline v$V and latest.json (120 s)"
    Invoke-TimedCommand gh @('release', 'download', "v$V", '-R', $env:GITHUB_REPOSITORY, '-p',
        "VibeUsage-$V-Windows-Setup.exe", '-p', 'latest.json', '-D', $dir, '--clobber') 120 "v$V baseline download"
    $exe = Join-Path $dir "VibeUsage-$V-Windows-Setup.exe"
    $want = (Get-Content (Join-Path $dir 'latest.json') -Raw | ConvertFrom-Json).sha256
    $sha = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLower()
    if ($sha -ne $want) { throw "v$V installer sha256 $sha does not match latest.json $want" }
    $r = Invoke-Setup $exe '/S'
    $reg = Get-ItemProperty "$UninstRoot\Vibe Usage" -ErrorAction SilentlyContinue
    $script:TauriExeHash = (Get-FileHash $RelExe -Algorithm SHA256).Hash
    Add-Result "基线：Tauri $V 正式安装包（sha256 与 latest.json 一致）静默安装，退出码 $($r.Code)，登记 $($reg.DisplayVersion)，文件 $((Get-RelFiles $Rel) -join ', ')" ($r.Code -eq 0 -and $reg.DisplayVersion -eq $V)
}

# A small NTFS volume mounted under C:\vu: TEMP and staging even share a
# drive letter, but only TEMP lacks room. Run the shipping installer.
function Assert-LowTempSpace {
    $fixture = New-Item -ItemType Directory -Path (Join-Path 'C:\vu' ([IO.Path]::GetRandomFileName()))
    $mount = (New-Item -ItemType Directory -Path (Join-Path $fixture.FullName 'mount')).FullName
    $image = Join-Path $fixture.FullName 'temp.vhd'
    $plan = Join-Path $fixture.FullName 'diskpart.txt'
    try {
        @(
            "create vdisk file=`"$image`" maximum=64 type=expandable"
            "select vdisk file=`"$image`""
            'attach vdisk'
            'create partition primary'
            'format fs=ntfs quick'
            "assign mount=`"$mount`""
        ) | Set-Content $plan -Encoding ascii
        diskpart.exe /s $plan | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "diskpart failed ($LASTEXITCODE)" }
        $tempDir = (New-Item -ItemType Directory -Path (Join-Path $mount 'temp')).FullName
        # A previous interrupted run may have left files in staging.
        $stale = New-Item -ItemType Directory -Path (Join-Path $Rel '.install-staging')
        'previous run' | Set-Content (Join-Path $stale.FullName 'leftover.txt')
        $before = Get-InstallFingerprint 'Vibe Usage'
        $r = Invoke-Setup $Setup '/S' -TempDir $tempDir
        Add-Result '只有临时卷空间不足：正式包解压前以 15 退出' ($r.Code -eq 15 -and (Any $r.Log '^not enough space for temp:') -and -not (Any $r.Log '^unpacked$'))
        Add-Result '临时卷不足：安装文件、登记和上次留下的暂存文件都原样保留' ((Get-InstallFingerprint 'Vibe Usage') -eq $before)
    } finally {
        if ((Test-Path $image) -and (Get-DiskImage -ImagePath $image).Attached) {
            Dismount-DiskImage -ImagePath $image | Out-Null
        }
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}

# --- scenarios ----------------------------------------------------------------------
Write-Host "installer $Setup ($((Get-Item $Setup).Length) bytes), version $Version; scenario $Scenario"
Write-Host "Windows $([Environment]::OSVersion.Version), UI culture $((Get-UICulture).Name)"
Block-Outbound

try {
switch ($Scenario) {
    { $rehearsal } {
        . "$PSScriptRoot/rehearse-update.ps1"
    }
    'tauri-app-update' {
        # 0.7.6+ Tauri updaters: /P /UPDATE /R. Worst case: the app is still running.
        Install-Tauri '0.7.10'
        # Real 0.7.10 users have the unquoted `<path> --autostart` Run value.
        Set-FakeUserData 'plain'
        $old = Start-AppAt $RelExe 'Tauri 0.7.10'
        # A node from this installation and a copy elsewhere (same file name):
        # only the first may be ended.
        $other = 'C:\vu\othernode\node.exe'
        New-Item -ItemType Directory -Force -Path (Split-Path $other) | Out-Null
        Copy-Item (Join-Path $Rel 'node\node.exe') $other
        $inNode = Start-Process (Join-Path $Rel 'node\node.exe') -ArgumentList '-e', 'setInterval(()=>{},1000)' -PassThru -WindowStyle Hidden
        $outNode = Start-Process $other -ArgumentList '-e', 'setInterval(()=>{},1000)' -PassThru -WindowStyle Hidden
        Start-Sleep -Seconds 2
        $before = Get-UserData
        $r = Invoke-Setup $Setup '/P /UPDATE /R'
        Add-Result "/P /UPDATE /R：退出码 0（$($r.Seconds) 秒）" ($r.Code -eq 0)
        Add-Result '/P /UPDATE /R：按完整路径结束了正在运行的 Tauri App' ((Any $r.Log 'stop: app 1') -and -not (Get-Process -Id $old -ErrorAction SilentlyContinue))
        Add-Result "/P /UPDATE /R：结束了安装目录里的 node（pid $($inNode.Id)），目录外同名的 node（pid $($outNode.Id)）照常运行" ((Any $r.Log 'stop: app 1, node [1-9]') -and -not (Get-Process -Id $inNode.Id -ErrorAction SilentlyContinue) -and (Get-Process -Id $outNode.Id -ErrorAction SilentlyContinue))
        Stop-Process -Id $outNode.Id -Force -ErrorAction SilentlyContinue
        $new = Wait-ProcAt $RelExe 20
        Add-Result "/P /UPDATE /R：装完从同一路径重开原生 App（pid $($new.ProcessId)）" ((Any $r.Log 'start .*vibe-usage-app.exe') -and $new)
        Assert-Installed '/P /UPDATE /R' 'Vibe Usage' $Version
        Assert-Shortcuts '/P /UPDATE /R（快捷方式沿用 Tauri 版的两个）' 'Vibe Usage' $true $true
        if ($new) { Wait-AppLine $ShellLog "\[$($new.ProcessId)\] backend: native interface" | Out-Null }
        Assert-UserData $before '/P /UPDATE /R（旧 Run 值加上引号）' -RunMigrated
        Start-Sleep -Seconds 3
        $log = Invoke-Uninstall 'Vibe Usage'
        Add-Result '卸载：先结束了运行中的原生 App' ((Any $log 'stop: app 1') -and -not (Get-ProcsAt $RelExe).Count)
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
        Assert-UserData $before '卸载后用户数据（开机自启项指向本安装，应删除）' -RunRemoved
    }
    'tauri-no-args' {
        # 0.7.5 and earlier start the installer without arguments and exit.
        Install-Tauri '0.7.5'
        Set-FakeUserData 'quoted'
        $before = Get-UserData
        $r = Invoke-Setup $Setup ''
        Add-Result "不带参数（0.7.5 基线）：退出码 0（$($r.Seconds) 秒）" ($r.Code -eq 0)
        Add-Result '不带参数：被接管为被动更新（passive 1, update 1, relaunch 1, takeover 1）' (Any $r.Log 'mode upgrade, registered 1 \[0\.7\.5\], passive 1, update 1, relaunch 1, takeover 1')
        $new = Wait-ProcAt $RelExe 20
        Add-Result "不带参数：装完重开原生 App（pid $($new.ProcessId)）" ([bool]$new)
        Assert-Installed '不带参数' 'Vibe Usage' $Version
        Assert-UserData $before '不带参数（带引号的旧 Run 值）'
        Stop-ProcsAt $RelExe
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
        Assert-UserData $before '卸载后用户数据（带引号的 Run 值也认出是本安装）' -RunRemoved
    }
    'tauri-silent' {
        Install-Tauri '0.7.10'
        Set-FakeUserData 'plain'
        $old = Start-AppAt $RelExe 'Tauri 0.7.10'
        $before = Get-UserData
        $r = Invoke-Setup $Setup '/S'
        Add-Result "单独 /S：退出码 0（$($r.Seconds) 秒）" ($r.Code -eq 0)
        Add-Result '单独 /S：结束了运行中的 Tauri App' (-not (Get-Process -Id $old -ErrorAction SilentlyContinue))
        Start-Sleep -Seconds 3
        $left = (Get-ProcsAt $RelExe).Count
        Add-Result "单独 /S：不重开 App（3 秒后 $left 个进程，日志 relaunch 0）" ($left -eq 0 -and (Any $r.Log 'relaunch 0'))
        Assert-Installed '单独 /S' 'Vibe Usage' $Version
        Assert-Shortcuts '单独 /S（升级不动快捷方式）' 'Vibe Usage' $true $true
        Assert-UserData $before '单独 /S'
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
    }
    'tauri-0.7.2' {
        # 0.7.2 bundled the CLI under cli\ and started the installer without arguments.
        Install-Tauri '0.7.2'
        $cliFiles = (Get-RelFiles (Join-Path $Rel 'cli')).Count
        # A Run value from before --autostart, switched off in Task Manager.
        Set-FakeUserData 'bare' -Approved 'disabled'
        $before = Get-UserData
        $r = Invoke-Setup $Setup ''
        Add-Result "0.7.2 不带参数：退出码 0，被接管（$($r.Seconds) 秒）" ($r.Code -eq 0 -and (Any $r.Log 'takeover 1'))
        Add-Result "0.7.2：旧的 cli\ 目录（$cliFiles 个文件）已删除" ((Any $r.Log 'removed the 0.7.2 CLI folder') -and -not (Test-Path (Join-Path $Rel 'cli')))
        Assert-Installed '0.7.2 升级' 'Vibe Usage' $Version
        $new = Wait-ProcAt $RelExe 20
        if ($new) { Wait-AppLine $ShellLog "\[$($new.ProcessId)\] backend: native interface" | Out-Null }
        Assert-UserData $before '0.7.2 升级（旧 Run 值加引号和参数，任务管理器保持禁用）' -RunMigrated
        Stop-ProcsAt $RelExe
        Set-RunValue 'Vibe Usage' $RelExe 'bare'
        Add-Result '卸载前：App 已停，读回的 Run 值只有旧程序路径和末尾空格' (-not (Get-ProcsAt $RelExe).Count -and (Get-RunValue 'Vibe Usage') -ceq "$RelExe ")
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
        Assert-UserData $before '卸载后（不带参数的旧 Run 值也认出是本安装）' -RunRemoved
    }
    'fresh' {
        Assert-Wizard $Setup '首次安装' '(将安装|This will install)'
        $r = Invoke-Setup $Setup '/S'
        Add-Result "首次安装 /S：退出码 0（$($r.Seconds) 秒），mode first" ($r.Code -eq 0 -and (Any $r.Log 'mode first'))
        Assert-Installed '首次安装' 'Vibe Usage' $Version
        Assert-Shortcuts '首次安装' 'Vibe Usage' $true $true
        Start-Sleep -Seconds 2
        Add-Result '首次安装 /S：没有自动启动 App' (-not (Get-ProcsAt $RelExe).Count)
        $id = Start-AppAt $RelExe '首次安装后'
        Set-FakeUserData
        $log = Invoke-UninstallWizard 'Vibe Usage' -DeleteData
        Assert-Uninstalled '向导卸载（勾选删除设置和本地数据）' 'Vibe Usage' $log
        Add-Result '向导卸载：先结束了运行中的 App' (Any $log 'stop: app 1')
        Add-Result '向导卸载：勾选后删除了漫游和本地数据目录' ((Any $log "deleted the app's settings") -and -not (Test-Path $Roaming) -and -not (Test-Path $LocalData))
        Add-Result '向导卸载：和 CLI 共用的登录、凭据管理器条目不动' ((Test-Path $CliConfig) -and [VuInst]::CredRead($CredTargets[0]) -eq 'fake-bigmodel-key-installer-ci')
        Add-Result '向导卸载：指向本安装的开机自启项已删除' (-not (Get-RunValue 'Vibe Usage'))
        Set-FakeUserData
        $r = Invoke-Setup $Setup '/S /NS /R'
        Add-Result '/S /NS /R：退出码 0，不建快捷方式，装完启动 App' ($r.Code -eq 0 -and (Wait-ProcAt $RelExe 20))
        Assert-Shortcuts '/S /NS' 'Vibe Usage' $false $false
        Stop-ProcsAt $RelExe
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '再次卸载' 'Vibe Usage' $log
    }
    'repair' {
        $r = Invoke-Setup $Setup '/S'
        Set-FakeUserData
        Remove-Item (Join-Path $Desktop 'Vibe Usage.lnk') -ErrorAction SilentlyContinue
        Remove-Item (Join-Path $Rel 'vibe_ffi.dll') -Force
        'not ours' | Set-Content (Join-Path $Rel 'user-file.txt')
        $before = Get-UserData
        # The Tauri template's same-version /P without /UPDATE ran the old
        # uninstaller, which deleted the Run value; this installer never does.
        $r = Invoke-Setup $Setup '/P'
        Add-Result "同版本 /P（不带 /UPDATE）：退出码 0，mode repair（$($r.Seconds) 秒）" ($r.Code -eq 0 -and (Any $r.Log 'mode repair'))
        Add-Result '同版本 /P：删掉的 vibe_ffi.dll 补回来了' ((Get-FileHash (Join-Path $Rel 'vibe_ffi.dll') -Algorithm SHA256).Hash -eq $Expected.ffiSha256)
        Add-Result '同版本 /P：清单外的用户文件不动' (Test-Path (Join-Path $Rel 'user-file.txt'))
        Add-Result '同版本 /P：用户删掉的桌面快捷方式没有加回来' (-not (Test-Path (Join-Path $Desktop 'Vibe Usage.lnk')))
        Remove-Item (Join-Path $Rel 'user-file.txt')
        Assert-Installed '同版本 /P' 'Vibe Usage' $Version
        Assert-UserData $before '同版本 /P（开机自启项保留）'
        Assert-Wizard $Setup '同版本不带参数' '(已装的就是|already installed)'
        $r = Invoke-Setup $Setup '/S'
        Add-Result '同版本 /S：退出码 0' ($r.Code -eq 0)
        Assert-UserData $before '同版本 /S'
        $log = Invoke-Uninstall 'Vibe Usage'
        Add-Result '卸载：清单外的文件没有、目录删干净' (-not (Test-Path $Rel))
    }
    'native-upgrade-downgrade' {
        $r = Invoke-Setup $Setup '/S'
        Set-FakeUserData
        $before = Get-UserData
        $id = Start-AppAt $RelExe "原生 $Version"
        $r = Invoke-Setup $NextSetup '/P /UPDATE /R'
        Add-Result "$Version → $NextVersion（/P /UPDATE /R）：退出码 0，mode upgrade（$($r.Seconds) 秒）" ($r.Code -eq 0 -and (Any $r.Log 'mode upgrade'))
        Add-Result "$Version → $NextVersion：结束旧进程、重开新进程" (-not (Get-Process -Id $id -ErrorAction SilentlyContinue) -and (Wait-ProcAt $RelExe 20))
        Assert-Installed "升到 $NextVersion" 'Vibe Usage' $NextVersion @($Extra)
        Assert-UserData $before "升到 $NextVersion"
        Stop-ProcsAt $RelExe
        Assert-Wizard $Setup "降级不带参数（已装 $NextVersion）" '(比这个安装包新|newer than this installer)'
        $r = Invoke-Setup $Setup '/S'
        Add-Result "$NextVersion → $Version（/S 降级）：退出码 0，mode downgrade" ($r.Code -eq 0 -and (Any $r.Log 'mode downgrade'))
        Add-Result "降级：新清单没有的 $Extra 和它的空目录已删除" ((Any $r.Log ([regex]::Escape("deleted $Extra"))) -and -not (Test-Path (Join-Path $Rel 'vu-ci-extra')))
        Assert-Installed "降回 $Version" 'Vibe Usage' $Version
        Assert-UserData $before "降回 $Version"
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
    }
    'file-in-use' {
        $r = Invoke-Setup $Setup '/S'
        Set-FakeUserData
        $before = Get-UserData
        $fingerprint = Get-InstallFingerprint 'Vibe Usage'
        # Another process (not ours, so not ended) holds the backend DLL open
        # the way a scanner does: reading, others may read too. Replacing it
        # fails; the app can still load it.
        $dll = Join-Path $Rel 'vibe_ffi.dll'
        $holder = Start-Process pwsh -ArgumentList '-NoProfile', '-Command', "`$f = [IO.File]::Open('$dll', 'Open', 'Read', 'Read'); Start-Sleep 600" -PassThru -WindowStyle Hidden
        Start-Sleep -Seconds 3
        $r = Invoke-Setup $NextSetup '/S'
        Add-Result "占用时 /S：退出码 11（$($r.Seconds) 秒），日志记下被占用的文件" ($r.Code -eq 11 -and (Any $r.Log 'in use: vibe_ffi.dll'))
        Add-Result '占用时 /S：安装目录、登记一点没变（缺文件时不报成功）' ((Get-InstallFingerprint 'Vibe Usage') -eq $fingerprint)
        # Passive (what the app's update does) with the app open and without /R:
        # the dialog says which file; Retry once (the app is gone by then, so
        # that round ends nothing), then Cancel: the app this setup ended
        # comes back, and its backend loads.
        $appPid = Start-AppAt $RelExe "原生 $Version（占用时开着）"
        $shellMark = Get-FileMark $ShellLog
        $mark = Get-LogMark 'Vibe Usage'
        $p = Start-Setup $NextSetup '/P /UPDATE'
        $w = Wait-SetupWindow $p 60 'vibe_ffi\.dll'
        if ($w) { Save-Dialog $w.Hwnd 'file-in-use'; Close-Dialog $w.Hwnd 4 } # IDRETRY
        $w2 = if ($w) { Wait-SetupWindow $p 60 'vibe_ffi\.dll' $w.Hwnd } else { $null }
        if ($w2) { Close-Dialog $w2.Hwnd 2 } # IDCANCEL
        $p.WaitForExit(60000) | Out-Null
        $lines = Read-NewLog 'Vibe Usage' $mark
        $lines | ForEach-Object { Write-Host "      $_" }
        Add-Result "占用时 /P：弹出说明（$($w.Text)），重试一次仍被占用、再点取消，退出码 11" ($w -and $w2 -and $p.ExitCode -eq 11 -and (Count $lines 'in use: vibe_ffi\.dll') -eq 2)
        Add-Result '占用时 /P：第一轮结束了开着的 App，重试那轮已没有可结束的' ((Any $lines 'stop: app 1') -and (Any $lines 'stop: app 0'))
        $back = Wait-ProcAt $RelExe 20
        Add-Result "占用时 /P（不带 /R）：取消后把本次结束的 App 重新打开（原 pid $appPid，现 pid $($back.ProcessId)）" ((Any $lines 'start the installed app again') -and $back -and $back.ProcessId -ne $appPid)
        $ready = if ($back -and $back.ProcessId -ne $appPid) { Wait-AppLine $ShellLog "\[$($back.ProcessId)\] backend: native" $shellMark }
        Add-Result "占用时 /P：重新打开的 App 后端可用（shell.log：$ready）" ($ready -match 'backend: native interface')
        Add-Result '占用时 /P：安装目录、登记一点没变' ((Get-InstallFingerprint 'Vibe Usage') -eq $fingerprint)
        Stop-ProcsAt $RelExe
        Stop-Process -Id $holder.Id -Force
        Start-Sleep -Seconds 2
        $r = Invoke-Setup $NextSetup '/S'
        Add-Result "解除占用后再跑一次：退出码 0" ($r.Code -eq 0)
        Assert-Installed '解除占用后' 'Vibe Usage' $NextVersion @($Extra)
        Assert-UserData $before '文件被占用前后'
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
    }
    'interrupted' {
        Install-Tauri '0.7.10'
        Set-FakeUserData
        $old = Start-AppAt $RelExe 'Tauri 0.7.10'
        $before = Get-UserData
        $r = Invoke-Setup $ExitAfterUnpack '/P /UPDATE /R'
        Add-Result "解压完就中断（测试包退出码 $($r.Code)）：Tauri App 还在运行" ($r.Code -eq 77 -and (Get-Process -Id $old -ErrorAction SilentlyContinue))
        Add-Result '解压完就中断：Tauri 主程序和登记原样' ((Get-FileHash $RelExe -Algorithm SHA256).Hash -eq $script:TauriExeHash -and (Get-ItemProperty "$UninstRoot\Vibe Usage").DisplayVersion -eq '0.7.10')
        $r = Invoke-Setup $ExitAfterMoves '/P /UPDATE /R'
        $have = Get-RelFiles $Rel
        Add-Result "换文件换到一半中断（测试包退出码 $($r.Code)，已有 $($have.Count) 个文件）：登记仍是 0.7.10" ($r.Code -eq 78 -and (Get-ItemProperty "$UninstRoot\Vibe Usage").DisplayVersion -eq '0.7.10')
        $r = Invoke-Setup $Setup ''
        Add-Result "中断后再双击（不带参数）：退出码 0，按更旧版本接管（$($r.Seconds) 秒）" ($r.Code -eq 0 -and (Any $r.Log 'takeover 1'))
        Assert-Installed '中断后补装' 'Vibe Usage' $Version
        Assert-UserData $before '中断后补装'
        Stop-ProcsAt $RelExe
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
    }
    'unpack-failure' {
        # Unpacking fails before anything is replaced; each time the staging
        # folder is cleared, the old app comes back when it should, and the
        # installation stays as it was.
        Install-Tauri '0.7.10'
        Set-FakeUserData 'plain'
        $before = Get-UserData
        $fingerprint = Get-InstallFingerprint 'Vibe Usage' -SkipStaging
        $stage = Join-Path $Rel '.install-staging'
        # 1. A real write failure: a folder sits where vibe_ffi.dll has to be
        #    written in the staging folder, with a file in it held open, so the
        #    installer can neither clear it nor write the DLL.
        $held = Join-Path $stage 'vibe_ffi.dll\held.txt'
        New-Item -ItemType Directory -Force -Path (Split-Path $held) | Out-Null
        $holder = Start-Process pwsh -ArgumentList '-NoProfile', '-Command', "`$f = [IO.File]::Open('$held', 'OpenOrCreate', 'ReadWrite', 'None'); Start-Sleep 600" -PassThru -WindowStyle Hidden
        Start-Sleep -Seconds 3
        # Passive, as the app's update runs it (the old app has quit already).
        $mark = Get-LogMark 'Vibe Usage'
        $p = Start-Setup $Setup '/P /UPDATE /R'
        $w = Wait-SetupWindow $p 120 "(couldn't unpack|没能完整解压)"
        $app = Wait-ProcAt $RelExe 5
        if ($w) { Save-Dialog $w.Hwnd 'unpack-failure'; Close-MessageBox $w.Hwnd $p }
        $p.WaitForExit(30000) | Out-Null
        $lines = Read-NewLog 'Vibe Usage' $mark
        $lines | ForEach-Object { Write-Host "      $_" }
        $left = @(Get-ChildItem $stage -Recurse -Force | ForEach-Object { $_.FullName.Substring($stage.Length + 1) })
        Add-Result "解压时写入失败（/P /UPDATE /R）：没有 NSIS 的中止/重试框，只说一句（$($w.Text)），退出码 13" ($w -and $p.ExitCode -eq 13 -and (Any $lines 'unpacked files incomplete: vibe_ffi\.dll'))
        Add-Result "解压时写入失败：已解出的文件和目录都清掉了（暂存目录只剩占位的 $($left -join ', ')）" ($left.Count -eq 2 -and $left -contains 'vibe_ffi.dll' -and $left -contains 'vibe_ffi.dll\held.txt')
        Add-Result "解压时写入失败：提示弹出前就把原来的 Tauri App 拉起来（pid $($app.ProcessId)）" ((Any $lines 'start the installed app again') -and $app)
        Add-Result '解压时写入失败：安装目录（暂存目录以外）和登记一点没变' ((Get-InstallFingerprint 'Vibe Usage' -SkipStaging) -eq $fingerprint)
        Stop-ProcsAt $RelExe
        $r = Invoke-Setup $Setup '/S'
        $left = @(Get-ChildItem $stage -Recurse -Force | ForEach-Object { $_.FullName.Substring($stage.Length + 1) })
        Add-Result "解压时写入失败（/S）：不弹窗，退出码 13，暂存目录只剩占位的目录和文件（$($left -join ', ')）" ($r.Code -eq 13 -and $left.Count -eq 2)
        Add-Result '解压时写入失败（/S）：安装一点没变' ((Get-InstallFingerprint 'Vibe Usage' -SkipStaging) -eq $fingerprint)
        Stop-Process -Id $holder.Id -Force
        Start-Sleep -Seconds 2
        Remove-Item $stage -Recurse -Force
        # 2. Not enough disk space (the test build asks for 2 TB more): said
        #    before unpacking anything.
        $mark = Get-LogMark 'Vibe Usage'
        $p = Start-Setup $NoSpaceSetup '/P /UPDATE /R'
        $w = Wait-SetupWindow $p 60 '(Not enough disk space|磁盘空间不够)'
        $app = Wait-ProcAt $RelExe 5
        if ($w) { Save-Dialog $w.Hwnd 'no-space'; Close-MessageBox $w.Hwnd $p }
        $p.WaitForExit(30000) | Out-Null
        $lines = Read-NewLog 'Vibe Usage' $mark
        $lines | ForEach-Object { Write-Host "      $_" }
        $spaceLog = $lines
        Add-Result "空间不足：解压前就说明（$($w.Text)），退出码 15，没建暂存目录" ($w -and $p.ExitCode -eq 15 -and (Any $lines 'not enough space') -and -not (Test-Path $stage))
        Add-Result "空间不足：把原来的 Tauri App 拉起来（pid $($app.ProcessId)）" ((Any $lines 'start the installed app again') -and $app)
        Add-Result '空间不足：安装一点没变' ((Get-InstallFingerprint 'Vibe Usage') -eq $fingerprint)
        Stop-ProcsAt $RelExe
        # 3. NSIS aborts the section itself while unpacking (a write failing
        #    halfway); silent runs recover at once.
        $r = Invoke-Setup $UnpackAbortSetup '/S /R'
        Add-Result "NSIS 中止解压（/S /R）：退出码 13，走恢复（$(($r.Log | Select-Object -Last 2) -join ' / ')）" ($r.Code -eq 13 -and (Any $r.Log 'test build: abort while unpacking') -and (Any $r.Log 'unpacking failed'))
        Add-Result 'NSIS 中止解压：暂存目录清掉了' (-not (Test-Path $stage))
        Add-Result "NSIS 中止解压：带 /R 时把原来的 Tauri App 拉起来" ((Any $r.Log 'start the installed app again') -and (Wait-ProcAt $RelExe 20))
        Add-Result 'NSIS 中止解压：安装一点没变' ((Get-InstallFingerprint 'Vibe Usage') -eq $fingerprint)
        Stop-ProcsAt $RelExe
        $r = Invoke-Setup $Setup '/S'
        Add-Result '之后再跑一次：退出码 0' ($r.Code -eq 0)
        Assert-Installed '之后再跑一次' 'Vibe Usage' $Version
        $payloadKb = (Get-ItemProperty "$UninstRoot\Vibe Usage").EstimatedSize
        $combinedKb = 2000000000L + [long][math]::Floor(2 * $payloadKb * 11 / 10)
        Add-Result '同卷预检合计两份解压大小及一成余量' (Any $spaceLog "^not enough space for temp and staging: \d+ KB free, $combinedKb KB needed$")
        Assert-LowTempSpace
        Assert-UserData $before '解压失败前后'
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载' 'Vibe Usage' $log
    }
    'old-windows' {
        # The test build demands a build number above any Windows, as on a
        # computer below 1809.
        Install-Tauri '0.7.10'
        Set-FakeUserData 'plain'
        $before = Get-UserData
        $fingerprint = Get-InstallFingerprint 'Vibe Usage'
        # 1. The updater has quit already: the app comes back at once, while the message is still up.
        $mark = Get-LogMark 'Vibe Usage'
        $p = Start-Setup $MinBuildSetup '/P /UPDATE /R'
        $w = Wait-SetupWindow $p 30
        $app = Wait-ProcAt $RelExe 15
        if ($w) { Save-Dialog $w.Hwnd 'refused'; Close-MessageBox $w.Hwnd $p }
        $p.WaitForExit(30000) | Out-Null
        $lines = Read-NewLog 'Vibe Usage' $mark
        $lines | ForEach-Object { Write-Host "      $_" }
        Add-Result "低于拒装线（/P /UPDATE /R，旧 App 已退出）：一句话说明（$($w.Text)），退出码 10" ($w -and $p.ExitCode -eq 10 -and (Any $lines 'refused'))
        Add-Result "低于拒装线：提示还开着时就把原来的 Tauri App 拉起来（pid $($app.ProcessId)）" ([bool]$app)
        Add-Result '低于拒装线：安装目录、登记一点没变' ((Get-InstallFingerprint 'Vibe Usage') -eq $fingerprint)
        # 2. The old app is still on its way out (the 0.7.x updaters quit after
        #    starting the installer, up to about 5 s): it comes back once gone.
        $old = (Get-ProcsAt $RelExe | Select-Object -First 1).ProcessId
        $mark = Get-LogMark 'Vibe Usage'
        $p = Start-Setup $MinBuildSetup '/P /UPDATE /R'
        $w = Wait-SetupWindow $p 30 '(requires 64-bit Windows|需要 Windows)'
        Start-Process pwsh -ArgumentList '-NoProfile', '-Command', "Start-Sleep -Seconds 4; Stop-Process -Id $old -Force" -WindowStyle Hidden | Out-Null
        if ($w) { Close-MessageBox $w.Hwnd $p }
        $p.WaitForExit(30000) | Out-Null
        $lines = Read-NewLog 'Vibe Usage' $mark
        $lines | ForEach-Object { Write-Host "      $_" }
        $now = @(Get-ProcsAt $RelExe)
        $stillRunning = [array]::IndexOf($lines, 'the installed app is still running; left as it is')
        $restarted = [array]::IndexOf($lines, 'start the installed app again')
        Add-Result "低于拒装线、旧 App 延迟退出：先记录仍在运行，再记录重新启动；退出码 10，原 pid $old，现 pid $($now.ProcessId -join ',')" ($w -and $p.ExitCode -eq 10 -and $stillRunning -ge 0 -and $restarted -gt $stillRunning -and $now.Count -eq 1 -and $now[0].ProcessId -ne $old)
        # 3. A copy the user keeps open (double-click while it runs): left alone, no second copy.
        $keep = (Get-ProcsAt $RelExe | Select-Object -First 1).ProcessId
        $mark = Get-LogMark 'Vibe Usage'
        $p = Start-Setup $MinBuildSetup ''
        $w = Wait-SetupWindow $p 30
        if ($w) { Close-MessageBox $w.Hwnd $p }
        $p.WaitForExit(30000) | Out-Null
        $lines = Read-NewLog 'Vibe Usage' $mark
        $lines | ForEach-Object { Write-Host "      $_" }
        $now = @(Get-ProcsAt $RelExe)
        Add-Result "低于拒装线（不带参数，App 正常开着）：退出码 10，等过仍在运行就保留，不多开（pid $keep → $($now.ProcessId -join ',')）" ($p.ExitCode -eq 10 -and (Any $lines 'still running; left as it is') -and $now.Count -eq 1 -and $now[0].ProcessId -eq $keep)
        Stop-ProcsAt $RelExe
        $r = Invoke-Setup $MinBuildSetup '/S'
        Start-Sleep -Seconds 3
        Add-Result '低于拒装线（单独 /S）：不弹窗，退出码 10，不拉起 App' ($r.Code -eq 10 -and -not (Get-ProcsAt $RelExe).Count)
        Add-Result '低于拒装线：三次之后安装仍原样' ((Get-InstallFingerprint 'Vibe Usage') -eq $fingerprint)
        Assert-UserData $before '低于拒装线'
    }
    'external-test' {
        $r = Invoke-Setup $Setup '/S'
        $r2 = Invoke-Setup $TestSetup '/S' 'Vibe Usage Test'
        Add-Result '正式版和外测版各自静默安装：退出码都是 0' ($r.Code -eq 0 -and $r2.Code -eq 0)
        Assert-Installed '正式版' 'Vibe Usage' $Version
        Assert-Installed '外测版' 'Vibe Usage Test' $Version
        Assert-Shortcuts '外测版' 'Vibe Usage Test' $true $true
        Set-FakeUserData
        Set-RunValue 'Vibe Usage Test' $TstExe 'plain'
        $before = Get-UserData
        $relPid = Start-AppAt $RelExe '正式版'
        $tstPid = Start-AppAt $TstExe '外测版'
        $ready = Wait-AppLine $TestShellLog "\[$tstPid\] backend: native"
        Add-Result '外测版启动：只给本身份的旧自启路径加引号' (
            (Get-RunValue 'Vibe Usage Test') -eq "`"$TstExe`" --autostart" -and (Get-RunValue 'Vibe Usage') -eq $before['开机自启 Run'] -and
            (Get-UserData)['任务管理器启用项'] -eq $before['任务管理器启用项'])
        Add-Result '外测版首次启动：独立漫游设置和本地外壳日志' (
            (Test-Path "$Roaming.external-test\settings.json") -and $ready -match 'backend: native interface' -and
            -not (Any (Read-FileFrom $ShellLog 0) "\[$tstPid\]"))
        $entries = @(Read-FileFrom "$LocalData.external-test\Test Diagnostics\diagnostics.jsonl" 0 | ForEach-Object { $_ | ConvertFrom-Json })
        if ($Expected.appBuild) {
            $wrongBuild = @($entries | Where-Object {
                $_.appVersion -ne $Version -or $_.appBuild -ne $Expected.appBuild -or $_.appCommit -ne $Expected.appCommit
            })
            Add-Result '每条外测诊断匹配安装包的版本、Actions 构建号和提交' ($entries.Count -gt 0 -and $wrongBuild.Count -eq 0)
        }
        Add-Result '外测 DLL 将测试诊断写入自己的本地目录' (
            ($entries.buildKind -contains 'external-test') -and
            -not (Test-Path "$LocalData\Test Diagnostics\diagnostics.jsonl"))
        Assert-SecondStart $RelExe $relPid $ShellLog
        Assert-SecondStart $TstExe $tstPid $TestShellLog
        $relFp = Get-InstallFingerprint 'Vibe Usage'
        $r = Invoke-Setup $TestSetup '/P /UPDATE' 'Vibe Usage Test'
        Add-Result '更新外测版：正式版进程不受影响' ($r.Code -eq 0 -and (Get-Process -Id $relPid -ErrorAction SilentlyContinue) -and (Any $r.Log 'stop: app 1'))
        Assert-GracefulExit $r.Log $TestShellLog $tstPid
        $log = Invoke-Uninstall 'Vibe Usage Test'
        Assert-Uninstalled '卸载外测版' 'Vibe Usage Test' $log
        Add-Result '卸载外测版：正式版进程、文件、登记都不受影响' ((Get-Process -Id $relPid -ErrorAction SilentlyContinue) -and (Get-InstallFingerprint 'Vibe Usage') -eq $relFp)
        Add-Result '卸载外测版：只删指向外测版的开机自启项' (-not (Get-RunValue 'Vibe Usage Test') -and (Get-RunValue 'Vibe Usage') -eq $before['开机自启 Run'])
        $r2 = Invoke-Setup $TestSetup '/S' 'Vibe Usage Test'
        Set-RunValue 'Vibe Usage' $TstExe 'bare'
        Set-ItemProperty $ApprovedKey -Name 'Vibe Usage' -Value $DisabledApproval -Type Binary
        $tstPid = Start-AppAt $TstExe '外测版'
        $ready = Wait-AppLine $TestShellLog "\[$tstPid\] backend: native"
        $approval = Get-ItemProperty $ApprovedKey
        $moved = $approval.'Vibe Usage Test'
        Add-Result '旧外测自启登记改名，原样保留任务管理器的禁用记录' (
            $ready -and (Get-RunValue 'Vibe Usage Test') -eq "`"$TstExe`" --autostart" -and
            -not (Get-RunValue 'Vibe Usage') -and $null -eq $approval.'Vibe Usage' -and
            $moved -and [Convert]::ToHexString($moved) -eq [Convert]::ToHexString($DisabledApproval))
        # Restore the legacy name to exercise both uninstallers' path checks.
        Set-RunValue 'Vibe Usage' $TstExe
        $tstFp = Get-InstallFingerprint 'Vibe Usage Test'
        $r = Invoke-Setup $Setup '/S'
        Add-Result '重装正式版：外测版进程不受影响' ($r.Code -eq 0 -and (Get-Process -Id $tstPid -ErrorAction SilentlyContinue))
        Assert-GracefulExit $r.Log $ShellLog $relPid
        $log = Invoke-Uninstall 'Vibe Usage'
        Assert-Uninstalled '卸载正式版' 'Vibe Usage' $log
        Add-Result '卸载正式版：外测版进程、文件、登记都不受影响' ((Get-Process -Id $tstPid -ErrorAction SilentlyContinue) -and (Get-InstallFingerprint 'Vibe Usage Test') -eq $tstFp)
        Add-Result '卸载正式版：同名但指向外测版的开机自启项保留' ((Get-RunValue 'Vibe Usage') -eq "`"$TstExe`" --autostart")
        try {
            [VuInst]::HangTray((Find-Window 'VibeUsage.Test.Native.TrayHost'), $tstPid)
            $log = Invoke-Uninstall 'Vibe Usage Test'
            Add-Result '托盘线程无响应：已发请求，等到超时后才强制结束同一进程' (
                (Any $log "^requested quit from pid $tstPid$") -and (Any $log "^quit timed out for pid $tstPid$") -and
                (Any $log "^ended pid $tstPid .*terminate 1, wait 0$") -and -not (Get-Process -Id $tstPid -ErrorAction SilentlyContinue))
        } finally { Stop-ProcsAt $TstExe }
        Assert-Uninstalled '最后卸载外测版' 'Vibe Usage Test' $log
        Add-Result '最后卸载外测版：指向它的同名开机自启项也删除' (-not (Get-RunValue 'Vibe Usage'))
    }
    default { throw "unknown scenario $Scenario" }
}
} catch {
    Add-Result "场景脚本出错：$($_.Exception.Message)" $false @($_.ScriptStackTrace)
} finally {
    foreach ($log in $Logs.Values) { if (Test-Path $log) { Copy-Item $log $OutDir } }
    Write-Summary (Join-Path $OutDir 'results.json')
}
$failed = @($script:Results | Where-Object { -not $_.Pass }).Count
if ($failed) { Write-Host "::error::$failed check(s) failed in $Scenario"; exit 1 }
