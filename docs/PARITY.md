# macOS ↔ Windows 对齐说明 (Parity Notes)

本项目以 `vibe-usage-app`（macOS, SwiftUI）为功能与视觉基准。本文档记录 1:1 对齐的映射关系与少数平台差异，最近一次按 macOS 0.8.0（`5d786c6`）核对是 2026-11-25（Cursor 单独登录按同期的 macOS 实现和《Cursor-加密凭据-方案》第 3 节文案，2026-11-26）；文中写明「Windows 尚未跟进」的，是两端还没对齐的部分。

## 视觉常量（源自 Swift 源码，落在 `tailwind.config.cjs`）

| Token | 值 | Swift 来源 |
|---|---|---|
| 面板尺寸 | 520×620，圆角 12（Windows 为默认尺寸，窗口可调整，见「平台差异」11） | `MenuBarController.panelWidth/Height`, contentView cornerRadius |
| 背景 | `#0A0A0A` | `Color(white: 0.04)` |
| 卡片 | bg `#171717` / 边框 `#292929` / 圆角 4 | `Color(white: 0.09/0.16)` |
| 文字 | `#FFFFFF` / `#A1A1A1` / `#616161` / `#808080` | `.white`, `white: 0.63/0.38/0.5` |
| 费用绿 | `#33CC80` | `(0.2, 0.8, 0.5)` |
| 活跃蓝 | `#6199FF` | `(0.38, 0.6, 1.0)` |
| 更新链接蓝 | `#66B3FF` | `(0.4, 0.7, 1.0)` |
| 清除红 | `#FF6B6B` | `(1.0, 0.42, 0.42)` |
| 配额条三段色 | `#D9D9D9` / `#F59E0B` / `#F04545`（<70 / 70–90 / ≥90） | `ProgressBar.color(for:)` |
| Donut 色板 | `#3B82F6 #0FBA83 #F59E0B #F04545 #8C5CF5 #ED4D99`，其他 `#525252` | `DistributionChartsView` |
| 开启动画 | 220ms `cubic-bezier(0.22,1,0.36,1)`，scale 0.9→1 + y4 + 70% 淡入 | `animateOpen` |
| 关闭动画 | 140ms `cubic-bezier(0.5,0,0.9,0.4)`，scale→0.94 | `animateClose` |
| 标题栏 | 两个窗口都固定深色（`tauri.conf.json` 的 `theme: "Dark"`，设置窗口的恢复建窗代码同样设置），Windows 浅色主题下也不会出现一条白色标题栏 | 面板无边框深色；设置窗口 `NSAppearance(named: .darkAqua)` |
| 品牌图形 | 单色，开启用 `#E9E9E9`、未开启变灰（面板图标行 45% 不透明度，设置里 `#9C9C9C` 再乘 72%）；面板图标行、卡片标题、设置共用 | `ProviderGlyph`，`SettingsTheme.text` / `secondaryText` |

聚合口径（`src/lib/aggregate.ts` ↔ Swift 各 View 的 filtered/chartData）：

- 总 Token = input + output + reasoning + cachedInput + cacheCreation5mTokens + cacheCreation1hTokens（`computedTotal`，旧数据缺少的缓存写入项按 0 算）
- 趋势图 Token 三段堆叠为 output + reasoning（白 0.9）、input + 缓存写入（白 0.5）、缓存读取（白 0.24）
- 自定义日期按本地日历选整日。Windows 的用量和活跃时长来自同一份 `/api/usage` 响应，请求携带选择日期时的 IANA 时区，以及起始日零点至末日次日零点前 1 毫秒的 UTC ISO 时刻（macOS #119）。
- 模型筛选**不作用于 sessions**（活跃时长）— macOS 既有行为，保持一致
- 「今天」与「24H」同拉 `days=1`，仅客户端 midnight cutoff 不同（菜单栏/托盘统计同样应用 cutoff）
- Donut Top6 + 其他；空维度值显示「未知」

## 组件映射

