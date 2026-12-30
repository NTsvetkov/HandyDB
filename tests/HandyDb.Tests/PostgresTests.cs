namespace HandyDb.Tests;

public sealed class PostgresSqlTests
{
    [Fact]
    public void Splits_outside_quotes_and_comments() =>
        Assert.Equal(["SELECT $$a;b$$, E'\\';'", "WITH \"x;\" AS (SELECT 1) SELECT 2"],
            ReadOnlySql.SplitPostgres("-- първа;\nSELECT $$a;b$$, E'\\';'; /* a /* ; */ b */ ;\nWITH \"x;\" AS (SELECT 1) SELECT 2 -- край"));

    [Theory]
    [InlineData("DELETE FROM t")]
    [InlineData("SET default_transaction_read_only = off")]
    [InlineData("SELECT 1; COMMIT")]
    [InlineData("SELECT 'незатворен")]
    public void Rejects_other_statements(string sql) =>
        Assert.Throws<InvalidOperationException>(() => ReadOnlySql.ValidatePostgres(sql));

    [Theory]
    [InlineData("select a::int, tags[1] from t where a is distinct from -1 and b @> '{1}' and d=-1",
        "SELECT\n    a::int,\n    tags[1]\nFROM t\nWHERE a IS DISTINCT FROM -1\n    AND b @> '{1}'\n    AND d = -1")]
    [InlineData("select u&'a', e'\\'' from \"T\" full join x using (id)",
        "SELECT\n    u&'a',\n    e'\\''\nFROM \"T\"\nFULL JOIN x USING (id)")]
    public void Formats(string sql, string expected) => Assert.Equal(expected, SqlText.Format(sql, SqlDialect.Postgres));
}

// Работи само с временната база от compose.test.yaml.
[Trait("Category", "Database")]
public sealed class PostgresDatabaseTests
{
    [Fact]
    public async Task Reads_schemas_pages_filters_and_queries()
    {
        var server = new PostgresBrowser("Тест", "127.0.0.1", 33321, "handy_reader", "handy-demo-readonly", "handy_demo");
        var databases = (await server.DiscoverAsync()).Children!;
        Assert.Contains("shop_demo", databases.Select(node => node.Label));
        var browser = databases.Single(node => node.Label == "handy_demo").Database!;
        var schemas = await browser.SchemaNodesAsync();
        Assert.Equal(["archive", "public"], schemas.Select(node => node.Label));
        var tables = schemas[1].Children!.SelectMany(node => node.Group is null ? [node] : node.Children!).Where(node => node.LiveTable is not null).ToDictionary(node => node.Label, node => node.LiveTable!);
        // Другият тест добавя свои таблици в същата база.
        Assert.Subset(tables.Keys.ToHashSet(), new HashSet<string> { "measurements", "notes", "stations", "unkeyed_notes", "warm", "Видове стойности" });

        var table = tables["measurements"];
        var columns = await browser.ColumnsAsync(table);
        Assert.Equal([true, false, false, false, false, false], columns.Select(column => column.Primary));
        // Числата се подреждат като числа, макар да се четат като текст.
        var page = await browser.PageAsync(table, columns, 0, false, 10, 5, null);
        Assert.Equal((string?[])["6", "7", "8", "9", "10"], page.Rows.Take(5).Select(row => row[0]));
        Assert.True(page.HasNext);

        async Task<long> Count(SqlTable from, SqlColumn[] fields, int column, FilterOperator operation, string value) =>
            await browser.CountAsync(from, fields, new(false, [new(column, operation, value)]), default);
        Assert.Equal(1, await Count(table, columns, 0, FilterOperator.Equal, "7"));
        Assert.Equal(0, await Count(table, columns, 0, FilterOperator.Equal, "7.5"));
        Assert.Equal(2505, await Count(table, columns, 0, FilterOperator.Less, "99999999999"));
        Assert.Equal(835, await Count(table, columns, 4, FilterOperator.Equal, "дъжд"));
        Assert.Equal(835, await Count(table, columns, 4, FilterOperator.Contains, "ДЪЖ"));
        Assert.Equal(835, await Count(table, columns, 5, FilterOperator.IsNull, ""));

        var types = tables["Видове стойности"];
        var kinds = await browser.ColumnsAsync(types);
        // Подредба и филтър работят за всеки тип, и за json и point, които нямат сравнение.
        for (var index = 0; index < kinds.Length; index++)
            await browser.PageAsync(types, kinds, index, true, 10, 0, new(true, [new(index, FilterOperator.IsNull, ""), new(index, FilterOperator.Contains, "1")]));
        Assert.Equal(1, await Count(types, kinds, 10, FilterOperator.Equal, "(1,2)"));
        var values = (await browser.PageAsync(types, kinds, null, false, 10, 0, null)).Rows;
        Assert.Equal((string?[])["00000000-0000-0000-0000-00000000000a", "true", "2026-12-26", "12345678901234567890.123456789", "0.1", "[2 bytes]",
            "{\"език\": \"bg\"}", "{\"b\": 1,  \"a\": 2}", "192.168.0.1", "1 day 02:00:00", "(1,2)"], values[0]);
        Assert.Equal((string?[])["infinity", "NaN", "-Infinity", null], values[1][2..6]);

        var query = await browser.QueryAsync("archive", "SELECT note, raw, id FROM measurements, \"Видове стойности\" ORDER BY active DESC", default);
        Assert.Equal((string?[])["От друга схема", "[2 bytes]", "1"], query.Rows[0]);
        Assert.Equal([false, false, true], query.Numeric!);
        Assert.True((await browser.QueryAsync("public", "SELECT * FROM generate_series(1, 5000)", default)).Truncated);
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
            browser.QueryAsync("public", "WITH x AS (INSERT INTO stations (name) VALUES ('x') RETURNING id) SELECT * FROM x", default));

        var summaries = await browser.SummariesAsync("public", true, default);
        Assert.Contains(summaries, item => item is { Table.Name: "measurements", Rows: 2505, Bytes: > 0 });
        Assert.Equal(2505, await browser.EstimateAsync(table, default));
        Assert.Contains(await browser.TablesAsync("public"), item => item.Name == "stations" && item.Columns.Contains(("name", "character varying(60)")));

