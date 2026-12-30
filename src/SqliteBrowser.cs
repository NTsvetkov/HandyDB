using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace HandyDb;

/// <summary>
/// SQLite: базата е един файл и няма сървър. Файлът се отваря за всяка операция и веднага се затваря, за да могат и други програми
/// да пишат в него. Сесиите са само за четене, освен при запис.
/// </summary>
internal partial class SqliteBrowser : SqlBrowser
{
    /// <summary>Името, с което SQLite нарича базата във файла.</summary>
    public const string Main = "main";

    // Толкова се чака, докато друга програма пише във файла.
    private const int WaitSeconds = 5;

    /// <summary>Файлът, от който се чете.</summary>
    protected string path;
    private readonly CancellationTokenSource lifetime = new();

    public SqliteBrowser(string name, string path, bool allowWrites = false) : base(name, allowWrites)
    {
        this.path = System.IO.Path.GetFullPath(path);
        Databases = [Main];
    }

    /// <summary>Файлът, който човекът е отворил.</summary>
    public virtual string FilePath => path;
    protected virtual bool AllowRowWrites => AllowWrites;
    protected virtual bool ChecksKeys => true;
    public override SqlDialect Dialect => SqlDialect.Sqlite;
    public override bool HasUsers => false;
    public override bool SingleDatabase => true;
    public override string Title(string schema) => System.IO.Path.GetFileName(FilePath);

    public override Task TestAsync() => ReadAsync("SELECT count(*) FROM sqlite_schema", reader => reader.GetInt64(0));

    public override void Disconnect() => lifetime.Cancel();

    public override bool NeedsPassword(DbException error) => false;

    public override async Task<NavigationNode> DiscoverAsync()
    {
        await TestAsync();
        return new NavigationNode(Name, Children: [new NavigationNode(Main, SqlSchema: new SqlSchema(this, Main))]);
    }

    // Служебните таблици на SQLite и тези, в които пълнотекстовите индекси пазят данните си, не се показват.
    private const string Listed = "pragma_table_list l WHERE l.schema = 'main' AND l.type <> 'shadow' AND l.name NOT LIKE 'sqlite\\_%' ESCAPE '\\'";

    public override async Task<ILookup<string, NavigationNode>> TableNodesAsync(string? schema = null) =>
        (await ReadAsync($"SELECT l.name FROM {Listed} ORDER BY l.name COLLATE NOCASE", reader => new SqlTable(this, Main, reader.GetString(0))))
        .ToLookup(table => table.Schema, table => new NavigationNode(table.Name, LiveTable: table));

    // Над този размер броенето на всички таблици би чело файла твърде дълго.
    private const long CountLimit = 512L << 20;

    public override Task<IReadOnlyList<SqlTableSummary>> SummariesAsync(string schema, bool details, CancellationToken cancellationToken) =>
        UseAsync<IReadOnlyList<SqlTableSummary>>(async (connection, token) =>
        {
            var tables = await ReadAsync(connection, $"SELECT l.name, l.type FROM {Listed} ORDER BY l.name COLLATE NOCASE",
                reader => (Name: reader.GetString(0), Type: reader.GetString(1)), token);
            var small = IsSmall;
            List<SqlTableSummary> found = [];
            foreach (var (name, type) in tables)
            {
                long? rows = null;
                if (details && small && type == "table")
                    rows = (await ReadAsync(connection, $"SELECT count(*) FROM {Quote(name)}", reader => reader.GetInt64(0), token)).Single();
                found.Add(new SqlTableSummary(new SqlTable(this, Main, name), type == "view", type == "virtual" ? Tr("виртуална") : Tr("таблица"), rows));
            }
            return found;
        }, cancellationToken);

    public override async Task<IReadOnlyList<SqlTableInfo>> TablesAsync(string schema) =>
        (await ReadAsync($"SELECT l.name, c.name, c.type FROM {Listed.Replace(" WHERE ", " JOIN pragma_table_xinfo(l.name) c WHERE c.hidden <> 1 AND ")} ORDER BY l.name, c.cid",
            reader => (Table: reader.GetString(0), Column: reader.GetString(1), Type: reader.GetString(2))))
        .GroupBy(item => item.Table).Select(table => new SqlTableInfo(table.Key, table.Select(item => (item.Column, item.Type)).ToArray())).ToArray();

