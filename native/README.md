# Windows 原生库

`src/VibeUsage.App` 是原生外壳（WinUI 3），见下文「原生外壳」。`src/VibeUsage.Backend` 提供原生后端的 C# 封装和可独立使用的假后端。命令与事件的共用样例、C 头文件、内存所有权、订阅顺序和真 DLL 测试命令见[接口契约](contract/README.md)。

## 面板展示规则

`src/VibeUsage.Display` 是面板和托盘可共用的 .NET 10 纯计算库。它接收额度快照、用量桶、服务端活跃时长、选中的筛选、时区和当前时刻。库只依赖 .NET 基础类库，可以在 macOS 和 Windows 上运行。

## 构建与测试

在仓库根目录运行以下命令。本机首次还原 xUnit 测试依赖需要访问 NuGet。

```sh
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_HOME="$(pwd)/.display-cli" NUGET_PACKAGES="$(pwd)/.display-packages" "$HOME/.dotnet/dotnet" build native/src/VibeUsage.Display -c Release
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_HOME="$(pwd)/.display-cli" NUGET_PACKAGES="$(pwd)/.display-packages" "$HOME/.dotnet/dotnet" test native/tests/VibeUsage.Display.Tests -c Release
```

上面是 SDK 装在 `~/.dotnet`、不在 PATH 时的写法；SDK 在 PATH 上时直接用 `dotnet`。Windows CI 的独立作业 `native-display` 执行 `dotnet test native/tests/VibeUsage.Display.Tests -c Release`。本机临时产物是仓库根目录的 `.display-cli/`、`.display-packages/` 和两个项目各自的 `bin/`、`obj/`。

## 与 Mac 对齐

按 `vibe-usage-app@7645d4401f8133bc1b1d08b5363afc4ceb9db924` 核对。xUnit 方法沿用对应 Swift 用例名，可以在两端按名称查找。输入全部来自合成样例。

| 调用入口 | 输出和约定 |
|---|---|
| `QuotaPanelDisplay` | 传入设置中的启用顺序、选中订阅、探测与刷新状态。概览含排序、告警计数和折叠汇总。详情给出双环窗口、中心、评语、前三行、其余额度和读取动作。额度百分数和期望剩余量均为 0–100，时间长度单位为秒。 |
| `UsagePanelState` | 每次真正打开时调用 `PanelDidOpen()`。周期初始为今天。手选周期、手选筛选、单位和分布指标在本次运行期间保留。多订阅详情临时覆盖工具，所有用量卡共用 `EffectiveFilters`。托盘传同一周期和空筛选。 |
| `UsageDisplaySnapshot` | 传入当前周期读到的用量、有效筛选、时区和服务端的命名表。一次聚合得到总数、曲线和四张分布卡的数据。模型按显示名匹配，活跃时长的时间轴保留模型筛选前的覆盖范围。 |
| `RecentUsageFigures`、`RecentUsageChart` | 用服务端去重的活跃时长和 AI 工时、快照、主指标及单位生成数字、坐标轴、峰值和每格悬停内容。曲线的横坐标为 0–1。 |
| `UsageReadKey`、`ActivityReadKey`、`UsageFiguresKeeper` | 调用方在换账号、换服务器、重置配置时递增账号代次。用量键包含代次、周期和时区，今天及 24H 还包含当地日期。活跃时长键再加生效的工具和终端。将当前周期最近一次成功的快照传给 keeper，并告知是否等待读取，即可区分当前数字、变淡的旧数字、加载和读取失败。 |

用量缓存保存该周期返回的完整用量桶。切换模型时用同一批桶和新筛选重建 `UsageDisplaySnapshot`。活跃时长由服务端单独汇总，`LoadedActivity.For` 只接受与当前条件相符的结果。

Windows 按总票 #85 决定 1 只提供新版，筛选和分布的维度为终端、工具、模型。Claude 桌面端记录沿用 Windows 的四种失败原因、来源说明和记录时间，凭据管理器读取失败及 ZCode 两个区域沿用 Windows 文案。外壳上报打开、换周期和有效筛选变化，Rust 后端负责读取和预取。启动及同步成功只读当前周期和当前筛选。打开面板时先等当前用量和时长读完，只要用量读取成功，就预取其余快捷周期。预取至少间隔 60 秒，每次最多多读 8 个请求，其他周期的后台读取 5 分钟内复用。换周期可接上在途读取，切换模型只重算展示。