        var path = Path.GetTempFileName();
        try
        {
            Assert.Equal(2505, await browser.ExportAsync(table, columns, 0, true, null, ';', path, new Progress<long>(), default));
            Assert.StartsWith("2505", File.ReadLines(path).ElementAt(1));
        }
        finally
        {
            File.Delete(path);
        }
        server.Disconnect();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.ColumnsAsync(table));

        var refused = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
            new PostgresBrowser("Тест", "127.0.0.1", 33321, "handy_reader", "", "handy_demo").TestAsync());
        Assert.True(new PostgresBrowser("Тест", "127.0.0.1", 33321, "handy_reader", "", "handy_demo").NeedsPassword(refused));
    }

    [Fact]
    public async Task Writes_rows_of_every_type_in_one_transaction()
    {
        await using var admin = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=33321;Username=postgres;Password=handy-test-root;Database=handy_demo");
        async Task Execute(string sql)
        {
            await using var command = admin.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("""
            DROP TABLE IF EXISTS every_type, other_key, legacy, trigger_test;
            CREATE TABLE every_type (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), whole smallint, exact numeric, ratio real, wide double precision, code char(5),
                active boolean, day date, moment timestamptz, at time, span interval, tags text[], settings jsonb, original json, address inet, place point,
                sky sky, hours int4range, raw bytea, title varchar(20) NOT NULL DEFAULT 'без име', upper text GENERATED ALWAYS AS (upper(title)) STORED);
            INSERT INTO every_type (whole, exact, ratio, wide, code, active, day, moment, at, span, tags, settings, original, address, place, sky, hours, raw)
            VALUES (1, 1.50, 21.1, 0.1, 'ab', true, 'infinity', '2026-12-26 09:05:03.123456+02', '08:30', '1 mon 2 days', '{a,"b c",NULL}',
                '{"b":1}', '{"b": 1,  "a": 2}', '10.0.0.1', '(1,2)', 'ясно', '[1,5)', '\x0102');
            CREATE TABLE other_key (a int NOT NULL, b text NOT NULL, note text, UNIQUE (b, a) INCLUDE (note));
            INSERT INTO other_key VALUES (1, 'x', 'Първи'), (2, 'x', 'Втори');
            CREATE TABLE legacy (id serial PRIMARY KEY, note text UNIQUE);
            INSERT INTO legacy (note) VALUES ('едно'), ('две');
            GRANT SELECT, INSERT, UPDATE, DELETE ON every_type, other_key, legacy TO handy_editor;
            GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO handy_editor;
            GRANT SELECT ON every_type TO handy_reader;
            """);
        SqlBrowser Open(string user, string password, bool writes) =>
            new PostgresBrowser("Тест", "127.0.0.1", 33321, user, password, "handy_demo", writes);
        var browser = Open("handy_editor", "handy-edit-demo", true);
        async Task<(SqlTable Table, SqlColumn[] Columns, DemoRow[] Rows)> Load(string name)
        {
            var table = new SqlTable(browser, "public", name);
            var columns = await browser.ColumnsAsync(table);
            var page = await browser.PageAsync(table, columns, null, false, 100, 0, null, fullValues: true);
            return (table, columns, page.Rows.Select(values => new DemoRow(values)).ToArray());
        }

        // Всяка стойност се намира такава, каквато се вижда, и се записва така, както е написана.
        var (table, columns, rows) = await Load("every_type");
        Assert.Null((await browser.WriteAccessAsync(table, columns)).Reason);
        string[] changed = ["", "-7", "12345678901234567890.123456789", "-3.5", "1e+20", "xyz", "false", "2027-01-02", "2027-01-02 03:04:05+00", "23:59:59", "3 days",
            "{x,\"y, z\"}", "{\"език\": \"bg\"}", "[1,  2]", "192.168.0.0/24", "(3,4)", "дъжд", "[2,9)", "", "О'Нийл \\ @old1"];
        for (var index = 1; index < changed.Length; index++)
            if (columns[index].Type != "bytea")
            {
                rows[0].Set(index, changed[index]);
                await browser.SaveRowsAsync(table, columns, [rows[0]]);
                Assert.False(rows[0].IsDirty);
                var expected = changed[index];
                if (columns[index].Type == "timestamptz")
                {
                    // Сървърът връща същия момент в часовата зона на сесията, която може да не е UTC.
                    await using var moment = admin.CreateCommand("SELECT $1::timestamptz::text");
                    moment.Parameters.AddWithValue(expected);
                    expected = (string)(await moment.ExecuteScalarAsync())!;
                }
                Assert.Equal(expected, rows[0].Values[index]!.TrimEnd());
            }
        Assert.Equal("О'НИЙЛ \\ @OLD1", rows[0].Values[^1]);
        Assert.Equal(rows[0].Values, (await Load("every_type")).Rows[0].Values);
        Assert.True(browser.Describe(columns[0]).Generated && browser.Describe(columns[^1]).Generated && browser.Describe(columns[18]).Generated);

        // Показаната заявка е валидна и прави същото.
        rows[0].Set(19, "Ж \\ 'x'");
        await Execute(browser.SaveStatement(table, columns, rows[0]).Render());
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [rows[0]]));
        Assert.Equal("Ж \\ 'x'", (await Load("every_type")).Rows[0].Values[19]);

        // Празен нов ред взима ключа и стойностите по подразбиране от сървъра.
        var added = new DemoRow(new string?[columns.Length], isNew: true);
        await browser.SaveRowsAsync(table, columns, [added]);
        Assert.Equal("без име", added.Values[19]);
        Assert.Equal(36, added.Values[0]!.Length);
        await browser.DeleteRowsAsync(table, columns, [added, (await Load("every_type")).Rows.Single(row => row.Values[0] != added.Values[0])]);
        Assert.Empty((await Load("every_type")).Rows);

        // Без първичен ключ стига уникален индекс без NULL. INCLUDE колоната не е част от него.
        (table, columns, rows) = await Load("other_key");
        Assert.Equal([true, true, false], columns.Select(column => column.Primary));
        rows[1].Set(2, "Нов");
        await browser.SaveRowsAsync(table, columns, [rows[1]]);
        Assert.Equal(["Първи", "Нов"], (await Load("other_key")).Rows.OrderBy(row => row.Values[0]).Select(row => row.Values[2]));

        // Отказан ред връща цялата група, а черновите остават.
        (table, columns, rows) = await Load("legacy");
        var number = new DemoRow(new string?[2], isNew: true);
        number.Set(1, "три");
        var repeated = new DemoRow(new string?[2], isNew: true);
        repeated.Set(1, "едно");
        rows[1].Set(1, "друго");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [rows[1], number, repeated]));
        Assert.Contains("(note)=(едно)", refused.Message);
        Assert.True(rows[1].IsDirty && number.IsNew);
        Assert.Equal(["едно", "две"], (await Load("legacy")).Rows.Select(row => row.Values[1]));
        await browser.SaveRowsAsync(table, columns, [rows[1], number]);
        Assert.True(int.Parse(number.Values[0]!) > 2);
        await Execute("UPDATE legacy SET note = 'чуждо' WHERE id = 1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, [rows[1], rows[0]]));
        Assert.Equal(3, (await Load("legacy")).Rows.Length);

        foreach (var name in new[] { "unkeyed_notes", "warm" })
        {
            var closed = new SqlTable(browser, "public", name);
            Assert.NotNull((await browser.WriteAccessAsync(closed, await browser.ColumnsAsync(closed))).Reason);
        }
        // SQL табът остава само за четене и когато записът е разрешен.
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
            browser.QueryAsync("public", "WITH x AS (DELETE FROM legacy RETURNING id) SELECT * FROM x", default));
        foreach (var other in new[] { Open("handy_editor", "handy-edit-demo", false), Open("handy_reader", "handy-demo-readonly", true) })
        {
            var closed = new SqlTable(other, "public", "every_type");
            Assert.NotNull((await other.WriteAccessAsync(closed, await other.ColumnsAsync(closed))).Reason);
            other.Disconnect();
        }
        browser.Disconnect();
    }

    [Fact]
    public async Task A_case_insensitive_collation_cannot_hide_a_concurrent_change()
    {
        await using var admin = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=33321;Username=postgres;Password=handy-test-root;Database=handy_demo");
        async Task Run(string sql)
        {
            await using var command = admin.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        await Run("""
            CREATE SCHEMA row_checks;
            CREATE COLLATION row_checks.folded (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
            CREATE TABLE row_checks.labels (id integer PRIMARY KEY, label text COLLATE row_checks.folded);
            INSERT INTO row_checks.labels VALUES (1, 'abc');
            """);
        var browser = new PostgresBrowser("Тест", "127.0.0.1", 33321, "postgres", "handy-test-root", "handy_demo", allowWrites: true);
        try
        {
            var table = new SqlTable(browser, "row_checks", "labels");
            var columns = await browser.ColumnsAsync(table);
            var row = new DemoRow(Assert.Single((await browser.PageAsync(table, columns, null, false, 1, 0, null, fullValues: true)).Rows));
            row.Set(1, "mine");
            await Run("UPDATE row_checks.labels SET label = 'ABC' WHERE id = 1");
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [row]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, [row]));
            Assert.Equal("ABC", Assert.Single((await browser.PageAsync(table, columns, null, false, 1, 0, null)).Rows)[1]);

            // Ключът на обикновена таблица не ограничава редовете, които идват от наследниците ѝ.
            await Run("CREATE TABLE row_checks.child () INHERITS (row_checks.labels); INSERT INTO row_checks.child VALUES (1, 'abc')");
            Assert.NotNull((await browser.WriteAccessAsync(table, columns)).Reason);
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, [row]));
            Assert.Equal(2, await browser.CountAsync(table, columns, null, default));
        }
        finally
        {
            browser.Disconnect();
            await Run("DROP SCHEMA row_checks CASCADE");
        }
    }

    [Fact]
    public async Task Changes_the_structure_in_one_transaction()
    {
        await using var admin = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=33321;Username=handy_editor;Password=handy-edit-demo;Database=handy_demo");
        async Task<string?> Execute(string sql)
        {
            await using var command = admin.CreateCommand(sql);
            return (await command.ExecuteScalarAsync())?.ToString();
        }
        await Execute("""
            DROP SCHEMA IF EXISTS design CASCADE;
            CREATE SCHEMA design;
            CREATE TABLE design.parents (id integer PRIMARY KEY, code text UNIQUE);
            INSERT INTO design.parents VALUES (1, 'a'), (2, 'b');
            CREATE TABLE design."Стари" (id serial PRIMARY KEY, name character varying(20) DEFAULT 'О''Нийл'::character varying, amount text DEFAULT '0', parent_id integer,
                "Дата" timestamp(3) with time zone DEFAULT now(), size integer, twice integer GENERATED ALWAYS AS (size * 2) STORED, data jsonb, flag integer,
                price numeric(8,2) DEFAULT 1.5, CONSTRAINT positive CHECK (size > 0));
            CREATE INDEX plain ON design."Стари" (name, "Дата" DESC);
            CREATE INDEX partial ON design."Стари" (lower(name)) WHERE size > 1;
            CREATE UNIQUE INDEX single ON design."Стари" (parent_id, size);
            CREATE INDEX documents ON design."Стари" USING gin (data);
            CREATE VIEW design.seen AS SELECT price FROM design."Стари";
            COMMENT ON COLUMN design."Стари".size IS 'Размер';
            INSERT INTO design."Стари" (name, amount, parent_id, size, flag) VALUES ('a', '12', 1, 3, 1), ('b', '7', 2, 4, 0);
            """);
        SqlBrowser browser = new PostgresBrowser("Тест", "127.0.0.1", 33321, "handy_editor", "handy-edit-demo", "handy_demo", true);
        var rules = browser.Structure;
        var table = new SqlTable(browser, "design", "Стари");
        StructureEdit Unchanged(TableStructure from) => new(from, from.Columns.Select(column => new ColumnEdit(column, column.Values)).ToArray(), "", from.Comment, "")
        {
            Indexes = from.Indexes.Select(index => new IndexEdit(index, index.Values)).ToArray()
        };
        StructureEdit With(TableStructure from, Func<ColumnDraft, ColumnDraft?> change, params ColumnDraft[] added)
        {
            var columns = from.Columns.Select(column => new ColumnEdit(column, change(column.Values))).ToArray();
            // Прозорецът подава частите на индекса с новите имена и без махнатите колони.
            return Unchanged(from) with
            {
                Columns = [.. columns, .. added.Select(draft => new ColumnEdit(null, draft))],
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

        var first = await browser.StructureAsync(table);
        Assert.Null(rules.Plan(table, Unchanged(first)));
        Assert.Equal(("varchar(20)", DefaultKind.Value, "О'Нийл"), (first.Columns[1].Values.Type, first.Columns[1].Values.DefaultKind, first.Columns[1].Values.Default));
        Assert.Equal("timestamptz(3)", first.Columns[4].Values.Type);
        Assert.Equal("Размер", first.Columns[5].Values.Comment);
        Assert.True(first.Columns[6].Locked);
        Assert.Single(first.Checks);
        Assert.Equal(["documents", "partial", "plain", "single"], first.Indexes.Skip(1).Select(index => index.Values.Name));
        Assert.Equal([false, true, false, false], first.Indexes.Skip(1).Select(index => index.Locked));
        Assert.Equal(new IndexPart("Дата", "", true), first.Indexes[3].Values.Parts[1]);

        // Изгледът и изчислимата колона пазят колоните, които ползват.
        Assert.Contains("design.seen", Assert.Throws<FormatException>(() => rules.Plan(table, With(first, draft => draft.Name == "price" ? null : draft))).Message);
        Assert.Contains("twice", Assert.Throws<FormatException>(() => rules.Plan(table, With(first, draft => draft.Name == "size" ? draft with { Type = "bigint" } : draft))).Message);
        Assert.Throws<FormatException>(() => rules.Plan(table, With(first, draft => draft.Name == "flag" ? draft with { Name = new string('ж', 32) } : draft)));
        Assert.Throws<FormatException>(() => rules.Plan(table, With(first, draft => draft.Name == "flag" ? draft with { Type = "text; DROP TABLE x" } : draft)));

        // Всичко наведнъж: имена, типове, стойности, махнати и нови колони, индекси и ключове.
        var edit = With(first, draft => draft.Name switch
        {
            "id" => draft with { DefaultKind = DefaultKind.AutoIncrement, Default = "" },
            "name" => draft with { Name = "title", Type = "varchar(80)", Comment = "Име на 'реда'" },
            "amount" => draft with { Type = "integer", Nullable = false },
            "Дата" => null,
            "size" or "twice" => null,
            "flag" => draft with { Name = "active", Type = "boolean", DefaultKind = DefaultKind.Expression, Default = "true" },
            "price" => draft with { DefaultKind = DefaultKind.Value, Default = "2.5", Comment = "Цена" },
            _ => draft
        }, new ColumnDraft("name", "text", false, DefaultKind.Value, "нов \\ 'x'", ""), new ColumnDraft("tags", "text[]", true, DefaultKind.None, "", "", "")) with
        {
            Comment = "Таблица",
            NewForeignKeys = [new ForeignKeyDraft("to_parent", [new("parent_id")], "parents", [new("id")], "CASCADE", "RESTRICT")]
        };
        edit = edit with { Indexes = [.. edit.Indexes, new(null, new("", IndexKind.Unique, [new("title"), new("name")])), new(null, new("by_tags", IndexKind.Gin, [new("tags")]))] };
        var plan = rules.Plan(table, edit)!;
        Assert.DoesNotContain(" CASCADE;", plan.Sql.Replace("ON DELETE CASCADE", ""));
        Assert.Contains(plan.Warnings, warning => warning.Contains("презаписва цялата таблица"));
        Assert.Contains(plan.Warnings, warning => warning.Contains("индекса plain") || warning.Contains("индекса partial"));
        var second = await Apply(edit);
        Assert.Equal(["id", "title", "amount", "parent_id", "data", "active", "price", "name", "tags"], second.Columns.Select(column => column.Values.Name));
        Assert.Equal(("integer", false, "0"), (second.Columns[2].Values.Type, second.Columns[2].Values.Nullable, second.Columns[2].Values.Default));
        Assert.Equal("Име на 'реда'", second.Columns[1].Values.Comment);
        Assert.Equal("нов \\ 'x'", second.Columns[7].Values.Default);
        Assert.Equal("Таблица", second.Comment);
        Assert.Equal(["Стари_pkey", "Стари_title_name_key", "by_tags", "documents", "plain", "single"], second.Indexes.Select(index => index.Values.Name).Order(StringComparer.Ordinal).OrderBy(name => name != "Стари_pkey").ThenBy(name => name != "Стари_title_name_key"));
        Assert.Equal([new IndexPart("title")], second.Indexes.Single(index => index.Values.Name == "plain").Values.Parts);
        Assert.Equal("to_parent", second.ForeignKeys.Single().Name);
        Assert.Equal("3", await Execute("INSERT INTO design.\"Стари\" (title, name) VALUES ('t', 'n') RETURNING id"));
        Assert.Equal("true", (await Execute("SELECT active::text FROM design.\"Стари\" WHERE id = 1")));

        // Само новото име на индекса не го създава наново.
        var renamed = Unchanged(second);
        renamed = renamed with { Indexes = renamed.Indexes.Select(index => index.Draft!.Name == "plain" ? index with { Draft = index.Draft with { Name = "Индекс" } } : index).ToArray() };
        Assert.StartsWith("ALTER INDEX", rules.Plan(table, renamed)!.Sql);
        var third = await Apply(renamed);

        // Грешка в последната стъпка връща и всичко преди нея.
        var wrong = With(third, draft => draft.Name == "data" ? null : draft.Name == "tags" ? draft with { Nullable = false } : draft);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ChangeStructureAsync(table, wrong, rules.Plan(table, wrong)!, default));
        Assert.Contains("tags", refused.Message);
        Assert.Contains("не е променена", refused.Message);
        Assert.Equal(third.Definition, (await browser.StructureAsync(table)).Definition);

        // Чужда промяна след прегледа спира изпълнението.
        await Execute("ALTER TABLE design.\"Стари\" ADD COLUMN other integer");
        var late = With(third, draft => draft.Name == "tags" ? null : draft);
        Assert.Contains("междувременно", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.ChangeStructureAsync(table, late, rules.Plan(table, late)!, default))).Message);

        // Нова таблица с всичко, което предлага прозорецът.
        var made = new SqlTable(browser, "design", "Нова");
        var empty = await browser.NewStructureAsync("design");
        var creation = new StructureEdit(empty, [new(null, new("id", "bigint", false, DefaultKind.AutoIncrement, "", "Номер")), new(null, new("Код", "varchar(10)", false, DefaultKind.None, "", "", "C")),
            new(null, new("parent", "integer", true, DefaultKind.None, "", "")), new(null, new("made", "timestamptz", false, DefaultKind.Expression, "now()", ""))], "", "Проба", "")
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
        browser.Disconnect();
    }

    [Fact]
    public async Task Creates_and_drops_only_what_was_reviewed()
    {
        await using var admin = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=33321;Username=handy_editor;Password=handy-edit-demo;Database=handy_demo;Pooling=false");
        async Task Execute(string sql)
        {
            await using var command = admin.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("DROP SCHEMA IF EXISTS \"За триене\", keep CASCADE; CREATE SCHEMA keep");
        var server = new PostgresBrowser("Тест", "127.0.0.1", 33321, "handy_editor", "handy-edit-demo", "handy_demo", true);
        async Task<PostgresBrowser> Inside(string name) => (PostgresBrowser)(await server.DiscoverAsync()).Children!.Single(node => node.Label == name).Database!;
        Assert.Equal("UTF8", await server.NewDatabaseEncodingAsync());
        var browser = await Inside("handy_demo");
        await browser.CreateSchemaAsync(PostgresStructure.NewSchema("За триене"));
        Assert.Contains("Вече има", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.CreateSchemaAsync(PostgresStructure.NewSchema("За триене")))).Message);
        await Execute("""
            SET search_path = "За триене";
            CREATE TYPE mood AS ENUM ('да');
            CREATE FUNCTION three() RETURNS integer LANGUAGE sql AS 'SELECT 3';
            CREATE TABLE a (id integer PRIMARY KEY, mood mood); INSERT INTO a VALUES (1, 'да');
            CREATE TABLE b (a_id integer REFERENCES a);
            CREATE VIEW v AS SELECT id FROM a;
            CREATE TABLE parts (id integer) PARTITION BY RANGE (id);
            CREATE TABLE keep.part PARTITION OF parts FOR VALUES FROM (0) TO (10);
            CREATE TABLE keep.outer (id integer DEFAULT three());
            """);

        var blocked = await browser.PlanDropAsync("За триене", ["a"], default);
        Assert.Contains("външен ключ", blocked.Blocked);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DropAsync(blocked, default));
        var parts = await browser.PlanDropAsync("За триене", ["parts"], default);
        Assert.Contains(parts.Items, item => item.Name == "keep.part" && item.Rows.StartsWith("дял"));
        await browser.DropAsync(parts, default);
        Assert.DoesNotContain(await browser.SummariesAsync("keep", false, default), item => item.Table.Name == "part");

        // Стойността по подразбиране на чужда таблица би изчезнала с CASCADE, без никой да го е видял.
        var whole = await browser.PlanDropAsync("За триене", null, default);
        Assert.Null(whole.Blocked);
        Assert.Contains("тип mood", whole.Notes.Single());
        Assert.Contains("има редове", whole.Items[0].Rows);
        Assert.Contains("keep.outer", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DropAsync(whole, default))).Message);
        Assert.True(await browser.ExistsAsync("За триене"));
        await Execute("ALTER TABLE keep.outer ALTER id DROP DEFAULT");
        await browser.DropAsync(await browser.PlanDropAsync("За триене", ["a", "b", "v"], default), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DropAsync(whole, default));
        await Execute("CREATE TABLE keep.typed (mood \"За триене\".mood)");
        Assert.Contains("keep.typed.mood", (await browser.PlanDropAsync("За триене", null, default)).Blocked);
        await Execute("DROP TABLE keep.typed");
        await browser.DropAsync(await browser.PlanDropAsync("За триене", null, default), default);
        Assert.False(await browser.ExistsAsync("За триене"));

        await server.CreateDatabaseAsync(PostgresStructure.NewDatabase("Нова база"));
        var fresh = await Inside("Нова база");
        Assert.Equal(["public"], (await fresh.SchemaNodesAsync()).Select(node => node.Label));
        await server.DropAsync(await server.PlanDropAsync("Нова база", null, default), default);
        Assert.False(await server.ExistsAsync("Нова база"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.PlanDropAsync("postgres", null, default));
        server.Disconnect();
    }

    [Fact]
    public async Task Copies_tables_schemas_and_databases()
    {
        const string root = "Host=127.0.0.1;Port=33321;Username=postgres;Password=handy-test-root;Pooling=false;Database=";
        static async Task<object?> Run(string database, string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(root + database);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }
        static async Task<string[]> Describe(string database)
        {
            await using var connection = new Npgsql.NpgsqlConnection(root + database);
            await connection.OpenAsync();
            return (await PostgresDump.ReadAsync(connection, null, null, default)).Steps.Select(step => step.Sql).Order(StringComparer.Ordinal).ToArray();
        }
        foreach (var name in new[] { "copy_from", "copy_to", "copy_from-copy" })
            await Run("postgres", $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        await Run("postgres", "CREATE DATABASE copy_from");
        await Run("postgres", "CREATE DATABASE copy_to");
        await Run("copy_from", Rich);
        PostgresBrowser Open() => new("Тест", "127.0.0.1", 33321, "postgres", "handy-test-root", "postgres", true);
        PostgresBrowser server = Open(), second = Open();
        var progress = new Progress<TransferProgress>();
        async Task<PostgresBrowser> Inside(string name) => (PostgresBrowser)(await second.DiscoverAsync()).Children!.Single(node => node.Label == name).Database!;
        try
        {
            // Цяла база в същата връзка.
            await server.DiscoverAsync();
            Assert.Equal("copy_from-copy", server.FreeName("copy_from"));
            var plan = await server.PlanCopyAsync(server, "copy_from", null, "copy_from-copy", default);
            Assert.True(plan.NewDatabase);
            Assert.Null(plan.Problem);
            Assert.Empty((await server.CopyAsync(server, plan.Names, plan, true, progress, default)).Warnings);
            Assert.Equal(await Describe("copy_from"), await Describe("copy_from-copy"));
            const string content = """SELECT (SELECT string_agg(p::text, '|' ORDER BY id) FROM "Родител" p) || (SELECT string_agg(s::text, '|') FROM stored s)""";
            Assert.Equal(await Run("copy_from", content), await Run("copy_from-copy", content));
            Assert.Equal(2L, await Run("copy_from-copy", "SELECT count(*) FROM zero_columns"));
            Assert.Equal(42L, await Run("copy_from-copy", "SELECT sum(answer) FROM generated_only"));
            Assert.Equal(5000L, await Run("copy_from-copy", "SELECT nextval('restartable')"));
            Assert.Equal(7000, await Run("copy_from-copy", "INSERT INTO restarted DEFAULT VALUES RETURNING id"));
            Assert.Equal(4, await Run("copy_from-copy", """INSERT INTO "Родител" (code) VALUES ('нов') RETURNING id"""));
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.PlanCopyAsync(server, "copy_from", null, "copy_from", default));

            // Таблици в друга база и в нова схема.
            var from = await Inside("copy_from");
            var to = await Inside("copy_to");
            string[] names = ["Родител", "child", "counted"];
            plan = await to.PlanCopyAsync(from, "public", names, "нова", default);
            Assert.True(plan.NewDatabase);
            // Функция в друга схема сочи към типа в старата и не може да се премести. Нищо не остава, а причината се вижда.
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => to.CopyAsync(from, plan.Names, plan, true, progress, default));
            Assert.Contains("public.positive", refused.Message);
            Assert.Null(await Run("copy_to", "SELECT 1 FROM pg_namespace WHERE nspname = 'нова'"));
            await Run("copy_from", """ALTER TABLE "Родител" DROP COLUMN twice""");
            plan = await to.PlanCopyAsync(from, "public", names, "нова", default);
            var result = await to.CopyAsync(from, plan.Names, plan, true, progress, default);
            Assert.Empty(result.Warnings);
            Assert.Equal((2, 5L, 1), (result.Tables, result.Rows, result.Views));
            Assert.Equal(1L, await Run("copy_to", """SELECT children FROM "нова".counted WHERE id = 1"""));
            Assert.Equal(4, await Run("copy_to", """INSERT INTO "нова"."Родител" (code) VALUES ('нов') RETURNING id"""));
            Assert.Null(await Run("copy_to", "SELECT 1 FROM pg_tables WHERE schemaname = 'public'"));

            // Наличните се пропускат или презаписват, а правата им остават.
            await Run("copy_to", """GRANT SELECT ON "нова".child TO handy_reader; CREATE TABLE "нова".cycle_a (id integer); CREATE SEQUENCE "нова".ruled""");
            plan = await to.PlanCopyAsync(from, "public", ["child", "Родител", "counted", "ruled"], "нова", default);
            Assert.Equal(["child", "counted", "Родител"], plan.Existing.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(["ruled"], plan.Blocked);
            // Правило, добавено след прегледа, не бива да изчезва с презаписването на таблицата.
            string[] chosen = ["child", "Родител", "counted"];
            await Run("copy_to", """CREATE POLICY later ON "нова".child USING (true)""");
            Assert.Contains("след прегледа", (await Assert.ThrowsAsync<InvalidOperationException>(() => to.CopyAsync(from, chosen, plan, true, progress, default))).Message);
            await Run("copy_to", """DROP POLICY later ON "нова".child""");
            // Чуждият изглед пречи и нищо не се променя.
            await Run("copy_to", """CREATE VIEW "нова".outsider AS SELECT * FROM "нова".child""");
            Assert.Contains("outsider", (await Assert.ThrowsAsync<InvalidOperationException>(() => to.CopyAsync(from, chosen, plan, true, progress, default))).Message);
            Assert.Equal(4L, await Run("copy_to", """SELECT count(*) FROM "нова"."Родител" """));
            await Run("copy_to", """DROP VIEW "нова".outsider""");
            await to.CopyAsync(from, chosen, plan, true, progress, default);
            Assert.Equal(3L, await Run("copy_to", """SELECT count(*) FROM "нова"."Родител" """));
            Assert.Equal(true, await Run("copy_to", """SELECT has_table_privilege('handy_reader', '"нова".child', 'SELECT')"""));

            // Дублиране на схема само със структурата. Копието не сочи към старата.
            plan = await from.PlanCopyAsync(from, "public", null, "public-copy", default);
            Assert.DoesNotContain("other.events_new", plan.Names);
            Assert.Contains(plan.Notes, note => note.Contains("other.events_new"));
            result = await from.CopyAsync(from, plan.Names, plan, false, progress, default);
            Assert.Equal(0, result.Rows);
            Assert.Equal(0L, await Run("copy_from", """SELECT count(*) FROM "public-copy".counted"""));
            Assert.Equal(1, await Run("copy_from", """INSERT INTO "public-copy"."Родител" (code) VALUES ('нов') RETURNING id"""));
            Assert.Equal(1L, await Run("copy_from", """SELECT count(*) FROM "public-copy".counted"""));
            Assert.Equal(3L, await Run("copy_from", """SELECT count(*) FROM "Родител" """));
            Assert.Equal(1L, await Run("copy_from", "SELECT count(*) FROM other.events_new"));
            // Дяловете на копираната таблица са нейни.
            Assert.Equal("public-copy", await Run("copy_from", "SELECT relnamespace::regnamespace::text FROM pg_class WHERE oid = (SELECT inhrelid FROM pg_inherits WHERE inhparent = '\"public-copy\".events'::regclass LIMIT 1)") is string found ? found.Trim('"') : null);

            // Между двата вида сървъри засега се отказва.
            var maria = new MySqlBrowser("Тест", "127.0.0.1", 33318, "root", "x", allowWrites: true);
            Assert.Contains("още не може", (await Assert.ThrowsAsync<InvalidOperationException>(() => to.PlanCopyAsync(maria, "a", null, "b", default))).Message);
            Assert.Contains("още не може", (await Assert.ThrowsAsync<InvalidOperationException>(() => maria.PlanCopyAsync(from, "a", null, "b", default))).Message);
        }
        finally
        {
            server.Disconnect();
            second.Disconnect();
        }
    }

    [Fact]
    public async Task Manages_roles_and_rights()
    {
        const string root = "Host=127.0.0.1;Port=33321;Username=postgres;Password=handy-test-root;Pooling=false;Database=";
        static async Task<object?> Run(string sql, string login = "", string database = "roles_db")
        {
            await using var connection = new Npgsql.NpgsqlConnection(login.Length == 0 ? root + database : $"Host=127.0.0.1;Port=33321;Pooling=false;Database={database};{login}");
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }
        foreach (var name in new[] { "roles_db", "roles_other" })
            await Run($"DROP DATABASE IF EXISTS {name} WITH (FORCE)", database: "postgres");
        await Run("DROP ROLE IF EXISTS r_app; DROP ROLE IF EXISTS r_mine; DROP ROLE IF EXISTS \"R Нов\"; DROP ROLE IF EXISTS r_team; DROP ROLE IF EXISTS r_copy; DROP ROLE IF EXISTS r_owner", database: "postgres");
        await Run("CREATE DATABASE roles_db", database: "postgres");
        await Run("CREATE DATABASE roles_other", database: "postgres");
        await Run("""
            CREATE ROLE r_team; CREATE ROLE r_owner; CREATE SCHEMA app; CREATE TABLE app.a (id serial, secret text); CREATE TABLE app.b (id integer); CREATE TABLE app.owned (id integer);
            ALTER TABLE app.owned OWNER TO r_owner; INSERT INTO app.b VALUES (1)
            """);
        var server = new PostgresBrowser("Тест", "127.0.0.1", 33321, "postgres", "handy-test-root", "postgres", true);
        PgPlace database = new(PgKind.Database), schema = new(PgKind.Schema, "app"), tables = new(PgKind.Table, "app"), future = new(PgKind.FutureTables, "app");
        async Task<PgAccess> Change(string name, Action<RoleDraft> change, string[]? sql = null)
        {
            var access = await server.AccessAsync("roles_db", default);
            var draft = new RoleDraft(access, access.Role(name) ?? PgRole.New(name, false), access.Role(name) is null);
            change(draft);
            Assert.True(draft.Changes > 0);
            var plan = draft.Plan();
            if (sql is not null)
                Assert.Equal(sql, plan.Statements.Select(statement => statement.Shown));
            Assert.DoesNotContain(plan.Statements, statement => statement.Sql.Contains("тайна'"));
            await server.ChangeRolesAsync(access, [(draft, plan)]);
            return await server.AccessAsync("roles_db", default);
        }
        try
        {
            // Нов потребител с четене и запис в една схема. Влиза с паролата си, чете, добавя и вижда и новите таблици.
            await Change("r_app", draft =>
            {
                (draft.Login, draft.Password) = (true, "Парола' тайна");
                draft.Set(schema, PgAccess.Write);
            }, [
                "CREATE ROLE \"r_app\" LOGIN PASSWORD '••••••'",
                "GRANT USAGE ON SCHEMA \"app\" TO \"r_app\"",
                "GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA \"app\" TO \"r_app\"",
                "GRANT USAGE, SELECT ON SEQUENCE \"app\".\"a_id_seq\" TO \"r_app\"",
                "ALTER DEFAULT PRIVILEGES FOR ROLE \"postgres\", \"r_owner\" IN SCHEMA \"app\" GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO \"r_app\"",
                "ALTER DEFAULT PRIVILEGES FOR ROLE \"postgres\", \"r_owner\" IN SCHEMA \"app\" GRANT USAGE, SELECT ON SEQUENCES TO \"r_app\""
            ]);
            const string login = "Username=r_app;Password=\"Парола' тайна\"";
            await Run("CREATE TABLE app.later (id serial)");
            Assert.Equal(1, await Run("INSERT INTO app.later DEFAULT VALUES RETURNING id", login));
            Assert.Equal(1, await Run("INSERT INTO app.a (secret) VALUES ('x') RETURNING id", login));

            // Отнемането от една таблица пази правото върху отделна колона. Останалите не се променят.
            await Run("GRANT UPDATE (secret) ON app.a TO r_app");
            var one = new PgPlace(PgKind.Table, "app", "a");
            var access = await Change("r_app", draft =>
            {
                Assert.Equal(RightState.Given, draft.State(tables, "SELECT"));
                Assert.Equal(RightState.Inherited, draft.State(database, "CONNECT"));
                Assert.StartsWith("PUBLIC", Assert.Single(draft.Sources(database, "CONNECT")));
                draft.Toggle(one, "UPDATE");
                Assert.Equal(RightState.WillTake, draft.State(tables, "UPDATE"));
            }, ["REVOKE UPDATE ON \"app\".\"a\" FROM \"r_app\"", "GRANT UPDATE (secret) ON \"app\".\"a\" TO \"r_app\""]);
            Assert.Equal(RightState.Some, new RoleDraft(access, access.Role("r_app")!).State(tables, "UPDATE"));
            Assert.Equal(true, await Run("SELECT has_column_privilege('r_app', 'app.a', 'secret', 'UPDATE') AND NOT has_table_privilege('r_app', 'app.a', 'UPDATE')"));

            // Правата идват и през роля, от собственика и от служебните роли.
            await Change("r_team", draft => draft.Set(one, null));
            access = await Change("r_app", draft =>
            {
                draft.MemberOf.UnionWith(["r_team", "r_owner"]);
                Assert.Equal("ролята r_team", draft.Source(new(PgKind.Table, "app", "a"), "TRUNCATE"));
                Assert.StartsWith("собственика r_owner", draft.Source(new(PgKind.Table, "app", "owned"), "TRUNCATE"));
                draft.MemberOf.Add("pg_read_all_data");
                draft.Until = "2090-01-01";
                draft.Limit = "5";
                draft.Flags.Add("CREATEDB");
            });
            var role = access.Role("r_app")!;
            Assert.Equal((5, true, true), (role.Limit, role.Until.StartsWith("20"), role.Flags.Contains("CREATEDB")));
            // Програмата преценява откъде идва всяко право, а сървърът потвърждава.
            foreach (var name in new[] { "r_app", "r_team", "r_owner", "postgres" })
                foreach (var item in access.Objects.Keys.Where(item => item.Kind == PgKind.Table))
                    foreach (var privilege in access.For(PgKind.Table))
                        Assert.Equal(await Run($"SELECT has_table_privilege('{name}', '{item.Schema}.{item.Name}', '{privilege}')"),
                            new RoleDraft(access, access.Role(name)!).Has(new(PgKind.Table, item.Schema, item.Name), privilege));

            // Дублиране, преименуване и промяна от друг след прегледа.
            await Change("r_copy", draft => draft.CopyFrom(role));
            Assert.Equal(true, await Run("SELECT has_table_privilege('r_copy', 'app.b', 'DELETE') AND pg_has_role('r_copy', 'r_team', 'USAGE')"));
            var stale = new RoleDraft(access = await server.AccessAsync("roles_db", default), access.Role("r_copy")!) { Name = "R Нов" };
            await Run("REVOKE SELECT ON app.b FROM r_copy");
            Assert.Contains("след прегледа", (await Assert.ThrowsAsync<InvalidOperationException>(() => server.ChangeRolesAsync(access, [(stale, stale.Plan())]))).Message);
            access = await Change("r_copy", draft => { draft.Name = "R Нов"; draft.Toggle(one, "TRUNCATE"); });
            Assert.Contains("TRUNCATE", new RoleDraft(access, access.Role("R Нов")!).Now(new(PgKind.Table, "app", "a")));

            // Права върху чужда таблица не се предлагат.
            await Run("ALTER ROLE r_app CREATEROLE");
            var limited = new PostgresBrowser("Тест", "127.0.0.1", 33321, "r_app", "Парола' тайна", "roles_db", true);
            access = await limited.AccessAsync("roles_db", default);
            var refused = new RoleDraft(access, access.Role("R Нов")!);
            refused.Toggle(new(PgKind.Table, "app", "b"), "TRIGGER");
            Assert.Equal(0, refused.Changes);
            // Преценката може да е остаряла. Тогава сървърът само предупреждава, а програмата хваща разликата.
            var believed = access with { CanActAs = new HashSet<string> { "postgres" } };
            refused = new RoleDraft(believed, access.Role("R Нов")!);
            refused.Toggle(new(PgKind.Table, "app", "b"), "SELECT");
            await Assert.ThrowsAsync<InvalidOperationException>(() => limited.ChangeRolesAsync(access, [(refused, refused.Plan())]));

            // С CREATEROLE, но без SUPERUSER, създава роля, дава ѝ права върху своето и я изтрива.
            await Run("CREATE SCHEMA own AUTHORIZATION r_app");
            access = await limited.AccessAsync("roles_db", default);
            var mine = new RoleDraft(access, PgRole.New("r_mine", false), isNew: true);
            mine.Set(database, PgAccess.Read);
            Assert.Contains(mine.Plan().Warnings, warning => warning.StartsWith("Без промяна"));
            await limited.ChangeRolesAsync(access, [(mine, mine.Plan())]);
            access = await limited.AccessAsync("roles_db", default);
            Assert.True(new RoleDraft(access, access.Role("r_mine")!).Has(new(PgKind.Schema, "own"), "USAGE"));
            await limited.DropRoleAsync(access, access.Role("r_mine")!, await limited.PlanDropRoleAsync(access, access.Role("r_mine")!, default));
            access = await limited.AccessAsync("roles_db", default);
            Assert.Null(access.Role("r_mine"));

            // Собствената парола се сменя, без връзката да се загуби.
            var own = new RoleDraft(access, access.Role("r_app")!) { Password = "нова" };
            Assert.Throws<InvalidOperationException>(() => new RoleDraft(access, access.Role("r_app")!) { Login = false }.Plan());
            string? remembered = null;
            await limited.ChangeRolesAsync(access, [(own, own.Plan())], password => remembered = password);
            Assert.Equal("нова", remembered);
            await limited.AccessAsync("roles_db", default);
            limited.Disconnect();

            // Правата на PUBLIC.
            await Change(PgRole.Everyone, draft => draft.Toggle(database, "CONNECT"), ["REVOKE CONNECT ON DATABASE \"roles_db\" FROM PUBLIC"]);

            // Изтриване: правата в другите бази се чистят, а таблиците остават с данните си.
            await Run("CREATE TABLE mine (id integer); INSERT INTO mine VALUES (7); ALTER TABLE mine OWNER TO r_app; GRANT SELECT ON mine TO r_team", database: "roles_other");
            access = await server.AccessAsync("roles_db", default);
            var drop = await server.PlanDropRoleAsync(access, access.Role("r_app")!, default);
            Assert.Contains(drop.Warnings, warning => warning.Contains("roles_other (1)"));
            await server.DropRoleAsync(access, access.Role("r_app")!, drop);
            Assert.Equal(7, await Run("SELECT id FROM mine", database: "roles_other"));
            Assert.Equal("postgres", await Run("SELECT tableowner::text FROM pg_tables WHERE tablename = 'mine'", database: "roles_other"));
            Assert.Null((await server.AccessAsync("roles_db", default)).Role("r_app"));
            Assert.Equal(1L, await Run("SELECT count(*) FROM app.b"));
        }
        finally
        {
            server.Disconnect();
        }
    }

    private const string Rich = """
        CREATE SCHEMA other;
        CREATE EXTENSION pg_trgm;
        CREATE TABLE zero_columns (); INSERT INTO zero_columns DEFAULT VALUES; INSERT INTO zero_columns DEFAULT VALUES;
        CREATE TABLE generated_only (answer integer GENERATED ALWAYS AS (42) STORED); INSERT INTO generated_only DEFAULT VALUES;
        CREATE SEQUENCE restartable; ALTER SEQUENCE restartable RESTART WITH 5000;
        CREATE TABLE restarted (id integer GENERATED ALWAYS AS IDENTITY); ALTER TABLE restarted ALTER COLUMN id RESTART WITH 7000;
        CREATE TYPE other.mood AS ENUM ('да', 'не''о');
        CREATE TYPE pair AS (a integer, b other.mood[]);
        CREATE DOMAIN positive AS integer DEFAULT 1 CONSTRAINT above CHECK (VALUE > 0);
        CREATE FUNCTION other.twice(value positive) RETURNS integer LANGUAGE sql IMMUTABLE AS $$ SELECT value * 2; $$;
        CREATE TABLE "Родител" (id serial PRIMARY KEY, code text UNIQUE NOT NULL, size positive, "Стойност;" text DEFAULT 'a;b\c',
            twice integer GENERATED ALWAYS AS (other.twice(size)) STORED, pair pair, big double precision, CHECK (length(code) < 50));
        COMMENT ON TABLE "Родител" IS 'Описание с ''кавички''; и \ черта';
        COMMENT ON COLUMN "Родител".code IS 'Код';
        INSERT INTO "Родител" (code, size, "Стойност;", pair, big) VALUES
            (E'ред\nдве\tтаб\\', 3, NULL, ROW(1, '{да}'), 0.1), ('\.', 4, '', NULL, 'NaN'), ('\N', 5, 'x', NULL, 1e300);
        CREATE INDEX "по размер" ON "Родител" (size DESC) INCLUDE (code) WHERE size > 1;
        CREATE INDEX trgm ON "Родител" USING gin (code gin_trgm_ops);
        CREATE TABLE child (id integer GENERATED ALWAYS AS IDENTITY (START WITH 10 INCREMENT BY 5) PRIMARY KEY, parent integer REFERENCES "Родител" ON DELETE CASCADE,
            self integer REFERENCES child);
        INSERT INTO child (parent) VALUES (1), (2);
        CREATE TABLE cycle_a (id integer PRIMARY KEY, b integer); CREATE TABLE cycle_b (id integer PRIMARY KEY, a integer REFERENCES cycle_a);
        ALTER TABLE cycle_a ADD CONSTRAINT loop FOREIGN KEY (b) REFERENCES cycle_b; INSERT INTO cycle_a VALUES (1, NULL); INSERT INTO cycle_b VALUES (1, 1);
        UPDATE cycle_a SET b = 1;
        CREATE TABLE events (day date NOT NULL, id integer, note text, PRIMARY KEY (day, id)) PARTITION BY RANGE (day);
        CREATE TABLE events_old PARTITION OF events FOR VALUES FROM (MINVALUE) TO ('2026-01-01');
        CREATE TABLE other.events_new PARTITION OF events FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');
        CREATE INDEX ON events (note);
        INSERT INTO events VALUES ('2025-05-05', 1, 'стар'), ('2026-05-05', 2, 'нов');
        CREATE TABLE base (id integer); CREATE TABLE derived (extra text) INHERITS (base); INSERT INTO derived VALUES (1, 'x');
        CREATE VIEW counted AS SELECT p.id, p.code, count(c.id) AS children FROM "Родител" p LEFT JOIN child c ON c.parent = p.id GROUP BY p.id;
        CREATE VIEW on_view WITH (security_barrier = true) AS SELECT * FROM counted WHERE children > 0;
        CREATE MATERIALIZED VIEW stored AS SELECT * FROM on_view; CREATE UNIQUE INDEX ON stored (id);
        CREATE FUNCTION log() RETURNS trigger LANGUAGE plpgsql AS $body$ BEGIN NEW.code := NEW.code || ';'; RETURN NEW; END $body$;
        CREATE TRIGGER logged BEFORE UPDATE ON "Родител" FOR EACH ROW EXECUTE FUNCTION log();
        ALTER TABLE "Родител" DISABLE TRIGGER logged;
        CREATE TABLE ruled (id integer); CREATE RULE twofold AS ON INSERT TO ruled DO ALSO (SELECT 1; SELECT 2);
        CREATE POLICY own ON ruled FOR SELECT TO PUBLIC USING (id > 0); ALTER TABLE ruled ENABLE ROW LEVEL SECURITY;
        CREATE STATISTICS stats (dependencies) ON id, code FROM "Родител";
        CREATE PROCEDURE nothing() LANGUAGE plpgsql AS 'BEGIN END';
        """;

    [Fact]
    public async Task Backs_up_and_restores_in_one_transaction()
    {
        const string root = "Host=127.0.0.1;Port=33321;Username=postgres;Password=handy-test-root;Pooling=false;Database=";
        static async Task<object?> Run(string database, string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(root + database);
            await connection.OpenAsync();
            if (sql.Contains("ATOMIC"))
                await PostgresBrowser.RunAsync(connection, sql, default);
            await using var command = new Npgsql.NpgsqlCommand(sql.Contains("ATOMIC") ? "SELECT 1" : sql, connection);
            return await command.ExecuteScalarAsync();
        }
        static async Task<string[]> Describe(string database)
        {
            await using var connection = new Npgsql.NpgsqlConnection(root + database);
            await connection.OpenAsync();
            return (await PostgresDump.ReadAsync(connection, null, null, default)).Steps.Select(step => step.Sql).Order(StringComparer.Ordinal).ToArray();
        }
        foreach (var name in new[] { "dump_from", "dump_to", "dump_new" })
            await Run("postgres", $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        await Run("postgres", "CREATE DATABASE dump_from");
        await Run("dump_from", Rich);
        await Run("dump_from", "CREATE FUNCTION atomic(a integer) RETURNS integer LANGUAGE sql BEGIN ATOMIC SELECT CASE WHEN a > 1 THEN a END; SELECT a; END");
        var server = new PostgresBrowser("Тест", "127.0.0.1", 33321, "postgres", "handy-test-root", "postgres", true);
        var progress = new Progress<TransferProgress>();
        var path = Path.Combine(Path.GetTempPath(), $"handy-{Guid.NewGuid():N}.sql");
        try
        {
            var result = await server.BackupAsync("dump_from", null, path, progress, default);
            Assert.Equal(1, result.Triggers);
            var file = server.Scan(path, progress, default);
            var plan = await server.PlanRestoreAsync(file, "dump_to", default);
            Assert.True(plan.NewDatabase);
            Assert.Null(plan.Problem);
            Assert.Empty((await server.RestoreAsync(file, plan, progress, default)).Warnings);
            Assert.Equal(await Describe("dump_from"), await Describe("dump_to"));
            const string content = """
                SELECT (SELECT string_agg(p::text, '|' ORDER BY id) FROM "Родител" p) || (SELECT string_agg(e::text, '|' ORDER BY id) FROM events e) ||
                    (SELECT string_agg(s::text, '|') FROM stored s) || (SELECT count(*) FROM base)
                """;
            Assert.Equal(await Run("dump_from", content), await Run("dump_to", content));
            Assert.Equal(2L, await Run("dump_to", "SELECT count(*) FROM zero_columns"));
            Assert.Equal(42L, await Run("dump_to", "SELECT sum(answer) FROM generated_only"));
            Assert.Equal(5000L, await Run("dump_to", "SELECT nextval('restartable')"));
            Assert.Equal(7000, await Run("dump_to", "INSERT INTO restarted DEFAULT VALUES RETURNING id"));
            Assert.Equal(4, await Run("dump_to", """INSERT INTO "Родител" (code) VALUES ('нов') RETURNING id"""));
            Assert.Equal(20, await Run("dump_to", "INSERT INTO child (parent) VALUES (1) RETURNING id"));

            // Връщане върху наличното: правата и собственикът на презаписаните таблици се запазват.
            await Run("dump_to", "GRANT SELECT ON child TO handy_reader; ALTER TABLE child OWNER TO handy_editor; CREATE TRIGGER extra BEFORE UPDATE ON child FOR EACH ROW EXECUTE FUNCTION log()");
            plan = await server.PlanRestoreAsync(file, "dump_to", default);
            Assert.Contains(plan.Replaced, item => item.StartsWith("child ("));
            Assert.Equal(["тригер extra (child)"], plan.Lost);
            // Едноименният тригер от файла няма да възстанови правилото за достъп.
            await Run("dump_to", """CREATE POLICY logged ON "Родител" USING (true)""");
            await Assert.ThrowsAsync<InvalidOperationException>(() => server.RestoreAsync(file, plan, progress, default));
            plan = await server.PlanRestoreAsync(file, "dump_to", default);
            Assert.Contains("правило за достъп logged (Родител)", plan.Lost);
            await server.RestoreAsync(file, plan, progress, default);
            Assert.Equal(2L, await Run("dump_to", "SELECT count(*) FROM child"));
            Assert.Equal("handy_editor true", await Run("dump_to", "SELECT tableowner || ' ' || has_table_privilege('handy_reader', 'child', 'SELECT') FROM pg_tables WHERE tablename = 'child'"));

            // Чужд изглед пречи на презаписването и тогава нищо не се променя.
            await Run("dump_to", "CREATE VIEW outsider AS SELECT * FROM child; DELETE FROM events");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await server.RestoreAsync(file, await server.PlanRestoreAsync(file, "dump_to", default), progress, default));
            Assert.Contains("outsider", error.Message);
            Assert.Equal(0L, await Run("dump_to", "SELECT count(*) FROM events"));

            // Само една таблица: типовете ѝ влизат, а липсващата свързана таблица е предупреждение.
            var inside = (await server.DiscoverAsync()).Children!.Single(node => node.Label == "dump_from").Database!;
            await inside.BackupAsync("public", ["child", "Родител"], path, progress, default);
            file = server.Scan(path, progress, default);
            await server.RestoreAsync(file, await server.PlanRestoreAsync(file, "dump_new", default), progress, default);
            Assert.Equal("""{да}""", await Run("dump_new", """SELECT (pair).b::text FROM "Родител" WHERE id = 1"""));
            await Run("postgres", "DROP DATABASE dump_new WITH (FORCE)");
            await inside.BackupAsync("public", ["child"], path, progress, default);
            file = server.Scan(path, progress, default);
            Assert.Contains("child_parent_fkey", Assert.Single((await server.RestoreAsync(file, await server.PlanRestoreAsync(file, "dump_new", default), progress, default)).Warnings));

            // Броячът също се връща, макар че setval сам по себе си остава и след отменена транзакция.
            await Run("dump_new", "CREATE TABLE counted (id serial PRIMARY KEY); INSERT INTO counted VALUES (1); SELECT setval('counted_id_seq', 10)");
            await File.WriteAllTextAsync(path, "SELECT setval('counted_id_seq', 100);\nSELECT setval(pg_get_serial_sequence('counted', 'id'), 50, true);\nINSERT INTO counted VALUES (1);\n");
            file = server.Scan(path, progress, default);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.RestoreAsync(file, await server.PlanRestoreAsync(file, "dump_new", default), progress, default));
            Assert.Equal(11L, await Run("dump_new", "SELECT nextval('counted_id_seq')"));
            await File.WriteAllTextAsync(path, "SELECT setval('counted_id_seq', 100);\nINSERT INTO counted VALUES (2);\n");
            file = server.Scan(path, progress, default);
            await server.RestoreAsync(file, await server.PlanRestoreAsync(file, "dump_new", default), progress, default);
            Assert.Equal(101L, await Run("dump_new", "SELECT nextval('counted_id_seq')"));

            // Чужда последователност не може да се върне при грешка, затова това се казва още в прегледа.
            await Run("dump_new", "DROP ROLE IF EXISTS dump_guest; CREATE ROLE dump_guest LOGIN PASSWORD 'handy-test-guest'; GRANT INSERT ON counted TO dump_guest; GRANT UPDATE ON SEQUENCE counted_id_seq TO dump_guest");
            var guest = new PostgresBrowser("Гост", "127.0.0.1", 33321, "dump_guest", "handy-test-guest", "postgres", allowWrites: true);
            Assert.Contains("counted_id_seq", (await guest.PlanRestoreAsync(guest.Scan(path, progress, default), "dump_new", default)).Problem);
            guest.Disconnect();
            await Run("dump_new", "DROP OWNED BY dump_guest; DROP ROLE dump_guest");

            // Грешка в редовете маха и новата база.
            await Run("postgres", "DROP DATABASE dump_new WITH (FORCE)");
            await File.WriteAllTextAsync(path, "CREATE TABLE a (x integer);\nCOPY a (x) FROM stdin;\n1\nдва\n\\.\n");
            file = server.Scan(path, progress, default);
            error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await server.RestoreAsync(file, await server.PlanRestoreAsync(file, "dump_new", default), progress, default));
            Assert.Contains("ред 2", error.Message);
            Assert.False(await server.ExistsAsync("dump_new"));
        }
        finally
        {
            File.Delete(path);
            server.Disconnect();
        }
    }
}

