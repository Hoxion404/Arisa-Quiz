using System.Reflection;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class CatalogMigrationTests
{
    private sealed record Seed(string GroupId, string BankId, string ChapterId, string QuestionId, string RevisionId);

    private static string NewRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "QuizApp.Core.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<Seed> CreateSeed(string root)
    {
        using var app = QuizApplication.Open(root);
        var catalog = app.FirstRelease!.Catalog;
        var group = await catalog.SaveContainerAsync(new(
            new(Guid.NewGuid().ToString("D"), (await catalog.GetCatalogAsync()).Data!.Revision),
            CatalogKind.Group, null, "Legacy subject"));
        Assert.True(group.IsSuccess, group.Error?.Message);
        var groupId = group.Data!.Affected.Single().Id;
        var bank = await catalog.SaveContainerAsync(new(
            new(Guid.NewGuid().ToString("D"), group.Data.Revision),
            CatalogKind.Bank, null, "Legacy bank", new(CatalogKind.Group, groupId)));
        Assert.True(bank.IsSuccess, bank.Error?.Message);
        var bankId = bank.Data!.Affected.Single().Id;
        var chapter = await catalog.SaveContainerAsync(new(
            new(Guid.NewGuid().ToString("D"), bank.Data.Revision),
            CatalogKind.Chapter, null, "Legacy chapter", new(CatalogKind.Bank, bankId)));
        Assert.True(chapter.IsSuccess, chapter.Error?.Message);
        var chapterId = chapter.Data!.Affected.Single().Id;
        var question = await catalog.CreateQuestionAsync(new(
            new(Guid.NewGuid().ToString("D"), chapter.Data.Revision), bankId, chapterId,
            new(QuestionType.Single, "Legacy question", [new("A", "correct"), new("B", "wrong")],
                new(OptionIds: ["A"]), "legacy explanation")));
        Assert.True(question.IsSuccess, question.Error?.Message);
        return new(groupId, bankId, chapterId, question.Data!.Question.Id, question.Data.Question.RevisionId);
    }

    private static void RewindSchema(string root, int version)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = version switch
        {
            1 => "DROP TABLE catalog_trash_ids;DROP TABLE catalog_trash;DROP TABLE catalog_identities;DROP TABLE catalog_operations;DROP TABLE catalog_meta;DROP TABLE bank_placements;DROP TABLE catalog_groups;DROP TABLE wrong_entries;PRAGMA user_version=1",
            2 => "DROP TABLE catalog_trash_ids;DROP TABLE catalog_trash;DROP TABLE catalog_identities;DROP TABLE catalog_operations;DROP TABLE catalog_meta;DROP TABLE bank_placements;DROP TABLE catalog_groups;PRAGMA user_version=2",
            3 => "DROP TABLE catalog_trash_ids;DROP TABLE catalog_trash;PRAGMA user_version=3",
            _ => throw new ArgumentOutOfRangeException(nameof(version))
        };
        command.ExecuteNonQuery();
    }

    private static int ReadVersion(string path)
    {
        using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task EachSupportedLegacyVersionMigratesOnceAndKeepsSyntheticCatalog(int oldVersion)
    {
        var root = NewRoot();
        try
        {
            var seed = await CreateSeed(root);
            RewindSchema(root, oldVersion);

            using (var app = QuizApplication.Open(root))
            {
                var catalog = app.FirstRelease!.Catalog;
                var tree = (await catalog.GetCatalogAsync()).Data!;
                var bank = Assert.Single(tree.Tree.Banks);
                var question = Assert.Single((await app.Library.ListQuestionsAsync(new(seed.BankId), new(10))).Data!.Items);
                Assert.Equal(seed.BankId, bank.Id);
                Assert.Equal("Legacy bank", bank.Title);
                Assert.Equal("Legacy subject", bank.GroupTitle);
                Assert.Equal(seed.ChapterId, question.ChapterId);
                Assert.Equal(seed.QuestionId, question.Id);
                Assert.Equal(seed.RevisionId, question.RevisionId);
                Assert.Equal(4, ReadVersion(Path.Combine(root, "catalog.sqlite")));

                using var upgraded = new SqliteConnection($"Data Source={Path.Combine(root, "catalog.sqlite")};Mode=ReadOnly;Pooling=False");
                upgraded.Open();
                using var schema = upgraded.CreateCommand();
                schema.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('catalog_trash','catalog_trash_ids')";
                Assert.Equal(2L, Convert.ToInt64(schema.ExecuteScalar()));
                schema.CommandText = "SELECT COUNT(*) FROM catalog_trash";
                Assert.Equal(0L, Convert.ToInt64(schema.ExecuteScalar()));
                schema.CommandText = "SELECT COUNT(*) FROM catalog_trash_ids";
                Assert.Equal(0L, Convert.ToInt64(schema.ExecuteScalar()));
            }

            var backupPath = Assert.Single(Directory.GetFiles(root, $"catalog.sqlite.v{oldVersion}-*.bak"));
            Assert.Equal(oldVersion, ReadVersion(backupPath));

            using (QuizApplication.Open(root)) { }
            Assert.Single(Directory.GetFiles(root, $"catalog.sqlite.v{oldVersion}-*.bak"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task BackupFailureLeavesLegacyDatabaseByteForByteUntouchedAndReleasesWriterLock()
    {
        var root = NewRoot();
        try
        {
            await CreateSeed(root);
            RewindSchema(root, 3);
            var path = Path.Combine(root, "catalog.sqlite");
            var before = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));
            SetBackupHook(_ => throw new IOException("synthetic backup failure"));
            try
            {
                var error = Assert.Throws<IOException>(() => QuizApplication.Open(root));
                Assert.Contains("synthetic backup failure", error.Message, StringComparison.Ordinal);
            }
            finally
            {
                SetBackupHook(null);
            }

            Assert.Equal(before, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            Assert.Equal(3, ReadVersion(path));
            Assert.Empty(Directory.GetFiles(root, "catalog.sqlite.v3-*.bak"));
            using (new FileStream(Path.Combine(root, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
        }
        finally
        {
            SetBackupHook(null);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void SetBackupHook(Action<string>? callback)
    {
        var type = typeof(QuizApplication).Assembly.GetType("QuizApp.Core.Services", throwOnError: true)!;
        var field = type.GetField("BeforeCatalogBackupTestHook", BindingFlags.NonPublic | BindingFlags.Static)!;
        var asyncLocal = field.GetValue(null)!;
        asyncLocal.GetType().GetProperty("Value")!.SetValue(asyncLocal, callback);
    }
}
