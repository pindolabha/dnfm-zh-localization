# DNFM Windows 汉化技术手册

本文以韩服 DNFM Windows 的 App `56.5.0`、资源 `56.5.107` 为例，解释从原版资源定位文字，到构建、覆盖和检查的完整过程。其他版本先确认官方原版文件及格式，再复用对应步骤。

## 1. 准备原版和工作目录

在仓库根目录运行示例。Windows 打包和检查入口使用 PowerShell 7，Unity 资源工具使用 Node.js。PowerShell 入口会检查运行中的 `DNFM.exe`、Windows 安装记录和常见安装目录。找不到或检测到多个候选时，将 [settings.example.json](../settings.example.json) 复制为仓库根目录的 `settings.json`，把 `gameRoot` 改为包含 `DNFM.exe` 和 `DNFM_Data` 的绝对路径。临时指定路径时传 `-GameRoot`。

如需将本地资料移出仓库，请按[桌面发布流程](desktop-release.md)配置 `storageRoot`。以下示例按默认目录编写。配置后，PowerShell 构建入口会自动查找 `workspace/local` 和 `workspace/output`。手工指定参数或直接执行脚本时，请把示例中的相对路径换成实际路径。

| 位置 | 用途 |
| --- | --- |
| 游戏安装目录 | 读取待处理版本的官方原版文件 |
| `local/2227.zip` | 初次提取译文、字体及套装模板时使用的时风样本 |
| `local/translation-memory.json` | 本地译文库，供后续版本重建 |
| `output/` | 离线构建结果 |

从目标游戏目录读取官方原版文件。需要下载样本时，见[恢复说明](recovery.md)。可用下列命令只读检查仓库认识的现版目标文件。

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

以目标版本的 Windows 原版资源为扫描基线。安卓包提供已知译文和资源线索，Windows 版本的资源清单和构建成品决定本次有哪些候选。

| 资源 | 更新时检查 | 确认后修改哪里 |
| --- | --- | --- |
| 脚本文字表 | 构建文字包，读 ZIP 里的 `pending-translations.json`。按资源和文本键优先处理界面、装备、技能与任务。看 `localization.json` 的回退统计，并读回关键条目。 | `local/translation-memory.json`，按资源 ID、文本键和韩文原文复用。 |
| `dnf.str` | 用 [Scan-DnfStrResidual.cjs](../tools/Scan-DnfStrResidual.cjs) 对比原版与成品 `resources.assets`。报告给出仍含韩文的 ID、原文、成品文字，以及成品缺少的 ID。 | `tools/config/text/dnf-str-labels.json`，按数字 ID 补译。保留 `{0}` 等占位符，遵守当前等长写入的字节限制。 |
| 界面场景 | 用 `tools/Check-Updated-Ui.cmd` 比对版本资源清单；用 [Scan-ResidualKorean.py](../tools/Scan-ResidualKorean.py) 扫含韩文的场景。对候选确认文件、字段和出现次数。 | 对应的场景规则，由 [Build-PrefabLabels.cjs](../tools/Build-PrefabLabels.cjs) 读取。 |
| 图集 | 对新增、变更或指定的图集执行 `Update-LocalizationPack.ps1 -ReviewOnly -Discover`，看 OCR 候选和素材预览。 | `tools/activity-atlas-labels.json`。根据实际显示位置复核像素、边界和缩放。 |

扫描报告是待核对清单。同一个韩文短语可能出现在正式控件、测试文本以及多个界面中。相同文案可复用译文，定位仍需记录实际资源和键。服务端当场下发的内容、扫描尚未覆盖的格式、控件实际选用的资源和字体，需要游戏截图或实机复核。

### 有截图时怎么定位

1. 记录版本、页面和显示原文。数值随角色或装备变化时，搜固定短语，例如搜 `물리 방어력`，也要检查 `물리 방어력 +{0}` 这样的模板。
2. 用 [Find-TextTableEntry.ps1](../tools/Find-TextTableEntry.ps1) 查同版原始脚本表；传入 `-OriginalRoot` 指向该版本的原版备份。短属性名、套装标题这类通用模板同时查 `dnf.str`。按钮或段落再查场景；跟着图片缩放、带固定描边的字再查图集。
3. 依次比对**同版原版、构建成品、游戏实际安装文件**。成品里还留着韩文，就按资源规则修复并读回。成品已有中文且安装文件仍是原版，就先查安装器状态、客户端版本和启动后的资源还原。两边都已写入中文仍显示韩文时，继续排查重复键、实际加载的资源和字体。
4. 在相应页面复测。记录原文、资源名、键或 ID、修复规则和验收结果。优先记录首次发现的资源位置，后续同类词条直接由扫描报告追踪。

### 示例：城镇右下角的五个按钮

