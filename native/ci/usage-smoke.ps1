# Drives 近期消耗 and 展开详情 with real (injected) pointer and keyboard input
# on the fake backend and judges each step from the app's log and UI
# Automation (what Narrator reads): Narrator names, picking a period, the
# big number's unit, making a row the big number, the curve's hover, the
# filter menu (a tool, Esc closing only the menu), custom dates, 展开详情,
# a card's Token / 费用 switch, 「其余 N 个」 and a click outside it, and the
# tool locked inside a subscription. Runner only (see common.ps1).
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [Parameter(Mandatory = $true)][string]$OutDir
)

. "$PSScriptRoot/common.ps1"
$script:Exe = Join-Path $AppDir 'vibe-usage-app.exe'
$shots = Join-Path $OutDir 'usage-smoke'
$logDir = Join-Path $OutDir 'logs-usage-smoke'
New-Item -ItemType Directory -Force -Path $shots, $logDir | Out-Null
$log = Join-Path $logDir 'shell.log'
$rectFile = Join-Path $shots 'panel-rect.txt'
Use-Log $log
Set-Resolution @('1920x1200', '1920x1080')
Set-DarkTheme

function Any([string[]]$Lines, [string]$Pattern) { return [bool]($Lines | Where-Object { $_ -match $Pattern }) }
function Elements([int]$ProcessId) {
    $file = Join-Path $shots 'uia.txt'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot/ui-elements.ps1" -ProcessId $ProcessId -OutFile $file 2>&1 | ForEach-Object { Write-Host "uia: $_" }
    if (-not (Test-Path $file)) { return @() }
    return @(Get-Content $file -Encoding utf8 | ForEach-Object {
        $f = $_.Split("`t")
        [pscustomobject]@{ Type = $f[0]; Name = $f[1]; X = [int]$f[2]; Y = [int]$f[3]; W = [int]$f[4]; H = [int]$f[5]; Enabled = $f[6] -eq 'True'; Focusable = $f[7] -eq 'True' }
    })
}
function Find($List, [string]$Pattern) { return $List | Where-Object { $_.Name -match $Pattern } | Select-Object -First 1 }
function FindButton($List, [string]$Pattern) { return $List | Where-Object { $_.Type -eq 'Button' -and $_.Name -match $Pattern } | Select-Object -First 1 }
function Center($E) { return @([int]($E.X + $E.W / 2), [int]($E.Y + $E.H / 2)) }
function Tap($E) { if ($E) { $c = Center $E; Click $c[0] $c[1]; Pump 700 } }
function Has-LabelTail($List, $Button, [string]$Tail) {
    return [bool]($Button -and ($List | Where-Object {
        $_.Type -eq 'Text' -and $_.Name -eq $Tail -and
        $_.X -ge $Button.X -and ($_.X + $_.W) -le ($Button.X + $Button.W) -and
        $_.Y -ge $Button.Y -and ($_.Y + $_.H) -le ($Button.Y + $Button.H)
    }))
}
function Shot([string]$Name) {
    $n = Read-Numbers $rectFile
    if ($n) { Save-Window $n[0] @([int]$n[1], [int]$n[2], [int]$n[3], [int]$n[4]) (Join-Path $shots "$Name.png") | Out-Null }
}
function Start-Scene([string]$Scene) {
    Stop-App
    Remove-Item $rectFile -ErrorAction SilentlyContinue
    $p = Start-App @('--fake-backend', '--test-pin', "--test-demo=$Scene", "--test-rect-file=$rectFile", "--test-log-dir=$logDir")
    $end = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Path $rectFile) -and [DateTime]::UtcNow -lt $end) { Pump 200 }
    Pump 1500
    New-LogLines | Out-Null
    return $p
}

