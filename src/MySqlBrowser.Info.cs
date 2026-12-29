using MySqlConnector;

namespace HandyDb;

internal sealed partial class MySqlBrowser
{
    private async Task<MySqlConnection> OpenInfoAsync(CancellationToken token)
    {
        var connection = Connect();
        try
        {
            await connection.OpenAsync(token);
            // MySQL 8 иначе показва броя и размера, запомнени до преди 24 часа. MariaDB няма такава настройка.
            if (!connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(connection.ServerVersion.Split('.')[0], out var major) && major >= 8)
            {
                await using var setup = connection.CreateCommand();
                setup.CommandText = "SET SESSION information_schema_stats_expiry = 0";
                await setup.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<List<T>> ReadInfoAsync<T>(MySqlConnection connection, string sql, string schema, string? table, Func<MySqlDataReader, T> read, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = sql;
        command.Parameters.AddWithValue("@schema", schema);
        if (table is not null)
            command.Parameters.AddWithValue("@table", table);
        List<T> rows = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        while (await reader.ReadAsync(token))
            rows.Add(read(reader));
        return rows;
    }

    // MariaDB 10 слага отпред 5.5.5- заради старите програми, а след версията е пакетът: 11.4.2-MariaDB-ubu2404.
    private static string ServerText(string version) => (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? "MariaDB " : "MySQL ") +
        (version.StartsWith("5.5.5-", StringComparison.Ordinal) ? version[6..] : version).Split('-')[0];

    // Името на колацията започва с кодировката: utf8mb4_general_ci.
    private static string? CharsetOf(string? collation) => collation?.Split('_')[0];

    public override async Task<InfoLines> ServerInfoAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        InfoLines lines = [];
        lines.Add(Tr("Сървър"), ServerText(connection.ServerVersion));
        var status = (await ReadInfoAsync(connection, "SHOW STATUS WHERE Variable_name IN ('Threads_connected', 'Ssl_cipher')", "", null,
            reader => (Name: reader.GetString(0), Value: InfoText(reader, 1) ?? ""), linked.Token)).ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase);
        lines.Add(Tr("Сесии"), status.GetValueOrDefault("Threads_connected"));
        lines.Add("SSL", status.GetValueOrDefault("Ssl_cipher") is { Length: > 0 } ? Tr("да") : Tr("не"));
        foreach (var (charset, collation) in await ReadInfoAsync(connection, "SELECT @@character_set_server, @@collation_server", "", null,
                     reader => (InfoText(reader, 0), InfoText(reader, 1)), linked.Token))
        {
            lines.Add(Tr("Кодировка"), charset);
            lines.Add(Tr("Колация"), collation);
        }
        return lines;
    }

    public override async Task<InfoLines> InfoAsync(string? schema, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenInfoAsync(linked.Token);
        Task<List<T>> Read<T>(string sql, Func<MySqlDataReader, T> read) => ReadInfoAsync(connection, sql, schema!, null, read, linked.Token);

        if (await Read("SELECT DEFAULT_CHARACTER_SET_NAME, DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @schema",
                reader => (Charset: InfoText(reader, 0), Collation: InfoText(reader, 1))) is not [var database])
            throw new InvalidOperationException(Tr("Базата вече не съществува."));
        var tables = await Read("""
            SELECT TABLE_TYPE, ENGINE, COUNT(*), SUM(TABLE_ROWS), SUM(DATA_LENGTH), SUM(INDEX_LENGTH), MAX(UPDATE_TIME)
            FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema GROUP BY TABLE_TYPE, ENGINE ORDER BY COUNT(*) DESC, ENGINE
            """, reader => (View: reader.GetString(0).Contains("VIEW", StringComparison.Ordinal), Engine: InfoText(reader, 1) ?? "?", Count: InfoNumber(reader, 2) ?? 0,
                Rows: InfoNumber(reader, 3) ?? 0, Data: InfoNumber(reader, 4) ?? 0, Indexes: InfoNumber(reader, 5) ?? 0, Changed: InfoMoment(reader, 6)));
        var counts = (await Read("""
            SELECT (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @schema),
                (SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @schema),
                (SELECT COUNT(*) FROM information_schema.EVENTS WHERE EVENT_SCHEMA = @schema)
            """, reader => (Triggers: reader.GetInt64(0), Routines: reader.GetInt64(1), Events: reader.GetInt64(2)))).Single();
        var real = tables.Where(item => !item.View).ToArray();
        var rows = real.Sum(item => item.Rows);
        InfoLines lines = [];
        lines.Add(Tr("Сървър"), ServerText(connection.ServerVersion));
        lines.Add(Tr("Кодировка"), database.Charset);
        lines.Add(Tr("Колация"), database.Collation);
        lines.Add(Tr("Таблици"), $"{real.Sum(item => item.Count):N0}" + (real.Length == 0 ? "" : $" ({string.Join(", ", real.Select(item => $"{item.Engine} {item.Count:N0}"))})"));
        lines.AddSome(Tr("Изгледи"), tables.Where(item => item.View).Sum(item => item.Count));
        lines.AddSome(Tr("Тригери"), counts.Triggers);
        lines.AddSome(Tr("Процедури и функции"), counts.Routines);
        lines.AddSome(Tr("Планирани събития"), counts.Events);
        // InnoDB не пази точния брой редове.
        lines.Add(Tr("Редове общо"), (real.Any(item => item.Engine == "InnoDB") ? "≈ " : "") + $"{rows:N0}");
        lines.AddSize(Tr("Данни"), real.Sum(item => item.Data));
        lines.AddSize(Tr("Размер на индексите"), real.Sum(item => item.Indexes));
        lines.AddSize(Tr("Общ размер"), real.Sum(item => item.Data + item.Indexes));
        lines.Add(Tr("Последна промяна"), real.Max(item => item.Changed));
        return lines;
    }

    protected override async Task<TableInfo> ReadInfoAsync(SqlTable table, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenInfoAsync(linked.Token);
        Task<List<T>> Read<T>(string sql, Func<MySqlDataReader, T> read) => ReadInfoAsync(connection, sql, table.Schema, table.Name, read, linked.Token);

        InfoLines lines = [];
        if (await Read("""
            SELECT TABLE_TYPE, ENGINE, TABLE_ROWS, TABLE_COLLATION, DATA_LENGTH, INDEX_LENGTH, AUTO_INCREMENT, ROW_FORMAT, CREATE_TIME, UPDATE_TIME
            FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table
            """, reader =>
            {
                var engine = InfoText(reader, 1);
                lines.Add(Tr("Тип"), engine);
                lines.Add(Tr("Кодировка"), CharsetOf(InfoText(reader, 3)));
                lines.Add(Tr("Колация"), InfoText(reader, 3));
                lines.AddSize(Tr("Данни"), InfoNumber(reader, 4));
                lines.AddSize(Tr("Размер на индексите"), InfoNumber(reader, 5));
                lines.AddSize(Tr("Общ размер"), InfoNumber(reader, 4) + InfoNumber(reader, 5));
                lines.Add(Tr("Следващ номер (AUTO_INCREMENT)"), InfoNumber(reader, 6));
                lines.Add(Tr("Формат на редовете"), InfoText(reader, 7));
                lines.Add(Tr("Създадена"), InfoMoment(reader, 8));
                lines.Add(Tr("Последна промяна"), InfoMoment(reader, 9));
                return (View: reader.GetString(0).Contains("VIEW", StringComparison.Ordinal), Engine: engine, Rows: InfoNumber(reader, 2));
            }) is not [var found])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        if (!found.View)
            return new(Tr("таблица"), false, found.Rows, found.Engine is not ("MyISAM" or "Aria"), lines);
        lines.Clear();
        await Read("SELECT DEFINER, SECURITY_TYPE, IS_UPDATABLE, CHARACTER_SET_CLIENT FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table", reader =>
        {
            lines.Add(Tr("Създаден от"), InfoText(reader, 0));
            lines.Add(Tr("Работи с правата на"), InfoText(reader, 1));
            lines.Add(Tr("Приема промени"), InfoText(reader, 2) == "YES" ? Tr("да") : Tr("не"));
            lines.Add(Tr("Кодировка"), InfoText(reader, 3));
            return 0;
        });
        return new(Tr("изглед"), true, null, false, lines);
    }
}
