# 原生宿主接口 v1

C 签名见 [vibe_ffi.h](vibe_ffi.h)。Windows x64 加载 `vibe_ffi.dll`，macOS 加载 `libvibe_ffi.dylib`。命令名沿用 Rust 名称，JSON 字段采用 camelCase。[commands](commands/) 中每个文件以命令命名，包含一个参数对象和对应的成功值。[events](events/) 保存完整事件信封。样例均为合成数据。

## 调用和内存

1. 每个应用进程初始化一个后端。传入接口版本、回调和包含 `roamingConfig`、`localData`、`resources`（三个绝对路径）、`version`、`autostart` 的 JSON。可选的 `appBuild`、`appCommit` 标识宿主的构建号和提交号。诊断日志使用宿主的 `version`，缺少的构建号或提交号记为 `unknown`。版本不符会在启动任何服务前返回 `versionMismatch`。正式版和外测版在编译期区分，外测启用 `external-test-diagnostics`。
2. 宿主为每次调用分配大于零、递增的 64 位请求号，在提交前登记接收者。多个提交线程应共用同一把提交锁。接受时立即返回同一请求号和空错误指针。拒绝时返回零和错误字符串，宿主直接处理。每个已接受请求恰好收到一个结果，任务可以交错完成。JSON 不合法、未知命令和任务 panic 都通过该请求的结果返回。
3. 输入字符串由宿主分配，调用期间有效。Rust 为每个非空的同步错误和每个回调信封分配独立的 UTF-8 C 字符串。宿主复制或解码后，在 finally 中将原指针交给 `vibe_free` 一次。结果中字符串可以包含 JSON 转义的 NUL；`vibe_free(NULL)` 可直接调用。
4. 回调在后台线程运行，初始化返回前也可能收到事件。回调只复制消息、归还字符串并投递到宿主队列。宿主保持回调有效直至关闭返回。进入其他 DLL 操作前应退出回调栈，尤其是收到 `request-exit` 时应投递退出动作。
5. 回调内或其他已进入 Tokio 运行时的线程调用 `vibe_close` 会立即收到 `closeFromRuntime`。宿主应将关闭动作投递到界面线程。在该线程关闭时，后端停止接收命令，取消在途任务，交付所有已接受请求的结果，并等待所有宿主回调退出。关闭返回后不会再有回调，重复关闭返回同一结果，新命令返回 `closed`。
6. 子进程监督器保留原有的 5 秒退出确认期限。worker 结束后，运行时最多再等 100 毫秒。已经开始的 DNS、PAC 求值、`node -v` 等阻塞工作可自行收尾，这些闭包不调用宿主。100 毫秒仅适用于运行时的最后一步。DLL 随进程保持加载，下一次启动使用新进程。

成功、失败和事件的信封示例：

```json
{"kind":"result","requestId":12,"value":{"status":"idle"}}
```
```json
{"kind":"result","requestId":13,"error":{"code":"cancelled","message":"请求已取消"}}
```
```json
{"kind":"event","name":"update-cleared","payload":null}
```

同步错误直接返回同形状的 `{code,message}`。无返回值的命令成功时带 `"value":null`。接口层不记录命令参数、凭据或回调正文。

| 错误码 | 宿主收到它的条件 |
|---|---|
| `versionMismatch`、`alreadyOpen` | 接口版本不匹配，或已成功初始化 |
| `invalidRequestId`、`closed` | 请求号没有递增，或当前无法接收命令 |
| `closeFromRuntime` | 在 Tokio 运行时线程调用关闭，包括宿主回调内 |
| `invalidArguments`、`unknownCommand` | 参数格式无效，或命令未注册 |
| `backend` | 服务返回失败，`message` 只携带原因，例如 `fetch_usage` 的失败样例 `{"code":"backend","message":"未配置"}`。提示前缀由界面决定 |
| `cancelled`、`panic` | 在途任务被关闭取消，或后端发生 panic |
| `internal`、`shutdown` | 创建运行时或编码失败，或后端未能确认子进程已退出 |

## 状态订阅

初始化、`panel_opened` 和 `select_period` 可传 `classic: true`。经典模式启动时选 24H，打开面板、选周期和同步成功时只读取所选周期的 `/api/usage`，筛选使用回复里的桶和会话。省略该字段沿用新版的时长查询与预取。

`panel_opened` 和 `select_period` 带 `query` 和生效的 `filters`（`sources`、`hostnames` 字符串数组）。旧宿主省略打开命令的筛选时使用空筛选。`select_period` 返回所选周期的用量。`change_filters` 只按当前周期更新活跃时长。`activity-updated` 携带同样的周期和筛选，以及包含 `series` 的服务端时长结果；`data: null` 表示读取失败。面板打开或切换条件时可直接收到缓存结果。同条件的在途请求由后端合并。

