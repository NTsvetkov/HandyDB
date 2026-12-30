using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace HandyDb;

/// <summary>Fraction е от 0 до 1.</summary>
internal sealed record TransferProgress(string Text, double Fraction);

internal sealed record BackupTable(string Name, string Engine, long Rows, long Bytes, bool WithoutRows = false)
{
    /// <summary>Само InnoDB дава снимка на данните към един момент, без да спира записите.</summary>
    public bool Snapshot => Engine == "InnoDB";

    /// <summary>Данните на тези таблици са в други таблици или на друг сървър.</summary>
    public bool RowsElsewhere => Engine is "MRG_MyISAM" or "MRG_MYISAM" or "FEDERATED" or "CONNECT" or "SPIDER" or "BLACKHOLE";

    public bool StructureOnly => WithoutRows || RowsElsewhere;
}

/// <summary>Какво ще влезе в копието. Names са избраните таблици, а null е цялата база. Notes са нещата, които потребителят трябва да знае предварително.</summary>
internal sealed record BackupPlan(string Schema, IReadOnlyList<string>? Names, string Collation, string Server, IReadOnlyList<BackupTable> Tables,
    IReadOnlyList<string> Views, IReadOnlyList<string> Functions, IReadOnlyList<string> Procedures,
    IReadOnlyList<string> Triggers, IReadOnlyList<string> Notes)
{
    public long Bytes => Tables.Sum(table => table.Bytes);
}

internal sealed record BackupResult(int Tables, long Rows, int Views, int Routines, int Triggers, IReadOnlyList<string> Warnings);

/// <summary>Routine и Trigger съдържат точка и запетая. Setting са командите около тях.</summary>
internal enum SqlPart { Table, View, Setting, Routine, Trigger }

/// <summary>Получава готовите команди една по една, заедно с името на обекта, за който са.</summary>
internal delegate Task SqlSink(SqlPart part, string name, string statement);

internal sealed partial class MySqlBrowser
{
    /// <summary>Режимът, при който се създават таблиците и се записват редовете. Не е строг, за да се върне и стойност, която днес би била отказана.</summary>
    public const string TransferMode = "NO_AUTO_VALUE_ON_ZERO,NO_ENGINE_SUBSTITUTION,NO_DIR_IN_CREATE";

    // XAMPP приема команди до 1 MB, затова една команда е по-малка от това.
    private const int StatementBytes = 500_000;

    private sealed record KeyColumn(string Table, string Name, bool Whole);

    private sealed record CopiedField(string Name, string Type, string? Charset)
    {
        public bool IsNumber => Type is "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal" or "year";
        public bool IsText => Type is "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext" or "enum" or "set" or "json";
        public bool IsBytes => Type is "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" or "vector" or
            "geometry" or "point" or "linestring" or "polygon" or "multipoint" or "multilinestring" or "multipolygon" or
            "geometrycollection" or "geomcollection";

        /// <summary>Някои байтове в старите кодировки нямат знак в Unicode. Сървърът казва за коя стойност е така.</summary>
        public bool Checked => IsText && Type is not ("enum" or "set" or "json") && Charset is not (null or "utf8" or "utf8mb3" or "utf8mb4");

        public bool CanOrder => Type is "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal" or
            "char" or "varchar" or "binary" or "varbinary" or "date" or "datetime" or "timestamp";

        public string Sql
        {
            get
            {
                var name = Quote(Name);
                return Type switch
                {
                    // Като текст FLOAT идва закръглен до 6 цифри.
                    "float" => $"{name} + 0E0",
                    "double" => name,
                    "bit" => $"HEX({name})",
                    "vector" => $"CAST({name} AS BINARY)",
                    _ when IsBytes || IsText && !Checked => name,
                    _ when Checked => $"{name}, IF(CAST(CONVERT(CONVERT({name} USING utf8mb4) USING {Charset}) AS BINARY) = CAST({name} AS BINARY), '', HEX({name}))",
                    _ => $"CAST({name} AS CHAR)"
                };
            }
        }
    }

    public override string? NameProblem(string name) => name.Length is 0 or > 64 ? Tr("Избери база или напиши име до 64 знака.")
        : IsSystem(name) ? Tr("Това е системна база на сървъра. Избери друга.") : null;