| macOS (Swift) | Windows (React/Rust) |
|---|---|
| `PopoverView` | `PopoverApp` + `DashboardView` |
| `RateLimitCardView` | `components/RateLimitCard.tsx` |
| `FilterTagsView` | `components/FilterTags.tsx` |
| `SummaryCardsView` | `components/SummaryCards.tsx` |
| `BarChartView` | `components/TrendChart.tsx`（自绘 div 堆叠条） |
| `DistributionChartsView` | `components/DistributionGrid.tsx`（自绘 SVG donut） |
| 长名字 `.truncationMode(.middle)` + `.help()`（分布图例/筛选选项，同前缀项目名区分信息在尾部） | `components/MiddleTruncateLabel.tsx`（head 截断 + tail 6 字符不收缩 + `title` 悬浮全名；两段都 `whitespace-pre`，否则拆分处的空格会被 flex 子元素吞掉，显示成「Gemini 4Carbon」） |
| `SettingsView`（NSWindow 700×460，宽度固定、可以拉高，深色，左侧边栏五页：通用 / 订阅配额 / 数据同步 / 数据目录（高级）/ 关于） | `SettingsApp`（独立 WebView 窗口，默认 460×620、可调整；仍是改版前的单页竖排：数据同步 → 订阅配额 → 隐私保护 → 常规 → 数据目录（高级）→ 测试诊断（仅测试构建）→ 关于 → 危险操作。Tauri 版冻结，不跟进；原生外壳的五页见「原生外壳」一节） |
| `SettingsQuotaStatus.status` / `AppState.quotaWarningSnapshot` | `SettingsApp` + `lib/quotaProducts.ts:quotaProductStatusText`。启用且刷新结束后显示读取原因短词。有数但暂停时也显示「已暂停」。设置窗口只读面板内存快照，监听 `rate-limits-updated`。ZCode 行保留按区域的 Key 配置状态。 |
| `AppState`（面板和设置共用一份内存状态） | `state/AppStateContext.tsx` + Rust `AppCtx`。面板和设置是两个 WebView，各存一份设置，靠 `settings-updated` 事件跟上对方；设置窗口改开关时在最新那份上改，不会把面板刚拖好的图标顺序冲掉（#53） |
| `APIClient` | `services/api_client.rs` |
| `SyncEngine`（内置 Node 跑 `cli-bootstrap.mjs`，120s） | `services/sync_engine.rs`（内置 Node 跑同一份 `cli-bootstrap.mjs`，120s，CREATE_NO_WINDOW） |
| 设置中的隔离运行时目录（Codex / Grok / Antigravity） | 原生文件夹选择器 + 同一组 CLI `config roots/add-root/remove-root` 命令 |
| `SyncScheduler`（30 分钟） | `services/scheduler.rs` |
| 八产品订阅配额目录与任意数量选择 | Codex / Claude 原生适配；Kimi / ZCode / Grok / OpenCode Go / Antigravity / AGY 使用版本化 typed CLI bridge（OpenCode Go 的凭据读取由内置 CLI 负责：2.x 凭据表 → 1.x `auth.json` 回退；Antigravity 由 CLI 启动用户已登录的 `agy` 读取，Windows 额外查官方默认安装位置，见 `docs/SUBSCRIPTION_QUOTAS.md`「Antigravity / AGY 探测约束」）；Cursor 同样走 CLI（`quota fetch --product cursor`，与 macOS 0.7.4 起一致；有单独登录时凭据经标准输入递给 CLI，见 `docs/SUBSCRIPTION_QUOTAS.md`「Cursor 探测约束」） |
| `RateLimitCardView`：`QuotaTabStripView`（整目录图标 Tab：已开启的单色图形在前、未开启的变灰在后、可拖动排序、最右齿轮进设置、已启用但非 ok 加琥珀点）+ 一行两张 240px 卡片横滑，Tab 与横滑双向联动（点 Tab 滑过去、滑动时高亮跟随前缘卡片）；卡片只属于已启用产品，全部关闭时只剩图标行 | `components/RateLimitCard.tsx` + `components/QuotaTabStrip.tsx`：同一模型（HTML5 拖放排序、前缘卡片经滚动位置判定、`quotaTabOrder` 顺序与 `quotaProductOrder` 持久化、齿轮调 `open_settings_window`） |
| `RateLimitCardView.allRows` 的 Codex 5h 占位行（`fiveHourNotEnforced` 或 Pro / Prolite →「不限额」，否则「近 5 小时无活动」；维护者 2026-10-24 定）与 `expectsFiveHourWindow` | `lib/quotaProducts.ts:codexFiveHourPlaceholder` / `expectsCodexFiveHour`（同一规则；Windows 原先显示「官方当前未启用」，已对齐） |
| `RateLimitCardView.emptyStateText` / `authorizationText` | `lib/quotaProducts.ts:quotaEmptyStateText` / `quotaAuthorizationText`。六种 CLI 空态、登录缺失与失效、首次占位和未知原因的卡片文案逐字对齐。 |
| `ProviderRateLimit.Source` / `ProviderRateLimit.LiveFailure`（卡片的实际来源和固定失败原因，一键诊断 1a） | Rust `RateLimitSource` / `RateLimitLiveFailure`（同一组代码，另加 Windows 独有的桌面端记录四种原因和凭据管理器）+ `lib/quotaProducts.ts:quotaFailureText` / `quotaProvenanceText`（文案与显示规则一致，见 `docs/SUBSCRIPTION_QUOTAS.md`「失败原因和来源」） |
| `RateLimitCardView.header`（名称旁琥珀色「重置券 ×N」小胶囊；卡片底部不写「数据截至 N 分钟前」，维护者 2026-10-24 删掉，嫌吵） | `RateLimitCard.tsx` 的 `ProviderCard` 同样；Windows 只在数字来自 Claude 桌面端记录（可能落后于账号）时，在底部多写一行「记录时间」，macOS 没有这一行 |
| `ProviderGlyph` / `RateLimitCardView.ProviderIcon`（Lobe Icons 单色图形，八家都有，包括 Antigravity / AGY；绘制尺寸 `size × 18 / 22` 再乘各家的填充比例；设置表格里 22 的格子画 18，未开启再降到 72% 不透明度） | `components/ProviderIcon.tsx`（同一份 SVG 路径数据和比例，`fill-rule: evenodd`；Lobe Icons 的 MIT 声明在 `THIRD_PARTY_NOTICES.md`，和 macOS 一样随安装包分发） |
| ZCode 两区域 Key | BigModel / Z.ai 分开存入 Windows Credential Manager；只向明确选择的区域请求注入 |
| Cursor 单独登录（设置里 Cursor 一行：未登录 + 登录 / 等待（含邮箱确认提示）/ 邮箱 + 退出 / 已失效 + 重新登录（旁边次要的退出），不带说明文字；Vibe Usage 自己的钥匙串条目；每次启动 CLI 用 `--cursor-login-stdin` 递凭据；到期前 7 天 `login cursor --refresh`；卡片 `signIn` 两个空态点开设置。2026-11-25 维护者批准，macOS 由同期 PR 实现） | `services/cursor_login.rs`（登录、续期、被拒后续期一次、失效、退出、检查 CLI 支不支持）+ `services/credential_store.rs`（Credential Manager 读写，和 ZCode 共用；条目 `ai.vibecafe.vibe-usage.windows/cursor/login`，超过单条 2560 字节时分条）+ `lib/cursorLogin.ts`（文案与 macOS 逐字一致）+ `RateLimitCard.tsx`（`signIn` 空态，整张卡片打开设置的 Cursor 一行）。见 `docs/SUBSCRIPTION_QUOTAS.md`「Cursor 探测约束」 |
| `RuntimeDetector` | `crates/core/runtime.rs`（Windows 路径 + 捆绑 node 兜底） |
| `CodexRateLimitReader` | 原生版的实时读取和日志回退共用同一个 Codex Home。回退从每个会话的文件尾以 256 KiB 分块查找最后一条额度记录，再按事件时间跨文件取最新值。缺少有效事件时间时取文件修改时间，与 Mac 一致。见 `crates/backend/src/services/codex_usage.rs`、`crates/core/src/rate_limit/codex.rs`。 |
| `CodexUsageAPI` / `RateLimitCoordinator`（Codex 实时额度） | 原生版从第一个 TOML 表头前读取 `chatgpt_base_url`，支持行尾注释。Windows 也支持单引号；配置地址无效时停止本次实时读取，仍读会话日志。与 Mac 一样，按账号 ID 和完整额度接口地址的 SHA-256 摘要复用快照，冷启动可先显示缓存。关闭卡片会丢弃本轮尚未返回的额度，保留上次保存的快照。没有账号 ID 时，实时数字只在本轮逐组发布及结束时显示。每个窗口保留到重置，整份快照最多保留 7 天。实时读取暂时失败时，显示较新的有效日志或匹配快照，并注明来源和失败原因；都没有数字时显示「重试」，点击只刷新 Codex 一轮。 |
| Claude 模型周额度（macOS #118 的 `modelScopedMeters`） | Windows 的 Rust 层从 Claude Code 实时回复和缓存解析 Fable 等模型周额度。Windows 现有卡片与 macOS 经典卡片一致，只显示账号提供的通用窗口（`5h`、`7d`），只有 `7d` 时就显示一行。macOS 仅在新版面板显示 Fable，Windows 原生版照 Mac 新版显示（`native/src/VibeUsage.App/Panel/QuotaCard.cs`，#95）。 |
| `ClaudeUsageProbe`（Claude Code stdio `get_usage` 探测）+ `ClaudeUsageCache` | `src-tauri/src/services/claude_usage.rs`（探测参数与请求体与 macOS 逐项一致，见 `docs/SUBSCRIPTION_QUOTAS.md`「Claude 探测约束」）+ `crates/core/claude_code.rs`（候选程序：与 `discoverBinaries` 一样查 PATH，npm 的 `claude.cmd` 解析到它调用的 `claude.exe` / `cli.js`，不经 cmd.exe；macOS 最后还会试 Claude Desktop 自带的 Claude Code，Windows 尚无此项）+ `crates/core/rate_limit/claude_desktop.rs`（Desktop 记录；macOS 也读桌面端的 `plan-usage-history.json`，Windows 另要处理多处安装位置：`%APPDATA%\Claude`、MSIX 包的 `Packages\Claude_<后缀>\LocalCache\Roaming\Claude` 和 2026-11 起的 `%LOCALAPPDATA%\Claude-Data\claude_<后缀>`，同一包后缀的新旧目录算一份安装，见 `docs/SUBSCRIPTION_QUOTAS.md`） |
| 旧 `StatuslineHook` | `crates/core/statusline_hook.rs` 仅用于安全退休本应用可证明归属的旧 hook |
| 设置「关于」→「诊断信息」：「复制诊断信息」最小本机摘要 + App 本机保留最近 10 次同步摘要（一键诊断 1b；维护者 2026-11-09 在架构审批门批准方案修订二：「可以开工，你派活吧。 1、2、3我都同意。」） | `services/diagnostics.rs`（白名单结构化字段）+ `services/cli_doctor.rs`（并入 CLI 的 `doctor --json`，方案 2′）+ `services/sync_history.rs`（`sync-history.json`）+ `lib/diagnostics.ts`（排版与兜底过滤）；字段、脱敏和存放位置见 `docs/DIAGNOSTICS.md`。macOS 同一功能由 vibe-usage-app 按同一方案实现（并入 `doctor --json` 那一步 macOS 尚未做） |
| `MenuBarController`（NSStatusItem + NSPanel） | `tray.rs` + `panel.rs`（托盘 + 标准主窗口，可调整大小）+ `window_geometry.rs`（再次打开时缩到屏幕放得下再居中） |
| Sparkle | `services/updater.rs`（所选通道清单 + SHA-256 + NSIS 被动模式覆盖升级，见 `docs/WINDOWS_UPDATE.md`） |
| `SMAppService`（登录项） | `auto-launch` crate（HKCU Run 注册表键，值为 `"<完整路径>" --autostart`，引号覆盖含空格的安装路径）。开机自启只进托盘，点图标再打开面板（G02）。已链接账号或启用了配额卡时，面板用量（也供托盘统计）、配额和同步（含手动同步）共用一次启动等待。应用代理变量或系统路由（含 PAC）指定的代理端口能连上就放行，PAC 暂时取不到也会等，上限约 2 分钟。等待期间托盘提示先显示「Vibe Usage」，面板用量显示「加载中」，配额卡显示「正在读取」。放行后用当前账号和服务器读用量，已解绑就不发请求。没设代理时首轮检查即放行，四家厂商的读取仍由出口检测把关。手动启动直接读取。本安装的旧注册值在启动时补上路径引号和缺少的参数，保留任务管理器的启用开关。 |
| `EgressCheck`（没检测到代理时，先匿名检测出口国家再读 Codex、Claude；设置「隐私保护 → 没检测到代理时」三选一（自动判断（推荐）/ 暂停读取 / 照常读取），转给 CLI 检测 Antigravity） | `src-tauri/src/egress_check.rs`（同样的检测主机、地区、缓存时长和文案；网卡地址用 `GetAdaptersAddresses` 求摘要；设置在「隐私保护」分区，同样的弹出菜单（`MenuSelect`，自绘、对齐 macOS 原生弹出菜单），存为 `settings.json` 的 `egressMode`（开发时的两个旧字段读入时映射）；环境变量 `VIBE_USAGE_EGRESS_CHECK=1|0` / `VIBE_USAGE_REQUIRE_PROXY=1|0`） |
| `SystemProxy`（按网址解析系统代理，PAC 由系统求值，交给 CLI、Claude Code 和厂商请求） | `src-tauri/src/system_proxy.rs`（注册表手动代理含按协议分开的写法和例外列表、PAC 由 WinHTTP 求值；CLI 的主机清单含 `cursor.com`（用量、额度后备、邮箱）和 `api2.cursor.sh`（额度、套餐名、登录轮询、续期）；reqwest 每次请求现解析；CLI 和 Claude 探测按同一份系统代理拿变量，Claude Code 只拿 HTTP 代理；系统把 Claude 的主机交给 SOCKS、Claude Code 又拿不到 HTTP 代理时，Windows 不启动 Claude Code、卡片暂停，Mac 用本机中转 `ClaudeSOCKSRelay` 照常读取，Windows 待做） |