public sealed class PostgresFileTests
{
    [Theory]
    [InlineData("SELECT pg_catalog.set_config('search_path', '', false); CREATE TABLE \"x\".\"A\" (a int);", "Create TABLE x.A")]
    [InlineData("SET search_path = shop, public; COPY a (x) FROM stdin;\n1;'\n\\.\n", "Rows TABLE shop.a")]
    [InlineData("CREATE FUNCTION f() RETURNS text AS $a$ ; $$ ; ' $a$ LANGUAGE sql; -- ;\n", "Create FUNCTION public.f")]
    [InlineData("INSERT INTO a VALUES ('\\'), (E'\\';'), (U&'a''b');", "Insert TABLE public.a")]
    [InlineData("ALTER TABLE ONLY public.a OWNER TO someone; GRANT ALL ON a TO b; DROP TABLE IF EXISTS a;", "Drop TABLE public.a")]
    public void Reads_commands(string sql, string expected) => Assert.Equal(expected, Assert.Single(Read(sql)));

    [Fact]
    public void Reads_copy_with_a_long_column_list()
    {
        var columns = string.Join(", ", Enumerable.Range(1, 350).Select(i => $"\"column_number_{i}\""));
        Assert.True(columns.Length > 4000);
        Assert.Equal("Rows TABLE public.wide", Assert.Single(Read($"COPY wide ({columns}) FROM stdin;\n\\.\n")));
        Assert.Throws<FormatException>(() => Read($"COPY wide ({columns}, \"FROM stdin\") TO stdout;\n\\.\n"));
    }