## 原生外壳

`src/VibeUsage.App` 是 WinUI 3 托盘程序（Windows App SDK、.NET 10），自包含、免安装、完整裁剪（#86 的结论，不用预编译成本机代码），只出 x64。主程序名 `vibe-usage-app.exe`。

外壳默认加载随包的 Rust 后端 `vibe_ffi.dll`（`State/BackendHost.cs`）：传入当前构建的漫游配置目录和本地数据目录（见「安装包」的身份表）、安装目录、版本号和是否开机自启，启动顺序由后端自己做（#85）。发布产物的安装根目录里有后端 DLL、CLI 启动器 `cli-bootstrap.mjs` 和内置 Node `node\node.exe`，和 Tauri 版布局相同，后端按这个位置找。DLL 缺失或拒绝启动时外壳照常运行，但所有命令都失败，面板留空，不显示假数据。带 `--fake-backend`（或任一 `--test-demo=`）时改用内存假后端（`State/DemoBackend.cs`，数据是 Mac 面板离屏渲染的样例数，场景见 `State/DemoScenes.cs`），不联网、不读写凭据和用户数据，供开发、截图和托盘冒烟用；假后端里「刷新额度」只是转两秒再回到同一组数，拖动圆钮的顺序存在内存里；用量读取和活跃时长按场景回答（`State/DemoUsage.cs`，时钟固定在今天 15:42，可以让某个周期一直读不回来或读失败）。

本机要打出带后端的包：先在仓库根目录 `cargo build --release -p vibe-ffi`、`node scripts/fetch-node.mjs`，再发布；工程默认从 `target\release\vibe_ffi.dll` 取 DLL，也可用 `-p:VibeFfiDll=<路径>` 指定。

外壳只能在 Windows 上编译，改动靠 GitHub Actions 的 `Native app` 工作流（`.github/workflows/native-app.yml`，Windows 2025 机器）验证：

