using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public class ArchiveManagementTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("quiz-archives-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private static async Task<StartRequest> Setup(QuizServices app)
    {
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tests/fixtures/synthetic/b2.quizbank.json"));
        var staged = (await app.Import.StageAsync([new(fixture)], new())).Data!;
        var bank = (await app.Import.CommitAsync(staged.StageId, staged.Revision, new(ImportMode.Create))).Data!;
        return new(Guid.NewGuid().ToString(), bank.BankId, new(SelectionScope.All), [QuestionType.Single]);
    }

    [Fact]
    public async Task LegacyProgressSurvivesCategoryTrashRestartAndRestore()
    {
        SessionView saved;
        using (var app = QuizApplication.Open(root))
        {
            var practice = app.Practice;
            var first = (await practice.StartAsync(await Setup(app))).Data!;
            var update = await practice.UpdateAsync(new(first.SessionId, Guid.NewGuid().ToString(), first.Version,
                0, PracticeAction.Submit, new(OptionIds: ["A"])));
            Assert.True(update.IsSuccess, update.Error?.Message);
            var submitted = update.Data!.Session;
            saved = (await practice.UpdateAsync(new(first.SessionId,Guid.NewGuid().ToString(),submitted.Version,
                1,PracticeAction.SaveDraft,new(OptionIds: ["D"])))).Data!.Session;
            using (var db = new SqliteConnection($"Data Source={saved.FilePath};Pooling=False"))
            {
                db.Open();
                using var q = db.CreateCommand();
                q.CommandText = "UPDATE meta SET body=json_remove(body,'$.Category','$.TrashedUtc')";
                q.ExecuteNonQuery();
            }
            var old = Assert.Single((await practice.ListAsync(new())).Data!.Items);
            Assert.Equal("", old.Category);
            Assert.False((await practice.ManageArchiveAsync(first, ArchiveAction.Trash)).IsSuccess);
            Assert.False((await practice.ManageArchiveAsync(old, ArchiveAction.Categorize, new string('x',41))).IsSuccess);
            Assert.True((await practice.ManageArchiveAsync(old, ArchiveAction.Categorize, "  复习  ")).IsSuccess);
            var tagged = Assert.Single((await practice.ArchivesAsync()).Data!);
            Assert.Equal("复习", tagged.Category);
            Assert.True((await practice.ManageArchiveAsync(tagged, ArchiveAction.Trash)).IsSuccess);
            Assert.False((await practice.ManageArchiveAsync(tagged, ArchiveAction.Purge)).IsSuccess);
            Assert.Empty((await practice.ListAsync(new())).Data!.Items);
            Assert.False((await practice.OpenAsync(saved.SessionId)).IsSuccess);
            Assert.False((await practice.UpdateAsync(new(saved.SessionId,Guid.NewGuid().ToString(),saved.Version,1,PracticeAction.Skip))).IsSuccess);
        }
        using var reopened = QuizApplication.Open(root);
        var trashed = Assert.Single((await reopened.Practice.ArchivesAsync()).Data!);
        Assert.NotNull(trashed.TrashedUtc);
        Assert.True((await reopened.Practice.ManageArchiveAsync(trashed, ArchiveAction.Restore)).IsSuccess);
        var restored = (await reopened.Practice.OpenAsync(saved.SessionId)).Data!.Session;
        Assert.Equal("D", Assert.Single((await reopened.Practice.GetItemAsync(saved.SessionId, 1)).Data!.Draft!.OptionIds!));
        Assert.Equal(saved with { Category = "复习" }, restored);
        Assert.True((await reopened.Practice.ManageArchiveAsync(restored, ArchiveAction.Categorize, "")).IsSuccess);
        Assert.True((await reopened.Practice.UpdateAsync(new(saved.SessionId,Guid.NewGuid().ToString(),saved.Version,1,PracticeAction.Skip))).IsSuccess);
    }

    [Fact]
    public async Task PurgeProtectsExamAndPreservesHistoryAndBank()
    {
        using var app = QuizApplication.Open(root);
        var start = await Setup(app);
        var p = app.Practice;
        var exam = (await p.StartAsync(start with { OperationId = Guid.NewGuid().ToString(), Types = null,
            Exam = new(10, new Dictionary<QuestionType,int> { [QuestionType.Single] = 2 }) })).Data!;
        Assert.False((await p.ManageArchiveAsync(exam, ArchiveAction.Trash)).IsSuccess);
        var row = (await p.StartAsync(start)).Data!;
        row = (await p.UpdateAsync(new(row.SessionId,Guid.NewGuid().ToString(),row.Version,0,PracticeAction.Submit,new(OptionIds: ["B"])))).Data!.Session;
        Assert.Equal(1, (await app.Records.AddWrongAsync(row.SessionId)).Data!.NewDetails);
        Assert.True((await app.Records.RecordPracticeTimeAsync(new(row.SessionId,new(2026,1,1),1234))).IsSuccess);
        var report = (await app.Records.GetStatsReportAsync()).Data!;
        Assert.False((await p.ManageArchiveAsync(row, ArchiveAction.Purge)).IsSuccess);
        Assert.True((await p.ManageArchiveAsync(row, ArchiveAction.Trash)).IsSuccess);
        var trash = (await p.ArchivesAsync()).Data!.Single(x => x.TrashedUtc != null);
        Assert.False((await p.ManageArchiveAsync(trash with { SessionId = trash.FilePath }, ArchiveAction.Purge)).IsSuccess);
        var purge = await p.ManageArchiveAsync(trash, ArchiveAction.Purge);
        Assert.True(purge.IsSuccess, purge.Error?.Message);
        Assert.False(File.Exists(row.FilePath));
        Assert.Equal(row.SessionId, Assert.Single((await app.Records.ListWrongAsync(new())).Data!.Items).SessionId);
        Assert.Equal(exam.SessionId, Assert.Single((await p.ArchivesAsync()).Data!).SessionId);
        Assert.Equal(start.BankId, Assert.Single((await app.Library.ListTreeAsync()).Data!.Banks).Id);
        var after = (await app.Records.GetStatsReportAsync()).Data!;
        Assert.Equal(report.Sessions.OrderBy(x=>x.Id), after.Sessions.OrderBy(x=>x.Id));
        Assert.Equal(report.Activities, after.Activities);
        Assert.Equal(report.StudyTimes, after.StudyTimes);
    }

    [Fact]
    public async Task QueryOrdersDisplayedNamesAndInstantsAndFiltersCategories()
    {
        using var app = QuizApplication.Open(root);
        var a = (await app.Practice.StartAsync(await Setup(app))).Data! with { Title="B", CreatedUtc="2026-01-01T09:00:00+08:00" };
        var b = a with { Title="A", CreatedUtc="2026-01-01T02:00:00Z", Category="X" };
        SessionView[] rows = [a,b,b with { TrashedUtc=DateTimeOffset.UtcNow }];
        string Names(ArchiveOrder order, string? category=null, bool trash=false) =>
            string.Concat(ArchiveQuery.Filter(rows,trash,category,order,s=>s.Title).Select(s=>s.Title));
        Assert.Equal("AB",Names(ArchiveOrder.Newest));
        Assert.Equal("BA",Names(ArchiveOrder.Oldest));
        Assert.Equal("AB",Names(ArchiveOrder.NameAscending));
        Assert.Equal("BA",Names(ArchiveOrder.NameDescending));
        Assert.Equal("B",Names(ArchiveOrder.Newest,""));
        Assert.Equal("A",Names(ArchiveOrder.Newest,"X"));
        Assert.Equal("A",Names(ArchiveOrder.Newest,"X",true));
    }
}
