using FirebirdSql.Data.FirebirdClient;

namespace HandyDb.Tests;

public sealed class FirebirdSqlTests
{
    [Theory]
    [InlineData("SELECT FIRST 5 * FROM t; -- край")]
    [InlineData("with x as (select 1 a from rdb$database) select * from x")]
    [InlineData("SELECT GEN_ID(seq, 0), 'NEXT VALUE', q'{it's;}' FROM RDB$DATABASE")]
    public void Accepts_reading(string sql) => ReadOnlySql.ValidateFirebird(sql);

    [Theory]
    [InlineData("DELETE FROM t")]
    [InlineData("EXECUTE BLOCK AS BEGIN END")]
    [InlineData("SELECT 1 FROM a; SELECT 2 FROM b")]
    [InlineData("SELECT next /* */ value FOR seq FROM RDB$DATABASE")]
    [InlineData("SELECT gen_id(seq, 1) FROM RDB$DATABASE")]
    public void Rejects_changes(string sql) => Assert.Throws<InvalidOperationException>(() => ReadOnlySql.ValidateFirebird(sql));

    [Fact]
    public void Quotes_only_what_needs_it()
    {
        var items = SqlCompletion.Suggest("SELECT * FROM ", 14, "demo.fdb", [], _ => [new("STATIONS", []), new("mixed", []), new("DAY", []), new("Имена", [])], out var _, SqlDialect.Firebird);
        Assert.Equal(["STATIONS", "\"mixed\"", "\"DAY\"", "\"Имена\""], items.Select(item => item.Insert));
        Assert.Equal("firma.fdb", FirebirdBrowser.FileName(@"D:\data\firma.fdb"));
        Assert.Equal("firma", FirebirdBrowser.FileName("firma"));
        Assert.Equal("SELECT 1        \nFROM a", ReadOnlySql.WithoutComments("SELECT 1 -- @име\nFROM a", SqlDialect.Firebird));
    }
}

// Работи само с временните бази от compose.test.yaml.
[Trait("Category", "Database")]
// Един след друг с останалите: те създават временни таблици в същата демо база, а тук се проверява точният ѝ списък.
[Collection("SQL Server")]
public sealed class FirebirdDatabaseTests
{
    private const string Demo = "/var/lib/firebird/data/handy_demo.fdb";

