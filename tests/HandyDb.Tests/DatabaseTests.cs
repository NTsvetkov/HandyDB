using System.Globalization;
using MySqlConnector;

namespace HandyDb.Tests;

[Trait("Category", "Database")]
public sealed class MariaDbTests() : DatabaseTests(33318);

[Trait("Category", "Database")]
public sealed class MySqlTests() : DatabaseTests(33319);

// Работи само с временните бази от compose.test.yaml. Адресът нарочно не се настройва отвън.
public abstract class DatabaseTests(uint port) : IAsyncLifetime
{
    private const string Schema = "handy_edit_demo";
    private readonly MySqlBrowser browser = new("Тест", "127.0.0.1", port, "handy_editor", "handy-edit-demo", allowWrites: true);

    public async Task InitializeAsync()
    {
        try
        {
            await ExecuteAsync($"""
                SET NAMES utf8mb4;
                TRUNCATE readings;
                INSERT INTO readings (station, temperature, note) VALUES ('София', 21.25, 'Примерен ред'), ('Боровец', 17.50, NULL);
                TRUNCATE station_notes;
                INSERT INTO station_notes VALUES (1, 1, 'Първи'), (1, 2, 'Втори'), (2, 1, 'Боровец');
                DROP TABLE IF EXISTS flags, events, old_engine, every_type;
                CREATE TABLE flags (id INT PRIMARY KEY, active TINYINT(1), big BIGINT UNSIGNED) ENGINE=InnoDB;
                INSERT INTO flags VALUES (1, 1, 18446744073709551615), (2, 5, 0);
                CREATE TABLE events (id INT PRIMARY KEY, happened DATETIME) ENGINE=InnoDB;
                CREATE TABLE old_engine (id INT PRIMARY KEY) ENGINE=MyISAM;
                SET GLOBAL sql_mode = 'NO_ENGINE_SUBSTITUTION', SESSION sql_mode = 'NO_ENGINE_SUBSTITUTION';
                CREATE TABLE every_type (
                    code CHAR(36) CHARACTER SET cp1251 PRIMARY KEY, day DATE, moment DATETIME(3), length TIME, ratio FLOAT, exact DOUBLE,
                    size ENUM('малък', 'голям') CHARACTER SET cp1251, city VARCHAR(20) CHARACTER SET cp1251, raw BLOB
                ) ENGINE=InnoDB;
                INSERT INTO every_type VALUES ('AAAAAAAA-0000-0000-0000-00000000000B', '2026-12-26', '0000-00-00', '-30:05:00',
                    21.1, 0.1, 'малък', 'София', x'0102');
                GRANT INSERT, UPDATE, DELETE ON {Schema}.* TO 'handy_editor'@'%';
                """);
        }
        catch (MySqlException error) when (error.ErrorCode == MySqlErrorCode.UnableToConnectToHost)
        {
            throw new InvalidOperationException(
                "Тестовата база не отговаря. Пусни: docker compose -f compose.test.yaml up -d --wait", error);
        }
    }

