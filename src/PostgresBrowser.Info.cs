namespace HandyDb;

internal sealed partial class PostgresBrowser
{
    private const string OwnSchemas = "n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'";

    public override async Task<InfoLines> ServerInfoAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenAsync(null, linked.Token);
        InfoLines lines = [];
        lines.Add(Tr("Сървър"), "PostgreSQL " + connection.ServerVersion);
        await ReadAsync(connection, """
            SELECT (SELECT count(*) FROM pg_stat_activity WHERE datname IS NOT NULL), (SELECT s.ssl FROM pg_stat_ssl s WHERE s.pid = pg_backend_pid()), pg_postmaster_start_time()
            """, reader =>
            {
                lines.Add(Tr("Сесии"), InfoNumber(reader, 0));
                lines.Add("SSL", !reader.IsDBNull(1) && reader.GetBoolean(1) ? Tr("да") : Tr("не"));
                lines.Add(Tr("Работи от"), InfoMoment(reader, 2));
                return 0;
            }, linked.Token);
        return lines;
    }

    public override async Task<InfoLines> InfoAsync(string? schema, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenAsync(null, linked.Token);
        InfoLines lines = [];
        lines.Add(Tr("Сървър"), "PostgreSQL " + connection.ServerVersion);
        (string, object)[] named = schema is null ? [] : [("schema", schema)];
        if (schema is null)
            await ReadAsync(connection, """
                SELECT pg_get_userbyid(d.datdba), pg_encoding_to_char(d.encoding), d.datcollate, d.datctype, pg_database_size(d.oid), shobj_description(d.oid, 'pg_database'),
                    (SELECT string_agg(e.extname || ' ' || e.extversion, ', ' ORDER BY e.extname) FROM pg_extension e WHERE e.extname <> 'plpgsql')
                FROM pg_database d WHERE d.datname = current_database()
                """, reader =>
                {
                    lines.Add(Tr("Собственик"), InfoText(reader, 0));
                    lines.Add(Tr("Кодировка"), InfoText(reader, 1));
                    lines.Add(Tr("Колация"), InfoText(reader, 2));
                    if (InfoText(reader, 3) != InfoText(reader, 2))
                        lines.Add(Tr("Вид на знаците (LC_CTYPE)"), InfoText(reader, 3));
                    lines.AddSize(Tr("Общ размер"), InfoNumber(reader, 4));
                    lines.Add(Tr("Разширения"), InfoText(reader, 6));
                    lines.Add(Tr("Коментар"), InfoText(reader, 5));
                    return 0;
                }, linked.Token, timeout: 120);
        else if ((await ReadAsync(connection, """
                SELECT pg_get_userbyid(n.nspowner), pg_encoding_to_char(d.encoding), d.datcollate, obj_description(n.oid, 'pg_namespace')
                FROM pg_namespace n JOIN pg_database d ON d.datname = current_database() WHERE n.nspname = @schema
                """, reader =>
                {
                    lines.Add(Tr("Собственик"), InfoText(reader, 0));
                    lines.Add(Tr("Кодировка"), InfoText(reader, 1));
                    lines.Add(Tr("Колация"), InfoText(reader, 2));
                    lines.Add(Tr("Коментар"), InfoText(reader, 3));
                    return 0;
                }, linked.Token, named)).Count == 0)
            throw new InvalidOperationException(Tr("Схемата вече не съществува."));

        var where = schema is null ? OwnSchemas : "n.nspname = @schema";
        // Редовете на разделена таблица са в частите ѝ, а reltuples е -1 или 0, докато сървърът още не е преглеждал таблицата.
        await ReadAsync(connection, $"""
            SELECT count(*) FILTER (WHERE c.relkind IN ('r', 'p')), count(*) FILTER (WHERE c.relkind = 'v'), count(*) FILTER (WHERE c.relkind = 'm'),
                count(*) FILTER (WHERE c.relkind = 'f'), COALESCE(sum(c.reltuples::numeric) FILTER (WHERE c.relkind = 'r' AND c.reltuples > 0), 0)::bigint,
                COALESCE(sum(pg_total_relation_size(c.oid)) FILTER (WHERE c.relkind IN ('r', 'm')), 0)::bigint,
                (SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE {where}),
                (SELECT count(*) FROM pg_namespace n WHERE {OwnSchemas})
            FROM {Tables} WHERE {where}
            """, reader =>
            {
                if (schema is null)
                    lines.Add(Tr("Схеми"), InfoNumber(reader, 7));
                lines.Add(Tr("Таблици"), InfoNumber(reader, 0));
                lines.AddSome(Tr("Изгледи"), reader.GetInt64(1));
                lines.AddSome(Tr("Материализирани изгледи"), reader.GetInt64(2));
                lines.AddSome(Tr("Външни таблици"), reader.GetInt64(3));
                lines.AddSome(Tr("Процедури и функции"), reader.GetInt64(6));
                if (reader.GetInt64(4) is > 0 and var rows)
                    lines.Add(Tr("Редове общо"), $"≈ {rows:N0}");
                if (schema is not null)
                    lines.AddSize(Tr("Общ размер"), reader.GetInt64(5));
                return 0;
            }, linked.Token, named, timeout: 120);
        return lines;
    }

    protected override async Task<TableInfo> ReadInfoAsync(SqlTable table, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        InfoLines lines = [];
        var found = await ReadAsync($"""
            SELECT c.relkind::text, CASE WHEN c.relkind IN ('r', 'p', 'm') AND c.reltuples > 0 THEN c.reltuples::bigint END, pg_get_userbyid(c.relowner),
                pg_encoding_to_char(d.encoding), d.datcollate,
                CASE WHEN c.relkind IN ('r', 'm') THEN pg_table_size(c.oid) END, CASE WHEN c.relkind IN ('r', 'm') THEN pg_indexes_size(c.oid) END,
                CASE WHEN c.relkind = 'p' THEN (SELECT count(*) FROM pg_inherits i WHERE i.inhparent = c.oid) END, c.relpersistence::text,
                (SELECT s.spcname FROM pg_tablespace s WHERE s.oid = c.reltablespace), GREATEST(t.last_analyze, t.last_autoanalyze), GREATEST(t.last_vacuum, t.last_autovacuum),
                CASE WHEN c.relkind IN ('v', 'm', 'f') THEN obj_description(c.oid, 'pg_class') END
            FROM {OneTable} JOIN pg_database d ON d.datname = current_database() LEFT JOIN pg_stat_all_tables t ON t.relid = c.oid
            """, reader =>
            {
                lines.Add(Tr("Собственик"), InfoText(reader, 2));
                lines.Add(Tr("Кодировка"), InfoText(reader, 3));
                lines.Add(Tr("Колация"), InfoText(reader, 4));
                lines.AddSize(Tr("Данни"), InfoNumber(reader, 5));
                lines.AddSize(Tr("Размер на индексите"), InfoNumber(reader, 6));
                lines.AddSize(Tr("Общ размер"), InfoNumber(reader, 5) + InfoNumber(reader, 6));
                lines.Add(Tr("Части"), InfoNumber(reader, 7));
                if (InfoText(reader, 8) == "u")
                    lines.Add(Tr("Журнал"), Tr("без журнал (UNLOGGED): след срив на сървъра остава празна"));
                lines.Add(Tr("Място на диска (tablespace)"), InfoText(reader, 9));
                lines.Add(Tr("Последен ANALYZE"), InfoMoment(reader, 10));
                lines.Add(Tr("Последен VACUUM"), InfoMoment(reader, 11));
                lines.Add(Tr("Коментар"), InfoText(reader, 12));
                return (Kind: reader.GetString(0), Rows: InfoNumber(reader, 1));
            }, linked.Token, [("schema", table.Schema), ("table", table.Name)]);
        if (found is not [var target])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        return new(target.Kind switch { "p" => Tr("разделена таблица"), "m" => Tr("материализиран изглед"), "f" => Tr("външна таблица"), "v" => Tr("изглед"), _ => Tr("таблица") },
            // Външната таблица се брои на друг сървър, затова и тя чака бутона.
            target.Kind is "v" or "m" or "f", target.Rows, true, lines);
    }
}
