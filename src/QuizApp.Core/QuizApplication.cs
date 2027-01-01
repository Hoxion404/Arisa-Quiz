using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;
using SkiaSharp;

namespace QuizApp.Core;

public static class QuizApplication
{
 public static QuizServices Open(string? dataRoot = null)
 {
  var root = Path.GetFullPath(dataRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalQuizApp"));
  Directory.CreateDirectory(root); Directory.CreateDirectory(Path.Combine(root,"staging")); Directory.CreateDirectory(Path.Combine(root,"sessions"));
  var service = new Services(root);
  return new QuizServices(service,service,service,service,service,service,root){FirstRelease=new FirstReleaseServices(service)};
 }
}

internal sealed partial class Services : ILibraryService,IImportService,IExportService,IPracticeService,IRecordService,ISettingsService,IDisposable,ICatalogEditor
{
  const int SupportedCatalogVersion = 4;
 internal static readonly JsonSerializerOptions Json = MakeJson();
 static readonly JsonSerializerOptions NativeBankJson = MakeNativeBankJson();
 static readonly JsonSerializerOptions ComparisonJson = MakeComparisonJson();
 readonly string catalog, stages, sessions;
 readonly Dictionary<string,ImportPreview> staged = new();
 readonly object gate = new();
 readonly FileStream writerLock;
 static string ConnectionString(string path,SqliteOpenMode mode,bool shared=false)=>new SqliteConnectionStringBuilder{DataSource=path,Mode=mode,Cache=shared?SqliteCacheMode.Shared:SqliteCacheMode.Default,Pooling=false}.ToString();
 public Services(string root){catalog=Path.Combine(root,"catalog.sqlite");stages=Path.Combine(root,"staging");sessions=Path.Combine(root,"sessions");writerLock=new FileStream(Path.Combine(root,".writer.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);try{using var c=OpenCatalog(validateTrashPayloads:true);}catch{writerLock.Dispose();throw;}}
 public void Dispose()=>writerLock.Dispose();
 static JsonSerializerOptions MakeJson(){var o=new JsonSerializerOptions{PropertyNameCaseInsensitive=true,WriteIndented=true};o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));return o;}
 static JsonSerializerOptions MakeNativeBankJson(){var o=new JsonSerializerOptions(Json){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};return o;}
 static JsonSerializerOptions MakeComparisonJson(){var o=MakeJson();o.DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull;return o;}
 static string S<T>(T x)=>JsonSerializer.Serialize(x,Json);
 static T D<T>(string x)=>JsonSerializer.Deserialize<T>(x,Json)!;
 static bool SameModel<T>(T a,T b)=>JsonSerializer.Serialize(a,ComparisonJson)==JsonSerializer.Serialize(b,ComparisonJson);
 static Result<T> E<T>(string c,string m,string? l=null,string? f=null)=>Result<T>.Fail(c,m,l,f);
 SqliteConnection OpenCatalog(bool validateTrashPayloads=false){
  var c=new SqliteConnection(ConnectionString(catalog,SqliteOpenMode.ReadWriteCreate,shared:true));
  try{
   c.Open();
   int version;using(var read=c.CreateCommand()){read.CommandText="PRAGMA user_version";version=Convert.ToInt32(read.ExecuteScalar());}
    if(version>SupportedCatalogVersion)throw new InvalidDataException($"数据目录版本 {version} 高于此程序支持的版本 {SupportedCatalogVersion}；已按只读保护拒绝打开。请使用较新版本程序。 ");
    using(var pragmas=c.CreateCommand()){pragmas.CommandText="PRAGMA foreign_keys=ON;PRAGMA synchronous=FULL";pragmas.ExecuteNonQuery();}
    if(version is 1 or 2 or 3)CreateCatalogBackup(c,version);
    if(version is 0 or 1 or 2 or 3)
    {
     using var tx=c.BeginTransaction();
     if(version is 0 or 1 or 2)
     {
      CreateCatalogTables(c,tx);
      if(version is 1 or 2)ValidateLegacyCatalogSchema(c,tx);
      if(version==1)BackfillWrongEntries(c,tx);
      InitializeCatalogV3(c,tx);
     }
     EnsureCatalogIdentityIndexSchema(c,tx);
     CreateCatalogV4Tables(c,tx);
      ValidateCatalogSchema(c,tx,true);
     SetCatalogVersion(c,tx,SupportedCatalogVersion);
     tx.Commit();
    }
     else ValidateCatalogSchema(c,null,validateTrashPayloads);
   return c;
  }catch{c.Dispose();throw;}
 }
 static void CreateCatalogTables(SqliteConnection c,SqliteTransaction? tx){using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="CREATE TABLE IF NOT EXISTS banks(id TEXT PRIMARY KEY,body TEXT NOT NULL);CREATE TABLE IF NOT EXISTS receipts(id TEXT PRIMARY KEY,body TEXT NOT NULL);CREATE TABLE IF NOT EXISTS favorites(question_id TEXT PRIMARY KEY,body TEXT NOT NULL);CREATE TABLE IF NOT EXISTS wrong_entries(question_id TEXT PRIMARY KEY,body TEXT NOT NULL);CREATE TABLE IF NOT EXISTS wrong_details(session_id TEXT NOT NULL,question_id TEXT NOT NULL,body TEXT NOT NULL,PRIMARY KEY(session_id,question_id));CREATE TABLE IF NOT EXISTS settings(id INTEGER PRIMARY KEY CHECK(id=1),body TEXT NOT NULL);";q.ExecuteNonQuery();}
  void CreateCatalogBackup(SqliteConnection source,int version){var backupPath=catalog+$".v{version}-"+DateTime.UtcNow.ToString("yyyyMMddHHmmssfff",System.Globalization.CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N")[..8]+".bak";BeforeCatalogBackupTestHook.Value?.Invoke(backupPath);using var backup=new SqliteConnection(ConnectionString(backupPath,SqliteOpenMode.ReadWriteCreate));backup.Open();source.BackupDatabase(backup);}
 static void SetCatalogVersion(SqliteConnection c,SqliteTransaction tx,int version){using var q=c.CreateCommand();q.Transaction=tx;q.CommandText=$"PRAGMA user_version={version}";q.ExecuteNonQuery();}
 static void BackfillWrongEntries(SqliteConnection c,SqliteTransaction tx){var oldDetails=new List<WrongDetailDto>();using(var read=c.CreateCommand()){read.Transaction=tx;read.CommandText="SELECT body FROM wrong_details";using var r=read.ExecuteReader();while(r.Read())try{oldDetails.Add(D<WrongDetailDto>(r.GetString(0)));}catch{/* Keep unreadable legacy rows without blocking migration. */}}foreach(var detail in oldDetails)if(detail.Snapshot is not null)using(var add=c.CreateCommand()){add.Transaction=tx;add.CommandText="INSERT OR IGNORE INTO wrong_entries(question_id,body) VALUES($id,$body)";add.Parameters.AddWithValue("$id",detail.QuestionId);add.Parameters.AddWithValue("$body",S(detail.Snapshot));add.ExecuteNonQuery();}}
  static void ValidateLegacyCatalogSchema(SqliteConnection c,SqliteTransaction? tx=null){var required=new (string Table,string[] Columns)[]{("banks",["id","body"]),("receipts",["id","body"]),("favorites",["question_id","body"]),("wrong_entries",["question_id","body"]),("wrong_details",["session_id","question_id","body"]),("settings",["id","body"])};var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT name FROM sqlite_master WHERE type='table'";using var r=q.ExecuteReader();while(r.Read())found.Add(r.GetString(0));}foreach(var item in required){if(!found.Contains(item.Table))throw new InvalidDataException($"目录库缺少必需数据表 {item.Table}，数据库版本保持不变。");var columns=new HashSet<string>(StringComparer.OrdinalIgnoreCase);using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText=$"PRAGMA table_info(\"{item.Table}\")";using var r=q.ExecuteReader();while(r.Read())columns.Add(r.GetString(1));}var missing=item.Columns.Where(x=>!columns.Contains(x)).ToArray();if(missing.Length>0)throw new InvalidDataException($"目录库表 {item.Table} 缺少必需列 {string.Join(", ",missing)}，数据库版本保持不变。");}}
 static bool U(string? s)=>Guid.TryParseExact(s,"D",out _);
 static IReadOnlyList<string> Blanks(string stem)=>System.Text.RegularExpressions.Regex.Matches(stem,"\\{\\{([^}]+)\\}\\}").Select(x=>x.Groups[1].Value).ToArray();
 static bool Magic(byte[] b,string mime)=>mime=="image/png"&&b.Length>=8&&b.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})||mime=="image/jpeg"&&b.Length>=3&&b[0]==255&&b[1]==216&&b[2]==255;
 static List<ImportIssue> Validate(BankDocument d,string source,IReadOnlySet<string>? decodeAssetIds=null,bool enforceQuestionLimit=true,bool allowUndefinedQuestionTypes=false){var a=new List<ImportIssue>();void Add(string c,string m,string? l=null,string? f=null)=>a.Add(new(Guid.NewGuid().ToString("N"),ErrorSeverity.Error,c,m,l??source,f));
  if(d.Format!="local-quiz-bank"||d.SchemaVersion!=1)Add("UNSUPPORTED_FORMAT","仅支持 local-quiz-bank schemaVersion 1");
  if(d.Bank is null||!U(d.Bank.Id)||string.IsNullOrWhiteSpace(d.Bank.Title))Add("VALIDATION_FAILED","题库 ID 或名称无效",source,"bank");
  if(d.Chapters is null||d.Questions is null||d.Assets is null){Add("VALIDATION_FAILED","缺少章节、题目或资源数组");return a;}
  if(d.Chapters.Any(x=>x is null)){Add("VALIDATION_FAILED","章节数组含空元素",source,"chapters");return a;}if(d.Questions.Any(x=>x is null)){Add("VALIDATION_FAILED","题目数组含空元素",source,"questions");return a;}if(d.Assets.Any(x=>x is null)){Add("VALIDATION_FAILED","资源数组含空元素",source,"assets");return a;}if(enforceQuestionLimit&&d.Questions.Count>20000)Add("VALIDATION_FAILED","单批最多 20,000 道题");if(d.Chapters.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=d.Chapters.Count)Add("VALIDATION_FAILED","章节 ID 重复");if(d.Questions.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=d.Questions.Count)Add("VALIDATION_FAILED","题目 ID 重复");if(d.Assets.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=d.Assets.Count)Add("VALIDATION_FAILED","资源 ID 重复");if(a.Count>0)return a;var chapters=d.Chapters.ToDictionary(x=>x.Id,x=>x);var assets=d.Assets.ToDictionary(x=>x.Id,x=>x);
  foreach(var c in d.Chapters){if(!U(c.Id)||string.IsNullOrWhiteSpace(c.Title)||(c.ParentId!=null&&!chapters.ContainsKey(c.ParentId)))Add("VALIDATION_FAILED","章节 ID、标题或父章节引用无效",c.Id);var seen=new HashSet<string>(StringComparer.Ordinal){c.Id};var parent=c.ParentId;while(parent!=null&&chapters.TryGetValue(parent,out var p)){if(!seen.Add(parent)){Add("VALIDATION_FAILED","章节树存在循环引用",c.Id,"parentId");break;}parent=p.ParentId;}}
   foreach(var q in d.Questions){var invalidIdentity=false;if(!U(q.Id)){Add("VALIDATION_FAILED","题目 ID 无效",q.Id,"id");invalidIdentity=true;}if(!U(q.RevisionId)){Add("VALIDATION_FAILED","题目版本 ID 无效",q.Id,"revisionId");invalidIdentity=true;}if(q.ChapterId!=null&&!chapters.ContainsKey(q.ChapterId)){Add("VALIDATION_FAILED","章节不属于该题库",q.Id,"chapterId");invalidIdentity=true;}if(string.IsNullOrWhiteSpace(q.Stem)){Add("VALIDATION_FAILED","题干不能为空",q.Id,"stem");invalidIdentity=true;}if(!Enum.IsDefined(q.Type)&&!allowUndefinedQuestionTypes){Add("VALIDATION_FAILED","题型未定义",q.Id,"type");invalidIdentity=true;}if(invalidIdentity)continue;
   var opts=q.Options??[];if(opts.Any(x=>x is null)){Add("VALIDATION_FAILED","选项数组含空元素",q.Id,"options");continue;}var ids=opts.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);if(ids.Count!=opts.Count)Add("VALIDATION_FAILED","选项 ID 重复",q.Id,"options");var ans=q.Answer;
   if(ans is null)Add("VALIDATION_FAILED","答案缺失",q.Id,"answer");else if(Enum.IsDefined(q.Type)&&(q.Type is QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite)){var ok=ans.OptionIds??[];if(opts.Count<2||ok.Count==0||ok.Distinct().Count()!=ok.Count||ok.Any(x=>!ids.Contains(x))||q.Type==QuestionType.Single&&ok.Count!=1||q.Type==QuestionType.Multiple&&ok.Count<2)Add("VALIDATION_FAILED","选择题选项或答案无效",q.Id,"answer");}
   else if(q.Type==QuestionType.Fill){var b=Blanks(q.Stem);if(opts.Count!=0||ans.Blanks is null||ans.Blanks.Any(x=>x is null)||!b.SequenceEqual(ans.Blanks.Select(x=>x.Id))||ans.Blanks.Any(x=>x.Accepted is null||x.Accepted.Count==0||x.Accepted.Any(string.IsNullOrWhiteSpace)))Add("VALIDATION_FAILED","填空题空位与答案无效",q.Id,"answer");}
   else if(q.Type==QuestionType.Short&&(opts.Count!=0||string.IsNullOrWhiteSpace(ans.Reference)||ans.Points is null||ans.Points.Count==0||ans.Points.Any(x=>x is null)))Add("VALIDATION_FAILED","简答题参考答案或得分点无效",q.Id,"answer");
    var media=(q.StemMedia??[]).Concat(q.ExplanationMedia??[]).Concat(opts.SelectMany(x=>x.Media??[])).ToArray();if(media.Any(x=>x is null||string.IsNullOrWhiteSpace(x.AssetId))){Add("VALIDATION_FAILED","题目媒体数组含空或无效元素",q.Id,"media");continue;}foreach(var m in media)if(!assets.ContainsKey(m.AssetId))Add("VALIDATION_FAILED","题目引用了不存在的资源",q.Id,"media");}
  foreach(var x in d.Assets){try{var b=Convert.FromBase64String(x.DataBase64);if(b.Length>10*1024*1024||Convert.ToHexStringLower(SHA256.HashData(b))!=x.Id||!Magic(b,x.MimeType))Add("VALIDATION_FAILED","资源类型、大小或 SHA-256 校验失败",source,"assets");else if(decodeAssetIds?.Contains(x.Id)==true&&ImageDecodeError(b,x.MimeType) is string decodeError)Add("VALIDATION_FAILED",decodeError,source,"assets");}catch{Add("VALIDATION_FAILED","资源 Base64 无效",source,"assets");}}
  return a;}
 static string? ImageDecodeError(byte[] bytes,string mimeType)
 {
  try
  {
   using var data=SKData.CreateCopy(bytes);using var codec=SKCodec.Create(data);if(codec is null)return "图片无法解码";
   var expected=mimeType switch{"image/png"=>SKEncodedImageFormat.Png,"image/jpeg"=>SKEncodedImageFormat.Jpeg,_=>(SKEncodedImageFormat?)null};if(expected is null||codec.EncodedFormat!=expected)return "图片编码格式与 MIME 类型不匹配";
   var info=codec.Info;if(info.Width<=0||info.Height<=0)return "图片尺寸无效";if((long)info.Width*info.Height>32_000_000L)return "图片像素数超过 32 MP";
   using var bitmap=new SKBitmap(new SKImageInfo(info.Width,info.Height,SKColorType.Rgba8888,SKAlphaType.Premul));var result=codec.GetPixels(bitmap.Info,bitmap.GetPixels());return result==SKCodecResult.Success?null:"图片无法完整解码";
  }
  catch{return "图片无法解码";}
 }
 static string? FindAmbiguousJsonProperty(JsonElement value,string path="$")
 {
  if(value.ValueKind==JsonValueKind.Object)
  {
   var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var property in value.EnumerateObject())
   {
    if(!names.Add(property.Name))return path+"."+property.Name;var nested=FindAmbiguousJsonProperty(property.Value,path+"."+property.Name);if(nested is not null)return nested;
   }
  }
  else if(value.ValueKind==JsonValueKind.Array){var index=0;foreach(var item in value.EnumerateArray()){var nested=FindAmbiguousJsonProperty(item,$"{path}[{index++}]");if(nested is not null)return nested;}}
  return null;
 }
 static bool TryGetUniqueProperty(JsonElement obj,string name,out JsonElement value)
 {
  value=default;var count=0;foreach(var property in obj.EnumerateObject())if(string.Equals(property.Name,name,StringComparison.OrdinalIgnoreCase)){value=property.Value;count++;}return count==1;
 }
 sealed record SessionMeta(string Id,string Title,string BankId,string CreatedUtc,string Date,string State,long Version,int CurrentIndex,int Seed,int? FrozenItemCount=null,string? CreateOperationId=null,string? CreateRequestHash=null)
 {
  public string Category { get; init; } = "";
  public DateTimeOffset? TrashedUtc { get; init; }
  public int? CorrectStreak { get; init; }
  public int? BestCorrectStreak { get; init; }
  public DateTimeOffset? ExamDeadlineUtc { get; init; }
  public DateTimeOffset? ExamSubmittedUtc { get; init; }
  public string? BankTitle { get; init; }
 }
 sealed record SessionItem(QuestionDto Question,string ChapterPath,AnswerState State,AnswerInput? Draft,FeedbackView? Feedback,IReadOnlyList<AssetDto> Assets,DateTimeOffset? ActivityUtc=null)
 {
  public WrongKey[]? WrongOrigins { get; init; }
  public bool FromWrongBook { get; init; }
  public BankDto? SourceBank { get; init; }
 }
 SqliteConnection OpenSession(string path){var c=new SqliteConnection(ConnectionString(path,SqliteOpenMode.ReadWrite,shared:true));try{c.Open();using var q=c.CreateCommand();q.CommandText="PRAGMA foreign_keys=ON;PRAGMA journal_mode=DELETE;PRAGMA synchronous=FULL";q.ExecuteNonQuery();return c;}catch{c.Dispose();throw;}}
  static bool TryGetCanonicalArchiveId(string path,out string id)
  {
   id="";var name=Path.GetFileNameWithoutExtension(path);var separator=name.IndexOf('_');if(separator<4||name.IndexOf('_',separator+1)>=0)return false;
   for(var i=0;i<separator;i++)if(!char.IsAsciiDigit(name[i]))return false;
   var candidate=name[(separator+1)..];if(!Guid.TryParseExact(candidate,"D",out _))return false;id=candidate;return true;
  }
  static void ValidateArchivePathIdentity(string path,string metaId)
  {
   if(TryGetCanonicalArchiveId(path,out var encodedId)&&!string.Equals(encodedId,metaId,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("标准存档文件名中的会话 ID 与存档元数据 ID 不匹配");
  }
  string FindSession(string id)
  {
   if(Path.IsPathRooted(id)){if(File.Exists(id))return Path.GetFullPath(id);throw new FileNotFoundException("存档不存在",id);}
   var canonical=Directory.EnumerateFiles(sessions,"*_"+id+".quizsession",SearchOption.AllDirectories).Where(path=>TryGetCanonicalArchiveId(path,out var encodedId)&&string.Equals(encodedId,id,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
   if(canonical.Length>1)throw new InvalidDataException("多个标准存档文件名声明了相同会话 ID，拒绝读取或写入");if(canonical.Length==1)return canonical[0];
   var aliases=Directory.EnumerateFiles(sessions,"*.quizsession",SearchOption.AllDirectories).Where(path=>!TryGetCanonicalArchiveId(path,out _)).Where(path=>string.Equals(TryReadMeta(path)?.Id,id,StringComparison.OrdinalIgnoreCase)).Take(3).ToArray();
   if(aliases.Length==0)throw new FileNotFoundException("存档不存在",id);if(aliases.Length==1)return aliases[0];throw new InvalidDataException("多个旧命名存档声明了相同会话 ID，拒绝读取或写入");
  }
  (SessionMeta,List<SessionItem>) Load(string id){var path=FindSession(id);var loaded=LoadFromPath(path);if(!Path.IsPathRooted(id)&&!string.Equals(loaded.Item1.Id,id,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("存档元数据 ID 与请求的会话 ID 不匹配");return loaded;}
 static (SessionMeta,List<SessionItem>) LoadFromPath(string path){using var c=new SqliteConnection(ConnectionString(path,SqliteOpenMode.ReadWrite,shared:true));c.Open();using(var config=c.CreateCommand()){config.CommandText="PRAGMA foreign_keys=ON;PRAGMA synchronous=FULL";config.ExecuteNonQuery();}var loaded=ReadSession(c);ValidateArchivePathIdentity(path,loaded.Item1.Id);return loaded;}
 static (SessionMeta,List<SessionItem>) LoadFromPathReadOnly(string path){using var c=new SqliteConnection(ConnectionString(path,SqliteOpenMode.ReadOnly,shared:true));c.Open();var loaded=ReadSession(c);ValidateArchivePathIdentity(path,loaded.Item1.Id);return loaded;}
 static (SessionMeta,List<SessionItem>) ReadSession(SqliteConnection c,SqliteTransaction? tx=null){var tables=new HashSet<string>(StringComparer.OrdinalIgnoreCase);using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT name FROM sqlite_master WHERE type='table'";using var r=q.ExecuteReader();while(r.Read())tables.Add(r.GetString(0));}foreach(var required in new[]{"meta","items","ops"})if(!tables.Contains(required))throw new InvalidDataException($"存档缺少必需数据表 {required}");
  SessionMeta m;using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT id,body FROM meta ORDER BY id";using var r=q.ExecuteReader();if(!r.Read()||r.GetInt32(0)!=1)throw new InvalidDataException("存档元数据缺失或主键无效");m=D<SessionMeta>(r.GetString(1));if(r.Read())throw new InvalidDataException("存档包含重复元数据");}
  if(!U(m.Id)||!U(m.BankId)||string.IsNullOrWhiteSpace(m.Title)||!DateOnly.TryParseExact(m.Date,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _)||!DateTimeOffset.TryParse(m.CreatedUtc,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _)||m.Version<0||!Enum.TryParse<SessionState>(m.State,true,out var state)||!Enum.IsDefined(state)||state==SessionState.Corrupt||m.FrozenItemCount is <=0||m.CreateOperationId is not null&&!U(m.CreateOperationId)||m.CreateRequestHash is not null&&(m.CreateRequestHash.Length!=64||m.CreateRequestHash.Any(x=>!Uri.IsHexDigit(x))))throw new InvalidDataException("存档元数据字段无效");
   var xs=new List<SessionItem>();using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT idx,body FROM items ORDER BY idx";using var r=q.ExecuteReader();var expected=0;while(r.Read()){if(r.GetInt32(0)!=expected)throw new InvalidDataException("存档题目序号不连续");var item=D<SessionItem>(r.GetString(1));if(item.Question is null||!U(item.Question.Id)||!U(item.Question.RevisionId)||string.IsNullOrWhiteSpace(item.Question.Stem)||!Enum.IsDefined(item.Question.Type)||!Enum.IsDefined(item.State))throw new InvalidDataException($"存档第 {expected+1} 题内容无效");var question=item.Question with{Options=item.Question.Options??[]};var assets=item.Assets??[];if(assets.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=assets.Count)throw new InvalidDataException($"存档第 {expected+1} 题资源 ID 重复");var assetMap=assets.ToDictionary(x=>x.Id,StringComparer.Ordinal);foreach(var a in assets)if(!ValidAsset(a))throw new InvalidDataException($"存档第 {expected+1} 题资源快照校验失败");var refs=(question.StemMedia??[]).Concat(question.ExplanationMedia??[]).Concat(question.Options.SelectMany(x=>x.Media??[])).Concat(item.Feedback?.ExplanationMedia??[]);if(refs.Any(x=>!assetMap.ContainsKey(x.AssetId)))throw new InvalidDataException($"存档第 {expected+1} 题缺少引用资源快照");if(item.State==AnswerState.Graded&&(item.Feedback?.State!=AnswerState.Graded||item.Feedback.IsCorrect is null)||item.State==AnswerState.PendingSelfReview&&(item.Feedback?.State!=AnswerState.PendingSelfReview||item.Feedback.IsCorrect is not null))throw new InvalidDataException($"存档第 {expected+1} 题判定状态无效");xs.Add(item with{Question=question,Assets=assets});expected++;}}
  if(xs.Count==0||m.FrozenItemCount is int frozen&&frozen!=xs.Count)throw new InvalidDataException("存档冻结题量与快照不一致");if(m.CurrentIndex<0||m.CurrentIndex>=xs.Count)throw new InvalidDataException("存档当前位置超出题量范围");
  return(LoadCorrectStreak(c,tx,m,xs.Count),xs);
 }
 static bool ValidAsset(AssetDto a){try{var bytes=Convert.FromBase64String(a.DataBase64);return bytes.Length<=10*1024*1024&&Convert.ToHexStringLower(SHA256.HashData(bytes))==a.Id&&Magic(bytes,a.MimeType);}catch{return false;}}
 static SessionView View(SessionMeta m,List<SessionItem> xs,string path)=>new(m.Id,m.Title,Enum.Parse<SessionState>(m.State),m.Version,m.CurrentIndex,xs.Count,xs.Count(x=>x.State==AnswerState.Graded),xs.Count(x=>x.State==AnswerState.Graded&&x.Feedback?.IsCorrect==true),xs.Count(x=>x.State==AnswerState.Graded&&x.Feedback?.IsCorrect==false),xs.Count(x=>x.State==AnswerState.Skipped),xs.Count(x=>x.State==AnswerState.PendingSelfReview),m.CreatedUtc,path)
 {IsWrongPractice=m.ExamDeadlineUtc==null && xs.Count>0 && xs.All(x=>x.FromWrongBook),Category=m.Category??"",TrashedUtc=m.TrashedUtc,CorrectStreak=m.CorrectStreak??0,BestCorrectStreak=m.BestCorrectStreak??0,
  ExamDeadlineUtc=m.ExamDeadlineUtc,ExamSubmittedUtc=m.ExamSubmittedUtc,BankId=m.BankId,BankTitle=m.BankTitle};
 static PracticeItemView Item(SessionItem i,int ix)=>new(ix,new(i.Question.Id,i.Question.RevisionId,i.Question.Type,i.Question.Stem,i.Question.Options,i.Question.StemMedia??[],Blanks(i.Question.Stem),i.Assets),i.Draft,i.Feedback){State=i.State};

 public Task<Result<ImportPreview>> StageAsync(IReadOnlyList<ImportSource> sources,ImportOptions options,IProgress<ImportProgress>? progress=null,CancellationToken cancellationToken=default)=>Task.Run(()=>{
  cancellationToken.ThrowIfCancellationRequested();if(sources.Count!=1)return E<ImportPreview>("UNSUPPORTED_FORMAT","M1 每批只接受一个原生 JSON 文件");var path=sources[0].Path;
  try{if(new FileInfo(path).Length>128L*1024*1024)return E<ImportPreview>("VALIDATION_FAILED","输入超过 128 MiB",path);using var parsed=JsonDocument.Parse(File.ReadAllText(path,Encoding.UTF8));if(parsed.RootElement.ValueKind!=JsonValueKind.Object)return E<ImportPreview>("VALIDATION_FAILED","题库 JSON 根节点必须是对象",path,"root");var ambiguous=FindAmbiguousJsonProperty(parsed.RootElement);if(ambiguous is not null)return E<ImportPreview>("VALIDATION_FAILED","JSON 属性名忽略大小写后存在重复歧义",path,ambiguous);if(!TryGetUniqueProperty(parsed.RootElement,"bank",out var bank)||bank.ValueKind!=JsonValueKind.Object)return E<ImportPreview>("VALIDATION_FAILED","题库对象缺失或不是对象",path,"bank");foreach(var required in new[]{"chapters","questions","assets"})if(!TryGetUniqueProperty(parsed.RootElement,required,out var array)||array.ValueKind!=JsonValueKind.Array)return E<ImportPreview>("VALIDATION_FAILED",$"必需字段 {required} 缺失或不是数组",path,required);var doc=D<BankDocument>(parsed.RootElement.GetRawText());if(doc is null||doc.Bank is null)return E<ImportPreview>("VALIDATION_FAILED","题库对象无法读取",path,"bank");var issues=Validate(doc,path,doc.Assets.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal));var id=Guid.NewGuid().ToString("D");var p=new ImportPreview(id,1,doc.Bank,doc.Chapters,doc.Questions.Select(q=>new ImportQuestionDraft(q,issues.Where(x=>x.Location==q.Id).ToArray())).ToArray(),doc.Assets,issues,!issues.Any(x=>x.Severity==ErrorSeverity.Error));var stagePath=Path.Combine(stages,id+".json");var tempPath=stagePath+".tmp";File.WriteAllText(tempPath,S(p),new UTF8Encoding(false));File.Move(tempPath,stagePath,true);lock(gate)staged[id]=p;progress?.Report(new("Preview",doc.Questions.Count,doc.Questions.Count,"原生 JSON 预览已完成"));return Result<ImportPreview>.Ok(p);}catch(OperationCanceledException){throw;}catch(InvalidDataException e){return E<ImportPreview>("VALIDATION_FAILED",e.Message,path);}catch(Exception e){return E<ImportPreview>("UNSUPPORTED_FORMAT","无法读取原生题库："+e.Message,path);}},cancellationToken);
  public Task<Result<ImportPreview>> UpdateDraftAsync(string stageId,int revision,string questionId,DraftPatch patch,CancellationToken cancellationToken=default){lock(gate){try{if(!staged.TryGetValue(stageId,out var p))return Task.FromResult(E<ImportPreview>("NOT_FOUND","导入预览不存在"));if(p.Revision!=revision)return Task.FromResult(E<ImportPreview>("STALE_VERSION","预览已变化"));if(patch.Question is null)return Task.FromResult(E<ImportPreview>("VALIDATION_FAILED","缺少题目草稿"));if(!Enum.IsDefined(patch.Question.Type))return Task.FromResult(E<ImportPreview>("VALIDATION_FAILED","题型未定义",questionId,"type"));var qs=p.Questions.Select(x=>x.Question?.Id==questionId?x with{Question=patch.Question,Issues=[]}:x).ToArray();if(qs.All(x=>x.Question?.Id!=patch.Question.Id))return Task.FromResult(E<ImportPreview>("NOT_FOUND","题目不存在",questionId));var bank=patch.Bank??p.CandidateBank;var doc=new BankDocument("local-quiz-bank",1,bank,p.Chapters,qs.Select(x=>x.Question!).ToArray(),p.Assets);var issues=Validate(doc,"staged");var np=p with{Revision=revision+1,CandidateBank=bank,Questions=qs,Issues=issues,CanCommit=!issues.Any(x=>x.Severity==ErrorSeverity.Error)};PersistStage(np);staged[stageId]=np;return Task.FromResult(Result<ImportPreview>.Ok(np));}catch(IOException e){return Task.FromResult(E<ImportPreview>("SAVE_FAILED","预览草稿写入失败："+e.Message,stageId));}}}
 void PersistStage(ImportPreview p){var f=Path.Combine(stages,p.StageId+".json");var tmp=f+".tmp";File.WriteAllText(tmp,S(p),new UTF8Encoding(false));File.Move(tmp,f,true);}
 static void TryDelete(string path){try{if(File.Exists(path))File.Delete(path);}catch{/* A committed result remains successful; cleanup can be retried later. */}}
 public Task<Result<bool>> CancelAsync(string stageId,CancellationToken cancellationToken=default){lock(gate){var f=Path.Combine(stages,stageId+".json");try{if(File.Exists(f))File.Delete(f);staged.Remove(stageId);return Task.FromResult(Result<bool>.Ok(true));}catch(IOException e){return Task.FromResult(E<bool>("SAVE_FAILED","预览取消后清理失败："+e.Message,stageId));}}}
 public Task<Result<ImportConflictInfo>> InspectConflictAsync(string stageId,int revision,CancellationToken cancellationToken=default)=>InspectNativeImportConflictAsync(stageId,revision,cancellationToken);
  public Task<Result<ImportReceipt>> CommitAsync(string stageId,int revision,ImportCommitAction action,CancellationToken cancellationToken=default)=>CommitNativeImportAsync(stageId,revision,action,cancellationToken);
 static IReadOnlyDictionary<string,int> Counts(IEnumerable<QuestionDto> qs)=>qs.GroupBy(x=>x.Type.ToString()).ToDictionary(x=>x.Key,x=>x.Count());
 static BankDocument Clone(BankDocument d){var bankId=Guid.NewGuid().ToString("D");var chapterIds=d.Chapters.ToDictionary(x=>x.Id,_=>Guid.NewGuid().ToString("D"),StringComparer.Ordinal);var questionIds=d.Questions.ToDictionary(x=>x.Id,_=>Guid.NewGuid().ToString("D"),StringComparer.Ordinal);return d with{Bank=d.Bank with{Id=bankId},Chapters=d.Chapters.Select(x=>x with{Id=chapterIds[x.Id],ParentId=x.ParentId is null?null:chapterIds[x.ParentId]}).ToArray(),Questions=d.Questions.Select(x=>x with{Id=questionIds[x.Id],RevisionId=Guid.NewGuid().ToString("D"),ChapterId=x.ChapterId is null?null:chapterIds[x.ChapterId]}).ToArray()};}

 public Task<Result<LibraryTree>> ListTreeAsync(CancellationToken cancellationToken=default){var catalogView=GetCatalogAsync(cancellationToken).GetAwaiter().GetResult();return Task.FromResult(catalogView.IsSuccess?Result<LibraryTree>.Ok(catalogView.Data!.Tree):Result<LibraryTree>.Fail(catalogView.Error!.Code,catalogView.Error.Message,catalogView.Error.Location,catalogView.Error.Field));}
 List<BankDocument> ReadBanks(string? id){using var c=OpenCatalog();using var q=c.CreateCommand();q.CommandText=id is null?"SELECT body FROM banks":"SELECT body FROM banks WHERE id=$id";if(id is not null)q.Parameters.AddWithValue("$id",id);using var r=q.ExecuteReader();var a=new List<BankDocument>();while(r.Read())a.Add(D<BankDocument>(r.GetString(0)));return a;}
 static Page<T> PageOf<T>(IReadOnlyList<T> a,PageRequest p){var off=int.TryParse(p.Continuation,out var i)?Math.Max(0,i):0;var size=Math.Clamp(p.PageSize,1,500);return new(a.Skip(off).Take(size).ToArray(),off+size<a.Count?(off+size).ToString():null);}
 public Task<Result<Page<QuestionDto>>> ListQuestionsAsync(QuestionFilter filter,PageRequest page,CancellationToken cancellationToken=default)=>ListQuestionsCoreAsync(filter,page,cancellationToken);
  public Task<Result<QuestionDto>> SaveNodeAsync(SaveQuestionCommand command,CancellationToken cancellationToken=default)=>SaveNodeCoreAsync(command,cancellationToken);
 public async Task<Result<string>> ExportBankAsync(string bankId,string path,CancellationToken cancellationToken=default)
 {
  string? destination=null;string? temp=null;
  try
  {
   cancellationToken.ThrowIfCancellationRequested();var document=ReadBanks(bankId).FirstOrDefault();if(document is null)return E<string>("NOT_FOUND","题库不存在",bankId);
   destination=Path.GetFullPath(path);var directory=Path.GetDirectoryName(destination);if(string.IsNullOrWhiteSpace(directory))return E<string>("SAVE_FAILED","导出目标目录无效",path,"path");Directory.CreateDirectory(directory);
   temp=Path.Combine(directory,"."+Path.GetFileName(destination)+"."+Guid.NewGuid().ToString("N")+".tmp");var bytes=JsonSerializer.SerializeToUtf8Bytes(document,NativeBankJson);
   using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.WriteThrough)){await stream.WriteAsync(bytes.AsMemory(),cancellationToken);await stream.FlushAsync(cancellationToken);stream.Flush(true);}
   cancellationToken.ThrowIfCancellationRequested();if(File.Exists(destination))File.Replace(temp,destination,null,true);else File.Move(temp,destination);
   return Result<string>.Ok(destination);
  }
  catch(OperationCanceledException){throw;}
  catch(Exception e) when(e is IOException or UnauthorizedAccessException or SqliteException or ArgumentException or NotSupportedException)
  {return E<string>("SAVE_FAILED","题库导出失败："+e.Message,destination??path,"path");}
  finally{if(temp is not null)TryDelete(temp);}
 }

 static string RequestHash(StartRequest request)
 {
  var normalized=new{request.BankId,Scope=request.Scope.Scope,ChapterIds=(request.Scope.ChapterIds??[]).Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray(),Types=(request.Types??[]).Distinct().OrderBy(x=>x).ToArray(),request.Order};
  var canonical=S(normalized);
  if(request.Exam is { } exam) canonical+=S(new{exam.Minutes,Counts=exam.QuestionCounts?.OrderBy(pair=>pair.Key).ToArray()});
  return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
 }
 static int NextSequence(string directory){if(!Directory.Exists(directory))return 1;var max=0;foreach(var f in Directory.EnumerateFiles(directory,"*.quizsession",SearchOption.TopDirectoryOnly)){var name=Path.GetFileName(f);var split=name.IndexOf('_');if(split>0&&int.TryParse(name.AsSpan(0,split),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var n))max=Math.Max(max,n);}return checked(max+1);}
 static SessionMeta? TryReadMeta(string path){try{using var c=new SqliteConnection(ConnectionString(path,SqliteOpenMode.ReadOnly));c.Open();using var q=c.CreateCommand();q.CommandText="SELECT body FROM meta WHERE id=1";var json=q.ExecuteScalar() as string;return json is null?null:D<SessionMeta>(json);}catch{return null;}}
 Result<SessionView>? FindCreatedSession(string operationId,string requestHash){Result<SessionView>? corrupt=null;foreach(var f in Directory.EnumerateFiles(sessions,"*.quizsession",SearchOption.AllDirectories)){var meta=TryReadMeta(f);if(meta?.CreateOperationId!=operationId)continue;try{var (loaded,items)=LoadFromPath(f);if(loaded.CreateRequestHash!=requestHash)return E<SessionView>("OPERATION_CONFLICT","创建操作 ID 已用于不同的练习请求");return Result<SessionView>.Ok(View(loaded,items,f));}catch(Exception e){corrupt??=E<SessionView>("DATA_CORRUPT","同一创建操作已存在异常存档，已阻止重复创建："+e.Message,f);}}return corrupt;}
  Result<SessionView>? FindLegacyReceipt(SqliteConnection cat,StartRequest request){using var q=cat.CreateCommand();q.CommandText="SELECT body FROM receipts WHERE id=$id";q.Parameters.AddWithValue("$id","session:"+request.OperationId);var body=q.ExecuteScalar() as string;if(body is null)return null;SessionView? prior=null;try{prior=D<SessionView>(body);var path=FindSession(prior.FilePath);var (meta,items)=LoadFromPath(path);if(!string.Equals(meta.Id,prior.SessionId,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("历史创建回执中的会话 ID 与存档元数据不一致");if(meta.CreateOperationId is not null)return null;if(meta.BankId!=request.BankId)return E<SessionView>("OPERATION_CONFLICT","历史创建操作 ID 属于其他题库");return Result<SessionView>.Ok(View(meta,items,path));}catch(Exception e){return E<SessionView>("DATA_CORRUPT","历史创建回执指向的存档无法读取："+e.Message,prior?.FilePath);}}
 public Task<Result<SessionView>> StartAsync(StartRequest request,CancellationToken cancellationToken=default)=>Task.Run(()=>{
  lock(gate){try{
   cancellationToken.ThrowIfCancellationRequested();if(request is null||!U(request.OperationId)||!U(request.BankId)||request.Scope is null||!Enum.IsDefined(request.Scope.Scope)||!Enum.IsDefined(request.Order))return E<SessionView>("VALIDATION_FAILED","练习创建请求字段无效");using var cat=OpenCatalog();var hash=RequestHash(request);
   var recovered=FindCreatedSession(request.OperationId,hash);if(recovered is not null)return recovered;var legacy=FindLegacyReceipt(cat,request);if(legacy is not null)return legacy;
   var d=ReadBanks(request.BankId).FirstOrDefault();if(d is null)return E<SessionView>("NOT_FOUND","题库不存在");
   var chosen=OrderQuestions(d,QuestionsInScope(d,request.Scope).Where(x=>request.Types is null||request.Types.Count==0||request.Types.Contains(x.Type)).ToList());
   var seed=RandomNumberGenerator.GetInt32(int.MaxValue);
   if(request.Order==OrderMode.Random || request.Exam is not null){var rng=new Random(seed);for(var i=chosen.Count-1;i>0;i--){var j=rng.Next(i+1);(chosen[i],chosen[j])=(chosen[j],chosen[i]);}}
   if(request.Exam is { } exam){
    if(exam.Minutes is <1 or >600 || exam.QuestionCounts is null || exam.QuestionCounts.Any(p=>!Enum.IsDefined(p.Key)||p.Value<0))
     return E<SessionView>("INVALID_EXAM","考试时长或题量无效");
    var available=chosen.CountBy(q=>q.Type).ToDictionary();
    if(exam.QuestionCounts.Any(p=>p.Value>available.GetValueOrDefault(p.Key)))
     return E<SessionView>("EXAM_COUNT_UNAVAILABLE","所选范围的题量不足");
    chosen=chosen.GroupBy(q=>q.Type).OrderBy(group=>group.Key).SelectMany(group=>group.Take(exam.QuestionCounts.GetValueOrDefault(group.Key))).ToList();
   }
   if(chosen.Count==0)return E<SessionView>("EMPTY_SELECTION","所选范围没有题目");
    var items=chosen.Select(q=>{var question=q with{Options=q.Options??[]};return new SessionItem(question,question.ChapterId is null?"":string.Join(" / ",ChapterPath(d,question.ChapterId)),AnswerState.Unanswered,null,null,d.Assets.Where(a=>(question.StemMedia??[]).Concat(question.ExplanationMedia??[]).Concat(question.Options.SelectMany(x=>x.Media??[])).Any(m=>m.AssetId==a.Id)).ToArray());}).ToList();
    return SaveRound(d.Bank.Id,d.Bank.Title,seed,items,request.OperationId,hash,request.Exam?.Minutes);
  }catch(InvalidDataException e){return E<SessionView>("DATA_CORRUPT",e.Message);}catch(SqliteException e){return E<SessionView>("SAVE_FAILED","存档写入失败："+e.Message);}catch(IOException e){return E<SessionView>("SAVE_FAILED","练习存档无法提交："+e.Message);}catch(UnauthorizedAccessException e){return E<SessionView>("SAVE_FAILED","练习存档无法提交："+e.Message);}catch(OperationCanceledException){throw;}}
 },cancellationToken);
 Result<SessionView> SaveRound(string bankId,string title,int seed,List<SessionItem> items,string operationId,string hash,int? minutes)
 {
    var started=DateTimeOffset.UtcNow;
    var date=started.ToLocalTime().ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);var dir=Path.Combine(sessions,date);Directory.CreateDirectory(dir);var n=NextSequence(dir);var id=Guid.NewGuid().ToString("D");var file=Path.Combine(dir,$"{n:0000}_{id}.quizsession");var tmp=file+".tmp";var meta=new SessionMeta(id,$"{date} 第 {n} 次",bankId,started.UtcDateTime.ToString("O"),date,"InProgress",0,0,seed,items.Count,operationId,hash){BankTitle=title,ExamDeadlineUtc=minutes is int duration?started.AddMinutes(duration):null};
   try{using(var c=new SqliteConnection(ConnectionString(tmp,SqliteOpenMode.ReadWriteCreate))){c.Open();using(var config=c.CreateCommand()){config.CommandText="PRAGMA journal_mode=DELETE;PRAGMA synchronous=FULL";config.ExecuteNonQuery();}using var tx=c.BeginTransaction();using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="CREATE TABLE meta(id INTEGER PRIMARY KEY,body TEXT NOT NULL);CREATE TABLE items(idx INTEGER PRIMARY KEY,body TEXT NOT NULL);CREATE TABLE ops(id TEXT PRIMARY KEY,request TEXT NOT NULL,result TEXT NOT NULL);";q.ExecuteNonQuery();q.CommandText="INSERT INTO meta(id,body) VALUES(1,$b)";q.Parameters.AddWithValue("$b",S(meta));q.ExecuteNonQuery();for(var i=0;i<items.Count;i++){q.CommandText="INSERT INTO items(idx,body) VALUES($i,$b)";q.Parameters.Clear();q.Parameters.AddWithValue("$i",i);q.Parameters.AddWithValue("$b",S(items[i]));q.ExecuteNonQuery();}tx.Commit();}File.Move(tmp,file);return Result<SessionView>.Ok(View(meta,items,file));}catch{try{if(File.Exists(tmp))File.Delete(tmp);}catch{}throw;}
 }
 static List<QuestionDto> OrderQuestions(BankDocument d,List<QuestionDto> qs){var output=new List<QuestionDto>();void Visit(string? parent){foreach(var q in qs.Where(x=>x.ChapterId==parent).OrderBy(x=>x.Order).ThenBy(x=>x.Id,StringComparer.Ordinal))output.Add(q);foreach(var ch in d.Chapters.Where(x=>x.ParentId==parent).OrderBy(x=>x.Order).ThenBy(x=>x.Id,StringComparer.Ordinal))Visit(ch.Id);}Visit(null);foreach(var q in qs)if(!output.Contains(q))output.Add(q);return output;}
 static IEnumerable<string> ChapterPath(BankDocument d,string id){var chain=new List<string>();var cur=d.Chapters.FirstOrDefault(x=>x.Id==id);while(cur!=null){chain.Insert(0,cur.Title);cur=cur.ParentId is null?null:d.Chapters.FirstOrDefault(x=>x.Id==cur.ParentId);}return chain;}
  public async Task<Result<Page<SessionView>>> ListAsync(PageRequest page,CancellationToken cancellationToken=default){
   var result=await ArchivesAsync(cancellationToken);
   if(!result.IsSuccess)return new(null,result.Error);
   return Result<Page<SessionView>>.Ok(PageOf(ArchiveQuery.Filter(result.Data!,false,null,ArchiveOrder.Newest,s=>s.Title).ToArray(),page));
  }
  public Task<Result<IReadOnlyList<SessionView>>> ArchivesAsync(CancellationToken cancellationToken=default){
   try{
    var a=new List<SessionView>();
    foreach(var f in Directory.EnumerateFiles(sessions,"*.quizsession",SearchOption.AllDirectories)){
     cancellationToken.ThrowIfCancellationRequested();
     try{var(m,xs)=LoadFromPath(f);a.Add(View(m,xs,f));}
     catch{a.Add(new(Path.GetFileNameWithoutExtension(f),Path.GetFileName(f),SessionState.Corrupt,0,0,0,0,0,0,0,0,"",f));}
    }
    return Task.FromResult(Result<IReadOnlyList<SessionView>>.Ok(a));
   }catch(OperationCanceledException){throw;}
    catch(IOException e){return Task.FromResult(E<IReadOnlyList<SessionView>>("READ_FAILED","存档列表读取失败："+e.Message,sessions));}
    catch(UnauthorizedAccessException e){return Task.FromResult(E<IReadOnlyList<SessionView>>("READ_FAILED","存档列表读取失败："+e.Message,sessions));}
  }
 public Task<Result<SessionOpenView>> OpenAsync(string sessionId,CancellationToken cancellationToken=default){try{var path=FindSession(sessionId);var(m,xs)=LoadFromPath(path);if(m.TrashedUtc!=null)return Task.FromResult(E<SessionOpenView>("NOT_FOUND","请先从存档回收站恢复"));if(!Path.IsPathRooted(sessionId)&&!string.Equals(m.Id,sessionId,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("存档元数据 ID 与请求的会话 ID 不匹配");return Task.FromResult(Result<SessionOpenView>.Ok(new(View(m,xs,path),xs.Count==0?null:Item(xs[Math.Clamp(m.CurrentIndex,0,xs.Count-1)],Math.Clamp(m.CurrentIndex,0,xs.Count-1)))));}catch{return Task.FromResult(E<SessionOpenView>("DATA_CORRUPT","存档无法读取",sessionId));}}
 public Task<Result<PracticeItemView>> GetItemAsync(string sessionId,int itemIndex,CancellationToken cancellationToken=default){try{var(m,xs)=Load(sessionId);if(m.TrashedUtc!=null)return Task.FromResult(E<PracticeItemView>("NOT_FOUND","请先从存档回收站恢复"));return itemIndex<0||itemIndex>=xs.Count?Task.FromResult(E<PracticeItemView>("NOT_FOUND","题目索引无效")):Task.FromResult(Result<PracticeItemView>.Ok(Item(xs[itemIndex],itemIndex)));}catch{return Task.FromResult(E<PracticeItemView>("DATA_CORRUPT","存档无法读取",sessionId));}}
 static string Normalize(string? s){var n=(s??"").Normalize(NormalizationForm.FormC).Trim();return System.Text.RegularExpressions.Regex.Replace(n,@"\s+"," ").ToUpperInvariant();}
 static bool SetEqual(IEnumerable<string>? a,IEnumerable<string>? b)=>new HashSet<string>(a??[],StringComparer.Ordinal).SetEquals(b??[]);
 static FeedbackView Grade(QuestionDto q,AnswerInput? input){var a=q.Answer!;bool correct=false;if(q.Type is QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite)correct=input?.OptionIds is {Count:>0}&&SetEqual(input.OptionIds,a.OptionIds);else if(q.Type==QuestionType.Fill){var vals=input?.Blanks??new Dictionary<string,string>();correct=a.Blanks!.All(x=>vals.TryGetValue(x.Id,out var v)&&x.Accepted.Any(y=>Normalize(y)==Normalize(v)));}return new(AnswerState.Graded,correct,a,q.Explanation,q.ExplanationMedia??[],[]);}
  public Task<Result<PracticeUpdateView>> UpdateAsync(PracticeCommand command,CancellationToken cancellationToken=default)
  {
   var received=DateTimeOffset.UtcNow;
   return Task.Run(()=>{
   cancellationToken.ThrowIfCancellationRequested();
   string path;try{path=FindSession(command.SessionId);}catch(FileNotFoundException){return E<PracticeUpdateView>("NOT_FOUND","存档不存在",command.SessionId);}
   try{
    using var c=OpenSession(path);using var tx=c.BeginTransaction();
      var(meta,items)=ReadSession(c,tx);ValidateArchivePathIdentity(path,meta.Id);
     if(meta.TrashedUtc!=null)return E<PracticeUpdateView>("NOT_FOUND","请先从存档回收站恢复");
     if(!Path.IsPathRooted(command.SessionId)&&!string.Equals(meta.Id,command.SessionId,StringComparison.OrdinalIgnoreCase))return E<PracticeUpdateView>("DATA_CORRUPT","存档元数据 ID 与请求的会话 ID 不匹配",command.SessionId);
    using var q=c.CreateCommand();q.Transaction=tx;
    q.CommandText="SELECT request,result FROM ops WHERE id=$id";q.Parameters.AddWithValue("$id",command.OperationId);
    using(var r=q.ExecuteReader())if(r.Read()){
     var oldReq=r.GetString(0);var result=r.GetString(1);
     if(oldReq!=S(command))return E<PracticeUpdateView>("OPERATION_CONFLICT","操作 ID 已用于不同请求");
     var cached=D<PracticeUpdateView>(result);tx.Rollback();return Result<PracticeUpdateView>.Ok(cached);
    }
    if(meta.Version!=command.ExpectedVersion)return E<PracticeUpdateView>("STALE_VERSION","存档版本已变化");
    var examReview=meta.ExamDeadlineUtc is not null && meta.State=="Finished" && command.Action==PracticeAction.SelfReview;
    if(meta.State!="InProgress"&&!examReview)return E<PracticeUpdateView>("VALIDATION_FAILED","已结束的存档不可修改");
    if(command.ItemIndex<0||command.ItemIndex>=items.Count)return E<PracticeUpdateView>("NOT_FOUND","题目索引无效");
    var i=items[command.ItemIndex];FeedbackView? feedback=null;var current=meta.CurrentIndex;var state=meta.State;
    var now=received;
    if(meta.ExamDeadlineUtc is { } deadline && !examReview){
     if(command.Action!=PracticeAction.Finish && now>=deadline)
      return E<PracticeUpdateView>("EXAM_EXPIRED","考试时间已到");
     if(command.Action is not (PracticeAction.SaveDraft or PracticeAction.Navigate or PracticeAction.Finish))
      return E<PracticeUpdateView>("EXAM_DRAFT_ONLY","模拟考在交卷后统一判定");
     if(command.Action==PracticeAction.SaveDraft && !ValidExamDraft(i.Question,command.Answer))
      return E<PracticeUpdateView>("VALIDATION_FAILED","选项无效");
    }
    switch(command.Action){
     case PracticeAction.SaveDraft:
      if(i.State is AnswerState.Graded or AnswerState.PendingSelfReview)return E<PracticeUpdateView>("VALIDATION_FAILED","该题已提交");i=i with{Draft=command.Answer};break;
     case PracticeAction.Navigate:
      if(command.TargetIndex is null||command.TargetIndex<0||command.TargetIndex>=items.Count)return E<PracticeUpdateView>("VALIDATION_FAILED","目标题目无效");current=command.TargetIndex.Value;break;
     case PracticeAction.Skip:
      if(i.State==AnswerState.Graded||i.State==AnswerState.PendingSelfReview)return E<PracticeUpdateView>("VALIDATION_FAILED","已提交题目不能跳过");i=i with{State=AnswerState.Skipped};current=Math.Min(command.ItemIndex+1,items.Count-1);break;
     case PracticeAction.Submit:
      if(i.State is AnswerState.Graded or AnswerState.PendingSelfReview)return E<PracticeUpdateView>("VALIDATION_FAILED","题目已经提交");
      var submission=command.Answer??i.Draft;
      if(i.Question.Type==QuestionType.Short){if(string.IsNullOrWhiteSpace(submission?.Text))return E<PracticeUpdateView>("VALIDATION_FAILED","简答内容不能为空");feedback=new(AnswerState.PendingSelfReview,null,i.Question.Answer,i.Question.Explanation,i.Question.ExplanationMedia??[],[]);i=i with{State=AnswerState.PendingSelfReview,Draft=submission,Feedback=feedback};}
      else if(i.Question.Type is QuestionType.Single or QuestionType.Multiple or QuestionType.Indefinite){
       var selected=(submission?.OptionIds??[]).Distinct(StringComparer.Ordinal).ToArray();var validIds=i.Question.Options.Select(x=>x.Id).ToHashSet(StringComparer.Ordinal);
       if(selected.Length==0)return E<PracticeUpdateView>("VALIDATION_FAILED","请至少选择一个有效选项");if(selected.Any(x=>!validIds.Contains(x)))return E<PracticeUpdateView>("VALIDATION_FAILED","答案包含无效选项");if(i.Question.Type==QuestionType.Single&&selected.Length!=1)return E<PracticeUpdateView>("VALIDATION_FAILED","单选题必须且只能选择一个选项");
       submission=(submission??new AnswerInput()) with{OptionIds=selected};feedback=Grade(i.Question,submission);i=i with{State=AnswerState.Graded,Draft=submission,Feedback=feedback};
      }else{
       var blankValues=submission?.Blanks;if(blankValues is null||Blanks(i.Question.Stem).Any(x=>!blankValues.TryGetValue(x,out var value)||string.IsNullOrWhiteSpace(value)))return E<PracticeUpdateView>("VALIDATION_FAILED","请填写所有必需空位");feedback=Grade(i.Question,submission);i=i with{State=AnswerState.Graded,Draft=submission,Feedback=feedback};
      }break;
     case PracticeAction.SelfReview:
      if(i.State!=AnswerState.PendingSelfReview||command.Verdict is null)return E<PracticeUpdateView>("VALIDATION_FAILED","当前题目不在待自评状态");var points=i.Question.Answer?.Points??[];var met=(command.MetPointIds??[]).Distinct().ToArray();if(met.Any(x=>points.All(y=>y.Id!=x)))return E<PracticeUpdateView>("VALIDATION_FAILED","包含未知得分点");feedback=new(AnswerState.Graded,command.Verdict==Verdict.Correct,i.Question.Answer,i.Question.Explanation,i.Question.ExplanationMedia??[],met);i=i with{State=AnswerState.Graded,Feedback=feedback};break;
     case PracticeAction.Finish:state="Finished";break;
     default:return E<PracticeUpdateView>("VALIDATION_FAILED","未知练习操作");
    }
    if(command.Action==PracticeAction.Submit || (command.Action==PracticeAction.Skip && items[command.ItemIndex].State!=AnswerState.Skipped))
     i=i with{ActivityUtc=DateTimeOffset.UtcNow};
    items[command.ItemIndex]=i;
    if(meta.ExamDeadlineUtc is { } examDeadline && command.Action==PracticeAction.Finish)
    {
     var submitted=now<examDeadline?now:examDeadline;
     for(var index=0;index<items.Count;index++) items[index]=FinalizeExamItem(items[index],submitted);
     meta=meta with{ExamSubmittedUtc=submitted};
    }
    var streak=AdvanceStreak(meta.CorrectStreak??0,command.Action,feedback?.IsCorrect);
    var next=meta with{Version=meta.Version+1,CurrentIndex=current,State=state,
     CorrectStreak=streak,BestCorrectStreak=Math.Max(meta.BestCorrectStreak??0,streak)};
    q.CommandText="UPDATE meta SET body=$b WHERE id=1";q.Parameters.Clear();q.Parameters.AddWithValue("$b",S(next));q.ExecuteNonQuery();
    IEnumerable<int> changedItems=command.Action switch
    {
     PracticeAction.Finish when meta.ExamDeadlineUtc is not null=>Enumerable.Range(0,items.Count),
     PracticeAction.Navigate or PracticeAction.Finish=>Enumerable.Empty<int>(),
     _=>[command.ItemIndex]
    };
    foreach(var x in changedItems){q.CommandText="UPDATE items SET body=$b WHERE idx=$i";q.Parameters.Clear();q.Parameters.AddWithValue("$b",S(items[x]));q.Parameters.AddWithValue("$i",x);if(q.ExecuteNonQuery()!=1)throw new InvalidDataException("存档题目行在更新期间发生变化");}
    var resultView=new PracticeUpdateView(View(next,items,path),feedback);q.CommandText="INSERT INTO ops(id,request,result) VALUES($id,$r,$v)";q.Parameters.Clear();q.Parameters.AddWithValue("$id",command.OperationId);q.Parameters.AddWithValue("$r",S(command));q.Parameters.AddWithValue("$v",S(resultView));q.ExecuteNonQuery();
    tx.Commit();return Result<PracticeUpdateView>.Ok(resultView);
   }catch(InvalidDataException e){return E<PracticeUpdateView>("DATA_CORRUPT",e.Message,path);}
   catch(SqliteException e){return E<PracticeUpdateView>("SAVE_FAILED","存档读写失败："+e.Message,path);}
    catch(IOException e){return E<PracticeUpdateView>("SAVE_FAILED","存档读写失败："+e.Message,path);}
    catch(UnauthorizedAccessException e){return E<PracticeUpdateView>("SAVE_FAILED","存档读写失败："+e.Message,path);}
  },cancellationToken);
  }

  public Task<Result<WrongAddResult>> AddWrongAsync(string sessionId,IReadOnlyList<string>? questionIds=null,CancellationToken cancellationToken=default){
   lock(gate){
   try{
    var(m,xs)=Load(sessionId);
    if(m.ExamDeadlineUtc!=null&&m.State!=nameof(SessionState.Finished))return Task.FromResult(E<WrongAddResult>("EXAM_IN_PROGRESS","模拟考交卷后才能加入错题本"));
    var wrong=xs.Select((item,index)=>(item,index)).Where(x=>x.item.State==AnswerState.Graded&&x.item.Feedback?.IsCorrect==false&&(questionIds is null||questionIds.Contains(x.item.Question.Id))).ToArray();
    if(questionIds!=null&&questionIds.Any(id=>wrong.All(x=>x.item.Question.Id!=id)))return Task.FromResult(E<WrongAddResult>("VALIDATION_FAILED","所选题目不属于本轮错题"));
    using var c=OpenCatalog();using var tx=c.BeginTransaction();using var q=c.CreateCommand();q.Transaction=tx;var added=0;var distinctAdded=0;
    var hasRemoved = HasRemoved(c,tx);
    var hasManual = HasManualWrong(c,tx);
    foreach(var (item,index) in wrong){
     var alreadyActive=IsQuestionActiveInWrongBook(c,tx,item.Question.Id,hasRemoved,hasManual);
     q.CommandText="INSERT OR IGNORE INTO wrong_entries(question_id,body) VALUES($q,$b)";q.Parameters.Clear();q.Parameters.AddWithValue("$q",item.Question.Id);q.Parameters.AddWithValue("$b",S(item.Question));q.ExecuteNonQuery();
     q.CommandText="INSERT OR IGNORE INTO wrong_details(session_id,question_id,body) VALUES($s,$q,$b)";q.Parameters.Clear();q.Parameters.AddWithValue("$s",m.Id);q.Parameters.AddWithValue("$q",item.Question.Id);q.Parameters.AddWithValue("$b",S(new WrongDetailDto(m.Id,item.Question.Id,item.Question.RevisionId,DateTime.UtcNow,item.Question,item.Feedback?.IsCorrect,item.Draft,m.Title,index){Assets=item.Assets.ToArray(),SourceBank=item.FromWrongBook ? item.SourceBank : new BankDto(m.BankId,m.BankTitle??"")}));
     var detailAdded=q.ExecuteNonQuery();added+=detailAdded;
     if(detailAdded==1 && !alreadyActive)distinctAdded++;
    }
    tx.Commit();return Task.FromResult(Result<WrongAddResult>.Ok(new(distinctAdded,added)));
   }catch(FileNotFoundException){return Task.FromResult(E<WrongAddResult>("NOT_FOUND","存档不存在",sessionId));}
   catch(InvalidDataException e){return Task.FromResult(E<WrongAddResult>("DATA_CORRUPT",e.Message,sessionId));}
   catch(SqliteException e){return Task.FromResult(E<WrongAddResult>("SAVE_FAILED","错题写入失败："+e.Message,sessionId));}
    catch(IOException e){return Task.FromResult(E<WrongAddResult>("SAVE_FAILED","错题写入失败："+e.Message,sessionId));}
    catch(UnauthorizedAccessException e){return Task.FromResult(E<WrongAddResult>("SAVE_FAILED","错题写入失败："+e.Message,sessionId));}
   }
  }
   public Task<Result<Page<WrongDetailDto>>> ListWrongAsync(PageRequest page,CancellationToken cancellationToken=default)=>ListWrongCoreAsync(page,cancellationToken);
 public Task<Result<FavoriteDto>> SetFavoriteAsync(string questionId,bool isFavorite,FavoriteSource source,CancellationToken cancellationToken=default)
 {
  cancellationToken.ThrowIfCancellationRequested();
  if(source is null||!Enum.IsDefined(source.Kind))return Task.FromResult(E<FavoriteDto>("VALIDATION_FAILED","收藏来源无效"));
  if(!U(questionId))return Task.FromResult(E<FavoriteDto>("VALIDATION_FAILED","题目 ID 无效",questionId,"questionId"));
  if(source.Kind==FavoriteSourceKind.Session&&!U(source.Id))return Task.FromResult(E<FavoriteDto>("VALIDATION_FAILED","练习存档 ID 无效",source.Id,"sourceId"));
  using var c=OpenCatalog();
  FavoriteDto? saved=null;
  if(!isFavorite)
  {
   using(var find=c.CreateCommand()){find.CommandText="SELECT body FROM favorites WHERE question_id=$id";find.Parameters.AddWithValue("$id",questionId);var body=find.ExecuteScalar() as string;saved=body is null?null:D<FavoriteDto>(body);}
  }
  QuestionDto? question=null;string? bankTitle=null;
  if(source.Kind==FavoriteSourceKind.Session)
  {
    try{var(_,xs)=Load(source.Id);var item=xs.FirstOrDefault(x=>x.Question.Id==questionId);question=item?.Question;}
    catch(Exception error) when(error is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException or JsonException)
    {return Task.FromResult(E<FavoriteDto>("NOT_FOUND","收藏来源存档不存在或无法读取",source.Id));}
  }
  else foreach(var d in ReadBanks(null)){question=d.Questions.FirstOrDefault(x=>x.Id==questionId);if(question is not null){bankTitle=d.Bank.Title;break;}}
  if(!isFavorite&&saved is not null&&source.Kind==FavoriteSourceKind.Catalog&&question is null)
  {
   using var remove=c.CreateCommand();remove.CommandText="DELETE FROM favorites WHERE question_id=$id";remove.Parameters.AddWithValue("$id",questionId);remove.ExecuteNonQuery();
   return Task.FromResult(Result<FavoriteDto>.Ok(saved with{IsFavorite=false}));
  }
  if(question is null)return Task.FromResult(E<FavoriteDto>("NOT_FOUND","题目或来源不存在"));
  if(!isFavorite&&saved is not null)
  {
   using var remove=c.CreateCommand();remove.CommandText="DELETE FROM favorites WHERE question_id=$id";remove.Parameters.AddWithValue("$id",questionId);remove.ExecuteNonQuery();
   return Task.FromResult(Result<FavoriteDto>.Ok(saved with{IsFavorite=false}));
  }
  var favorite=new FavoriteDto(questionId,isFavorite,question,bankTitle);using var q=c.CreateCommand();
  if(isFavorite){q.CommandText="INSERT INTO favorites(question_id,body) VALUES($id,$b) ON CONFLICT(question_id) DO UPDATE SET body=excluded.body";q.Parameters.AddWithValue("$id",questionId);q.Parameters.AddWithValue("$b",S(favorite));}
  else{q.CommandText="DELETE FROM favorites WHERE question_id=$id";q.Parameters.AddWithValue("$id",questionId);}
  q.ExecuteNonQuery();return Task.FromResult(Result<FavoriteDto>.Ok(favorite));
 }
 public Task<Result<Page<FavoriteDto>>> ListFavoritesAsync(PageRequest page,CancellationToken cancellationToken=default){using var c=OpenCatalog();using var q=c.CreateCommand();q.CommandText="SELECT body FROM favorites ORDER BY rowid DESC";using var r=q.ExecuteReader();var a=new List<FavoriteDto>();while(r.Read())a.Add(D<FavoriteDto>(r.GetString(0)));return Task.FromResult(Result<Page<FavoriteDto>>.Ok(PageOf(a,page)));}
  public Task<Result<StatsDto>> GetStatsAsync(StatsFilter filter,CancellationToken cancellationToken=default){
   try{
    if(filter.From is DateOnly from&&filter.To is DateOnly to&&from>to)return Task.FromResult(E<StatsDto>("VALIDATION_FAILED","统计起始日期不能晚于结束日期"));
    var sessionsList=new List<(SessionMeta,List<SessionItem>)>();
    foreach(var f in Directory.EnumerateFiles(sessions,"*.quizsession",SearchOption.AllDirectories)){cancellationToken.ThrowIfCancellationRequested();try{sessionsList.Add(LoadFromPath(f));}catch{/* One damaged archive does not hide statistics from healthy archives. */}}
    var selected=sessionsList.Where(x=>(filter.BankId==null||x.Item1.BankId==filter.BankId)&&(filter.From==null||DateOnly.Parse(x.Item1.Date)>=filter.From)&&(filter.To==null||DateOnly.Parse(x.Item1.Date)<=filter.To)).Select(x=>x.Item2.Where(item=>filter.Types is null||filter.Types.Count==0||filter.Types.Contains(item.Question.Type)).ToArray()).Where(items=>items.Length>0).ToArray();var qs=selected.SelectMany(x=>x).ToArray();
    return Task.FromResult(Result<StatsDto>.Ok(new(selected.Length,qs.Count(x=>x.State==AnswerState.Graded),qs.Count(x=>x.State==AnswerState.Graded&&x.Feedback?.IsCorrect==true),qs.Count(x=>x.State==AnswerState.Graded&&x.Feedback?.IsCorrect==false),qs.Count(x=>x.State==AnswerState.PendingSelfReview),qs.Count(x=>x.State==AnswerState.Skipped))));
   }catch(OperationCanceledException){throw;}
    catch(IOException e){return Task.FromResult(E<StatsDto>("READ_FAILED","统计数据读取失败："+e.Message));}
    catch(UnauthorizedAccessException e){return Task.FromResult(E<StatsDto>("READ_FAILED","统计数据读取失败："+e.Message));}
  }
 public Task<Result<AppSettings>> GetAsync(CancellationToken cancellationToken=default){using var c=OpenCatalog();using var q=c.CreateCommand();q.CommandText="SELECT body FROM settings WHERE id=1";var val=q.ExecuteScalar() as string;return Task.FromResult(Result<AppSettings>.Ok(val is null?new AppSettings():D<AppSettings>(val)));}
 public Task<Result<AppSettings>> SaveAsync(AppSettings settings,CancellationToken cancellationToken=default){if(settings.Theme is not ("Light" or "Dark"))return Task.FromResult(E<AppSettings>("VALIDATION_FAILED","主题必须为 Light 或 Dark"));using var c=OpenCatalog();using var q=c.CreateCommand();q.CommandText="INSERT INTO settings(id,body) VALUES(1,$b) ON CONFLICT(id) DO UPDATE SET body=excluded.body";q.Parameters.AddWithValue("$b",S(settings));q.ExecuteNonQuery();return Task.FromResult(Result<AppSettings>.Ok(settings));}
}
