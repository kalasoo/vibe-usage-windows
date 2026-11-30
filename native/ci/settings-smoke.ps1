# Drives the settings window with real (injected) pointer and keyboard input
# on the fake backend and judges each step from the app's log and UI
# Automation (the names Narrator reads): every page's names and keyboard
# focus, ↑ ↓ between pages, a card switch moving its row, the 「没检测到代理时」
# menu by keyboard and Esc, ZCode's key saved and removed, the Cursor sign-in
# started and cancelled, dragging a row, the reset confirmation, 复制诊断信息
# (the clipboard holds what the preview shows), 检查更新…, and the panel's
# entry points landing on the right page. Runner only (see common.ps1).
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [Parameter(Mandatory = $true)][string]$OutDir
)

. "$PSScriptRoot/common.ps1"
$script:Exe = Join-Path $AppDir 'vibe-usage-app.exe'
$shots = Join-Path $OutDir 'settings-smoke'
$logDir = Join-Path $OutDir 'logs-settings-smoke'
New-Item -ItemType Directory -Force -Path $shots, $logDir | Out-Null
$log = Join-Path $logDir 'shell.log'
$rectFile = Join-Path $shots 'settings-rect.txt'
$panelRect = Join-Path $shots 'panel-rect.txt'
Use-Log $log
Set-Resolution @('1920x1200', '1920x1080')
Set-DarkTheme
$SettingsTitle = 'Vibe Usage 设置'

function Elements([int]$ProcessId, [string]$Window = $SettingsTitle) {
    $file = Join-Path $shots 'uia.txt'
    Remove-Item $file -ErrorAction SilentlyContinue
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/ui-elements.ps1" -ProcessId $ProcessId -OutFile $file -WindowName $Window 2>&1 | ForEach-Object { Write-Host "uia: $_" }
    if (-not (Test-Path $file)) { return @() }
    return @(Get-Content $file -Encoding utf8 | ForEach-Object {
        $f = $_.Split("`t")
        [pscustomobject]@{ Type = $f[0]; Name = $f[1]; X = [int]$f[2]; Y = [int]$f[3]; W = [int]$f[4]; H = [int]$f[5]; Enabled = $f[6] -eq 'True'; Focusable = $f[7] -eq 'True' }
    })
}
function Find($List, [string]$Pattern) { return $List | Where-Object { $_.Name -match $Pattern } | Select-Object -First 1 }
# A label and its button can share a name: the control (button, toggle, radio button, field).
function Ctl($List, [string]$Pattern) { return $List | Where-Object { $_.Type -in @('Button', 'RadioButton', 'CheckBox', 'Edit') -and $_.Name -match $Pattern } | Select-Object -First 1 }
function Center($E) { return @([int]($E.X + $E.W / 2), [int]($E.Y + $E.H / 2)) }
function Tap($E) { if ($E) { $c = Center $E; Click $c[0] $c[1]; Pump 900 } else { Write-Host 'tap: element not found' } }
function Shot([string]$Name) {
    $n = Read-Numbers $rectFile
    if ($n) { Save-Window $n[0] @([int]$n[5], [int]$n[6], [int]$n[7], [int]$n[8]) (Join-Path $shots "$Name.png") | Out-Null }
}
function Type-Text([string]$Text) {
    foreach ($ch in $Text.ToUpperInvariant().ToCharArray()) { Key ([byte][char]$ch); Pump 40 }
}
function Drag([int[]]$From, [int[]]$To) {
    Move-Cursor $From[0] $From[1]
    Pump 200
    [VuNative]::mouse_event(0x02, 0, 0, 0, [UIntPtr]::Zero)
    Pump 150
    for ($i = 1; $i -le 14; $i++) {
        Move-Cursor ([int]($From[0] + ($To[0] - $From[0]) * $i / 14)) ([int]($From[1] + ($To[1] - $From[1]) * $i / 14))
        Pump 40
    }
    Pump 250
    [VuNative]::mouse_event(0x04, 0, 0, 0, [UIntPtr]::Zero)
    Pump 800
}
function Start-Settings([string]$Scene) {
    Stop-App
    Remove-Item $rectFile -ErrorAction SilentlyContinue
    $p = Start-App @("--test-settings=$Scene", "--test-settings-rect-file=$rectFile", "--test-log-dir=$logDir")
    $end = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Path $rectFile) -and [DateTime]::UtcNow -lt $end) { Pump 200 }
    Pump 2000
    New-LogLines | Out-Null
    return $p
}
function Show-Ui($Ui) {
    $Ui | Where-Object { $_.Type -ne 'Text' } | ForEach-Object { Write-Host ("  {0,-12} {1}  ({2},{3} {4}x{5}) enabled={6} focusable={7}" -f $_.Type, $_.Name, $_.X, $_.Y, $_.W, $_.H, $_.Enabled, $_.Focusable) }
}

