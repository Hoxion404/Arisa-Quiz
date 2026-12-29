using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using QuizApp.Core;
using SkiaSharp;
using Xunit;

namespace QuizApp.Core.Tests;

public sealed class NativeBankAndImageTests
{
 static string ProjectRoot=>Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..","..",".."));
 static string Sample=>Path.Combine(ProjectRoot,"tests","fixtures","synthetic","b1.quizbank.json");
 static string NewRoot(){var path=Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(path);return path;}
 static void RemoveRoot(string path){var parent=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"QuizApp.Core.Tests"));var full=Path.GetFullPath(path);if(full.StartsWith(parent+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&Directory.Exists(full))Directory.Delete(full,true);}
 static JsonObject ReadFixture()=>JsonNode.Parse(File.ReadAllText(Sample,Encoding.UTF8))!.AsObject();
 static void WriteJson(string path,JsonNode node)=>File.WriteAllText(path,node.ToJsonString(new JsonSerializerOptions{WriteIndented=true}),new UTF8Encoding(false));
 static JsonNode Pascalize(JsonNode? node)
 {
  if(node is JsonObject obj){var result=new JsonObject();foreach(var pair in obj)result[char.ToUpperInvariant(pair.Key[0])+pair.Key[1..]]=Pascalize(pair.Value);return result;}
  if(node is JsonArray array)return new JsonArray(array.Select(Pascalize).ToArray());
  return node?.DeepClone()??null!;
 }
 static JsonNode? Property(JsonObject obj,string name)=>obj.FirstOrDefault(x=>string.Equals(x.Key,name,StringComparison.OrdinalIgnoreCase)).Value;
 static void ReplaceAsset(JsonObject document,string oldId,AssetDto asset)
 {
  var assets=(JsonArray)Property(document,"assets")!;var entry=assets.Select(x=>(JsonObject)x!).Single(x=>Property(x,"id")!.GetValue<string>()==oldId);entry[PropertyName(entry,"id")]=asset.Id;entry[PropertyName(entry,"mimeType")]=asset.MimeType;entry[PropertyName(entry,"dataBase64")]=asset.DataBase64;
  foreach(var qnode in (JsonArray)Property(document,"questions")!){var question=(JsonObject)qnode!;ReplaceRefs(Property(question,"stemMedia") as JsonArray,oldId,asset.Id);ReplaceRefs(Property(question,"explanationMedia") as JsonArray,oldId,asset.Id);foreach(var optionNode in (JsonArray)Property(question,"options")!){var option=(JsonObject)optionNode!;ReplaceRefs(Property(option,"media") as JsonArray,oldId,asset.Id);}}
 }
 static void ReplaceRefs(JsonArray? refs,string oldId,string newId){if(refs is null)return;foreach(var node in refs){var item=(JsonObject)node!;if(Property(item,"assetId")!.GetValue<string>()==oldId)item[PropertyName(item,"assetId")]=newId;}}
 static string PropertyName(JsonObject obj,string name)=>obj.First(x=>string.Equals(x.Key,name,StringComparison.OrdinalIgnoreCase)).Key;
 static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
 static AssetDto Asset(byte[] bytes,string mime)=>new(Hash(bytes),mime,Convert.ToBase64String(bytes));
 static BankDocument Document(ImportPreview preview)=>new("local-quiz-bank",1,preview.CandidateBank,preview.Chapters,preview.Questions.Select(x=>x.Question!).ToArray(),preview.Assets);
 static string SerializeNative(BankDocument document){var options=new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true};options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));return JsonSerializer.Serialize(document,options);}
 static async Task<string> Import(QuizServices app,string path){var staged=await app.Import.StageAsync([new(path)],new());Assert.True(staged.IsSuccess,staged.Error?.Message);Assert.True(staged.Data!.CanCommit,string.Join("; ",staged.Data.Issues.Select(x=>$"{x.Field}:{x.Message}")));var committed=await app.Import.CommitAsync(staged.Data.StageId,staged.Data.Revision,new(ImportMode.Create));Assert.True(committed.IsSuccess,committed.Error?.Message);return committed.Data!.BankId;}
 static long CatalogRevision(QuizServices app)=>app.FirstRelease!.Catalog.GetCatalogAsync().GetAwaiter().GetResult().Data!.Revision;
 static string BankBody(string root,string bankId){using var db=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Mode=ReadOnly;Pooling=False");db.Open();using var q=db.CreateCommand();q.CommandText="SELECT body FROM banks WHERE id=$id";q.Parameters.AddWithValue("$id",bankId);return (string)q.ExecuteScalar()!;}
 static void WriteBankBody(string root,string bankId,string body){using var db=new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False");db.Open();using var q=db.CreateCommand();q.CommandText="UPDATE banks SET body=$body WHERE id=$id";q.Parameters.AddWithValue("$id",bankId);q.Parameters.AddWithValue("$body",body);Assert.Equal(1,q.ExecuteNonQuery());}
 static byte[] MakeJpeg(SKColor color){using var bitmap=new SKBitmap(new SKImageInfo(2,2,SKColorType.Rgba8888,SKAlphaType.Premul));using(var canvas=new SKCanvas(bitmap))canvas.Clear(color);using var image=SKImage.FromBitmap(bitmap);using var encoded=image.Encode(SKEncodedImageFormat.Jpeg,90);return encoded.ToArray();}
 static uint PngCrc32(ReadOnlySpan<byte> bytes){uint crc=0xffffffff;foreach(var b in bytes){crc^=b;for(var i=0;i<8;i++)crc=(crc&1)!=0?(crc>>1)^0xedb88320:crc>>1;}return ~crc;}
 static byte[] WithPngDimensions(byte[] png,uint width,uint height){var result=png.ToArray();BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(16,4),width);BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(20,4),height);BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(29,4),PngCrc32(result.AsSpan(12,17)));return result;}
 static JsonArray AssetArray(JsonObject obj)=> (JsonArray)Property(obj,"assets")!;

 [Fact]
 public async Task NativeExportRoundTripsImagesAndKeepsStableContent()
 {
  var root=NewRoot();QuizServices? source=null;QuizServices? target=null;
  try
  {
   var sourceRoot=Path.Combine(root,"source");var targetRoot=Path.Combine(root,"target");source=QuizApplication.Open(sourceRoot);var staged=await source.Import.StageAsync([new(Sample)],new());Assert.True(staged.IsSuccess,staged.Error?.Message);Assert.True(staged.Data!.CanCommit);var committed=await source.Import.CommitAsync(staged.Data.StageId,staged.Data.Revision,new(ImportMode.Create));Assert.True(committed.IsSuccess,committed.Error?.Message);var bankId=committed.Data!.BankId;
   var exportPath=Path.Combine(root,"export","roundtrip.quizbank.json");var exported=await source.Export.ExportBankAsync(bankId,exportPath);Assert.True(exported.IsSuccess,exported.Error?.Message);var text=File.ReadAllText(exportPath,Encoding.UTF8);Assert.Contains("\"bank\"",text);Assert.DoesNotContain("\"Bank\"",text);Assert.Contains("\"assets\"",text);
   target=QuizApplication.Open(targetRoot);var imported=await target.Import.StageAsync([new(exportPath)],new());Assert.True(imported.IsSuccess,imported.Error?.Message);Assert.True(imported.Data!.CanCommit,string.Join("; ",imported.Data.Issues.Select(x=>x.Message)));Assert.Equal(SerializeNative(Document(staged.Data)),SerializeNative(Document(imported.Data)));var importedReceipt=await target.Import.CommitAsync(imported.Data.StageId,imported.Data.Revision,new(ImportMode.Create));Assert.True(importedReceipt.IsSuccess,importedReceipt.Error?.Message);Assert.Equal(bankId,importedReceipt.Data!.BankId);
   var listed=(await target.Library.ListQuestionsAsync(new(bankId),new(100))).Data!.Items;Assert.Equal(staged.Data.Questions.Select(x=>x.Question!.Id),listed.Select(x=>x.Id));Assert.Equal(staged.Data.Questions.Select(x=>x.Question!.RevisionId),listed.Select(x=>x.RevisionId));Assert.Equal(2,imported.Data.Assets.Count);Assert.All(imported.Data.Assets,x=>Assert.Equal(Hash(Convert.FromBase64String(x.DataBase64)),x.Id));Assert.Contains(imported.Data.Questions.SelectMany(x=>(x.Question!.StemMedia??[]).Concat(x.Question.ExplanationMedia??[])),x=>!string.IsNullOrWhiteSpace(x.Alt));
  }
  finally{target?.Dispose();source?.Dispose();RemoveRoot(root);}
 }

 [Fact]
 public async Task NativePreflightAcceptsLegacyPascalCaseAndRejectsCaseAmbiguity()
 {
  var root=NewRoot();QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var legacyPath=Path.Combine(root,"legacy-pascal.quizbank.json");var legacy=Pascalize(ReadFixture());WriteJson(legacyPath,legacy);var accepted=await app.Import.StageAsync([new(legacyPath)],new());Assert.True(accepted.IsSuccess,accepted.Error?.Message);Assert.True(accepted.Data!.CanCommit);
   var ambiguousPath=Path.Combine(root,"ambiguous.quizbank.json");legacy.AsObject().Add("bank",Property(legacy.AsObject(),"Bank")!.DeepClone());WriteJson(ambiguousPath,legacy);var rejected=await app.Import.StageAsync([new(ambiguousPath)],new());Assert.False(rejected.IsSuccess);Assert.Equal("VALIDATION_FAILED",rejected.Error!.Code);Assert.Equal("$.bank",rejected.Error.Field);
  }
  finally{app?.Dispose();RemoveRoot(root);}
 }

 [Fact]
 public async Task NoOpSavePreservesBankBodyAssetOrderAndReimportSemantics()
 {
  var root=NewRoot();QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var variant=ReadFixture();var assets=AssetArray(variant);var firstAsset=Property((JsonObject)assets[0]!,"id")!.GetValue<string>();var secondAsset=Property((JsonObject)assets[1]!,"id")!.GetValue<string>();var question=(JsonObject)((JsonArray)Property(variant,"questions")!)[0]!;question[PropertyName(question,"stemMedia")]=new JsonArray(new JsonObject{{"assetId",firstAsset},{"alt","first"}},new JsonObject{{"assetId",secondAsset},{"alt","second"}});var path=Path.Combine(root,"ordered.quizbank.json");WriteJson(path,variant);
   var bankId=await Import(app,path);var editor=(await app.FirstRelease!.Catalog.GetQuestionAsync(Property(question,"id")!.GetValue<string>())).Data!;var initialBody=BankBody(root,bankId);var initialRevision=CatalogRevision(app);var unusedImage=Asset(File.ReadAllBytes(Path.Combine(ProjectRoot,"tests","fixtures","synthetic","images","shape-replacement.png")),"image/png");var saved=await app.Library.SaveNodeAsync(new(bankId,editor.Question,editor.Question.RevisionId,editor.Assets.Append(unusedImage).ToArray()){ExpectedCatalogRevision=editor.CatalogRevision});Assert.True(saved.IsSuccess,saved.Error?.Message);Assert.Equal(editor.Question.RevisionId,saved.Data!.RevisionId);Assert.Equal(initialBody,BankBody(root,bankId));Assert.Equal(initialRevision,CatalogRevision(app));
   var reorderedAssets=JsonNode.Parse(File.ReadAllText(path,Encoding.UTF8))!.AsObject();var list=AssetArray(reorderedAssets);var reversed=list.Select(x=>x!.DeepClone()).Reverse().ToArray();list.Clear();foreach(var item in reversed)list.Add(item);var assetsPath=Path.Combine(root,"assets-reordered.quizbank.json");WriteJson(assetsPath,reorderedAssets);var assetRestage=await app.Import.StageAsync([new(assetsPath)],new());Assert.True(assetRestage.IsSuccess,assetRestage.Error?.Message);var assetRetry=await app.Import.CommitAsync(assetRestage.Data!.StageId,assetRestage.Data.Revision,new(ImportMode.Create));Assert.True(assetRetry.IsSuccess,assetRetry.Error?.Message);Assert.True(assetRetry.Data!.AlreadyCommitted);Assert.Equal(initialRevision,CatalogRevision(app));
   var reorderedRefs=JsonNode.Parse(File.ReadAllText(path,Encoding.UTF8))!.AsObject();var changedQuestion=(JsonObject)((JsonArray)Property(reorderedRefs,"questions")!)[0]!;var refs=(JsonArray)Property(changedQuestion,"stemMedia")!;var reversedRefs=refs.Select(x=>x!.DeepClone()).Reverse().ToArray();refs.Clear();foreach(var item in reversedRefs)refs.Add(item);var refsPath=Path.Combine(root,"references-reordered.quizbank.json");WriteJson(refsPath,reorderedRefs);var refStage=await app.Import.StageAsync([new(refsPath)],new());Assert.True(refStage.IsSuccess,refStage.Error?.Message);var refRetry=await app.Import.CommitAsync(refStage.Data!.StageId,refStage.Data.Revision,new(ImportMode.Create));Assert.False(refRetry.IsSuccess);Assert.Equal("IMPORT_CONFLICT",refRetry.Error!.Code);Assert.Equal(initialRevision,CatalogRevision(app));
  }
  finally{app?.Dispose();RemoveRoot(root);}
 }

 [Fact]
 public async Task ExportFailureKeepsLockedDestinationAndCleansTemporaryFileForRetry()
 {
  var root=NewRoot();QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(Path.Combine(root,"data"));var bankId=await Import(app,Sample);var directory=Path.Combine(root,"out");Directory.CreateDirectory(directory);var path=Path.Combine(directory,"locked.quizbank.json");var sentinel=Encoding.UTF8.GetBytes("preserve-existing-target");File.WriteAllBytes(path,sentinel);Result<string> failed;
   using(var held=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))failed=await app.Export.ExportBankAsync(bankId,path);
   Assert.False(failed.IsSuccess);Assert.Equal("SAVE_FAILED",failed.Error!.Code);Assert.Equal(path,failed.Error.Location);Assert.Equal("path",failed.Error.Field);Assert.Equal(sentinel,File.ReadAllBytes(path));Assert.Single(Directory.GetFiles(directory));
   var retry=await app.Export.ExportBankAsync(bankId,path);Assert.True(retry.IsSuccess,retry.Error?.Message);Assert.Equal(path,retry.Data);Assert.Single(Directory.GetFiles(directory));Assert.Contains("\"bank\"",File.ReadAllText(path,Encoding.UTF8));
  }
  finally{app?.Dispose();RemoveRoot(root);}
 }

 [Fact]
 public async Task NativeImportDecodesPngAndJpegAndRejectsFakeOrOversizedImages()
 {
  var root=NewRoot();QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(Path.Combine(root,"valid"));var valid=ReadFixture();var jpeg=Asset(MakeJpeg(SKColors.White),"image/jpeg");AssetArray(valid).Add(new JsonObject{{"id",jpeg.Id},{"mimeType",jpeg.MimeType},{"dataBase64",jpeg.DataBase64}});var validPath=Path.Combine(root,"valid-with-jpeg.quizbank.json");WriteJson(validPath,valid);var good=await app.Import.StageAsync([new(validPath)],new());Assert.True(good.IsSuccess,good.Error?.Message);Assert.True(good.Data!.CanCommit,string.Join("; ",good.Data.Issues.Select(x=>x.Message)));var committed=await app.Import.CommitAsync(good.Data.StageId,good.Data.Revision,new(ImportMode.Create));Assert.True(committed.IsSuccess,committed.Error?.Message);
   var firstQuestion=(await app.Library.ListQuestionsAsync(new(committed.Data!.BankId),new(100))).Data!.Items[0];var editor=(await app.FirstRelease!.Catalog.GetQuestionAsync(firstQuestion.Id)).Data!;var attachedPng=Asset(File.ReadAllBytes(Path.Combine(ProjectRoot,"tests","fixtures","synthetic","images","shape-replacement.png")),"image/png");var attachedJpeg=Asset(MakeJpeg(SKColors.Blue),"image/jpeg");var edited=editor.Question with{StemMedia=(editor.Question.StemMedia??[]).Append(new(attachedPng.Id,"new PNG")).ToArray(),ExplanationMedia=(editor.Question.ExplanationMedia??[]).Append(new(attachedJpeg.Id,"new JPEG")).ToArray()};var editResult=await app.Library.SaveNodeAsync(new(committed.Data.BankId,edited,editor.Question.RevisionId,editor.Assets.Concat([attachedPng,attachedJpeg]).ToArray()){ExpectedCatalogRevision=editor.CatalogRevision});Assert.True(editResult.IsSuccess,editResult.Error?.Message);
   var afterEdit=(await app.FirstRelease.Catalog.GetQuestionAsync(firstQuestion.Id)).Data!;var badJpeg=Asset(new byte[]{255,216,255},"image/jpeg");var invalidEdit=afterEdit.Question with{StemMedia=(afterEdit.Question.StemMedia??[]).Append(new(badJpeg.Id,"fake JPEG")).ToArray()};var bankBeforeInvalidEdit=BankBody(Path.Combine(root,"valid"),committed.Data.BankId);var invalidResult=await app.Library.SaveNodeAsync(new(committed.Data.BankId,invalidEdit,afterEdit.Question.RevisionId,afterEdit.Assets.Append(badJpeg).ToArray()){ExpectedCatalogRevision=afterEdit.CatalogRevision});Assert.False(invalidResult.IsSuccess);Assert.Equal("VALIDATION_FAILED",invalidResult.Error!.Code);Assert.Equal("assets",invalidResult.Error.Field);Assert.Equal(bankBeforeInvalidEdit,BankBody(Path.Combine(root,"valid"),committed.Data.BankId));
   var fakeRoot=Path.Combine(root,"fake");using(var fakeApp=QuizApplication.Open(fakeRoot)){var fake=ReadFixture();var fakeAsset=Asset(new byte[]{137,80,78,71,13,10,26,10},"image/png");var oldId=Property((JsonObject)AssetArray(fake)[0]!,"id")!.GetValue<string>();ReplaceAsset(fake,oldId,fakeAsset);var fakePath=Path.Combine(root,"fake.png.quizbank.json");WriteJson(fakePath,fake);var stage=await fakeApp.Import.StageAsync([new(fakePath)],new());Assert.True(stage.IsSuccess,stage.Error?.Message);Assert.False(stage.Data!.CanCommit);Assert.Contains(stage.Data.Issues,x=>x.Field=="assets"&&x.Message.Contains("解码",StringComparison.Ordinal));var blocked=await fakeApp.Import.CommitAsync(stage.Data.StageId,stage.Data.Revision,new(ImportMode.Create));Assert.False(blocked.IsSuccess);Assert.Equal("assets",blocked.Error!.Field);Assert.Empty((await fakeApp.Library.ListTreeAsync()).Data!.Banks);}
   using(var largeApp=QuizApplication.Open(Path.Combine(root,"large"))){var large=ReadFixture();var oldId=Property((JsonObject)AssetArray(large)[0]!,"id")!.GetValue<string>();var original=Convert.FromBase64String(Property((JsonObject)AssetArray(large)[0]!,"dataBase64")!.GetValue<string>());var oversized=Asset(WithPngDimensions(original,6000,6000),"image/png");ReplaceAsset(large,oldId,oversized);var largePath=Path.Combine(root,"oversized.png.quizbank.json");WriteJson(largePath,large);var stage=await largeApp.Import.StageAsync([new(largePath)],new());Assert.True(stage.IsSuccess,stage.Error?.Message);Assert.False(stage.Data!.CanCommit);Assert.Contains(stage.Data.Issues,x=>x.Field=="assets"&&x.Message.Contains("32 MP",StringComparison.Ordinal));}
  }
  finally{app?.Dispose();RemoveRoot(root);}
 }

 [Fact]
 public async Task ExistingLibraryAndArchiveImagesKeepLegacyReadValidation()
 {
  var root=NewRoot();QuizServices? app=null;
  try
  {
   app=QuizApplication.Open(root);var bankId=await Import(app,Sample);var session=(await app.Practice.StartAsync(new(Guid.NewGuid().ToString("D"),bankId,new(SelectionScope.All),[QuestionType.Single]))).Data!;var oldImage=Asset(new byte[]{137,80,78,71,13,10,26,10},"image/png");
   var bank=JsonNode.Parse(BankBody(root,bankId))!.AsObject();AssetArray(bank).Add(new JsonObject{{"Id",oldImage.Id},{"MimeType",oldImage.MimeType},{"DataBase64",oldImage.DataBase64}});WriteBankBody(root,bankId,bank.ToJsonString());var bankRead=await app.Library.ListQuestionsAsync(new(bankId),new(100));Assert.True(bankRead.IsSuccess,bankRead.Error?.Message);Assert.Equal(6,bankRead.Data!.Items.Count);
   using(var db=new SqliteConnection($"Data Source={session.FilePath};Pooling=False")){db.Open();using var q=db.CreateCommand();q.CommandText="SELECT body FROM items WHERE idx=0";var item=JsonNode.Parse((string)q.ExecuteScalar()!)!.AsObject();((JsonArray)Property(item,"Assets")!).Add(new JsonObject{{"Id",oldImage.Id},{"MimeType",oldImage.MimeType},{"DataBase64",oldImage.DataBase64}});q.CommandText="UPDATE items SET body=$body WHERE idx=0";q.Parameters.AddWithValue("$body",item.ToJsonString());Assert.Equal(1,q.ExecuteNonQuery());}
   var readArchive=await app.Practice.GetItemAsync(session.SessionId,0);Assert.True(readArchive.IsSuccess,readArchive.Error?.Message);var sessions=await app.Practice.ListAsync(new(100));Assert.True(sessions.IsSuccess);Assert.Contains(sessions.Data!.Items,x=>x.SessionId==session.SessionId&&x.State==SessionState.InProgress);
  }
  finally{app?.Dispose();RemoveRoot(root);}
 }
}
