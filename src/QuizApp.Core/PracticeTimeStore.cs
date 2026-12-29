using System.Globalization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    private static void EnsurePracticeTimeTable(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS practice_time (
                session_id TEXT NOT NULL,
                day TEXT NOT NULL,
                milliseconds INTEGER NOT NULL,
                PRIMARY KEY(session_id, day)
            );
            """;
        command.ExecuteNonQuery();
    }

    public Task<Result<bool>> RecordPracticeTimeAsync(PracticeTime entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!U(entry.SessionId) || entry.Milliseconds <= 0) return Task.FromResult(E<bool>("VALIDATION_FAILED", "刷题计时记录无效"));
        try
        {
            using var connection = OpenPracticeTimeConnection(FindSession(entry.SessionId), SqliteOpenMode.ReadWrite);
            EnsurePracticeTimeTable(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO practice_time(session_id, day, milliseconds) VALUES($id,$day,$duration)
                ON CONFLICT(session_id,day) DO UPDATE SET milliseconds=milliseconds+excluded.milliseconds
                """;
            command.Parameters.AddWithValue("$id", entry.SessionId);
            command.Parameters.AddWithValue("$day", entry.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$duration", entry.Milliseconds);
            command.ExecuteNonQuery();
            return Task.FromResult(Result<bool>.Ok(true));
        }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Task.FromResult(E<bool>("SAVE_FAILED", error.Message));
        }
    }

    private static void ReadPracticeTimes(SqliteConnection connection, List<PracticeTime> result, string? owner)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='practice_time'";
        if (command.ExecuteScalar() is null) return;
        command.CommandText = "SELECT session_id,day,milliseconds FROM practice_time";
        using var rows = command.ExecuteReader();
        while (rows.Read())
            if ((owner is null || owner.Equals(rows.GetString(0), StringComparison.OrdinalIgnoreCase)) &&
                DateOnly.TryParseExact(rows.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                result.Add(new(rows.GetString(0), day, rows.GetInt64(2)));
    }

    public Task<Result<IReadOnlyList<PracticeTime>>> GetPracticeTimesAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = new List<PracticeTime>();
            using (var legacy = OpenPracticeTimeConnection(catalog, SqliteOpenMode.ReadOnly))
                ReadPracticeTimes(legacy, result, owner: null);
            foreach (var path in Directory.EnumerateFiles(sessions, "*.quizsession", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryGetCanonicalArchiveId(path, out var id)) continue;
                try
                {
                    using var connection = OpenPracticeTimeConnection(path, SqliteOpenMode.ReadOnly);
                    ReadPracticeTimes(connection, result, id);
                }
                catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning("Practice time unavailable for {0}: {1}", id, error.Message);
                }
            }
            return Result<IReadOnlyList<PracticeTime>>.Ok(result.GroupBy(row => (row.SessionId, row.Day))
                .Select(group => new PracticeTime(group.Key.SessionId, group.Key.Day, group.Sum(row => row.Milliseconds))).ToArray());
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        { return E<IReadOnlyList<PracticeTime>>("READ_FAILED", error.Message); }
    }, cancellationToken);

    private static SqliteConnection OpenPracticeTimeConnection(string file, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = mode, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }
}
