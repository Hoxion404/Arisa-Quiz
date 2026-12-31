using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
 public Task<Result<Page<WrongDetailDto>>> ListWrongCoreAsync(PageRequest page,CancellationToken ct=default)
 {
  try
  {
   using var c=OpenCatalog();using var q=c.CreateCommand();q.CommandText=WrongRows(c,null);using var r=q.ExecuteReader();var rows=new List<(long Id,string SessionId,string QuestionId,string Body)>();while(r.Read())rows.Add((r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3)));r.Close();
   var list=new List<WrongDetailDto>();
   foreach(var (rowId,rowSessionId,rowQuestionId,body) in rows)
   {
    ct.ThrowIfCancellationRequested();WrongDetailDto item;try{item=D<WrongDetailDto>(body);}catch{continue;}
    if(!string.Equals(item.SessionId,rowSessionId,StringComparison.OrdinalIgnoreCase)||!string.Equals(item.QuestionId,rowQuestionId,StringComparison.OrdinalIgnoreCase)){list.Add(item);continue;}
    var repaired=TryRepairWrongDetail(c,rowId,body,item);if(repaired is not null)item=repaired;list.Add(item);
   }
   return Task.FromResult(Result<Page<WrongDetailDto>>.Ok(PageOf(list,page)));
  }
  catch(OperationCanceledException){throw;}catch(SqliteException e){return Task.FromResult(E<Page<WrongDetailDto>>("READ_FAILED","错题记录读取失败："+e.Message));}catch(IOException e){return Task.FromResult(E<Page<WrongDetailDto>>("READ_FAILED","错题记录读取失败："+e.Message));}catch(UnauthorizedAccessException e){return Task.FromResult(E<Page<WrongDetailDto>>("READ_FAILED","错题记录读取失败："+e.Message));}
 }

 WrongDetailDto? TryRepairWrongDetail(SqliteConnection catalogConnection,long rowId,string body,WrongDetailDto detail,bool persist=true)
 {
  if(detail is null||string.IsNullOrWhiteSpace(detail.SessionId)||string.IsNullOrWhiteSpace(detail.QuestionId))return null;
  if(detail.IsCorrect is true||!string.IsNullOrWhiteSpace(detail.RevisionId)&&detail.Snapshot is not null&&detail.SubmittedAnswer is not null&&detail.SessionTitle is not null&&detail.ItemIndex is not null&&detail.IsCorrect is not null&&detail.Assets is not null)return null;
  try
  {
   var path=FindSession(detail.SessionId);var (meta,items)=LoadFromPathReadOnly(path);
   if(!string.Equals(meta.Id,detail.SessionId,StringComparison.OrdinalIgnoreCase))return null;
   if(detail.IsCorrect is true)return null;
   var revision=string.IsNullOrWhiteSpace(detail.RevisionId)?detail.Snapshot?.RevisionId:detail.RevisionId;
   if(string.IsNullOrWhiteSpace(revision)||!string.IsNullOrWhiteSpace(detail.RevisionId)&&detail.Snapshot is not null&&detail.Snapshot.RevisionId!=detail.RevisionId)return null;
   if(detail.Snapshot is not null&&(detail.Snapshot.Id!=detail.QuestionId||detail.Snapshot.RevisionId!=revision))return null;
   var matches=items.Select((source,index)=>(source,index)).Where(x=>x.source.Question.Id==detail.QuestionId&&x.source.Question.RevisionId==revision&&x.source.State==AnswerState.Graded&&x.source.Feedback?.IsCorrect==false&&(detail.ItemIndex is null||detail.ItemIndex==x.index)).ToArray();
   if(matches.Length!=1)return null;
   var (matched,index)=matches[0];
   if(detail.Snapshot is not null&&!SameModel(detail.Snapshot,matched.Question))return null;
   if(detail.SubmittedAnswer is not null&&matched.Draft is not null&&!SameModel(detail.SubmittedAnswer,matched.Draft))return null;
   if(detail.SessionTitle is not null&&!string.Equals(detail.SessionTitle,meta.Title,StringComparison.Ordinal))return null;
   if(detail.SubmittedAnswer is not null&&matched.Draft is null)return null;
   var node=JsonNode.Parse(body) as JsonObject;if(node is null)return null;var changed=false;
   changed|=SetMissing(node,"RevisionId",matched.Question.RevisionId);
   changed|=SetMissing(node,"Snapshot",matched.Question);
   changed|=SetMissing(node,"SubmittedAnswer",matched.Draft);
   changed|=SetMissing(node,"SessionTitle",meta.Title);
   changed|=SetMissing(node,"ItemIndex",index);
   changed|=SetMissing(node,"IsCorrect",false);
   changed|=SetMissing(node,"Assets",matched.Assets.ToArray());
   if(!changed)return null;
   var repairedBody=node.ToJsonString();if(!persist)return D<WrongDetailDto>(repairedBody);using var update=catalogConnection.CreateCommand();update.CommandText="UPDATE wrong_details SET body=$body WHERE rowid=$id";update.Parameters.AddWithValue("$body",repairedBody);update.Parameters.AddWithValue("$id",rowId);if(update.ExecuteNonQuery()!=1)return null;
   return D<WrongDetailDto>(repairedBody);
  }
  catch{return null;}
 }

 static bool SetMissing<T>(JsonObject target,string name,T? value)
 {
  if(value is null)return false;var existing=target.FirstOrDefault(x=>string.Equals(x.Key,name,StringComparison.OrdinalIgnoreCase));if(existing.Key is not null&&existing.Value is not null)return false;var key=existing.Key??name;target[key]=System.Text.Json.JsonSerializer.SerializeToNode(value,Json);return true;
 }
}
