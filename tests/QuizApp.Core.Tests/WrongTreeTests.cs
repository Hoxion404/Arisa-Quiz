using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;
using static WrongFixture;

namespace QuizApp.Core.Tests;

public class WrongTreeTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("wt-").FullName;
    public void Dispose() => Directory.Delete(root,true);

    private static async Task<WrongFolder> Tree(QuizServices app)
    {
        var result = await app.Practice.GetWrongBookAsync();
        Assert.True(result.IsSuccess,result.Error?.Message);
        var folder = result.Data!.Root;
        Assert.Equal(WrongFolderKind.All,folder.Kind);
        Assert.Equal(folder.Questions.Count,folder.Children.SelectMany(x=>x.Questions).Count());
        Assert.Equal(folder.Questions.Count,folder.Children.SelectMany(x=>x.Questions).Select(x=>x.Key).Distinct().Count());
        return folder;
    }

    [Fact]
    public async Task HierarchyOrderSameNamesAndCrossFolderPractice()
    {
        using var app = QuizApplication.Open(root);
        var a = await Seed(app,"同名","A","复习");
        var b = await Seed(app,"同名","B","复习");
        var c = await Seed(app,"同名","C");
        var tree = await Tree(app);
        Assert.Equal(15,tree.Questions.Count);
        var group = tree.Children[0];
        Assert.Equal(WrongFolderKind.Group,group.Kind);
        Assert.Equal(10,group.Questions.Count);
        Assert.Equal(new[]{a.BankId,b.BankId},group.Children.Select(x=>x.Id));
        Assert.Equal(c.BankId,tree.Children[1].Id);
        Assert.Equal(5,Assert.Single(tree.Children[1].Children).Questions.Count);
        var bank = group.Children[0];
        Assert.Equal(new[]{"数与运算","图形与面积",""},bank.Children.Select(n=>n.Title));
        Assert.Equal(WrongFolderKind.Direct,bank.Children[2].Kind);
        var chapter = bank.Children[0];
        Assert.Equal(3,chapter.Questions.Count);
        Assert.Equal(new[]{"倍数","应用题"},chapter.Children.Select(n=>n.Title));
        Assert.Single(chapter.Children[1].Questions);
        Assert.All(chapter.Questions,q=>Assert.Equal(a.BankId,q.Source!.Id));
        var keys = chapter.Questions.Concat(chapter.Children[0].Questions)
            .Concat(group.Children[1].Children[1].Questions).Select(x=>x.Key).ToArray();
        var round = (await app.Practice.StartWrongAsync(Id(),keys,"复习")).Data!;
        Assert.Equal(4,round.Total);
        var actual = new List<string>();
        for (int i=0;i<round.Total;i++)
            actual.Add((await app.Practice.GetItemAsync(round.SessionId,i)).Data!.Prompt.QuestionId);
        Assert.Equal(keys.Select(k=>k.QuestionId).Distinct(),actual);
        var editor = app.FirstRelease!.Catalog;
        var revision = (await editor.GetCatalogAsync()).Data!.Revision;
        Assert.True((await editor.MoveNodesAsync(new(new(Id(),revision),[new(CatalogKind.Bank,a.BankId!)],
            new(CatalogKind.Group,group.Id),new(PlacementSide.End)))).IsSuccess);
        Assert.Equal(b.BankId,(await Tree(app)).Children[0].Children[0].Id);
    }

    [Fact]
    public async Task RenameMoveDeleteRestoreAndReviewSnapshots()
    {
        using var app = QuizApplication.Open(root);
        var session = await Seed(app,"代数","A","旧组");
        var editor = app.FirstRelease!.Catalog;
        async Task<long> Rev() => (await editor.GetCatalogAsync()).Data!.Revision;
        var group = (await Tree(app)).Children.Single();
        var bank = group.Children.Single();
        var chapter = bank.Children[0];
        var child = chapter.Children[0];
        foreach (var (kind,id,title) in new[]{(CatalogKind.Group,group.Id,"新组"),(CatalogKind.Bank,bank.Id,"数学"),(CatalogKind.Chapter,chapter.Id,"计算")})
            Assert.True((await editor.SaveContainerAsync(new(new(Id(),await Rev()),kind,id,title))).IsSuccess);
        var renamed = (await Tree(app)).Children.Single();
        Assert.Equal("新组",renamed.Title);
        Assert.Equal("数学",renamed.Children.Single().Title);
        Assert.Equal("计算",renamed.Children.Single().Children[0].Title);
        Assert.True((await editor.MoveNodesAsync(new(new(Id(),await Rev()),[new(CatalogKind.Bank,bank.Id)],null,new()))).IsSuccess);
        Assert.Equal(bank.Id,(await Tree(app)).Children.Single().Id);

        async Task<string> Remove(CatalogKind kind,string id)
        {
            var selection = new DeleteSelection(await Rev(),[new(new(kind,id))]);
            var preview = await editor.PreviewDeleteAsync(selection);
            Assert.True(preview.IsSuccess,preview.Error?.Message);
            var deleted = await editor.DeleteAsync(new(new(Id(),selection.ExpectedCatalogRevision),selection,preview.Data!.PreviewToken));
            Assert.True(deleted.IsSuccess,deleted.Error?.Message);
            return deleted.Data!.BatchId;
        }
        var removal = await Remove(CatalogKind.Chapter,child.Id);
        var partial = (await Tree(app)).Children.Single();
        Assert.Equal(5,partial.Questions.Count);
        var lost = partial.Children.Single(x=>x.Kind==WrongFolderKind.LostChapter);
        Assert.Equal(child.Questions.Single().Key,lost.Questions.Single().Key);
        Assert.True((await editor.RestoreAsync(new(new(Id(),await Rev()),removal))).IsSuccess);
        Assert.Equal(child.Id,(await Tree(app)).Children.Single().Children[0].Children[0].Id);
        var batch = await Remove(CatalogKind.Bank,bank.Id);
        var gone = (await Tree(app)).Children.Single();
        Assert.Equal(WrongFolderKind.LostBank,gone.Kind);
        Assert.Equal(session.BankId,gone.Id);
        Assert.Equal(5,(await app.Practice.StartWrongAsync(Id(),gone.Questions.Select(x=>x.Key).ToArray(),"复习")).Data!.Total);
        Assert.True((await editor.RestoreAsync(new(new(Id(),await Rev()),batch))).IsSuccess);
        Assert.Equal(WrongFolderKind.Bank,(await Tree(app)).Children.Single().Kind);
    }

    [Fact]
    public async Task LegacySourceRequiresEvidenceAndNeverMatchesByName()
    {
        using var app = QuizApplication.Open(root);
        var session = await Seed(app,"练习","甲","组一");
        await Seed(app,"练习","乙","组二");
        using (var db = new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False"))
        {
            db.Open();
            using var q=db.CreateCommand();
            q.CommandText="UPDATE wrong_details SET body=json_remove(body,'$.SourceBank') WHERE session_id=$id";
            q.Parameters.AddWithValue("$id",session.SessionId);
            Assert.Equal(5,q.ExecuteNonQuery());
        }
        var a = (await Tree(app)).Children.Single(x=>x.Title=="组一");
        Assert.Equal(session.BankId,a.Children.Single().Id);
        File.Delete(session.FilePath);
        var legacy = await Tree(app);
        Assert.Equal(5,legacy.Children.Single(x=>x.Kind==WrongFolderKind.Unknown).Questions.Count);
        Assert.Equal(5,legacy.Children.Single(x=>x.Title=="组二").Questions.Count);
    }
}