## 平台差异（有意为之）

1. **托盘文本**：macOS 菜单栏支持图标旁文字；Windows 托盘不支持。Windows 始终使用高对比 32×32 图标，开启「显示费用/Token」时完整数值显示在托盘悬停提示中，避免小尺寸任务栏图标变得不可读。
2. **「在 Dock 中显示」**：Windows 无 Dock，省略此设置项。托盘右键菜单提供「打开面板/立即同步/设置/退出」（Windows 惯例，macOS 无右键菜单，属增强）。
3. **运行时**：两端都自带 Node，跑同一份 `cli-bootstrap.mjs`（macOS 的 `check-cli-bootstrap.sh` 保证两份逐字节相同），检测顺序也一样：捆绑 node → 系统 node ≥22.5 → 系统 node ≥20 → bun。只差捆绑的 Node 主版本（Windows 22，macOS 24），用户无感，以后两端一起升。
4. **Claude 配额**：使用受限的只读官方 CLI 探测，不安装 statusline；启动时只退休旧版本可证明归属的包装器。
5. **自更新**：Sparkle → 自研（GitHub Releases 稳定或预览清单、SHA-256 校验、带 `/P /UPDATE /R` 启动 NSIS 安装器：只显示进度条、直接覆盖、装完重开）。UI 入口一致：有新版时标题旁出现蓝色「发现更新」小标，设置里有「检查更新」。macOS 由 Sparkle 先问一次「安装并重新启动」；Windows 点「发现更新」（或设置里查到新版后点「安装更新」）后不再询问，下载期间按钮显示进度。流程、旧版本过渡和撤回见 `docs/WINDOWS_UPDATE.md`。
6. **面板关闭按钮**：macOS footer「关闭」= 退出应用（`NSApplication.terminate`）；Windows 同义（退出到无进程）。托盘常驻由开机自启保证。
7. **配额悬停 tooltip**：交互与内容 1:1；Windows 使用 mouse enter/leave（无 NSTrackingArea 差异）。
8. **配额卡片数量**：与 0.6.1 相同，不设上限、不折叠；选择顺序即卡片顺序，多于两张时横向滚动。首次启动勾选全部「已检测且已就绪」的产品（ZCode 未配置 Key 时除外；Antigravity / AGY 一律不自动勾选，要用户自己打开，2026-11-26 起；已保存的选择不变；与 macOS 一致）。
9. **设置页「托盘」分组**：macOS 的「菜单栏」对应 Windows 的「托盘」，两项合并进「常规」，不单列分组。
10. **品牌图形**（已对齐，保留编号）：两端原先都用彩色官方资产，现在都换成 Lobe Icons 的单色图形（macOS 2026-11-20，Windows 随后跟进），见上方「视觉常量」和「组件映射」。
11. **窗口可调整大小**（vibe-cafe/vibe-usage-windows#51）：macOS 面板固定 520×620，设置窗口 700×460、宽度固定只能拉高。Windows 是带标题栏的普通窗口，固定 620 高在小屏或高缩放下放不下（例如 1366×768 + 125%，逻辑高度约 614，再扣掉任务栏和标题栏），所以两个窗口都允许拖动调整：
    - 主窗口默认 520×620，最小 520×360。宽度不低于设计宽度，否则汇总卡片的数字会被截断；高度不够时内容区滚动。放宽时配额卡片（两张各占一半）、筛选下拉的位置、趋势图横轴跟着伸展。不能最大化。
    - 设置窗口默认 460×620，最小 460×360，整窗滚动；内容列随宽度伸展到 640 后居中，默认宽度下仍是原来的 430 列。
    - 建窗时不超出屏幕可用区（`preventOverflow`）；从托盘再次打开（或打开设置）时，若窗口比所在屏幕的可用区大，先缩小再居中，标题栏不会被推出屏幕。
    - 主窗口大小在隐藏到托盘和退出时写入 `window-size.json`（见下方文件表），下次启动恢复；设置窗口不记。

