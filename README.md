# Vibe Usage

Windows 应用，自动追踪 AI 编程工具的 Token 用量和费用。App 常驻系统托盘，默认同步的数据可在 [vibefriends.com/usage](https://vibefriends.com/usage) 查看。

## 下载

从 [Releases](https://github.com/vibe-cafe/vibe-usage-windows/releases/latest) 下载 `VibeUsage-x.y.z-Windows-Setup.exe` 并运行（per-user 安装，无需管理员权限；缺少 WebView2 时安装器会自动下载）。

**首次安装如果看到「Windows 已保护你的电脑」，点「更多信息」→「仍要运行」。** 这是因为安装包目前没有 Windows 认可的签名，会显示「未知发布者」。换成 Windows 信任的签名之前，从网页下载后第一次运行安装包时都会出现这个提示。

## 配置

本机订阅配额无需 Vibe Usage 账号即可使用。若还需要跨设备 Token/费用统计：

1. 打开 Vibe Usage，在订阅配额下方点击「登录并链接数据」
2. 浏览器自动打开所用服务器提供的审批页（正式版默认使用 `https://vibefriends.com`），登录后确认验证码与 App 一致
3. 点击「确认链接」 — app 自动拿到 Key 并开始同步

配置与 CLI 共享 `%USERPROFILE%\.vibe-usage\config.json`，可与 `npx @vibe-cafe/vibe-usage` 共存。App 读取旧生产地址时在内存中映射到新站，配置文件由 CLI 同步时迁移。自定义服务器同样用于设备绑定、面板用量，以及「详情」的 `/usage` 和「排行榜」的 `/rank`。

## 功能

- 系统托盘常驻，点击托盘图标打开用量面板
- 后台每 30 分钟自动同步数据，也可手动「更新数据」
- 弹出窗口查看费用、总 Token、缓存 Token、趋势图表
- **订阅配额监控**：自动检测 Codex、Claude Code、Kimi Code、ZCode、Grok、Cursor、OpenCode Go 与 Antigravity / AGY；面板顶部是一排产品图标 Tab（可拖动排序，最右侧齿轮图标进设置）：已生效的排在前面、用单色图形高亮，未生效的变灰排在后面、点它直接进设置；已生效但取不到数据的产品，Tab 上会多一个琥珀色小点。下方是**已生效**产品的卡片，一行两张、横向滑动 —— 点 Tab 滑到对应产品，滑动时高亮的 Tab 也会跟着走；全部关掉时这一段只剩那排图标。Antigravity / AGY 通过你已登录的官方 agy 读取 5 小时与每周额度。Cursor 由 CLI 读取当前账期额度（悬停可看 Cursor 模型与第三方模型各占多少）：新版 Cursor 加密了本机登录时，在设置里「登录」一次 Cursor 即可，没加密的照旧复用 Cursor 自己的登录
- 未读到数据时不猜：只有数据源明确报告配额用尽才显示「已用满」，其余情况按来源分别显示「正在读取…」「当前没有生效的额度窗口」「暂未读取到订阅配额数据」或「未检测到本机安装或登录」
- Codex / Claude 使用只读原生适配；Kimi Code 使用官方 CLI 登录；Grok 由 CLI 运行官方 `grok` 命令行、用它自己的登录查一次当前账期（只查账单，不开对话、不耗额度；没检测到代理时先做出口检测），查不到时读官方 CLI 的结构化配额日志；ZCode 使用用户明确提供的 BigModel（国内）或 Z.ai（海外）Coding Plan Key
- ZCode Key 只保存在当前 Windows 用户的 Credential Manager 中，不写入设置文件、不回显，也不会跨区域试发
- 支持今天 / 24H / 7D / 30D / 90D / 自定义日期，以及终端 / 工具 / 模型 / 项目筛选
- 鼠标悬停托盘图标可查看今日费用和 Token 数
- 内置 Node 运行时与 CLI 启动器，开箱即用，无需安装 Node.js；CLI 本体在调用时从 npm 解析 `@vibe-cafe/vibe-usage@latest` 并按版本缓存
- 可在设置中为 Codex、Grok、Antigravity / AGY 添加多个 Multica 或其他隔离运行时目录；各工具默认目录仍会继续扫描
- 订阅配额读取对齐 macOS：Codex 优先读取实时官方用量、离线回退会话日志；Claude 使用无工具、无提示、无会话持久化的只读探测，不修改 Claude 状态栏配置
- 每次调用先查 npm `latest`，上游修复就能在两次应用发版之间到达用户。固定 CLI 版本会静默落后，Windows 版 0.5.12 就曾因此随包发出了只认 DSH V0 的解析器。
- 需要下载时，启动器先确认源元数据含有 SHA-512 摘要，校验安装包后再解压到暂存目录，用原子改名完成安装。缺少摘要、校验失败或解析、下载、安装出错时，改跑版本号最高的可用完整缓存。没有可用缓存时才报告启动失败。每次安装成功后保留刚安装的版本和其余最新的两个完整版本，其他启动器仍在使用的版本会额外保留。
- workflow_dispatch 生成的外测包可导出严格脱敏的配额诊断；正式 tag Release 不编译诊断实现，设置入口也不会显示
- 支持开机自启动、单实例、应用内检查更新

需要 pnpm 10.8 或更新的 10.x。仓库 `.pnpmfile.cjs` 在 Windows 将 virtual store 放到 `%LOCALAPPDATA%/vbu-pnpm-vstore/<checkout-path-hash>`；按规范化 checkout 路径隔离，而不是只按版本号隔离。其他平台保留 pnpm 默认目录。用户显式 `virtual-store-dir` 配置优先；不要让独立 checkout 显式共用同一目录。修改 hook 后应同步更新锁文件中的 pnpmfileChecksum，保留原锁定依赖。

Release 构建入口在编译阶段重映射用户目录、Cargo/Rustup 自定义目录和源码路径，并恢复调用者的 Rust flags。必须扫描安装后的程序确认无私有构建路径，不能只扫描压缩安装器。额外回归：`node --test scripts/test-pnpm-store.cjs`、`powershell -NoProfile -File scripts/test-windows-rust-paths.ps1`（也用 PowerShell 7 执行）。

Windows 开发时通过 `scripts/cargo-windows.ps1` 执行 Cargo 子命令；原生 `cargo test` 不会自动调用本项目脚本，在长路径下仍可能触发 MSVC LNK1104。

长路径源码目录构建时，脚本自动把 Cargo 输出放到 `%LOCALAPPDATA%\vbu-t\<工作区哈希>`；源码和 Vite 工作目录保持原路径。显式设置的 `CARGO_TARGET_DIR` 优先，安装包和签名验证都使用实际输出目录。Windows 修复基线及尚未完成的验收见 [任务单](docs/WINDOWS_ACCEPTANCE.md)。

## 系统要求

- Windows 10 21H2+ / Windows 11，x64
- 无其他前置依赖（CLI 与 Node 22 运行时随应用捆绑）

## 从源码构建

本地外测最简单的方式：解压源码包后双击 `BUILD-WINDOWS-EXTERNAL-TEST.cmd`。首次运行可能通过 winget 安装 Node 22、Rust 1.88、Visual C++ Build Tools 与 Windows SDK；完成后安装包会出现在源码包根目录。外测包使用独立的 “Vibe Usage Test” 应用身份，不会覆盖已安装的正式版。

外测包不启动正式版更新轮询，设置中明确显示不检查更新，后端也拒绝检查和安装更新命令。要测正式版的升级，用发布流水线手动运行时选的「候选包」（release-candidate），见 [Windows 一键更新](docs/WINDOWS_UPDATE.md)。外测身份不等于账户数据全部隔离：Release 外测仍使用现有 Vibe Usage 账号配置和正式 ZCode 凭据目标，测试前请保留现有状态。完整任务单见 [Windows 原生验收](docs/WINDOWS_ACCEPTANCE.md)。

也可以手动运行：

```powershell
git clone https://github.com/vibe-cafe/vibe-usage-windows.git
cd vibe-usage-windows

# 首次：安装工具链 (Node 22 / Rust 1.88 / VS Build Tools)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/setup-windows-build-env.ps1

pnpm install
pnpm run release:windows       # 产出 VibeUsage-<version>-Windows-Setup.exe + latest.json
pnpm run release:windows:test  # 产出带脱敏诊断的本地外测安装包，不生成发布清单
```

代码签名构建可通过环境变量提供证书：

- `WINDOWS_CODESIGN_PFX_BASE64` + `WINDOWS_CODESIGN_PFX_PASSWORD`：Base64 编码的 PFX 证书及密码
- `WINDOWS_CODESIGN_CERT_THUMBPRINT`：已安装到证书库的代码签名证书 thumbprint
- `WINDOWS_CODESIGN_TIMESTAMP_URL`：可选，默认 `http://timestamp.digicert.com`

开发调试：

```powershell
node scripts/check-version.mjs # 确认已内置的受测 CLI，不要在验收中替换为 npm latest
pnpm tauri dev
```

## 测试

```bash
pnpm test                # 前端单测（formatters/aggregate/modelFamilies，与 Swift 实现对拍）
powershell -NoProfile -File scripts/cargo-windows.ps1 test --workspace   # Rust 单测（配置迁移、产品发现/选择、配额桥、凭据边界等）
powershell -NoProfile -File scripts/cargo-windows.ps1 test --workspace --features external-test-diagnostics # 外测更新隔离
node --test tests/run-codex-usage-record.mjs   # Codex 用量记录（依赖下面的 CLI 解析）
```

涉及 CLI 行为的用例（`cliQuotaContract` / `cliConfigState` / `extraRoots` / `opencodeRoots` / `dshCompat` / `kimiQuota` / `uploadIdentity` / `codexUsageRecord`）不再对内置快照断言：`tests/cliUnderTest.mjs` 会调用发布用的启动器解析一次 npm `latest`，把这些断言指向用户真正会运行的那份 CLI（结果缓存在 `.cli-under-test/`，首次之后的运行只花一次元数据请求）。需要临时改用本地 CLI checkout 时设 `VIBE_USAGE_CLI_DIR`。

当前“活跃时长”按会话累加 `activeSeconds`，并行会话会重复计时，Codex 单轮内也没有空闲截断；它不是人的实际使用时长。此轮不改变共享统计算法，跨端口径与历史数据处理另行评审。

## 架构

```
前端 (React + Tailwind, WebView2)     ← 视觉 1:1 复刻 macOS SwiftUI 视图
  └─ invoke / events
Rust (Tauri 2)
  ├─ tray / panel        托盘 + 标准主窗口（显示/聚焦/隐藏到托盘）
  ├─ api_client          GET /api/usage、设备链接 code/poll
  ├─ sync_engine         spawn node <内置CLI> sync（120s 超时、CREATE_NO_WINDOW）
  ├─ scheduler           面板可见时约 1 分钟、托盘后台 30 分钟同步 + 24h 更新检查
  ├─ rate_limits         Codex / Claude 原生读取 + Kimi / ZCode / Grok typed CLI bridge
  ├─ quota_product       只读本地发现 + 产品选择策略
  ├─ zcode_credentials   Windows Credential Manager 安全存储
  ├─ statusline_hook     仅安全退休旧版本能够证明归属的 Claude hook
  └─ updater             latest.json + SHA-256 校验 + NSIS 被动模式覆盖升级（/P /UPDATE /R）
内置资源
  ├─ resources/cli-bootstrap.mjs  CLI 启动器：解析并缓存 npm latest，再用内置 Node 运行
  └─ resources/node      node.exe 22 LTS（scripts/fetch-node.mjs, 构建时下载）
```

联网行为的最高原则、承诺边界和现有缺口见 [docs/NETWORK_PRIVACY.md](docs/NETWORK_PRIVACY.md)。

## 相关项目

- [vibe-usage-app](https://github.com/vibe-cafe/vibe-usage-app) — macOS 版（本项目的功能与视觉基准）
- [@vibe-cafe/vibe-usage](https://github.com/vibe-cafe/vibe-usage) — 命令行同步工具
- [vibefriends.com/usage](https://vibefriends.com/usage) — Web 仪表盘

## Code signing policy

安装包目前不做代码签名。0.7.10 及更早的版本用过自签名证书（`CN=VibeCafé`），Windows 同样不认，效果和不签名一样。所以从网页下载后第一次运行安装包时，会显示「Windows 已保护你的电脑」和「未知发布者」，点「更多信息」→「仍要运行」即可。暂时没有换成受信任证书的计划。

- **安装包从哪来**：由本仓库源码经 [Release 工作流](.github/workflows/release.yml) 在 GitHub 托管的构建机上编译，并上传到 Release 页面。
- **App 内更新**：App 从最新 Release 读取 `latest.json`，下载新安装包后先核对其中的 SHA-256，一致才启动安装。
- **运行时下载的组件**：App 运行时从 npm 下载的命令行组件 [`@vibe-cafe/vibe-usage`](https://github.com/vibe-cafe/vibe-usage) 不在安装包里，也不在签名范围内。它是同一团队维护的 MIT 开源项目；启动器下载后，先按 npm 公布的 sha512 校验，再运行。
- **隐私政策**：[PRIVACY.md](PRIVACY.md)

## License

[MIT](LICENSE)

## 自动刷新与跨设备统计

- 面板可见且未最小化时，本机日志约每分钟同步一次（15 秒调度检查；同步耗时另计）；隐藏到托盘后保持 30 分钟间隔。前端每分钟重新获取云端用量、同步状态及已选择的订阅配额，慢请求不会在定时器内重叠。
- 费用默认汇总当前账号、时间范围内的全部终端。设备/工具/模型/项目筛选仍然有效，筛选生效时显示清除入口，刷新失败时显示提示。比较 Mac 与 Windows 时，应使用相同账号、时间范围、时区和筛选。
- Windows 的 Claude 桌面发现同时支持普通 Roaming、打包应用的 LocalCache 目录，以及打包应用 2026-11 更新后使用的 `%LOCALAPPDATA%\Claude-Data\claude_<包后缀>`；同一个包的新旧目录算一份安装。安装目录类型不代表软件下载渠道。
- 设置「关于」里的「复制诊断信息」只在点击时生成一份最小本机摘要（固定字段和错误码，不含路径、Key、对话内容和任何原文），由用户自己复制发送；App 在本机保留最近 10 次同步摘要。详见 [docs/DIAGNOSTICS.md](docs/DIAGNOSTICS.md)。
- Claude 桌面额度仅只读解析已有的 `plan-usage-history.json` v2，不访问桌面凭据或改动 Claude。多安装或多组织记录不猜测账号；记录超过 15 分钟标为历史非实时，超过 24 小时不显示百分比。它是账户额度观察值，不能转换为本机 Token、费用或实时余额。记录更新速度由 Claude 决定。

- Codex 同时识别持久化 `token_usage_record` 与旧 `token_count`：缺少旧事件时仍采集请求用量，两种事件同时存在时不重复计数。解析缓存版本升级后会自动重扫已有日志，无需修改原始日志或手动清空上传记录。
