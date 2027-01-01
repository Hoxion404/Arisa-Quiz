namespace QuizApp.Contracts;

public enum QuestionType { Single, Multiple, Indefinite, Fill, Short }
public enum SessionState { InProgress, Finished, Corrupt }
public enum AnswerState { Unanswered, Skipped, Graded, PendingSelfReview }
public enum OrderMode { Sequential, Random }
public enum SelectionScope { All, Chapters }
public enum PracticeAction { SaveDraft, Navigate, Skip, Submit, SelfReview, Finish }
public enum Verdict { Correct, Incorrect }
public enum ErrorSeverity { Error, Warning }
public sealed record AppError(string Code, string Message, string? Location = null, string? Field = null);
public sealed record Result<T>(T? Data, AppError? Error) { public bool IsSuccess => Error is null; public static Result<T> Ok(T value) => new(value, null); public static Result<T> Fail(string code, string message, string? location = null, string? field = null) => new(default, new(code,message,location,field)); }
public sealed record ImportIssue(string Id, ErrorSeverity Severity, string Code, string Message, string? Location = null, string? Field = null);
public sealed record MediaRef(string AssetId, string Alt);
public sealed record AssetDto(string Id, string MimeType, string DataBase64);
public sealed record OptionDto(string Id, string Text)
{
 public IReadOnlyList<MediaRef>? Media { get; init; }
}
public sealed record BlankAnswerDto(string Id, IReadOnlyList<string> Accepted);
public sealed record PointDto(string Id, string Text);
public sealed record QuestionAnswerDto(IReadOnlyList<string>? OptionIds = null, IReadOnlyList<BlankAnswerDto>? Blanks = null, string? Reference = null, IReadOnlyList<PointDto>? Points = null);
public sealed record ChapterDto(string Id, string? ParentId, string Title, int Order);
public sealed record QuestionDto(string Id, string RevisionId, string? ChapterId, int Order, QuestionType Type, string Stem, IReadOnlyList<OptionDto> Options, QuestionAnswerDto? Answer, string Explanation, IReadOnlyList<MediaRef>? StemMedia = null, IReadOnlyList<MediaRef>? ExplanationMedia = null);
public sealed record BankDto(string Id, string Title, string? GroupTitle = null);
public sealed record BankDocument(string Format, int SchemaVersion, BankDto Bank, IReadOnlyList<ChapterDto> Chapters, IReadOnlyList<QuestionDto> Questions, IReadOnlyList<AssetDto> Assets);
public sealed record ImportQuestionDraft(QuestionDto? Question, IReadOnlyList<ImportIssue> Issues);
public sealed record ImportPreview(string StageId, int Revision, BankDto CandidateBank, IReadOnlyList<ChapterDto> Chapters, IReadOnlyList<ImportQuestionDraft> Questions, IReadOnlyList<AssetDto> Assets, IReadOnlyList<ImportIssue> Issues, bool CanCommit);
public sealed record ImportOptions(string? Format = null);
public sealed record ImportSource(string Path);
public enum ImportMode { Create, Clone, PurgeTrashAndCreate }
public enum ImportConflictKind { None, Active, TrashSameNameBank, TrashAmbiguous, ActiveAndTrash }
public sealed record ImportTrashTarget(string BatchId, string BankId, string Title, string? GroupTitle, DateTimeOffset DeletedUtc, int ChapterCount, int QuestionCount);
public sealed record ImportConflictBatch(string BatchId, DateTimeOffset DeletedUtc, string SummaryTitle, bool IsGroupBatch, bool IsPartialBatch, int BankCount, int ChapterCount, int QuestionCount);
public sealed record ImportConflictInfo(ImportConflictKind Kind, long CatalogRevision, IReadOnlyList<string> ActiveBankTitles, ImportTrashTarget? PurgeTarget, IReadOnlyList<ImportConflictBatch> TrashBatches, string? AmbiguityReason = null);
public sealed record ImportCommitAction(ImportMode Mode, IReadOnlyList<string>? AcknowledgedWarningIds = null, string? ExpectedTrashBatchId = null, long? ExpectedCatalogRevision = null);
public sealed record ImportReceipt(string BankId, int QuestionCount, IReadOnlyDictionary<string,int> TypeCounts, string ReceiptId, bool AlreadyCommitted);
public sealed record DraftPatch(QuestionDto? Question, BankDto? Bank = null);
public sealed record PageRequest(int PageSize = 100, string? Continuation = null);
public sealed record Page<T>(IReadOnlyList<T> Items, string? Continuation);
public sealed record LibraryTree(IReadOnlyList<BankDto> Banks, IReadOnlyList<ChapterDto> Chapters, IReadOnlyDictionary<string,string>? ChapterBankIds = null);
public sealed record QuestionFilter(string? BankId = null, IReadOnlyList<string>? ChapterIds = null, IReadOnlyList<QuestionType>? Types = null)
{
 public bool RootOnly { get; init; }
}
public sealed record SaveQuestionCommand(string BankId, QuestionDto Question, string? ExpectedRevisionId = null, IReadOnlyList<AssetDto>? Assets = null)
{
 public long? ExpectedCatalogRevision { get; init; }
}
public sealed record SessionScope(SelectionScope Scope, IReadOnlyList<string>? ChapterIds = null);
public sealed record ExamOptions(int Minutes, IReadOnlyDictionary<QuestionType, int> QuestionCounts);
public sealed record StartRequest(string OperationId, string BankId, SessionScope Scope, IReadOnlyList<QuestionType>? Types = null, OrderMode Order = OrderMode.Sequential)
{
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
 public ExamOptions? Exam { get; init; }
}
public sealed record SessionView(string SessionId, string Title, SessionState State, long Version, int CurrentIndex, int Total, int Answered, int Correct, int Wrong, int Skipped, int PendingSelfReview, string CreatedUtc, string FilePath)
{
 public bool IsWrongPractice { get; init; }
 public string Category { get; init; } = "";
 public DateTimeOffset? TrashedUtc { get; init; }
 public int CorrectStreak { get; init; }
 public int BestCorrectStreak { get; init; }
 public DateTimeOffset? ExamDeadlineUtc { get; init; }
 public DateTimeOffset? ExamSubmittedUtc { get; init; }
 public string? BankId { get; init; }
 public string? BankTitle { get; init; }
}
public sealed record PromptView(string QuestionId, string RevisionId, QuestionType Type, string Stem, IReadOnlyList<OptionDto> Options, IReadOnlyList<MediaRef> StemMedia, IReadOnlyList<string> BlankIds, IReadOnlyList<AssetDto>? Assets = null);
public sealed record AnswerInput(IReadOnlyList<string>? OptionIds = null, IReadOnlyDictionary<string,string>? Blanks = null, string? Text = null);
public sealed record FeedbackView(AnswerState State, bool? IsCorrect, QuestionAnswerDto? Answer, string Explanation, IReadOnlyList<MediaRef> ExplanationMedia, IReadOnlyList<string> MetPointIds);
public sealed record PracticeItemView(int ItemIndex, PromptView Prompt, AnswerInput? Draft, FeedbackView? Feedback)
{
 public AnswerState State { get; init; } = AnswerState.Unanswered;
}
public sealed record SessionOpenView(SessionView Session, PracticeItemView? CurrentItem);
public sealed record PracticeCommand(string SessionId, string OperationId, long ExpectedVersion, int ItemIndex, PracticeAction Action, AnswerInput? Answer = null, int? TargetIndex = null, IReadOnlyList<string>? MetPointIds = null, Verdict? Verdict = null);
public sealed record PracticeUpdateView(SessionView Session, FeedbackView? Feedback);
public enum WrongCleanupAction { Preview, Remove, Undo }
public sealed record WrongCleanup(int Eligible, int Undoable, int Changed);
public sealed record WrongAddResult(int NewQuestions, int NewDetails);
public enum FavoriteSourceKind { Catalog, Session }
public sealed record FavoriteSource(FavoriteSourceKind Kind, string Id);
public sealed record FavoriteDto(string QuestionId, bool IsFavorite, QuestionDto Snapshot, string? BankTitle);
public sealed record WrongKey(string SessionId, string QuestionId, string RevisionId);
public sealed record WrongQuestion(WrongKey Key, BankDto? Source, IReadOnlyList<WrongDetailDto> Attempts)
{
 public IReadOnlyList<WrongDetailDto> History { get; init; } = Attempts;
 public int MistakeCount => History.Count(x => !x.IsManual);
 public bool IsManuallyAdded => Attempts.Any(x => x.IsManual);
 public bool Matches(string? bankId) => bankId == null || (Source?.Id ?? "") == bankId;
}
public enum WrongFolderKind { All, Group, Bank, Chapter, Direct, LostChapter, LostBank, Unknown }
public sealed record WrongFolder(WrongFolderKind Kind, string Id, string Title,
    IReadOnlyList<WrongQuestion> Questions, IReadOnlyList<WrongFolder> Children);