    [Fact]
    public async Task Reads_tables_pages_filters_and_queries()
    {
        var browser = new FirebirdBrowser("Тест", "127.0.0.1", 33325, "handy_editor", "handy-edit-demo", Demo);
        var schema = (await browser.DiscoverAsync()).Children!.Single().SqlSchema!;
        Assert.Equal("handy_demo.fdb", schema.Name);
        var tables = (await browser.TableNodesAsync())[schema.Name].ToDictionary(node => node.Label, node => node.LiveTable!);
        Assert.Equal(["MEASUREMENTS", "NOTES", "STATIONS", "UNKEYED_NOTES", "WARM", "Видове стойности"], tables.Keys);

        var table = tables["MEASUREMENTS"];
        var columns = await browser.ColumnsAsync(table);
        Assert.Equal(["INTEGER", "INTEGER", "TIMESTAMP", "NUMERIC(5,2)", "VARCHAR(20)", "BLOB SUB_TYPE TEXT"], columns.Select(column => column.Type));
        Assert.Equal([true, false, false, false, false, false], columns.Select(column => column.Primary));
        var page = await browser.PageAsync(table, columns, 0, false, 10, 5, null);
        Assert.Equal((string?[])["6", "1", "2026-01-01 06:00:00", "20.25", "ясно", null], page.Rows[0]);
        Assert.Equal("Бележка 8", page.Rows[2][5]);
        Assert.True(page.HasNext);

        async Task<long> Count(SqlTable from, SqlColumn[] fields, int column, FilterOperator operation, string value) =>
            await browser.CountAsync(from, fields, new(false, [new(column, operation, value)]), default);
        Assert.Equal(1, await Count(table, columns, 0, FilterOperator.Equal, "7"));
        Assert.Equal(2505, await Count(table, columns, 0, FilterOperator.Less, "99999999999"));
        Assert.Equal(835, await Count(table, columns, 4, FilterOperator.Contains, "ДЪЖ"));
        Assert.Equal(5, await Count(table, columns, 2, FilterOperator.Less, "2026-01-01 06:00:00"));
        Assert.Equal(0, await Count(table, columns, 4, FilterOperator.Contains, "o'%"));
        Assert.Equal(0, await Count(table, columns, 4, FilterOperator.Equal, "много по-дълъг текст от двайсетте знака на колоната"));

        var notes = await browser.ColumnsAsync(tables["NOTES"]);
        Assert.Equal([FirebirdRowWriter.TriggerKey, "", FirebirdRowWriter.HasDefault, "", FirebirdRowWriter.HasDefault, FirebirdRowWriter.Computed], notes.Select(column => column.Extra));
        Assert.Equal(FirebirdRowWriter.ServerKey, (await browser.ColumnsAsync(tables["STATIONS"]))[0].Extra);

        var types = tables["Видове стойности"];
        var kinds = await browser.ColumnsAsync(types);
        for (var index = 0; index < kinds.Length; index++)
            foreach (var descending in new[] { true, false })
                await browser.PageAsync(types, kinds, index, descending, 10, 0, new(true, [new(index, FilterOperator.IsNull, ""), new(index, FilterOperator.Contains, "1")]));
        var values = (await browser.PageAsync(types, kinds, null, false, 10, 0, null)).Rows;
        Assert.Equal((string?[])["1", "true", "-5", "9007199254740993", "170141183460469231731687303715884105727", "12345678901234.5678",
            "12345678901234567890123456789012.123456", "0.1", "21.1", "1.5E+100", "2026-12-26", "08:30:00.5", "2026-12-26 09:05:03.1234",
            "2026-12-26 09:05:03.0000 Europe/Sofia", "ab   ", "Стар текст", "plain", "Дълъг текст", "[2 bytes]", "[2 bytes]"], values[0]);
        for (var index = 0; index < kinds.Length; index++)
            Assert.True(1 == await Count(types, kinds, index, FilterOperator.Equal, values[0][index]!.Replace(".", FirebirdBrowser.IsNumeric(kinds[index].Type) ? NumberText.Separator : ".")), kinds[index].Name);

        // Числото с 38 цифри идва като текст, но пак се показва като число.
        var query = await browser.QueryAsync("", "SELECT * FROM \"Видове стойности\" ORDER BY 1 -- @коментар", default);
        Assert.Equal("12345678901234567890123456789012.123456", query.Rows[0][6]);
        Assert.Equal(kinds.Select(column => FirebirdBrowser.IsNumeric(column.Type)), query.Numeric!);
        Assert.Equal((string?[])["2026-01-01 10:00:00.0000 +02:00", "7"], (await browser.QueryAsync("", "SELECT TIMESTAMP '2026-01-01 10:00:00 +02:00', 7 FROM RDB$DATABASE", default)).Rows[0]);
        Assert.Equal(835, (await browser.QueryAsync("", "SELECT * FROM readings_of(1)", default)).Rows.Length);
        Assert.True((await browser.QueryAsync("", "SELECT * FROM measurements", default)).Truncated);
        Assert.Contains("NOPE", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.QueryAsync("", "SELECT * FROM nope", default))).Message);
        using (var stop = new CancellationTokenSource(300))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                browser.QueryAsync("", "SELECT COUNT(*) FROM measurements a, measurements b, measurements c", stop.Token));

        Assert.Contains(await browser.SummariesAsync(schema.Name, true, default), item => item is { Table.Name: "MEASUREMENTS", Rows: 2505, View: false });
        Assert.Contains(await browser.TablesAsync(schema.Name), item => item.Name == "STATIONS" && item.Columns.Contains(("NAME", "VARCHAR(60)")));

        var path = Path.GetTempFileName();
        try
        {
            Assert.Equal(2505, await browser.ExportAsync(table, columns, 0, true, null, ';', path, new Progress<long>(), default));
            Assert.StartsWith("2505", File.ReadLines(path).ElementAt(1));
            Assert.Equal(2, await browser.ExportAsync("", "SELECT * FROM \"Видове стойности\"", ';', path, new Progress<long>(), default));
        }
        finally
        {
            File.Delete(path);
        }
        browser.Disconnect();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.ColumnsAsync(table));

        var wrong = new FirebirdBrowser("Тест", "127.0.0.1", 33325, "handy_editor", "грешна", Demo);
        Assert.True(wrong.NeedsPassword(await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(wrong.TestAsync)));
        var missing = new FirebirdBrowser("Тест", "127.0.0.1", 33325, "handy_editor", "handy-edit-demo", "/няма.fdb");
        Assert.Contains("файла", (await Assert.ThrowsAsync<InvalidOperationException>(missing.TestAsync)).Message);
    }

    [Fact]
    public async Task Writes_rows_of_every_type_in_one_transaction()
    {
        FirebirdBrowser Open(bool writes) => new("Тест", "127.0.0.1", 33325, "handy_editor", "handy-edit-demo", Demo, allowWrites: writes);
        var browser = Open(true);
        SqlTable Table(string name) => new(browser, "handy_demo.fdb", name);
        async Task<DemoRow> Row(SqlTable table, SqlColumn[] columns, string key) =>
            new((await browser.PageAsync(table, columns, null, false, 10, 0, new(false, [new(0, FilterOperator.Equal, key)]), fullValues: true)).Rows.Single());

        var types = Table("Видове стойности");
        var kinds = await browser.ColumnsAsync(types);
        Assert.Null((await browser.WriteAccessAsync(types, kinds)).Reason);
        Assert.NotNull((await Open(false).WriteAccessAsync(types, kinds)).Reason);
        Assert.Equal("изглед", (await browser.WriteAccessAsync(Table("WARM"), await browser.ColumnsAsync(Table("WARM")))).Label);
        Assert.Equal("няма ключ", (await browser.WriteAccessAsync(Table("UNKEYED_NOTES"), await browser.ColumnsAsync(Table("UNKEYED_NOTES")))).Label);

        // Всички стойности от демото се записват наново и се променят, като проверката за чужда промяна минава през всяка.
        var source = await Row(types, kinds, "1");
        var copy = new DemoRow(new string?[kinds.Length], isNew: true);
        var decimals = NumberText.Separator;
        string Entered(int index, string value) => FirebirdBrowser.IsNumeric(kinds[index].Type) ? value.Replace(".", decimals) : value;
        for (var index = 1; index < kinds.Length; index++)
            if (FirebirdRowWriter.CanWrite(kinds[index]))
                copy.Set(index, Entered(index, source.Values[index]!));
        copy.Set(0, "101");
        var longText = string.Concat(Enumerable.Repeat("Дълъг „текст“ 😀\n", 5000));
        copy.Set(17, longText);
        await browser.SaveRowsAsync(types, kinds, [copy]);
        try
        {
            Assert.Equal(source.Values[1..17], copy.Values[1..17]);
            Assert.Equal(longText, copy.Values[17]);
            foreach (var (index, value, shown) in new[] { (7, "0.30000000000000004", null), (4, "-170141183460469231731687303715884105728", null), (9, "1.25", null), (10, "31.12.2026", "2026-12-31"),
                (11, "23:59:59", null), (13, "2026-07-01 10:00:00 Europe/Sofia", "2026-07-01 10:00:00.0000 Europe/Sofia"), (15, "it's @new1", null), (16, "Кирилица", null), (1, "false", null), (17, (string?)null, null) })
            {
                copy.Set(index, value is null ? null : Entered(index, value));
                await browser.SaveRowsAsync(types, kinds, [copy]);
                Assert.Equal(shown ?? value, copy.Values[index]);
            }
            foreach (var (index, value) in new[] { (2, "1" + decimals + "5"), (10, "01/02/2026"), (14, "шест знака"), (1, "1") })
            {
                copy.Set(index, value);
                await Assert.ThrowsAsync<FormatException>(() => browser.SaveRowsAsync(types, kinds, [copy]));
                copy.Changes.Clear();
            }
            // Вторият ред е с повторен ключ, затова не остава и първият.
            var first = new DemoRow(new string?[kinds.Length], isNew: true);
            first.Set(0, "102");
            var second = new DemoRow(new string?[kinds.Length], isNew: true);
            second.Set(0, "101");
            Assert.Contains("уникална", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(types, kinds, [first, second]))).Message);
            Assert.Equal(0, await browser.CountAsync(types, kinds, new(false, [new(0, FilterOperator.Equal, "102")]), default));
            // Друг е променил реда междувременно.
            var stale = await Row(types, kinds, "101");
            copy.Set(3, "7");
            await browser.SaveRowsAsync(types, kinds, [copy]);
            stale.Set(2, "9");
            Assert.Contains("променен", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(types, kinds, [stale]))).Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(types, kinds, [stale]));
        }
        finally
        {
            await browser.DeleteRowsAsync(types, kinds, [await Row(types, kinds, "101")]);
        }

        // Номерът идва от тригер, цената от домейна, а последната колона се изчислява.
        var notes = Table("NOTES");
        var fields = await browser.ColumnsAsync(notes);
        var note = new DemoRow(new string?[fields.Length], isNew: true);
        note.Set(3, "Нова");
        await browser.SaveRowsAsync(notes, fields, [note]);
        Assert.True(int.Parse(note.Values[0]!) > 2);
        Assert.NotNull(note.Values[2]);
        note.Set(4, "10" + decimals + "5");
        await browser.SaveRowsAsync(notes, fields, [note]);
        Assert.StartsWith("12.6", note.Values[5]);
        note.Set(4, "-1");
        Assert.Contains(FirebirdBrowserUnchanged, (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(notes, fields, [note]))).Message);
        note.Changes.Clear();
        note.Set(1, "999");
        Assert.Contains("друга таблица", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(notes, fields, [note]))).Message);
        note.Changes.Clear();
        await browser.DeleteRowsAsync(notes, fields, [note]);
        // IDENTITY и ред само със стойности по подразбиране.
        var stations = Table("STATIONS");
        var station = new DemoRow(new string?[4], isNew: true);
        station.Set(1, "Нова станция");
        await browser.SaveRowsAsync(stations, await browser.ColumnsAsync(stations), [station]);
        Assert.Equal("София", station.Values[2]);
        await browser.DeleteRowsAsync(stations, await browser.ColumnsAsync(stations), [station]);
        browser.Disconnect();
    }

    private const string FirebirdBrowserUnchanged = "Нищо не е записано.";

    [Theory]
    [InlineData(33325, "/var/lib/firebird/data/", "handy-test-root", "UTF8")]
    [InlineData(33326, "/firebird/data/", "masterkey", "NONE")]
    public async Task Changes_structure_in_one_transaction(int port, string folder, string password, string charset)
    {
        var file = $"{folder}{Guid.NewGuid():N}.fdb";
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        await FbConnection.CreateDatabaseAsync(new FbConnectionStringBuilder { DataSource = "127.0.0.1", Port = port, Database = file, UserID = "SYSDBA", Password = password,
            Charset = charset, Pooling = false }.ConnectionString, 8192, true);
        var browser = new FirebirdBrowser("Тест", "127.0.0.1", (uint)port, "SYSDBA", password, file, allowWrites: true);
        var schema = (await browser.DiscoverAsync()).Children!.Single().Label;
        var old = port == 33326;
        SqlTable Table(string name) => new(browser, schema, name);
        static ColumnEdit New(string name, string type, bool nullable = true, DefaultKind kind = DefaultKind.None, string value = "", string comment = "") =>
            new(null, new ColumnDraft(name, type, nullable, kind, value, comment));
        async Task Create(string name, StructureEdit edit) => await browser.CreateTableAsync(Table(name), edit, browser.Structure.Create(Table(name), edit), default);
        async Task<TableStructure> Change(string name, Func<TableStructure, StructureEdit> change)
        {
            var edit = change(await browser.StructureAsync(Table(name)));
            await browser.ChangeStructureAsync(Table(name), edit, browser.Structure.Plan(Table(name), edit)!, default);
            return await browser.StructureAsync(Table(name));
        }
        // Както прозорецът: всички колони и индекси, с промените в тях.
        static StructureEdit Same(TableStructure from, Func<ColumnDraft, ColumnDraft?>? change = null, params ColumnEdit[] added)
        {
            var columns = from.Columns.Select(column => new ColumnEdit(column, change is null ? column.Values : change(column.Values))).ToArray();
            var names = columns.ToDictionary(column => column.Original!.Values.Name, column => column.Draft?.Name);
            return new(from, [.. columns, .. added], "", from.Comment, "")
            {
                Indexes = from.Indexes.Select(index => new IndexEdit(index, index.Values with { Parts = index.Values.Parts.Where(part => names[part.Column] is not null).Select(part => part with { Column = names[part.Column]! }).ToArray() })).ToArray()
            };
        }

        var empty = await browser.NewStructureAsync(schema);
        await Create("firms", new(empty, [New("id", "integer", false, DefaultKind.AutoIncrement), New("Име", "varchar(40)", false, DefaultKind.Value, "Нова „фирма“", "Името й")], "", "Фирми", "")
            { Indexes = [new(null, new("PRIMARY", IndexKind.Primary, [new("id")]))] });
        await Create("orders", new(empty, [New("id", "integer", false, DefaultKind.AutoIncrement), New("firm_id", "integer"), New("code", "varchar(10)", false), New("total", "numeric(10,2)", true, DefaultKind.Value, "5"),
            New("note", "varchar(20)")], "", "", "")
        {
            Indexes = [new(null, new("PRIMARY", IndexKind.Primary, [new("id")])), new(null, new("orders_code", IndexKind.Unique, [new("code")])), new(null, new("orders_total", IndexKind.Index, [new("total", "", true)]))],
            NewForeignKeys = [new("orders_firm", [new("firm_id")], "FIRMS", [new("ID")], "CASCADE", "NO ACTION")]
        });
        var firms = await browser.StructureAsync(Table("FIRMS"));
        Assert.Equal(("Фирми", "Името й", "Нова „фирма“"), (firms.Comment, firms.Columns[1].Values.Comment, firms.Columns[1].Values.Default));
        // Номерът идва от IDENTITY или от създадения тригер.
        var columns = await browser.ColumnsAsync(Table("FIRMS"));
        var row = new DemoRow(new string?[2], isNew: true);
        await browser.SaveRowsAsync(Table("FIRMS"), columns, [row]);
        Assert.Equal((string?[])["1", "Нова „фирма“"], row.Values);
        columns = await browser.ColumnsAsync(Table("ORDERS"));
        var order = new DemoRow(new string?[5], isNew: true);
        order.Set(1, "1");
        order.Set(2, "А1");
        await browser.SaveRowsAsync(Table("ORDERS"), columns, [order]);
        Assert.Equal("5.00", order.Values[3]);

        // Преименуване, друг тип в уникален ключ, нова колона на второ място, друга стойност по подразбиране.
        var orders = await browser.StructureAsync(Table("ORDERS"));
        Assert.Null(browser.Structure.Plan(Table("ORDERS"), Same(orders)));
        Assert.Throws<FormatException>(() => browser.Structure.Plan(Table("ORDERS"), Same(orders, column => column with { Name = column.Name == "FIRM_ID" ? "firm" : column.Name })));
        Assert.Throws<FormatException>(() => browser.Structure.Plan(Table("ORDERS"), Same(orders, null, New("bad", "integer", false))));
        orders = await Change("ORDERS", from =>
        {
            var edit = Same(from, column => column.Name switch { "CODE" => column with { Name = "number", Type = "VARCHAR(30)" }, "TOTAL" => column with { Default = "7.5" }, _ => column }, New("paid", "smallint", false, DefaultKind.Value, "1", "Платена"));
            return edit with { Columns = [edit.Columns[0], edit.Columns[^1], .. edit.Columns.Skip(1).Take(4)], Comment = "Поръчки" };
        });
        Assert.Equal(["ID", "PAID", "FIRM_ID", "NUMBER", "TOTAL", "NOTE"], orders.Columns.Select(column => column.Values.Name));
        Assert.Equal(["ORDERS_CODE"], orders.Indexes.Where(index => index.Values.Kind == IndexKind.Unique).Select(index => index.Values.Name));
        Assert.Equal(("VARCHAR(30)", "7.5", "Поръчки", "Платена"), (orders.Columns[3].Values.Type, orders.Columns[4].Values.Default, orders.Comment, orders.Columns[1].Values.Comment));
        columns = await browser.ColumnsAsync(Table("ORDERS"));
        Assert.Equal((string?[])["1", "1", "1", "А1", "5.00", null], (await browser.PageAsync(Table("ORDERS"), columns, null, false, 10, 0, null)).Rows.Single());

        // Махане на външен ключ и на колона с индекс, преместване надолу и смяна на NULL.
        orders = await Change("ORDERS", from =>
        {
            var edit = Same(from, column => column.Name is "TOTAL" or "FIRM_ID" ? null : old || column.Name != "NOTE" ? column : column with { Nullable = false, DefaultKind = DefaultKind.Value, Default = "няма" });
            return edit with { DroppedForeignKeys = from.ForeignKeys, Columns = [.. edit.Columns.Skip(1), edit.Columns[0]] };
        }).ContinueWith(async task =>
        {
            // В колоната има NULL и от версия 3 нататък сървърът отказва всичко.
            if (old)
                return await task;
            Assert.Contains("не е променена", (await Assert.ThrowsAsync<InvalidOperationException>(() => task)).Message);
            Assert.Equal(6, (await browser.StructureAsync(Table("ORDERS"))).Columns.Count);
            return await Change("ORDERS", from =>
            {
                var edit = Same(from, column => column.Name is "TOTAL" or "FIRM_ID" ? null : column);
                return edit with { DroppedForeignKeys = from.ForeignKeys, Columns = [.. edit.Columns.Skip(1), edit.Columns[0]] };
            });
        }).Unwrap();
        Assert.Equal(["PAID", "NUMBER", "NOTE", "ID"], orders.Columns.Select(column => column.Values.Name));
        Assert.Empty(orders.ForeignKeys);
        Assert.Equal(2, orders.Indexes.Count);

        // Проверка, изглед, изчислима колона и домейн.
        await using (var admin = new FbConnection(new FbConnectionStringBuilder { DataSource = "127.0.0.1", Port = port, Database = file, UserID = "SYSDBA", Password = password, Charset = old ? "WIN1251" : "UTF8", Pooling = false }.ConnectionString))
        {
            await admin.OpenAsync();
            foreach (var sql in new[] { "CREATE DOMAIN money2 AS NUMERIC(12,2) DEFAULT 0 CHECK (VALUE >= 0)",
                "CREATE TABLE parts (id INTEGER NOT NULL, a INTEGER CHECK (a > 0), b INTEGER, c COMPUTED BY (b * 2), price money2, \"mixed\" VARCHAR(5), firm INTEGER REFERENCES firms)", "CREATE VIEW cheap AS SELECT id, price FROM parts",
                "CREATE INDEX parts_expr ON parts COMPUTED BY (b + 1)" })
            {
                await using var command = new FbCommand(sql, admin);
                await command.ExecuteNonQueryAsync();
            }
        }
        var parts = await browser.StructureAsync(Table("PARTS"));
        Assert.Equal(("MONEY2", true, true), (parts.Columns[4].Values.Type, parts.Columns[3].Locked, parts.Indexes.Single(index => index.Values.Name == "PARTS_EXPR").Locked));
        Assert.Contains("CHEAP", Assert.Throws<FormatException>(() => browser.Structure.Plan(Table("PARTS"), Same(parts, column => column.Name == "PRICE" ? null : column))).Message);
        Assert.Contains("PARTS_EXPR", Assert.Throws<FormatException>(() => browser.Structure.Plan(Table("PARTS"), Same(parts, column => column.Name is "B" or "C" ? null : column))).Message);
        parts = await Change("PARTS", from =>
        {
            var edit = Same(from, column => column.Name is "A" or "B" or "C" ? null : column.Name == "mixed" ? column with { Type = "VARCHAR(50)" } : column);
            return edit with { Indexes = edit.Indexes.Select(index => index.Original!.Locked ? index with { Draft = null } : index).Append(new(null, new("PRIMARY", IndexKind.Primary, [new("ID")]))).ToArray() };
        });
        Assert.Equal(["ID", "PRICE", "mixed", "FIRM"], parts.Columns.Select(column => column.Values.Name));
        Assert.Empty(parts.Checks);
        Assert.Single(parts.Indexes);

        // Изтриване: изгледът и външният ключ пазят таблиците, докато не са избрани и те.
        Assert.Contains("CHEAP", (await browser.PlanDropAsync(schema, ["PARTS"], default)).Blocked);
        Assert.Contains("PARTS", (await browser.PlanDropAsync(schema, ["FIRMS"], default)).Blocked);
        var drop = await browser.PlanDropAsync(schema, ["FIRMS", "PARTS", "CHEAP"], default);
        Assert.Null(drop.Blocked);
        await browser.DropAsync(drop, default);
        Assert.Equal(["ORDERS"], (await browser.TableNodesAsync())[schema].Select(node => node.Label));
        browser.Disconnect();
    }

    [Theory]
    [InlineData(33325, "/var/lib/firebird/data/", "handy-test-root", "UTF8")]
    [InlineData(33326, "/firebird/data/", "masterkey", "NONE")]
    public async Task Backs_up_and_restores_a_whole_database(int port, string folder, string password, string charset)
    {
        var old = port == 33326;
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        string Address(string file, string charset) => new FbConnectionStringBuilder { DataSource = "127.0.0.1", Port = port, Database = file, UserID = "SYSDBA", Password = password, Charset = charset, Pooling = false }.ConnectionString;
        async Task<(FirebirdBrowser Browser, string File)> NewAsync()
        {
            var file = $"{folder}{Guid.NewGuid():N}.fdb";
            await FbConnection.CreateDatabaseAsync(Address(file, charset), 8192, true);
            return (new FirebirdBrowser("Тест", "127.0.0.1", (uint)port, "SYSDBA", password, file, allowWrites: true), file);
        }
        async Task RunAsync(string file, params string[] statements)
        {
            await using var admin = new FbConnection(Address(file, old ? "WIN1251" : "UTF8"));
            await admin.OpenAsync();
            foreach (var sql in statements)
            {
                await using var command = new FbCommand(sql, admin);
                await command.ExecuteNonQueryAsync();
            }
        }
        async Task<string> ReadAsync(string file, string sql)
        {
            await using var admin = new FbConnection(Address(file, old ? "WIN1251" : "UTF8"));
            await admin.OpenAsync();
            await using var command = new FbCommand(sql, admin);
            await using var reader = await command.ExecuteReaderAsync();
            var text = new System.Text.StringBuilder();
            while (await reader.ReadAsync())
                text.AppendLine(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
                {
                    byte[] bytes => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), IFormattable value => value.ToString(null, System.Globalization.CultureInfo.InvariantCulture), var value => value.ToString()
                })));
            return text.ToString();
        }

        var (browser, from) = await NewAsync();
        await RunAsync(from, "CREATE DOMAIN money2 AS NUMERIC(12,2) DEFAULT 0 CHECK (VALUE >= 0)", "CREATE EXCEPTION wrong 'Грешна стойност'", "CREATE SEQUENCE orders_seq", "SET GENERATOR orders_seq TO 41",
            "CREATE TABLE firms (id INTEGER NOT NULL, price money2, \"Име\" VARCHAR(40) NOT NULL, note BLOB SUB_TYPE TEXT, picture BLOB, code CHAR(4) CHARACTER SET OCTETS, " +
                "big DOUBLE PRECISION, small FLOAT, moment TIMESTAMP, day_ DATE, hour_ TIME, raw_ VARCHAR(20) CHARACTER SET NONE, CONSTRAINT firms_pk PRIMARY KEY (id), CONSTRAINT firms_name UNIQUE (\"Име\"), CONSTRAINT firms_price CHECK (price < 1000000), total COMPUTED BY (price * 2))", "ALTER TABLE firms ALTER total POSITION 1",
            "CREATE TABLE orders (id INTEGER NOT NULL PRIMARY KEY, firm_id INTEGER, parent INTEGER, CONSTRAINT orders_firm FOREIGN KEY (firm_id) REFERENCES firms (id) ON DELETE CASCADE, CONSTRAINT orders_parent FOREIGN KEY (parent) REFERENCES orders (id))",
            "CREATE DESCENDING INDEX orders_down ON orders (firm_id, parent)", "CREATE INDEX firms_upper ON firms COMPUTED BY (UPPER(\"Име\"))",
            "CREATE PROCEDURE names (least_id INTEGER = 1) RETURNS (name VARCHAR(40)) AS BEGIN SUSPEND; END",
            "CREATE VIEW cheap (id, name) AS SELECT f.id, n.name FROM firms f, names(1) n", "CREATE VIEW a_cheap AS SELECT id FROM cheap",
            // Процедурата и изгледът се ползват взаимно.
            "ALTER PROCEDURE names (least_id INTEGER = 1) RETURNS (name VARCHAR(40)) AS\nDECLARE c INTEGER;\nBEGIN\n  /* бележка; ^ */\n  IF (1 = 0) THEN SELECT COUNT(*) FROM cheap INTO :c;\n  FOR SELECT \"Име\" FROM firms WHERE id >= :least_id ORDER BY id INTO :name DO SUSPEND;\nEND",
            "CREATE TRIGGER orders_bi FOR orders ACTIVE BEFORE INSERT OR UPDATE POSITION 3 AS BEGIN IF (NEW.id IS NULL) THEN NEW.id = GEN_ID(orders_seq, 1); IF (NEW.id < 0) THEN EXCEPTION wrong; END",
            "COMMENT ON TABLE firms IS 'Фирми; it''s'", "COMMENT ON COLUMN firms.price IS 'Цена'",
            "GRANT SELECT ON firms TO PUBLIC");
        if (!old)
            await RunAsync(from, "CREATE TABLE modern (id INTEGER GENERATED ALWAYS AS IDENTITY PRIMARY KEY, ok BOOLEAN, z TIMESTAMP WITH TIME ZONE, d DECFLOAT(34), n NUMERIC(38,4))",
                "INSERT INTO modern (ok, z, d, n) VALUES (TRUE, '2026-01-02 03:04:05.6789 Europe/Sofia', 1234567890123456789012345678901234, 1234567890123456789012345678901234.5678)",
                "CREATE FUNCTION twice (a INTEGER) RETURNS INTEGER DETERMINISTIC AS BEGIN RETURN a * 2; END", "CREATE PACKAGE tools AS BEGIN FUNCTION three RETURNS INTEGER; END",
                "CREATE PACKAGE BODY tools AS BEGIN FUNCTION three RETURNS INTEGER AS BEGIN RETURN 3; END END", "CREATE INDEX modern_part ON modern (n) WHERE n > 0");
        await using (var admin = new FbConnection(Address(from, old ? "WIN1251" : "UTF8")))
        {
            await admin.OpenAsync();
            await using var command = new FbCommand("INSERT INTO firms (id, price, \"Име\", note, picture, code, big, small, moment, day_, hour_, raw_) VALUES (1, 12.50, 'О''Нийл; „Ко“', @note, @picture, x'00FF0102', @big, 0.1, " +
                "'2026-12-31 23:59:58.1234', '1812-06-24', '23:59:59.9999', x'CFFF20')", admin);
            command.Parameters.AddWithValue("@note", string.Concat(Enumerable.Repeat("Дълъг текст; с 'кавички'\n-- и още ", 4000)));
            command.Parameters.AddWithValue("@picture", Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7)).ToArray());
            command.Parameters.AddWithValue("@big", 0.1 + 0.2);
            await command.ExecuteNonQueryAsync();
        }
        await RunAsync(from, "EXECUTE BLOCK AS DECLARE i INTEGER = 2; BEGIN WHILE (i <= 600) DO BEGIN INSERT INTO firms (id, \"Име\", note, big) VALUES (:i, 'Фирма ' || :i, 'кратък', :i / 7E0); i = i + 1; END END",
            "INSERT INTO orders VALUES (1, 1, 2)".Replace("2)", "NULL)"), "INSERT INTO orders VALUES (2, 600, 1)");

        var path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.sql");
        var quiet = new Progress<TransferProgress>();
        try
        {
            var schema = Path.GetFileName(from);
            var plan = await browser.PlanBackupAsync(schema, null, default);
            Assert.Empty(plan.Notes);
            var saved = await browser.BackupAsync(schema, null, path, quiet, default);
            Assert.Equal((old ? 602 : 603, 2, 1), (saved.Rows, saved.Views, saved.Triggers));

            var (empty, to) = await NewAsync();
            var file = empty.Scan(path, quiet, default);
            var restore = await empty.PlanRestoreAsync(file, Path.GetFileName(to), default);
            Assert.Null(restore.Problem);
            Assert.Empty(restore.Replaced);
            Assert.Empty((await empty.RestoreAsync(file, restore, quiet, default)).Warnings);
            string[] checks =
            [
                "SELECT * FROM firms ORDER BY id", "SELECT * FROM orders ORDER BY id", "SELECT * FROM cheap ORDER BY id, name ROWS 5", "SELECT GEN_ID(orders_seq, 0) FROM RDB$DATABASE", "SELECT name FROM names(599)",
                "SELECT RDB$RELATION_NAME, RDB$FIELD_NAME, RDB$FIELD_POSITION, RDB$NULL_FLAG, RDB$DESCRIPTION FROM RDB$RELATION_FIELDS WHERE RDB$SYSTEM_FLAG = 0 ORDER BY 1, 3",
                "SELECT RDB$TRIGGER_NAME, RDB$TRIGGER_TYPE, RDB$TRIGGER_SEQUENCE FROM RDB$TRIGGERS WHERE RDB$SYSTEM_FLAG = 0 ORDER BY 1", "SELECT COUNT(*) FROM RDB$REF_CONSTRAINTS", "SELECT COUNT(*) FROM RDB$INDICES WHERE RDB$SYSTEM_FLAG = 0",
                .. old ? Array.Empty<string>() : ["SELECT id, ok, CAST(z AS VARCHAR(80)), CAST(d AS VARCHAR(80)), CAST(n AS VARCHAR(80)) FROM modern", "SELECT twice(4), tools.three() FROM RDB$DATABASE"]
            ];
            foreach (var sql in checks)
                Assert.Equal(await ReadAsync(from, sql), await ReadAsync(to, sql));
            // Точно същата структура дава точно същото копие.
            var again = path + ".2.sql";
            await empty.BackupAsync(schema, null, again, quiet, default);
            static string Body(string path) => string.Join("\n", File.ReadAllLines(path).Where(line => !line.StartsWith("-- Дата")));
            Assert.Equal(Body(path), Body(again));
            File.Delete(again);

            // Отново върху същата база: всичко се презаписва, а правото върху таблицата остава.
            await RunAsync(to, "GRANT SELECT ON firms TO PUBLIC", "UPDATE orders SET firm_id = 5", "SET GENERATOR orders_seq TO 90");
            restore = await empty.PlanRestoreAsync(file, Path.GetFileName(to), default);
            Assert.Null(restore.Problem);
            Assert.Contains("FIRMS", restore.Replaced);
            Assert.Empty((await empty.RestoreAsync(file, restore, quiet, default)).Warnings);
            Assert.Equal(await ReadAsync(from, checks[1]), await ReadAsync(to, checks[1]));
            Assert.StartsWith("90", await ReadAsync(to, checks[3]));
            Assert.StartsWith("1", await ReadAsync(to, "SELECT COUNT(*) FROM RDB$USER_PRIVILEGES WHERE RDB$USER = 'PUBLIC' AND RDB$RELATION_NAME = 'FIRMS'"));

            // Грешка в редовете: в празна база не остава нищо.
            var broken = File.ReadAllText(path).Replace("INSERT INTO \"ORDERS\" (\"ID\", \"FIRM_ID\", \"PARENT\") VALUES (2,", "INSERT INTO \"ORDERS\" (\"ID\", \"FIRM_ID\", \"PARENT\") VALUES (1,").Replace("INSERT INTO ORDERS (ID, FIRM_ID, PARENT) VALUES (2,", "INSERT INTO ORDERS (ID, FIRM_ID, PARENT) VALUES (1,");
            Assert.NotEqual(File.ReadAllText(path), broken);
            File.WriteAllText(path, broken);
            var (clean, cleanFile) = await NewAsync();
            file = clean.Scan(path, quiet, default);
            restore = await clean.PlanRestoreAsync(file, Path.GetFileName(cleanFile), default);
            Assert.Contains("каквато беше", (await Assert.ThrowsAsync<InvalidOperationException>(() => clean.RestoreAsync(file, restore, quiet, default))).Message);
            Assert.StartsWith("0", await ReadAsync(cleanFile, "SELECT COUNT(*) FROM RDB$RELATIONS WHERE RDB$SYSTEM_FLAG = 0"));
            Assert.StartsWith("0", await ReadAsync(cleanFile, "SELECT COUNT(*) FROM RDB$GENERATORS WHERE RDB$SYSTEM_FLAG = 0"));

            // Влачене в друга база: първо една таблица, после всичко, без наличната и с нея.
            var (other, otherFile) = await NewAsync();
            var into = Path.GetFileName(otherFile);
            async Task<CopyResult> CopyAsync(string[]? names, bool replace)
            {
                var copy = await other.PlanCopyAsync(browser, schema, names, into, default);
                Assert.Null(copy.Problem);
                return await other.CopyAsync(browser, copy.Names.Where(name => replace || !copy.Existing.ContainsKey(name)).ToArray(), copy, true, quiet, default);
            }
            var one = await CopyAsync(["FIRMS"], false);
            Assert.Empty(one.Warnings);
            Assert.Equal((1, 600), (one.Tables, one.Rows));
            await RunAsync(otherFile, "UPDATE firms SET price = 7 WHERE id = 1");
            var rest = await CopyAsync(null, false);
            Assert.Empty(rest.Warnings);
            Assert.StartsWith("7", await ReadAsync(otherFile, "SELECT price FROM firms WHERE id = 1"));
            foreach (var sql in checks.Skip(1))
                Assert.Equal(await ReadAsync(from, sql), await ReadAsync(otherFile, sql));
            Assert.Empty((await CopyAsync(null, true)).Warnings);
            foreach (var sql in checks)
                Assert.Equal(await ReadAsync(from, sql), await ReadAsync(otherFile, sql));
            // Същата база през друга връзка не може да се презапише със себе си.
            var twin = new FirebirdBrowser("Тест", "localhost", (uint)port, "SYSDBA", password, from, allowWrites: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => twin.PlanCopyAsync(browser, schema, null, schema, default));

            var duplicate = await browser.DuplicatePathAsync(default);
            await browser.DuplicateAsync(duplicate, quiet, default);
            foreach (var sql in checks)
                Assert.Equal(await ReadAsync(from, sql), await ReadAsync(duplicate, sql));
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DuplicateAsync(duplicate, quiet, default));

            // Само една таблица идва с домейна, генератора и тригера си.
            await browser.BackupAsync(schema, ["ORDERS"], path, quiet, default);
            var part = File.ReadAllText(path);
            Assert.Contains("ORDERS_SEQ", part);
            Assert.DoesNotContain("MONEY2", part);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(33325, "/var/lib/firebird/data/", "handy-test-root")]
    [InlineData(33326, "/firebird/data/", "masterkey")]
    public async Task Copies_an_old_database_into_one_with_another_charset(int port, string folder, string password)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        string Address(string file, string charset) => new FbConnectionStringBuilder { DataSource = "127.0.0.1", Port = port, Database = file, UserID = "SYSDBA", Password = password, Charset = charset, Pooling = false }.ConnectionString;
        async Task<(FirebirdBrowser Browser, string File)> NewAsync(string charset)
        {
            var file = $"{folder}{Guid.NewGuid():N}.fdb";
            await FbConnection.CreateDatabaseAsync(Address(file, charset), 4096, true);
            return (new FirebirdBrowser("Тест", "127.0.0.1", (uint)port, "SYSDBA", password, file, allowWrites: true), file);
        }
        async Task<string> RunAsync(string file, string charset, params string[] statements)
        {
            await using var admin = new FbConnection(Address(file, charset));
            await admin.OpenAsync();
            var text = "";
            foreach (var sql in statements)
            {
                await using var command = new FbCommand(sql, admin);
                if (!sql.StartsWith("SELECT"))
                {
                    if (sql.Contains("@long"))
                        command.Parameters.AddWithValue("@long", string.Concat(Enumerable.Repeat("Дълга бележка ", 5000)));
                    await command.ExecuteNonQueryAsync();
                    continue;
                }
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    text += string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i))) + "\n";
            }
            return text;
        }

        var (browser, from) = await NewAsync("NONE");
        // Дългата колона и дългият ключ не се побират, ако минат в UTF8.
        await RunAsync(from, "WIN1251", "CREATE DOMAIN short_text AS VARCHAR(10) DEFAULT 'VARCHAR(9)'",
            "CREATE TABLE log_error (id INTEGER NOT NULL PRIMARY KEY, log_message VARCHAR(32000), code CHAR(900), kind short_text, note BLOB SUB_TYPE TEXT, u VARCHAR(5) CHARACTER SET WIN1252)",
            "CREATE INDEX log_code ON log_error (code)", "CREATE VIEW names (name) AS SELECT CAST(log_message AS VARCHAR(20000)) FROM log_error",
            "CREATE PROCEDURE work (a VARCHAR(20000)) RETURNS (b VARCHAR(20000)) AS DECLARE VARIABLE c VARCHAR(30000); BEGIN /* VARCHAR(1) */ c = a; b = UPPER(c || ' да'); SUSPEND; END",
            "INSERT INTO log_error VALUES (1, 'Грешка при запис', 'код', 'вид', 'кратка бележка', 'x')", "INSERT INTO log_error VALUES (2, 'Още една', NULL, NULL, @long, NULL)");
        string[] checks = ["SELECT id, log_message, code, kind, u FROM log_error ORDER BY id", "SELECT name FROM names", "SELECT b FROM work('проба')", "SELECT CAST(SUBSTRING(note FROM 1 FOR 100) AS VARCHAR(100)), CHAR_LENGTH(note) FROM log_error ORDER BY id",
            "SELECT TRIM(RDB$INDEX_NAME) FROM RDB$INDICES WHERE RDB$INDEX_NAME = 'LOG_CODE'"];
        var expected = await RunAsync(from, "WIN1251", checks);
        Assert.Contains("ПРОБА ДА", expected.ToUpper());
        Assert.Contains("Дълга бележка Дълга", expected);
        var path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.sql");
        var quiet = new Progress<TransferProgress>();
        try
        {
            var schema = Path.GetFileName(from);
            await browser.BackupAsync(schema, null, path, quiet, default);
            var (copied, copiedFile) = await NewAsync("UTF8");
            var copy = await copied.PlanCopyAsync(browser, schema, null, Path.GetFileName(copiedFile), default);
            Assert.Contains(copy.Notes, note => note.Contains("WIN1251"));
            Assert.Empty((await copied.CopyAsync(browser, copy.Names, copy, true, quiet, default)).Warnings);
            Assert.Equal(expected, await RunAsync(copiedFile, "UTF8", checks));
            // Избор на кодировка: с UTF-8 дългата колона се отказва още при прегледа, а в чужда кодировка текстът спира копирането.
            Assert.Equal("WIN1251", await browser.UnknownCharsetAsync(copied));
            Assert.Null(await copied.UnknownCharsetAsync(browser));
            var (chosen, chosenFile) = await NewAsync("UTF8");
            Assert.Contains("LOG_ERROR", (await chosen.PlanCopyAsync(browser.Reading("UTF8"), schema, null, Path.GetFileName(chosenFile), default)).Problem);
            await RunAsync(from, "WIN1251", "CREATE TABLE small (name VARCHAR(20))", "INSERT INTO small VALUES ('Склад')");
            copy = await chosen.PlanCopyAsync(browser.Reading("UTF8"), schema, ["SMALL"], Path.GetFileName(chosenFile), default);
            Assert.Null(copy.Problem);
            Assert.Contains("кодировка", (await Assert.ThrowsAsync<InvalidOperationException>(() => chosen.CopyAsync(browser.Reading("UTF8"), copy.Names, copy, true, quiet, default))).Message);
            copy = await chosen.PlanCopyAsync(browser.Reading("WIN1252"), schema, ["SMALL"], Path.GetFileName(chosenFile), default);
            await chosen.CopyAsync(browser.Reading("WIN1252"), copy.Names, copy, true, quiet, default);
            Assert.Equal("Ñêëàä\n", await RunAsync(chosenFile, "UTF8", "SELECT name FROM small"));
            var (restored, restoredFile) = await NewAsync("UTF8");
            var file = restored.Scan(path, quiet, default);
            Assert.Empty((await restored.RestoreAsync(file, await restored.PlanRestoreAsync(file, Path.GetFileName(restoredFile), default), quiet, default)).Warnings);
            Assert.Equal(expected, await RunAsync(restoredFile, "UTF8", checks));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Replaces_old_library_functions_in_a_new_server()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        static string Address(int port, string file, string password, string charset) => new FbConnectionStringBuilder { DataSource = "127.0.0.1", Port = port, Database = file, UserID = "SYSDBA", Password = password, Charset = charset, Pooling = false }.ConnectionString;
        var (from, to) = ($"/firebird/data/{Guid.NewGuid():N}.fdb", $"/var/lib/firebird/data/{Guid.NewGuid():N}.fdb");
        await FbConnection.CreateDatabaseAsync(Address(33326, from, "masterkey", "NONE"), 4096, true);
        await FbConnection.CreateDatabaseAsync(Address(33325, to, "handy-test-root", "UTF8"), 8192, true);
        await using (var admin = new FbConnection(Address(33326, from, "masterkey", "WIN1251")))
        {
            await admin.OpenAsync();
            foreach (var sql in new[] { "DECLARE EXTERNAL FUNCTION rtrim CSTRING(255) RETURNS CSTRING(255) FREE_IT ENTRY_POINT 'IB_UDF_rtrim' MODULE_NAME 'ib_udf'",
                "DECLARE EXTERNAL FUNCTION ascii_char INTEGER RETURNS CSTRING(1) FREE_IT ENTRY_POINT 'IB_UDF_ascii_char' MODULE_NAME 'ib_udf'",
                "CREATE PROCEDURE work (a VARCHAR(50)) RETURNS (b VARCHAR(50)) AS BEGIN b = RTRIM(a) || ASCII_CHAR(33); SUSPEND; END" })
            {
                await using var command = new FbCommand(sql, admin);
                await command.ExecuteNonQueryAsync();
            }
        }
        var source = new FirebirdBrowser("Стар", "127.0.0.1", 33326, "SYSDBA", "masterkey", from);
        var target = new FirebirdBrowser("Нов", "127.0.0.1", 33325, "SYSDBA", "handy-test-root", to, allowWrites: true);
        for (var i = 0; i < 2; i++)
        {
            var plan = await target.PlanCopyAsync(source, Path.GetFileName(from), null, Path.GetFileName(to), default);
            Assert.Empty((await target.CopyAsync(source, plan.Names, plan, true, new Progress<TransferProgress>(), default)).Warnings);
        }
        await using var check = new FbConnection(Address(33325, to, "handy-test-root", "UTF8"));
        await check.OpenAsync();
        await using var read = new FbCommand("SELECT b FROM work('Склад   ')", check);
        Assert.Equal("Склад!", await read.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData(33325, "/var/lib/firebird/data/", "handy-test-root")]
    [InlineData(33326, "/firebird/data/", "masterkey")]
    public async Task Changes_users_and_rights(int port, string folder, string password)
    {
        var file = $"{folder}{Guid.NewGuid():N}.fdb";
        string Address(string user, string secret) => new FbConnectionStringBuilder { DataSource = "127.0.0.1", Port = port, Database = file, UserID = user, Password = secret, Charset = "UTF8", Pooling = false }.ConnectionString;
        await FbConnection.CreateDatabaseAsync(Address("SYSDBA", password), 8192, true);
        async Task RunAsync(string user, string secret, params string[] statements)
        {
            await using var connection = new FbConnection(Address(user, secret));
            await connection.OpenAsync();
            foreach (var sql in statements)
            {
                await using var command = new FbCommand(sql, connection);
                await command.ExecuteNonQueryAsync();
            }
        }
        await RunAsync("SYSDBA", password, "CREATE TABLE one (id INTEGER)", "CREATE TABLE \"две\" (id INTEGER)", "CREATE PROCEDURE work AS BEGIN END");
        var browser = new FirebirdBrowser("Тест", "127.0.0.1", (uint)port, "SYSDBA", password, file, allowWrites: true);
        var (name, copy, role) = ("HT" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), "HT" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), "HT_ROLE");
        FbPlace one = new("TABLE", "ONE"), two = new("TABLE", "две");
        async Task<FbDraft> SaveAsync(string key, Action<FbDraft> change, FbAccount? added = null, FirebirdBrowser? by = null, Action<string>? own = null)
        {
            by ??= browser;
            var access = await by.AccessAsync(default);
            var draft = new FbDraft(access, added ?? access.Find(key)!, added is not null);
            change(draft);
            await by.ChangeUsersAsync([(draft, draft.Plan())], own);
            return new FbDraft(await by.AccessAsync(default), (await by.AccessAsync(default)).Find(key)!);
        }
        try
        {
            await SaveAsync("R:" + role, draft => draft.Set(FbPlace.Tables, FbAccess.Write), new(role, FbAccountKind.Role));
            var user = await SaveAsync("U:" + name, draft =>
            {
                draft.Password = "abc'1234";
                draft.Toggle(FbPlace.Tables, "SELECT");
                draft.Toggle(one, "UPDATE");
                draft.Toggle(new("PROCEDURE"), "EXECUTE");
                draft.Roles.Add(role);
            }, new(name, FbAccountKind.User));
            Assert.Equal((RightState.Given, RightState.Some, RightState.None, RightState.Given), (user.State(FbPlace.Tables, "SELECT"), user.State(FbPlace.Tables, "UPDATE"), user.State(two, "UPDATE"), user.State(new("PROCEDURE", "WORK"), "EXECUTE")));
            Assert.Equal([role], user.Roles);
            Assert.True(user.Account.Known);
            await RunAsync(name, "abc'1234", "UPDATE one SET id = 1");
            await Assert.ThrowsAsync<FbException>(() => RunAsync(name, "abc'1234", "UPDATE \"две\" SET id = 1"));

            // Право от друг потребител се отнема от негово име.
            await RunAsync("SYSDBA", password, $"GRANT SELECT ON one TO USER {name} WITH GRANT OPTION");
            var twin = await SaveAsync("U:" + copy, draft => { draft.Password = "xyz12345"; draft.CopyFrom(user.Account); }, new(copy, FbAccountKind.User));
            Assert.Equal((RightState.Given, RightState.Given, 1), (twin.State(one, "UPDATE"), twin.State(two, "SELECT"), twin.Roles.Count));
            await RunAsync(name, "abc'1234", $"GRANT SELECT ON one TO USER {copy}");
            twin = await SaveAsync("U:" + copy, draft => { draft.Set(FbPlace.Tables, []); draft.Roles.Clear(); });
            Assert.Equal(RightState.None, twin.State(FbPlace.Tables, "SELECT"));
            Assert.Empty(twin.Roles);

            // Обикновен потребител сменя само своята парола и продължава с нея.
            var own = new FirebirdBrowser("Тест", "127.0.0.1", (uint)port, name, "abc'1234", file, allowWrites: true);
            var remembered = "";
            await SaveAsync("U:" + name, draft => draft.Password = "new12345", by: own, own: value => remembered = value);
            Assert.Equal("new12345", remembered);
            Assert.False((await own.AccessAsync(default)).SeesAll);
            var before = (await browser.AccessAsync(default)).Lines("U:" + name);
            await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync("U:" + copy, draft => draft.Toggle(two, "DELETE"), by: own));
            Assert.Equal(before, (await browser.AccessAsync(default)).Lines("U:" + name));
        }
        finally
        {
            foreach (var key in new[] { "U:" + name, "U:" + copy, "R:" + role })
                if (await browser.AccessAsync(default) is var access && access.Find(key) is { } account)
                    await browser.DropUserAsync(new FbDraft(access, account), new FbDraft(access, account).Drop());
        }
        var left = await browser.AccessAsync(default);
        Assert.Null(left.Find("U:" + name));
        Assert.Null(left.Find("U:" + copy));
        Assert.Null(left.Find("R:" + role));
    }

    [Fact]
    public async Task Reads_cyrillic_from_an_old_database_without_charset()
    {
        // Firebird 2.5 чака безкрайно, ако се презапише файл от предишно пускане.
        var file = $"/firebird/data/{Guid.NewGuid():N}.fdb";
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var address = new FbConnectionStringBuilder { DataSource = "127.0.0.1", Port = 33326, Database = file, UserID = "SYSDBA", Password = "masterkey", Pooling = false };
        await FbConnection.CreateDatabaseAsync(new FbConnectionStringBuilder(address.ConnectionString) { Charset = "NONE" }.ConnectionString, 8192, true);
        address.Charset = "WIN1251";
        await using (var admin = new FbConnection(address.ConnectionString))
        {
            await admin.OpenAsync();
            foreach (var sql in new[] { "CREATE TABLE firms (code VARCHAR(10) NOT NULL, name VARCHAR(500), note BLOB SUB_TYPE TEXT, title VARCHAR(20) CHARACTER SET UTF8, total NUMERIC(15,2), UNIQUE (code))",
                "INSERT INTO firms VALUES ('А1', 'Фирма „Изток“', 'Дълга бележка', 'Заглавие', 10.50)" })
            {
                await using var command = new FbCommand(sql, admin);
                await command.ExecuteNonQueryAsync();
            }
        }
        var browser = new FirebirdBrowser("Тест", "127.0.0.1", 33326, "SYSDBA", "masterkey", file);
        var table = (await browser.TableNodesAsync()).Single().Single().LiveTable!;
        var columns = await browser.ColumnsAsync(table);
        Assert.Equal([true, false, false, false, false], columns.Select(column => column.Primary));
        Assert.Equal("VARCHAR(20) CHARACTER SET UTF8", columns[3].Type);
        string?[] expected = ["А1", "Фирма „Изток“", "Дълга бележка", "Заглавие", "10.50"];
        for (var index = 0; index < columns.Length; index++)
            Assert.Equal(expected, (await browser.PageAsync(table, columns, index, true, 10, 0, new(false, [new(index, FilterOperator.Contains, expected[index]!.Replace(".", index == 4 ? NumberText.Separator : "."))]))).Rows.Single());
        Assert.Equal(expected[..4], (await browser.QueryAsync("", "SELECT code, name, note, title FROM firms WHERE name STARTING WITH 'Фирма'", default)).Rows.Single());
        Assert.Equal(1, (await browser.SummariesAsync("", true, default)).Single().Rows);
        browser.Disconnect();

        // С точка накрая името вече не е сред местните, макар да води до същия компютър.
        Assert.Contains("шифр", (await Assert.ThrowsAsync<InvalidOperationException>(new FirebirdBrowser("Тест", "localhost.", 33326, "SYSDBA", "masterkey", file).TestAsync)).Message);
        await new FirebirdBrowser("Тест", "localhost.", 33326, "SYSDBA", "masterkey", file, allowUnencrypted: true).TestAsync();
        await new FirebirdBrowser("Тест", "localhost.", 33325, "handy_editor", "handy-edit-demo", Demo).TestAsync();

        browser = new FirebirdBrowser("Тест", "127.0.0.1", 33326, "SYSDBA", "masterkey", file, allowWrites: true);
        var row = new DemoRow(expected);
        row.Set(1, "Нова „фирма“");
        row.Set(2, "Друга бележка");
        row.Set(3, "Ново");
        row.Set(4, "7" + NumberText.Separator + "25");
        var added = new DemoRow(new string?[5], isNew: true);
        added.Set(0, "Б2");
        await browser.SaveRowsAsync(table, columns, [row, added]);
        Assert.Equal((string?[])["А1", "Нова „фирма“", "Друга бележка", "Ново", "7.25"], row.Values);
        Assert.Equal((string?[])["Б2", null, null, null, null], added.Values);
        row.Set(1, "漢字");
        Assert.Contains("漢", (await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [row]))).Message);
        row.Changes.Clear();
        await browser.DeleteRowsAsync(table, columns, [row, added]);
        Assert.Equal(0, await browser.CountAsync(table, columns, null, default));
        browser.Disconnect();
    }
}
