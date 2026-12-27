namespace HandyDb.Tests;

public sealed class SqlServerSqlTests
{
    [Fact]
    public void Splits_on_semicolons_and_go() =>
        Assert.Equal(["SELECT ';' AS [a;]]b]", "SELECT 2 AS go", "WITH x AS (SELECT 1 a) SELECT * FROM x"],
            ReadOnlySql.SplitSqlServer("-- първа;\nSELECT ';' AS [a;]]b];\nSELECT 2 AS go\n GO \r\nWITH x AS (SELECT 1 a) SELECT * FROM x /* a /* ; */ b */"));

    [Theory]
    [InlineData("SELECT * FROM a INNER MERGE JOIN b ON a.id = b.id OPTION (USE HINT ('X'))")]
    [InlineData("SELECT [update], \"delete\", 'drop' FROM #t ORDER BY 1 OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY -- exec")]
    [InlineData("SELECT 0xFF, 1e5, 1.5, $5, REPLACE(a, 'x', 'y') FROM t")]
    public void Accepts_reading(string sql) => ReadOnlySql.ValidateSqlServer(sql);

    // Без „;“ това са две заявки в една.
    [Theory]
    [InlineData("SELECT 1 DELETE FROM t")]
    [InlineData("SELECT 1DELETE FROM t")]
    [InlineData("SELECT 1eDELETE FROM t")]
    [InlineData("SELECT $5DELETE FROM t")]
    [InlineData("SELECT 'a'DELETE FROM t")]
    [InlineData("SELECT [a]EXEC xp_cmdshell 'dir'")]
    [InlineData("SELECT 1 COMMIT")]
    [InlineData("SELECT * INTO copy FROM t")]
    [InlineData("WITH x AS (SELECT 1 a) UPDATE x SET a = 2")]
    [InlineData("SELECT NEXT VALUE FOR numbers")]
    [InlineData("SELECT * FROM a MERGE b USING c ON 1 = 1 WHEN MATCHED THEN DELETE")]
    [InlineData("SELECT 1 /* /* */ DELETE FROM t")]
    [InlineData("EXEC sp_who")]
    public void Rejects_changes(string sql) => Assert.Throws<InvalidOperationException>(() => ReadOnlySql.ValidateSqlServer(sql));

    [Theory]
    [InlineData("select top 5 a.[id], n'x' from [dbo].[t] a outer APPLY f(a.id) where geography::Point(1,2,3) is null and a#b!<-1",
        "SELECT\n    TOP 5 a.[id],\n    n'x'\nFROM [dbo].[t] a\nOUTER APPLY f(a.id)\nWHERE geography::Point(1, 2, 3) IS NULL\n    AND a#b !< -1")]
    public void Formats(string sql, string expected) => Assert.Equal(expected, SqlText.Format(sql, SqlDialect.SqlServer));

    [Fact]
    public void Completes_names_with_brackets()
    {
        const string sql = "SELECT * FROM archive.";
        var items = SqlCompletion.Suggest(sql, sql.Length, "dbo", ["archive", "dbo"], _ => [new("Order Details", []), new("user", [])], out var _, SqlDialect.SqlServer);
        Assert.Equal(["[Order Details]", "[user]"], items.Select(item => item.Insert));
        Assert.Equal("a]b", SqlDialect.SqlServer.Unquote(SqlDialect.SqlServer.Quote("a]b")));
    }

    [Theory]
    [InlineData("127.0.0.1", 33322, "127.0.0.1,33322", true)]
    [InlineData(@"localhost\SQLEXPRESS", 1433, @"localhost\SQLEXPRESS", true)]
    [InlineData(@"server\ONE", 1500, @"server\ONE,1500", false)]
    public void Finds_the_server(string host, uint port, string address, bool local)
    {
        Assert.Equal(address, SqlServerBrowser.Address(host, port));
        Assert.Equal(local, SqlServerBrowser.IsLocal(host));
    }
}

