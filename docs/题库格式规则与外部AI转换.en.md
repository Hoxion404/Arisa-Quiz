# Native question bank format and conversion with an external AI

Convert the questions under [SOURCE MATERIAL] to the native question bank JSON below. Preserve the original order, chapters, question types, question text, options, answers, and explanations. Use the specified placeholders for answer blanks. Keep the rest of the wording in its source language as closely as possible. If the source has no explanation, use an empty string. Use only information you can verify from the source.

First output one JSON object that can be saved as a UTF-8 `.quizbank.json` file. Use standard JSON double quotes and escape characters where needed, including `\n` for line breaks inside strings. Omit code fences, JSON comments, and trailing commas.

If anything is missing or ambiguous, put a separate [ITEMS TO VERIFY] list after the JSON. For each issue, give the original question number or location, an excerpt, and what a person needs to confirm. If the question text or answer is missing, answers conflict, or scoring points are unclear, retain a draft only when the available fields can represent the question and set any unconfirmed `answer` to `null`. If required fields such as the question text or type cannot be determined, keep the original question block in the verification list and add it to the JSON after confirmation. A missing answer blocks confirmation in the app's preview. Do not guess answers, add explanations that are absent from the source, add the sample question to the bank, or put the verification list in the JSON file.

## Native JSON fields

The top-level object includes `format` (always `"local-quiz-bank"`), `schemaVersion` (always the number `1`), `bank`, `chapters`, `questions`, and `assets`. The last three are always arrays. Use `[]` when they have no items.

| Object | Fields |
| --- | --- |
| `bank` | `id` and `title`. Optionally use `groupTitle` for the original group. |
| `chapters[]` | `id`, `parentId` (`null` for a top-level chapter, otherwise the parent chapter ID), `title`, and `order`. |
| `questions[]` | `id`, `revisionId`, `chapterId` (`null` at the bank root, otherwise the containing chapter ID), `order`, `type`, `stem`, `options`, `answer`, and `explanation`. |
| Question media | Optional `stemMedia` and `explanationMedia`. Each entry has the form `{"assetId":"asset hash","alt":"image description"}` and references an actual asset. |
| `assets[]` | Each item contains `id` (the lowercase hexadecimal SHA-256 of the original image bytes), `mimeType` (`image/png` or `image/jpeg`), and `dataBase64`. |

Generate distinct hyphenated UUIDs for the bank, every chapter, every question, and every question revision. Use the matching IDs in chapter references and keep the chapter tree free of cycles. Start sibling `order` at 0 and preserve the original sequence. Embed images only if you can obtain reliable original bytes and compute the hash. For a missing image, put `[Image pending]` at its original position in the question text or explanation and list the position under [ITEMS TO VERIFY].

## Five question types

| `type` | `options` | `answer` examples and rules |
| --- | --- | --- |
| Single choice `single` | At least two options in source order, for example `[{"id":"A","text":"original option text"},{"id":"B","text":"original option text"}]`. | `{"optionIds":["B"]}`, exactly one option. |
| Multiple choice `multiple` | Same structure as single choice. | `{"optionIds":["A","C"]}`, at least two options. |
| Variable choice `indefinite` | Same structure as single choice. | `{"optionIds":["B"]}` or `{"optionIds":["B","D"]}`, at least one option. |
| Fill in the blank `fill` | `[]`. Mark blanks in `stem` with `{{b1}}`, `{{b2}}`, and so on. | `{"blanks":[{"id":"b1","accepted":["Earth","The Earth"]}]}`. Match the IDs and order in the question text. Put equivalent answers accepted by the source into the same blank's `accepted` array. Each blank needs at least one accepted answer. |
| Short answer `short` | `[]`. | `{"reference":"original reference answer","points":[{"id":"p1","text":"original scoring point"}]}`. Preserve the full reference answer and its scoring points for self-assessment. |

Option, blank, and scoring-point IDs are case-sensitive and unique within their own list for each question. Every value in `optionIds` must be the ID of an originally correct option. Do not list the same ID twice.

## Minimal valid question bank example

This fictional example contains one chapter and one question. Use the source content and new IDs in your actual output.

```json
{
  "format": "local-quiz-bank",
  "schemaVersion": 1,
  "bank": {"id":"0671247c-c065-4ad1-b275-efec0e190cad","title":"Sample bank"},
  "chapters": [{"id":"abc9a651-133e-4c10-9adc-3202f9a73691","parentId":null,"title":"Basic practice","order":0}],
  "questions": [
    {
      "id": "f1fc9c44-d5a0-419f-9aeb-e70332482a18",
      "revisionId": "7ef88e1f-bbff-4efa-b7a8-7857a2ad7bc3",
      "chapterId": "abc9a651-133e-4c10-9adc-3202f9a73691",
      "order": 0,
      "type": "single",
      "stem": "What is 2 plus 1?",
      "options": [{"id":"A","text":"2"},{"id":"B","text":"3"}],
      "answer": {"optionIds":["B"]},
      "explanation": "Counting one step after 2 gives 3."
    }
  ],
  "assets": []
}
```

[SOURCE MATERIAL]
(Paste the original questions, answers, and explanations here, or attach the original file to this prompt.)
