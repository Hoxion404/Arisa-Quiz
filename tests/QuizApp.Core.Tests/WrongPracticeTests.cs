using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;
using static WrongFixture;

namespace QuizApp.Core.Tests;

public class WrongPracticeTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("review-").FullName;
    public void Dispose() => Directory.Delete(root,true);
    string Sql(string query)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = query;
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }
    string Snapshot() => Sql("SELECT group_concat(body) FROM wrong_details") + Sql("SELECT group_concat(body) FROM banks");

    [Fact]
    public async Task SameNamesSeparateCrossBankDeduplicatedFrozenResumeFinishAndTrash()
    {
        SessionView round;
        WrongKey a,b;
        string before;
        using (var app = QuizApplication.Open(root))
        {
            var one = await Seed(app,"数学","甲 ");
            var two = await Seed(app,"数学","乙 ");
            before = Snapshot();
            var p = app.Practice;
            var rows = (await p.GetWrongBookAsync()).Data!.Questions;
            Assert.Equal(10,rows.Count(x => x.Matches(null)));
            Assert.Equal(5,rows.Count(x => x.Matches(one.BankId)));
            a = rows.Single(x => x.Matches(one.BankId) && x.Attempts[0].Snapshot.Type==QuestionType.Single).Key;
            b = rows.Single(x => x.Matches(two.BankId) && x.Attempts[0].Snapshot.Type==QuestionType.Fill).Key;
            var op = Id();
            var created = await p.StartWrongAsync(op,[a,b,a],"错题专练");
            Assert.True(created.IsSuccess,created.Error?.Message);
            round = created.Data!;
            Assert.Equal(round.SessionId,(await p.StartWrongAsync(op,[a,b],"错题专练")).Data!.SessionId);
            Assert.Equal(2,round.Total);
            Assert.Equal(0,round.Answered);
            Assert.Equal(a.QuestionId,(await p.GetItemAsync(round.SessionId,0)).Data!.Prompt.QuestionId);
            Assert.False((await p.GetItemAsync(round.SessionId,2)).IsSuccess);
            var graded = (await p.UpdateAsync(new(round.SessionId,Id(),0,0,PracticeAction.Submit,new(["B"])))).Data!;
            Assert.True(graded.Feedback!.IsCorrect);
            Assert.Equal("4 × 4 = 16",graded.Feedback.Explanation);
            round = (await p.UpdateAsync(new(round.SessionId,Id(),graded.Session.Version,0,PracticeAction.Navigate,TargetIndex:1))).Data!.Session;
            round = (await p.UpdateAsync(new(round.SessionId,Id(),round.Version,1,PracticeAction.SaveDraft,new(Blanks:new Dictionary<string,string>{{"b1","12"}})))).Data!.Session;
        }
        using var again = QuizApplication.Open(root);
        var loaded = (await again.Practice.OpenAsync(round.SessionId)).Data!;
        Assert.Equal(1,loaded.Session.Correct);
        Assert.Equal(b.QuestionId,loaded.CurrentItem!.Prompt.QuestionId);
        Assert.Equal("12",loaded.CurrentItem.Draft!.Blanks!["b1"]);
        round = (await again.Practice.UpdateAsync(new(round.SessionId,Id(),round.Version,1,PracticeAction.Submit))).Data!.Session;
        Assert.Equal(2,round.Correct);
        round = (await again.Practice.UpdateAsync(new(round.SessionId,Id(),round.Version,1,PracticeAction.Finish))).Data!.Session;
        Assert.Equal(SessionState.Finished,round.State);
        Assert.True((await again.Practice.ManageArchiveAsync(round,ArchiveAction.Trash)).IsSuccess);
        var trash = (await again.Practice.ArchivesAsync()).Data!.Single(x=>x.TrashedUtc!=null);
        Assert.True((await again.Practice.ManageArchiveAsync(trash,ArchiveAction.Restore)).IsSuccess);
        Assert.Equal(before,Snapshot());
    }

    [Fact]
    public async Task MissingAndLegacySourcesInvalidRowsAndStaleKeys()
    {
        using var app = QuizApplication.Open(root);
        var original = await Seed(app,"模拟","甲 ");
        var p = app.Practice;
        Sql("UPDATE wrong_details SET body=json_remove(body,'$.SourceBank')");
        Assert.All((await p.GetWrongBookAsync()).Data!.Questions,x => Assert.Equal(original.BankId,x.Source?.Id));
        File.Delete(original.FilePath);
        var rows = (await p.GetWrongBookAsync()).Data!.Questions;
        Assert.Equal(5,rows.Count(x=>x.Matches("")));
        var key = rows[0].Key;
        Assert.False((await p.StartWrongAsync(Id(),[],"复习")).IsSuccess);
        Sql($"UPDATE wrong_details SET body=json_remove(body,'$.Snapshot.Answer') WHERE question_id='{key.QuestionId}'");
        var before = Snapshot();
        Assert.False((await p.StartWrongAsync(Id(),[rows[1].Key,key],"复习")).IsSuccess);
        Assert.Empty((await p.ArchivesAsync()).Data!);
        Assert.Equal(1,(await p.GetWrongBookAsync()).Data!.Unavailable);
        Assert.Equal(1,(await p.StartWrongAsync(Id(),[rows[1].Key],"复习")).Data!.Total);
        Assert.Equal(before,Snapshot());
    }

    [Fact]
    public async Task RepeatedMistakesRetainOriginalSourceAfterMixedRoundPurge()
    {
        using var app = QuizApplication.Open(root);
        var one = await Seed(app,"甲","甲 ");
        var two = await Seed(app,"乙","乙 ");
        var p = app.Practice;
        var rows = (await p.GetWrongBookAsync()).Data!.Questions;
        var keys = rows.Where(x=>x.Attempts[0].Snapshot.Type==QuestionType.Single).Select(x=>x.Key).ToArray();
        var round = (await p.StartWrongAsync(Id(),keys,"错题专练")).Data!;
        for (int i=0;i<2;i++)
            round = (await p.UpdateAsync(new(round.SessionId,Id(),round.Version,i,PracticeAction.Submit,new(["A"])))).Data!.Session;
        Assert.Equal(2,(await app.Records.AddWrongAsync(round.SessionId)).Data!.NewDetails);
        Assert.True((await p.ManageArchiveAsync(round,ArchiveAction.Trash)).IsSuccess);
        var trash = (await p.ArchivesAsync()).Data!.Single(x=>x.TrashedUtc!=null);
        Assert.True((await p.ManageArchiveAsync(trash,ArchiveAction.Purge)).IsSuccess);
        var after = (await p.GetWrongBookAsync()).Data!.Questions;
        Assert.Equal(10,after.Count);
        Assert.Equal(5,after.Count(x=>x.Matches(one.BankId)));
        Assert.Equal(5,after.Count(x=>x.Matches(two.BankId)));
        foreach (var key in keys)
        {
            var row = after.Single(x=>x.Key.QuestionId==key.QuestionId);
            Assert.Equal(2,row.Attempts.Count);
            Assert.Equal(rows.Single(x=>x.Key==key).Source,row.Attempts[0].SourceBank);
        }
    }

    [Fact]
    public async Task FilteredSelectionIncludesRowsBeyondLegacyPageLimit()
    {
        using var app = QuizApplication.Open(root);
        var original = await Seed(app,"历史","甲 ");
        await Seed(app,"其他","乙 ");
        Sql($"""
            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<500),
            ids(id) AS (SELECT printf('00000000-0000-4000-a000-%012d',n) FROM numbers),
            sample AS (SELECT body FROM wrong_details WHERE session_id='{original.SessionId}' LIMIT 1)
            INSERT INTO wrong_details(session_id,question_id,body)
            SELECT '{original.SessionId}', id, json_set(body,'$.QuestionId',id,'$.Snapshot.Id',id) FROM ids,sample
            """);
        var p = app.Practice;
        var rows = (await p.GetWrongBookAsync()).Data!.Questions;
        var keys = rows.Where(x => x.Matches(original.BankId)).Select(x => x.Key).ToArray();
        Assert.Equal(505,keys.Length);
        var created = await p.StartWrongAsync(Id(),keys,"复习");
        Assert.Equal(505,created.Data!.Total);
        Assert.Equal(keys[^1].QuestionId,(await p.GetItemAsync(created.Data.SessionId,504)).Data!.Prompt.QuestionId);
    }
}