    public override async Task<BackupPlan> PlanBackupAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenTransferAsync(schema, "NO_DIR_IN_CREATE", linked.Token);
        return await PlanBackupAsync(connection, schema, names, linked.Token);
    }

    private static async Task<BackupPlan> PlanBackupAsync(MySqlConnection connection, string schema, IReadOnlyList<string>? names, CancellationToken token,
        bool routinesToo = false)
    {
        var whole = names is null || routinesToo;
        Task<List<string?[]>> Read(string sql) => ReadAsync(connection, sql, token, WithNames(schema, names));
        var only = Only(names);

        List<BackupTable> tables = [];
        List<string> views = [], notes = [];
        var others = 0;
        foreach (var row in await Read($"""
            SELECT TABLE_NAME, TABLE_TYPE, ENGINE, TABLE_ROWS, DATA_LENGTH FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = @schema{only} ORDER BY TABLE_NAME
            """))
        {
            if (row[1] == "VIEW")
                views.Add(row[0]!);
            else if (row[1] is "BASE TABLE" or "SYSTEM VERSIONED")
            {
                tables.Add(new BackupTable(row[0]!, row[2] ?? "", Number(row[3]), Number(row[4])));
                if (row[1] != "BASE TABLE")
                    notes.Add(Tr($"От {row[0]} влизат само текущите редове, без историята на версиите."));
            }
            else
                others++;
        }
        if (names?.Except(tables.Select(item => item.Name).Concat(views)).ToArray() is { Length: > 0 } missing)
            throw new InvalidOperationException(Tr($"В „{schema}“ вече ги няма или не са обикновени таблици: {Some(missing)}."));
        // Обединяващите таблици се създават след тези, които обединяват.
        tables = tables.OrderBy(item => item.StructureOnly).ToList();

        var triggers = (await Read($"""
            SELECT TRIGGER_NAME FROM information_schema.TRIGGERS
            WHERE TRIGGER_SCHEMA = @schema{Only(names, "EVENT_OBJECT_TABLE")}
            ORDER BY EVENT_OBJECT_TABLE, ACTION_TIMING, EVENT_MANIPULATION, ACTION_ORDER, CREATED, TRIGGER_NAME
            """)).Select(row => row[0]!).ToArray();
        var routines = !whole ? [] : await Read("""
            SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @schema ORDER BY ROUTINE_NAME
            """);

        var direct = tables.Where(item => item is { Snapshot: false, StructureOnly: false }).ToArray();
        if (direct.Length > 0)
        {
            notes.Add((tables.Count > 1 ? Tr($"{direct.Length} от {tables.Count} таблици не са InnoDB. ") : Tr($"Таблицата е {direct[0].Engine}. ")) +
                Tr("Ако някой пише в тях, докато копието тече, част от редовете може да са отпреди промяната, а други отпосле. " +
                "За напълно съгласувано копие го направи, когато никой не пише."));
            var keys = await KeysAsync(connection, schema, names, token);
            var types = (await Read($"SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @schema{only} AND COLUMN_KEY = 'PRI'"))
                .ToLookup(row => row[0]!, row => new CopiedField(row[1]!, row[2]!, null));
            var blocking = direct.Where(item => item.Bytes > 5_000_000 && !CanPage(keys[item.Name], types[item.Name].ToArray()))
                .OrderByDescending(item => item.Bytes).ToArray();
            if (blocking.Length > 0)
                notes.Add(Tr($"Без подходящ първичен ключ записите чакат, докато се копира цялата таблица: {Some(blocking.Select(item => $"{item.Name} ({Size(item.Bytes)})"))}."));
        }
        var remote = tables.Where(item => item.RowsElsewhere).Select(item => item.Name).ToArray();
        if (remote.Length > 0)
            notes.Add(Tr($"Само структурата, защото данните им са другаде: {Some(remote)}."));
        if (others > 0 && names is null)
            notes.Add(Tr($"Не влизат {others} други обекта, например SEQUENCE."));
        if (whole)
        {
            var events = (await Read("SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA = @schema")).Select(row => row[0]!).ToArray();
            if (events.Length > 0)
                notes.Add(Tr($"Не влизат планираните събития, за да не тръгнат сами след връщане: {Some(events)}."));
        }
        // Без това право сървърът просто не показва тригерите.
        if (triggers.Length == 0 && tables.Count > 0 && (await Read("""
            SELECT 1 FROM information_schema.USER_PRIVILEGES WHERE PRIVILEGE_TYPE = 'TRIGGER'
            UNION ALL SELECT 1 FROM information_schema.SCHEMA_PRIVILEGES WHERE PRIVILEGE_TYPE = 'TRIGGER' AND @schema LIKE TABLE_SCHEMA
            """)).Count == 0)
            notes.Add(Tr("Потребителят на връзката може да няма право да вижда тригери. Ако има такива, те няма да влязат."));

        var collation = (await Read("SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @schema")).FirstOrDefault()?[0] ?? "";
        return new BackupPlan(schema, names, collation, connection.ServerVersion, tables, views,
            routines.Where(row => row[1] == "FUNCTION").Select(row => row[0]!).ToArray(),
            routines.Where(row => row[1] == "PROCEDURE").Select(row => row[0]!).ToArray(), triggers, notes);

        static long Number(string? text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    /// <summary>Записва избраните таблици или цялата база. Файлът се появява на мястото си чак когато е пълен.</summary>
    public override Task<BackupResult> BackupAsync(string schema, IReadOnlyList<string>? names, string path, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        await using var connection = await OpenTransferAsync(schema, "NO_DIR_IN_CREATE", token);
        var plan = await PlanBackupAsync(connection, schema, names, token);
        BackupResult? result = null;
        await WriteFileAsync(path, plan, names is null ? "" : Tr($", само {Some(names)}"), async sink =>
        {
            result = await CopyAsync(connection, plan, sink, progress, token);
            progress.Report(new(Tr("Довършване на файла…"), 1));
        });
        var saved = result!;
        return saved with { Warnings = [.. plan.Notes, .. saved.Warnings] };
    }, CancellationToken.None);

    /// <summary>
    /// Записва редовете по филтъра като INSERT. Наличната таблица не се изтрива, защото във файла може да е само част от нея.
    /// </summary>
    public Task<long> ExportSqlAsync(SqlTable table, SqlColumn[] columns, int? sort, bool descending, SqlFilterGroup? filters, string path,
        IProgress<long> progress, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        await using var connection = await OpenTransferAsync(table.Schema, "NO_DIR_IN_CREATE", token);
        var plan = await PlanBackupAsync(connection, table.Schema, [table.Name], token);
        var keys = await KeysAsync(connection, table.Schema, plan.Names, token);
        var item = plan.Tables.FirstOrDefault() ?? new BackupTable(table.Name, "", 0, 0);
        // Копието на MERGE и FEDERATED е без редове, но тук точно те са поискани.
        if (item.RowsElsewhere)
            item = item with { Engine = "" };
        var order = sort is { } index ? $" ORDER BY {Quote(columns[index].Name)}{(descending ? " DESC" : "")}" : "";
        long rows = 0;
        await WriteFileAsync(path, plan, $", {(filters is null ? "" : Tr("част от "))}{table.Name}", async sink =>
        {
            await ExecuteAsync(connection, "START TRANSACTION WITH CONSISTENT SNAPSHOT", token);
            rows = await CopyTableAsync(connection, table.Schema, item, keys[table.Name], async (part, name, sql) =>
            {
                if (sql.StartsWith("INSERT ", StringComparison.Ordinal))
                    await sink(part, name, sql);
                else if (sql.StartsWith("CREATE TABLE ", StringComparison.Ordinal))
                    await sink(part, name, "CREATE TABLE IF NOT EXISTS " + sql["CREATE TABLE ".Length..]);
            }, [], progress.Report, token, filters is null && sort is null ? null : command => Where(command, columns, filters) + order);
        });
        return rows;
    }, CancellationToken.None);

    private static Task WriteFileAsync(string path, BackupPlan plan, string what, Func<SqlSink, Task> write) =>
        CsvExport.WriteAsync(path, async writer =>
        {
            string OneLine(string text) => text.ReplaceLineEndings(" ");
            await writer.WriteAsync($"""
                {SqlFile.Header}
                -- База: {OneLine(plan.Schema + what)}
                -- Сървър: {OneLine(plan.Server)}
                -- Дата: {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}
                {SqlFile.CollationPrefix}{plan.Collation}

                SET NAMES utf8mb4;
                SET time_zone = '+00:00';
                SET foreign_key_checks = 0;
                SET unique_checks = 0;
                SET sql_mode = '{TransferMode}';


                """.ReplaceLineEndings("\n"));
            await write(async (part, _, statement) =>
            {
                if (part is not (SqlPart.Routine or SqlPart.Trigger))
                {
                    await writer.WriteAsync(statement);
                    await writer.WriteAsync(";\n");
                    return;
                }
                var delimiter = "$$";
                while (statement.Contains(delimiter))
                    delimiter += "$";
                await writer.WriteAsync($"DELIMITER {delimiter}\n{statement}\n{delimiter}\nDELIMITER ;\n");
            });
            await writer.WriteAsync($"\nSET foreign_key_checks = 1;\nSET unique_checks = 1;\n{SqlFile.Footer}\n");
        }, bom: false, newLine: "\n");

    /// <summary>Чете обектите и подава командите, които ги създават наново. Получателят може да е файл или друга връзка.</summary>
    private static async Task<BackupResult> CopyAsync(MySqlConnection connection, BackupPlan plan, SqlSink sink,
        IProgress<TransferProgress> progress, CancellationToken token, Action<string>? tableDone = null)
    {
        List<string> warnings = [];
        Task Execute(string sql) => ExecuteAsync(connection, sql, token);

        await Execute("SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ");
        await Execute("START TRANSACTION WITH CONSISTENT SNAPSHOT");
        await Execute("SAVEPOINT handy_copy");
        var keys = await KeysAsync(connection, plan.Schema, plan.Names, token);
        long rows = 0, doneBytes = 0;
        var totalBytes = Math.Max(1, plan.Bytes);
        for (var index = 0; index < plan.Tables.Count; index++)
        {
            var table = plan.Tables[index];
            var label = plan.Tables.Count == 1 ? table.Name : Tr($"{index + 1} от {plan.Tables.Count} · {table.Name}");
            progress.Report(new(label, (double)doneBytes / totalBytes));
            try
            {
                rows += await CopyTableAsync(connection, plan.Schema, table, keys[table.Name], sink, warnings, count => progress.Report(new(
                    Tr($"{label} · {count:N0} реда"), (doneBytes + table.Bytes * Math.Min(1, (double)count / Math.Max(1, table.Rows))) / totalBytes)), token);
            }
            catch (MySqlException error) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"{table.Name}: {error.Message}", error);
            }
            // Освобождава таблицата, за да не чака чужд ALTER до края на копието.
            await Execute("ROLLBACK TO SAVEPOINT handy_copy");
            doneBytes += table.Bytes;
            tableDone?.Invoke(table.Name);
        }

        progress.Report(new(Tr("Изгледи, процедури и тригери…"), 1));
        var routines = 0;
        foreach (var (kind, name) in plan.Functions.Select(name => ("FUNCTION", name)).Concat(plan.Procedures.Select(name => ("PROCEDURE", name))))
        {
            var row = (await ReadAsync(connection, $"SHOW CREATE {kind} {Quote(name)}", token)).FirstOrDefault();
            if (row?[2] is not { } sql)
            {
                warnings.Add(Tr($"{name} не влезе: потребителят няма право да чете текста на процедурата или функцията."));
                continue;
            }
            await Body(kind, name, sql, row[1], row[4]);
            routines++;
        }

        var views = await ReadViewsAsync(connection, plan.Views, warnings, token);
        foreach (var (name, sql) in views)
        {
            await sink(SqlPart.View, name, $"DROP VIEW IF EXISTS {Quote(name)}");
            await sink(SqlPart.View, name, sql);
        }

        foreach (var name in plan.Triggers)
        {
            var row = (await ReadAsync(connection, $"SHOW CREATE TRIGGER {Quote(name)}", token))[0];
            // Сървърът пази името на базата, ако е било написано. Без него тригерът може да се върне и в друга база.
            var sql = TriggerHead().Replace(row[2]!, "TRIGGER ${name} ${when} ON ${table}", 1);
            await Body("TRIGGER", name, sql, row[1], row[4]);
        }
        await Execute("ROLLBACK");
        return new BackupResult(plan.Tables.Count, rows, views.Count, routines, plan.Triggers.Count, warnings);

        async Task Body(string kind, string name, string sql, string? mode, string? collation)
        {
            await sink(SqlPart.Setting, name, $"DROP {kind} IF EXISTS {Quote(name)}");
            await sink(SqlPart.Setting, name, $"SET sql_mode = '{mode}'");
            if (!string.IsNullOrEmpty(collation))
                await sink(SqlPart.Setting, name, $"SET collation_connection = '{collation}'");
            await sink(kind == "TRIGGER" ? SqlPart.Trigger : SqlPart.Routine, name, sql);
            await sink(SqlPart.Setting, name, $"SET sql_mode = '{TransferMode}'");
            await sink(SqlPart.Setting, name, "SET NAMES utf8mb4");
        }
    }

    /// <param name="rows">Условие и подредба на редовете. Без него се копират всички.</param>
    private static async Task<long> CopyTableAsync(MySqlConnection connection, string schema, BackupTable table,
        IEnumerable<KeyColumn> primary, SqlSink sink, List<string> warnings, Action<long> report, CancellationToken token,
        Func<MySqlCommand, string>? rows = null)
    {
        var name = Quote(table.Name);
        // Държи структурата същата, докато редовете се прочетат.
        await ExecuteAsync(connection, $"SELECT 1 FROM {name} LIMIT 0", token);
        var create = (await ReadAsync(connection, $"SHOW CREATE TABLE {name}", token))[0][1]!;
        if (create.Contains('\uFFFD'))
            warnings.Add(Tr($"{table.Name}: двоична стойност по подразбиране или коментар не се чете точно. Провери структурата след връщане."));
        await Send($"DROP TABLE IF EXISTS {name}");
        await Send(create);
        if (table.StructureOnly)
            return 0;

        var fields = (await ReadAsync(connection, """
            SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_SET_NAME, EXTRA FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION
            """, token, ("@schema", schema), ("@table", table.Name)))
            .Where(row => row[3] is not { } extra || !extra.Contains("VIRTUAL", StringComparison.OrdinalIgnoreCase) &&
                !extra.Contains("STORED", StringComparison.OrdinalIgnoreCase) && !extra.Contains("PERSISTENT", StringComparison.OrdinalIgnoreCase))
            .Select(row => new CopiedField(row[0]!, row[1]!.ToLowerInvariant(), row[2])).ToArray();
        if (fields.Length == 0)
            return 0;

        var keyColumns = primary.ToArray();
        // SELECT от MyISAM спира записите, докато не свърши. На порции всяко спиране е за малко.
        var paged = rows is null && !table.Snapshot && CanPage(keyColumns, fields);
        var keys = paged ? keyColumns.Select(key => Array.FindIndex(fields, field => field.Name == key.Name)).ToArray() : [];
        var limit = Math.Clamp(4_000_000 / Math.Max(1, table.Bytes / Math.Max(1, table.Rows)), 200, 20_000);
        var select = $"SELECT {string.Join(", ", fields.Select(field => field.Sql))} FROM {name}";
        var order = string.Join(", ", keys.Select(key => Quote(fields[key].Name)));
        var insert = $"INSERT INTO {name} ({string.Join(", ", fields.Select(field => Quote(field.Name)))}) VALUES\n";
        var deferKeys = table.Engine is "MyISAM" or "Aria";
        if (deferKeys)
            await Send($"ALTER TABLE {name} DISABLE KEYS");

        var statement = new StringBuilder(insert);
        long count = 0, bytes = 0, unchecked_ = 0;
        var last = new string[keys.Length];
        var clock = Stopwatch.StartNew();
        while (true)
        {
            long read = 0;
            await using (var command = connection.CreateCommand())
            {
                command.CommandTimeout = 0;
                command.CommandText = !paged ? select + rows?.Invoke(command)
                    : $"{select} FORCE INDEX (PRIMARY){(count == 0 ? "" : After())} ORDER BY {order} LIMIT {limit}";
                await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
                while (await reader.ReadAsync(token))
                {
                    var start = statement.Length;
                    statement.Append(bytes == 0 ? "(" : ",\n(");
                    for (int index = 0, at = 0; index < fields.Length; index++, at++)
                    {
                        if (index > 0)
                            statement.Append(',');
                        var from = statement.Length;
                        bytes += Append(reader, fields[index], ref at);
                        var key = Array.IndexOf(keys, index);
                        if (key >= 0)
                            last[key] = statement.ToString(from, statement.Length - from);
                    }
                    statement.Append(')');
                    bytes += statement.Length - start;
                    count++;
                    read++;
                    if (bytes >= StatementBytes)
                        await Flush();
                    if (clock.ElapsedMilliseconds > 200)
                    {
                        report(count);
                        clock.Restart();
                    }
                }
            }
            if (!paged || read < limit)
                break;
        }
        if (bytes > 0)
            await Flush();
        if (deferKeys)
            await Send($"ALTER TABLE {name} ENABLE KEYS");
        if (unchecked_ > 0)
            warnings.Add(Tr($"{table.Name}: {unchecked_} много големи текста не са проверени за знаци извън кодировката им."));
        return count;

        Task Send(string sql) => sink(SqlPart.Table, table.Name, sql);

        async Task Flush()
        {
            await Send(statement.ToString());
            statement.Clear().Append(insert);
            bytes = 0;
        }

        string After()
        {
            var steps = keys.Select((_, step) => "(" + string.Join(" AND ", Enumerable.Range(0, step + 1)
                .Select(i => $"{Quote(fields[keys[i]].Name)} {(i == step ? ">" : "=")} {last[i]}")) + ")");
            return $" WHERE {Quote(fields[keys[0]].Name)} >= {last[0]} AND ({string.Join(" OR ", steps)})";
        }

        // Връща с колко байтове UTF-8 стойността е по-дълга от броя на знаците си.
        long Append(MySqlDataReader reader, CopiedField field, ref int at)
        {
            var index = at;
            if (field.Checked)
                at++;
            if (reader.IsDBNull(index))
            {
                statement.Append("NULL");
                return 0;
            }
            if (field.IsBytes)
            {
                var value = (byte[])reader.GetValue(index);
                statement.Append(value.Length == 0 ? "''" : "0x").Append(Convert.ToHexString(value));
                return 0;
            }
            if (field.Type is "float" or "double")
            {
                statement.Append(reader.GetDouble(index).ToString("R", CultureInfo.InvariantCulture));
                return 0;
            }
            var text = reader.GetString(index);
            if (field.IsNumber || field.Type == "bit")
            {
                statement.Append(field.IsNumber ? "" : text.Length % 2 == 0 ? "0x" : "0x0").Append(text);
                return 0;
            }
            if (field.Checked)
            {
                if (reader.IsDBNull(index + 1))
                    unchecked_++;
                else if (reader.GetString(index + 1) is { Length: > 0 } hex)
                {
                    statement.Append('_').Append(field.Charset).Append(" 0x").Append(hex);
                    return 0;
                }
            }
            AppendLiteral(statement, text);
            return Encoding.UTF8.GetByteCount(text) - text.Length;
        }
    }

    private static void AppendLiteral(StringBuilder target, string text)
    {
        target.Append('\'');
        var rest = text.AsSpan();
        while (rest.IndexOfAny("\\'\0\n\r\u001a") is var at and >= 0)
        {
            target.Append(rest[..at]).Append('\\').Append(rest[at] switch
            {
                '\0' => '0', '\n' => 'n', '\r' => 'r', '\u001a' => 'Z', var c => c
            });
            rest = rest[(at + 1)..];
        }
        target.Append(rest).Append('\'');
    }

    /// <summary>Изгледите в ред, в който всеки е след онези, които използва. Повредените се пропускат.</summary>
    private static async Task<List<(string Name, string Sql)>> ReadViewsAsync(MySqlConnection connection, IReadOnlyList<string> names,
        List<string> warnings, CancellationToken token)
    {
        List<(string Name, string Sql)> waiting = [], ordered = [];
        foreach (var name in names)
        {
            try
            {
                await ExecuteAsync(connection, $"SELECT 1 FROM {Quote(name)} LIMIT 0", token);
                waiting.Add((name, (await ReadAsync(connection, $"SHOW CREATE VIEW {Quote(name)}", token))[0][1]!));
            }
            catch (MySqlException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
            {
                warnings.Add(Tr($"Изгледът {name} не влезе: {error.Message}"));
            }
        }
        while (waiting.Count > 0)
        {
            var next = waiting.FindIndex(view => !waiting.Any(other => other.Name != view.Name &&
                view.Sql.Contains(Quote(other.Name), StringComparison.OrdinalIgnoreCase)));
            next = Math.Max(0, next);
            ordered.Add(waiting[next]);
            waiting.RemoveAt(next);
        }
        return ordered;
    }

    /// <summary>Ограничава заявка към information_schema до избраните таблици. Имената се подават от WithNames.</summary>
    // От имена, които се различават само по регистъра, MariaDB връща едно, ако не се сравняват буквално.
    private static string Only(IReadOnlyList<string>? names, string column = "TABLE_NAME") => names is null ? "" : names.Count == 0 ? " AND 1 = 0"
        : $" AND {(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() < names.Count ? "BINARY " : "")}{column} IN ({string.Join(", ", names.Select((_, index) => $"@name{index}"))})";

    private static (string Name, string? Value)[] WithNames(string schema, IReadOnlyList<string>? names) =>
        [("@schema", schema), .. (names ?? []).Select((name, index) => ($"@name{index}", (string?)name))];

    private static bool CanPage(IEnumerable<KeyColumn> keys, CopiedField[] fields)
    {
        var all = keys.ToArray();
        return all.Length > 0 && all.All(key => key.Whole && fields.Any(field => field.Name == key.Name && field.CanOrder));
    }

    private static async Task<ILookup<string, KeyColumn>> KeysAsync(MySqlConnection connection, string schema, IReadOnlyList<string>? names, CancellationToken token) =>
        (await ReadAsync(connection, $"""
            SELECT TABLE_NAME, COLUMN_NAME, SUB_PART FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = @schema{Only(names)} AND INDEX_NAME = 'PRIMARY'
            ORDER BY TABLE_NAME, SEQ_IN_INDEX
            """, token, WithNames(schema, names)))
        .Select(row => new KeyColumn(row[0]!, row[1]!, row[2] is null)).ToLookup(key => key.Table);

    /// <summary>Отделна връзка за дълга работа, без ограничение на времето.</summary>
    private async Task<MySqlConnection> OpenTransferAsync(string? schema, string mode, CancellationToken token)
    {
        var connection = Connect(new MySqlConnectionStringBuilder(connectionString)
        {
            Database = schema ?? "", Pooling = false, AllowLoadLocalInfile = false, AllowUserVariables = true, DefaultCommandTimeout = 0
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(token);
            // Коментарите /*M! и /*! се изпълняват само от сървър, който познава настройката.
            await ExecuteAsync(connection, $"SET SESSION sql_mode = '{mode}', time_zone = '+00:00', sql_quote_show_create = 1, " +
                "net_write_timeout = 600, net_read_timeout = 600, lock_wait_timeout = 30 /*M!100101 , max_statement_time = 0 */", token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
    }

    private static async Task<List<string?[]>> ReadAsync(MySqlConnection connection, string sql, CancellationToken token,
        params (string Name, string? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        List<string?[]> rows = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        while (await reader.ReadAsync(token))
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? null
                : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)).ToArray());
        return rows;
    }

    /// <summary>Първите няколко имена и колко още има.</summary>
    public static string Some(IEnumerable<string> names, int limit = 5)
    {
        var all = names.ToArray();
        return string.Join(", ", all.Take(limit)) + (all.Length > limit ? Tr($" и още {all.Length - limit}") : "");
    }

    [GeneratedRegex(@"\bTRIGGER\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:(?:`(?:[^`]|``)+`|[\w$]+)\s*\.\s*)?(?<name>`(?:[^`]|``)+`|[\w$]+)\s+(?<when>(?:BEFORE|AFTER)\s+\w+)\s+ON\s+(?:(?:`(?:[^`]|``)+`|[\w$]+)\s*\.\s*)?(?<table>`(?:[^`]|``)+`|[\w$]+)", RegexOptions.IgnoreCase)]
    private static partial Regex TriggerHead();
}
