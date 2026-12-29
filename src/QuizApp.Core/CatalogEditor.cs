using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
 sealed record PlacedBank(string Id,string Body,string? GroupId,int Order,BankDocument Document);
 sealed record CatalogSnapshot(long Revision,IReadOnlyList<CatalogGroup> Groups,IReadOnlyList<CatalogBankPlacement> Placements,IReadOnlyList<PlacedBank> Banks);

 static string CatalogRequestHash<T>(T request)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(S(request))));

 static Result<T>? ReadCatalogReplay<T>(SqliteConnection c,SqliteTransaction tx,CatalogWrite write,object request)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT request_hash,result FROM catalog_operations WHERE operation_id=$id";q.Parameters.AddWithValue("$id",write.OperationId);using var r=q.ExecuteReader();
  if(!r.Read())return null;
  if(!string.Equals(r.GetString(0),CatalogRequestHash(request),StringComparison.Ordinal))return E<T>("OPERATION_CONFLICT","目录操作 ID 已用于不同请求",write.OperationId);
  return Result<T>.Ok(D<T>(r.GetString(1)));
 }

 static void SaveCatalogReplay<T>(SqliteConnection c,SqliteTransaction tx,CatalogWrite write,object request,T result)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="INSERT INTO catalog_operations(operation_id,request_hash,result) VALUES($id,$hash,$result)";q.Parameters.AddWithValue("$id",write.OperationId);q.Parameters.AddWithValue("$hash",CatalogRequestHash(request));q.Parameters.AddWithValue("$result",S(result));if(q.ExecuteNonQuery()!=1)throw new IOException("目录操作回执写入行数不符");
 }

 static AppError? ValidateCatalogWrite(CatalogWrite? write)
 {
  if(write is null||!U(write.OperationId)||write.ExpectedCatalogRevision<0)return new AppError("VALIDATION_FAILED","目录操作 ID 或期望结构版本无效");
  return null;
 }

 static CatalogSnapshot ReadCatalogSnapshot(SqliteConnection c,SqliteTransaction? tx)
 {
  var revision=CatalogRevision(c,tx);var groups=new List<CatalogGroup>();var groupTitles=new Dictionary<string,string>(StringComparer.Ordinal);
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT id,title,ordinal FROM catalog_groups ORDER BY ordinal,id";using var r=q.ExecuteReader();while(r.Read()){groups.Add(new(r.GetString(0),r.GetString(1),r.GetInt32(2)));groupTitles.Add(r.GetString(0),r.GetString(1));}}
  var placements=new List<CatalogBankPlacement>();var placementMap=new Dictionary<string,CatalogBankPlacement>(StringComparer.Ordinal);
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT bank_id,group_id,ordinal FROM bank_placements";using var r=q.ExecuteReader();while(r.Read()){var p=new CatalogBankPlacement(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1),r.GetInt32(2));placements.Add(p);placementMap.Add(p.BankId,p);}}
  var banks=new List<PlacedBank>();
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,body FROM banks";using var r=q.ExecuteReader();
   while(r.Read()){var id=r.GetString(0);if(!placementMap.TryGetValue(id,out var place))throw new InvalidDataException($"题库 {id} 缺少目录位置");banks.Add(new(id,r.GetString(1),place.GroupId,place.Order,D<BankDocument>(r.GetString(1))));}
  }
  var groupOrder=groups.ToDictionary(x=>x.Id,x=>x.Order,StringComparer.Ordinal);
  banks=banks.OrderBy(x=>x.GroupId is null?1:0).ThenBy(x=>x.GroupId is null?int.MaxValue:groupOrder[x.GroupId]).ThenBy(x=>x.Order).ThenBy(x=>x.Id,StringComparer.Ordinal).ToList();
  placements=placements.OrderBy(x=>x.GroupId is null?1:0).ThenBy(x=>x.GroupId is null?int.MaxValue:groupOrder[x.GroupId]).ThenBy(x=>x.Order).ThenBy(x=>x.BankId,StringComparer.Ordinal).ToList();
  return new(revision,groups,placements,banks);
 }

 static CatalogView BuildCatalogView(CatalogSnapshot snapshot)
 {
  var groupById=snapshot.Groups.ToDictionary(x=>x.Id,x=>x.Title,StringComparer.Ordinal);
  var banks=snapshot.Banks.Select(x=>x.Document.Bank with{GroupTitle=x.GroupId is null?null:groupById[x.GroupId]}).ToArray();
  var chapters=snapshot.Banks.SelectMany(x=>x.Document.Chapters).ToArray();
  var chapterBankIds=snapshot.Banks.SelectMany(b=>b.Document.Chapters.Select(ch=>new KeyValuePair<string,string>(ch.Id,b.Id))).ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);
  return new(snapshot.Revision,new(banks,chapters,chapterBankIds),snapshot.Groups.ToArray(),snapshot.Placements.ToArray());
 }

 public Task<Result<CatalogView>> GetCatalogAsync(CancellationToken ct=default)
 {
  try{ct.ThrowIfCancellationRequested();using var c=OpenCatalog();using var tx=c.BeginTransaction();var snapshot=ReadCatalogSnapshot(c,tx);var result=Result<CatalogView>.Ok(BuildCatalogView(snapshot));tx.Commit();return Task.FromResult(result);}
  catch(OperationCanceledException){throw;}catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException){return Task.FromResult(E<CatalogView>("READ_FAILED","目录读取失败："+e.Message));}
 }

 public Task<Result<QuestionEditorView>> GetQuestionAsync(string questionId,CancellationToken ct=default)
 {
  try
  {
   ct.ThrowIfCancellationRequested();if(!U(questionId))return Task.FromResult(E<QuestionEditorView>("VALIDATION_FAILED","题目 ID 无效",questionId,"questionId"));
   using var c=OpenCatalog();using var tx=c.BeginTransaction();var snapshot=ReadCatalogSnapshot(c,tx);var matches=snapshot.Banks.SelectMany(b=>b.Document.Questions.Where(q=>q.Id==questionId).Select(q=>(Bank:b,Question:q))).ToArray();
   if(matches.Length==0)return Task.FromResult(E<QuestionEditorView>("NOT_FOUND","题目不存在",questionId));if(matches.Length!=1)return Task.FromResult(E<QuestionEditorView>("DATA_CORRUPT","题目 ID 在目录中不唯一",questionId));
   var match=matches[0];var view=new QuestionEditorView(match.Bank.Id,match.Question,QuestionAssets(match.Question,match.Bank.Document.Assets),snapshot.Revision);tx.Commit();return Task.FromResult(Result<QuestionEditorView>.Ok(view));
  }
  catch(OperationCanceledException){throw;}catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException){return Task.FromResult(E<QuestionEditorView>("READ_FAILED","题目读取失败："+e.Message,questionId));}
 }

 static IReadOnlyList<AssetDto> QuestionAssets(QuestionDto question,IReadOnlyList<AssetDto> all)
 {
  var ids=(question.StemMedia??[]).Concat(question.ExplanationMedia??[]).Concat((question.Options??[]).SelectMany(x=>x.Media??[])).Select(x=>x.AssetId).ToHashSet(StringComparer.Ordinal);
  return all.Where(x=>ids.Contains(x.Id)).OrderBy(x=>x.Id,StringComparer.Ordinal).ToArray();
 }

 static bool CatalogIdentityExists(SqliteConnection c,SqliteTransaction tx,string id,string kind)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT 1 FROM catalog_identities WHERE id=$id AND kind=$kind UNION ALL SELECT 1 FROM catalog_trash_ids WHERE id=$id AND kind=$kind LIMIT 1";q.Parameters.AddWithValue("$id",id);q.Parameters.AddWithValue("$kind",kind);return q.ExecuteScalar() is not null;
 }

 static BankDocument? ReadBank(SqliteConnection c,SqliteTransaction tx,string bankId)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT body FROM banks WHERE id=$id";q.Parameters.AddWithValue("$id",bankId);var body=q.ExecuteScalar() as string;return body is null?null:D<BankDocument>(body);
 }

 static string? GroupTitle(SqliteConnection c,SqliteTransaction tx,string? groupId)
 {
  if(groupId is null)return null;using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT title FROM catalog_groups WHERE id=$id";q.Parameters.AddWithValue("$id",groupId);return q.ExecuteScalar() as string;
 }

 static CatalogBankPlacement? ReadPlacement(SqliteConnection c,SqliteTransaction tx,string bankId)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT group_id,ordinal FROM bank_placements WHERE bank_id=$id";q.Parameters.AddWithValue("$id",bankId);using var r=q.ExecuteReader();return r.Read()?new(bankId,r.IsDBNull(0)?null:r.GetString(0),r.GetInt32(1)):null;
 }

 static void WriteBank(SqliteConnection c,SqliteTransaction tx,BankDocument document,bool insert=false)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText=insert?"INSERT INTO banks(id,body) VALUES($id,$body)":"UPDATE banks SET body=$body WHERE id=$id";q.Parameters.AddWithValue("$id",document.Bank.Id);q.Parameters.AddWithValue("$body",S(document));if(q.ExecuteNonQuery()!=1)throw new InvalidDataException("题库写入目标已变化");
 }

 static string? ValidateGroupTitleAvailable(SqliteConnection c,SqliteTransaction tx,string title,string? excludingId)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT id FROM catalog_groups WHERE title=$title";q.Parameters.AddWithValue("$title",title);using var r=q.ExecuteReader();while(r.Read())if(!string.Equals(r.GetString(0),excludingId,StringComparison.Ordinal))return r.GetString(0);return null;
 }

 static (string BankId,string? ParentChapterId)? ResolveChapterParent(CatalogSnapshot snapshot,CatalogNodeRef? parent)
 {
  if(parent is null)return null;
  if(parent.Kind==CatalogKind.Bank&&snapshot.Banks.Any(x=>x.Id==parent.Id))return(parent.Id,null);
  if(parent.Kind==CatalogKind.Chapter){var owner=snapshot.Banks.FirstOrDefault(x=>x.Document.Chapters.Any(ch=>ch.Id==parent.Id));return owner is null?null:(owner.Id,parent.Id);}
  return null;
 }

 public Task<Result<CatalogWriteResult>> SaveContainerAsync(SaveContainerCommand command,CancellationToken ct=default)
 {
  try
  {
   ct.ThrowIfCancellationRequested();if(command is null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","缺少目录保存请求"));var error=ValidateCatalogWrite(command.Write);if(error is not null)return Task.FromResult(new Result<CatalogWriteResult>(null,error));
   using var c=OpenCatalog();using var tx=c.BeginTransaction();var replay=ReadCatalogReplay<CatalogWriteResult>(c,tx,command.Write,command);if(replay is not null){tx.Rollback();return Task.FromResult(replay);}
   if(command.Kind is not (CatalogKind.Group or CatalogKind.Bank or CatalogKind.Chapter)||!Enum.IsDefined(command.Kind))return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","仅支持新建或改名组、题库和章节"));
   var title=NormalizeCatalogTitle(command.Title??"");if(title.Length==0)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","名称不能为空",f:"title"));
   var snapshot=ReadCatalogSnapshot(c,tx);if(snapshot.Revision!=command.Write.ExpectedCatalogRevision)return Task.FromResult(E<CatalogWriteResult>("STALE_VERSION","目录结构已变化"));
   var changed=false;string id;
   if(command.Id is null)
   {
    id=Guid.NewGuid().ToString("D");
    if(command.Kind==CatalogKind.Group)
    {
     if(command.Parent is not null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","组必须位于目录根"));if(ValidateGroupTitleAvailable(c,tx,title,null) is not null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","组名称已存在",f:"title"));
      var order=NextGroupOrdinal(c,tx);using var add=c.CreateCommand();add.Transaction=tx;add.CommandText="INSERT INTO catalog_groups(id,title,ordinal) VALUES($id,$title,$order)";add.Parameters.AddWithValue("$id",id);add.Parameters.AddWithValue("$title",title);add.Parameters.AddWithValue("$order",order);add.ExecuteNonQuery();
    }
    else if(command.Kind==CatalogKind.Bank)
    {
     string? groupId=null;if(command.Parent is not null){if(command.Parent.Kind!=CatalogKind.Group||!snapshot.Groups.Any(x=>x.Id==command.Parent.Id))return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","题库只能放在目录根或现有组中"));groupId=command.Parent.Id;}
     var groupTitle=GroupTitle(c,tx,groupId);var document=new BankDocument("local-quiz-bank",1,new BankDto(id,title,groupTitle),[],[],[]);WriteBank(c,tx,document,true);
      var order=NextBankOrdinal(c,tx,groupId);using var place=c.CreateCommand();place.Transaction=tx;place.CommandText="INSERT INTO bank_placements(bank_id,group_id,ordinal) VALUES($id,$group,$order)";place.Parameters.AddWithValue("$id",id);place.Parameters.AddWithValue("$group",(object?)groupId??DBNull.Value);place.Parameters.AddWithValue("$order",order);place.ExecuteNonQuery();
    }
    else
    {
     var parent=ResolveChapterParent(snapshot,command.Parent);if(parent is null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","章节必须位于题库或现有章节下"));var document=ReadBank(c,tx,parent.Value.BankId)!;var order=document.Chapters.Where(x=>x.ParentId==parent.Value.ParentChapterId).Select(x=>x.Order).DefaultIfEmpty(-1).Max()+1;var chapter=new ChapterDto(id,parent.Value.ParentChapterId,title,order);var updated=document with{Chapters=document.Chapters.Append(chapter).ToArray()};var issues=Validate(updated,parent.Value.BankId,allowUndefinedQuestionTypes:true);if(issues.Count>0)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED",issues[0].Message,issues[0].Location,issues[0].Field));WriteBank(c,tx,updated);
    }
    changed=true;
   }
   else
   {
    id=command.Id;if(command.Parent is not null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","改名不能同时改变父级；请使用移动操作"));
    if(command.Kind==CatalogKind.Group)
    {
     var group=snapshot.Groups.FirstOrDefault(x=>x.Id==id);if(group is null)return Task.FromResult(E<CatalogWriteResult>("NOT_FOUND","组不存在",id));if(ValidateGroupTitleAvailable(c,tx,title,id) is not null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","组名称已存在",id,"title"));
     if(group.Title!=title){using var update=c.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE catalog_groups SET title=$title WHERE id=$id";update.Parameters.AddWithValue("$title",title);update.Parameters.AddWithValue("$id",id);update.ExecuteNonQuery();foreach(var placed in snapshot.Banks.Where(x=>x.GroupId==id)){var document=placed.Document with{Bank=placed.Document.Bank with{GroupTitle=title}};WriteBank(c,tx,document);}changed=true;}
    }
    else if(command.Kind==CatalogKind.Bank)
    {
     var document=ReadBank(c,tx,id);if(document is null)return Task.FromResult(E<CatalogWriteResult>("NOT_FOUND","题库不存在",id));if(document.Bank.Title!=title){WriteBank(c,tx,document with{Bank=document.Bank with{Title=title}});changed=true;}
    }
    else
    {
     var owner=snapshot.Banks.FirstOrDefault(x=>x.Document.Chapters.Any(ch=>ch.Id==id));if(owner is null)return Task.FromResult(E<CatalogWriteResult>("NOT_FOUND","章节不存在",id));var chapter=owner.Document.Chapters.Single(x=>x.Id==id);if(chapter.Title!=title){var updated=owner.Document with{Chapters=owner.Document.Chapters.Select(x=>x.Id==id?x with{Title=title}:x).ToArray()};WriteBank(c,tx,updated);changed=true;}
    }
   }
   var revision=snapshot.Revision+(changed?1:0);if(changed)SetCatalogRevision(c,tx,revision);var result=new CatalogWriteResult(revision,[new(command.Kind,id)]);ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);SaveCatalogReplay(c,tx,command.Write,command,result);tx.Commit();return Task.FromResult(Result<CatalogWriteResult>.Ok(result));
  }
  catch(SqliteException e){return Task.FromResult(E<CatalogWriteResult>("SAVE_FAILED","目录保存失败："+e.Message));}catch(IOException e){return Task.FromResult(E<CatalogWriteResult>("SAVE_FAILED","目录保存失败："+e.Message));}catch(UnauthorizedAccessException e){return Task.FromResult(E<CatalogWriteResult>("SAVE_FAILED","目录保存失败："+e.Message));}catch(InvalidDataException e){return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED",e.Message));}catch(OperationCanceledException){throw;}
 }

 public Task<Result<CatalogWriteResult>> MoveNodesAsync(MoveNodesCommand command,CancellationToken ct=default)
 {
  try
  {
   ct.ThrowIfCancellationRequested();if(command is null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","缺少目录移动请求"));var error=ValidateCatalogWrite(command.Write);if(error is not null)return Task.FromResult(new Result<CatalogWriteResult>(null,error));
   using var c=OpenCatalog();using var tx=c.BeginTransaction();var replay=ReadCatalogReplay<CatalogWriteResult>(c,tx,command.Write,command);if(replay is not null){tx.Rollback();return Task.FromResult(replay);}
   if(command.Nodes is null||command.Nodes.Count==0||command.Nodes.Any(x=>x.Kind!=CatalogKind.Bank)||command.Nodes.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=command.Nodes.Count)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","R03 仅支持不重复的题库节点批量移动"));
   if(command.Destination is not null&&command.Destination.Kind!=CatalogKind.Group)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","R03 仅支持把题库移入组或移回目录根"));
   if(command.Placement is null||command.Placement.Side!=PlacementSide.End||command.Placement.AnchorId is not null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","R03 题库移动仅支持 Placement.End"));
   var snapshot=ReadCatalogSnapshot(c,tx);if(snapshot.Revision!=command.Write.ExpectedCatalogRevision)return Task.FromResult(E<CatalogWriteResult>("STALE_VERSION","目录结构已变化"));var target=command.Destination?.Id;
   if(target is not null&&!snapshot.Groups.Any(x=>x.Id==target))return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","目标组不存在",target));
   var selectedIds=command.Nodes.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);var selected=snapshot.Banks.Where(x=>selectedIds.Contains(x.Id)).OrderBy(x=>x.GroupId is null?1:0).ThenBy(x=>x.GroupId is null?int.MaxValue:snapshot.Groups.Single(g=>g.Id==x.GroupId).Order).ThenBy(x=>x.Order).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
   if(selected.Length!=selectedIds.Count)return Task.FromResult(E<CatalogWriteResult>("NOT_FOUND","一个或多个待移动题库不存在"));
   var current=snapshot.Placements.ToDictionary(x=>x.BankId,x=>(x.GroupId,x.Order),StringComparer.Ordinal);var lists=snapshot.Placements.GroupBy(x=>x.GroupId??"<root>",StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.OrderBy(x=>x.Order).ThenBy(x=>x.BankId,StringComparer.Ordinal).Where(x=>!selectedIds.Contains(x.BankId)).Select(x=>x.BankId).ToList(),StringComparer.Ordinal);
   var targetKey=target??"<root>";if(!lists.TryGetValue(targetKey,out var targetList)){targetList=[];lists[targetKey]=targetList;}foreach(var item in selected)targetList.Add(item.Id);
    var next=new Dictionary<string,(string? GroupId,int Order)>(StringComparer.Ordinal);foreach(var (key,list) in lists){var groupId=key=="<root>"?null:key;var orders=AvailableBankOrdinals(c,tx,groupId,list.Count);for(var i=0;i<list.Count;i++)next[list[i]]=(groupId,orders[i]);}
   var changed=next.Any(x=>!current.TryGetValue(x.Key,out var before)||before.GroupId!=x.Value.GroupId||before.Order!=x.Value.Order);
   if(changed)
   {
    foreach(var (bankId,placement) in next){using var update=c.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE bank_placements SET group_id=$group,ordinal=$order WHERE bank_id=$id";update.Parameters.AddWithValue("$group",(object?)placement.GroupId??DBNull.Value);update.Parameters.AddWithValue("$order",placement.Order);update.Parameters.AddWithValue("$id",bankId);if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("题库目录位置已变化");}
    var newTitle=GroupTitle(c,tx,target);foreach(var item in selected)if(item.GroupId!=target||item.Document.Bank.GroupTitle!=newTitle)WriteBank(c,tx,item.Document with{Bank=item.Document.Bank with{GroupTitle=newTitle}});
   }
   var revision=snapshot.Revision+(changed?1:0);if(changed)SetCatalogRevision(c,tx,revision);var result=new CatalogWriteResult(revision,command.Nodes.ToArray());ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);SaveCatalogReplay(c,tx,command.Write,command,result);tx.Commit();return Task.FromResult(Result<CatalogWriteResult>.Ok(result));
  }
  catch(SqliteException e){return Task.FromResult(E<CatalogWriteResult>("SAVE_FAILED","目录移动失败："+e.Message));}catch(IOException e){return Task.FromResult(E<CatalogWriteResult>("SAVE_FAILED","目录移动失败："+e.Message));}catch(UnauthorizedAccessException e){return Task.FromResult(E<CatalogWriteResult>("SAVE_FAILED","目录移动失败："+e.Message));}catch(InvalidDataException e){return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED",e.Message));}catch(OperationCanceledException){throw;}
 }

 public Task<Result<CatalogWriteResult>> ReorderSiblingsAsync(ReorderSiblingsCommand command,CancellationToken ct=default)
 {
  try{ct.ThrowIfCancellationRequested();if(command is null)return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","缺少目录排序请求"));var error=ValidateCatalogWrite(command.Write);if(error is not null)return Task.FromResult(new Result<CatalogWriteResult>(null,error));using var c=OpenCatalog();using var tx=c.BeginTransaction();var replay=ReadCatalogReplay<CatalogWriteResult>(c,tx,command.Write,command);if(replay is not null){tx.Rollback();return Task.FromResult(replay);}return Task.FromResult(E<CatalogWriteResult>("VALIDATION_FAILED","目录同级拖序属于后续 R04/R05 范围"));}catch(OperationCanceledException){throw;}catch(Exception e) when(e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException){return Task.FromResult(E<CatalogWriteResult>("READ_FAILED","目录读取失败："+e.Message));}
 }

 public Task<Result<QuestionEditorView>> CreateQuestionAsync(CreateQuestionCommand command,CancellationToken ct=default)
 {
  try
  {
   ct.ThrowIfCancellationRequested();if(command is null)return Task.FromResult(E<QuestionEditorView>("VALIDATION_FAILED","缺少新建题目请求"));var error=ValidateCatalogWrite(command.Write);if(error is not null)return Task.FromResult(new Result<QuestionEditorView>(null,error));
   using var c=OpenCatalog();using var tx=c.BeginTransaction();var replay=ReadCatalogReplay<QuestionEditorView>(c,tx,command.Write,command);if(replay is not null){tx.Rollback();return Task.FromResult(replay);}if(!U(command.BankId)||command.Content is null||!Enum.IsDefined(command.Content.Type))return Task.FromResult(E<QuestionEditorView>("VALIDATION_FAILED","新题的题库、题型或内容无效"));
   var snapshot=ReadCatalogSnapshot(c,tx);if(snapshot.Revision!=command.Write.ExpectedCatalogRevision)return Task.FromResult(E<QuestionEditorView>("STALE_VERSION","目录结构已变化"));var document=ReadBank(c,tx,command.BankId);if(document is null)return Task.FromResult(E<QuestionEditorView>("NOT_FOUND","题库不存在",command.BankId));
   if(command.ChapterId is not null&&!document.Chapters.Any(x=>x.Id==command.ChapterId))return Task.FromResult(E<QuestionEditorView>("VALIDATION_FAILED","章节不属于该题库",command.ChapterId,"chapterId"));
   var order=document.Questions.Where(x=>x.ChapterId==command.ChapterId).Select(x=>x.Order).DefaultIfEmpty(-1).Max()+1;var question=new QuestionDto(Guid.NewGuid().ToString("D"),Guid.NewGuid().ToString("D"),command.ChapterId,order,command.Content.Type,command.Content.Stem,command.Content.Options,command.Content.Answer,command.Content.Explanation,command.Content.StemMedia,command.Content.ExplanationMedia);
    var assets=document.Assets.ToList();var assetById=assets.ToDictionary(x=>x.Id,StringComparer.Ordinal);var addedAssets=new HashSet<string>(StringComparer.Ordinal);foreach(var asset in command.Assets??[]){if(assetById.TryGetValue(asset.Id,out var old)){if(old!=asset)return Task.FromResult(E<QuestionEditorView>("VALIDATION_FAILED","相同资源 ID 对应不同内容",asset.Id,"assets"));}else{assetById.Add(asset.Id,asset);assets.Add(asset);addedAssets.Add(asset.Id);}}
    var updated=document with{Questions=document.Questions.Append(question).ToArray(),Assets=assets.ToArray()};var issues=Validate(updated,command.BankId,addedAssets,allowUndefinedQuestionTypes:true);if(issues.Count>0)return Task.FromResult(E<QuestionEditorView>("VALIDATION_FAILED",issues[0].Message,issues[0].Location,issues[0].Field));WriteBank(c,tx,updated);ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);var revision=snapshot.Revision+1;SetCatalogRevision(c,tx,revision);var view=new QuestionEditorView(command.BankId,question,QuestionAssets(question,updated.Assets),revision);SaveCatalogReplay(c,tx,command.Write,command,view);tx.Commit();return Task.FromResult(Result<QuestionEditorView>.Ok(view));
  }
  catch(SqliteException e){return Task.FromResult(E<QuestionEditorView>("SAVE_FAILED","新题写入失败："+e.Message));}catch(IOException e){return Task.FromResult(E<QuestionEditorView>("SAVE_FAILED","新题写入失败："+e.Message));}catch(UnauthorizedAccessException e){return Task.FromResult(E<QuestionEditorView>("SAVE_FAILED","新题写入失败："+e.Message));}catch(InvalidDataException e){return Task.FromResult(E<QuestionEditorView>("VALIDATION_FAILED",e.Message));}catch(OperationCanceledException){throw;}
 }

 public Task<Result<Page<QuestionDto>>> ListQuestionsCoreAsync(QuestionFilter filter,PageRequest page,CancellationToken ct=default)
 {
  try
  {
   ct.ThrowIfCancellationRequested();if(filter is null)return Task.FromResult(E<Page<QuestionDto>>("VALIDATION_FAILED","缺少题目筛选条件"));var chapters=filter.ChapterIds??[];if(filter.RootOnly&&(filter.BankId is null||chapters.Count>0))return Task.FromResult(E<Page<QuestionDto>>("VALIDATION_FAILED","仅指定题库时可查询直属根题，且不能同时选择章节"));
   using var c=OpenCatalog();using var tx=c.BeginTransaction();var snapshot=ReadCatalogSnapshot(c,tx);var docs=snapshot.Banks.Where(x=>filter.BankId is null||x.Id==filter.BankId).Select(x=>x.Document).ToArray();var questions=new List<QuestionDto>();
   foreach(var document in docs)
   {
    var selected=document.Questions.Where(x=>(filter.Types is null||filter.Types.Count==0||filter.Types.Contains(x.Type))&&(filter.RootOnly?x.ChapterId is null:chapters.Count==0||chapters.Contains(x.ChapterId??""))).ToList();
    if(filter.RootOnly)questions.AddRange(selected.OrderBy(x=>x.Order).ThenBy(x=>x.Id,StringComparer.Ordinal));else questions.AddRange(OrderQuestions(document,selected));
   }
   var result=Result<Page<QuestionDto>>.Ok(PageOf(questions,page));tx.Commit();return Task.FromResult(result);
  }
  catch(OperationCanceledException){throw;}catch(SqliteException e){return Task.FromResult(E<Page<QuestionDto>>("READ_FAILED","题目列表读取失败："+e.Message));}catch(IOException e){return Task.FromResult(E<Page<QuestionDto>>("READ_FAILED","题目列表读取失败："+e.Message));}catch(UnauthorizedAccessException e){return Task.FromResult(E<Page<QuestionDto>>("READ_FAILED","题目列表读取失败："+e.Message));}catch(InvalidDataException e){return Task.FromResult(E<Page<QuestionDto>>("READ_FAILED","题目列表读取失败："+e.Message));}
 }

 public Task<Result<QuestionDto>> SaveNodeCoreAsync(SaveQuestionCommand command,CancellationToken ct=default)
 {
  try
  {
   ct.ThrowIfCancellationRequested();if(command is null||command.Question is null)return Task.FromResult(E<QuestionDto>("VALIDATION_FAILED","缺少题目保存内容"));if(!Enum.IsDefined(command.Question.Type))return Task.FromResult(E<QuestionDto>("VALIDATION_FAILED","题型未定义",command.Question.Id,"type"));if(!U(command.BankId))return Task.FromResult(E<QuestionDto>("VALIDATION_FAILED","题库 ID 无效",command.BankId,"bankId"));
   using var c=OpenCatalog();using var tx=c.BeginTransaction();var revision=CatalogRevision(c,tx);if(command.ExpectedCatalogRevision is long expected&&expected!=revision)return Task.FromResult(E<QuestionDto>("STALE_VERSION","目录结构已变化"));var document=ReadBank(c,tx,command.BankId);if(document is null)return Task.FromResult(E<QuestionDto>("NOT_FOUND","题库不存在",command.BankId));var question=command.Question;var index=document.Questions.ToList().FindIndex(x=>x.Id==question.Id);
   if(index<0&&command.ExpectedRevisionId is not null)return Task.FromResult(E<QuestionDto>("NOT_FOUND","目标题库中不存在该修订对应的题目，拒绝作为新增保存",question.Id,"expectedRevisionId"));
   var changedPosition=false;var changedContent=true;
   if(index>=0)
   {
    var existing=document.Questions[index];if(command.ExpectedRevisionId!=existing.RevisionId)return Task.FromResult(E<QuestionDto>("STALE_VERSION","题目版本已变化"));
    changedPosition=existing.ChapterId!=question.ChapterId||existing.Order!=question.Order;if(command.ExpectedCatalogRevision is not null&&changedPosition)return Task.FromResult(E<QuestionDto>("STALE_VERSION","题目所在章节或顺序已变化"));
    changedContent=!SameQuestionContent(existing,question);question=question with{RevisionId=changedContent?Guid.NewGuid().ToString("D"):existing.RevisionId};
   }
   else
   {
    if(CatalogIdentityExists(c,tx,question.Id,"Question"))return Task.FromResult(E<QuestionDto>("IMPORT_CONFLICT","题目 ID 已被目录中的其他题目占用",question.Id,"id"));question=question with{RevisionId=Guid.NewGuid().ToString("D")};changedPosition=true;
   }
    var questions=document.Questions.ToList();if(index<0)questions.Add(question);else questions[index]=question;var assets=document.Assets.ToList();var assetById=assets.ToDictionary(x=>x.Id,StringComparer.Ordinal);var addedAssets=new HashSet<string>(StringComparer.Ordinal);foreach(var asset in command.Assets??[]){if(assetById.TryGetValue(asset.Id,out var old)){if(old!=asset)return Task.FromResult(E<QuestionDto>("VALIDATION_FAILED","相同资源 ID 对应不同内容",asset.Id,"assets"));}else{assetById.Add(asset.Id,asset);assets.Add(asset);addedAssets.Add(asset.Id);}}
     var referencedAssetIds=(question.StemMedia??[]).Concat(question.ExplanationMedia??[]).Concat((question.Options??[]).SelectMany(x=>x.Media??[])).Select(x=>x.AssetId).ToHashSet(StringComparer.Ordinal);
    if(index>=0&&!changedContent&&!changedPosition&&referencedAssetIds.All(assetById.ContainsKey))return Task.FromResult(Result<QuestionDto>.Ok(document.Questions[index]));
    var updated=document with{Questions=questions,Assets=assets.ToArray()};var issues=Validate(updated,command.BankId,addedAssets,allowUndefinedQuestionTypes:true);if(issues.Count>0)return Task.FromResult(E<QuestionDto>("VALIDATION_FAILED",issues[0].Message,issues[0].Location,issues[0].Field));WriteBank(c,tx,updated);ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);if(changedPosition)SetCatalogRevision(c,tx,revision+1);tx.Commit();return Task.FromResult(Result<QuestionDto>.Ok(question));
  }
  catch(SqliteException e){return Task.FromResult(E<QuestionDto>("SAVE_FAILED","题目保存失败："+e.Message,command?.BankId));}catch(IOException e){return Task.FromResult(E<QuestionDto>("SAVE_FAILED","题目保存失败："+e.Message,command?.BankId));}catch(UnauthorizedAccessException e){return Task.FromResult(E<QuestionDto>("SAVE_FAILED","题目保存失败："+e.Message,command?.BankId));}catch(InvalidDataException e){return Task.FromResult(E<QuestionDto>("VALIDATION_FAILED",e.Message,command?.BankId));}catch(OperationCanceledException){throw;}
 }

 static bool SameQuestionContent(QuestionDto left,QuestionDto right)
 {
  var normalizedRight=right with{Id=left.Id,RevisionId=left.RevisionId,ChapterId=left.ChapterId,Order=left.Order};return SameModel(left,normalizedRight);
 }
}
