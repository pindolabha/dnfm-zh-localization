# 从 GitHub 恢复研究环境

这份说明以本地工作目录、临时脚本和旧聊天都不可用为起点。

## 取回资料

1. 克隆 `pindolabha/dnfm-zh-localization`。
2. 从 [时风 Android 2227 研究样本](https://github.com/pindolabha/dnfm-zh-localization/releases/tag/research-android-2227) 下载 `Shifeng.apk` 和 `2227.zip`，放到仓库的 `local/` 目录。
3. 准备韩服 Windows DNFM 安装。仓库工具对已分析版本的关键文件做 SHA-256 检查。遇到新版本先建立新的资源对应，旧版偏移仅用于复现。

| 文件 | 用途 | 字节数 | SHA-256 |
| --- | --- | ---: | --- |
| [Shifeng.apk](https://github.com/pindolabha/dnfm-zh-localization/releases/download/research-android-2227/Shifeng.apk) | 时风安装包，Android 版本 `130.0.0` | 17,498,900 | `b3817847ebd4677b73b7b57655fafba165d6c3209ee594adb96b468f08580b91` |
| [2227.zip](https://github.com/pindolabha/dnfm-zh-localization/releases/download/research-android-2227/2227.zip) | 原始安卓汉化资源，`ResourceVersion=2227` | 232,814,036 | `e4075a606af5299cbd18f80a12685327cfab67b4ea8210ae0825f7a6ce39b289` |

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath ./local/Shifeng.apk, ./local/2227.zip
pwsh -File ./tools/Inspect-TextTables.ps1
pwsh -File ./tools/Inspect-AndroidIndex.ps1 -ArchivePath ./local/2227.zip
```

第一项离线检查应输出 `shared keys=7616`，并验证 `장비 → 装备` 只变更一条文字。第二项应输出 1,267,952 条索引记录和 59,419 条分包引用变化。时风资源已归档，复现分析无需重新安装安卓模拟器或通过时风下载。

## 保存过的证据

- `2227.zip` 来自安卓共享存储的 `Download/trzip/2227.zip`，由腾讯模拟器的数据盘只读导出。
- 原 ZIP 有 310 个文件。已用归档内 `com.nexon.mdnf/md5.json` 复核 309 条校验项。`f398` 与 `ef37` 的安装后副本与 ZIP 内文件逐字节一致。
- [桌面发布流程](desktop-release.md) 说明如何用源码和现有助手 EXE 恢复打包输入，生成新的单文件版。仅重建桌面程序时无需下载本页的安卓研究样本。
- [资源格式与失败实验](format-notes.md) 保存两端资源映射及已排除的方向。
- [单点实验记录](experiments/) 保存背包按钮和任务样本的原文、替换目标及校验值。

Release 归档的是研究输入。现版 Windows 已收到基础文字及字体的游戏内验证反馈。复现实验和重建现版样包见 [技术手册](technical-workflow.md)。
