using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace HandyDb;

/// <summary>Таблица за пренасяне. Hidden е името на скрития номер на реда. Shadows са таблиците, в които виртуалната пази данните си.</summary>
internal sealed record SqliteSource(string Name, string Sql, bool Virtual, IReadOnlyList<string> Columns, string? Hidden, long? Counter, long Rows,
    IReadOnlyList<SqliteSource> Shadows);

/// <summary>Индекс, изглед или тригер. Table е таблицата, към която е.</summary>
internal sealed record SqliteObject(string Type, string Name, string Table, string Sql);

internal sealed record SqliteContent(IReadOnlyList<SqliteSource> Tables, IReadOnlyList<SqliteObject> Objects, IReadOnlyList<(string From, string To)> Links,
    IReadOnlyList<string> Notes)
{
    public IEnumerable<SqliteObject> Of(string type) => Objects.Where(item => item.Type == type);
}

// Копие в .sql, връщане и копиране между файлове. В получателя всичко е една транзакция.
internal partial class SqliteBrowser
{
    // Името, под което се закача файлът, от който се копира.
    private const string From = "handy_from";
    private const int StatementLength = 500_000;

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    // При INTEGER PRIMARY KEY DESC SQLite създава отделен индекс. Колоната не е друго име на rowid.
    private static async Task<bool> HasPrimaryIndexAsync(SqliteConnection connection, string schema, string table, CancellationToken token) =>
        (await ReadAsync(connection, "SELECT 1 FROM pragma_index_list(@name, @schema) WHERE origin = 'pk'", _ => 1, token, ("@name", table), ("@schema", schema))).Count != 0;

    public override string? NameProblem(string name) => name == Main ? null : Tr("Във файл на SQLite има само една база и тя се казва main.");

    /// <param name="names">Null е целият файл.</param>
    private static async Task<SqliteContent> ContentAsync(SqliteConnection connection, IReadOnlyList<string>? names, bool count, CancellationToken token, string schema = Main)
    {
        var all = await ReadAsync(connection, $"SELECT type, name, tbl_name, sql FROM {schema}.sqlite_schema WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY rowid",
            reader => new SqliteObject(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)), token);
        var kinds = (await ReadAsync(connection, "SELECT name, type, wr FROM pragma_table_list WHERE schema = @schema",
            reader => (Name: reader.GetString(0), Type: reader.GetString(1), WithoutRowId: reader.GetBoolean(2)), token, ("@schema", schema))).ToDictionary(item => item.Name, Names);
        bool Chosen(string name) => names?.Contains(name, Names) != false;
        if (names?.FirstOrDefault(name => !kinds.ContainsKey(name)) is { } missing)
            throw new InvalidOperationException(Tr($"„{missing}“ вече я няма във файла."));

        var virtuals = kinds.Values.Where(item => item.Type == "virtual").Select(item => item.Name).ToArray();
        var counters = all.Any(item => item.Type == "table") && await ScalarAsync(connection, $"SELECT count(*) FROM {schema}.sqlite_schema WHERE name = 'sqlite_sequence'", token) > 0
            ? (await ReadAsync(connection, $"SELECT name, seq FROM {schema}.sqlite_sequence WHERE typeof(seq) = 'integer'", reader => (Name: reader.GetString(0), Next: reader.GetInt64(1)), token))
                .GroupBy(item => item.Name, Names).ToDictionary(group => group.Key, group => group.First().Next, Names) : [];
        List<string> notes = [];

