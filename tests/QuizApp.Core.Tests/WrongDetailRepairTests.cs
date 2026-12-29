using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class WrongDetailRepairTests
{
 static string ProjectRoot=>Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..","..",".."));
 static string Sample=>Path.Combine(ProjectRoot,"tests","fixtures","synthetic","b1.quizbank.json");
 const string QuestionId="352b9f30-d4a1-58ba-a521-6cf689ac4948";

 static async Task<(SessionView Session,int Index,PracticeCommand Submit)> CreateWrongRound(QuizServices app,string bankId,string option)
 {
  var started=await app.Practice.StartAsync(new(Guid.NewGuid().ToString("D"),bankId,new(SelectionScope.All),[QuestionType.Single]));Assert.True(started.IsSuccess,started.Error?.Message);var session=started.Data!;var index=-1;
  for(var i=0;i<session.Total;i++){var item=await app.Practice.GetItemAsync(session.SessionId,i);Assert.True(item.IsSuccess,item.Error?.Message);if(item.Data!.Prompt.QuestionId==QuestionId){index=i;break;}}
  Assert.True(index>=0);var submit=new PracticeCommand(session.SessionId,Guid.NewGuid().ToString("D"),session.Version,index,PracticeAction.Submit,new(OptionIds:[option]));var result=await app.Practice.UpdateAsync(submit);Assert.True(result.IsSuccess,result.Error?.Message);Assert.False(result.Data!.Feedback!.IsCorrect);var added=await app.Records.AddWrongAsync(session.SessionId,[QuestionId]);Assert.True(added.IsSuccess,added.Error?.Message);Assert.Equal(1,added.Data!.NewDetails);return(result.Data.Session,index,submit);
 }

 static async Task<string> ImportSample(QuizServices app)
 {
  var staged=await app.Import.StageAsync([new(Sample)],new());Assert.True(staged.IsSuccess,staged.Error?.Message);var receipt=await app.Import.CommitAsync(staged.Data!.StageId,staged.Data.Revision,new(ImportMode.Create));Assert.True(receipt.IsSuccess,receipt.Error?.Message);return receipt.Data!.BankId;
 }

 [Fact]
 public async Task MissingFieldsBackfillOnlyFromExactRoundAndPreserveExtensionsAndArchive()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var bank=await ImportSample(app);var round=await CreateWrongRound(app,bank,"A");var archiveHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(round.Session.FilePath));long rowId;string originalBody;
   using(var catalog=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False"))
   {
    catalog.Open();using var read=catalog.CreateCommand();read.CommandText="SELECT rowid,body FROM wrong_details WHERE session_id=$session";read.Parameters.AddWithValue("$session",round.Session.SessionId);using var reader=read.ExecuteReader();Assert.True(reader.Read());rowId=reader.GetInt64(0);var node=JsonNode.Parse(reader.GetString(1))!.AsObject();reader.Close();node.Remove("SubmittedAnswer");node.Remove("submittedAnswer");node.Remove("SessionTitle");node.Remove("sessionTitle");node.Remove("ItemIndex");node.Remove("itemIndex");node.Remove("Assets");node.Remove("assets");node["futureExtension"]=new JsonObject{{"preserve","yes"},{"numbers",new JsonArray(1,2,3)}};originalBody=node.ToJsonString();using var update=catalog.CreateCommand();update.CommandText="UPDATE wrong_details SET body=$body WHERE rowid=$id";update.Parameters.AddWithValue("$body",originalBody);update.Parameters.AddWithValue("$id",rowId);Assert.Equal(1,update.ExecuteNonQuery());
   }
   var repaired=(await app.Records.ListWrongAsync(new(100))).Data!.Items.Single();Assert.Equal(round.Session.SessionId,repaired.SessionId);Assert.Equal(round.Index,repaired.ItemIndex);Assert.Equal(round.Session.Title,repaired.SessionTitle);Assert.Equal(["A"],repaired.SubmittedAnswer!.OptionIds);Assert.NotNull(repaired.Assets);Assert.Equal(archiveHash,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(round.Session.FilePath)));
   using(var catalog=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False")){catalog.Open();using var read=catalog.CreateCommand();read.CommandText="SELECT body FROM wrong_details WHERE rowid=$id";read.Parameters.AddWithValue("$id",rowId);var body=(string)read.ExecuteScalar()!;var node=JsonNode.Parse(body)!;Assert.Equal("yes",node["futureExtension"]!["preserve"]!.GetValue<string>());Assert.Equal(new JsonArray(1,2,3).ToJsonString(),node["futureExtension"]!["numbers"]!.ToJsonString());Assert.NotEqual(originalBody,body);}

   using(var catalog=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False"))
   {
    catalog.Open();using var read=catalog.CreateCommand();read.CommandText="SELECT rowid,body FROM wrong_details WHERE session_id=$session";read.Parameters.AddWithValue("$session",round.Session.SessionId);using var reader=read.ExecuteReader();Assert.True(reader.Read());rowId=reader.GetInt64(0);var node=JsonNode.Parse(reader.GetString(1))!.AsObject();reader.Close();node.Remove("SubmittedAnswer");node.Remove("submittedAnswer");node["ItemIndex"]=round.Index+100;var conflictingBody=node.ToJsonString();using var update=catalog.CreateCommand();update.CommandText="UPDATE wrong_details SET body=$body,session_id=$mismatch WHERE rowid=$id";update.Parameters.AddWithValue("$body",conflictingBody);update.Parameters.AddWithValue("$mismatch",Guid.NewGuid().ToString("D"));update.Parameters.AddWithValue("$id",rowId);update.ExecuteNonQuery();var beforeArchive=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(round.Session.FilePath));Assert.Null((await app.Records.ListWrongAsync(new(100))).Data!.Items.Single().SubmittedAnswer);using var unchanged=catalog.CreateCommand();unchanged.CommandText="SELECT body FROM wrong_details WHERE rowid=$id";unchanged.Parameters.AddWithValue("$id",rowId);Assert.Equal(conflictingBody,(string)unchanged.ExecuteScalar()!);Assert.Equal(beforeArchive,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(round.Session.FilePath)));
   }
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task ReplacedSessionContentsCannotCrossBackfillOrAnswerAnotherRound()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var bank=await ImportSample(app);var first=await CreateWrongRound(app,bank,"A");var second=await CreateWrongRound(app,bank,"C");var firstRowId=0L;string originalDetail;
   using(var catalog=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False"))
   {
    catalog.Open();using var read=catalog.CreateCommand();read.CommandText="SELECT rowid,body FROM wrong_details WHERE session_id=$session";read.Parameters.AddWithValue("$session",first.Session.SessionId);using var reader=read.ExecuteReader();Assert.True(reader.Read());firstRowId=reader.GetInt64(0);var node=JsonNode.Parse(reader.GetString(1))!.AsObject();reader.Close();node.Remove("SubmittedAnswer");node.Remove("submittedAnswer");node["futureExtension"]=new JsonObject{{"token","keep"}};originalDetail=node.ToJsonString();using var update=catalog.CreateCommand();update.CommandText="UPDATE wrong_details SET body=$body WHERE rowid=$id";update.Parameters.AddWithValue("$body",originalDetail);update.Parameters.AddWithValue("$id",firstRowId);update.ExecuteNonQuery();
   }
   File.Copy(second.Session.FilePath,first.Session.FilePath,true);var firstArchiveHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(first.Session.FilePath));var secondArchiveHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(second.Session.FilePath));
   var openFirst=await app.Practice.OpenAsync(first.Session.SessionId);Assert.False(openFirst.IsSuccess);Assert.Equal("DATA_CORRUPT",openFirst.Error!.Code);var itemFirst=await app.Practice.GetItemAsync(first.Session.SessionId,first.Index);Assert.False(itemFirst.IsSuccess);Assert.Equal("DATA_CORRUPT",itemFirst.Error!.Code);var addFirst=await app.Records.AddWrongAsync(first.Session.SessionId);Assert.False(addFirst.IsSuccess);Assert.Equal("DATA_CORRUPT",addFirst.Error!.Code);var favoriteFirst=await app.Records.SetFavoriteAsync(QuestionId,true,new(FavoriteSourceKind.Session,first.Session.SessionId));Assert.False(favoriteFirst.IsSuccess);Assert.Equal("NOT_FOUND",favoriteFirst.Error!.Code);Assert.Empty((await app.Records.ListFavoritesAsync(new(100))).Data!.Items);
   var replayOnWrongSession=await app.Practice.UpdateAsync(second.Submit with{SessionId=first.Session.SessionId});Assert.False(replayOnWrongSession.IsSuccess);Assert.Equal("DATA_CORRUPT",replayOnWrongSession.Error!.Code);Assert.Equal(["C"],(await app.Practice.GetItemAsync(second.Session.SessionId,second.Index)).Data!.Draft!.OptionIds);
   var wrong=(await app.Records.ListWrongAsync(new(100))).Data!.Items;Assert.Equal(2,wrong.Count);Assert.Null(wrong.Single(x=>x.SessionId==first.Session.SessionId).SubmittedAnswer);Assert.Equal(["C"],wrong.Single(x=>x.SessionId==second.Session.SessionId).SubmittedAnswer!.OptionIds);
   using(var catalog=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False")){catalog.Open();using var bodyRead=catalog.CreateCommand();bodyRead.CommandText="SELECT body FROM wrong_details WHERE rowid=$id";bodyRead.Parameters.AddWithValue("$id",firstRowId);var body=(string)bodyRead.ExecuteScalar()!;Assert.Equal(originalDetail,body);Assert.Equal("keep",JsonNode.Parse(body)!["futureExtension"]!["token"]!.GetValue<string>());}
   Assert.Equal(firstArchiveHash,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(first.Session.FilePath)));Assert.Equal(secondArchiveHash,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(second.Session.FilePath)));var openSecond=await app.Practice.OpenAsync(second.Session.SessionId);Assert.True(openSecond.IsSuccess,openSecond.Error?.Message);Assert.Equal(second.Session.SessionId,openSecond.Data!.Session.SessionId);
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task StandardArchiveNameMismatchIsCorruptAndExcludedFromStatistics()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var bank=await ImportSample(app);var firstRequest=new StartRequest(Guid.NewGuid().ToString("D"),bank,new(SelectionScope.All),[QuestionType.Single]);var secondRequest=new StartRequest(Guid.NewGuid().ToString("D"),bank,new(SelectionScope.All),[QuestionType.Single]);var first=(await app.Practice.StartAsync(firstRequest)).Data!;var second=(await app.Practice.StartAsync(secondRequest)).Data!;
   var submitted=await app.Practice.UpdateAsync(new(second.SessionId,Guid.NewGuid().ToString("D"),second.Version,0,PracticeAction.Submit,new(OptionIds:["A"])));Assert.True(submitted.IsSuccess,submitted.Error?.Message);Assert.False(submitted.Data!.Feedback!.IsCorrect);File.Copy(second.FilePath,first.FilePath,true);
   var firstHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(first.FilePath));var secondHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(second.FilePath));
   var listed=(await app.Practice.ListAsync(new(100))).Data!.Items;Assert.Equal(2,listed.Count);Assert.Contains(listed,x=>x.FilePath==first.FilePath&&x.State==SessionState.Corrupt);Assert.Contains(listed,x=>x.FilePath==second.FilePath&&x.SessionId==second.SessionId&&x.State==SessionState.InProgress);
   var stats=(await app.Records.GetStatsAsync(new())).Data!;Assert.Equal(new StatsDto(1,1,0,1,0,0),stats);
   var badOpen=await app.Practice.OpenAsync(first.SessionId);Assert.False(badOpen.IsSuccess);Assert.Equal("DATA_CORRUPT",badOpen.Error!.Code);var badItem=await app.Practice.GetItemAsync(first.SessionId,0);Assert.False(badItem.IsSuccess);Assert.Equal("DATA_CORRUPT",badItem.Error!.Code);var badPath=await app.Practice.GetItemAsync(first.FilePath,0);Assert.False(badPath.IsSuccess);Assert.Equal("DATA_CORRUPT",badPath.Error!.Code);
   var badUpdate=await app.Practice.UpdateAsync(new(first.SessionId,Guid.NewGuid().ToString("D"),submitted.Data.Session.Version,0,PracticeAction.Skip));Assert.False(badUpdate.IsSuccess);Assert.Equal("DATA_CORRUPT",badUpdate.Error!.Code);Assert.Equal(firstHash,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(first.FilePath)));Assert.Equal(secondHash,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(second.FilePath)));
   var replay=await app.Practice.StartAsync(secondRequest);Assert.True(replay.IsSuccess,replay.Error?.Message);Assert.Equal(second.SessionId,replay.Data!.SessionId);Assert.Equal(Path.GetFullPath(second.FilePath),Path.GetFullPath(replay.Data.FilePath));var goodOpen=await app.Practice.OpenAsync(second.SessionId);Assert.True(goodOpen.IsSuccess,goodOpen.Error?.Message);Assert.Equal(second.SessionId,goodOpen.Data!.Session.SessionId);Assert.Equal(["A"],(await app.Practice.GetItemAsync(second.SessionId,0)).Data!.Draft!.OptionIds);
   var goodUpdate=await app.Practice.UpdateAsync(new(second.SessionId,Guid.NewGuid().ToString("D"),submitted.Data.Session.Version,0,PracticeAction.Navigate,TargetIndex:0));Assert.True(goodUpdate.IsSuccess,goodUpdate.Error?.Message);Assert.Equal(0,goodUpdate.Data!.Session.CurrentIndex);
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task LegacyCreationReceiptCannotReturnArchiveWithAnotherSessionId()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var bank=await ImportSample(app);var operationId=Guid.NewGuid().ToString("D");var request=new StartRequest(operationId,bank,new(SelectionScope.All));var started=await app.Practice.StartAsync(request);Assert.True(started.IsSuccess,started.Error?.Message);var session=started.Data!;
   using(var archive=new SqliteConnection($"Data Source={session.FilePath};Pooling=False")){archive.Open();using var read=archive.CreateCommand();read.CommandText="SELECT body FROM meta WHERE id=1";var meta=JsonNode.Parse((string)read.ExecuteScalar()!)!.AsObject();meta.Remove("createOperationId");meta.Remove("CreateOperationId");meta.Remove("createRequestHash");meta.Remove("CreateRequestHash");using var update=archive.CreateCommand();update.CommandText="UPDATE meta SET body=$body WHERE id=1";update.Parameters.AddWithValue("$body",meta.ToJsonString());update.ExecuteNonQuery();}
   var archiveHash=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(session.FilePath));var mismatched=session with{SessionId=Guid.NewGuid().ToString("D")};var options=new System.Text.Json.JsonSerializerOptions();options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));var receiptBody=System.Text.Json.JsonSerializer.Serialize(mismatched,options);using(var catalog=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False")){catalog.Open();using var insert=catalog.CreateCommand();insert.CommandText="INSERT INTO receipts(id,body) VALUES($id,$body)";insert.Parameters.AddWithValue("$id","session:"+operationId);insert.Parameters.AddWithValue("$body",receiptBody);insert.ExecuteNonQuery();}
    var replay=await app.Practice.StartAsync(request);Assert.False(replay.IsSuccess);Assert.Equal("DATA_CORRUPT",replay.Error!.Code);Assert.Single(Directory.GetFiles(Path.Combine(root,"sessions"),"*.quizsession",SearchOption.AllDirectories));Assert.Equal(archiveHash,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(session.FilePath)));
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }
}
