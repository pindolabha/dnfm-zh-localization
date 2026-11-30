# DNFM Windows 汉化技术手册

本文以韩服 DNFM Windows 的 App `56.5.0`、资源 `56.5.107` 为例，解释从原版资源定位文字，到构建、覆盖和还原的完整过程。其他版本先确认官方原版文件及格式，再复用对应步骤。

## 1. 准备原版和工作目录

在仓库根目录运行示例。脚本资源工具使用 PowerShell 7，Unity 资源工具使用 Node.js。以下安装目录示例为 `D:\DNFM`，按本机路径替换即可。

| 位置 | 用途 |
| --- | --- |
| 游戏安装目录 | 读取待处理版本的官方原版文件 |
| `local/2227.zip` | 初次提取译文、字体及套装模板时使用的时风样本 |
| `local/translation-memory.json` | 本地译文库，供后续版本重建 |
| `output/` | 离线构建结果 |
| `backups/` | 已验证的原版备份，按构建区分 |

开始前退出游戏，等已经在进行的官方更新结束。从已还原的官方文件取基线，或者用同版本且已核对哈希的原版副本。需要下载样本时，见[恢复说明](recovery.md)。可用下列命令只读检查仓库认识的现版目标文件。

~~~powershell
pwsh -File ./tools/Test-EquipmentPatch.ps1 -GameRoot 'D:\DNFM' -Action Status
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

## 3. 手工推导单条文字怎么写回

以 `kUI_InventoryWindow_05` 对应的 `장비 → 装备` 为例。先用已知构建跑一遍原版检查，再生成单条样包。

~~~powershell
pwsh -File ./tools/Inspect-TextTables.ps1 -GameRoot 'D:\DNFM'
pwsh -File ./tools/Build-WindowsTextSample.ps1 -GameRoot 'D:\DNFM' -OutputArchive ./output/learning-equipment.zip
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
pwsh -File ./tools/Build-WindowsLocalization.ps1 -GameRoot 'D:\DNFM'
~~~

译文库丢失时，在匹配的原版构建上重新导入一次：

~~~powershell
pwsh -File ./tools/Build-WindowsLocalization.ps1 -GameRoot 'D:\DNFM' -ArchivePath ./local/2227.zip -SaveTranslationMemory -OutputArchive ./output/learning-import-2227.zip
~~~

输出 ZIP 包含两份脚本资源和 `localization.json`。清单记录游戏和程序集指纹、每份原版与构建资源的 SHA-256，以及翻译、未命中和原文变化等统计。这个版本化入口用于脚本文字包。

用译文库重建的 ZIP 还包含 `pending-translations.json`。每条记录有 `resourceId`、`key`、`source` 和 `reason`。`missingTranslation` 表示译文库缺少可匹配的条目。`changedSource` 表示原文已变，同时附上 `previousSource` 和 `previousTranslation` 供复核。补译后，在 `local/translation-memory.json` 对应资源 ID 和键下保存 `[source, 新中文译文]`，再重建一次。构建期间只读取译文库。

生成清单需要目标版本的 Windows 客户端文件 `DNFM.exe`、`GameAssembly.dll`、`global-metadata.dat`，以及同版本原版脚本索引和第 1 组分包。有现成安装目录或备份就可离线读取。

## 5. 构建现版组合包

常规构建双击 `tools/Update-LocalizationPack.cmd`。它读取 `tools/windows-localization-build.json`，用本版原版安装或同哈希备份重建文字、字体、场景、普通图集与艺术字，校验通过后写入默认 Apply ZIP。旧 ZIP 只供可选的画面对照。只生成候选包时运行 `pwsh -File tools/Update-LocalizationPack.ps1 -ReviewOnly`。`preserved-art.json` 记录仍保留原画的规则。

本版配置固定在 App 56.5.0 / Res 56.5.107。原版文件哈希或已复核重绘结果未通过时，脚本不会替换默认 Apply。没有规则的新图片沿用游戏原图。以下保留手动构建步骤，便于学习。

现版组合包由两份脚本资源、一份 `resources.assets`、基础五份场景包和九份活动页资源组成。下面从原版安装和归档的时风 ZIP 生成各部分。这里给文字构建传空的韩文回退规则，以复现配合新字体使用的全中文文字包。字体取自时风的 `f6bc`，套装和属性的 28 条译文来自 `ec82` 中的 `dnf.str`。两个构建依次修改同一个 Windows 资源副本。最后构建战令和宠物预览的场景包。

