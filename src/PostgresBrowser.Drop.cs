using Npgsql;

namespace HandyDb;

// Изтриване и нова база или схема. Връзката към сървъра отговаря за базите, а входът в една база за схемите и таблиците в нея.
internal sealed partial class PostgresBrowser
{
    private static readonly Dictionary<string, string> KindNames = new()
    {
        ["v"] = Tr("изглед"), ["m"] = Tr("материализиран изглед"), ["f"] = Tr("външна таблица"), ["p"] = Tr("разделена таблица")
    };

    public override bool HasContainerSchema => server is not null;

    public override bool Owns(SqlTable table, string schema) => server is not null ? base.Owns(table, schema)
        : table.Browser is PostgresBrowser inside && ReferenceEquals(inside.server, this) && inside.database == schema;

    public static bool IsSystemSchema(string schema) => schema == "information_schema" || schema.StartsWith("pg_", StringComparison.Ordinal);

    public override async Task<bool> ExistsAsync(string schema) => (await ReadAsync(server is null
        ? "SELECT 1 FROM pg_database WHERE datname = @name" : "SELECT 1 FROM pg_namespace WHERE nspname = @name",
        reader => reader.GetInt32(0), lifetime.Token, [("name", schema)])).Count > 0;

    public Task CreateSchemaAsync(StructurePlan plan) => ExecuteAsync(plan.Statements, null, Tr("Схемата не е създадена."), default);

    public Task CreateDatabaseAsync(StructurePlan plan) => ExecuteAloneAsync(plan.Statements[0], connectionString, Tr("Базата не е създадена."), default);

    /// <summary>Кодировката на новите бази. Стар сървър може да не е на UTF8 и тогава кирилицата да не се побере.</summary>
    public async Task<string> NewDatabaseEncodingAsync() => (await ReadAsync(
        "SELECT pg_encoding_to_char(encoding)::text FROM pg_database WHERE datname = 'template1'", reader => reader.GetString(0), lifetime.Token)).Single();

