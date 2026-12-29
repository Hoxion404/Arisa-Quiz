using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class FirstReleaseCatalogTests
{
 static string ProjectRoot=>Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..","..",".."));
 static string ImagePath=>Path.Combine(ProjectRoot,"tests","fixtures","synthetic","images","shape-replacement.png");
 static string NewOperation()=>Guid.NewGuid().ToString("D");
 static QuestionContent Content(QuestionType type)=>type switch
 {
  QuestionType.Single=>new(type,"Choose one",[new("A","one"),new("B","two")],new(OptionIds:["A"]),"single explanation"),
  QuestionType.Multiple=>new(type,"Choose both",[new("A","one"),new("B","two"),new("C","three")],new(OptionIds:["A","C"]),"multiple explanation"),
  QuestionType.Indefinite=>new(type,"Choose any",[new("A","one"),new("B","two"),new("C","three")],new(OptionIds:["B"]),"indefinite explanation"),
  QuestionType.Fill=>new(type,"{{first}} + {{second}}",[],new(Blanks:[new("first",["one"]),new("second",["two"])]),"fill explanation"),
  QuestionType.Short=>new(type,"Explain this",[],new(Reference:"Reference",Points:[new("p1","point one")]),"short explanation"),
  _=>throw new ArgumentOutOfRangeException(nameof(type))
 };

 static async Task<long> Revision(ICatalogEditor catalog)=>(await catalog.GetCatalogAsync()).Data!.Revision;

 [Fact]
 public async Task FirstReleaseCatalogSupportsGroupsNestedChaptersQuestionsAndRevisionGuards()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var catalog=Assert.IsType<FirstReleaseServices>(app.FirstRelease).Catalog;var initial=(await catalog.GetCatalogAsync()).Data!;Assert.Equal(0,initial.Revision);Assert.Empty(initial.Groups);Assert.Empty(initial.Tree.Banks);
   var groupWrite=new CatalogWrite(NewOperation(),initial.Revision);var createGroup=new SaveContainerCommand(groupWrite,CatalogKind.Group,null,"  第一组  ");var groupResult=await catalog.SaveContainerAsync(createGroup);Assert.True(groupResult.IsSuccess,groupResult.Error?.Message);var groupId=groupResult.Data!.Affected.Single().Id;Assert.Equal(initial.Revision+1,groupResult.Data.Revision);
   var replay=await catalog.SaveContainerAsync(createGroup);Assert.True(replay.IsSuccess);Assert.Equal(groupResult.Data.Revision,replay.Data!.Revision);Assert.Equal(groupResult.Data.Affected, replay.Data.Affected);var operationConflict=await catalog.SaveContainerAsync(createGroup with{Title="另一组"});Assert.Equal("OPERATION_CONFLICT",operationConflict.Error!.Code);
   var retryWrite=new CatalogWrite(NewOperation(),groupResult.Data.Revision);var duplicate=await catalog.SaveContainerAsync(new(retryWrite,CatalogKind.Group,null,"第一组"));Assert.Equal("VALIDATION_FAILED",duplicate.Error!.Code);var recoveredSameOperation=await catalog.SaveContainerAsync(new(retryWrite,CatalogKind.Group,null,"第二组"));Assert.True(recoveredSameOperation.IsSuccess,recoveredSameOperation.Error?.Message);
   var staleGroup=await catalog.SaveContainerAsync(new(new(NewOperation(),0),CatalogKind.Group,null,"过期组"));Assert.Equal("STALE_VERSION",staleGroup.Error!.Code);
   var revision=await Revision(catalog);var groupedBankWrite=new CatalogWrite(NewOperation(),revision);var groupedBank=await catalog.SaveContainerAsync(new(groupedBankWrite,CatalogKind.Bank,null,"分组题库",new(CatalogKind.Group,groupId)));Assert.True(groupedBank.IsSuccess,groupedBank.Error?.Message);var bankId=groupedBank.Data!.Affected.Single().Id;revision=groupedBank.Data.Revision;
   var rootBank=await catalog.SaveContainerAsync(new(new(NewOperation(),revision),CatalogKind.Bank,null,"根题库"));Assert.True(rootBank.IsSuccess,rootBank.Error?.Message);var rootBankId=rootBank.Data!.Affected.Single().Id;revision=rootBank.Data.Revision;
   var moveToGroup=new MoveNodesCommand(new(NewOperation(),revision),[new(CatalogKind.Bank,rootBankId)],new(CatalogKind.Group,groupId),new());var moved=await catalog.MoveNodesAsync(moveToGroup);Assert.True(moved.IsSuccess,moved.Error?.Message);Assert.Equal(revision+1,moved.Data!.Revision);var moveReplay=await catalog.MoveNodesAsync(moveToGroup);Assert.True(moveReplay.IsSuccess,moveReplay.Error?.Message);Assert.Equal(moved.Data.Revision,moveReplay.Data!.Revision);Assert.Equal("OPERATION_CONFLICT",(await catalog.MoveNodesAsync(moveToGroup with{Destination=null})).Error!.Code);revision=moved.Data.Revision;
   var unsupported=await catalog.MoveNodesAsync(moveToGroup with{Write=new(NewOperation(),revision),Destination=new(CatalogKind.Chapter,Guid.NewGuid().ToString("D"))});Assert.Equal("VALIDATION_FAILED",unsupported.Error!.Code);var badPlacement=await catalog.MoveNodesAsync(moveToGroup with{Write=new(NewOperation(),revision),Placement=new(PlacementSide.Before,rootBankId)});Assert.Equal("VALIDATION_FAILED",badPlacement.Error!.Code);Assert.Equal(revision,await Revision(catalog));
   var moveBack=await catalog.MoveNodesAsync(new(new(NewOperation(),revision),[new(CatalogKind.Bank,rootBankId)],null,new()));Assert.True(moveBack.IsSuccess,moveBack.Error?.Message);revision=moveBack.Data!.Revision;
   var groupRename=await catalog.SaveContainerAsync(new(new(NewOperation(),revision),CatalogKind.Group,groupId," 改名组 "));Assert.True(groupRename.IsSuccess,groupRename.Error?.Message);revision=groupRename.Data!.Revision;
   var tree=(await catalog.GetCatalogAsync()).Data!;Assert.Equal("改名组",tree.Groups.Single(x=>x.Id==groupId).Title);Assert.Equal("改名组",tree.Tree.Banks.Single(x=>x.Id==bankId).GroupTitle);Assert.Null(tree.Tree.Banks.Single(x=>x.Id==rootBankId).GroupTitle);
   var bankRename=await catalog.SaveContainerAsync(new(new(NewOperation(),revision),CatalogKind.Bank,bankId,"重命名题库"));Assert.True(bankRename.IsSuccess,bankRename.Error?.Message);revision=bankRename.Data!.Revision;
   var chapterCreate=await catalog.SaveContainerAsync(new(new(NewOperation(),revision),CatalogKind.Chapter,null,"上级章",new(CatalogKind.Bank,bankId)));Assert.True(chapterCreate.IsSuccess,chapterCreate.Error?.Message);var parentChapter=chapterCreate.Data!.Affected.Single().Id;revision=chapterCreate.Data.Revision;
   var nestedCreate=await catalog.SaveContainerAsync(new(new(NewOperation(),revision),CatalogKind.Chapter,null,"嵌套章",new(CatalogKind.Chapter,parentChapter)));Assert.True(nestedCreate.IsSuccess,nestedCreate.Error?.Message);var childChapter=nestedCreate.Data!.Affected.Single().Id;revision=nestedCreate.Data.Revision;
   var chapterRename=await catalog.SaveContainerAsync(new(new(NewOperation(),revision),CatalogKind.Chapter,parentChapter,"改名章"));Assert.True(chapterRename.IsSuccess,chapterRename.Error?.Message);revision=chapterRename.Data!.Revision;

   foreach(var type in Enum.GetValues<QuestionType>())
   {
    var rootCreated=await catalog.CreateQuestionAsync(new(new(NewOperation(),revision),bankId,null,Content(type)));Assert.True(rootCreated.IsSuccess,$"root {type}: {rootCreated.Error?.Message}");revision=rootCreated.Data!.CatalogRevision;
    var chapterCreated=await catalog.CreateQuestionAsync(new(new(NewOperation(),revision),bankId,childChapter,Content(type)));Assert.True(chapterCreated.IsSuccess,$"chapter {type}: {chapterCreated.Error?.Message}");revision=chapterCreated.Data!.CatalogRevision;
   }
   var rootPage=await app.Library.ListQuestionsAsync(new QuestionFilter(bankId){RootOnly=true},new(100));Assert.True(rootPage.IsSuccess,rootPage.Error?.Message);Assert.Equal(5,rootPage.Data!.Items.Count);Assert.Equal(Enum.GetValues<QuestionType>(),rootPage.Data.Items.Select(x=>x.Type));
   var chapterPage=await app.Library.ListQuestionsAsync(new(bankId,[childChapter]),new(100));Assert.True(chapterPage.IsSuccess,chapterPage.Error?.Message);Assert.Equal(5,chapterPage.Data!.Items.Count);Assert.All(chapterPage.Data.Items,x=>Assert.Equal(childChapter,x.ChapterId));
   var invalidFilter=await app.Library.ListQuestionsAsync(new QuestionFilter(bankId,[childChapter]){RootOnly=true},new(100));Assert.Equal("VALIDATION_FAILED",invalidFilter.Error!.Code);

   var imageBytes=File.ReadAllBytes(ImagePath);var image=new AssetDto(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(imageBytes)),"image/png",Convert.ToBase64String(imageBytes));var withImage=Content(QuestionType.Single) with{StemMedia=[new(image.Id,"图示")]};var imageCreated=await catalog.CreateQuestionAsync(new(new(NewOperation(),revision),bankId,null,withImage,[image]));Assert.True(imageCreated.IsSuccess,imageCreated.Error?.Message);revision=imageCreated.Data!.CatalogRevision;
   var editor=(await catalog.GetQuestionAsync(imageCreated.Data.Question.Id)).Data!;Assert.Equal(revision,editor.CatalogRevision);Assert.Equal(image,Assert.Single(editor.Assets));var changed=editor.Question with{Stem="编辑后的题干"};var saved=await app.Library.SaveNodeAsync(new(bankId,changed,editor.Question.RevisionId,editor.Assets){ExpectedCatalogRevision=editor.CatalogRevision});Assert.True(saved.IsSuccess,saved.Error?.Message);Assert.NotEqual(editor.Question.RevisionId,saved.Data!.RevisionId);
   var afterEdit=(await catalog.GetQuestionAsync(editor.Question.Id)).Data!;Assert.Equal(editor.CatalogRevision,afterEdit.CatalogRevision);Assert.Equal(image,Assert.Single(afterEdit.Assets));var noOp=await app.Library.SaveNodeAsync(new(bankId,afterEdit.Question,afterEdit.Question.RevisionId,afterEdit.Assets){ExpectedCatalogRevision=afterEdit.CatalogRevision});Assert.True(noOp.IsSuccess,noOp.Error?.Message);Assert.Equal(afterEdit.Question.RevisionId,noOp.Data!.RevisionId);
   var staleQuestion=await app.Library.SaveNodeAsync(new(bankId,afterEdit.Question with{Stem="stale"},editor.Question.RevisionId,afterEdit.Assets){ExpectedCatalogRevision=afterEdit.CatalogRevision});Assert.Equal("STALE_VERSION",staleQuestion.Error!.Code);
   var currentRoot=(await app.Library.ListQuestionsAsync(new QuestionFilter(bankId){RootOnly=true},new(100))).Data!.Items;var legacyOrder=currentRoot.Max(x=>x.Order)+1;var legacyQuestion=new QuestionDto(Guid.NewGuid().ToString("D"),Guid.NewGuid().ToString("D"),null,legacyOrder,QuestionType.Single,"M1 新题",[new("A","a"),new("B","b")],new(OptionIds:["A"]),"explanation");var beforeLegacy=await Revision(catalog);var legacySave=await app.Library.SaveNodeAsync(new(bankId,legacyQuestion));Assert.True(legacySave.IsSuccess,legacySave.Error?.Message);Assert.Equal(beforeLegacy+1,await Revision(catalog));
   var staleCatalog=await app.Library.SaveNodeAsync(new(bankId,afterEdit.Question,afterEdit.Question.RevisionId,afterEdit.Assets){ExpectedCatalogRevision=afterEdit.CatalogRevision});Assert.Equal("STALE_VERSION",staleCatalog.Error!.Code);
   var final=(await catalog.GetCatalogAsync()).Data!;Assert.Contains(final.Tree.Chapters,x=>x.Id==parentChapter&&x.Title=="改名章");Assert.Contains(final.Tree.Chapters,x=>x.Id==childChapter&&x.ParentId==parentChapter);Assert.Contains(final.Tree.Banks,x=>x.Id==bankId&&x.Title=="重命名题库");
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task FailedCatalogTransactionLeavesNoStructureRevisionOrOperationReceipt()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var catalog=app.FirstRelease!.Catalog;var write=new CatalogWrite(NewOperation(),0);var command=new SaveContainerCommand(write,CatalogKind.Group,null,"atomic group");using(var db=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False")){db.Open();using var trigger=db.CreateCommand();trigger.CommandText="CREATE TRIGGER fail_catalog_operation BEFORE INSERT ON catalog_operations BEGIN SELECT RAISE(ABORT,'synthetic catalog failure'); END";trigger.ExecuteNonQuery();}
   var failed=await catalog.SaveContainerAsync(command);Assert.False(failed.IsSuccess);Assert.Equal("SAVE_FAILED",failed.Error!.Code);var afterFailure=(await catalog.GetCatalogAsync()).Data!;Assert.Equal(0,afterFailure.Revision);Assert.Empty(afterFailure.Groups);
   using(var db=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False")){db.Open();using var drop=db.CreateCommand();drop.CommandText="DROP TRIGGER fail_catalog_operation";drop.ExecuteNonQuery();}
   var retry=await catalog.SaveContainerAsync(command);Assert.True(retry.IsSuccess,retry.Error?.Message);Assert.Equal(1,retry.Data!.Revision);Assert.Single((await catalog.GetCatalogAsync()).Data!.Groups);
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task NativeImportsReuseGroupAndAdvanceCatalogRevisionOnlyForNewBanks()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var catalog=app.FirstRelease!.Catalog;string WriteBank(string id,string title){var path=Path.Combine(root,id+".quizbank.json");var document=new JsonObject{{"format","local-quiz-bank"},{"schemaVersion",1},{"bank",new JsonObject{{"id",id},{"title",title},{"groupTitle","  Shared Group  "}}},{"chapters",new JsonArray()},{"questions",new JsonArray()},{"assets",new JsonArray()}};File.WriteAllText(path,document.ToJsonString());return path;}
   async Task<ImportReceipt> Import(string path){var stage=await app.Import.StageAsync([new(path)],new());Assert.True(stage.IsSuccess,stage.Error?.Message);var committed=await app.Import.CommitAsync(stage.Data!.StageId,stage.Data.Revision,new(ImportMode.Create));Assert.True(committed.IsSuccess,committed.Error?.Message);return committed.Data!;}
   var firstPath=WriteBank(Guid.NewGuid().ToString("D"),"First");var first=await Import(firstPath);Assert.False(first.AlreadyCommitted);var firstView=(await catalog.GetCatalogAsync()).Data!;Assert.Equal(1,firstView.Revision);Assert.Single(firstView.Groups);Assert.Equal("Shared Group",firstView.Groups[0].Title);
   var secondPath=WriteBank(Guid.NewGuid().ToString("D"),"Second");var second=await Import(secondPath);Assert.False(second.AlreadyCommitted);var secondView=(await catalog.GetCatalogAsync()).Data!;Assert.Equal(2,secondView.Revision);Assert.Single(secondView.Groups);Assert.Equal(2,secondView.Tree.Banks.Count);Assert.All(secondView.Tree.Banks,x=>Assert.Equal("Shared Group",x.GroupTitle));
   var repeat=await Import(secondPath);Assert.True(repeat.AlreadyCommitted);Assert.Equal(2,await Revision(catalog));Assert.Empty(Directory.GetFiles(Path.Combine(root,"staging")));
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task V2UpgradePreservesNormalizedGroupsSharedRevisionsAndCrossKindIds()
 {
  static JsonNode? Property(JsonNode? node,string name)=>node is JsonObject obj?obj.FirstOrDefault(x=>string.Equals(x.Key,name,StringComparison.OrdinalIgnoreCase)).Value:null;
  static void SetProperty(JsonObject node,string name,string value){var key=node.FirstOrDefault(x=>string.Equals(x.Key,name,StringComparison.OrdinalIgnoreCase)).Key;node[key??name]=JsonValue.Create(value);}
  static string NativeJson(string body){var options=new System.Text.Json.JsonSerializerOptions{PropertyNameCaseInsensitive=true};options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));var document=System.Text.Json.JsonSerializer.Deserialize<BankDocument>(body,options)!;var native=new System.Text.Json.JsonSerializerOptions{PropertyNamingPolicy=System.Text.Json.JsonNamingPolicy.CamelCase,WriteIndented=true};native.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));return System.Text.Json.JsonSerializer.Serialize(document,native);}
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var catalog=app.FirstRelease!.Catalog;var group=(await catalog.SaveContainerAsync(new(new(NewOperation(),0),CatalogKind.Group,null,"Café"))).Data!;var groupId=group.Affected.Single().Id;
   var bankA=(await catalog.SaveContainerAsync(new(new(NewOperation(),group.Revision),CatalogKind.Bank,null,"legacy A",new(CatalogKind.Group,groupId)))).Data!;var bankAId=bankA.Affected.Single().Id;
   var chapter=(await catalog.SaveContainerAsync(new(new(NewOperation(),bankA.Revision),CatalogKind.Chapter,null,"chapter",new(CatalogKind.Bank,bankAId)))).Data!;var chapterId=chapter.Affected.Single().Id;
   var questionA=(await catalog.CreateQuestionAsync(new(new(NewOperation(),chapter.Revision),bankAId,chapterId,Content(QuestionType.Single) with{Stem="legacy question A"}))).Data!;
   var bankB=(await catalog.SaveContainerAsync(new(new(NewOperation(),questionA.CatalogRevision),CatalogKind.Bank,null,"legacy B"))).Data!;var bankBId=bankB.Affected.Single().Id;
   var questionB=(await catalog.CreateQuestionAsync(new(new(NewOperation(),bankB.Revision),bankBId,null,Content(QuestionType.Single) with{Stem="legacy question B"}))).Data!;
   app.Dispose();app=null;

   var path=Path.Combine(root,"catalog.sqlite");string firstBody,secondBody;var reimportPath=Path.Combine(root,"legacy-bank.quizbank.json");
   using(var db=new SqliteConnection($"Data Source={path};Pooling=False"))
   {
    db.Open();
    using var read=db.CreateCommand();read.CommandText="SELECT body FROM banks WHERE id=$id";read.Parameters.AddWithValue("$id",bankAId);var first=JsonNode.Parse((string)read.ExecuteScalar()!)!.AsObject();
    SetProperty(Property(first,"bank")!.AsObject(),"groupTitle","  Cafe\u0301  ");SetProperty(Property(first,"questions")!.AsArray().Single()!.AsObject(),"id",chapterId);firstBody=first.ToJsonString();File.WriteAllText(reimportPath,NativeJson(firstBody));
    read.CommandText="SELECT body FROM banks WHERE id=$id";read.Parameters.Clear();read.Parameters.AddWithValue("$id",bankBId);var second=JsonNode.Parse((string)read.ExecuteScalar()!)!.AsObject();SetProperty(Property(second,"questions")!.AsArray().Single()!.AsObject(),"revisionId",questionA.Question.RevisionId);secondBody=second.ToJsonString();
    using var update=db.CreateCommand();update.CommandText="UPDATE banks SET body=$body WHERE id=$id";update.Parameters.AddWithValue("$body",firstBody);update.Parameters.AddWithValue("$id",bankAId);Assert.Equal(1,update.ExecuteNonQuery());update.Parameters.Clear();update.Parameters.AddWithValue("$body",secondBody);update.Parameters.AddWithValue("$id",bankBId);Assert.Equal(1,update.ExecuteNonQuery());
    using var downgrade=db.CreateCommand();downgrade.CommandText="DROP TABLE bank_placements;DROP TABLE catalog_operations;DROP TABLE catalog_meta;DROP TABLE catalog_identities;DROP TABLE catalog_groups;PRAGMA user_version=2";downgrade.ExecuteNonQuery();
   }
   app=QuizApplication.Open(root);catalog=app.FirstRelease!.Catalog;var migrated=(await catalog.GetCatalogAsync()).Data!;Assert.Equal(0,migrated.Revision);Assert.Single(migrated.Groups);Assert.Equal("Café",migrated.Groups[0].Title);Assert.Equal(bankAId,migrated.Tree.Banks.Single(x=>x.Title=="legacy A").Id);Assert.Equal(bankBId,migrated.Tree.Banks.Single(x=>x.Title=="legacy B").Id);
   var backup=Assert.Single(Directory.GetFiles(root,"catalog.sqlite.v2-*.bak"));using(var backupDb=new SqliteConnection($"Data Source={backup};Mode=ReadOnly;Pooling=False")){backupDb.Open();using var version=backupDb.CreateCommand();version.CommandText="PRAGMA user_version";Assert.Equal(2,Convert.ToInt32(version.ExecuteScalar()));using var readBackup=backupDb.CreateCommand();readBackup.CommandText="SELECT body FROM banks WHERE id=$id";readBackup.Parameters.AddWithValue("$id",bankAId);Assert.Equal(firstBody,(string)readBackup.ExecuteScalar()!);readBackup.Parameters.Clear();readBackup.Parameters.AddWithValue("$id",bankBId);Assert.Equal(secondBody,(string)readBackup.ExecuteScalar()!);}
   var migratedA=JsonNode.Parse(ReadBankBody(bankAId))!;var migratedB=JsonNode.Parse(ReadBankBody(bankBId))!;Assert.Equal("  Cafe\u0301  ",Property(Property(migratedA,"bank"),"groupTitle")!.GetValue<string>());Assert.Equal(chapterId,Property(Property(migratedA,"questions")!.AsArray().Single(),"id")!.GetValue<string>());Assert.Equal(questionA.Question.RevisionId,Property(Property(migratedA,"questions")!.AsArray().Single(),"revisionId")!.GetValue<string>());Assert.Equal(questionB.Question.Id,Property(Property(migratedB,"questions")!.AsArray().Single(),"id")!.GetValue<string>());Assert.Equal(questionA.Question.RevisionId,Property(Property(migratedB,"questions")!.AsArray().Single(),"revisionId")!.GetValue<string>());Assert.Equal(chapterId,Property(Property(migratedA,"chapters")!.AsArray().Single(),"id")!.GetValue<string>());Assert.Equal(0,Property(Property(migratedA,"chapters")!.AsArray().Single(),"order")!.GetValue<int>());
   using(var db=new SqliteConnection($"Data Source={path};Pooling=False")){db.Open();using var identities=db.CreateCommand();identities.CommandText="SELECT kind FROM catalog_identities WHERE id=$id ORDER BY kind";identities.Parameters.AddWithValue("$id",chapterId);using var reader=identities.ExecuteReader();var kinds=new List<string>();while(reader.Read())kinds.Add(reader.GetString(0));Assert.Equal(["Chapter","Question"],kinds);reader.Close();identities.CommandText="SELECT COUNT(*) FROM catalog_identities WHERE kind='Revision'";identities.Parameters.Clear();Assert.Equal(0,Convert.ToInt32(identities.ExecuteScalar()));}
   var stage=await app.Import.StageAsync([new(reimportPath)],new());Assert.True(stage.IsSuccess,stage.Error?.Message);var duplicate=await app.Import.CommitAsync(stage.Data!.StageId,stage.Data.Revision,new(ImportMode.Create));Assert.True(duplicate.IsSuccess,duplicate.Error?.Message);Assert.True(duplicate.Data!.AlreadyCommitted);Assert.Equal(0,(await catalog.GetCatalogAsync()).Data!.Revision);Assert.Single((await catalog.GetCatalogAsync()).Data!.Groups);Assert.Equal(firstBody,ReadBankBody(bankAId));Assert.Empty(Directory.GetFiles(Path.Combine(root,"staging")));
   var changedNode=JsonNode.Parse(firstBody)!.AsObject();SetProperty(Property(changedNode,"bank")!.AsObject(),"groupTitle","Other");var changedPath=Path.Combine(root,"changed-group.quizbank.json");File.WriteAllText(changedPath,NativeJson(changedNode.ToJsonString()));var changedStage=await app.Import.StageAsync([new(changedPath)],new());Assert.True(changedStage.IsSuccess,changedStage.Error?.Message);var changed=await app.Import.CommitAsync(changedStage.Data!.StageId,changedStage.Data.Revision,new(ImportMode.Create));Assert.False(changed.IsSuccess);Assert.Equal("IMPORT_CONFLICT",changed.Error!.Code);Assert.Equal(0,(await catalog.GetCatalogAsync()).Data!.Revision);
   var cloneStage=await app.Import.StageAsync([new(reimportPath)],new());Assert.True(cloneStage.IsSuccess,cloneStage.Error?.Message);var clone=await app.Import.CommitAsync(cloneStage.Data!.StageId,cloneStage.Data.Revision,new(ImportMode.Clone));Assert.True(clone.IsSuccess,clone.Error?.Message);var cloneDocument=JsonNode.Parse(ReadBankBody(clone.Data!.BankId))!;var clonedQuestion=Property(cloneDocument,"questions")!.AsArray().Single()!;var clonedChapterId=Property(Property(cloneDocument,"chapters")!.AsArray().Single(),"id")!.GetValue<string>();Assert.NotEqual(chapterId,Property(clonedQuestion,"id")!.GetValue<string>());Assert.Equal(clonedChapterId,Property(clonedQuestion,"chapterId")!.GetValue<string>());Assert.Equal(1,(await catalog.GetCatalogAsync()).Data!.Revision);

   string ReadBankBody(string id){using var queryDb=new SqliteConnection($"Data Source={path};Pooling=False");queryDb.Open();using var query=queryDb.CreateCommand();query.CommandText="SELECT body FROM banks WHERE id=$id";query.Parameters.AddWithValue("$id",id);return (string)query.ExecuteScalar()!;}
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task V2UpgradeCreatesBackupAndStableGroupPlacementFromBankDocuments()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var catalog=app.FirstRelease!.Catalog;var group=(await catalog.SaveContainerAsync(new(new(NewOperation(),0),CatalogKind.Group,null,"  稳定组 "))).Data!;var bankResult=await catalog.SaveContainerAsync(new(new(NewOperation(),group.Revision),CatalogKind.Bank,null,"migration bank",new(CatalogKind.Group,group.Affected.Single().Id)));Assert.True(bankResult.IsSuccess,bankResult.Error?.Message);var bank=bankResult.Data!;var bankId=bank.Affected.Single().Id;app.Dispose();app=null;
   var path=Path.Combine(root,"catalog.sqlite");using(var db=new SqliteConnection($"Data Source={path};Pooling=False")){db.Open();using var change=db.CreateCommand();change.CommandText="DROP TABLE bank_placements;DROP TABLE catalog_operations;DROP TABLE catalog_meta;DROP TABLE catalog_identities;DROP TABLE catalog_groups;PRAGMA user_version=2";change.ExecuteNonQuery();}
   app=QuizApplication.Open(root);var upgraded=(await app.FirstRelease!.Catalog.GetCatalogAsync()).Data!;Assert.Equal(0,upgraded.Revision);Assert.Single(upgraded.Groups);Assert.Equal("稳定组",upgraded.Groups[0].Title);Assert.Equal("稳定组",upgraded.Tree.Banks.Single(x=>x.Id==bankId).GroupTitle);var backup=Assert.Single(Directory.GetFiles(root,"catalog.sqlite.v2-*.bak"));using(var db=new SqliteConnection($"Data Source={backup};Mode=ReadOnly;Pooling=False")){db.Open();using var version=db.CreateCommand();version.CommandText="PRAGMA user_version";Assert.Equal(2,Convert.ToInt32(version.ExecuteScalar()));}
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }

 [Fact]
 public async Task V2UpgradeRejectsDuplicateGlobalQuestionIdsAndRollsBackSourceCatalog()
 {
  var root=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var catalog=app.FirstRelease!.Catalog;var group=(await catalog.SaveContainerAsync(new(new(NewOperation(),0),CatalogKind.Group,null,"collision group"))).Data!;var bank1=(await catalog.SaveContainerAsync(new(new(NewOperation(),group.Revision),CatalogKind.Bank,null,"first",new(CatalogKind.Group,group.Affected.Single().Id)))).Data!;var bank1Id=bank1.Affected.Single().Id;var revision=bank1.Revision;var content=Content(QuestionType.Single);var question=(await catalog.CreateQuestionAsync(new(new(NewOperation(),revision),bank1Id,null,content))).Data!.Question;var revisionAfterQuestion=await Revision(catalog);var bank2=(await catalog.SaveContainerAsync(new(new(NewOperation(),revisionAfterQuestion),CatalogKind.Bank,null,"second"))).Data!;var bank2Id=bank2.Affected.Single().Id;app.Dispose();app=null;
   var path=Path.Combine(root,"catalog.sqlite");using(var db=new SqliteConnection($"Data Source={path};Pooling=False")){db.Open();using var copy=db.CreateCommand();copy.CommandText="SELECT body FROM banks WHERE id=$id";copy.Parameters.AddWithValue("$id",bank2Id);var second=JsonNode.Parse((string)copy.ExecuteScalar()!)!.AsObject();copy.CommandText="SELECT body FROM banks WHERE id=$id";copy.Parameters.Clear();copy.Parameters.AddWithValue("$id",bank1Id);var first=JsonNode.Parse((string)copy.ExecuteScalar()!)!.AsObject();var secondQuestions=second.First(x=>string.Equals(x.Key,"Questions",StringComparison.OrdinalIgnoreCase)).Value!.AsArray();var firstQuestions=first.First(x=>string.Equals(x.Key,"Questions",StringComparison.OrdinalIgnoreCase)).Value!.AsArray();secondQuestions.Add(firstQuestions[0]!.DeepClone());using var update=db.CreateCommand();update.CommandText="UPDATE banks SET body=$body WHERE id=$id";update.Parameters.AddWithValue("$body",second.ToJsonString());update.Parameters.AddWithValue("$id",bank2Id);Assert.Equal(1,update.ExecuteNonQuery());using var version=db.CreateCommand();version.CommandText="DROP TABLE bank_placements;DROP TABLE catalog_operations;DROP TABLE catalog_meta;DROP TABLE catalog_identities;DROP TABLE catalog_groups;PRAGMA user_version=2";version.ExecuteNonQuery();}
   var before=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));var error=Assert.Throws<InvalidDataException>(()=>{using var rejected=QuizApplication.Open(root);});Assert.Contains("全局身份",error.Message);Assert.Equal(before,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));using(var db=new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False")){db.Open();using var version=db.CreateCommand();version.CommandText="PRAGMA user_version";Assert.Equal(2,Convert.ToInt32(version.ExecuteScalar()));}Assert.Single(Directory.GetFiles(root,"catalog.sqlite.v2-*.bak"));
  }
  finally{app?.Dispose();if(Directory.Exists(root))Directory.Delete(root,true);}
 }
}
