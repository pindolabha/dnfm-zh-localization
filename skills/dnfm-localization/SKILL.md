---
name: dnfm-localization
description: Rebuild the Korean DNFM Windows Chinese text pack, translate new and changed Korean text into Simplified Chinese, and diagnose missing glyphs.
---

# DNFM 韩服 Windows 汉化维护

- 更新前通过 tools/Restore-Equipment-Test.cmd 还原当前已知旧包。版本包用同一个 ZIP 进行应用、检查与还原。遇到未知哈希，保留文件并确认版本。
- 日常启动可以不用手动覆盖：先双击 `tools/Start-AutoLocalize.vbs`（无窗口；`Start-AutoLocalize.cmd` 会显示提示）启动会话级监听（不写自启动项，重启后需再双击一次），它会在 `Nexon Patcher` 关闭时——此时 `NGM64.exe` 已把资源写回原版——自动重新应用 ui-labels 包并校验资源清单中的全部文件。日志在 `output/auto-localize.log`，停止用 `tools/Stop-AutoLocalize.cmd`。17 文件包在离线副本上覆盖并校验约 2.1 秒，真实启动时序仍待复测。包与当前 `DNFM.exe` 不匹配时只记录 ABORT，需要先重建包。

## 程序与 AI 的分工

- **程序负责**导出脚本文字待译清单、校验格式标记、重建文字包，以及图集/场景文件清单、按原文字形定尺寸、溢出与缺失审查、资源清单与哈希、合并、安装、备份、启动监听、场景残留审计和图集 OCR 发现未覆盖项（`Update-LocalizationPack.ps1 -Discover`）。
- **AI 负责**翻译新增和变更的韩文，按项目用词写回译文库，再重建并检查结果。图集样式选择（clear/panel/bubble/颜色）、Sprite 是否会被 UI 拉伸、新页面的语义和取舍也由 AI 判断。
- **约定**：能写成确定规则的一律进程序或配置；只有判断性内容写进本 Skill。新增页面先把图集加进 `activity-atlas-labels.json` 并写规则，跑 `Update-LocalizationPack.cmd`；失败按报错修规则，不手改输出文件。

## 游戏更新后重建