# --- 订阅配额 -------------------------------------------------------------------------------
$proc = Start-Settings 'quotas'
$ui = Elements $proc.Id
Show-Ui $ui
$names = @('^通用$', '^订阅配额$', '^数据同步$', '^数据目录$', '^关于$', '^重新检测$', '^Claude 面板卡片$', '^Codex 面板卡片$', '^Cursor 面板卡片$',
    '^Grok 面板卡片$', '^ZCode 面板卡片$', '^OpenCode Go 面板卡片$', '^展开 Cursor$', '^展开 ZCode$', '^没检测到代理时，自动判断（推荐）$')
$missing = @($names | Where-Object { -not (Find $ui $_) })
Add-Result "S1 讲述人名字：五个页面、重新检测、每家的面板卡片开关、ZCode 和 Cursor 的展开、没检测到代理时，缺 $($missing.Count) 个" ($missing.Count -eq 0) $missing
$unfocusable = @($names | ForEach-Object { Ctl $ui $_ } | Where-Object { -not $_ -or -not $_.Focusable } | ForEach-Object { if ($_) { $_.Name } else { '(not a control)' } })
Add-Result 'S2 这些控件都能用键盘聚焦' ($unfocusable.Count -eq 0) $unfocusable
$texts = @($ui | Where-Object { $_.Type -eq 'Text' } | ForEach-Object { $_.Name })
Add-Result 'S3 表格照 Mac 样例：4 / 8 已开启、未开启、需 Key、未检测到' ((@('4 / 8 已开启 · 拖动排序', '未开启', '需 Key', '未检测到') | Where-Object { -not ($texts -join '|').Contains($_) }).Count -eq 0) ($texts | Select-Object -First 40)

# A card switch moves its row into the other group.
Tap (Ctl $ui '^Grok 面板卡片$')
$l = New-LogLines
$ui = Elements $proc.Id
$grok = Ctl $ui '^Grok 面板卡片$'; $opencode = Ctl $ui '^OpenCode Go 面板卡片$'
Add-Result 'S4 关掉 Grok 的面板卡片：剩 3 家，Grok 一行移到「未开启」最后' ((Find $ui '3 / 8 已开启') -and $grok -and $opencode -and $grok.Y -gt $opencode.Y) $l
Tap $grok
$l = New-LogLines
$ui = Elements $proc.Id
$grok = Ctl $ui '^Grok 面板卡片$'; $off = Find $ui '^未开启$'
Add-Result 'S4b 再打开：回到已开启一组' ((Find $ui '4 / 8 已开启') -and $grok -and $off -and $grok.Y -lt $off.Y) $l

# Dragging Codex below Cursor (inside the enabled group).
$codex = Ctl $ui '^Codex 面板卡片$'; $cursor = Ctl $ui '^Cursor 面板卡片$'
if ($codex -and $cursor) {
    Drag @([int]($codex.X - 260), [int]($codex.Y + $codex.H / 2)) @([int]($cursor.X - 260), [int]($cursor.Y + $cursor.H / 2 + 8))
}
$ui = Elements $proc.Id
$codex = Ctl $ui '^Codex 面板卡片$'; $cursor = Ctl $ui '^Cursor 面板卡片$'; $grok = Ctl $ui '^Grok 面板卡片$'
Add-Result 'S5 拖动 Codex 到 Cursor 下面：排序写进设置' ($codex -and $cursor -and $grok -and $cursor.Y -lt $codex.Y -and $codex.Y -lt $grok.Y) (New-LogLines)
Shot 'quotas-after-drag'