    public override async Task<DropPlan> PlanDropAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        if (server is null)
            return await PlanDatabaseDropAsync(schema, linked.Token);
        if (IsSystemSchema(schema))
            throw new InvalidOperationException(Tr($"{schema} е системна схема на сървъра и не може да се трие оттук."));
        await using var connection = await OpenAsync(null, linked.Token);
        return await PlanDropAsync(connection, schema, names, linked.Token);
    }

    private static async Task<DropPlan> PlanDropAsync(NpgsqlConnection connection, string schema, IReadOnlyList<string>? names, CancellationToken token)
    {
        Task<List<T>> Read<T>(string sql, Func<NpgsqlDataReader, T> read) =>
            ReadAsync(connection, sql, read, token, [("schema", schema), ("names", names?.ToArray() ?? [])], timeout: 60);
        // Дяловете изчезват заедно с разделената таблица, затова влизат в прегледа, дори да са в друга схема.
        const string chosen = """
            WITH RECURSIVE chosen AS (
                SELECT c.oid, false AS part FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relkind IN ('r', 'p', 'v', 'm', 'f') AND (cardinality(@names) = 0 OR c.relname = ANY (@names))
                UNION
                SELECT i.inhrelid, true FROM pg_inherits i JOIN chosen ON chosen.oid = i.inhparent JOIN pg_class c ON c.oid = i.inhrelid AND c.relispartition
            ), gone AS (SELECT oid, bool_and(part) AS part FROM chosen GROUP BY oid)
            """;
        var found = await Read(chosen + """
            SELECT CASE WHEN n.nspname = @schema THEN '' ELSE n.nspname || '.' END || c.relname, c.relkind::text, gone.part,
                c.reltuples::int8, CASE WHEN c.relkind IN ('r', 'm') THEN pg_total_relation_size(c.oid) ELSE 0 END, n.nspname, c.relname
            FROM gone JOIN pg_class c ON c.oid = gone.oid JOIN pg_namespace n ON n.oid = c.relnamespace
            ORDER BY c.relkind IN ('v', 'm'), 1
            """, reader => (Name: reader.GetString(0), Kind: reader.GetString(1), Part: reader.GetBoolean(2), Rows: Math.Max(0, reader.GetInt64(3)),
                Bytes: reader.GetInt64(4), Path: $"{Quote(reader.GetString(5))}.{Quote(reader.GetString(6))}"));

        List<DropItem> items = [];
        foreach (var item in found)
        {
            var rows = item.Rows > 0 ? Tr($"около {item.Rows:N0} реда") : Tr("празна");
            // Нулата може да значи, че сървърът още не е броил, а точно тук не бива да подвежда.
            if (item is { Kind: "r", Rows: 0 })
                try
                {
                    if ((await ReadAsync(connection, $"SELECT 1 FROM {item.Path} LIMIT 1", reader => reader.GetInt32(0), token)).Count > 0)
                        rows = Tr("има редове, сървърът не знае колко");
                }
                catch (PostgresException)
                {
                    rows = Tr("не се чете");
                }
            items.Add(new DropItem(item.Name, item.Kind is "v" or "m", item.Part ? Tr($"дял · {rows}") : item.Kind == "r" ? rows : KindNames[item.Kind]));
        }

        var links = await Read(chosen + $"""
            , target AS (SELECT oid FROM pg_namespace WHERE nspname = @schema)
            SELECT DISTINCT k.conrelid::regclass::text || {TrSql(" (външен ключ към ")} || k.confrelid::regclass::text || ')'
            FROM pg_constraint k WHERE k.contype = 'f' AND k.confrelid IN (SELECT oid FROM gone) AND k.conrelid NOT IN (SELECT oid FROM gone)
            UNION
            SELECT DISTINCT r.ev_class::regclass::text || {TrSql(" (изглед върху ")} || d.refobjid::regclass::text || ')'
            FROM pg_depend d JOIN pg_rewrite r ON r.oid = d.objid
            WHERE d.classid = 'pg_rewrite'::regclass AND d.refclassid = 'pg_class'::regclass AND d.refobjid IN (SELECT oid FROM gone)
                AND r.ev_class NOT IN (SELECT oid FROM gone)
            UNION
            SELECT i.inhrelid::regclass::text || {TrSql(" (наследява ")} || i.inhparent::regclass::text || ')'
            FROM pg_inherits i WHERE i.inhparent IN (SELECT oid FROM gone) AND i.inhrelid NOT IN (SELECT oid FROM gone)
            UNION
            SELECT a.attrelid::regclass::text || '.' || quote_ident(a.attname) || {TrSql(" (тип ")} || t.oid::regtype::text || ')'
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid AND c.relkind IN ('r', 'p', 'm', 'f') JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_type e ON e.oid = t.typelem AND t.typcategory = 'A'
            WHERE cardinality(@names) = 0 AND NOT a.attisdropped AND a.attnum > 0 AND COALESCE(e.typnamespace, t.typnamespace) IN (SELECT oid FROM target)
                AND c.relnamespace NOT IN (SELECT oid FROM target) AND c.oid NOT IN (SELECT oid FROM gone)
            ORDER BY 1
            """, reader => reader.GetString(0));
        var blocked = links.Count == 0 ? null : Tr($"Извън избраното има обекти, които зависят от него: {MySqlBrowser.Some(links)}. " +
            $"Първо махни връзката или изтрий и тях.");

        var triggers = await Read(chosen + """
            SELECT tgname::text FROM pg_trigger WHERE NOT tgisinternal AND tgrelid IN (SELECT oid FROM gone) ORDER BY 1
            """, reader => reader.GetString(0));
        List<string> routines = [], notes = [], statements = [];
        if (names is null)
        {
            routines = await Read("""
                SELECT p.oid::regprocedure::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @schema ORDER BY 1
                """, reader => reader.GetString(0));
            var others = await Read($"""
                SELECT {TrSql("последователност ")} || c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relkind = 'S'
                    AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype IN ('a', 'i') AND d.refobjsubid > 0)
                UNION ALL
                SELECT {TrSql("тип ")} || t.typname FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace LEFT JOIN pg_class c ON c.oid = t.typrelid
                    WHERE n.nspname = @schema AND (t.typtype IN ('d', 'e', 'r') OR c.relkind = 'c')
                UNION ALL
                SELECT {TrSql("разширение ")} || e.extname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE n.nspname = @schema
                ORDER BY 1
                """, reader => reader.GetString(0));
            if (others.Count > 0)
                notes.Add(Tr($"Ще се изтрият и: {string.Join(", ", others)}."));
            if (schema == "public")
                notes.Add(Tr("public е обичайната схема. Без нея програми, които не посочват схема, няма да намират таблиците си."));
            var empty = found.Count + routines.Count + others.Count == 0;
            statements.Add($"DROP SCHEMA {Quote(schema)}{(empty ? "" : " CASCADE")}");
        }
        else
            foreach (var (kinds, what) in new[] { ("v", "VIEW"), ("m", "MATERIALIZED VIEW"), ("rp", "TABLE"), ("f", "FOREIGN TABLE") })
                if (found.Where(item => !item.Part && kinds.Contains(item.Kind)).Select(item => item.Path).ToArray() is { Length: > 0 } paths)
                    statements.Add($"DROP {what} {string.Join(", ", paths)}");
        if (names is not null && statements.Count == 0)
            throw new InvalidOperationException(Tr("Избраното вече не съществува."));
        return new DropPlan(schema, names, items, found.Sum(item => item.Rows), found.Sum(item => item.Bytes), triggers, routines, [], blocked, statements) { Notes = notes };
    }

    private async Task<DropPlan> PlanDatabaseDropAsync(string name, CancellationToken token)
    {
        if (name is "postgres" or "template0" or "template1")
            throw new InvalidOperationException(Tr($"{name} е служебна база на сървъра и не може да се трие оттук."));
        var inside = opened.GetValueOrDefault(name) ?? new PostgresBrowser(this, name);
        var found = await inside.ReadAsync("""
            SELECT CASE WHEN n.nspname = 'public' THEN '' ELSE n.nspname || '.' END || c.relname, c.relkind::text, GREATEST(c.reltuples::int8, 0),
                CASE WHEN c.relkind = 'r' THEN pg_total_relation_size(c.oid) ELSE 0 END
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' ORDER BY c.relkind IN ('v', 'm'), 1
            """, reader => (Name: reader.GetString(0), Kind: reader.GetString(1), Rows: reader.GetInt64(2), Bytes: reader.GetInt64(3)), token, timeout: 60);
        var routines = await inside.ReadAsync("""
            SELECT p.oid::regprocedure::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' ORDER BY 1
            """, reader => reader.GetString(0), token);
        inside.ClearPool();
        var users = await ReadAsync("SELECT DISTINCT COALESCE(NULLIF(application_name, ''), usename, '?')::text FROM pg_stat_activity " +
            "WHERE datname = @name AND application_name <> 'Handy DB' ORDER BY 1", reader => reader.GetString(0), token, [("name", name)]);
        return new DropPlan(name, null, found.Select(item => new DropItem(item.Name, item.Kind is "v" or "m", item.Kind != "r" ? KindNames[item.Kind]
                : item.Rows > 0 ? Tr($"около {item.Rows:N0} реда") : Tr("броят не е известен"))).ToArray(),
            found.Sum(item => item.Rows), found.Sum(item => item.Bytes), [], routines, [], null, [$"DROP DATABASE {Quote(name)}"])
        {
            Notes = users.Count == 0 ? [] : [Tr($"В момента базата се ползва от: {string.Join(", ", users)}. Докато е така, сървърът ще откаже изтриването.")]
        };
    }

    public override async Task DropAsync(DropPlan plan, CancellationToken cancellationToken)
    {
        var changed = Tr("Съдържанието е променено след прегледа. Нищо не е изтрито. Затвори прозореца и прегледай отново.");
        if (server is null)
        {
            if (!plan.Same(await PlanDropAsync(plan.Schema, null, cancellationToken)))
                throw new InvalidOperationException(changed);
            opened.GetValueOrDefault(plan.Schema)?.ClearPool();
            // Базата, от която се влиза, не може да се изтрие отвътре.
            var from = plan.Schema != database ? connectionString
                : new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString;
            ClearPool();
            await ExecuteAloneAsync(plan.Statements[0], from, Tr("Базата не е изтрита."), cancellationToken);
            opened.Remove(plan.Schema);
            return;
        }

        List<(string Key, string Name)> before = [];
        await ExecuteAsync(plan.Statements, async (connection, token) =>
        {
            var now = await PlanDropAsync(connection, plan.Schema, plan.Names, token);
            if (now.Blocked is not null)
                throw new InvalidOperationException(now.Blocked);
            if (!plan.Same(now))
                throw new InvalidOperationException(changed);
            if (plan.Names is null)
                before = await OutsideAsync(connection, plan.Schema, token);
        }, Tr("Нищо не е изтрито."), cancellationToken, async (connection, token) =>
        {
            // CASCADE стига и до други схеми. Ако е засегнал нещо извън прегледаното, всичко се връща.
            if (plan.Names is not null)
                return;
            var left = (await OutsideAsync(connection, plan.Schema, token)).Select(item => item.Key).ToHashSet();
            if (before.Where(item => !left.Contains(item.Key)).Select(item => item.Name).ToArray() is { Length: > 0 } lost)
                throw new InvalidOperationException(Tr($"Заедно със схемата биха изчезнали и обекти извън нея: {MySqlBrowser.Some(lost)}. Нищо не е изтрито."));
        });
    }

    /// <summary>Всичко създадено извън схемата, което изтриването ѝ би могло да отнесе.</summary>
    private static Task<List<(string Key, string Name)>> OutsideAsync(NpgsqlConnection connection, string schema, CancellationToken token) => ReadAsync(connection, $"""
        WITH tables AS (
            SELECT c.oid, n.nspname || '.' || c.relname AS name, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname <> @schema AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema')
        SELECT 'c' || oid, name FROM tables
        UNION ALL SELECT 'a' || t.oid || '.' || a.attnum, t.name || '.' || a.attname FROM tables t JOIN pg_attribute a ON a.attrelid = t.oid
            WHERE a.attnum > 0 AND NOT a.attisdropped AND t.relkind IN ('r', 'p', 'v', 'm', 'f')
        UNION ALL SELECT 'd' || d.oid, t.name || {TrSql(", стойност по подразбиране")} FROM tables t JOIN pg_attrdef d ON d.adrelid = t.oid
        UNION ALL SELECT 'k' || k.oid, t.name || {TrSql(", ограничение ")} || k.conname FROM tables t JOIN pg_constraint k ON k.conrelid = t.oid
        UNION ALL SELECT 'g' || g.oid, t.name || {TrSql(", тригер ")} || g.tgname FROM tables t JOIN pg_trigger g ON g.tgrelid = t.oid WHERE NOT g.tgisinternal
        UNION ALL SELECT 'l' || p.oid, t.name || {TrSql(", правило ")} || p.polname FROM tables t JOIN pg_policy p ON p.polrelid = t.oid
        UNION ALL SELECT 'p' || p.oid, {TrSql("функция ")} || n.nspname || '.' || p.proname FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname <> @schema AND p.oid >= 16384
        UNION ALL SELECT 't' || y.oid, {TrSql("тип ")} || n.nspname || '.' || y.typname FROM pg_type y JOIN pg_namespace n ON n.oid = y.typnamespace
            WHERE n.nspname <> @schema AND y.oid >= 16384 AND n.nspname !~ '^pg_'
        """, reader => (reader.GetString(0), reader.GetString(1)), token, [("schema", schema)], timeout: 120);

    private void ClearPool()
    {
        using var connection = new NpgsqlConnection(connectionString);
        NpgsqlConnection.ClearPool(connection);
    }

    /// <summary>За бази сървърът не приема транзакция: заявката или минава цялата, или не прави нищо.</summary>
    private async Task ExecuteAloneAsync(string sql, string address, string unchanged, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        try
        {
            await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(address) { Pooling = false }.ConnectionString);
            await connection.OpenAsync(linked.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SET default_transaction_read_only = off";
            await command.LoggedAsync(run => run.ExecuteNonQueryAsync(linked.Token));
            command.CommandText = sql;
            command.CommandTimeout = 0;
            await command.LoggedAsync(run => run.ExecuteNonQueryAsync(linked.Token));
        }
        catch (PostgresException error)
        {
            throw new InvalidOperationException(Explain(error, unchanged), error);
        }
        catch (Exception error) when (error is NpgsqlException or OperationCanceledException && !lifetime.IsCancellationRequested)
        {
            throw new InvalidOperationException((error is OperationCanceledException ? Tr("Прекъснато.") : error.Message) + Tr(" Обнови дървото и провери дали базата я има."), error);
        }
    }
}
