using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class PracticeStreakTests
{
    [Fact]
    public async Task StreakSurvivesRestartRebuildsLegacyHistoryAndRetainsBestAfterSkipAndFinish()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuizApp.Core.Tests", Guid.NewGuid().ToString("N"));
        QuizServices? app = null;
        try
        {
            app = QuizApplication.Open(root);
            var bankPath = Path.Combine(root, "streak.quizbank.json");
            await File.WriteAllTextAsync(bankPath, JsonSerializer.Serialize(new
            {
                format = "local-quiz-bank",
                schemaVersion = 1,
                bank = new { id = Guid.NewGuid(), title = "Streak test" },
                chapters = Array.Empty<object>(),
                assets = Array.Empty<object>(),
                questions = Enumerable.Range(0, 23).Select(order => new
                {
                    id = Guid.NewGuid(), revisionId = Guid.NewGuid(), order,
                    chapterId = (string?)null, type = "single", stem = $"Question {order + 1}",
                    options = new[] { new { id = "A", text = "Correct" }, new { id = "B", text = "Incorrect" } },
                    answer = new { optionIds = new[] { "A" } }, explanation = ""
                })
            }));
            var staged = await app.Import.StageAsync([new(bankPath)], new());
            Assert.True(staged.IsSuccess && staged.Data!.CanCommit, staged.Error?.Message);
            var bank = await app.Import.CommitAsync(staged.Data!.StageId, staged.Data.Revision, new(ImportMode.Create));
            Assert.True(bank.IsSuccess, bank.Error?.Message);
            var started = await app.Practice.StartAsync(new(Guid.NewGuid().ToString("D"), bank.Data!.BankId, new(SelectionScope.All)));
            Assert.True(started.IsSuccess, started.Error?.Message);
            var session = started.Data!;

            async Task Update(int index, PracticeAction action, string? option = null, int? target = null)
            {
                var command = new PracticeCommand(session.SessionId, Guid.NewGuid().ToString("D"), session.Version,
                    index, action, option is null ? null : new(OptionIds: [option]), target);
                var result = await app.Practice.UpdateAsync(command);
                Assert.True(result.IsSuccess, result.Error?.Message);
                var replay = await app.Practice.UpdateAsync(command);
                Assert.Equal(result.Data!.Session.CorrectStreak, replay.Data!.Session.CorrectStreak);
                Assert.Equal(result.Data.Session.Version, replay.Data.Session.Version);
                session = result.Data.Session;
            }

            await Update(22, PracticeAction.Submit, "A");
            await Update(0, PracticeAction.Submit, "B");
            Assert.Equal(0, session.CorrectStreak);
            Assert.Equal(1, session.BestCorrectStreak);
            for (var index = 1; index <= 5; index++)
                await Update(index, PracticeAction.Submit, "A");
            await Update(5, PracticeAction.Navigate, target: 6);
            Assert.Equal(5, session.CorrectStreak);

            using (var archive = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = session.FilePath, Pooling = false }.ToString()))
            {
                archive.Open();
                using var downgrade = archive.CreateCommand();
                downgrade.CommandText = """
                    UPDATE meta SET body=json_remove(body, '$.CorrectStreak', '$.BestCorrectStreak') WHERE id=1;
                    UPDATE ops SET result=json_remove(result, '$.Session.CorrectStreak', '$.Session.BestCorrectStreak');
                    """;
                downgrade.ExecuteNonQuery();
            }
            app.Dispose();
            app = QuizApplication.Open(root);
            session = (await app.Practice.OpenAsync(session.SessionId)).Data!.Session;
            Assert.Equal(5, session.CorrectStreak);
            Assert.Equal(5, session.BestCorrectStreak);

            for (var index = 6; index <= 20; index++)
            {
                await Update(index, PracticeAction.Submit, "A");
                Assert.Equal(index, session.CorrectStreak);
            }
            await Update(21, PracticeAction.Skip);
            Assert.Equal(0, session.CorrectStreak);
            Assert.Equal(20, session.BestCorrectStreak);
            await Update(21, PracticeAction.Finish);
            var finished = (await app.Practice.OpenAsync(session.SessionId)).Data!.Session;
            Assert.Equal(SessionState.Finished, finished.State);
            Assert.Equal(20, finished.BestCorrectStreak);
        }
        finally
        {
            app?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
