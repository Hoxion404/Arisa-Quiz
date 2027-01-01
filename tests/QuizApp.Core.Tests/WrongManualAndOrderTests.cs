using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;
using static WrongFixture;
using static QuizApp.Contracts.WrongCleanupAction;

namespace QuizApp.Core.Tests;

public sealed class WrongManualAndOrderTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("wm-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private static string Sql(string file, string query)
    {
        using var db = new SqliteConnection($"Data Source={file};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = query;
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static async Task<string> ImportBankAsync(QuizServices app, BankDocument document)
    {
        var path = Path.Combine(app.DataRoot, document.Bank.Id + ".quizbank.json");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        File.WriteAllText(path, JsonSerializer.Serialize(document, json));
        var staged = await app.Import.StageAsync([new(path)], new());
        Assert.True(staged.IsSuccess, staged.Error?.Message);
        var commit = await app.Import.CommitAsync(staged.Data!.StageId, staged.Data.Revision, new(ImportMode.Create));
        Assert.True(commit.IsSuccess, commit.Error?.Message);
        return commit.Data!.BankId;
    }

    private static BankDocument CreateRichBank(string title, string prefix, string? group = null)
    {
        var bank = new BankDto(Id(), title, group);
        var c1 = Id();
        var c1a = Id();
        var c2 = Id();
        ChapterDto[] chapters =
        [
            new(c1, null, "第一章", 0),
            new(c1a, c1, "第一节", 0),
            new(c2, null, "第二章", 1)
        ];
        var options = new OptionDto[] { new("A", "选项A"), new("B", "选项B"), new("C", "选项C"), new("D", "选项D") };
        QuestionDto[] questions =
        [
            new(Id(), Id(), null, 0, QuestionType.Single, prefix + "直属单选", options, new(["B"]), "解析0"),
            new(Id(), Id(), c1, 0, QuestionType.Multiple, prefix + "章1多选", options, new(["A", "B"]), "解析1"),
            new(Id(), Id(), c1a, 0, QuestionType.Indefinite, prefix + "章1节1不定项", options, new(["C"]), "解析2"),
            new(Id(), Id(), c2, 0, QuestionType.Fill, prefix + "章2填空 {{b1}}", [], new(Blanks: [new("b1", ["12"])]), "解析3"),
            new(Id(), Id(), c2, 1, QuestionType.Short, prefix + "章2简答", [], new(Reference: "参考答案", Points: [new("p1", "要点1")]), "解析4")
        ];
        return new("local-quiz-bank", 1, bank, chapters, questions, []);
    }

    private static async Task<SessionView> Step(QuizServices app, SessionView row, int index, PracticeAction action,
        AnswerInput? input = null, Verdict? verdict = null)
    {
        var update = await app.Practice.UpdateAsync(new(row.SessionId, Id(), row.Version, index, action, input, Verdict: verdict));
        Assert.True(update.IsSuccess, update.Error?.Message);
        return update.Data!.Session;
    }

    [Fact]
    public async Task ManualAddSupportsCorrectAndUntestedQuestionsWithoutTouchingStatsHistoryFavoritesOrMistakeCount()
    {
        string bankId;
        SessionView round;
        string[] qIds;
        byte[] archiveHashBefore;
        string statsBefore;
        string statsReportBefore;
        string favoritesBefore;
        string wrongDetailsBefore;

        using (var app = QuizApplication.Open(root))
        {
            var doc = CreateRichBank("基础题库", "甲-", "复习组");
            bankId = await ImportBankAsync(app, doc);
            qIds = doc.Questions.Select(q => q.Id).ToArray();

            round = (await app.Practice.StartAsync(new(Id(), bankId, new(SelectionScope.All), Order: OrderMode.Sequential))).Data!;
            // 0: Single -> answer CORRECT
            round = await Step(app, round, 0, PracticeAction.Submit, new(["B"]));
            // 1: Multiple -> SKIP
            round = await Step(app, round, 1, PracticeAction.Skip);
            // 2: Indefinite -> leave UNANSWERED
            // 3: Fill -> leave UNANSWERED, add after finish (in review)
            // 4: Short -> PENDING self review
            round = await Step(app, round, 4, PracticeAction.Submit, new(Text: "要点1"));

            // Add a favorite on qIds[0] to verify favorites are never altered
            Assert.True((await app.Records.SetFavoriteAsync(qIds[0], true, new(FavoriteSourceKind.Session, round.SessionId))).IsSuccess);

            archiveHashBefore = SHA256.HashData(File.ReadAllBytes(round.FilePath));
            statsBefore = JsonSerializer.Serialize((await app.Records.GetStatsAsync(new())).Data);
            statsReportBefore = JsonSerializer.Serialize((await app.Records.GetStatsReportAsync()).Data);
            favoritesBefore = JsonSerializer.Serialize((await app.Records.ListFavoritesAsync(new(100))).Data);
            wrongDetailsBefore = Sql(Path.Combine(root, "catalog.sqlite"), "SELECT COALESCE(group_concat(body),'') FROM wrong_details");

            // Manual add during in-progress practice: correct (0), skipped (1), unanswered (2), pending self-review (4)
            foreach (var idx in new[] { 0, 1, 2, 4 })
            {
                var added = await app.Records.AddManualWrongAsync(round.SessionId, qIds[idx]);
                Assert.True(added.IsSuccess, added.Error?.Message);
                Assert.Equal(new WrongAddResult(1, 0), added.Data);
            }
            // Repeated manual add is idempotent
            var dup = await app.Records.AddManualWrongAsync(round.SessionId, qIds[0]);
            Assert.True(dup.IsSuccess);
            Assert.Equal(new WrongAddResult(0, 0), dup.Data);

            // Stats, archive file, favorites, and real wrong_details must remain 100% untouched
            Assert.Equal(archiveHashBefore, SHA256.HashData(File.ReadAllBytes(round.FilePath)));
            Assert.Equal(statsBefore, JsonSerializer.Serialize((await app.Records.GetStatsAsync(new())).Data));
            Assert.Equal(statsReportBefore, JsonSerializer.Serialize((await app.Records.GetStatsReportAsync()).Data));
            Assert.Equal(favoritesBefore, JsonSerializer.Serialize((await app.Records.ListFavoritesAsync(new(100))).Data));
            Assert.Equal(wrongDetailsBefore, Sql(Path.Combine(root, "catalog.sqlite"), "SELECT COALESCE(group_concat(body),'') FROM wrong_details"));

            // Finish and also manually add qIds[3] during review/history
            round = await Step(app, round, 4, PracticeAction.Finish);
            var reviewHashBefore = SHA256.HashData(File.ReadAllBytes(round.FilePath));
            var reviewAdd = await app.Records.AddManualWrongAsync(round.SessionId, qIds[3]);
            Assert.True(reviewAdd.IsSuccess, reviewAdd.Error?.Message);
            Assert.Equal(new WrongAddResult(1, 0), reviewAdd.Data);
            Assert.Equal(reviewHashBefore, SHA256.HashData(File.ReadAllBytes(round.FilePath)));
        }

        // Restart persistence verification
        using var restarted = QuizApplication.Open(root);
        var active = (await restarted.Records.GetActiveWrongQuestionIdsAsync()).Data!;
        Assert.Equal(5, active.Count);
        Assert.All(qIds, id => Assert.Contains(id, active));

        var book = (await restarted.Practice.GetWrongBookAsync()).Data!;
        Assert.Equal(5, book.Questions.Count);
        Assert.All(book.Questions, q =>
        {
            Assert.Equal(0, q.MistakeCount);
            Assert.True(q.IsManuallyAdded);
        });
        // Real wrong_details table still empty (no fabricated mistakes)
        Assert.Empty((await restarted.Records.ListWrongAsync(new(100))).Data!.Items);
        // Correct question keeps IsCorrect=true snapshot; unanswered/skipped keeps IsCorrect=null
        var correctEntry = book.Questions.Single(q => q.Key.QuestionId == qIds[0]);
        Assert.True(correctEntry.Attempts[0].IsCorrect);
        var unansweredEntry = book.Questions.Single(q => q.Key.QuestionId == qIds[2]);
        Assert.Null(unansweredEntry.Attempts[0].IsCorrect);
    }

    [Fact]
    public async Task DeduplicatesAcrossRepeatedManualAddsAndSubsequentActualMistakes()
    {
        using var app = QuizApplication.Open(root);
        var doc = CreateRichBank("数学", "M-", "组A");
        var bankId = await ImportBankAsync(app, doc);
        var q0 = doc.Questions[0].Id;
        var q1 = doc.Questions[1].Id;

        // Round 1: answer q0 correctly & manually add; answer q1 wrong & save mistake
        var r1 = (await app.Practice.StartAsync(new(Id(), bankId, new(SelectionScope.All), Order: OrderMode.Sequential))).Data!;
        r1 = await Step(app, r1, 0, PracticeAction.Submit, new(["B"]));
        r1 = await Step(app, r1, 1, PracticeAction.Submit, new(["A"])); // wrong (correct is A,B)
        Assert.Equal(new WrongAddResult(1, 0), (await app.Records.AddManualWrongAsync(r1.SessionId, q0)).Data);
        Assert.Equal(new WrongAddResult(1, 1), (await app.Records.AddWrongAsync(r1.SessionId, [q1])).Data);

        // Manually adding q1 (already in notebook via actual mistake) is a no-op
        Assert.Equal(new WrongAddResult(0, 0), (await app.Records.AddManualWrongAsync(r1.SessionId, q1)).Data);

        // Round 2: actually answer q0 WRONG, and answer q1 CORRECT then try manual add
        var r2 = (await app.Practice.StartAsync(new(Id(), bankId, new(SelectionScope.All), Order: OrderMode.Sequential))).Data!;
        r2 = await Step(app, r2, 0, PracticeAction.Submit, new(["A"])); // wrong
        r2 = await Step(app, r2, 1, PracticeAction.Submit, new(["A", "B"])); // correct

        // Batch add mistakes for r2: q0 already active via manual entry, so NewQuestions=0, NewDetails=1
        Assert.Equal(new WrongAddResult(0, 1), (await app.Records.AddWrongAsync(r2.SessionId)).Data);
        // Manual add on already-active q1 in r2: no-op
        Assert.Equal(new WrongAddResult(0, 0), (await app.Records.AddManualWrongAsync(r2.SessionId, q1)).Data);

        var book = (await app.Practice.GetWrongBookAsync()).Data!;
        Assert.Equal(2, book.Questions.Count);
        var entry0 = book.Questions.Single(x => x.Key.QuestionId == q0);
        Assert.Equal(1, entry0.MistakeCount); // 1 real mistake, NOT 2
        Assert.True(entry0.IsManuallyAdded);
        var entry1 = book.Questions.Single(x => x.Key.QuestionId == q1);
        Assert.Equal(1, entry1.MistakeCount);
        Assert.False(entry1.IsManuallyAdded);

        // Round 3: manually add q2 while unanswered, then answer q2 WRONG in the SAME round and save mistakes
        var q2 = doc.Questions[2].Id;
        var r3 = (await app.Practice.StartAsync(new(Id(), bankId, new(SelectionScope.All), Order: OrderMode.Sequential))).Data!;
        Assert.Equal(new WrongAddResult(1, 0), (await app.Records.AddManualWrongAsync(r3.SessionId, q2)).Data);
        r3 = await Step(app, r3, 2, PracticeAction.Submit, new(["A"])); // wrong (correct is C)
        Assert.Equal(new WrongAddResult(0, 1), (await app.Records.AddWrongAsync(r3.SessionId)).Data);

        var bookAfterSameRound = (await app.Practice.GetWrongBookAsync()).Data!;
        Assert.Equal(3, bookAfterSameRound.Questions.Count);
        var entry2 = bookAfterSameRound.Questions.Single(x => x.Key.QuestionId == q2);
        Assert.Equal(1, entry2.MistakeCount);
    }

    [Fact]
    public async Task ManualEntriesSupportTreeFilteringCrossBankPracticeCleanupUndoReentryAndRecycle()
    {
        SessionView reviewRound;
        string manualQId;
        string bankAId;

        using (var app = QuizApplication.Open(root))
        {
            var docA = CreateRichBank("数学", "A-", "理科");
            var docB = CreateRichBank("语文", "B-", "文科");
            bankAId = await ImportBankAsync(app, docA);
            var bankBId = await ImportBankAsync(app, docB);
            manualQId = docA.Questions[0].Id;

            // Manually add 2 questions from A (unanswered & correct)
            var sA = (await app.Practice.StartAsync(new(Id(), bankAId, new(SelectionScope.All)))).Data!;
            sA = await Step(app, sA, 0, PracticeAction.Submit, new(["B"]));
            Assert.True((await app.Records.AddManualWrongAsync(sA.SessionId, docA.Questions[0].Id)).IsSuccess);
            Assert.True((await app.Records.AddManualWrongAsync(sA.SessionId, docA.Questions[2].Id)).IsSuccess);

            // Real mistake in B
            var sB = (await app.Practice.StartAsync(new(Id(), bankBId, new(SelectionScope.All)))).Data!;
            sB = await Step(app, sB, 0, PracticeAction.Submit, new(["A"]));
            Assert.True((await app.Records.AddWrongAsync(sB.SessionId)).IsSuccess);

            var book = (await app.Practice.GetWrongBookAsync()).Data!;
            Assert.Equal(3, book.Root.Questions.Count);
            Assert.Equal(2, book.Root.Children.Count); // 理科, 文科
            var groupA = book.Root.Children.Single(g => g.Title == "理科");
            Assert.Equal(2, groupA.Questions.Count);
            var bankNodeA = groupA.Children.Single();
            Assert.Equal(bankAId, bankNodeA.Id);
            Assert.Contains(bankNodeA.Children, c => c.Kind == WrongFolderKind.Direct && c.Questions.Count == 1);
            Assert.Contains(bankNodeA.Children, c => c.Kind == WrongFolderKind.Chapter && c.Title == "第一章" && c.Questions.Count == 1);

            // Cross-bank wrong practice with both manual and real mistakes
            var selectedKeys = book.Questions.Select(q => q.Key).ToArray();
            reviewRound = (await app.Practice.StartWrongAsync(Id(), selectedKeys, "跨库专练", OrderMode.Sequential)).Data!;
            Assert.Equal(3, reviewRound.Total);
            // Answer index 0 (manualQId) correctly, answer index 2 (bankB mistake) correctly
            reviewRound = await Step(app, reviewRound, 0, PracticeAction.Submit, new(["B"]));
            reviewRound = await Step(app, reviewRound, 2, PracticeAction.Submit, new(["B"]));
            reviewRound = await Step(app, reviewRound, 2, PracticeAction.Finish);

            Assert.Equal(new WrongCleanup(2, 0, 0), (await app.Practice.CleanupWrongAsync(reviewRound.SessionId, Preview)).Data);
            Assert.Equal(new WrongCleanup(0, 2, 2), (await app.Practice.CleanupWrongAsync(reviewRound.SessionId, Remove)).Data);

            var afterRemove = (await app.Practice.GetWrongBookAsync()).Data!;
            Assert.Single(afterRemove.Questions);
            Assert.DoesNotContain(manualQId, (await app.Records.GetActiveWrongQuestionIdsAsync()).Data!);

            // Re-add manualQId from original session after removal -> succeeds and old reviewRound cannot remove it
            Assert.Equal(new WrongAddResult(1, 0), (await app.Records.AddManualWrongAsync(sA.SessionId, manualQId)).Data);
            Assert.Equal(2, (await app.Practice.GetWrongBookAsync()).Data!.Questions.Count);
            Assert.Equal(0, (await app.Practice.CleanupWrongAsync(reviewRound.SessionId, Remove)).Data!.Changed);
        }

        // Restart: undo previous removal restores bankB mistake too, and manualQId stays deduplicated (total 3)
        using var restarted = QuizApplication.Open(root);
        Assert.Equal(2, (await restarted.Practice.CleanupWrongAsync(reviewRound.SessionId, Undo)).Data!.Changed);
        var restored = (await restarted.Practice.GetWrongBookAsync()).Data!;
        Assert.Equal(3, restored.Questions.Count);
        Assert.Equal(0, restored.Questions.Single(q => q.Key.QuestionId == manualQId).MistakeCount);

        // Move bankA into recycle bin -> manual entries remain available under LostBank, and restore back cleanly
        var editor = restarted.FirstRelease!.Catalog;
        var rev = (await editor.GetCatalogAsync()).Data!.Revision;
        var delSel = new DeleteSelection(rev, [new(new(CatalogKind.Bank, bankAId))]);
        var preview = (await editor.PreviewDeleteAsync(delSel)).Data!;
        var deleted = (await editor.DeleteAsync(new(new(Id(), rev), delSel, preview.PreviewToken))).Data!;
        var lostBook = (await restarted.Practice.GetWrongBookAsync()).Data!;
        Assert.Contains(lostBook.Root.Children, c => c.Kind == WrongFolderKind.LostBank && c.Id == bankAId && c.Questions.Count == 2);
        Assert.True((await editor.RestoreAsync(new(new(Id(), (await editor.GetCatalogAsync()).Data!.Revision), deleted.BatchId))).IsSuccess);
        Assert.Contains((await restarted.Practice.GetWrongBookAsync()).Data!.Root.Children, c => c.Kind == WrongFolderKind.Group && c.Title == "理科");
    }

    [Fact]
    public async Task PreservesMockExamRulesBeforeSubmissionAndAllowsManualAddDuringReview()
    {
        using var app = QuizApplication.Open(root);
        var doc = CreateRichBank("模拟考库", "E-");
        var bankId = await ImportBankAsync(app, doc);

        var exam = (await app.Practice.StartAsync(new(Id(), bankId, new(SelectionScope.All))
        {
            Exam = new(30, new Dictionary<QuestionType, int>
            {
                [QuestionType.Single] = 1,
                [QuestionType.Multiple] = 1,
                [QuestionType.Short] = 1
            })
        })).Data!;
        Assert.NotNull(exam.ExamDeadlineUtc);
        Assert.Equal(SessionState.InProgress, exam.State);

        var item0 = (await app.Practice.GetItemAsync(exam.SessionId, 0)).Data!;
        // While exam is in progress, manual add and batch add must both be rejected
        var blockedManual = await app.Records.AddManualWrongAsync(exam.SessionId, item0.Prompt.QuestionId);
        Assert.False(blockedManual.IsSuccess);
        Assert.Equal("EXAM_IN_PROGRESS", blockedManual.Error!.Code);
        var blockedBatch = await app.Records.AddWrongAsync(exam.SessionId);
        Assert.False(blockedBatch.IsSuccess);
        Assert.Equal("EXAM_IN_PROGRESS", blockedBatch.Error!.Code);
        Assert.Empty((await app.Practice.GetWrongBookAsync()).Data!.Questions);

        // Save draft on single choice (correct) and submit exam
        exam = await Step(app, exam, 0, PracticeAction.SaveDraft, new(["B"]));
        exam = await Step(app, exam, 0, PracticeAction.Finish);
        Assert.Equal(SessionState.Finished, exam.State);
        Assert.Equal(1, exam.Correct);

        var hashBefore = SHA256.HashData(File.ReadAllBytes(exam.FilePath));
        var statsBefore = JsonSerializer.Serialize((await app.Records.GetStatsAsync(new())).Data);

        // After submission, review allows manually adding the correct exam question
        var afterSubmit = await app.Records.AddManualWrongAsync(exam.SessionId, item0.Prompt.QuestionId);
        Assert.True(afterSubmit.IsSuccess, afterSubmit.Error?.Message);
        Assert.Equal(new WrongAddResult(1, 0), afterSubmit.Data);
        Assert.Equal(hashBefore, SHA256.HashData(File.ReadAllBytes(exam.FilePath)));
        Assert.Equal(statsBefore, JsonSerializer.Serialize((await app.Records.GetStatsAsync(new())).Data));
        var entry = Assert.Single((await app.Practice.GetWrongBookAsync()).Data!.Questions);
        Assert.Equal(0, entry.MistakeCount);
        Assert.True(entry.Attempts[0].IsCorrect);
    }

    [Fact]
    public async Task WrongPracticeOrderSupportsOriginalDirectoryOrderDefaultAndShuffledWithFixedOptionsAndPersistentResume()
    {
        string[] expectedOrder;
        Dictionary<string, string[]> originalOptions;
        SessionView shuffledRound;
        string[] shuffledIds;

        using (var app = QuizApplication.Open(root))
        {
            var docG1B1 = CreateRichBank("组1库1", "G1B1-", "第一组");
            var docG1B2 = CreateRichBank("组1库2", "G1B2-", "第一组");
            var docRoot = CreateRichBank("根目录库", "ROOT-", null);

            var idG1B1 = await ImportBankAsync(app, docG1B1);
            var idG1B2 = await ImportBankAsync(app, docG1B2);
            var idRoot = await ImportBankAsync(app, docRoot);

            // Manually add all 15 questions in scrambled reverse order across the 3 banks
            foreach (var (bankId, doc) in new[] { (idRoot, docRoot), (idG1B2, docG1B2), (idG1B1, docG1B1) })
            {
                var session = (await app.Practice.StartAsync(new(Id(), bankId, new(SelectionScope.All), Order: OrderMode.Random))).Data!;
                for (var i = doc.Questions.Count - 1; i >= 0; i--)
                    Assert.True((await app.Records.AddManualWrongAsync(session.SessionId, doc.Questions[i].Id)).IsSuccess);
            }

            expectedOrder = docG1B1.Questions.Concat(docG1B2.Questions).Concat(docRoot.Questions).Select(q => q.Id).ToArray();
            originalOptions = docG1B1.Questions.Concat(docG1B2.Questions).Concat(docRoot.Questions)
                .ToDictionary(q => q.Id, q => q.Options.Select(o => o.Id).ToArray());

            var book = (await app.Practice.GetWrongBookAsync()).Data!;
            Assert.Equal(expectedOrder, book.Questions.Select(q => q.Key.QuestionId).ToArray());

            // Pass deliberately reversed keys to StartWrongAsync with default (Sequential) order
            var reversedKeys = book.Questions.Select(q => q.Key).Reverse().ToArray();
            var opSeq = Id();
            var seqRound = (await app.Practice.StartWrongAsync(opSeq, reversedKeys, "原序专练")).Data!;
            var seqIds = new List<string>();
            for (var i = 0; i < seqRound.Total; i++)
                seqIds.Add((await app.Practice.GetItemAsync(seqRound.SessionId, i)).Data!.Prompt.QuestionId);
            Assert.Equal(expectedOrder, seqIds);

            // Idempotent replay with same operationId & order succeeds; different order conflicts
            Assert.Equal(seqRound.SessionId, (await app.Practice.StartWrongAsync(opSeq, book.Questions.Select(q => q.Key).ToArray(), "原序专练", OrderMode.Sequential)).Data!.SessionId);
            var conflict = await app.Practice.StartWrongAsync(opSeq, reversedKeys, "乱序冲突", OrderMode.Random);
            Assert.False(conflict.IsSuccess);
            Assert.Equal("OPERATION_CONFLICT", conflict.Error!.Code);

            // Shuffled order: try up to 5 rounds (for 15 questions, probability of matching original order is 1/15! ~ 7e-13)
            shuffledRound = null!;
            shuffledIds = [];
            var sawDifferentOrder = false;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var round = (await app.Practice.StartWrongAsync(Id(), book.Questions.Select(q => q.Key).ToArray(), "乱序专练", OrderMode.Random)).Data!;
                var ids = new List<string>();
                for (var i = 0; i < round.Total; i++)
                {
                    var item = (await app.Practice.GetItemAsync(round.SessionId, i)).Data!;
                    ids.Add(item.Prompt.QuestionId);
                    // Options order must NEVER be shuffled
                    Assert.Equal(originalOptions[item.Prompt.QuestionId], item.Prompt.Options.Select(o => o.Id).ToArray());
                }
                // No duplicates, no missing questions
                Assert.Equal(expectedOrder.Length, ids.Count);
                Assert.Equal(expectedOrder.OrderBy(x => x, StringComparer.Ordinal), ids.OrderBy(x => x, StringComparer.Ordinal));
                if (!ids.SequenceEqual(expectedOrder))
                {
                    sawDifferentOrder = true;
                    shuffledRound = round;
                    shuffledIds = ids.ToArray();
                    break;
                }
            }
            Assert.True(sawDifferentOrder, "Shuffled order should differ from original order");

            // Navigate to index 3 and save progress before restart to verify resume preserves shuffled order
            shuffledRound = (await app.Practice.UpdateAsync(new(shuffledRound.SessionId, Id(), shuffledRound.Version, 0, PracticeAction.Navigate, TargetIndex: 3))).Data!.Session;
        }

        // Restart and verify the shuffled order and current index are preserved identically
        using var restarted = QuizApplication.Open(root);
        var reopened = (await restarted.Practice.OpenAsync(shuffledRound.SessionId)).Data!;
        Assert.Equal(3, reopened.Session.CurrentIndex);
        Assert.Equal(shuffledIds[3], reopened.CurrentItem!.Prompt.QuestionId);
        var resumedIds = new List<string>();
        for (var i = 0; i < reopened.Session.Total; i++)
        {
            var item = (await restarted.Practice.GetItemAsync(shuffledRound.SessionId, i)).Data!;
            resumedIds.Add(item.Prompt.QuestionId);
            Assert.Equal(originalOptions[item.Prompt.QuestionId], item.Prompt.Options.Select(o => o.Id).ToArray());
        }
        Assert.Equal(shuffledIds, resumedIds);
    }

    [Fact]
    public async Task LegacyV4DatabaseWithoutWrongManualTableOrNewJsonFieldsRemainsCompatible()
    {
        SessionView legacySession;
        string legacyWrongDetailsSnapshot;

        using (var app = QuizApplication.Open(root))
        {
            legacySession = await Seed(app, "旧版题库", "L-", "旧组");
        }

        // Simulate a pure RC26 v4 database: ensure no wrong_manual table and strip IsManual/OriginId from wrong_details JSON
        var catalogPath = Path.Combine(root, "catalog.sqlite");
        Sql(catalogPath, "DROP TABLE IF EXISTS wrong_manual");
        Sql(catalogPath, "UPDATE wrong_details SET body=json_remove(body,'$.IsManual','$.isManual','$.OriginId','$.originId')");
        Assert.Equal("4", Sql(catalogPath, "PRAGMA user_version"));
        Assert.Equal("", Sql(catalogPath, "SELECT name FROM sqlite_master WHERE type='table' AND name='wrong_manual'"));
        legacyWrongDetailsSnapshot = Sql(catalogPath, "SELECT group_concat(body) FROM wrong_details");

        // Open with new version: read legacy wrong book, active IDs, start both sequential and shuffled rounds, then add a manual entry
        using var upgraded = QuizApplication.Open(root);
        Assert.Equal("4", Sql(catalogPath, "PRAGMA user_version"));
        var book = (await upgraded.Practice.GetWrongBookAsync()).Data!;
        Assert.Equal(5, book.Questions.Count);
        Assert.All(book.Questions, q =>
        {
            Assert.Equal(1, q.MistakeCount);
            Assert.False(q.IsManuallyAdded);
        });
        Assert.Equal(5, (await upgraded.Records.GetActiveWrongQuestionIdsAsync()).Data!.Count);

        // Start a shuffled practice directly from legacy records
        var shuffled = (await upgraded.Practice.StartWrongAsync(Id(), book.Questions.Select(q => q.Key).ToArray(), "旧库乱序", OrderMode.Random)).Data!;
        Assert.Equal(5, shuffled.Total);

        // Import another bank, answer right, and manually add -> creates wrong_manual lazily without touching legacy wrong_details
        var extra = CreateRichBank("新增题库", "N-", "新组");
        var extraId = await ImportBankAsync(upgraded, extra);
        var s = (await upgraded.Practice.StartAsync(new(Id(), extraId, new(SelectionScope.All)))).Data!;
        s = await Step(upgraded, s, 0, PracticeAction.Submit, new(["B"]));
        Assert.Equal(new WrongAddResult(1, 0), (await upgraded.Records.AddManualWrongAsync(s.SessionId, extra.Questions[0].Id)).Data);
        Assert.Equal(legacyWrongDetailsSnapshot, Sql(catalogPath, "SELECT group_concat(body) FROM wrong_details"));
        Assert.Equal(6, (await upgraded.Practice.GetWrongBookAsync()).Data!.Questions.Count);
    }
}
