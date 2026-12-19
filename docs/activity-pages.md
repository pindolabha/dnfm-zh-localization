# 活动页汉化

这份测试包对应 Windows App 56.5.0 / Res 56.5.107。活动菜单、日期和动态进度可能已由文字包处理。这里单独构建图集和场景，以便检查活动页残留韩文。

| 页面 | 已核对的图集（去掉 `ui_atlas_contents_` 和 `.npk`） |
| --- | --- |
| 阿拉德大陆签到 | `event`，秋季背景标题、补签提示、签到按钮 |
| 热腾腾的鲫鱼饼店 | `event_bungeoppangevent`，标题、口味、锁定状态、提示、制作按钮 |
| 扭曲联结／阻止白斯 | `event_distortedbondevent`，标题、周数、按钮、状态 |
| 追光的哥布林 | `event_distortedbondrewardevent`，标题、按钮、背景里的三处对话 |
| 联盟之战 | `event_unionofclashevent`，标题、提示和按钮各状态 |
| 冒险家们无聊时玩的游戏 | `ropeminigame`，标题、开始、状态、领取及部分游戏内提示 |
| 积分商城 | `event_mileageshopevent`，背景标题、说明、对话和入口 |
| 左侧「新」标签 | `temporaryevent`，活动页 `New` 节点引用的共用图片 |
| 商店·犬夜叉特别礼包 | `shopavatarpkg_pkginuyasha`，标题、底部说明、购买促销按钮 |
| 商店·卡娜会员 | `shop_kannamembership`，标题、权益说明、购买奖励和价格 |
| 商店·阿拉德通行证 | `shoparadpass`，标题、皇家／终极通行证、前往按钮 |
| 商店·月卡泰拉充能 | `packageterasupply_s6`，标题、副标题、I／II 档位和最高发放 |
| 商店·希莫娜泰拉补给 | `shoppkgterashuffle`，标题、周／月礼包和泰拉数量 |

场景包 `ui_scene_eventwindow_uisublayer.npk` 额外改了四条 UTF-8 字段，包括鲫鱼饼的两个套件统计和白斯的两条任务文案。时风 2227 的 `ec36` 和 `fa56` 里相关原图仍有韩文，本版直接以 Windows 原版图集为输入。

## 离线构建

在原版安装或同布局副本上读文件。Python 使用 UnityPy 1.25.4、Pillow 13.0.0 和 etcpak 0.9.15。默认排字字体是 Windows 的微软雅黑粗体，可用 `--font` 传入路径。构建输出需要新目录。

~~~powershell
python tools/Build-ActivityAtlases.py D:/DNFM output/activity-atlases
node tools/Build-PrefabLabels.cjs D:/DNFM output/activity-scene - --activity
~~~

