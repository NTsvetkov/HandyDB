using JackcessDotNet;

namespace HandyDb.Tests;

public class AccessTests
{
    [Fact]
    public async Task Reads_and_writes_rows()
    {
        var folder = Directory.CreateTempSubdirectory("handy-access-").FullName;
        var file = Path.Combine(folder, "проба.mdb");
        AccessBrowser? browser = null;
        try
        {
            using (var database = Database.Create(file))
            {
                database.CreateTable("Хора", [new ColumnDefinition("id", DataType.Int32) { IsAutoNumber = true }, new ColumnDefinition("име", DataType.Text) { MaxLength = 50 },
                    new ColumnDefinition("пари", DataType.Currency), new ColumnDefinition("активен", DataType.Boolean), new ColumnDefinition("кога", DataType.DateTime)], "id")
                    .Insert(new Row { ["име"] = "О'Нийл", ["пари"] = 1.5m, ["активен"] = true, ["кога"] = new DateTime(2024, 2, 29, 13, 0, 0) });
                database.CreateTable("Дневник", [new ColumnDefinition("текст", DataType.Memo)]);
            }
            browser = new AccessBrowser("Тест", file, allowRows: true);
            Assert.Equal(["Дневник", "Хора"], (await browser.TableNodesAsync())["main"].Select(node => node.Label));
            Assert.Equal([["1", "О'Нийл", "1.5", "1", "2024-02-29 13:00:00"]], (await browser.QueryAsync("main", "SELECT * FROM Хора", default)).Rows);

            var table = new SqlTable(browser, "main", "Хора");
            var columns = await browser.ColumnsAsync(table);
            Assert.Null((await browser.WriteAccessAsync(table, columns)).Reason);
            var log = new SqlTable(browser, "main", "Дневник");
            Assert.NotNull((await browser.WriteAccessAsync(log, await browser.ColumnsAsync(log))).Reason);

            // Записът се сменя и при отворена връзка.
            browser.Writable = false;
            Assert.NotNull((await browser.WriteAccessAsync(table, columns)).Reason);
            browser.Writable = true;
            Assert.Null((await browser.WriteAccessAsync(table, columns)).Reason);

            var added = new DemoRow(new string?[columns.Length], isNew: true);
            added.Set(1, "Мария");
            added.Set(2, "2.25");
            await browser.SaveRowsAsync(table, columns, [added]);
            Assert.Equal((string?[])["2", "Мария", "2.25", "0", null], added.Values);
            added.Set(1, new string('я', 51));
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [added]));
            added.Changes.Clear();
            added.Set(3, "1");
            await browser.SaveRowsAsync(table, columns, [added]);
            await browser.DeleteRowsAsync(table, columns, [new DemoRow(["1", "О'Нийл", "1.5", "1", "2024-02-29 13:00:00"])]);

            // Истинският файл, а не временният, и копието отпреди първия запис.
            using (var database = Database.Open(file, new DatabaseOpenOptions { ReadOnly = true }))
                Assert.Equal((2, "Мария", true), Assert.Single(database.GetTable("Хора").Rows.Select(row => ((int)row["id"]!, (string)row["име"]!, (bool)row["активен"]!))));
            using (var database = Database.Open(browser.BackupPath, new DatabaseOpenOptions { ReadOnly = true }))
                Assert.Equal(1, database.GetTable("Хора").RowCount);
            Assert.Equal(2, Directory.GetFiles(folder).Length);

            // Промяна от друга програма се вижда при следващото четене.
            using (var database = Database.Open(file))
                database.GetTable("Дневник").Insert(new Row { ["текст"] = "отвън" });
            Assert.Equal([["отвън"]], (await browser.QueryAsync("main", "SELECT * FROM Дневник", default)).Rows);
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.PlanDropAsync("main", ["Хора"], default));

            var other = Path.Combine(folder, "друг.db");
            await File.WriteAllBytesAsync(other, []);
            var sqlite = new SqliteBrowser("Друг", other, allowWrites: true);
            var plan = await sqlite.PlanCopyAsync(browser, "main", ["Хора"], "main", default);
            await sqlite.CopyAsync(browser, ["Хора"], plan, withRows: true, new Progress<TransferProgress>(), default);
            Assert.Equal([["Мария"]], (await sqlite.QueryAsync("main", "SELECT име FROM Хора", default)).Rows);
            await browser.DuplicateAsync(other = Path.Combine(folder, "цял.db"));

            // Докато друг държи файла, записът се отказва. Съдържанието на база с парола не минава през диска.
            var secret = new AccessBrowser("Тайна", file, "парола", allowRows: true);
            var files = Directory.GetFiles(AppFolder.File("access")).Length;
            var hidden = new SqlTable(secret, "main", "Хора");
            var row = new DemoRow((await secret.PageAsync(hidden, columns, null, false, 10, 0, null, fullValues: true)).Rows[0]);
            row.Set(1, "Нова");
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                await Assert.ThrowsAsync<InvalidOperationException>(() => secret.SaveRowsAsync(hidden, columns, [row]));
            await secret.SaveRowsAsync(hidden, columns, [row]);
            plan = await sqlite.PlanCopyAsync(secret, "main", ["Хора"], "main", default);
            await sqlite.CopyAsync(secret, ["Хора"], plan, withRows: true, new Progress<TransferProgress>(), default);
            Assert.Equal([["Нова"]], (await sqlite.QueryAsync("main", "SELECT име FROM Хора", default)).Rows);
            Assert.Equal(files, Directory.GetFiles(AppFolder.File("access")).Length);
            secret.Disconnect();
            Assert.Equal([["отвън"]], (await new SqliteBrowser("Цял", other).QueryAsync("main", "SELECT * FROM Дневник", default)).Rows);
        }
        finally
        {
            browser?.Disconnect();
            Directory.Delete(folder, recursive: true);
        }
    }
}