    [Theory]
    [InlineData("DROP TABLE a CASCADE;")]
    [InlineData("DROP TABLE a, b;")]
    [InlineData("COPY a FROM PROGRAM 'dir';")]
    [InlineData("COPY a TO stdout;")]
    [InlineData("CREATE ROLE a;")]
    [InlineData("ALTER SYSTEM SET x = 1;")]
    [InlineData("DO $$BEGIN DROP TABLE a; END$$;")]
    [InlineData("DO $handy$BEGIN\nDROP TABLE a;\nEXCEPTION WHEN duplicate_object THEN NULL;\nEND$handy$;")]
    [InlineData("SELECT pg_terminate_backend(1);")]
    [InlineData("DELETE FROM a;")]
    [InlineData("\\connect other\n")]
    [InlineData("CREATE TABLE `a` (x int);")]
    [InlineData("COPY a (x) FROM stdin;\n1\n")]
    public void Refuses_other_commands(string sql) => Assert.Throws<FormatException>(() => Read(sql));

    private static string[] Read(string sql)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, sql);
            using var reader = new PostgresFileReader(path);
            var schema = "public";
            List<string> found = [];
            while (reader.Next() is { } statement)
            {
                var command = PostgresFile.Read(statement, ref schema);
                if (command.Action == FileAction.Rows)
                    reader.ReadRows(null);
                if (command.Action is not (FileAction.Skip or FileAction.Path))
                    found.Add($"{command.Action} {command.Kind} {command.Schema}.{command.Name}");
            }
            return [.. found];
        }
        finally
        {
            File.Delete(path);
        }
    }
}