1. 跑 `tests/VibeUsage.App.Tests`（外壳的纯逻辑：打开和收起的规则、托盘重试、定位、点击竞态、启动参数、同步文字、图形路径、假数据），这一步在 macOS 上也能跑：`dotnet test native/tests/VibeUsage.App.Tests -c Release`（SDK 不在 PATH 时照上文的写法）。
2. `dotnet publish native/src/VibeUsage.App/VibeUsage.App.csproj -c Release -r win-x64 -p:Platform=x64`，出现裁剪警告或禁用接口警告就失败。
3. `ui` 作业在 100% 和 150% 各跑一轮假后端。`ci/screenshot.ps1` 用 PrintWindow 存原尺寸面板截图。`ci/actions-smoke.ps1` 通过 UI Automation 操作登录、取消、重新打开、失败重试和更新按钮，截图保存在 `native-ui-results/actions-100` 和 `actions-150`，136 开头的图对应 Mac 同编号场景。`ci/tray-smoke.ps1` 在首次打开面板前悬停，核对 Explorer 显示的费用和同步时间，再实点右键四项。`ci/dpi-icon.ps1` 在切换缩放时检查图标重载。
4. 第三台机器跑 `ci/chain.ps1`：真后端读本机假 VibeCafé 服务（`ci/fake_vibecafe.py`，App 经自定义服务地址 `http://vibecafe-fake.test:18080` 找到它），画到面板再退出。检查真 DLL 返回的时长数字、每个周期的用量和时长请求数、失败后的请求数以及一分钟内重开的零请求。途中验证开机自启时代理就绪前不读不同步；用会记录进程的测试代理（`ci/logging_proxy.py`）做总票的「测试二」，再在没有代理、「暂停」和「自动但出口检测得不到答复」两种设置下核对不发厂商请求（直连尝试由 `ci/tls_service.py` 接住并记下）；带着托管的 node 退出后立刻删除安装目录。要看的 HTTPS 站点（chatgpt.com、github.com、registry.npmjs.org）由本机 HTTPS 服务（`ci/tls_service.py`，一次性测试 CA 签发证书，只在这一轮信任）接住，能看到每个请求的路径和是否带认证头、账号头（只记有没有，不记值）。每一轮都把预期之外的目的地和防火墙审计里主程序、node 的外连判为失败。防火墙拦下主程序和 node 的所有外连（本机回环不受影响），测试代理只转发到本机服务，账号和 Codex 令牌都是编的。结果在产物 `native-chain-results` 里。
5. 再两台机器分别在 100% 和 150% 下用 `ci/quota-screens.ps1` 给订阅配额卡的每个场景（`src/VibeUsage.App/State/DemoScenes.cs`：Mac `PanelSnapshotTests` 的 131–133 和特殊状态表用同一编号，`win-*` 是 Windows 才有的状态和 `docs/SUBSCRIPTION_QUOTAS.md`「空态判定」的每一行）存原尺寸截图（`--test-demo=<编号>` 即假后端）；100% 那台再用 `ci/quota-smoke.ps1` 以真实指针和键盘操作圆钮、悬停提示、额度行提示、刷新额度、拖动排序和「另有 N 项」，从日志和 UI 自动化（`ci/ui-elements.ps1`，即讲述人读到的名字）判每一项。产物是 `native-quota-100`、`native-quota-150`。
6. 设置窗口同样做法：`settings` 作业在 100% 和 150% 下用 `ci/settings-screens.ps1` 给 `src/VibeUsage.App/State/DemoSettings.cs` 的每个状态（`--test-settings=<编号>` 即假后端，编号和 Mac `SettingsRenderTests` 的图同名）存整窗和客户区的原尺寸截图，客户区再和 Mac 新版同一状态的离屏渲染并排（`settings-compare-*`）；Mac 的图由 `mac-settings` 作业在 macOS 机器上用 `vibe-usage-app@7645d44` 自己的渲染测试现出（只用样例数据）。100% 那台再跑 `ci/settings-smoke.ps1`：讲述人名字和键盘聚焦、侧边栏 ↑ ↓、开关、拖动排序、「没检测到代理时」菜单（键盘和 Esc）、ZCode Key 保存和移除、Cursor 登录和取消、重置确认、复制诊断信息（剪贴板和预览是同一份）、检查更新，以及面板的 Cursor 登录行进设置。产物是 `native-settings-100`、`native-settings-150`。`chain` 作业另在真后端上做「打开设置不联网」：启动读取结束后先不操作看一段（对照），再从托盘菜单打开设置、用 UI 自动化切到「数据同步」和「关于」，期间经代理、假服务、本机 HTTPS、防火墙外连和新启动的托管 node 都应为 0；点「复制诊断信息」之后才开始收集（启动 CLI）。
7. 近期消耗和展开详情同样做法：`usage` 作业用 `ci/quota-screens.ps1 -Match '^13[45]' -Name usage` 给场景 134（近期消耗）、135（展开详情）存 100% 和 150% 原尺寸截图，100% 那台再跑 `ci/usage-smoke.ps1`（周期、大数字单位、小数字换成大数字、曲线悬停、筛选菜单与 Esc、自定义日期、展开详情、分布卡切费用、「其余 N 个」及点外面收起、点进一家锁工具）。产物是 `native-usage-100`、`native-usage-150`。

这些脚本会往运行机注入模拟的鼠标键盘、改主题和缩放，只在 Actions 上跑，不要在真机上运行。

外壳的规矩：