## CLI Windows 适配（不再内置快照）

Windows 和 macOS 共用 `cli-bootstrap.mjs`。每次先查 npm `latest`，命中完整缓存就直接运行。新下载的包必须与元数据中的 SHA-512 匹配才会解压。缺少摘要、校验不符或下载失败时，两端都以 `download` 阶段回退到版本号最高的完整缓存。只有安装成功才清理，保留刚装好的版本和按回退顺序排在最前的另外两个完整版本，额外保留其他启动器在用的版本。旧缓存继续按 `complete` 标记和入口文件认定完整。

原先由 `scripts/vendor-cli.mjs` 打的那批 Windows 补丁已随 `windows-support` PR 进入上游（`src/init.js` 的 `cmd /c start`、`codex.js` / `qwen-code.js` 的反斜杠 cwd、`opencode-roots.js` 的 `%LOCALAPPDATA%\opencode`、`amp.js` 的 `%LOCALAPPDATA%\amp\threads`，以及 `config.json` / `state.json` 被误建成目录时的自愈）。

两处不属于"已上游"：

1. **`STATE_DIR` 回退（改由应用侧承担）**：`src/state.js` 只识别 `VIBE_USAGE_STATE_DIR`，不跟随 `VIBE_USAGE_CONFIG_DIR`；`src/config.js` 的 `CONFIG_DIR` 则原生读取。因此 `sync_engine.rs` 同时导出 `VIBE_USAGE_CONFIG_DIR` 与 `VIBE_USAGE_STATE_DIR`（同一个应用配置目录），以保持 Windows 版"状态与配置同目录"的既有语义——否则状态会落到 `~/.vibe-usage/state.json`，卸载也不会清理。
2. **Codex 持久化用量记录（已上游，待发版）**：`src/parsers/codex-usage-record.js` 与 `codex.js` / `codex-cache.js` / `codex-segments.js` 的接线原先只存在于内置副本。现已作为 vibe-cafe/vibe-usage#121 提到上游（`node --test` 528 passed / 0 failed，新增 12 个用例；与内置副本逐字节等价，只剩注释差异）。含该修复的版本发布后，`tests/codexUsageRecord.test.ts` 即应转绿——这条用例就是验收信号。它并非 Windows 专属逻辑（`token_usage_record` 是 Codex 的日志格式），此前放在客户端里，macOS 端跑同一解析器时同样少算。