# 没检测到代理时: open, ↓, Enter; then open and Esc.
Tap (Ctl $ui '^没检测到代理时，')
Pump 600
Shot 'egress-menu-open'
Key 0x28; Pump 200; Key 0x0D; Pump 900
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'S6 没检测到代理时：点开菜单，↓ 回车选「暂停读取」，写进设置' ((Any $l 'settings egress menu opened') -and [bool](Ctl $ui '^没检测到代理时，暂停读取$')) $l
Tap (Ctl $ui '^没检测到代理时，')
Pump 600
Key 0x28; Pump 200; Key 0x1B; Pump 700
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'S7 菜单按 Esc 收起，不改设置' ((Any $l 'settings egress menu closed') -and [bool](Ctl $ui '^没检测到代理时，暂停读取$')) $l

# ZCode: open the row, type a key, Enter; then 移除.
Tap (Ctl $ui '^展开 ZCode$')
$ui = Elements $proc.Id
Tap (Ctl $ui '^Z\.ai（海外）$')
$ui = Elements $proc.Id
$overseas = [bool](Ctl $ui '^保存 Z\.ai API Key$')
$field = Ctl $ui '^粘贴 API Key$'
Tap $field
Type-Text 'fixturekey'
Key 0x0D; Pump 1000
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'S8 ZCode：切到 Z.ai，回车保存后显示「Key 已保存」和更换、移除' ($overseas -and (Find $ui '^Key 已保存$') -and (Ctl $ui '^更换$') -and [bool](Ctl $ui '^移除 ZCode Key$')) $l
Shot 'zcode-saved'
Tap (Ctl $ui '^移除 ZCode Key$')
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'S9 移除 Key：回到输入框' ((Any $l 'settings: zcode key remove') -and [bool](Find $ui '^粘贴 API Key$')) $l

# Cursor: open the row, 登录, 取消.
Tap (Ctl $ui '^展开 Cursor$')
$ui = Elements $proc.Id
Tap (Ctl $ui '^登录 Cursor$')
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'S10 Cursor：登录后显示等浏览器确认和「取消」' ((Find $ui '^请在浏览器里确认') -and [bool](Ctl $ui '^取消 Cursor$')) $l
Shot 'cursor-waiting'
Tap (Ctl $ui '^取消 Cursor$')
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'S11 取消登录' ((Ctl $ui '^登录 Cursor$') -and -not (Ctl $ui '^取消 Cursor$')) $l

# ↑ ↓ between pages.
$ui = Elements $proc.Id
Tap (Ctl $ui '^数据同步$')
Key 0x28; Pump 800
$l1 = New-LogLines
Key 0x26; Pump 800
$l2 = New-LogLines
Add-Result 'S12 侧边栏：点数据同步，↓ 到数据目录，↑ 回来' ((Any $l1 'settings page sync') -and (Any $l1 'settings page directories') -and (Any $l2 'settings page sync')) ($l1 + $l2)

# --- 数据同步: reset asks first ------------------------------------------------------------
$proc = Start-Settings 'sync'
$ui = Elements $proc.Id
Show-Ui $ui
$names = @('^重新链接$', '^重置…$', '^正常 · 26 分钟前$', '^最近 10 次同步，失败 0 次$', '^vbu_k3f9\.\.\.a41c$')
$missing = @($names | Where-Object { -not (Find $ui $_) })
Add-Result "S13 数据同步的讲述人名字：Key、重新链接、重置、同步状态、十次记录，缺 $($missing.Count) 个" ($missing.Count -eq 0) $missing
Tap (Ctl $ui '^重置…$')
Pump 600
$ui = Elements $proc.Id
$asked = [bool](Find $ui '确定要重置配置吗')
Shot 'reset-dialog'
Key 0x1B; Pump 800
$l = New-LogLines
Add-Result 'S14 重置先问一句，Esc 取消' ($asked -and (Any $l 'settings: reset asked') -and (Any $l 'settings: reset cancelled') -and -not (Any $l 'settings: reset$')) $l
$ui = Elements $proc.Id
Tap (Ctl $ui '^重新链接$')
$ui = Elements $proc.Id
$hadCode = [bool](Find $ui '^WDJB-MJHT$')
Tap (Ctl $ui '^重置…$')
Pump 600
Tap (Elements $proc.Id | Where-Object { $_.Type -eq 'Button' -and $_.Name -eq '重置' } | Select-Object -First 1)
Pump 800
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'S15 等待验证码时确认重置：验证码消失，按钮变成「链接」' ($hadCode -and (Ctl $ui '^链接$') -and -not (Find $ui '^WDJB-MJHT$') -and -not (Ctl $ui '^取消$')) $l
Shot 'after-reset'

