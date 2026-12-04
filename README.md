# DNFM 简体中文本地化

这是《地下城与勇士 Mobile》韩服 Windows 客户端的本地化研究项目。目标是按游戏版本生成可验证、可还原的中文资源，更新后能复用译文。

**当前进度** · Windows 游戏内已验证基础中文文本和时风字体。当前测试包继续处理套装属性、战令和宠物预览。活动图片字、好友称号与在线时间仍待完善。

## 仓库目录

| 位置 | 放什么 |
| --- | --- |
| [desktop/](desktop/) | Windows 桌面程序源码 |
| [tools/](tools/) | 构建、校验和本机测试入口，原有双击入口不变 |
| [tools/config/](tools/config/) | 构建配置和安装清单；图集、场景、文字规则分别放在 [atlas/](tools/config/atlas/)、[scene/](tools/config/scene/) 和 [text/](tools/config/text/) |
| [docs/](docs/) | 技术说明、版本基线和实验记录 |
| [tests/](tests/) | 离线测试 |
| [local/](local/) 和 [output/](output/) | 本地输入资料和生成产物，不纳入 Git |

## Windows 桌面程序（文字版）

双击发布目录里的 [DnfmLocalization.exe](output/desktop/DnfmLocalization.exe)，点「开启汉化」。程序会自动查找游戏目录，找不到或发现多个安装时才需要手动选择。已有当前版本的汉化资源就直接复用；没有则显示「正在生成汉化资源」。需要生成或写入资源且游戏已运行时，仅在玩家确认后关闭游戏，不会关闭官方更新器。

看到「已开启汉化」后，从官方启动器正常进游戏。点窗口右上角的 × 会收起到系统托盘；双击托盘图标可重新打开窗口，右键可退出程序。守护仅在程序运行期间生效，不设置开机自启。

桌面版采用会话式汉化，不锁住游戏文件。点「开启汉化」先准备文字缓存，正常情况下不修改游戏目录；请等提示就绪再从官方启动器进游戏。更新窗口关闭后，只要两份脚本与已校验的缓存匹配就尝试写回，不再以游戏是否运行作为条件；如果启动器没有显示更新窗口，则等更新器进程退出再尝试。文件被占用时自动重试，不强行解锁；已经加载的文字不会即时切换。退出游戏后保持助手运行，等「已恢复原版脚本」再关闭助手或启动下一次。还原只针对本次写入的两份脚本，版本或文件已变化时不会覆盖。旧版残留的汉化没有可验证备份时，第一次需由官方更新器先恢复原版。本版只处理脚本文字，缺译或变更的韩文保留原文。

