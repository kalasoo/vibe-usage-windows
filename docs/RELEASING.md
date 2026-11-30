# Windows 发版说明（Release notes）

## 发版说明从哪来

正式版和公测版都用带注释的标签。工作流把标签说明写进发布草稿，附件齐备后公开。轻量标签不能用来发版。

## 发布渠道

| 源码发布类型 | 标签 | 发布页与更新入口 |
|---|---|---|
| `stable` | `vX.Y.Z` | 正式页设为 Latest。安装包、`latest.json` 和逐字节相同的 `preview.json` 一起公开。 |
| `preview` | `preview-X.Y.Z` | 原生正式安装身份。公测页标为 prerelease，`make_latest: false`，附安装包和本次 `preview.json`。核验实物后，只替换 Latest 页的 `preview.json`。 |
| 已演练的 Tauri 应急包 | `fallback-X.Y.Z` | 单独授权后人工发布为 Latest，两份清单都指向已演练的回退包。 |

原生待发提交在 `VibeUsage.App.csproj` 中填写 `Version` 和 `WindowsReleaseType`。发布类型只供工作流选择标签，不写用户偏好。三类标签共用一个递增的三段数字序列，例如正式 0.8.0、公测 0.8.2、正式 0.8.4。版本号必须高于其他所有保留标签的版本，包括撤回的正式、公测和回退版。不能用 `-beta` 后缀，也不能用同一数字把公测转正。

等上一个公共标签（`v*`、`preview-*`、`fallback-*`）的发版作业结束后再推新标签。较高的标签可能使前一次发布触发 `must exceed retained tag`，同一并发组也只保留一个待运行项。

构建作业核对安装包的 Windows 产品名、版本资源和最终 SHA-256。两份清单沿用 `version`、`notes`、`pub_date`、`url`、`sha256`；下载地址固定在安装包自己的标签页。两种外壳的安装包目前均未签名（#113）。手动运行候选、外测和演练都只生成 Actions 附件。

### 第一次发布原生版前

1. 仓库 Actions 变量 `WINDOWS_RELEASE_SHELL` 留空期间，匹配 Tauri 源码版本的 `v0.7.x` 标签沿用原流程。开发、评审和演练只手动运行工作流。
2. 在待发提交上运行 `Release → rehearsal`，起点用拟发的原生版本。核对四份场景结果、常规 Tauri CI、原生 CI 和安装器场景。下载并保存已演练的回退 EXE、运行号和 SHA-256，供需要回退时使用（Actions 附件有保留期限）。
3. 在 Windows 真机用候选包复核双击、App 内进入方式、SmartScreen、重开及数据保留。确认当前 latest 标签、拟发标签、说明文字、安装包名称、回退及恢复版本递增。Tauri 模板按进程名查找运行中的 App，演练回退时先关闭并排的外测版。
4. Hogan 当次同意正式发布后，由维护者把仓库 Actions 变量 `WINDOWS_RELEASE_SHELL` 设为 `native`，再推送待发提交上的带注释标签。标签必须等于 `v` 加 `VibeUsage.App.csproj` 的版本。切换后所有正式标签只选原生构建，版本不符会在打包前失败。常规 Tauri CI 继续运行。
5. 首版 0.8.0 在自己的页上建立两个入口。从 `releases/latest/download/latest.json` 和 `releases/latest/download/preview.json` 读回原始字节，核对 Latest 标签、清单版本、安装包名称与地址，再用下载实物核对本次已验证的安装包字节。两档均通过后才开放第一次公测。

### 公测与中断重跑

1. 发布前运行以拟发版本为起点的回退演练，保留能覆盖本次公测的更高版本回退包、再高一号的原生恢复包、运行号及摘要。确认 Latest 正式页允许替换附件，核对当前两份清单。每次推标签都需 Hogan 当次同意。
2. `release.yml` 将正式和公测标签作业串行。构建成功后，当前运行的 `release-input` 附件保留原包、Windows 版本资源核对结果、本次清单。公测另存 `baseline/page.json` 中的正式页 ID 和标签，以及该页原样的两份清单。维护者应在附件到期前留存撤回所需的基线。
3. 发布作业先比对已上传附件，同一标签同名不同内容会停止。公测页公开后，从固定公测地址读回清单和 EXE，核对内容，再比较 Latest、正式页 ID 和两份旧清单。替换后从两个公共入口复核，稳定清单须与留存字节相同。替换或读回失败时，按原正式页 ID 恢复旧预览清单并从其标签地址回读。
4. 上传中断可在同一 Actions 运行重跑失败作业，复用 `release-input`。草稿补传缺失或未完成的附件，已公开页只核验。若覆盖时 runner 消失，重跑可用留存基线补回清单。已撤下的 EXE 不得补发。人工撤回和应急发布要等公共标签作业结束，并在完成前暂停推新标签。

   若已有更高的保留标签，须换用高于所有保留标签的版本。若 Latest 或旧附件变化，停止当前发布，按公测页进度重新准备。

   - 尚未建草稿时，先删除本次运行的 `release-input` 附件，再选 **Re-run all jobs** 以新基线重建。
   - 草稿或公测页已存在时，重建会改变安装包字节，`stage` 会拒绝同名冲突，只能换用更高版本。

### 发布已演练的应急包

按[撤回步骤](WINDOWS_UPDATE.md#撤回)处理问题版，并另取 Hogan 当次授权。保持 `WINDOWS_RELEASE_SHELL=native`，保留原始附件名，确认回退号高于所有保留标签。用 `node scripts/publish-windows-release.mjs check vibe-cafe/vibe-usage-windows fallback-X.Y.Z` 检查版本，再对留存 EXE 运行 `node scripts/generate-updater-manifest.mjs <回退包.exe> --fallback-version X.Y.Z`。核对两份清单字节相同、摘要与演练记录一致、地址固定为 `releases/download/fallback-X.Y.Z/<回退包文件名>`。

在检出获准的带注释回退标签后，将演练附件（含 `installer-info.json`）和两份新清单放进同一目录。旧演练附件缺少 `installer-info.json` 时，在 Windows PowerShell 7 用 `./scripts/inspect-windows-installer.ps1 -Installer <原包.exe> -Version X.Y.Z` 从原包读取产品名、版本和摘要。运行 `node scripts/publish-windows-release.mjs stage <仓库> <标签> <目录>` 核对版本、实物、既有附件并备齐草稿。人工将核验过的草稿公开为正式 Latest，再运行同一脚本的 `route <仓库> <标签> <目录>` 从公共地址核验 Latest、双清单和 EXE。重跑时复用原目录中的清单和包。下一个原生正式版使用更高数字。

## 模板

打标签时用 `git tag -a vX.Y.Z -F <说明文件>`，说明文件按下面的格式写：

```text
Vibe Usage for Windows X.Y.Z

- 修复：……（#PR）
- 功能：……（#PR）

首次安装如果看到「Windows 已保护你的电脑」，点「更多信息」→「仍要运行」。
```

## 检查项

- [ ] 标签是带注释的标签，第一行是 `Vibe Usage for Windows X.Y.Z`。
- [ ] 每一条改动写清是修复还是功能，并带上 PR 编号。
- [ ] 最后一段是安装提示。安装包换成 Windows 信任的签名、并且下载后不再被 SmartScreen 拦下之前，每一版都要保留这一句。
- [ ] 推送标签后，打开 Release 页面，确认说明文字显示完整。
