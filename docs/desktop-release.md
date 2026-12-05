# 桌面助手发布

发布版把脚本文字译文库、已验收的场景和字体资源、图片构建程序和绘制规则，以及 Windows x64 .NET 运行时打进一个 EXE。

点击「开启汉化」后，助手读取本机图集，按已确认的原图像素和绘制规则生成图片补丁，同时准备脚本文字和其他界面资源。图集更新后，仍匹配的素材继续生成，新增或像素已变且无匹配规则的素材保留原图。图片缓存根据构建程序、字体和原版图集的指纹区分。看到「汉化已准备」后再从官方启动器进游戏。更新窗口关闭后，助手只核对当前原版并写入已准备的版本。如果更新换掉了原版脚本，助手会等游戏退出再准备新版本。

1. 准备当前版本的原始资源备份和本地译文库。
2. 按《汉化技术手册》运行 tools/Update-LocalizationPack.ps1 构建组合包，核对图集审核结果。
3. 用 tools/Publish-Desktop.ps1 生成 output/release/DnfmLocalization.exe。脚本会逐项比对组合包和共享资源清单。
4. 用离线测试核对准备、写入、回滚和还原。在游戏内复测装备面板与活动图集后，再把 EXE 作为 GitHub Release 附件发布。

修改脚本文字继续用 local/translation-memory.json。修改装备标签用 tools/config/text/dnf-str-labels.json。已验收的图集规则用 tools/config/atlas/activity-atlas-labels.json。OCR 预览属于维护流程；它生成的候选可用于更新规则，玩家运行 EXE 时无需安装 Python 或 OCR 组件。

发布新图片规则时，可以在 EXE 同目录分发 `image-rules/activity-atlas-labels.json` 和 `image-rules/activity-atlas-pixels.json`。这两个文件一起提供。每个列出的图集使用新版完整规则和像素基线，其余图集继续用内置规则。同一套 EXE 下次点「开启汉化」时会读取新文件并重新为匹配的素材生成补丁。

维护者可用 -TranslationMemory、-PackPath 和 -OutputDirectory 指定本地输入与发布目录。构建需要 PowerShell 7、支持 net8.0-windows 的 .NET SDK 和 uv。发布脚本用固定版本的 Python 依赖打包图片构建程序。
