using Microsoft.Data.Sqlite;

namespace HandyDb.Tests;

public sealed class ExportDestinationTests
{
    [Fact]
    public async Task Read_only_exports_cannot_replace_the_database_or_its_journal()
    {
        var folder = Directory.CreateTempSubdirectory("handy-export-");
        var path = Path.Combine(folder.FullName, "local.db");
        var browser = new SqliteBrowser("test", path, allowWrites: false);
        try
        {
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString))
            {
                await connection.OpenAsync();
                await using var create = connection.CreateCommand();
                create.CommandText = "CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(5)";
                await create.ExecuteNonQueryAsync();
            }
            var before = File.ReadAllBytes(path);
            var table = new SqlTable(browser, "main", "t");
            var columns = await browser.ColumnsAsync(table);
            var progress = new Progress<long>();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                browser.ExportAsync(table, columns, null, false, null, ',', path, progress, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                browser.ExportAsync("main", "SELECT id FROM t", ',', Path.Combine(folder.FullName, ".", "local.db"), progress, default));
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                Assert.Throws<InvalidOperationException>(() => browser.CheckOutputPath(path + suffix));
            if (!OperatingSystem.IsWindows())
            {
                var link = File.CreateSymbolicLink(path + ".link", path);
                Assert.Throws<InvalidOperationException>(() => browser.CheckOutputPath(link.FullName));
                Assert.Throws<InvalidOperationException>(() => new SqliteBrowser("link", link.FullName).CheckOutputPath(path));
            }
            Assert.Equal(1, await browser.ExportAsync("main", "SELECT id FROM t", ',', path + ".csv", progress, default));
            Assert.Equal(["id", "5"], File.ReadAllLines(path + ".csv"));
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally
        {
            browser.Disconnect();
            folder.Delete(true);
        }
    }
}
