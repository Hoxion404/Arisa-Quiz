namespace QuizApp.Contracts;

public enum CatalogKind { Group, Bank, Chapter, Question }
public enum PlacementSide { End, Before, After }
public sealed record CatalogNodeRef(CatalogKind Kind, string Id);
public sealed record CatalogGroup(string Id, string Title, int Order);
public sealed record CatalogBankPlacement(string BankId, string? GroupId, int Order);
public sealed record CatalogView(
    long Revision, LibraryTree Tree, IReadOnlyList<CatalogGroup> Groups,
    IReadOnlyList<CatalogBankPlacement> BankPlacements);
public sealed record Placement(PlacementSide Side = PlacementSide.End, string? AnchorId = null);
public sealed record CatalogWrite(string OperationId, long ExpectedCatalogRevision);
public sealed record SaveContainerCommand(
    CatalogWrite Write, CatalogKind Kind, string? Id, string Title,
    CatalogNodeRef? Parent = null);
public sealed record MoveNodesCommand(
    CatalogWrite Write, IReadOnlyList<CatalogNodeRef> Nodes,
    CatalogNodeRef? Destination, Placement Placement);
public sealed record ReorderSiblingsCommand(
    CatalogWrite Write, IReadOnlyList<CatalogNodeRef> Nodes, Placement Placement);
public sealed record CatalogWriteResult(long Revision, IReadOnlyList<CatalogNodeRef> Affected);
public sealed record QuestionContent(
    QuestionType Type, string Stem, IReadOnlyList<OptionDto> Options,
    QuestionAnswerDto Answer, string Explanation,
    IReadOnlyList<MediaRef>? StemMedia = null, IReadOnlyList<MediaRef>? ExplanationMedia = null);
public sealed record CreateQuestionCommand(
    CatalogWrite Write, string BankId, string? ChapterId, QuestionContent Content,
    IReadOnlyList<AssetDto>? Assets = null);
public sealed record QuestionEditorView(
    string BankId, QuestionDto Question, IReadOnlyList<AssetDto> Assets, long CatalogRevision);

public sealed record DeleteTarget(CatalogNodeRef Node, string? ExpectedRevisionId = null);
public sealed record DeleteSelection(long ExpectedCatalogRevision, IReadOnlyList<DeleteTarget> Targets);
public sealed record TrashObject(CatalogNodeRef Node, string Title, IReadOnlyList<string> ParentTitles);
public sealed record TrashScope(IReadOnlyList<TrashObject> Objects,
    int GroupCount, int BankCount, int ChapterCount, int QuestionCount);
public sealed record DeletePreview(long Revision, string PreviewToken, TrashScope Scope);
public sealed record DeleteCatalogCommand(CatalogWrite Write, DeleteSelection Selection, string PreviewToken);
public sealed record TrashEntry(string BatchId, DateTimeOffset DeletedUtc, TrashScope Scope);
public sealed record TrashView(long Revision, IReadOnlyList<TrashEntry> Entries);
public sealed record RestoreCatalogCommand(CatalogWrite Write, string BatchId);
public sealed record PurgeTrashCommand(CatalogWrite Write, string BatchId);
public sealed record EmptyTrashCommand(CatalogWrite Write, IReadOnlyList<string> ExpectedBatchIds);
public sealed record TrashWriteResult(long Revision, string BatchId, int QuestionCount);
public sealed record TrashPurgeResult(long Revision, int BatchCount, int GroupCount, int BankCount, int ChapterCount, int QuestionCount);

public interface ICatalogEditor
{
    Task<Result<CatalogView>> GetCatalogAsync(CancellationToken ct = default);
    Task<Result<QuestionEditorView>> GetQuestionAsync(string questionId, CancellationToken ct = default);
    Task<Result<CatalogWriteResult>> SaveContainerAsync(SaveContainerCommand command, CancellationToken ct = default);
    Task<Result<CatalogWriteResult>> MoveNodesAsync(MoveNodesCommand command, CancellationToken ct = default);
    Task<Result<CatalogWriteResult>> ReorderSiblingsAsync(ReorderSiblingsCommand command, CancellationToken ct = default);
    Task<Result<QuestionEditorView>> CreateQuestionAsync(CreateQuestionCommand command, CancellationToken ct = default);
    Task<Result<DeletePreview>> PreviewDeleteAsync(DeleteSelection selection, CancellationToken ct = default);
    Task<Result<TrashWriteResult>> DeleteAsync(DeleteCatalogCommand command, CancellationToken ct = default);
    Task<Result<TrashView>> ListTrashAsync(CancellationToken ct = default);
    Task<Result<TrashWriteResult>> RestoreAsync(RestoreCatalogCommand command, CancellationToken ct = default);
    Task<Result<TrashPurgeResult>> PurgeTrashAsync(PurgeTrashCommand command, CancellationToken ct = default);
    Task<Result<TrashPurgeResult>> EmptyTrashAsync(EmptyTrashCommand command, CancellationToken ct = default);
}

public sealed record FirstReleaseServices(ICatalogEditor Catalog);
