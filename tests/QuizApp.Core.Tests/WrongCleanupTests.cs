using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;
using static WrongFixture;
using static QuizApp.Contracts.WrongCleanupAction;

namespace QuizApp.Core.Tests;

public sealed class WrongCleanupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("wc-").FullName;
    public void Dispose() => Directory.Delete(root,true);

    private static async Task<SessionView> Step(QuizServices app, SessionView row, int index, PracticeAction action,
        AnswerInput? input = null, Verdict? verdict = null)
    {
        var update = await app.Practice.UpdateAsync(new(row.SessionId,Id(),row.Version,index,action,input,Verdict:verdict));
        Assert.True(update.IsSuccess,update.Error?.Message);
        return update.Data!.Session;
    }

    private static async Task<WrongCleanup> Run(QuizServices app, SessionView round, WrongCleanupAction action)
    {
        var result = await app.Practice.CleanupWrongAsync(round.SessionId,action);
        Assert.True(result.IsSuccess,result.Error?.Message);
        return result.Data!;
    }

    private static async Task<WrongKey[]> Keys(QuizServices app, string bankId) =>
        (await app.Practice.GetWrongBookAsync()).Data!.Questions.Where(q=>q.Source?.Id==bankId)
            .OrderBy(q=>q.Attempts[0].Snapshot.Type).Select(q=>q.Key).ToArray();

    private static string Sql(string file,string sql)
    {
        using var db=new SqliteConnection($"Data Source={file};Pooling=False");
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText=sql;
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private string History() => Sql(Path.Combine(root,"catalog.sqlite"),
        "SELECT (SELECT group_concat(body) FROM banks) || (SELECT group_concat(body) FROM wrong_details) || (SELECT group_concat(body) FROM favorites)");

    [Fact]
    public async Task OnlyFinalCorrectIncludingSelfReviewAfterResumeWithPersistentUndo()
    {
        SessionView round;
        WrongKey[] a,b;
        using (var app=QuizApplication.Open(root))
        {
            var first=await Seed(app,"数学","甲","复习");
            var second=await Seed(app,"数学","乙","复习");
            a=await Keys(app,first.BankId!);
            b=await Keys(app,second.BankId!);
            round=(await app.Practice.StartWrongAsync(Id(),[a[0],a[1],a[2],a[3],a[4],b[4]],"专练")).Data!;
            round=await Step(app,round,0,PracticeAction.Submit,new(["B"]));
            round=await Step(app,round,1,PracticeAction.Submit,new(["A"]));
            round=await Step(app,round,2,PracticeAction.Skip);
            // Leave the fill-in blank and one short answer awaiting review.
            round=await Step(app,round,4,PracticeAction.Submit,new(Text:"边长的平方"));
            Assert.False((await app.Practice.CleanupWrongAsync(round.SessionId,Remove)).IsSuccess);
        }
        using (var app=QuizApplication.Open(root))
        {
            round=(await app.Practice.OpenAsync(round.SessionId)).Data!.Session;
            round=await Step(app,round,4,PracticeAction.SelfReview,verdict:Verdict.Correct);
            round=await Step(app,round,5,PracticeAction.Submit,new(Text:"待评"));
            round=await Step(app,round,5,PracticeAction.Finish);
            Assert.True(round.IsWrongPractice);
            Assert.Equal(2,round.Correct);
            Assert.Equal(1,round.PendingSelfReview);
            Assert.True((await app.Records.SetFavoriteAsync(a[0].QuestionId,true,new(FavoriteSourceKind.Session,round.SessionId))).IsSuccess);
            var before=History();
            var stats=JsonSerializer.Serialize((await app.Records.GetStatsReportAsync()).Data);
            var hash=SHA256.HashData(File.ReadAllBytes(round.FilePath));
            Assert.Equal(new WrongCleanup(2,0,0),await Run(app,round,Preview));
            Assert.Equal(10,(await app.Practice.GetWrongBookAsync()).Data!.Questions.Count);
            var results=await Task.WhenAll(Run(app,round,Remove),Run(app,round,Remove));
            Assert.Equal(2,results.Sum(x=>x.Changed));
            Assert.Equal(new WrongCleanup(0,2,0),await Run(app,round,Preview));
            var book=(await app.Practice.GetWrongBookAsync()).Data!;
            Assert.Equal(8,book.Root.Questions.Count);
            Assert.Equal(8,(await app.Records.ListWrongAsync(new())).Data!.Items.Count);
            Assert.Equal(3,book.Root.Children.Single().Children.First(x=>x.Id==roundBank()).Questions.Count);
            string roundBank() => book.Questions.First(x=>x.Key==a[1]).Source!.Id;
            Assert.Equal(a[1..4].Concat(b).Select(k=>k.QuestionId).Order(),book.Questions.Select(q=>q.Key.QuestionId).Order());
            Assert.Equal(before,History());
            Assert.Equal(stats,JsonSerializer.Serialize((await app.Records.GetStatsReportAsync()).Data));
            Assert.Equal(hash,SHA256.HashData(File.ReadAllBytes(round.FilePath)));
        }
        using var restarted=QuizApplication.Open(root);
        Assert.Equal(new WrongCleanup(0,2,0),await Run(restarted,round,Preview));
        Assert.Equal(new WrongCleanup(2,0,2),await Run(restarted,round,Undo));
        Assert.Equal(0,(await Run(restarted,round,Undo)).Changed);
        Assert.Equal(10,(await restarted.Practice.GetWrongBookAsync()).Data!.Questions.Count);
    }

    [Fact]
    public async Task AddedLaterAndReentryAreProtectedFromOldRounds()
    {
        using var app=QuizApplication.Open(root);
        var source=await Seed(app,"复习","A");
        var key=(await Keys(app,source.BankId!))[0];
        async Task<SessionView> Correct(WrongKey entry)
        {
            var round=(await app.Practice.StartWrongAsync(Id(),[entry],"复习")).Data!;
            round=await Step(app,round,0,PracticeAction.Submit,new(["B"]));
            return await Step(app,round,0,PracticeAction.Finish);
        }
        async Task<WrongAddResult> Again()
        {
            var normal=(await app.Practice.StartAsync(new(Id(),source.BankId!,new(SelectionScope.All)))).Data!;
            normal=await Step(app,normal,0,PracticeAction.Submit,new(["A"]));
            return (await app.Records.AddWrongAsync(normal.SessionId)).Data!;
        }
        var old=await Correct(key);
        Assert.Equal(1,(await Run(app,old,Preview)).Eligible);
        Assert.Equal(1,(await Again()).NewDetails);
        Assert.Equal(0,(await Run(app,old,Remove)).Changed);
        var fresh=await Correct((await Keys(app,source.BankId!))[0]);
        Assert.Equal(1,(await Run(app,fresh,Remove)).Changed);
        Assert.Equal(4,(await Keys(app,source.BankId!)).Length);
        Assert.Equal(new WrongAddResult(1,1),await Again());
        var returned = (await app.Practice.GetWrongBookAsync()).Data!.Questions.Single(x=>x.Key.QuestionId==key.QuestionId);
        Assert.Single(returned.Attempts);
        Assert.Equal(3,returned.History.Count);
        Assert.Equal(0,(await Run(app,fresh,Remove)).Changed);
        Assert.Equal(0,(await Run(app,old,Remove)).Changed);
        Assert.Equal(5,(await Keys(app,source.BankId!)).Length);
        await Run(app,fresh,Undo);
        Assert.Equal(3,(await app.Practice.GetWrongBookAsync()).Data!.Questions.Single(x=>x.Key.QuestionId==key.QuestionId).Attempts.Count);
        Assert.Equal(0,(await Run(app,fresh,Remove)).Changed);
    }

    [Fact]
    public async Task OrdinaryExamTrashedAndDifferentSourceAreExcludedAndLegacyIsSafe()
    {
        using var app=QuizApplication.Open(root);
        var normal=await Seed(app,"数学","A");
        normal=await Step(app,normal,0,PracticeAction.Finish);
        var p=app.Practice;
        var exam=(await p.StartAsync(new(Id(),normal.BankId!,new(SelectionScope.All))
            { Exam=new(10,new Dictionary<QuestionType,int>{{QuestionType.Single,1}}) })).Data!;
        exam=await Step(app,exam,0,PracticeAction.Finish);
        foreach (var row in new[]{normal,exam})
        {
            Assert.False(row.IsWrongPractice);
            Assert.False((await p.CleanupWrongAsync(row.SessionId,Remove)).IsSuccess);
        }
        var key=(await Keys(app,normal.BankId!))[0];
        var review=(await p.StartWrongAsync(Id(),[key],"数学")).Data!;
        review=await Step(app,review,0,PracticeAction.Submit,new(["B"]));
        review=await Step(app,review,0,PracticeAction.Finish);
        Assert.True((await p.ManageArchiveAsync(review,ArchiveAction.Trash)).IsSuccess);
        Assert.False((await p.CleanupWrongAsync(review.SessionId,Remove)).IsSuccess);
        var trash=(await p.ArchivesAsync()).Data!.Single(x=>x.TrashedUtc!=null);
        Assert.True((await p.ManageArchiveAsync(trash,ArchiveAction.Restore)).IsSuccess);
        Sql(review.FilePath,"UPDATE items SET body=json_remove(body,'$.WrongOrigins')");
        Assert.Equal(1,(await Run(app,review,Remove)).Changed);
        await Run(app,review,Undo);
        Sql(review.FilePath,$"UPDATE items SET body=json_set(body,'$.SourceBank.Id','{Id()}')");
        Assert.Equal(0,(await Run(app,review,Remove)).Changed);
        Assert.Equal(5,(await p.GetWrongBookAsync()).Data!.Questions.Count);
    }

    [Fact]
    public async Task TransactionRollsBackAndEmptyBookCanBeRestored()
    {
        using var app=QuizApplication.Open(root);
        var source=await Seed(app,"甲","甲");
        var p=app.Practice;
        var keys=await Keys(app,source.BankId!);
        var round=(await p.StartWrongAsync(Id(),keys,"练习")).Data!;
        round=await Step(app,round,0,PracticeAction.Submit,new(["B"]));
        round=await Step(app,round,1,PracticeAction.Submit,new(["A","B"]));
        round=await Step(app,round,2,PracticeAction.Submit,new(["C"]));
        round=await Step(app,round,3,PracticeAction.Submit,new(Blanks:new Dictionary<string,string>{{"b1","12"}}));
        round=await Step(app,round,4,PracticeAction.Submit,new(Text:"边长平方"));
        round=await Step(app,round,4,PracticeAction.SelfReview,verdict:Verdict.Correct);
        round=await Step(app,round,4,PracticeAction.Finish);
        Assert.Equal(5,(await Run(app,round,Remove)).Changed);
        Assert.Empty((await p.GetWrongBookAsync()).Data!.Root.Questions);
        Assert.Equal(5,(await Run(app,round,Undo)).Changed);
        Sql(Path.Combine(root,"catalog.sqlite"),"""
            CREATE TRIGGER fail_next BEFORE INSERT ON wrong_removed
            WHEN (SELECT COUNT(*) FROM wrong_removed)=1
            BEGIN SELECT RAISE(ABORT,'simulated write failure'); END;
            """);
        Assert.False((await p.CleanupWrongAsync(round.SessionId,Remove)).IsSuccess);
        Assert.Equal(new WrongCleanup(5,0,0),await Run(app,round,Preview));
        Assert.Equal(5,(await p.GetWrongBookAsync()).Data!.Questions.Count);
    }
}
