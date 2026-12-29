using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class CatalogCompatibilityTests
{
    private static string NewId() => Guid.NewGuid().ToString("D");

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuizApp.Core.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static QuestionDto Question(string stem, int order = 0, QuestionType type = QuestionType.Single)
        => new(NewId(), NewId(), null, order, type, stem,
            [new("A", "yes"), new("B", "no")], new(OptionIds: ["A"]), "explanation");

    private static BankDocument Document(string title, string? groupTitle, params QuestionDto[] questions)
        => new("local-quiz-bank", 1, new(NewId(), title, groupTitle), [], questions, []);

    private static JsonSerializerOptions BankJsonOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static async Task<ImportReceipt> ImportBankAsync(QuizServices app, string root, BankDocument document)
    {
        var path = Path.Combine(root, $"{Guid.NewGuid():N}.quizbank.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(document, BankJsonOptions()));
        var staged = await app.Import.StageAsync([new(path)], new());
        Assert.True(staged.IsSuccess, staged.Error?.Message);
        var preview = staged.Data!;
        Assert.True(preview.CanCommit, string.Join("; ", preview.Issues.Select(x => x.Message)));
        var result = await app.Import.CommitAsync(preview.StageId, preview.Revision,
            new(ImportMode.Create, preview.Issues.Select(x => x.Id).ToArray()));
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Data!;
    }

    private static T Data<T>(Result<T> result)
    {
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Data!;
    }

    private static async Task<long> Revision(ICatalogEditor catalog)
        => Data(await catalog.GetCatalogAsync()).Revision;

    private static DeleteTarget Target(CatalogKind kind, string id, string? revisionId = null)
        => new(new(kind, id), revisionId);

    private static async Task<(DeleteSelection Selection, DeletePreview Preview)> PreviewAsync(
        ICatalogEditor catalog, DeleteTarget target)
    {
        var snapshot = Data(await catalog.GetCatalogAsync());
        var selection = new DeleteSelection(snapshot.Revision, [target]);
        var preview = Data(await catalog.PreviewDeleteAsync(selection));
        return (selection, preview);
    }

    private static async Task<TrashWriteResult> DeleteAsync(
        ICatalogEditor catalog, DeleteSelection selection, DeletePreview preview)
        => Data(await catalog.DeleteAsync(new(new(NewId(), preview.Revision), selection, preview.PreviewToken)));

    private static string ReadBankBody(string root, string bankId)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT body FROM banks WHERE id=$id";
        command.Parameters.AddWithValue("$id", bankId);
        return (string)command.ExecuteScalar()!;
    }

    private static BankDocument ReadBank(string root, string bankId)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return JsonSerializer.Deserialize<BankDocument>(ReadBankBody(root, bankId), options)!;
    }

    private static void WriteBankBody(string root, string bankId, string body)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE banks SET body=$body WHERE id=$id";
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$id", bankId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static long Scalar(string root, string sql)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string CatalogHash(string root)
        => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "catalog.sqlite"))));

    private static string PropertyName(JsonObject value, string name)
        => value.Select(x => x.Key).Single(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));

    private static JsonNode? Property(JsonNode value, string name)
        => value.AsObject()[PropertyName(value.AsObject(), name)];

    private static void SetProperty(JsonObject value, string name, JsonNode? node)
        => value[PropertyName(value, name)] = node;

    private static JsonNode? ReadTrashPayload(string root, string batchId)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT payload FROM catalog_trash WHERE batch_id=$batch";
        command.Parameters.AddWithValue("$batch", batchId);
        return JsonNode.Parse((string)command.ExecuteScalar()!);
    }

    private static void WriteTrashPayload(string root, string batchId, JsonNode payload)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE catalog_trash SET payload=$payload WHERE batch_id=$batch";
        command.Parameters.AddWithValue("$payload", payload.ToJsonString());
        command.Parameters.AddWithValue("$batch", batchId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static void AssertWriterLockReleased(string root)
    {
        using var writerLock = new FileStream(Path.Combine(root, ".writer.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    private static JsonNode EnumInput()
        => JsonNode.Parse(JsonSerializer.Serialize(Document("bad enum", null, Question("candidate")), BankJsonOptions()))!;

    [Theory]
    [InlineData(999)]
    [InlineData("999")]
    public async Task ImportAndDraftRejectUndefinedQuestionType(object rawType)
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            var input = EnumInput();
            var questionArray = Property(input, "questions")!.AsArray();
            var question = questionArray[0]!.AsObject();
            var typeValue = rawType switch
            {
                int number => JsonValue.Create(number),
                string text => JsonValue.Create(text),
                _ => throw new InvalidOperationException("unexpected theory value")
            };
            SetProperty(question, "type", typeValue);
            var inputPath = Path.Combine(root, "unknown-type.quizbank.json");
            await File.WriteAllTextAsync(inputPath, input.ToJsonString());

            app = QuizApplication.Open(root);
            var staged = await app.Import.StageAsync([new(inputPath)], new());
            if (!staged.IsSuccess)
            {
                Assert.True(new[] { "VALIDATION_FAILED", "UNSUPPORTED_FORMAT" }.Contains(staged.Error!.Code));
                Assert.Equal(0, Scalar(root, "SELECT COUNT(*) FROM banks"));
                return;
            }

            var preview = staged.Data!;
            Assert.False(preview.CanCommit);
            Assert.Contains(preview.Issues, issue => issue.Field == "type");
            var draftQuestion = preview.Questions.Single().Question!;
            var draft = await app.Import.UpdateDraftAsync(preview.StageId, preview.Revision, draftQuestion.Id,
                new(draftQuestion with { Type = (QuestionType)999 }));
            Assert.False(draft.IsSuccess);
            Assert.Equal("VALIDATION_FAILED", draft.Error!.Code);
            Assert.Equal("type", draft.Error.Field);

            var commit = await app.Import.CommitAsync(preview.StageId, preview.Revision, new(ImportMode.Create));
            Assert.False(commit.IsSuccess);
            Assert.Equal("VALIDATION_FAILED", commit.Error!.Code);
            Assert.Equal(0, Scalar(root, "SELECT COUNT(*) FROM banks"));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ImportCommitRevalidatesQuestionTypeInsteadOfTrustingCanCommit()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var inputPath = Path.Combine(root, "valid.quizbank.json");
            await File.WriteAllTextAsync(inputPath,
                JsonSerializer.Serialize(Document("valid", null, Question("valid")), BankJsonOptions()));
            var staged = Data(await app.Import.StageAsync([new(inputPath)], new()));
            Assert.True(staged.CanCommit);

            var field = app.Library.GetType().GetField("staged", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            var cache = Assert.IsType<Dictionary<string, ImportPreview>>(field!.GetValue(app.Library));
            var cached = cache[staged.StageId];
            var invalidQuestions = cached.Questions.Select(item => item with
            {
                Question = item.Question! with { Type = (QuestionType)999 },
                Issues = []
            }).ToArray();
            cache[staged.StageId] = cached with { Questions = invalidQuestions, Issues = [], CanCommit = true };

            var commit = await app.Import.CommitAsync(staged.StageId, staged.Revision, new(ImportMode.Create));
            Assert.False(commit.IsSuccess);
            Assert.Equal("VALIDATION_FAILED", commit.Error!.Code);
            Assert.Equal(0, Scalar(root, "SELECT COUNT(*) FROM banks"));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task LegacyUndefinedQuestionRemainsReadableAndCorrectableWithoutPoisoningTrash()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var legacyChapter = new ChapterDto(NewId(), null, "Legacy chapter", 0);
            var legacyQuestion = Question("legacy question", 0) with { ChapterId = legacyChapter.Id };
            var otherQuestion = Question("other legacy question", 1);
            var legacyReceipt = await ImportBankAsync(app, root,
                Document("Legacy bank", "Shared", legacyQuestion, otherQuestion) with { Chapters = [legacyChapter] });
            var normalQuestion = Question("normal bank question");
            var normalReceipt = await ImportBankAsync(app, root, Document("Normal bank", "Shared", normalQuestion));
            app.Dispose();
            app = null;

            var legacyBody = JsonNode.Parse(ReadBankBody(root, legacyReceipt.BankId))!;
            var questions = Property(legacyBody, "Questions")!.AsArray();
            var legacyNode = questions.Single(item =>
                string.Equals((string?)Property(item!, "Id"), legacyQuestion.Id, StringComparison.Ordinal))!.AsObject();
            SetProperty(legacyNode, "Type", JsonValue.Create(999));
            WriteBankBody(root, legacyReceipt.BankId, legacyBody.ToJsonString());

            app = QuizApplication.Open(root);
            var catalog = app.FirstRelease!.Catalog;
            var loaded = Data(await app.Library.ListQuestionsAsync(new(legacyReceipt.BankId), new(20)));
            var unknown = Assert.Single(loaded.Items, item => item.Id == legacyQuestion.Id);
            Assert.Equal((QuestionType)999, unknown.Type);
            Assert.Single(Data(await app.Library.ListQuestionsAsync(new(normalReceipt.BankId), new(20))).Items);

            var invalidContent = new QuestionContent((QuestionType)999, "invalid create",
                [new("A", "one"), new("B", "two")], new(OptionIds: ["A"]), "explanation");
            var invalidCreate = await catalog.CreateQuestionAsync(new(
                new(NewId(), await Revision(catalog)), legacyReceipt.BankId, null, invalidContent));
            Assert.False(invalidCreate.IsSuccess);
            Assert.Equal("VALIDATION_FAILED", invalidCreate.Error!.Code);
            var invalidSave = await app.Library.SaveNodeAsync(new(legacyReceipt.BankId,
                Question("invalid save", 9, (QuestionType)999)));
            Assert.False(invalidSave.IsSuccess);
            Assert.Equal("VALIDATION_FAILED", invalidSave.Error!.Code);
            var invalidEdit = await app.Library.SaveNodeAsync(new(legacyReceipt.BankId, unknown, unknown.RevisionId));
            Assert.False(invalidEdit.IsSuccess);
            Assert.Equal("VALIDATION_FAILED", invalidEdit.Error!.Code);

            var added = await catalog.CreateQuestionAsync(new(
                new(NewId(), await Revision(catalog)), legacyReceipt.BankId, null,
                new(QuestionType.Single, "new valid question", [new("A", "one"), new("B", "two")],
                    new(OptionIds: ["A"]), "explanation")));
            Assert.True(added.IsSuccess, added.Error?.Message);

            var beforeRevision = await Revision(catalog);
            var beforeLegacy = ReadBankBody(root, legacyReceipt.BankId);
            var beforeNormal = ReadBankBody(root, normalReceipt.BankId);
            var beforeHash = CatalogHash(root);
            var beforeOperations = Scalar(root, "SELECT COUNT(*) FROM catalog_operations");
            var beforeBatches = Scalar(root, "SELECT COUNT(*) FROM catalog_trash");
            async Task RejectUnsafeDelete(DeleteTarget target)
            {
                var (selection, preview) = await PreviewAsync(catalog, target);
                var result = await catalog.DeleteAsync(new(new(NewId(), preview.Revision), selection, preview.PreviewToken));
                Assert.False(result.IsSuccess);
                Assert.Equal("DATA_CORRUPT", result.Error!.Code);
                Assert.Equal(beforeRevision, await Revision(catalog));
                Assert.Equal(beforeLegacy, ReadBankBody(root, legacyReceipt.BankId));
                Assert.Equal(beforeNormal, ReadBankBody(root, normalReceipt.BankId));
                Assert.Equal(beforeHash, CatalogHash(root));
                Assert.Equal(beforeOperations, Scalar(root, "SELECT COUNT(*) FROM catalog_operations"));
                Assert.Equal(beforeBatches, Scalar(root, "SELECT COUNT(*) FROM catalog_trash"));
            }

            await RejectUnsafeDelete(Target(CatalogKind.Question, unknown.Id, unknown.RevisionId));
            await RejectUnsafeDelete(Target(CatalogKind.Chapter, legacyChapter.Id));
            await RejectUnsafeDelete(Target(CatalogKind.Bank, legacyReceipt.BankId));
            var sharedGroup = Assert.Single(Data(await catalog.GetCatalogAsync()).Groups);
            await RejectUnsafeDelete(Target(CatalogKind.Group, sharedGroup.Id));
            Assert.Single(Data(await app.Library.ListQuestionsAsync(new(normalReceipt.BankId), new(20))).Items);

            var corrected = await app.Library.SaveNodeAsync(new(legacyReceipt.BankId,
                unknown with { Type = QuestionType.Single }, unknown.RevisionId));
            Assert.True(corrected.IsSuccess, corrected.Error?.Message);
            Assert.Equal(QuestionType.Single, corrected.Data!.Type);

            var (selection, preview) = await PreviewAsync(catalog, Target(CatalogKind.Bank, normalReceipt.BankId));
            var removed = await DeleteAsync(catalog, selection, preview);
            var trash = Data(await catalog.ListTrashAsync());
            var restored = await catalog.RestoreAsync(new(new(NewId(), trash.Revision), removed.BatchId));
            Assert.True(restored.IsSuccess, restored.Error?.Message);

            app.Dispose();
            app = null;
            app = QuizApplication.Open(root);
            catalog = app.FirstRelease!.Catalog;
            Assert.Equal(2, Data(await catalog.GetCatalogAsync()).Tree.Banks.Count);
            Assert.Equal(QuestionType.Single,
                Assert.Single(Data(await app.Library.ListQuestionsAsync(new(legacyReceipt.BankId), new(20))).Items,
                    item => item.Id == legacyQuestion.Id).Type);
            Assert.Single(Data(await app.Library.ListQuestionsAsync(new(normalReceipt.BankId), new(20))).Items);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(true, 999)]
    [InlineData(true, "999")]
    [InlineData(false, 999)]
    [InlineData(false, "999")]
    public async Task UnknownQuestionTypeInWholeOrPartialTrashIsControlledCorruption(bool wholeBank, object rawType)
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var question = Question("trash enum");
            var receipt = await ImportBankAsync(app, root, Document("Trash enum", null, question));
            var catalog = app.FirstRelease!.Catalog;
            var target = wholeBank
                ? Target(CatalogKind.Bank, receipt.BankId)
                : Target(CatalogKind.Question, question.Id, question.RevisionId);
            var (selection, preview) = await PreviewAsync(catalog, target);
            var batch = await DeleteAsync(catalog, selection, preview);
            var payload = ReadTrashPayload(root, batch.BatchId)!;
            var bankNode = Property(payload, "Banks")!.AsArray()[0]!;
            var documentNode = wholeBank ? Property(bankNode, "WholeDocument")! : bankNode;
            var questionNode = Property(documentNode, "Questions")!.AsArray()[0]!.AsObject();
            var typeValue = rawType switch
            {
                int number => JsonValue.Create(number),
                string text => JsonValue.Create(text),
                _ => throw new InvalidOperationException("unexpected theory value")
            };
            SetProperty(questionNode, "Type", typeValue);
            WriteTrashPayload(root, batch.BatchId, payload);
            var damagedHash = CatalogHash(root);

            var trash = Data(await catalog.ListTrashAsync());
            var restore = await catalog.RestoreAsync(new(new(NewId(), trash.Revision), batch.BatchId));
            Assert.False(restore.IsSuccess);
            Assert.Equal("DATA_CORRUPT", restore.Error!.Code);
            Assert.Equal(damagedHash, CatalogHash(root));
            app.Dispose();
            app = null;

            Assert.Throws<InvalidDataException>(() => QuizApplication.Open(root));
            AssertWriterLockReleased(root);
            Assert.Equal(damagedHash, CatalogHash(root));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task NullQuestionInWholeSnapshotIsControlledCorruption()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var question = Question("null snapshot question");
            var receipt = await ImportBankAsync(app, root, Document("Null snapshot", null, question));
            var catalog = app.FirstRelease!.Catalog;
            var (selection, preview) = await PreviewAsync(catalog, Target(CatalogKind.Bank, receipt.BankId));
            var batch = await DeleteAsync(catalog, selection, preview);
            var payload = ReadTrashPayload(root, batch.BatchId)!;
            var questionArray = Property(Property(Property(payload, "Banks")!.AsArray()[0]!, "WholeDocument")!, "Questions")!.AsArray();
            questionArray[0] = null;
            WriteTrashPayload(root, batch.BatchId, payload);
            var damagedHash = CatalogHash(root);

            var trash = Data(await catalog.ListTrashAsync());
            var restore = await catalog.RestoreAsync(new(new(NewId(), trash.Revision), batch.BatchId));
            Assert.False(restore.IsSuccess);
            Assert.Equal("DATA_CORRUPT", restore.Error!.Code);
            Assert.Equal(damagedHash, CatalogHash(root));
            app.Dispose();
            app = null;

            Assert.Throws<InvalidDataException>(() => QuizApplication.Open(root));
            AssertWriterLockReleased(root);
            Assert.Equal(damagedHash, CatalogHash(root));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task NullOptionInPartialTrashIsControlledCorruption()
    {
        var root = NewRoot();
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var question = Question("null partial option");
            var receipt = await ImportBankAsync(app, root, Document("Null partial", null, question));
            var catalog = app.FirstRelease!.Catalog;
            var (selection, preview) = await PreviewAsync(catalog,
                Target(CatalogKind.Question, question.Id, question.RevisionId));
            var batch = await DeleteAsync(catalog, selection, preview);
            var payload = ReadTrashPayload(root, batch.BatchId)!;
            var questionNode = Property(Property(payload, "Banks")!.AsArray()[0]!, "Questions")!.AsArray()[0]!.AsObject();
            Property(questionNode, "Options")!.AsArray()[0] = null;
            WriteTrashPayload(root, batch.BatchId, payload);
            var damagedHash = CatalogHash(root);

            var trash = Data(await catalog.ListTrashAsync());
            var restore = await catalog.RestoreAsync(new(new(NewId(), trash.Revision), batch.BatchId));
            Assert.False(restore.IsSuccess);
            Assert.Equal("DATA_CORRUPT", restore.Error!.Code);
            Assert.Equal(damagedHash, CatalogHash(root));
            app.Dispose();
            app = null;

            Assert.Throws<InvalidDataException>(() => QuizApplication.Open(root));
            AssertWriterLockReleased(root);
            Assert.Equal(damagedHash, CatalogHash(root));
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
