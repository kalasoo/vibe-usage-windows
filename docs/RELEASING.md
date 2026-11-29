# Windows 发版说明（Release notes）

## 发版说明从哪来

`.github/workflows/release.yml` 用 `softprops/action-gh-release` 创建 Release 时不传 `body`，所以 GitHub Release 页面上显示的发版说明，就是 `v*` 标签自带的说明文字（带注释标签的 message）。也就是说，发版说明是打标签时人工写的，流水线里没有模板。轻量标签（`git tag v1.2.3` 不带 `-a`）没有说明文字，Release 页面会是空的。

## 发布渠道

正式标签只由 `release.yml` 的 `publish` 作业上传安装包和 `latest.json`，显式传 `make_latest: 'true'`。清单沿用原字段，`url` 指向这个标签的 x64 安装包，`sha256` 由最终 EXE 字节计算。Tauri 和原生版都不签名（#113），签名文件范围保留在 `native/README.md`。

### 第一次发布原生版前

1. 仓库 Actions 变量 `WINDOWS_RELEASE_SHELL` 留空期间，匹配 Tauri 源码版本的 `v0.7.x` 标签沿用原流程。开发、评审和演练只手动运行工作流。
2. 在待发提交上运行 `Release → rehearsal`，起点用拟发的原生版本。核对四份场景结果、常规 Tauri CI、原生 CI 和安装器场景。下载并保存已演练的回退 EXE、运行号和 SHA-256，供需要回退时使用（Actions 附件有保留期限）。
3. 在 Windows 真机用候选包复核双击、App 内进入方式、SmartScreen、重开及数据保留。确认当前 latest 标签、拟发标签、说明文字、安装包名称、回退及恢复版本递增。Tauri 模板按进程名查找运行中的 App，演练回退时先关闭并排的外测版。
4. Hogan 当次同意正式发布后，由维护者把仓库 Actions 变量 `WINDOWS_RELEASE_SHELL` 设为 `native`，再推送待发提交上的带注释标签。标签必须等于 `v` 加 `VibeUsage.App.csproj` 的版本。切换后所有正式标签只选原生构建，版本不符会在打包前失败。常规 Tauri CI 继续运行。
5. 发布后从 `releases/latest/download/latest.json` 回读版本、地址和摘要，下载实物重算 SHA-256，并核对 Latest 所指 Release。

需要向用户发出已演练的回退包时，另取 Hogan 当次授权。按《Windows 一键更新》的撤回步骤处理问题版。用已保留的回退 EXE 运行 `node scripts/generate-updater-manifest.mjs <回退包.exe> --fallback-version X.Y.Z`，在本地生成应急清单。核对摘要与演练留存值一致，清单版本是 `X.Y.Z`，下载地址对应 `fallback-X.Y.Z` 标签及实际附件名。获准的人工应急 Release 使用该标签，显式设为 Latest。下一个正式原生版本要高于已发的回退版本。全程保留 `WINDOWS_RELEASE_SHELL=native`。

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
