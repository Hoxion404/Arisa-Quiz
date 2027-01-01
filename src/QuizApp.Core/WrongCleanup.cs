using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    // Membership is per attempt. New mistakes have a new source session, even for the same revision.
    private const string VisibleWrong = """
        NOT EXISTS (SELECT 1 FROM wrong_removed r
                    WHERE r.origin=d.session_id AND r.question_id=d.question_id)
        """;

    private static bool HasRemoved(SqliteConnection db, SqliteTransaction? tx)
    {
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='wrong_removed'";
        return check.ExecuteScalar() != null;
    }

    private static string WrongRows(SqliteConnection db, SqliteTransaction? tx) =>
        "SELECT d.rowid,d.session_id,d.question_id,d.body FROM wrong_details d " +
        (HasRemoved(db,tx) ? "WHERE " + VisibleWrong : "") + " ORDER BY d.rowid DESC";

    private static List<WrongKey> EligibleAttempts(SessionMeta meta, List<SessionItem> items,
        WrongBook book, HashSet<string> alreadyRemoved)
    {
        var active = book.Questions.ToDictionary(q=>q.Key.QuestionId,StringComparer.Ordinal);
        var began = DateTimeOffset.Parse(meta.CreatedUtc,CultureInfo.InvariantCulture);
        var result = new List<WrongKey>();
        foreach (var item in items)
        {
            if (item.State != AnswerState.Graded || item.Feedback?.IsCorrect != true ||
                alreadyRemoved.Contains(item.Question.Id) || !active.TryGetValue(item.Question.Id,out var entry) ||
                entry.Key.RevisionId != item.Question.RevisionId || entry.Source?.Id != item.SourceBank?.Id) continue;

            // Refuse ambiguous provenance or an attempt added after this practice began.
            if (entry.Attempts.Any(a=>a.SourceBank?.Id != item.SourceBank?.Id)) continue;
            var attempts = entry.Attempts
                .Select(a=>new WrongKey(a.OriginId ?? a.SessionId,a.QuestionId,a.RevisionId))
                .Distinct()
                .ToArray();
            if (item.WrongOrigins != null)
            {
                if (!item.WrongOrigins.ToHashSet().SetEquals(attempts)) continue;
            }
            else
            {
                // Legacy practice has no frozen IDs. Only accept verified, dated records from the same bank.
                if (!U(item.SourceBank?.Id) || entry.Attempts.Any(a=>a.AddedUtc.Kind != DateTimeKind.Utc ||
                    a.AddedUtc == default || a.AddedUtc >= began.UtcDateTime) ||
                    !SameModel(entry.Attempts[0].Snapshot,item.Question)) continue;
            }
            result.AddRange(attempts);
        }
        return result;
    }

    public Task<Result<WrongCleanup>> CleanupWrongAsync(string sessionId, WrongCleanupAction action,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        lock (gate)
        {
            if (!U(sessionId) || !Enum.IsDefined(action)) return E<WrongCleanup>("VALIDATION_FAILED","无效请求");
            try
            {
                var (meta,items) = LoadFromPathReadOnly(FindSession(sessionId));
                if (meta.Id != sessionId || meta.State != nameof(SessionState.Finished) ||
                    meta.TrashedUtc != null || meta.ExamDeadlineUtc != null || items.Count == 0 ||
                    items.Any(i=>!i.FromWrongBook))
                    return E<WrongCleanup>("NOT_WRONG_REVIEW","仅适用于已完成的错题专练");

                using var db = OpenCatalog();
                using var tx = db.BeginTransaction(deferred:action == WrongCleanupAction.Preview);
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$round",sessionId);
                var removed = new HashSet<string>(StringComparer.Ordinal);
                var exists = HasRemoved(db,tx);
                if (exists)
                {
                    cmd.CommandText = "SELECT DISTINCT question_id FROM wrong_removed WHERE review=$round";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read()) removed.Add(reader.GetString(0));
                }
                int changed = 0;
                if (action == WrongCleanupAction.Undo && removed.Count > 0)
                {
                    cmd.CommandText = "DELETE FROM wrong_removed WHERE review=$round";
                    cmd.ExecuteNonQuery();
                    changed = removed.Count;
                    removed.Clear();
                }
                var book = ReadWrongBook(cancellationToken,includeTree:false,transaction:tx);
                if (!book.IsSuccess) return new Result<WrongCleanup>(null,book.Error);
                var targets = EligibleAttempts(meta,items,book.Data!,removed);
                int eligible = targets.Select(k=>k.QuestionId).Distinct().Count();
                if (action == WrongCleanupAction.Remove && eligible > 0)
                {
                    if (!exists)
                    {
                        cmd.CommandText = """
                            CREATE TABLE wrong_removed(
                                origin TEXT NOT NULL, question_id TEXT NOT NULL, review TEXT NOT NULL,
                                PRIMARY KEY(origin,question_id));
                            CREATE INDEX wrong_removed_review ON wrong_removed(review);
                            """;
                        cmd.ExecuteNonQuery();
                    }
                    cmd.CommandText = "INSERT OR IGNORE INTO wrong_removed(origin,question_id,review) VALUES($origin,$id,$round)";
                    var origin = cmd.Parameters.Add("$origin",SqliteType.Text);
                    var id = cmd.Parameters.Add("$id",SqliteType.Text);
                    foreach (var target in targets)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        origin.Value = target.SessionId;
                        id.Value = target.QuestionId;
                        cmd.ExecuteNonQuery();
                        removed.Add(target.QuestionId);
                    }
                    changed = eligible;
                    eligible = 0;
                }
                tx.Commit();
                return Result<WrongCleanup>.Ok(new(eligible,removed.Count,changed));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or SqliteException or
                UnauthorizedAccessException or JsonException or FormatException)
            {
                return E<WrongCleanup>("CLEANUP_FAILED",e.Message);
            }
        }
    },cancellationToken);
}
