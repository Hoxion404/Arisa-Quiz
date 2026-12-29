using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using QuizApp.Contracts;

namespace QuizApp.Core;

internal sealed partial class Services
{
    public Task<Result<string>> ExportDataAsync(string path, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        string? temporaryZip = null;
        string? snapshot = null;
        try
        {
            var destination = Path.GetFullPath(path);
            var dataRoot = Path.GetDirectoryName(catalog)!;
            var relative = Path.GetRelativePath(dataRoot, destination);
            if (Path.GetExtension(destination).ToLowerInvariant() != ".zip" || !Path.IsPathRooted(relative)
                && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return E<string>("VALIDATION_FAILED", "请选择数据目录之外的 ZIP 文件。", destination);

            temporaryZip = Path.Combine(Path.GetDirectoryName(destination)!, $".arisa-export-{Guid.NewGuid():N}.tmp");
            snapshot = Path.Combine(Path.GetTempPath(), $"arisa-snapshot-{Guid.NewGuid():N}.sqlite");
            using (var archive = ZipFile.Open(temporaryZip, ZipArchiveMode.Create, Encoding.UTF8))
            {
                using (var source = OpenCatalog()) AddDatabaseSnapshot(source, archive, "ArisaQuizData/catalog.sqlite", snapshot);
                foreach (var session in DataFiles(sessions, "*.quizsession"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var source = new SqliteConnection(new SqliteConnectionStringBuilder
                        { DataSource = session, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                    source.Open();
                    AddDatabaseSnapshot(source, archive, "ArisaQuizData/sessions/" + PackagePath(sessions, session), snapshot);
                }
                foreach (var stage in DataFiles(stages, "*.json"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(stage, "ArisaQuizData/staging/" + PackagePath(stages, stage));
                }
                using var instructions = new StreamWriter(archive.CreateEntry("README.txt").Open(), new UTF8Encoding(true));
                instructions.WriteLine("""
                    Arisa Quiz · data export / 数据整合包 / データパッケージ

                    解压到新文件夹。安装同版本或更新版 Arisa Quiz，然后运行：
                    QuizApp.exe --data-dir "完整路径\ArisaQuizData"
                    导出时保存的是当时的数据快照。其他设备上的后续改动需要再次手动导出传输。

                    Extract to a new folder. Install the same or a newer Arisa Quiz release and run:
                    QuizApp.exe --data-dir "FULL_PATH\ArisaQuizData"
                    The archive is a snapshot. Export again to transfer later changes manually.

                    新しいフォルダーに展開し、同じバージョン以降の Arisa Quiz で起動します。
                    QuizApp.exe --data-dir "フルパス\ArisaQuizData"
                    このパッケージは作成時点のデータです。変更を移す場合は再度エクスポートしてください。
                    """);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryZip, destination, overwrite: true);
            temporaryZip = null;
            return Result<string>.Ok(destination);
        }
        catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException or ArgumentException)
        {
            return E<string>("EXPORT_FAILED", error.Message, path);
        }
        finally
        {
            if (temporaryZip is not null) TryDelete(temporaryZip);
            if (snapshot is not null) TryDelete(snapshot);
        }
    }, cancellationToken);

    private static IEnumerable<string> DataFiles(string directory, string pattern) => Directory.EnumerateFiles(directory, pattern,
        new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint });

    private static string PackagePath(string directory, string file) => Path.GetRelativePath(directory, file).Replace('\\', '/');

    private static void AddDatabaseSnapshot(SqliteConnection source, ZipArchive archive, string entry, string snapshot)
    {
        if (File.Exists(snapshot)) File.Delete(snapshot);
        using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Pooling = false }.ToString()))
        {
            copy.Open();
            source.BackupDatabase(copy);
        }
        archive.CreateEntryFromFile(snapshot, entry);
    }
}
