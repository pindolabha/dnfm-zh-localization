# 桌面助手发布

正式发布只分发 `DnfmLocalization.exe`。程序内含脚本译文库、界面和字体资源、图片构建程序、图片规则、文字检测和韩语识别模型、离线翻译模型及 Windows x64 .NET 运行库。在主窗口点击右上角的问号或按 F1 查看使用说明，托盘菜单可查看模型和组件许可。运行时不下载模型。

先完成官方游戏更新并退出游戏和更新器，再确认游戏目录，点击「开启汉化」。助手检查暂存包是否与当前助手版本、游戏和规则相符。需要重建时，先校验字体、生成并保存脚本文字，再分批处理界面和图片。所有批次处理完成并通过校验后才会显示「汉化已就绪」。此时可从官方启动器进入游戏。更新窗口关闭后，助手核对当前原版并写入已准备的版本。游戏退出后自动还原，助手继续常驻。

每个目标文件旁边都会提前准备两份独立副本，汉化 Temp 为 `.dnfm-<批次ID>-<原文件名>.tmp`，原版 Original Temp 为 `.dnfm-<批次ID>-<原文件名>.original.tmp`。原版 Temp 额外占用的磁盘空间等于本批原版资源的总大小。请保留两套文件，旧版清单会在首次准备时重建。

1. 更新窗口关闭或更新器退出时，常驻助手在后台线程核对整批资源和两套 Temp。若有缺失或校验失败，整批不写入。校验通过后，先用汉化 Temp 改名替换脚本、字体和弹窗，再以最多三路并行替换其余文件。这个阶段不加载译文库、不运行 OCR。写入中途失败时使用独立原版备份回滚。
2. 游戏退出且更新器未运行时，独立工作进程核对版本、当前资源和原版 Temp。已校验的版本文件在 NTFS 变更时间等信息均未变化时复用哈希，否则重新计算。正常情况下通过同目录改名还原，校验完成后界面提示「原版已还原」。旧会话或原版 Temp 缺失、损坏时使用独立备份恢复，保留对游戏更新和外部改动的检查。
3. 助手并行补齐两套 Temp，再提示「助手继续待命」。工作进程随即退出，助手保持常驻。连续登录无需重新开启汉化。

测速时，从助手发起应用任务到任务返回计时，包含整批校验、会话记录、替换和完成记录。单独记录更新器退出到助手发现状态变化的时间。还原计时从发起还原任务开始，分别记录收到「原版已还原」和工作进程返回的时间，后者包含补齐两套 Temp 的耗时。验证连续启动时，每轮核对应用后的文件、还原后的原版和重新生成的两套暂存文件。

发布时将译文库编成只读 SQLite 索引。玩家端按需查询，根据可用物理内存、Windows 可提交内存和处理器数选取 1 到 4 路重绘。识别和重绘分阶段执行。内存申请失败或重绘子进程退出时，程序缩小批次，必要时单路处理。整张图集中的识别批次最小可缩到单个精灵图。原图和补丁按文件校验、复制，不需要同时把所有图集读进内存。

若 Windows 暂时无法分配内存或启动工作进程，助手保持守护并自动重试。单个图集无法分配内存时，先完成后续资源，再重试该图集。缺失、损坏或规则已变更的输出会重建，其他校验通过的文件会继续复用。暂时无法完成的图集保持待处理状态。清单里的 `batches.completed` 是本轮已处理的资源包数，`ocr.pending` 是仍待识别的图集数，`sceneText.reviewItems` 是需人工核对的场景文字。

助手会监听界面资源目录。即使只换图片，守护也会重新比对候选文件。首次准备时，对大小和 SHA-256 均与内置快照匹配的原始图集复用识别结果。其余候选图集进入识别队列，优先处理更新内容和活动图。桌面版从首轮就使用完整识别模式。若尚有待识别图集、封包数量不符或图片工作进程中断，助手会保留文字缓存和图片进度，稍后自动重试。未完成的批次不能用于启动。完成处理后，无法可靠判读的内容仍保留原文，列入复核记录。

图片缓存保存在 `%LOCALAPPDATA%\DNFM-Localization\reports\<游戏路径摘要>\images`。通过 `ocr-*.progress.jsonl` 和 `.partial-*/render-progress.jsonl` 恢复未完成批次，通过 `activity-atlases.json` 核对识别结果、待处理数和跳过原因。恢复时核对输入版本、识别规则和补丁摘要。工作进程持续有进度时不设总时长上限，连续 5 分钟无进展才触发超时。连续中断后，`last-failure.txt` 保存最近一次退出原因，`partial-atlases.json` 记录可再次校验的已完成部分。直接替换助手版本前，应先正常退出游戏，等待旧助手还原原版后退出旧助手。

