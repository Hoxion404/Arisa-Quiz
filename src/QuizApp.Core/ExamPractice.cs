using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    private static IEnumerable<QuestionDto> QuestionsInScope(BankDocument bank, SessionScope scope)
    {
        if (scope.Scope == SelectionScope.All) return bank.Questions;
        var allowed = new HashSet<string>(scope.ChapterIds ?? [], StringComparer.Ordinal);
        var children = bank.Chapters.Where(chapter => chapter.ParentId is not null).ToLookup(chapter => chapter.ParentId!);
        var queue = new Queue<string>(allowed);
        while (queue.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (allowed.Add(child.Id)) queue.Enqueue(child.Id);
        return bank.Questions.Where(question => question.ChapterId is { } chapter && allowed.Contains(chapter));
    }

    public Task<Result<IReadOnlyDictionary<QuestionType, int>>> GetExamAvailabilityAsync(string bankId, SessionScope scope,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bank = ReadBanks(bankId).FirstOrDefault();
        return bank is null ? E<IReadOnlyDictionary<QuestionType, int>>("NOT_FOUND", "题库不存在")
            : Result<IReadOnlyDictionary<QuestionType, int>>.Ok(QuestionsInScope(bank, scope).CountBy(question => question.Type).ToDictionary());
    }, cancellationToken);

    public Task<IReadOnlyList<SessionView>> GetActiveExamsAsync(CancellationToken cancellationToken = default) => Task.Run<IReadOnlyList<SessionView>>(() =>
    {
        var result = new List<SessionView>();
        foreach (var path in Directory.EnumerateFiles(sessions, "*.quizsession", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryReadMeta(path) is not { State: "InProgress", ExamDeadlineUtc: not null }) continue;
            try
            {
                var (session, items) = LoadFromPath(path);
                if (session.State == "InProgress") result.Add(View(session, items, path));
            }
            catch (Exception issue) when (issue is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException) { }
        }
        return result;
    }, cancellationToken);

    private static bool ValidExamDraft(QuestionDto question, AnswerInput? answer)
    {
        if (question.Type is not (QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite)) return true;
        var selections = answer?.OptionIds ?? [];
        return (question.Type != QuestionType.Single || selections.Count <= 1) &&
            selections.Count == selections.Distinct(StringComparer.Ordinal).Count() &&
            selections.All(id => (question.Options ?? []).Any(option => option.Id == id));
    }

    private static SessionItem FinalizeExamItem(SessionItem item, DateTimeOffset submitted)
    {
        var question = item.Question;
        var supplied = question.Type switch
        {
            QuestionType.Fill => item.Draft?.Blanks?.Values.Any(value => !string.IsNullOrWhiteSpace(value)) == true,
            QuestionType.Short => !string.IsNullOrWhiteSpace(item.Draft?.Text),
            _ => item.Draft?.OptionIds is { Count: > 0 }
        };
        var feedback = !supplied
            ? new FeedbackView(AnswerState.Skipped, null, question.Answer, question.Explanation, question.ExplanationMedia ?? [], [])
            : question.Type == QuestionType.Short
                ? new FeedbackView(AnswerState.PendingSelfReview, null, question.Answer, question.Explanation, question.ExplanationMedia ?? [], [])
                : Grade(question, item.Draft);
        return item with { State = feedback.State, Feedback = feedback, ActivityUtc = submitted };
    }
}
