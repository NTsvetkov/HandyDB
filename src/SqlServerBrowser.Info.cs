namespace HandyDb;

internal sealed partial class SqlServerBrowser
{
    // Индексите 0 и 1 са самите данни: таблица без подредба или клъстерният ѝ индекс.
    // Колонният индекс държи новите и изтритите си редове в отделни дялове. Преди SQL Server 2016 те не се виждат в такъв списък.
    private async Task<string> PagesAsync(CancellationToken token)
    {
        const string columns = "SELECT index_id, hobt_id, partition_id FROM sys.";
        var inner = (await ReadAsync("SELECT OBJECT_ID('sys.internal_partitions')", reader => !reader.IsDBNull(0), token)).Single();
        return $"""
        (SELECT SUM(CASE WHEN p.index_id < 2 THEN a.total_pages ELSE 0 END) * 8192 AS data, SUM(CASE WHEN p.index_id < 2 THEN 0 ELSE a.total_pages END) * 8192 AS indexes
        FROM ({columns}partitions WHERE object_id = o.object_id{(inner ? $" UNION ALL {columns}internal_partitions WHERE object_id = o.object_id" : "")}) p
        JOIN sys.allocation_units a ON a.container_id = CASE WHEN a.type IN (1, 3) THEN p.hobt_id ELSE p.partition_id END)
        """;
    }

    private const string DatabaseCollation = "CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))";

    private static void AddCollation(InfoLines lines, string? collation, string? page)
    {
        lines.Add(Tr("Кодировка"), Tr($"UTF-16 за nvarchar, {(page == "65001" ? "UTF-8" : page is null ? "?" : "Windows-" + page)} за varchar"));
        lines.Add(Tr("Колация"), collation);
    }

    public override async Task<InfoLines> ServerInfoAsync(CancellationToken cancellationToken)
    {
        InfoLines lines = [];
        await ReadAsync("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), CONVERT(nvarchar(128), SERVERPROPERTY('Collation'))", reader =>
        {
            lines.Add(Tr("Сървър"), $"SQL Server {InfoText(reader, 0)}, {InfoText(reader, 1)}");
            lines.Add(Tr("Колация"), InfoText(reader, 2));
            return 0;
        }, cancellationToken);
        return lines;
    }

