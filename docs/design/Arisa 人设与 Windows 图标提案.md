# Arisa · 离线题库美术提案 01

Arisa 是帮人整理题卡的同桌。她记得书签插在哪里，让做题的人按自己的节奏继续。淡金齐下颌短发，一侧别在耳后，露出钴蓝勾形发夹。蓝灰眼、象牙白衬衫、墨蓝针织开衫，胸袋露一截索引签。平时双手拢着题卡夹，练习结束才合上夹子、抬眼微笑。答错时不弹出表情。发夹在两张图里都戴在角色左侧，换朝向时单独调整构图。

## 出场位置

以下尺寸均为 WPF 逻辑单位（DIP）。已查现有界面源码，窗口默认 1240 × 820，最小 920 × 640。左栏宽 236，七个导航入口在中间滚动，「本地模式」卡固定在底部。设计沿用这两块区域的分工。

| 场景 | 位置与行为 |
|---|---|
| 开始刷题，尚未进入题目 | 在开始页标题右侧留 96 × 96 的独立格，胸像视线朝左，指向题库选择。窗口宽度低于 1080 或文字放大后标题需要换行时收掉插图，保留原有按钮顺序。|
| 存档、题库管理、错题本、收藏集、统计、设置 | 仅在侧栏「本地模式」标题旁放 24 × 24 头像，说明文字独占下一行。头像不获取焦点，也不触发操作。|
| 正在作答、核对答案、阅读解析 | 收起角色和动效，侧栏维持原有文字；题目、选项和解析使用现有内容宽度。|
| 完成本组并显示结果时 | 成绩文字右侧可放 64 × 64 合上卡夹的头像。空间紧张时先保留成绩与复习入口。首次显示结果时，在卡夹右上方 20 × 16 区域亮起两枚 3 DIP 的菱形纸屑，向上移动 4 DIP，220 毫秒淡出。回看结果保持静态。|

**日夜配色。** 日间白色卡面使用墨蓝外轮廓、淡金发色和 #2369C8 发夹。夜间卡面沿用 #18283B，头发阴影调成蜂蜜灰，衬衫压成雾蓝白，发夹改为 #68A8FF。夜间只在发际与深色衣肩交界处补一段冷灰轮廓。纸屑各一枚金色和主题蓝；夜间降低亮度。开启减少动态效果时直接显示静态终态。切主题直接换色，同页不重播。

## Windows 图标与素材

图标以一张折角淡金题卡为主体，叠在墨蓝底上，用发夹形的蓝勾连接角色与「刷题」。16、20、24 px 单独按像素网格画题卡与勾，省去折线和五官；16 px 让勾至少 2 px 粗、四周至少空 1 px。32、48 px 起加入一个折角。64、128、256 px 保留纸张前后层次。各档合为一个多分辨率 ICO。交付前在 Windows 浅深任务栏及资源管理器按实际大小查看，保证金卡与蓝勾分明。

| 计划素材 | 规格与用处 |
|---|---|
| 两张分层半身母稿 | 持卡、合卡各一张，1024 × 1024，保留完整发顶及双手。头发、发夹、脸、衣服和卡夹分别可调色。|
| 首页与结果插画 | 每姿势各导出日夜两版透明 PNG；首页 192 × 192、结果 128 × 128，对应 2 倍显示资源。|
| 侧栏头像 | 单独重裁眼睛和发夹，导出日夜两张 48 × 48 透明 PNG，按 24 DIP 显示。|
| 应用图标及动效 | 一份可编辑图标母稿、一份八档 ICO；两枚纸屑使用 WPF 系统图形，离线绘制。|

## 本次实际提交的 ChatGPT 生图提示词

Create a landscape editorial character concept sheet for Arisa, an original young woman who keeps an offline quiz library. A pale golden chin-length bob tucked behind one ear, one cobalt checkmark hairpin, slate-blue eyes, ivory shirt and ink-blue cardigan with a page-tab pocket. Calm, observant, warm. Left: generous waist-up three-quarter portrait, holding a small closed index-card folio, looking left. Middle: the same pose and face in subdued blue-black evening lighting, honey-blonde hair still recognizable. Right: one crisp Windows app icon study, a single folded pale-gold index card on an ink-blue tile with a bold blue checkmark echoing the hairpin. Modern hand-drawn anime editorial illustration, restrained cel shading, clear silhouette and generous breathing room. No lettering, captions, logos, glitter or watermark.

本次尝试返回 OpenAI 图像服务尚未连接，未生成预览。此稿为设计规格，尚未在运行中的窗口或 Windows 任务栏验证。