## 共享文件契约（与 CLI / macOS 版一致）

与 macOS 的 `.atomic` 写入对应，Windows 保存共享账号配置时先写同目录的临时文件，再一步覆盖原文件。原生设置和同步历史共用此写入方式，界面样式文件也通过同目录覆盖移动保存。

| 文件 | 说明 |
|---|---|
| `%USERPROFILE%\.vibe-usage\config.json` | `apiKey` / `apiUrl` / `hostname`（camelCase，与 CLI 共享）。正式版默认地址为 `https://vibefriends.com`，开发版默认使用 `http://localhost:3000`。App 在内存中将旧生产地址映射到新站，自定义地址沿用原值。设备绑定、手动 Key 校验、面板用量、「详情」和「排行榜」都使用解析后的地址。绑定成功时，若服务端返回旧生产地址则保存新地址，未返回地址则保存本次绑定所用地址。 |
| `%USERPROFILE%\.vibe-usage\state.json` | CLI 增量同步状态；「重置配置」时一并删除（修复 macOS/CLI 的 reset 不清 state 问题） |
| `%USERPROFILE%\.vibe-usage\claude-rate-limits.json` | 旧版本 statusline 留下的抓取文件；当前版本不再读取（`crates/core/rate_limit/claude.rs` 的旧解析器已无调用方），也不安装 statusline |
| `%USERPROFILE%\.codex\sessions\` | Codex 配额日志（只读）。设置了非空 `CODEX_HOME` 时，原生版只读该目录的 `sessions`。Windows 实时读取器按传入的路径取值，Mac 还会展开路径开头的 `~`。 |
| `%APPDATA%\ai.vibecafe.vibe-usage.windows\settings.json` | 应用设置（对应 macOS UserDefaults） |
| `%APPDATA%\ai.vibecafe.vibe-usage.windows\window-size.json` | 主窗口上次的大小（逻辑像素，`{"width","height"}`），只由 App 读写；从未调整过就不建这个文件，内容损坏或尺寸不合理时忽略、用默认大小。「重置配置」不删除（只是界面状态） |
| `%APPDATA%\ai.vibecafe.vibe-usage.windows\sync-history.json` | App 自己的最近 10 次同步摘要（只有类型化字段，见 `docs/DIAGNOSTICS.md`）；「重置配置」时删除 |

## 原生后端（开发中，#87）

`crates/backend` 供原生宿主调用。启动时传入漫游配置目录、本地数据目录、资源目录、版本、自启标志和回调。设置及最近十次同步记录使用漫游配置目录，同步日志使用本地数据目录下的 `logs`。CLI 继续使用与本机 CLI 共用的账号和状态目录。

两种原生面板都在启动、打开面板、切换周期、设备链接成功和同步成功后读取当前周期的用量。打开面板可复用最近 60 秒的结果，已选额度按各产品的缓存间隔读取。面板持续打开不会触发每分钟轮询。新版单独读取活跃时长，经典从用量回复中的会话计算时长。

后台同步间隔为 30 分钟。开机自启时，启动用量、已选额度、手动和定时同步共用代理等待。自动检查更新开启时，启动和每 24 小时独立检查更新，外测构建禁用。在原生设置的「订阅配额」页显示时才发 `settings_shown` 检查 Cursor CLI 登录支持。

原生设置支持按项修改，记录 `quotaProductOrder`、`quotaSelectedTabId` 和上次成功同步的毫秒时间戳 `lastSuccessfulSyncAt`。旧设置缺少这些字段时使用默认值，重置账号会清除同步时间。冻结版继续使用上表所列的服务。

## 原生外壳（开发中，#92）

`native/src/VibeUsage.App` 的新版面板和设置窗口以 Mac 为基准，经典面板以冻结的 Windows Tauri 面板为基准。两种样式共用原生托盘窗口。已有样式选择时沿用该选择。首次选择样式时，正式版检测到旧版设置或 WebView 数据后默认经典，其余情况和外测构建默认新版。「先不用」关闭升级提醒；点「切换新版」后可从提醒直达通用设置。样式和提醒一起保存在漫游配置目录的 `interface-style.txt`。 2026-12-01 起和 Mac 一样暂停经典面板的升级提醒（`StylePreference.InviteBannerEnabled` 返回 false，只隐藏横幅，保存的待提醒状态保留）。

和 Mac `AppState` 一样，切到新版回到「今天」，切到经典回到「24H」。终端、工具和模型的手动选择在两种样式间共用，切换后按当前样式计算用量。项目选择在经典面板保留，回到经典时继续生效。

与 Mac 0.9.3（#178）一致，「通用」的「界面样式」卡内可切换「订阅额度显示」。新装、Tauri 升级和外测均默认「已用」。两种面板共用原生应用 `settings.json` 中的 `quotaDisplayMode`（`used` / `remaining`），缺失或未知值按「已用」。切换后立即重绘数字、填充、时间标记和标签。最紧窗口、排序、告警和用完预测仍取实际额度。

已用达到 99.5% 且尚未用完时，两种面板都显示「>99%」。新版将不足 1% 的剩余额度写成「<1%」，经典保留一位小数，正值不足 0.05% 时写成「<0.1%」。经典的时间条和额度条同方向，悬停分项始终显示用量，在「剩余」模式下前缀为「已使用」。CI 用同一份 Codex 数据截取新版的 `131b`（已用）和 `131b-remaining`（剩余）。`132c-agy` 与 Mac 同名场景一样使用「已用」。

| Mac 新版 | 原生外壳 |
|---|---|
| `ModernTheme`（配色、字号、卡片表面） | `Panel/Theme.cs`：数值照抄，点数换成 DIP；Schibsted Grotesk 和 JetBrains Mono 随包，中文回退到微软雅黑；面板文字不随系统「文本大小」放大 |
| `ModernPanelView`（顶栏和概览行固定、中间滚动、底栏固定，高度跟内容） | `Panel/PanelWindow.cs`：同样的结构，滚动条浮在卡片上不占宽度；可见边框离任务栏 6 DIP，其他屏幕边缘至少留 8 DIP，高度上限按所在边扣除间距 |
| `ModernHeaderBar`、`ModernSubscriptionRow`、`ModernFooterBar`、`ModernSyncLabel` | `Panel/PanelContent.cs` 的 `Header`、`SubscriptionRow`、`Footer`，同步文字由 `Panel/SyncLabel.cs` 按 Mac 规则生成 |
| `ModernCard` | `CardFrame`：20 DIP 标题行（右边可放一个按钮）、正文在下方 8 DIP，卡片表面照 `ModernCardBackground` |
| `ModernQuotaCard`（概览、一家、空态）、`ModernQuotaGauges`（概览条、双环、圆钮面、额度提示）、`ModernSubscriptionButtons`（圆钮、拖动排序）、`ModernRefreshQuotasButton` | `Panel/QuotaCard.cs`、`Panel/QuotaGauges.cs`：尺寸、行距、字号和画法照抄；排序、告警、评语、中心取值、各状态文案全部取自展示库 `QuotaPanelDisplay`，界面层不另算。拖动排序写设置的 `quotaProductOrder`。CI 的 `--test-demo=<场景编号>` 用 Mac `PanelSnapshotTests` 的同一批场景和样例数（`State/DemoScenes.cs`），截图可以和 Mac 离屏渲染并排对照 |
| `ModernRecentUsage`（近期消耗：大数字和小数字、曲线、悬停、读取中灰块、换周期变淡、「—」、「暂无数据」）、`ModernUsageFilters`（标题行胶囊、筛选菜单、自定义日期）、`ModernDetailsCards`（四张分布卡、72 刻度环、「其余 N 个」列表） | `Panel/RecentUsage.cs`、`Panel/UsageMenu.cs`、`Panel/DetailsCards.cs`：尺寸、字号和画法照抄；数字、曲线点、刻度和坐标、悬停内容、排名、份额、格式、筛选胶囊和模型家族全部取自展示库（`UsageDisplaySnapshot`、`RecentUsageChart`、`UsageFiguresKeeper` 等）。打开面板用 `panel_opened`、切换周期用 `select_period`，均传入当前周期和生效的工具、终端。后端分别缓存完整用量桶和服务端时长，时长以 `activity-updated` 事件交付。`change_filters` 只重读对应时长，切换模型在本地筛选。面板开着跨过午夜时重读所选周期。打开时先核对账号（`get_app_status`，本地），核对完之前卡片画加载块；换账号或服务器时清掉终端筛选。CI 场景 134、135 用 Mac 同编号和同一组样例数（`State/DemoUsage.cs`，时钟固定在今天 15:42） |
| `AppState.panelWillOpen`、`ModernPanelState.hero`（macOS 0.9.3，#180） | 每次真正打开时 `UsagePanelState.PanelDidOpen()` 回到概览并收起详情，保留近期消耗主指标。点选费用、Token 或活跃时写入原生 `settings.json` 的 `recentUsageMetric`，重启后恢复，缺省为费用。时间范围、手动筛选和单位仍随会话保留，经典面板使用自己的趋势指标。预热不算打开，也不触发读取 |
| `MenuBarController`（菜单栏面板的开合） | `Shell/FlyoutController.cs`、`Shell/TrayIcon.cs`，行为照 Windows，见下 |
| `SettingsView` + `SettingsTheme.modern`（700 宽、180 侧边栏五页、520 页面列；卡片、36 行、组标题、30×18 开关、24 胶囊按钮、区域胶囊、24 输入框、6 点状态、菜单） | `Settings/SettingsWindow*.cs`：数值照抄；页面规则（状态列短词、告警快照、表格顺序和拖放、同步行和十条记录、Cursor 一行的字和按钮、版本、链接）在 `Settings/SettingsRules.cs`，窗口自己的状态和动作在 `Settings/SettingsModel.cs`，都能在 macOS 上单测。读取跟着页面走：默认打开「通用」，「数据同步」（同步记录 `get_sync_history`）和「关于」也只读本机状态；进入「订阅配额」时发 `settings_shown`（后端让 CLI 看支不支持 Cursor 登录），进入「数据目录」时用本机 CLI 读隔离目录。目录读取失败会显示原因，下次进页再试。成功后切页或重开窗口都复用结果。增删目录成功后立即重读，重置配置成功后等下次进页再读。收集诊断、检查更新、打开链接都等点击。CI 的 `settings` 作业把每个状态（`State/DemoSettings.cs`，和 Mac `SettingsRenderTests` 同名）和 Mac 离屏渲染并排；`chain` 作业在真后端上断言打开通用设置、同步记录和关于不发请求 |

原生设置与 Mac 按 2026-12-01 的约定对齐。面板和托盘的「设置」在窗口关闭后从「通用」打开，窗口已经开着时只前置并保留当前页。配额齿轮、经典面板的灰色产品标签和配额卡入口直达「订阅配额」；「想换回经典」提示直达「通用」。Cursor 卡片的登录入口滚到 Cursor 行并短暂高亮，未登录时等 CLI 确认支持后展开登录。

Windows CI 的托盘冒烟 M3b–M3d 等待实际的「设置」菜单项可点击，再用鼠标选择，验证「关于」前置且保留、关闭隐藏、重开回到「通用」。

新版的筛选胶囊、菜单当前值和选项同 Mac `ModernUsageFilters` 一样从中间省略长名称，沿用经典面板保留尾部的布局。悬停可查看全名。

设置窗口的五个侧边栏图标按 Mac 的 SF Symbols 绘制。通用页图标的横线在顶部，订阅配额用开口朝下、指向约 33% 的仪表盘。数据同步和「重新检测」共用双箭头，关于页的网站链接用地球，复制诊断用双方框。

**登录、更新与托盘（#97 界面部分）**

- 未链接时按 Mac `ModernSignInBody`（136j、136k、136k-asking、136l）保留「近期消耗」卡片高度和订阅配额，底栏只留退出。面板与设置共用同一次设备链接。首次链接或重新链接成功后，和 Mac `DeviceLinkFlow` 一样，按当前周期和生效的筛选立即补读一次服务器用量，与 CLI 同步并行。收起面板保留步骤，取消后旧验证码、旧错误和已排队的旧事件都失效。浏览器由 Rust 打开。
- 顶栏使用 Mac 136b 的「发现更新」胶囊。Windows 直接调用已有的 NSIS 更新入口。面板和设置共用下载中、失败原因和重试状态。后端只在「自动检查更新」开启时执行启动和每 24 小时的检查。显示面板只消费本地快照和事件，设置里的手动检查仍须点击。ABI v1 没有已下载字节数和总量，下载时显示转圈和「正在下载更新…」。
- Mac 在菜单栏图标旁显示数字。Windows 在 Explorer 悬停提示里按「悬停托盘时显示费用 / Token」两项开关显示。首次开面板前用启动已有的 `days=1` 结果按本地「今天」汇总，自启等代理期间只显示应用名。之后跟随面板周期和后端同步成功后的用量事件，始终按全部终端、工具和模型求和。右键四项见下方平台差异第 4 条，「立即同步」与底栏共用用量同步命令。

原生设置页的状态列跟随 Mac。没有更优先的读取告警时，ZCode 当前区域缺少 Key 就显示「需 Key」，Cursor 单独登录已失效就显示「已失效」，关闭卡片也能看到。冻结的 Tauri 设置页按当前区域显示「待配置 / 已配置」，关闭 Cursor 时显示本机检测结果，详见 [SUBSCRIPTION_QUOTAS.md 的设置页状态列](SUBSCRIPTION_QUOTAS.md#设置页状态列)。

和 Mac 有意不同的地方：

1. 面板贴着托盘图标弹出；展开详情时贴着任务栏的那条边不动，往远离任务栏的方向长（Mac 是顶边不动、往下长）。
2. 点托盘图标打开时面板不拿键盘，任务栏输入法的中/英不跟着变，这时 Esc 不起作用，靠点别处、点任务栏空白处或再点图标收起（#85 维护者决定 4，不注册全局热键）。键盘打开（Win+B 后回车）、从开始菜单或快捷方式再次启动、手动启动时面板拿到键盘，Esc 可收起，点回原来的窗口也会收起。点面板里的按钮不会把键盘从原来的窗口拿走。
3. Windows 10 和 Windows 11 的托盘面板都由 XAML 绘制 8 DIP 圆角，卡片外沿保留与 Mac 面板一致的细边（`#383A3D`）。
4. 右键托盘图标是系统原生菜单：打开面板、立即同步、设置、退出。菜单贴着任务栏内侧，关掉后前台还给原来的窗口；用键盘（Win+B 后按菜单键或 Shift+F10）打开菜单再选「打开面板」时，面板拿到键盘，Esc 可收起。
5. 设置窗口是普通 Windows 窗口（在任务栏和 Alt+Tab 里），关掉只是隐藏。
6. 配额概览的「刷新额度」读全部已启用的订阅，详情的刷新和「重试」只读当前一家。与 Mac 一样，关闭卡片会撤销该产品尚未发出的读取，其他产品不会因此重读；开启只读新开的一家。已完成的卡片立即显示结果，仍在读取的卡片保留原有数字并转圈。Windows 一次只受理一轮，依次读 Codex、Claude、CLI。刷新中开启的产品在本轮结束后单独补读，排队时又被关闭就跳过。Codex 较慢时，Claude 的实时读取仍需等待。CLI 产品随同一次 CLI 回复一起显示。整轮结束后才能再次刷新或重试。开机等代理期间，已启用的每一家都显示「正在读取」。
7. 双环内圈和圆钮外圈是渐变弧，XAML 没有锥形渐变，用约 2° 一段、按底下的表面预先混合好的不透明小段拼成，看不出接缝；圆钮选中时弧端的光晕用径向渐变代替模糊。
8. 额度行可以用键盘聚焦（讲述人读作文本，例如「7d 已用 21%，够用到重置，4天后重置」），聚焦时也挂出提示；Mac 只有悬停。圆钮和齿轮的提示是 Windows 自己的提示框。
9. Claude 读的是桌面端记录时，来源说明下多一行「记录时间」（Windows 原有规则）；组织策略关掉 Claude Code 非必要流量时，Windows 照常显示桌面端记录、不写策略原因，因为 Windows 后端只在没有桌面端记录时报这个原因。
10. Mac 的 Claude「额外」行来自按量付费的花费，Windows 后端没有这个字段；CI 的 132k / 132l 场景用按需额度（`on-demand`）的数据形状画出同一行。
11. 自定义日期两栏是文本框（yyyy-MM-dd，↑ ↓ 逐日调整，不晚于今天），Mac 是系统日期栏。面板平时被点击不拿键盘（免得抢走原窗口的输入法），点日期栏时把面板调到前台，才能输入。
12. Windows 新版面板在顶栏「设置」右侧提供「×」收起按钮。经典面板从底栏「关闭」退出应用。