- 不写联网代码。`BannedSymbols.txt` 把下面这些列为编译错误：.NET 的 HTTP（`HttpClient` 及其处理器、`HttpRequestMessage`、`WebRequest`/`HttpWebRequest`/`FtpWebRequest`、`WebClient`、`HttpListener`）、套接字和监听（`Socket`、`TcpClient`、`TcpListener`、`UdpClient`、`NetworkStream`、`ClientWebSocket`、QUIC）、`SslStream`、`SmtpClient`、`Dns`、`Ping`；WinRT 的 `Windows.Web.Http.HttpClient`、各类套接字和监听、后台上传下载、联合源和 AtomPub 客户端；`WebView2`；会去拉地址的图片源（`BitmapImage`、`SvgImageSource`）；启动外部程序或网址的 `Process`、`Launcher`、`RemoteLauncher`。打开网页交给后端的 `open_external`。这是编译期的补充手段，按类型名拦截，拦不住列表外的写法，也不能代替运行时的联网实测。
- 不用键盘鼠标输入类接口（全局热键、低级钩子、`GetAsyncKeyState`、模拟按键）。关面板只靠窗口失活和进程外的无障碍事件钩子：前台变化；只看任务栏进程的鼠标捕获和焦点变化（托盘打开后任务栏本来就是前台，点它的空白处不会换前台）；启动时系统没给前台的话，再看留在前面的那个程序的鼠标捕获。钩子在面板开着时才挂，收起就摘。
- 手动启动、再次启动、键盘打开时面板拿键盘。Windows 只让刚被用户启动的进程在启动早期拿前台，WinUI 初始化会把这次机会用掉，所以 `Program.Main` 在初始化之前先对自己调用 `AllowSetForegroundWindow`，预热窗口也直接以激活方式显示。
- 不用靠反射的数据绑定和运行时加载的 XAML 字符串；界面在代码里搭，JSON 走源码生成。
- 日志只记窗口类名，不记任何窗口标题、输入或设置值。默认在 本身份的本地数据目录下的 `logs\shell.log`，超过 1 MB 时启动换到 `shell.old.log`。

启动参数：`--autostart` 是开机自启登记带的参数，只进托盘；已在运行时再收到它就直接退出，不弹面板。`--fake-backend` 改用内存假后端。其余以 `--test-` 开头的参数只给 CI 用：`--test-data-dir=`（后端的漫游配置和本地数据目录改用这个目录下的 `roaming`、`local`；与 CLI 共用的账号配置 `~\.vibe-usage` 不受它影响，外壳日志的位置另由 `--test-log-dir=` 决定）、`--test-log-dir=`、`--test-pin`（不自动收起）、`--test-expand`、`--test-scroll-end`、`--test-demo=<场景编号>`（假后端的数据和第一次打开时的选中、悬停、展开，见 `State/DemoScenes.cs`；`single` 即 132g，带它就用假后端）、`--test-settings=<状态编号>`（假后端，启动时不开面板、直接打开设置窗口的这个状态，见 `State/DemoSettings.cs`）、`--test-settings-rect-file=`（设置窗口显示后写入句柄、客户区和可见边框）、`--test-rect-file=`、`--test-icon-file=`、`--test-tray-add-failures=`。

## 安装包

`installer/vibe-usage.nsi` 是原生版的 NSIS 安装脚本（#93），由 `installer/build.mjs` 生成安装清单和文件列表后调用 makensis，LZMA 整体压缩，每用户安装、不要管理员权限、不联网。命令：`node native/installer/build.mjs --app <发布目录> --out <安装包.exe> [--kind release|external-test]`，版本号取 `VibeUsage.App.csproj` 的 `<Version>`。

**和 Tauri 0.7.x 同一身份**（按 v0.7.10 实装核对）：产品名「Vibe Usage」，装在 `%LOCALAPPDATA%\Vibe Usage`，主程序 `vibe-usage-app.exe`；卸载登记 `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Vibe Usage`（同样的字段和带引号的写法，Publisher `vibecafe`），`HKCU\Software\vibecafe\Vibe Usage` 记安装目录；快捷方式是开始菜单和桌面的 `Vibe Usage.lnk`。所以原地升级后设置、登录、凭据和开机自启登记都不用迁移，托盘图标的程序路径也不变。外测版是「Vibe Usage Test」：独立的安装目录、卸载登记、快捷方式、安装日志和安装互斥量。