# --- 134a: today ----------------------------------------------------------------------------
$proc = Start-Scene '134a'
$ui = Elements $proc.Id
$ui | Where-Object { $_.Type -eq 'Button' } | ForEach-Object { Write-Host ("  {0}  ({1},{2} {3}x{4}) enabled={5}" -f $_.Name, $_.X, $_.Y, $_.W, $_.H, $_.Enabled) }
$names = @('^预估费用 \$41\.20$', '^Token 65\.5M$', '^活跃 3h 12m$', '^今天$', '^24H$', '^7D$', '^30D$', '^90D$', '^筛选$', '^展开详情$')
$missing = @($names | Where-Object { -not (Find $ui $_) })
Add-Result "U1 讲述人名字：大数字、小数字、周期、筛选、展开详情都在，缺 $($missing.Count) 个" ($missing.Count -eq 0) $missing
$texts = @($ui | Where-Object { $_.Type -eq 'Text' } | ForEach-Object { $_.Name })
Add-Result 'U2 当日数字照 Mac 样例：$ 41.20、65.5M、3h 12m、4h 28m，坐标 9:00 和「现在」' ((@('$ 41.20', '65.5M', '3h 12m', '4h 28m', '现在', '$9.4') | Where-Object { $texts -notcontains $_ }).Count -eq 0) ($texts | Select-Object -First 30)

# The curve's hover.
$tokenRow = FindButton $ui '^Token 65\.5M$'
$hero = Find $ui '^预估费用 '
if ($hero) {
    Move-Cursor ($hero.X + 520 * 0.55) ($hero.Y + 60)
    Pump 900
    $l = New-LogLines
    Add-Result 'U3 鼠标停在曲线上：吸到一格并出提示' (Any $l 'panel hover curve-slot') $l
    Shot 'hover-curve'
}
# Switch back to the already cached Today so a backend wait cannot hide the roll.
$week = FindButton $ui '^7D$'
if ($week) {
    Tap $week
    $today = FindButton (Elements $proc.Id) '^今天$'
    $c = Center $today
    Shot 'cost-roll-before'
    Click $c[0] $c[1]
    Pump 90
    Shot 'cost-roll-switch'
    Pump 400
    Shot 'cost-roll-after'
    $hero = Find (Elements $proc.Id) '^预估费用 '
}
# The big number's unit, then Token as the big number.
Tap $hero
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'U4 点大数字：费用换成人民币' ((Any $l 'usage unit cny=True') -and [bool](Find $ui '^预估费用 ¥288\.40$')) $l
Tap (FindButton $ui '^Token 65\.5M$')
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'U5 点小数字 Token：Token 当大数字' ((Any $l 'usage hero Token') -and [bool](Find $ui '^总 Token 65\.5M$')) $l
# A period.
Tap (FindButton $ui '^7D$')
Pump 600
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'U6 点 7D：读 7 天，数字换成这 7 天的' ((Any $l 'usage period 7D') -and [bool](Find $ui '^总 Token 426M$')) $l
Shot 'period-7d'

# The filter menu: a tool, then Esc closes only the menu.
Tap (FindButton $ui '^筛选$')
$ui = Elements $proc.Id
Tap (FindButton $ui '^工具 全部$')
$ui = Elements $proc.Id
Tap (FindButton $ui '^Codex$')
$l = New-LogLines
Shot 'menu-tool-codex'
Add-Result 'U7 筛选菜单：工具里选 Codex，标题行出现 Codex' ((Any $l 'filter menu open main') -and (Any $l 'filter menu tool') -and (Any $l 'usage filters terminal=0 tool=1 model=0')) $l
Key 0x1B
Pump 700
$l = New-LogLines
$ui = Elements $proc.Id
Add-Result 'U8 按 Esc：只收起菜单，面板还在' (-not (Find $ui '^清除筛选$') -and -not (Any $l 'hide reason=esc') -and [bool](FindButton $ui '^Codex$')) $l
# Custom dates.
Tap (FindButton $ui '^筛选$')
$ui = Elements $proc.Id
Tap (FindButton $ui '^时间 ')
$ui = Elements $proc.Id
Tap (FindButton $ui '^自定义日期$')
$ui = Elements $proc.Id
Shot 'menu-custom'
Tap (FindButton $ui '^应用$')
$l = New-LogLines
Add-Result 'U9 自定义日期：点应用，按所选日期读' (Any $l 'usage period 自定义日期') $l
Shot 'custom-applied'