- 等官方更新完成，确认输入是当前版本原版资源。
- **文字包入口**：[Build-Updated-Localization.cmd](../../tools/Build-Updated-Localization.cmd)。双击会调用 `tools/Build-WindowsLocalization.ps1`，使用本机 `local/translation-memory.json` 重建版本化文字包，输出到 `output/windows-localization-<版本指纹>.zip`。自动执行或需要指定游戏目录、输出路径时，直接调用同一个 PowerShell 构建脚本。
- 译文库 `local/translation-memory.json` 的结构为「资源 ID → 文本键 → [韩文原文, 中文译文]」。构建按这三项匹配并校验格式标记。缺译和原文变化逐条写入新 ZIP 的 `pending-translations.json`，由 AI 按下节补译。译文库丢失时，可在匹配的原版构建上用 `-ArchivePath ./local/2227.zip -SaveTranslationMemory` 从时风包重新导入。
- **完整组合包入口**：[技术文档第 5 节](../../docs/technical-workflow.md#5-构建现版组合包)。在文字构建之后检查字体、场景和活动素材，按共享资源清单合并并验证，再更新默认 Apply 读取的 ZIP。
- 组合包和清单更新后，趁游戏文件仍是原版运行一次 `Test-EquipmentPatch.ps1 -Action Backup`，生成当前版本唯一的原版备份并删除旧版本目录。Apply 只在备份缺失或与清单不一致时按文件补齐，不会每次复制整包。
- 如果构建报索引或文字解码不兼容，检查资源布局、编码和工具中的构建偏移，以未修改的资源重新验证。保持构建与游戏安装分离。
- 新 ZIP 的 localization.json 记录原版和输出哈希。使用 Test-EquipmentPatch.ps1 -VersionedPack -ArchivePath <ZIP> -Action Status、Install 或 Restore。新版首次使用先检查选角页及任务栏。
- 任务栏正常、图标或 NPC 名称是方框时，先查这些 UI 用到的字体图集和该文字的字符覆盖。确定受影响的文本键后优先给这些位置保留韩文。只有同一字体的对照文本也显示异常时，再查编码路径。
- local/translation-memory.json 是本机译文数据。保留本地副本。原始时风 2227.zip 用于初次提取，以及决定导入新增译文时。

### AI 补译脚本文字

1. 用目标版本的原版 Windows 客户端文件和现有译文库构建文字包，从 ZIP 中读取 `pending-translations.json`。`missingTranslation` 是缺译，`changedSource` 是原文变更，后者附有 `previousSource` 和 `previousTranslation`。
2. AI 根据 `source` 翻成简体中文，参考同表相邻文本和译文库中的既有术语。旧译文供对照，遇到改名或旧键复用时以新版原文和当前语境为准。保留占位符、格式标签及 `\n`、`\r`、`\t` 等转义标记的原样和顺序。只有格式标记或没有可译文本的条目沿用原文，含义无法确定的条目留待复核。
3. 用 JSON 解析和序列化按 `resourceId` 和 `key` 合并已完成的条目，写入 `[source, 中文译文]`，保留其他译文。资源 ID 按字符串处理，`source` 与报告中的值逐字一致。中文可以直接写入 JSON。
4. 用同一版本的原版资源重建到新的 `-OutputArchive`。检查已补译的键是否从待译清单移除，并核对它们是否实际写入资源。待译清单只记录缺译和原文变更，格式校验失败和回退规则都可能让条目继续沿用原文。结合 `localization.json` 的 `preservedRows`、`fallbackRows` 和目标文字表读回结果，报告仍需复核的条目。

## 战令、称号和联动活动

- 更新前保留 local/ui-resources-baseline.json。更新后用 tools/Check-Updated-Ui.cmd 从原版安装生成 output/ui-resources-*.json。报告列出新增、变化和移除的资源，并在变化资源中列出候选韩文字段或图集素材名。现版基线包含 517 个资源。
- 对文本表继续使用已有译文库。对页面内嵌标签，运行 node tools/Build-PrefabLabels.cjs D:\DNFM <output-directory> local/ui-resources-baseline.json。如果原包变了，只有目标对象 ID、字段偏移、对象字节和出现次数都与已确认基线一致，程序才复用。输出是离线场景包和哈希清单。
- 报告标为 review 时，先看对应页面和候选字段，确认文本含义、上下文、占位符和长度，再更新该项规则。若只是新活动日期或可复用文本键，沿用现有渠道。成功验证后可把本次报告留作下一版的基线。
- 当前犬夜叉签到标题、每日卡片和领取按钮位于 ui_atlas_contents_event_inuyasha7daysattendanceevent.npk。妖气活动另用 ui_atlas_contents_event_inuyashafatigueuseevent.npk。先看差异报告，只检查新增或发生变化的图集。复核是确认变化和可复用范围。若韩文确实在图片像素里，再决定是否做替换图片。
- 时风 2227 的 f1a0 对应战令图集，fb71 对应好友列表一类的缩小版称号资源 sprite_item_title_mdnf_title_kr_resize.npk。缩小称号包的 285 个纹理名与 Windows 对齐。时风样本是 Android ASTC，Windows 这里用 BC3/BC1。比对具体素材、核对图集布局和纹理尺寸后，才生成 Windows 格式的测试副本。
- 好友服务器名和「若干分钟前」需要单独确认来源。原版社交组件里发现了静态示例 999분전，无法据此认定它决定实际在线时间。
- 装备品级名（`39>최하급` … `43>최상급`）在 `resources.assets` 的 TextAsset `dnf.str` 里，不在脚本文字表。用 `Patch-DnfStrAssets.py` 等长原位替换（韩文和中文都是 3 字节/字），不能改变字节长度；字体补丁与它同在 `resources.assets`，互不影响。
- 图集标题排版由代码固定，不逐页手调：`clear` 多行文字按行独立定字号（短行大、长行小），再整体缩到绘制区域内；没有指定区域的 `clear` 文字按**原文字形包围盒**缩放，尺寸由原图决定。单行、正文和气泡仍用统一字号。
- 合成艺术字先用 `preserve` 保留原图，记录待译文案。中文替代稿要对照原图的描边、阴影、渐变、装饰及页面位置，在原尺寸和游戏缩放下复核后才纳入包。
- 组合包用 `tools/Update-LocalizationPack.ps1 -ReviewOnly` 先构建候选包并生成并排预览。程序检查缺失、尺寸、越界和允许区外变色。视觉复核通过后运行常规构建，核对完整包哈希后同步默认 ZIP 和安装清单。
- 商店页的内嵌图字按页面拆在图集里：犬夜叉特别礼包 `shopavatarpkg_pkginuyasha`、卡娜会员 `shop_kannamembership`、阿拉德通行证 `shoparadpass`、月卡泰拉充能 `packageterasupply_s6`、希莫娜泰拉补给 `shoppkgterashuffle`。规则同样写进 `activity-atlas-labels.json`，重建后并进同一个组合包。用 `Scan-ActivityAtlasText.py --atlas <文件名>` 量出每个 Sprite 里韩文的像素包围盒再写矩形。
- 商店场景 `ui_scene_shopmainwindow.npk` 和 `ui_scene_shopmainwindow_uisublayer.npk` 的文本字段（购买、免费、通行证说明、会员、泰拉说明）写在 `tools/shop-scene-labels.json`，用 `Build-PrefabLabels.cjs <game> <out> - --shop` 构建。规则按整条字段和出现次数匹配，容量不够会直接报错；改完把输出 npk 一起放进合并用的场景目录。
## 当期活动页

- 先打开 [活动页汉化](../../docs/activity-pages.md) 找已验证的图集与页面映射。用差异报告和场景节点定位新活动。按普通文本、独立字图、背景内嵌字分流。活动日期、数量和奖励字段沿用当前版本。
- 先重跑已有规则。Sprite 名和原像素哈希都吻合时可直接重建。需人工复核时用 `--review` 生成预览，再检查控件状态、画面余量和原文后更新对应规则。新活动的译文与位置写入规则文件，处理方法留在此 Skill。

- 更新前记录原版图集像素基线。更新后把 UI 差异报告和像素基线传给 `tools/Scan-ActivityAtlasText.py`。本机韩文 OCR 会跳过像素和尺寸一致的图，产出韩文和坐标候选。优先复核命中及高优先级艺术字，再决定译文和区域。完整命令见 [活动页 OCR](../../docs/activity-pages.md#自动识别图里的韩文)。

## 发布与 Apply 同步

- 已有规则的文字、字体、场景和艺术字用同一个入口 `tools/Update-LocalizationPack.cmd` 构建。入口读取 `windows-localization-build.json`，从已校验的原版输入重建整包。只看候选用 `-ReviewOnly`。新美术规则的复核属于配置更新，按已有规则重建时不需要 AI。

- `tools/windows-localization-files.json` 是组合包唯一的安装资源清单。每项记录文件名、目标目录、构建来源、原版及补丁 SHA-256。打包、Apply、Check、Restore 都读取这份清单。
- 活动页或任何新资源验收后，更新清单并重建 `output/windows-localization-ui-labels.zip`。在离线副本上核对全量 Apply、旧组合包升级和 Restore。构建和应用通过同一份清单与同一批文件同步。
- 备份目录由清单里 `script_compressed_kor_sh.bytes` 与 `script_compressed_kor_1_1_u_p.bytes` 的原版哈希前 12 位自动命名（如 `backups/905A3A3BC64C-D17DE83B0C9B`）。游戏版本更新、原版哈希变化后会自动换目录，不会和旧版备份混用。备份缺失或与清单不一致时，只要游戏里当前文件是原版就从它重写备份；只有当前文件也不是原版时才整体中止。
- 覆盖或还原保留历次原版备份。

- 图像发布门槛使用 `tools/activity-atlas-visual-baseline.json`。原图或解码后的候选画面与基线不一致时，用 `-ReviewOnly` 输出候选。复核 `approval_required` 的图片，只从候选基线录入验收通过的项。保留区的任何可见变化都必须先修复。

- 程序检查全部 Sprite，包括未编辑的相邻素材。修完串色、越界、缺失再做视觉复核。AI 打开 `review/compare` 的三栏图，逐项看韩文残边、渐变、描边、底纹和比例，只录入实际看过并通过的指纹。涉及整页布局和实机缩放的变化，还需用游戏画面验收。

- 报告残留时用 `-ReviewOnly -Discover` 检查实际重打包的图，并查看 `preserved-art.json`。碰到商店标题先检查发光层、商城缩略图和共享道具图有无同一文案。分层字图与局部去字规则的例子见 [会员页与成品扫描](../../docs/activity-pages.md#会员页与成品韩文扫描)。
