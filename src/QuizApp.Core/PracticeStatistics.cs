using System.Globalization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    public Task<Result<StatsReport>> GetStatsReportAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        var catalogResult = await ListTreeAsync(cancellationToken);
        if (!catalogResult.IsSuccess)
            return new Result<StatsReport>(null, catalogResult.Error);
        var banks = catalogResult.Data!.Banks.ToDictionary(bank => bank.Id);
        Dictionary<string,TrashBankSummary> trashedBanks;
        try
        {
            using var catalog = OpenCatalog();
            trashedBanks = ReadTrashBankSummaryById(catalog);
        }
        catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return E<StatsReport>("READ_FAILED", "回收站统计摘要读取失败：" + error.Message);
        }
        var archiveList = new List<StatsSession>();
        var activityList = new List<StatsActivity>();
        var unreadable = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(sessions, "*.quizsession", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var (archive, items) = LoadFromPath(file);
                    var startDay = DateOnly.ParseExact(archive.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var bank = banks.GetValueOrDefault(archive.BankId);
                    var trashed = trashedBanks.GetValueOrDefault(archive.BankId);
                    var bankTitle = bank?.Title ?? trashed?.BankTitle ?? archive.BankTitle ?? archive.BankId;
                    var groupTitle = bank is not null ? bank.GroupTitle : trashed?.GroupTitle;
                    archiveList.Add(new(archive.Id, archive.Title, archive.BankId, bankTitle,
                        string.IsNullOrWhiteSpace(groupTitle) ? null : groupTitle, startDay));
                    var groups = items.Where(item => item.State != AnswerState.Unanswered).GroupBy(item => (
                        Day: item.ActivityUtc is { } time ? DateOnly.FromDateTime(time.LocalDateTime) : startDay,
                        item.Question.Type, Legacy: item.ActivityUtc is null));
                    foreach (var group in groups)
                        activityList.Add(new(archive.Id, group.Key.Day, group.Key.Type, group.Key.Legacy,
                            group.Count(item => item.State == AnswerState.Graded && item.Feedback?.IsCorrect == true),
                            group.Count(item => item.State == AnswerState.Graded && item.Feedback?.IsCorrect == false),
                            group.Count(item => item.State == AnswerState.PendingSelfReview),
                            group.Count(item => item.State == AnswerState.Skipped)));
                }
                catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException
                    or InvalidDataException or FormatException or System.Text.Json.JsonException)
                {
                    unreadable++;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return E<StatsReport>("READ_FAILED", "统计数据读取失败：" + error.Message);
        }
        var times = await GetPracticeTimesAsync(cancellationToken);
        return times.IsSuccess
            ? Result<StatsReport>.Ok(new(archiveList, activityList, unreadable) { StudyTimes = times.Data! })
            : new Result<StatsReport>(null, times.Error);
    }, cancellationToken);
}