    public override async Task<InfoLines> InfoAsync(string? schema, CancellationToken cancellationToken)
    {
        InfoLines lines = [];
        if (schema is null)
            await ReadAsync($"""
                SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), SUSER_SNAME(d.owner_sid), d.collation_name,
                    CONVERT(nvarchar(20), COLLATIONPROPERTY(d.collation_name, 'CodePage')), d.recovery_model_desc, d.compatibility_level, d.create_date,
                    (SELECT SUM(CAST(f.size AS bigint)) * 8192 FROM sys.database_files f WHERE f.type <> 1),
                    (SELECT SUM(CAST(f.size AS bigint)) * 8192 FROM sys.database_files f WHERE f.type = 1)
                FROM sys.databases d WHERE d.name = DB_NAME()
                """, reader =>
                {
                    lines.Add(Tr("Сървър"), $"SQL Server {InfoText(reader, 0)}, {InfoText(reader, 1)}");
                    lines.Add(Tr("Собственик"), InfoText(reader, 2));
                    AddCollation(lines, InfoText(reader, 3), InfoText(reader, 4));
                    lines.AddSize(Tr("Файлове с данни"), InfoNumber(reader, 8));
                    lines.AddSize(Tr("Журнал"), InfoNumber(reader, 9));
                    lines.Add(Tr("Режим на възстановяване"), InfoText(reader, 5));
                    lines.Add(Tr("Ниво на съвместимост"), InfoText(reader, 6));
                    lines.Add(Tr("Създадена"), InfoMoment(reader, 7));
                    return 0;
                }, cancellationToken);
        else if ((await ReadAsync($"""
                SELECT USER_NAME(s.principal_id), {DatabaseCollation}, CONVERT(nvarchar(20), COLLATIONPROPERTY({DatabaseCollation}, 'CodePage')) FROM sys.schemas s WHERE s.name = @schema
                """, reader =>
                {
                    lines.Add(Tr("Собственик"), InfoText(reader, 0));
                    AddCollation(lines, InfoText(reader, 1), InfoText(reader, 2));
                    return 0;
                }, cancellationToken, parameters: ("@schema", schema))).Count == 0)
            throw new InvalidOperationException(Tr("Схемата вече не съществува."));

        await ReadAsync($"""
            SELECT (SELECT COUNT(*) FROM sys.schemas WHERE schema_id < 16384 AND name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest')),
                COUNT(CASE WHEN o.type = 'U' THEN 1 END), COUNT(CASE WHEN o.type = 'V' THEN 1 END), COUNT(CASE WHEN o.type IN ('TR', 'TA') THEN 1 END),
                COUNT(CASE WHEN o.type IN ('P', 'PC', 'FN', 'IF', 'TF', 'FS', 'FT') THEN 1 END), SUM(CASE WHEN o.type = 'U' THEN r.rows END), SUM(z.data), SUM(z.indexes)
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            OUTER APPLY (SELECT SUM(p.rows) AS rows FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id < 2) r
            OUTER APPLY {await PagesAsync(cancellationToken)} z
            WHERE o.is_ms_shipped = 0 AND (@schema = '' OR s.name = @schema)
            """, reader =>
            {
                if (schema is null)
                    lines.Add(Tr("Схеми"), InfoNumber(reader, 0));
                lines.Add(Tr("Таблици"), InfoNumber(reader, 1));
                lines.AddSome(Tr("Изгледи"), reader.GetInt32(2));
                lines.AddSome(Tr("Тригери"), reader.GetInt32(3));
                lines.AddSome(Tr("Процедури и функции"), reader.GetInt32(4));
                if (InfoNumber(reader, 5) is { } rows)
                    lines.Add(Tr("Редове общо"), $"≈ {rows:N0}");
                lines.AddSize(Tr("Данни"), InfoNumber(reader, 6));
                lines.AddSize(Tr("Размер на индексите"), InfoNumber(reader, 7));
                return 0;
            }, cancellationToken, 120, ("@schema", schema ?? ""));
        return lines;
    }

    protected override async Task<TableInfo> ReadInfoAsync(SqlTable table, CancellationToken cancellationToken)
    {
        InfoLines lines = [];
        if (await ReadAsync($"""
            SELECT CAST(CASE WHEN o.type = 'V' THEN 1 ELSE 0 END AS bit), r.rows, {DatabaseCollation}, CONVERT(nvarchar(20), COLLATIONPROPERTY({DatabaseCollation}, 'CodePage')),
                z.data, z.indexes, r.compression, o.create_date, o.modify_date
            FROM {OneTable}
            OUTER APPLY (SELECT SUM(p.rows) AS rows, MAX(p.data_compression_desc) AS compression FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id < 2) r
            OUTER APPLY {await PagesAsync(cancellationToken)} z
            """, reader =>
            {
                AddCollation(lines, InfoText(reader, 2), InfoText(reader, 3));
                lines.AddSize(Tr("Данни"), InfoNumber(reader, 4));
                lines.AddSize(Tr("Размер на индексите"), InfoNumber(reader, 5));
                lines.AddSize(Tr("Общ размер"), InfoNumber(reader, 4) + InfoNumber(reader, 5));
                lines.Add(Tr("Компресия"), InfoText(reader, 6) is "NONE" ? null : InfoText(reader, 6));
                lines.Add(Tr("Създадена"), InfoMoment(reader, 7));
                lines.Add(Tr("Структурата е променена"), InfoMoment(reader, 8));
                return (View: reader.GetBoolean(0), Rows: InfoNumber(reader, 1));
            }, cancellationToken, parameters: [("@schema", table.Schema), ("@table", table.Name)]) is not [var found])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        return new(found.View ? Tr("изглед") : Tr("таблица"), found.View, found.View ? null : found.Rows, true, lines);
    }
}
