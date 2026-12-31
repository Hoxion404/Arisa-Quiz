using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
 const int TrashDataVersion=1;

 sealed record TrashBankSummary(string BankId,string BankTitle,string? GroupTitle);
 sealed record TrashStoredScope(int Version,TrashScope Scope,IReadOnlyList<TrashBankSummary> Banks);
 sealed record TrashReservedNode(string Id,CatalogKind Kind,string? OwnerBankId,int? ArraySlot);
 sealed record TrashBankPayload(string BankId,string? GroupId,int PlacementOrder,
  BankDocument? WholeDocument,IReadOnlyList<ChapterDto> Chapters,
  IReadOnlyList<QuestionDto> Questions,IReadOnlyList<AssetDto> Assets);
 sealed record TrashPayload(int Version,string BatchId,TrashScope Scope,CatalogGroup? Group,
  IReadOnlyList<TrashBankPayload> Banks,IReadOnlyList<TrashReservedNode> Reservations);
 sealed record AffectedNode(CatalogKind Kind,string Id,string? OwnerBankId,string? ParentId,
  int Order,string? RevisionId,int ArrayIndex,IReadOnlyList<string> AssetIds);
 sealed record ResolvedDeleteTarget(DeleteTarget Target,PlacedBank? Bank,CatalogGroup? Group,
  ChapterDto? Chapter,QuestionDto? Question,int ArrayIndex);
 sealed record DeleteAnalysis(DeleteSelection Selection,TrashScope Scope,CatalogGroup? Group,
  IReadOnlyList<TrashBankPayload> Banks,IReadOnlyList<TrashReservedNode> Reservations,
  IReadOnlyList<(string BankId,BankDocument? Updated)> BankUpdates,
  IReadOnlyList<TrashBankSummary> BankSummaries,IReadOnlyList<AffectedNode> Affected,
  string PreviewToken);

 // Kept AsyncLocal so a test can deterministically exercise the last cancellation boundary
 // without exposing a product API or affecting another concurrently-running test.
 static readonly AsyncLocal<Action?> BeforeTrashCommitTestHook=new();
 static readonly AsyncLocal<Action<string>?> BeforeCatalogBackupTestHook=new();

 static int TrashKindOrder(CatalogKind kind)=>kind switch
 {
  CatalogKind.Group=>0,CatalogKind.Bank=>1,CatalogKind.Chapter=>2,CatalogKind.Question=>3,_=>int.MaxValue
 };

 static bool ValidTrashId(string? value)=>Guid.TryParseExact(value,"D",out _);

 public Task<Result<DeletePreview>> PreviewDeleteAsync(DeleteSelection selection,CancellationToken ct=default)
 {
  lock(gate)
  {
   try
   {
    ct.ThrowIfCancellationRequested();
    using var c=OpenCatalog();using var tx=c.BeginTransaction();
    ValidateCatalogIdentityIndex(c,tx);
    var snapshot=ReadCatalogSnapshot(c,tx);
    var analysis=AnalyzeDelete(c,tx,snapshot,selection);
    if(analysis.Error is not null){tx.Rollback();return Task.FromResult(new Result<DeletePreview>(null,analysis.Error));}
    var result=new DeletePreview(snapshot.Revision,analysis.Value!.PreviewToken,analysis.Value.Scope);
    tx.Commit();return Task.FromResult(Result<DeletePreview>.Ok(result));
   }
   catch(OperationCanceledException){throw;}
   catch(InvalidDataException e){return Task.FromResult(E<DeletePreview>("DATA_CORRUPT","目录或回收站数据损坏："+e.Message));}
   catch(JsonException e){return Task.FromResult(E<DeletePreview>("DATA_CORRUPT","目录或回收站数据损坏："+e.Message));}
   catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException){return Task.FromResult(E<DeletePreview>("READ_FAILED","删除预览读取失败："+e.Message));}
  }
 }

 public Task<Result<TrashWriteResult>> DeleteAsync(DeleteCatalogCommand command,CancellationToken ct=default)
 {
  lock(gate)
  {
   try
   {
    ct.ThrowIfCancellationRequested();
    if(command is null||command.Selection is null||string.IsNullOrWhiteSpace(command.PreviewToken))
     return Task.FromResult(E<TrashWriteResult>("VALIDATION_FAILED","删除请求或预览令牌无效"));
    var writeError=ValidateCatalogWrite(command.Write);
    if(writeError is not null)return Task.FromResult(new Result<TrashWriteResult>(null,writeError));
    if(command.Selection.ExpectedCatalogRevision<0||command.Selection.Targets is null)
     return Task.FromResult(E<TrashWriteResult>("VALIDATION_FAILED","删除选择无效"));
    using var c=OpenCatalog();using var tx=c.BeginTransaction();
    var request=new{Operation="delete",Command=command};
    var replay=ReadCatalogReplay<TrashWriteResult>(c,tx,command.Write,request);
    if(replay is not null){tx.Rollback();return Task.FromResult(replay);}
    if(command.Selection.ExpectedCatalogRevision!=command.Write.ExpectedCatalogRevision)
     return Task.FromResult(E<TrashWriteResult>("VALIDATION_FAILED","删除命令与预览的目录版本不一致"));
    using(var prior=c.CreateCommand())
    {
     prior.Transaction=tx;prior.CommandText="SELECT 1 FROM catalog_trash WHERE batch_id=$id";prior.Parameters.AddWithValue("$id",command.Write.OperationId);
     if(prior.ExecuteScalar() is not null)return Task.FromResult(E<TrashWriteResult>("OPERATION_CONFLICT","删除操作号已属于一个回收站批次",command.Write.OperationId));
    }
    var snapshot=ReadCatalogSnapshot(c,tx);
    var analysis=AnalyzeDelete(c,tx,snapshot,command.Selection);
    if(analysis.Error is not null)return Task.FromResult(new Result<TrashWriteResult>(null,analysis.Error));
    var plan=analysis.Value!;
    if(snapshot.Revision!=command.Write.ExpectedCatalogRevision||!string.Equals(plan.PreviewToken,command.PreviewToken,StringComparison.Ordinal))
     return Task.FromResult(E<TrashWriteResult>("STALE_VERSION","目录、题目版本或预览内容已变化，请刷新后重新预览"));

    var deletedUtc=DateTimeOffset.UtcNow;
    var storedScope=new TrashStoredScope(TrashDataVersion,plan.Scope,plan.BankSummaries);
    var payload=new TrashPayload(TrashDataVersion,command.Write.OperationId,plan.Scope,plan.Group,plan.Banks,plan.Reservations);
    using(var addBatch=c.CreateCommand())
    {
     addBatch.Transaction=tx;addBatch.CommandText="INSERT INTO catalog_trash(batch_id,deleted_utc,scope,payload) VALUES($id,$utc,$scope,$payload)";
     addBatch.Parameters.AddWithValue("$id",command.Write.OperationId);
     addBatch.Parameters.AddWithValue("$utc",deletedUtc.ToString("O",CultureInfo.InvariantCulture));
     addBatch.Parameters.AddWithValue("$scope",S(storedScope));addBatch.Parameters.AddWithValue("$payload",S(payload));
     if(addBatch.ExecuteNonQuery()!=1)throw new InvalidDataException("回收站批次写入行数不符");
    }
    foreach(var update in plan.BankUpdates)
    {
     if(update.Updated is null)
     {
      using(var placement=c.CreateCommand()){placement.Transaction=tx;placement.CommandText="DELETE FROM bank_placements WHERE bank_id=$id";placement.Parameters.AddWithValue("$id",update.BankId);if(placement.ExecuteNonQuery()!=1)throw new InvalidDataException("待删除题库位置已变化");}
      using(var bank=c.CreateCommand()){bank.Transaction=tx;bank.CommandText="DELETE FROM banks WHERE id=$id";bank.Parameters.AddWithValue("$id",update.BankId);if(bank.ExecuteNonQuery()!=1)throw new InvalidDataException("待删除题库已变化");}
     }
     else WriteBank(c,tx,update.Updated);
    }
    if(plan.Group is not null)
    {
     using var removeGroup=c.CreateCommand();removeGroup.Transaction=tx;removeGroup.CommandText="DELETE FROM catalog_groups WHERE id=$id";removeGroup.Parameters.AddWithValue("$id",plan.Group.Id);
     if(removeGroup.ExecuteNonQuery()!=1)throw new InvalidDataException("待删除目录组已变化");
    }
    foreach(var reserved in plan.Reservations)
    {
     using var add=c.CreateCommand();add.Transaction=tx;
     add.CommandText="INSERT INTO catalog_trash_ids(id,kind,batch_id,owner_bank_id,array_slot) VALUES($id,$kind,$batch,$owner,$slot)";
     add.Parameters.AddWithValue("$id",reserved.Id);add.Parameters.AddWithValue("$kind",reserved.Kind.ToString());
     add.Parameters.AddWithValue("$batch",command.Write.OperationId);add.Parameters.AddWithValue("$owner",(object?)reserved.OwnerBankId??DBNull.Value);
     add.Parameters.AddWithValue("$slot",(object?)reserved.ArraySlot??DBNull.Value);
     if(add.ExecuteNonQuery()!=1)throw new InvalidDataException("回收站身份占位写入行数不符");
    }
    ValidateCatalogTrashData(c,tx,true);ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);
    var nextRevision=checked(snapshot.Revision+1);SetCatalogRevision(c,tx,nextRevision);
    var result=new TrashWriteResult(nextRevision,command.Write.OperationId,plan.Scope.QuestionCount);
    SaveCatalogReplay(c,tx,command.Write,request,result);
    BeforeTrashCommitTestHook.Value?.Invoke();ct.ThrowIfCancellationRequested();tx.Commit();
    return Task.FromResult(Result<TrashWriteResult>.Ok(result));
   }
   catch(OperationCanceledException){throw;}
   catch(SqliteException e){return Task.FromResult(E<TrashWriteResult>("SAVE_FAILED","删除事务未能提交："+e.Message));}
   catch(IOException e){return Task.FromResult(E<TrashWriteResult>("SAVE_FAILED","删除事务未能提交："+e.Message));}
   catch(UnauthorizedAccessException e){return Task.FromResult(E<TrashWriteResult>("SAVE_FAILED","删除事务未能提交："+e.Message));}
   catch(InvalidDataException e){return Task.FromResult(E<TrashWriteResult>("DATA_CORRUPT","目录或回收站数据损坏："+e.Message));}
   catch(JsonException e){return Task.FromResult(E<TrashWriteResult>("DATA_CORRUPT","目录或回收站数据损坏："+e.Message));}
  }
 }

 public Task<Result<TrashView>> ListTrashAsync(CancellationToken ct=default)
 {
  lock(gate)
  {
   try
   {
    ct.ThrowIfCancellationRequested();using var c=OpenCatalog();using var tx=c.BeginTransaction();
    var revision=CatalogRevision(c,tx);var entries=new List<TrashEntry>();
    using(var q=c.CreateCommand())
    {
     q.Transaction=tx;q.CommandText="SELECT batch_id,deleted_utc,scope FROM catalog_trash ORDER BY deleted_utc DESC,batch_id ASC";
     using var r=q.ExecuteReader();while(r.Read())
     {
      var batchId=r.GetString(0);var utc=r.GetString(1);var stored=D<TrashStoredScope>(r.GetString(2));
      ValidateStoredScope(stored,batchId);
      if(!DateTimeOffset.TryParseExact(utc,"O",CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var deleted)||deleted.Offset!=TimeSpan.Zero)
       throw new InvalidDataException($"批次 {batchId} 的删除时间无效");
      entries.Add(new(batchId,deleted,stored.Scope));
     }
    }
    tx.Commit();return Task.FromResult(Result<TrashView>.Ok(new(revision,entries)));
   }
   catch(OperationCanceledException){throw;}
   catch(InvalidDataException e){return Task.FromResult(E<TrashView>("DATA_CORRUPT","回收站摘要损坏："+e.Message));}
   catch(JsonException e){return Task.FromResult(E<TrashView>("DATA_CORRUPT","回收站摘要损坏："+e.Message));}
   catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException){return Task.FromResult(E<TrashView>("READ_FAILED","回收站读取失败："+e.Message));}
  }
 }

 public Task<Result<TrashWriteResult>> RestoreAsync(RestoreCatalogCommand command,CancellationToken ct=default)
 {
  lock(gate)
  {
   try
   {
    ct.ThrowIfCancellationRequested();
    if(command is null||!ValidTrashId(command.BatchId))return Task.FromResult(E<TrashWriteResult>("VALIDATION_FAILED","恢复批次 ID 无效"));
    var writeError=ValidateCatalogWrite(command.Write);
    if(writeError is not null)return Task.FromResult(new Result<TrashWriteResult>(null,writeError));
    using var c=OpenCatalog();using var tx=c.BeginTransaction();
    var request=new{Operation="restore",Command=command};
    var replay=ReadCatalogReplay<TrashWriteResult>(c,tx,command.Write,request);
    if(replay is not null){tx.Rollback();return Task.FromResult(replay);}
     var validatedPayloads=ValidateCatalogTrashData(c,tx,true)!;
    var snapshot=ReadCatalogSnapshot(c,tx);
    if(snapshot.Revision!=command.Write.ExpectedCatalogRevision)
     return Task.FromResult(E<TrashWriteResult>("STALE_VERSION","目录结构已变化，请刷新后恢复"));
    if(!validatedPayloads.TryGetValue(command.BatchId,out var payload))return Task.FromResult(E<TrashWriteResult>("NOT_FOUND","回收站批次不存在",command.BatchId));
    var conflict=ValidateRestoreParentsAndConflicts(c,tx,payload,command.BatchId);
    if(conflict is not null)return Task.FromResult(new Result<TrashWriteResult>(null,conflict));

    var restored=RestorePayloadData(c,tx,payload,command.BatchId);
    if(restored is not null)return Task.FromResult(new Result<TrashWriteResult>(null,restored));
    using(var remove=c.CreateCommand())
    {
     remove.Transaction=tx;remove.CommandText="DELETE FROM catalog_trash WHERE batch_id=$id";remove.Parameters.AddWithValue("$id",command.BatchId);
     if(remove.ExecuteNonQuery()!=1)throw new InvalidDataException("回收站批次在恢复期间已变化");
    }
    ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);
    var nextRevision=checked(snapshot.Revision+1);SetCatalogRevision(c,tx,nextRevision);
    var result=new TrashWriteResult(nextRevision,command.BatchId,payload.Scope.QuestionCount);
    SaveCatalogReplay(c,tx,command.Write,request,result);
    BeforeTrashCommitTestHook.Value?.Invoke();ct.ThrowIfCancellationRequested();tx.Commit();
    return Task.FromResult(Result<TrashWriteResult>.Ok(result));
   }
   catch(OperationCanceledException){throw;}
   catch(SqliteException e){return Task.FromResult(E<TrashWriteResult>("SAVE_FAILED","恢复事务未能提交："+e.Message));}
   catch(IOException e){return Task.FromResult(E<TrashWriteResult>("SAVE_FAILED","恢复事务未能提交："+e.Message));}
   catch(UnauthorizedAccessException e){return Task.FromResult(E<TrashWriteResult>("SAVE_FAILED","恢复事务未能提交："+e.Message));}
   catch(InvalidDataException e){return Task.FromResult(E<TrashWriteResult>("DATA_CORRUPT","回收站数据损坏："+e.Message));}
   catch(JsonException e){return Task.FromResult(E<TrashWriteResult>("DATA_CORRUPT","回收站数据损坏："+e.Message));}
  }
 }

 public Task<Result<TrashPurgeResult>> PurgeTrashAsync(PurgeTrashCommand command,CancellationToken ct=default)
 {
  lock(gate)
  {
   try
   {
    ct.ThrowIfCancellationRequested();
    if(command is null||!ValidTrashId(command.BatchId))return Task.FromResult(E<TrashPurgeResult>("VALIDATION_FAILED","永久删除的批次 ID 无效"));
    var writeError=ValidateCatalogWrite(command.Write);
    if(writeError is not null)return Task.FromResult(new Result<TrashPurgeResult>(null,writeError));
    using var c=OpenCatalog();using var tx=c.BeginTransaction();
    var request=new{Operation="purge-trash",Command=command};
    var replay=ReadCatalogReplay<TrashPurgeResult>(c,tx,command.Write,request);
    if(replay is not null){tx.Rollback();return Task.FromResult(replay);}
    var validatedPayloads=ValidateCatalogTrashData(c,tx,true)!;
    var snapshot=ReadCatalogSnapshot(c,tx);
    if(snapshot.Revision!=command.Write.ExpectedCatalogRevision)
     return Task.FromResult(E<TrashPurgeResult>("STALE_VERSION","目录或回收站已变化，请刷新后重试"));
    if(!validatedPayloads.TryGetValue(command.BatchId,out var payload))
     return Task.FromResult(E<TrashPurgeResult>("NOT_FOUND","回收站批次不存在",command.BatchId));
    var dependents=FindDependentTrashBatches(validatedPayloads,command.BatchId);
    if(dependents.Count>0)
     return Task.FromResult(E<TrashPurgeResult>("TRASH_DEPENDENT_EXISTS","回收站中仍有依赖此项的下级批次，请先永久删除相关下级批次，或清空回收站。",dependents[0],"dependent"));

    using(var remove=c.CreateCommand())
    {
     remove.Transaction=tx;remove.CommandText="DELETE FROM catalog_trash WHERE batch_id=$id";remove.Parameters.AddWithValue("$id",command.BatchId);
     if(remove.ExecuteNonQuery()!=1)throw new InvalidDataException("回收站批次在永久删除期间已变化");
    }
    CompactPartialTrashArraySlots(c,tx,validatedPayloads,payload);
    ValidateCatalogTrashData(c,tx,true);ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);
    var nextRevision=checked(snapshot.Revision+1);SetCatalogRevision(c,tx,nextRevision);
    var result=new TrashPurgeResult(nextRevision,1,payload.Scope.GroupCount,payload.Scope.BankCount,payload.Scope.ChapterCount,payload.Scope.QuestionCount);
    SaveCatalogReplay(c,tx,command.Write,request,result);
    BeforeTrashCommitTestHook.Value?.Invoke();ct.ThrowIfCancellationRequested();tx.Commit();
    return Task.FromResult(Result<TrashPurgeResult>.Ok(result));
   }
   catch(OperationCanceledException){throw;}
   catch(SqliteException e){return Task.FromResult(E<TrashPurgeResult>("SAVE_FAILED","永久删除事务未能提交："+e.Message));}
   catch(IOException e){return Task.FromResult(E<TrashPurgeResult>("SAVE_FAILED","永久删除事务未能提交："+e.Message));}
   catch(UnauthorizedAccessException e){return Task.FromResult(E<TrashPurgeResult>("SAVE_FAILED","永久删除事务未能提交："+e.Message));}
   catch(InvalidDataException e){return Task.FromResult(E<TrashPurgeResult>("DATA_CORRUPT","回收站数据损坏："+e.Message));}
   catch(JsonException e){return Task.FromResult(E<TrashPurgeResult>("DATA_CORRUPT","回收站数据损坏："+e.Message));}
  }
 }

 public Task<Result<TrashPurgeResult>> EmptyTrashAsync(EmptyTrashCommand command,CancellationToken ct=default)
 {
  lock(gate)
  {
   try
   {
    ct.ThrowIfCancellationRequested();
    if(command is null||command.ExpectedBatchIds is null||command.ExpectedBatchIds.Count==0)
     return Task.FromResult(E<TrashPurgeResult>("VALIDATION_FAILED","清空回收站必须明确当前批次范围"));
    var writeError=ValidateCatalogWrite(command.Write);
    if(writeError is not null)return Task.FromResult(new Result<TrashPurgeResult>(null,writeError));
    var expectedIds=new HashSet<string>(StringComparer.Ordinal);
    foreach(var id in command.ExpectedBatchIds)
     if(!ValidTrashId(id)||!expectedIds.Add(id))return Task.FromResult(E<TrashPurgeResult>("VALIDATION_FAILED","清空回收站批次列表无效或重复"));
    using var c=OpenCatalog();using var tx=c.BeginTransaction();
    var normalizedExpected=expectedIds.OrderBy(x=>x,StringComparer.Ordinal).ToArray();
    var request=new{Operation="empty-trash",command.Write,ExpectedBatchIds=normalizedExpected};
    var replay=ReadCatalogReplay<TrashPurgeResult>(c,tx,command.Write,request);
    if(replay is not null){tx.Rollback();return Task.FromResult(replay);}
    var validatedPayloads=ValidateCatalogTrashData(c,tx,true)!;
    var snapshot=ReadCatalogSnapshot(c,tx);
    if(snapshot.Revision!=command.Write.ExpectedCatalogRevision)
     return Task.FromResult(E<TrashPurgeResult>("STALE_VERSION","目录或回收站已变化，请刷新后重试"));
    if(validatedPayloads.Count==0||!expectedIds.SetEquals(validatedPayloads.Keys))
     return Task.FromResult(E<TrashPurgeResult>("STALE_VERSION","回收站内容已变化，请刷新核对后再清空"));

    var groupCount=0;var bankCount=0;var chapterCount=0;var questionCount=0;
    foreach(var item in validatedPayloads.Values)
    {
     groupCount=checked(groupCount+item.Scope.GroupCount);
     bankCount=checked(bankCount+item.Scope.BankCount);
     chapterCount=checked(chapterCount+item.Scope.ChapterCount);
     questionCount=checked(questionCount+item.Scope.QuestionCount);
    }
    using(var clear=c.CreateCommand())
    {
     clear.Transaction=tx;clear.CommandText="DELETE FROM catalog_trash";
     if(clear.ExecuteNonQuery()!=validatedPayloads.Count)throw new InvalidDataException("清空回收站删除行数不符");
    }
    using(var remaining=c.CreateCommand())
    {
     remaining.Transaction=tx;remaining.CommandText="SELECT COUNT(*) FROM catalog_trash_ids";
     if(Convert.ToInt64(remaining.ExecuteScalar())!=0)throw new InvalidDataException("清空回收站后仍残留身份占位");
    }
    ValidateCatalogTrashData(c,tx,true);ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);
    var nextRevision=checked(snapshot.Revision+1);SetCatalogRevision(c,tx,nextRevision);
    var result=new TrashPurgeResult(nextRevision,validatedPayloads.Count,groupCount,bankCount,chapterCount,questionCount);
    SaveCatalogReplay(c,tx,command.Write,request,result);
    BeforeTrashCommitTestHook.Value?.Invoke();ct.ThrowIfCancellationRequested();tx.Commit();
    return Task.FromResult(Result<TrashPurgeResult>.Ok(result));
   }
   catch(OperationCanceledException){throw;}
   catch(SqliteException e){return Task.FromResult(E<TrashPurgeResult>("SAVE_FAILED","清空回收站事务未能提交："+e.Message));}
   catch(IOException e){return Task.FromResult(E<TrashPurgeResult>("SAVE_FAILED","清空回收站事务未能提交："+e.Message));}
   catch(UnauthorizedAccessException e){return Task.FromResult(E<TrashPurgeResult>("SAVE_FAILED","清空回收站事务未能提交："+e.Message));}
   catch(InvalidDataException e){return Task.FromResult(E<TrashPurgeResult>("DATA_CORRUPT","回收站数据损坏："+e.Message));}
   catch(JsonException e){return Task.FromResult(E<TrashPurgeResult>("DATA_CORRUPT","回收站数据损坏："+e.Message));}
  }
 }

 static IReadOnlyList<string> FindDependentTrashBatches(IReadOnlyDictionary<string,TrashPayload> payloads,string targetBatchId)
 {
  if(!payloads.TryGetValue(targetBatchId,out var target))return [];
  var purgedGroupId=target.Group?.Id;
  var purgedWholeBankIds=target.Banks.Where(b=>b.WholeDocument is not null).Select(b=>b.BankId).ToHashSet(StringComparer.Ordinal);
  var purgedPartialChaptersByBank=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
  foreach(var bank in target.Banks.Where(b=>b.WholeDocument is null&&b.Chapters.Count>0))
  {
   if(!purgedPartialChaptersByBank.TryGetValue(bank.BankId,out var chapters))purgedPartialChaptersByBank.Add(bank.BankId,chapters=new(StringComparer.Ordinal));
   foreach(var chapter in bank.Chapters)chapters.Add(chapter.Id);
  }
  var dependents=new List<string>();
  foreach(var (batchId,other) in payloads.OrderBy(x=>x.Key,StringComparer.Ordinal))
  {
   if(string.Equals(batchId,targetBatchId,StringComparison.Ordinal))continue;
   var depends=false;
   if(purgedGroupId is not null&&other.Banks.Any(b=>b.WholeDocument is not null&&string.Equals(b.GroupId,purgedGroupId,StringComparison.Ordinal)))depends=true;
   if(!depends&&other.Banks.Any(b=>b.WholeDocument is null&&purgedWholeBankIds.Contains(b.BankId)))depends=true;
   if(!depends&&purgedPartialChaptersByBank.Count>0)
   {
    foreach(var ob in other.Banks.Where(b=>b.WholeDocument is null))
    {
     if(!purgedPartialChaptersByBank.TryGetValue(ob.BankId,out var purgedChapters))continue;
     if(ob.Chapters.Any(ch=>ch.ParentId is not null&&purgedChapters.Contains(ch.ParentId))||
        ob.Questions.Any(q=>q.ChapterId is not null&&purgedChapters.Contains(q.ChapterId)))
     {depends=true;break;}
    }
   }
   if(depends)dependents.Add(batchId);
  }
  return dependents;
 }

 static void CompactPartialTrashArraySlots(SqliteConnection c,SqliteTransaction tx,IReadOnlyDictionary<string,TrashPayload> payloads,TrashPayload purged)
 {
  var removedByKey=purged.Reservations
   .Where(r=>r.OwnerBankId is not null&&r.ArraySlot.HasValue&&(r.Kind is CatalogKind.Chapter or CatalogKind.Question))
   .GroupBy(r=>(BankId:r.OwnerBankId!,r.Kind))
   .ToDictionary(g=>g.Key,g=>g.Select(x=>x.ArraySlot!.Value).OrderBy(x=>x).ToArray());
  if(removedByKey.Count==0)return;
  foreach(var (batchId,other) in payloads)
  {
   if(string.Equals(batchId,purged.BatchId,StringComparison.Ordinal))continue;
   var changed=false;
   var updatedReservations=new List<TrashReservedNode>(other.Reservations.Count);
   foreach(var node in other.Reservations)
   {
    if(node.OwnerBankId is not null&&node.ArraySlot.HasValue&&removedByKey.TryGetValue((node.OwnerBankId,node.Kind),out var removedSlots))
    {
     var shift=removedSlots.Count(s=>s<node.ArraySlot.Value);
     if(shift>0)
     {
      var nextSlot=checked(node.ArraySlot.Value-shift);
      updatedReservations.Add(node with{ArraySlot=nextSlot});
      changed=true;
      continue;
     }
    }
    updatedReservations.Add(node);
   }
   if(!changed)continue;
   var updatedPayload=other with{Reservations=updatedReservations};
   using(var updateBatch=c.CreateCommand())
   {
    updateBatch.Transaction=tx;updateBatch.CommandText="UPDATE catalog_trash SET payload=$payload WHERE batch_id=$batch";
    updateBatch.Parameters.AddWithValue("$payload",S(updatedPayload));updateBatch.Parameters.AddWithValue("$batch",batchId);
    if(updateBatch.ExecuteNonQuery()!=1)throw new InvalidDataException("压缩回收站槽位时目标批次缺失");
   }
   foreach(var node in updatedReservations)
   {
    if(node.OwnerBankId is null||!node.ArraySlot.HasValue)continue;
    using var updateSlot=c.CreateCommand();updateSlot.Transaction=tx;
    updateSlot.CommandText="UPDATE catalog_trash_ids SET array_slot=$slot WHERE id=$id AND kind=$kind AND batch_id=$batch";
    updateSlot.Parameters.AddWithValue("$slot",node.ArraySlot.Value);updateSlot.Parameters.AddWithValue("$id",node.Id);
    updateSlot.Parameters.AddWithValue("$kind",node.Kind.ToString());updateSlot.Parameters.AddWithValue("$batch",batchId);
    if(updateSlot.ExecuteNonQuery()!=1)throw new InvalidDataException("压缩回收站槽位时身份占位缺失");
   }
  }
 }

 static Dictionary<string,DateTimeOffset> ReadTrashDeletedUtcByBatch(SqliteConnection c,SqliteTransaction tx)
 {
  var result=new Dictionary<string,DateTimeOffset>(StringComparer.Ordinal);
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT batch_id,deleted_utc FROM catalog_trash";
  using var r=q.ExecuteReader();
  while(r.Read())
  {
   var id=r.GetString(0);var utc=r.GetString(1);
   if(!DateTimeOffset.TryParseExact(utc,"O",CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var deleted)||deleted.Offset!=TimeSpan.Zero)
    throw new InvalidDataException($"批次 {id} 的删除时间无效");
   result.Add(id,deleted);
  }
  return result;
 }

 sealed record AnalysisResult(DeleteAnalysis? Value,AppError? Error);

 static AnalysisResult AnalyzeDelete(SqliteConnection c,SqliteTransaction tx,CatalogSnapshot snapshot,DeleteSelection? selection)
 {
  if(selection is null||selection.ExpectedCatalogRevision<0||selection.Targets is null||selection.Targets.Count==0)
   return new(null,new AppError("VALIDATION_FAILED","必须选择一个或多个目录对象"));
  if(selection.ExpectedCatalogRevision!=snapshot.Revision)
   return new(null,new AppError("STALE_VERSION","目录结构已变化，请刷新后重新预览"));

  var distinct=new Dictionary<(CatalogKind Kind,string Id),DeleteTarget>();
  foreach(var target in selection.Targets)
  {
   if(target is null||target.Node is null||!Enum.IsDefined(target.Node.Kind)||!ValidTrashId(target.Node.Id))
    return new(null,new AppError("VALIDATION_FAILED","删除节点类型或 ID 无效"));
   if(target.Node.Kind==CatalogKind.Question)
   {
    if(!ValidTrashId(target.ExpectedRevisionId))return new(null,new AppError("VALIDATION_FAILED","题目删除必须携带当前题目版本",target.Node.Id,"revisionId"));
   }
   else if(target.ExpectedRevisionId is not null)
    return new(null,new AppError("VALIDATION_FAILED","目录节点不能携带题目版本",target.Node.Id,"revisionId"));
   var key=(target.Node.Kind,target.Node.Id);
   if(distinct.TryGetValue(key,out var prior))
   {
    if(!string.Equals(prior.ExpectedRevisionId,target.ExpectedRevisionId,StringComparison.Ordinal))
     return new(null,new AppError("VALIDATION_FAILED","重复选择的题目版本不一致",target.Node.Id,"revisionId"));
   }
   else distinct.Add(key,target);
  }
  if(distinct.Count==0)return new(null,new AppError("VALIDATION_FAILED","删除选择不能为空"));
  var kinds=distinct.Keys.Select(x=>x.Kind).Distinct().ToArray();
  if(kinds.Length!=1)return new(null,new AppError("VALIDATION_FAILED","不能混合选择目录节点和题目"));
  var kind=kinds[0];
  if(kind!=CatalogKind.Question&&distinct.Count!=1)return new(null,new AppError("VALIDATION_FAILED","一次只能选择一个目录节点"));
  var frozenTargets=distinct.Values.OrderBy(x=>TrashKindOrder(x.Node.Kind)).ThenBy(x=>x.Node.Id,StringComparer.Ordinal).ToArray();
  var frozen=new DeleteSelection(selection.ExpectedCatalogRevision,frozenTargets);
  var groups=snapshot.Groups.ToDictionary(x=>x.Id,StringComparer.Ordinal);
  var resolved=new List<ResolvedDeleteTarget>();
  foreach(var target in frozenTargets)
  {
   switch(target.Node.Kind)
   {
    case CatalogKind.Group:
    {
     var group=snapshot.Groups.FirstOrDefault(x=>string.Equals(x.Id,target.Node.Id,StringComparison.Ordinal));
     if(group is null)return new(null,new AppError("NOT_FOUND","目录组不存在",target.Node.Id));
     resolved.Add(new(target,null,group,null,null,-1));break;
    }
    case CatalogKind.Bank:
    {
     var bank=snapshot.Banks.FirstOrDefault(x=>string.Equals(x.Id,target.Node.Id,StringComparison.Ordinal));
     if(bank is null)return new(null,new AppError("NOT_FOUND","题库不存在",target.Node.Id));
     resolved.Add(new(target,bank,null,null,null,-1));break;
    }
    case CatalogKind.Chapter:
    {
     var matches=snapshot.Banks.SelectMany(bank=>bank.Document.Chapters.Select((chapter,index)=>(bank,chapter,index)))
      .Where(x=>string.Equals(x.chapter.Id,target.Node.Id,StringComparison.Ordinal)).ToArray();
     if(matches.Length==0)return new(null,new AppError("NOT_FOUND","章节不存在",target.Node.Id));
     if(matches.Length!=1)return new(null,new AppError("DATA_CORRUPT","章节 ID 不唯一",target.Node.Id));
     resolved.Add(new(target,matches[0].bank,null,matches[0].chapter,null,matches[0].index));break;
    }
    case CatalogKind.Question:
    {
     var matches=snapshot.Banks.SelectMany(bank=>bank.Document.Questions.Select((question,index)=>(bank,question,index)))
      .Where(x=>string.Equals(x.question.Id,target.Node.Id,StringComparison.Ordinal)).ToArray();
     if(matches.Length==0)return new(null,new AppError("NOT_FOUND","题目不存在",target.Node.Id));
     if(matches.Length!=1)return new(null,new AppError("DATA_CORRUPT","题目 ID 不唯一",target.Node.Id));
     if(!string.Equals(matches[0].question.RevisionId,target.ExpectedRevisionId,StringComparison.Ordinal))
      return new(null,new AppError("STALE_VERSION","题目版本已变化，请刷新后重新预览",target.Node.Id,"revisionId"));
     resolved.Add(new(target,matches[0].bank,null,null,matches[0].question,matches[0].index));break;
    }
    default:return new(null,new AppError("VALIDATION_FAILED","不支持删除根节点或未知节点类型"));
   }
  }
  if(kind==CatalogKind.Question)
  {
   var locations=resolved.Select(x=>(x.Bank!.Id,x.Question!.ChapterId)).Distinct().ToArray();
   if(locations.Length!=1)return new(null,new AppError("VALIDATION_FAILED","多题删除必须位于同一题库的同一直属位置"));
  }

  var affected=new List<AffectedNode>();var directObjects=new List<(TrashObject Object,int GroupOrder,int BankOrder,int ParentOrder,int Order,int ArrayIndex)>();
  var reservations=new List<TrashReservedNode>();var payloadBanks=new List<TrashBankPayload>();
  var bankUpdates=new List<(string BankId,BankDocument? Updated)>();var summaries=new List<TrashBankSummary>();CatalogGroup? removedGroup=null;
  void AddNode(CatalogKind nodeKind,string id,string? owner,string? parent,int order,string? revision,int arrayIndex,IEnumerable<string>? assets=null)
   =>affected.Add(new(nodeKind,id,owner,parent,order,revision,arrayIndex,(assets??[]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()));
  void AddWholeBank(PlacedBank bank)
  {
   var doc=bank.Document;var summary=MakeTrashBankSummary(bank,groups);summaries.Add(summary);
   payloadBanks.Add(new(bank.Id,bank.GroupId,bank.Order,doc,[],[],[]));
   reservations.Add(new(bank.Id,CatalogKind.Bank,null,bank.Order));
   AddNode(CatalogKind.Bank,bank.Id,null,bank.GroupId,bank.Order,null,-1);
   for(var i=0;i<doc.Chapters.Count;i++){var chapter=doc.Chapters[i];reservations.Add(new(chapter.Id,CatalogKind.Chapter,bank.Id,null));AddNode(CatalogKind.Chapter,chapter.Id,bank.Id,chapter.ParentId,chapter.Order,null,i);}
   for(var i=0;i<doc.Questions.Count;i++){var question=doc.Questions[i];reservations.Add(new(question.Id,CatalogKind.Question,bank.Id,null));AddNode(CatalogKind.Question,question.Id,bank.Id,question.ChapterId,question.Order,question.RevisionId,i,QuestionAssetIds(question));}
   bankUpdates.Add((bank.Id,null));
  }

  if(kind==CatalogKind.Group)
  {
   removedGroup=resolved[0].Group!;reservations.Add(new(removedGroup.Id,CatalogKind.Group,null,removedGroup.Order));
   AddNode(CatalogKind.Group,removedGroup.Id,null,null,removedGroup.Order,null,-1);
   directObjects.Add((new(new(CatalogKind.Group,removedGroup.Id),removedGroup.Title,[]),removedGroup.Order,-1,-1,removedGroup.Order,-1));
   foreach(var bank in snapshot.Banks.Where(x=>string.Equals(x.GroupId,removedGroup.Id,StringComparison.Ordinal)).OrderBy(x=>x.Order).ThenBy(x=>x.Id,StringComparer.Ordinal))AddWholeBank(bank);
  }
  else if(kind==CatalogKind.Bank)
  {
   var bank=resolved[0].Bank!;AddWholeBank(bank);
   var groupOrder=bank.GroupId is null?int.MaxValue:groups[bank.GroupId].Order;
   directObjects.Add((new(new(CatalogKind.Bank,bank.Id),bank.Document.Bank.Title,ParentTitlesForBank(bank,groups)),groupOrder,bank.Order,-1,bank.Order,-1));
  }
  else
  {
   var bank=resolved[0].Bank!;var document=bank.Document;var chapterIds=new HashSet<string>(StringComparer.Ordinal);var questionIds=new HashSet<string>(StringComparer.Ordinal);
   if(kind==CatalogKind.Chapter)
   {
    var root=resolved[0].Chapter!;chapterIds=DescendantChapterIds(document,root.Id);
    foreach(var question in document.Questions)if(question.ChapterId is not null&&chapterIds.Contains(question.ChapterId))questionIds.Add(question.Id);
   }
   else foreach(var item in resolved)questionIds.Add(item.Question!.Id);
   var removedChapters=document.Chapters.Where(x=>chapterIds.Contains(x.Id)).ToArray();
   var removedQuestions=document.Questions.Where(x=>questionIds.Contains(x.Id)).ToArray();
   var chapterSlots=LogicalArraySlots(c,tx,bank.Id,CatalogKind.Chapter,document.Chapters.Select(x=>x.Id));
   var questionSlots=LogicalArraySlots(c,tx,bank.Id,CatalogKind.Question,document.Questions.Select(x=>x.Id));
   foreach(var chapter in removedChapters)
   {
    if(!chapterSlots.TryGetValue(chapter.Id,out var slot))return new(null,new AppError("DATA_CORRUPT","章节数组槽位无法计算",chapter.Id));
    reservations.Add(new(chapter.Id,CatalogKind.Chapter,bank.Id,slot));
   }
   foreach(var question in removedQuestions)
   {
    if(!questionSlots.TryGetValue(question.Id,out var slot))return new(null,new AppError("DATA_CORRUPT","题目数组槽位无法计算",question.Id));
    reservations.Add(new(question.Id,CatalogKind.Question,bank.Id,slot));
   }
   var removedAssetIds=removedQuestions.SelectMany(QuestionAssetIds).ToHashSet(StringComparer.Ordinal);
   var remainingAssetIds=document.Questions.Where(x=>!questionIds.Contains(x.Id)).SelectMany(QuestionAssetIds).ToHashSet(StringComparer.Ordinal);
   var payloadAssets=document.Assets.Where(x=>removedAssetIds.Contains(x.Id)).OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray();
   var exclusiveAssetIds=removedAssetIds.Where(id=>!remainingAssetIds.Contains(id)).ToHashSet(StringComparer.Ordinal);
   var updated=document with
   {
    Chapters=document.Chapters.Where(x=>!chapterIds.Contains(x.Id)).ToArray(),
    Questions=document.Questions.Where(x=>!questionIds.Contains(x.Id)).ToArray(),
    Assets=document.Assets.Where(x=>!exclusiveAssetIds.Contains(x.Id)).ToArray()
   };
   var issue=Validate(updated,bank.Id,allowUndefinedQuestionTypes:true);if(issue.Count>0)return new(null,new AppError("DATA_CORRUPT",$"活动题库无法安全删除：{issue[0].Message}",issue[0].Location,issue[0].Field));
   var summary=MakeTrashBankSummary(bank,groups);summaries.Add(summary);
   payloadBanks.Add(new(bank.Id,bank.GroupId,bank.Order,null,removedChapters,removedQuestions,payloadAssets));
   bankUpdates.Add((bank.Id,updated));
   for(var i=0;i<removedChapters.Length;i++)
   {
    var chapter=removedChapters[i];AddNode(CatalogKind.Chapter,chapter.Id,bank.Id,chapter.ParentId,chapter.Order,null,chapterSlots[chapter.Id]);
   }
   for(var i=0;i<removedQuestions.Length;i++)
   {
    var question=removedQuestions[i];AddNode(CatalogKind.Question,question.Id,bank.Id,question.ChapterId,question.Order,question.RevisionId,questionSlots[question.Id],QuestionAssetIds(question));
   }
   if(kind==CatalogKind.Chapter)
   {
    var root=resolved[0].Chapter!;directObjects.Add((new(new(CatalogKind.Chapter,root.Id),root.Title,ParentTitlesForChapter(bank,root,groups)),bank.GroupId is null?int.MaxValue:groups[bank.GroupId].Order,bank.Order,root.Order,root.Order,resolved[0].ArrayIndex));
   }
   else
   {
    foreach(var item in resolved)
    {
     var q=item.Question!;directObjects.Add((new(new(CatalogKind.Question,q.Id),q.Stem,ParentTitlesForQuestion(bank,q,groups)),bank.GroupId is null?int.MaxValue:groups[bank.GroupId].Order,bank.Order,q.ChapterId is null?-1:document.Chapters.Single(x=>x.Id==q.ChapterId).Order,q.Order,item.ArrayIndex));
    }
   }
  }

  var sortedObjects=directObjects.OrderBy(x=>x.GroupOrder).ThenBy(x=>x.BankOrder).ThenBy(x=>x.ParentOrder).ThenBy(x=>x.Order).ThenBy(x=>x.Object.Node.Id,StringComparer.Ordinal).Select(x=>x.Object).ToArray();
  var groupCount=affected.Where(x=>x.Kind==CatalogKind.Group).Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count();
  var bankCount=affected.Where(x=>x.Kind==CatalogKind.Bank).Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count();
  var chapterCount=affected.Where(x=>x.Kind==CatalogKind.Chapter).Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count();
  var questionCount=affected.Where(x=>x.Kind==CatalogKind.Question).Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count();
  var scope=new TrashScope(sortedObjects,groupCount,bankCount,chapterCount,questionCount);
  var orderedAffected=affected.OrderBy(x=>TrashKindOrder(x.Kind)).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
  var orderedReservations=reservations.OrderBy(x=>TrashKindOrder(x.Kind)).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
  var token=CatalogRequestHash(new{Operation="delete-preview",Revision=snapshot.Revision,Selection=frozen,Scope=scope,Affected=orderedAffected});
  return new(new(frozen,scope,removedGroup,payloadBanks.ToArray(),orderedReservations,bankUpdates.ToArray(),
   summaries.DistinctBy(x=>x.BankId,StringComparer.Ordinal).ToArray(),orderedAffected,token),null);
 }

 static HashSet<string> DescendantChapterIds(BankDocument document,string rootId)
 {
   var children=document.Chapters.Where(x=>x.ParentId is not null).GroupBy(x=>x.ParentId!,StringComparer.Ordinal).ToDictionary(x=>x.Key,x=>x.ToArray(),StringComparer.Ordinal);
  var found=new HashSet<string>(StringComparer.Ordinal);var pending=new Stack<string>();pending.Push(rootId);
  while(pending.Count>0)
  {
   var id=pending.Pop();if(!found.Add(id))continue;
   if(children.TryGetValue(id,out var nested))foreach(var chapter in nested)pending.Push(chapter.Id);
  }
  return found;
 }

 static IEnumerable<string> QuestionAssetIds(QuestionDto question)
  {
   if(question is null)throw new InvalidDataException("回收站题目实体为空");
   var options=question.Options??[];if(options.Any(x=>x is null))throw new InvalidDataException("回收站题目选项含空元素");
   var media=(question.StemMedia??[]).Concat(question.ExplanationMedia??[]).Concat(options.SelectMany(x=>x.Media??[])).ToArray();
   if(media.Any(x=>x is null||string.IsNullOrWhiteSpace(x.AssetId)))throw new InvalidDataException("回收站题目媒体含空或无效元素");
   return media.Select(x=>x.AssetId);
  }

 static TrashBankSummary MakeTrashBankSummary(PlacedBank bank,IReadOnlyDictionary<string,CatalogGroup> groups)
  =>new(bank.Id,bank.Document.Bank.Title,bank.GroupId is null?null:groups[bank.GroupId].Title);

 static IReadOnlyList<string> ParentTitlesForBank(PlacedBank bank,IReadOnlyDictionary<string,CatalogGroup> groups)
  =>bank.GroupId is null?[]:[groups[bank.GroupId].Title];

 static IReadOnlyList<string> ParentTitlesForChapter(PlacedBank bank,ChapterDto chapter,IReadOnlyDictionary<string,CatalogGroup> groups)
 {
  var result=new List<string>();if(bank.GroupId is not null)result.Add(groups[bank.GroupId].Title);result.Add(bank.Document.Bank.Title);
  result.AddRange(ChapterAncestorChain(bank.Document,chapter.ParentId).Select(x=>x.Title));return result;
 }

 static IReadOnlyList<string> ParentTitlesForQuestion(PlacedBank bank,QuestionDto question,IReadOnlyDictionary<string,CatalogGroup> groups)
 {
  var result=new List<string>();if(bank.GroupId is not null)result.Add(groups[bank.GroupId].Title);result.Add(bank.Document.Bank.Title);
  result.AddRange(ChapterAncestorChain(bank.Document,question.ChapterId).Select(x=>x.Title));return result;
 }

 static IReadOnlyList<ChapterDto> ChapterAncestorChain(BankDocument document,string? chapterId)
 {
  if(chapterId is null)return [];
  var byId=document.Chapters.ToDictionary(x=>x.Id,StringComparer.Ordinal);var chain=new List<ChapterDto>();var current=chapterId;
  while(current is not null&&byId.TryGetValue(current,out var chapter)){chain.Add(chapter);current=chapter.ParentId;}
  chain.Reverse();return chain;
 }

 static Dictionary<string,int> LogicalArraySlots(SqliteConnection c,SqliteTransaction tx,string bankId,CatalogKind kind,IEnumerable<string> activeIds)
 {
  var reserved=ReadArrayReservationSlots(c,tx,bankId,kind,null);var slots=new Dictionary<string,int>(StringComparer.Ordinal);var next=0;
  foreach(var id in activeIds){while(reserved.Contains(next))next=checked(next+1);slots.Add(id,next);next=checked(next+1);}
  return slots;
 }

 static HashSet<int> ReadArrayReservationSlots(SqliteConnection c,SqliteTransaction tx,string bankId,CatalogKind kind,string? excludingBatch)
 {
  if(kind is not (CatalogKind.Chapter or CatalogKind.Question))return [];
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT array_slot FROM catalog_trash_ids WHERE owner_bank_id=$bank AND kind=$kind AND array_slot IS NOT NULL AND ($except IS NULL OR batch_id<>$except)";
  q.Parameters.AddWithValue("$bank",bankId);q.Parameters.AddWithValue("$kind",kind.ToString());q.Parameters.AddWithValue("$except",(object?)excludingBatch??DBNull.Value);
  using var r=q.ExecuteReader();var result=new HashSet<int>();while(r.Read())if(!result.Add(r.GetInt32(0)))throw new InvalidDataException("回收站数组槽位重复");return result;
 }

 static IReadOnlyDictionary<string,TrashPayload>? ValidateCatalogTrashData(SqliteConnection c,SqliteTransaction? tx,bool validatePayloads=true)
 {
  var active=CurrentCatalogIdentities(c,tx).Select(x=>(x.Id,x.Kind)).ToHashSet();var reservations=new HashSet<(string Id,string Kind)>();
  var batches=new List<TrashBatchRow>();var reservationsByBatch=new Dictionary<string,List<TrashReservedNode>>(StringComparer.Ordinal);
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText=validatePayloads
    ?"SELECT batch_id,deleted_utc,scope,payload FROM catalog_trash ORDER BY batch_id"
    :"SELECT batch_id,deleted_utc,scope FROM catalog_trash ORDER BY batch_id";using var r=q.ExecuteReader();
   while(r.Read())
   {
    var id=r.GetString(0);if(!ValidTrashId(id))throw new InvalidDataException("回收站批次 ID 无效");
    if(!DateTimeOffset.TryParseExact(r.GetString(1),"O",CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var deleted)||deleted.Offset!=TimeSpan.Zero)
     throw new InvalidDataException($"批次 {id} 的 UTC 删除时间无效");
    var scope=D<TrashStoredScope>(r.GetString(2));ValidateStoredScope(scope,id);batches.Add(new(id,r.GetString(1),r.GetString(2),validatePayloads?r.GetString(3):string.Empty));
   }
  }
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,kind,batch_id,owner_bank_id,array_slot FROM catalog_trash_ids";using var r=q.ExecuteReader();
   while(r.Read())
   {
    var id=r.GetString(0);var kindText=r.GetString(1);var batchId=r.GetString(2);var owner=r.IsDBNull(3)?null:r.GetString(3);int? slot=r.IsDBNull(4)?null:r.GetInt32(4);
    if(!ValidTrashId(id)||!ValidTrashId(batchId)||!Enum.TryParse<CatalogKind>(kindText,false,out var kind)||!Enum.IsDefined(kind))throw new InvalidDataException("回收站身份占位无效");
    if((kind is CatalogKind.Chapter or CatalogKind.Question)!=(owner is not null)||owner is not null&&!ValidTrashId(owner))throw new InvalidDataException("回收站身份占位的题库归属无效");
    if(!reservations.Add((id,kindText)))throw new InvalidDataException("回收站身份占位重复");
    if(active.Contains((id,kindText)))throw new InvalidDataException($"活动目录与回收站占用了同类 ID：{id}");
    if(!reservationsByBatch.TryGetValue(batchId,out var batchReservations))reservationsByBatch.Add(batchId,batchReservations=[]);
    batchReservations.Add(new(id,kind,owner,slot));
   }
  }
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="PRAGMA foreign_key_check";using var r=q.ExecuteReader();if(r.Read())throw new InvalidDataException("回收站或目录外键损坏");
  }
  if(!validatePayloads)return null;
  var payloads=new List<(TrashBatchRow Batch,TrashPayload Payload)>();
  var payloadsByBatch=new Dictionary<string,TrashPayload>(StringComparer.Ordinal);
  foreach(var batch in batches)
  {
   var check=ValidateTrashPayload(c,tx,batch,reservationsByBatch.GetValueOrDefault(batch.BatchId)??[]);
   if(check.Error is not null)throw new InvalidDataException(check.Error.Message);
   payloads.Add((batch,check.Payload!));payloadsByBatch.Add(batch.BatchId,check.Payload!);
  }
  ValidateTrashCollection(c,tx,payloads);
  return payloadsByBatch;
 }

 static void ValidateStoredScope(TrashStoredScope? stored,string batchId)
 {
   if(stored is null||stored.Version!=TrashDataVersion||stored.Scope is null||stored.Banks is null||
     stored.Scope.Objects is null||stored.Scope.GroupCount<0||stored.Scope.BankCount<0||stored.Scope.ChapterCount<0||stored.Scope.QuestionCount<0)
   throw new InvalidDataException($"批次 {batchId} 的回收站摘要格式无效");
  foreach(var item in stored.Scope.Objects)
    if(item is null||item.Node is null||!Enum.IsDefined(item.Node.Kind)||!ValidTrashId(item.Node.Id)||item.Title is null||item.ParentTitles is null||item.ParentTitles.Any(x=>x is null))
    throw new InvalidDataException($"批次 {batchId} 的回收站对象摘要无效");
   if(stored.Scope.Objects.Select(x=>(x.Node.Kind,x.Node.Id)).Distinct().Count()!=stored.Scope.Objects.Count)
    throw new InvalidDataException($"批次 {batchId} 的直接对象摘要重复");
  foreach(var bank in stored.Banks)
   if(bank is null||!ValidTrashId(bank.BankId)||string.IsNullOrWhiteSpace(bank.BankTitle))throw new InvalidDataException($"批次 {batchId} 的題库摘要无效");
   if(stored.Banks.Select(x=>x.BankId).Distinct(StringComparer.Ordinal).Count()!=stored.Banks.Count)
    throw new InvalidDataException($"批次 {batchId} 的题库摘要 ID 重复");
 }

 static Dictionary<string,TrashBankSummary> ReadTrashBankSummaryById(SqliteConnection c,SqliteTransaction? tx=null)
 {
  var result=new Dictionary<string,TrashBankSummary>(StringComparer.Ordinal);
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT scope FROM catalog_trash ORDER BY deleted_utc DESC,batch_id ASC";using var r=q.ExecuteReader();
  while(r.Read())
  {
   var stored=D<TrashStoredScope>(r.GetString(0));
   foreach(var bank in stored.Banks)result.TryAdd(bank.BankId,bank);
  }
  return result;
 }

 static void EnsureCatalogTrashIdentityExclusivity(SqliteConnection c,SqliteTransaction tx,IEnumerable<(string Id,string Kind,string? Owner)> active)
 {
  var identities=active.Select(x=>(x.Id,x.Kind)).ToHashSet();
  var exists=false;using(var check=c.CreateCommand()){check.Transaction=tx;check.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='catalog_trash_ids'";exists=check.ExecuteScalar() is not null;}
  if(!exists)return;
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT id,kind FROM catalog_trash_ids";using var r=q.ExecuteReader();
  while(r.Read())if(identities.Contains((r.GetString(0),r.GetString(1))))throw new InvalidDataException("活动目录与回收站占位身份重复");
 }

 sealed record TrashBatchRow(string BatchId,string DeletedUtc,string ScopeJson,string PayloadJson);
 sealed record TrashPayloadValidation(TrashPayload? Payload,AppError? Error);

 static TrashPayloadValidation ValidateTrashPayload(SqliteConnection c,SqliteTransaction? tx,TrashBatchRow batch,IReadOnlyList<TrashReservedNode>? knownReservations=null)
 {
  TrashStoredScope stored;TrashPayload payload;
  try{stored=D<TrashStoredScope>(batch.ScopeJson);payload=D<TrashPayload>(batch.PayloadJson);}
  catch(Exception e) when(e is JsonException or NotSupportedException){return new(null,new AppError("DATA_CORRUPT","回收站批次无法读取："+e.Message,batch.BatchId));}
  try
  {
   ValidateStoredScope(stored,batch.BatchId);
   if(payload is null||payload.Version!=TrashDataVersion||payload.BatchId!=batch.BatchId||payload.Scope is null||payload.Banks is null||payload.Reservations is null)
    throw new InvalidDataException("回收站恢复载荷格式无效");
   if(!SameModel(stored.Scope,payload.Scope))throw new InvalidDataException("回收站范围摘要与恢复载荷不一致");
   if(!DateTimeOffset.TryParseExact(batch.DeletedUtc,"O",CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var deleted)||deleted.Offset!=TimeSpan.Zero)
    throw new InvalidDataException("回收站删除时间无效");

   var declared=new Dictionary<(CatalogKind Kind,string Id),TrashReservedNode>();
   foreach(var node in payload.Reservations)
   {
    if(node is null||!ValidTrashId(node.Id)||!Enum.IsDefined(node.Kind)||!declared.TryAdd((node.Kind,node.Id),node))
     throw new InvalidDataException("回收站载荷身份占位无效或重复");
    var child=node.Kind is CatalogKind.Chapter or CatalogKind.Question;
    if(child!=(node.OwnerBankId is not null)||node.OwnerBankId is not null&&!ValidTrashId(node.OwnerBankId)||node.ArraySlot is <0)
     throw new InvalidDataException("回收站载荷身份占位的归属或数组槽位无效");
   }
   var storedReservations=knownReservations?.ToArray();
   if(storedReservations is null)
   {
    var found=new List<TrashReservedNode>();
    using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT id,kind,owner_bank_id,array_slot FROM catalog_trash_ids WHERE batch_id=$batch ORDER BY kind,id";q.Parameters.AddWithValue("$batch",batch.BatchId);using var r=q.ExecuteReader();
    while(r.Read())
    {
     if(!Enum.TryParse<CatalogKind>(r.GetString(1),false,out var kind)||!Enum.IsDefined(kind))throw new InvalidDataException("回收站占位节点类型无效");
     found.Add(new(r.GetString(0),kind,r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetInt32(3)));
    }
    storedReservations=found.ToArray();
   }

   var expected=new List<TrashReservedNode>();var entityIds=new HashSet<(CatalogKind Kind,string Id)>();var bankIds=new HashSet<string>(StringComparer.Ordinal);
   void AddEntity(CatalogKind kind,string id,string? owner,int? slot,bool partial=false)
   {
    if(!ValidTrashId(id)||!entityIds.Add((kind,id)))throw new InvalidDataException($"回收站载荷中的 {kind} 身份无效或重复：{id}");
    if(kind is CatalogKind.Chapter or CatalogKind.Question)
    {
     if(!declared.TryGetValue((kind,id),out var reservation)||reservation.OwnerBankId!=owner||partial!=reservation.ArraySlot.HasValue)
      throw new InvalidDataException($"回收站 {kind} 身份占位缺失或归属不符：{id}");
     expected.Add(reservation);
    }
    else expected.Add(new(id,kind,owner,slot));
   }

   if(payload.Group is { } group)
   {
    if(!ValidTrashId(group.Id)||string.IsNullOrWhiteSpace(group.Title)||NormalizeCatalogTitle(group.Title)!=group.Title||group.Order<0)
     throw new InvalidDataException("回收站组实体无效");
    AddEntity(CatalogKind.Group,group.Id,null,group.Order);
   }
   var questionCount=0;var chapterCount=0;
   foreach(var bank in payload.Banks)
   {
    if(bank is null||!ValidTrashId(bank.BankId)||!bankIds.Add(bank.BankId)||bank.PlacementOrder<0||bank.Chapters is null||bank.Questions is null||bank.Assets is null||bank.GroupId is not null&&!ValidTrashId(bank.GroupId))
     throw new InvalidDataException("回收站题库载荷无效");
    if(bank.WholeDocument is { } doc)
    {
     AddEntity(CatalogKind.Bank,bank.BankId,null,bank.PlacementOrder);
     if(doc.Bank is null||doc.Bank.Id!=bank.BankId||doc.Chapters is null||doc.Questions is null||doc.Assets is null)
      throw new InvalidDataException("回收站整库快照身份或数组无效");
     if(bank.Chapters.Count!=0||bank.Questions.Count!=0||bank.Assets.Count!=0)throw new InvalidDataException("回收站整库载荷含混合数据");
     var issues=Validate(doc,bank.BankId);if(issues.Count>0)throw new InvalidDataException("回收站整库快照校验失败："+issues[0].Message);
     foreach(var chapter in doc.Chapters)AddEntity(CatalogKind.Chapter,chapter.Id,bank.BankId,null);
     foreach(var question in doc.Questions)AddEntity(CatalogKind.Question,question.Id,bank.BankId,null);
     chapterCount=checked(chapterCount+doc.Chapters.Count);questionCount=checked(questionCount+doc.Questions.Count);
     if(bank.GroupId is null&&doc.Bank.GroupTitle is not null)throw new InvalidDataException("根级题库快照仍包含分组名称");
     if(payload.Group is not null&&(bank.GroupId!=payload.Group.Id||doc.Bank.GroupTitle!=payload.Group.Title))throw new InvalidDataException("回收站组内题库的父级或分组名称不一致");
    }
    else
    {
     var chapterIds=new HashSet<string>(StringComparer.Ordinal);var questionIds=new HashSet<string>(StringComparer.Ordinal);
     foreach(var chapter in bank.Chapters)
     {
      if(chapter is null||!ValidTrashId(chapter.Id)||!chapterIds.Add(chapter.Id)||chapter.ParentId is not null&&!ValidTrashId(chapter.ParentId)||string.IsNullOrWhiteSpace(chapter.Title))
       throw new InvalidDataException("回收站局部章节实体无效或重复");
      AddEntity(CatalogKind.Chapter,chapter.Id,bank.BankId,null,true);chapterCount++;
     }
     foreach(var question in bank.Questions)
     {
      if(question is null||!ValidTrashId(question.Id)||!ValidTrashId(question.RevisionId)||!questionIds.Add(question.Id)||question.ChapterId is not null&&!ValidTrashId(question.ChapterId)||string.IsNullOrWhiteSpace(question.Stem)||!Enum.IsDefined(question.Type))
       throw new InvalidDataException("回收站局部题目实体无效或重复");
      AddEntity(CatalogKind.Question,question.Id,bank.BankId,null,true);questionCount++;
     }
     if(chapterIds.Count==0&&questionIds.Count==0)throw new InvalidDataException("回收站局部载荷为空");
     var referencedAssets=bank.Questions.SelectMany(QuestionAssetIds).ToHashSet(StringComparer.Ordinal);
     var assets=new Dictionary<string,AssetDto>(StringComparer.Ordinal);
     foreach(var asset in bank.Assets)
     {
      if(asset is null||!assets.TryAdd(asset.Id,asset)||!ValidAsset(asset))throw new InvalidDataException("回收站局部图片资源无效或重复");
     }
     if(!referencedAssets.SetEquals(assets.Keys))throw new InvalidDataException("回收站局部图片集合与题目引用不一致");
    }
   }

   if(payload.Group is not null&&payload.Banks.Any(x=>x.WholeDocument is null))throw new InvalidDataException("回收站组载荷包含局部题库内容");
   if(payload.Group is null&&payload.Banks.Count!=1)throw new InvalidDataException("单库或局部回收站载荷必须只包含一个题库");
   if(payload.Reservations.Count!=expected.Count||declared.Count!=expected.Count)
    throw new InvalidDataException($"回收站实体与身份占位数量不一致：实体 {expected.Count}、载荷 {payload.Reservations.Count}、载荷索引 {declared.Count}");
   var orderedExpected=expected.OrderBy(x=>TrashKindOrder(x.Kind)).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
   var orderedPayload=payload.Reservations.OrderBy(x=>TrashKindOrder(x.Kind)).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
   if(!SameModel(orderedExpected,orderedPayload))throw new InvalidDataException("回收站身份占位与载荷声明的归属或槽位不一致");
   var orderedStored=storedReservations.OrderBy(x=>TrashKindOrder(x.Kind)).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
   if(!SameModel(orderedStored,orderedExpected))throw new InvalidDataException("数据库身份占位与恢复载荷的实体集合不一致");

   var kinds=expected.GroupBy(x=>x.Kind).ToDictionary(x=>x.Key,x=>x.Count());
   var bankCount=payload.Banks.Count(x=>x.WholeDocument is not null);
   if(kinds.GetValueOrDefault(CatalogKind.Group)!=(payload.Group is null?0:1)||kinds.GetValueOrDefault(CatalogKind.Bank)!=bankCount||
      kinds.GetValueOrDefault(CatalogKind.Chapter)!=chapterCount||kinds.GetValueOrDefault(CatalogKind.Question)!=questionCount||
      payload.Scope.GroupCount!=(payload.Group is null?0:1)||payload.Scope.BankCount!=bankCount||
      payload.Scope.ChapterCount!=chapterCount||payload.Scope.QuestionCount!=questionCount)
    throw new InvalidDataException("回收站摘要数量与实际实体重建结果不一致");

   if(stored.Banks.Count!=payload.Banks.Count)throw new InvalidDataException("回收站题库摘要数量与载荷不一致");
   var summaries=stored.Banks.ToDictionary(x=>x.BankId,StringComparer.Ordinal);
   foreach(var bank in payload.Banks)
   {
    if(!summaries.TryGetValue(bank.BankId,out var summary))throw new InvalidDataException("回收站题库摘要缺少对应实体");
    if(bank.WholeDocument is { } doc&&(summary.BankTitle!=doc.Bank.Title||summary.GroupTitle!=doc.Bank.GroupTitle))
     throw new InvalidDataException("回收站题库摘要名称与整库实体不一致");
   }
   ValidateTrashDirectObjects(payload);
   return new(payload,null);
  }
  catch(InvalidDataException e){return new(null,new AppError("DATA_CORRUPT",e.Message,batch.BatchId));}
 }

 static void ValidateTrashDirectObjects(TrashPayload payload)
 {
  var objects=payload.Scope.Objects;
  if(payload.Group is { } group)
  {
   if(objects.Count!=1||!SameModel(objects[0],new TrashObject(new(CatalogKind.Group,group.Id),group.Title,[])))
    throw new InvalidDataException("回收站组直接对象与实体不一致");
   return;
  }
  var bank=payload.Banks.Single();
  if(bank.WholeDocument is { } whole)
  {
   var parents=bank.GroupId is null?Array.Empty<string>():[whole.Bank.GroupTitle??throw new InvalidDataException("整库摘要缺少原分组名称")];
   if(objects.Count!=1||!SameModel(objects[0],new TrashObject(new(CatalogKind.Bank,bank.BankId),whole.Bank.Title,parents)))
    throw new InvalidDataException("回收站题库直接对象与实体不一致");
   return;
  }
  if(bank.Chapters.Count>0)
  {
   var ids=bank.Chapters.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);
   var roots=bank.Chapters.Where(x=>x.ParentId is null||!ids.Contains(x.ParentId)).ToArray();
   if(roots.Length!=1||objects.Count!=1||objects[0].Node.Kind!=CatalogKind.Chapter||objects[0].Node.Id!=roots[0].Id||objects[0].Title!=roots[0].Title)
    throw new InvalidDataException("回收站章节直接对象与局部章节实体不一致");
   var byId=bank.Chapters.ToDictionary(x=>x.Id,StringComparer.Ordinal);
   foreach(var chapter in bank.Chapters)
   {
    var current=chapter;var visited=new HashSet<string>(StringComparer.Ordinal);
    while(current.Id!=roots[0].Id&&current.ParentId is not null&&byId.TryGetValue(current.ParentId,out var parent))
    {if(!visited.Add(current.Id))throw new InvalidDataException("回收站章节树存在循环");current=parent;}
    if(current.Id!=roots[0].Id)throw new InvalidDataException("回收站章节不属于直接删除的子树");
   }
   if(bank.Questions.Any(x=>x.ChapterId is null||!ids.Contains(x.ChapterId)))throw new InvalidDataException("回收站章节批次包含子树外题目");
   return;
  }
  var expected=bank.Questions.OrderBy(x=>x.Order).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
  if(objects.Count!=expected.Length||objects.Where((item,index)=>item.Node.Kind!=CatalogKind.Question||item.Node.Id!=expected[index].Id||item.Title!=expected[index].Stem).Any())
   throw new InvalidDataException("回收站题目直接对象顺序或实体不一致");
 }

 static void ValidateTrashCollection(SqliteConnection c,SqliteTransaction? tx,IReadOnlyList<(TrashBatchRow Batch,TrashPayload Payload)> payloads)
 {
  var groups=new HashSet<string>(StringComparer.Ordinal);var groupSlots=new HashSet<int>();
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,ordinal FROM catalog_groups";using var r=q.ExecuteReader();
   while(r.Read()){if(!groups.Add(r.GetString(0))||!groupSlots.Add(r.GetInt32(1)))throw new InvalidDataException("活动目录组 ID 或顺序重复");}
  }
  var parentByBank=new Dictionary<string,string?>(StringComparer.Ordinal);
  var bases=new Dictionary<string,BankDocument>(StringComparer.Ordinal);
  var bankSlots=new HashSet<(string? Parent,int Slot)>();
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT b.id,b.body,p.group_id,p.ordinal FROM banks b JOIN bank_placements p ON p.bank_id=b.id";using var r=q.ExecuteReader();
   while(r.Read())
   {
    var id=r.GetString(0);var doc=D<BankDocument>(r.GetString(1));var parent=r.IsDBNull(2)?null:r.GetString(2);var slot=r.GetInt32(3);
    if(!bases.TryAdd(id,doc)||!parentByBank.TryAdd(id,parent)||!bankSlots.Add((parent,slot)))throw new InvalidDataException("活动题库身份或顺序重复");
   }
  }
  foreach(var (_,payload) in payloads)
   if(payload.Group is { } group&&(!groups.Add(group.Id)||!groupSlots.Add(group.Order)))throw new InvalidDataException("回收站组与活动组的身份或顺序冲突");
  foreach(var (batch,payload) in payloads)
  foreach(var bank in payload.Banks)
  {
   if(bank.GroupId is not null&&!groups.Contains(bank.GroupId))throw new InvalidDataException($"批次 {batch.BatchId} 的题库所属组不存在：{bank.GroupId}");
   if(bank.WholeDocument is { } whole)
   {
    if(!bankSlots.Add((bank.GroupId,bank.PlacementOrder)))throw new InvalidDataException($"批次 {batch.BatchId} 的题库父级或顺序占位与活动目录冲突");
    if(!bases.TryAdd(bank.BankId,whole)||!parentByBank.TryAdd(bank.BankId,bank.GroupId))throw new InvalidDataException($"回收站重复保存了题库实体：{bank.BankId}");
   }
  }
  foreach(var (batch,payload) in payloads)
   foreach(var bank in payload.Banks.Where(x=>x.WholeDocument is null))
    if(!parentByBank.ContainsKey(bank.BankId))throw new InvalidDataException($"批次 {batch.BatchId} 的局部实体缺少原题库：{bank.BankId}");
  var partial=payloads.SelectMany(x=>x.Payload.Banks.Where(b=>b.WholeDocument is null).Select(b=>(x.Payload,b))).ToArray();
  foreach(var (bankId,baseDocument) in bases)
  {
   var parts=partial.Where(x=>x.b.BankId==bankId).ToArray();
   var chapterReservations=parts.SelectMany(x=>x.b.Chapters.Select(chapter=>(Item:chapter,Slot:ReservationSlot(x.Payload.Reservations,CatalogKind.Chapter,chapter.Id)))).ToArray();
   var questionReservations=parts.SelectMany(x=>x.b.Questions.Select(question=>(Item:question,Slot:ReservationSlot(x.Payload.Reservations,CatalogKind.Question,question.Id)))).ToArray();
   var chapters=RebuildTrashArray(baseDocument.Chapters,chapterReservations,$"{bankId} 的章节");
   var questions=RebuildTrashArray(baseDocument.Questions,questionReservations,$"{bankId} 的题目");
   var assets=new Dictionary<string,AssetDto>(StringComparer.Ordinal);
   void AddAssets(IEnumerable<AssetDto> source)
   {
    foreach(var asset in source)
    {
     if(!ValidAsset(asset))throw new InvalidDataException($"题库 {bankId} 的回收站图片校验失败：{asset.Id}");
     if(assets.TryGetValue(asset.Id,out var prior)){if(!SameAssetBytes(prior,asset))throw new InvalidDataException($"题库 {bankId} 同一图片 ID 的字节不一致：{asset.Id}");}
     else assets.Add(asset.Id,asset);
    }
   }
   AddAssets(baseDocument.Assets);foreach(var part in parts)AddAssets(part.b.Assets);
   var document=baseDocument with{Chapters=chapters,Questions=questions,Assets=assets.Values.OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray()};
   var issues=Validate(document,bankId,enforceQuestionLimit:false,allowUndefinedQuestionTypes:true);if(issues.Count>0)throw new InvalidDataException($"题库 {bankId} 的跨批章节归属、题目或图片无法重建：{issues[0].Message}");
  }
 }

 static IReadOnlyList<T> RebuildTrashArray<T>(IReadOnlyList<T> active,IReadOnlyList<(T Item,int Slot)> reserved,string description)
 {
  var count=checked(active.Count+reserved.Count);var slots=new SortedDictionary<int,T>();
  foreach(var item in reserved)
   if(item.Slot<0||item.Slot>=count||!slots.TryAdd(item.Slot,item.Item))throw new InvalidDataException($"{description} 的回收站数组槽位无效或重复");
  var free=Enumerable.Range(0,count).Where(slot=>!slots.ContainsKey(slot)).ToArray();
  if(free.Length!=active.Count)throw new InvalidDataException($"{description} 的数组槽位无法与活动对象完整重建");
  for(var i=0;i<active.Count;i++)slots.Add(free[i],active[i]);
  return slots.Values.ToArray();
 }

 static AppError? ValidateRestoreParentsAndConflicts(SqliteConnection c,SqliteTransaction tx,TrashPayload payload,string batchId)
 {
  var active=CurrentCatalogIdentities(c,tx).Select(x=>(x.Id,x.Kind)).ToHashSet();
  foreach(var node in payload.Reservations)
  {
   if(active.Contains((node.Id,node.Kind.ToString())))return new AppError("TRASH_CONFLICT","同类目录 ID 已被活动对象占用",node.Id,"id");
   using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT batch_id FROM catalog_trash_ids WHERE id=$id AND kind=$kind AND batch_id<>$batch";
   q.Parameters.AddWithValue("$id",node.Id);q.Parameters.AddWithValue("$kind",node.Kind.ToString());q.Parameters.AddWithValue("$batch",batchId);
   if(q.ExecuteScalar() is string)return new AppError("TRASH_CONFLICT","同类目录 ID 已被另一个回收站批次保留",node.Id,"id");
  }

  var snapshot=ReadCatalogSnapshot(c,tx);var groups=snapshot.Groups.ToDictionary(x=>x.Id,StringComparer.Ordinal);
  if(payload.Group is not null)
  {
   var normalized=NormalizeCatalogTitle(payload.Group.Title);
   if(string.IsNullOrWhiteSpace(normalized)||normalized!=payload.Group.Title)return new AppError("DATA_CORRUPT","回收站组名称无效",payload.Group.Id,"title");
   var collision=groups.Values.FirstOrDefault(x=>NormalizeCatalogTitle(x.Title)==normalized);
   if(collision is not null)return new AppError("TRASH_CONFLICT","组名称已被活动组占用；请先改名",collision.Id,"title");
  }
  var groupsAfterRestore=groups.Keys.ToHashSet(StringComparer.Ordinal);if(payload.Group is not null)groupsAfterRestore.Add(payload.Group.Id);
  var banks=snapshot.Banks.ToDictionary(x=>x.Id,StringComparer.Ordinal);
  var batchChapterIds=payload.Reservations.Where(x=>x.Kind==CatalogKind.Chapter).Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);
  foreach(var bank in payload.Banks)
  {
   if(bank.WholeDocument is not null&&bank.GroupId is not null&&!groupsAfterRestore.Contains(bank.GroupId))return new AppError("TRASH_PARENT_MISSING","原所属组尚未恢复",bank.GroupId,"parent");
   if(bank.WholeDocument is not null)
   {
    if(bank.WholeDocument.Bank.Id!=bank.BankId)return new AppError("DATA_CORRUPT","整库快照身份不一致",bank.BankId);
    continue;
   }
   if(!banks.TryGetValue(bank.BankId,out var owner))return new AppError("TRASH_PARENT_MISSING","原题库尚未恢复",bank.BankId,"parent");
   var activeChapters=owner.Document.Chapters.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);
   foreach(var chapter in bank.Chapters)
    if(chapter.ParentId is not null&&!activeChapters.Contains(chapter.ParentId)&&!batchChapterIds.Contains(chapter.ParentId))
     return new AppError("TRASH_PARENT_MISSING","原父章节尚未恢复",chapter.ParentId,"parent");
   foreach(var question in bank.Questions)
    if(question.ChapterId is not null&&!activeChapters.Contains(question.ChapterId)&&!batchChapterIds.Contains(question.ChapterId))
     return new AppError("TRASH_PARENT_MISSING","题目的原章节尚未恢复",question.ChapterId,"parent");
  }
  return null;
 }

 static AppError? RestorePayloadData(SqliteConnection c,SqliteTransaction tx,TrashPayload payload,string batchId)
 {
  if(payload.Group is not null)
  {
   ShiftGroupOrdinalForRestore(c,tx,payload.Group.Order,batchId);
   using(var add=c.CreateCommand())
   {
    add.Transaction=tx;add.CommandText="INSERT INTO catalog_groups(id,title,ordinal) VALUES($id,$title,$order)";
    add.Parameters.AddWithValue("$id",payload.Group.Id);add.Parameters.AddWithValue("$title",payload.Group.Title);add.Parameters.AddWithValue("$order",payload.Group.Order);
    if(add.ExecuteNonQuery()!=1)throw new InvalidDataException("回收站组恢复写入行数不符");
   }
   foreach(var bank in payload.Banks.OrderBy(x=>x.PlacementOrder).ThenBy(x=>x.BankId,StringComparer.Ordinal))
   {
    var error=RestoreWholeBank(c,tx,bank,batchId);if(error is not null)return error;
   }
   return null;
  }
  var only=payload.Banks.Single();
   return only.WholeDocument is null?RestorePartialBank(c,tx,payload,batchId):RestoreWholeBank(c,tx,only,batchId);
 }

 static AppError? RestoreWholeBank(SqliteConnection c,SqliteTransaction tx,TrashBankPayload payload,string batchId)
 {
  var document=payload.WholeDocument;if(document is null)return new AppError("DATA_CORRUPT","整库恢复快照缺失",payload.BankId);
  var groupTitle=payload.GroupId is null?null:GroupTitle(c,tx,payload.GroupId);
  if(payload.GroupId is not null&&groupTitle is null)return new AppError("TRASH_PARENT_MISSING","原所属组尚未恢复",payload.GroupId,"parent");
  document=document with{Bank=document.Bank with{GroupTitle=groupTitle}};
  var issues=Validate(document,payload.BankId);
  if(issues.Count>0)return new AppError("DATA_CORRUPT","回收站整库快照校验失败："+issues[0].Message,issues[0].Location,issues[0].Field);
  ShiftBankPlacementForRestore(c,tx,payload.GroupId,payload.PlacementOrder,batchId);
  WriteBank(c,tx,document,true);
  using var place=c.CreateCommand();place.Transaction=tx;place.CommandText="INSERT INTO bank_placements(bank_id,group_id,ordinal) VALUES($bank,$group,$order)";
  place.Parameters.AddWithValue("$bank",payload.BankId);place.Parameters.AddWithValue("$group",(object?)payload.GroupId??DBNull.Value);place.Parameters.AddWithValue("$order",payload.PlacementOrder);
  if(place.ExecuteNonQuery()!=1)throw new InvalidDataException("回收站题库位置恢复写入行数不符");return null;
 }

 static AppError? RestorePartialBank(SqliteConnection c,SqliteTransaction tx,TrashPayload fullPayload,string batchId)
 {
  var payload=fullPayload.Banks.Single();
  var current=ReadBank(c,tx,payload.BankId);if(current is null)return new AppError("TRASH_PARENT_MISSING","原题库尚未恢复",payload.BankId,"parent");
  var assets=current.Assets.ToDictionary(x=>x.Id,StringComparer.Ordinal);
  foreach(var asset in payload.Assets)
  {
   if(!ValidAsset(asset))return new AppError("DATA_CORRUPT","回收站图片资源哈希、MIME 或字节校验失败",asset.Id,"assets");
   if(assets.TryGetValue(asset.Id,out var existing))
   {
    if(!SameAssetBytes(existing,asset))return new AppError("TRASH_CONFLICT","同一图片 ID 的 MIME 或字节内容不同",asset.Id,"assets");
   }
   else assets.Add(asset.Id,asset);
  }
  var chapterOtherSlots=ReadArrayReservationSlots(c,tx,payload.BankId,CatalogKind.Chapter,batchId);
  var questionOtherSlots=ReadArrayReservationSlots(c,tx,payload.BankId,CatalogKind.Question,batchId);
  var restoredChapters=current.Chapters.ToList();
   foreach(var chapter in payload.Chapters.OrderBy(x=>ReservationSlot(fullPayload.Reservations,CatalogKind.Chapter,x.Id)))
  {
    var slot=ReservationSlot(fullPayload.Reservations,CatalogKind.Chapter,chapter.Id);if(slot<0)return new AppError("DATA_CORRUPT","回收站章节数组槽位缺失",chapter.Id);
   var index=slot-chapterOtherSlots.Count(x=>x<slot);if(index<0||index>restoredChapters.Count)return new AppError("TRASH_CONFLICT","恢复章节位置已超出当前题库数组",chapter.Id,"questions");
   restoredChapters.Insert(index,chapter);
  }
  var restoredQuestions=current.Questions.ToList();
   foreach(var question in payload.Questions.OrderBy(x=>ReservationSlot(fullPayload.Reservations,CatalogKind.Question,x.Id)))
  {
    var slot=ReservationSlot(fullPayload.Reservations,CatalogKind.Question,question.Id);if(slot<0)return new AppError("DATA_CORRUPT","回收站题目数组槽位缺失",question.Id);
   var index=slot-questionOtherSlots.Count(x=>x<slot);if(index<0||index>restoredQuestions.Count)return new AppError("TRASH_CONFLICT","恢复题目位置已超出当前题库数组",question.Id,"questions");
   restoredQuestions.Insert(index,question);
  }
  if(restoredQuestions.Count>20000)return new AppError("TRASH_CONFLICT","合并后单库题目超过 20,000 道",payload.BankId,"questions");
  var merged=current with{Chapters=restoredChapters,Questions=restoredQuestions,Assets=assets.Values.ToArray()};
  var issues=Validate(merged,payload.BankId,allowUndefinedQuestionTypes:true);
  if(issues.Count>0)
  {
   var issue=issues[0];
   if(issue.Field is "chapterId" or "parentId")return new AppError("TRASH_PARENT_MISSING","恢复对象的原父级不存在",issue.Location,"parent");
   if(issue.Field=="assets")return new AppError("TRASH_CONFLICT","恢复图片资源与题库内容冲突",issue.Location,"assets");
   return new AppError("TRASH_CONFLICT","恢复内容与当前题库无法合并："+issue.Message,issue.Location,"questions");
  }
  WriteBank(c,tx,merged);return null;
 }

 static int ReservationSlot(IReadOnlyList<TrashReservedNode> reservations,CatalogKind kind,string id)
  =>reservations.FirstOrDefault(x=>x.Kind==kind&&string.Equals(x.Id,id,StringComparison.Ordinal))?.ArraySlot??-1;

 static bool SameAssetBytes(AssetDto left,AssetDto right)
 {
  if(left.Id!=right.Id||left.MimeType!=right.MimeType)return false;
  try{return Convert.FromBase64String(left.DataBase64).AsSpan().SequenceEqual(Convert.FromBase64String(right.DataBase64));}
  catch(FormatException){return false;}
 }

 static HashSet<int> ReadReservedSiblingSlots(SqliteConnection c,SqliteTransaction tx,CatalogKind kind,string? parentId,string? excludingBatch)
 {
  var slots=new HashSet<int>();
  if(kind==CatalogKind.Group)
  {
   using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT array_slot FROM catalog_trash_ids WHERE kind='Group' AND owner_bank_id IS NULL AND array_slot IS NOT NULL AND ($except IS NULL OR batch_id<>$except)";
   q.Parameters.AddWithValue("$except",(object?)excludingBatch??DBNull.Value);using var r=q.ExecuteReader();while(r.Read())if(!slots.Add(r.GetInt32(0)))throw new InvalidDataException("回收站组顺序占位重复");return slots;
  }
  if(kind!=CatalogKind.Bank)throw new ArgumentOutOfRangeException(nameof(kind));
  using(var q=c.CreateCommand())
  {
   var payloadBanksByBatch=new Dictionary<string,Dictionary<string,TrashBankPayload>>(StringComparer.Ordinal);
   q.Transaction=tx;q.CommandText="SELECT i.id,i.array_slot,i.batch_id,b.payload FROM catalog_trash_ids i JOIN catalog_trash b ON b.batch_id=i.batch_id WHERE i.kind='Bank' AND i.array_slot IS NOT NULL AND ($except IS NULL OR i.batch_id<>$except)";
   q.Parameters.AddWithValue("$except",(object?)excludingBatch??DBNull.Value);using var r=q.ExecuteReader();
   while(r.Read())
   {
    var id=r.GetString(0);var slot=r.GetInt32(1);var batchId=r.GetString(2);
    if(!payloadBanksByBatch.TryGetValue(batchId,out var banks))
    {
     TrashPayload payload;try{payload=D<TrashPayload>(r.GetString(3));}catch(Exception e) when(e is JsonException or NotSupportedException){throw new InvalidDataException($"批次 {batchId} 的题库顺序占位无法读取",e);}
     if(payload?.Banks is null)throw new InvalidDataException($"批次 {batchId} 的题库顺序占位载荷缺失");
     banks=new(StringComparer.Ordinal);foreach(var item in payload.Banks)if(item is null||!ValidTrashId(item.BankId)||!banks.TryAdd(item.BankId,item))throw new InvalidDataException($"批次 {batchId} 的题库顺序载荷含无效或重复实体");
     payloadBanksByBatch.Add(batchId,banks);
    }
    if(!banks.TryGetValue(id,out var bank)||bank.PlacementOrder!=slot)throw new InvalidDataException($"批次 {batchId} 的题库顺序占位与载荷不一致");
    if(string.Equals(bank.GroupId,parentId,StringComparison.Ordinal)&&!slots.Add(slot))throw new InvalidDataException("回收站同级题库顺序占位重复");
   }
  }
  return slots;
 }

 static int NextGroupOrdinal(SqliteConnection c,SqliteTransaction tx)
 {
  var active=0;using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT COALESCE(MAX(ordinal),-1) FROM catalog_groups";active=Convert.ToInt32(q.ExecuteScalar());}
  var reserved=ReadReservedSiblingSlots(c,tx,CatalogKind.Group,null,null);var next=checked(active+1);while(reserved.Contains(next))next=checked(next+1);return next;
 }

 static int NextBankOrdinal(SqliteConnection c,SqliteTransaction tx,string? groupId)
 {
  var active=0;using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT COALESCE(MAX(ordinal),-1) FROM bank_placements WHERE group_id IS $group";q.Parameters.AddWithValue("$group",(object?)groupId??DBNull.Value);active=Convert.ToInt32(q.ExecuteScalar());
  }
  var reserved=ReadReservedSiblingSlots(c,tx,CatalogKind.Bank,groupId,null);var next=checked(active+1);while(reserved.Contains(next))next=checked(next+1);return next;
 }

 static IReadOnlyList<int> AvailableBankOrdinals(SqliteConnection c,SqliteTransaction tx,string? groupId,int count)
 {
  var reserved=ReadReservedSiblingSlots(c,tx,CatalogKind.Bank,groupId,null);var values=new List<int>(count);var next=0;
  while(values.Count<count){if(!reserved.Contains(next))values.Add(next);next=checked(next+1);}return values;
 }

 static void ShiftGroupOrdinalForRestore(SqliteConnection c,SqliteTransaction tx,int target,string batchId)
 {
  var active=new SortedDictionary<int,string>();using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,ordinal FROM catalog_groups ORDER BY ordinal,id";using var r=q.ExecuteReader();while(r.Read())active.Add(r.GetInt32(1),r.GetString(0));
  }
  if(!active.ContainsKey(target))return;
  var reserved=ReadReservedSiblingSlots(c,tx,CatalogKind.Group,null,batchId);var cursor=target;var moving=new List<(string Id,int Order)>();
  while(true)
  {
   if(reserved.Contains(cursor)){cursor=checked(cursor+1);continue;}
   if(active.TryGetValue(cursor,out var id)){moving.Add((id,cursor));cursor=checked(cursor+1);continue;}
   break;
  }
  foreach(var item in moving.OrderByDescending(x=>x.Order))
  {
   active.Remove(item.Order);var destination=checked(item.Order+1);
   while(reserved.Contains(destination)||active.ContainsKey(destination))destination=checked(destination+1);
   using var update=c.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE catalog_groups SET ordinal=$order WHERE id=$id";update.Parameters.AddWithValue("$order",destination);update.Parameters.AddWithValue("$id",item.Id);
   if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("恢复组顺序时活动目录已变化");active.Add(destination,item.Id);
  }
 }

 static void ShiftBankPlacementForRestore(SqliteConnection c,SqliteTransaction tx,string? groupId,int target,string batchId)
 {
  var active=new SortedDictionary<int,string>();using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT bank_id,ordinal FROM bank_placements WHERE group_id IS $group ORDER BY ordinal,bank_id";q.Parameters.AddWithValue("$group",(object?)groupId??DBNull.Value);
   using var r=q.ExecuteReader();while(r.Read())active.Add(r.GetInt32(1),r.GetString(0));
  }
  if(!active.ContainsKey(target))return;
  var reserved=ReadReservedSiblingSlots(c,tx,CatalogKind.Bank,groupId,batchId);var cursor=target;var moving=new List<(string Id,int Order)>();
  while(true)
  {
   if(reserved.Contains(cursor)){cursor=checked(cursor+1);continue;}
   if(active.TryGetValue(cursor,out var id)){moving.Add((id,cursor));cursor=checked(cursor+1);continue;}
   break;
  }
  foreach(var item in moving.OrderByDescending(x=>x.Order))
  {
   active.Remove(item.Order);var destination=checked(item.Order+1);
   while(reserved.Contains(destination)||active.ContainsKey(destination))destination=checked(destination+1);
   using var update=c.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE bank_placements SET ordinal=$order WHERE bank_id=$id";update.Parameters.AddWithValue("$order",destination);update.Parameters.AddWithValue("$id",item.Id);
   if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("恢复题库顺序时活动目录已变化");active.Add(destination,item.Id);
  }
 }
}