城镇和弹窗场景的固定译文在 `tools/config/scene/event-window-text.json`。脚本和内置文本的复核条目分别在 `tools/config/text/reviewed-ui.json` 和 `tools/config/text/resource-labels.json`，只有键和韩文原文一致才套用。更新后按对象类型和名称定位字体和 dnf.str，校验字体内容后保留当前版本的对象引用。复核过的图片文字在 `tools/config/atlas/reviewed-sprites.json`。名称发生变化时，只可使用快照中尺寸、像素和译法均经确认的安全规则。

城镇界面、窗口、弹窗和活动子界面共用场景译文索引。固定译文优先。自动复用时，原文规范化后须唯一对应一个译文，且格式标记和占位符须一致。更新后可检查 `activity-atlases.json` 中的 `sceneText.reviewItems`，按场景名定位仍待复核的文字。

## 在仓库外保存安装文件和构建资料

维护者可在仓库根目录的 `settings.json` 设置 `storageRoot`。该文件由 Git 忽略。安装版无需此设置。已有 `gameRoot` 时保留原值，只添加 `storageRoot`。下面的绝对路径可换成其他独立目录。

```json
{
  "storageRoot": "D:/DNFM-Localization"
}
```

| 相对 `storageRoot` 的路径 | 内容 |
| --- | --- |
| `app/` | 安装位置。桌面快捷方式指向这里的 `DnfmLocalization.exe`。 |
| `workspace/local/` | 本地译文库、样本和资源基线。 |
| `workspace/output/` | 组合包、OCR 模型和维护工具的构建结果。 |
| `workspace/backups/` | 维护用原版和回滚资料。助手运行时的会话备份仍在本机应用数据目录。 |
| `releases/` | 新构建通过校验后输出的单个 EXE。 |

首次设置时，将需要保留的本地输入放入 `workspace/` 相应子目录。部署新版时先正常退出游戏，待原版恢复后退出旧助手。将新 EXE 放在干净目录并更新快捷方式。日常使用无需保留开发目录或多份 EXE。游戏运行产生的缓存和原版备份需保留到还原完成。

不设置 `storageRoot` 或填 `null` 时，`local` 和 `output` 仍相对仓库根目录。用 `./tools/Resolve-Storage.ps1` 可查看当前路径。显式传入的文件路径按当前工作目录解析。

## 构建和发布

