using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    public Task<Result<WrongBook>> GetWrongBookAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => ReadWrongBook(cancellationToken), cancellationToken);

    private Result<WrongBook> ReadWrongBook(CancellationToken token, bool includeTree = true, SqliteTransaction? transaction = null)
    {
        try
        {
            using var owned = transaction == null ? OpenCatalog() : null;
            var db = transaction?.Connection ?? owned!;
            var hasRemoved = HasRemoved(db, transaction);
            var hasManual = HasManualWrong(db, transaction);
            using var query = db.CreateCommand();
            query.Transaction = transaction;
            // Include past mistake attempts only for questions that have since re-entered the book.
            if (includeTree && hasRemoved)
            {
                var activeCte = hasManual
                    ? """
                      WITH active AS (
                          SELECT d.question_id FROM wrong_details d
                          LEFT JOIN wrong_removed m ON m.origin=d.session_id AND m.question_id=d.question_id
                          WHERE m.origin IS NULL
                          UNION
                          SELECT wm.question_id FROM wrong_manual wm
                          LEFT JOIN wrong_removed m ON m.origin=wm.entry_id AND m.question_id=wm.question_id
                          WHERE m.origin IS NULL
                      )
                      """
                    : """
                      WITH active AS (
                          SELECT DISTINCT d.question_id FROM wrong_details d
                          LEFT JOIN wrong_removed m ON m.origin=d.session_id AND m.question_id=d.question_id
                          WHERE m.origin IS NULL
                      )
                      """;
                query.CommandText = activeCte + """
                    SELECT d.rowid,d.session_id,d.question_id,d.body,m.origin IS NOT NULL
                    FROM wrong_details d JOIN active a ON a.question_id=d.question_id
                    LEFT JOIN wrong_removed m ON m.origin=d.session_id AND m.question_id=d.question_id
                    ORDER BY d.rowid DESC
                    """;
            }
            else
            {
                query.CommandText = WrongRows(db, transaction);
            }
            var rows = new List<(long Id, string Session, string Question, string Body, bool Removed)>();
            using (var reader = query.ExecuteReader())
                while (reader.Read())
                    rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.FieldCount > 4 && reader.GetBoolean(4)));

            var manualRows = new List<(string EntryId, string Session, string Question, string Body)>();
            if (hasManual)
            {
                using var manualQuery = db.CreateCommand();
                manualQuery.Transaction = transaction;
                manualQuery.CommandText = hasRemoved
                    ? "SELECT wm.entry_id,wm.session_id,wm.question_id,wm.body FROM wrong_manual wm WHERE " + VisibleManualWrong + " ORDER BY wm.rowid DESC"
                    : "SELECT wm.entry_id,wm.session_id,wm.question_id,wm.body FROM wrong_manual wm ORDER BY wm.rowid DESC";
                using var reader = manualQuery.ExecuteReader();
                while (reader.Read())
                    manualRows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }

            var valid = new List<WrongDetailDto>();
            var past = new List<WrongDetailDto>();
            var unavailable = 0;
            var sources = new Dictionary<string, BankDto?>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var detail = D<WrongDetailDto>(row.Body);
                    if (detail == null || !U(row.Session) || !U(row.Question) || detail.SessionId != row.Session ||
                        detail.QuestionId != row.Question || detail.IsCorrect == true)
                    {
                        unavailable++;
                        continue;
                    }
                    detail = TryRepairWrongDetail(db, row.Id, row.Body, detail, persist: false) ?? detail;
                    var question = detail.Snapshot;
                    var assets = detail.Assets ?? [];
                    if (question == null || question.Id != row.Question || detail.RevisionId != question.RevisionId ||
                        Validate(new BankDocument("local-quiz-bank", 1, new(row.Session, "Snapshot"), [],
                            [question with { ChapterId = null }], assets), row.Question).Count != 0)
                    {
                        unavailable++;
                        continue;
                    }
                    var source = detail.SourceBank;
                    if (source == null)
                    {
                        if (!sources.TryGetValue(row.Session, out source))
                            sources[row.Session] = source = LegacySource(db, row.Session, transaction);
                    }
                    (row.Removed ? past : valid).Add(detail with
                    {
                        SourceBank = U(source?.Id) ? source : null,
                        Snapshot = question with { Options = question.Options ?? [] },
                        Assets = assets,
                        IsManual = false,
                        OriginId = null
                    });
                }
                catch (Exception error) when (error is JsonException or ArgumentException or NullReferenceException or FormatException)
                {
                    unavailable++;
                }
            }
            foreach (var row in manualRows)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var detail = D<WrongDetailDto>(row.Body);
                    if (detail == null || !U(row.EntryId) || !U(row.Session) || !U(row.Question) ||
                        detail.SessionId != row.Session || detail.QuestionId != row.Question || !detail.IsManual)
                    {
                        unavailable++;
                        continue;
                    }
                    var question = detail.Snapshot;
                    var assets = detail.Assets ?? [];
                    if (question == null || question.Id != row.Question || detail.RevisionId != question.RevisionId ||
                        Validate(new BankDocument("local-quiz-bank", 1, new(row.Session, "Snapshot"), [],
                            [question with { ChapterId = null }], assets), row.Question).Count != 0)
                    {
                        unavailable++;
                        continue;
                    }
                    var source = detail.SourceBank;
                    if (source == null)
                    {
                        if (!sources.TryGetValue(row.Session, out source))
                            sources[row.Session] = source = LegacySource(db, row.Session, transaction);
                    }
                    valid.Add(detail with
                    {
                        SourceBank = U(source?.Id) ? source : null,
                        Snapshot = question with { Options = question.Options ?? [] },
                        Assets = assets,
                        IsManual = true,
                        OriginId = row.EntryId
                    });
                }
                catch (Exception error) when (error is JsonException or ArgumentException or NullReferenceException or FormatException)
                {
                    unavailable++;
                }
            }

            var questions = new List<WrongQuestion>();
            var previous = past.ToLookup(x => x.QuestionId, StringComparer.OrdinalIgnoreCase);
            foreach (var group in valid.GroupBy(x => x.QuestionId, StringComparer.OrdinalIgnoreCase))
            {
                var attempts = group.OrderByDescending(x => x.AddedUtc).ThenBy(x => x.IsManual ? 1 : 0).ToArray();
                var latest = attempts[0];
                var source = attempts.Select(x => x.SourceBank).FirstOrDefault(b => b != null);
                var history = previous.Contains(latest.QuestionId)
                    ? attempts.Concat(previous[latest.QuestionId].Where(x => x.SourceBank?.Id == source?.Id))
                        .OrderByDescending(x => x.AddedUtc).ThenBy(x => x.IsManual ? 1 : 0).ToArray()
                    : attempts;
                questions.Add(new(new(latest.SessionId, latest.QuestionId, latest.RevisionId), source, attempts)
                { History = history });
            }

            var root = new WrongFolder(WrongFolderKind.All, "", "", questions, []);
            if (questions.Count > 0)
            {
                CatalogSnapshot catalog;
                if (transaction != null)
                {
                    catalog = ReadCatalogSnapshot(db, transaction);
                }
                else
                {
                    using var tx = db.BeginTransaction();
                    catalog = ReadCatalogSnapshot(db, tx);
                    tx.Commit();
                }
                questions = OrderWrongQuestions(catalog, questions);
                root = includeTree
                    ? BuildWrongTree(catalog, questions)
                    : new WrongFolder(WrongFolderKind.All, "", "", questions, []);
            }
            return Result<WrongBook>.Ok(new(questions, unavailable, root));
        }
        catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException or InvalidDataException)
        {
            return E<WrongBook>("READ_FAILED", error.Message);
        }
    }

    // A legacy attempt belongs to its original session, never to a guessed title.
    private BankDto? LegacySource(SqliteConnection db, string sessionId, SqliteTransaction? transaction)
    {
        try
        {
            var meta = TryReadMeta(FindSession(sessionId));
            if (meta?.Id == sessionId && meta.BankId != Guid.Empty.ToString())
                return new(meta.BankId, meta.BankTitle ?? "");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { }
        try
        {
            using var query = db.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='archive_totals'";
            if (query.ExecuteScalar() == null) return null;
            query.CommandText = "SELECT body FROM archive_totals WHERE session_id=$session";
            query.Parameters.AddWithValue("$session", sessionId);
            if (query.ExecuteScalar() is string body && D<ArchiveTotals>(body)?.Session is { } old &&
                old.Id == sessionId && old.BankId != Guid.Empty.ToString()) return new(old.BankId, old.BankTitle);
        }
        catch (JsonException) { }
        return null;
    }

    public Task<Result<SessionView>> StartWrongAsync(string operationId, IReadOnlyList<WrongKey> selected,
        string label, CancellationToken cancellationToken = default)
        => StartWrongAsync(operationId, selected, label, OrderMode.Sequential, cancellationToken);

    public Task<Result<SessionView>> StartWrongAsync(string operationId, IReadOnlyList<WrongKey> selected,
        string label, OrderMode order, CancellationToken cancellationToken = default)
    {
        var keys = selected.ToArray();
        return Task.Run(() =>
        {
            lock (gate)
            {
                if (!U(operationId) || keys.Length == 0 || !Enum.IsDefined(order) ||
                    keys.Any(k => k == null || !U(k.SessionId) || !U(k.QuestionId) || !U(k.RevisionId)) ||
                    string.IsNullOrWhiteSpace(label))
                    return E<SessionView>("EMPTY_SELECTION", "请选择有效错题");
                try
                {
                    var unique = keys.DistinctBy(k => k.QuestionId, StringComparer.OrdinalIgnoreCase).ToArray();
                    var canonical = unique.OrderBy(k => k.QuestionId, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(k => k.RevisionId, StringComparer.Ordinal)
                        .ThenBy(k => k.SessionId, StringComparer.Ordinal)
                        .ToArray();
                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"wrong:{order}:" + S(canonical))));
                    var prior = FindCreatedSession(operationId, hash);
                    if (prior != null) return prior;
                    var result = ReadWrongBook(cancellationToken, includeTree: false);
                    if (!result.IsSuccess) return new Result<SessionView>(null, result.Error);
                    var orderedBook = result.Data!.Questions;
                    var rankByKey = new Dictionary<WrongKey, int>(orderedBook.Count);
                    var available = new Dictionary<WrongKey, WrongQuestion>(orderedBook.Count);
                    for (var i = 0; i < orderedBook.Count; i++)
                    {
                        rankByKey[orderedBook[i].Key] = i;
                        available[orderedBook[i].Key] = orderedBook[i];
                    }
                    var chosen = new List<(int Rank, WrongQuestion Question)>(unique.Length);
                    foreach (var key in unique)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!available.TryGetValue(key, out var question))
                            return E<SessionView>("STALE_WRONG", "错题已变化，请重新选择");
                        chosen.Add((rankByKey[key], question));
                    }
                    chosen.Sort((a, b) => a.Rank.CompareTo(b.Rank));

                    var items = new List<SessionItem>(chosen.Count);
                    foreach (var (_, question) in chosen)
                    {
                        var latest = question.Attempts[0];
                        items.Add(new(latest.Snapshot, "", AnswerState.Unanswered, null, null, latest.Assets ?? [])
                        {
                            FromWrongBook = true,
                            SourceBank = question.Source,
                            WrongOrigins = question.Attempts.Where(a => a.SourceBank?.Id == question.Source?.Id)
                                .Select(a => new WrongKey(a.OriginId ?? a.SessionId, a.QuestionId, a.RevisionId))
                                .Distinct()
                                .ToArray()
                        });
                    }
                    var seed = 0;
                    if (order == OrderMode.Random)
                    {
                        seed = RandomNumberGenerator.GetInt32(int.MaxValue);
                        var rng = new Random(seed);
                        for (var i = items.Count - 1; i > 0; i--)
                        {
                            var j = rng.Next(i + 1);
                            (items[i], items[j]) = (items[j], items[i]);
                        }
                    }
                    var bankIds = items.Select(i => i.SourceBank?.Id).Distinct().ToArray();
                    var bankId = bankIds.Length == 1 ? bankIds[0] : null;
                    return SaveRound(bankId ?? Guid.Empty.ToString(), label, seed, items, operationId, hash, null);
                }
                catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException or InvalidDataException)
                {
                    return E<SessionView>("SAVE_FAILED", error.Message);
                }
            }
        }, cancellationToken);
    }
}