| App 身份 | 正式版 / 候选包 | 外测版 |
|---|---|---|
| 产品名、当前用户的开机自启 Run 值名 | `Vibe Usage` | `Vibe Usage Test` |
| 会话内单实例互斥量 | `Local\VibeUsage.Native.SingleInstance` | `Local\VibeUsage.Test.Native.SingleInstance` |
| 托盘窗口类 | `VibeUsage.Native.TrayHost` | `VibeUsage.Test.Native.TrayHost` |
| `%APPDATA%`、`%LOCALAPPDATA%` 下的子目录 | `ai.vibecafe.vibe-usage.windows` | `ai.vibecafe.vibe-usage.windows.external-test` |
| 更新 | 按原有节奏检查，可手动检查和安装 | 编译期禁用，关于页显示「外测」 |

构建外测包时，先用 Cargo 的 `--features external-test-diagnostics` 编译 `vibe-ffi`，再用 `dotnet publish -p:NativeBuildKind=external-test` 发布带这份 DLL 的外壳，最后给这个发布目录传 `--kind external-test` 打包。两个身份各有发布目录，正式版保留原来的主程序路径和托盘图标 ID 1。

设置和最近十次同步记录随身份保存在漫游目录，外壳、同步和外测诊断日志写各自的本地目录。自启开关和旧值补 `--autostart` 只操作本身份的登记，补参数时保留任务管理器的启用状态。**两版共用** `~\.vibe-usage` 里的 CLI 账号配置、同步状态，以及凭据管理器里的 Cursor 登录和 ZCode Key。在外测版重置账号配置、退出 Cursor 或删除 ZCode Key 也会影响正式版。

**进入方式**

| 怎么启动 | 结果 |
|---|---|
| `/P /UPDATE /R`（0.7.6 起的 App 内更新） | 只显示进度条，覆盖安装，不新建快捷方式，装完重开 |
| 不带参数，且登记着更旧的版本（0.7.5 及更早的 App 内更新、双击） | 同上，和 Tauri 钩子的接管规则一样；这里直接设上三个开关，不再重启自身 |
| 不带参数，首次安装 / 同版本 / 已装更新的版本 | 完整向导：首装可选目录；同版本写明「重装一遍」；降级写明已装版本更新 |
| `/S` | 静默安装；加 `/R` 才重开；首次安装建两个快捷方式（`/NS` 不建），升级不动快捷方式 |
| `/P`（不带 `/UPDATE`） | 被动安装。同版本时 Tauri 模板会先跑旧卸载程序、删掉开机自启项，这里不会 |

**安装、覆盖更新和卸载时的「请退出」**

安装器按完整路径打开目标 App 进程，找本身份的托盘窗口，核对窗口所属 PID 后异步投递 `WM_APP + 3`。App 按托盘「退出」的顺序收起窗口、移除图标、关闭后端和子进程，将结果写入 `shell.log` 后退出。安装器最多给 8 秒，包括等待刚启动的 App 创建托盘窗口。旧版收不到消息或 App 无响应时，再强制结束已核对的进程。最后按完整路径清理本安装目录里残留的内置 Node。

**顺序（先检查再动手）**：系统版本和架构（低于 1809、32 位、Windows 10 on Arm 拒装）→ 新文件解到安装目录里的 `.install-staging`，逐个核对齐全 → 请本安装目录的 App 退出，再按完整路径清理仍在运行的 App 和内置 Node（向导里先问一句）→ 独占打开每个要被替换的旧文件，确认没有别的程序占着（最多等 5 秒）→ 逐个改名换入 → 删掉旧清单有、新清单没有的文件 → 写卸载程序 → 换上新清单 → 写登记和快捷方式。解压前检查系统临时目录与安装目录所在卷的可用空间，同卷按两份新版大小（NSIS 解压和安装暂存各一份）合计再加一成，分卷各按一份再加一成，查询失败则跳过预检。前四步失败时（包括解压时真的写不进去：写不进的文件跳过，由核对接住，不弹 NSIS 的中止/重试框）安装目录一个文件都没动：清掉本次解压的暂存文件，本次结束过的 App 或带 `/R` 时原来的 App 会重新打开（重试过几轮也算）；换入中途失败时登记和清单还是旧版，再运行一次安装包就能补全。拒装和失败时要重开的 App 如果还在（0.7.x 的更新器启动安装包后才退出，最多约 5 秒），先等它退出最多 10 秒再打开；10 秒后仍在运行的是用户开着的，不再多开一个。

