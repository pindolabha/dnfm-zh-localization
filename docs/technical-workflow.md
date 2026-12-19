# DNFM Windows 汉化技术手册

重建当前单文件助手，先看[桌面发布流程](desktop-release.md#已有单文件版时重新构建)。以下步骤供维护人员核对新版游戏资源、更新译文和复核图片。

## 1. 准备原版和工作目录

在仓库根目录运行示例。Windows 打包和检查入口使用 PowerShell 7，Unity 资源工具使用 Node.js。PowerShell 入口会检查运行中的 `DNFM.exe`、Windows 安装记录和常见安装目录。找不到或检测到多个候选时，将 [settings.example.json](../settings.example.json) 复制为仓库根目录的 `settings.json`，把 `gameRoot` 改为包含 `DNFM.exe` 和 `DNFM_Data` 的绝对路径。临时指定路径时传 `-GameRoot`。

如需将本地资料移出仓库，请按[桌面发布流程](desktop-release.md)配置 `storageRoot`。以下示例按默认目录编写。配置后，PowerShell 构建入口会自动查找 `workspace/local` 和 `workspace/output`。手工指定参数或直接执行脚本时，请把示例中的相对路径换成实际路径。

| 位置 | 用途 |
| --- | --- |
| 游戏安装目录 | 读取待处理版本的官方原版文件 |
| `local/translation-memory.json` | 本地译文库，供后续版本重建 |
| `output/` | 离线构建结果 |

使用目标客户端的官方原版文件。在测试副本上运行以下命令，检查已知资源的状态。

~~~powershell
pwsh -File ./tools/Test-EquipmentPatch.ps1 -Action Status
~~~

## 2. 识别画面上的韩文来自哪里

同一界面可能同时读多种资源。装备描述已经是中文，但「套装效果」仍是韩文，就是读了不同的文字表。

| 来源 | 怎么定位 | 本项目的例子 |
| --- | --- | --- |
| `StreamingAssets/script` | 从脚本索引查逻辑资源，再查文本键 | 背包、装备、技能、任务 |
| `DNFM_Data/resources.assets` | 按 Unity 对象类型、名称和 ID 找资源 | `dnf.str` 套装属性模板、`Pretendard-Medium` 字体 |
| `StreamingAssets/bundles` | 在场景的 UnityFS 资源中确认原文、字段和出现次数 | 战令「一键领取」、宠物预览「还原预览」 |
| 图集 | 对照截图及素材名，确认文字是否画进图片像素 | 活动海报、部分战令档位和好友称号 |

遇到方框，先验证译文能从文件读出，再看文字控件的字体有没有对应字形。城镇标签曾在只加备用字体名称后仍显示方框。替换内嵌的 `Pretendard-Medium` 字体本体后，游戏内才验证为中文。

### 每次更新先扫描

以目标版本的 Windows 原版资源为扫描基线，记录游戏版本和对应的资源清单。

| 资源 | 更新时检查 | 确认后修改哪里 |
| --- | --- | --- |
| 脚本文字表 | 构建文字包，读 ZIP 里的 `pending-translations.json`。按资源和文本键优先处理界面、装备、技能与任务。看 `localization.json` 的回退统计，并读回关键条目。 | `local/translation-memory.json`，按资源 ID、文本键和韩文原文复用。 |
| `dnf.str` | 用 [Scan-DnfStrResidual.cjs](../tools/Scan-DnfStrResidual.cjs) 对比原版与成品 `resources.assets`。报告给出仍含韩文的 ID、原文、成品文字，以及成品缺少的 ID。 | `tools/config/text/dnf-str-labels.json`，按数字 ID 补译。保留 `{0}` 等占位符，遵守当前等长写入的字节限制。 |
| 界面场景 | 用 `tools/Check-Updated-Ui.cmd` 比对版本资源清单；用 [Scan-ResidualKorean.py](../tools/Scan-ResidualKorean.py) 扫含韩文的场景。对候选确认文件、字段和出现次数。 | 对应的场景规则，由 [Build-PrefabLabels.cjs](../tools/Build-PrefabLabels.cjs) 读取。 |
| 图集 | 对新增、变更或指定的图集执行 `Update-LocalizationPack.ps1 -ReviewOnly -Discover`，看 OCR 候选和素材预览。 | `tools/config/atlas/activity-atlas-labels.json`。根据实际显示位置复核像素、边界和缩放。 |

扫描报告是待核对清单。同一个韩文短语可能出现在正式控件、测试文本以及多个界面中。相同文案可复用译文，定位仍需记录实际资源和键。服务端当场下发的内容、扫描尚未覆盖的格式、控件实际选用的资源和字体，需要游戏截图或实机复核。

### 有截图时怎么定位

1. 记录版本、页面和显示原文。数值随角色或装备变化时，搜固定短语，例如搜 `물리 방어력`，也要检查 `물리 방어력 +{0}` 这样的模板。
2. 用 [Find-TextTableEntry.ps1](../tools/Find-TextTableEntry.ps1) 查同版原始脚本表；传入 `-OriginalRoot` 指向该版本的原版备份。短属性名、套装标题这类通用模板同时查 `dnf.str`。按钮或段落再查场景；跟着图片缩放、带固定描边的字再查图集。
3. 依次比对**同版原版、构建成品、游戏实际安装文件**。成品里还留着韩文，就按资源规则修复并读回。成品已有中文且安装文件仍是原版，就先查安装器状态、客户端版本和启动后的资源还原。两边都已写入中文仍显示韩文时，继续排查重复键、实际加载的资源和字体。
4. 在相应页面复测。记录原文、资源名、键或 ID、修复规则和验收结果。优先记录首次发现的资源位置，后续同类词条直接由扫描报告追踪。

## 3. 从单文件助手恢复打包输入

使用支持导出的可信桌面版，在 PowerShell 中指定尚不存在的目录。目录中的译文库、界面包和模型供本地维护使用，保持在 Git 仓库之外。

~~~powershell
& "D:/DNFM-Localization/app/DnfmLocalization.exe" --export-build-inputs "D:/DNFM-Localization/export"
~~~

需要调整译文时，先对比导出的 `translation-memory.json` 与本地版本，保留较新的编辑。仅重新发布助手时，直接向 `tools/Publish-Desktop.ps1` 传入 `-SeedExecutable` 即可。

## 4. 构建版本化文字包

译文库按资源 ID 和文本键保存韩文原句与中文译文。构建时会校验原文、格式标记和占位符。核心实现见 [WindowsLocalizationPack.cs](../tools/WindowsLocalizationPack.cs)。

~~~powershell
pwsh -File ./tools/Build-WindowsLocalization.ps1
~~~

输出 ZIP 包含两份脚本资源和 `localization.json`。清单记录游戏和程序集指纹、每份原版与构建资源的 SHA-256，以及翻译、未命中和原文变化等统计。这个版本化入口用于脚本文字包。

用译文库重建的 ZIP 还包含 `pending-translations.json`。每条记录有 `resourceId`、`key`、`source` 和 `reason`。`missingTranslation` 表示译文库缺少可匹配的条目。`changedSource` 表示原文已变，同时附上 `previousSource` 和 `previousTranslation` 供复核。补译后，在 `local/translation-memory.json` 对应资源 ID 和键下保存 `[source, 新中文译文]`，再重建一次。构建期间只读取译文库。

生成清单需要目标版本的 Windows 客户端文件 `DNFM.exe`、`GameAssembly.dll`、`global-metadata.dat`，以及同版本原版脚本索引和第 1 组分包。构建脚本从指定的游戏目录离线读取这些文件。

## 5. 构建现版组合包

日常发布使用单文件助手导出的界面包。需要对旧组合包单独开展离线维护时，先核对 [构建配置](../tools/config/windows-localization-build.json) 和[安装清单](../tools/config/windows-localization-files.json)。这条维护流程依赖匹配版本的本地原版资源和字体样本，仓库不再分发历史安卓附件。

已有上述输入时，运行 `pwsh -File ./tools/Update-LocalizationPack.ps1 -ReviewOnly` 生成候选包，按[图片验收说明](activity-pages.md)复核。通过后用同一脚本去掉 `-ReviewOnly` 重新构建。输出的 `output/windows-localization-ui-labels.zip` 仅供打包程序使用。

## 6. 检查目标资源

| ZIP 里的文件 | 安装目录下的目标位置 |
| --- | --- |
| `script_compressed_kor_sh.bytes`、`script_compressed_kor_1_1_u_p.bytes` | `DNFM_Data/StreamingAssets/script/` |
| `resources.assets` | `DNFM_Data/` |
| 场景及活动图集 `.npk` | `DNFM_Data/StreamingAssets/bundles/` |

桌面版退出游戏后会还原原版。测试时核对游戏启动前的准备、运行中的应用、退出后的还原及再次启动的复用。若官方文件已变化，先核实版本，保留当前游戏文件和会话备份。

## 7. 下一次更新

1. 官方更新完成后，读取新版游戏目录并记录原版哈希。
2. 用本地译文库重建文字包。检查新增键、原文变化和格式异常。脚本格式不兼容时，先在原版副本上验证读回结果。
3. 运行 `tools/Check-Updated-Ui.cmd`，找出新增或变化的战令、称号和活动资源。旧的内嵌文字规则只在字段与目标对象仍匹配时复用。
4. 检查索引和文件哈希。游戏内先看选角页、城镇字体，再抽查装备、战令和宠物预览。验收结果记入对应版本。
5. 确认新版后保留新基线。
