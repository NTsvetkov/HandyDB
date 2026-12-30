using Microsoft.Data.Sqlite;

namespace HandyDb.Tests;

public sealed class SqliteSqlTests
{
    [Fact]
    public void Splits_outside_names_and_comments() =>
        Assert.Equal(["SELECT [a;b], `c;`, \"d;\"", "PRAGMA table_info(t)"],
            ReadOnlySql.SplitSqlite("--първа;\nSELECT [a;b], `c;`, \"d;\"; /* ; */ PRAGMA table_info(t)"));

    [Theory]
    [InlineData("DELETE FROM t")]
    [InlineData("ATTACH 'x.db' AS x")]
    [InlineData("SELECT 1; SELECT 2")]
    public void Rejects_other_statements(string sql) => Assert.Throws<InvalidOperationException>(() => ReadOnlySql.ValidateSqlite(sql));
}

// Всеки тест работи с нов временен файл.
public sealed class SqliteFileTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("handy-sqlite-").FullName;
    private readonly string path;
    private readonly SqliteBrowser browser;

    public SqliteFileTests()
    {
        path = Path.Combine(folder, "демо.db");
        Run(File.ReadAllText(Path.Combine(Root(), "db", "sqlite-demo.sql")));
        browser = new SqliteBrowser("Тест", path, allowWrites: true);
    }

    public void Dispose()
    {
        browser.Disconnect();
        // Програмата не държи файла отворен, затова папката може да се изтрие веднага.
        Directory.Delete(folder, true);
    }

    private static string Root()
    {
        var at = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(at.FullName, "compose.test.yaml")))
            at = at.Parent!;
        return at.FullName;
    }

    // Заявката показва един ред, а в таблицата има друг, чийто ключ се изписва по същия начин.
    [Fact]
    public async Task Edits_only_the_row_from_the_query()
    {
        var start = new string('a', 400);
        Run($"CREATE TABLE long(k TEXT PRIMARY KEY, v); INSERT INTO long VALUES('{start}long', 1), ('{start}…', 2), ('b', 3);" +
            "CREATE TABLE any(k PRIMARY KEY, v); INSERT INTO any VALUES(7, 1), ('7', 2), (x'41', 3), ('[1 bytes]', 4), (8, 5)");
        async Task<QueryEdit> Open(string sql) => await QueryEdit.OpenAsync(browser, "main", sql, await browser.QueryAsync("main", sql, default), browser.TablesAsync);

        foreach (var sql in new[] { "SELECT * FROM long WHERE v = 1", "SELECT * FROM any WHERE v = 1", "SELECT * FROM any WHERE v = 2", "SELECT * FROM any WHERE v = 3" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(sql));
        Assert.Equal((string?[])["b", "3"], (await Open("SELECT * FROM long WHERE v = 3")).Rows[0]);
        Assert.Equal((string?[])["8", "5"], (await Open("SELECT * FROM any WHERE v = 5")).Rows[0]);
    }

    private object? Run(string sql, string? file = null)
    {
        using var connection = new SqliteConnection($"Data Source={file ?? path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public async Task Copies_text_that_looks_like_a_number()
    {
        Run("CREATE TABLE kinds (id INTEGER PRIMARY KEY, payload); INSERT INTO kinds VALUES (1, '7'), (2, 7), (3, '1.5')");
        var (table, columns, rows) = await OpenAsync("kinds");
        var edited = new DemoRow(rows[0]);
        edited.Set(1, "8");
        var (sql, _) = CopyAs.Inserts(table, columns, [.. rows.Select(row => new DemoRow(row)), edited], shortened: false);
        Assert.Equal(["'7'", "7", "'1.5'", "8"], sql.Split('\n', StringSplitOptions.TrimEntries).Where(line => line.StartsWith("VALUES")).Select(line => line["VALUES (".Length..].TrimEnd(';', ')')));
    }

    private async Task<(SqlTable Table, SqlColumn[] Columns, string?[][] Rows)> OpenAsync(string name)
    {
        var table = new SqlTable(browser, "main", name);
        var columns = await browser.ColumnsAsync(table);
        return (table, columns, (await browser.PageAsync(table, columns, null, false, 1000, 0, null, fullValues: true)).Rows);
    }

    private async Task<QueryEdit> EditResultAsync(string sql) =>
        await QueryEdit.OpenAsync(browser, "main", sql, await browser.QueryAsync("main", sql, default), browser.TablesAsync);

    [Fact]
    public async Task A_shortened_key_cannot_select_another_row_with_a_literal_ellipsis()
    {
        var prefix = new string('x', 400);
        Run($"CREATE TABLE labels (id TEXT PRIMARY KEY, label TEXT); INSERT INTO labels VALUES ('{prefix}long', 'a'), ('{prefix}…', 'b')");
        await Assert.ThrowsAsync<InvalidOperationException>(() => EditResultAsync("SELECT * FROM labels WHERE label = 'a'"));
        // Само ключът трябва да е цял. Дългият текст в друга колона се дочита от таблицата.
        Run($"INSERT INTO labels VALUES ('{prefix}', '{prefix}long')");
        var edit = await EditResultAsync("SELECT * FROM labels WHERE length(id) = 400");
        Assert.Equal(prefix + "long", Assert.Single(edit.Rows)[1]);
    }

    [Fact]
    public async Task Sqlite_keys_keep_their_storage_class_in_query_and_table_edits()
    {
        Run("CREATE TABLE kinds (id PRIMARY KEY, label TEXT); INSERT INTO kinds VALUES (7, 'number'), (1.5, 'real'), ('1.5', 'fraction')");
        const string sql = "SELECT * FROM kinds WHERE label = 'number'";
        var before = await browser.QueryAsync("main", sql, default);
        Run("DELETE FROM kinds WHERE id = 7; INSERT INTO kinds VALUES ('7', 'number')");
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueryEdit.OpenAsync(browser, "main", sql, before, browser.TablesAsync));

        var edit = await EditResultAsync(sql);
        var row = new DemoRow(Assert.Single(edit.Rows));
        row.Set(1, "changed");
        // След отключването се появява и числото. Трябва да се запише само текстовият ключ.
        Run("INSERT INTO kinds VALUES (7, 'number')");
        await edit.SaveAsync([row], async whole =>
        {
            await browser.SaveRowsAsync(edit.Table, edit.Columns, whole);
            return true;
        });
        Assert.Equal("changed", Run("SELECT label FROM kinds WHERE id = '7'"));
        Assert.Equal("number", Run("SELECT label FROM kinds WHERE id = 7"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => EditResultAsync("SELECT * FROM kinds"));

        var (table, columns, rows) = await OpenAsync("kinds");
        var gone = new DemoRow(rows.Single(values => values[1] == "real"));
        Run("DELETE FROM kinds WHERE id = 1.5; UPDATE kinds SET label = 'real' WHERE id = '1.5'");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, [gone]));
        Assert.Equal("real", Run("SELECT label FROM kinds WHERE id = '1.5'"));
    }

    [Fact]
    public async Task Sqlite_refuses_missing_and_binary_key_parts()
    {
        Run("CREATE TABLE kinds (id PRIMARY KEY, label TEXT); INSERT INTO kinds VALUES (NULL, 'missing'), (x'AB', 'blob')");
        var (table, columns, rows) = await OpenAsync("kinds");
        foreach (var values in rows)
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, [new DemoRow(values)]));
        Assert.Equal(2L, Run("SELECT count(*) FROM kinds"));

        Run("CREATE TABLE invalid_default (id TEXT PRIMARY KEY DEFAULT NULL, label TEXT)");
        (table, columns, _) = await OpenAsync("invalid_default");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [new DemoRow(new string?[2], isNew: true)]));
        Assert.Equal(0L, Run("SELECT count(*) FROM invalid_default"));

        Run("CREATE TABLE descending_key (id INTEGER PRIMARY KEY DESC, label TEXT)");
        (table, columns, _) = await OpenAsync("descending_key");
        Assert.False(browser.Describe(columns[0]).Generated);
        var added = new DemoRow(new string?[2], isNew: true);
        added.Set(1, "new");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [added]));
        added.Set(0, "9");
        await browser.SaveRowsAsync(table, columns, [added]);
        Assert.Equal(9L, Run("SELECT id FROM descending_key"));
    }

    [Fact]
    public async Task Reads_tables_values_filters_and_queries()
    {
        await browser.DiscoverAsync();
        Assert.Equal(["changes", "measurements", "notes", "settings", "stations", "warm", "Видове стойности"],
            (await browser.TableNodesAsync())["main"].Select(node => node.Label));
        var summaries = await browser.SummariesAsync("main", true, default);
        Assert.Equal(2505, summaries.Single(item => item.Table.Name == "measurements").Rows);
        Assert.Contains((await browser.TablesAsync("main")).Single(table => table.Name == "warm").Columns, column => column.Name == "temperature");

        var (table, columns, _) = await OpenAsync("measurements");
        Task<long> Count(int column, FilterOperator operation, string value) => browser.CountAsync(table, columns, new(false, [new(column, operation, value)]), default);
        Assert.Equal(835, await Count(4, FilterOperator.Contains, "ДЪЖ"));
        Assert.Equal(835, await Count(5, FilterOperator.IsNull, ""));
        Assert.Equal(4, await Count(0, FilterOperator.Less, "5"));
        Assert.Equal("2505", (await browser.PageAsync(table, columns, 0, true, 1, 0, null)).Rows[0][0]);

        var values = (await OpenAsync("Видове стойности")).Rows;
        Assert.Equal((string?[])["1", "10.5", "1", "текст", "[3 bytes]", "12.6"], values[0]);
        Assert.Equal((string?[])["42", "0.1", "[2 bytes]", "1.50"], values[1..].Select(row => row[3]));
        // Без първичен ключ редът се намира по скрития си номер.
        Assert.Equal((string?[])["1", "Първа", "Таблица без първичен ключ", "1"], (await OpenAsync("notes")).Rows[0]);

        Assert.Equal("2505", (await browser.QueryAsync("main", "SELECT count(*) FROM measurements", default)).Rows[0][0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.QueryAsync("main", "WITH x AS (SELECT 1) DELETE FROM notes", default));
        using var stop = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.QueryAsync("main",
            "WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n", stop.Token));

        var csv = Path.Combine(folder, "x.csv");
        var (notes, fields, _) = await OpenAsync("notes");
        Assert.Equal(3, await browser.ExportAsync(notes, fields, 0, true, null, ';', csv, new Progress<long>(), default));
        Assert.Equal(["title;body;priority", "Втора;;5"], File.ReadLines(csv).Take(2));
    }

    [Fact]
    public async Task Saves_and_deletes_rows()
    {
        var (table, columns, rows) = await OpenAsync("Видове стойности");
        // Всеки ред се намира отново, каквито и да са стойностите в него.
        var edited = rows.Select(values => new DemoRow(values)).ToArray();
        foreach (var row in edited)
            row.Set(1, "0.3");
        edited[1].Set(3, "007");
        var added = new DemoRow(new string?[6], isNew: true);
        added.Set(1, "5");
        added.Set(3, "5");
        await browser.SaveRowsAsync(table, columns, [.. edited, added]);
        Assert.Equal((string?[])["6", "5", "1", "5", null, "6.0"], added.Values);
        Assert.Equal("real real text integer", Run("SELECT (SELECT typeof(\"Цена\") || ' ' || typeof(\"С ДДС\") || ' ' || typeof(\"Свободна\") FROM \"Видове стойности\" WHERE \"Код\" = 2) || ' ' || " +
            "(SELECT typeof(\"Свободна\") FROM \"Видове стойности\" WHERE \"Код\" = 6)"));
        edited[3].Set(3, "текст");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [edited[3]]));

        // Чужда промяна спира целия запис.
        var (notes, fields, same) = await OpenAsync("notes");
        var first = new DemoRow(same[0]);
        var third = new DemoRow(same[2]);
        first.Set(2, "моя");
        third.Set(2, "чужда");
        third.Set(3, null);
        Run("UPDATE notes SET body = 'друга' WHERE title = 'Втора'");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(notes, fields, [first, third]));
        Assert.Equal(0L, Run("SELECT count(*) FROM notes WHERE body = 'моя'"));
        await browser.SaveRowsAsync(notes, fields, [first]);
        // Редовете са еднакви, но се променя и трие само избраният.
        await browser.DeleteRowsAsync(notes, fields, [new DemoRow(same[1])]);
        Assert.Equal("моя", Run("SELECT group_concat(body) FROM notes WHERE title = 'Първа'"));

        var (settings, parts, pairs) = await OpenAsync("settings");
        var scale = new DemoRow(pairs.Single(pair => pair[1] == "мащаб"));
        scale.Set(2, "1.5");
        await browser.SaveRowsAsync(settings, parts, [scale]);
        Assert.Equal(1.5, Run("SELECT value FROM settings WHERE name = 'мащаб'"));

        var (stations, all, cities) = await OpenAsync("stations");
        var used = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(stations, all, [new DemoRow(cities[0])]));
        Assert.Contains("свързан с друга таблица", used.Message);
        Assert.NotNull((await new SqliteBrowser("Четене", path).WriteAccessAsync(stations, all)).Reason);
    }

    [Fact]
    public async Task Waits_for_and_reports_a_busy_file()
    {
        var (notes, fields, rows) = await OpenAsync("notes");
        var row = new DemoRow(rows[0]);
        row.Set(1, "моя");
        using var other = new SqliteConnection($"Data Source={path};Pooling=False");
        other.Open();
        using var writing = other.BeginTransaction();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(notes, fields, [row]));
        Assert.Contains("зает", error.Message);
        Assert.True(row.IsDirty);
        var waiting = browser.SaveRowsAsync(notes, fields, [row]);
        await Task.Delay(500);
        writing.Rollback();
        await waiting;
        Assert.False(row.IsDirty);
    }

    private static ColumnEdit[] Columns(TableStructure from, Func<ColumnDraft, ColumnDraft?>? change = null) =>
        from.Columns.Select(column => new ColumnEdit(column, change is null ? column.Values : change(column.Values))).ToArray();

    private static StructureEdit Edit(TableStructure from, IReadOnlyList<ColumnEdit> columns)
    {
        // Както прозореца: частите на индексите следват новите имена, а махнатите колони отпадат от тях.
        string? Now(string name) => columns.First(column => column.Original?.Values.Name == name).Draft?.Name;
        return new(from, columns, "", "", "")
        {
            Indexes = from.Indexes.Select(index => new IndexEdit(index, index.Values with
            {
                Parts = index.Values.Parts.Where(part => Now(part.Column) is not null).Select(part => part with { Column = Now(part.Column)! }).ToArray()
            })).ToArray()
        };
    }

    private async Task<StructurePlan> ChangeAsync(string name, Func<TableStructure, StructureEdit> change)
    {
        var table = new SqlTable(browser, "main", name);
        var edit = change(await browser.StructureAsync(table));
        var plan = SqliteStructure.Plan(table, edit)!;
        await browser.ChangeStructureAsync(table, edit, plan, default);
        return plan;
    }

    [Fact]
    public async Task Changes_structure_without_losing_anything()
    {
        Run("""
            DELETE FROM measurements WHERE id = 2505;
            CREATE TABLE "Поръчки, стари" ( -- бележка
                [ред №] INTEGER, code VARCHAR (10) CONSTRAINT "код" NOT NULL ON CONFLICT ABORT UNIQUE COLLATE NOCASE DEFAULT 'a,(''b',
                qty int DEFAULT (1 + 2) CHECK (qty > 0), parent INTEGER REFERENCES "Поръчки, стари" ("ред №") ON DELETE SET NULL,
                station INTEGER DEFAULT -1, sum GENERATED ALWAYS AS (qty * 2) STORED, spare TEXT,
                PRIMARY KEY ("ред №" AUTOINCREMENT) CHECK (length(code) < 9), CONSTRAINT f FOREIGN KEY (station) REFERENCES stations (id) ON DELETE SET DEFAULT
            );
            CREATE INDEX part ON "Поръчки, стари" (qty) WHERE qty > 1;
            CREATE INDEX plain ON "Поръчки, стари" (station, code DESC);
            CREATE VIEW busy AS SELECT code, qty FROM "Поръчки, стари";
            CREATE TRIGGER counted AFTER INSERT ON "Поръчки, стари" BEGIN INSERT INTO changes (what) VALUES (new.code); END;
            INSERT INTO "Поръчки, стари" ("ред №", code, station, spare) VALUES (5, 'x', 1, 's'), (90, 'y', 2, 's');
            DELETE FROM "Поръчки, стари" WHERE "ред №" = 90;
            """);
        var table = new SqlTable(browser, "main", "Поръчки, стари");
        var from = await browser.StructureAsync(table);
        Assert.Null(SqliteStructure.Plan(table, Edit(from, Columns(from))));
        Assert.Equal(["ред №:INTEGER:False:AutoIncrement:", "code:VARCHAR (10):False:Value:a,('b", "qty:int:True:Expression:1 + 2", "parent:INTEGER:True:None:",
            "station:INTEGER:True:Value:-1", "sum::True:None:", "spare:TEXT:True:None:"],
            from.Columns.Select(column => column.Values).Select(column => $"{column.Name}:{column.Type}:{column.Nullable}:{column.DefaultKind}:{column.Default}"));
        Assert.Equal([false, false, true, false], from.Indexes.Select(index => index.Locked));
        Assert.Equal(2, from.ForeignKeys.Count);

        // Преименуване, преместване, друг тип, махната и нова колона наведнъж.
        var plan = await ChangeAsync(table.Name, structure =>
        {
            var columns = Columns(structure, column => column.Name switch { "code" => column with { Name = "Код", Type = "TEXT" }, "spare" => null, _ => column }).ToList();
            columns.Insert(0, new ColumnEdit(null, new ColumnDraft("at", "DATETIME", false, DefaultKind.Expression, "CURRENT_TIMESTAMP", "")));
            return Edit(structure, columns);
        });
        Assert.Contains("DROP TABLE", plan.Sql);
        Assert.Equal("at,parent,qty,station,sum,Код,ред №", Run("SELECT group_concat(name) FROM (SELECT name FROM pragma_table_xinfo('Поръчки, стари') ORDER BY name)"));
        Assert.Equal("5 x 3 6 1", Run("SELECT \"ред №\" || ' ' || \"Код\" || ' ' || qty || ' ' || sum || ' ' || (at IS NOT NULL) FROM \"Поръчки, стари\""));
        Assert.Equal("x", Run("SELECT \"Код\" FROM busy"));
        // Тригерът и броячът са на местата си, а изтритият номер 90 не се дава отново.
        Assert.Equal(91L, Run("INSERT INTO \"Поръчки, стари\" (\"Код\", station) VALUES ('z', 1); SELECT max(\"ред №\") FROM \"Поръчки, стари\""));
        Assert.Equal("z", Run("SELECT what FROM changes ORDER BY id DESC LIMIT 1"));
        var now = await browser.StructureAsync(table);
        Assert.Equal(from.Indexes.Select(index => index.Values.Name), now.Indexes.Select(index => index.Values.Name));
        Assert.Equal(from.ForeignKeys.Count, now.ForeignKeys.Count);
        Assert.Equal(from.Checks.Count, now.Checks.Count);
        Assert.Throws<SqliteException>(() => Run("INSERT INTO \"Поръчки, стари\" (\"Код\", station, qty) VALUES ('q', 1, -1)"));

        // Редовете, които сочат към таблицата, остават, макар тя да се създава наново.
        await ChangeAsync("stations", structure => Edit(structure, Columns(structure, column => column.Name == "opened" ? column with { Type = "TEXT" } : column)));
        Assert.Equal(2504L, Run("SELECT count(*) FROM measurements JOIN stations s ON s.id = station_id"));
        Assert.Equal("ok", Run("PRAGMA integrity_check"));
        // Простата промяна не създава таблицата наново.
        plan = await ChangeAsync("notes", structure => Edit(structure, [.. Columns(structure, column => column.Name == "body" ? column with { Name = "text" } : column),
            new ColumnEdit(null, new ColumnDraft("done", "BOOLEAN", false, DefaultKind.Value, "0", ""))]) with
        {
            Indexes = [new IndexEdit(null, new IndexDraft("", IndexKind.Index, [new IndexPart("text")]))]
        });
        Assert.DoesNotContain("DROP", plan.Sql);
        Assert.Equal("text", Run("SELECT name FROM pragma_index_info('notes_text')"));
    }

    [Fact]
    public async Task Refuses_structure_changes_that_break_something()
    {
        async Task Fails(string expected, string name, Func<TableStructure, StructureEdit> change)
        {
            var before = Run("SELECT group_concat(sql) FROM sqlite_schema");
            Assert.Contains(expected, (await Assert.ThrowsAsync<InvalidOperationException>(() => ChangeAsync(name, change))).Message);
            Assert.Equal(before, Run("SELECT group_concat(sql) FROM sqlite_schema"));
        }
        await Fails("изгледът warm", "measurements", from => Edit(from, Columns(from, column => column.Name == "temperature" ? null : column)));
        await Fails("NULL", "measurements", from => Edit(from, Columns(from, column => column.Name == "note" ? column with { Nullable = false } : column)));
        await Fails("без съответствие", "notes", from => Edit(from, Columns(from)) with
        {
            NewForeignKeys = [new ForeignKeyDraft("", [new IndexPart("priority")], "stations", [new IndexPart("id")], "RESTRICT", "RESTRICT")]
        });
        await Fails("повтаряща се", "notes", from => Edit(from, Columns(from)) with { Indexes = [new IndexEdit(null, new IndexDraft("u", IndexKind.Unique, [new IndexPart("title")]))] });
        var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => ChangeAsync("notes", from =>
        {
            Run("ALTER TABLE notes ADD COLUMN extra");
            return Edit(from, Columns(from, column => column with { Type = "BLOB" }));
        }));
        Assert.Contains("междувременно", changed.Message);
    }

    [Fact]
    public async Task Creates_and_drops_tables()
    {
        var empty = await browser.NewStructureAsync("main");
        var edit = new StructureEdit(empty, [new(null, new("id", "INTEGER", false, DefaultKind.AutoIncrement, "", "")), new(null, new("име", "TEXT", false, DefaultKind.Value, "О'Нийл", "", "NOCASE")),
            new(null, new("station", "INTEGER", true, DefaultKind.None, "", ""))], "", "", "")
        {
            Indexes = [new(null, new("PRIMARY", IndexKind.Primary, [new("id")])), new(null, new("", IndexKind.Unique, [new("име", "", true)]))],
            NewForeignKeys = [new("", [new("station")], "stations", [new("id")], "CASCADE", "NO ACTION")]
        };
        var table = new SqlTable(browser, "main", "нова");
        await browser.CreateTableAsync(table, edit, SqliteStructure.Create(table, edit), default);
        Assert.Equal("1 О'Нийл", Run("INSERT INTO \"нова\" DEFAULT VALUES; SELECT id || ' ' || \"име\" FROM \"нова\""));
        Assert.Null(SqliteStructure.Plan(table, Edit(await browser.StructureAsync(table), Columns(await browser.StructureAsync(table)))));

        Assert.Contains("measurements", (await browser.PlanDropAsync("main", ["stations"], default)).Blocked);
        var plan = await browser.PlanDropAsync("main", ["stations", "measurements", "нова", "warm"], default);
        Assert.Null(plan.Blocked);
        Assert.Equal(["stations_renamed"], plan.Triggers);
        await browser.DropAsync(plan, default);
        Assert.Equal("changes,notes,settings,Видове стойности", Run("SELECT group_concat(name) FROM (SELECT name FROM pragma_table_list WHERE schema = 'main' AND name NOT LIKE 'sqlite%' ORDER BY name)"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await browser.PlanDropAsync("main", null, default));
    }

    // Стойности и имена, които лесно се губят при пренасяне.
    private const string Hard = """"
        CREATE TABLE "О'Нийл ""1""" (id INTEGER PRIMARY KEY AUTOINCREMENT, v, g AS (id * 2)) -- бележка; с точка и запетая
        ;
        INSERT INTO "О'Нийл ""1""" (id, v) VALUES (1, 'ред 1' || char(10) || 'ред ''2''; -- не е коментар'), (2, 'а' || char(0) || 'б'), (3, CAST(x'FF41' AS TEXT)), (4, x'00FF'),
            (5, 9223372036854775807), (6, 0.1), (7, 1e300 * 1e300), (8, 5.0), (9, NULL), (50, '007');
        DELETE FROM "О'Нийл ""1""" WHERE id = 50;
        CREATE TRIGGER logged AFTER INSERT ON "О'Нийл ""1""" WHEN new.v IS NOT NULL BEGIN
            INSERT INTO changes (what) VALUES (CASE WHEN new.id > 5 THEN 'много;' ELSE 'малко' END); /* END; */ UPDATE changes SET what = what WHERE 0;
        END;
        CREATE TABLE gaps (t);
        INSERT INTO gaps (rowid, t) VALUES (3, 'в'), (10, 'а');
        CREATE INDEX gaps_t ON gaps (t);
        CREATE VIRTUAL TABLE docs USING fts5(title, body);
        INSERT INTO docs VALUES ('Първи', 'бърза кафява лисица'), ('Втори', 'мързеливо куче');
        CREATE VIRTUAL TABLE area USING rtree(id, x1, x2);
        INSERT INTO area VALUES (1, 0, 10);
        PRAGMA user_version = 7;
        """";

    private static readonly Progress<TransferProgress> NoProgress = new();

    /// <summary>Всичко във файла като текст: структурата и всяка стойност с вида ѝ.</summary>
    private async Task<string> ContentAsync(string file)
    {
        using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        connection.Open();
        async Task<List<string>> Read(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            List<string> rows = [];
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(reader.GetString(0));
            return rows;
        }
        List<string> all = await Read("SELECT type || name || tbl_name || ifnull(sql, '') FROM sqlite_schema ORDER BY type, name");
        foreach (var table in await Read("SELECT name FROM sqlite_schema WHERE type = 'table' AND sql NOT LIKE 'CREATE VIRTUAL%' ORDER BY name"))
        {
            var columns = await Read($"SELECT '\"' || replace(name, '\"', '\"\"') || '\"' FROM pragma_table_xinfo('{table.Replace("'", "''")}')");
            all.AddRange((await Read($"SELECT {string.Join(" || '|' || ", columns.Select(column => $"typeof({column}) || quote({column})"))} FROM \"{table.Replace("\"", "\"\"")}\"")).Order());
        }
        return string.Join('\n', all);
    }

    [Fact]
    public async Task Backup_restores_everything()
    {
        Run(Hard);
        var sql = Path.Combine(folder, "копие.sql");
        var result = await browser.BackupAsync("main", null, sql, NoProgress, default);
        Assert.Equal((10, 1, 2), (result.Tables, result.Views, result.Triggers));

        // Знаците # и % имат друг смисъл в адрес на файл.
        var other = Path.Combine(folder, "друга #1 100%.db");
        Run("SELECT 1; PRAGMA user_version = 0", other);
        var target = new SqliteBrowser("Друга", other, allowWrites: true);
        var file = target.Scan(sql, NoProgress, default);
        var plan = await target.PlanRestoreAsync(file, "main", default);
        Assert.Null(plan.Problem);
        Assert.DoesNotContain("docs_data", plan.Created);
        Assert.Empty((await target.RestoreAsync(file, plan, NoProgress, default)).Warnings);
        Assert.Equal(await ContentAsync(path), await ContentAsync(other));
        Assert.Equal(7L, Run("PRAGMA user_version", other));
        Assert.Equal("3в,10а", Run("SELECT group_concat(rowid || t) FROM (SELECT rowid, t FROM gaps ORDER BY rowid)", other));
        Assert.Equal("Първи", Run("SELECT title FROM docs WHERE docs MATCH 'кафява'", other));
        Assert.Equal("ok", Run("INSERT INTO docs VALUES ('нов', 'лисица'); PRAGMA integrity_check", other));

        // Второто връщане презаписва наличното, а чуждият тригер се посочва като изгубен.
        Run("CREATE TRIGGER extra AFTER DELETE ON notes BEGIN SELECT 1; END; DELETE FROM notes", other);
        plan = await target.PlanRestoreAsync(file, "main", default);
        Assert.Null(plan.Problem);
        Assert.Equal(["тригер extra (notes)"], plan.Lost);
        await target.RestoreAsync(file, plan, NoProgress, default);
        Assert.Equal(await ContentAsync(path), await ContentAsync(other));

        var copy = Path.Combine(folder, "точно.db");
        await browser.DuplicateAsync(copy);
        Assert.Equal(await ContentAsync(path), await ContentAsync(copy));
    }

    [Fact]
    public async Task Restore_is_all_or_nothing_and_refuses_foreign_commands()
    {
        var sql = Path.Combine(folder, "x.sql");
        async Task<RestoreResult> Restore(string text)
        {
            File.WriteAllText(sql, text);
            var file = browser.Scan(sql, NoProgress, default);
            var plan = await browser.PlanRestoreAsync(file, "main", default);
            return await browser.RestoreAsync(file, plan, NoProgress, default);
        }
        var before = await ContentAsync(path);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Restore("DROP TABLE IF EXISTS notes;\nCREATE TABLE notes (a UNIQUE);\nINSERT INTO notes VALUES (1), (1);"));
        Assert.Contains("ред 3", error.Message);
        Assert.Contains("вече съществува", (await Assert.ThrowsAsync<InvalidOperationException>(() => Restore("CREATE TABLE notes (a);"))).Message);
        foreach (var refused in new[] { "ATTACH 'x.db' AS x;", "DELETE FROM notes;", "DROP TABLE x.notes;", "PRAGMA writable_schema = ON;", "UPDATE notes SET body = 1;", "CREATE TABLE t (a);\nROLLBACK; -- due to errors",
            "CREATE TABLE `t` (`a` int) ENGINE=InnoDB;", "SET NAMES utf8;", "CREATE TABLE t (a)" })
            await Assert.ThrowsAsync<FormatException>(() => Restore(refused));
        Assert.Equal(before, await ContentAsync(path));

        // Изходът на .dump. Номерата на другите таблици остават.
        await Restore("""
            PRAGMA foreign_keys=OFF;
            BEGIN TRANSACTION;
            CREATE TABLE IF NOT EXISTS "dumped" (id INTEGER PRIMARY KEY AUTOINCREMENT, t TEXT);
            INSERT INTO dumped VALUES(1,unistr('а\\u000aб'));
            DELETE FROM sqlite_sequence;
            INSERT INTO sqlite_sequence VALUES('dumped',9);
            CREATE INDEX i ON dumped (t);
            COMMIT;
            """.Replace("\\\\", "\\"));
        Assert.Equal("dumped 9,stations 3", Run("SELECT group_concat(name || ' ' || seq) FROM (SELECT * FROM sqlite_sequence ORDER BY name)"));
    }

    [Fact]
    public async Task Restore_does_not_clear_an_existing_table_after_create_if_not_exists()
    {
        var sql = Path.Combine(folder, "existing.sql");
        File.WriteAllText(sql, "CREATE TABLE IF NOT EXISTS notes (title); DELETE FROM NOTES;");
        var file = browser.Scan(sql, NoProgress, default);
        var plan = await browser.PlanRestoreAsync(file, "main", default);
        Assert.Contains("notes", plan.Problem);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.RestoreAsync(file, plan, NoProgress, default));
        Assert.Equal(3L, Run("SELECT count(*) FROM notes"));

        // Съвпадение по начало на името с виртуална таблица не прави обикновената таблица нейна служебна.
        Run("CREATE TABLE docs_notes (id); INSERT INTO docs_notes VALUES (1)");
        File.WriteAllText(sql, "DROP TABLE IF EXISTS docs; CREATE VIRTUAL TABLE docs USING fts5(title); CREATE TABLE IF NOT EXISTS docs_notes (id); DELETE FROM docs_notes;");
        file = browser.Scan(sql, NoProgress, default);
        Assert.Contains("docs_notes", (await browser.PlanRestoreAsync(file, "main", default)).Problem);
    }

    [Fact]
    public async Task Descending_inline_integer_primary_key_keeps_its_separate_rowid()
    {
        Run("CREATE TABLE descending (id INTEGER PRIMARY KEY DESC); INSERT INTO descending (rowid, id) VALUES (19, NULL), (12, 111)");
        string[] names = ["descending"];
        var other = Path.Combine(folder, "other.db");
        Run("PRAGMA user_version = 1", other);
        var target = new SqliteBrowser("Друга", other, allowWrites: true);
        var copy = await target.PlanCopyAsync(browser, "main", names, "main", default);
        await target.CopyAsync(browser, names, copy, true, NoProgress, default);
        const string values = "SELECT group_concat(rowid || ':' || quote(id)) FROM (SELECT rowid, id FROM descending ORDER BY rowid)";
        Assert.Equal("12:111,19:NULL", Run(values, other));

        var sql = Path.Combine(folder, "descending.sql");
        await browser.BackupAsync("main", names, sql, NoProgress, default);
        var file = target.Scan(sql, NoProgress, default);
        var restore = await target.PlanRestoreAsync(file, "main", default);
        await target.RestoreAsync(file, restore, NoProgress, default);
        Assert.Equal("12:111,19:NULL", Run(values, other));
    }

    [Fact]
    public async Task Copy_requires_a_fresh_preview_if_another_trigger_would_be_lost()
    {
        var other = Path.Combine(folder, "target.db");
        Run("CREATE TABLE notes (old); INSERT INTO notes VALUES (42)", other);
        var target = new SqliteBrowser("Друга", other, allowWrites: true);
        var plan = await target.PlanCopyAsync(browser, "main", ["notes"], "main", default);
        Assert.Empty(plan.Lost);
        Run("CREATE TRIGGER later AFTER DELETE ON notes BEGIN SELECT 1; END", other);
        await Assert.ThrowsAsync<InvalidOperationException>(() => target.CopyAsync(browser, plan.Names, plan, true, NoProgress, default));
        Assert.Equal(42L, Run("SELECT old FROM notes", other));
        plan = await target.PlanCopyAsync(browser, "main", ["notes"], "main", default);
        Assert.Equal(["later (notes)"], plan.Lost);
        await target.CopyAsync(browser, plan.Names, plan, true, NoProgress, default);
        Assert.Equal(3L, Run("SELECT count(*) FROM notes", other));
    }

    [Fact]
    public async Task Replacing_a_table_never_breaks_links_without_consent()
    {
        var other = Path.Combine(folder, "връзки.db");
        Run("""
            CREATE TABLE parent (id INTEGER PRIMARY KEY, note); INSERT INTO parent VALUES (1, 'стар');
            CREATE TABLE child (id INTEGER PRIMARY KEY, p REFERENCES parent (id)); PRAGMA foreign_keys = OFF; INSERT INTO child VALUES (1, 1), (2, 77);
            """, other);
        // Завареното нарушение по ред 2 се поправя, но ред 1 остава без съответствие и броят е същият.
        Run("CREATE TABLE parent (id INTEGER PRIMARY KEY, note); INSERT INTO parent VALUES (77, 'нов')");
        var target = new SqliteBrowser("Друга", other, allowWrites: true);
        var plan = await target.PlanCopyAsync(browser, "main", ["parent"], "main", default);
        var sql = Path.Combine(folder, "родител.sql");
        await browser.BackupAsync("main", ["parent"], sql, NoProgress, default);
        var file = target.Scan(sql, NoProgress, default);
        var restore = await target.PlanRestoreAsync(file, "main", default);
        foreach (var work in new Func<Task>[] { () => target.CopyAsync(browser, ["parent"], plan, true, NoProgress, default), () => target.RestoreAsync(file, restore, NoProgress, default) })
        {
            Assert.Contains("child → parent: 1 ", (await Assert.ThrowsAsync<BrokenLinksException>(work)).Message);
            Assert.Equal("стар", Run("SELECT note FROM parent", other));
        }
        var agreed = (await Assert.ThrowsAsync<BrokenLinksException>(() => target.CopyAsync(browser, ["parent"], plan, true, NoProgress, default))).Links;
        // Съгласието за една връзка не важи за друга. Без номера на редовете те се познават по ключа си.
        Run("CREATE TABLE keyed (id INTEGER PRIMARY KEY, p REFERENCES parent) WITHOUT ROWID; PRAGMA foreign_keys = OFF; INSERT INTO keyed VALUES (1, 1), (2, 77)", other);
        agreed = (await Assert.ThrowsAsync<BrokenLinksException>(() => target.CopyAsync(browser, ["parent"], plan with { AcceptedBroken = agreed }, true, NoProgress, default))).Links;
        Assert.Contains(agreed, link => link.StartsWith("keyed → parent: 1 "));
        Run("DROP TABLE keyed", other);
        Assert.Single((await target.CopyAsync(browser, ["parent"], plan with { AcceptedBroken = agreed }, true, NoProgress, default)).Warnings);
        Assert.Equal("нов", Run("SELECT note FROM parent", other));
        // Вече нарушеното не спира следващото копиране.
        Assert.Empty((await target.RestoreAsync(file, restore, NoProgress, default)).Warnings);
    }

    [Fact]
    public async Task Copies_tables_between_files()
    {
        Run(Hard);
        var other = Path.Combine(folder, "друга #1 100%.db");
        Run("""
            CREATE TABLE notes (old); INSERT INTO notes VALUES (1); CREATE TABLE warm (x);
            CREATE TABLE used (a); CREATE INDEX measurements_station ON used (a);
            """, other);
        var target = new SqliteBrowser("Друга", other, allowWrites: true);
        // Източникът е само за четене и докато се копира, никой не го променя.
        var source = new SqliteBrowser("Четене", path);
        string[] names = ["notes", "measurements", "warm", "docs", "О'Нийл \"1\""];
        var plan = await target.PlanCopyAsync(source, "main", names, "main", default);
        Assert.Equal(["notes"], plan.Existing.Keys);
        Assert.Equal(["warm"], plan.Blocked);
        Assert.Contains(plan.Notes, note => note.Contains("measurements_station"));
        Assert.Contains(plan.Notes, note => note.Contains("measurements към stations"));
        var result = await target.CopyAsync(source, ["measurements", "docs", "О'Нийл \"1\""], plan, true, NoProgress, default);
        Assert.Equal(2505 + 9, result.Rows);
        Assert.Contains(result.Warnings, warning => warning.Contains("measurements_station"));
        Assert.Equal(1L, Run("SELECT count(old) FROM notes", other));
        Assert.Equal("Втори", Run("SELECT title FROM docs WHERE docs MATCH 'куче'", other));
        Assert.Equal(50L, Run("SELECT seq FROM sqlite_sequence", other));
        const string values = "SELECT group_concat(typeof(v) || quote(v) || hex(v)) FROM \"О'Нийл \"\"1\"\"\"";
        Assert.Equal(Run(values), Run(values, other));

        plan = await target.PlanCopyAsync(source, "main", ["notes"], "main", default);
        await target.CopyAsync(source, ["notes"], plan, false, NoProgress, default);
        Assert.Equal("title,body,priority 0", Run("SELECT (SELECT group_concat(name) FROM pragma_table_info('notes')) || ' ' || (SELECT count(*) FROM notes)", other));

        // Целият файл в празен файл е същият.
        var whole = Path.Combine(folder, "цяла.db");
        Run("SELECT 1; PRAGMA user_version = 0", whole);
        var empty = new SqliteBrowser("Празна", whole, allowWrites: true);
        plan = await empty.PlanCopyAsync(source, "main", null, "main", default);
        Assert.Empty((await empty.CopyAsync(source, plan.Names, plan, true, NoProgress, default)).Warnings);
        Assert.Equal(await ContentAsync(path), await ContentAsync(whole));
        Assert.Equal(7L, Run("PRAGMA user_version", whole));
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.PlanCopyAsync(source, "main", null, "main", default));
    }
}