# --- 关于: diagnostics on a click, the clipboard is what the preview shows --------------------
$proc = Start-Settings 'about'
New-LogLines | Out-Null
Set-Clipboard -Value 'before'
$ui = Elements $proc.Id
Show-Ui $ui
$before = Get-Content $log -Encoding utf8 | Where-Object { $_ -match 'diagnostics collecting' }
Add-Result 'S16 打开关于时不收集诊断' (@($before).Count -eq 0)
Tap (Ctl $ui '^预览版$')
$ui = Elements $proc.Id
Add-Result 'S16a 选预览后显示通道说明和自动检查开关' ((Find $ui '^同时接收公测版和正式版。$') -and (Ctl $ui '^自动检查更新$'))
Tap (Ctl $ui '^稳定版$')
$ui = Elements $proc.Id
Add-Result 'S16b 切回稳定后说明保留当前版本，切换未检查更新' (
    (Find $ui '^保留当前版本，等更新的正式版。$') -and -not (Any (New-LogLines) 'settings: check for update'))
Tap (Ctl $ui '^复制诊断信息$')
Pump 800
$l = New-LogLines
$clip = (Get-Clipboard -Raw)
$ui = Elements $proc.Id
$preview = @($ui | Where-Object { $_.Type -eq 'Text' -and $_.Name -match '^Vibe Usage 原生版诊断报告' })
# ui-elements.ps1 writes a name's line breaks as \n (one element per line).
$same = $preview.Count -gt 0 -and $clip -and ($clip.Replace("`r", '').Trim().Replace("`n", '\n') -eq $preview[0].Name.Trim())
Add-Result "S17 点复制诊断信息：收集一次、写明原生版，剪贴板和下方预览是同一份（预览 $($preview.Count) 处）" ((Count $l 'settings: diagnostics collecting') -eq 1 -and $same -and [bool](Find $ui '^已复制诊断信息$')) $l
Shot 'about-copied'
Tap (Ctl $ui '^检查更新…$')
Pump 800
$l = New-LogLines
$texts = @(Elements $proc.Id | Where-Object { $_.Type -eq 'Text' } | ForEach-Object { $_.Name })
Add-Result 'S18 检查更新：只在点了以后，答复写在版本下面' ((Any $l 'settings: check for update') -and ($texts -contains '已是最新版本')) $l

# --- entry points from the panel ------------------------------------------------------------------
Stop-App
Remove-Item $rectFile, $panelRect -ErrorAction SilentlyContinue
$proc = Start-App @('--fake-backend', '--test-pin', '--test-demo=state-cursor-signin-detail', "--test-rect-file=$panelRect", "--test-settings-rect-file=$rectFile", "--test-log-dir=$logDir")
$end = [DateTime]::UtcNow.AddSeconds(15)
while (-not (Test-Path $panelRect) -and [DateTime]::UtcNow -lt $end) { Pump 200 }
Pump 1500
New-LogLines | Out-Null
$panel = Elements $proc.Id 'Vibe Usage'
Tap (Ctl $panel '^需要登录 Cursor$')
Pump 1200
$l = New-LogLines
$ui = Elements $proc.Id
$login = Ctl $ui '^登录 Cursor$'
$rect = Read-Numbers $rectFile
Add-Result 'S19 面板的「需要登录 Cursor」：设置停在订阅配额，展开的登录按钮在窗口内' ((Ctl $ui '^收起 Cursor$') -and $login -and $rect -and $login.Y -ge $rect[2] -and ($login.Y + $login.H) -le ($rect[2] + $rect[4])) $l
Shot 'from-cursor-card'
if ((Get-Content $log -Encoding utf8 | Where-Object { $_ -match 'unhandled|launch failed' }).Count -gt 0) { Add-Result 'S20 日志里没有未处理的异常' $false }
$valuePattern = 'settings:?.* (?:on|off)$|settings.*egress.*\b(?:Auto|Pause|Allow)\b|settings.*zcode region.*\b(?:BigModel|ZAi)\b|fixturekey|WDJB-MJHT'
Add-Result 'S21 外壳日志不含开关值、出口策略、ZCode 区域、样例 Key 或验证码' (-not (Select-String -Path $log -Pattern $valuePattern -Quiet))
Stop-App

Write-Summary (Join-Path $shots 'settings-smoke.json')
if ($script:Results | Where-Object { -not $_.Pass }) { exit 1 }
