# DNFM 简体中文本地化

这是《地下城与勇士 Mobile》韩服 Windows 客户端的本地化研究项目。目标是按游戏版本生成可验证、可还原的中文资源，更新后能复用译文。

**当前进度** · Windows 游戏内已验证基础中文文本和时风字体。当前测试包继续处理套装属性、战令和宠物预览。活动图片字、好友称号与在线时间仍待完善。

## 当前工作流

1. 从已恢复的官方资源建立基线。时风 APK 和 2227.zip 放在 local，原版备份放在 backups。
2. 用 tools/Build-Updated-Localization.cmd 从本地译文库重建 Windows 文字包。新键及韩文原文变化的条目进入复核。
3. 用 tools/Check-Updated-Ui.cmd 列出活动、战令及称号资源的变更。优先使用本地基线，干净检出时可使用仓库中的现版基线。
4. 具体决策和现版的测试入口见 [维护 Skill](skills/dnfm-localization/SKILL.md)。构建输出留在 output，覆盖与还原手动执行。

## 从这里接手

- [DNFM Windows 汉化技术手册](docs/technical-workflow.md) 从单条资源讲解到整包构建、手动覆盖和版本还原。

- [丢失本地文件时怎么恢复](docs/recovery.md) 提供样本下载、SHA-256 和复现命令。
- [接手说明与实验结果](docs/handoff.md) 记录已确认的资源结构、目前的阻塞点和下一次实验。
- [资源格式与失败实验](docs/format-notes.md) 保存资源映射和已经验证会失败的路径。
- [实验记录](docs/experiments/) 保存单点文字实验的目标、文件指纹和离线验证范围。
- [离线文字表检查工具](tools/Inspect-TextTables.ps1) 用本机已安装的游戏复现文字表读取、译文配对和单条往返验证。

## 复现离线检查

用 PowerShell 7 运行，`GameRoot` 指向本机游戏安装目录。

```powershell
pwsh -File ./tools/Inspect-TextTables.ps1 -GameRoot 'D:\DNFM'
```

工具先核对已知版本的文件指纹，然后在内存中完成解包、读取及修改测试。它只读取安装目录，输出表项统计和「장비 → 装备」的离线往返验证。指纹不符时，应重新定位当前版本的文字表，更新检查工具后再运行。

## 安卓研究样本

时风 APK 和原始 Android 2227 汉化资源包已放在 [GitHub Release](https://github.com/pindolabha/dnfm-zh-localization/releases/tag/research-android-2227)。查看 [恢复说明](docs/recovery.md) 可核对哈希和复现两端资源索引。Windows 游戏客户端、提取出的完整译文表和本机运行日志仍保留在本地。


## 构建 Windows 单点样包

```powershell
pwsh -File ./tools/Build-WindowsTextSample.ps1 -GameRoot 'D:\DNFM'
```

输出为 `output/windows-inventory-equipment-offline.zip`。其中包含第 1 组文字分包、同步更新的索引和校验清单。从新索引读回时，「装备」是唯一变化。同组另外 59 条资源的压缩内容保持一致，8 条后续索引偏移随目标记录长度变化。

这是早期离线样本。后续选角页「开始游戏」、完整文字包及字体修复已有实际显示反馈。构建工具的输出路径必须位于游戏安装目录之外。