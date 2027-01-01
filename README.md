# Arisa Quiz

[简体中文](README_CN.md) · English

Arisa Quiz is an offline quiz app for Windows. Import your own question banks, practice by chapter, and resume a saved session at any time. Your questions and practice history stay on your device.

## [Download for Windows x64](https://github.com/Hoxion404/Arisa-Quiz/releases/download/v1-rc27/Arisa-Quiz-v1-rc27-win-x64.zip)

RC27 · 70.9 MiB ZIP · [Release notes](https://github.com/Hoxion404/Arisa-Quiz/releases/tag/v1-rc27)

Right-click the ZIP and choose **Extract All**. Open the extracted folder and double-click **`QuizApp.exe`**. Keep the other files in the folder. The .NET desktop runtime is included.

## Try a practice session

1. Drag a `.quizbank.json` file from the `samples` folder into the window or select **Import bank** and choose the file.
2. Check the questions and answers in the preview, then select **Confirm import**.
3. Choose the chapters to practice, keep the original order or shuffle the questions, then select **Start practice**.

The sample covers five question types — single choice, multiple choice, one or more correct choices, fill in the blank, and short answer. For short answers, use the reference answer and scoring criteria to grade your response.

## Recycle bin and import conflicts

In **Question banks → Recycle bin**, you can restore deleted batches, permanently delete individual batches, or empty the catalog recycle bin after reviewing the exact scope and irreversible confirmation.

When importing a `.quizbank.json` file encounters an ID conflict, the import preview distinguishes active bank conflicts from recycle bin conflicts. If the ID only collides unambiguously with a single same-name whole bank in the recycle bin, you can review the exact target and permanently delete that recycle bin entry while continuing the original import in one step. Active or ambiguous conflicts stay protected with **Cancel** and **Save as a new bank**.

## Saved sessions and mistake review

**Archives** supports custom categories, sorting, and an archive trash. Save individual questions as you go, or open a session in **Archives** and select **Save all mistakes** to collect every question you missed in that session.

The **Mistake notebook** organizes mistakes in an explorer-style tree by group, bank, chapter, and subchapter, with one-click mistake practice across folders. After a mistake practice round, you can manually remove correctly answered mistakes with undo support. You can also add questions you answered correctly or skipped during practice or review. Adding a question does not affect your accuracy. Choose original or shuffled order before starting a round. Answer options stay in place, and resuming preserves the question order.

## Create a question bank

Follow the [question bank format and conversion guide](docs/题库格式规则与外部AI转换.en.md) to format your questions and answers by hand, or give the guide and your source material to an external AI tool. Save only the JSON as a UTF-8 `.quizbank.json` file and check the answers in the import preview.

## Run from source

On Windows x64, install the .NET 10 SDK specified in [global.json](global.json). Run this command from the repository root.

```powershell
dotnet run --project src/QuizApp.Desktop/QuizApp.Desktop.csproj
```
