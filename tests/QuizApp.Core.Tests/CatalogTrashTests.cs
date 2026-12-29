using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class CatalogTrashTests
{
    private sealed record CreatedBank(string GroupId, string BankId);

    private static string ProjectRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static string ImagePath => Path.Combine(ProjectRoot, "tests", "fixtures", "synthetic", "images", "shape-replacement.png");
    private static string NewOperation() => Guid.NewGuid().ToString("D");
    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuizApp.Core.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static QuestionContent Single(string stem, MediaRef? media = null) => new(
        QuestionType.Single,
        stem,
        [new("A", "one"), new("B", "two")],
        new(OptionIds: ["A"]),
        "explanation",
        media is null ? [] : [media]);

    private static AssetDto Asset(byte[] bytes, string mime = "image/png") => new(
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
        mime,
        Convert.ToBase64String(bytes));

    private static async Task<long> Revision(ICatalogEditor catalog) => (await catalog.GetCatalogAsync()).Data!.Revision;

    private static async Task<CreatedBank> CreateGroupedBank(ICatalogEditor catalog, string groupTitle = "Group", string bankTitle = "Bank")
    {
        var group = await catalog.SaveContainerAsync(new(new(NewOperation(), await Revision(catalog)), CatalogKind.Group, null, groupTitle));
        Assert.True(group.IsSuccess, group.Error?.Message);
        var groupId = group.Data!.Affected.Single().Id;
        var bank = await catalog.SaveContainerAsync(new(new(NewOperation(), group.Data.Revision), CatalogKind.Bank, null, bankTitle, new(CatalogKind.Group, groupId)));
        Assert.True(bank.IsSuccess, bank.Error?.Message);
        return new(groupId, bank.Data!.Affected.Single().Id);
    }

    private static async Task<(DeleteSelection Selection, DeletePreview Preview)> Preview(ICatalogEditor catalog, params DeleteTarget[] targets)
    {
        var selection = new DeleteSelection(await Revision(catalog), targets);
        var result = await catalog.PreviewDeleteAsync(selection);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return (selection, result.Data!);
    }

    private static DeleteTarget Target(CatalogKind kind, string id, string? revisionId = null)
        => new(new CatalogNodeRef(kind, id), revisionId);

    private static DeleteCatalogCommand DeleteCommand(DeleteSelection selection, DeletePreview preview, string? operationId = null)
        => new(new(operationId ?? NewOperation(), preview.Revision), selection, preview.PreviewToken);

    private static async Task<TrashWriteResult> Delete(ICatalogEditor catalog, DeleteSelection selection, DeletePreview preview, string? operationId = null)
    {
        var result = await catalog.DeleteAsync(DeleteCommand(selection, preview, operationId));
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Data!;
    }

    private static async Task<TrashWriteResult> Restore(ICatalogEditor catalog, string batchId, string? operationId = null)
    {
        var view = (await catalog.ListTrashAsync()).Data!;
        var result = await catalog.RestoreAsync(new(new(operationId ?? NewOperation(), view.Revision), batchId));
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Data!;
    }

    private static BankDocument ReadBank(string root, string bankId)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT body FROM banks WHERE id=$id";
        query.Parameters.AddWithValue("$id", bankId);
        var body = (string?)query.ExecuteScalar();
        Assert.NotNull(body);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return JsonSerializer.Deserialize<BankDocument>(body!, options)!;
    }

    private static async Task<string> CreateChapter(ICatalogEditor catalog, string bankId, string? parentId = null)
    {
        var parent = parentId is null ? new CatalogNodeRef(CatalogKind.Bank, bankId) : new CatalogNodeRef(CatalogKind.Chapter, parentId);
        var result = await catalog.SaveContainerAsync(new(new(NewOperation(), await Revision(catalog)), CatalogKind.Chapter, null, "Chapter " + Guid.NewGuid().ToString("N")[..6], parent));
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Data!.Affected.Single().Id;
    }

    [Fact]
    public async Task ChapterSubtreePreviewCountsAllDescendantsAndKeepsEmptyContainersRestorable()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog, "Science", "Biology");
            var parent = await CreateChapter(catalog, created.BankId);
            var child = await CreateChapter(catalog, created.BankId, parent);
            var rootQuestion = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("root")))).Data!.Question;
            var parentQuestion = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, parent, Single("parent")))).Data!.Question;
            var childQuestion = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, child, Single("child")))).Data!.Question;
            var originalBank = ReadBank(root, created.BankId);

            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Chapter, parent));
            Assert.Equal(2, preview.Scope.ChapterCount);
            Assert.Equal(2, preview.Scope.QuestionCount);
            Assert.Equal(0, preview.Scope.GroupCount);
            Assert.Equal(0, preview.Scope.BankCount);
            var selected = Assert.Single(preview.Scope.Objects);
            Assert.StartsWith("Chapter ", selected.Title, StringComparison.Ordinal);
            Assert.Equal(["Science", "Biology"], selected.ParentTitles);
            var batch = await Delete(catalog, selection, preview);

            var active = (await catalog.GetCatalogAsync()).Data!;
            Assert.Contains(active.Tree.Banks, x => x.Id == created.BankId);
            Assert.DoesNotContain(active.Tree.Chapters, x => x.Id == parent || x.Id == child);
            Assert.Contains((await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items, x => x.Id == rootQuestion.Id);
            Assert.DoesNotContain((await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items, x => x.Id == parentQuestion.Id || x.Id == childQuestion.Id);
            Assert.Equal(2, Assert.Single((await catalog.ListTrashAsync()).Data!.Entries).Scope.ChapterCount);
            await Restore(catalog, batch.BatchId);
            var restored = (await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items;
            Assert.Contains(restored, x => x.Id == parentQuestion.Id && x.RevisionId == parentQuestion.RevisionId);
            Assert.Contains(restored, x => x.Id == childQuestion.Id && x.RevisionId == childQuestion.RevisionId);
            Assert.Equal(JsonSerializer.Serialize(originalBank), JsonSerializer.Serialize(ReadBank(root, created.BankId)));

            var emptyChapter = await CreateChapter(catalog, created.BankId);
            var (emptySelection, emptyPreview) = await Preview(catalog, Target(CatalogKind.Chapter, emptyChapter));
            Assert.Equal(1, emptyPreview.Scope.ChapterCount);
            Assert.Equal(0, emptyPreview.Scope.QuestionCount);
            var emptyBatch = await Delete(catalog, emptySelection, emptyPreview);
            Assert.DoesNotContain((await catalog.GetCatalogAsync()).Data!.Tree.Chapters, x => x.Id == emptyChapter);
            var restoredEmpty = await Restore(catalog, emptyBatch.BatchId);
            Assert.Equal(0, restoredEmpty.QuestionCount);
            Assert.Contains((await catalog.GetCatalogAsync()).Data!.Tree.Chapters, x => x.Id == emptyChapter);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task DeleteSelectionDeduplicatesAndRejectsMixedLocationsAndStaleQuestionVersions()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog);
            var chapter = await CreateChapter(catalog, created.BankId);
            var q1 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("first")))).Data!.Question;
            var q2 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("second")))).Data!.Question;
            var q3 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, chapter, Single("third")))).Data!.Question;

            var (selection, preview) = await Preview(catalog,
                new(new(CatalogKind.Question, q1.Id), q1.RevisionId),
                new(new(CatalogKind.Question, q2.Id), q2.RevisionId),
                new(new(CatalogKind.Question, q1.Id), q1.RevisionId));
            Assert.Equal(2, preview.Scope.QuestionCount);
            Assert.Equal(2, preview.Scope.Objects.Count);
            Assert.All(preview.Scope.Objects, x => Assert.Equal(["Group", "Bank"], x.ParentTitles));

            var currentRevision = await Revision(catalog);
            var mixed = await catalog.PreviewDeleteAsync(new(currentRevision,
                [new(new(CatalogKind.Question, q1.Id), q1.RevisionId), new(new(CatalogKind.Chapter, chapter))]));
            Assert.Equal("VALIDATION_FAILED", mixed.Error!.Code);
            var crossLocation = await catalog.PreviewDeleteAsync(new(currentRevision,
                [new(new(CatalogKind.Question, q1.Id), q1.RevisionId), new(new(CatalogKind.Question, q3.Id), q3.RevisionId)]));
            Assert.Equal("VALIDATION_FAILED", crossLocation.Error!.Code);
            var conflictingDuplicate = await catalog.PreviewDeleteAsync(new(currentRevision,
                [new(new(CatalogKind.Question, q1.Id), q1.RevisionId), new(new(CatalogKind.Question, q1.Id), Guid.NewGuid().ToString("D"))]));
            Assert.Equal("VALIDATION_FAILED", conflictingDuplicate.Error!.Code);
            var staleQuestion = await catalog.PreviewDeleteAsync(new(currentRevision, [new(new(CatalogKind.Question, q1.Id), Guid.NewGuid().ToString("D"))]));
            Assert.Equal("STALE_VERSION", staleQuestion.Error!.Code);
            var badId = await catalog.PreviewDeleteAsync(new(currentRevision, [new(new(CatalogKind.Group, "not-a-guid"))]));
            Assert.Equal("VALIDATION_FAILED", badId.Error!.Code);
            var rootDelete = await catalog.PreviewDeleteAsync(new(currentRevision, [new(null!)]));
            Assert.Equal("VALIDATION_FAILED", rootDelete.Error!.Code);

            var beforeEdit = await catalog.GetQuestionAsync(q1.Id);
            var edited = await app.Library.SaveNodeAsync(new(created.BankId, beforeEdit.Data!.Question with { Stem = "edited without directory revision" }, q1.RevisionId, beforeEdit.Data.Assets));
            Assert.True(edited.IsSuccess, edited.Error?.Message);
            Assert.Equal(currentRevision, await Revision(catalog));
            var oldPreviewCommit = await catalog.DeleteAsync(DeleteCommand(selection, preview));
            Assert.Equal("STALE_VERSION", oldPreviewCommit.Error!.Code);
            Assert.Equal(3, (await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items.Count);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MultiPageQuestionDeleteRestoresExactIdsAndRevisionIds()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var bankId = Guid.NewGuid().ToString("D");
            var questions = Enumerable.Range(0, 105).Select(i => new QuestionDto(
                Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), null, i,
                QuestionType.Single, $"Question {i:D3}", [new("A", "one"), new("B", "two")],
                new(OptionIds: ["A"]), "explanation")).ToArray();
            var document = new BankDocument("local-quiz-bank", 1, new(bankId, "Multi-page"), [], questions, []);
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            var source = Path.Combine(root, "multipage.quizbank.json");
            await File.WriteAllTextAsync(source, JsonSerializer.Serialize(document, options));
            var staged = await app.Import.StageAsync([new(source)], new());
            Assert.True(staged.IsSuccess, staged.Error?.Message);
            var receipt = await app.Import.CommitAsync(staged.Data!.StageId, staged.Data.Revision, new(ImportMode.Create));
            Assert.True(receipt.IsSuccess, receipt.Error?.Message);

            var firstPage = await app.Library.ListQuestionsAsync(new(bankId), new(100));
            Assert.True(firstPage.IsSuccess, firstPage.Error?.Message);
            Assert.Equal(100, firstPage.Data!.Items.Count);
            Assert.NotNull(firstPage.Data.Continuation);
            var secondPage = await app.Library.ListQuestionsAsync(new(bankId), new(100, firstPage.Data.Continuation));
            Assert.True(secondPage.IsSuccess, secondPage.Error?.Message);
            Assert.Equal(5, secondPage.Data!.Items.Count);
            var all = firstPage.Data.Items.Concat(secondPage.Data.Items).ToArray();
            var targets = all.Select(x => new DeleteTarget(new(CatalogKind.Question, x.Id), x.RevisionId)).ToArray();
            var (selection, preview) = await Preview(app.FirstRelease!.Catalog, targets);
            Assert.Equal(105, preview.Scope.QuestionCount);
            Assert.Equal(105, preview.Scope.Objects.Count);
            var batch = await Delete(app.FirstRelease.Catalog, selection, preview);
            Assert.Equal(105, batch.QuestionCount);
            Assert.Empty((await app.Library.ListQuestionsAsync(new(bankId), new(100))).Data!.Items);
            Assert.Contains((await app.Library.ListTreeAsync()).Data!.Banks, x => x.Id == bankId);
            await Restore(app.FirstRelease.Catalog, batch.BatchId);
            var restored = await app.Library.ListQuestionsAsync(new(bankId), new(200));
            Assert.True(restored.IsSuccess, restored.Error?.Message);
            Assert.Equal(all.Select(x => (x.Id, x.RevisionId)), restored.Data!.Items.Select(x => (x.Id, x.RevisionId)));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PartialDeletesKeepSharedAssetsAndRestoreOutOfOrderAroundNewQuestions()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog, "Assets", "Shared media");
            var imageA = Asset(await File.ReadAllBytesAsync(ImagePath));
            var imageBBytes = await File.ReadAllBytesAsync(Path.Combine(ProjectRoot, "tests", "fixtures", "synthetic", "images", "shape-prompt.png"));
            var imageB = Asset(imageBBytes);
            var q1 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("one", new(imageA.Id, "exclusive")), [imageA]))).Data!.Question;
            var q2 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("two", new(imageB.Id, "shared")), [imageB]))).Data!.Question;
            var q3 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("three", new(imageB.Id, "shared")), [imageB]))).Data!.Question;
            var q4 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("four")))).Data!.Question;
            var q5 = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("five")))).Data!.Question;
            var originalBank = ReadBank(root, created.BankId);

            var (selectOne, previewOne) = await Preview(catalog, Target(CatalogKind.Question, q1.Id, q1.RevisionId));
            var deleteOne = DeleteCommand(selectOne, previewOne);
            var batchOne = await catalog.DeleteAsync(deleteOne);
            Assert.True(batchOne.IsSuccess, batchOne.Error?.Message);
            var (selectTwo, previewTwo) = await Preview(catalog, Target(CatalogKind.Question, q2.Id, q2.RevisionId));
            var deleteTwo = DeleteCommand(selectTwo, previewTwo);
            var batchTwo = await catalog.DeleteAsync(deleteTwo);
            Assert.True(batchTwo.IsSuccess, batchTwo.Error?.Message);

            var afterDelete = ReadBank(root, created.BankId);
            Assert.DoesNotContain(afterDelete.Assets, x => x.Id == imageA.Id);
            Assert.Contains(afterDelete.Assets, x => x.Id == imageB.Id);
            Assert.Equal([q3.Id, q4.Id, q5.Id], afterDelete.Questions.Select(x => x.Id));
            var appended = await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("new after delete")));
            Assert.True(appended.IsSuccess, appended.Error?.Message);
            var appendedQuestion = appended.Data!.Question;

            var view = (await catalog.ListTrashAsync()).Data!;
            var staleRestore = await catalog.RestoreAsync(new(new(NewOperation(), view.Revision - 1), batchTwo.Data!.BatchId));
            Assert.Equal("STALE_VERSION", staleRestore.Error!.Code);
            var restoreTwoCommand = new RestoreCatalogCommand(new(NewOperation(), view.Revision), batchTwo.Data.BatchId);
            var restoreTwo = await catalog.RestoreAsync(restoreTwoCommand);
            Assert.True(restoreTwo.IsSuccess, restoreTwo.Error?.Message);
            Assert.DoesNotContain((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == batchTwo.Data.BatchId);
            var questionAfterFirstRestore = ReadBank(root, created.BankId);
            Assert.Contains(questionAfterFirstRestore.Questions, x => x.Id == q2.Id && x.RevisionId == q2.RevisionId);
            Assert.Contains(questionAfterFirstRestore.Assets, x => x.Id == imageB.Id);

            var viewBeforeRestoreOne = (await catalog.ListTrashAsync()).Data!;
            var restoreOneCommand = new RestoreCatalogCommand(new(NewOperation(), viewBeforeRestoreOne.Revision), batchOne.Data!.BatchId);
            var restoreOne = await catalog.RestoreAsync(restoreOneCommand);
            Assert.True(restoreOne.IsSuccess, restoreOne.Error?.Message);
            var restored = ReadBank(root, created.BankId);
            Assert.Equal([q1.Id, q2.Id, q3.Id, q4.Id, q5.Id, appendedQuestion.Id], restored.Questions.Select(x => x.Id));
            Assert.Equal([q1.RevisionId, q2.RevisionId, q3.RevisionId, q4.RevisionId, q5.RevisionId, appendedQuestion.RevisionId], restored.Questions.Select(x => x.RevisionId));
            foreach (var originalQuestion in originalBank.Questions)
                Assert.Equal(JsonSerializer.Serialize(originalQuestion), JsonSerializer.Serialize(restored.Questions.Single(x => x.Id == originalQuestion.Id)));
            Assert.Contains(restored.Assets, x => x.Id == imageA.Id);
            Assert.Contains(restored.Assets, x => x.Id == imageB.Id);
            var replayDelete = await catalog.DeleteAsync(deleteOne);
            Assert.Equal(batchOne.Data, replayDelete.Data);
            var replayRestore = await catalog.RestoreAsync(restoreOneCommand);
            Assert.True(replayRestore.IsSuccess, replayRestore.Error?.Message);
            Assert.Equal(restoreOne.Data, replayRestore.Data);
            Assert.Empty((await catalog.ListTrashAsync()).Data!.Entries);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task DeletedIdentitiesBlockLegacySaveAndCreateImportWhileParentRestoreKeepsChildBatchSeparate()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog, "Reserved identities", "Original bank");
            var chapter = await CreateChapter(catalog, created.BankId);
            var removedQuestion = (await catalog.CreateQuestionAsync(new(
                new(NewOperation(), await Revision(catalog)), created.BankId, chapter, Single("separately removed")))).Data!.Question;
            var remainingQuestion = (await catalog.CreateQuestionAsync(new(
                new(NewOperation(), await Revision(catalog)), created.BankId, chapter, Single("still active")))).Data!.Question;

            var native = Path.Combine(root, "original.quizbank.json");
            var nativeOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            nativeOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            await File.WriteAllTextAsync(native, JsonSerializer.Serialize(ReadBank(root, created.BankId), nativeOptions));

            var (questionSelection, questionPreview) = await Preview(catalog, Target(CatalogKind.Question, removedQuestion.Id, removedQuestion.RevisionId));
            var questionBatch = await Delete(catalog, questionSelection, questionPreview);
            var legacySave = await app.Library.SaveNodeAsync(new(created.BankId, removedQuestion, null, []));
            Assert.Equal("IMPORT_CONFLICT", legacySave.Error!.Code);

            var stage = await app.Import.StageAsync([new(native)], new());
            Assert.True(stage.IsSuccess, stage.Error?.Message);
            var createConflict = await app.Import.CommitAsync(stage.Data!.StageId, stage.Data.Revision, new(ImportMode.Create));
            Assert.Equal("IMPORT_CONFLICT", createConflict.Error!.Code);

            var (bankSelection, bankPreview) = await Preview(catalog, Target(CatalogKind.Bank, created.BankId));
            var bankBatch = await Delete(catalog, bankSelection, bankPreview);
            var cloneStage = await app.Import.StageAsync([new(native)], new());
            Assert.True(cloneStage.IsSuccess, cloneStage.Error?.Message);
            var clone = await app.Import.CommitAsync(cloneStage.Data!.StageId, cloneStage.Data.Revision, new(ImportMode.Clone));
            Assert.True(clone.IsSuccess, clone.Error?.Message);
            Assert.NotEqual(created.BankId, clone.Data!.BankId);
            var clonedQuestions = (await app.Library.ListQuestionsAsync(new(clone.Data.BankId), new(100))).Data!.Items;
            Assert.Equal(["separately removed", "still active"], clonedQuestions.Select(x => x.Stem));
            Assert.DoesNotContain(clonedQuestions, x => x.Id == removedQuestion.Id || x.Id == remainingQuestion.Id);

            await Restore(catalog, bankBatch.BatchId);
            var restoredParentQuestions = (await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items;
            Assert.Single(restoredParentQuestions);
            Assert.Equal(remainingQuestion.Id, restoredParentQuestions[0].Id);
            Assert.Contains((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == questionBatch.BatchId);

            await Restore(catalog, questionBatch.BatchId);
            var finalQuestions = (await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items;
            Assert.Equal([removedQuestion.Id, remainingQuestion.Id], finalQuestions.Select(x => x.Id));
            Assert.Equal([removedQuestion.RevisionId, remainingQuestion.RevisionId], finalQuestions.Select(x => x.RevisionId));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConcurrentRetriesOfOneDeleteCommitOneBatchAndPreserveTheOriginalReceipt()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog, "Concurrency", "Serialized writes");
            var question = (await catalog.CreateQuestionAsync(new(
                new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("one idempotent delete")))).Data!.Question;
            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Question, question.Id, question.RevisionId));
            var operationId = NewOperation();
            var command = DeleteCommand(selection, preview, operationId);

            var results = await Task.WhenAll(
                Task.Run(() => catalog.DeleteAsync(command)),
                Task.Run(() => catalog.DeleteAsync(command)));

            Assert.All(results, result => Assert.True(result.IsSuccess, result.Error?.Message));
            Assert.Equal(results[0].Data, results[1].Data);
            Assert.Equal(preview.Revision + 1, await Revision(catalog));
            Assert.Single((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Empty((await app.Library.ListQuestionsAsync(new(created.BankId), new(10))).Data!.Items);

            var changedRequest = command with { PreviewToken = "different-token" };
            var conflict = await catalog.DeleteAsync(changedRequest);
            Assert.Equal("OPERATION_CONFLICT", conflict.Error!.Code);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ChildBatchRequiresParentAndGroupTitleConflictsStayRecoverable()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog, "Unique group", "Nested bank");
            var parent = await CreateChapter(catalog, created.BankId);
            var child = await CreateChapter(catalog, created.BankId, parent);
            var childQuestion = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, child, Single("nested child")))).Data!.Question;
            var parentQuestion = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, parent, Single("parent question")))).Data!.Question;

            var (childSelection, childPreview) = await Preview(catalog, Target(CatalogKind.Chapter, child));
            var childBatch = await Delete(catalog, childSelection, childPreview);
            var (parentSelection, parentPreview) = await Preview(catalog, Target(CatalogKind.Chapter, parent));
            var parentBatch = await Delete(catalog, parentSelection, parentPreview);
            var childFirst = await catalog.RestoreAsync(new(new(NewOperation(), await Revision(catalog)), childBatch.BatchId));
            Assert.Equal("TRASH_PARENT_MISSING", childFirst.Error!.Code);
            Assert.Single((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == parentBatch.BatchId);
            await Restore(catalog, parentBatch.BatchId);
            await Restore(catalog, childBatch.BatchId);
            var tree = (await catalog.GetCatalogAsync()).Data!;
            Assert.Contains(tree.Tree.Chapters, x => x.Id == parent && x.ParentId is null);
            Assert.Contains(tree.Tree.Chapters, x => x.Id == child && x.ParentId == parent);
            var restoredQuestions = (await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items;
            Assert.Contains(restoredQuestions, x => x.Id == childQuestion.Id && x.RevisionId == childQuestion.RevisionId);
            Assert.Contains(restoredQuestions, x => x.Id == parentQuestion.Id && x.RevisionId == parentQuestion.RevisionId);

            var export = Path.Combine(root, "before-group-delete.quizbank.json");
            var exported = await app.Export.ExportBankAsync(created.BankId, export);
            Assert.True(exported.IsSuccess, exported.Error?.Message);
            var (groupSelection, groupPreview) = await Preview(catalog, Target(CatalogKind.Group, created.GroupId));
            var groupBatch = await Delete(catalog, groupSelection, groupPreview);
            var stage = await app.Import.StageAsync([new(export)], new());
            Assert.True(stage.IsSuccess, stage.Error?.Message);
            var clone = await app.Import.CommitAsync(stage.Data!.StageId, stage.Data.Revision, new(ImportMode.Clone));
            Assert.True(clone.IsSuccess, clone.Error?.Message);
            Assert.NotEqual(created.BankId, clone.Data!.BankId);
            var conflict = await catalog.RestoreAsync(new(new(NewOperation(), await Revision(catalog)), groupBatch.BatchId));
            Assert.Equal("TRASH_CONFLICT", conflict.Error!.Code);
            Assert.Equal("title", conflict.Error.Field);
            var cloneBank = (await catalog.GetCatalogAsync()).Data!.Tree.Banks.Single(x => x.Id == clone.Data.BankId);
            var cloneGroup = (await catalog.GetCatalogAsync()).Data!.Groups.Single(x => x.Title == cloneBank.GroupTitle);
            var renamed = await catalog.SaveContainerAsync(new(new(NewOperation(), await Revision(catalog)), CatalogKind.Group, cloneGroup.Id, "Clone group"));
            Assert.True(renamed.IsSuccess, renamed.Error?.Message);
            await Restore(catalog, groupBatch.BatchId);
            var restoredTree = (await catalog.GetCatalogAsync()).Data!;
            Assert.Contains(restoredTree.Groups, x => x.Id == created.GroupId && x.Title == "Unique group");
            Assert.Contains(restoredTree.Tree.Banks, x => x.Id == created.BankId);
            Assert.Contains(restoredTree.Tree.Banks, x => x.Id == clone.Data.BankId);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FullDeleteKeepsSessionWrongFavoriteAndStatsThenRestoresAfterRestart()
    {
        var root = NewRoot();
        var package = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-backup.zip");
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog, "History", "Archive bank");
            var image = Asset(await File.ReadAllBytesAsync(ImagePath));
            var question = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("historical question", new(image.Id, "diagram")), [image]))).Data!.Question;
            var started = await app.Practice.StartAsync(new(NewOperation(), created.BankId, new(SelectionScope.All), [QuestionType.Single]));
            Assert.True(started.IsSuccess, started.Error?.Message);
            var favorite = await app.Records.SetFavoriteAsync(question.Id, true, new(FavoriteSourceKind.Session, started.Data!.SessionId));
            Assert.True(favorite.IsSuccess, favorite.Error?.Message);

            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Group, created.GroupId));
            var deleteCommand = DeleteCommand(selection, preview);
            var deleted = await catalog.DeleteAsync(deleteCommand);
            Assert.True(deleted.IsSuccess, deleted.Error?.Message);
            Assert.Empty((await catalog.GetCatalogAsync()).Data!.Tree.Banks);
            Assert.Empty((await catalog.GetCatalogAsync()).Data!.Groups);
            var missingExportPath = Path.Combine(root, "deleted-bank.quizbank.json");
            var missingExport = await app.Export.ExportBankAsync(created.BankId, missingExportPath);
            Assert.Equal("NOT_FOUND", missingExport.Error!.Code);
            Assert.False(File.Exists(missingExportPath));
            Assert.Equal("NOT_FOUND", (await app.Practice.StartAsync(new(NewOperation(), created.BankId, new(SelectionScope.All)))).Error!.Code);
            Assert.Equal("NOT_FOUND", (await app.Practice.GetExamAvailabilityAsync(created.BankId, new(SelectionScope.All))).Error!.Code);
            var statsBefore = await app.Records.GetStatsReportAsync();
            Assert.True(statsBefore.IsSuccess, statsBefore.Error?.Message);
            Assert.Equal("Archive bank", statsBefore.Data!.Sessions.Single().BankTitle);
            Assert.Equal("History", statsBefore.Data.Sessions.Single().Subject);

            var reopenedSession = await app.Practice.OpenAsync(started.Data.SessionId);
            Assert.True(reopenedSession.IsSuccess, reopenedSession.Error?.Message);
            var submitted = await app.Practice.UpdateAsync(new(started.Data.SessionId, NewOperation(), reopenedSession.Data!.Session.Version, 0, PracticeAction.Submit, new(OptionIds: ["B"])));
            Assert.True(submitted.IsSuccess, submitted.Error?.Message);
            Assert.False(submitted.Data!.Feedback!.IsCorrect);
            Assert.Equal(new WrongAddResult(1, 1), (await app.Records.AddWrongAsync(started.Data.SessionId)).Data);
            var wrong = (await app.Records.ListWrongAsync(new(100))).Data!.Items;
            Assert.Single(wrong);
            Assert.Equal(question.RevisionId, wrong[0].RevisionId);
            Assert.Contains(image.Id, wrong[0].Assets!.Select(x => x.Id));
            Assert.True((await app.Records.SetFavoriteAsync(question.Id, false, new(FavoriteSourceKind.Catalog, created.BankId))).IsSuccess);
            Assert.Empty((await app.Records.ListFavoritesAsync(new(100))).Data!.Items);
            Assert.Single((await app.Records.ListWrongAsync(new(100))).Data!.Items);

            var exported = await app.Export.ExportDataAsync(package);
            Assert.True(exported.IsSuccess, exported.Error?.Message);
            var archivedCatalog = Path.Combine(root, "archived-catalog.sqlite");
            using (var zip = ZipFile.OpenRead(package))
            {
                var catalogEntry = Assert.Single(zip.Entries, x => x.FullName.EndsWith("catalog.sqlite", StringComparison.OrdinalIgnoreCase));
                await using var input = catalogEntry.Open();
                await using var output = new FileStream(archivedCatalog, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output);
            }
            using (var backup = new SqliteConnection($"Data Source={archivedCatalog};Mode=ReadOnly;Pooling=False"))
            {
                backup.Open();
                using var query = backup.CreateCommand();
                query.CommandText = "SELECT COUNT(*) FROM catalog_trash WHERE batch_id=$batch";
                query.Parameters.AddWithValue("$batch", deleted.Data!.BatchId);
                Assert.Equal(1L, Convert.ToInt64(query.ExecuteScalar()));
            }

            app.Dispose(); app = null;
            app = QuizApplication.Open(root); catalog = app.FirstRelease!.Catalog;
            var pending = (await catalog.ListTrashAsync()).Data!;
            var entry = Assert.Single(pending.Entries);
            Assert.Equal(deleted.Data!.BatchId, entry.BatchId);
            var restored = await catalog.RestoreAsync(new(new(NewOperation(), pending.Revision), entry.BatchId));
            Assert.True(restored.IsSuccess, restored.Error?.Message);
            Assert.Equal(1, restored.Data!.QuestionCount);
            var restoredQuestion = (await catalog.GetQuestionAsync(question.Id)).Data!.Question;
            Assert.Equal(question.RevisionId, restoredQuestion.RevisionId);
            Assert.Equal(question.Stem, restoredQuestion.Stem);
            Assert.Single((await app.Records.GetStatsReportAsync()).Data!.Sessions);
            Assert.Single((await app.Records.ListWrongAsync(new(100))).Data!.Items);
            Assert.Empty((await app.Records.ListFavoritesAsync(new(100))).Data!.Items);
            Assert.Contains((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == created.BankId);
        }
        finally
        {
            app?.Dispose();
            if (File.Exists(package)) File.Delete(package);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TrashWriteReceiptFailureAndPreCommitCancellationRollBackAllRows()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog);
            var question = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("atomic")))).Data!.Question;
            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Bank, created.BankId));
            var command = DeleteCommand(selection, preview);
            using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False"))
            {
                db.Open(); using var trigger = db.CreateCommand();
                trigger.CommandText = "CREATE TRIGGER fail_trash_receipt BEFORE INSERT ON catalog_operations BEGIN SELECT RAISE(ABORT,'synthetic receipt failure'); END";
                trigger.ExecuteNonQuery();
            }
            var failed = await catalog.DeleteAsync(command);
            Assert.Equal("SAVE_FAILED", failed.Error!.Code);
            Assert.Equal(preview.Revision, await Revision(catalog));
            Assert.Contains((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == created.BankId);
            Assert.Empty((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Equal(question.Id, (await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items.Single().Id);
            using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False"))
            {
                db.Open(); using var drop = db.CreateCommand(); drop.CommandText = "DROP TRIGGER fail_trash_receipt"; drop.ExecuteNonQuery();
            }

            var cancellationSelection = new DeleteSelection(await Revision(catalog), [new(new(CatalogKind.Bank, created.BankId))]);
            var cancellationPreview = await catalog.PreviewDeleteAsync(cancellationSelection);
            var cancellationCommand = DeleteCommand(cancellationSelection, cancellationPreview.Data!);
            using var cancellation = new CancellationTokenSource();
            SetAsyncLocalHook("BeforeTrashCommitTestHook", (Action)(() => cancellation.Cancel()));
            try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.DeleteAsync(cancellationCommand, cancellation.Token)); }
            finally { SetAsyncLocalHook("BeforeTrashCommitTestHook", null); }
            Assert.Equal(cancellationPreview.Data!.Revision, await Revision(catalog));
            Assert.Empty((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Contains((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == created.BankId);

            var deleted = await catalog.DeleteAsync(cancellationCommand);
            Assert.True(deleted.IsSuccess, deleted.Error?.Message);
            var pending = (await catalog.ListTrashAsync()).Data!;
            var restoreCommand = new RestoreCatalogCommand(new(NewOperation(), pending.Revision), deleted.Data!.BatchId);
            using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False"))
            {
                db.Open(); using var trigger = db.CreateCommand();
                trigger.CommandText = "CREATE TRIGGER fail_restore_receipt BEFORE INSERT ON catalog_operations BEGIN SELECT RAISE(ABORT,'synthetic restore receipt failure'); END";
                trigger.ExecuteNonQuery();
            }
            var failedRestore = await catalog.RestoreAsync(restoreCommand);
            Assert.Equal("SAVE_FAILED", failedRestore.Error!.Code);
            Assert.Equal(deleted.Data.Revision, await Revision(catalog));
            Assert.Empty((await catalog.GetCatalogAsync()).Data!.Tree.Banks);
            Assert.Contains((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == deleted.Data.BatchId);
            using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False"))
            {
                db.Open(); using var drop = db.CreateCommand(); drop.CommandText = "DROP TRIGGER fail_restore_receipt"; drop.ExecuteNonQuery();
            }
            var succeeded = await catalog.RestoreAsync(restoreCommand);
            Assert.True(succeeded.IsSuccess, succeeded.Error?.Message);
            Assert.Equal(question.Id, (await app.Library.ListQuestionsAsync(new(created.BankId), new(100))).Data!.Items.Single().Id);
        }
        finally
        {
            SetAsyncLocalHook("BeforeTrashCommitTestHook", null);
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PreviouslyCommittedImportStageReplaysItsReceiptWithoutRestoringDeletedBank()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var bankId = Guid.NewGuid().ToString("D");
            var questionId = Guid.NewGuid().ToString("D");
            var revisionId = Guid.NewGuid().ToString("D");
            var document = new BankDocument("local-quiz-bank", 1, new(bankId, "Stage replay"), [],
                [new(questionId, revisionId, null, 0, QuestionType.Single, "Imported once",
                    [new("A", "correct"), new("B", "wrong")], new(OptionIds: ["A"]), "explanation")], []);
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            var source = Path.Combine(root, "stage-replay.quizbank.json");
            await File.WriteAllTextAsync(source, JsonSerializer.Serialize(document, options));
            var staged = await app.Import.StageAsync([new(source)], new());
            Assert.True(staged.IsSuccess, staged.Error?.Message);
            var committed = await app.Import.CommitAsync(staged.Data!.StageId, staged.Data.Revision, new(ImportMode.Create));
            Assert.True(committed.IsSuccess, committed.Error?.Message);
            Assert.Equal(bankId, committed.Data!.BankId);

            var catalog = app.FirstRelease!.Catalog;
            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Bank, bankId));
            var batch = await Delete(catalog, selection, preview);
            app.Dispose();
            app = QuizApplication.Open(root);

            var replay = await app.Import.CommitAsync(staged.Data.StageId, staged.Data.Revision, new(ImportMode.Create));
            Assert.True(replay.IsSuccess, replay.Error?.Message);
            Assert.True(replay.Data!.AlreadyCommitted);
            Assert.Equal(committed.Data!.BankId, replay.Data.BankId);
            Assert.Equal(committed.Data.QuestionCount, replay.Data.QuestionCount);
            Assert.Equal(committed.Data.ReceiptId, replay.Data.ReceiptId);
            Assert.Equal(committed.Data.TypeCounts.OrderBy(x => x.Key), replay.Data.TypeCounts.OrderBy(x => x.Key));
            Assert.DoesNotContain((await app.Library.ListTreeAsync()).Data!.Banks, x => x.Id == bankId);
            Assert.Contains((await app.FirstRelease!.Catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == batch.BatchId);
            var missingQuestions = await app.Library.ListQuestionsAsync(new(bankId), new(10));
            Assert.True(missingQuestions.IsSuccess, missingQuestions.Error?.Message);
            Assert.Empty(missingQuestions.Data!.Items);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task V4StartupRejectsDamagedTrashJsonAndReleasesWriterLock()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            var prepared = await CreateWholeBankTrashAsync(root); app = prepared.App; var batchId = prepared.BatchId;
            app.Dispose(); app = null;
            ExecuteSql(root, "UPDATE catalog_trash SET payload='{' WHERE batch_id=$batch", batchId);
            Assert.Throws<InvalidDataException>(() => QuizApplication.Open(root));
            AssertWriterLockReleased(root);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V4StartupRejectsMissingAllOrSingleTrashReservation(bool removeAll)
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            var prepared = await CreateWholeBankTrashAsync(root); app = prepared.App; var batchId = prepared.BatchId;
            app.Dispose(); app = null;
            ExecuteSql(root, removeAll
                ? "DELETE FROM catalog_trash_ids WHERE batch_id=$batch"
                : "DELETE FROM catalog_trash_ids WHERE batch_id=$batch AND kind='Bank'", batchId);
            Assert.Throws<InvalidDataException>(() => QuizApplication.Open(root));
            AssertWriterLockReleased(root);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task V4StartupRejectsWrongTrashOwnerAndMissingWholeChapter()
    {
        foreach (var damage in new[] { "owner", "chapter" })
        {
            var root = NewRoot();
            QuizServices? app = null;
            try
            {
                var prepared = await CreateWholeBankTrashAsync(root); app = prepared.App; var batchId = prepared.BatchId;
                app.Dispose(); app = null;
                if (damage == "owner")
                    ExecuteSql(root, "UPDATE catalog_trash_ids SET owner_bank_id=$owner WHERE batch_id=$batch AND kind='Chapter'", batchId, Guid.NewGuid().ToString("D"));
                else
                {
                    var payload = ReadTrashPayload(root, batchId);
                    var chapters = payload["Banks"]![0]!["WholeDocument"]!["Chapters"]!.AsArray();
                    Assert.NotEmpty(chapters);
                    chapters.RemoveAt(0);
                    WriteTrashPayload(root, batchId, payload.ToJsonString());
                }
                Assert.Throws<InvalidDataException>(() => QuizApplication.Open(root));
                AssertWriterLockReleased(root);
            }
            finally
            {
                app?.Dispose();
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task V4StartupRejectsMissingQuestionFromPartialTrashPayload()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog);
            var question = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("partial")))).Data!.Question;
            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Question, question.Id, question.RevisionId));
            var batch = await Delete(catalog, selection, preview);
            app.Dispose(); app = null;
            var payload = ReadTrashPayload(root, batch.BatchId);
            payload["Banks"]![0]!["Questions"]!.AsArray().Clear();
            WriteTrashPayload(root, batch.BatchId, payload.ToJsonString());
            Assert.Throws<InvalidDataException>(() => QuizApplication.Open(root));
            AssertWriterLockReleased(root);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task IgnoreTriggersRollbackDeleteRestoreAndAllowSameOperationReplay()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog);
            var question = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("ignore")))).Data!.Question;
            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Bank, created.BankId));
            var deleteCommand = DeleteCommand(selection, preview, NewOperation());
            var operationBefore = Scalar(root, "SELECT COUNT(*) FROM catalog_operations");
            var identityBefore = Scalar(root, "SELECT COUNT(*) FROM catalog_identities");
            var reservationBefore = Scalar(root, "SELECT COUNT(*) FROM catalog_trash_ids");
            ExecuteSql(root, "CREATE TRIGGER ignore_delete_receipt BEFORE INSERT ON catalog_operations BEGIN SELECT RAISE(IGNORE); END");
            var ignoredDeleteReceipt = await catalog.DeleteAsync(deleteCommand);
            Assert.Equal("SAVE_FAILED", ignoredDeleteReceipt.Error!.Code);
            Assert.Equal(preview.Revision, await Revision(catalog));
            Assert.Contains((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == created.BankId);
            Assert.Empty((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Equal(operationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_operations"));
            Assert.Equal(identityBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_identities"));
            Assert.Equal(reservationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_trash_ids"));
            ExecuteSql(root, "DROP TRIGGER ignore_delete_receipt");
            ExecuteSql(root, "CREATE TRIGGER ignore_identity BEFORE INSERT ON catalog_identities BEGIN SELECT RAISE(IGNORE); END");
            var ignoredDelete = await catalog.DeleteAsync(deleteCommand);
            Assert.Equal("SAVE_FAILED", ignoredDelete.Error!.Code);
            Assert.Equal(preview.Revision, await Revision(catalog));
            Assert.Contains((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == created.BankId);
            Assert.Empty((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Equal(operationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_operations"));
            Assert.Equal(identityBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_identities"));
            Assert.Equal(reservationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_trash_ids"));
            ExecuteSql(root, "DROP TRIGGER ignore_identity");
            var deleted = await catalog.DeleteAsync(deleteCommand);
            Assert.True(deleted.IsSuccess, deleted.Error?.Message);
            Assert.Equal(deleted.Data, (await catalog.DeleteAsync(deleteCommand)).Data);

            var pending = (await catalog.ListTrashAsync()).Data!;
            var restoreCommand = new RestoreCatalogCommand(new(NewOperation(), pending.Revision), deleted.Data!.BatchId);
            var restoreOperationBefore = Scalar(root, "SELECT COUNT(*) FROM catalog_operations");
            var restoreIdentityBefore = Scalar(root, "SELECT COUNT(*) FROM catalog_identities");
            var restoreReservationBefore = Scalar(root, "SELECT COUNT(*) FROM catalog_trash_ids");
            ExecuteSql(root, "CREATE TRIGGER ignore_restore_receipt BEFORE INSERT ON catalog_operations BEGIN SELECT RAISE(IGNORE); END");
            var ignoredReceipt = await catalog.RestoreAsync(restoreCommand);
            Assert.Equal("SAVE_FAILED", ignoredReceipt.Error!.Code);
            Assert.Equal(pending.Revision, await Revision(catalog));
            Assert.Empty((await catalog.GetCatalogAsync()).Data!.Tree.Banks);
            Assert.Contains((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == deleted.Data.BatchId);
            Assert.Equal(restoreOperationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_operations"));
            Assert.Equal(restoreIdentityBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_identities"));
            Assert.Equal(restoreReservationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_trash_ids"));
            ExecuteSql(root, "DROP TRIGGER ignore_restore_receipt");

            ExecuteSql(root, "CREATE TRIGGER ignore_restore_identity BEFORE INSERT ON catalog_identities BEGIN SELECT RAISE(IGNORE); END");
            var ignoredIndex = await catalog.RestoreAsync(restoreCommand);
            Assert.Equal("SAVE_FAILED", ignoredIndex.Error!.Code);
            Assert.Equal(pending.Revision, await Revision(catalog));
            Assert.Empty((await catalog.GetCatalogAsync()).Data!.Tree.Banks);
            Assert.Contains((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == deleted.Data.BatchId);
            Assert.Equal(restoreOperationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_operations"));
            Assert.Equal(restoreIdentityBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_identities"));
            Assert.Equal(restoreReservationBefore, Scalar(root, "SELECT COUNT(*) FROM catalog_trash_ids"));
            ExecuteSql(root, "DROP TRIGGER ignore_restore_identity");

            var restored = await catalog.RestoreAsync(restoreCommand);
            Assert.True(restored.IsSuccess, restored.Error?.Message);
            Assert.Equal(restored.Data, (await catalog.RestoreAsync(restoreCommand)).Data);
            Assert.Equal(question.Id, (await app.Library.ListQuestionsAsync(new(created.BankId), new(10))).Data!.Items.Single().Id);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task NonChoiceMissingAndNullOptionsSurviveImportPracticePreviewDeleteAndRestore()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var bankId = Guid.NewGuid().ToString("D");
            var chapterId = Guid.NewGuid().ToString("D");
            var missingOptions = new QuestionDto(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), chapterId, 0,
                QuestionType.Fill, "{{answer}}", null!, new(Blanks: [new("answer", ["one"])]), "fill explanation");
            var nullOptions = new QuestionDto(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), chapterId, 1,
                QuestionType.Short, "short answer", null!, new(Reference: "reference", Points: [new("p1", "point")]), "short explanation");
            var choice = new QuestionDto(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), chapterId, 2,
                QuestionType.Single, "choice", [new("A", "yes"), new("B", "no")], new(OptionIds: ["A"]), "choice explanation");
            var document = new BankDocument("local-quiz-bank", 1, new(bankId, "Options compatibility", "Compat Group"),
                [new(chapterId, null, "Chapter", 0)], [missingOptions, nullOptions, choice], []);
            var serialization = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            serialization.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            var input = JsonNode.Parse(JsonSerializer.Serialize(document, serialization))!.AsObject();
            input["questions"]!.AsArray()[0]!.AsObject().Remove("options");
            var inputPath = Path.Combine(root, "compat.quizbank.json");
            await File.WriteAllTextAsync(inputPath, input.ToJsonString(), System.Text.Encoding.UTF8);
            var staged = await app.Import.StageAsync([new(inputPath)], new());
            Assert.True(staged.IsSuccess, staged.Error?.Message);
            Assert.True(staged.Data!.CanCommit, string.Join("; ", staged.Data.Issues.Select(x => x.Message)));
            var committed = await app.Import.CommitAsync(staged.Data.StageId, staged.Data.Revision, new(ImportMode.Create));
            Assert.True(committed.IsSuccess, committed.Error?.Message);
            bankId = committed.Data!.BankId;
            var catalog = app.FirstRelease!.Catalog;
            var originalBank = ReadBank(root, bankId);
            Assert.Null(originalBank.Questions.Single(x => x.Type == QuestionType.Fill).Options);
            Assert.Null(originalBank.Questions.Single(x => x.Type == QuestionType.Short).Options);

            var practice = await app.Practice.StartAsync(new(NewOperation(), bankId, new(SelectionScope.All)));
            Assert.True(practice.IsSuccess, practice.Error?.Message);
            Assert.Equal(3, practice.Data!.Total);
            for (var index = 0; index < practice.Data.Total; index++)
                Assert.NotNull((await app.Practice.GetItemAsync(practice.Data.SessionId, index)).Data!.Prompt.Options);
            Assert.True((await app.Practice.OpenAsync(practice.Data.SessionId)).IsSuccess);

            var choiceAfterImport = originalBank.Questions.Single(x => x.Type == QuestionType.Single);
            var (questionSelection, questionPreview) = await Preview(catalog, Target(CatalogKind.Question, choiceAfterImport.Id, choiceAfterImport.RevisionId));
            var questionBatch = await Delete(catalog, questionSelection, questionPreview);
            await Restore(catalog, questionBatch.BatchId);
            var groupId = (await catalog.GetCatalogAsync()).Data!.Groups.Single(x => x.Title == "Compat Group").Id;
            var (chapterSelection, chapterPreview) = await Preview(catalog, Target(CatalogKind.Chapter, chapterId));
            var chapterBatch = await Delete(catalog, chapterSelection, chapterPreview);
            await Restore(catalog, chapterBatch.BatchId);
            var (bankSelection, bankPreview) = await Preview(catalog, Target(CatalogKind.Bank, bankId));
            var bankBatch = await Delete(catalog, bankSelection, bankPreview);
            await Restore(catalog, bankBatch.BatchId);
            var (groupSelection, groupPreview) = await Preview(catalog, Target(CatalogKind.Group, groupId));
            var groupBatch = await Delete(catalog, groupSelection, groupPreview);
            await Restore(catalog, groupBatch.BatchId);
            Assert.Equal(JsonSerializer.Serialize(originalBank), JsonSerializer.Serialize(ReadBank(root, bankId)));

            var invalidChoice = document with
            {
                Bank = document.Bank with { Id = Guid.NewGuid().ToString("D"), Title = "Invalid choice options" },
                Questions = [choice with { Id = Guid.NewGuid().ToString("D"), RevisionId = Guid.NewGuid().ToString("D"), Options = null! }]
            };
            var invalidPath = Path.Combine(root, "invalid-choice.quizbank.json");
            await File.WriteAllTextAsync(invalidPath, JsonSerializer.Serialize(invalidChoice, serialization), System.Text.Encoding.UTF8);
            var invalidStage = await app.Import.StageAsync([new(invalidPath)], new());
            Assert.True(invalidStage.IsSuccess, invalidStage.Error?.Message);
            Assert.False(invalidStage.Data!.CanCommit);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TrashPreviewUsesListOrderWhileRestoreUsesOriginalArraySlots()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog);
            for (var index = 0; index < 4; index++)
                Assert.True((await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("same order " + index)))).IsSuccess);
            var original = ReadBank(root, created.BankId);
            var arrayOrder = original.Questions.OrderByDescending(x => x.Id, StringComparer.Ordinal).Select(x => x with { Order = 4 }).ToArray();
            var updated = original with { Questions = arrayOrder };
            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False"))
            {
                db.Open(); using var write = db.CreateCommand();
                write.CommandText = "UPDATE banks SET body=$body WHERE id=$id";
                write.Parameters.AddWithValue("$body", JsonSerializer.Serialize(updated, json));
                write.Parameters.AddWithValue("$id", created.BankId);
                Assert.Equal(1, write.ExecuteNonQuery());
            }
            var targets = arrayOrder.Select(x => Target(CatalogKind.Question, x.Id, x.RevisionId)).ToArray();
            var (selection, preview) = await Preview(catalog, targets);
            var listedOrder = arrayOrder.OrderBy(x => x.Order).ThenBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).ToArray();
            Assert.Equal(listedOrder, preview.Scope.Objects.Select(x => x.Node.Id));
            var batch = await Delete(catalog, selection, preview);
            await Restore(catalog, batch.BatchId);
            Assert.Equal(arrayOrder.Select(x => x.Id), ReadBank(root, created.BankId).Questions.Select(x => x.Id));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ActiveRootBankStatisticsDoNotUseItsOldTrashGroupName()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog, "Alpha", "Stats bank");
            var keep = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("keep")))).Data!.Question;
            var removed = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("remove")))).Data!.Question;
            var session = await app.Practice.StartAsync(new(NewOperation(), created.BankId, new(SelectionScope.All), [QuestionType.Single]));
            Assert.True(session.IsSuccess, session.Error?.Message);
            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Question, removed.Id, removed.RevisionId));
            await Delete(catalog, selection, preview);
            var move = new MoveNodesCommand(new(NewOperation(), await Revision(catalog)), [new(CatalogKind.Bank, created.BankId)], null, new());
            Assert.True((await catalog.MoveNodesAsync(move)).IsSuccess);
            var report = await app.Records.GetStatsReportAsync();
            Assert.True(report.IsSuccess, report.Error?.Message);
            Assert.Null(report.Data!.Sessions.Single(x => x.Id == session.Data!.SessionId).Subject);
            Assert.Contains((await app.Library.ListQuestionsAsync(new(created.BankId), new(10))).Data!.Items, x => x.Id == keep.Id);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task UnstarValidatesSessionAndAllowsMissingCatalogSourceSnapshot()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var created = await CreateGroupedBank(catalog);
            var question = (await catalog.CreateQuestionAsync(new(new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("favorite")))).Data!.Question;
            var started = await app.Practice.StartAsync(new(NewOperation(), created.BankId, new(SelectionScope.All), [QuestionType.Single]));
            Assert.True(started.IsSuccess, started.Error?.Message);
            Assert.True((await app.Records.SetFavoriteAsync(question.Id, true, new(FavoriteSourceKind.Session, started.Data!.SessionId))).IsSuccess);
            var invalidSession = await app.Records.SetFavoriteAsync(question.Id, false, new(FavoriteSourceKind.Session, Guid.NewGuid().ToString("D")));
            Assert.Equal("NOT_FOUND", invalidSession.Error!.Code);
            Assert.Single((await app.Records.ListFavoritesAsync(new(10))).Data!.Items);

            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Group, created.GroupId));
            var batch = await Delete(catalog, selection, preview);
            Assert.True((await app.Records.SetFavoriteAsync(question.Id, false, new(FavoriteSourceKind.Catalog, created.BankId))).IsSuccess);
            Assert.Empty((await app.Records.ListFavoritesAsync(new(10))).Data!.Items);
            Assert.Contains((await catalog.ListTrashAsync()).Data!.Entries, x => x.BatchId == batch.BatchId);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TrashIntegrityAllowsCrossKindIdsAndEqualBankSlotsInDifferentGroups()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var sharedId = Guid.NewGuid().ToString("D");
            var bank = new BankDocument("local-quiz-bank", 1, new(sharedId, "Cross-kind bank", "Shared A"),
                [new(sharedId, null, "Cross-kind chapter", 0)],
                [new(sharedId, Guid.NewGuid().ToString("D"), sharedId, 0, QuestionType.Single, "Cross-kind question",
                    [new("A", "yes"), new("B", "no")], new(OptionIds: ["A"]), "explanation")], []);
            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            var path = Path.Combine(root, "cross-kind.quizbank.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(bank, json), System.Text.Encoding.UTF8);
            var stage = await app.Import.StageAsync([new(path)], new());
            Assert.True(stage.IsSuccess, stage.Error?.Message);
            Assert.True(stage.Data!.CanCommit, string.Join("; ", stage.Data.Issues.Select(x => x.Message)));
            var imported = await app.Import.CommitAsync(stage.Data.StageId, stage.Data.Revision, new(ImportMode.Create));
            Assert.True(imported.IsSuccess, imported.Error?.Message);
            Assert.Equal(sharedId, imported.Data!.BankId);

            var second = await CreateGroupedBank(catalog, "Shared B", "Same ordinal");
            var (selection, preview) = await Preview(catalog, Target(CatalogKind.Bank, sharedId));
            var batch = await Delete(catalog, selection, preview);
            app.Dispose(); app = null;
            app = QuizApplication.Open(root);
            catalog = app.FirstRelease!.Catalog;
            Assert.Contains((await catalog.GetCatalogAsync()).Data!.Tree.Banks, x => x.Id == second.BankId);
            await Restore(catalog, batch.BatchId);
            var restored = ReadBank(root, sharedId);
            Assert.Equal(sharedId, restored.Bank.Id);
            Assert.Equal(sharedId, Assert.Single(restored.Chapters).Id);
            Assert.Equal(sharedId, Assert.Single(restored.Questions).Id);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FullBankWithReplacedQuestionReopensAndEnforcesCapacityOnRestore()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            var bankId = Guid.NewGuid().ToString("D");
            var questions = Enumerable.Range(0, 20_000).Select(index => new
            {
                id = Guid.NewGuid().ToString("D"),
                revisionId = Guid.NewGuid().ToString("D"),
                order = index,
                type = "single",
                stem = $"Capacity question {index}",
                options = new[] { new { id = "A", text = "Yes" }, new { id = "B", text = "No" } },
                answer = new { optionIds = new[] { "A" } },
                explanation = "synthetic"
            }).ToArray();
            var file = Path.Combine(root, "capacity.quizbank.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                format = "local-quiz-bank",
                schemaVersion = 1,
                bank = new { id = bankId, title = "Capacity" },
                chapters = Array.Empty<object>(),
                questions,
                assets = Array.Empty<object>()
            }));

            string deletedBatchId;
            string replacementBatchId;
            string restoreOperationId;
            var replacement = (QuestionDto?)null;
            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var stageResult = await app.Import.StageAsync([new(file)], new());
            Assert.True(stageResult.IsSuccess, stageResult.Error?.Message);
            var stage = stageResult.Data!;
            Assert.True(stage.CanCommit, string.Join("; ", stage.Issues.Select(x => x.Message)));
            var imported = await app.Import.CommitAsync(stage.StageId, stage.Revision,
                new(ImportMode.Create, stage.Issues.Select(x => x.Id).ToArray()));
            Assert.True(imported.IsSuccess, imported.Error?.Message);
            Assert.Equal(20_000, imported.Data!.QuestionCount);

            var firstQuestion = questions[0];
            var (deleteSelection, deletePreview) = await Preview(catalog,
                Target(CatalogKind.Question, firstQuestion.id, firstQuestion.revisionId));
            deletedBatchId = (await Delete(catalog, deleteSelection, deletePreview)).BatchId;
            var added = await catalog.CreateQuestionAsync(new(
                new(NewOperation(), await Revision(catalog)), bankId, null, Single("Replacement question")));
            Assert.True(added.IsSuccess, added.Error?.Message);
            replacement = added.Data!.Question;
            Assert.Equal(20_000, ReadBank(root, bankId).Questions.Count);
            app.Dispose();
            app = null;

            app = QuizApplication.Open(root);
            catalog = app.FirstRelease!.Catalog;
            var view = (await catalog.ListTrashAsync()).Data!;
            Assert.Equal(deletedBatchId, Assert.Single(view.Entries).BatchId);
            var beforeRestoreRevision = view.Revision;
            var beforeRestoreBank = ReadBank(root, bankId);
            var beforeRestorePayload = ReadTrashPayload(root, deletedBatchId).ToJsonString();
            var beforeRestoreOperations = Scalar(root, "SELECT COUNT(*) FROM catalog_operations");
            restoreOperationId = NewOperation();
            var overCapacityRestore = await catalog.RestoreAsync(
                new(new(restoreOperationId, view.Revision), deletedBatchId));
            Assert.False(overCapacityRestore.IsSuccess);
            Assert.Equal("TRASH_CONFLICT", overCapacityRestore.Error!.Code);
            Assert.Equal(beforeRestoreRevision, await Revision(catalog));
            Assert.Equal(beforeRestoreOperations, Scalar(root, "SELECT COUNT(*) FROM catalog_operations"));
            Assert.Equal(beforeRestorePayload, ReadTrashPayload(root, deletedBatchId).ToJsonString());
            var afterFailedRestore = ReadBank(root, bankId);
            Assert.Equal(20_000, afterFailedRestore.Questions.Count);
            Assert.DoesNotContain(afterFailedRestore.Questions, x => x.Id == firstQuestion.id);
            Assert.Contains(afterFailedRestore.Questions, x => x.Id == replacement!.Id && x.Stem == "Replacement question");

            var (replacementSelection, replacementPreview) = await Preview(catalog,
                Target(CatalogKind.Question, replacement!.Id, replacement.RevisionId));
            replacementBatchId = (await Delete(catalog, replacementSelection, replacementPreview)).BatchId;
            var retryView = (await catalog.ListTrashAsync()).Data!;
            var restored = await catalog.RestoreAsync(
                new(new(restoreOperationId, retryView.Revision), deletedBatchId));
            Assert.True(restored.IsSuccess, restored.Error?.Message);
            Assert.Equal(20_000, ReadBank(root, bankId).Questions.Count);
            var restoredQuestion = Assert.Single(ReadBank(root, bankId).Questions, x => x.Id == firstQuestion.id);
            Assert.Equal(firstQuestion.revisionId, restoredQuestion.RevisionId);
            Assert.Equal(firstQuestion.stem, restoredQuestion.Stem);
            Assert.Equal(beforeRestoreOperations + 2, Scalar(root, "SELECT COUNT(*) FROM catalog_operations"));

            app.Dispose();
            app = null;
            app = QuizApplication.Open(root);
            catalog = app.FirstRelease!.Catalog;
            var reopenedBank = ReadBank(root, bankId);
            Assert.Equal(20_000, reopenedBank.Questions.Count);
            var reopenedQuestion = Assert.Single(reopenedBank.Questions, x => x.Id == firstQuestion.id);
            Assert.Equal(firstQuestion.revisionId, reopenedQuestion.RevisionId);
            Assert.Equal(firstQuestion.stem, reopenedQuestion.Stem);
            var remainingBatch = Assert.Single((await catalog.ListTrashAsync()).Data!.Entries);
            Assert.Equal(replacementBatchId, remainingBatch.BatchId);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
    private static async Task<(QuizServices App, string BatchId)> CreateWholeBankTrashAsync(string root)
    {
        var app = QuizApplication.Open(root);
        var catalog = app.FirstRelease!.Catalog;
        var created = await CreateGroupedBank(catalog, "Integrity", "Trash bank");
        await CreateChapter(catalog, created.BankId);
        var question = await catalog.CreateQuestionAsync(new(
            new(NewOperation(), await Revision(catalog)), created.BankId, null, Single("integrity question")));
        Assert.True(question.IsSuccess, question.Error?.Message);
        var (selection, preview) = await Preview(catalog, Target(CatalogKind.Bank, created.BankId));
        var batch = await Delete(catalog, selection, preview);
        return (app, batch.BatchId);
    }

    private static void ExecuteSql(string root, string sql, string? batchId = null, string? ownerId = null)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open(); using var command = db.CreateCommand(); command.CommandText = sql;
        if (batchId is not null) command.Parameters.AddWithValue("$batch", batchId);
        if (ownerId is not null) command.Parameters.AddWithValue("$owner", ownerId);
        command.ExecuteNonQuery();
    }

    private static long Scalar(string root, string sql)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open(); using var command = db.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static JsonNode ReadTrashPayload(string root, string batchId)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open(); using var command = db.CreateCommand();
        command.CommandText = "SELECT payload FROM catalog_trash WHERE batch_id=$batch";
        command.Parameters.AddWithValue("$batch", batchId);
        return JsonNode.Parse((string)command.ExecuteScalar()!)!;
    }

    private static void WriteTrashPayload(string root, string batchId, string payload)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open(); using var command = db.CreateCommand();
        command.CommandText = "UPDATE catalog_trash SET payload=$payload WHERE batch_id=$batch";
        command.Parameters.AddWithValue("$payload", payload); command.Parameters.AddWithValue("$batch", batchId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static void AssertWriterLockReleased(string root)
    {
        using var writerLock = new FileStream(Path.Combine(root, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static void SetAsyncLocalHook(string fieldName, Delegate? callback)
    {
        var type = typeof(QuizApplication).Assembly.GetType("QuizApp.Core.Services", throwOnError: true)!;
        var field = type.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)!;
        var local = field.GetValue(null)!;
        local.GetType().GetProperty("Value")!.SetValue(local, callback);
    }
}
