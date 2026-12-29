using System.Data.Common;
using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace HandyDb;

/// <summary>Предложена промяна на таблица. Изпълнява се точно показаният текст.</summary>
internal sealed record TableChange(string From, string To, string Question, string Sql);

/// <summary>Част от редовете вече са в базата и не могат да се върнат.</summary>
internal sealed class PartialWriteException(int done, string message, Exception inner) : OutcomeException(message, inner)
{
    public int Done => done;
}

internal sealed partial class MySqlBrowser : SqlBrowser
{
    private string connectionString;
    private readonly RemoteCertificateValidationCallback? checkCertificate;
    private readonly CancellationTokenSource lifetime = new();

    public override SqlDialect Dialect => SqlDialect.MySql;

    public MySqlBrowser(string name, string host, uint port, string user, string password, bool allowWrites = false,
        ServerCertificate? certificate = null)
        : base(name, allowWrites)
    {
        certificate ??= ServerCertificate.Default;
        if (certificate.HasCa)
            checkCertificate = certificate.CheckAgainst(certificate.ReadCa());
        connectionString = new MySqlConnectionStringBuilder
        {
            Server = host, Port = port, UserID = user, Password = password,
            // Със собствен CA файл проверява checkCertificate, което драйверът ползва само при Required.
            SslMode = certificate.Off ? MySqlSslMode.Disabled : certificate.Unchecked(host) ? MySqlSslMode.Preferred : certificate.Trust || certificate.HasCa ? MySqlSslMode.Required
                : certificate.AnyName ? MySqlSslMode.VerifyCA : MySqlSslMode.VerifyFull,
            // Отворените връзки се делят по този текст. Така непроверена не се ползва там, където се иска проверка.
            ApplicationName = certificate.HasCa ? $"Handy DB {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(certificate.ToString())))[..8]}" : "Handy DB",
            // Без SSL MySQL 8 приема паролата само шифрована с ключа на сървъра.
            AllowPublicKeyRetrieval = certificate.Off,
            ConnectionTimeout = 5, DefaultCommandTimeout = 15, UseAffectedRows = false,
            // TINYINT(1) може да пази и други числа освен 0 и 1.
            TreatTinyAsBoolean = false,
            // Стойностите се показват точно както са в базата, включително дати 0000-00-00 и UUID с главни букви.
            AllowZeroDateTime = true, GuidFormat = MySqlGuidFormat.None
        }.ConnectionString;
    }

    private MySqlConnection Connect(string? address = null)
    {
        var connection = new MySqlConnection(address ?? connectionString).Named(Name);
        if (checkCertificate is not null)
            connection.RemoteCertificateValidationCallback = checkCertificate;
        return connection;
    }