**安装清单** `install-manifest.txt`：ASCII 文本，第一行是 `#` 开头的说明，之后每行一个相对安装目录的文件路径（反斜杠），不含清单自己和 `uninstall.exe`。升级时，没有清单的安装按 Tauri 0.7.x 的四个文件处理；0.7.2 及更早的 `cli\` 目录在两个入口文件都在时整个删掉（沿用 Tauri 钩子）。没能删掉的旧文件会留在新清单里，下次更新或卸载再删。卸载按清单删文件和空目录。勾选删除应用数据时，只删本身份的漫游和本地数据目录。开机自启项只在它指向本安装的主程序时删除。外测卸载器也按这个条件清理旧外测写在 `Vibe Usage` 名下的登记。回退包的清理钩子读的是同一份清单。

**退出码**：0 成功；1 用户取消；10 系统不支持（什么都没改）；11 文件被占用（什么都没改）；12 换入中途失败（再运行一次补全）；13 解压失败或不完整（什么都没改）；15 磁盘空间不够（解压前就查，什么都没改）；14 已有安装程序在运行。卸载 3010：有文件要重启后才删得掉（沿用 Tauri 卸载钩子）。每次运行追加日志到 `%TEMP%\VibeUsage-Setup.log`（外测版 `VibeUsage-Test-Setup.log`），只记版本、模式、路径和结束了哪些进程，超过 1 MB 从头写。

**回退包**沿用冻结的 Tauri 代码和原地升级参数。打包时传入高于原生版的版本，额外加载 `src-tauri/windows/fallback-hooks.nsh`。Tauri 写完自己的文件后，钩子用原生安装器共用的清单读取函数，保留两个外壳共有的四个资源，删除列出的原生专属文件及随之变空的目录，最后删除清单。遇到文件占用等清理错误，安装失败并保留清单，关闭占用程序后用同一包带 `/P /UPDATE /R` 重试。发布渠道切换见 [Windows 发版说明](../docs/RELEASING.md)，限速和双向升级的四条 CI 路线见 [Windows 一键更新](../docs/WINDOWS_UPDATE.md)。

**签名范围**（SignPath 年度额度已用完，当前发布不签名）：要签的是我们自己的文件——`vibe-usage-app.exe`、`vibe-usage-app.dll`、`VibeUsage.Backend.dll`、`VibeUsage.Display.dll`、`vibe_ffi.dll`，以及卸载程序（makensis 的 `!uninstfinalize`）和安装包（`!finalize` 或打包后签）。`node.exe`（OpenJS 已签）和 Windows App SDK、.NET 运行库（微软已签）不重签。接 SignPath 时用 `scripts/signpath-tauri-sign.ps1 <文件>` 这个原地签名的接口。

**CI**：`.github/workflows/native-installer.yml`。`build` 在 Windows 2025 上发布 App、打正式版和外测版安装包（体积写进运行摘要），另打几个只给 CI 用的测试包：版本号加一并多一个文件、解压完就退出、换到一半就退出、要求一个不存在的系统版本号。`scenarios` 在 Windows 2022 上每台机器跑 `installer/ci/scenarios.ps1` 的一个场景：从 GitHub Release 下载 Tauri 0.7.2 / 0.7.5 / 0.7.10 正式安装包（核对 `latest.json` 的 SHA-256）装好，写入编造的设置、CLI 登录（指向本机关闭的端口）、凭据管理器条目、开机自启项（真实的不带引号格式，和带引号的旧格式），再按各进入方式升级、首装、修复、原生版升级和降级、文件被占用（含重试后取消）、解压时真实写入失败、两种中断、拒装（含旧 App 还在退出）、外测版和正式版并存，核对退出码、安装日志、安装目录正好是清单上的文件、登记和快捷方式、哪些进程被结束或启动、用户数据原样、卸载干净。装好的 App 和它的 Node 外连都被防火墙拦住。只改安装器时不触发 `native-app.yml`；只改场景脚本时可以手动运行并填 `installers-from-run` 复用上一轮的安装包。
