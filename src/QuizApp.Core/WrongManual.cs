using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    private const string VisibleManualWrong = """
        NOT EXISTS (SELECT 1 FROM wrong_removed r
                    WHERE r.origin=wm.entry_id AND r.question_id=wm.question_id)
        """;

    private static bool HasManualWrong(SqliteConnection db, SqliteTransaction? tx)
    {
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='wrong_manual'";
        return check.ExecuteScalar() != null;
    }

    private static void EnsureManualWrongTable(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS wrong_manual(
                entry_id TEXT PRIMARY KEY,
                question_id TEXT NOT NULL,
                session_id TEXT NOT NULL,
                body TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS wrong_manual_question ON wrong_manual(question_id);
            """;
        cmd.ExecuteNonQuery();
    }

    private static bool IsQuestionActiveInWrongBook(SqliteConnection db, SqliteTransaction? tx, string questionId,
        bool hasRemoved, bool hasManual)
    {
        using var q = db.CreateCommand();
        q.Transaction = tx;
        q.Parameters.AddWithValue("$q", questionId);
        q.CommandText = hasRemoved
            ? "SELECT 1 FROM wrong_details d WHERE d.question_id=$q AND " + VisibleWrong + " LIMIT 1"
            : "SELECT 1 FROM wrong_details d WHERE d.question_id=$q LIMIT 1";
        if (q.ExecuteScalar() != null) return true;
        if (!hasManual) return false;
        q.CommandText = hasRemoved
            ? "SELECT 1 FROM wrong_manual wm WHERE wm.question_id=$q AND " + VisibleManualWrong + " LIMIT 1"
            : "SELECT 1 FROM wrong_manual wm WHERE wm.question_id=$q LIMIT 1";
        return q.ExecuteScalar() != null;
    }

    public Task<Result<IReadOnlySet<string>>> GetActiveWrongQuestionIdsAsync(CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            try
            {
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var db = OpenCatalog();
                var hasRemoved = HasRemoved(db, null);
                var hasManual = HasManualWrong(db, null);
                using (var q = db.CreateCommand())
                {
                    q.CommandText = hasRemoved
                        ? "SELECT DISTINCT d.question_id FROM wrong_details d WHERE " + VisibleWrong
                        : "SELECT DISTINCT d.question_id FROM wrong_details d";
                    using var r = q.ExecuteReader();
                    while (r.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ids.Add(r.GetString(0));
                    }
                }
                if (hasManual)
                {
                    using var q = db.CreateCommand();
                    q.CommandText = hasRemoved
                        ? "SELECT DISTINCT wm.question_id FROM wrong_manual wm WHERE " + VisibleManualWrong
                        : "SELECT DISTINCT wm.question_id FROM wrong_manual wm";
                    using var r = q.ExecuteReader();
                    while (r.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ids.Add(r.GetString(0));
                    }
                }
                return Result<IReadOnlySet<string>>.Ok(ids);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException or InvalidDataException)
            {
                return E<IReadOnlySet<string>>("READ_FAILED", error.Message);
            }
        }, cancellationToken);

    public Task<Result<WrongAddResult>> AddManualWrongAsync(string sessionId, string questionId,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(sessionId) || !U(questionId))
                return E<WrongAddResult>("VALIDATION_FAILED", "会话或题目 ID 无效");
            try
            {
                var (meta, items) = Load(sessionId);
                if (meta.TrashedUtc != null)
                    return E<WrongAddResult>("NOT_FOUND", "请先从存档回收站恢复");
                if (meta.ExamDeadlineUtc != null && meta.State != nameof(SessionState.Finished))
                    return E<WrongAddResult>("EXAM_IN_PROGRESS", "模拟考交卷后才能加入错题本");

                var matched = items.Select((item, index) => (item, index))
                    .FirstOrDefault(x => string.Equals(x.item.Question.Id, questionId, StringComparison.OrdinalIgnoreCase));
                if (matched.item is null)
                    return E<WrongAddResult>("NOT_FOUND", "当前练习不包含该题目");

                var (item, index) = matched;
                var sourceBank = item.FromWrongBook
                    ? item.SourceBank
                    : (U(meta.BankId) && meta.BankId != Guid.Empty.ToString() ? new BankDto(meta.BankId, meta.BankTitle ?? "") : null);
                using var c = OpenCatalog();
                using var tx = c.BeginTransaction();
                var hasRemoved = HasRemoved(c, tx);
                var hasManual = HasManualWrong(c, tx);
                var alreadyActive = IsQuestionActiveInWrongBook(c, tx, item.Question.Id, hasRemoved, hasManual);

                // If this question was actually answered wrong in this session, record it as a real mistake
                // rather than a manual entry, unless this session's mistake row already exists.
                if (item.State == AnswerState.Graded && item.Feedback?.IsCorrect == false)
                {
                    using var q = c.CreateCommand();
                    q.Transaction = tx;
                    q.CommandText = "INSERT OR IGNORE INTO wrong_entries(question_id,body) VALUES($q,$b)";
                    q.Parameters.AddWithValue("$q", item.Question.Id);
                    q.Parameters.AddWithValue("$b", S(item.Question));
                    q.ExecuteNonQuery();

                    q.CommandText = "INSERT OR IGNORE INTO wrong_details(session_id,question_id,body) VALUES($s,$q,$b)";
                    q.Parameters.Clear();
                    q.Parameters.AddWithValue("$s", meta.Id);
                    q.Parameters.AddWithValue("$q", item.Question.Id);
                    q.Parameters.AddWithValue("$b", S(new WrongDetailDto(
                        meta.Id, item.Question.Id, item.Question.RevisionId, DateTime.UtcNow,
                        item.Question, item.Feedback.IsCorrect, item.Draft, meta.Title, index)
                    {
                        Assets = item.Assets.ToArray(),
                        SourceBank = sourceBank
                    }));
                    var detailAdded = q.ExecuteNonQuery();
                    if (detailAdded == 1)
                    {
                        tx.Commit();
                        return Result<WrongAddResult>.Ok(new(alreadyActive ? 0 : 1, 1));
                    }
                    if (alreadyActive)
                    {
                        tx.Commit();
                        return Result<WrongAddResult>.Ok(new(0, 0));
                    }
                    // The question's earlier wrong attempt in this same session was removed from the mistake notebook.
                    // Re-adding it now adds a manual membership entry without fabricating a new mistake count.
                }
                else if (alreadyActive)
                {
                    tx.Commit();
                    return Result<WrongAddResult>.Ok(new(0, 0));
                }

                if (!hasManual) EnsureManualWrongTable(c, tx);
                var entryId = Guid.NewGuid().ToString("D");
                var manual = new WrongDetailDto(
                    meta.Id,
                    item.Question.Id,
                    item.Question.RevisionId,
                    DateTime.UtcNow,
                    item.Question,
                    item.Feedback?.IsCorrect,
                    item.Draft,
                    meta.Title,
                    index)
                {
                    Assets = item.Assets.ToArray(),
                    SourceBank = sourceBank,
                    IsManual = true,
                    OriginId = entryId
                };
                using (var add = c.CreateCommand())
                {
                    add.Transaction = tx;
                    add.CommandText = "INSERT INTO wrong_manual(entry_id,question_id,session_id,body) VALUES($e,$q,$s,$b)";
                    add.Parameters.AddWithValue("$e", entryId);
                    add.Parameters.AddWithValue("$q", item.Question.Id);
                    add.Parameters.AddWithValue("$s", meta.Id);
                    add.Parameters.AddWithValue("$b", S(manual));
                    add.ExecuteNonQuery();
                }
                tx.Commit();
                return Result<WrongAddResult>.Ok(new(1, 0));
            }
            catch (OperationCanceledException) { throw; }
            catch (FileNotFoundException) { return E<WrongAddResult>("NOT_FOUND", "存档不存在", sessionId); }
            catch (InvalidDataException e) { return E<WrongAddResult>("DATA_CORRUPT", e.Message, sessionId); }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
            {
                return E<WrongAddResult>("SAVE_FAILED", "加入错题本失败：" + e.Message, sessionId);
            }
        }
    }, cancellationToken);
}
