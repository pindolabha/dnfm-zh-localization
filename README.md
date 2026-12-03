# DNFM 简体中文本地化

这是《地下城与勇士 Mobile》韩服 Windows 客户端的本地化研究项目。目标是按游戏版本生成可验证、可还原的中文资源，更新后能复用译文。

**当前进度** · Windows 游戏内已验证基础中文文本和时风字体。当前测试包继续处理套装属性、战令和宠物预览。活动图片字、好友称号与在线时间仍待完善。

## 当前工作流

1. 从已恢复的官方资源建立基线。时风 APK 和 2227.zip 放在 local，原版备份放在 backups。
2. 用 tools/Build-Updated-Localization.cmd 从本地译文库重建 Windows 文字包。新键及韩文原文变化的条目进入复核。
3. 用 tools/Check-Updated-Ui.cmd 列出活动、战令及称号资源的变更。优先使用本地基线，干净检出时可使用仓库中的现版基线。
4. 具体决策和现版的测试入口见 [维护 Skill](skills/dnfm-localization/SKILL.md)。构建输出留在 output；覆盖可手动执行，也可先启动 `tools/Start-AutoLocalize.cmd`，由监听在每次更新器还原后自动重新覆盖。还原用 Restore。

## 启动时自动重新覆盖

`NGM64.exe` 启动时会检查游戏资源，并可能把改过的资源写回原版。`tools/Start-AutoLocalize.ps1` 是手动启动的会话级监听。它检测更新器的启动，在更新器退出后调用 `Test-EquipmentPatch.ps1 -Action Install`，再按共享资源清单校验补丁。电脑重启后需要重新双击启动监听。

更新器退出、汉化校验通过且游戏启动后，监听脚本会保护两个脚本文字文件，游戏仍可读取。游戏退出、监听器停止或检测到更新器重新启动时，文件保护会解除。日志中的 `PROTECT enabled` 和 `PROTECT released` 分别表示保护开始和结束。需要关闭会话保护时，可通过 `Start-AutoLocalize.ps1 -NoSessionProtection` 启动监听。

实测（2026-11-29，`windows-localization-ui-labels.zip`）：

| 事件 | 相对触发时刻 |
| --- | --- |
| `Nexon Patcher` 关闭 | 0 ms |
| 开始覆盖 | +152 ms |
| 旧版覆盖完成，8/8 Patched | +1,501 ms |
| `DNFM.exe` 启动 | +1,726 ms |
| 游戏窗口出现 | +2,490 ms |

17 文件包在离线副本上覆盖并校验约 2.1 秒；窗口关闭到 `DNFM.exe` 启动实测约 1.7–3.2 秒，游戏读取文字表约在启动后 6 秒，仍有几秒余量。

- 启动：双击 `tools/Start-AutoLocalize.vbs`（完全不弹窗）；需要看启动提示时用 `tools/Start-AutoLocalize.cmd`（会显示约 4 秒）
- 停止：双击 `tools/Stop-AutoLocalize.cmd`
- 重启后不自动恢复，需要再双击一次启动；不启动监听时仍可手动双击 `Apply-Equipment-Test.cmd`
- 覆盖子进程用 `CreateNoWindow` 启动并重定向输出，不会弹出控制台窗口；监听器本身也是隐藏窗口
- 打包/更新清单后运行 `Test-EquipmentPatch.ps1 -Action Backup`，建立当前版本唯一的一套原版备份并删除旧目录
- 覆盖前把清单里的原版备份到 `backups/<索引前12>-<分包前12>`（当前 `backups/905A3A3BC64C-D17DE83B0C9B`）；备份缺失或与清单不一致时，只要游戏里当前是原版就从它重写备份，否则中止
- 覆盖或还原成功后自动删除旧版本的备份目录，只保留当前这套；`-KeepOldBackups` 可保留旧目录
- 日志：`output/auto-localize.log`；超过 4 MB 时下次启动轮转为 `.log.1`
- 空闲开销：空闲时每秒一次进程查询，实测约 1% 单核、约 87 MB 私有内存；只在更新器存活的那几秒用 200 ms 轮询窗口
- 只有检测到 `NGM64.exe` 启动才会触发，游戏已在运行时不会写入任何资源
- 游戏版本更新后先重建包。包与当前 `DNFM.exe` 不匹配时只记录 `ABORT`，不改文件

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
