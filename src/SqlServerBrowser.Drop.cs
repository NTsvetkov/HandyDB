using Microsoft.Data.SqlClient;

namespace HandyDb;

// Изтриване на бази, схеми и таблици. Връзката към сървъра отговаря за базите, а входът в една база за схемите и таблиците в нея.
internal sealed partial class SqlServerBrowser
{
    public override bool Owns(SqlTable table, string schema) => server is not null ? base.Owns(table, schema)
        : table.Browser is SqlServerBrowser inside && ReferenceEquals(inside.server, this) && inside.database == schema;

    public override async Task<bool> ExistsAsync(string schema) => (await ReadAsync(server is null
        ? "SELECT 1 FROM sys.databases WHERE name = @name" : "SELECT 1 FROM sys.schemas WHERE name = @name", reader => reader.GetInt32(0), parameters: ("@name", schema))).Count > 0;

    public override Task<DropPlan> PlanDropAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (server is null)
            return PlanDatabaseDropAsync(schema, cancellationToken);
        if (names is null && schema.ToLowerInvariant() is "dbo" or "sys" or "guest" or "information_schema")
            throw new InvalidOperationException(Tr($"{schema} е вградена схема и сървърът не позволява да се изтрие. Можеш да изтриеш отделни таблици или цялата база."));
        return UseAsync((connection, token) => PlanDropAsync(connection, null, schema, names, token), cancellationToken);
    }

    private static async Task<DropPlan> PlanDropAsync(SqlConnection connection, SqlTransaction? transaction, string schema, IReadOnlyList<string>? names, CancellationToken token)
    {
        Task<List<T>> Read<T>(string sql, Func<SqlDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token, 60, ("@schema", schema));
        var found = (await Read("""
            SELECT o.object_id, o.name, RTRIM(o.type), COALESCE((SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id < 2), 0),
                COALESCE((SELECT SUM(a.total_pages) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = o.object_id), 0)
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE s.name = @schema AND o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF', 'SO', 'SN') ORDER BY o.name
            """, reader => (Id: reader.GetInt32(0), Name: reader.GetString(1), Type: reader.GetString(2), Rows: reader.GetInt64(3), Bytes: reader.GetInt64(4))))
            .Where(item => names is null || item.Type is "U" or "V" && names.Contains(item.Name)).ToArray();
        if (names is not null && found.Length == 0)
            throw new InvalidOperationException(Tr("Избраното вече не съществува."));
        var ids = found.Select(item => item.Id).ToHashSet();
        var list = string.Join(", ", ids.Append(0));
        string Path(string name) => $"{Quote(schema)}.{Quote(name)}";

        var keys = await Read($"""
            SELECT f.name, f.parent_object_id, OBJECT_SCHEMA_NAME(f.parent_object_id), OBJECT_NAME(f.parent_object_id), OBJECT_NAME(f.referenced_object_id)
            FROM sys.foreign_keys f WHERE f.referenced_object_id IN ({list}) AND f.parent_object_id <> f.referenced_object_id ORDER BY 3, 4, 1
            """, reader => (Name: reader.GetString(0), From: reader.GetInt32(1), Schema: reader.GetString(2), Table: reader.GetString(3), To: reader.GetString(4)));
        var uses = await Read($"""
            SELECT DISTINCT COALESCE(NULLIF(o.parent_object_id, 0), o.object_id), d.referenced_id, d.is_schema_bound_reference, RTRIM(o.type), s.name + '.' + o.name,
                OBJECT_NAME(d.referenced_id), OBJECT_SCHEMA_NAME(o.parent_object_id) + '.' + OBJECT_NAME(o.parent_object_id)
            FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id = d.referencing_id JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE d.referencing_class = 1 AND d.referenced_id IN ({list}) ORDER BY 5
            """, reader => (From: reader.GetInt32(0), To: reader.GetInt32(1), Bound: reader.GetBoolean(2),
                Label: reader.GetString(3) is "C" or "D" ? Tr($"таблицата {reader.GetString(6)}") : $"{Kind(reader.GetString(3))} {reader.GetString(4)}", Target: reader.GetString(5)));
        var links = keys.Where(key => !ids.Contains(key.From)).Select(key => Tr($"{key.Schema}.{key.Table} (външен ключ към {key.To})"))
            .Concat(uses.Where(use => use.Bound && !ids.Contains(use.From)).Select(use => Tr($"{use.Label} (ползва {use.Target})"))).Distinct().ToArray();
        var blocked = links.Length == 0 ? null : Tr($"Извън избраното има обекти, които зависят от него: {MySqlBrowser.Some(links)}. Първо махни връзката или изтрий и тях.");
        List<string> notes = [];
        if (uses.Where(use => !use.Bound && !ids.Contains(use.From)).Select(use => use.Label).Distinct().ToArray() is { Length: > 0 } broken)
            notes.Add(Tr($"Остават, но ще спрат да работят: {MySqlBrowser.Some(broken)}."));

        // Таблиците, които сочат една към друга, не могат да се изтрият, докато връзките са там.
        var statements = keys.Where(key => ids.Contains(key.From)).Select(key => $"ALTER TABLE {Quote(key.Schema)}.{Quote(key.Table)} DROP CONSTRAINT {Quote(key.Name)}").ToList();
        // Първо се трие това, което никой от останалите не ползва.
        var waiting = found.OrderBy(item => Array.IndexOf(["V", "P", "FN", "IF", "TF", "U", "SN", "SO"], item.Type)).ToList();
        var bound = uses.Where(use => use.Bound && use.From != use.To).ToLookup(use => use.To, use => use.From);
        while (waiting.Count > 0)
        {
            var next = Math.Max(0, waiting.FindIndex(item => !bound[item.Id].Any(user => waiting.Any(other => other.Id == user))));
            var word = waiting[next].Type switch { "V" => "VIEW", "P" => "PROCEDURE", "U" => "TABLE", "SN" => "SYNONYM", "SO" => "SEQUENCE", _ => "FUNCTION" };
            statements.Add($"DROP {word} {Path(waiting[next].Name)}");
            waiting.RemoveAt(next);
        }
        var triggers = await Read($"SELECT name FROM sys.triggers WHERE parent_id IN ({list}) ORDER BY name", reader => reader.GetString(0));
        if (names is null)
        {
            var types = await Read("""
                SELECT t.name, 'TYPE' FROM sys.types t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = @schema AND t.is_user_defined = 1
                UNION ALL SELECT x.name, 'XML SCHEMA COLLECTION' FROM sys.xml_schema_collections x JOIN sys.schemas s ON s.schema_id = x.schema_id WHERE s.name = @schema
                ORDER BY 2, 1
                """, reader => (Name: reader.GetString(0), Word: reader.GetString(1)));
            statements.AddRange(types.Select(type => $"DROP {type.Word} {Path(type.Name)}"));
            var others = found.Where(item => item.Type is "SO" or "SN").Select(item => (item.Type == "SO" ? Tr("последователност ") : Tr("синоним ")) + item.Name)
                .Concat(types.Select(type => (type.Word == "TYPE" ? Tr("тип ") : Tr("XML схема ")) + type.Name)).ToArray();
            if (others.Length > 0)
                notes.Add(Tr($"Ще се изтрият и: {string.Join(", ", others)}."));
            statements.Add($"DROP SCHEMA {Quote(schema)}");
        }
        var tables = found.Where(item => item.Type is "U" or "V").OrderBy(item => item.Type == "V").ToArray();
        return new DropPlan(schema, names, tables.Select(item => new DropItem(item.Name, item.Type == "V", Rows(item.Type, item.Rows))).ToArray(),
            tables.Sum(item => item.Rows), tables.Sum(item => item.Bytes), triggers, found.Where(item => item.Type is "P" or "FN" or "IF" or "TF").Select(item => item.Name).ToArray(), [], blocked, statements)
        {
            Notes = notes
        };
    }

    private static string Rows(string type, long rows) => type == "V" ? Tr("изглед") : rows > 0 ? Tr($"около {rows:N0} реда") : Tr("празна");

    private async Task<DropPlan> PlanDatabaseDropAsync(string name, CancellationToken token)
    {
        if (name.ToLowerInvariant() is "master" or "model" or "msdb" or "tempdb")
            throw new InvalidOperationException(Tr($"{name} е служебна база на сървъра и не може да се трие оттук."));
        var inside = opened.GetValueOrDefault(name) ?? new SqlServerBrowser(this, name);
        var found = await inside.ReadAsync("""
            SELECT CASE WHEN s.name = 'dbo' THEN '' ELSE s.name + '.' END + o.name, RTRIM(o.type),
                COALESCE((SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id < 2), 0),
                COALESCE((SELECT SUM(a.total_pages) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = o.object_id), 0)
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF') ORDER BY CASE WHEN o.type = 'V' THEN 1 ELSE 0 END, 1
            """, reader => (Name: reader.GetString(0), Type: reader.GetString(1), Rows: reader.GetInt64(2), Bytes: reader.GetInt64(3)), token, 60);
        // Без право да вижда чуждите сесии сървърът връща само нашата.
        var users = await Inside("master").ReadAsync("""
            SELECT DISTINCT COALESCE(NULLIF(program_name, ''), login_name) FROM sys.dm_exec_sessions
            WHERE database_id = DB_ID(@name) AND is_user_process = 1 AND COALESCE(program_name, '') <> 'Handy DB' ORDER BY 1
            """, reader => reader.GetString(0).Trim(), token, parameters: ("@name", name));
        var tables = found.Where(item => item.Type is "U" or "V").ToArray();
        return new DropPlan(name, null, tables.Select(item => new DropItem(item.Name, item.Type == "V", Rows(item.Type, item.Rows))).ToArray(),
            tables.Sum(item => item.Rows), tables.Sum(item => item.Bytes), [], found.Where(item => item.Type is not ("U" or "V")).Select(item => item.Name).ToArray(), [], null, [$"DROP DATABASE {Quote(name)}"])
        {
            Notes = users.Count == 0 ? [] : [Tr($"В момента базата се ползва от: {string.Join(", ", users)}. Докато е така, сървърът ще откаже изтриването.")]
        };
    }

    private SqlServerBrowser Inside(string name) => new(this, name);

    public override async Task DropAsync(DropPlan plan, CancellationToken cancellationToken)
    {
        var changed = Tr("Съдържанието е променено след прегледа. Нищо не е изтрито. Затвори прозореца и прегледай отново.");
        if (server is null)
        {
            if (!plan.Same(await PlanDropAsync(plan.Schema, null, cancellationToken)))
                throw new InvalidOperationException(changed);
            // Нашите свободни връзки също държат базата, а от самата нея тя не може да се изтрие.
            ClearPool();
            Inside(plan.Schema).ClearPool();
            await Inside("master").ExecuteAloneAsync(plan.Statements[0], Tr("Базата не е изтрита."), cancellationToken);
            opened.Remove(plan.Schema);
            return;
        }
        await ExecuteAsync(plan.Statements, async (connection, transaction, token) =>
        {
            var now = await PlanDropAsync(connection, transaction, plan.Schema, plan.Names, token);
            if (now.Blocked is not null)
                throw new InvalidOperationException(now.Blocked);
            if (!plan.Same(now))
                throw new InvalidOperationException(changed);
        }, Tr("Нищо не е изтрито."), cancellationToken);
    }

    private void ClearPool()
    {
        using var connection = new SqlConnection(connectionString);
        SqlConnection.ClearPool(connection);
    }
}
