# Arisa Quiz

[简体中文](README.md) · English

Arisa Quiz is an offline quiz app for Windows. Import your own question banks, practice by chapter, and resume a saved session at any time. Your questions and practice history stay on your device.

## Try a practice session

1. Drag the [sample bank](fixtures/五种题型合成样本.quizbank.json) into the window or select **Import bank** and choose the file.
2. Check the questions and answers in the preview, then select **Confirm import**.
3. Choose the chapters to practice, keep the original order or shuffle the questions, then select **Start practice**.

The sample covers five question types — single choice, multiple choice, one or more correct choices, fill in the blank, and short answer. For short answers, use the reference answer and scoring criteria to grade your response.

## Review mistakes

Save individual questions as you go, or open a session in **Archives** and select **Save all mistakes** to collect every question you missed in that session.

Star questions you got right but want to revisit. Your starred questions appear together across sessions.

## Create a question bank

Follow the [question bank format and conversion guide](docs/题库格式规则与外部AI转换.en.md) to format your questions and answers by hand, or give the guide and your source material to an external AI tool. Save only the JSON as a UTF-8 `.quizbank.json` file and check the answers in the import preview.

## Run from source

On Windows x64, install the .NET 10 SDK specified in [global.json](global.json). Run this command from the repository root.

```powershell
dotnet run --project src/QuizApp.Desktop/QuizApp.Desktop.csproj
```