在脚本文字资源 `17095413980721061292` 中，可以查到日程安排、商店和背包的中文，对应键为 `UI_HUD_BUTTON_TITLE_SCHEDULAR`、`UI_HUD_BUTTON_TITLE_SHOP` 和 `UI_HUD_BUTTON_TITLE_INVENTORY`。同表也已有角色和冒险的译文。

城镇默认布局 `ui_scene_townhudbuttonui.unity.npk` 的 `FoldingButtonGroup` 内，角色组和冒险组的标题还各存了一份韩文。即使同名图集字图已经汉化，这两个标题仍需按场景字段处理。对应规则也涵盖了自定义城镇布局 `ui_scene_towncustomhudbuttonui.npk` 的角色文本。

### 示例：装备面板和套装效果

这次先在脚本译文库搜 `물리 방어력`、`공격속도`、`캐스팅속도`、`적중` 和 `세트효과`。脚本文字表已有这些译文，接着用原版备份和成品的 `resources.assets` 对照，找到独立的 `dnf.str` 数字 ID。

| 画面韩文 | `dnf.str` ID | 结论 |
| --- | --- | --- |
| `물리 방어력`、`적중` | `112`、`542`、`643`、`1128`、`653`、`2742` | 成品有漏译，已加入规则并读回确认。 |
| `공격속도`、`캐스팅속도`、`[{0}] 세트효과` | `546`、`547`、`649`、`650`、`1145`、`1147`、`6652` | 成品有译文，当时游戏目录中的整个 `resources.assets` 仍是原版。 |

重建后的 `resources.assets` 可在构建日志列出的 `output/pipeline-…/base/` 里找到。在 PowerShell 7 用下面的命令生成可搜索的报告。将两个路径换成要检查的同版原始文件和成品文件。

~~~powershell
$original = 'backups/538BD216806B-BC623D3BB847/resources.assets'
$candidate = 'output/pipeline-9a4b97f20aae/base/resources.assets'
node ./tools/Scan-DnfStrResidual.cjs $original $candidate > ./output/dnf-str-residual.json
$report = Get-Content -Raw ./output/dnf-str-residual.json | ConvertFrom-Json
$report.remaining | Where-Object { $_.text -match '방어력|공격속도|캐스팅속도|적중|세트효과' }
~~~

## 3. 手工推导单条文字怎么写回

以 `kUI_InventoryWindow_05` 对应的 `장비 → 装备` 为例。先用已知构建跑一遍原版检查，再生成单条样包。

~~~powershell
pwsh -File ./tools/Inspect-TextTables.ps1
pwsh -File ./tools/Build-WindowsTextSample.ps1 -OutputArchive ./output/learning-equipment.zip
~~~

第一条应报告 `shared keys=7616`，并确认单条译文编码往返。第二条会输出索引、分包和 `sample.json`。若输出已存在，换一个文件名。

### 定位

已验证构建的索引是 `DNFM_Data/StreamingAssets/script/script_compressed_kor_sh.bytes`。索引和单条分包记录都采用原始 LZ4 块，末尾 4 字节记录小端解压长度。解压索引后，前四字节为 `2VHS`，其后四字节为记录数，再之后每条记录占 22 字节。

| 记录内偏移 | 长度 | 内容 |
| ---: | ---: | --- |
| 0 | 8 | 逻辑路径的 xxHash64 |
| 8 | 2 | 保留原值 |
| 10 | 4 | 分组编号 |
| 14 | 4 | 记录在对应分包中的偏移 |
| 18 | 4 | 压缩记录的字节数 |

通用韩文表的逻辑路径是 `script/string/string.kor.str`。路径转小写、按 UTF-16LE 编码，再计算 xxHash64。用结果在索引里定位到第 1 组，从 `script_compressed_kor_1_1_u_p.bytes` 读取这段压缩记录。

### 修改和重封

1. 解 LZ4，再对文字字节使用该构建的文本掩码做异或，得到 UTF-8 的 `文本键>正文`。
2. 找到 `kUI_InventoryWindow_05>장비`，只换分隔符右侧。保留其他行、原有换行、占位符和富文本标记。
3. 对新的 UTF-8 字节做同样的文本变换，重新编码成 LZ4 记录，写上新的解压长度。
4. 把新记录放回分包，更新索引里的本条长度。如果长度变化，同组后续记录的偏移也要增减相应字节。索引和分包成对输出。
5. 用新索引重新定位并读回，核对只改了目标键。同组其他资源的压缩正文应逐字节一致。

直接看 [ScriptBlockReader.cs](../tools/ScriptBlockReader.cs) 的读块逻辑、[StrTable.cs](../tools/StrTable.cs) 的文字变换，以及 [WindowsTextSample.cs](../tools/WindowsTextSample.cs) 的重封和读回。文本掩码定位依赖游戏构建。固定偏移只适用于已验证样本。[单条实验清单](experiments/windows-equipment-offline.json)记录了可比对的哈希。