设置窗口和 Mac 有意不同的地方：

1. 支持标题栏自定义时，WinUI `TitleBar` 在同一行居中显示图标和标题，并使用系统窗口按钮。其他系统沿用深色系统标题栏。侧边栏从标题栏下面开始，设置内容区为 700×460 DIP，宽度固定、只能拉高。Mac 的内容伸到透明标题栏下，侧边栏留 52 给红绿灯。
2. 「通用」提供托盘悬停显示费用和 Token、开机自启动、界面样式和订阅额度显示。两种面板样式使用同一套设置页。
3. 「数据目录」只有「隔离运行时目录」：后端没有 Mac 的「额外 Codex Home」设置（Tauri 版同样没有，缺口 G20），隔离目录能覆盖同样的需要。路径是完整的 Windows 路径，中间省略，悬停看全文。
4. 「关于」的更新照 Windows 自己的更新流程（平台差异 5）：「检查更新…」的结果写在版本下面，查到新版多一个「安装更新」；外测版不自己更新，版本后写「· 外测」、没有按钮。「更新通道」分为稳定版和预览版。新装和旧设置升级默认稳定，切换只清掉旧提示。下载期间锁定通道，切回稳定后保留已装版本。「自动检查更新」默认开启，关闭后仍可手动查。链接是 vibe-usage、vibe-usage-windows 和 VibeCafé。诊断是原生版报告（「Vibe Usage 原生版诊断报告」），点一次收集一次，预览和剪贴板是同一份。
5. 「没检测到代理时」的菜单是 Windows 的弹出层（点外面、Esc 收起，↑ ↓ 回车选），长相照 Mac 新版菜单。确认「重置配置」和「退出 Cursor 登录」用 Windows 的对话框。
6. 表格行除了拖动，还能在开关上按 Alt+↑ / Alt+↓ 调整顺序；侧边栏 ↑ ↓ 切页。
7. App 图标（关于页和侧边栏底部）：Windows 的图标文件是透明底上的黑色图形，深色窗口上看不清，所以照 Mac 图标的样子垫一块浅色圆角底板（按 Apple 图标网格的比例），图形用 `Assets\AppIcon.ico` 本身。

外壳自己不联网：工程用禁用接口清单（`BannedSymbols.txt`）挡住 HTTP、套接字、网页控件、远程图片和启动外部程序，打开网页交给后端的 `open_external`。

## 验收清单

真机验收清单见 `docs/WINDOWS_ACCEPTANCE.md`。
