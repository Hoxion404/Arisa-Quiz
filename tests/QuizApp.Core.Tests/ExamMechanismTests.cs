using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class ExamMechanismTests
{
    [Fact]
    public async Task MockExamFreezesScopeAndFinalizesSavedAnswersAfterDeadline()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuizApp.Core.Tests", "exam;" + Guid.NewGuid().ToString("N"));
        try
        {
            using var service = QuizApplication.Open(root);
            var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "tests", "fixtures", "synthetic", "b2.quizbank.json"));
            var staged = (await service.Import.StageAsync([new(fixture)], new())).Data!;
            var bank = (await service.Import.CommitAsync(staged.StageId, staged.Revision, new(ImportMode.Create))).Data!;
            var scope = new SessionScope(SelectionScope.All);
            var available = (await service.Practice.GetExamAvailabilityAsync(bank.BankId, scope)).Data!;
            Assert.Equal(2, available[QuestionType.Single]);
            Assert.Equal(1, available[QuestionType.Short]);

            var start = new StartRequest(Guid.NewGuid().ToString("D"), bank.BankId, scope)
            {
                Exam = new(10, new Dictionary<QuestionType, int> { [QuestionType.Single] = 2, [QuestionType.Short] = 1 })
            };
            var shortSupply = start with { Exam = new(10, new Dictionary<QuestionType, int> { [QuestionType.Single] = 3 }) };
            Assert.Equal("EXAM_COUNT_UNAVAILABLE", (await service.Practice.StartAsync(shortSupply)).Error?.Code);
            var selected = await service.Practice.StartAsync(start);
            Assert.True(selected.IsSuccess, selected.Error?.Message);
            var session = selected.Data!;
            Assert.Equal(3, session.Total);
            Assert.NotNull(session.ExamDeadlineUtc);
            Assert.Equal(session.SessionId, (await service.Practice.StartAsync(start)).Data!.SessionId);
            Assert.Equal("OPERATION_CONFLICT", (await service.Practice.StartAsync(start with
            {
                Exam = start.Exam with { Minutes = 11 }
            })).Error?.Code);
            Assert.Single(await service.Practice.GetActiveExamsAsync());

            var first = (await service.Practice.GetItemAsync(session.SessionId, 0)).Data!;
            var answer = staged.Questions.Single(question => question.Question!.Id == first.Prompt.QuestionId)
                .Question!.Answer!.OptionIds!.Single();
            var wrong = first.Prompt.Options.First(option => option.Id != answer).Id;
            async Task<PracticeUpdateView> Update(int index, PracticeAction action, AnswerInput? input = null, Verdict? verdict = null)
            {
                var result = await service.Practice.UpdateAsync(new(session.SessionId, Guid.NewGuid().ToString("D"),
                    session.Version, index, action, input, Verdict: verdict));
                Assert.True(result.IsSuccess, result.Error?.Message);
                session = result.Data!.Session;
                return result.Data;
            }

            await Update(0, PracticeAction.SaveDraft, new(OptionIds: [wrong]));
            Assert.Null((await Update(0, PracticeAction.SaveDraft, new(OptionIds: [answer]))).Feedback);
            Assert.Equal(answer, (await service.Practice.GetItemAsync(session.SessionId, 0)).Data!.Draft!.OptionIds!.Single());
            Assert.Equal(0, session.Answered);
            Assert.Equal("EXAM_DRAFT_ONLY", (await service.Practice.UpdateAsync(new(session.SessionId, Guid.NewGuid().ToString("D"),
                session.Version, 0, PracticeAction.Submit, new(OptionIds: [answer])))).Error?.Code);
            await Update(2, PracticeAction.SaveDraft, new(Text: "Short answer"));

            using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = session.FilePath, Pooling = false }.ToString()))
            {
                database.Open();
                using var command = database.CreateCommand();
                command.CommandText = "UPDATE meta SET body=json_set(body,'$.ExamDeadlineUtc',$deadline)";
                command.Parameters.AddWithValue("$deadline", DateTimeOffset.UtcNow.AddSeconds(-1).ToString("O"));
                command.ExecuteNonQuery();
            }
            Assert.Equal("EXAM_EXPIRED", (await service.Practice.UpdateAsync(new(session.SessionId, Guid.NewGuid().ToString("D"),
                session.Version, 0, PracticeAction.SaveDraft, new(OptionIds: [wrong])))).Error?.Code);
            await Update(0, PracticeAction.Finish);
            Assert.Equal(1, session.Correct);
            Assert.Equal(1, session.Skipped);
            Assert.Equal(1, session.PendingSelfReview);
            Assert.Equal(session.ExamDeadlineUtc, session.ExamSubmittedUtc);
            Assert.NotNull((await service.Practice.GetItemAsync(session.SessionId, 1)).Data!.Feedback!.Answer);
            await Update(2, PracticeAction.SelfReview, verdict: Verdict.Correct);
            Assert.Equal(2, session.Correct);
            Assert.Empty(await service.Practice.GetActiveExamsAsync());

            var day = DateOnly.FromDateTime(DateTime.Today);
            Assert.True((await service.Records.RecordPracticeTimeAsync(new(session.SessionId, day, 600))).IsSuccess);
            Assert.True((await service.Records.RecordPracticeTimeAsync(new(session.SessionId, day, 1500))).IsSuccess);
            var times = (await service.Records.GetStatsReportAsync()).Data!.StudyTimes;
            Assert.Equal(new PracticeTime(session.SessionId, day, 2100), Assert.Single(times));
            Assert.True((await service.Records.RecordPracticeTimeAsync(new(session.SessionId, day.AddDays(-1), 2300))).IsSuccess);
            using var isolated = QuizApplication.Open(Path.Combine(root, "one-archive"));
            File.Copy(session.FilePath, Path.Combine(isolated.DataRoot, "sessions", Path.GetFileName(session.FilePath)));
            var importedArchive = await isolated.Practice.OpenAsync(session.SessionId);
            Assert.True(importedArchive.IsSuccess);
            Assert.Equal(staged.CandidateBank.Title, importedArchive.Data!.Session.BankTitle);
            var recoveredTimes = (await isolated.Records.GetPracticeTimesAsync()).Data!.OrderBy(entry => entry.Day).ToArray();
            Assert.Equal(new PracticeTime(session.SessionId, day.AddDays(-1), 2300), recoveredTimes[0]);
            Assert.Equal(new PracticeTime(session.SessionId, day, 2100), recoveredTimes[1]);
            var fullZip = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + ".zip");
            try
            {
                Assert.True((await service.Export.ExportDataAsync(fullZip)).IsSuccess);
                var unpacked = Path.Combine(root, "full-archive");
                System.IO.Compression.ZipFile.ExtractToDirectory(fullZip, unpacked);
                using var full = QuizApplication.Open(Path.Combine(unpacked, "ArisaQuizData"));
                Assert.Equal(recoveredTimes, (await full.Records.GetPracticeTimesAsync()).Data!.OrderBy(entry => entry.Day).ToArray());
            }
            finally { File.Delete(fullZip); }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