- `activity-atlas-labels.json` 保存素材名、中文、绘制方式、局部区域和配色。区域坐标以 Sprite 的左上角为原点，宽高分别归一化到 1000。独立文字用透明背景重新排字。含底图的素材只绘制目标区域。
- `activity-atlas-pixels.json` 保存已复核的原图像素 SHA-256。程序按 Sprite 名定位，校验像素后才复用规则，只替换发生变化的 BC3 块。输出会重新解析，逐项导出 PNG。
- `activity-scene-labels.json` 保存场景包原版 SHA-256、韩中词条和命中数。构建器检查 UTF-8 字段容量和记录边界。
- 两份清单都记录输入和输出哈希。合并脚本 `tools/Merge-WindowsActivityPack.ps1` 按 `tools/config/windows-localization-files.json` 将两份输出和基础 ZIP 合成默认的 `output/windows-localization-ui-labels.zip`。当前组合包共有 24 个文件。Apply 和 Check 读取同一份清单。见[组合包构建步骤](technical-workflow.md#5-构建现版组合包)。

商店场景 `ui_scene_shopmainwindow.npk` 和 `ui_scene_shopmainwindow_uisublayer.npk` 里的文本字段（购买、免费、通行证说明、会员、泰拉说明等，共 130 处）由 `tools/config/scene/shop-scene-labels.json` 与 `Build-PrefabLabels.cjs ... --shop` 修改。规则按整条字段匹配并校验出现次数，改完用 Apply 和 Check 验证整包。

## 更新后如何复用

1. 运行 `tools/Check-Updated-Ui.cmd` 对比本期原版资源。按页面和可见韩文查已有规则。有场景文本命中时优先修词条。对于描边大标题、带字按钮等，沿实际场景节点引用定位 Sprite、图集和图内区域。
2. 先跑正常构建。原图像素一致时可以复用原规则。定位到缺失或变化的素材后，用 `--review` 输出预览和拟议的像素哈希，逐项核对位置、大小、原文与状态。审核通过后只更新对应规则和像素基线。
3. 复核普通、禁用、进行中和已领取状态。检查动态日期、数量、奖励图标和点击区。在合成背景上检查中文是否遮挡角色、图标或剩下韩文边缘。单独记录共用图标、指南插图以及未覆盖页面；进游戏后的结果另记。

本次已校验离线输出。九份包的实际游戏渲染尚待测试。奖励图标上共用的「冒险团」斜标及未出现在截图中的弹窗需另行定位。

## 自动识别图里的韩文

`Scan-ActivityAtlasText.py` 使用 Windows 本地韩文 OCR。Python 继续使用构建图集所需的 UnityPy 和 Pillow。Windows 需启用韩文「光学字符识别」语言功能。OCR 在本机运行，按新增或改变的图片输出原文候选、坐标和预览。

~~~powershell
# 原版初次建基线，只记录像素哈希
node ./tools/Inventory-UiResources.cjs snapshot D:/DNFM output/ui-before-update.json
python ./tools/Scan-ActivityAtlasText.py D:/DNFM output/activity-before-update --inventory output/ui-before-update.json --snapshot

# 更新后对比原版资源并识别变化的图片
node ./tools/Inventory-UiResources.cjs compare D:/DNFM output/ui-before-update.json output/ui-after-update.json
python ./tools/Scan-ActivityAtlasText.py D:/DNFM output/activity-after-update --inventory output/ui-after-update.json --baseline output/activity-before-update/sprite-baseline.json
~~~

可以用 `--atlas <文件名.npk>` 追加需要检查的资源。省略 `--inventory` 和 `--atlas` 时使用本期规则覆盖的八份图集。Windows OCR 会读取 Sprite 裁片，若资源没有 Sprite 则尝试读取独立 Texture2D。像素和尺寸一致的资源会跳过识别。

`activity-ocr.json` 中 `korean` 表示 OCR 发现了韩文字形候选。`box` 是相对于原图左上角的像素坐标，顺序为左、上、右、下。先复核这些命中，再看 `reviewPriority` 为 true 的疑似按钮、标题、背景等。OCR 对艺术字、极小字和复杂背景可能漏判或误判。复核结束后保留新版 `sprite-baseline.json`，用作下一轮输入。确认需要翻译的位置后，再更新图集规则和共享安装清单。

### 自动处理简单图片

组合包构建入口可一次完成识别、查词库、去字、重绘、图集打包和读回校验。程序调用 Windows 本地 OCR，优先使用图片词库，其次复用文字译文库中唯一、原文精确匹配的短标签。默认扫描规则清单里的图集，可用 `-ImageAtlas` 指定图集，或用 `-ImageInventory` 读取版本差异报告。

~~~powershell
pwsh -File tools/Update-LocalizationPack.ps1 -AutoImages -ReviewOnly `
    -ImageAtlas ui_atlas_contents_event_90levelupgrowthevent.npk
~~~

程序只自动收录可打包的 Sprite，并保留已有手绘规则。双重 OCR 不一致、没有词库译文或背景过于复杂的素材会记录在 `image-scan/image-localization.json`，继续沿用原画。新增图集会检查尺寸、编辑范围、相邻 Sprite 及压缩后文字的可见性；通过后标为 `automatic_verified`。`-ReviewOnly` 生成离线候选 ZIP；可用 `-AutoImages` 跑正常离线构建。游戏内安装仍沿用原来的安装入口。

### 单独生成和检查预览

使用 `--propose` 可以从本地 OCR 结果自动生成透明独立字图、纯色按钮的中文 PNG 候选。先安装 Windows 韩文「光学字符识别」语言功能（不需要切换系统显示语言）。例如，使用已有 Python 依赖扫描活动、商城和通行证图集：

~~~powershell
python tools/Scan-ActivityAtlasText.py D:/DNFM output/image-localization-pilot --atlas ui_atlas_contents_event.npk --atlas ui_atlas_contents_battlepass.npk --atlas ui_atlas_contents_shoparadpass.npk --propose tools/config/text/image-ui-glossary.json
~~~

输出目录必须是游戏目录之外的新目录。`image-localization.json` 记录原文、建议译文、改动范围、预览或跳过原因；`image-previews/` 保存原图和生成的中文图。没有提供 `--baseline` 时会扫描所有选中图片；提供基线时只检查新增或变化的图片。

自动预览要求两种预处理的 OCR 在同一位置识别出一致的单行韩文、原文精确命中词库、背景足够简单、中文放得下。可处理文字独立的透明图、纯色按钮以及背景平滑且字色单一的渐变按钮。默认将海报、艺术字、复杂底图或识别不一致的条目留作复核。

想直接去字重排时，在上面的命令加 `--cover`（并用新的输出目录）。它在 OCR 框内按颜色估计原字像素，擦除后用同色中文重排，匹配原字的可见高度，不会为了塞下长译文而缩小文字。`--font` 可指定有中文字形的原字体；默认微软雅黑粗体，图片本身不记录原字体名称。渐变、描边或斜字可能留边，也不会自动复刻斜排，因此先看 `*-comparison.png`（左原图、右候选）。该模式仍要求 OCR 一致和词库命中。

`preview` 表示候选已绘制。打开候选的对照图，确认原文、中文和字底后，从报告复制对应的 `atlas` 和 `sprite`。用 `-ApproveImage` 显式选中该项，把候选接入现有图集构建流程。

~~~powershell
$sprite = 'ui_atlas_实际文件名.npk/实际Sprite名称'
pwsh -File tools/Update-LocalizationPack.ps1 -ReviewOnly `
    -ImageReport output/image-localization-pilot/image-localization.json -ApproveImage $sprite
~~~

构建会校验原图、候选像素、尺寸和编辑范围，复用已有 BC1/BC3 打包，再检查 NPK 解码后的对照图和相邻素材。已有手绘规则的 Sprite 继续使用原规则，独立 Texture2D 和不支持的图集布局留在复核阶段。候选 ZIP、合并后的规则和对照图在 `output/pipeline-*/`。确认重打包画面后，把 `review/visual-baseline-candidate.json` 中通过的条目合入视觉基线，再用相同的 `-ImageReport` 和 `-ApproveImage` 参数运行常规构建，更新默认组合包。应保留报告和对应 PNG 供下次构建复用。桌面程序继续使用独立的文字流程。

使用 Python 3.12、UnityPy 1.25.4、Pillow 13.0.0。用 `python tests/test_image_localization.py -v` 运行离线测试。

## 艺术字和画面验收

`preserve` 保留原图并记录待翻译标题。它用于与插画、装饰、描边或商标合成的艺术字。普通文字图继续用局部规则构建。艺术字有可用中文源图时优先导入匹配版本的字图。需要重绘时先分离字层或恢复字底，逐张对比原图和重绘的轮廓、阴影、渐变、视觉尺寸和页面位置。

运行 `tools/Update-LocalizationPack.ps1 -ReviewOnly` 生成候选 ZIP 和 `review/pair` 对照图。检查原尺寸、实际 UI 缩放和进游戏后的周围元素。程序检查资源缺失、越界、尺寸与颜色变化，对照图用于判断观感。标题样式没通过视觉验收时继续使用 `preserve`。

### 发布前锁定画面

`tools/config/atlas/activity-atlas-visual-baseline.json` 记录当前包的可见像素指纹，包括原图和从构建后的 NPK 读回的画面。现有基线来自已发布包。保留区内发生可见变化会直接报错。活动图新增或可见像素变化时，常规构建停止发布，默认 Apply 包保持原样。

`-ReviewOnly` 继续生成候选包和并排图。`atlas-text-review.json` 标出 `approval_required`，`visual-baseline-candidate.json` 提供当前原图与重绘指纹。按原尺寸和实机缩放对比，只把复核通过的对应项写入基线。需要保留原图时，修改该条规则为 `preserve` 后再跑检查。像素指纹用于锁定复核结果，标题观感仍由对照图判断。

打包会核对每份目标图集中的所有 Sprite。未列入规则的素材有可见变化也会报错。共享 BC3 块保留原始颜色和相邻素材的透明度。需要复核的项目在 `review/compare` 输出原图、上一版、候选图三栏，`atlas-text-review.json` 的 `comparison` 指向对应图片。

### 会员页与成品韩文扫描

卡妮娜会员页有三份需要同步处理的标题素材，包括主标题、同形发光层和商城小广告。称号道具图使用 `sprite_item_03_new_equipment_10_title.npk` 的 Sprite `511`。正文及图标的局部掩膜只移除原字颜色，用周围像素恢复底纹后再排字。分层标题保存渐变、描边与装饰区域配置。新增图或换了底色时，先调掩膜规则，再从打包成品检查残边。

`Update-LocalizationPack.ps1 -ReviewOnly -Discover` 同时生成原图和重打包素材的 OCR 报告。看 `ocr-repacked/activity-ocr.json` 找成品候选，看 `preserved-art.json` 找明确保留原图的项目。艺术字需要复核，OCR 未命中只说明识别器未发现。
