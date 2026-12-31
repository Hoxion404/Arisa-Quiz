using System.Globalization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    public Task<Result<bool>> ManageArchiveAsync(SessionView expected, ArchiveAction action, string? category = null)
        => Task.Run(() =>
    {
        lock (gate)
        {
            if (!U(expected.SessionId)) return E<bool>("VALIDATION_FAILED", "存档编号无效");
            try
            {
                var path = FindSession(expected.SessionId);
                var relative = Path.GetRelativePath(sessions, path);
                if (Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar)
                    || !string.Equals(path, expected.FilePath, StringComparison.OrdinalIgnoreCase))
                    return E<bool>("STALE_VERSION", "存档位置已变化，请刷新");
                for (FileSystemInfo? node = new FileInfo(path); node != null;
                     node = node is FileInfo file ? file.Directory : ((DirectoryInfo)node).Parent)
                {
                    if (node.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        return E<bool>("VALIDATION_FAILED", "无法管理链接存档");
                    if (node.FullName.Equals(sessions, StringComparison.OrdinalIgnoreCase)) break;
                }

                using (var db = OpenSession(path))
                using (var tx = db.BeginTransaction())
                {
                    var (meta, items) = ReadSession(db, tx);
                    ValidateArchivePathIdentity(path, meta.Id);
                    if (meta.Id != expected.SessionId || meta.Version != expected.Version ||
                        meta.TrashedUtc != expected.TrashedUtc || meta.Category != expected.Category)
                        return E<bool>("STALE_VERSION", "存档已变化，请刷新后重试");
                    if (meta.ExamDeadlineUtc != null && meta.ExamSubmittedUtc == null && action == ArchiveAction.Trash)
                        return E<bool>("VALIDATION_FAILED", "进行中的考试不能删除");
                    var name = category?.Trim() ?? "";
                    var deleted = meta.TrashedUtc.HasValue;
                    switch (action)
                    {
                        case ArchiveAction.Categorize when !deleted && name.Length <= 40 && !name.Any(char.IsControl):
                            meta = meta with { Category = name };
                            break;
                        case ArchiveAction.Trash when !deleted:
                            meta = meta with { TrashedUtc = DateTimeOffset.UtcNow };
                            break;
                        case ArchiveAction.Restore when deleted:
                            meta = meta with { TrashedUtc = null };
                            break;
                        case ArchiveAction.Purge when deleted:
                            RetainTotals(meta, items, path);
                            break;
                        default:
                            return E<bool>("VALIDATION_FAILED", "存档状态或分类无效");
                    }
                    if (action != ArchiveAction.Purge)
                    {
                        using var save = db.CreateCommand();
                        save.Transaction = tx;
                        save.CommandText = "UPDATE meta SET body=$body WHERE id=1";
                        save.Parameters.AddWithValue("$body", S(meta));
                        save.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                if (action == ArchiveAction.Purge) File.Delete(path);
                return Result<bool>.Ok(true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or SqliteException or System.Text.Json.JsonException or FormatException)
            {
                return E<bool>("SAVE_FAILED", "存档操作失败：" + error.Message);
            }
        }
    });

    private record ArchiveTotals(StatsSession Session, StatsActivity[] Activities, PracticeTime[] Times);

    private void RetainTotals(SessionMeta meta, List<SessionItem> items, string path)
    {
        var day = DateOnly.ParseExact(meta.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var times = new List<PracticeTime>();
        if (TryGetCanonicalArchiveId(path, out var id))
        {
            using var clock = OpenPracticeTimeConnection(path, SqliteOpenMode.ReadOnly);
            ReadPracticeTimes(clock, times, id);
        }
        var totals = new ArchiveTotals(new(meta.Id, meta.Title, meta.BankId, meta.BankTitle ?? meta.BankId, null, day),
            ArchiveActivities(meta, items, day).ToArray(), times.ToArray());
        using var catalogDb = OpenCatalog();
        using var save = catalogDb.CreateCommand();
        save.CommandText = """
            CREATE TABLE IF NOT EXISTS archive_totals(session_id TEXT PRIMARY KEY, body TEXT NOT NULL);
            INSERT OR REPLACE INTO archive_totals(session_id,body) VALUES($id,$body);
            """;
        save.Parameters.AddWithValue("$id", meta.Id);
        save.Parameters.AddWithValue("$body", S(totals));
        save.ExecuteNonQuery();
    }
}
