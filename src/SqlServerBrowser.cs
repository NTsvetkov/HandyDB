using System.Data.Common;
using System.Globalization;
using System.Net;
using Microsoft.Data.SqlClient;

namespace HandyDb;

/// <summary>
/// Преглед на Microsoft SQL Server, запис на редове и структура. Както при PostgreSQL, всяка база в дървото е отделен обект със свои схеми и свой адрес.
/// SQL Server няма сесия само за четене, затова заявките от SQL таба се проверяват и вървят в транзакция, която винаги се отменя.
/// </summary>
internal sealed partial class SqlServerBrowser : SqlBrowser
{
    private readonly SqlServerBrowser? server;
    // Сменя се само заедно с паролата на собствения вход.
    private string connectionString;
    private readonly string database;
    private readonly CancellationTokenSource lifetime;
    private readonly Dictionary<string, SqlServerBrowser> opened = [];
    private string defaultSchema = "dbo";

    /// <param name="host">Може да е с име на инстанция: сървър\SQLEXPRESS. Тогава портът я намира само ако не е обичайният.</param>
    /// <param name="user">Празно влиза с профила в Windows.</param>
    /// <param name="database">Празно е базата по подразбиране за потребителя.</param>
    public SqlServerBrowser(string name, string host, uint port, string user, string password, string database,
        bool trustCertificate = false, bool allowWrites = false) : base(name, allowWrites)
    {
        this.database = database.Trim();
        lifetime = new CancellationTokenSource();
        var local = IsLocal(host);
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = Address(host, port), InitialCatalog = this.database, ApplicationName = "Handy DB",
            // Връзката винаги е криптирана. На този компютър сертификатът няма от какво да пази.
            Encrypt = SqlConnectionEncryptOption.Mandatory, TrustServerCertificate = trustCertificate || local,
            // LocalDB се стартира едва при първото влизане.
            ConnectTimeout = local ? 15 : 5, CommandTimeout = 15
        };
        if (user.Length == 0)
            builder.IntegratedSecurity = true;
        else
            (builder.UserID, builder.Password) = (user, password);
        connectionString = builder.ConnectionString;
    }

    private SqlServerBrowser(SqlServerBrowser server, string database) : base($"{server.Name} / {database}", server.AllowWrites)
    {
        this.server = server;
        this.database = database;
        lifetime = server.lifetime;
        connectionString = new SqlConnectionStringBuilder(server.connectionString) { InitialCatalog = database }.ConnectionString;
    }

    // Без изричен порт инстанцията се намира по име, а локалният сървър работи и с изключен TCP/IP.
    public static string Address(string host, uint port) =>
        port == 1433 && (host.Contains('\\') || host is "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase)) ? host : $"{host},{port}";

    public static bool IsLocal(string host)
    {
        var machine = host.Split('\\')[0];
        return machine is "." || new[] { "localhost", "(local)", "(localdb)", Environment.MachineName }.Contains(machine, StringComparer.OrdinalIgnoreCase) ||
            IPAddress.TryParse(machine, out var address) && IPAddress.IsLoopback(address);
    }

    public override SqlDialect Dialect => SqlDialect.SqlServer;
    public override SqlBrowser Connection => server ?? this;
    public override bool SearchesUnopened => false;
    public override bool HasContainerSchema => server is not null;
    public override string Title(string schema) => $"{database}.{schema}";

    // Схемата за имената без схема е свойство на потребителя и не може да се смени за една сесия.
    public override string QuerySchema(string schema) => defaultSchema;

    public override Task TestAsync() => ReadAsync("SELECT 1", reader => reader.GetInt32(0));

    public override void Disconnect()
    {
        lifetime.Cancel();
        foreach (var browser in opened.Values.Append(this))
        {
            using var connection = new SqlConnection(browser.connectionString);
            SqlConnection.ClearPool(connection);
        }
    }

    public override bool NeedsPassword(DbException error) => error is SqlException { Number: 18456 } &&
        !new SqlConnectionStringBuilder(connectionString).IntegratedSecurity;

    public override async Task<NavigationNode> DiscoverAsync()
    {
        // Системните бази се показват само ако връзката е направо към някоя от тях.
        var names = await ReadAsync("""
            SELECT name FROM sys.databases
            WHERE state = 0 AND HAS_DBACCESS(name) = 1 AND (name NOT IN ('master', 'tempdb', 'model', 'msdb') OR name = @database)
            ORDER BY name
            """, reader => reader.GetString(0), parameters: ("@database", database));
        return new NavigationNode(Name, Children: names.Select(name =>
        {
            if (!opened.TryGetValue(name, out var browser))
                opened[name] = browser = new SqlServerBrowser(this, name);
            return new NavigationNode(name, Database: browser);
        }).ToArray());
    }

    public override async Task<NavigationNode[]> SchemaNodesAsync()
    {
        // Над 16384 са схемите на вградените роли, например db_owner.
        var schemas = await ReadAsync("""
            SELECT name, CAST(CASE WHEN name = SCHEMA_NAME() THEN 1 ELSE 0 END AS bit) FROM sys.schemas
            WHERE schema_id < 16384 AND name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest') ORDER BY name
            """, reader => (Name: reader.GetString(0), Default: reader.GetBoolean(1)));
        defaultSchema = schemas.FirstOrDefault(schema => schema.Default).Name ?? "dbo";
        var contents = await ContentsAsync();
        Databases = schemas.Select(schema => schema.Name).ToArray();
        return Databases.Select(name => new NavigationNode(name, Children: contents(name), SqlSchema: new SqlSchema(this, name))).ToArray();
    }

    private const string Tables = "sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id AND o.type IN ('U', 'V') AND o.is_ms_shipped = 0";
    private const string OneTable = Tables + " AND s.name = @schema AND o.name = @table";

    public override async Task<ILookup<string, NavigationNode>> TableNodesAsync(string? schema = null) =>
        (await ReadAsync($"SELECT s.name, o.name FROM {Tables} WHERE @schema = '' OR s.name = @schema ORDER BY s.name, o.name",
            reader => new SqlTable(this, reader.GetString(0), reader.GetString(1)), parameters: ("@schema", schema ?? "")))
        .ToLookup(table => table.Schema, table => new NavigationNode(table.Name, LiveTable: table));

    public override async Task<IReadOnlyList<SqlTableSummary>> SummariesAsync(string schema, bool details, CancellationToken cancellationToken) =>
        // Броят и размерът са от каталога на сървъра, без да се четат редовете.
        await ReadAsync($"""
            SELECT o.name, CAST(CASE WHEN o.type = 'V' THEN 1 ELSE 0 END AS bit),
                {(details ? "(SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id < 2)" : "CAST(NULL AS bigint)")},
                {(details ? """
                    (SELECT SUM(a.total_pages) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id
                    WHERE p.object_id = o.object_id)
                    """ : "CAST(NULL AS bigint)")}
            FROM {Tables} WHERE s.name = @schema ORDER BY o.name
            """, reader => new SqlTableSummary(new SqlTable(this, schema, reader.GetString(0)), reader.GetBoolean(1), Tr("таблица"),
                reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), Approximate: true),
            cancellationToken, 120, ("@schema", schema));

    public override async Task<IReadOnlyList<SqlTableInfo>> TablesAsync(string schema) =>
        (await ReadAsync($"""
            SELECT o.name, c.name, t.name, t.is_user_defined, c.max_length, c.precision, c.scale
            FROM {Tables} JOIN sys.columns c ON c.object_id = o.object_id JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE s.name = @schema ORDER BY o.name, c.column_id
            """, reader => (Table: reader.GetString(0), Column: reader.GetString(1), Type: reader.GetBoolean(3) ? reader.GetString(2)
                : TypeText(reader.GetString(2), reader.GetInt16(4), reader.GetByte(5), reader.GetByte(6))), parameters: ("@schema", schema)))
        .GroupBy(item => item.Table).Select(table => new SqlTableInfo(table.Key, table.Select(item => (item.Column, item.Type)).ToArray())).ToArray();

    /// <summary>Типът, както се пише в CREATE TABLE. Дължината в каталога е в байтове, а -1 е max.</summary>
    public static string TypeText(string type, int length, int precision, int scale) => type switch
    {
        "nvarchar" or "nchar" => $"{type}({(length < 0 ? "max" : length / 2)})",
        "varchar" or "char" or "varbinary" or "binary" => $"{type}({(length < 0 ? "max" : length)})",
        "decimal" or "numeric" => $"{type}({precision},{scale})",
        "datetime2" or "datetimeoffset" or "time" => $"{type}({scale})",
        // Векторът заема по 4 байта за число и 8 за заглавието.
        "vector" => $"vector({(length - 8) / 4})",
        _ => type
    };

    public override async Task<SqlColumn[]> ColumnsAsync(SqlTable table)
    {
        // Без право да се вижда дефиницията тя е NULL.
        var checks = await ReadAsync($"""
            SELECT k.definition FROM {OneTable} JOIN sys.check_constraints k ON k.parent_object_id = o.object_id
            WHERE k.is_disabled = 0 AND k.definition IS NOT NULL ORDER BY k.object_id
            """, reader => reader.GetString(0), parameters: [("@schema", table.Schema), ("@table", table.Name)]);
        // Собственият тип се показва като този, върху който е направен. Без първичен ключ редът се намира по уникален индекс без NULL.
        return (await ReadAsync($"""
            SELECT c.name, CASE WHEN t.is_assembly_type = 1 AND t.is_user_defined = 1 THEN 'clr' ELSE COALESCE(b.name, t.name) END,
                CAST(CASE WHEN i.column_id IS NULL THEN 0 ELSE 1 END AS bit), CAST(c.is_nullable AS bit), CAST(c.is_computed AS bit),
                CAST(c.is_identity AS bit), COALESCE(OBJECT_DEFINITION(c.default_object_id), CASE WHEN c.default_object_id <> 0 THEN '?' ELSE '' END),
                CAST(c.max_length AS int)
            FROM {OneTable}
            JOIN sys.columns c ON c.object_id = o.object_id
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.types b ON b.user_type_id = t.system_type_id
            OUTER APPLY (
                SELECT TOP 1 i.index_id FROM sys.indexes i
                WHERE i.object_id = o.object_id AND i.is_unique = 1 AND i.has_filter = 0 AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND NOT EXISTS (
                    SELECT 1 FROM sys.index_columns k JOIN sys.columns n ON n.object_id = k.object_id AND n.column_id = k.column_id
                    WHERE k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal > 0 AND n.is_nullable = 1)
                ORDER BY i.is_primary_key DESC, i.index_id
            ) u
            LEFT JOIN sys.index_columns i ON i.object_id = o.object_id AND i.index_id = u.index_id AND i.column_id = c.column_id AND i.key_ordinal > 0
            ORDER BY c.column_id
            """, reader =>
            {
                var (type, primary, fallback) = (reader.GetString(1), reader.GetBoolean(2), reader.GetString(6));
                var generated = new[] { "newid()", "newsequentialid()", "NEXT VALUE FOR" }.Any(text => fallback.Contains(text, StringComparison.OrdinalIgnoreCase));
                return new SqlColumn(reader.GetString(0), type, primary, reader.GetBoolean(3),
                    reader.GetBoolean(4) || type == "timestamp" ? SqlServerRowWriter.Computed
                        : reader.GetBoolean(5) ? primary ? SqlServerRowWriter.ServerKey : SqlServerRowWriter.Computed
                        : primary && generated ? SqlServerRowWriter.ServerKey : fallback.Length > 0 ? SqlServerRowWriter.HasDefault : "")
                {
                    // Сървърът пази IN (…) като поредица от OR в обратен ред.
                    Choices = AllowedValues.FromChecks(checks, reader.GetString(0), brackets: true)?.Reverse().ToArray(),
                    Short = type is "varchar" or "nvarchar" && reader.GetInt32(7) > 0
                };
            }, parameters: [("@schema", table.Schema), ("@table", table.Name)])).ToArray();
    }

    public static bool IsNumeric(string type) => type is "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or
        "smallmoney" or "float" or "real";

    public static bool IsBinary(string type) => type is "binary" or "varbinary" or "image" or "timestamp" or "rowversion";

    public override Column Describe(SqlColumn column) => new(column.Name, column.Nullable, !SqlServerRowWriter.CanWrite(column),
        column.Type is "nvarchar" or "varchar" or "text" or "ntext" or "xml" or "json" && column.Choices is null, Numeric: IsNumeric(column.Type))
    {
        Date = column.Type switch
        {
            "date" => DateKind.Date, "datetime" or "datetime2" or "smalldatetime" => DateKind.Moment, "datetimeoffset" => DateKind.OffsetMoment, _ => DateKind.None
        },
        Choices = column.Choices, Short = column.Short
    };

    public override Task<SqlPage> PageAsync(SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, int size, long offset, SqlFilterGroup? filters, bool fullValues = false) => UseAsync(async (connection, token) =>
    {
        await using var command = connection.CreateCommand();
        SelectRows(command, table, columns, sort, descending, filters, fullValues);
        // Без подредба SQL Server не позволява OFFSET.
        command.CommandText += (sort is null && !columns.Any(column => column.Primary) ? " ORDER BY (SELECT NULL)" : "") +
            " OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY";
        command.Parameters.AddWithValue("@limit", size + 1);
        command.Parameters.AddWithValue("@offset", offset);
        return await ReadPageAsync(command, columns.Length, size, token);
    });

    private static void SelectRows(SqlCommand command, SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, SqlFilterGroup? filters, bool fullValues)
    {
        List<string> order = [];
        if (sort is int sortIndex)
            order.Add((HasOrder(columns[sortIndex]) ? Field(columns[sortIndex]) : AsText(columns[sortIndex])) + (descending ? " DESC" : " ASC"));
        order.AddRange(columns.Where((column, i) => column.Primary && i != sort).Select(column => Field(column) + " ASC"));
        command.CommandText = $"SELECT {string.Join(", ", columns.Select(column => Shown(column, fullValues)))} FROM {Target(table)} AS t" +
            Where(command, columns, filters) + (order.Count > 0 ? $" ORDER BY {string.Join(", ", order)}" : "");
    }

    // Големите двоични данни се броят, без да се четат.
    private static string Shown(SqlColumn column, bool fullValues) => (IsBinary(column.Type)
        ? $"'[' + CAST(DATALENGTH({Field(column)}) AS varchar(20)) + ' bytes]'"
        : !HasOrder(column) || column.Type == "hierarchyid" ? fullValues ? AsText(column) : $"LEFT({AsText(column)}, 400)"
        : !fullValues && column.Type is "nvarchar" or "varchar" ? $"LEFT({Field(column)}, 400)" : Field(column)) + $" AS {Quote(column.Name)}";

    private static string Field(SqlColumn column) => "t." + Quote(column.Name);

    // За тези типове SQL Server няма подредба и сравнение, затова се ползва изписаната стойност.
    private static bool HasOrder(SqlColumn column) => column.Type is not
        ("text" or "ntext" or "image" or "xml" or "json" or "vector" or "geography" or "geometry" or "clr");

    private static string AsText(SqlColumn column) => AsText(column, Field(column));

    public static string AsText(SqlColumn column, string field) => column.Type switch
    {
        "clr" or "geography" or "geometry" or "hierarchyid" => $"{field}.ToString()",
        "binary" or "varbinary" or "image" or "timestamp" => $"CONVERT(nvarchar(max), CAST({field} AS varbinary(max)), 1)",
        "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "time" => $"CONVERT(nvarchar(max), {field}, 121)",
        "money" or "smallmoney" => $"CONVERT(nvarchar(max), {field}, 2)",
        _ => $"CAST({field} AS nvarchar(max))"
    };

    private static string Where(SqlCommand command, SqlColumn[] columns, SqlFilterGroup? filters)
    {
        if (filters is not { Conditions.Count: > 0 })
            return "";
        var clauses = filters.Conditions.Select((filter, index) =>
        {
            var column = columns[filter.Column];
            var name = Field(column);
            if (filter.Operator is FilterOperator.IsNull or FilterOperator.IsNotNull)
                return filter.Operator == FilterOperator.IsNull ? $"{name} IS NULL" : $"{name} IS NOT NULL";

            object value = filter.Value;
            if (filter.Operator == FilterOperator.Contains)
            {
                // Без разлика между главни и малки букви, каквато и да е подредбата на колоната.
                name = AsText(column) + " COLLATE Latin1_General_100_CI_AS";
                var part = IsNumeric(column.Type) ? filter.Value.Replace(NumberText.Separator, ".") : filter.Value;
                value = "%" + part.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%";
            }
            else if (IsNumeric(column.Type))
            {
                // Число с над 28 цифри не се побира точно в decimal на .NET, затова се подава отделно.
                value = (column.Type is "decimal" or "numeric" ? Exact(filter.Value) : null) ?? (object?)(NumberText.TryParse(filter.Value, out var number) ? number : null) ??
                    throw new FormatException(Tr($"Въведи валидна числова стойност за филтъра. Десетичният знак е „{NumberText.Separator}“."));
            }
            // Текстът се чете от сървъра като типа на колоната: дата, uuid, време.
            else if (!HasOrder(column) || IsBinary(column.Type) || column.Type == "sql_variant")
                name = AsText(column);
            command.Parameters.AddWithValue($"@filter{index}", value);
            return filter.Operator switch
            {
                FilterOperator.Equal => $"{name} = @filter{index}",
                FilterOperator.Contains => $"{name} LIKE @filter{index} ESCAPE '\\'",
                FilterOperator.Greater => $"{name} > @filter{index}",
                FilterOperator.Less => $"{name} < @filter{index}",
                _ => throw new ArgumentOutOfRangeException(nameof(filters))
            };
        });
        return " WHERE (" + filters.Join(clauses) + ")";
    }

    private static object? Exact(string value)
    {
        try
        {
            return System.Data.SqlTypes.SqlDecimal.Parse(NumberText.Normalize(value).Trim());
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return null;
        }
    }

    public override Task<long> CountAsync(SqlTable table, SqlColumn[] columns, SqlFilterGroup? filters, CancellationToken cancellationToken) =>
        UseAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 120;
            command.CommandText = $"SELECT COUNT_BIG(*) FROM {Target(table)} AS t" + Where(command, columns, filters);
            return (long)(await command.LoggedAsync(run => run.ExecuteScalarAsync(token)))!;
        }, cancellationToken);

    public override async Task<long?> EstimateAsync(SqlTable table, CancellationToken cancellationToken) =>
        (await ReadAsync($"SELECT SUM(p.rows) FROM {OneTable} JOIN sys.partitions p ON p.object_id = o.object_id AND p.index_id < 2",
            reader => reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0), cancellationToken, parameters: [("@schema", table.Schema), ("@table", table.Name)])).Single();

    public override Task<long> ExportAsync(SqlTable table, SqlColumn[] columns, int? sort, bool descending,
        SqlFilterGroup? filters, char delimiter, string path, IProgress<long> progress, CancellationToken cancellationToken) =>
        UseAsync(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            SelectRows(command, table, columns, sort, descending, filters, fullValues: true);
            return await WriteCsvAsync(command, delimiter, path, progress, token);
        }, cancellationToken);

    public override Task<SqlQueryResult> QueryAsync(string schema, string sql, CancellationToken cancellationToken) =>
        RunQueryAsync(sql, ReadQueryAsync, cancellationToken);

    public override async Task<SqlTable?> SourceAsync(string schema, SqlName? owner, SqlName table, Func<string, Task<IReadOnlyList<SqlTableInfo>>> tables)
    {
        // Без схема сървърът търси в тази на потребителя и после в dbo, а не в схемата на таба.
        var found = await ReadAsync("SELECT OBJECT_SCHEMA_NAME(OBJECT_ID(@name)), OBJECT_NAME(OBJECT_ID(@name))", reader => (Schema: InfoText(reader, 0), Name: InfoText(reader, 1)),
            lifetime.Token, parameters: ("@name", (owner is null ? "" : Quote(owner.Text) + ".") + Quote(table.Text)));
        return found is [{ Schema: { } place, Name: { } name }] && (await tables(place)).Any(item => item.Name == name) ? new(this, place, name) : null;
    }

    public override Task<long> ExportAsync(string schema, string sql, char delimiter, string path, IProgress<long> progress,
        CancellationToken cancellationToken) =>
        RunQueryAsync(sql, (command, token) => WriteCsvAsync(command, delimiter, path, progress, token), cancellationToken);

    private Task<T> RunQueryAsync<T>(string sql, Func<SqlCommand, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        ReadOnlySql.ValidateSqlServer(sql);
        return UseAsync(async (connection, token) =>
        {
            // Никога не се потвърждава.
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using var ending = new TransactionEnd(transaction);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            return await read(command, token);
        }, cancellationToken, query: true);
    }

    public override async Task<WriteAccess> WriteAccessAsync(SqlTable table, SqlColumn[] columns)
    {
        if (!AllowWrites)
            return new(Tr("записът е изключен"), Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
        var found = await ReadAsync($"""
            SELECT CAST(CASE WHEN o.type = 'V' THEN 1 ELSE 0 END AS bit), CAST(CASE WHEN EXISTS (
                SELECT 1 FROM sys.fn_my_permissions(@full, 'OBJECT') WHERE permission_name IN ('INSERT', 'UPDATE', 'DELETE')) THEN 1 ELSE 0 END AS bit),
                CAST(CASE WHEN DATABASEPROPERTYEX(DB_NAME(), 'Updateability') = 'READ_ONLY' THEN 1 ELSE 0 END AS bit)
            FROM {OneTable}
            """, reader => (View: reader.GetBoolean(0), Allowed: reader.GetBoolean(1), Closed: reader.GetBoolean(2)),
            parameters: [("@schema", table.Schema), ("@table", table.Name), ("@full", Target(table))]);
        if (found is not [var target])
            return new(Tr("няма я"), Tr("Таблицата вече не съществува."));
        if (target.View)
            return new(Tr("изглед"), Tr("Изгледите са само за четене."));
        if (target.Closed)
            return new(Tr("базата е само за четене"), Tr("Базата е отбелязана на сървъра като само за четене."));
        if (!target.Allowed)
            return new(Tr("няма права"), Tr("Потребителят на тази връзка няма право да променя таблицата."));
        if (!columns.Any(column => column.Primary))
            return new(Tr("няма ключ"), Tr("Таблицата няма първичен ключ или уникален индекс без NULL, затова един ред не може да се посочи еднозначно."));
        if (columns.Any(column => column.Primary && !SqlServerRowWriter.IsComparable(column)))
            return new(Tr("неподдържан ключ"), Tr("Ключът е двоичен или sql_variant и не се поддържа при запис."));
        return WriteAccess.Full;
    }

    public override SqlStatement SaveStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => SqlServerRowWriter.Save(table, columns, row);
    public override SqlStatement DeleteStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => SqlServerRowWriter.Delete(table, columns, row);

    public override async Task WriteRowsAsync(SqlTable table, SqlColumn[] columns, RowBatch batch)
    {
        var unchanged = Tr("Нищо не е записано.");
        // Ключовете минават през таблица в паметта, защото при тригер сървърът не връща OUTPUT направо.
        var key = columns.Where(column => column.Primary).ToArray();
        var output = $"\nOUTPUT {string.Join(", ", key.Select(column => column.Type == "hierarchyid" ? $"inserted.{Quote(column.Name)}.ToString()" : $"inserted.{Quote(column.Name)}"))} INTO @handy_keys";
        var names = key.Select((_, i) => $"key{i}").ToArray();
        batch.Prepare(row => SqlServerRowWriter.Save(table, columns, row, output), row => SqlServerRowWriter.Delete(table, columns, row));
        if ((await WriteAccessAsync(table, columns)).Reason is { } reason)
            throw new InvalidOperationException(reason);
        var saved = await UseAsync(async (connection, token) =>
        {
            Dictionary<DemoRow, string?[]> saved = [];
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using var ending = new TransactionEnd(transaction);
            await batch.RunAsync(new RowCommands
            {
                Save = async (row, statement) =>
                {
                    var keys = await RowsAsync(statement, $"DECLARE @handy_keys TABLE ({string.Join(", ", names.Select(name => name + " sql_variant"))});\n",
                        $"SELECT {string.Join(", ", names)} FROM @handy_keys");
                    saved[row] = await ReadAsync(row, keys is [var found] ? found : throw Refused(keys.Count));
                },
                Delete = async (_, statement) => int.Parse((await RowsAsync(statement, "", "SELECT @@ROWCOUNT AS key0"))[0][0]!, CultureInfo.InvariantCulture),
                Finds = async statement => (await RowsAsync(statement with { Text = "SELECT 1 AS key0" + statement.Text["SELECT 1".Length..] }, "", "")).Count > 0,
                Run = async sql =>
                {
                    await using var command = new SqlCommand(sql, connection, transaction);
                    await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                },
                // 547 е за външен ключ, но и за CHECK.
                DependsOnOthers = error => error is SqlException { Number: 547 or 2601 or 2627 },
                Refused = Refused,
                Mark = "SAVE TRANSACTION ", Back = "ROLLBACK TRANSACTION ", Release = ""
            });
            await batch.CommitAsync(() => transaction.CommitAsync(CancellationToken.None), error => error is SqlException { Class: < 20, Number: > 0 });
            return saved;

            // Връща само редовете с колона key0, защото тригер може да върне и свои преди нашите.
            async Task<List<string?[]>> RowsAsync(SqlStatement statement, string before, string after)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"SET NOCOUNT ON;\n{before}{statement.Text};\n{after}";
                foreach (var (name, value) in statement.Parameters)
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                List<string?[]> keys = [];
                await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
                do
                {
                    while (await reader.ReadAsync(token))
                        if (reader.GetName(0) == "key0")
                            keys.Add(Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? null : Text(reader, index)).ToArray());
                } while (await reader.NextResultAsync(token));
                return keys;
            }

            async Task<string?[]> ReadAsync(DemoRow row, string?[] keys)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"SELECT {string.Join(", ", columns.Select(column => Shown(column, fullValues: true)))} FROM {Target(table)} AS t " +
                    $"WHERE {string.Join(" AND ", key.Select((column, i) => $"{Field(column)} = @key{i}"))}";
                for (var i = 0; i < key.Length; i++)
                    command.Parameters.AddWithValue($"@key{i}", SqlServerRowWriter.Value(key[i], keys[i]) ?? throw new InvalidOperationException(Tr("Ключът е останал празен. Нищо не е записано.")));
                if ((await ReadPageAsync(command, columns.Length, 1, token)).Rows is not [var values])
                    throw new InvalidOperationException(Tr("Тригер в базата е преместил записания ред. Нищо не е записано."));
                // Сървърът подменя с „?“ знаците, които ги няма в кодировката на varchar, без да съобщи за грешка.
                foreach (var (i, entered) in row.Changes)
                    if (columns[i].Type is "varchar" or "char" or "text" && entered is not null && values[i] is { } stored && stored.Length >= entered.Length &&
                        entered.Where((sign, at) => sign != '?' && stored[at] == '?').Any())
                        throw new InvalidOperationException(Tr($"Колоната {columns[i].Name} е {columns[i].Type} и кодировката ѝ не побира всички знаци в текста. " +
                            $"За кирилица обикновено трябва nvarchar. Нищо не е записано."));
                return values;
            }
        }, unchanged: unchanged);
        foreach (var row in batch.Saved)
            row.Accept(saved[row]);

        InvalidOperationException Refused(int found) => new(found > 1 ? Tr($"Ключът сочи към повече от един ред. {unchanged}")
            : Tr($"Редът е променен или изтрит от друга сесия, или тригер в базата е спрял операцията. {unchanged}"));
    }

    /// <summary>Затваря транзакцията. При паднала връзка драйверът понякога хвърля NullReferenceException и така скрива истинската грешка.</summary>
    private readonly struct TransactionEnd(SqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await transaction.DisposeAsync();
            }
            catch (NullReferenceException)
            {
                // Връзката вече я няма и сървърът сам е отменил незавършеното.
            }
        }
    }

    /// <summary>Отваря връзка, изпълнява работата извън нишката на прозореца и обяснява честите грешки.</summary>
    /// <param name="query">Заявка от SQL таба. Тя върви с настройките на потребителя.</param>
    /// <param name="unchanged">Казва след грешка какво е останало непроменено.</param>
    private Task<T> UseAsync<T>(Func<SqlConnection, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default, bool query = false,
        string unchanged = "") =>
        Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            var token = linked.Token;
            var connected = false;
            try
            {
                await using var connection = new SqlConnection(connectionString).Named(Name);
                await connection.OpenAsync(token);
                connected = true;
                if (!query)
                {
                    // Иначе при потребител с български формат 2026-01-02 в datetime е 1 февруари.
                    await using var setup = connection.CreateCommand();
                    setup.CommandText = "SET DATEFORMAT ymd; SET LOCK_TIMEOUT 10000";
                    await setup.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                }
                return await work(connection, token);
            }
            catch (UnknownOutcomeException)
            {
                throw;
            }
            catch (Exception error) when (token.IsCancellationRequested && error is SqlException or InvalidOperationException)
            {
                // Прекъснатата команда идва като обикновена грешка от сървъра.
                throw new OperationCanceledException(Tr($"Прекъснато. {unchanged}").TrimEnd(), error, token);
            }
            catch (SqlException error) when (Explain(error, connected) is { } reason)
            {
                throw new InvalidOperationException($"{reason} {unchanged}".TrimEnd(), error);
            }
            catch (SqlException error) when (unchanged.Length > 0)
            {
                throw new InvalidOperationException($"{Refusal(error)}{error.Errors[0].Message} {unchanged}", error);
            }
        });

    /// <summary>Защо сървърът е отказал запис. След него идва и неговото съобщение.</summary>
    private static string Refusal(SqlException error) => error.Errors[0].Number switch
    {
        2601 or 2627 => Tr("В уникална колона има повтаряща се стойност. "),
        547 => Tr("Има ред, свързан с друга таблица, или ограничение, което не допуска стойността. "),
        515 => Tr("Колоната не допуска NULL. "),
        229 or 230 or 262 or 1088 or 3701 or 15247 => Tr("Потребителят няма нужното право или това вече не съществува. "),
        1801 or 2714 or 1913 => Tr("Вече има такова име. "),
        3702 => Tr("Базата се ползва в момента от друга програма. "),
        3725 or 3726 => Tr("Друга таблица сочи насам с външен ключ. Първо махни него. "),
        5074 or 4922 => Tr("Нещо друго още ползва колоната. "),
        1505 => Tr("Има повтарящи се стойности. "),
        2628 or 8152 => Tr("Текстът е по-дълъг от колоната. "),
        220 or 232 or 8115 => Tr("Числото не се събира в колоната. "),
        241 or 242 or 245 or 8114 or 8169 or 295 or 293 or 235 => Tr("Стойността не е от типа на колоната. "),
        15116 or 15118 or 15119 or 33062 or 33064 or 40630 or 40632 => Tr("Паролата е твърде слаба за правилата на сървъра. Нужни са поне 8 знака с букви, цифри и друг знак. "),
        15151 => Tr("Вече го няма или потребителят няма право да го променя. "),
        15434 => Tr("С този вход в момента има отворена връзка. "),
        1205 => Tr("Друга сесия промени същите данни едновременно. "),
        _ => ""
    };

    private static string? Explain(SqlException error, bool connected)
    {
        if (connected)
            return error.Number switch
            {
                -2 => Tr("Сървърът не отговори навреме. Заявката е тежка или таблицата е заключена от друга сесия."),
                1222 => Tr("Таблицата е заключена от друга сесия. Опитай пак след малко."),
                _ => null
            };
        // Непознат издател или друго име в сертификата.
        if (error.Number is -2146893019 or -2146762487 or -2146893022 || Causes(error).Any(cause => cause is System.Security.Authentication.AuthenticationException))
            return Tr("Сертификатът на сървъра не може да се провери. Така е при повечето сървъри в местна мрежа, защото SQL Server сам си издава сертификат. " +
                "Ако мрежата и сървърът са познати, включи „Приеми сертификата без проверка“.");
        return error.Class >= 20 || error.Number == -2
            ? Tr($"Сървърът не е намерен. Провери хоста и порта. При SQL Server Express хостът обикновено е сървър\\SQLEXPRESS, а за достъп от друг компютър трябва " +
                $"да са включени TCP/IP и SQL Server Browser. ({error.Message.ReplaceLineEndings(" ")})") : null;

        static IEnumerable<Exception> Causes(Exception? error)
        {
            for (; error is not null; error = error.InnerException)
                yield return error;
        }
    }

    private Task<List<T>> ReadAsync<T>(string sql, Func<SqlDataReader, T> read, CancellationToken cancellationToken = default, int timeout = 15,
        params (string Name, object Value)[] parameters) =>
        UseAsync((connection, token) => ReadAsync(connection, null, sql, read, token, timeout, parameters), cancellationToken);

    internal static async Task<List<T>> ReadAsync<T>(SqlConnection connection, SqlTransaction? transaction, string sql, Func<SqlDataReader, T> read,
        CancellationToken token, int timeout, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = timeout;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        List<T> rows = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        while (await reader.ReadAsync(token))
            rows.Add(read(reader));
        return rows;
    }

    protected override bool IsNumeric(DbDataReader reader, int index) => IsNumeric(reader.GetDataTypeName(index));

    protected override string? Text(DbDataReader reader, int index)
    {
        var type = reader.GetDataTypeName(index);
        // Типовете като geography идват с името на базата си: demo.sys.geography.
        if (IsBinary(type) || type.Contains('.'))
            return $"[{reader.GetBytes(index, 0, null, 0, 0)} bytes]";
        return type switch
        {
            // В decimal на .NET се събират само 28 от възможните 38 цифри.
            "decimal" or "numeric" => ((SqlDataReader)reader).GetSqlDecimal(index).ToString(),
            "date" => reader.GetDateTime(index).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => ValueText(reader.GetValue(index))
        };
    }

    // В sql_variant видът е на всяка стойност поотделно.
    private static string? ValueText(object value) => value switch
    {
        bool flag => flag ? "1" : "0",
        decimal money => money.ToString("0.00##", CultureInfo.InvariantCulture),
        DateTime moment => moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
        TimeSpan time => time.ToString(time.Ticks % TimeSpan.TicksPerSecond == 0 ? @"hh\:mm\:ss" : @"hh\:mm\:ss\.FFFFFFF", CultureInfo.InvariantCulture),
        Guid id => id.ToString().ToUpperInvariant(),
        byte[] bytes => $"[{bytes.Length} bytes]",
        double real => real.ToString("R", CultureInfo.InvariantCulture),
        float real => real.ToString("R", CultureInfo.InvariantCulture),
        IFormattable other => other.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    private static string Quote(string identifier) => SqlDialect.SqlServer.Quote(identifier);
    private static string Target(SqlTable table) => $"{Quote(table.Schema)}.{Quote(table.Name)}";
}