~~~powershell
$game = 'D:\DNFM'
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

如已建过，换一个工作子目录。打包与 Apply 共用 [安装资源清单](../tools/windows-localization-files.json)。清单记录本版全部 24 个资源的目标目录及哈希，ZIP 中的资源都位于根目录。验证后将组合包放到 `output/windows-localization-ui-labels.zip`，原有 Apply 入口便会读取它。

清单和组合包验证后，趁游戏文件仍是原版，运行一次备份：

~~~powershell
pwsh -File ./tools/Test-EquipmentPatch.ps1 -GameRoot $game -Action Backup
~~~

它按清单逐个校验原版并写入 `backups/<索引前12>-<分包前12>`，同时删除旧版本目录。之后 Apply 只在备份缺失或与清单不一致时按文件补齐，不会每次复制整包。

## 6. 手动覆盖、检查和还原

先退出游戏并等待已在进行的更新结束。初次练习可在可写测试副本上完成。覆盖前逐个核对原版文件和构建资源的 SHA-256，并把原版保存到游戏目录外。

| ZIP 里的文件 | 安装目录下的目标位置 |
| --- | --- |
| `script_compressed_kor_sh.bytes`、`script_compressed_kor_1_1_u_p.bytes` | `DNFM_Data/StreamingAssets/script/` |
| `resources.assets` | `DNFM_Data/` |
| 场景及活动图集 `.npk` | `DNFM_Data/StreamingAssets/bundles/` |

手工操作时，先准备齐所有源文件和备份，再替换，并重新核对整组哈希。如果中途失败，用同版本的原版备份恢复已经改变的文件。应用脚本会先验证原版和补丁，再用与目标同目录的临时文件替换。每个文件单独替换，完成后需要检查整组。失败时脚本只回滚仍匹配刚写入哈希的对象。

对现版组合包，可指定上一节生成的 ZIP：

~~~powershell
$game = 'D:\DNFM'
$zip = './output/manual-rebuild/windows-localization-ui-labels.zip'
pwsh -File ./tools/Test-EquipmentPatch.ps1 -GameRoot $game -Action Install -ArchivePath $zip
pwsh -File ./tools/Test-EquipmentPatch.ps1 -GameRoot $game -Action Status
pwsh -File ./tools/Test-EquipmentPatch.ps1 -GameRoot $game -Action Restore
~~~

已有默认路径下的组合包时，可双击仓库 `tools/` 下的 `Apply-Equipment-Test.cmd`、`Check-Equipment-Test.cmd` 和 `Restore-Equipment-Test.cmd`。只做版本化文字包时，应用、检查和还原都传入同一份 `-ArchivePath`，并增加 `-VersionedPack`。版本化 ZIP 也可拖到对应的应用或还原入口。

- **Original** · 文件哈希与已知原版一致。
- **Patched** · 文件哈希与所选补丁一致。
- **LegacyPatched** · 命中了脚本认识的旧测试补丁。
- **Unknown** · 文件不在已知集合中。先核对版本，恢复新版资源时优先使用官方修复。

还原只回写已识别的补丁文件，并验证备份。正常启动后如果显示 `Original`，说明查询时文件是原版。判断是不是在本轮启动中被写回，需要启动前的哈希对照。此前已观察到启动器恢复修改过的资源。离线通过和游戏画面生效需要分别验收。

## 7. 下一次更新

1. 更新前先还原。让官方更新完整结束，保存新版原版哈希及备份。
2. 用本地译文库重建文字包。检查新增键、原文变化和格式异常。脚本格式不兼容时，回到单条样本验证。
3. 运行 `tools/Check-Updated-Ui.cmd`，找出新增或变化的战令、称号和活动资源。旧的内嵌文字规则只在字段与目标对象仍匹配时复用。
4. 检查索引和文件哈希。游戏内先看选角页、城镇字体，再抽查装备、战令和宠物预览。验收结果记入对应版本。
5. 确认新版后保留新基线。较早版本的备份留在各自目录。

图片里的韩文需要对应素材的中文图。时风安卓样本和 Windows 的一些素材名对应，但纹理编码可能不同。比较具体内容和尺寸、图集布局后，才进行单项测试。剩余问题及当前入口见[接手说明](handoff.md)和[维护 Skill](../skills/dnfm-localization/SKILL.md)。