    public Task DisposeAsync()
    {
        browser.Disconnect();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Update_saves_only_changed_cells_and_clears_the_draft()
    {
        var (table, columns, rows) = await LoadAsync("readings");
        rows[0].Set(2, "-3.5");
        rows[0].Set(3, null);
        await browser.SaveRowsAsync(table, columns, [rows[0]]);

        Assert.False(rows[0].IsDirty);
        AssertRow(["1", "София", "-3.50", null], rows[0].Values);
        AssertRow(["1", "София", "-3.50", null], (await LoadAsync("readings")).Rows[0].Values);
        Assert.Equal("Боровец", (await LoadAsync("readings")).Rows[1].Value(1));
    }

    [Fact]
    public async Task Insert_returns_the_generated_key_and_database_defaults()
    {
        var (table, columns, _) = await LoadAsync("readings");
        var row = new DemoRow(new string?[4], isNew: true);
        row.Set(1, "Връх Мусала");
        await browser.SaveRowsAsync(table, columns, [row]);

        Assert.False(row.IsNew);
        AssertRow(["3", "Връх Мусала", "20.00", null], row.Values);
    }

    [Fact]
    public async Task Engine_change_keeps_the_data_and_refuses_foreign_keys()
    {
        await ExecuteAsync($"""
            DROP TABLE IF EXISTS child, engine_change;
            CREATE TABLE engine_change (id INT PRIMARY KEY AUTO_INCREMENT, noted DATETIME NOT NULL DEFAULT '0000-00-00 00:00:00',
                note VARCHAR(20) COMMENT 'бележка', FULLTEXT (note)) ENGINE=MyISAM AUTO_INCREMENT=7;
            INSERT INTO engine_change (note) VALUES ('Първи'), (NULL);
            GRANT ALTER, CREATE ON {Schema}.* TO 'handy_editor'@'%';
            """);
        var (table, _, before) = await LoadAsync("engine_change");
        foreach (var target in new[] { "InnoDB", "MyISAM", "InnoDB" })
        {
            var change = await browser.PlanEngineChangeAsync(table);
            Assert.Equal(target, change.To);
            await browser.ChangeEngineAsync(table, change);
            // Старият план вече не отговаря на таблицата.
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ChangeEngineAsync(table, change));
            Assert.Equal(before.Select(row => row.Values), (await LoadAsync("engine_change")).Rows.Select(row => row.Values));
        }

        await ExecuteAsync("CREATE TABLE child (id INT PRIMARY KEY, FOREIGN KEY (id) REFERENCES engine_change (id)) ENGINE=InnoDB;");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.PlanEngineChangeAsync(table));
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.PlanEngineChangeAsync(table with { Name = "child" }));
    }

    [Fact]
    public async Task Structure_change_keeps_everything_that_was_not_edited()
    {
        await ExecuteAsync($"""
            DROP TABLE IF EXISTS child, structure_change;
            CREATE TABLE structure_change (id INT UNSIGNED AUTO_INCREMENT,
                old_name VARCHAR(40) CHARACTER SET cp1251 NOT NULL DEFAULT 'it''s, (a)' COMMENT 'бележка; \\ "x"',
                changed TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
                kind ENUM('а,б', 'в)') DEFAULT 'в)', payload JSON, total INT AS (id2 + 1) STORED, id2 INT DEFAULT 5, gone TEXT,
                PRIMARY KEY (id), KEY by_name (old_name(10))) ENGINE=InnoDB COMMENT='таблица = (1)';
            INSERT INTO structure_change (old_name, payload, gone) VALUES ('София', '[1]', 'x');
            GRANT ALTER, CREATE ON {Schema}.* TO 'handy_editor'@'%';
            """);
        var table = new SqlTable(browser, Schema, "structure_change");
        var before = await browser.StructureAsync(table);
        var c = before.Columns.ToDictionary(column => column.Values.Name);
        Assert.Equal(("it's, (a)", "бележка; \\ \"x\""), (c["old_name"].Values.Default, c["old_name"].Values.Comment));
        Assert.True(c["total"].Locked);
        ColumnEdit Same(string name) => new(c[name], c[name].Values);
        StructureEdit Edit(params ColumnEdit[] columns) => new(before, columns, before.Engine, before.Comment, before.NextNumber);
        Assert.Null(MySqlStructure.Plan(table, Edit(before.Columns.Select(column => Same(column.Values.Name)).ToArray())));

        var added = new ColumnDraft("нова", "decimal(5,2)", false, DefaultKind.Value, "1.50", "");
        var edit = Edit(new(c["old_name"], c["old_name"].Values with { Name = "city", Type = "varchar(80)" }), new(null, added),
            Same("id"), new(c["changed"], c["changed"].Values with { Comment = "кога" }), Same("total"), Same("kind"), Same("payload"),
            Same("id2"), new(c["gone"], null));
        await browser.ChangeStructureAsync(table, edit, MySqlStructure.Plan(table, edit)!, default);

        var after = await browser.StructureAsync(table);
        Assert.Equal(["city", "нова", "id", "changed", "total", "kind", "payload", "id2"], after.Columns.Select(column => column.Values.Name));
        Assert.Equal(c["old_name"].Definition.Replace("old_name", "city").Replace("(40)", "(80)"), after.Columns[0].Definition);
        Assert.Equal(c["changed"].Definition + " COMMENT 'кога'", after.Columns[3].Definition);
        foreach (var column in after.Columns.Where(column => column.Values.Name is "id" or "total" or "kind" or "payload" or "id2"))
            Assert.Equal(c[column.Values.Name].Definition, column.Definition);
        Assert.Equal("София", (await LoadAsync("structure_change")).Rows[0].Value(0));

        // Старият план не се изпълнява върху променена таблица, а стойност, която не се побира, спира цялата промяна.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.ChangeStructureAsync(table, edit, MySqlStructure.Plan(table, edit)!, default));
        var narrow = new StructureEdit(after, after.Columns.Select(column => new ColumnEdit(column,
            column.Values.Name == "city" ? column.Values with { Type = "varchar(3)" } : column.Values)).ToArray(), "MyISAM", after.Comment, after.NextNumber);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.ChangeStructureAsync(table, narrow, MySqlStructure.Plan(table, narrow)!, default));
        Assert.Equal(after.Definition, (await browser.StructureAsync(table)).Definition);
        Assert.Throws<FormatException>(() => MySqlStructure.Plan(table, Edit(Same("id"), new(null, added with { Type = "int, DROP COLUMN id" }))));
    }

    [Fact]
    public async Task Keys_and_charset_change_without_damaging_cyrillic()
    {
        await ExecuteAsync($"""
            DROP TABLE IF EXISTS key_child, key_parent;
            CREATE TABLE key_parent (id INT PRIMARY KEY) ENGINE=InnoDB;
            CREATE TABLE key_child (id INT NOT NULL, code VARCHAR(30) NOT NULL, body TEXT, parent INT, own VARCHAR(20) COLLATE cp1251_bin,
                wrong VARCHAR(30) CHARACTER SET latin1, PRIMARY KEY (id), UNIQUE KEY u (code), KEY b (body(20), id) COMMENT 'пази, (се)',
                CONSTRAINT old_fk FOREIGN KEY (parent) REFERENCES key_parent (id)) ENGINE=InnoDB DEFAULT CHARSET=cp1251;
            INSERT INTO key_parent VALUES (1);
            INSERT INTO key_child VALUES (1, 'София', 'Дълъг текст', 1, 'Ж', CONVERT(CAST(CONVERT('България' USING cp1251) AS BINARY) USING latin1));
            GRANT ALTER, CREATE, INDEX, REFERENCES ON {Schema}.* TO 'handy_editor'@'%';
            """);
        var table = new SqlTable(browser, Schema, "key_child");
        var from = await browser.StructureAsync(table);
        var columns = from.Columns.Select(column => new ColumnEdit(column, column.Values)).ToArray();
        var edit = new StructureEdit(from, columns, from.Engine, from.Comment, from.NextNumber)
        {
            Indexes = from.Indexes.Select(index => new IndexEdit(index, index.Values)).ToArray()
        };
        Assert.Equal("cp1251_general_ci", from.Collation);
        Assert.Null(MySqlStructure.Plan(table, edit));

        // Преименуваната колона се пренася в индексите, без те да се създават наново.
        columns[1] = columns[1] with { Draft = columns[1].Draft! with { Name = "city" } };
        IndexEdit Of(string name, params IndexPart[] parts) =>
            from.Indexes.Where(index => index.Values.Name == name).Select(index => new IndexEdit(index, index.Values with { Parts = parts })).Single();
        edit = edit with
        {
            Indexes = [Of("PRIMARY", new("id"), new("city")), Of("u", new IndexPart("city")), Of("b", new("body", "(10)"), new("id")),
                new(null, new("", IndexKind.Index, [new("own")]))],
            DroppedForeignKeys = from.ForeignKeys,
            NewForeignKeys = [new("new_fk", [new("parent")], "key_parent", [new("id")], "CASCADE", "RESTRICT")]
        };
        var plan = MySqlStructure.Plan(table, edit)!;
        Assert.DoesNotContain("`u`", plan.Sql);
        await browser.ChangeStructureAsync(table, edit, plan, default);
        var keys = await browser.StructureAsync(table);
        Assert.Equal(["PRIMARY: id, city", "u: city", "b: body(10), id", "own: own"], keys.Indexes.Where(index => index.Values.Name != "old_fk" && index.Values.Name != "new_fk")
            .Select(index => $"{index.Values.Name}: {MySqlStructure.WriteParts(index.Values.Parts)}").OrderBy(text => "Pubo".IndexOf(text[0])));
        Assert.Contains("пази, (се)", keys.Indexes.Single(index => index.Values.Name == "b").Definition);
        Assert.Equal("new_fk", Assert.Single(keys.ForeignKeys).Name);

        var same = keys.Columns.Select(column => new ColumnEdit(column, column.Values)).ToArray();
        edit = new StructureEdit(keys, same, keys.Engine, keys.Comment, keys.NextNumber) { Collation = "utf8mb4_unicode_ci" };
        plan = MySqlStructure.Plan(table, edit)!;
        Assert.Contains("wrong", Assert.Single(await browser.CheckTextAsync(table, plan.Converted, default)));
        await browser.ChangeStructureAsync(table, edit, plan, default);
        Assert.Equal(["1", "София", "Дълъг текст", "1", "Ж"], (await LoadAsync("key_child")).Rows[0].Values.Take(5));

        // Знак, който го няма в новата кодировка, спира промяната, вместо да стане въпросителна.
        await ExecuteAsync("UPDATE key_child SET own = '👋'");
        var unicode = await browser.StructureAsync(table);
        Assert.Equal("utf8mb4_unicode_ci", unicode.Collation);
        edit = new StructureEdit(unicode, unicode.Columns.Select(column => new ColumnEdit(column, column.Values.Name == "own"
            ? column.Values with { Collation = "cp1251_bulgarian_ci" } : column.Values)).ToArray(), unicode.Engine, unicode.Comment, unicode.NextNumber);
        plan = MySqlStructure.Plan(table, edit)!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ChangeStructureAsync(table, edit, plan, default));
        await ExecuteAsync("UPDATE key_child SET own = 'Щ'");
        await browser.ChangeStructureAsync(table, edit, plan, default);
        Assert.Equal("cp1251_bulgarian_ci", (await browser.StructureAsync(table)).Columns[4].Values.Collation);
        Assert.Equal("Щ", (await LoadAsync("key_child")).Rows[0].Value(4));
        Assert.Contains("cp1251_bulgarian_ci", await browser.CollationsAsync());
        Assert.Null(MySqlStructure.WrongCharset("РОССИЯ, СССР и café; Ямбол РАЗГРАД"));
        Assert.NotNull(MySqlStructure.WrongCharset("РЎРѕС„РёСЏ"));
    }

    [Fact]
    public async Task Null_empty_text_and_the_word_null_stay_different()
    {
        var (table, columns, rows) = await LoadAsync("station_notes");
        rows[0].Set(2, null);
        rows[1].Set(2, "");
        rows[2].Set(2, "NULL");
        await browser.SaveRowsAsync(table, columns, rows);
        Assert.Equal([null, "", "NULL"], (await LoadAsync("station_notes")).Rows.Select(row => row.Value(2)));
    }

    [Fact]
    public async Task Text_is_saved_as_data()
    {
        const string text = "'; DROP TABLE readings; -- \\ `\"\n👋";
        var (table, columns, rows) = await LoadAsync("readings");
        rows[0].Set(3, text);
        await browser.SaveRowsAsync(table, columns, [rows[0]]);
        Assert.Equal(text, (await LoadAsync("readings")).Rows[0].Value(3));
    }

    [Fact]
    public async Task Composite_key_updates_only_the_matching_row()
    {
        var (table, columns, rows) = await LoadAsync("station_notes");
        rows[1].Set(2, "Нов текст");
        await browser.SaveRowsAsync(table, columns, [rows[1]]);
        Assert.Equal(["Първи", "Нов текст", "Боровец"],
            (await LoadAsync("station_notes")).Rows.Select(row => row.Value(2)));
    }

    [Fact]
    public async Task Failed_row_rolls_back_the_whole_group_and_keeps_the_drafts()
    {
        var (table, columns, rows) = await LoadAsync("station_notes");
        rows[0].Set(2, "Не бива да се запише");
        var duplicate = new DemoRow(new string?[3], isNew: true);
        duplicate.Set(0, "2");
        duplicate.Set(1, "1");
        await Assert.ThrowsAsync<MySqlException>(() => browser.SaveRowsAsync(table, columns, [rows[0], duplicate]));

        Assert.True(rows[0].IsDirty);
        Assert.True(duplicate.IsNew);
        Assert.Equal(["Първи", "Втори", "Боровец"],
            (await LoadAsync("station_notes")).Rows.Select(row => row.Value(2)));
    }

    [Theory]
    [InlineData("UPDATE station_notes SET note = 'първи' WHERE station_id = 1 AND note_id = 1", "първи")]
    [InlineData("DELETE FROM station_notes WHERE station_id = 1 AND note_id = 1", null)]
    public async Task Change_from_another_session_is_not_overwritten(string otherSession, string? expected)
    {
        var (table, columns, rows) = await LoadAsync("station_notes");
        rows[0].Set(2, "Моята промяна");
        await ExecuteAsync(otherSession);
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [rows[0]]));

        Assert.True(rows[0].IsDirty);
        var first = (await LoadAsync("station_notes")).Rows[0].Values;
        Assert.Equal(expected ?? "Втори", first[2]);
    }

    [Fact]
    public async Task Existing_key_and_generated_column_cannot_change()
    {
        var (notes, noteColumns, noteRows) = await LoadAsync("station_notes");
        noteRows[0].Set(0, "9");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(notes, noteColumns, [noteRows[0]]));

        var (readings, columns, _) = await LoadAsync("readings");
        var row = new DemoRow(new string?[4], isNew: true);
        row.Set(0, "50");
        row.Set(1, "София");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(readings, columns, [row]));
    }

    [Fact]
    public async Task Invalid_number_is_rejected_and_the_draft_is_kept()
    {
        var (table, columns, rows) = await LoadAsync("readings");
        rows[0].Set(2, "топло");
        await Assert.ThrowsAsync<FormatException>(() => browser.SaveRowsAsync(table, columns, [rows[0]]));
        Assert.Equal("топло", rows[0].Value(2));
    }

    [Fact]
    public async Task Tinyint_and_unsigned_bigint_keep_their_numeric_values()
    {
        var (table, columns, rows) = await LoadAsync("flags");
        AssertRow(["1", "1", "18446744073709551615"], rows[0].Values);
        Assert.Equal("5", rows[1].Value(1));
        rows[0].Set(1, "0");
        await browser.SaveRowsAsync(table, columns, [rows[0]]);
        AssertRow(["1", "0", "18446744073709551615"], (await LoadAsync("flags")).Rows[0].Values);
    }

    [Theory]
    [InlineData("unkeyed_notes")]
    [InlineData("old_engine")]
    public async Task Unsupported_table_stays_read_only(string name)
    {
        var table = new SqlTable(browser, Schema, name);
        var columns = await browser.ColumnsAsync(table);
        Assert.NotNull((await browser.WriteAccessAsync(table, columns)).Reason);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browser.SaveRowsAsync(table, columns, [new DemoRow(new string?[columns.Length], isNew: true)]));
    }

    [Fact]
    public async Task Unlocked_table_without_rollback_reports_what_was_already_written()
    {
        var table = new SqlTable(browser, Schema, "old_engine");
        var columns = await browser.ColumnsAsync(table);
        DemoRow New(string id)
        {
            var row = new DemoRow(new string?[columns.Length], isNew: true);
            row.Set(0, id);
            return row;
        }
        DemoRow[] rows = [New("1"), New("1"), New("2")];
        var saving = await Assert.ThrowsAsync<PartialWriteException>(() => browser.SaveRowsAsync(table, columns, rows, withoutRollback: true));
        Assert.Equal(1, saving.Done);
        Assert.Equal([false, true, true], rows.Select(row => row.IsDirty));

        await browser.SaveRowsAsync(table, columns, [rows[2]], withoutRollback: true);
        await ExecuteAsync("DELETE FROM old_engine WHERE id = 2");
        var deleting = await Assert.ThrowsAsync<PartialWriteException>(() =>
            browser.DeleteRowsAsync(table, columns, [rows[0], rows[2]], withoutRollback: true));
        Assert.Equal(1, deleting.Done);
        Assert.Empty((await LoadAsync("old_engine")).Rows);
    }

    [Fact]
    public async Task Connection_is_read_only_by_default()
    {
        var other = new MySqlBrowser("Друга", "127.0.0.1", port, "root", "handy-test-root");
        var table = new SqlTable(other, Schema, "readings");
        Assert.NotNull((await other.WriteAccessAsync(table, await other.ColumnsAsync(table))).Reason);
        other.Disconnect();
    }

    [Fact]
    public async Task Common_types_keep_their_values_and_bad_dates_are_rejected()
    {
        var (table, columns, rows) = await LoadAsync("every_type");
        string?[] original = ["AAAAAAAA-0000-0000-0000-00000000000B", "2026-12-26", "0000-00-00 00:00:00", "-30:05:00",
            "21.1", "0.1", "малък", "София", "[2 bytes]"];
        AssertRow(original, rows[0].Values);

        rows[0].Set(1, "2026-02-31");
        await Assert.ThrowsAsync<MySqlException>(() => browser.SaveRowsAsync(table, columns, [rows[0]]));

        string?[] changed = [original[0], "2027-01-02", "2027-01-02 03:04:05.5", "100:00:01", "-3.5", "1E+20", "голям", "Пловдив", "[2 bytes]"];
        for (var i = 1; i < 8; i++)
            rows[0].Set(i, changed[i]);
        await browser.SaveRowsAsync(table, columns, [rows[0]]);
        AssertRow(changed, (await LoadAsync("every_type")).Rows[0].Values);

        rows[0].Set(7, null);
        await browser.SaveRowsAsync(table, columns, [rows[0]]);
        await browser.DeleteRowsAsync(table, columns, [rows[0]]);
        Assert.Empty((await LoadAsync("every_type")).Rows);
    }

    [Fact]
    public async Task Delete_stops_when_any_selected_row_was_changed_elsewhere()
    {
        var (table, columns, rows) = await LoadAsync("station_notes");
        await ExecuteAsync("UPDATE station_notes SET note = 'друго' WHERE station_id = 1 AND note_id = 2");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, rows));
        Assert.Equal(3, (await LoadAsync("station_notes")).Rows.Length);
    }

    [Fact]
    public async Task Float_changed_elsewhere_stops_the_write()
    {
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS floats (id INT PRIMARY KEY, qty FLOAT, note VARCHAR(10)); TRUNCATE floats; INSERT INTO floats VALUES (1, 100000, ''), (2, 21.1, ''), (3, 1234.567, ''), (4, 1.5e-20, NULL)");
        var (table, columns, rows) = await LoadAsync("floats");
        Assert.Equal(["100000", "21.1", "1234.567", "1.5E-20"], rows.Select(row => row.Values[1]));
        await ExecuteAsync("UPDATE floats SET qty = 100000.5 WHERE id = 1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.DeleteRowsAsync(table, columns, [rows[0]]));
        rows[0].Set(2, "x");
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.SaveRowsAsync(table, columns, [rows[0]]));
        rows[1].Set(2, "нов");
        await browser.SaveRowsAsync(table, columns, [rows[1]]);
        await browser.DeleteRowsAsync(table, columns, rows[1..]);
        Assert.Equal("100000.5", Assert.Single((await LoadAsync("floats")).Rows).Values[1]);
        await ExecuteAsync("DROP TABLE floats");
    }

    [Fact]
    public async Task Shown_statement_is_valid_and_does_the_same_change()
    {
        var (table, columns, rows) = await LoadAsync("readings");
        rows[0].Set(3, "О'Нийл \\ @new1");
        await ExecuteAsync(RowWriter.Save(table, columns, rows[0]).Render());
        Assert.Equal("О'Нийл \\ @new1", (await LoadAsync("readings")).Rows[0].Value(3));
    }

    [Fact]
    public async Task Export_writes_all_filtered_rows_and_full_values()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("bg-BG");
        var path = Path.GetTempFileName();
        try
        {
            var text = new string('я', 500) + "; \"край\"";
            var (table, columns, rows) = await LoadAsync("readings");
            rows[0].Set(3, text);
            await browser.SaveRowsAsync(table, columns, [rows[0]]);
            await ExecuteAsync("INSERT INTO readings (station, note) VALUES ('Пловдив', '')");

            var filter = new SqlFilterGroup(false, [new SqlFilter(2, FilterOperator.Greater, "17,6")]);
            Assert.Equal(2, await browser.CountAsync(table, columns, filter, default));
            Assert.Equal(2, await browser.ExportAsync(table, columns, 0, true, filter, ';', path, new Progress<long>(), default));
            var quoted = "\"" + text.Replace("\"", "\"\"") + "\"";
            Assert.Equal($"\uFEFFid;station;temperature;note\r\n3;Пловдив;20,00;\"\"\r\n1;София;21,25;{quoted}\r\n",
                System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)));

            Assert.Equal(1500, await browser.ExportAsync(Schema,
                "SELECT 1 FROM information_schema.COLUMNS a CROSS JOIN information_schema.COLUMNS b LIMIT 1500",
                '\t', path, new Progress<long>(), default));

            // В .sql влизат същите редове и връщането им не трие останалите.
            Assert.Equal(2, await browser.ExportSqlAsync(table, columns, 0, true, filter, path, new Progress<long>(), default));
            await ExecuteAsync("DELETE FROM readings WHERE id IN (1, 3); UPDATE readings SET note = 'остава'");
            var file = SqlFile.Scan(path, new Progress<TransferProgress>(), default);
            var plan = await browser.PlanRestoreAsync(file, Schema, default);
            Assert.Empty(plan.Replaced);
            await browser.RestoreAsync(file, plan, new Progress<TransferProgress>(), default);
            Assert.Equal([text, "остава", ""], (await LoadAsync("readings")).Rows.Select(row => row.Value(3)));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Sql_tab_reads_rows_and_limits_the_result()
    {
        var result = await browser.QueryAsync(Schema, "SELECT station, note FROM readings ORDER BY id", default);
        Assert.Equal(["station", "note"], result.Columns);
        AssertRow(["Боровец", null], result.Rows[1]);
        Assert.False(result.Truncated);

        var large = await browser.QueryAsync(Schema,
            "SELECT 1 FROM information_schema.COLUMNS a CROSS JOIN information_schema.COLUMNS b LIMIT 1500", default);
        Assert.Equal(1000, large.Rows.Length);
        Assert.True(large.Truncated);
    }

    [Fact]
    public async Task Values_look_the_same_under_every_regional_setting()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("bg-BG");
        try
        {
            var result = await browser.QueryAsync(Schema,
                "SELECT temperature, DATE '2026-12-26', TIMESTAMP '2026-12-26 09:05:03' FROM readings WHERE id = 1", default);
            AssertRow(["21.25", "2026-12-26", "2026-12-26 09:05:03"], result.Rows[0]);

            await ExecuteAsync("INSERT INTO events VALUES (1, '2026-12-26 21:05:03')");
            var table = new SqlTable(browser, Schema, "events");
            var page = await browser.PageAsync(table, await browser.ColumnsAsync(table), null, false, 100, 0, null);
            AssertRow(["1", "2026-12-26 21:05:03"], page.Rows[0]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task Decimal_comma_works_for_saving_and_filters()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("bg-BG");
        try
        {
            var (table, columns, rows) = await LoadAsync("readings");
            rows[0].Set(2, "19,75");
            await browser.SaveRowsAsync(table, columns, [rows[0]]);
            Assert.Equal("19.75", rows[0].Value(2));

            foreach (var filter in new[] { new SqlFilter(2, FilterOperator.Equal, "19,75"),
                new SqlFilter(2, FilterOperator.Greater, "19,5"), new SqlFilter(2, FilterOperator.Contains, "9,7") })
            {
                var page = await browser.PageAsync(table, columns, null, false, 100, 0, new SqlFilterGroup(false, [filter]));
                Assert.Equal("1", Assert.Single(page.Rows)[0]);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task Sql_tab_cannot_write_through_a_function()
    {
        await ExecuteAsync($"""
            SET GLOBAL log_bin_trust_function_creators = 1;
            DROP FUNCTION IF EXISTS sneaky;
            CREATE FUNCTION sneaky() RETURNS INT MODIFIES SQL DATA
            BEGIN
                UPDATE readings SET note = 'променено';
                RETURN 1;
            END;
            GRANT EXECUTE ON {Schema}.* TO 'handy_editor'@'%';
            """);
        var error = await Assert.ThrowsAsync<MySqlException>(() => browser.QueryAsync(Schema, "SELECT sneaky()", default));
        Assert.Equal(MySqlErrorCode.CannotExecuteInReadOnlyTransaction, error.ErrorCode);
        Assert.Equal("Примерен ред", (await LoadAsync("readings")).Rows[0].Value(3));
    }

    [Fact]
    public async Task Backup_returns_every_value_and_object_in_a_new_database()
    {
        await ExecuteAsync("""
            SET NAMES utf8mb4;
            SET GLOBAL log_bin_trust_function_creators = 1;
            DROP DATABASE IF EXISTS copy_from;
            DROP DATABASE IF EXISTS copy_to;
            CREATE DATABASE copy_from COLLATE cp1251_general_ci;
            USE copy_from;
            SET sql_mode = 'NO_AUTO_VALUE_ON_ZERO';
            CREATE TABLE `всичко; ``и` (
                id INT PRIMARY KEY AUTO_INCREMENT, old VARCHAR(20) CHARACTER SET cp1251, latin VARCHAR(20) CHARACTER SET latin1, txt TEXT CHARACTER SET utf8mb4,
                raw LONGBLOB, bits BIT(12), f FLOAT, d DOUBLE, n DECIMAL(40,10), dt DATETIME(6), ts TIMESTAMP NULL, t TIME(2), y YEAR,
                e ENUM('да','не') CHARACTER SET cp1251, j JSON, p POINT, g INT AS (YEAR(dt)) STORED, z DATE DEFAULT '0000-00-00'
            ) ENGINE=InnoDB COMMENT='с \\ и \'';
            INSERT INTO `всичко; ``и` (id, old, latin, txt, raw, bits, f, d, n, dt, ts, t, y, e, j, p) VALUES
                (0, 'София', CONVERT(0xD1EEF4E8FF80 USING latin1), 'ред\nдве\r\n\\ \' " \0 \Z 😀; --', 0x00FF5C27220A, b'101000000001', 21.1, 0.1,
                    123456789012345678901234567890.0123456789, '2026-12-26 09:05:03.123456', '2026-03-29 03:30:00', '-30:05:00.25', 2026, 'не', '{"а": 1.5}', POINT(1.5, 2)),
                (5, _cp1251 0x98C0, '', '', '', 0, -1.17549e-38, 1.7976931348623157e308, -0.5, '0000-00-00', NULL, '838:59:59', 0, '', NULL, NULL),
                (6, NULL, NULL, REPEAT('я', 400000), REPEAT(0xFE, 300000), NULL, 16777217, -5e-324, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);
            CREATE TABLE seven (v INT);
            INSERT INTO seven VALUES (1),(2),(3),(4),(5),(6),(7);
            CREATE TABLE paged (a VARCHAR(10) CHARACTER SET cp1251, b INT, note VARCHAR(20), PRIMARY KEY (a, b), KEY (note)) ENGINE=MyISAM;
            INSERT INTO paged SELECT CONCAT('ключ', x.v), y.v * 1000 + z.v * 100 + u.v * 10 + w.v, CONCAT('текст ', w.v)
                FROM seven x, seven y, seven z, seven u, seven w;
            INSERT INTO paged SELECT CONCAT('Б', x.v), y.v * 1000 + z.v * 100 + u.v * 10 + w.v, NULL FROM seven x, seven y, seven z, seven u, seven w;
            CREATE TABLE child (id INT PRIMARY KEY, parent INT, FOREIGN KEY (parent) REFERENCES `всичко; ``и` (id)) ENGINE=InnoDB;
            INSERT INTO child VALUES (1, 5);
            CREATE FUNCTION twice(x INT) RETURNS INT DETERMINISTIC BEGIN RETURN x * 2; END;
            CREATE PROCEDURE nothing() BEGIN SELECT 'с ; и $$'; END;
            CREATE VIEW b_view AS SELECT v, twice(v) AS w FROM seven;
            CREATE VIEW a_view AS SELECT w FROM b_view;
            CREATE TABLE gone (x INT);
            CREATE VIEW broken AS SELECT x FROM gone;
            DROP TABLE gone;
            CREATE TRIGGER copy_from.mark BEFORE INSERT ON copy_from.child FOR EACH ROW BEGIN SET NEW.parent = 6; END;
            """);
        var root = new MySqlBrowser("Тест", "127.0.0.1", port, "root", "handy-test-root", allowWrites: true);
        var path = Path.GetTempFileName();
        try
        {
            var progress = new Progress<TransferProgress>();
            var result = await root.BackupAsync("copy_from", null, path, progress, default);
            Assert.Equal((4, 2, 2, 1), (result.Tables, result.Views, result.Routines, result.Triggers));
            Assert.Contains(result.Warnings, warning => warning.Contains("broken"));
            Assert.Contains(result.Warnings, warning => warning.Contains("InnoDB"));

            var file = SqlFile.Scan(path, progress, default);
            var plan = await root.PlanRestoreAsync(file, "copy_to", default);
            Assert.True(plan.NewDatabase);
            await root.RestoreAsync(file, plan, progress, default);

            // Втори път върху наличната база: всичко се презаписва и изброява.
            plan = await root.PlanRestoreAsync(file, "copy_to", default);
            Assert.Equal(9, plan.Replaced.Count);
            Assert.Empty(plan.Created);
            await root.RestoreAsync(file, plan, progress, default);

            async Task<string[]> State(string schema)
            {
                var rows = new List<string>();
                foreach (var table in new[] { "`всичко; ``и`", "seven", "paged", "child" })
                {
                    rows.Add(await ScalarAsync($"CHECKSUM TABLE {schema}.{table}", 1));
                    rows.Add(await ScalarAsync($"SHOW CREATE TABLE {schema}.{table}", 1));
                }
                rows.Add(await ScalarAsync($"SELECT SUM(w) FROM {schema}.a_view", 0));
                rows.Add(await ScalarAsync($"SELECT HEX(old) FROM {schema}.`всичко; ``и` WHERE id = 5", 0));
                rows.Add(await ScalarAsync($"SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = '{schema}'", 0));
                rows.Add(await ScalarAsync($"SELECT EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = '{schema}'", 0));
                return rows.ToArray();
            }
            Assert.Equal(await State("copy_from"), await State("copy_to"));

            var locked = new MySqlBrowser("Тест", "127.0.0.1", port, "root", "handy-test-root");
            await Assert.ThrowsAsync<InvalidOperationException>(() => locked.RestoreAsync(file, plan, progress, default));
        }
        finally
        {
            root.Disconnect();
            File.Delete(path);
            await ExecuteAsync("DROP DATABASE IF EXISTS copy_from; DROP DATABASE IF EXISTS copy_to;");
        }
    }

    // Копира към другия сървър: от MariaDB в MySQL и обратно, където кодировките по подразбиране са различни.
    [Fact]
    public async Task Tables_are_copied_to_another_server_without_silent_overwrite()
    {
        await ExecuteAsync("""
            SET NAMES utf8mb4;
            SET GLOBAL log_bin_trust_function_creators = 1;
            DROP DATABASE IF EXISTS tables_from;
            CREATE DATABASE tables_from;
            USE tables_from;
            CREATE TABLE parent (id INT PRIMARY KEY, name VARCHAR(50), old VARCHAR(20) CHARACTER SET cp1251, raw BLOB) ENGINE=InnoDB COMMENT='COLLATE utf8mb4_nothing';
            INSERT INTO parent VALUES (1, 'София 😀', 'Боровец', 0x00FF27), (2, NULL, '', '');
            CREATE TABLE child (id INT PRIMARY KEY AUTO_INCREMENT, parent INT, CONSTRAINT child_parent FOREIGN KEY (parent) REFERENCES parent (id)) ENGINE=InnoDB;
            INSERT INTO child (parent) VALUES (1), (2), (2);
            CREATE TABLE old_kind (id INT PRIMARY KEY, name CHAR(5), KEY (name)) ENGINE=MyISAM;
            INSERT INTO old_kind VALUES (1, 'едно');
            CREATE VIEW names AS SELECT name FROM parent;
            CREATE PROCEDURE tables_from.fill() INSERT INTO tables_from.child (parent) VALUES (1);
            CREATE TRIGGER tables_from.mark BEFORE INSERT ON tables_from.child FOR EACH ROW SET NEW.parent = 1;
            """);
        var other = 33318 + 33319 - port;
        var from = new MySqlBrowser("Източник", "127.0.0.1", port, "root", "handy-test-root");
        var to = new MySqlBrowser("Получател", "127.0.0.1", other, "root", "handy-test-root", allowWrites: true);
        var progress = new Progress<TransferProgress>();
        string[] names = ["child", "names", "old_kind", "parent"];
        var target = $"tables_to_{port}";
        try
        {
            var plan = await MySqlBrowser.PlanCopyAsync(from, "tables_from", names, to, target, default);
            Assert.True(plan.NewDatabase);
            Assert.Null(plan.Problem);
            var result = await MySqlBrowser.CopyAsync(from, names, to, plan, true, progress, default);
            Assert.Equal((3, 6, 1, 1), (result.Tables, (int)result.Rows, result.Views, result.Triggers));
            Assert.Empty(result.Warnings);

            const string rows = "SELECT CONCAT_WS('|', (SELECT GROUP_CONCAT(id, IFNULL(HEX(CONVERT(name USING utf8mb4)), '-'), HEX(old), HEX(raw) ORDER BY id) FROM parent), " +
                "(SELECT GROUP_CONCAT(id, parent ORDER BY id) FROM child), (SELECT HEX(name) FROM old_kind), (SELECT COUNT(name) FROM names))";
            async Task<string> Read(MySqlBrowser server, string schema) => (await server.QueryAsync(schema, rows, default)).Rows[0][0]!;
            Assert.Equal(await Read(from, "tables_from"), await Read(to, target));

            // Прегледът е стар: вече ги има и нищо не се пипа.
            await Assert.ThrowsAsync<InvalidOperationException>(() => MySqlBrowser.CopyAsync(from, names, to, plan, true, progress, default));
            Assert.Equal(await Read(from, "tables_from"), await Read(to, target));

            plan = await MySqlBrowser.PlanCopyAsync(from, "tables_from", names, to, target, default);
            Assert.Equal(4, plan.Existing.Count);
            result = await MySqlBrowser.CopyAsync(from, names, to, plan, true, progress, default);
            Assert.Empty(result.Warnings);
            Assert.Equal(await Read(from, "tables_from"), await Read(to, target));

            plan = await MySqlBrowser.PlanCopyAsync(from, "tables_from", ["child"], to, target, default);
            Assert.Equal(0, (await MySqlBrowser.CopyAsync(from, ["child"], to, plan, false, progress, default)).Rows);
            Assert.Equal(["child", "names", "old_kind", "parent"], (await to.SummariesAsync(target, true, default)).Select(item => item.Table.Name));

            // Цялата база, с процедурата. Наличната процедура не се презаписва.
            plan = await MySqlBrowser.PlanCopyAsync(from, "tables_from", null, to, target, default);
            Assert.Equal((4, 1), (plan.Existing.Count, plan.Routines));
            result = await MySqlBrowser.CopyAsync(from, [], to, plan, true, progress, default);
            Assert.Equal((0, 1), (result.Tables, result.Routines));
            Assert.Contains("fill", Assert.Single(result.Warnings));
            Assert.Equal(0, (await MySqlBrowser.PlanCopyAsync(from, "tables_from", null, to, target, default)).Routines);

            // Друга връзка към същия сървър не бива да презапише таблиците със самите тях.
            var twin = new MySqlBrowser("Същият", "localhost", port, "root", "handy-test-root", allowWrites: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => MySqlBrowser.PlanCopyAsync(from, "tables_from", names, twin, "tables_from", default));
            twin.Disconnect();
        }
        finally
        {
            await using var connection = new MySqlConnection($"Server=127.0.0.1;Port={other};User ID=root;Password=handy-test-root");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP DATABASE IF EXISTS {target}";
            await command.ExecuteNonQueryAsync();
            from.Disconnect();
            to.Disconnect();
            await ExecuteAsync("DROP DATABASE IF EXISTS tables_from");
        }
    }

    private sealed class Watching(Action<TransferProgress> seen) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => seen(value);
    }

    // Презаписване на родител при запазени редове, които сочат към него, също и от друга база.
    [Fact]
    public async Task Replacing_a_table_never_breaks_links_without_consent()
    {
        await ExecuteAsync("""
            SET NAMES utf8mb4;
            DROP DATABASE IF EXISTS links_from;
            CREATE DATABASE links_from COLLATE utf8mb4_unicode_ci;
            USE links_from;
            CREATE TABLE parent (id INT, code VARCHAR(10) CHARACTER SET cp1251 COLLATE cp1251_bulgarian_ci, note TEXT, PRIMARY KEY (id, code)) ENGINE=InnoDB;
            INSERT INTO parent VALUES (2, 'две', 'нов');
            CREATE TABLE child (id INT PRIMARY KEY, p INT, c VARCHAR(10) CHARACTER SET cp1251 COLLATE cp1251_bulgarian_ci, FOREIGN KEY (p, c) REFERENCES parent (id, code)) ENGINE=InnoDB;
            INSERT INTO child VALUES (1, 2, 'две');
            """);
        var other = 33318 + 33319 - port;
        string target = $"links_to_{port}", outside = $"links_out_{port}";
        var from = new MySqlBrowser("Източник", "127.0.0.1", port, "root", "handy-test-root");
        var to = new MySqlBrowser("Получател", "127.0.0.1", other, "root", "handy-test-root", allowWrites: true);
        var progress = new Progress<TransferProgress>();
        var path = Path.Combine(Path.GetTempPath(), $"handy-{Guid.NewGuid():N}.sql");
        await using var server = new MySqlConnection($"Server=127.0.0.1;Port={other};User ID=root;Password=handy-test-root;AllowUserVariables=true");
        await server.OpenAsync();
        async Task<string> There(string sql)
        {
            await using var command = server.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture)!;
        }
        try
        {
            await There($"""
                CREATE DATABASE {target}; CREATE DATABASE {outside}; USE {target};
                CREATE TABLE parent (id INT, code VARCHAR(10) CHARACTER SET cp1251 COLLATE cp1251_bulgarian_ci, note TEXT, PRIMARY KEY (id, code)) ENGINE=InnoDB;
                INSERT INTO parent VALUES (1, 'едно', 'стар');
                CREATE TABLE child (id INT PRIMARY KEY, p INT, c VARCHAR(10) CHARACTER SET cp1251 COLLATE cp1251_bulgarian_ci, FOREIGN KEY (p, c) REFERENCES parent (id, code)) ENGINE=InnoDB;
                INSERT INTO child VALUES (1, 1, 'едно'), (2, NULL, 'x');
                CREATE TABLE {outside}.far LIKE child; ALTER TABLE {outside}.far ADD FOREIGN KEY (p, c) REFERENCES {target}.parent (id, code);
                INSERT INTO {outside}.far VALUES (1, 1, 'ЕДНО');
                SET foreign_key_checks = 0; INSERT INTO child VALUES (3, 77, 'заварен'); SET foreign_key_checks = 1;
                """);
            async Task<CopyResult> Copy(string name, IReadOnlyCollection<string>? accepted = null, IProgress<TransferProgress>? watching = null) => await MySqlBrowser.CopyAsync(from, [name], to,
                await MySqlBrowser.PlanCopyAsync(from, "links_from", [name], to, target, default) with { AcceptedBroken = accepted ?? [] }, true, watching ?? progress, default);
            await from.BackupAsync("links_from", ["parent"], path, progress, default);
            async Task<RestoreResult> Restore(IReadOnlyCollection<string>? accepted = null, IProgress<TransferProgress>? watching = null)
            {
                var file = to.Scan(path, progress, default);
                return await to.RestoreAsync(file, await to.PlanRestoreAsync(file, target, default) with { AcceptedBroken = accepted ?? [] }, watching ?? progress, default);
            }

            foreach (var work in new Func<Task>[] { () => Copy("parent"), () => Restore() })
            {
                var error = await Assert.ThrowsAsync<BrokenLinksException>(work);
                // Завареният ред без съответствие не се брои.
                Assert.Contains("child → parent: 1 ", error.Message);
                Assert.Contains($"{outside}.far → parent: 1 ", error.Message);
                Assert.Equal("стар", await There($"SELECT note FROM {target}.parent"));
            }
            Assert.Contains("child → parent: 1 ", (await Assert.ThrowsAsync<BrokenLinksException>(() => Copy("child"))).Message);
            Assert.Equal("3", await There($"SELECT COUNT(*) FROM {target}.child"));

            // Когато новите данни съдържат старите ключове, няма какво да се пита.
            await ExecuteAsync("INSERT INTO links_from.parent VALUES (1, 'Едно', 'нов')");
            await Copy("parent");
            await from.BackupAsync("links_from", ["parent"], path, progress, default);
            await Restore();
            Assert.Equal("2", await There($"SELECT COUNT(*) FROM {target}.parent"));
            await ExecuteAsync("DELETE FROM links_from.parent WHERE id = 1");
            await from.BackupAsync("links_from", ["parent"], path, progress, default);
            var agreed = (await Assert.ThrowsAsync<BrokenLinksException>(() => Restore())).Links;
            // Съгласието е само за показаното, а не и за друга връзка или повече редове.
            await Assert.ThrowsAsync<BrokenLinksException>(() => Restore([agreed.First()]));
            // Ред, добавен от друга програма след проверката, пак спира изтриването.
            foreach (var work in new Func<IProgress<TransferProgress>, Task>[] { watching => Copy("parent", agreed, watching), watching => Restore(agreed, watching) })
            {
                var added = false;
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => work(new Watching(report =>
                {
                    if (added || report.Text != "parent")
                        return;
                    added = true;
                    There($"INSERT INTO {target}.child VALUES (50, 1, 'едно')").GetAwaiter().GetResult();
                })));
                Assert.True(added);
                Assert.Contains("child → parent: 2 ", error.Message);
                Assert.Equal("2", await There($"SELECT COUNT(*) FROM {target}.parent"));
                await There($"DELETE FROM {target}.child WHERE id = 50");
            }
            Assert.Equal(2, (await Restore(agreed)).Warnings.Count);
            await There($"INSERT INTO {target}.parent VALUES (1, 'едно', 'стар')");
            Assert.Equal(2, (await Copy("parent", agreed)).Warnings.Count);

            // Имена, които се различават само по регистъра, са отделни таблици.
            await ExecuteAsync("USE links_from; CREATE TABLE Parent (id VARCHAR(10) PRIMARY KEY)");
            await There($"CREATE TABLE {target}.Parent (id VARCHAR(10) PRIMARY KEY)");
            var both = await MySqlBrowser.PlanCopyAsync(from, "links_from", ["parent", "Parent"], to, target, default);
            await MySqlBrowser.CopyAsync(from, ["parent", "Parent"], to, both, true, progress, default);
            await ExecuteAsync("DROP TABLE links_from.Parent");

            // Структура, която ключът не приема, би оставила базата без таблицата.
            await ExecuteAsync("DROP TABLE links_from.child; ALTER TABLE links_from.parent MODIFY id BIGINT");
            await from.BackupAsync("links_from", ["parent"], path, progress, default);
            foreach (var work in new Func<Task>[] { () => Copy("parent"), () => Restore() })
                Assert.IsNotType<BrokenLinksException>(await Assert.ThrowsAnyAsync<InvalidOperationException>(work));
            Assert.Equal("1", await There($"SELECT COUNT(*) FROM {target}.parent"));
            Assert.Equal("0", await There("SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA LIKE 'handy_probe%' OR TABLE_NAME LIKE 'handy_probe%'"));
            Assert.Equal("0", await There("SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME LIKE 'handy_probe%'"));
        }
        finally
        {
            File.Delete(path);
            await There($"DROP DATABASE IF EXISTS {outside}; DROP DATABASE IF EXISTS {target}");
            from.Disconnect();
            to.Disconnect();
            await ExecuteAsync("DROP DATABASE IF EXISTS links_from");
        }
    }

    [Fact]
    public async Task New_database_and_table_are_created_as_shown()
    {
        var root = new MySqlBrowser("Нова база", "127.0.0.1", port, "root", "handy-test-root", allowWrites: true);
        await ExecuteAsync("DROP DATABASE IF EXISTS `new-base`");
        try
        {
            var collation = await root.NewDatabaseCollationAsync(await root.CollationsAsync());
            Assert.StartsWith("utf8mb4", collation);
            var database = MySqlStructure.NewDatabase("new-base", collation);
            await root.CreateDatabaseAsync("new-base", database);
            Assert.Equal(collation, await root.DatabaseCollationAsync("new-base"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => root.CreateDatabaseAsync("new-base", database));

            var table = new SqlTable(root, "new-base", "Поръчки");
            var id = new ColumnDraft("id", "int", false, DefaultKind.AutoIncrement, "", "");
            ColumnEdit[] columns = [new(null, id), new(null, new("град", "varchar(40)", false, DefaultKind.Value, "О'Нийл", "къде")),
                new(null, new("parent", "int", true, DefaultKind.Null, "", ""))];
            var edit = new StructureEdit(await root.NewStructureAsync("new-base"), columns, "InnoDB", "проба", "100");
            Assert.Throws<FormatException>(() => MySqlStructure.Create(table, edit));
            edit = edit with
            {
                Indexes = [new(null, new("", IndexKind.Primary, [new("id")])), new(null, new("by_city", IndexKind.Unique, [new("град", "(10)")]))],
                NewForeignKeys = [new("", [new("parent")], "Поръчки", [new("id")], "CASCADE", "RESTRICT")]
            };
            var plan = MySqlStructure.Create(table, edit);
            await root.CreateTableAsync(table, edit, plan, default);
            var made = await root.StructureAsync(table);
            Assert.Equal(["id", "град", "parent"], made.Columns.Select(column => column.Values.Name));
            Assert.Equal((DefaultKind.AutoIncrement, "О'Нийл", "къде"),
                (made.Columns[0].Values.DefaultKind, made.Columns[1].Values.Default, made.Columns[1].Values.Comment));
            Assert.Equal(("InnoDB", "проба", "100", collation), (made.Engine, made.Comment, made.NextNumber, made.Collation));
            Assert.Single(made.ForeignKeys);
            Assert.Contains(made.Indexes, index => index.Values is { Name: "by_city", Kind: IndexKind.Unique });
            await Assert.ThrowsAsync<InvalidOperationException>(() => root.CreateTableAsync(table, edit, plan, default));
        }
        finally
        {
            await ExecuteAsync("DROP DATABASE IF EXISTS `new-base`");
            root.Disconnect();
        }
    }

    [Fact]
    public async Task Drop_removes_only_the_reviewed_objects()
    {
        var root = new MySqlBrowser("Изтриване", "127.0.0.1", port, "root", "handy-test-root", allowWrites: true);
        try
        {
            await ExecuteAsync("""
                DROP DATABASE IF EXISTS `drop-me`;
                CREATE DATABASE `drop-me`;
                CREATE TABLE `drop-me`.a (id INT PRIMARY KEY, b INT, KEY (b)) ENGINE=InnoDB;
                CREATE TABLE `drop-me`.b (id INT PRIMARY KEY, a INT, FOREIGN KEY (a) REFERENCES `drop-me`.a (id)) ENGINE=InnoDB;
                ALTER TABLE `drop-me`.a ADD FOREIGN KEY (b) REFERENCES `drop-me`.b (id);
                CREATE TABLE `drop-me`.c (id INT PRIMARY KEY, a INT, FOREIGN KEY (a) REFERENCES `drop-me`.a (id)) ENGINE=InnoDB;
                CREATE TABLE `drop-me`.kept (id INT PRIMARY KEY) ENGINE=MyISAM;
                INSERT INTO `drop-me`.a VALUES (1, NULL);
                CREATE VIEW `drop-me`.v AS SELECT id FROM `drop-me`.kept;
                """);
            async Task<string[]> Left() => (await root.SummariesAsync("drop-me", false, default)).Select(item => item.Table.Name).ToArray();

            var blocked = await root.PlanDropAsync("drop-me", ["a", "b"], default);
            Assert.Contains("c към a", blocked.Blocked);
            await Assert.ThrowsAsync<InvalidOperationException>(() => root.DropAsync(blocked, default));
            Assert.Equal(5, (await Left()).Length);

            // Двете сочат една към друга.
            var plan = await root.PlanDropAsync("drop-me", ["a", "b", "c", "v"], default);
            Assert.Null(plan.Blocked);
            Assert.NotEqual("празна", plan.Items.Single(item => item.Name == "a").Rows);
            await root.DropAsync(plan, default);
            Assert.Equal(["kept"], await Left());

            // Нова таблица след прегледа спира изтриването на базата.
            var whole = await root.PlanDropAsync("drop-me", null, default);
            await ExecuteAsync("CREATE TABLE `drop-me`.late (id INT)");
            await Assert.ThrowsAsync<InvalidOperationException>(() => root.DropAsync(whole, default));
            Assert.Equal(["kept", "late"], await Left());
            await root.DropAsync(await root.PlanDropAsync("drop-me", null, default), default);
            Assert.Equal("", await root.DatabaseCollationAsync("drop-me"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => root.PlanDropAsync("MySQL", null, default));
        }
        finally
        {
            await ExecuteAsync("DROP DATABASE IF EXISTS `drop-me`");
            root.Disconnect();
        }
    }

    [Fact]
    public async Task Restore_names_unknown_collations_before_changing_anything()
    {
        var root = new MySqlBrowser("Тест", "127.0.0.1", port, "root", "handy-test-root", allowWrites: true);
        var path = Path.GetTempFileName();
        try
        {
            async Task<RestorePlan> PlanAsync(string sql)
            {
                await File.WriteAllTextAsync(path, sql);
                return await root.PlanRestoreAsync(SqlFile.Scan(path, new Progress<TransferProgress>(), default), "copy_unknown", default);
            }
            var known = await PlanAsync("""
                CREATE TABLE a (x VARCHAR(5) CHARACTER SET cp1251 COLLATE cp1251_bin COMMENT 'it\'s COLLATE no_such_ci') COLLATE=utf8mb4_0900_ai_ci;
                /*!50003 SET collation_connection = @saved */;
                INSERT INTO a VALUES ('COLLATE no_such_ci');
                """);
            Assert.Null(known.Problem);
            var unknown = await PlanAsync("""
                CREATE TABLE a (x INT);
                /*!50003 SET collation_connection = 'utf8mb4_first_ci' */;
                CREATE TABLE b (
                    x TEXT COLLATE utf8mb4_second_ci);
                """);
            Assert.Contains("utf8mb4_first_ci (ред 2), utf8mb4_second_ci (ред 4)", unknown.Problem);
        }
        finally
        {
            root.Disconnect();
            File.Delete(path);
        }
    }

    private async Task<string> ScalarAsync(string sql, int column)
    {
        await using var connection = new MySqlConnection($"Server=127.0.0.1;Port={port};User ID=root;Password=handy-test-root;Database={Schema}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return Convert.ToString(reader.GetValue(column), CultureInfo.InvariantCulture)!;
    }

    private static void AssertRow(string?[] expected, string?[] actual) => Assert.Equal<IEnumerable<string?>>(expected, actual);

    private async Task<(SqlTable Table, SqlColumn[] Columns, DemoRow[] Rows)> LoadAsync(string name)
    {
        var table = new SqlTable(browser, Schema, name);
        var columns = await browser.ColumnsAsync(table);
        var page = await browser.PageAsync(table, columns, null, false, 100, 0, null, fullValues: true);
        return (table, columns, page.Rows.Select(values => new DemoRow(values)).ToArray());
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1", Port = port, UserID = "root", Password = "handy-test-root",
            Database = Schema, ConnectionTimeout = 5
        }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