## 4. 用同一套逻辑构建版本化文字包

译文库的结构是 **资源 ID → 文本键 → [韩文原文, 中文译文]**。程序只在 ID、键、韩文原文一致时复用译文，并检查格式标记。新键、改过的韩文和格式不兼容的条目保留原文，等待复核。

时风样本的 `f398` 是差异索引，安卓分组与 Windows 存在差异。已验证的替换分包要先按照分包内偏移，用 `f398` 压缩数据的对应字节异或，再按原版 LZ4 和文字格式读出译文。本项目按逻辑资源和键合并译文。

已有译文库时直接构建：

~~~powershell
pwsh -File ./tools/Build-WindowsLocalization.ps1
~~~

译文库丢失时，在匹配的原版构建上重新导入一次：

~~~powershell
pwsh -File ./tools/Build-WindowsLocalization.ps1 -ArchivePath ./local/2227.zip -SaveTranslationMemory -OutputArchive ./output/learning-import-2227.zip
~~~

输出 ZIP 包含两份脚本资源和 `localization.json`。清单记录游戏和程序集指纹、每份原版与构建资源的 SHA-256，以及翻译、未命中和原文变化等统计。这个版本化入口用于脚本文字包。

用译文库重建的 ZIP 还包含 `pending-translations.json`。每条记录有 `resourceId`、`key`、`source` 和 `reason`。`missingTranslation` 表示译文库缺少可匹配的条目。`changedSource` 表示原文已变，同时附上 `previousSource` 和 `previousTranslation` 供复核。补译后，在 `local/translation-memory.json` 对应资源 ID 和键下保存 `[source, 新中文译文]`，再重建一次。构建期间只读取译文库。

生成清单需要目标版本的 Windows 客户端文件 `DNFM.exe`、`GameAssembly.dll`、`global-metadata.dat`，以及同版本原版脚本索引和第 1 组分包。构建脚本从指定的游戏目录离线读取这些文件。

## 5. 构建现版组合包

常规构建双击 `tools/Update-LocalizationPack.cmd`。它读取 `tools/config/windows-localization-build.json`，用指定安装目录的原版文件重建文字、字体、场景、普通图集与艺术字，校验通过后写入默认 Apply ZIP。旧 ZIP 只供可选的画面对照。只生成候选包时运行 `pwsh -File tools/Update-LocalizationPack.ps1 -ReviewOnly`。`preserved-art.json` 记录仍保留原画的规则。

本版配置固定在 App 56.5.0 / Res 56.5.107。原版文件哈希或已复核重绘结果未通过时，脚本不会替换默认 Apply。没有规则的新图片沿用游戏原图。以下保留手动构建步骤，便于学习。

现版组合包由两份脚本资源、一份 `resources.assets`、基础五份场景包和九份活动页资源组成。下面从原版安装和归档的时风 ZIP 生成各部分。这里给文字构建传空的韩文回退规则，以复现配合新字体使用的全中文文字包。字体取自时风的 `f6bc`，套装和属性的 28 条译文来自 `ec82` 中的 `dnf.str`。两个构建依次修改同一个 Windows 资源副本。最后构建战令和宠物预览的场景包。

~~~powershell
$game = & ./tools/Resolve-GameRoot.ps1
$work = Join-Path (Get-Location).Path 'output\manual-rebuild'
New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null

$ruleFile = Join-Path $work 'empty-hud-rules.json'
Set-Content -LiteralPath $ruleFile -Value '{}' -Encoding UTF8
$textZip = Join-Path $work 'text.zip'
pwsh -File ./tools/Build-WindowsLocalization.ps1 -GameRoot $game -ArchivePath ./local/2227.zip -HudOriginalTextPath $ruleFile -OutputArchive $textZip
if ($LASTEXITCODE -ne 0) { throw '文字包构建失败' }

$font = Join-Path $work 'font-sample.assets'
$assets = Join-Path $work 'set-effects-sample.assets'
$prefabs = Join-Path $work 'prefabs'
node ./tools/Build-ShifengFontSample.cjs "$game\DNFM_Data\resources.assets" ./local/2227.zip $font
if ($LASTEXITCODE -ne 0) { throw '字体构建失败' }
node ./tools/Build-SetEffectsSample.cjs $font ./local/2227.zip $assets
if ($LASTEXITCODE -ne 0) { throw '套装文字构建失败' }
node ./tools/Build-PrefabLabels.cjs $game $prefabs ./docs/baselines/windows-ui-56.5.107.json
if ($LASTEXITCODE -ne 0) { throw '场景包构建失败' }

