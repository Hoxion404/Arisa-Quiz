# Desktop implementation and verification record

Date: 2026-12-08

## Build

Command from the project root:

```powershell
.\.tools\dotnet\dotnet.exe build src\QuizApp.Desktop\QuizApp.Desktop.csproj --no-restore
```

Result: succeeded with 0 warnings and 0 errors. `QuizApp.Desktop` references the checked-in `QuizApp.Contracts` and `QuizApp.Core` projects.

## UI walkthrough

Ran the WPF executable with an isolated data root:

```text
--data-dir <project>\tmp\walkthrough-data
```

Observed in the app:

- The seven sidebar entries appear in the requested order.
- The native file picker opened for `.quizbank.json`.
- `fixtures/五种题型合成样本.quizbank.json` preview showed two chapters, five questions, one asset, and all five question types.
- Cancel returned to the library page. The same source was reopened and confirmed; the app reported five imported questions.
- A sequential session submitted single choice, multiple choice, indefinite choice, two blanks and a short answer. The first four returned correct feedback; the short answer entered pending self-review, then recorded one selected point and an incorrect self-review.
- Single-question wrong-book insertion appeared in the wrong-book list with its answer snapshot.
- The session archive showed 5/5 graded, 4 correct, 1 wrong, 0 skipped and 0 pending self-review.
- Favoriting the short-answer item changed its control to starred and the item appeared in Favorites.
- Statistics displayed the session counts. The day-to-night theme toggle updated the window and completed the settings service call.

The isolated database and one session file remain under `tmp/walkthrough-data` as local evidence. The window was closed after this walkthrough. The desktop surface returned to Explorer, so no further screen actions were performed.

## Remaining integration and verification

- Repeat the walkthrough with both `tests/fixtures/synthetic/b1.quizbank.json` and `b2.quizbank.json`; verify cancel/confirm, parent-child chapter filtering, root questions, resumed sessions after restart, and cross-session favorites.
- Verify theme persistence after reopening the process.
- The current Contracts expose prompt asset bytes through `PromptView.Assets`; the practice and feedback image path still needs a GUI check with B1 Q01.
- The current `ILibraryService` only saves existing questions. It has no create-bank, create-question, or chapter-tree mutation API. The UI implements editing an existing question and leaves those creation/conversion entries explicitly unavailable.
- Detailed stats filters and repeated-session star state still need GUI review.

## Follow-up walkthrough (2026-12-08)

- Imported `b2.quizbank.json` through the native file chooser and confirmed the import. Preview showed 3 chapters, 5 questions, 0 assets; the app reported 5 imported questions.
- On the start page, switching the bank from `灯塔值守演练` to `雾港通信演练` refreshed the chapter choices from the B1 tree to B2's `消息登记`, `消息登记 / 登记复核`, and `交接实务`.
- Started a B1 session restricted to `值守记录` and `不定项`; the resulting session contained the expected one question. Selected D+B (`风速` and `浪高`) for Q06 and submitted; the app recorded a correct answer and showed the reference answer and explanation.
- A night-theme screenshot revealed the sidebar buttons kept the old foreground after dynamic resource replacement. `ApplyTheme` now rebinds their foreground and selected/unselected colors; the Release build below includes this fix. A fresh process reopened with the persisted night theme and its start page displayed.
- Full-window screenshots are saved under `docs/qa/evidence/ui-development/`: `day-start.png`, `day-feedback.png`, and `night-start.png`.

The follow-up did not complete the draft-after-navigation/close/reopen sequence, repeated wrong-book aggregation, cross-session favorite cancellation, Q01 image rendering, or old-session snapshot comparison after editing Q01. Those remain for independent RC verification. The task handoff's request for prompt and explanation image display is therefore not marked verified by this walkthrough.

Final Release build after the sidebar theme fix:

```powershell
.\.tools\dotnet\dotnet.exe build src\QuizApp.Desktop\QuizApp.Desktop.csproj -c Release -r win-x64 --self-contained true
```

Result: succeeded with 0 warnings and 0 errors. The rebuilt `QuizApp.exe` was reopened against the same isolated data directory.

## Wiring

`MainWindow` opens `QuizApplication.Open(dataRoot)` and uses the returned `QuizServices` for library listing/editing, import stage/commit/cancel, export, session creation/list/open/update, wrong-book operations, favorites, statistics and settings. The default data root is `%LOCALAPPDATA%\LocalQuizApp`; `--data-dir <directory>` overrides it for isolated runs.

Release x64 self-contained project build also succeeded:

```powershell
.\.tools\dotnet\dotnet.exe build src\QuizApp.Desktop\QuizApp.Desktop.csproj -c Release -r win-x64 --self-contained true
```

Result: succeeded with 0 warnings and 0 errors. This verifies the self-contained Release project output, not a published ZIP.

## RC2 Desktop follow-up (2026-12-08)

The Desktop-only changes add ended-session favorite and single-question wrong-book actions, use the persisted `PracticeItemView.State` for read-only status labels, serialize practice transitions and close-time draft flushing, retain the selected source page through practice/theme changes, restore keyboard focus after page rebuilds, wrap long feedback and archive text, and dispose decoded image streams after `BitmapCacheOption.OnLoad` completes. Corrupt-session cards now stack their details and wrap long paths at the minimum window size.

The topic-conversion placeholder now opens a dedicated guide under “题库管理”. The build embeds `docs/题库格式规则与外部AI转换.md` as a read-only resource; the guide presents the four manual steps, an accessible copy button/status, the existing import entry, and a return button. The guide's accessibility tree displayed the prompt through its final “【待整理原文】” section.

Final build command:

```powershell
.\.tools\dotnet\dotnet.exe build src\QuizApp.Desktop\QuizApp.Desktop.csproj -c Release -r win-x64 --self-contained true
```

Result: succeeded with 0 warnings and 0 errors.

Interactive checks were limited by the background desktop surface. The app was opened with `--data-dir <task workspace>\rc2-isolated-data`; the app window became minimized. Background UIA refused the import-button click before it ran, and the background frame operation refused to restore a minimized window. No foreground action was used. Therefore the native file picker, preview, confirmation, minimum-size layout, and rapid-click/close stress sequence are not marked as runtime-verified. The pre-existing system clipboard exposed bitmap formats, so the copy button was not invoked to avoid overwriting it; copy success/failure remains unverified. No real questions or external AI were used, and no fixture was imported.

The prior RC1 package and development screenshots were left untouched. This records a Desktop Release build, not a release package or independent acceptance.

### Manual-conversion fixture follow-up (2026-12-08)

- Read the synthetic `text-sample.txt` and parsed `manual-conversion.quizbank.json`: both contain two questions in two chapters, with answer IDs C and A+D.
- Rechecked the second isolated QuizApp process through background window inventory and UIA. It has one minimized top-level window; its UIA tree shows the conversion guide and import entry, with no native picker in the observed window. I did not restore or activate it because that could move foreground focus. This follow-up did not select or confirm the fixture, so R12 native preview and import confirmation remain unverified.
- The background close action was also refused because the window is minimized; window inventory still shows the isolated PID minimized and off-screen. No foreground restore or forced termination was used.