public sealed record WrongBook(IReadOnlyList<WrongQuestion> Questions, int Unavailable, WrongFolder Root);
public sealed record WrongDetailDto(string SessionId, string QuestionId, string RevisionId, DateTime AddedUtc, QuestionDto Snapshot, bool? IsCorrect, AnswerInput? SubmittedAnswer = null, string? SessionTitle = null, int? ItemIndex = null)
{
 public BankDto? SourceBank { get; init; }
 public IReadOnlyList<AssetDto>? Assets { get; init; }
 public bool IsManual { get; init; }
 public string? OriginId { get; init; }
}
public sealed record StatsFilter(DateOnly? From = null, DateOnly? To = null, string? BankId = null, IReadOnlyList<QuestionType>? Types = null);
public sealed record StatsDto(int Sessions, int Answered, int Correct, int Wrong, int PendingSelfReview, int Skipped);
public sealed record StatsSession(string Id, string Title, string BankId, string BankTitle, string? Subject, DateOnly StartedOn);
public sealed record StatsActivity(string SessionId, DateOnly Day, QuestionType Type, bool UsesStartDate,
 int Correct, int Wrong, int Pending, int Skipped);
public sealed record PracticeTime(string SessionId, DateOnly Day, long Milliseconds);
public sealed record StatsReport(IReadOnlyList<StatsSession> Sessions, IReadOnlyList<StatsActivity> Activities, int UnreadableArchives)
{
 public IReadOnlyList<PracticeTime> StudyTimes { get; init; } = [];
}
public sealed record PomodoroPreset(string Name, int FocusMinutes, int BreakMinutes);
public sealed record AppSettings(string Theme = "Light")
{
 public bool ParticleFeedbackEnabled { get; init; } = true;
 public bool CorrectSoundEnabled { get; init; } = true;
 public bool ShowArisa { get; init; } = true;
 public bool BackgroundGlow { get; init; } = true;
 public string Language { get; init; } = "zh-CN";
 public int FocusMinutes { get; init; } = 25;
 public int BreakMinutes { get; init; } = 5;
 public IReadOnlyList<PomodoroPreset> PomodoroPresets { get; init; } = [];
 public long CompletedFocusMilliseconds { get; init; }
 public bool MilestoneFeedbackEnabled { get; init; } = true;
}
public sealed record ImportProgress(string Stage, int Completed, int Total, string? Message = null);