$stage = Join-Path $work 'archive'
Expand-Archive -LiteralPath $textZip -DestinationPath $stage
Copy-Item -LiteralPath $assets -Destination (Join-Path $stage 'resources.assets')
Get-ChildItem -LiteralPath $prefabs -File -Filter '*.npk' | Copy-Item -Destination $stage
$files = @(Get-ChildItem -LiteralPath $stage -File | Where-Object Extension -in '.bytes','.assets','.npk')
if ($files.Count -ne 8) { throw '基础包应包含八个文件' }
$base = Join-Path $work 'windows-localization-base.zip'
Compress-Archive -LiteralPath $files.FullName -DestinationPath $base
$atlases = Join-Path $work 'activity-atlases'
$eventScenes = Join-Path $work 'activity-scene'
python ./tools/Build-ActivityAtlases.py $game $atlases
if ($LASTEXITCODE -ne 0) { throw '活动图集构建失败' }
node ./tools/Build-PrefabLabels.cjs $game $eventScenes - --activity
if ($LASTEXITCODE -ne 0) { throw '活动场景构建失败' }
$shopScenes = Join-Path $work 'shop-scene'
node ./tools/Build-PrefabLabels.cjs $game $shopScenes - --shop
if ($LASTEXITCODE -ne 0) { throw '商店场景构建失败' }
Copy-Item (Join-Path $shopScenes '*.npk') $eventScenes
$zip = Join-Path $work 'windows-localization-ui-labels.zip'
./tools/Merge-WindowsActivityPack.ps1 -BasePath $base -AtlasDirectory $atlases -SceneDirectory $eventScenes -OutputPath $zip
~~~

如已建过，换一个工作子目录。打包与 Apply 共用 [安装资源清单](../tools/config/windows-localization-files.json)。清单记录本版全部 24 个资源的目标目录及哈希，ZIP 中的资源都位于根目录。验证后将组合包放到 `output/windows-localization-ui-labels.zip`，原有 Apply 入口便会读取它。

## 6. 手动覆盖和检查

手动覆盖可在游戏关闭时执行。初次练习可在可写测试副本上完成。覆盖前逐个核对目标文件和构建资源的 SHA-256。

| ZIP 里的文件 | 安装目录下的目标位置 |
| --- | --- |
| `script_compressed_kor_sh.bytes`、`script_compressed_kor_1_1_u_p.bytes` | `DNFM_Data/StreamingAssets/script/` |
| `resources.assets` | `DNFM_Data/` |
| 场景及活动图集 `.npk` | `DNFM_Data/StreamingAssets/bundles/` |

应用脚本会先校验目标与补丁文件，再用同目录的临时文件替换，最后核对整组哈希。安装中途失败时，脚本利用当次的临时文件撤销已完成的替换。游戏正常启动时自行还原资源。

对现版组合包，可指定上一节生成的 ZIP：

~~~powershell
$game = & ./tools/Resolve-GameRoot.ps1
$zip = './output/manual-rebuild/windows-localization-ui-labels.zip'
pwsh -File ./tools/Test-EquipmentPatch.ps1 -GameRoot $game -Action Install -ArchivePath $zip
pwsh -File ./tools/Test-EquipmentPatch.ps1 -GameRoot $game -Action Status
~~~

已有默认路径下的组合包时，可双击 `tools/Apply-Equipment-Test.cmd` 或 `tools/Check-Equipment-Test.cmd`。对于版本化文字包，应用和检查都传入同一份 `-ArchivePath`，并增加 `-VersionedPack`。版本化 ZIP 也可拖到 `tools/Apply-Versioned-Localization.cmd` 上安装。

- **Original** · 文件哈希与已知原版一致。
- **Patched** · 文件哈希与所选补丁一致。
- **LegacyPatched** · 命中了脚本认识的旧测试补丁。
- **Unknown** · 文件哈希不在已知集合中，先核对游戏和补丁版本。

## 7. 下一次更新

1. 官方更新完成后，读取新版游戏目录并记录原版哈希。
2. 用本地译文库重建文字包。检查新增键、原文变化和格式异常。脚本格式不兼容时，回到单条样本验证。
3. 运行 `tools/Check-Updated-Ui.cmd`，找出新增或变化的战令、称号和活动资源。旧的内嵌文字规则只在字段与目标对象仍匹配时复用。
4. 检查索引和文件哈希。游戏内先看选角页、城镇字体，再抽查装备、战令和宠物预览。验收结果记入对应版本。
5. 确认新版后保留新基线。

图片里的韩文需要对应素材的中文图。时风安卓样本和 Windows 的一些素材名对应，但纹理编码可能不同。比较具体内容和尺寸、图集布局后，才进行单项测试。当前维护入口见[桌面发布流程](desktop-release.md)和[维护 Skill](../skills/dnfm-localization/SKILL.md)。