        async Task<SqliteSource> SourceAsync(SqliteObject table)
        {
            var kind = kinds[table.Name];
            var columns = kind.Type == "virtual" ? [] : await ReadAsync(connection, "SELECT name, hidden, pk, type FROM pragma_table_xinfo(@name, @schema) ORDER BY cid",
                reader => (Name: reader.GetString(0), Hidden: reader.GetInt64(1), Key: reader.GetInt64(2), Type: reader.GetString(3)), token, ("@name", table.Name), ("@schema", schema));
            var alias = !kind.WithoutRowId && columns.Where(column => column.Key > 0).ToArray() is [var key] && Names.Equals(key.Type, "INTEGER")
                && !await HasPrimaryIndexAsync(connection, schema, table.Name, token);
            var hidden = kind.Type == "virtual" || kind.WithoutRowId || alias ? null
                : new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(name => !columns.Any(column => Names.Equals(column.Name, name)));
            List<SqliteSource> shadows = [];
            if (kind.Type == "virtual")
                // Таблиците на rtree и подобните се разпознават по дългото от двете имена, ако едното е начало на другото.
                foreach (var shadow in all.Where(item => item.Type == "table" && kinds[item.Name].Type == "shadow" &&
                    virtuals.Where(name => item.Name.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase)).MaxBy(name => name.Length) == table.Name))
                    shadows.Add(await SourceAsync(shadow));
            return new SqliteSource(table.Name, table.Sql, kind.Type == "virtual", columns.Where(column => column.Hidden == 0).Select(column => column.Name).ToArray(), hidden,
                counters.TryGetValue(table.Name, out var next) ? next : null,
                count && kind.Type != "virtual" ? await ScalarAsync(connection, $"SELECT count(*) FROM {schema}.{Quote(table.Name)}", token) : 0, shadows);
        }

        List<SqliteSource> tables = [];
        foreach (var table in all.Where(item => item.Type == "table" && kinds[item.Name].Type != "shadow" && Chosen(item.Name)))
        {
            if (kinds[table.Name].Type == "virtual")
                try
                {
                    await ReadAsync(connection, $"EXPLAIN SELECT * FROM {schema}.{Quote(table.Name)}", _ => 0, token);
                }
                catch (SqliteException error) when (error.SqliteErrorCode == raw.SQLITE_ERROR)
                {
                    notes.Add(Tr($"{table.Name} не влиза: ползва разширение на SQLite, което Handy DB няма ({Explain(error).TrimEnd('.')})."));
                    continue;
                }
            tables.Add(await SourceAsync(table));
        }
        var links = await ReadAsync(connection, $"SELECT DISTINCT m.name, f.\"table\" FROM {schema}.sqlite_schema m JOIN pragma_foreign_key_list(m.name, @schema) f WHERE m.type = 'table'",
            reader => (reader.GetString(0), reader.GetString(1)), token, ("@schema", schema));
        return new SqliteContent(tables, all.Where(item => item.Type == "view" ? Chosen(item.Name)
            : item.Type != "table" && Chosen(item.Table) && (tables.Any(table => Names.Equals(table.Name, item.Table)) || kinds[item.Table].Type == "view")).ToArray(),
            links.Where(link => Chosen(link.Item1)).ToArray(), notes);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql, CancellationToken token) =>
        (await ReadAsync(connection, sql, reader => reader.GetInt64(0), token)).Single();

    private static async Task RunAsync(SqliteConnection connection, string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
    }

    private bool IsSmall => AccessCache.InMemory(path) || new FileInfo(path).Length <= CountLimit;

    private static BackupPlan Plan(SqliteContent content, IReadOnlyList<string>? names, SqliteConnection connection) => new(Main,
        names is null ? null : [.. content.Tables.Select(table => table.Name), .. content.Of("view").Select(view => view.Name)], "", connection.ServerVersion,
        content.Tables.Select(table => new BackupTable(table.Name, "SQLite", table.Rows, 0)).ToArray(), content.Of("view").Select(view => view.Name).ToArray(), [], [],
        content.Of("trigger").Select(trigger => trigger.Name).ToArray(), content.Notes);

    public override Task<BackupPlan> PlanBackupAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken) =>
        UseAsync(async (connection, token) => Plan(await ContentAsync(connection, names, false, token), names, connection), cancellationToken);

    /// <summary>Записва таблиците или целия файл към един момент. Копието се появява на мястото си чак когато е пълно.</summary>
    public override Task<BackupResult> BackupAsync(string schema, IReadOnlyList<string>? names, string path, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        CheckOutputPath(path);
        return UseAsync(async (connection, token) =>
        {
            // Без deferred SQLite би заключил файла за запис, а той е отворен само за четене.
            await using var transaction = connection.BeginTransaction(deferred: true);
            var content = await ContentAsync(connection, names, IsSmall, token);
            var clock = Stopwatch.StartNew();
            var total = Math.Max(1, content.Tables.Sum(table => table.Rows));
            long rows = 0;
            await CsvExport.WriteAsync(path, async writer =>
            {
                static string OneLine(string text) => text.ReplaceLineEndings(" ");
                // Коментар в края на командата би скрил точката и запетаята.
                static string End(string sql) => sql[(sql.LastIndexOf('\n') + 1)..].Contains("--") ? sql + "\n;\n" : sql + ";\n";
                await writer.WriteAsync($"{SqliteFile.Header}\n-- База: {OneLine(Title(Main) + (names is null ? "" : $", само {MySqlBrowser.Some(names)}"))}\n" +
                    $"-- SQLite: {connection.ServerVersion}\n-- Дата: {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}\n\nPRAGMA foreign_keys = OFF;\nBEGIN TRANSACTION;\n");
                if (names is null)
                    foreach (var pragma in new[] { "user_version", "application_id" })
                        if (await ScalarAsync(connection, $"PRAGMA {pragma}", token) is var value and not 0)
                            await writer.WriteAsync($"PRAGMA {pragma} = {value};\n");
                foreach (var table in content.Tables)
                {
                    await writer.WriteAsync($"\nDROP TABLE IF EXISTS {Quote(table.Name)};\n{End(table.Sql)}");
                    foreach (var part in table.Virtual ? table.Shadows : [table])
                    {
                        // SQLite създава служебните таблици заедно с виртуалната, но понякога не всички.
                        if (table.Virtual)
                            await writer.WriteAsync(End("CREATE TABLE IF NOT EXISTS " + part.Sql["CREATE TABLE ".Length..]) + $"DELETE FROM {Quote(part.Name)};\n");
                        rows += await WriteRowsAsync(connection, part, writer, found =>
                        {
                            if (clock.ElapsedMilliseconds <= 200)
                                return;
                            progress.Report(new(Tr($"{table.Name} · {found:N0} реда"), Math.Min(1, (double)(rows + found) / total)));
                            clock.Restart();
                        }, token) is var written && !table.Virtual ? written : 0;
                    }
                    if (table.Counter is { } next)
                        await writer.WriteAsync($"INSERT INTO sqlite_sequence (name, seq) VALUES ({Literal(table.Name)}, {next});\n");
                }
                await writer.WriteAsync("\n");
                foreach (var type in new[] { "index", "view", "trigger" })
                    foreach (var item in content.Of(type))
                        await writer.WriteAsync((type == "view" ? $"DROP VIEW IF EXISTS {Quote(item.Name)};\n" : "") + End(item.Sql));
                await writer.WriteAsync($"\nCOMMIT;\n{SqlFile.Footer}\n");
                progress.Report(new(Tr("Довършване на файла…"), 1));
            }, bom: false, newLine: "\n");
            return new BackupResult(content.Tables.Count, rows, content.Of("view").Count(), 0, content.Of("trigger").Count(), content.Notes);
        }, cancellationToken, unchanged: Tr("Копието не е направено."));
    }

    private static async Task<long> WriteRowsAsync(SqliteConnection connection, SqliteSource table, TextWriter writer, Action<long> report, CancellationToken token)
    {
        var names = table.Columns.Select(Quote).ToList();
        // Скритите номера се записват само ако са с дупки. Иначе при връщане стават същите от само себе си.
        if (table.Hidden is { } hidden && await ScalarAsync(connection, $"SELECT count(*) <> ifnull(max({hidden}), 0) OR ifnull(min({hidden}), 1) <> 1 FROM main.{Quote(table.Name)}", token) > 0)
            names.Insert(0, hidden);
        var columns = string.Join(", ", names);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {columns} FROM main.{Quote(table.Name)}{(table.Hidden is null ? "" : $" ORDER BY {table.Hidden}")}";
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        var statement = reader.Handle!;
        long rows = 0;
        var length = 0;
        var line = new StringBuilder();
        while (await reader.ReadAsync(token))
        {
            line.Clear().Append(length == 0 ? $"INSERT INTO {Quote(table.Name)} ({columns}) VALUES\n(" : ",\n(");
            for (var i = 0; i < names.Count; i++)
                line.Append(i == 0 ? "" : ", ").Append(Value(reader, statement, i));
            line.Append(')');
            await writer.WriteAsync(line, token);
            length += line.Length;
            if (length > StatementLength)
            {
                await writer.WriteAsync(";\n");
                length = 0;
            }
            report(++rows);
        }
        if (length > 0)
            await writer.WriteAsync(";\n");
        return rows;
    }

    /// <summary>Стойността като SQL, така че да се върне със същия вид и до последния знак.</summary>
    private static string Value(SqliteDataReader reader, sqlite3_stmt statement, int index)
    {
        switch (raw.sqlite3_column_type(statement, index))
        {
            case raw.SQLITE_NULL:
                return "NULL";
            case raw.SQLITE_INTEGER:
                return reader.GetInt64(index).ToString(CultureInfo.InvariantCulture);
            case raw.SQLITE_FLOAT:
                var number = reader.GetDouble(index);
                return double.IsInfinity(number) ? number > 0 ? "9e999" : "-9e999" : RealText(number);
            case raw.SQLITE_BLOB:
                return $"X'{Convert.ToHexString(raw.sqlite3_column_blob(statement, index))}'";
            default:
                var text = reader.GetString(index);
                var bytes = raw.sqlite3_column_blob(statement, index);
                // Знак NUL и развален UTF-8 не могат да стоят в .sql файл.
                return Encoding.UTF8.GetByteCount(text) == bytes.Length && text.IndexOfAny(['\0', '\uFFFD']) < 0 ? Literal(text) : $"CAST(X'{Convert.ToHexString(bytes)}' AS TEXT)";
        }
    }

    private static string Literal(string text) => "'" + text.Replace("'", "''") + "'";

    public override SqlFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token) => SqliteFile.Scan(path, progress, token);

    /// <summary>Сравнява файла с наличното в базата, без да променя нищо.</summary>
    public override Task<RestorePlan> PlanRestoreAsync(SqlFile file, string schema, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync((connection, token) => PlanRestoreAsync(connection, (SqliteFile)file, token), cancellationToken);
    }

    private async Task<RestorePlan> PlanRestoreAsync(SqliteConnection connection, SqliteFile file, CancellationToken token)
    {
        var there = await ExistingAsync(connection, token);
        var virtuals = file.Virtual.ToArray();
        var dropped = file.Objects.Where(item => item.Kind == "TABLE" && item.DroppedFirst.Count > 0).Select(item => item.Name).ToHashSet(Names);
        HashSet<string> shadows = file.Cleared.Count == 0 ? [] :
            (await ReadAsync(connection, "SELECT name FROM pragma_table_list WHERE schema = 'main' AND type = 'shadow'", reader => reader.GetString(0), token)).ToHashSet(Names);
        List<string> replaced = [], added = [], created = [], problems = [];
        foreach (var item in file.Objects)
        {
            var other = there.FirstOrDefault(found => Names.Equals(found.Name, item.Name));
            // Служебните таблици следват виртуалната си. Съвпадение само по име не е достатъчно, за да изпразним заварена таблица.
            if (item.Kind == "TABLE" && item.Tolerant && !dropped.Contains(item.Name))
            {
                if (virtuals.Any(name => item.Name.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase)
                    && (other is null || shadows.Contains(item.Name) && dropped.Contains(name))))
                    continue;
                if (other is not null && file.Cleared.Contains(item.Name))
                {
                    problems.Add(Tr($"{item.Name} вече съществува, а в .sql файла няма команда, която да я замени. Създай празен файл от „Нова връзка“ и го върни в него."));
                    continue;
                }
            }
            var kind = other?.Type.ToUpperInvariant();
            var label = (other?.Type ?? item.Created) is "view" or "VIEW" ? Tr($"{item.Name} (изглед)") : item.Name;
            if (item.Kind != "TABLE")
            {
                if (item.Created is not null && other is not null && !item.Tolerant && !item.DroppedFirst.Contains(kind!) && !dropped.Contains(other.Table))
                    problems.Add(Tr($"{(item.Kind == "INDEX" ? Tr("Индексът") : Tr("Тригерът"))} {item.Name} вече съществува към {other.Table}. Избери друг файл за връщането."));
            }
            else if (other is null)
            {
                if (item.Created is not null)
                    created.Add(label);
                else if (item.DroppedFirst.Count == 0)
                    problems.Add(Tr($"Файлът променя {item.Name}, но такава таблица няма нито в него, нито в базата."));
            }
            else if (item.DroppedFirst.Contains(kind!))
                replaced.Add(label);
            else if (item.DroppedFirst.Count > 0 || kind is "INDEX" or "TRIGGER")
                problems.Add(Tr($"{item.Name} е от друг вид в базата."));
            else if (item.Tolerant || item.Created is null)
            {
                if (item.HasRows)
                    added.Add(label);
            }
            else
                problems.Add(Tr($"{label} вече съществува, а в .sql файла няма команда, която да я замени. Създай празен файл от „Нова връзка“ и го върни в него."));
        }
        var own = file.Objects.Where(item => item.Kind == "TRIGGER" && item.Created is not null).Select(item => item.Name).ToHashSet(Names);
        var lost = there.Where(item => item.Type == "trigger" && dropped.Contains(item.Table) && !own.Contains(item.Name)).Select(item => Tr($"тригер {item.Name} ({item.Table})")).ToArray();
        return new RestorePlan(Main, false, replaced, added, created, lost, file.Objects.Where(item => item.Kind == "TABLE").Select(item => item.Name).ToHashSet(Names),
            problems.Count == 0 ? null : MySqlBrowser.Some(problems, 3));
    }

    private static Task<List<SqliteObject>> ExistingAsync(SqliteConnection connection, CancellationToken token) => ReadAsync(connection,
        "SELECT type, name, tbl_name FROM main.sqlite_schema", reader => new SqliteObject(reader.GetString(0), reader.GetString(1), reader.GetString(2), ""), token);

    /// <summary>Изпълнява прегледания файл. Или минава целият, или базата остава каквато е била.</summary>
    public override Task<RestoreResult> RestoreAsync(SqlFile file, RestorePlan plan, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        if (plan.Problem is not null)
            throw new InvalidOperationException(plan.Problem);
        var unchanged = Tr("Нищо в базата не е променено.");
        return ChangeAsync(null, unchanged, async (connection, token) =>
        {
            var current = await PlanRestoreAsync(connection, (SqliteFile)file, token);
            if (!file.IsSame() || current.Problem is not null || !current.Replaced.SequenceEqual(plan.Replaced) || !current.Added.SequenceEqual(plan.Added) ||
                !current.Created.SequenceEqual(plan.Created) || !current.Lost.SequenceEqual(plan.Lost))
                throw new InvalidOperationException(Tr("Файлът или базата са променени след прегледа. Нищо не е изпълнено. Избери файла отново."));
            var there = (await ExistingAsync(connection, token)).Select(item => item.Name).ToHashSet(Names);
            var empty = there.Count == 0;
            var before = await OrphansAsync(connection, token);
            var clock = Stopwatch.StartNew();
            using var reader = new SqliteFileReader(file.Path);
            var (done, last) = (0, "");
            while (reader.Next() is { } statement)
            {
                token.ThrowIfCancellationRequested();
                var command = SqliteFile.Read(statement);
                if (command.Action == FileAction.Skip || command.Version && !empty)
                    continue;
                last = command.Name.Length > 0 ? command.Name : last;
                try
                {
                    if (command.Action == FileAction.Path)
                        await RunAsync(connection, "DELETE FROM sqlite_sequence WHERE name = @name", token, ("@name", command.Name));
                    await RunAsync(connection, statement.Text, token);
                }
                catch (SqliteException error) when (!token.IsCancellationRequested)
                {
                    throw new InvalidOperationException(Tr($"Връщането спря. Грешка на ред {statement.Line} от файла{(last.Length > 0 ? Tr($", при {last}") : "")}: {Explain(error)} {unchanged}"), error);
                }
                done++;
                if (clock.ElapsedMilliseconds <= 100)
                    continue;
                progress.Report(new(last, reader.Fraction));
                clock.Restart();
            }
            var tables = file.Objects.Where(item => item.Kind == "TABLE").ToArray();
            return new RestoreResult(done, await NewOrphansAsync(connection, before, tables.Where(item => item.DroppedFirst.Count > 0).Select(item => item.Name).ToHashSet(Names),
                tables.Where(item => item.DroppedFirst.Count > 0 || !there.Contains(item.Name)).Select(item => item.Name).ToHashSet(Names), plan.AcceptedBroken, token));
        }, cancellationToken);
    }

    /// <summary>Ред без съответствие по външен ключ. Row е номерът му, а в таблица без номера ключът и стойностите на връзката. Link е -1, когато самият ключ не може да се провери.</summary>
    private readonly record struct Orphan(string Table, string? Row, string Parent, long Link);

    /// <summary>Пълна проверка на външните ключове в целия файл.</summary>
    private static async Task<Dictionary<Orphan, long>> OrphansAsync(SqliteConnection connection, CancellationToken token)
    {
        Dictionary<Orphan, long> orphans = [];
        foreach (var name in await ReadAsync(connection, "SELECT DISTINCT m.name FROM main.sqlite_schema m JOIN pragma_foreign_key_list(m.name) f WHERE m.type = 'table'", reader => reader.GetString(0), token))
            try
            {
                foreach (var group in (await ReadAsync(connection, "SELECT CAST(rowid AS TEXT), parent, fkid FROM pragma_foreign_key_check(@name)",
                    reader => new Orphan(name, reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1), reader.GetInt64(2)), token, ("@name", name))).GroupBy(orphan => orphan))
                {
                    var rows = group.Key.Row is null ? await KeyedOrphansAsync(connection, group.Key, token) : [];
                    if (rows.Count == group.Count())
                        foreach (var row in rows)
                            orphans[group.Key with { Row = row }] = 1;
                    else
                        orphans[group.Key] = group.Count();
                }
            }
            catch (SqliteException error) when (error.SqliteErrorCode == raw.SQLITE_ERROR)
            {
                orphans[new Orphan(name, null, "", -1)] = 1;
            }
        return orphans;
    }

    /// <summary>В таблица WITHOUT ROWID SQLite казва само колко са редовете, а не кои.</summary>
    private static async Task<List<string>> KeyedOrphansAsync(SqliteConnection connection, Orphan link, CancellationToken token)
    {
        Task<List<string>> Keys(string table) => ReadAsync(connection, "SELECT name FROM pragma_table_info(@name) WHERE pk > 0 ORDER BY pk", reader => reader.GetString(0), token, ("@name", table));
        var pairs = await ReadAsync(connection, "SELECT \"from\", \"to\" FROM pragma_foreign_key_list(@name) WHERE id = @id ORDER BY seq",
            reader => (Child: reader.GetString(0), Parent: reader.IsDBNull(1) ? null : reader.GetString(1)), token, ("@name", link.Table), ("@id", link.Link));
        var parents = pairs.Any(pair => pair.Parent is null) ? await Keys(link.Parent) : pairs.Select(pair => pair.Parent!).ToList();
        var there = (await ReadAsync(connection, "SELECT 1 FROM main.sqlite_schema WHERE type = 'table' AND name = @name COLLATE NOCASE", reader => reader.GetInt64(0), token, ("@name", link.Parent))).Count > 0;
        if (there && parents.Count != pairs.Count)
            return [];
        var key = string.Join(" || ',' || ", (await Keys(link.Table)).Concat(pairs.Select(pair => pair.Child)).Select(column => $"quote(c.{Quote(column)})"));
        return await ReadAsync(connection, $"SELECT {key} FROM main.{Quote(link.Table)} c WHERE {string.Join(" AND ", pairs.Select(pair => $"c.{Quote(pair.Child)} IS NOT NULL"))}" +
            (there ? $" AND NOT EXISTS (SELECT 1 FROM main.{Quote(link.Parent)} p WHERE {string.Join(" AND ", pairs.Select((pair, i) => $"p.{Quote(parents[i])} = c.{Quote(pair.Child)}"))})" : ""),
            reader => reader.GetString(0), token);
    }

    /// <summary>
    /// Спира, ако работата е нарушила връзка между новите таблици и тези, които остават. Нарушенията вътре в източника се връщат като предупреждения,
    /// защото те са били там и преди копирането, а заварените в получателя не се споменават.
    /// </summary>
    /// <param name="replaced">Таблиците, които са създадени наново.</param>
    /// <param name="incoming">Всички таблици, които идват отвън.</param>
    private static async Task<List<string>> NewOrphansAsync(SqliteConnection connection, Dictionary<Orphan, long> before, IReadOnlySet<string> replaced, IReadOnlySet<string> incoming,
        IReadOnlyCollection<string> accepted, CancellationToken token)
    {
        var tables = (await ExistingAsync(connection, token)).Where(item => item.Type == "table").Select(item => item.Name).ToHashSet(Names);
        // Номерата на редовете в презаписана таблица нямат общо със старите.
        var found = (await OrphansAsync(connection, token)).Select(item => (item.Key, Rows: item.Value - (replaced.Contains(item.Key.Table) ? 0 : before.GetValueOrDefault(item.Key))))
            .Where(item => item.Rows > 0).GroupBy(item => (item.Key.Table, item.Key.Parent)).Select(group => (group.Key.Table, group.Key.Parent, Rows: group.Sum(item => item.Rows))).ToArray();
        static string Text((string Table, string Parent, long Rows) item) => item.Parent.Length == 0
            ? Tr($"Външният ключ на {item.Table} сочи към таблица или колона, която я няма или не е уникална.") : Tr($"{item.Table} → {item.Parent}: {item.Rows:N0} реда ще останат без съответствие.");
        var broken = found.Where(item => !incoming.Contains(item.Table) || item.Parent.Length > 0 && tables.Contains(item.Parent) && !incoming.Contains(item.Parent)).Select(Text).ToArray();
        BrokenLinksException.Require(broken, accepted);
        return found.Select(item => item.Parent.Length == 0 ? Text(item) : Tr($"По външния ключ {item.Table} → {item.Parent} има редове без съответствие: {item.Rows:N0}.")).ToList();
    }

    /// <summary>Изпълнява работата в една транзакция. Другият файл се закача само за четене.</summary>
    private Task<T> ChangeAsync<T>(string? other, string unchanged, Func<SqliteConnection, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, token) =>
        {
            await RunAsync(connection, "PRAGMA foreign_keys = OFF", token);
            if (other is not null)
                await RunAsync(connection, $"ATTACH DATABASE @path AS {From}", token, ("@path", Address(other) + (AccessCache.InMemory(other) ? "&" : "?") + "mode=ro"));
            await using var transaction = connection.BeginTransaction();
            var result = await work(connection, token);
            await transaction.CommitAsync(token);
            return result;
        }, cancellationToken, write: true, unchanged: unchanged);
    }

    /// <summary>Пътят като адрес file:, защото само така другият файл може да се закачи само за четене.</summary>
    private static string Address(string path)
    {
        if (AccessCache.InMemory(path))
            return path;
        var name = OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
        return "file://" + (name.StartsWith('/') ? "" : "/") + Uri.EscapeDataString(name).Replace("%2F", "/").Replace("%3A", ":");
    }

    // CSV, SQL и копията пишат дори при връзка само за четене. Пазим и дневника на отворената база.
    internal void CheckOutputPath(string target)
    {
        static string Resolve(string name) => File.Exists(name) ? File.ResolveLinkTarget(name, true)?.FullName ?? name : name;
        var source = Resolve(FilePath);
        var full = System.IO.Path.GetFullPath(target);
        var destination = Resolve(full);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (string.Equals(full, FilePath + suffix, comparison) || string.Equals(destination, source + suffix, comparison))
                throw new InvalidOperationException(Tr("Това е файлът на самата база. Избери друго име за копието."));
    }

    private bool IsFile(string other) => string.Equals(System.IO.Path.GetFullPath(other), FilePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public override async Task<CopyPlan> PlanCopyAsync(SqlBrowser from, string schema, IReadOnlyList<string>? names, string target, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (from is not SqliteBrowser source)
            throw new InvalidOperationException(Tr("Между различни видове бази още не може да се копира."));
        if (IsFile(source.path))
            throw new InvalidOperationException(Tr("Това е същият файл, от който копираш."));
        var (content, plan) = await source.UseAsync(async (connection, token) =>
        {
            var found = await ContentAsync(connection, names, source.IsSmall, token);
            return (found, Plan(found, names, connection));
        }, cancellationToken);
        return await UseAsync((connection, token) => PlanCopyAsync(connection, content, plan, token), cancellationToken);
    }

    private async Task<CopyPlan> PlanCopyAsync(SqliteConnection connection, SqliteContent content, BackupPlan source, CancellationToken token)
    {
        var there = await ExistingAsync(connection, token);
        Dictionary<string, string> existing = new(Names);
        List<string> blocked = [], notes = [.. content.Notes];
        foreach (var (name, view) in content.Tables.Select(table => (table.Name, false)).Concat(content.Of("view").Select(item => (item.Name, true))))
        {
            if (there.FirstOrDefault(item => Names.Equals(item.Name, name)) is not { } other)
                continue;
            if (other.Type != (view ? "view" : "table"))
                blocked.Add(name);
            else
                existing[name] = view ? Tr($"{name} (изглед)") : name;
                if (!view && IsSmall)
                {
                    var rows = await ScalarAsync(connection, $"SELECT count(*) FROM {Quote(other.Name)}", token);
                    existing[name] = Tr($"{name} ({rows:N0} реда)");
                }
        }
        // Имената на индексите и тригерите са общи за целия файл.
        var taken = content.Objects.Where(item => item.Type != "view" && there.Any(other => Names.Equals(other.Name, item.Name) && !Names.Equals(other.Table, item.Table)))
            .Select(item => item.Name).ToArray();
        if (taken.Length > 0)
            notes.Add(Tr($"Няма да се копират индекси и тригери, чието име там вече е заето: {MySqlBrowser.Some(taken)}."));
        var missing = content.Links.Where(link => !content.Tables.Any(table => Names.Equals(table.Name, link.To)) && !there.Any(item => item.Type == "table" && Names.Equals(item.Name, link.To)))
            .Select(link => Tr($"{link.From} към {link.To}")).ToArray();
        if (missing.Length > 0)
            notes.Add(Tr($"Външни ключове сочат към таблици, които там ги няма: {MySqlBrowser.Some(missing)}. Без тях записите в копието ще дават грешка."));
        var own = content.Of("trigger").Select(item => item.Name).ToHashSet(Names);
        var lost = there.Where(item => item.Type == "trigger" && existing.ContainsKey(item.Table) && !own.Contains(item.Name)).Select(item => $"{item.Name} ({item.Table})").ToArray();
        return new CopyPlan(Main, false, "", source, existing, blocked, lost, notes, null, new Encodings(new HashSet<string>(), new Dictionary<string, string>()), 0);
    }

    public override Task<CopyResult> CopyAsync(SqlBrowser from, IReadOnlyList<string> names, CopyPlan reviewed, bool withRows, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var source = (SqliteBrowser)from;
        if (!AccessCache.Exists(source.path))
            throw new InvalidOperationException(Tr($"Файлът {source.path} не е намерен."));
        return ChangeAsync(source.path, Tr("Нищо не е копирано."), async (connection, token) =>
        {
            using var closing = source.lifetime.Token.Register(() => raw.sqlite3_interrupt(connection.Handle));
            var content = await ContentAsync(connection, names, false, token, From);
            var plan = await PlanCopyAsync(connection, content, Plan(content, names, connection), token);
            if (plan.Blocked.Count > 0 || !plan.Names.Order().SequenceEqual(names.Order()) ||
                !plan.Existing.Keys.Order().SequenceEqual(reviewed.Existing.Keys.Where(name => names.Contains(name, Names)).Order()) || plan.Lost.Except(reviewed.Lost).Any())
                throw new InvalidOperationException(Tr("Нещо е променено след прегледа. Нищо не е копирано. Натисни „Провери“ и опитай отново."));
            var empty = (await ExistingAsync(connection, token)).Count == 0;
            var before = await OrphansAsync(connection, token);
            foreach (var name in plan.Existing.Keys)
                await RunAsync(connection, $"DROP {(content.Tables.Any(table => Names.Equals(table.Name, name)) ? "TABLE" : "VIEW")} main.{Quote(name)}", token);

            long rows = 0;
            for (var i = 0; i < content.Tables.Count; i++)
            {
                var table = content.Tables[i];
                progress.Report(new(content.Tables.Count == 1 ? table.Name : Tr($"{i + 1} от {content.Tables.Count} · {table.Name}"), (double)i / content.Tables.Count));
                await RunAsync(connection, table.Sql, token);
                if (!withRows)
                    continue;
                foreach (var part in table.Virtual ? table.Shadows : [table])
                {
                    if (table.Virtual)
                    {
                        await RunAsync(connection, "CREATE TABLE IF NOT EXISTS " + part.Sql["CREATE TABLE ".Length..], token);
                        await RunAsync(connection, $"DELETE FROM main.{Quote(part.Name)}", token);
                    }
                    var columns = string.Join(", ", (part.Hidden is null ? [] : new[] { part.Hidden }).Concat(part.Columns.Select(Quote)));
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"INSERT INTO main.{Quote(part.Name)} ({columns}) SELECT {columns} FROM {From}.{Quote(part.Name)}";
                    var written = await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                    rows += table.Virtual ? 0 : written;
                }
                if (table.Counter is { } next)
                {
                    await RunAsync(connection, "DELETE FROM main.sqlite_sequence WHERE name = @name", token, ("@name", table.Name));
                    await RunAsync(connection, "INSERT INTO main.sqlite_sequence (name, seq) VALUES (@name, @next)", token, ("@name", table.Name), ("@next", next));
                }
            }
            progress.Report(new(Tr("Индекси, изгледи и тригери…"), 1));
            List<string> warnings = [];
            Dictionary<string, int> done = [];
            foreach (var type in new[] { "index", "view", "trigger" })
                foreach (var item in content.Of(type))
                    try
                    {
                        await RunAsync(connection, item.Sql, token);
                        done[type] = done.GetValueOrDefault(type) + 1;
                    }
                    // Без тях таблиците пак са цели, затова не спират копирането.
                    catch (SqliteException error) when (error.SqliteErrorCode == raw.SQLITE_ERROR)
                    {
                        warnings.Add(Tr($"{(type == "index" ? Tr("Индексът") : type == "view" ? Tr("Изгледът") : Tr("Тригерът"))} {item.Name} липсва в копието: {Explain(error)}"));
                    }
            if (empty && reviewed.Source.Names is null)
                foreach (var pragma in new[] { "user_version", "application_id" })
                    await RunAsync(connection, $"PRAGMA main.{pragma} = {await ScalarAsync(connection, $"PRAGMA {From}.{pragma}", token)}", token);
            warnings.AddRange(await NewOrphansAsync(connection, before, plan.Existing.Keys.ToHashSet(Names), content.Tables.Select(table => table.Name).ToHashSet(Names), reviewed.AcceptedBroken, token));
            return new CopyResult(content.Tables.Count, rows, done.GetValueOrDefault("view"), done.GetValueOrDefault("trigger"), 0, warnings);
        }, cancellationToken);
    }

    /// <summary>Точно копие на целия файл към един момент, също и докато друга програма го ползва.</summary>
    public Task DuplicateAsync(string target) => UseAsync(async (connection, _) =>
    {
        CheckOutputPath(target);
        // Останалите записи на стария файл биха се приложили върху новия и биха го развалили.
        if (new[] { "-wal", "-journal" }.Any(end => File.Exists(target + end)))
            throw new InvalidOperationException(Tr($"{target} се ползва от друга програма. Избери друго име за копието."));
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temporary, Pooling = false }.ConnectionString))
                connection.BackupDatabase(copy);
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Tr("Копието не е направено. ") + error.Message, error);
        }
        finally
        {
            File.Delete(temporary);
        }
        return true;
    }, unchanged: Tr("Копието не е направено."));
}
