using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class RecyclePurgeAndImportTests
{
    private static readonly JsonSerializerOptions BankJson = MakeJson();

    private static JsonSerializerOptions MakeJson()
    {
        var o = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    private static string NewId() => Guid.NewGuid().ToString("D");

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuizApp.RecyclePurgeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static QuestionContent Single(string stem) => new(
        QuestionType.Single,
        stem,
        [new("A", "选项A"), new("B", "选项B")],
        new(OptionIds: ["A"]),
        "解析");

    private static BankDocument MakeBankDoc(string bankId, string title, string? groupTitle = null,
        IReadOnlyList<ChapterDto>? chapters = null, IReadOnlyList<QuestionDto>? questions = null)
    {
        var ch = chapters ?? [new ChapterDto(NewId(), null, "绪论", 0)];
        var qs = questions ?? [
            new QuestionDto(NewId(), NewId(), ch.Count > 0 ? ch[0].Id : null, 0, QuestionType.Single,
                "示例题目 1", [new("A", "甲"), new("B", "乙")], new(OptionIds: ["A"]), "解析 1")
        ];
        return new BankDocument("local-quiz-bank", 1, new BankDto(bankId, title, groupTitle), ch, qs, []);
    }

    private static string WriteBankFile(string dir, string name, BankDocument doc)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, JsonSerializer.Serialize(doc, BankJson), new UTF8Encoding(false));
        return path;
    }

    private static string Sha256(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task<long> Revision(ICatalogEditor catalog) => (await catalog.GetCatalogAsync()).Data!.Revision;

    private static async Task<TrashWriteResult> SoftDelete(ICatalogEditor catalog, DeleteTarget target)
    {
        var selection = new DeleteSelection(await Revision(catalog), [target]);
        var preview = await catalog.PreviewDeleteAsync(selection);
        Assert.True(preview.IsSuccess, preview.Error?.Message);
        var deleted = await catalog.DeleteAsync(new(new(NewId(), preview.Data!.Revision), selection, preview.Data.PreviewToken));
        Assert.True(deleted.IsSuccess, deleted.Error?.Message);
        return deleted.Data!;
    }

    private static async Task<ImportReceipt> ImportDoc(QuizServices app, string dir, string fileName, BankDocument doc)
    {
        var path = WriteBankFile(dir, fileName, doc);
        var staged = await app.Import.StageAsync([new ImportSource(path)], new ImportOptions("local-quiz-bank"));
        Assert.True(staged.IsSuccess, staged.Error?.Message);
        var commit = await app.Import.CommitAsync(staged.Data!.StageId, staged.Data.Revision, new(ImportMode.Create));
        Assert.True(commit.IsSuccess, commit.Error?.Message);
        return commit.Data!;
    }

    private static AsyncLocal<Action?> BeforeTrashCommitHook()
    {
        var servicesType = typeof(QuizApplication).Assembly.GetType("QuizApp.Core.Services", true)!;
        var field = servicesType.GetField("BeforeTrashCommitTestHook", BindingFlags.Static | BindingFlags.NonPublic)!;
        return (AsyncLocal<Action?>)field.GetValue(null)!;
    }

    [Fact]
    public async Task SingleBatchPurgeDeletesOnlyTargetPreservesUnrelatedDataAndPersistsAcrossRestart()
    {
        var root = NewRoot();
        var external = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var docA = MakeBankDoc(NewId(), "温病学期末模拟题库", "中医基础");
            var docB = MakeBankDoc(NewId(), "伤寒论模拟题库", "中医基础");
            var docActive = MakeBankDoc(NewId(), "方剂学活动题库", "中医基础");
            var pathA = WriteBankFile(external, "wenbing.quizbank.json", docA);
            var hashA = Sha256(pathA);

            var stageA = (await app.Import.StageAsync([new(pathA)], new("local-quiz-bank"))).Data!;
            Assert.True((await app.Import.CommitAsync(stageA.StageId, stageA.Revision, new(ImportMode.Create))).IsSuccess);
            await ImportDoc(app, external, "shanghan.quizbank.json", docB);
            await ImportDoc(app, external, "fangji.quizbank.json", docActive);

            // Create practice session, wrong entry, and favorite for docA before deleting it.
            var session = (await app.Practice.StartAsync(new(NewId(), docA.Bank.Id, new(SelectionScope.All)))).Data!;
            var submit = await app.Practice.UpdateAsync(new(session.SessionId, NewId(), session.Version, 0, PracticeAction.Submit, new(["B"])));
            Assert.True(submit.IsSuccess, submit.Error?.Message);
            Assert.True((await app.Records.AddWrongAsync(session.SessionId)).IsSuccess);
            Assert.True((await app.Records.SetFavoriteAsync(docA.Questions[0].Id, true, new(FavoriteSourceKind.Session, session.SessionId))).IsSuccess);

            var batchA = await SoftDelete(catalog, new(new(CatalogKind.Bank, docA.Bank.Id)));
            var batchB = await SoftDelete(catalog, new(new(CatalogKind.Bank, docB.Bank.Id)));

            var opId = NewId();
            var rev = await Revision(catalog);
            var purge = await catalog.PurgeTrashAsync(new(new(opId, rev), batchA.BatchId));
            Assert.True(purge.IsSuccess, purge.Error?.Message);
            Assert.Equal(1, purge.Data!.BatchCount);
            Assert.Equal(1, purge.Data.BankCount);
            Assert.Equal(1, purge.Data.ChapterCount);
            Assert.Equal(1, purge.Data.QuestionCount);

            // Idempotent replay succeeds with same result; different request conflicts.
            var replay = await catalog.PurgeTrashAsync(new(new(opId, rev), batchA.BatchId));
            Assert.True(replay.IsSuccess);
            Assert.Equal(purge.Data, replay.Data);
            var conflict = await catalog.PurgeTrashAsync(new(new(opId, rev), batchB.BatchId));
            Assert.Equal("OPERATION_CONFLICT", conflict.Error!.Code);

            // Stale revision and non-existent batch rejected.
            Assert.Equal("STALE_VERSION", (await catalog.PurgeTrashAsync(new(new(NewId(), rev), batchB.BatchId))).Error!.Code);
            Assert.Equal("NOT_FOUND", (await catalog.PurgeTrashAsync(new(new(NewId(), purge.Data.Revision), NewId()))).Error!.Code);

            // Only batchA removed; batchB, active bank, external file, session, wrong book, favorites preserved.
            var trash = (await catalog.ListTrashAsync()).Data!;
            Assert.Single(trash.Entries, x => x.BatchId == batchB.BatchId);
            Assert.Single((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == docActive.Bank.Id);
            Assert.Equal(hashA, Sha256(pathA));
            Assert.Single((await app.Practice.ArchivesAsync()).Data!, x => x.SessionId == session.SessionId);
            Assert.Single((await app.Practice.GetWrongBookAsync()).Data!.Questions);
            Assert.Single((await app.Records.ListFavoritesAsync(new(50))).Data!.Items);

            // Restart persists state and allows re-importing docA with original IDs cleanly.
            app.Dispose();
            app = QuizApplication.Open(root);
            Assert.Single((await app.FirstRelease!.Catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == batchB.BatchId);
            var reStage = (await app.Import.StageAsync([new(pathA)], new("local-quiz-bank"))).Data!;
            var reInspect = (await app.Import.InspectConflictAsync(reStage.StageId, reStage.Revision)).Data!;
            Assert.Equal(ImportConflictKind.None, reInspect.Kind);
            var reCommit = await app.Import.CommitAsync(reStage.StageId, reStage.Revision, new(ImportMode.Create));
            Assert.True(reCommit.IsSuccess, reCommit.Error?.Message);
            Assert.Equal(docA.Bank.Id, reCommit.Data!.BankId);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(external)) Directory.Delete(external, true);
        }
    }

    [Fact]
    public async Task PartialBatchPurgeCompactsSlotsAndPreservesRestoreOrder()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var bankRes = await catalog.SaveContainerAsync(new(new(NewId(), await Revision(catalog)), CatalogKind.Bank, null, "槽位测试库"));
            var bankId = bankRes.Data!.Affected.Single().Id;
            var chapters = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var ch = await catalog.SaveContainerAsync(new(new(NewId(), await Revision(catalog)), CatalogKind.Chapter, null, $"第{i}章", new(CatalogKind.Bank, bankId)));
                chapters.Add(ch.Data!.Affected.Single().Id);
            }
            var questions = new List<QuestionDto>();
            for (var i = 0; i < 4; i++)
            {
                var q = await catalog.CreateQuestionAsync(new(new(NewId(), await Revision(catalog)), bankId, null, Single($"Q{i}")));
                questions.Add(q.Data!.Question);
            }

            var delQ1 = await SoftDelete(catalog, new(new(CatalogKind.Question, questions[1].Id), questions[1].RevisionId));
            var delQ3 = await SoftDelete(catalog, new(new(CatalogKind.Question, questions[3].Id), questions[3].RevisionId));
            var delC0 = await SoftDelete(catalog, new(new(CatalogKind.Chapter, chapters[0])));
            var delC2 = await SoftDelete(catalog, new(new(CatalogKind.Chapter, chapters[2])));

            // Purge earlier slots Q1 and C0 while keeping Q3 and C2 in trash.
            Assert.True((await catalog.PurgeTrashAsync(new(new(NewId(), await Revision(catalog)), delQ1.BatchId))).IsSuccess);
            Assert.True((await catalog.PurgeTrashAsync(new(new(NewId(), await Revision(catalog)), delC0.BatchId))).IsSuccess);

            // Restart must validate trash collection cleanly.
            app.Dispose();
            app = QuizApplication.Open(root);
            catalog = app.FirstRelease!.Catalog;

            // Restore remaining Q3 and C2; original relative order must hold.
            Assert.True((await catalog.RestoreAsync(new(new(NewId(), await Revision(catalog)), delQ3.BatchId))).IsSuccess);
            Assert.True((await catalog.RestoreAsync(new(new(NewId(), await Revision(catalog)), delC2.BatchId))).IsSuccess);

            var liveQuestions = (await app.Library.ListQuestionsAsync(new(bankId) { RootOnly = true }, new(100))).Data!.Items;
            Assert.Equal(["Q0", "Q2", "Q3"], liveQuestions.Select(x => x.Stem).ToArray());
            var liveChapters = (await catalog.GetCatalogAsync()).Data!.Tree.Chapters.Select(x => x.Title).ToArray();
            Assert.Equal(["第1章", "第2章"], liveChapters);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SinglePurgeBlocksDependentTrashBatchesAndEmptyTrashClearsAllSafely()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var groupId = (await catalog.SaveContainerAsync(new(new(NewId(), await Revision(catalog)), CatalogKind.Group, null, "分组A"))).Data!.Affected.Single().Id;
            var bankId = (await catalog.SaveContainerAsync(new(new(NewId(), await Revision(catalog)), CatalogKind.Bank, null, "题库A", new(CatalogKind.Group, groupId)))).Data!.Affected.Single().Id;
            var activeBankId = (await catalog.SaveContainerAsync(new(new(NewId(), await Revision(catalog)), CatalogKind.Bank, null, "保留活动库"))).Data!.Affected.Single().Id;
            var parentCh = (await catalog.SaveContainerAsync(new(new(NewId(), await Revision(catalog)), CatalogKind.Chapter, null, "父章", new(CatalogKind.Bank, bankId)))).Data!.Affected.Single().Id;
            var childCh = (await catalog.SaveContainerAsync(new(new(NewId(), await Revision(catalog)), CatalogKind.Chapter, null, "子章", new(CatalogKind.Chapter, parentCh)))).Data!.Affected.Single().Id;
            var qChild = (await catalog.CreateQuestionAsync(new(new(NewId(), await Revision(catalog)), bankId, childCh, Single("子章题")))).Data!.Question;

            var bChild = await SoftDelete(catalog, new(new(CatalogKind.Chapter, childCh)));
            var bParent = await SoftDelete(catalog, new(new(CatalogKind.Chapter, parentCh)));
            var bBank = await SoftDelete(catalog, new(new(CatalogKind.Bank, bankId)));
            var bGroup = await SoftDelete(catalog, new(new(CatalogKind.Group, groupId)));

            // Purging parent chapter while child chapter still in trash must be blocked.
            Assert.Equal("TRASH_DEPENDENT_EXISTS", (await catalog.PurgeTrashAsync(new(new(NewId(), await Revision(catalog)), bParent.BatchId))).Error!.Code);
            // Purging bank while partial chapters still in trash must be blocked.
            Assert.Equal("TRASH_DEPENDENT_EXISTS", (await catalog.PurgeTrashAsync(new(new(NewId(), await Revision(catalog)), bBank.BatchId))).Error!.Code);
            // Purging group while bank referencing group still in trash must be blocked.
            Assert.Equal("TRASH_DEPENDENT_EXISTS", (await catalog.PurgeTrashAsync(new(new(NewId(), await Revision(catalog)), bGroup.BatchId))).Error!.Code);

            // EmptyTrash rejects empty list or subset mismatch.
            Assert.Equal("VALIDATION_FAILED", (await catalog.EmptyTrashAsync(new(new(NewId(), await Revision(catalog)), []))).Error!.Code);
            Assert.Equal("STALE_VERSION", (await catalog.EmptyTrashAsync(new(new(NewId(), await Revision(catalog)), [bChild.BatchId]))).Error!.Code);

            // EmptyTrash with exact full set removes all 4 batches atomically and keeps active bank.
            var allIds = (await catalog.ListTrashAsync()).Data!.Entries.Select(x => x.BatchId).ToArray();
            var emptyOp = NewId();
            var rev = await Revision(catalog);
            var emptied = await catalog.EmptyTrashAsync(new(new(emptyOp, rev), allIds));
            Assert.True(emptied.IsSuccess, emptied.Error?.Message);
            Assert.Equal(4, emptied.Data!.BatchCount);
            Assert.Equal(1, emptied.Data.GroupCount);
            Assert.Equal(1, emptied.Data.BankCount);
            Assert.Equal(2, emptied.Data.ChapterCount);
            Assert.Equal(1, emptied.Data.QuestionCount);
            Assert.Empty((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Single((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == activeBankId);

            // Replay of EmptyTrash returns same result cleanly.
            var replay = await catalog.EmptyTrashAsync(new(new(emptyOp, rev), allIds));
            Assert.True(replay.IsSuccess);
            Assert.Equal(emptied.Data, replay.Data);

            // Restart persists empty trash and active bank.
            app.Dispose();
            app = QuizApplication.Open(root);
            Assert.Empty((await app.FirstRelease!.Catalog.ListTrashAsync()).Data!.Entries);
            Assert.Single((await app.FirstRelease.Catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == activeBankId);
            Assert.NotNull(qChild);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ImportConflictDistinguishesActiveTrashSameNameAndAmbiguousAndPurgeImportIsAtomic()
    {
        var root = NewRoot();
        var external = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;

            var bankId = NewId();
            var chId = NewId();
            var qId = NewId();
            var original = MakeBankDoc(bankId, "温病学期末模拟题库", "中医",
                [new ChapterDto(chId, null, "绪论", 0)],
                [new QuestionDto(qId, NewId(), chId, 0, QuestionType.Single, "旧题干", [new("A", "甲"), new("B", "乙")], new(OptionIds: ["A"]), "旧解析")]);
            var updated = MakeBankDoc(bankId, "温病学期末模拟题库", "中医",
                [new ChapterDto(chId, null, "绪论", 0)],
                [new QuestionDto(qId, NewId(), chId, 0, QuestionType.Single, "新题干", [new("A", "甲"), new("B", "乙")], new(OptionIds: ["A"]), "新解析")]);
            var renamed = MakeBankDoc(bankId, "温病学重命名题库", "中医",
                [new ChapterDto(chId, null, "绪论", 0)],
                [new QuestionDto(qId, NewId(), chId, 0, QuestionType.Single, "重命名题干", [new("A", "甲"), new("B", "乙")], new(OptionIds: ["A"]), "解析")]);
            var unrelatedTrashDoc = MakeBankDoc(NewId(), "无关回收站题库", "其他");

            await ImportDoc(app, external, "orig.quizbank.json", original);
            await ImportDoc(app, external, "unrelated.quizbank.json", unrelatedTrashDoc);

            // 1) Active conflict: InspectConflict returns Active, PurgeTrashAndCreate rejected, active untouched, Clone allowed.
            var updatedPath = WriteBankFile(external, "updated.quizbank.json", updated);
            var updatedHash = Sha256(updatedPath);
            var sActive = (await app.Import.StageAsync([new(updatedPath)], new("local-quiz-bank"))).Data!;
            var cActive = (await app.Import.InspectConflictAsync(sActive.StageId, sActive.Revision)).Data!;
            Assert.Equal(ImportConflictKind.Active, cActive.Kind);
            Assert.Null(cActive.PurgeTarget);
            Assert.Contains("温病学期末模拟题库", cActive.ActiveBankTitles);
            var blockedPurge = await app.Import.CommitAsync(sActive.StageId, sActive.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: NewId(), ExpectedCatalogRevision: cActive.CatalogRevision));
            Assert.Equal("IMPORT_CONFLICT", blockedPurge.Error!.Code);
            var cloned = await app.Import.CommitAsync(sActive.StageId, sActive.Revision, new(ImportMode.Clone));
            Assert.True(cloned.IsSuccess, cloned.Error?.Message);
            Assert.NotEqual(bankId, cloned.Data!.BankId);

            // Move original & unrelatedTrashDoc into recycle bin.
            var origTrash = await SoftDelete(catalog, new(new(CatalogKind.Bank, bankId)));
            var unrelatedTrash = await SoftDelete(catalog, new(new(CatalogKind.Bank, unrelatedTrashDoc.Bank.Id)));

            // 2) Title mismatch (same ID, different title) -> TrashAmbiguous (TITLE_MISMATCH), never allows one-click purge.
            var renamedPath = WriteBankFile(external, "renamed.quizbank.json", renamed);
            var sRenamed = (await app.Import.StageAsync([new(renamedPath)], new("local-quiz-bank"))).Data!;
            var cRenamed = (await app.Import.InspectConflictAsync(sRenamed.StageId, sRenamed.Revision)).Data!;
            Assert.Equal(ImportConflictKind.TrashAmbiguous, cRenamed.Kind);
            Assert.Equal("TITLE_MISMATCH", cRenamed.AmbiguityReason);
            Assert.Null(cRenamed.PurgeTarget);
            Assert.Equal("IMPORT_CONFLICT", (await app.Import.CommitAsync(sRenamed.StageId, sRenamed.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: origTrash.BatchId, ExpectedCatalogRevision: cRenamed.CatalogRevision))).Error!.Code);
            await app.Import.CancelAsync(sRenamed.StageId);

            // 3) Cross-bank ID collision (different bank ID, colliding question ID) -> TrashAmbiguous (BANK_ID_MISMATCH).
            var crossBank = MakeBankDoc(NewId(), "温病学期末模拟题库", "中医",
                [new ChapterDto(NewId(), null, "绪论", 0)],
                [new QuestionDto(qId, NewId(), null, 0, QuestionType.Single, "跨库冲突", [new("A", "甲"), new("B", "乙")], new(OptionIds: ["A"]), "解析")]);
            var crossPath = WriteBankFile(external, "cross.quizbank.json", crossBank);
            var sCross = (await app.Import.StageAsync([new(crossPath)], new("local-quiz-bank"))).Data!;
            var cCross = (await app.Import.InspectConflictAsync(sCross.StageId, sCross.Revision)).Data!;
            Assert.Equal(ImportConflictKind.TrashAmbiguous, cCross.Kind);
            Assert.Equal("BANK_ID_MISMATCH", cCross.AmbiguityReason);
            Assert.Null(cCross.PurgeTarget);
            await app.Import.CancelAsync(sCross.StageId);

            // 4) Unambiguous same-name trash bank conflict -> TrashSameNameBank with exact target!
            var sMatch = (await app.Import.StageAsync([new(updatedPath)], new("local-quiz-bank"))).Data!;
            var cMatch = (await app.Import.InspectConflictAsync(sMatch.StageId, sMatch.Revision)).Data!;
            Assert.Equal(ImportConflictKind.TrashSameNameBank, cMatch.Kind);
            Assert.NotNull(cMatch.PurgeTarget);
            Assert.Equal(origTrash.BatchId, cMatch.PurgeTarget!.BatchId);
            Assert.Equal(bankId, cMatch.PurgeTarget.BankId);
            Assert.Equal("温病学期末模拟题库", cMatch.PurgeTarget.Title);
            Assert.Equal("中医", cMatch.PurgeTarget.GroupTitle);
            Assert.Equal(1, cMatch.PurgeTarget.ChapterCount);
            Assert.Equal(1, cMatch.PurgeTarget.QuestionCount);

            // Wrong batch ID or stale revision must NOT delete anything.
            Assert.Equal("IMPORT_CONFLICT", (await app.Import.CommitAsync(sMatch.StageId, sMatch.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: unrelatedTrash.BatchId, ExpectedCatalogRevision: cMatch.CatalogRevision))).Error!.Code);
            Assert.Equal("STALE_VERSION", (await app.Import.CommitAsync(sMatch.StageId, sMatch.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: origTrash.BatchId, ExpectedCatalogRevision: cMatch.CatalogRevision - 1))).Error!.Code);

            // Execute one-click purge & import atomically!
            var purgedAndImported = await app.Import.CommitAsync(sMatch.StageId, sMatch.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: cMatch.PurgeTarget.BatchId, ExpectedCatalogRevision: cMatch.CatalogRevision));
            Assert.True(purgedAndImported.IsSuccess, purgedAndImported.Error?.Message);
            Assert.Equal(bankId, purgedAndImported.Data!.BankId);

            // Verify: origTrash gone, unrelatedTrash STILL intact, cloned active bank STILL intact, new bank has updated stem, external file untouched!
            Assert.Single((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == unrelatedTrash.BatchId);
            var activeBanks = (await catalog.GetCatalogAsync()).Data!.Tree.Banks;
            Assert.Contains(activeBanks, x => x.Id == bankId);
            Assert.Contains(activeBanks, x => x.Id == cloned.Data.BankId);
            var importedQs = (await app.Library.ListQuestionsAsync(new(bankId), new(50))).Data!.Items;
            Assert.Equal("新题干", Assert.Single(importedQs).Stem);
            Assert.Equal(updatedHash, Sha256(updatedPath));

            // Restart persists everything cleanly.
            app.Dispose();
            app = QuizApplication.Open(root);
            Assert.Single((await app.FirstRelease!.Catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == unrelatedTrash.BatchId);
            Assert.Equal("新题干", Assert.Single((await app.Library.ListQuestionsAsync(new(bankId), new(50))).Data!.Items).Stem);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(external)) Directory.Delete(external, true);
        }
    }

    [Fact]
    public async Task GroupBatchPartialBatchDependentAndActivePlusTrashAreAmbiguousAndNeverAutoPurged()
    {
        var root = NewRoot();
        var external = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;

            // Group batch ambiguity: Group contains target bank + sibling bank.
            var gBankId = NewId();
            var gDoc = MakeBankDoc(gBankId, "组内题库", "医学组");
            var siblingDoc = MakeBankDoc(NewId(), "同组兄弟题库", "医学组");
            await ImportDoc(app, external, "g1.quizbank.json", gDoc);
            await ImportDoc(app, external, "g2.quizbank.json", siblingDoc);
            var groupId = (await catalog.GetCatalogAsync()).Data!.Groups.Single(g => g.Title == "医学组").Id;
            var groupBatch = await SoftDelete(catalog, new(new(CatalogKind.Group, groupId)));

            var gPath = WriteBankFile(external, "g1-new.quizbank.json", gDoc);
            var sGroup = (await app.Import.StageAsync([new(gPath)], new("local-quiz-bank"))).Data!;
            var cGroup = (await app.Import.InspectConflictAsync(sGroup.StageId, sGroup.Revision)).Data!;
            Assert.Equal(ImportConflictKind.TrashAmbiguous, cGroup.Kind);
            Assert.Equal("GROUP_BATCH", cGroup.AmbiguityReason);
            Assert.Null(cGroup.PurgeTarget);
            Assert.Equal("IMPORT_CONFLICT", (await app.Import.CommitAsync(sGroup.StageId, sGroup.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: groupBatch.BatchId, ExpectedCatalogRevision: cGroup.CatalogRevision))).Error!.Code);
            await app.Import.CancelAsync(sGroup.StageId);

            // Dependent batch ambiguity: partial chapter deleted first, then whole bank deleted.
            var dBankId = NewId();
            var dCh1 = NewId();
            var dCh2 = NewId();
            var dDoc = MakeBankDoc(dBankId, "依赖测试题库", null,
                [new ChapterDto(dCh1, null, "第一章", 0), new ChapterDto(dCh2, null, "第二章", 1)],
                [
                    new QuestionDto(NewId(), NewId(), dCh1, 0, QuestionType.Single, "T1", [new("A", "a"), new("B", "b")], new(OptionIds: ["A"]), "e"),
                    new QuestionDto(NewId(), NewId(), dCh2, 0, QuestionType.Single, "T2", [new("A", "a"), new("B", "b")], new(OptionIds: ["A"]), "e")
                ]);
            await ImportDoc(app, external, "dep.quizbank.json", dDoc);
            await SoftDelete(catalog, new(new(CatalogKind.Chapter, dCh1)));
            var wholeBatch = await SoftDelete(catalog, new(new(CatalogKind.Bank, dBankId)));

            // Re-importing full dDoc hits BOTH partial batch and whole batch -> MULTIPLE_BATCHES.
            var sMulti = (await app.Import.StageAsync([new(WriteBankFile(external, "dep-full.quizbank.json", dDoc))], new("local-quiz-bank"))).Data!;
            var cMulti = (await app.Import.InspectConflictAsync(sMulti.StageId, sMulti.Revision)).Data!;
            Assert.Equal(ImportConflictKind.TrashAmbiguous, cMulti.Kind);
            Assert.Equal("MULTIPLE_BATCHES", cMulti.AmbiguityReason);
            Assert.Null(cMulti.PurgeTarget);
            await app.Import.CancelAsync(sMulti.StageId);

            // Re-importing trimmed dDoc (without dCh1) hits only wholeBatch, which still has dependent partial batch -> HAS_DEPENDENT_BATCHES.
            var dDocTrimmed = MakeBankDoc(dBankId, "依赖测试题库", null,
                [new ChapterDto(dCh2, null, "第二章", 0)],
                [new QuestionDto(NewId(), NewId(), dCh2, 0, QuestionType.Single, "T2新", [new("A", "a"), new("B", "b")], new(OptionIds: ["A"]), "e")]);
            var sDep = (await app.Import.StageAsync([new(WriteBankFile(external, "dep-trim.quizbank.json", dDocTrimmed))], new("local-quiz-bank"))).Data!;
            var cDep = (await app.Import.InspectConflictAsync(sDep.StageId, sDep.Revision)).Data!;
            Assert.Equal(ImportConflictKind.TrashAmbiguous, cDep.Kind);
            Assert.Equal("HAS_DEPENDENT_BATCHES", cDep.AmbiguityReason);
            Assert.Null(cDep.PurgeTarget);
            Assert.Equal("IMPORT_CONFLICT", (await app.Import.CommitAsync(sDep.StageId, sDep.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: wholeBatch.BatchId, ExpectedCatalogRevision: cDep.CatalogRevision))).Error!.Code);
            await app.Import.CancelAsync(sDep.StageId);

            // ActiveAndTrash conflict: active bank exists AND its chapter is in recycle bin.
            var aBankId = NewId();
            var aCh = NewId();
            var aDoc = MakeBankDoc(aBankId, "活动加回收站冲突", null,
                [new ChapterDto(aCh, null, "章一", 0)],
                [new QuestionDto(NewId(), NewId(), aCh, 0, QuestionType.Single, "A1", [new("A", "a"), new("B", "b")], new(OptionIds: ["A"]), "e")]);
            await ImportDoc(app, external, "active-trash.quizbank.json", aDoc);
            await SoftDelete(catalog, new(new(CatalogKind.Chapter, aCh)));
            var sBoth = (await app.Import.StageAsync([new(WriteBankFile(external, "active-trash-2.quizbank.json", aDoc))], new("local-quiz-bank"))).Data!;
            var cBoth = (await app.Import.InspectConflictAsync(sBoth.StageId, sBoth.Revision)).Data!;
            Assert.Equal(ImportConflictKind.ActiveAndTrash, cBoth.Kind);
            Assert.Null(cBoth.PurgeTarget);
            Assert.Contains("活动加回收站冲突", cBoth.ActiveBankTitles);
            await app.Import.CancelAsync(sBoth.StageId);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(external)) Directory.Delete(external, true);
        }
    }

    [Fact]
    public async Task CommitFailureRollsBackPurgeEmptyAndOneClickPurgeImportCompletely()
    {
        var root = NewRoot();
        var external = NewRoot();
        QuizServices? app = null;
        var hook = BeforeTrashCommitHook();
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var doc = MakeBankDoc(NewId(), "回滚测试题库");
            await ImportDoc(app, external, "rb.quizbank.json", doc);
            var batch = await SoftDelete(catalog, new(new(CatalogKind.Bank, doc.Bank.Id)));
            var beforeRev = await Revision(catalog);

            // 1) PurgeTrashAsync rollback
            hook.Value = () => throw new IOException("simulated purge disk failure");
            try
            {
                var res = await catalog.PurgeTrashAsync(new(new(NewId(), beforeRev), batch.BatchId));
                Assert.Equal("SAVE_FAILED", res.Error!.Code);
            }
            finally { hook.Value = null; }
            Assert.Equal(beforeRev, await Revision(catalog));
            Assert.Single((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == batch.BatchId);

            // 2) EmptyTrashAsync rollback
            hook.Value = () => throw new IOException("simulated empty disk failure");
            try
            {
                var res = await catalog.EmptyTrashAsync(new(new(NewId(), beforeRev), [batch.BatchId]));
                Assert.Equal("SAVE_FAILED", res.Error!.Code);
            }
            finally { hook.Value = null; }
            Assert.Equal(beforeRev, await Revision(catalog));
            Assert.Single((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == batch.BatchId);

            // 3) PurgeTrashAndCreate rollback: trash batch stays intact, bank not imported, stage kept for retry!
            var path = WriteBankFile(external, "rb-new.quizbank.json", doc);
            var stage = (await app.Import.StageAsync([new(path)], new("local-quiz-bank"))).Data!;
            var conflict = (await app.Import.InspectConflictAsync(stage.StageId, stage.Revision)).Data!;
            Assert.Equal(ImportConflictKind.TrashSameNameBank, conflict.Kind);

            hook.Value = () => throw new IOException("simulated import disk failure");
            try
            {
                var res = await app.Import.CommitAsync(stage.StageId, stage.Revision,
                    new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: conflict.PurgeTarget!.BatchId, ExpectedCatalogRevision: conflict.CatalogRevision));
                Assert.Equal("SAVE_FAILED", res.Error!.Code);
            }
            finally { hook.Value = null; }

            Assert.Equal(beforeRev, await Revision(catalog));
            Assert.Single((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == batch.BatchId);
            Assert.Empty((await catalog.GetCatalogAsync()).Data!.Tree.Banks);

            // Now without failure hook, retrying the SAME stage succeeds cleanly!
            var retry = await app.Import.CommitAsync(stage.StageId, stage.Revision,
                new(ImportMode.PurgeTrashAndCreate, ExpectedTrashBatchId: conflict.PurgeTarget!.BatchId, ExpectedCatalogRevision: conflict.CatalogRevision));
            Assert.True(retry.IsSuccess, retry.Error?.Message);
            Assert.Empty((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Single((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == doc.Bank.Id);
        }
        finally
        {
            hook.Value = null;
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(external)) Directory.Delete(external, true);
        }
    }
}
