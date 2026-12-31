using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuizApp.Contracts;

internal static class WrongFixture
{
    public static string Id() => Guid.NewGuid().ToString();
    public static async Task<SessionView> Seed(QuizServices app, string title, string prefix, string? group = null)
    {
        var bank = new BankDto(Id(),title,group);
        var options = new OptionDto[] {new("A","12"),new("B","16"),new("C","20")};
        var questions = new QuestionDto[]
        {
            new(Id(),Id(),null,0,QuestionType.Single,prefix+"计算 4 × 4 的结果。",options,new(["B"]),"4 × 4 = 16"),
            new(Id(),Id(),null,1,QuestionType.Multiple,prefix+"选出小于 20 的数。",options,new(["A","B"]),"12 和 16"),
            new(Id(),Id(),null,2,QuestionType.Indefinite,prefix+"哪些数是 10 的倍数？",options,new(["C"]),"20"),
            new(Id(),Id(),null,3,QuestionType.Fill,prefix+"每组 4 人，3 组共有 {{b1}} 人。",[],new(Blanks:[new("b1",["12"])]),"4 × 3 = 12"),
            new(Id(),Id(),null,4,QuestionType.Short,prefix+"简述如何计算正方形面积。",[],new(Reference:"边长乘以边长",Points:[new("p","平方")]),"边长的平方")
        };
        ChapterDto[] chapters = [];
        if (group != null)
        {
            var math = Id();
            chapters = [new(math,null,"数与运算",0),new(Id(),math,"倍数",0),
                new(Id(),math,"应用题",1),new(Id(),null,"图形与面积",1)];
            for (int i=1; i<questions.Length; i++) questions[i]=questions[i] with { ChapterId = chapters[i-1].Id };
        }
        var path = Path.Combine(app.DataRoot,bank.Id+".quizbank.json");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        File.WriteAllText(path,JsonSerializer.Serialize(new BankDocument("local-quiz-bank",1,bank,chapters,questions,[]),json));
        var preview = (await app.Import.StageAsync([new(path)],new())).Data!;
        var commit = await app.Import.CommitAsync(preview.StageId,preview.Revision,new(ImportMode.Create));
        if (!commit.IsSuccess) throw new Exception(commit.Error!.Message);
        var start = await app.Practice.StartAsync(new(Id(),commit.Data!.BankId,new(SelectionScope.All)));
        if (!start.IsSuccess) throw new Exception(start.Error!.Message);
        var round = start.Data!;
        for (var i = 0; i < questions.Length; i++)
        {
            var type = (await app.Practice.GetItemAsync(round.SessionId,i)).Data!.Prompt.Type;
            AnswerInput input = type switch { QuestionType.Fill => new(Blanks:new Dictionary<string,string>{{"b1","9"}}),QuestionType.Short => new(Text:"不确定"),_ => new(["A"]) };
            round = (await app.Practice.UpdateAsync(new(round.SessionId,Id(),round.Version,i,PracticeAction.Submit,input))).Data!.Session;
            if (type == QuestionType.Short) round = (await app.Practice.UpdateAsync(new(round.SessionId,Id(),round.Version,i,PracticeAction.SelfReview,Verdict:Verdict.Incorrect))).Data!.Session;
        }
        if ((await app.Records.AddWrongAsync(round.SessionId)).Data!.NewDetails != 5) throw new Exception("Fixture failed");
        return round;
    }
}
