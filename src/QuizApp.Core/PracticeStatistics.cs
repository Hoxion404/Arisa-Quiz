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
        var retainedTimes = new List<PracticeTime>();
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
                    activityList.AddRange(ArchiveActivities(archive, items, startDay));
                }
                catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException
                    or InvalidDataException or FormatException or System.Text.Json.JsonException)
                {
                    unreadable++;
                }
            }
            // The summary is committed before unlinking. Ignore it while the file still exists.
            using var db = OpenCatalog();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='archive_totals'";
            if (query.ExecuteScalar() != null)
            {
                var visible = archiveList.Select(row => row.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                query.CommandText = "SELECT session_id,body FROM archive_totals";
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    if (visible.Contains(reader.GetString(0))) continue;
                    var totals = D<ArchiveTotals>(reader.GetString(1));
                    var session = totals.Session;
                    var bank = banks.GetValueOrDefault(session.BankId);
                    var old = trashedBanks.GetValueOrDefault(session.BankId);
                    archiveList.Add(session with { BankTitle = bank?.Title ?? old?.BankTitle ?? session.BankTitle,
                        Subject = bank != null ? bank.GroupTitle : old?.GroupTitle });
                    activityList.AddRange(totals.Activities);
                    retainedTimes.AddRange(totals.Times);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or System.Text.Json.JsonException)
        {
            return E<StatsReport>("READ_FAILED", "统计数据读取失败：" + error.Message);
        }
        var times = await GetPracticeTimesAsync(cancellationToken);
        return times.IsSuccess
            ? Result<StatsReport>.Ok(new(archiveList, activityList, unreadable) { StudyTimes = times.Data!.Concat(retainedTimes).ToArray() })
            : new Result<StatsReport>(null, times.Error);
    }, cancellationToken);

    private static IEnumerable<StatsActivity> ArchiveActivities(SessionMeta archive, List<SessionItem> items, DateOnly startDay)
    {
        var groups = items.Where(item => item.State != AnswerState.Unanswered).GroupBy(item => (
            Day: item.ActivityUtc is { } time ? DateOnly.FromDateTime(time.LocalDateTime) : startDay,
            item.Question.Type, Legacy: item.ActivityUtc is null));
        foreach (var group in groups)
            yield return new StatsActivity(archive.Id, group.Key.Day, group.Key.Type, group.Key.Legacy,
                group.Count(item => item.State == AnswerState.Graded && item.Feedback?.IsCorrect == true),
                group.Count(item => item.State == AnswerState.Graded && item.Feedback?.IsCorrect == false),
                group.Count(item => item.State == AnswerState.PendingSelfReview),
                group.Count(item => item.State == AnswerState.Skipped));
    }
}
