using System.Data.Common;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace HandyDb;

/// <summary>
/// Преглед на PostgreSQL, запис на редове и промяна на структурата. Една връзка вижда само една база, затова всяка база в дървото е отделен обект със свой адрес.
/// Сесиите са само за четене, освен при запис. Стойностите се четат като текст, точно както ги изписва сървърът.
/// </summary>
internal sealed partial class PostgresBrowser : SqlBrowser
{
    private readonly PostgresBrowser? server;
    private string connectionString;
    private readonly string database;
    private readonly CancellationTokenSource lifetime;
    private readonly Dictionary<string, PostgresBrowser> opened = [];

    public PostgresBrowser(string name, string host, uint port, string user, string password, string database,
        bool allowWrites = false, ServerCertificate? certificate = null) : base(name, allowWrites)
    {
        certificate ??= ServerCertificate.Default;
        if (certificate.HasCa)
            certificate.ReadCa();
        this.database = string.IsNullOrWhiteSpace(database) ? "postgres" : database;
        lifetime = new CancellationTokenSource();
        connectionString = new NpgsqlConnectionStringBuilder
        {
            Host = host, Port = (int)port, Username = user, Password = password, Database = this.database,
            SslMode = certificate.Off ? SslMode.Disable : certificate.Unchecked(host) ? SslMode.Prefer : certificate.Trust ? SslMode.Require : certificate.AnyName ? SslMode.VerifyCA : SslMode.VerifyFull,
            RootCertificate = certificate.HasCa ? certificate.CaFile : null, GssEncryptionMode = GssEncryptionMode.Disable,
            Timeout = 5, CommandTimeout = 15, ApplicationName = "Handy DB",
            // Казва кой ключ се повтаря. Съобщението се вижда само в програмата.
            IncludeErrorDetail = true
        }.ConnectionString;
    }

    private PostgresBrowser(PostgresBrowser server, string database) : base($"{server.Name} / {database}", server.AllowWrites)
    {
        this.server = server;
        this.database = database;
        lifetime = server.lifetime;
        connectionString = new NpgsqlConnectionStringBuilder(server.connectionString) { Database = database }.ConnectionString;
    }

    public override SqlDialect Dialect => SqlDialect.Postgres;
    public override SqlBrowser Connection => server ?? this;
    public override bool SearchesUnopened => false;
    public override string Title(string schema) => $"{database}.{schema}";

    public override async Task TestAsync()
    {
        await using var connection = await OpenAsync(null, lifetime.Token);
    }

    public override void Disconnect()
    {
        lifetime.Cancel();
        foreach (var browser in opened.Values.Append(this))
            browser.ClearPool();
    }

