using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    private static int AdvanceStreak(int current, PracticeAction action, bool? correct)
    {
        if (action == PracticeAction.Skip) return 0;
        if (action is not (PracticeAction.Submit or PracticeAction.SelfReview)) return current;
        return correct switch { true => current + 1, false => 0, _ => current };
    }

    private static SessionMeta LoadCorrectStreak(SqliteConnection connection, SqliteTransaction? transaction,
        SessionMeta session, int questionCount)
    {
        if (session.CorrectStreak is int current && session.BestCorrectStreak is int best &&
            current >= 0 && best >= current && best <= questionCount)
            return session;

        // Older archives already recorded the accepted operations and their receipts.
        // Replay their saved grading order, independent of the order of questions in the bank.
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT json_extract(request, '$.Action'), json_extract(result, '$.Feedback.IsCorrect')
            FROM ops
            WHERE json_valid(request) AND json_valid(result)
            ORDER BY json_extract(result, '$.Session.Version'), rowid
            """;
        using var entries = command.ExecuteReader();
        current = 0;
        best = 0;
        while (entries.Read())
        {
            if (entries.IsDBNull(0) || !Enum.TryParse<PracticeAction>(entries.GetString(0), true, out var action))
                continue;
            bool? correct = entries.IsDBNull(1) ? null : entries.GetInt64(1) != 0;
            current = Math.Min(questionCount, AdvanceStreak(current, action, correct));
            best = Math.Max(best, current);
        }
        return session with { CorrectStreak = current, BestCorrectStreak = best };
    }
}