1. 已有单文件助手时，优先按下节使用 `-SeedExecutable`。该流程使用助手内置的译文、界面资源和模型。
2. 如需从本地维护数据单独重建组合包，请先核对[所需的原版和样本](technical-workflow.md#5-构建现版组合包)，再复核图集结果。
3. 在主项目根目录用 PowerShell 7 运行 `./tools/Publish-Desktop.ps1`。脚本校验输入，构建图片工作程序，把译文库、模型和说明分别压缩后嵌入 EXE。输出目录只有一个文件。脚本在独立目录运行候选程序，逐一比对导出的译文库、21 项界面资源组成的内置包、两个 OCR 模型和六个翻译模型文件，成功后交付 `DnfmLocalization.exe`。每次构建结束清理本次临时目录。
4. 用离线测试核对准备、写入、回滚和还原。向 GitHub Releases 上传已验证的 EXE，版本标签指向对应的源码提交。对照本地 `Get-FileHash` 核验资产的 SHA-256 和字节数。保持下载文件名固定，便于仓库首页直达最新版。

## 已有单文件版时重新构建

使用自己信任的单文件版和本仓库源码，可在不保留原始样本、模型缓存和本地译文库的情况下重新构建。下例会执行指定的程序，从中临时还原打包输入，完成后清除临时副本。请使用可信、支持导出的版本。脚本仍需要构建环境及对应依赖。

```powershell
./tools/Publish-Desktop.ps1 -SeedExecutable 'D:/DNFM-Localization/app/DnfmLocalization.exe' -OutputDirectory 'D:/DNFM-Localization/releases'
```

脚本拒绝覆盖既有 EXE。可用 `-TranslationMemory` 或 `-PackPath` 优先指定新版本数据。需要编辑旧数据时，使用 `DnfmLocalization.exe --export-build-inputs <尚不存在的目标目录>`。该操作只导出本程序内置的发布输入，不会找回旧测试场景、完整游戏备份或编辑历史。界面包仅包含桌面程序使用的条目。未设置 `storageRoot` 时，发布目录默认为 `output/release/`。

新程序只在构建脚本文字且缓存未命中时，临时展开可随机读取的译文库，关闭文件即清理。在图片缓存未命中时，将模型展开到本次图片任务的工作目录，任务重试复用同一份文件，完成后清理。这样不会在每次启动时将整个大模型加载进内存。

修改脚本文字继续用 local/translation-memory.json。修改装备标签用 tools/config/text/dnf-str-labels.json。已验收的图集规则用 tools/config/atlas/activity-atlas-labels.json。玩家无需安装 Python、韩语语言包或独立显卡。内置检测器不可用时尝试系统 OCR。数字或版面无法校验的图片可能保留原文。

正式版中的图片规则已内置。维护者需要临时测试覆盖项时，可在 EXE 同目录放置 `image-rules/activity-atlas-labels.json` 和 `image-rules/activity-atlas-pixels.json`。这些覆盖文件只在本机生效。复核通过后将变更合入项目的图集规则，再重新生成单文件版。

维护者可用 -TranslationMemory、-PackPath 和 -OutputDirectory 指定本地输入与发布目录。构建需要 PowerShell 7、支持 net8.0-windows 的 .NET SDK 和 uv。发布脚本用固定版本的 Python 依赖打包图片构建程序。构建机可用 -FallbackFont 指定已校验的 Noto Sans SC Medium 字体，或使用同版本系统字体。若未找到补字字体，脚本会警告并使用旧字库，发布前请检查缺字。补字在发布时完成，玩家无需安装字体。可通过 DNFM_TEST_UPDATED_RESOURCES 和 DNFM_TEST_UPDATED_BUNDLES 指向更新后原版 resources.assets 和 bundles 副本，验证应用与还原。

首次发布从 [RapidOCR 模型清单](https://github.com/RapidAI/RapidOCR/blob/main/python/rapidocr/default_models.yaml)对应的地址获取 PP-OCRv5 检测和行识别模型，按 `tools/config/text/image-model.json` 的固定版本获取 [M2M-100 离线翻译模型](https://huggingface.co/mydubber-org/m2m100-418M-ct2-int8)，逐项校验 SHA-256。离线构建可提前放好 `output/models/ch_PP-OCRv5_det_mobile.onnx`、`output/models/korean_PP-OCRv5_rec_mobile.onnx` 和 `output/models/translation-model/`。玩家运行时不下载模型，不上传图片。更换图片构建程序后首次准备会刷新图片缓存。

## 维护快照和验证未来更新

图片处理器与桌面助手都由本项目构建。普通游戏更新无需生成发布快照，也无需为每个活动添加配置。发布索引从唯一的双语句对中抽取数量槽位、词组和动作。动作必须有独立译法、至少两种词形和六个不同上下文，至少八成上下文支持同一译法。模型候选必须保留动作、术语、原有数字和数量顺序。翻译仍可能不自然，特别是专名、双关和损坏的原文。

首次安装的加速快照在 `tools/config/atlas/image-snapshot.json`。从已完成的干净 OCR 缓存重建时，使用安装了本项目构建依赖的 Python 执行以下命令。

```powershell
python tools/Build-ImageSnapshot.py <原版游戏副本> <已复核的OCR缓存.json> output/candidate-snapshot.json
```

先检查报告中的错误和待处理数，核对原图与封包回读结果，确认后再用候选文件更新发布快照。脚本重新核对包摘要、原始精灵像素和每一条规则所属图片，拒绝残缺记录和未完成的重试。快照只保存识别方案和匹配所需的摘要，不含实际游戏图片。

验收时同时检查首次运行、内容未变时的缓存命中、同名改图与完全新包。测试新内容时使用隔离副本、新的缓存路径和未收入快照的资源。确认数字、日期和相邻图片未被连带改写。检查 `ocr.reviewItems` 中未解决的候选。候选可能包括识别噪声、已由其他审核规则处理的图层或真正的漏翻，不能直接当作未翻译图片数。剩余字符由游戏脚本、场景文字、图片或服务器分别提供，需要分开定位。
