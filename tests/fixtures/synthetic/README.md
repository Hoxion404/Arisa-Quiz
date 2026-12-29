# 独立验收合成样本

题干、答案、解析、模拟响应和 PNG 均为验收自造。这里不存放真实期末题库。开始 M1 时，在空白测试数据目录先导入 B1，再导入 B2。 [验收矩阵及两轮复验步骤](../../../docs/qa/acceptance-matrix.md)

| 文件 | 使用方式及预期 |
| --- | --- |
| [question-source.json](question-source.json) | 可转换的中间源。2 本、5 章、11 题，另含 J01–J23 预期和两轮计数。Q 和 C 编号是测试用键。 |
| [b1.quizbank.json](b1.quizbank.json) · [b2.quizbank.json](b2.quizbank.json) | M1 直接使用的原生 JSON v1。B1 六题含五题型，B2 五题含无章节题、嵌套章及双空。B1 含两张内嵌图。两本具有稳定且互不重复的 UUID。 |
| [b1-questions.csv](b1-questions.csv) · [b2-questions.csv](b2-questions.csv) · [b2-gb18030.csv](b2-gb18030.csv) | CSV 两份为 UTF-8 BOM，额外 B2 文件测试 GB18030 回退。B1 的媒体路径相对当前目录。B2 Q08 解析内含换行。 |
| [b1-questions.xlsx](b1-questions.xlsx) · [b2-questions.xlsx](b2-questions.xlsx) | Excel 的 Questions 工作表。导入时保留同目录 images 文件夹。表格按技术交接第 5 节列名，以 v1 格式写选项、答案及章节路径。 |
| [invalid-rows.csv](invalid-rows.csv) · [invalid-formula.xlsx](invalid-formula.xlsx) | CSV 第 2 行为合法题，第 3 行无效选项 Z、第 4 行缺图、第 5 行未知题型，另有未知列警告。Excel B2 是公式单元格。 |
| [invalid-answer.quizbank.json](invalid-answer.quizbank.json) · [conflict-b1.quizbank.json](conflict-b1.quizbank.json) | 前者 Q01 缺答案。后者与 B1 库及题 ID 相同，Q01 题干有改动，用于重复导入冲突验证。 |
| [shape-prompt.png](images/shape-prompt.png) · [shape-explanation.png](images/shape-explanation.png) · [shape-replacement.png](images/shape-replacement.png) | 96 × 56 像素。题干图左橙三角、右蓝方形，解析图给右侧方形加黄色边框，替换图是紫色圆。替换图只在 M09 用于修改现题。 |
| [text-sample.txt](text-sample.txt) · [text-sample.docx](text-sample.docx) · [text-sample.pdf](text-sample.pdf) | 三种来源都含两个等价英文题块。PDF 含文字层。第 1 题单选 C，第 2 题多选 A、D。 |
| [text-with-error.txt](text-with-error.txt) · [text-with-blank-page.pdf](text-with-blank-page.pdf) | TXT 第 19 行起追加没有答案的题块。PDF 第二页无文字，用来检查无文字提示。 |
| [manual-conversion.quizbank.json](manual-conversion.quizbank.json) | 对照 `text-sample.txt` 的人工合成原生输出，含父子各一章、原答案 C 和 A+D。直接保存为题库文件，走 R12 预览校验和确认。 |
| `ai-response-*.json` | 原模拟接口样本，作为历史夹具保留；当前首版仅使用上述原生文件。 |

## 中间源到导入格式

| 源键 | 转换结果 |
| --- | --- |
| 库、章、题 key | 可从稳定命名空间生成 UUID。章 parent 映射 parentId，题 chapter 映射 chapterId，根题为 null。按同级顺序生成整数 order。 |
| options、选择题 answer | 将选项二元组转换为 id/text 对象数组，答案映射为 optionIds 数组。选项顺序保留，判题比较 ID 集合。 |
| blanks | 将各个占位符依次替换为双大括号中的空位 ID，原生 answer.blanks 仅保留 id、accepted。 |
| reference、points | 映射为 answer.reference 与 answer.points，得分点保留 ID 和原文。 |
| 两个图片字段 | 原生文件把原始 PNG 做 SHA-256、base64，题目链接 assetId 与 alt。表格样本使用 path 与 alt 相对引用。 |
| expected、sessions | 验收预期及手工会话脚本，转换时仅导入题库数据。 |

本地规则测试可从任意同等规则开始。文本使用一个井号表示章、两个井号表示子章，题块从方括号题型及题号开头，其后是 A–D 选项行、Answer 答案行和 Explanation 解析行。可用下列匹配作为适配参考。应用内规则配置的具体语法以交付说明为准。

    ^(#{1,2}) (.+)$
    ^\[(single|multiple)\] (\d+)\. (.+)$
    ^([A-D])\. (.+)$
    ^Answer: (.+)$
    ^Explanation: (.+)$

## 复现与自检

在样本目录运行 Python 3.10 或更新版本。命令只使用标准库。日常查验优先用只读命令。

    python build_fixtures.py --check

主动再生成样本时使用以下命令。它会写入本目录的生成文件并执行同样检查。

    python build_fixtures.py

2026-12-08 已执行生成和读回。离线自检逐一重算 23 条预期，S1 为 6 已判／3 对／3 错，S2 为 5 已判／3 对／2 错／1 跳过；解析 CSV 两种编码、XLSX 题目工作表、DOCX 段落、PDF 对象／交叉引用／文字流和 TXT，检查原生媒体 SHA-256、PNG CRC 和关键像素。另用 Windows 图像组件解码三张 PNG。待运行交付应用验证导入确认、作答和持久化全链路；Word、Excel、PDF 样本目前验证到文件结构和读回内容，尚无应用导入结果。