# 展开详情, a card's switch.
$ui = Elements $proc.Id
Tap (FindButton $ui '^展开详情$')
Pump 600
$ui = Elements $proc.Id
$cards = @('^模型分布$', '^Token 构成$', '^终端分布$', '^工具分布$') | Where-Object { $texts2 = $ui | Where-Object { $_.Type -eq 'Text' }; Find $texts2 $_ }
Add-Result "U10 展开详情：四张卡（找到 $($cards.Count) 张）" ($cards.Count -eq 4) @()
$cost = @($ui | Where-Object { $_.Type -eq 'Button' -and $_.Name -eq '费用' }) | Select-Object -First 1
Tap $cost
$l = New-LogLines
Add-Result 'U11 模型分布换成费用' (Any $l 'details Model by Cost') $l
Shot 'details'

# --- 135-many: 其余 N 个 ----------------------------------------------------------------------
$proc = Start-Scene '135-many'
$ui = Elements $proc.Id
$rest = @($ui | Where-Object { $_.Type -eq 'Button' -and $_.Name -match '^其余 \d+ 个$' }) | Select-Object -First 1
Tap $rest
$l = New-LogLines
Shot 'remainder-open'
Add-Result 'U12 点「其余 N 个」：列表打开' (Any $l 'remainder Model opened') $l
$n = Read-Numbers $rectFile
if ($n) { Click ([int]$n[1] + 60) ([int]$n[2] + 30); Pump 700 }
$l = New-LogLines
Add-Result 'U13 点列表以外：列表收起，这一下照常落到下面' (Any $l 'remainder Model closed \(outside\)') $l

# --- Inside a subscription the tool is locked -------------------------------------------------
$proc = Start-Scene '131a'
$ui = Elements $proc.Id
Tap (Find $ui '^Codex Plus · ')
$ui = Elements $proc.Id
Tap (FindButton $ui '^筛选$')
$ui = Elements $proc.Id
$tool = Find $ui '^工具 Codex$'
Add-Result 'U14 点进 Codex：工具一行锁在 Codex，点不了' ([bool]$tool -and -not $tool.Enabled) @()
Shot 'locked-tool'

# The text in all three surfaces keeps the end of a long terminal name.
$proc = Start-Scene '134-long-terminal'
$hostName = 'build-server-shanghai-02.internal'
$hostPattern = [regex]::Escape($hostName)
$ui = Elements $proc.Id
$option = FindButton $ui "^$hostPattern$"
$optionTail = Has-LabelTail $ui $option 'ternal'
Tap $option
$ui = Elements $proc.Id
$valueTail = Has-LabelTail $ui (FindButton $ui "^终端 $hostPattern$") 'ternal'
Shot 'long-terminal-menu'
Key 0x1B
Pump 700
$ui = Elements $proc.Id
$chipTail = Has-LabelTail $ui (FindButton $ui "^$hostPattern$") 'ternal'
Shot 'long-terminal-chip'
Add-Result 'U16 终端长名称：菜单选项、当前值和胶囊都保留尾部' ($optionTail -and $valueTail -and $chipTail) @("option=$optionTail value=$valueTail chip=$chipTail")

Stop-App
$all = if (Test-Path $log) { @(Get-Content $log -Encoding utf8) } else { @() }
$bad = @($all | Where-Object { $_ -match 'unhandled|launch failed|backend: native' })
Add-Result 'U15 整个过程走假后端、没有未处理的异常' ($bad.Count -eq 0 -and [bool]($all | Where-Object { $_ -match 'backend: fake \(134a\)' })) $bad
Write-Summary (Join-Path $OutDir 'usage-smoke-results.json')
if ($script:Results | Where-Object { -not $_.Pass }) { exit 1 }