public interface ILibraryService {
 Task<Result<LibraryTree>> ListTreeAsync(CancellationToken cancellationToken = default);
 Task<Result<Page<QuestionDto>>> ListQuestionsAsync(QuestionFilter filter, PageRequest page, CancellationToken cancellationToken = default);
 Task<Result<QuestionDto>> SaveNodeAsync(SaveQuestionCommand command, CancellationToken cancellationToken = default);
}
public interface IImportService {
 Task<Result<ImportPreview>> StageAsync(IReadOnlyList<ImportSource> sources, ImportOptions options, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default);
 Task<Result<ImportPreview>> UpdateDraftAsync(string stageId, int revision, string questionId, DraftPatch patch, CancellationToken cancellationToken = default);
 Task<Result<ImportConflictInfo>> InspectConflictAsync(string stageId, int revision, CancellationToken cancellationToken = default);
 Task<Result<ImportReceipt>> CommitAsync(string stageId, int revision, ImportCommitAction action, CancellationToken cancellationToken = default);
 Task<Result<bool>> CancelAsync(string stageId, CancellationToken cancellationToken = default);
}
public interface IExportService
{
 Task<Result<string>> ExportBankAsync(string bankId, string path, CancellationToken cancellationToken = default);
 Task<Result<string>> ExportDataAsync(string path, CancellationToken cancellationToken = default);
}
public enum ArchiveAction { Categorize, Trash, Restore, Purge }
public enum ArchiveOrder { Newest, Oldest, NameAscending, NameDescending }
public static class ArchiveQuery
{
 public static IEnumerable<SessionView> Filter(IEnumerable<SessionView> source, bool trash, string? category,
     ArchiveOrder order, Func<SessionView,string> title)
 {
    var rows = source.Where(s => s.TrashedUtc.HasValue == trash && (category == null || s.Category == category));
    static DateTimeOffset Time(SessionView row) => DateTimeOffset.TryParse(row.CreatedUtc, out var t) ? t : DateTimeOffset.MinValue;
    return (order switch {
        ArchiveOrder.NameAscending => rows.OrderBy(title, StringComparer.CurrentCultureIgnoreCase),
        ArchiveOrder.NameDescending => rows.OrderByDescending(title, StringComparer.CurrentCultureIgnoreCase),
        ArchiveOrder.Oldest => rows.OrderBy(Time),
        _ => rows.OrderByDescending(Time)
    }).ThenBy(s => s.SessionId, StringComparer.Ordinal);
 }
}
public interface IPracticeService {
 Task<Result<WrongCleanup>> CleanupWrongAsync(string sessionId, WrongCleanupAction action, CancellationToken cancellationToken = default);
 Task<Result<WrongBook>> GetWrongBookAsync(CancellationToken cancellationToken = default);
 Task<Result<SessionView>> StartWrongAsync(string operationId, IReadOnlyList<WrongKey> selected, string label, CancellationToken cancellationToken = default);
 Task<Result<SessionView>> StartWrongAsync(string operationId, IReadOnlyList<WrongKey> selected, string label, OrderMode order, CancellationToken cancellationToken = default);
 Task<Result<IReadOnlyList<SessionView>>> ArchivesAsync(CancellationToken cancellationToken = default);
 Task<Result<bool>> ManageArchiveAsync(SessionView expected, ArchiveAction action, string? category = null);
 Task<Result<SessionView>> StartAsync(StartRequest request, CancellationToken cancellationToken = default);
 Task<Result<IReadOnlyDictionary<QuestionType,int>>> GetExamAvailabilityAsync(string bankId, SessionScope scope, CancellationToken cancellationToken = default);
 Task<IReadOnlyList<SessionView>> GetActiveExamsAsync(CancellationToken cancellationToken = default);
 Task<Result<Page<SessionView>>> ListAsync(PageRequest page, CancellationToken cancellationToken = default);
 Task<Result<SessionOpenView>> OpenAsync(string sessionId, CancellationToken cancellationToken = default);
 Task<Result<PracticeItemView>> GetItemAsync(string sessionId, int itemIndex, CancellationToken cancellationToken = default);
 Task<Result<PracticeUpdateView>> UpdateAsync(PracticeCommand command, CancellationToken cancellationToken = default);
}
public interface IRecordService {
 Task<Result<WrongAddResult>> AddWrongAsync(string sessionId, IReadOnlyList<string>? questionIds = null, CancellationToken cancellationToken = default);
 Task<Result<WrongAddResult>> AddManualWrongAsync(string sessionId, string questionId, CancellationToken cancellationToken = default);
 Task<Result<IReadOnlySet<string>>> GetActiveWrongQuestionIdsAsync(CancellationToken cancellationToken = default);
 Task<Result<Page<WrongDetailDto>>> ListWrongAsync(PageRequest page, CancellationToken cancellationToken = default);
 Task<Result<FavoriteDto>> SetFavoriteAsync(string questionId, bool isFavorite, FavoriteSource source, CancellationToken cancellationToken = default);
 Task<Result<Page<FavoriteDto>>> ListFavoritesAsync(PageRequest page, CancellationToken cancellationToken = default);
 Task<Result<StatsDto>> GetStatsAsync(StatsFilter filter, CancellationToken cancellationToken = default);
 Task<Result<StatsReport>> GetStatsReportAsync(CancellationToken cancellationToken = default);
 Task<Result<bool>> RecordPracticeTimeAsync(PracticeTime entry, CancellationToken cancellationToken = default);
 Task<Result<IReadOnlyList<PracticeTime>>> GetPracticeTimesAsync(CancellationToken cancellationToken = default);
}
public interface ISettingsService { Task<Result<AppSettings>> GetAsync(CancellationToken cancellationToken = default); Task<Result<AppSettings>> SaveAsync(AppSettings settings, CancellationToken cancellationToken = default); }
public sealed record QuizServices(ILibraryService Library, IImportService Import, IExportService Export, IPracticeService Practice, IRecordService Records, ISettingsService Settings, string DataRoot) : IDisposable
{
 public FirstReleaseServices? FirstRelease { get; init; }
 public void Dispose() { if (Library is IDisposable disposable) disposable.Dispose(); }
}