    public override bool NeedsPassword(DbException error) => error is PostgresException { SqlState: PostgresErrorCodes.InvalidPassword } ||
        // Сървърът иска парола, а такава не е подадена: драйверът спира, преди да получи отговор.
        error is NpgsqlException and not PostgresException && error.InnerException is null &&
        string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(connectionString).Password);

    public override async Task<NavigationNode> DiscoverAsync()
    {
        var names = await ReadAsync("""
            SELECT datname FROM pg_database
            WHERE datallowconn AND NOT datistemplate AND has_database_privilege(oid, 'CONNECT')
            ORDER BY datname
            """, reader => reader.GetString(0), lifetime.Token);
        Databases = names;
        return new NavigationNode(Name, Children: names.Select(name =>
        {
            if (!opened.TryGetValue(name, out var browser))
                opened[name] = browser = new PostgresBrowser(this, name);
            return new NavigationNode(name, Database: browser);
        }).ToArray());
    }

    public override async Task<NavigationNode[]> SchemaNodesAsync()
    {
        var names = await ReadAsync("""
            SELECT nspname FROM pg_namespace
            WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' AND has_schema_privilege(oid, 'USAGE')
            ORDER BY nspname
            """, reader => reader.GetString(0), lifetime.Token);
        var contents = await ContentsAsync();
        Databases = names;
        return names.Select(name => new NavigationNode(name, Children: contents(name), SqlSchema: new SqlSchema(this, name))).ToArray();
    }

    // Обикновени и разделени таблици, изгледи, материализирани изгледи и външни таблици.
    private const string Tables = "pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace AND c.relkind IN ('r', 'p', 'v', 'm', 'f')";
    private const string OneTable = Tables + " AND n.nspname = @schema AND c.relname = @table";

    public override async Task<ILookup<string, NavigationNode>> TableNodesAsync(string? schema = null)
    {
        var tables = await ReadAsync($"""
            SELECT n.nspname, c.relname FROM {Tables}
            WHERE {(schema is null ? "n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'" : "n.nspname = @schema")}
            ORDER BY n.nspname, c.relname
            """, reader => new SqlTable(this, reader.GetString(0), reader.GetString(1)), lifetime.Token,
            schema is null ? [] : [("schema", schema)]);
        return tables.ToLookup(table => table.Schema, table => new NavigationNode(table.Name, LiveTable: table));
    }

    public override async Task<IReadOnlyList<SqlTableSummary>> SummariesAsync(string schema, bool details, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        // reltuples е -1 или 0, докато сървърът още не е преглеждал таблицата.
        return await ReadAsync($"""
            SELECT c.relname, c.relkind::text,
                {(details ? "CASE WHEN c.relkind IN ('r', 'p', 'm') AND c.reltuples > 0 THEN c.reltuples::bigint END" : "NULL::bigint")},
                {(details ? """
                    CASE WHEN c.relkind IN ('r', 'm') THEN pg_total_relation_size(c.oid) WHEN c.relkind = 'p' THEN (
                        WITH RECURSIVE parts AS (SELECT i.inhrelid FROM pg_inherits i WHERE i.inhparent = c.oid
                            UNION ALL SELECT i.inhrelid FROM pg_inherits i JOIN parts ON i.inhparent = parts.inhrelid)
                        SELECT COALESCE(sum(pg_total_relation_size(inhrelid)), 0)::bigint FROM parts) END
                    """ : "NULL::bigint")}
            FROM {Tables} WHERE n.nspname = @schema ORDER BY c.relname
            """, reader =>
            {
                var kind = reader.GetString(1);
                return new SqlTableSummary(new SqlTable(this, schema, reader.GetString(0)), kind == "v",
                    kind switch { "p" => Tr("разделена"), "m" => Tr("мат. изглед"), "f" => Tr("външна"), _ => Tr("таблица") },
                    reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), Approximate: true) { OfParts = kind == "p" };
            }, linked.Token, [("schema", schema)], timeout: 120);
    }

    public override async Task<IReadOnlyList<SqlTableInfo>> TablesAsync(string schema)
    {
        var columns = await ReadAsync($"""
            SELECT c.relname, a.attname, format_type(a.atttypid, a.atttypmod)
            FROM {Tables} JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE n.nspname = @schema ORDER BY c.relname, a.attnum
            """, reader => (Table: reader.GetString(0), Column: reader.GetString(1), Type: reader.GetString(2)), lifetime.Token,
            [("schema", schema)]);
        return columns.GroupBy(item => item.Table)
            .Select(table => new SqlTableInfo(table.Key, table.Select(item => (item.Column, item.Type)).ToArray())).ToArray();
    }

    public override async Task<SqlColumn[]> ColumnsAsync(SqlTable table)
    {
        // При домейн се гледа типът, върху който е направен. Без първичен ключ редът се намира по уникален индекс без NULL.
        var columns = await ReadAsync($"""
            SELECT a.attname, COALESCE(b.typname, t.typname), COALESCE(a.attnum = ANY (k.columns), false), NOT a.attnotnull,
                a.attgenerated <> '' OR a.attidentity = 'a', a.attidentity <> '', COALESCE(pg_get_expr(d.adbin, d.adrelid), ''),
                ARRAY(SELECT e.enumlabel::text FROM pg_enum e WHERE e.enumtypid = COALESCE(b.oid, t.oid) ORDER BY e.enumsortorder),
                ARRAY(SELECT pg_get_constraintdef(q.oid) FROM pg_constraint q WHERE q.contype = 'c' AND (q.contypid = t.oid OR q.conrelid = c.oid AND a.attnum = ANY (q.conkey)))
            FROM {OneTable}
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_type b ON t.typtype = 'd' AND b.oid = t.typbasetype
            LEFT JOIN pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
            LEFT JOIN LATERAL (
                SELECT (i.indkey::int2[])[0:i.indnkeyatts - 1] AS columns FROM pg_index i
                WHERE i.indrelid = c.oid AND i.indisunique AND i.indisvalid AND (i.indisprimary OR
                    i.indimmediate AND i.indpred IS NULL AND i.indexprs IS NULL AND NOT EXISTS (
                        SELECT 1 FROM pg_attribute n WHERE n.attrelid = c.oid AND NOT n.attnotnull
                            AND n.attnum = ANY ((i.indkey::int2[])[0:i.indnkeyatts - 1])))
                ORDER BY i.indisprimary DESC, i.indnkeyatts, i.indexrelid LIMIT 1
            ) k ON true
            ORDER BY a.attnum
            """, reader =>
            {
                var (primary, fallback) = (reader.GetBoolean(2), reader.GetString(6));
                // Ключът от serial, identity или uuid функция се дава от сървъра, както AUTO_INCREMENT в MySQL.
                var extra = reader.GetBoolean(4) ? primary && fallback.Length == 0 ? PostgresRowWriter.ServerKey : PostgresRowWriter.Computed
                    : primary && (reader.GetBoolean(5) || fallback.Contains("nextval(") || fallback.Contains("uuid") && fallback.EndsWith("()"))
                        ? PostgresRowWriter.ServerKey : fallback.Length > 0 || reader.GetBoolean(5) ? PostgresRowWriter.HasDefault : "";
                var (name, labels, checks) = (reader.GetString(0), reader.GetFieldValue<string[]>(7), reader.GetFieldValue<string[]>(8));
                return new SqlColumn(name, reader.GetString(1), primary, reader.GetBoolean(3), extra)
                {
                    // В ограничението на домейн колоната е VALUE.
                    Choices = labels.Length > 0 ? labels : AllowedValues.FromChecks(checks, name) ?? AllowedValues.FromChecks(checks, "VALUE")
                };
            },
            lifetime.Token, [("schema", table.Schema), ("table", table.Name)]);
        return columns.ToArray();
    }

    public static bool IsNumeric(SqlColumn column) => column.Type is "int2" or "int4" or "int8" or "numeric" or "float4" or "float8";

    public override Column Describe(SqlColumn column) => new(column.Name, column.Nullable, !PostgresRowWriter.CanWrite(column),
        column.Type is "text" or "json" or "jsonb" or "xml" && column.Choices is null, Numeric: IsNumeric(column))
    {
        Date = column.Type switch { "date" => DateKind.Date, "timestamp" => DateKind.Moment, "timestamptz" => DateKind.LocalMoment, _ => DateKind.None },
        Choices = column.Choices
    };

    public override async Task<SqlPage> PageAsync(SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, int size, long offset, SqlFilterGroup? filters, bool fullValues = false)
    {
        await using var connection = await OpenAsync(null, lifetime.Token);
        await using var command = connection.CreateCommand();
        SelectRows(command, table, columns, sort, descending, filters, fullValues);
        command.CommandText += " LIMIT @limit OFFSET @offset";
        command.Parameters.AddWithValue("limit", size + 1);
        command.Parameters.AddWithValue("offset", offset);
        return await ReadPageAsync(command, columns.Length, size, lifetime.Token);
    }

    private static void SelectRows(NpgsqlCommand command, SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, SqlFilterGroup? filters, bool fullValues)
    {
        // Без „t.“ името би означавало вече съкратената стойност от SELECT, а не колоната.
        List<string> order = [];
        if (sort is int sortIndex)
            order.Add((HasOrder(columns[sortIndex]) ? "" : "(") + Field(columns[sortIndex]) +
                (HasOrder(columns[sortIndex]) ? "" : "::text)") + (descending ? " DESC" : " ASC"));
        order.AddRange(columns.Where((column, i) => column.Primary && i != sort).Select(column => Field(column) + " ASC"));

        var fields = columns.Select(column => Shown(column, Field(column), fullValues));
        // Всяка стойност идва изписана от сървъра, затова няма тип, който да не може да се покаже.
        command.AllResultTypesAreUnknown = true;
        command.CommandText = $"SELECT {string.Join(", ", fields)} FROM {Quote(table.Schema)}.{Quote(table.Name)} AS t" +
            Where(command, columns, filters) + (order.Count > 0 ? $" ORDER BY {string.Join(", ", order)}" : "");
    }

    private static string Shown(SqlColumn column, string field, bool fullValues) => (column.Type == "bytea"
        ? $"'[' || octet_length({field}) || ' bytes]'"
        : !fullValues && column.Type is "text" or "varchar" or "bpchar" or "json" or "jsonb" or "xml"
            ? $"left({field}::text, 400)" : field) + $" AS {Quote(column.Name)}";

    private static string Field(SqlColumn column) => "t." + Quote(column.Name);

    // За тези типове PostgreSQL няма сравнение и по-голямо и по-малко, затова се ползва изписаната стойност.
    private static bool HasOrder(SqlColumn column) => column.Type is not
        ("json" or "xml" or "point" or "line" or "lseg" or "box" or "path" or "polygon" or "circle" or "xid" or "cid" or "aclitem");

    private static string Where(NpgsqlCommand command, SqlColumn[] columns, SqlFilterGroup? filters)
    {
        if (filters is not { Conditions.Count: > 0 })
            return "";
        var clauses = filters.Conditions.Select((filter, index) =>
        {
            var column = columns[filter.Column];
            var name = Field(column);
            if (filter.Operator is FilterOperator.IsNull or FilterOperator.IsNotNull)
                return filter.Operator == FilterOperator.IsNull ? $"{name} IS NULL" : $"{name} IS NOT NULL";

            var value = filter.Value;
            if (filter.Operator == FilterOperator.Contains)
            {
                if (IsNumeric(column))
                    value = value.Replace(NumberText.Separator, ".");
                value = "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            }
            else if (IsNumeric(column))
            {
                if (!NumberText.TryParse(value, out var number))
                    throw new FormatException(Tr($"Въведи валидна числова стойност за филтъра. Десетичният знак е „{NumberText.Separator}“."));
                value = number.ToString(CultureInfo.InvariantCulture);
                // Цяла колона не приема 1.5 или число извън обхвата си, но може да се сравни с него.
                if (column.Type.StartsWith("int", StringComparison.Ordinal) && !FitsInteger(column, number))
                    name += "::numeric";
            }
            else if (!HasOrder(column))
                name += "::text";

            // Типът се оставя на сървъра: той чете стойността като типа на колоната.
            command.Parameters.Add(new NpgsqlParameter($"filter{index}", NpgsqlDbType.Unknown) { Value = value });
            return filter.Operator switch
            {
                FilterOperator.Equal => $"{name} = @filter{index}",
                FilterOperator.Contains => $"{name}::text ILIKE @filter{index}",
                FilterOperator.Greater => $"{name} > @filter{index}",
                FilterOperator.Less => $"{name} < @filter{index}",
                _ => throw new ArgumentOutOfRangeException(nameof(filters))
            };
        });
        return " WHERE (" + filters.Join(clauses) + ")";
    }

    private static bool FitsInteger(SqlColumn column, decimal number)
    {
        var limit = column.Type switch { "int2" => short.MaxValue, "int4" => int.MaxValue, _ => (decimal)long.MaxValue };
        return number == decimal.Truncate(number) && number.Scale == 0 && number >= -limit && number <= limit;
    }

    public override async Task<long> CountAsync(SqlTable table, SqlColumn[] columns, SqlFilterGroup? filters, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenAsync(null, linked.Token);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = $"SELECT count(*) FROM {Quote(table.Schema)}.{Quote(table.Name)} AS t" + Where(command, columns, filters);
        return (long)(await command.LoggedAsync(run => run.ExecuteScalarAsync(linked.Token)))!;
    }

    public override async Task<long?> EstimateAsync(SqlTable table, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var found = await ReadAsync($"SELECT c.reltuples::bigint FROM {OneTable} WHERE c.relkind IN ('r', 'p', 'm') AND c.reltuples > 0",
            reader => reader.GetInt64(0), linked.Token, [("schema", table.Schema), ("table", table.Name)]);
        return found is [var rows] ? rows : null;
    }

    public override async Task<long> ExportAsync(SqlTable table, SqlColumn[] columns, int? sort, bool descending,
        SqlFilterGroup? filters, char delimiter, string path, IProgress<long> progress, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenAsync(null, linked.Token);
        await using var command = connection.CreateCommand();
        SelectRows(command, table, columns, sort, descending, filters, fullValues: true);
        return await WriteCsvAsync(command, delimiter, path, progress, linked.Token);
    }

    public override async Task<SqlQueryResult> QueryAsync(string schema, string sql, CancellationToken cancellationToken)
    {
        ReadOnlySql.ValidatePostgres(sql);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenAsync(schema, linked.Token);
        await using var transaction = await connection.BeginTransactionAsync(linked.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.AllResultTypesAreUnknown = true;
        return await ReadQueryAsync(command, linked.Token);
    }

    public override async Task<SqlTable?> SourceAsync(string schema, SqlName? owner, SqlName table, Func<string, Task<IReadOnlyList<SqlTableInfo>>> tables)
    {
        // Преди схемата на таба сървърът търси в pg_catalog, а след нея в public. Затова се пита в същата сесия като на заявката.
        static string Part(SqlName name) => Quote(name.Find([name.Text], SqlDialect.Postgres) ?? name.Text.ToLowerInvariant());
        await using var connection = await OpenAsync(schema, lifetime.Token);
        var found = await ReadAsync(connection, """
            SELECT n.nspname::text, c.relname::text, c.relkind <> 'p' AND EXISTS (SELECT 1 FROM pg_catalog.pg_inherits i WHERE i.inhparent = c.oid)
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = pg_catalog.to_regclass(@name)
            """, reader => (Schema: reader.GetString(0), Name: reader.GetString(1), Parent: reader.GetBoolean(2)), lifetime.Token,
            [("name", owner is null ? Part(table) : $"{Part(owner)}.{Part(table)}")]);
        // Администраторът може да промени и каталога, а това поврежда базата.
        if (found is [{ Schema: "pg_catalog" or "information_schema" }])
            throw new InvalidOperationException(Tr("Това е системна таблица на сървъра и резултатът е само за преглед."));
        if (found is not [var source] || !(await tables(source.Schema)).Any(item => item.Name == source.Name))
            return null;
        // Ключът на родителя не важи за редовете на наследниците, а в резултата не личи кой ред откъде е.
        return source.Parent ? throw new InvalidOperationException(Tr($"Други таблици наследяват {source.Name} и не е ясно от коя е всеки ред. Направи заявката към самата таблица наследник или промени реда в нейния таб."))
            : new(this, source.Schema, source.Name);
    }

    public override async Task<long> ExportAsync(string schema, string sql, char delimiter, string path, IProgress<long> progress,
        CancellationToken cancellationToken)
    {
        ReadOnlySql.ValidatePostgres(sql);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenAsync(schema, linked.Token);
        await using var transaction = await connection.BeginTransactionAsync(linked.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.AllResultTypesAreUnknown = true;
        return await WriteCsvAsync(command, delimiter, path, progress, linked.Token);
    }

    public override async Task<WriteAccess> WriteAccessAsync(SqlTable table, SqlColumn[] columns)
    {
        if (!AllowWrites)
            return new(Tr("записът е изключен"), Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
        var found = await ReadAsync($"""
            SELECT c.relkind::text, has_any_column_privilege(c.oid, 'INSERT, UPDATE') OR has_table_privilege(c.oid, 'DELETE'),
                c.relkind = 'r' AND EXISTS (SELECT 1 FROM pg_inherits i WHERE i.inhparent = c.oid)
            FROM {OneTable}
            """, reader => (Kind: reader.GetString(0), Allowed: reader.GetBoolean(1), Inherited: reader.GetBoolean(2)), lifetime.Token,
            [("schema", table.Schema), ("table", table.Name)]);
        if (found is not [var target])
            return new(Tr("няма я"), Tr("Таблицата вече не съществува."));
        if (target.Kind is "v" or "m")
            return new(Tr("изглед"), Tr("Изгледите са само за четене."));
        if (target.Kind == "f")
            return new(Tr("външна таблица"), Tr("Данните са на друг сървър и той може да не отмени записа при грешка."));
        if (!target.Allowed)
            return new(Tr("няма права"), Tr("Потребителят на тази връзка няма право да променя таблицата."));
        // За разлика от разделените таблици, при INHERITS ключът на родителя не важи за редовете от децата.
        if (target.Inherited)
            return new(Tr("наследена таблица"), Tr("Ключът на родителя не е общ за наследяващите го таблици. Отвори конкретната таблица за промяна."));
        if (!columns.Any(column => column.Primary))
            return new(Tr("няма ключ"), Tr("Таблицата няма първичен ключ или уникален индекс без NULL, затова един ред не може да се посочи еднозначно."));
        if (columns.Any(column => column.Primary && !PostgresRowWriter.IsComparable(column)))
            return new(Tr("неподдържан ключ"), Tr("Ключът е двоичен и не се поддържа при запис."));
        return WriteAccess.Full;
    }

    public override SqlStatement SaveStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => PostgresRowWriter.Save(table, columns, row);
    public override SqlStatement DeleteStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => PostgresRowWriter.Delete(table, columns, row);

    public override async Task WriteRowsAsync(SqlTable table, SqlColumn[] columns, RowBatch batch)
    {
        var token = lifetime.Token;
        batch.Prepare(row => PostgresRowWriter.Save(table, columns, row), row => PostgresRowWriter.Delete(table, columns, row));
        if ((await WriteAccessAsync(table, columns)).Reason is { } reason)
            throw new InvalidOperationException(reason);
        // Сървърът връща реда, както е записан: с новия ключ, стойностите по подразбиране и промените от тригери.
        var fields = " RETURNING " + string.Join(", ", columns.Select(column => Shown(column, Quote(column.Name), fullValues: true)));
        Dictionary<DemoRow, string?[]> saved = [];
        try
        {
            await using var connection = await OpenAsync(null, token, write: true);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await batch.RunAsync(new RowCommands
            {
                Save = async (row, statement) => saved[row] = await RowsAsync(statement, fields) is var rows && rows is [var values] ? values : throw Refused(rows.Count),
                Delete = async (_, statement) => (await RowsAsync(statement, " RETURNING 1")).Count,
                Finds = async statement => (await RowsAsync(statement, "")).Count > 0,
                Run = async sql =>
                {
                    await using var command = new NpgsqlCommand(sql, connection, transaction);
                    await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                },
                DependsOnOthers = error => error is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation or
                    PostgresErrorCodes.RestrictViolation or PostgresErrorCodes.ExclusionViolation },
                Refused = Refused
            });
            await batch.CommitAsync(() => transaction.CommitAsync(CancellationToken.None), error => error is PostgresException { SqlState: var state } &&
                !state.StartsWith("08", StringComparison.Ordinal) && !state.StartsWith("57", StringComparison.Ordinal));

            async Task<List<string?[]>> RowsAsync(SqlStatement statement, string returning)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = statement.Text + returning;
                command.AllResultTypesAreUnknown = true;
                foreach (var (name, value) in statement.Parameters)
                    command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Unknown) { Value = value ?? DBNull.Value });
                await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
                List<string?[]> rows = [];
                while (await reader.ReadAsync(token))
                    rows.Add(Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? null : Text(reader, index)).ToArray());
                return rows;
            }
        }
        catch (PostgresException error)
        {
            throw new InvalidOperationException(Explain(error, Tr("Нищо не е записано.")), error);
        }
        foreach (var row in batch.Saved)
            row.Accept(saved[row]);

        static InvalidOperationException Refused(int found) => new(found > 1 ? Tr("Ключът сочи към повече от един ред. Нищо не е записано.")
            : Tr("Редът е променен или изтрит от друга сесия, или тригер в базата е спрял операцията. Нищо не е записано."));
    }

    private static string Explain(PostgresException error, string unchanged)
    {
        var reason = error.SqlState switch
        {
            PostgresErrorCodes.UniqueViolation => Tr("В уникална колона има повтаряща се стойност."),
            PostgresErrorCodes.ForeignKeyViolation => Tr("Има ред, свързан с друга таблица, и връзката би се нарушила."),
            PostgresErrorCodes.NotNullViolation => Tr($"Колоната {error.ColumnName} не допуска NULL."),
            PostgresErrorCodes.InsufficientPrivilege => Tr("Потребителят няма нужното право."),
            PostgresErrorCodes.LockNotAvailable => Tr("Данните се ползват от друга сесия."),
            PostgresErrorCodes.DependentObjectsStillExist => Tr("Други обекти в базата зависят от това."),
            PostgresErrorCodes.DuplicateTable => Tr("Вече има таблица, изглед или индекс с това име в схемата."),
            PostgresErrorCodes.DuplicateDatabase => Tr("Вече има база с това име."),
            PostgresErrorCodes.DuplicateSchema => Tr("Вече има схема с това име."),
            PostgresErrorCodes.InvalidForeignKey => Tr("Колоните в свързаната таблица трябва да са неин първичен ключ или уникален индекс."),
            PostgresErrorCodes.ObjectInUse => Tr("Базата се ползва от друга връзка."),
            _ => ""
        };
        return string.Join(" ", new[] { reason, error.MessageText.TrimEnd('.') + ".", error.Detail, unchanged }
            .Where(text => !string.IsNullOrEmpty(text)));
    }

    /// <param name="queryIn">Схемата за заявка от SQL таба. Тя е в отделна сесия, която не се връща за друга работа.</param>
    private async Task<NpgsqlConnection> OpenAsync(string? queryIn, CancellationToken token, bool write = false, bool transfer = false)
    {
        var connection = new NpgsqlConnection(queryIn is null && !transfer ? connectionString
            : new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, CommandTimeout = transfer ? 0 : 15 }.ConnectionString).Named(Name);
        try
        {
            await connection.OpenAsync(token);
            await using var setup = connection.CreateCommand();
            // С public накрая се намират и функциите от разширенията, които обикновено са там.
            setup.CommandText = (write ? "SET default_transaction_read_only = off; SET lock_timeout = '10s'; " : "SET default_transaction_read_only = on; ") +
                "SET standard_conforming_strings = on; " +
                "SET DateStyle = 'ISO'; SET bytea_output = 'hex'" +
                (queryIn is null ? "" : $"; SET search_path = {Quote(queryIn)}, public");
            // По-старите сървъри иначе съкращават числата с плаваща запетая и сравнението при запис не ги намира.
            if (connection.PostgreSqlVersion.Major < 12)
                setup.CommandText += "; SET extra_float_digits = 3";
            await setup.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<List<T>> ReadAsync<T>(string sql, Func<NpgsqlDataReader, T> read, CancellationToken token,
        (string Name, object Value)[]? parameters = null, int timeout = 15)
    {
        await using var connection = await OpenAsync(null, token);
        return await ReadAsync(connection, sql, read, token, parameters, timeout);
    }

    public static async Task<List<T>> ReadAsync<T>(NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> read, CancellationToken token,
        (string Name, object Value)[]? parameters = null, int timeout = 15)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeout;
        foreach (var (name, value) in parameters ?? [])
            command.Parameters.AddWithValue(name, value);
        List<T> rows = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        while (await reader.ReadAsync(token))
            rows.Add(read(reader));
        return rows;
    }

    protected override bool IsNumeric(DbDataReader reader, int index) =>
        ((NpgsqlDataReader)reader).GetPostgresType(index).Name is
            "smallint" or "integer" or "bigint" or "numeric" or "real" or "double precision";

    protected override string? Text(DbDataReader reader, int index)
    {
        var value = reader.GetString(index);
        return ((NpgsqlDataReader)reader).GetPostgresType(index).Name switch
        {
            "bytea" when value.StartsWith("\\x", StringComparison.Ordinal) => $"[{(value.Length - 2) / 2} bytes]",
            "boolean" => value == "t" ? "true" : "false",
            _ => value
        };
    }

    private static string Quote(string identifier) => SqlDialect.Postgres.Quote(identifier);
}