外壳可在 `panel_opened` 和 `select_period` 传入本地 `context`。在这个上下文内，当前选项的用量、错误和时长事件带回 `context`，外壳处理排队事件时据此核对账号、时区和日期。成功结果返回时若已切走，后端通过 `shortcut-ready` 在进程内交付 `context` 和一份 `usage` 或 `activity` 快照，预取也走这条路径。用量数据和时长快照的 `desktopReadId` 由后端按读取结果分配。选择周期时可传 `knownReadId`，用量版本相同就返回 `null`，新版本继续返回完整用量。省略该参数时成功结果始终包含用量。时长按周期、工具和终端独立交付。

C# 外壳共用一个 `IBackend`。创建 `NativeBackend` 时传入界面线程的 `SynchronizationContext`，或在已有该上下文的界面线程创建。结果以 Task 返回，事件在同一队列上按顺序转交。窗口关闭时释放它的订阅，应用退出时释放后端。`NativeBackend.Dispose()` 遇到原生关闭错误时将结果保存在 `CloseError`，成功时该属性为 null。`shutdown` 表示子进程退出未能确认，重复释放可以安全返回。

`get_settings`、`update_setting` 的回执和 `settings-updated` 事件均包含 `updateChannel`（`stable` 或 `preview`）和 `autoCheckUpdates`（布尔值）。例如 `{"change":{"updateChannel":"preview"}}` 和 `{"change":{"autoCheckUpdates":false}}` 分别只写一个偏好。首次默认 `stable` 和 `true`。切换通道先发 `update-cleared`，再发设置快照。旧检查不能发布候选，下载中切换返回错误。外测构建通过 `get_app_status.updatesAvailable=false` 告知外壳隐藏控件，后端也拒绝编辑和更新命令。

设置快照包含两种面板共用的 `quotaDisplayMode`（`used`、`remaining`）。缺省为 `used`。`{"change":{"quotaDisplayMode":"remaining"}}` 只修改 `settings.json` 中的这项设置。

设置快照包含新版面板的 `recentUsageMetric`（`cost`、`token`、`activeTime`）。缺省为 `cost`。`{"change":{"recentUsageMetric":"token"}}` 只修改 `settings.json` 中的这项设置。

`WatchUpdatesAsync` 同时处理发现新版和撤回，`WatchQuotasAsync` 同时处理额度快照和刷新状态。两者先挂事件再读当前值；读回之前已交付了新事件，就丢弃旧快照。其他状态共用 `WatchAsync`，传入当前值读取方法和对应的事件选择器。

```csharp
using var updates = await backend.WatchUpdatesAsync(showUpdate);
using var quotas = await backend.WatchQuotasAsync(showQuotas);
```

`get_rate_limits` 读所有已启用订阅，`force` 决定是否忽略缓存间隔。`refresh_quota` 接受一个 `provider`，强制读该订阅。已关闭的订阅只返回缓存。刷新期间再点任一范围会合并到当前读取。两个命令都返回全部已启用订阅的快照。

`rate-limits-updated` 同一轮的 `scope` 相同（`null` 表示全部，产品 ID 表示单家），`snapshots` 包含所有已启用订阅。开始和进度事件的 `refreshing` 为真，`providers` 只列仍待读取结果的产品。结束事件的 `refreshing` 为假，`providers` 列出本轮实际读取的全部产品。`get_cached_rate_limits` 返回当前状态，空闲时 `scope` 为 `null`、`providers` 为空。开机等待代理时 `refreshing` 为真、产品列表为空。

## 无界面开发和验证

`FakeBackend` 默认从共享样例返回合成结果。可以用 `Publish` 推送类型化事件，或用 `Respond` 模拟特定命令的等待、失败及连续响应。设置按项修改、登录项开关及已推送的状态保存在实例内存中。

正式库使用 `cargo build --release -p vibe-ffi`。真库冒烟使用相同的分发、线程、编解码和 C ABI，以 `--features smoke` 编译。冒烟握手号为 `0x80000001`，与生产 DLL 相遇会在初始化前失败。该构建仅接收本机测试用的读取、托盘费用显示开关以及合成的 panic、挂起命令；初始化不执行发现、访问凭据或启动联网任务。该库仅用于测试。

在仓库根目录构建并运行 macOS 冒烟：

```sh
cargo test --locked -p vibe-ffi
cargo build --locked --release -p vibe-ffi --features smoke
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_HOME="$PWD/.display-cli" NUGET_PACKAGES="$PWD/.display-packages" ~/.dotnet/dotnet test native/tests/VibeUsage.Backend.Tests -c Release -p:SmokeLibrary="$PWD/target/release/libvibe_ffi.dylib"
```

Windows CI 向同一个测试项目传入 Release 生成的 `vibe_ffi.dll`。不加载 DLL 的契约与假后端测试可用 `--filter 'Category!=Smoke'` 单独运行。