    public override async Task TestAsync()
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.LoggedAsync(run => run.ExecuteScalarAsync(lifetime.Token));
    }

    public override void Disconnect()
    {
        lifetime.Cancel();
        using var connection = Connect();
        MySqlConnection.ClearPool(connection);
    }

    public override async Task<NavigationNode> DiscoverAsync()
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SCHEMA_NAME FROM information_schema.SCHEMATA
            WHERE SCHEMA_NAME NOT IN ('information_schema', 'performance_schema', 'mysql', 'sys')
            ORDER BY SCHEMA_NAME
            """;
        List<string> names = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(lifetime.Token));
        while (await reader.ReadAsync(lifetime.Token))
            names.Add(reader.GetString(0));

        Databases = names;
        return new NavigationNode(Name, Children: names
            .Select(name => new NavigationNode(name, SqlSchema: new SqlSchema(this, name))).ToArray());
    }

    /// <summary>Таблиците на една база или на всички, ако не е посочена.</summary>
    public override async Task<ILookup<string, NavigationNode>> TableNodesAsync(string? schema = null)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT TABLE_SCHEMA, TABLE_NAME
            FROM information_schema.TABLES
            WHERE {(schema is null ? "TABLE_SCHEMA NOT IN ('information_schema', 'performance_schema', 'mysql', 'sys')" : "TABLE_SCHEMA = @schema")}
              AND TABLE_TYPE IN ('BASE TABLE', 'VIEW')
            ORDER BY TABLE_SCHEMA, TABLE_NAME
            """;
        if (schema is not null)
            command.Parameters.AddWithValue("@schema", schema);
        List<SqlTable> tables = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(lifetime.Token));
        while (await reader.ReadAsync(lifetime.Token))
            tables.Add(new SqlTable(this, reader.GetString(0), reader.GetString(1)));
        return tables.ToLookup(table => table.Schema, table => new NavigationNode(table.Name, LiveTable: table));
    }

    /// <summary>Таблиците на базата. Без details идват само имената, защото за броя и размера сървърът отваря всяка таблица.</summary>
    public override async Task<IReadOnlyList<SqlTableSummary>> SummariesAsync(string schema, bool details, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = $"""
            SELECT TABLE_NAME, TABLE_TYPE{(details ? ", ENGINE, TABLE_ROWS, DATA_LENGTH + INDEX_LENGTH" : "")}
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = @schema AND TABLE_TYPE IN ('BASE TABLE', 'VIEW')
            ORDER BY TABLE_NAME
            """;
        command.Parameters.AddWithValue("@schema", schema);
        List<SqlTableSummary> tables = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(linked.Token));
        while (await reader.ReadAsync(linked.Token))
        {
            var item = new SqlTableSummary(new SqlTable(this, schema, reader.GetString(0)), reader.GetString(1) == "VIEW");
            long? Number(int index) => reader.IsDBNull(index) ? null : Convert.ToInt64(reader.GetValue(index), CultureInfo.InvariantCulture);
            var engine = details && !item.View && !reader.IsDBNull(2) ? reader.GetString(2) : "";
            // InnoDB не пази точния брой редове.
            tables.Add(details && !item.View
                ? item with { Engine = engine, Rows = Number(3), Bytes = Number(4), Approximate = engine == "InnoDB" } : item);
        }
        return tables;
    }

    public override async Task<IReadOnlyDictionary<string, long>?> TableCountsAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = "SELECT TABLE_SCHEMA, COUNT(*) FROM information_schema.TABLES GROUP BY TABLE_SCHEMA";
        Dictionary<string, long> counts = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(linked.Token));
        while (await reader.ReadAsync(linked.Token))
            counts[reader.GetString(0)] = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
        return counts;
    }

    public override async Task<SqlQueryResult> QueryAsync(string schema, string sql, CancellationToken cancellationToken)
    {
        sql = ReadOnlySql.ForMySql(sql);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        await using var connection = await OpenQueryAsync(schema, QueryRowLimit + 1, token);
        await using var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.Unspecified, isReadOnly: true, cancellationToken: token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await ReadQueryAsync(command, token);
    }

    /// <summary>Таблиците и колоните на базата, за дописване в SQL редактора.</summary>
    public override async Task<IReadOnlyList<SqlTableInfo>> TablesAsync(string schema)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = @schema
            ORDER BY TABLE_NAME, ORDINAL_POSITION
            """;
        command.Parameters.AddWithValue("@schema", schema);
        List<(string Table, string Column, string Type)> columns = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(lifetime.Token));
        while (await reader.ReadAsync(lifetime.Token))
            columns.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return columns.GroupBy(item => item.Table)
            .Select(table => new SqlTableInfo(table.Key, table.Select(item => (item.Column, item.Type)).ToArray())).ToArray();
    }

    private async Task<MySqlConnection> OpenQueryAsync(string schema, int? rowLimit, CancellationToken token)
    {
        var connection = Connect(new MySqlConnectionStringBuilder(connectionString)
        {
            Database = schema, Pooling = false, AllowLoadLocalInfile = false
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(token);
            await using var setup = connection.CreateCommand();
            setup.CommandText = "SET SESSION sql_mode = 'NO_BACKSLASH_ESCAPES'" +
                (rowLimit is { } limit ? $", sql_select_limit = {limit}" : "");
            await setup.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public override bool NeedsPassword(DbException error) => error is MySqlException { ErrorCode: MySqlErrorCode.AccessDenied };

    public override Column Describe(SqlColumn column) => new(column.Name, column.Nullable,
        !RowWriter.CanWrite(column), RowWriter.IsMultiline(column), Numeric: IsNumeric(column))
    {
        Date = column.Type switch { "date" => DateKind.Date, "datetime" or "timestamp" => DateKind.Moment, _ => DateKind.None },
        Choices = column.Choices, Many = column.Type == "set"
    };

    protected override bool IsNumeric(DbDataReader reader, int index) => IsNumeric(reader.GetFieldType(index));
    protected override string? Text(DbDataReader reader, int index) => Display((MySqlDataReader)reader, index);

    private static bool IsNumeric(Type type) => Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.Decimal ||
        type == typeof(MySqlDecimal);

    public static bool IsNumeric(SqlColumn column) => column.Type is "tinyint" or "smallint" or "mediumint" or
        "int" or "bigint" or "decimal" or "float" or "double" or "year";

    public override async Task<SqlColumn[]> ColumnsAsync(SqlTable table)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COLUMN_NAME, DATA_TYPE, COLUMN_KEY, IS_NULLABLE, EXTRA, COLUMN_TYPE
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
            ORDER BY ORDINAL_POSITION
            """;
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        List<SqlColumn> columns = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(lifetime.Token));
        while (await reader.ReadAsync(lifetime.Token))
            columns.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2) == "PRI", reader.GetString(3) == "YES", reader.GetString(4))
            {
                Choices = AllowedValues.FromType(reader.GetString(5))
            });
        return columns.ToArray();
    }

    /// <param name="exact">За показване и сравняване. Самият сървър изписва FLOAT само с 6 цифри.</param>
    private static string Field(SqlColumn column, bool fullValues, bool exact = true)
    {
        var name = Quote(column.Name);
        return column.Type switch
        {
            "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" =>
                $"CASE WHEN {name} IS NULL THEN NULL ELSE CONCAT('[', OCTET_LENGTH({name}), ' bytes]') END",
            "text" or "tinytext" or "mediumtext" or "longtext" or "json" or "varchar" or "char" when !fullValues =>
                $"LEFT({name}, 400)",
            "float" when exact => $"{name} + 0E0",
            _ => name
        };
    }

    // Иначе 21.1 от тип FLOAT би се видяло като 21.100000381469727.
    private static string?[] ShortFloats(SqlColumn[] columns, string?[] values)
    {
        for (var i = 0; i < columns.Length; i++)
            if (columns[i].Type == "float" && values[i] is { } text)
                values[i] = ((float)double.Parse(text, CultureInfo.InvariantCulture)).ToString("R", CultureInfo.InvariantCulture);
        return values;
    }

    public override async Task<SqlPage> PageAsync(SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, int size, long offset, SqlFilterGroup? filters, bool fullValues = false)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        SelectRows(command, table, columns, sort, descending, filters, fullValues);
        command.CommandText += " LIMIT @limit OFFSET @offset";
        command.Parameters.AddWithValue("@limit", size + 1);
        command.Parameters.AddWithValue("@offset", offset);
        var page = await ReadPageAsync(command, columns.Length, size, lifetime.Token);
        foreach (var row in page.Rows)
            ShortFloats(columns, row);
        return page;
    }

    private static void SelectRows(MySqlCommand command, SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, SqlFilterGroup? filters, bool fullValues, bool exact = true)
    {
        List<string> order = [];
        if (sort is int sortIndex)
            order.Add(Quote(columns[sortIndex].Name) + (descending ? " DESC" : " ASC"));
        order.AddRange(columns.Where((column, i) => column.Primary && i != sort)
            .Select(column => Quote(column.Name) + " ASC"));

        var fields = columns.Select(column => Field(column, fullValues, exact));
        command.CommandText = $"SELECT {string.Join(", ", fields)} FROM {Quote(table.Schema)}.{Quote(table.Name)}" +
            Where(command, columns, filters) + (order.Count > 0 ? $" ORDER BY {string.Join(", ", order)}" : "");
    }

    private static string Where(MySqlCommand command, SqlColumn[] columns, SqlFilterGroup? filters)
    {
        if (filters is { Conditions.Count: > 0 })
        {
            var clauses = filters.Conditions.Select((filter, index) =>
            {
                var column = columns[filter.Column];
                var name = Quote(column.Name);
                var parameter = $"@filter{index}";
                var clause = filter.Operator switch
                {
                    FilterOperator.Equal => $"{name} = {parameter}",
                    FilterOperator.Contains => $"LOCATE({parameter}, {name}) > 0",
                    FilterOperator.Greater => $"{name} > {parameter}",
                    FilterOperator.Less => $"{name} < {parameter}",
                    FilterOperator.IsNull => $"{name} IS NULL",
                    FilterOperator.IsNotNull => $"{name} IS NOT NULL",
                    _ => throw new ArgumentOutOfRangeException(nameof(filter))
                };
                if (filter.Operator is not (FilterOperator.IsNull or FilterOperator.IsNotNull))
                    command.Parameters.AddWithValue(parameter, FilterValue(column, filter));
                return clause;
            });
            return " WHERE (" + filters.Join(clauses) + ")";
        }
        return "";
    }

    /// <summary>Брой на редовете по филтъра. При голяма InnoDB таблица отнема време, затова не се чака при отваряне.</summary>
    public override async Task<long> CountAsync(SqlTable table, SqlColumn[] columns, SqlFilterGroup? filters, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = $"SELECT COUNT(*) FROM {Quote(table.Schema)}.{Quote(table.Name)}" + Where(command, columns, filters);
        return Convert.ToInt64(await command.LoggedAsync(run => run.ExecuteScalarAsync(linked.Token)), CultureInfo.InvariantCulture);
    }

    /// <summary>Приблизителният брой от сървъра, без да се четат редовете. Null при изглед.</summary>
    public override async Task<long?> EstimateAsync(SqlTable table, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TABLE_ROWS FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table";
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        return await command.LoggedAsync(run => run.ExecuteScalarAsync(linked.Token)) is { } rows and not DBNull
            ? Convert.ToInt64(rows, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Записва всички редове по филтъра, а не само показаната страница.</summary>
    public override async Task<long> ExportAsync(SqlTable table, SqlColumn[] columns, int? sort, bool descending,
        SqlFilterGroup? filters, char delimiter, string path, IProgress<long> progress, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        await using var command = connection.CreateCommand();
        SelectRows(command, table, columns, sort, descending, filters, fullValues: true, exact: false);
        return await WriteCsvAsync(command, delimiter, path, progress, linked.Token);
    }

    /// <summary>Изпълнява заявката отново, за да запише всички редове и целите стойности.</summary>
    public override async Task<long> ExportAsync(string schema, string sql, char delimiter, string path, IProgress<long> progress,
        CancellationToken cancellationToken)
    {
        sql = ReadOnlySql.ForMySql(sql);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenQueryAsync(schema, rowLimit: null, linked.Token);
        await using var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.Unspecified, isReadOnly: true, cancellationToken: linked.Token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await WriteCsvAsync(command, delimiter, path, progress, linked.Token);
    }

    /// <summary>Проверява дали таблицата може да се редактира и дали грешка отменя цялата операция.</summary>
    public override async Task<WriteAccess> WriteAccessAsync(SqlTable table, SqlColumn[] columns)
    {
        if (!AllowWrites)
            return new(Tr("записът е изключен"), Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
        if (!columns.Any(column => column.Primary))
            return new(Tr("няма първичен ключ"), Tr("Таблицата няма първичен ключ, затова един ред не може да се посочи еднозначно."));
        if (columns.Any(column => column.Primary && (!RowWriter.IsComparable(column) || column.Type == "float")))
            return new(Tr("неподдържан ключ"), Tr("Типът на първичния ключ не се поддържа при запис."));

        var engine = await EngineAsync(table);
        return engine switch
        {
            "InnoDB" => WriteAccess.Full,
            "MyISAM" or "Aria" => new(engine, Tr($"Таблицата е {engine} и сървърът не може да отменя записаното в нея. " +
                $"Бутонът „Разреши запис“ я отключва за този таб. От менюто ѝ в дървото можеш да я смениш на InnoDB."), WithoutRollback: true),
            null => new(Tr("изглед"), Tr("Изгледите и системните таблици са само за четене.")),
            _ => new(engine, Tr($"Записът не се поддържа за таблици {engine}."))
        };
    }

    public override SqlStatement SaveStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => RowWriter.Save(table, columns, row);
    public override SqlStatement DeleteStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => RowWriter.Delete(table, columns, row);

    public override async Task WriteRowsAsync(SqlTable table, SqlColumn[] columns, RowBatch batch)
    {
        var token = lifetime.Token;
        batch.Prepare(row => RowWriter.Save(table, columns, row), row => RowWriter.Delete(table, columns, row));
        await using var connection = await OpenForWriteAsync(table, columns, withoutRollback: false);
        await using var transaction = await connection.BeginTransactionAsync(token);
        Dictionary<DemoRow, string?[]> saved = [];
        var (sent, rollback) = (false, Rollback.Full);
        var commands = new RowCommands
        {
            Save = async (row, statement) =>
            {
                sent = true;
                saved[row] = await SaveOneAsync(connection, transaction, table, columns, row, statement, withoutRollback: false);
            },
            Delete = async (_, statement) =>
            {
                sent = true;
                await using var command = Command(connection, transaction, statement);
                return await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            },
            Finds = async statement =>
            {
                // Така се вижда последното състояние, а не това от началото на транзакцията.
                await using var command = Command(connection, transaction, statement with { Text = statement.Text + " FOR UPDATE" });
                return await command.LoggedAsync(run => run.ExecuteScalarAsync(token)) is not null;
            },
            Run = async sql =>
            {
                await using var command = new MySqlCommand(sql, connection, transaction);
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                // Второ минаване би повторило записаното от тригера.
                if (sql.StartsWith("ROLLBACK", StringComparison.Ordinal) && await CheckAsync(transaction) != Rollback.Full)
                    throw new InvalidOperationException(NotAffected);
            },
            DependsOnOthers = error => error is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry or MySqlErrorCode.RowIsReferenced or
                MySqlErrorCode.RowIsReferenced2 or MySqlErrorCode.NoReferencedRow or MySqlErrorCode.NoReferencedRow2 },
            Refused = _ => new InvalidOperationException(NotAffected)
        };
        try
        {
            await batch.RunAsync(commands);
        }
        catch (Exception error) when (sent && error is (MySqlException or InvalidOperationException or OperationCanceledException))
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await CheckAsync(null);
            }
            catch (Exception broken) when (broken is System.Data.Common.DbException or InvalidOperationException or IOException)
            {
                // Връзката я няма и сървърът сам отменя редовете, но предупреждението му вече не може да се прочете.
                rollback = (Rollback)Math.Max((int)rollback, (int)Rollback.Unconfirmed);
            }
            if (rollback == Rollback.Partial)
                throw new LeftoverException(error);
            if (rollback == Rollback.Unconfirmed)
                throw new UnconfirmedRollbackException(error);
            throw;
        }
        await batch.CommitAsync(() => transaction.CommitAsync(CancellationToken.None),
            error => error is MySqlException { SqlState: { } state } && !state.StartsWith("08", StringComparison.Ordinal));
        foreach (var row in batch.Saved)
            row.Accept(saved[row]);

        // Сървърът предупреждава, когато в отменената част е писано и в таблица без отмяна.
        async Task<Rollback> CheckAsync(MySqlTransaction? current)
        {
            var (listed, found) = (0L, Rollback.Full);
            await using (var command = new MySqlCommand("SHOW WARNINGS", connection, current))
            await using (var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(CancellationToken.None)))
                for (; await reader.ReadAsync(CancellationToken.None); listed++)
                    if (reader.GetInt32(1) == 1196)
                        found = Rollback.Partial;
            // При малък max_error_count сървърът брои предупрежденията, но не ги показва.
            await using var count = new MySqlCommand("SHOW COUNT(*) WARNINGS", connection, current);
            if (found == Rollback.Full && Convert.ToInt64(await count.LoggedAsync(run => run.ExecuteScalarAsync(CancellationToken.None)), CultureInfo.InvariantCulture) > listed)
                found = Rollback.Unconfirmed;
            return rollback = (Rollback)Math.Max((int)rollback, (int)found);
        }
    }

    private enum Rollback { Full, Unconfirmed, Partial }

    public override async Task SaveRowsAsync(SqlTable table, SqlColumn[] columns, DemoRow[] rows, bool withoutRollback = false)
    {
        if (!withoutRollback)
        {
            await base.SaveRowsAsync(table, columns, rows);
            return;
        }
        var statements = rows.Select(row => RowWriter.Save(table, columns, row)).ToArray();
        await using var connection = await OpenForWriteAsync(table, columns, withoutRollback);
        await using var transaction = await connection.BeginTransactionAsync(lifetime.Token);
        List<(DemoRow Row, string?[] Values)> saved = [];

        for (var index = 0; index < rows.Length; index++)
        {
            try
            {
                saved.Add((rows[index], await SaveOneAsync(connection, transaction, table, columns, rows[index], statements[index], withoutRollback)));
            }
            catch (Exception error) when (index > 0 && error is (MySqlException or InvalidOperationException))
            {
                Accept();
                throw new PartialWriteException(index, Tr($"Записани са {index} от {rows.Length} реда. Следващият спря: {error.Message}"), error);
            }
        }

        await transaction.CommitAsync(lifetime.Token);
        Accept();

        void Accept()
        {
            foreach (var (row, values) in saved)
                row.Accept(values);
        }
    }

    /// <summary>Записва реда и го връща, както е в базата.</summary>
    private async Task<string?[]> SaveOneAsync(MySqlConnection connection, MySqlTransaction transaction, SqlTable table, SqlColumn[] columns, DemoRow row,
        SqlStatement statement, bool withoutRollback)
    {
        var token = lifetime.Token;
        var insertedId = await ExecuteOneAsync(connection, transaction, statement);

        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        var keyConditions = Enumerable.Range(0, columns.Length).Where(i => columns[i].Primary).Select(i =>
        {
            read.Parameters.AddWithValue($"@key{i}",
                row.IsNew && columns[i].Extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase)
                    ? insertedId : RowWriter.Value(columns[i], row.Value(i)));
            return $"{Quote(columns[i].Name)} = @key{i}";
        });
        read.CommandText = $"SELECT {string.Join(", ", columns.Select(column => Field(column, fullValues: true)))} " +
            $"FROM {Quote(table.Schema)}.{Quote(table.Name)} WHERE {string.Join(" AND ", keyConditions)}";
        await using var reader = await read.LoggedAsync(run => run.ExecuteReaderAsync(token));
        if (!await reader.ReadAsync(token))
            throw new InvalidOperationException(withoutRollback
                ? Tr("Редът е изпратен, но после не беше намерен. Натисни „Обнови“ и провери таблицата.")
                : Tr("Записаният ред не беше намерен. Записът е отменен."));
        var actual = new string?[columns.Length];
        for (var i = 0; i < actual.Length; i++)
            if (!reader.IsDBNull(i))
                actual[i] = Display(reader, i);
        return ShortFloats(columns, actual);
    }

    public override async Task DeleteRowsAsync(SqlTable table, SqlColumn[] columns, DemoRow[] rows, bool withoutRollback = false)
    {
        if (!withoutRollback)
        {
            await base.DeleteRowsAsync(table, columns, rows);
            return;
        }
        var statements = rows.Select(row => RowWriter.Delete(table, columns, row)).ToArray();
        await using var connection = await OpenForWriteAsync(table, columns, withoutRollback);
        await using var transaction = await connection.BeginTransactionAsync(lifetime.Token);
        for (var index = 0; index < rows.Length; index++)
        {
            try
            {
                await ExecuteOneAsync(connection, transaction, statements[index]);
            }
            catch (Exception error) when (index > 0 && error is (MySqlException or InvalidOperationException))
            {
                throw new PartialWriteException(index, Tr($"Изтрити са {index} от {rows.Length} реда. Следващият спря: {error.Message}"), error);
            }
        }
        await transaction.CommitAsync(lifetime.Token);
    }

    private async Task<MySqlConnection> OpenForWriteAsync(SqlTable table, SqlColumn[] columns, bool withoutRollback)
    {
        var access = await WriteAccessAsync(table, columns);
        if (access.Reason is { } reason && !(withoutRollback && access.WithoutRollback))
            throw new InvalidOperationException(reason);
        return await OpenStrictAsync();
    }

    private async Task<MySqlConnection> OpenStrictAsync()
    {
        var connection = Connect();
        try
        {
            await connection.OpenAsync(lifetime.Token);
            await using var setup = connection.CreateCommand();
            // Без строг режим (например в XAMPP) сървърът тихо отрязва или подменя невалидни стойности.
            setup.CommandText = "SET SESSION sql_mode = 'STRICT_ALL_TABLES,NO_ENGINE_SUBSTITUTION'";
            await setup.LoggedAsync(run => run.ExecuteNonQueryAsync(lifetime.Token));
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task<string?> EngineAsync(SqlTable table)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ENGINE FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table AND TABLE_TYPE = 'BASE TABLE'
            """;
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        return await command.LoggedAsync(run => run.ExecuteScalarAsync(lifetime.Token)) as string;
    }

    /// <summary>Подготвя смяна на MyISAM или Aria с InnoDB и обратно, без да я изпълнява.</summary>
    public async Task<TableChange> PlanEngineChangeAsync(SqlTable table)
    {
        RequireWrites();
        var engine = await EngineAsync(table);
        if (engine is not ("InnoDB" or "MyISAM" or "Aria"))
            throw new InvalidOperationException(engine is null
                ? Tr("Това не е обикновена таблица и няма тип, който да се смени.")
                : Tr($"Смяна на типа {engine} не се поддържа."));

        var target = engine == "InnoDB" ? "MyISAM" : "InnoDB";
        if (engine == "InnoDB" && await HasForeignKeysAsync(table))
            throw new InvalidOperationException(Tr("Таблицата участва във външен ключ, а MyISAM не ги поддържа. Първо премахни ключа."));

        var effect = target == "InnoDB"
            ? Tr("След това грешка при запис на няколко реда ще отменя цялата операция.")
            : Tr("Сървърът вече няма да може да отменя записаното при грешка, а програмите, които разчитат на транзакции, ще загубят тази защита.");
        return new(engine, target, Tr($"Да сменя ли типа на {table.Schema}.{table.Name} от {engine} на {target}? {effect}\n\n" +
            $"Сървърът презаписва цялата таблица. При голяма таблица това трае дълго, иска свободно място на диска и записите " +
            $"в нея чакат. Преди промяна в жива база направи копие."),
            $"ALTER TABLE {Quote(table.Schema)}.{Quote(table.Name)} ENGINE = {target}");
    }

    private async Task<bool> HasForeignKeysAsync(SqlTable table)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM information_schema.KEY_COLUMN_USAGE
            WHERE REFERENCED_TABLE_NAME IS NOT NULL AND
                (TABLE_SCHEMA = @schema AND TABLE_NAME = @table OR
                 REFERENCED_TABLE_SCHEMA = @schema AND REFERENCED_TABLE_NAME = @table))
            """;
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        return Convert.ToInt64(await command.LoggedAsync(run => run.ExecuteScalarAsync(lifetime.Token)), CultureInfo.InvariantCulture) != 0;
    }

    public async Task ChangeEngineAsync(SqlTable table, TableChange change)
    {
        RequireWrites();
        if (await EngineAsync(table) != change.From)
            throw new InvalidOperationException(Tr("Типът на таблицата е сменен междувременно. Нищо не е изпълнено."));
        try
        {
            await ExecuteAlterAsync(change.Sql, lifetime.Token);
        }
        catch (MySqlException error)
        {
            // При прекъсната връзка само сървърът знае докъде е стигнал.
            string? engine;
            try
            {
                engine = await EngineAsync(table);
            }
            catch (MySqlException)
            {
                throw new InvalidOperationException(Tr($"{error.Message} Не е ясно дали промяната е приложена. Провери типа на таблицата."), error);
            }
            if (engine != change.To)
                throw new InvalidOperationException(Tr($"{error.Message} Таблицата остава {engine}."), error);
        }
    }

    private async Task ExecuteAlterAsync(string sql, CancellationToken token)
    {
        await using var connection = await OpenStrictAsync();
        await using var command = connection.CreateCommand();
        // Чакащ ALTER спира и всички следващи заявки към таблицата, затова чака кратко, ако тя е заета.
        command.CommandText = "SET SESSION lock_wait_timeout = 10";
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
        command.CommandText = sql;
        command.CommandTimeout = 0;
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
    }

    public override StructureRules Structure => StructureRules.MySql;

    public override async Task<TableStructure> StructureAsync(SqlTable table)
    {
        await using var connection = await OpenStrictAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET SESSION sql_quote_show_create = 1";
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(lifetime.Token));
        command.CommandText = $"SHOW CREATE TABLE {Quote(table.Schema)}.{Quote(table.Name)}";
        string sql;
        await using (var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(lifetime.Token)))
        {
            if (!await reader.ReadAsync(lifetime.Token) || reader.GetName(1) != "Create Table")
                throw new InvalidOperationException(Tr("Това е изглед. Структурата му се определя от неговата заявка."));
            sql = reader.GetString(1);
        }

        command.CommandText = """
            SELECT '', TABLE_COLLATION FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
            UNION ALL
            SELECT COLUMN_NAME, COLLATION_NAME FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table AND COLLATION_NAME IS NOT NULL
            """;
        command.Parameters.AddWithValue("@schema", table.Schema);
        command.Parameters.AddWithValue("@table", table.Name);
        Dictionary<string, string> collations = [];
        await using (var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(lifetime.Token)))
            while (await reader.ReadAsync(lifetime.Token))
                collations[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
        return MySqlStructure.Parse(sql, collations.GetValueOrDefault("", ""), collations);
    }

    public override async Task<IReadOnlyList<string>> CollationsAsync()
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        // По-новите MariaDB дават цялото име, например utf8mb4_uca1400_ai_ci, в отделна колона.
        command.CommandText = "SELECT * FROM information_schema.COLLATION_CHARACTER_SET_APPLICABILITY";
        SortedSet<string> names = new(StringComparer.Ordinal);
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(lifetime.Token));
        var column = Enumerable.Range(0, reader.FieldCount).FirstOrDefault(index => reader.GetName(index) == "FULL_COLLATION_NAME");
        while (await reader.ReadAsync(lifetime.Token))
            if (!reader.IsDBNull(column))
                names.Add(reader.GetString(column));
        return names.ToArray();
    }

    /// <summary>Търси текст, записан с друга кодировка от обявената. Преобразуването не го поправя.</summary>
    public override async Task<IReadOnlyList<string>> CheckTextAsync(SqlTable table, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        List<string> warnings = [];
        foreach (var column in columns)
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 30;
            command.CommandText = $"SELECT LEFT({Quote(column)}, 400) FROM {Quote(table.Schema)}.{Quote(table.Name)} " +
                $"WHERE OCTET_LENGTH(CONVERT({Quote(column)} USING utf8mb4)) > CHAR_LENGTH({Quote(column)}) LIMIT 200";
            try
            {
                await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(linked.Token));
                while (await reader.ReadAsync(linked.Token))
                {
                    if (MySqlStructure.WrongCharset(reader.GetString(0)) is not { } sample)
                        continue;
                    warnings.Add(Tr($"ВНИМАНИЕ: {column} съдържа текст, който изглежда записан с друга кодировка: „{sample}“. " +
                        $"Преобразуването няма да го поправи и може да затрудни поправката. По-добре откажи и първо го провери."));
                    break;
                }
            }
            catch (MySqlException error) when (error.ErrorCode is MySqlErrorCode.CommandTimeoutExpired or MySqlErrorCode.QueryInterrupted)
            {
                warnings.Add(Tr($"{column} е голяма и не е проверена за текст с объркана кодировка."));
            }
        }
        return warnings;
    }

    public async Task<string> DatabaseCollationAsync(string schema)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @schema";
        command.Parameters.AddWithValue("@schema", schema);
        return await command.LoggedAsync(run => run.ExecuteScalarAsync(lifetime.Token)) as string ?? "";
    }

    public Task ChangeDatabaseAsync(StructurePlan plan)
    {
        RequireWrites();
        return ExecuteAlterAsync(plan.Sql, lifetime.Token);
    }

    /// <summary>Подредбата за нова база. Старите сървъри са настроени на latin1, която не побира кирилица.</summary>
    public async Task<string> NewDatabaseCollationAsync(IReadOnlyList<string> collations)
    {
        await using var connection = Connect();
        await connection.OpenAsync(lifetime.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@GLOBAL.collation_server";
        var server = await command.LoggedAsync(run => run.ExecuteScalarAsync(lifetime.Token)) as string ?? "";
        return server.StartsWith("utf8mb4", StringComparison.Ordinal) ? server
            : new[] { "utf8mb4_unicode_ci", "utf8_unicode_ci" }.FirstOrDefault(collations.Contains) ?? server;
    }

    public async Task CreateDatabaseAsync(string schema, StructurePlan plan)
    {
        RequireWrites();
        try
        {
            await ExecuteAlterAsync(plan.Sql, lifetime.Token);
        }
        catch (MySqlException error) when (error.Number == 1007)
        {
            throw new InvalidOperationException(Tr($"Вече има база {schema}."), error);
        }
    }

    public override async Task<TableStructure> NewStructureAsync(string schema) =>
        new("", "InnoDB", "", "", await DatabaseCollationAsync(schema), [], [], [], []);

    public override async Task CreateTableAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        try
        {
            await ExecuteAlterAsync(plan.Sql, linked.Token);
        }
        catch (MySqlException error) when (error.Number == 1050)
        {
            throw new InvalidOperationException(Tr($"В {table.Schema} вече има {table.Name}. Избери друго име."), error);
        }
        catch (MySqlException error) when (error.SqlState is { Length: > 0 })
        {
            throw new InvalidOperationException(Reason(error, edit) + Tr(" Таблицата не е създадена."), error);
        }
        catch (Exception error) when (error is MySqlException or OperationCanceledException && !lifetime.IsCancellationRequested)
        {
            throw new InvalidOperationException(Tr("Създаването е прекъснато. Обнови списъка с таблиците, за да видиш дали таблицата вече я има."), error);
        }
    }

    private static string Reason(Exception error, StructureEdit edit) => error is OperationCanceledException ? Tr("Промяната е прекъсната.")
        : error.Message + (edit.NewForeignKeys.Count > 0 && error is MySqlException { Number: 1005 or 1215 or 1822 or 3780 or 6125 }
            ? Tr(" При външен ключ двете колони трябва да са от един тип и кодировка, свързаната таблица да е InnoDB и колоната в нея да има индекс.") : "");

    /// <summary>Изпълнява прегледаната промяна, ако структурата още е същата, от която е съставена.</summary>
    public override async Task ChangeStructureAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken)
    {
        RequireWrites();
        if ((await StructureAsync(table)).Definition != edit.From.Definition)
            throw new InvalidOperationException(Tr("Структурата е променена междувременно. Нищо не е изпълнено. Обнови и направи промените отново."));
        if (edit.Engine != edit.From.Engine && edit.Engine != "InnoDB" && await HasForeignKeysAsync(table))
            throw new InvalidOperationException(Tr($"Таблицата участва във външен ключ, а {edit.Engine} не ги поддържа. Първо премахни ключа."));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        try
        {
            await ExecuteAlterAsync(plan.Sql, linked.Token);
        }
        catch (Exception error) when (error is MySqlException or OperationCanceledException && !lifetime.IsCancellationRequested)
        {
            var reason = Reason(error, edit);
            bool same;
            try
            {
                same = (await StructureAsync(table)).Definition == edit.From.Definition;
            }
            catch (MySqlException)
            {
                throw new InvalidOperationException(Tr($"{reason} Не е ясно дали промяната е приложена. Обнови и провери структурата."), error);
            }
            throw new InvalidOperationException(reason + (same ? Tr(" Таблицата не е променена.")
                : Tr(" Структурата на сървъра вече е различна. Обнови и я провери.")), error);
        }
    }

    private void RequireWrites()
    {
        if (!AllowWrites)
            throw new InvalidOperationException(Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
    }

    private async Task<long> ExecuteOneAsync(MySqlConnection connection, MySqlTransaction transaction, SqlStatement statement)
    {
        await using var command = Command(connection, transaction, statement);
        if (await command.LoggedAsync(run => run.ExecuteNonQueryAsync(lifetime.Token)) != 1)
            throw new InvalidOperationException(NotAffected);
        return command.LastInsertedId;
    }

    private static string NotAffected => Tr("Редът е променен или изтрит от друга сесия и не беше засегнат.");

    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction transaction, SqlStatement statement)
    {
        var command = new MySqlCommand(statement.Text, connection, transaction);
        foreach (var (name, value) in statement.Parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    public static bool IsGenerated(SqlColumn column) =>
        column.Extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase) ||
        column.Extra.Contains("generated", StringComparison.OrdinalIgnoreCase) &&
        !column.Extra.Equals("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase);

    // Показва стойностите както в SQL, независимо от регионалните настройки.
    private static string? Display(MySqlDataReader reader, int index) => reader.GetValue(index) switch
    {
        byte[] bytes => $"[{bytes.Length} bytes]",
        MySqlDateTime date => FormattableString.Invariant($"{date.Year:0000}-{date.Month:00}-{date.Day:00}") +
            (reader.GetDataTypeName(index) == "DATE" ? "" :
                FormattableString.Invariant($" {date.Hour:00}:{date.Minute:00}:{date.Second:00}") + Fraction(date.Microsecond)),
        TimeSpan time => (time < TimeSpan.Zero ? "-" : "") + FormattableString.Invariant(
            $"{(long)Math.Abs(time.TotalHours):00}:{Math.Abs(time.Minutes):00}:{Math.Abs(time.Seconds):00}") +
            Fraction((int)Math.Abs(time.Ticks % TimeSpan.TicksPerSecond / 10)),
        var value => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    private static string Fraction(int microseconds) =>
        microseconds == 0 ? "" : "." + microseconds.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0');

    private static object FilterValue(SqlColumn column, SqlFilter filter)
    {
        if (filter.Operator == FilterOperator.Contains)
            return IsNumeric(column) ? filter.Value.Replace(NumberText.Separator, ".") : filter.Value;

        if (IsNumeric(column))
        {
            if (NumberText.TryParse(filter.Value, out var value))
                return value;
            throw new FormatException(Tr($"Въведи валидна числова стойност за филтъра. Десетичният знак е „{NumberText.Separator}“."));
        }

        return filter.Value;
    }

    public static string Quote(string identifier) => SqlDialect.MySql.Quote(identifier);
}
