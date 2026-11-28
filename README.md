# DNFM 简体中文本地化

这是《地下城与勇士 Mobile》韩服 Windows 客户端的本地化研究项目。目标是按游戏版本生成可验证、可还原的中文资源，更新后能复用译文。

**当前进度：能离线读取和修改 Windows 原版文字表，并生成一个只改「装备」的资源包样本。游戏内加载和一键安装仍待验证。**

## 从这里接手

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

这是离线验证样本，游戏内加载尚未验证。构建工具的输出路径必须位于游戏安装目录之外。