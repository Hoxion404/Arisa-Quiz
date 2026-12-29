# 题库格式规则与外部 AI 转换

请把【待整理原文】中的题目转成下面的原生题库 JSON。保留原题顺序、章节、题型、题干、选项、原答案和解析。答题空格改用指定占位符，其他原文尽量逐字保留。原文无解析时填空字符串。整理时只使用原文能确认的信息。

先输出一个可保存为 UTF-8 `.quizbank.json` 的 JSON 对象。对象内使用标准 JSON 双引号和必要的转义，正文换行用 `\n`。省去代码围栏、JSON 注释和尾逗号。

遇到缺失或有歧义的题目，在 JSON 之后另列【待核对清单】，逐条给出原题号或原文位置、原文片段和需要人工确认的内容。题干或答案缺失、答案冲突、得分点不明的题，只在已有字段足以表示题目时保留草稿，并将无法确认的答案写为 `null`。题干、题型等必填内容无法确认时，在清单中保留原题块，待核实后再加入 JSON。缺答会在应用预览中阻止确认。不要猜答案、补写解析、把示例题加入题库或把清单附在 JSON 文件中。

## 原生 JSON 字段

顶层包含 `format`（固定为 `"local-quiz-bank"`）、`schemaVersion`（固定为数字 `1`）、`bank`、`chapters`、`questions`、`assets`。后三项始终为数组，无内容时写 `[]`。

| 对象 | 字段与含义 |
| --- | --- |
| `bank` | `id`、`title`。可用 `groupTitle` 记录原分组。 |
| `chapters[]` | `id`、`parentId`（顶层章节为 `null`，子章填父章节 ID）、`title`、`order`。 |
| `questions[]` | `id`、`revisionId`、`chapterId`（题库根为 `null`，章内题填所属章节 ID）、`order`、`type`、`stem`、`options`、`answer`、`explanation`。 |
| 题目媒体 | 可选 `stemMedia` 和 `explanationMedia`。每项形如 `{"assetId":"资源哈希","alt":"图片说明"}`，指向 `assets` 中的实际资源。 |
| `assets[]` | 每项含 `id`（原图片字节的 SHA-256 小写十六进制）、`mimeType`（`image/png` 或 `image/jpeg`）、`dataBase64`。 |

为题库、章节、题目和题目版本各生成不同的带连字符 UUID。用对应 ID 建立章节引用，使章节树无循环。同级的 `order` 从 0 开始，保持原顺序。仅在能取得可靠原图字节并计算哈希时内嵌图片。缺图时在题干或解析原位置留 `[图片待补]`，把位置记入待核对清单。

## 五种题型

| `type` | `options` | `answer` 示例与规则 |
| --- | --- | --- |
| 单选 `single` | 按原顺序列出至少两项，形如 `[{"id":"A","text":"选项原文"},{"id":"B","text":"选项原文"}]`。 | `{"optionIds":["B"]}`，恰好一项。 |
| 多选 `multiple` | 同单选。 | `{"optionIds":["A","C"]}`，至少两项。 |
| 不定项 `indefinite` | 同单选。 | `{"optionIds":["B"]}` 或 `{"optionIds":["B","D"]}`，至少一项。 |
| 填空 `fill` | `[]`。题干用 `{{b1}}`、`{{b2}}` 依次标记空位。 | `{"blanks":[{"id":"b1","accepted":["地球","Earth"]}]}`。ID 和顺序与题干一致，把原文认可的同义答案放在同一个空位的 `accepted`，每空至少有一个答案。 |
| 简答 `short` | `[]`。 | `{"reference":"原参考答案","points":[{"id":"p1","text":"原得分点"}]}`。保留参考答案全文和原有得分点，供练习时自评。 |

每题的选项、空位及得分点 ID 在各自列表内唯一并区分大小写。每个 `optionIds` 值都要对应原正确选项的 ID，数组内不要重复。

## 最小有效的题库示例

下面是带一章一题的合成样例，用于说明结构。实际输出使用原文内容和新 ID。

```json
{
  "format": "local-quiz-bank",
  "schemaVersion": 1,
  "bank": {"id":"0671247c-c065-4ad1-b275-efec0e190cad","title":"示例题库"},
  "chapters": [{"id":"abc9a651-133e-4c10-9adc-3202f9a73691","parentId":null,"title":"基础练习","order":0}],
  "questions": [
    {
      "id": "f1fc9c44-d5a0-419f-9aeb-e70332482a18",
      "revisionId": "7ef88e1f-bbff-4efa-b7a8-7857a2ad7bc3",
      "chapterId": "abc9a651-133e-4c10-9adc-3202f9a73691",
      "order": 0,
      "type": "single",
      "stem": "2 加 1 等于多少？",
      "options": [{"id":"A","text":"2"},{"id":"B","text":"3"}],
      "answer": {"optionIds":["B"]},
      "explanation": "从 2 向后数一个数得到 3。"
    }
  ],
  "assets": []
}
```

【待整理原文】
（在这里粘贴原题、原答案和解析，或随这段提示词附上原文件。）
