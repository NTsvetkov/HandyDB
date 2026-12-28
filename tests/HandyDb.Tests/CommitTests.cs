using JackcessDotNet;

namespace HandyDb.Tests;

/// <summary>Много редове с един запис: изтрити, променени и нови в една транзакция.</summary>
// Един след друг: сменят структурата в една и съща база на SQL Server и иначе се заключват взаимно.
[Collection("SQL Server")]
public sealed class CommitTests
{
    [Theory]
    [Trait("Category", "Database")]
    [InlineData("mariadb")]
    [InlineData("mysql")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("sqlite")]
    [InlineData("firebird")]
    [InlineData("firebird25")]
    public async Task All_rows_go_together(string kind)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var (browser, schema) = await RoutineTests.OpenAsync(kind);
        async Task Run(string sql)
        {
            var problems = new List<string>();
            var run = await browser.ExecuteAsync(schema, SqlScript.Plan(sql, browser.Dialect), new Problems(problems), default);
            Assert.False(run.Failed, run.Summary + string.Join(' ', problems));
        }
        async Task Clean()
        {
            foreach (var name in new[] { "commit_rows", "commit_tree", "commit_loose", "commit_held", "commit_journal" })
                try
                {
                    await browser.ExecuteAsync(schema, SqlScript.Plan("DROP TABLE " + name, browser.Dialect), new Problems([]), default);
                }
                catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException)
                {
                }
        }
        async Task<(SqlTable, SqlColumn[], DemoRow[])> Load(string name)
        {
            var table = new SqlTable(browser, schema, kind.StartsWith("firebird", StringComparison.Ordinal) ? name.ToUpperInvariant() : name);
            var columns = await browser.ColumnsAsync(table);
            return (table, columns, [.. (await browser.PageAsync(table, columns, null, false, 100, 0, null, fullValues: true)).Rows.Select(values => new DemoRow(values))]);
        }
        static DemoRow New(params string?[] values)
        {
            var row = new DemoRow(new string?[values.Length], isNew: true);
            for (var i = 0; i < values.Length; i++)
                row.Set(i, values[i]);
            return row;
        }
        async Task<string[]> Stored(string name) => [.. (await Load(name)).Item3.Select(row => string.Join(' ', row.Values.Select(value => value ?? "-")))];

        await Clean();
        try
        {
            await Run("CREATE TABLE commit_rows (id INT NOT NULL PRIMARY KEY, parent INT, code VARCHAR(10) UNIQUE, low INT, high INT, " +
                "FOREIGN KEY (parent) REFERENCES commit_rows (id), CHECK (low <= high))");
            foreach (var row in new[] { "1, NULL, 'a', 1, 2", "2, 1, 'b', 1, 2", "3, NULL, 'c', 1, 2", "6, NULL, 'f', 1, 2" })
                await Run($"INSERT INTO commit_rows VALUES ({row})");

            // Грешка в последния ред връща и изтритото, и промененото преди него.
            var (table, columns, rows) = await Load("commit_rows");
            rows[3].Set(2, "друго");
            var bad = New("7", null, "g", "5", "4");
            var batch = new RowBatch([rows[1]], [bad, rows[3]]);
            await Assert.ThrowsAnyAsync<Exception>(() => browser.WriteRowsAsync(table, columns, batch));
            Assert.Same(bad, batch.Failed);
            Assert.True(bad.IsNew && rows[3].IsDirty);
            string[] before = ["1 - a 1 2", "2 1 b 1 2", "3 - c 1 2", "6 - f 1 2"];
            Assert.Equal(before, await Stored("commit_rows"));

            // Родителят е преди детето си и при изтриване, и при добавяне. Ред 3 взима стойността на изтрит, а ред 6 тази на ред 3.
            rows[3].Set(2, "c");
            rows[2].Set(2, "a");
            rows[2].Set(1, "4");
            // Двете колони са свързани с CHECK и всяка поотделно би била отказана.
            rows[2].Set(3, "10");
            rows[2].Set(4, "20");
            var (child, parent) = (New("5", "4", "e", "1", "2"), New("4", null, "d", "1", "2"));
            batch = new RowBatch([rows[0], rows[1]], [rows[3], rows[2], child, parent]);
            await browser.WriteRowsAsync(table, columns, batch);
            Assert.Equal(["3 4 a 10 20", "4 - d 1 2", "5 4 e 1 2", "6 - c 1 2"], await Stored("commit_rows"));
            Assert.All(batch.Saved, row => Assert.False(row.IsDirty));

            // Ред, променен междувременно, спира всичко. Разменени уникални стойности също.
            (table, columns, rows) = await Load("commit_rows");
            await Run("UPDATE commit_rows SET high = 99 WHERE id = 6");
            rows[3].Set(3, "0");
            batch = new RowBatch([rows[2]], [rows[3], New("8", null, "h", "1", "2")]);
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => browser.WriteRowsAsync(table, columns, batch));
            Assert.Same(rows[3], batch.Failed);
            (table, columns, rows) = await Load("commit_rows");
            rows[1].Set(2, "e");
            rows[2].Set(2, "d");
            batch = new RowBatch([rows[3]], [rows[1], rows[2]]);
            await Assert.ThrowsAnyAsync<Exception>(() => browser.WriteRowsAsync(table, columns, batch));
            Assert.Equal(["3 4 a 10 20", "4 - d 1 2", "5 4 e 1 2", "6 - c 1 99"], await Stored("commit_rows"));

            // SQL Server не допуска такава връзка на таблицата със самата нея.
            if (kind == "sqlserver")
                return;
            // Базата сама изтрива децата заедно с родителя, а те също са отбелязани.
            await Run("CREATE TABLE commit_tree (id INT NOT NULL PRIMARY KEY, parent INT, FOREIGN KEY (parent) REFERENCES commit_tree (id) ON DELETE CASCADE)");
            foreach (var row in new[] { "1, NULL", "2, 1", "3, 2", "4, NULL" })
                await Run($"INSERT INTO commit_tree VALUES ({row})");
            (table, columns, rows) = await Load("commit_tree");
            await browser.WriteRowsAsync(table, columns, new(rows[..3], [New("9", "4")]));
            Assert.Equal(["4 -", "9 4"], await Stored("commit_tree"));
            // Отдавна изтрит ред не минава за изтрит заедно с друг.
            (_, _, rows) = await Load("commit_tree");
            await Run("DELETE FROM commit_tree WHERE id = 9");
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => browser.WriteRowsAsync(table, columns, new(rows, [])));
            Assert.Equal(["4 -"], await Stored("commit_tree"));

            // Изтриването на родителя променя децата му, но и те се изтриват. Ред 5 сочи към следващ, а 6 и 7 един към друг.
            await Run("CREATE TABLE commit_loose (id INT NOT NULL PRIMARY KEY, parent INT, FOREIGN KEY (parent) REFERENCES commit_loose (id) ON DELETE SET NULL)");
            foreach (var row in new[] { "1, NULL", "2, 1", "3, 2", "4, NULL", "8, 4", "5, 8", "6, NULL", "7, 6" })
                await Run($"INSERT INTO commit_loose VALUES ({row})");
            await Run("UPDATE commit_loose SET parent = 7 WHERE id = 6");
            (table, columns, rows) = await Load("commit_loose");
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => browser.WriteRowsAsync(table, columns, new([rows[5], rows[6]], [])));
            Assert.Equal(8, (await Stored("commit_loose")).Length);
            await browser.WriteRowsAsync(table, columns, new([rows[0], rows[1], rows[2], rows[4], rows[3], rows[7]], []));
            Assert.Equal(["6 7", "7 6"], await Stored("commit_loose"));

            // Ред 1 променя 2, а 3 не пуска 2. Минава само 3, 2, 1.
            await Run($"CREATE TABLE commit_held (id INT NOT NULL PRIMARY KEY, parent INT, holder INT, FOREIGN KEY (parent) REFERENCES commit_held (id) ON DELETE SET NULL, FOREIGN KEY (holder) REFERENCES commit_held (id){(kind.StartsWith("firebird", StringComparison.Ordinal) ? "" : " ON DELETE RESTRICT")})");
            foreach (var row in new[] { "1, NULL, NULL", "2, 1, NULL", "3, NULL, 2" })
                await Run($"INSERT INTO commit_held VALUES ({row})");
            (table, columns, rows) = await Load("commit_held");
            await browser.WriteRowsAsync(table, columns, new(rows, []));
            Assert.Empty(await Stored("commit_held"));

            if (kind == "sqlite")
            {
                // Родителите са ту преди, ту след децата си, а няколко пренареждания стигат за всички.
                await Run("DELETE FROM commit_loose");
                await Run("INSERT INTO commit_loose WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 88) SELECT i, CASE WHEN i BETWEEN 23 AND 44 THEN i - 22 WHEN i BETWEEN 45 AND 66 THEN i + 22 END FROM n");
                (table, columns, rows) = await Load("commit_loose");
                Assert.Equal(88, rows.Length);
                await browser.WriteRowsAsync(table, columns, new(rows, []));
                Assert.Empty(await Stored("commit_loose"));

                // Тригер, който сменя ключа на другия ред, не минава за изтриване.
                await Run("INSERT INTO commit_loose VALUES (1, NULL), (2, NULL)");
                await Run("CREATE TRIGGER commit_key AFTER DELETE ON commit_loose BEGIN UPDATE commit_loose SET id = id + 10; END");
                (_, _, rows) = await Load("commit_loose");
                await Assert.ThrowsAnyAsync<InvalidOperationException>(() => browser.WriteRowsAsync(table, columns, new(rows, [])));
                Assert.Equal(["1 -", "2 -"], await Stored("commit_loose"));
            }
            if (kind is not ("mariadb" or "mysql"))
                return;
            // Записаното от тригер в MyISAM остава. Не бива нито да се повтори, нито да се премълчи.
            await Run("CREATE TABLE commit_journal (id INT) ENGINE=MyISAM");
            await Run("CREATE TRIGGER commit_log AFTER INSERT ON commit_tree FOR EACH ROW INSERT INTO commit_journal VALUES (NEW.id)");
            (table, columns, _) = await Load("commit_tree");
            await Assert.ThrowsAsync<LeftoverException>(() => browser.WriteRowsAsync(table, columns, new([], [New("20", null), New("4", null)])));
            Assert.Equal(["4 -"], await Stored("commit_tree"));
            Assert.Equal("1", (await browser.QueryAsync(schema, "SELECT COUNT(*) FROM commit_journal", default)).Rows[0][0]);

            // Прекъсната връзка: не се вижда какво е отменено. После и сървър, който брои предупрежденията, без да ги показва.
            await Run("CREATE TRIGGER commit_wait BEFORE INSERT ON commit_tree FOR EACH ROW SET @waited = IF(NEW.id = 22, SLEEP(20), 0)");
            var broken = Assert.ThrowsAsync<UnconfirmedRollbackException>(() => browser.WriteRowsAsync(table, columns, new([], [New("21", null), New("22", null)])));
            // Само връзката на този запис: заявката ѝ или тригерът споменават имена, които другите тестове нямат.
            string?[][] waiting;
            var started = System.Diagnostics.Stopwatch.StartNew();
            do
                waiting = (await browser.QueryAsync(schema, $"SELECT ID FROM information_schema.PROCESSLIST WHERE STATE = 'User sleep' AND DB = '{schema}' AND (INFO LIKE '%commit_tree%' OR INFO LIKE '%@waited%')", default)).Rows;
            while (waiting.Length == 0 && !broken.IsCompleted && started.Elapsed < TimeSpan.FromSeconds(10));
            await Run("KILL " + Assert.Single(waiting)[0]);
            await broken;
            await Run("DROP TRIGGER commit_wait");
            await Run("CREATE TRIGGER commit_wait BEFORE INSERT ON commit_tree FOR EACH ROW SET SESSION max_error_count = 0");
            await Assert.ThrowsAsync<UnconfirmedRollbackException>(() => browser.WriteRowsAsync(table, columns, new([], [New("23", null), New("4", null)])));
            Assert.Equal(["4 -"], await Stored("commit_tree"));
            Assert.Equal("3", (await browser.QueryAsync(schema, "SELECT COUNT(*) FROM commit_journal", default)).Rows[0][0]);
        }
        finally
        {
            await Clean();
            browser.Disconnect();
            if (browser is SqliteBrowser { FilePath: var file })
                File.Delete(file);
        }
    }

    private sealed class Problems(List<string> found) : IProgress<SqlStepResult>
    {
        public void Report(SqlStepResult value) => found.Add(value.ToString());
    }

    [Fact]
    public async Task All_rows_go_together_in_access()
    {
        var folder = Directory.CreateTempSubdirectory("handy-commit-").FullName;
        AccessBrowser? browser = null;
        try
        {
            var file = Path.Combine(folder, "проба.mdb");
            using (var database = Database.Create(file))
            {
                var made = database.CreateTable("Хора", [new ColumnDefinition("id", DataType.Int32), new ColumnDefinition("име", DataType.Text) { MaxLength = 5 }], "id");
                foreach (var id in new[] { 1, 2, 3 })
                    made.Insert(new Row { ["id"] = id, ["име"] = "и" + id });
            }
            browser = new AccessBrowser("Тест", file, allowRows: true);
            var table = new SqlTable(browser, "main", "Хора");
            var columns = await browser.ColumnsAsync(table);
            async Task<DemoRow[]> Load() => [.. (await browser.PageAsync(table, columns, null, false, 10, 0, null, fullValues: true)).Rows.Select(values => new DemoRow(values))];
            var rows = await Load();
            rows[1].Set(1, "нов");
            var added = new DemoRow(new string?[2], isNew: true);
            added.Set(0, "1");
            added.Set(1, "твърде дълго");
            var batch = new RowBatch([rows[0]], [added, rows[1]]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.WriteRowsAsync(table, columns, batch));
            Assert.Same(added, batch.Failed);
            Assert.Equal(["и1", "и2", "и3"], Names());
            // Новият ред взима ключа на изтрития.
            added.Set(1, "пак");
            await browser.WriteRowsAsync(table, columns, new([rows[0]], [added, rows[1]]));
            Assert.Equal(["и3", "нов", "пак"], Names());
            Assert.Equal(["пак", "нов", "и3"], (await Load()).Select(row => row.Values[1]));

            // За Access ключовете „ABC“ и „abc“ са един и същ.
            browser.Disconnect();
            using (var database = Database.Open(file, new DatabaseOpenOptions { ReadOnly = false }))
                database.CreateTable("Кодове", [new ColumnDefinition("код", DataType.Text) { MaxLength = 5 }, new ColumnDefinition("част", DataType.Int32)], "код", "част")
                    .Insert(new Row { ["код"] = "ABC", ["част"] = 1 });
            browser = new AccessBrowser("Тест", file, allowRows: true);
            table = new SqlTable(browser, "main", "Кодове");
            columns = await browser.ColumnsAsync(table);
            rows = await Load();
            added = new DemoRow(new string?[2], isNew: true);
            added.Set(0, "abc");
            added.Set(1, "1");
            await browser.WriteRowsAsync(table, columns, new([rows[0]], [added]));
            Assert.Equal("abc", (await Load()).Single().Values[0]);

            string[] Names()
            {
                using var database = Database.Open(file, new DatabaseOpenOptions { ReadOnly = true });
                return [.. database.GetTable("Хора").Rows.Select(row => (string)row["име"]!).Order()];
            }
        }
        finally
        {
            browser?.Disconnect();
            Directory.Delete(folder, true);
        }
    }
}