// Работи само с временната база от compose.test.yaml.
[Trait("Category", "Database")]
// Един след друг: сменят структурата в една и съща база на SQL Server и иначе се заключват взаимно.
[Collection("SQL Server")]
public sealed class SqlServerDatabaseTests
{
    [Fact]
    public async Task Reads_schemas_pages_filters_and_queries()
    {
        var server = new SqlServerBrowser("Тест", "127.0.0.1", 33323, "handy_editor", "handy-edit-demo", "");
        var databases = (await server.DiscoverAsync()).Children!;
        Assert.Equal(["handy_demo", "shop_demo"], databases.Select(node => node.Label));
        var browser = databases[0].Database!;
        var schemas = await browser.SchemaNodesAsync();
        Assert.Equal(["archive", "dbo"], schemas.Select(node => node.Label));
        var tables = schemas[1].Children!.SelectMany(node => node.Group is null ? [node] : node.Children!).Where(node => node.LiveTable is not null).ToDictionary(node => node.Label, node => node.LiveTable!);

        var table = tables["measurements"];
        var columns = await browser.ColumnsAsync(table);
        Assert.Equal([true, false, false, false, false, false], columns.Select(column => column.Primary));
        var page = await browser.PageAsync(table, columns, 0, false, 10, 5, null);
        Assert.Equal((string?[])["6", "1", "2026-01-01 06:00:00", "20.25", "ясно", null], page.Rows[0]);
        Assert.True(page.HasNext);

        async Task<long> Count(SqlTable from, SqlColumn[] fields, int column, FilterOperator operation, string value) =>
            await browser.CountAsync(from, fields, new(false, [new(column, operation, value)]), default);
        Assert.Equal(1, await Count(table, columns, 0, FilterOperator.Equal, "7"));
        Assert.Equal(0, await Count(table, columns, 0, FilterOperator.Equal, "7,5".Replace(",", NumberText.Separator)));
        Assert.Equal(2505, await Count(table, columns, 0, FilterOperator.Less, "99999999999"));
        Assert.Equal(835, await Count(table, columns, 4, FilterOperator.Contains, "ДЪЖ"));
        Assert.Equal(5, await Count(table, columns, 2, FilterOperator.Less, "2026-01-01 06:00:00"));
        Assert.Equal(0, await Count(table, columns, 4, FilterOperator.Contains, "%"));

        var types = tables["Видове стойности"];
        var kinds = await browser.ColumnsAsync(types);
        // Подредба и филтър работят за всеки тип, и за xml и geography, които нямат сравнение.
        for (var index = 0; index < kinds.Length; index++)
            foreach (var descending in new[] { true, false })
                await browser.PageAsync(types, kinds, index, descending, 10, 0, new(true, [new(index, FilterOperator.IsNull, ""), new(index, FilterOperator.Contains, "1")]));
        var values = (await browser.PageAsync(types, kinds, null, false, 10, 0, null)).Rows;
        Assert.Equal((string?[])["00000000-0000-0000-0000-00000000000A", "1", "2026-12-26", "2026-12-26 09:05:03.123", "2026-12-26 09:05:03.1234567",
            "08:30:00.5", "2026-12-26 09:05:03 +02:00", "1234567890123456789012345678.0123456789", "12.50", "0.1", "21.1", "ab  ", "Стар текст",
            "[2 bytes]", "<език>bg</език>", "POINT (23.3 42.7)", "/1/2/", "2026-01-02 00:00:00", "[8 bytes]", "25.00"], values[0]);
        for (var index = 0; index < kinds.Length; index++)
            if (values[0][index] is { } shown && kinds[index].Type is not ("varbinary" or "timestamp" or "float" or "real" or "sql_variant"))
                Assert.True(1 == await Count(types, kinds, index, FilterOperator.Equal, shown.Replace(".", kinds[index].Type is "decimal" or "money" ? NumberText.Separator : ".")), kinds[index].Name);

        // В SQL таба типовете идват направо от драйвера.
        var query = await browser.QueryAsync("dbo", "SELECT * FROM [Видове стойности] ORDER BY active DESC", default);
        Assert.Equal("[2 bytes]", query.Rows[0][13]);
        Assert.Matches(@"^\[\d+ bytes\]$", query.Rows[0][15]);
        Assert.Equal("1234567890123456789012345678.0123456789", query.Rows[0][7]);
        Assert.Equal("От друга схема", (await browser.QueryAsync("dbo", "SELECT note FROM archive.measurements", default)).Rows[0][0]);
        Assert.True((await browser.QueryAsync("dbo", "SELECT * FROM measurements", default)).Truncated);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.QueryAsync("dbo", "SELECT 1 SELECT 2", default));
        using (var stop = new CancellationTokenSource(300))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                browser.QueryAsync("dbo", "SELECT COUNT_BIG(*) FROM measurements a, measurements b, measurements c, measurements d", stop.Token));

        Assert.Contains(await browser.SummariesAsync("dbo", true, default), item => item is { Table.Name: "measurements", Rows: 2505, Bytes: > 0 });
        Assert.Equal(2505, await browser.EstimateAsync(table, default));
        Assert.Null(await browser.EstimateAsync(tables["warm"], default));
        Assert.Contains(await browser.TablesAsync("dbo"), item => item.Name == "stations" && item.Columns.Contains(("name", "nvarchar(60)")));

        var path = Path.GetTempFileName();
        try
        {
            Assert.Equal(2505, await browser.ExportAsync(table, columns, 0, true, null, ';', path, new Progress<long>(), default));
            Assert.StartsWith("2505", File.ReadLines(path).ElementAt(1));
            Assert.Equal(2, await browser.ExportAsync("dbo", "SELECT * FROM [Видове стойности]", ';', path, new Progress<long>(), default));
        }
        finally
        {
            File.Delete(path);
        }
        server.Disconnect();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.ColumnsAsync(table));

        var wrong = new SqlServerBrowser("Тест", "127.0.0.1", 33323, "handy_reader", "грешна", "");
        Assert.True(wrong.NeedsPassword(await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(wrong.TestAsync)));
    }

    [Fact]
    public async Task Writes_rows_of_every_type_in_one_transaction()
    {
        await using var admin = new Microsoft.Data.SqlClient.SqlConnection("Server=127.0.0.1,33323;User ID=sa;Password=Handy-Test-Admin1;Database=handy_demo;TrustServerCertificate=true");
        await admin.OpenAsync();
        async Task Execute(string sql)
        {
            await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql, admin);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("""
            DROP TABLE IF EXISTS every_type, other_key, legacy, latin;
            CREATE TABLE every_type (id uniqueidentifier PRIMARY KEY DEFAULT NEWID(), whole smallint, exact decimal(38,10), cash money, ratio real, wide float, code char(5),
                active bit, day date, moment datetime, small smalldatetime, precise datetime2, at time(3), zoned datetimeoffset, long_text nvarchar(max), old_text ntext,
                settings xml, node hierarchyid, place geography, anything sql_variant, raw varbinary(10), version rowversion,
                title nvarchar(20) NOT NULL DEFAULT N'без име', upper_title AS UPPER(title), checked_at AS SYSDATETIME());
            INSERT INTO every_type (whole, exact, cash, ratio, wide, code, active, day, moment, small, precise, at, zoned, long_text, old_text, settings, node, place, anything, raw)
            VALUES (1, 1.5, 2.5, 21.1, 0.1, 'ab', 1, '20261226', '2026-12-26T09:05:03.127', '2026-12-26T09:05:00', '2026-12-26T09:05:03.1234567', '08:30',
                '2026-12-26T09:05:03+02:00', N'Дълъг ', N'Стар', N'<a>б</a>', '/1/', geography::Point(42, 23, 4326), 5, 0x01);
            CREATE TABLE other_key (a int NOT NULL, b varchar(10) NOT NULL, note nvarchar(20), CONSTRAINT one UNIQUE (b, a));
            INSERT INTO other_key VALUES (1, 'x', N'Първи'), (2, 'x', N'Втори');
            CREATE TABLE legacy (id int IDENTITY PRIMARY KEY, note nvarchar(20) UNIQUE);
            INSERT INTO legacy VALUES (N'едно'), (N'две');
            CREATE TABLE latin (id int PRIMARY KEY, note varchar(20) COLLATE Latin1_General_CI_AS);
            """);
        // При тригер, който прави други промени и връща редове, пак се вижда точно записаният ред.
        await Execute("CREATE TRIGGER noisy ON legacy AFTER INSERT, UPDATE AS BEGIN SELECT 'шум'; INSERT INTO latin SELECT 100 + COUNT(*), 'x' FROM latin; UPDATE latin SET note = 'y'; END");
        // С друг език на потребителя 2027-01-02 в datetime иначе би бил 1 февруари.
        await Execute("ALTER LOGIN handy_editor WITH DEFAULT_LANGUAGE = British");
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        SqlServerBrowser Open(string user, string password, bool writes) => new("Тест", "127.0.0.1", 33323, user, password, "handy_demo", allowWrites: writes);
        var browser = Open("handy_editor", "handy-edit-demo", true);
        async Task<(SqlTable Table, SqlColumn[] Columns, DemoRow[] Rows)> Load(string name)
        {
            var table = new SqlTable(browser, "dbo", name);
            var columns = await browser.ColumnsAsync(table);
            var page = await browser.PageAsync(table, columns, null, false, 100, 0, null, fullValues: true);
            return (table, columns, page.Rows.Select(values => new DemoRow(values)).ToArray());
        }

        // Всяка стойност се намира такава, каквато се вижда, и се записва така, както е написана.
        var (table, columns, rows) = await Load("every_type");
        Assert.Null((await browser.WriteAccessAsync(table, columns)).Reason);
        var changed = new Dictionary<string, string>
        {
            ["whole"] = "-7", ["exact"] = "1234567890123456789012345678.0123456789", ["cash"] = "-3.1234", ["ratio"] = "-3.3", ["wide"] = "1E+20", ["code"] = "xyz",
            ["active"] = "0", ["day"] = "2027-01-02", ["moment"] = "2027-01-02 03:04:05.007", ["small"] = "2027-01-02 03:04:00", ["precise"] = "2027-01-02 03:04:05.7654321",
            ["at"] = "23:59:59.5", ["zoned"] = "2027-01-02 03:04:05 -05:00", ["long_text"] = new string('ж', 5000) + " ", ["old_text"] = "Нов", ["settings"] = "<b>в</b>",
            ["node"] = "/2/3/", ["title"] = "О'Нийл \\ @old1"
        };
        foreach (var (name, value) in changed)
        {
            var index = Array.FindIndex(columns, column => column.Name == name);
            rows[0].Set(index, value);
            await browser.SaveRowsAsync(table, columns, [rows[0]]);
            Assert.Equal(value, name == "code" ? rows[0].Values[index]!.TrimEnd() : rows[0].Values[index]);
        }
        Assert.Equal(rows[0].Values[..^1], (await Load("every_type")).Rows[0].Values[..^1]);
        Assert.Equal(columns.Where(column => !changed.ContainsKey(column.Name)).Select(column => column.Name),
            columns.Where(column => browser.Describe(column).Generated).Select(column => column.Name));

        // Показаната заявка е валидна, също и при друг език, и прави същото. Старата чернова после не се записва.
        var title = Array.FindIndex(columns, column => column.Name == "title");
        rows[0].Set(title, "Ж \\ 'x'");
        rows[0].Set(9, "2027-02-03 00:00:00");
        await Execute("SET LANGUAGE British; " + browser.SaveStatement(table, columns, rows[0]).Render());
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [rows[0]]));
        var written = (await Load("every_type")).Rows[0];
        Assert.Equal(("Ж \\ 'x'", "2027-02-03 00:00:00"), (written.Values[title], written.Values[9]));

        // Празен нов ред взима ключа и стойностите по подразбиране от сървъра.
        var added = new DemoRow(new string?[columns.Length], isNew: true);
        await browser.SaveRowsAsync(table, columns, [added]);
        Assert.Equal(("без име", 36), (added.Values[title], added.Values[0]!.Length));
        await browser.DeleteRowsAsync(table, columns, [added, written]);
        Assert.Empty((await Load("every_type")).Rows);

        (table, columns, rows) = await Load("other_key");
        Assert.Equal([true, true, false], columns.Select(column => column.Primary));
        rows.Single(row => row.Values[0] == "2").Set(2, "Нов");
        await browser.SaveRowsAsync(table, columns, [rows.Single(row => row.Values[0] == "2")]);
        Assert.Equal(["Първи", "Нов"], (await Load("other_key")).Rows.OrderBy(row => row.Values[0]).Select(row => row.Values[2]));

        // Отказан ред връща цялата група, а черновите остават.
        (table, columns, rows) = await Load("legacy");
        var number = new DemoRow(new string?[2], isNew: true);
        number.Set(1, "три");
        var repeated = new DemoRow(new string?[2], isNew: true);
        repeated.Set(1, "едно");
        rows[1].Set(1, "друго");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [rows[1], number, repeated]));
        Assert.StartsWith("В уникална колона", refused.Message);
        Assert.True(rows[1].IsDirty && number.IsNew);
        Assert.Equal(["едно", "две"], (await Load("legacy")).Rows.Select(row => row.Values[1]));
        await browser.SaveRowsAsync(table, columns, [rows[1], number]);
        Assert.Equal("три", (await Load("legacy")).Rows.Single(row => row.Values[0] == number.Values[0]).Values[1]);
        // Разлика само в главна буква също е чужда промяна.
        await Execute("DISABLE TRIGGER noisy ON legacy; UPDATE legacy SET note = N'Едно' WHERE id = 1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, [rows[1], rows[0]]));
        Assert.Equal(3, (await Load("legacy")).Rows.Length);

        // Кирилица във varchar с латинска кодировка би станала на въпросителни.
        (table, columns, _) = await Load("latin");
        var lost = new DemoRow(new string?[2], isNew: true);
        lost.Set(0, "1");
        lost.Set(1, "Защо?");
        Assert.Contains("nvarchar", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [lost]))).Message);
        lost.Set(1, "Why?");
        await browser.SaveRowsAsync(table, columns, [lost]);

        foreach (var name in new[] { "unkeyed_notes", "warm" })
        {
            var closed = new SqlTable(browser, "dbo", name);
            Assert.NotNull((await browser.WriteAccessAsync(closed, await browser.ColumnsAsync(closed))).Reason);
        }
        foreach (var other in new[] { Open("handy_editor", "handy-edit-demo", false), Open("handy_reader", "handy-demo-readonly", true) })
        {
            var closed = new SqlTable(other, "dbo", "legacy");
            Assert.NotNull((await other.WriteAccessAsync(closed, await other.ColumnsAsync(closed))).Reason);
        }
        await Execute("DROP TABLE every_type, other_key, legacy, latin; ALTER LOGIN handy_editor WITH DEFAULT_LANGUAGE = us_english");
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        browser.Disconnect();
    }

    [Fact]
    public async Task Changes_the_structure_in_one_transaction()
    {
        await using var admin = new Microsoft.Data.SqlClient.SqlConnection("Server=127.0.0.1,33323;User ID=handy_editor;Password=handy-edit-demo;Database=handy_demo;TrustServerCertificate=true");
        await admin.OpenAsync();
        async Task<string?> Execute(string sql)
        {
            await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql, admin);
            return (await command.ExecuteScalarAsync())?.ToString();
        }
        var server = new SqlServerBrowser("Тест", "127.0.0.1", 33323, "handy_editor", "handy-edit-demo", "", allowWrites: true);
        var browser = (SqlServerBrowser)(await server.DiscoverAsync()).Children!.Single(node => node.Label == "handy_demo").Database!;
        await Execute("""
            DROP VIEW IF EXISTS design.bound, design.seen; DROP TABLE IF EXISTS design.children, design.[Стари], design.[Нова], design.parents; DROP SCHEMA IF EXISTS design;
            """);
        await browser.CreateSchemaAsync(SqlServerStructure.NewSchema("design"));
        Assert.Contains("Вече има", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.CreateSchemaAsync(SqlServerStructure.NewSchema("design")))).Message);
        await Execute("""
            CREATE TABLE design.parents (id int PRIMARY KEY, code varchar(10) UNIQUE);
            INSERT INTO design.parents VALUES (1, 'a'), (2, 'b');
            CREATE TABLE design.[Стари] (id int IDENTITY CONSTRAINT old_key PRIMARY KEY WITH (FILLFACTOR = 90), name nvarchar(20) CONSTRAINT named DEFAULT N'О''Нийл', amount varchar(10) DEFAULT '0',
                parent_id int CONSTRAINT to_old REFERENCES design.parents, [Дата] datetime2(3) DEFAULT SYSDATETIME(), size int, twice AS (size * 2), version rowversion, flag int,
                price decimal(8,2) DEFAULT 1.5, latin varchar(10) COLLATE Latin1_General_CI_AS, big int NOT NULL, CONSTRAINT positive CHECK (size > 0), CONSTRAINT [is flag] CHECK (flag IN (0, 1) OR '[flag]' = 'x'));
            CREATE INDEX plain ON design.[Стари] (name, [Дата] DESC);
            CREATE INDEX partial ON design.[Стари] (flag) INCLUDE (amount) WHERE flag > 0;
            CREATE UNIQUE INDEX single ON design.[Стари] (parent_id, big) WITH (DATA_COMPRESSION = PAGE);
            CREATE TABLE design.children (id int PRIMARY KEY, old_id int CONSTRAINT to_big REFERENCES design.[Стари]);
            EXEC sp_addextendedproperty 'MS_Description', N'Размер', 'SCHEMA', 'design', 'TABLE', N'Стари', 'COLUMN', 'size';
            INSERT INTO design.[Стари] (name, amount, parent_id, size, flag, big) VALUES ('a', '12', 1, 3, 1, 1), ('b', '7', 2, 4, 0, 2);
            """);
        await Execute("CREATE VIEW design.bound WITH SCHEMABINDING AS SELECT price FROM design.[Стари]");
        await Execute("CREATE VIEW design.seen AS SELECT latin FROM design.[Стари]");
        var rules = browser.Structure;
        var table = new SqlTable(browser, "design", "Стари");
        StructureEdit With(TableStructure from, Func<ColumnDraft, ColumnDraft?> change, params ColumnDraft[] added)
        {
            var columns = from.Columns.Select(column => new ColumnEdit(column, change(column.Values))).ToArray();
            // Прозорецът подава частите на индекса с новите имена и без махнатите колони.
            return new(from, [.. columns, .. added.Select(draft => new ColumnEdit(null, draft))], "", from.Comment, "")
            {
                Indexes = from.Indexes.Select(index => new IndexEdit(index, index.Values with
                {
                    Parts = index.Values.Parts.Select(part => (part, now: columns.First(column => column.Original!.Values.Name == part.Column).Draft))
                        .Where(item => item.now is not null).Select(item => item.part with { Column = item.now!.Name }).ToArray()
                })).ToArray()
            };
        }
        async Task<TableStructure> Apply(StructureEdit edit)
        {
            await browser.ChangeStructureAsync(table, edit, rules.Plan(table, edit)!, default);
            return await browser.StructureAsync(table);
        }
        string Refused(TableStructure from, Func<ColumnDraft, ColumnDraft?> change) => Assert.Throws<FormatException>(() => rules.Plan(table, With(from, change))).Message;

        var first = await browser.StructureAsync(table);
        ExistingColumn Column(TableStructure from, string name) => from.Columns.Single(column => column.Values.Name == name);
        Assert.Null(rules.Plan(table, With(first, draft => draft)));
        Assert.Equal(new ColumnDraft("name", "nvarchar(20)", true, DefaultKind.Value, "О'Нийл", ""), Column(first, "name").Values);
        Assert.Equal((DefaultKind.Expression, "sysdatetime()"), (Column(first, "Дата").Values.DefaultKind, Column(first, "Дата").Values.Default));
        Assert.Equal((DefaultKind.Value, "1.5"), (Column(first, "price").Values.DefaultKind, Column(first, "price").Values.Default));
        Assert.Equal(("Размер", "Latin1_General_CI_AS", "IDENTITY(1,1)"), (Column(first, "size").Values.Comment, Column(first, "latin").Values.Collation, Column(first, "id").Kept));
        Assert.Equal(["twice", "version"], first.Columns.Where(column => column.Locked).Select(column => column.Values.Name));
        Assert.Equal([("old_key", false), ("partial", true), ("plain", false), ("single", false)], first.Indexes.Select(index => (index.Values.Name, index.Locked)));
        Assert.Equal(new IndexPart("Дата", "", true), first.Indexes[2].Values.Parts[1]);

        // Каквото сървърът ще откаже, се казва още преди изпълнението.
        Assert.Contains("design.bound", Refused(first, draft => draft.Name == "price" ? null : draft));
        Assert.Contains("twice", Refused(first, draft => draft.Name == "size" ? draft with { Name = "Размер" } : draft));
        Assert.Contains("to_big", Refused(first, draft => draft.Name == "id" ? draft with { Type = "bigint" } : draft));
        Assert.Contains("to_old", Refused(first, draft => draft.Name == "parent_id" ? draft with { Type = "bigint" } : draft));
        Assert.Contains("IDENTITY", Refused(first, draft => draft.Name == "id" ? draft with { DefaultKind = DefaultKind.None } : draft));
        Assert.Contains("partial", Refused(first, draft => draft.Name == "amount" ? draft with { Type = "int" } : draft));
        Assert.Contains("partial", Refused(first, draft => draft.Name == "flag" ? draft with { Name = "other" } : draft));
        Assert.Contains("дължина", Refused(first, draft => draft.Name == "name" ? draft with { Type = "nvarchar" } : draft));
        Assert.Contains("число", Refused(first, draft => draft.Name == "big" ? draft with { DefaultKind = DefaultKind.Value, Default = "x" } : draft));
        Refused(first, draft => draft.Name == "big" ? draft with { Type = "int NULL; DROP TABLE x" } : draft);
        Refused(first, draft => draft.Name == "big" ? draft with { DefaultKind = DefaultKind.Expression, Default = "1) DROP TABLE x --" } : draft);

        // Всичко наведнъж: имена, типове, стойности, махнати и нови колони, индекси, проверки и ключове.
        var edit = With(first, draft => draft.Name switch
        {
            "name" => draft with { Name = "title", Type = "nvarchar(80)", Nullable = false, Comment = "Име на 'реда'" },
            "amount" => draft with { DefaultKind = DefaultKind.None, Default = "" },
            "Дата" or "size" or "twice" => null,
            "flag" => draft with { Name = "active flag" },
            "big" => draft with { Type = "bigint", DefaultKind = DefaultKind.Value, Default = "2.0" },
            "latin" => draft with { Name = "LATIN", Type = "varchar(20)", Collation = "" },
            _ => draft
        }, new ColumnDraft("name", "nvarchar(50)", true, DefaultKind.Value, "нов \\ 'x'", ""), new ColumnDraft("made", "datetime2(0)", false, DefaultKind.Expression, "GETDATE()", "Кога")) with
        {
            Comment = "Таблица",
            DroppedForeignKeys = [first.ForeignKeys.Single()],
            NewForeignKeys = [new ForeignKeyDraft("to_parent", [new("parent_id")], "parents", [new("id")], "CASCADE", "NO ACTION")]
        };
        edit = edit with
        {
            Indexes = [.. edit.Indexes.Select(index => index.Original!.Locked ? index with { Draft = null } : index), new(null, new("", IndexKind.Unique, [new("title"), new("name")])), new(null, new("", IndexKind.Index, [new("made", "", true)]))]
        };
        var plan = rules.Plan(table, edit)!;
        Assert.Contains(plan.Warnings, warning => warning.Contains("design.seen"));
        Assert.Contains(plan.Warnings, warning => warning.Contains("plain остава без Дата"));
        Assert.Contains(plan.Warnings, warning => warning.Contains("проверката positive"));
        // Показаният текст също е валиден, когато се изпълни наведнъж.
        await Execute(plan.Sql.Replace("COMMIT", "ROLLBACK"));
        var second = await Apply(edit);
        Assert.Equal(["id", "title", "amount", "parent_id", "version", "active flag", "price", "LATIN", "big", "name", "made"], second.Columns.Select(column => column.Values.Name));
        Assert.Equal(new ColumnDraft("title", "nvarchar(80)", false, DefaultKind.Value, "О'Нийл", "Име на 'реда'"), Column(second, "title").Values);
        Assert.Equal("named", Column(second, "title").DefaultName);
        Assert.Equal(("bigint", "2.0"), (Column(second, "big").Values.Type, Column(second, "big").Values.Default));
        Assert.Equal(DefaultKind.None, Column(second, "amount").Values.DefaultKind);
        Assert.Equal("", Column(second, "LATIN").Values.Collation);
        Assert.Equal("Таблица", second.Comment);
        Assert.Contains("[active flag]", second.Checks.Single());
        Assert.Contains("'[flag]'", second.Checks.Single());
        Assert.Equal([new IndexPart("title")], second.Indexes.Single(index => index.Values.Name == "plain").Values.Parts);
        Assert.Contains("DATA_COMPRESSION = PAGE", second.Indexes.Single(index => index.Values.Name == "single").Definition);
        Assert.Contains("FILLFACTOR = 90", second.Indexes[0].Definition);
        Assert.Contains(second.Indexes, index => index.Values.Name == "IX_Стари_made");
        Assert.Equal(5, second.Indexes.Count);
        Assert.Equal("to_parent", second.ForeignKeys.Single().Name);
        // Наличните редове получават стойността по подразбиране и в колона, която допуска NULL.
        Assert.Equal("2", await Execute("SELECT COUNT(name) FROM design.[Стари]"));

        // Само новото име на индекса не го създава наново.
        var renamed = With(second, draft => draft);
        renamed = renamed with { Indexes = renamed.Indexes.Select(index => index.Draft!.Name == "plain" ? index with { Draft = index.Draft with { Name = "Индекс" } } : index).ToArray() };
        Assert.StartsWith("EXEC sys.sp_rename", rules.Plan(table, renamed)!.Sql);
        var third = await Apply(renamed);

        // Грешка в последната стъпка връща и всичко преди нея.
        var wrong = With(third, draft => draft.Name == "made" ? null : draft.Name == "title" ? draft with { Type = "int", DefaultKind = DefaultKind.None, Default = "" } : draft);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ChangeStructureAsync(table, wrong, rules.Plan(table, wrong)!, default));
        Assert.Contains("не е променена", refused.Message);
        Assert.Equal(third.Definition, (await browser.StructureAsync(table)).Definition);

        // Чужда промяна след прегледа спира изпълнението.
        await Execute("ALTER TABLE design.[Стари] ADD other int");
        var late = With(third, draft => draft.Name == "made" ? null : draft);
        Assert.Contains("междувременно", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.ChangeStructureAsync(table, late, rules.Plan(table, late)!, default))).Message);

        // Първичният ключ с по-голям тип се създава наново, след като никой не сочи към него.
        await Execute("ALTER TABLE design.children DROP CONSTRAINT to_big");
        var wide = await Apply(With(await browser.StructureAsync(table), draft => draft.Name == "id" ? draft with { Type = "bigint" } : draft.Name == "other" ? null : draft));
        Assert.Equal(("bigint", DefaultKind.AutoIncrement, "old_key"), (wide.Columns[0].Values.Type, wide.Columns[0].Values.DefaultKind, wide.Indexes[0].Values.Name));

        // Нова таблица с всичко, което предлага прозорецът.
        var made = new SqlTable(browser, "design", "Нова");
        var creation = new StructureEdit(await browser.NewStructureAsync("design"), [new(null, new("id", "bigint", false, DefaultKind.AutoIncrement, "", "Номер")),
            new(null, new("Код", "varchar(10)", false, DefaultKind.None, "", "", "Latin1_General_100_BIN2")), new(null, new("parent", "int", true, DefaultKind.None, "", "")),
            new(null, new("on", "bit", false, DefaultKind.Value, "1", "")), new(null, new("made", "datetime2(0)", false, DefaultKind.Expression, "getdate()", ""))], "", "Проба", "")
        {
            Indexes = [new(null, new("PRIMARY", IndexKind.Primary, [new("id")])), new(null, new("newest", IndexKind.Index, [new("made", "", true)])), new(null, new("", IndexKind.Unique, [new("Код")]))],
            NewForeignKeys = [new("", [new("parent")], "design.parents", [new("id")], "SET NULL", "NO ACTION")]
        };
        await browser.CreateTableAsync(made, creation, rules.Create(made, creation), default);
        var result = await browser.StructureAsync(made);
        Assert.Equal(creation.Columns.Select(column => column.Draft), result.Columns.Select(column => column.Values));
        Assert.Equal([IndexKind.Primary, IndexKind.Unique, IndexKind.Index], result.Indexes.Select(index => index.Values.Kind).Order());
        Assert.Contains("Вече има", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.CreateTableAsync(made, creation, rules.Create(made, creation), default))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.StructureAsync(new SqlTable(browser, "design", "seen")));
        Assert.Contains("Cyrillic_General_100_CI_AS", await browser.CollationsAsync());
        await browser.DropAsync(await browser.PlanDropAsync("design", null, default), default);
        server.Disconnect();
    }

    [Fact]
    public async Task Drops_only_what_was_reviewed()
    {
        const string address = "Server=127.0.0.1,33323;User ID=sa;Password=Handy-Test-Admin1;TrustServerCertificate=true;Pooling=false;Database=";
        async Task Execute(string sql, string database = "master")
        {
            await using var admin = new Microsoft.Data.SqlClient.SqlConnection(address + database);
            await admin.OpenAsync();
            await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql, admin);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("DROP DATABASE IF EXISTS [Нова база]");
        var server = new SqlServerBrowser("Тест", "127.0.0.1", 33323, "sa", "Handy-Test-Admin1", "", allowWrites: true);
        await server.CreateDatabaseAsync(SqlServerStructure.NewDatabase("Нова база", "Cyrillic_General_100_CI_AS"));
        var inside = (SqlServerBrowser)(await server.DiscoverAsync()).Children!.Single(node => node.Label == "Нова база").Database!;
        Assert.True(await server.ExistsAsync("Нова база"));
        await inside.CreateSchemaAsync(SqlServerStructure.NewSchema("За триене"));
        Task Inside(string sql) => Execute(sql, "Нова база");
        await Inside("CREATE SEQUENCE [За триене].numbers; CREATE TYPE [За триене].phone FROM varchar(20)");
        await Inside("""
            CREATE TABLE [За триене].a (id int PRIMARY KEY DEFAULT NEXT VALUE FOR [За триене].numbers, b int, tel [За триене].phone); CREATE TABLE [За триене].b (id int PRIMARY KEY, a int REFERENCES [За триене].a);
            ALTER TABLE [За триене].a ADD CONSTRAINT ab FOREIGN KEY (b) REFERENCES [За триене].b;
            CREATE TABLE dbo.outside (id int PRIMARY KEY, a int CONSTRAINT held REFERENCES [За триене].a);
            """);
        await Inside("CREATE FUNCTION [За триене].twice(@x int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @x * 2 END");
        await Inside("ALTER TABLE [За триене].b ADD doubled AS ([За триене].twice(a))");
        await Inside("CREATE VIEW [За триене].low WITH SCHEMABINDING AS SELECT id FROM [За триене].a");
        await Inside("CREATE VIEW [За триене].high WITH SCHEMABINDING AS SELECT id FROM [За триене].low");
        await Inside("CREATE VIEW dbo.watching AS SELECT id FROM [За триене].b");
        await Inside("CREATE TRIGGER [За триене].noisy ON [За триене].b AFTER INSERT AS RETURN");

        Assert.Contains("dbo.outside", (await inside.PlanDropAsync("За триене", null, default)).Blocked);
        Assert.Contains("low", (await inside.PlanDropAsync("За триене", ["a"], default)).Blocked);
        await Inside("ALTER TABLE outside DROP CONSTRAINT held");
        var plan = await inside.PlanDropAsync("За триене", null, default);
        Assert.Null(plan.Blocked);
        Assert.Equal(["a", "b", "high", "low"], plan.Items.Select(item => item.Name));
        Assert.Equal(["noisy", "twice"], plan.Triggers.Concat(plan.Routines));
        Assert.Contains(plan.Notes, note => note.Contains("dbo.watching"));
        Assert.Contains(plan.Notes, note => note.Contains("numbers") && note.Contains("phone"));
        await Inside("CREATE TABLE [За триене].later (id int)");
        Assert.Contains("след прегледа", (await Assert.ThrowsAsync<InvalidOperationException>(() => inside.DropAsync(plan, default))).Message);
        await inside.DropAsync(await inside.PlanDropAsync("За триене", ["later"], default), default);
        await inside.DropAsync(plan, default);
        Assert.False(await inside.ExistsAsync("За триене"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => inside.PlanDropAsync("dbo", null, default));

        var whole = await server.PlanDropAsync("Нова база", null, default);
        Assert.Equal(["outside", "watching"], whole.Items.Select(item => item.Name));
        await server.DropAsync(whole, default);
        Assert.False(await server.ExistsAsync("Нова база"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.PlanDropAsync("master", null, default));
        server.Disconnect();
    }
}
