using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
 static BankDocument NormalizeBankGroupTitle(BankDocument document)
 {
  var title=string.IsNullOrWhiteSpace(document.Bank.GroupTitle)?null:NormalizeCatalogTitle(document.Bank.GroupTitle);
  return document with{Bank=document.Bank with{GroupTitle=title}};
 }

 static BankDocument NormalizeBankForImportComparison(BankDocument document)
  =>document with{Assets=document.Assets.OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray()};

 static HashSet<(string Id,string Kind)> ReadCatalogIdentities(SqliteConnection c,SqliteTransaction tx,string? excludedBankId=null)
 {
  var ids=new HashSet<(string Id,string Kind)>();using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT id,kind,owner_bank_id FROM catalog_identities";using var r=q.ExecuteReader();while(r.Read()){var id=r.GetString(0);var kind=r.GetString(1);var owner=r.IsDBNull(2)?null:r.GetString(2);var belongsToExcludedBank=excludedBankId is not null&&(owner==excludedBankId||owner is null&&kind=="Bank"&&id==excludedBankId);if(!belongsToExcludedBank)ids.Add((id,kind));}}
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT id,kind FROM catalog_trash_ids";using var r=q.ExecuteReader();while(r.Read())ids.Add((r.GetString(0),r.GetString(1)));}
  return ids;
 }

 static IEnumerable<(string Id,string Kind)> DocumentIdentities(BankDocument document)
 {
  yield return (document.Bank.Id,"Bank");foreach(var chapter in document.Chapters)yield return (chapter.Id,"Chapter");foreach(var question in document.Questions)yield return (question.Id,"Question");
 }

 void CleanupImportStage(string stageId)
 {
  staged.Remove(stageId);TryDelete(Path.Combine(stages,stageId+".json"));TryDelete(Path.Combine(stages,stageId+".json.tmp"));
 }

 static ImportConflictInfo AnalyzeImportConflict(SqliteConnection c,SqliteTransaction tx,BankDocument document,IReadOnlyDictionary<string,TrashPayload> trashPayloads)
 {
  var revision=CatalogRevision(c,tx);
  var priorDoc=ReadBank(c,tx,document.Bank.Id);
  if(priorDoc is not null&&SameModel(NormalizeBankForImportComparison(NormalizeBankGroupTitle(priorDoc)),NormalizeBankForImportComparison(document)))
   return new(ImportConflictKind.None,revision,[],null,[]);

  var candidateIds=DocumentIdentities(document).ToHashSet();
  var activeBankIds=new HashSet<string>(StringComparer.Ordinal);
  var hasActiveHit=false;
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,kind,owner_bank_id FROM catalog_identities";
   using var r=q.ExecuteReader();
   while(r.Read())
   {
    var id=r.GetString(0);var kind=r.GetString(1);var owner=r.IsDBNull(2)?null:r.GetString(2);
    if(!candidateIds.Contains((id,kind)))continue;
    hasActiveHit=true;
    if(owner is not null)activeBankIds.Add(owner);
    else if(kind=="Bank")activeBankIds.Add(id);
   }
  }
  var activeTitles=new List<string>();
  foreach(var bankId in activeBankIds.OrderBy(x=>x,StringComparer.Ordinal))
  {
   var existing=ReadBank(c,tx,bankId);
   activeTitles.Add(existing?.Bank.Title??bankId);
  }
  var distinctActiveTitles=activeTitles.Distinct(StringComparer.Ordinal).ToArray();

  var trashBatchIds=new HashSet<string>(StringComparer.Ordinal);
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,kind,batch_id FROM catalog_trash_ids";
   using var r=q.ExecuteReader();
   while(r.Read())
   {
    if(candidateIds.Contains((r.GetString(0),r.GetString(1))))trashBatchIds.Add(r.GetString(2));
   }
  }

  if(!hasActiveHit&&trashBatchIds.Count==0)return new(ImportConflictKind.None,revision,[],null,[]);
  if(hasActiveHit&&trashBatchIds.Count==0)return new(ImportConflictKind.Active,revision,distinctActiveTitles,null,[]);

  var deletedByBatch=ReadTrashDeletedUtcByBatch(c,tx);
  var orderedBatches=trashBatchIds
   .Where(trashPayloads.ContainsKey)
   .OrderByDescending(id=>deletedByBatch[id])
   .ThenBy(id=>id,StringComparer.Ordinal)
   .Select(id=>
   {
    var payload=trashPayloads[id];
    var isGroup=payload.Group is not null;
    var isPartial=!isGroup&&payload.Banks.Any(b=>b.WholeDocument is null);
    var summaryTitle=payload.Group?.Title
     ??payload.Scope.Objects.FirstOrDefault()?.Title
     ??payload.Banks.FirstOrDefault()?.WholeDocument?.Bank.Title
     ??id;
    return new ImportConflictBatch(id,deletedByBatch[id],summaryTitle,isGroup,isPartial,
     payload.Scope.BankCount,payload.Scope.ChapterCount,payload.Scope.QuestionCount);
   })
   .ToArray();

  if(hasActiveHit)
   return new(ImportConflictKind.ActiveAndTrash,revision,distinctActiveTitles,null,orderedBatches,"ACTIVE_AND_TRASH");

  if(orderedBatches.Length!=1)
   return new(ImportConflictKind.TrashAmbiguous,revision,[],null,orderedBatches,"MULTIPLE_BATCHES");

  var singleBatchId=orderedBatches[0].BatchId;
  var singlePayload=trashPayloads[singleBatchId];
  if(singlePayload.Group is not null)
   return new(ImportConflictKind.TrashAmbiguous,revision,[],null,orderedBatches,"GROUP_BATCH");
  if(singlePayload.Banks.Count!=1||singlePayload.Banks[0].WholeDocument is not { } whole)
   return new(ImportConflictKind.TrashAmbiguous,revision,[],null,orderedBatches,"PARTIAL_BATCH");
  var trashedBank=singlePayload.Banks[0];
  if(!string.Equals(trashedBank.BankId,document.Bank.Id,StringComparison.Ordinal))
   return new(ImportConflictKind.TrashAmbiguous,revision,[],null,orderedBatches,"BANK_ID_MISMATCH");
  if(!string.Equals(NormalizeCatalogTitle(whole.Bank.Title),NormalizeCatalogTitle(document.Bank.Title),StringComparison.Ordinal))
   return new(ImportConflictKind.TrashAmbiguous,revision,[],null,orderedBatches,"TITLE_MISMATCH");
  if(FindDependentTrashBatches(trashPayloads,singleBatchId).Count>0)
   return new(ImportConflictKind.TrashAmbiguous,revision,[],null,orderedBatches,"HAS_DEPENDENT_BATCHES");

  var target=new ImportTrashTarget(singleBatchId,trashedBank.BankId,whole.Bank.Title,whole.Bank.GroupTitle,
   deletedByBatch[singleBatchId],whole.Chapters.Count,whole.Questions.Count);
  return new(ImportConflictKind.TrashSameNameBank,revision,[],target,orderedBatches);
 }

 private Task<Result<ImportConflictInfo>> InspectNativeImportConflictAsync(string stageId,int revision,CancellationToken ct=default)=>Task.Run(()=>
 {
  ct.ThrowIfCancellationRequested();lock(gate)
  {
   if(!staged.TryGetValue(stageId,out var preview))return E<ImportConflictInfo>("NOT_FOUND","导入预览不存在");
   if(preview.Revision!=revision)return E<ImportConflictInfo>("STALE_VERSION","预览已变化");
   try
   {
    using var c=OpenCatalog();using var tx=c.BeginTransaction();
    if(!preview.CanCommit){var rev=CatalogRevision(c,tx);tx.Commit();return Result<ImportConflictInfo>.Ok(new(ImportConflictKind.None,rev,[],null,[]));}
    var document=NormalizeBankGroupTitle(new BankDocument("local-quiz-bank",1,preview.CandidateBank,preview.Chapters,preview.Questions.Select(x=>x.Question!).ToArray(),preview.Assets));
    var validation=Validate(document,stageId);
    if(validation.Count>0||DocumentIdentities(document).Distinct().Count()!=DocumentIdentities(document).Count())
    {var rev=CatalogRevision(c,tx);tx.Commit();return Result<ImportConflictInfo>.Ok(new(ImportConflictKind.None,rev,[],null,[]));}
    var trashPayloads=ValidateCatalogTrashData(c,tx,true)!;
    var info=AnalyzeImportConflict(c,tx,document,trashPayloads);
    tx.Commit();return Result<ImportConflictInfo>.Ok(info);
   }
   catch(OperationCanceledException){throw;}
   catch(InvalidDataException e){return E<ImportConflictInfo>("DATA_CORRUPT","目录或回收站数据损坏："+e.Message,stageId);}
   catch(System.Text.Json.JsonException e){return E<ImportConflictInfo>("DATA_CORRUPT","目录或回收站数据损坏："+e.Message,stageId);}
   catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException){return E<ImportConflictInfo>("READ_FAILED","导入冲突检查失败："+e.Message,stageId);}
  }
 },ct);

 private Task<Result<ImportReceipt>> CommitNativeImportAsync(string stageId,int revision,ImportCommitAction action,CancellationToken ct=default)=>Task.Run(()=>
 {
  ct.ThrowIfCancellationRequested();lock(gate)
  {
   if(!staged.TryGetValue(stageId,out var preview))
   {
    using var existingCatalog=OpenCatalog();using var find=existingCatalog.CreateCommand();find.CommandText="SELECT body FROM receipts WHERE id=$id";find.Parameters.AddWithValue("$id",stageId);var prior=find.ExecuteScalar() as string;
    if(prior is null)return E<ImportReceipt>("NOT_FOUND","导入预览不存在");var saved=D<ImportReceipt>(prior) with{AlreadyCommitted=true};CleanupImportStage(stageId);return Result<ImportReceipt>.Ok(saved);
   }
   if(preview.Revision!=revision)return E<ImportReceipt>("STALE_VERSION","预览已变化");if(action is null||!Enum.IsDefined(action.Mode))return E<ImportReceipt>("VALIDATION_FAILED","导入模式无效");
   if(action.Mode==ImportMode.PurgeTrashAndCreate&&(!ValidTrashId(action.ExpectedTrashBatchId)||action.ExpectedCatalogRevision is null or <0))
    return E<ImportReceipt>("VALIDATION_FAILED","一键删除回收站同名项并导入必须携带有效的目标批次与目录版本");
   if(!preview.CanCommit){var issue=preview.Issues.FirstOrDefault(x=>x.Severity==ErrorSeverity.Error);return E<ImportReceipt>("VALIDATION_FAILED",issue?.Message??"该批次含错误，拒绝入库",issue?.Location,issue?.Field);}
   var document=NormalizeBankGroupTitle(new BankDocument("local-quiz-bank",1,preview.CandidateBank,preview.Chapters,preview.Questions.Select(x=>x.Question!).ToArray(),preview.Assets));var validation=Validate(document,stageId);if(validation.Count>0)return E<ImportReceipt>("VALIDATION_FAILED",validation[0].Message,validation[0].Location,validation[0].Field);
   var groupTitle=document.Bank.GroupTitle;
   try
   {
    using var c=OpenCatalog();using var tx=c.BeginTransaction();var priorDoc=ReadBank(c,tx,document.Bank.Id);
    var candidateIdentities=DocumentIdentities(document).ToArray();if(candidateIdentities.Distinct().Count()!=candidateIdentities.Length)return E<ImportReceipt>("IMPORT_CONFLICT","候选题库中存在重复的同类身份 ID");
    if(action.Mode==ImportMode.PurgeTrashAndCreate)
    {
     var currentRev=CatalogRevision(c,tx);
     if(currentRev!=action.ExpectedCatalogRevision)return E<ImportReceipt>("STALE_VERSION","目录或回收站已变化，请重新核对冲突后再试");
     var trashPayloads=ValidateCatalogTrashData(c,tx,true)!;
     var conflict=AnalyzeImportConflict(c,tx,document,trashPayloads);
     if(conflict.Kind!=ImportConflictKind.TrashSameNameBank||conflict.PurgeTarget is null||!string.Equals(conflict.PurgeTarget.BatchId,action.ExpectedTrashBatchId,StringComparison.Ordinal))
      return E<ImportReceipt>(conflict.Kind==ImportConflictKind.None?"STALE_VERSION":"IMPORT_CONFLICT","回收站冲突目标已变化或存在歧义，未删除任何项目");
     using(var remove=c.CreateCommand())
     {
      remove.Transaction=tx;remove.CommandText="DELETE FROM catalog_trash WHERE batch_id=$id";remove.Parameters.AddWithValue("$id",conflict.PurgeTarget.BatchId);
      if(remove.ExecuteNonQuery()!=1)throw new InvalidDataException("待删除的回收站批次已变化");
     }
     var remainingIdentities=ReadCatalogIdentities(c,tx);
     if(DocumentIdentities(document).Any(remainingIdentities.Contains))
      return E<ImportReceipt>("IMPORT_CONFLICT","删除目标回收站项后仍存在身份冲突，操作已回滚");
     ValidateCatalogTrashData(c,tx,true);
    }
    else
    {
     if(priorDoc is not null&&SameModel(NormalizeBankForImportComparison(NormalizeBankGroupTitle(priorDoc)),NormalizeBankForImportComparison(document))&&action.Mode==ImportMode.Create)
     {
      var same=new ImportReceipt(document.Bank.Id,document.Questions.Count,Counts(document.Questions),stageId,true);using var receipt=c.CreateCommand();receipt.Transaction=tx;receipt.CommandText="INSERT OR IGNORE INTO receipts(id,body) VALUES($id,$body)";receipt.Parameters.AddWithValue("$id",stageId);receipt.Parameters.AddWithValue("$body",S(same));receipt.ExecuteNonQuery();tx.Commit();CleanupImportStage(stageId);return Result<ImportReceipt>.Ok(same);
     }
     if(priorDoc is not null&&action.Mode==ImportMode.Create)return E<ImportReceipt>("IMPORT_CONFLICT","稳定 ID 冲突；选择 Clone 另存新题库");
     var identities=ReadCatalogIdentities(c,tx,priorDoc is null?null:document.Bank.Id);var collision=DocumentIdentities(document).Any(identities.Contains);
     if(collision&&action.Mode==ImportMode.Create)return E<ImportReceipt>("IMPORT_CONFLICT","题库、章节或题目 ID 已被目录中的同类对象占用；选择 Clone 另存新题库");
     if(action.Mode==ImportMode.Clone||collision)document=Clone(document);var clonedIdentities=DocumentIdentities(document).ToArray();if(clonedIdentities.Distinct().Count()!=clonedIdentities.Length)return E<ImportReceipt>("IMPORT_CONFLICT","候选题库克隆后仍有重复同类身份 ID");
     identities=ReadCatalogIdentities(c,tx);if(DocumentIdentities(document).Any(identities.Contains))return E<ImportReceipt>("IMPORT_CONFLICT","克隆后仍存在目录身份冲突");
    }
    string? placementGroupId=null;int placementOrder;
    if(!string.IsNullOrWhiteSpace(document.Bank.GroupTitle))
    {
     groupTitle=NormalizeCatalogTitle(document.Bank.GroupTitle);using var findGroup=c.CreateCommand();findGroup.Transaction=tx;findGroup.CommandText="SELECT id FROM catalog_groups WHERE title=$title";findGroup.Parameters.AddWithValue("$title",groupTitle);var groupId=findGroup.ExecuteScalar() as string;
     if(groupId is null){groupId=Guid.NewGuid().ToString("D");using var addGroup=c.CreateCommand();addGroup.Transaction=tx;addGroup.CommandText="INSERT INTO catalog_groups(id,title,ordinal) VALUES($id,$title,$order)";addGroup.Parameters.AddWithValue("$id",groupId);addGroup.Parameters.AddWithValue("$title",groupTitle);addGroup.Parameters.AddWithValue("$order",NextGroupOrdinal(c,tx));addGroup.ExecuteNonQuery();}
     placementGroupId=groupId;document=document with{Bank=document.Bank with{GroupTitle=groupTitle}};placementOrder=NextBankOrdinal(c,tx,groupId);
    }
    else
    {
     document=document with{Bank=document.Bank with{GroupTitle=null}};placementOrder=NextBankOrdinal(c,tx,null);
    }
    WriteBank(c,tx,document,true);using(var place=c.CreateCommand()){place.Transaction=tx;place.CommandText="INSERT INTO bank_placements(bank_id,group_id,ordinal) VALUES($bank,$group,$order)";place.Parameters.AddWithValue("$bank",document.Bank.Id);place.Parameters.AddWithValue("$group",(object?)placementGroupId??DBNull.Value);place.Parameters.AddWithValue("$order",placementOrder);place.ExecuteNonQuery();}ValidateCatalogTrashData(c,tx,true);ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);var newRevision=CatalogRevision(c,tx)+1;SetCatalogRevision(c,tx,newRevision);
    var result=new ImportReceipt(document.Bank.Id,document.Questions.Count,Counts(document.Questions),stageId,false);using(var save=c.CreateCommand()){save.Transaction=tx;save.CommandText="INSERT INTO receipts(id,body) VALUES($id,$body)";save.Parameters.AddWithValue("$id",stageId);save.Parameters.AddWithValue("$body",S(result));save.ExecuteNonQuery();}BeforeTrashCommitTestHook.Value?.Invoke();ct.ThrowIfCancellationRequested();tx.Commit();CleanupImportStage(stageId);return Result<ImportReceipt>.Ok(result);
   }
   catch(OperationCanceledException){throw;}
   catch(SqliteException e){return E<ImportReceipt>("SAVE_FAILED","导入事务失败："+e.Message,stageId);}catch(IOException e){return E<ImportReceipt>("SAVE_FAILED","导入事务失败："+e.Message,stageId);}catch(UnauthorizedAccessException e){return E<ImportReceipt>("SAVE_FAILED","导入事务失败："+e.Message,stageId);}catch(InvalidDataException e){return E<ImportReceipt>("VALIDATION_FAILED",e.Message,stageId);}
  }
 },ct);
}