**维护者打包：** 先按[文字包文档](docs/technical-workflow.md#4-用同一套逻辑构建版本化文字包)准备本地译文库，再用 .NET 8 SDK 构建：

```powershell
dotnet publish desktop/DnfmLocalization.csproj -c Release -o output/desktop
```

发布时会把 `local/translation-memory.json` 嵌入程序，缺文件则拒绝发布；也可为发布命令传 `-p:TranslationMemoryFile=<绝对路径>`。运行需 .NET 8 Windows Desktop Runtime，请保留发布目录中的配套文件。离线流程测试：`dotnet run --project tests/DnfmLocalization.Tests -c Release`。

**本机调试：** 维护者测试使用 `dotnet publish desktop/DnfmLocalization.csproj -c Debug -o output/desktop-bundled`，先从托盘退出正在运行的助手再覆盖。窗口标题会显示 `[Debug]`，日志位于 `%LOCALAPPDATA%\DNFM-Localization\desktop-debug.log`。日志记录进程、文件状态和汉化写入时序，不追踪游戏进程实际读取了什么。

### 本机启动测试（新版文字）

先关闭游戏，双击 [Start-LocalLaunchTest.cmd](tools/Start-LocalLaunchTest.cmd)，看到「已就绪」再从官方启动器启动。脚本使用桌面程序的内置译文库，不需要 PowerShell 7 或旧组合包。它只尝试这一次：等到更新器退出、确认原版文件和测试版本匹配后才应用；如果游戏已启动或超时，就报告未完成。

重新构建这个测试入口：

```powershell
dotnet publish tools/LaunchTest/DnfmLocalization.LaunchTest.csproj -c Release -o output/local-launch-test
```

在命令行加 `--check` 可以只检查打包和游戏文件，不等待启动或写入资源。

### 临时防还原试验

[Test-StartupFileProtection.ps1](tools/Test-StartupFileProtection.ps1) 与正式守护分开。它只对与版本化纯文字包完全匹配的两份本机脚本资源临时限制写入，不安装汉化。先退出游戏、更新器及其他汉化工具；需要正式更新时不要开启。看到 `READY` 后正常启动，若启动器报错，按 Esc 立即解除；检测到游戏已启动并且更新器已退出，或到达 90 秒上限，也会自动解除。加 `-CheckOnly` 可仅检查版本和资源，不限制写入。

## 当前工作流

1. 从游戏安装目录的官方原版资源建立基线。时风 APK 和 2227.zip 放在 `local/`。
2. 用 tools/Build-Updated-Localization.cmd 从本地译文库重建 Windows 文字包。新键及韩文原文变化的条目进入复核。
3. 用 tools/Check-Updated-Ui.cmd 列出活动、战令及称号资源的变更。优先使用本地基线，干净检出时可使用仓库中的现版基线。
4. 具体决策和现版的测试入口见 [维护 Skill](skills/dnfm-localization/SKILL.md)。构建结果放在 `output/`。可以手动覆盖，也可以启动 `tools/Start-AutoLocalize.cmd` 让监听自动覆盖。游戏在正常启动时自行还原资源。

构建、覆盖和检查入口会自动查找游戏目录。找不到或发现多个安装目录时，把 [settings.example.json](settings.example.json) 复制为仓库根目录的 `settings.json`，把 `gameRoot` 改为包含 `DNFM.exe` 和 `DNFM_Data` 的文件夹。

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
- 日志：`output/auto-localize.log`；超过 4 MB 时下次启动轮转为 `.log.1`
- 空闲开销：空闲时每秒一次进程查询，实测约 1% 单核、约 87 MB 私有内存；只在更新器存活的那几秒用 200 ms 轮询窗口
- 只有检测到 `NGM64.exe` 启动才会触发，游戏已在运行时不会写入任何资源
- 游戏版本更新后先重建包。包与当前 `DNFM.exe` 不匹配时只记录 `ABORT`，不改文件

## 从这里接手

- [DNFM Windows 汉化技术手册](docs/technical-workflow.md) 从单条资源讲解到整包构建、手动覆盖和检查。

- [丢失本地文件时怎么恢复](docs/recovery.md) 提供样本下载、SHA-256 和复现命令。
- [接手说明与实验结果](docs/handoff.md) 记录已确认的资源结构、目前的阻塞点和下一次实验。
- [资源格式与失败实验](docs/format-notes.md) 保存资源映射和已经验证会失败的路径。
- [实验记录](docs/experiments/) 保存单点文字实验的目标、文件指纹和离线验证范围。
- [离线文字表检查工具](tools/Inspect-TextTables.ps1) 用本机已安装的游戏复现文字表读取、译文配对和单条往返验证。

## 复现离线检查

用 PowerShell 7 运行，`GameRoot` 指向本机游戏安装目录。

```powershell
pwsh -File ./tools/Inspect-TextTables.ps1
```

工具先核对已知版本的文件指纹，然后在内存中完成解包、读取及修改测试。它只读取安装目录，输出表项统计和「장비 → 装备」的离线往返验证。指纹不符时，应重新定位当前版本的文字表，更新检查工具后再运行。

## 安卓研究样本

时风 APK 和原始 Android 2227 汉化资源包已放在 [GitHub Release](https://github.com/pindolabha/dnfm-zh-localization/releases/tag/research-android-2227)。查看 [恢复说明](docs/recovery.md) 可核对哈希和复现两端资源索引。Windows 游戏客户端、提取出的完整译文表和本机运行日志仍保留在本地。


## 构建 Windows 单点样包

```powershell
pwsh -File ./tools/Build-WindowsTextSample.ps1
```

输出为 `output/windows-inventory-equipment-offline.zip`。其中包含第 1 组文字分包、同步更新的索引和校验清单。从新索引读回时，「装备」是唯一变化。同组另外 59 条资源的压缩内容保持一致，8 条后续索引偏移随目标记录长度变化。

这是早期离线样本。后续选角页「开始游戏」、完整文字包及字体修复已有实际显示反馈。构建工具的输出路径必须位于游戏安装目录之外。