    public override Task<SqlColumn[]> ColumnsAsync(SqlTable table) => UseAsync(async (connection, token) =>
    {
        var target = await KindAsync(connection, table.Name, token) ?? throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        var foreign = (await ReadAsync(connection, "SELECT \"from\" FROM pragma_foreign_key_list(@name)", reader => reader.GetString(0), token, ("@name", table.Name)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = await ReadAsync(connection, "SELECT name, type, \"notnull\", dflt_value IS NOT NULL, pk, hidden FROM pragma_table_xinfo(@name) WHERE hidden <> 1 ORDER BY cid",
            reader => (Name: reader.GetString(0), Type: reader.GetString(1), NotNull: reader.GetBoolean(2), Default: reader.GetBoolean(3),
                Key: reader.GetInt32(4), Computed: reader.GetInt32(5) != 0), token, ("@name", table.Name));
        var checks = await ChecksAsync(connection, table.Name, token);
        // При INTEGER PRIMARY KEY DESC ключът има отделен индекс и не е другото име на rowid.
        var numbered = !target.WithoutRowId && found.Where(column => column.Key > 0).ToArray() is [var key] &&
            key.Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && !await HasPrimaryIndexAsync(connection, Main, table.Name, token);
        var columns = found.Select(column =>
        {
            // Точно INTEGER PRIMARY KEY получава номера си от SQLite. Когато е и външен ключ, номерът трябва да се избере.
            return new SqlColumn(column.Name, column.Type, column.Key > 0, !column.NotNull && column.Key == 0,
                column.Computed ? SqliteRowWriter.Computed : numbered && column.Key > 0 && !foreign.Contains(column.Name) ? SqliteRowWriter.ServerKey
                    : column.Default ? SqliteRowWriter.HasDefault : "")
            {
                Choices = AllowedValues.FromChecks(checks, column.Name, brackets: true)
            };
        }).ToArray();
        // Таблица без първичен ключ има скрит номер на всеки ред и той може да го посочи.
        if (target.Type == "table" && !columns.Any(column => column.Primary) &&
            new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(name => !columns.Any(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) is { } hidden)
            columns = [new SqlColumn(hidden, "INTEGER", true, false, SqliteRowWriter.HiddenKey), .. columns];
        return columns;
    });

    private static async Task<string[]> ChecksAsync(SqliteConnection connection, string table, CancellationToken token)
    {
        if (await ReadAsync(connection, "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = @name COLLATE NOCASE AND sql LIKE '%check%'",
                reader => reader.GetString(0), token, ("@name", table)) is not [var sql])
            return [];
        try
        {
            var parsed = SqliteStructure.Parse(table, sql);
            return parsed.Fields.SelectMany(field => field.Clauses).Concat(parsed.Constraints).Where(clause => clause.Kind == "CHECK").Select(clause => clause.Text).ToArray();
        }
        catch (InvalidOperationException)
        {
            // Дефиниция, която не разчитаме, не пречи на прегледа и записа.
            return [];
        }
    }

    private static async Task<(string Type, bool WithoutRowId)?> KindAsync(SqliteConnection connection, string table, CancellationToken token) =>
        await ReadAsync(connection, "SELECT type, wr FROM pragma_table_list WHERE schema = 'main' AND name = @name COLLATE NOCASE",
            reader => (reader.GetString(0), reader.GetInt64(1) != 0), token, ("@name", table)) is [var found] ? found : null;

    /// <summary>Към какво SQLite клони да превърне стойностите в колоната, според името на типа ѝ.</summary>
    public static Affinity AffinityOf(string type)
    {
        type = type.ToUpperInvariant();
        return type.Contains("INT") ? Affinity.Integer
            : type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT") ? Affinity.Text
            : type.Length == 0 || type.Contains("BLOB") || type == "ANY" ? Affinity.None
            : type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB") ? Affinity.Real : Affinity.Numeric;
    }

    // Датите и часовете също са с числова склонност, но се пазят като текст и се въвеждат като текст.
    public static bool IsNumeric(string type) => AffinityOf(type) switch
    {
        Affinity.Integer or Affinity.Real => true,
        Affinity.Numeric => NumberType().IsMatch(type),
        _ => false
    };

    public override Column Describe(SqlColumn column) => new(column.Name, column.Nullable, !SqliteRowWriter.CanWrite(column),
        column.Type.Length == 0 && column.Choices is null || column.Type.ToUpperInvariant() is "TEXT" or "CLOB" or "JSON" && column.Choices is null, Numeric: IsNumeric(column.Type))
    {
        Date = column.Type.ToUpperInvariant() switch
        {
            "DATE" => DateKind.Date,
            var type when type.StartsWith("DATETIME", StringComparison.Ordinal) || type.StartsWith("TIMESTAMP", StringComparison.Ordinal) => DateKind.Moment,
            _ => DateKind.None
        },
        Choices = column.Choices
    };

    public override Task<SqlPage> PageAsync(SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, int size, long offset, SqlFilterGroup? filters, bool fullValues = false) => UseAsync(async (connection, token) =>
    {
        await using var command = connection.CreateCommand();
        SelectRows(command, table, columns, sort, descending, filters, column => Shown(column, fullValues));
        command.CommandText += " LIMIT @limit OFFSET @offset";
        command.Parameters.AddWithValue("@limit", size + 1);
        command.Parameters.AddWithValue("@offset", offset);
        return await ReadPageAsync(command, columns.Length, size, token);
    });

    private static void SelectRows(SqliteCommand command, SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, SqlFilterGroup? filters, Func<SqlColumn, string> field)
    {
        List<string> order = [];
        if (sort is int sortIndex)
            order.Add(Field(columns[sortIndex]) + (descending ? " DESC" : " ASC"));
        order.AddRange(columns.Where((column, i) => column.Primary && i != sort).Select(column => Field(column) + " ASC"));
        command.CommandText = $"SELECT {string.Join(", ", columns.Select(field))} FROM {Target(table)} AS t" +
            Where(command, columns, filters) + (order.Count > 0 ? $" ORDER BY {string.Join(", ", order)}" : "");
    }

    // Видът е на всяка стойност поотделно, а не на колоната. Големите двоични данни се броят, без да се четат.
    private static string Shown(SqlColumn column, bool fullValues) => $"CASE typeof({Field(column)}) WHEN 'blob' THEN '[' || length({Field(column)}) || ' bytes]' " +
        (fullValues ? "" : $"WHEN 'text' THEN substr({Field(column)}, 1, 400) ") + $"ELSE {Field(column)} END AS {Quote(column.Name)}";

    private static string Field(SqlColumn column) => "t." + Quote(column.Name);

    private static string Where(SqliteCommand command, SqlColumn[] columns, SqlFilterGroup? filters)
    {
        if (filters is not { Conditions.Count: > 0 })
            return "";
        var clauses = filters.Conditions.Select((filter, index) =>
        {
            var column = columns[filter.Column];
            var name = Field(column);
            if (filter.Operator is FilterOperator.IsNull or FilterOperator.IsNotNull)
                return filter.Operator == FilterOperator.IsNull ? $"{name} IS NULL" : $"{name} IS NOT NULL";

            var numeric = IsNumeric(column.Type);
            object value = filter.Value;
            if (filter.Operator == FilterOperator.Contains)
                value = numeric ? filter.Value.Replace(NumberText.Separator, ".") : filter.Value;
            else if (numeric)
                value = SqliteRowWriter.Number(filter.Value) ??
                    throw new FormatException(Tr($"Въведи валидна числова стойност за филтъра. Десетичният знак е „{NumberText.Separator}“."));
            // В колона без тип числата са числа, а текстът е текст.
            else if (AffinityOf(column.Type) == Affinity.None && SqliteRowWriter.Number(filter.Value) is { } number)
                (name, value) = filter.Operator == FilterOperator.Equal ? ($"CAST({name} AS TEXT)", filter.Value) : (name, number);
            command.Parameters.AddWithValue($"@filter{index}", value);
            return filter.Operator switch
            {
                FilterOperator.Equal => $"{name} = @filter{index}",
                // LIKE в SQLite не различава главни и малки букви само на латиница.
                FilterOperator.Contains => $"handy_contains({name}, @filter{index})",
                FilterOperator.Greater => $"{name} > @filter{index}",
                FilterOperator.Less => $"{name} < @filter{index}",
                _ => throw new ArgumentOutOfRangeException(nameof(filters))
            };
        });
        return " WHERE (" + filters.Join(clauses) + ")";
    }

    public override Task<long> CountAsync(SqlTable table, SqlColumn[] columns, SqlFilterGroup? filters, CancellationToken cancellationToken) =>
        UseAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT count(*) FROM {Target(table)} AS t" + Where(command, columns, filters);
            return (long)(await command.LoggedAsync(run => run.ExecuteScalarAsync(token)))!;
        }, cancellationToken);

    public override Task<long?> EstimateAsync(SqlTable table, CancellationToken cancellationToken) => Task.FromResult<long?>(null);

    protected override int ExportTimeout => WaitSeconds;

    public override Task<long> ExportAsync(SqlTable table, SqlColumn[] columns, int? sort, bool descending,
        SqlFilterGroup? filters, char delimiter, string path, IProgress<long> progress, CancellationToken cancellationToken) =>
        UseAsync(async (connection, token) =>
        {
            CheckOutputPath(path);
            await using var command = connection.CreateCommand();
            SelectRows(command, table, columns, sort, descending, filters, Field);
            // Скритият номер на реда не е данни от таблицата, но подредбата и филтърът може да го ползват.
            if (columns[0].Extra == SqliteRowWriter.HiddenKey)
                command.CommandText = "SELECT " + command.CommandText[$"SELECT {Field(columns[0])}, ".Length..];
            return await WriteCsvAsync(command, delimiter, path, progress, token);
        }, cancellationToken);

    public override Task<SqlQueryResult> QueryAsync(string schema, string sql, CancellationToken cancellationToken)
    {
        ReadOnlySql.ValidateSqlite(sql);
        return UseAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await ReadQueryAsync(command, token);
        }, cancellationToken);
    }

    public override Task<long> ExportAsync(string schema, string sql, char delimiter, string path, IProgress<long> progress,
        CancellationToken cancellationToken)
    {
        ReadOnlySql.ValidateSqlite(sql);
        return UseAsync(async (connection, token) =>
        {
            CheckOutputPath(path);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await WriteCsvAsync(command, delimiter, path, progress, token);
        }, cancellationToken);
    }

    public override Task<WriteAccess> WriteAccessAsync(SqlTable table, SqlColumn[] columns) => UseAsync(async (connection, token) =>
    {
        if (!AllowRowWrites)
            return new(Tr("записът е изключен"), Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
        return (await KindAsync(connection, table.Name, token))?.Type switch
        {
            null => new(Tr("няма я"), Tr("Таблицата вече не съществува.")),
            "view" => new(Tr("изглед"), Tr("Изгледите са само за четене.")),
            "virtual" => new(Tr("виртуална таблица"), Tr("Данните ѝ се управляват от разширение на SQLite.")),
            _ when new FileInfo(FilePath).IsReadOnly => new(Tr("файлът е само за четене"), Tr("Файлът е отбелязан само за четене.")),
            _ when !columns.Any(column => column.Primary) => new(Tr("няма ключ"), Tr("Таблицата няма първичен ключ и един ред не може да се посочи еднозначно.")),
            _ when columns.Any(column => column.Primary && !SqliteRowWriter.IsComparable(column)) => new(Tr("неподдържан ключ"), Tr("Ключът е двоичен и не се поддържа при запис.")),
            _ => WriteAccess.Full
        };
    });

    public override SqlStatement SaveStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => SqliteRowWriter.Save(table, columns, row);
    public override SqlStatement DeleteStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => SqliteRowWriter.Delete(table, columns, row);

    public override async Task WriteRowsAsync(SqlTable table, SqlColumn[] columns, RowBatch batch)
    {
        batch.Prepare(row => SqliteRowWriter.Save(table, columns, row), row => SqliteRowWriter.Delete(table, columns, row));
        if ((await WriteAccessAsync(table, columns)).Reason is { } reason)
            throw new InvalidOperationException(reason);
        var key = columns.Where(column => column.Primary).Select(column => Quote(column.Name)).ToArray();
        var saved = await UseAsync(async (connection, token) =>
        {
            await using var transaction = connection.BeginTransaction();
            Dictionary<DemoRow, object[]> keys = [];
            var done = await batch.RunAsync(new RowCommands
            {
                Save = async (row, statement) => keys[row] = await KeysAsync(statement) is var found && found is [var one] ? one : throw Refused(found.Count),
                Delete = async (row, statement) =>
                {
                    var found = await KeysAsync(statement);
                    if (found is [var one])
                        keys[row] = one;
                    return found.Count;
                },
                Finds = async statement =>
                {
                    await using var command = Command(statement, "");
                    return await command.LoggedAsync(run => run.ExecuteScalarAsync(token)) is not null;
                },
                Run = async sql =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = sql;
                    await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                },
                DependsOnOthers = error => error is SqliteException { SqliteExtendedErrorCode: raw.SQLITE_CONSTRAINT_FOREIGNKEY or raw.SQLITE_CONSTRAINT_UNIQUE or
                    raw.SQLITE_CONSTRAINT_PRIMARYKEY or raw.SQLITE_CONSTRAINT_ROWID } ||
                    // Изричното ON DELETE RESTRICT идва с кода за тригер.
                    error is SqliteException { SqliteExtendedErrorCode: raw.SQLITE_CONSTRAINT_TRIGGER } && error.Message.Contains("FOREIGN KEY constraint failed", StringComparison.Ordinal),
                Refused = Refused
            });
            await StoreAsync(connection, table, columns, batch, done, keys, token);
            Dictionary<DemoRow, string?[]> saved = [];
            foreach (var row in batch.Saved)
            {
                batch.Failed = row;
                // RETURNING не вижда промените от тригерите, затова редът се чете отделно.
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT {string.Join(", ", columns.Select(column => Shown(column, fullValues: true)))} FROM {Target(table)} AS t " +
                    $"WHERE {string.Join(" AND ", key.Select((name, i) => $"t.{name} IS @key{i}"))}";
                for (var i = 0; i < key.Length; i++)
                    command.Parameters.AddWithValue($"@key{i}", keys[row][i]);
                saved[row] = await ReadPageAsync(command, columns.Length, 1, token) is { HasNext: false, Rows: [var values] } ? values
                    : throw new InvalidOperationException(Tr("Тригер в базата е преместил записания ред. Нищо не е записано."));
            }
            // Файлът е на този компютър и при грешка промените сигурно не са приети.
            await batch.CommitAsync(() => transaction.CommitAsync(token), _ => true);
            Stored(deleting: batch.Deleted.Count > 0);
            return saved;

            SqliteCommand Command(SqlStatement statement, string returning)
            {
                var command = connection.CreateCommand();
                command.CommandText = statement.Text + returning;
                foreach (var (name, value) in statement.Parameters)
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                return command;
            }

            async Task<List<object[]>> KeysAsync(SqlStatement statement)
            {
                await using var command = Command(statement, $" RETURNING {string.Join(", ", key)}");
                await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
                List<object[]> found = [];
                while (await reader.ReadAsync(token))
                {
                    var values = Enumerable.Range(0, key.Length).Select(reader.GetValue).ToArray();
                    // Дори неизброена част от ключа може да получи DEFAULT NULL или двоична стойност.
                    if (values.Any(value => value is DBNull or byte[]))
                        throw SqliteRowWriter.MissingKey();
                    found.Add(values);
                }
                return found;
            }
        }, write: true, unchanged: Tr("Нищо не е записано."));
        foreach (var row in batch.Saved)
            row.Accept(saved[row]);

        static InvalidOperationException Refused(int found) => new(found > 1 ? Tr("Ключът сочи към повече от един ред. Нищо не е записано.")
            : Tr("Редът е променен или изтрит от друга програма, или тригер в базата е спрял операцията. Нищо не е записано."));
    }

    /// <summary>Файлът се подготвя преди всяко отваряне.</summary>
    protected virtual Task PrepareAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>Записва промените и там, откъдето идват данните, преди да се потвърдят във файла.</summary>
    /// <param name="done">Засегнатите редове, в реда, в който са минали.</param>
    /// <param name="keys">Ключовете им. Сменят се, ако там редът е получил друг номер.</param>
    protected virtual Task StoreAsync(SqliteConnection connection, SqlTable table, SqlColumn[] columns, RowBatch batch, IReadOnlyList<DemoRow> done,
        Dictionary<DemoRow, object[]> keys, CancellationToken token) => Task.CompletedTask;

    protected virtual void Stored(bool deleting) { }

    /// <summary>
    /// Отваря файла, изпълнява работата извън нишката на прозореца и го затваря. Драйверът няма асинхронни операции и не може сам да се
    /// прекъсне, затова прекъсването се подава направо на SQLite.
    /// </summary>
    /// <param name="unchanged">Казва след грешка какво е останало непроменено.</param>
    private Task<T> UseAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default, bool write = false,
        string unchanged = "") => Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            try
            {
                await PrepareAsync(token);
                await using var connection = Open(write);
                using var interrupt = token.Register(() => raw.sqlite3_interrupt(connection.Handle));
                return await work(connection, token);
            }
            catch (SqliteException interrupted) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(Tr($"Прекъснато. {unchanged}").TrimEnd(), interrupted, token);
            }
            catch (SqliteException error)
            {
                throw new InvalidOperationException($"{Explain(error)} {unchanged}".TrimEnd(), error);
            }
        });

    private SqliteConnection Open(bool write)
    {
        // Иначе SQLite би създал празна база на мястото на липсващия файл.
        if (!AccessCache.Exists(path))
            throw new InvalidOperationException(Tr($"Файлът {path} не е намерен. Може да е преместен или дискът да не е свързан."));
        // Без общ запас от отворени връзки: отвореният файл не може да се премести или изтрие под Windows.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            // При запис пътят е адрес, за да може към него да се закачи друг файл само за четене.
            DataSource = write || AccessCache.InMemory(path) ? Address(path) : path, Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, Pooling = false,
            DefaultTimeout = WaitSeconds, ForeignKeys = ChecksKeys
        }.ConnectionString).Named(Name);
        try
        {
            connection.Open();
            connection.CreateFunction("handy_contains", (string? text, string part) =>
                text?.Contains(part, StringComparison.CurrentCultureIgnoreCase) == true, isDeterministic: true);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private Task<List<T>> ReadAsync<T>(string sql, Func<SqliteDataReader, T> read, CancellationToken cancellationToken = default) =>
        UseAsync((connection, token) => ReadAsync(connection, sql, read, token), cancellationToken);

    private static async Task<List<T>> ReadAsync<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> read, CancellationToken token,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        List<T> rows = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        while (await reader.ReadAsync(token))
            rows.Add(read(reader));
        return rows;
    }

    private static string Explain(SqliteException error)
    {
        var text = Quoted().Match(error.Message) is { Success: true } match ? match.Groups[1].Value.TrimEnd('.') : error.Message;
        return error.SqliteErrorCode switch
        {
            raw.SQLITE_BUSY or raw.SQLITE_LOCKED => Tr("Файлът е зает: друга програма пише в него. Опитай пак след малко или я затвори."),
            raw.SQLITE_NOTADB => Tr("Файлът не е база на SQLite или е криптиран."),
            raw.SQLITE_CORRUPT => Tr($"Файлът е повреден ({text})."),
            raw.SQLITE_FULL => Tr("На диска няма място."),
            raw.SQLITE_CANTOPEN => Tr("Файлът не може да се отвори. Провери правата върху него и върху папката му."),
            // Прекъснат запис, който първата програма с право на запис ще отмени.
            raw.SQLITE_READONLY when error.SqliteExtendedErrorCode == 776 => Tr("Друга програма е била прекъсната, докато пише във файла. Отвори го веднъж с нея, за да го поправи."),
            raw.SQLITE_READONLY => Tr("Файлът или папката му са само за четене."),
            raw.SQLITE_CONSTRAINT => error.SqliteExtendedErrorCode switch
            {
                2067 or 1555 or 2579 => Tr($"В уникална колона има повтаряща се стойност ({text})."),
                _ when text.StartsWith("FOREIGN KEY", StringComparison.Ordinal) => Tr("Има ред, свързан с друга таблица, и връзката би се нарушила."),
                1299 => Tr($"Колоната не допуска NULL ({text})."),
                3091 => Tr($"Стойността не е от типа на колоната ({text})."),
                _ => Tr($"Ограничение на таблицата не допуска промяната ({text}).")
            },
            _ => text + "."
        };
    }

    protected override bool IsNumeric(DbDataReader reader, int index)
    {
        var statement = ((SqliteDataReader)reader).Handle!;
        // Изчислените стойности нямат тип на колона, затова се гледа първият ред.
        return raw.sqlite3_column_decltype(statement, index).utf8_to_string() is { } type ? IsNumeric(type)
            : raw.sqlite3_column_type(statement, index) is raw.SQLITE_INTEGER or raw.SQLITE_FLOAT;
    }

    protected override string? Text(DbDataReader reader, int index)
    {
        var statement = ((SqliteDataReader)reader).Handle!;
        return raw.sqlite3_column_type(statement, index) switch
        {
            raw.SQLITE_INTEGER => reader.GetInt64(index).ToString(CultureInfo.InvariantCulture),
            raw.SQLITE_FLOAT => RealText(reader.GetDouble(index)),
            raw.SQLITE_BLOB => $"[{raw.sqlite3_column_bytes(statement, index)} bytes]",
            _ => reader.GetString(index)
        };
    }

    protected override bool IsBinaryValue(DbDataReader reader, int index) => raw.sqlite3_column_type(((SqliteDataReader)reader).Handle!, index) == raw.SQLITE_BLOB;

    protected override string? Cell(DbDataReader reader, int index)
    {
        var text = Text(reader, index);
        if (text is not null && raw.sqlite3_column_type(((SqliteDataReader)reader).Handle!, index) == raw.SQLITE_TEXT)
            SqliteRowWriter.RememberText(text);
        return text;
    }

    /// <summary>Дробното число е винаги с точка или степен, както го изписва SQLite, за да се различава от цялото.</summary>
    public static string RealText(double value)
    {
        if (double.IsInfinity(value))
            return value > 0 ? "Inf" : "-Inf";
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.AsSpan().IndexOfAny('.', 'E') < 0 ? text + ".0" : text;
    }

    private void RequireWrites()
    {
        if (!AllowWrites)
            throw new InvalidOperationException(NoWrites);
    }

    private static string Quote(string identifier) => SqlDialect.Sqlite.Quote(identifier);

    private static string Target(SqlTable table) => $"{Quote(table.Schema)}.{Quote(table.Name)}";

    [GeneratedRegex("DEC|NUM|MONEY|CURRENCY|BOOL|NUMBER", RegexOptions.IgnoreCase)]
    private static partial Regex NumberType();
    [GeneratedRegex("'(.*)'", RegexOptions.Singleline)]
    private static partial Regex Quoted();
}

internal enum Affinity { None, Text, Integer, Real, Numeric }
