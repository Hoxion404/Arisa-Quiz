using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
 static string NormalizeCatalogTitle(string value)=>value.Trim().Normalize(NormalizationForm.FormC);

 static string StableGroupId(string normalizedTitle)
 {
  var bytes=SHA256.HashData(Encoding.UTF8.GetBytes("QuizApp.LegacyGroup\0"+normalizedTitle));
  bytes[6]=(byte)((bytes[6]&0x0f)|0x50);
  bytes[8]=(byte)((bytes[8]&0x3f)|0x80);
  return new Guid(bytes.AsSpan(0,16)).ToString("D");
 }

 static void InitializeCatalogV3(SqliteConnection c,SqliteTransaction tx)
 {
  using(var schema=c.CreateCommand())
  {
   schema.Transaction=tx;
   schema.CommandText="CREATE TABLE IF NOT EXISTS catalog_groups(id TEXT PRIMARY KEY,title TEXT NOT NULL,ordinal INTEGER NOT NULL);CREATE TABLE IF NOT EXISTS bank_placements(bank_id TEXT PRIMARY KEY REFERENCES banks(id) ON DELETE CASCADE,group_id TEXT NULL REFERENCES catalog_groups(id),ordinal INTEGER NOT NULL);CREATE TABLE IF NOT EXISTS catalog_meta(id INTEGER PRIMARY KEY CHECK(id=1),revision INTEGER NOT NULL CHECK(revision>=0));CREATE TABLE IF NOT EXISTS catalog_operations(operation_id TEXT PRIMARY KEY,request_hash TEXT NOT NULL,result TEXT NOT NULL);CREATE TABLE IF NOT EXISTS catalog_identities(id TEXT NOT NULL,kind TEXT NOT NULL,owner_bank_id TEXT NULL,PRIMARY KEY(id,kind));CREATE UNIQUE INDEX IF NOT EXISTS catalog_group_title ON catalog_groups(title);CREATE INDEX IF NOT EXISTS bank_placement_order ON bank_placements(group_id,ordinal,bank_id);INSERT OR IGNORE INTO catalog_meta(id,revision) VALUES(1,0)";
   schema.ExecuteNonQuery();
  }

  long placementCount;
  using(var count=c.CreateCommand()){count.Transaction=tx;count.CommandText="SELECT COUNT(*) FROM bank_placements";placementCount=Convert.ToInt64(count.ExecuteScalar());}
  if(placementCount==0)
  {
   var banks=new List<(string Id,BankDocument Document)>();
   using(var read=c.CreateCommand())
   {
    read.Transaction=tx;read.CommandText="SELECT id,body FROM banks ORDER BY rowid";using var r=read.ExecuteReader();
    while(r.Read())banks.Add((r.GetString(0),D<BankDocument>(r.GetString(1))));
   }
   var groups=new Dictionary<string,(string Id,int Order)>(StringComparer.Ordinal);
   var nextByParent=new Dictionary<string,int>(StringComparer.Ordinal);
   foreach(var (bankId,document) in banks)
   {
    var title=string.IsNullOrWhiteSpace(document.Bank.GroupTitle)?null:NormalizeCatalogTitle(document.Bank.GroupTitle);
    string? groupId=null;
    if(title is not null)
    {
     if(!groups.TryGetValue(title,out var entry))
     {
      groupId=StableGroupId(title);entry=(groupId,groups.Count);groups.Add(title,entry);
      using var addGroup=c.CreateCommand();addGroup.Transaction=tx;addGroup.CommandText="INSERT INTO catalog_groups(id,title,ordinal) VALUES($id,$title,$order)";addGroup.Parameters.AddWithValue("$id",entry.Id);addGroup.Parameters.AddWithValue("$title",title);addGroup.Parameters.AddWithValue("$order",entry.Order);addGroup.ExecuteNonQuery();
     }
     else groupId=entry.Id;
    }
    var parent=groupId??"<root>";var order=nextByParent.GetValueOrDefault(parent);nextByParent[parent]=order+1;
    using var add=c.CreateCommand();add.Transaction=tx;add.CommandText="INSERT INTO bank_placements(bank_id,group_id,ordinal) VALUES($bank,$group,$order)";add.Parameters.AddWithValue("$bank",bankId);add.Parameters.AddWithValue("$group",(object?)groupId??DBNull.Value);add.Parameters.AddWithValue("$order",order);add.ExecuteNonQuery();
   }
  }
  ValidateCatalogData(c,tx);RebuildCatalogIdentityIndex(c,tx);
 }

 static void ValidateCatalogSchema(SqliteConnection c)=>ValidateCatalogSchema(c,null,true);

 static void ValidateCatalogSchema(SqliteConnection c,SqliteTransaction? tx,bool validateTrashPayloads=true)
 {
  ValidateLegacyCatalogSchema(c,tx);
  var required=new (string Table,string[] Columns)[]{
   ("catalog_groups",["id","title","ordinal"]),
   ("bank_placements",["bank_id","group_id","ordinal"]),
   ("catalog_meta",["id","revision"]),
   ("catalog_operations",["operation_id","request_hash","result"]),
   ("catalog_identities",["id","kind","owner_bank_id"]),
   ("catalog_trash",["batch_id","deleted_utc","scope","payload"]),
   ("catalog_trash_ids",["id","kind","batch_id","owner_bank_id","array_slot"])
  };
  var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
   using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT name FROM sqlite_master WHERE type='table'";using var r=q.ExecuteReader();while(r.Read())found.Add(r.GetString(0));}
  foreach(var item in required)
  {
   if(!found.Contains(item.Table))throw new InvalidDataException($"目录库缺少必需数据表 {item.Table}，数据库版本保持不变。");
   var columns=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText=$"PRAGMA table_info(\"{item.Table}\")";using var r=q.ExecuteReader();while(r.Read())columns.Add(r.GetString(1));}
   var missing=item.Columns.Where(x=>!columns.Contains(x)).ToArray();
   if(missing.Length>0)throw new InvalidDataException($"目录库表 {item.Table} 缺少必需列 {string.Join(", ",missing)}，数据库版本保持不变。");
  }
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT 1 FROM sqlite_master WHERE type='index' AND name='catalog_trash_ids_batch'";if(q.ExecuteScalar() is null)throw new InvalidDataException("目录库缺少回收站批次索引");}
   ValidateCatalogData(c,tx);ValidateCatalogIdentityIndex(c,tx);ValidateCatalogTrashData(c,tx,validateTrashPayloads);
 }

 static void EnsureCatalogIdentityIndexSchema(SqliteConnection c,SqliteTransaction tx)
 {
  var exists=false;using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='catalog_identities'";exists=q.ExecuteScalar() is not null;}
  if(!exists)return;
  var primaryKey=new List<(int Order,string Name)>();var columns=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="PRAGMA table_info(\"catalog_identities\")";using var r=q.ExecuteReader();while(r.Read()){var name=r.GetString(1);columns.Add(name);var order=r.GetInt32(5);if(order>0)primaryKey.Add((order,name));}}
  if(!new[]{"id","kind","owner_bank_id"}.All(columns.Contains))return;
  if(primaryKey.OrderBy(x=>x.Order).Select(x=>x.Name).SequenceEqual(new[]{"id","kind"},StringComparer.OrdinalIgnoreCase))return;
  using(var replace=c.CreateCommand())
  {
   replace.Transaction=tx;
   replace.CommandText="DROP TABLE catalog_identities;CREATE TABLE catalog_identities(id TEXT NOT NULL,kind TEXT NOT NULL,owner_bank_id TEXT NULL,PRIMARY KEY(id,kind))";
   replace.ExecuteNonQuery();
  }
  RebuildCatalogIdentityIndex(c,tx);
 }

 static void CreateCatalogV4Tables(SqliteConnection c,SqliteTransaction tx)
 {
  using var q=c.CreateCommand();q.Transaction=tx;
  q.CommandText="CREATE TABLE IF NOT EXISTS catalog_trash(batch_id TEXT PRIMARY KEY,deleted_utc TEXT NOT NULL,scope TEXT NOT NULL,payload TEXT NOT NULL);CREATE TABLE IF NOT EXISTS catalog_trash_ids(id TEXT NOT NULL CHECK(length(id)>0),kind TEXT NOT NULL CHECK(kind IN ('Group','Bank','Chapter','Question')),batch_id TEXT NOT NULL REFERENCES catalog_trash(batch_id) ON DELETE CASCADE,owner_bank_id TEXT NULL,array_slot INTEGER NULL CHECK(array_slot IS NULL OR array_slot>=0),PRIMARY KEY(id,kind));CREATE INDEX IF NOT EXISTS catalog_trash_ids_batch ON catalog_trash_ids(batch_id);CREATE INDEX IF NOT EXISTS catalog_trash_ids_owner_slot ON catalog_trash_ids(owner_bank_id,kind,array_slot)";
  q.ExecuteNonQuery();
 }

 static List<(string Id,string Kind,string? Owner)> CurrentCatalogIdentities(SqliteConnection c,SqliteTransaction? tx)
 {
  var identities=new List<(string Id,string Kind,string? Owner)>();
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT id FROM catalog_groups ORDER BY id";using var r=q.ExecuteReader();while(r.Read())identities.Add((r.GetString(0),"Group",null));}
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,body FROM banks ORDER BY id";using var r=q.ExecuteReader();while(r.Read()){var bankId=r.GetString(0);var document=D<BankDocument>(r.GetString(1));identities.Add((bankId,"Bank",null));foreach(var chapter in document.Chapters)identities.Add((chapter.Id,"Chapter",bankId));foreach(var question in document.Questions)identities.Add((question.Id,"Question",bankId));}
  }
  return identities;
 }

 static void RebuildCatalogIdentityIndex(SqliteConnection c,SqliteTransaction tx)
 {
  ValidateCatalogData(c,tx);var identities=CurrentCatalogIdentities(c,tx);if(identities.Select(x=>(x.Id,x.Kind)).Distinct().Count()!=identities.Count)throw new InvalidDataException("目录同类全局身份 ID 重复");EnsureCatalogTrashIdentityExclusivity(c,tx,identities);
   long indexedCount;using(var count=c.CreateCommand()){count.Transaction=tx;count.CommandText="SELECT COUNT(*) FROM catalog_identities";indexedCount=Convert.ToInt64(count.ExecuteScalar());}
   using(var clear=c.CreateCommand()){clear.Transaction=tx;clear.CommandText="DELETE FROM catalog_identities";if(clear.ExecuteNonQuery()!=indexedCount)throw new IOException("目录身份索引清理行数不符");}
   foreach(var identity in identities){using var add=c.CreateCommand();add.Transaction=tx;add.CommandText="INSERT INTO catalog_identities(id,kind,owner_bank_id) VALUES($id,$kind,$owner)";add.Parameters.AddWithValue("$id",identity.Id);add.Parameters.AddWithValue("$kind",identity.Kind);add.Parameters.AddWithValue("$owner",(object?)identity.Owner??DBNull.Value);if(add.ExecuteNonQuery()!=1)throw new IOException("目录身份索引写入行数不符");}
 }

 static void ValidateCatalogIdentityIndex(SqliteConnection c,SqliteTransaction? tx=null)
 {
  var expected=CurrentCatalogIdentities(c,tx).ToDictionary(x=>(x.Id,x.Kind),x=>x.Owner);var found=new Dictionary<(string Id,string Kind),string?>();
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT id,kind,owner_bank_id FROM catalog_identities";using var r=q.ExecuteReader();while(r.Read()){var id=r.GetString(0);var kind=r.GetString(1);var owner=r.IsDBNull(2)?null:r.GetString(2);if(!found.TryAdd((id,kind),owner))throw new InvalidDataException("目录身份索引包含重复 ID");}}
  if(expected.Count!=found.Count||expected.Any(x=>!found.TryGetValue(x.Key,out var value)||value!=x.Value))throw new InvalidDataException("目录全局身份索引与题库内容不一致");
 }

 static void ValidateCatalogData(SqliteConnection c,SqliteTransaction? tx)
 {
  var ids=new HashSet<(string Id,string Kind)>();
  void AddIdentity(string? id,string kind,string location){if(!U(id)||!ids.Add((id!,kind)))throw new InvalidDataException($"目录同类全局身份无效或重复：{location}");}
  long revision;
  using(var q=c.CreateCommand()){q.Transaction=tx;q.CommandText="SELECT revision FROM catalog_meta WHERE id=1";var value=q.ExecuteScalar();if(value is null)throw new InvalidDataException("目录结构版本缺失");revision=Convert.ToInt64(value);if(revision<0)throw new InvalidDataException("目录结构版本无效");}
  var groups=new Dictionary<string,string>(StringComparer.Ordinal);var groupOrders=new HashSet<int>();
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,title,ordinal FROM catalog_groups ORDER BY ordinal,id";using var r=q.ExecuteReader();
   while(r.Read()){var id=r.GetString(0);var title=r.GetString(1);var order=r.GetInt32(2);AddIdentity(id,"Group","组");if(string.IsNullOrWhiteSpace(title)||NormalizeCatalogTitle(title)!=title||order<0||!groupOrders.Add(order)||!groups.TryAdd(id,title))throw new InvalidDataException("目录组名称、ID 或顺序无效");}
  }
  var placements=new Dictionary<string,(string? Group,int Order)>(StringComparer.Ordinal);
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT bank_id,group_id,ordinal FROM bank_placements ORDER BY group_id,ordinal,bank_id";using var r=q.ExecuteReader();
   while(r.Read()){var id=r.GetString(0);var group=r.IsDBNull(1)?null:r.GetString(1);var order=r.GetInt32(2);if(!U(id)||order<0||group is not null&&!groups.ContainsKey(group)||!placements.TryAdd(id,(group,order)))throw new InvalidDataException("题库目录位置无效或重复");}
  }
  var siblingOrders=new HashSet<string>(StringComparer.Ordinal);
  foreach(var (bankId,placement) in placements){var key=(placement.Group??"<root>")+"\0"+placement.Order.ToString(System.Globalization.CultureInfo.InvariantCulture);if(!siblingOrders.Add(key))throw new InvalidDataException("同级题库目录位置重复");}
  var bankCount=0;
  using(var q=c.CreateCommand())
  {
   q.Transaction=tx;q.CommandText="SELECT id,body FROM banks ORDER BY id";using var r=q.ExecuteReader();
   while(r.Read())
   {
    bankCount++;var bankId=r.GetString(0);AddIdentity(bankId,"Bank","题库");var document=D<BankDocument>(r.GetString(1));
    if(document.Bank is null||document.Bank.Id!=bankId)throw new InvalidDataException("题库行 ID 与 BankDocument 身份不一致");
    var issues=Validate(document,bankId,allowUndefinedQuestionTypes:true);if(issues.Count>0)throw new InvalidDataException($"题库 {bankId} 无法迁移：{issues[0].Message}");
    if(!placements.TryGetValue(bankId,out var placement))throw new InvalidDataException($"题库 {bankId} 缺少目录位置");
    var bodyGroup=string.IsNullOrWhiteSpace(document.Bank.GroupTitle)?null:NormalizeCatalogTitle(document.Bank.GroupTitle);
    if(placement.Group is null&&bodyGroup is not null||placement.Group is not null&&(bodyGroup is null||!groups.TryGetValue(placement.Group,out var groupTitle)||bodyGroup!=groupTitle))throw new InvalidDataException($"题库 {bankId} 的旧分组名称与目录位置不一致");
    foreach(var chapter in document.Chapters)AddIdentity(chapter.Id,"Chapter","章节");
    foreach(var question in document.Questions)AddIdentity(question.Id,"Question","题目");
   }
  }
  if(bankCount!=placements.Count)throw new InvalidDataException("题库目录位置含孤立记录");
 }

 static long CatalogRevision(SqliteConnection c,SqliteTransaction? tx=null)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="SELECT revision FROM catalog_meta WHERE id=1";return Convert.ToInt64(q.ExecuteScalar());
 }

 static void SetCatalogRevision(SqliteConnection c,SqliteTransaction tx,long revision)
 {
  using var q=c.CreateCommand();q.Transaction=tx;q.CommandText="UPDATE catalog_meta SET revision=$revision WHERE id=1";q.Parameters.AddWithValue("$revision",revision);if(q.ExecuteNonQuery()!=1)throw new InvalidDataException("目录结构版本记录缺失");
 }
}
