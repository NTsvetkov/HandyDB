using System.Globalization;
using System.Text;
using Npgsql;

namespace HandyDb;

/// <summary>Кога се изпълнява командата: изчистване, създаване, редове, а накрая ключове, тригери и останалото.</summary>
internal enum DumpPart { Drop, Create, Rows, Finish }

/// <summary>
/// Една команда. В нея обектите от Schema са без схема, затова се изпълнява с нея като search_path и може да се насочи и към друга.
/// При Rows командата е за четене, а Into за запис.
/// </summary>
internal sealed record DumpStep(DumpPart Part, string Kind, string Schema, string Name, string Sql)
{
    public string Into { get; init; } = "";
    /// <summary>Името на тригера или правилото, когато Name е таблицата му.</summary>
    public string Object { get; init; } = "";
    /// <summary>За SQL Server: настройките ANSI_NULLS и QUOTED_IDENTIFIER, с които обектът е бил създаден.</summary>
    public bool Ansi { get; init; } = true;
    public bool Quoted { get; init; } = true;
    /// <summary>За SQL Server: командата зависи от нещо, което не е избрано. Ако не успее, остава само предупреждение.</summary>
    public bool Loose { get; init; }
    public long Rows { get; init; }
    public long Bytes { get; init; }
}

/// <summary>
/// Описание на схеми или таблици като поредица от команди в ред, в който всяка намира това, от което зависи.
/// Външните ключове и тригерите са след редовете.
/// </summary>
internal sealed class PostgresDump
{
    private readonly record struct Node(char Class, long Id);
    private sealed record Item(Node Node, string Schema, string Name, string Kind, long Extension, long Rows, long Bytes, bool Readable);
    private sealed record Definition(string Kind, string Create, string Drop)
    {
        /// <summary>За последователност: докъде е стигнала.</summary>
        public string After { get; init; } = "";
    }

    /// <summary>Пътят, с който се четат и изпълняват командите. Собствената схема е преди системната, за да не я закрие съвпадащо име.</summary>
    public static string Path(string schema) => $"SET search_path = {Quote(schema)}, pg_catalog";

    public List<DumpStep> Steps { get; } = [];
    public List<BackupTable> Tables { get; } = [];
    public List<string> Views { get; } = [];
    public List<string> Functions { get; } = [];
    public List<string> Procedures { get; } = [];
    public List<string> Triggers { get; } = [];
    public List<string> Notes { get; } = [];
    /// <summary>Схемата и името на всяка таблица и всеки изглед.</summary>
    public List<(string Schema, string Name, bool View, string Label)> Relations { get; } = [];
    /// <summary>Други схеми, чиито типове или функции се ползват.</summary>
    public List<string> Schemas { get; } = [];

    /// <param name="only">Null е цялата база.</param>
    /// <param name="names">Null е цялата схема. Дял в друга схема е „схема.име“.</param>
    /// <param name="skip">Таблици и изгледи, които да не влязат.</param>
    /// <param name="copy">За копиране в база, в която типовете и функциите може вече да ги има. Тогава наличните остават.</param>
    public static async Task<PostgresDump> ReadAsync(NpgsqlConnection connection, string? only, IReadOnlyList<string>? names, CancellationToken token,
        IReadOnlySet<string>? skip = null, bool copy = false)
    {
        var dump = new PostgresDump();
        await dump.LoadAsync(connection, only, names, skip, copy, token);
        return dump;
    }

    private async Task LoadAsync(NpgsqlConnection connection, string? only, IReadOnlyList<string>? names, IReadOnlySet<string>? skip, bool copy, CancellationToken token)
    {
        Task<List<T>> Read<T>(string sql, Func<NpgsqlDataReader, T> read, IEnumerable<long>? ids = null) =>
            PostgresBrowser.ReadAsync(connection, sql, read, token, ids is null ? null : [("ids", ids.ToArray())], timeout: 120);
        const string user = "n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'";
        await PostgresBrowser.RunAsync(connection, "SET search_path = pg_catalog", token);

        var items = (await Read($"""
            SELECT 'c', c.oid::int8, n.nspname, c.relname, c.relkind::text, COALESCE(x.refobjid, 0)::int8, GREATEST(c.reltuples, 0)::int8,
                CASE WHEN c.relkind IN ('r', 'm') THEN pg_table_size(c.oid) ELSE 0 END,
                c.relkind NOT IN ('r', 'p') OR has_schema_privilege(n.oid, 'USAGE') AND has_table_privilege(c.oid, 'SELECT')
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_depend x ON x.classid = 'pg_class'::regclass AND x.objid = c.oid AND x.deptype = 'e'
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S') AND {user}
            UNION ALL
            SELECT 't', t.oid::int8, n.nspname, t.typname, 't' || t.typtype::text, COALESCE(x.refobjid, 0)::int8, 0, 0, true
            FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace LEFT JOIN pg_class c ON c.oid = t.typrelid
            LEFT JOIN pg_depend x ON x.classid = 'pg_type'::regclass AND x.objid = t.oid AND x.deptype = 'e'
            WHERE {user} AND (t.typtype IN ('d', 'e', 'r') OR c.relkind = 'c' OR
                t.typtype = 'b' AND NOT EXISTS (SELECT 1 FROM pg_type e WHERE e.typarray = t.oid))
            UNION ALL
            SELECT 'p', p.oid::int8, n.nspname, p.proname, 'p' || p.prokind::text, COALESCE(x.refobjid, 0)::int8, 0, 0, true
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            LEFT JOIN pg_depend x ON x.classid = 'pg_proc'::regclass AND x.objid = p.oid AND x.deptype = 'e'
            WHERE {user} AND NOT EXISTS (SELECT 1 FROM pg_depend i WHERE i.classid = 'pg_proc'::regclass AND i.objid = p.oid AND i.deptype = 'i')
            """, reader => new Item(new Node(reader.GetString(0)[0], reader.GetInt64(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetBoolean(8)))).ToDictionary(item => item.Node);

        // Последователностите на serial и identity колони. Втората част от двойката е колоната.
        var owned = (await Read("""
            SELECT d.objid::int8, d.refobjid::int8, a.attname, d.deptype::text
            FROM pg_depend d JOIN pg_class s ON s.oid = d.objid AND s.relkind = 'S'
            JOIN pg_attribute a ON a.attrelid = d.refobjid AND a.attnum = d.refobjsubid
            WHERE d.classid = 'pg_class'::regclass AND d.refclassid = 'pg_class'::regclass AND d.refobjsubid > 0 AND d.deptype IN ('a', 'i')
            """, reader => (Sequence: new Node('c', reader.GetInt64(0)), Table: new Node('c', reader.GetInt64(1)), Column: reader.GetString(2),
                Identity: reader.GetString(3) == "i"))).ToArray();
        foreach (var identity in owned.Where(item => item.Identity))
            items.Remove(identity.Sequence);
        var parents = (await Read("""
            SELECT i.inhrelid::int8, i.inhparent::int8, c.relispartition FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid AND c.relkind IN ('r', 'p', 'f')
            ORDER BY i.inhrelid, i.inhseqno
            """, reader => (Child: new Node('c', reader.GetInt64(0)), Parent: new Node('c', reader.GetInt64(1)), Partition: reader.GetBoolean(2)))).ToArray();

        // Всяка зависимост се приписва на обекта, който се създава с отделна команда. Late са тези на индексите и тригерите: те идват накрая.
        var edges = (await Read("""
            WITH base AS (
                SELECT t.oid, COALESCE(e.oid, g.refobjid, t.oid) AS base FROM pg_type t LEFT JOIN pg_type e ON e.typarray = t.oid
                LEFT JOIN pg_depend g ON t.typtype = 'm' AND g.classid = 'pg_type'::regclass AND g.objid = t.oid AND g.refclassid = 'pg_type'::regclass AND g.deptype = 'i'
            ), m AS (
                SELECT 'pg_class'::regclass::oid AS class, c.oid, CASE WHEN c.relkind = 'c' THEN 't' ELSE 'c' END AS k,
                    CASE WHEN c.relkind = 'c' THEN c.reltype WHEN c.relkind IN ('i', 'I') THEN i.indrelid ELSE c.oid END AS o, c.relkind IN ('i', 'I') AS late
                FROM pg_class c LEFT JOIN pg_index i ON i.indexrelid = c.oid WHERE c.relkind <> 't'
                UNION ALL SELECT 'pg_attrdef'::regclass, oid, 'c', adrelid, false FROM pg_attrdef
                UNION ALL SELECT 'pg_constraint'::regclass, oid, CASE WHEN conrelid <> 0 THEN 'c' ELSE 't' END, CASE WHEN conrelid <> 0 THEN conrelid ELSE contypid END,
                    contype NOT IN ('c', 'n') FROM pg_constraint
                UNION ALL SELECT 'pg_rewrite'::regclass, oid, 'c', ev_class, rulename <> '_RETURN' FROM pg_rewrite
                UNION ALL SELECT 'pg_trigger'::regclass, oid, 'c', tgrelid, true FROM pg_trigger
                UNION ALL SELECT 'pg_policy'::regclass, oid, 'c', polrelid, true FROM pg_policy
                UNION ALL SELECT 'pg_proc'::regclass, oid, 'p', oid, false FROM pg_proc
                UNION ALL SELECT 'pg_type'::regclass, b.oid, CASE WHEN r.oid IS NULL THEN 't' ELSE 'c' END, COALESCE(r.oid, b.base), false
                    FROM base b JOIN pg_type t ON t.oid = b.base LEFT JOIN pg_class r ON r.oid = t.typrelid AND r.relkind <> 'c'
                UNION ALL SELECT classid, objid, 'e', refobjid, false FROM pg_depend
                    WHERE deptype = 'e' AND classid NOT IN ('pg_class'::regclass, 'pg_type'::regclass, 'pg_proc'::regclass)
            )
            SELECT a.k, a.o::int8, b.k, b.o::int8, bool_and(a.late)
            FROM pg_depend d JOIN m a ON a.class = d.classid AND a.oid = d.objid JOIN m b ON b.class = d.refclassid AND b.oid = d.refobjid
            WHERE (a.k, a.o) <> (b.k, b.o) AND d.deptype <> 'e'
                AND NOT (d.classid = 'pg_class'::regclass AND d.deptype IN ('a', 'i') AND d.refobjsubid > 0 AND
                    EXISTS (SELECT 1 FROM pg_class s WHERE s.oid = d.objid AND s.relkind = 'S'))
                AND NOT EXISTS (SELECT 1 FROM pg_constraint f WHERE d.classid = 'pg_constraint'::regclass AND f.oid = d.objid AND f.contype = 'f')
            GROUP BY 1, 2, 3, 4
            """, reader => (From: new Node(reader.GetString(0)[0], reader.GetInt64(1)), To: new Node(reader.GetString(2)[0], reader.GetInt64(3)), Late: reader.GetBoolean(4))))
            // Част от разширение се създава заедно с него.
            .Select(edge => items.TryGetValue(edge.To, out var member) && member.Extension > 0 ? edge with { To = new Node('e', member.Extension) } : edge)
            .ToLookup(edge => edge.From);
        foreach (var member in items.Values.Where(item => item.Extension > 0).ToArray())
            items.Remove(member.Node);

        // Какво е избрано.
        var main = items.Values.Where(item => names is null ? only is null || item.Schema == only : item.Node.Class == 'c' && item.Kind != "S" && names.Contains(Label(item)))
            .Select(item => item.Node).ToHashSet();
        if (names?.Except(main.Select(node => Label(items[node]))).ToArray() is { Length: > 0 } missing)
            throw new InvalidOperationException(Tr($"В „{only}“ вече ги няма: {MySqlBrowser.Some(missing)}."));
        for (var before = -1; before != main.Count;)
        {
            before = main.Count;
            main.UnionWith(parents.Where(link => link.Partition && main.Contains(link.Parent) && items.ContainsKey(link.Child)).Select(link => link.Child));
        }
        main.RemoveWhere(node => node.Class == 'c' && items[node].Kind != "S" && skip?.Contains(Label(items[node])) == true);
        if (names is null && skip is not null)
            main.RemoveWhere(node => owned.Any(item => item.Sequence == node && !main.Contains(item.Table)));
        main.UnionWith(owned.Where(item => !item.Identity && main.Contains(item.Table) && items.ContainsKey(item.Sequence)).Select(item => item.Sequence));

        // Какво не може да се опише, заедно с всичко, което зависи от него.
        var excluded = items.Values.Where(item => item.Kind is "f" or "tb" or "pa").Select(item => item.Node).ToHashSet();
        for (var before = -1; before != excluded.Count;)
        {
            before = excluded.Count;
            excluded.UnionWith(items.Keys.Where(node => edges[node].Any(edge => !edge.Late && excluded.Contains(edge.To))).ToArray());
        }
        if (main.Where(excluded.Contains).Select(node => Label(items[node])).ToArray() is { Length: > 0 } skipped)
            Notes.Add(Tr($"Не влизат външни таблици, агрегатни функции, двоични типове и това, което зависи от тях: {MySqlBrowser.Some(skipped)}."));
        main.ExceptWith(excluded);
        if (main.Select(node => items[node]).Where(item => !item.Readable).Select(Label).ToArray() is { Length: > 0 } hidden)
            throw new InvalidOperationException(Tr($"Потребителят на връзката няма право да чете {MySqlBrowser.Some(hidden)}, затова копието не би било пълно."));

        // Типовете, функциите и последователностите, без които избраното не може да се създаде. Те се добавят само ако ги няма.
        var support = !copy ? [] : main.Where(node => node.Class != 'c' || items[node].Kind == "S" && !owned.Any(item => item.Sequence == node)).ToHashSet();
        main.ExceptWith(support);
        var listed = main.Concat(support).ToHashSet();
        var extensions = new HashSet<long>();
        var queue = new Queue<Node>(listed);
        while (queue.TryDequeue(out var node))
            foreach (var (_, to, _) in edges[node])
            {
                if (to.Class == 'e')
                    extensions.Add(to.Id);
                else if (!main.Contains(to) && !excluded.Contains(to) && items.TryGetValue(to, out var needed) && (to.Class != 'c' || needed.Kind == "S") && support.Add(to))
                    queue.Enqueue(to);
            }

        var all = main.Concat(support).ToHashSet();
        List<Node> Order(bool late)
        {
            List<Node> ordered = [];
            HashSet<Node> seen = [];
            void Visit(Node node)
            {
                if (!all.Contains(node) || !seen.Add(node))
                    return;
                foreach (var edge in edges[node])
                    if (late || !edge.Late)
                        Visit(edge.To);
                foreach (var link in parents)
                    if (link.Child == node)
                        Visit(link.Parent);
                ordered.Add(node);
            }
            foreach (var item in all.Select(node => items[node]).OrderBy(item => item.Node.Class == 'c' ? item.Kind == "S" ? 1 : 3 : item.Node.Class == 't' ? 0 : 2)
                .ThenBy(item => item.Schema, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.Ordinal))
                Visit(item.Node);
            return ordered;
        }
        var order = Order(late: false);
        // Изгледите чакат ключовете на таблиците, защото GROUP BY може да разчита на тях.
        HashSet<Node> last = [];
        foreach (var node in order)
            if (items[node].Kind is "v" or "m" || edges[node].Any(edge => !edge.Late && last.Contains(edge.To)) || parents.Any(link => link.Child == node && last.Contains(link.Parent)))
                last.Add(node);

        var definitions = new Dictionary<Node, Definition>();
        List<DumpStep> checks = [], indexes = [], attached = [], links = [], numbers = [], triggers = [], comments = [];
        var rows = new Dictionary<Node, DumpStep>();
        var sequenceValues = await SequenceValuesAsync();
        foreach (var group in all.Select(node => items[node]).GroupBy(item => item.Schema))
        {
            var schema = group.Key;
            await PostgresBrowser.RunAsync(connection, Path(schema), token);
            await TypesAsync(schema, group.Where(item => item.Node.Class == 't').ToArray());
            await FunctionsAsync(schema, group.Where(item => item.Node.Class == 'p').ToArray());
            await SequencesAsync(schema, group.Where(item => item.Kind == "S").ToArray());
            await RelationsAsync(schema, group.Where(item => item.Node.Class == 'c' && item.Kind != "S").ToArray());
        }
        await PostgresBrowser.RunAsync(connection, "SET search_path = pg_catalog", token);

        var found = await Read("SELECT e.oid::int8, e.extname, n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname <> 'plpgsql' ORDER BY e.oid",
            reader => (Id: reader.GetInt64(0), Name: reader.GetString(1), Schema: reader.GetString(2)));
        found.RemoveAll(item => only is not null && !extensions.Contains(item.Id));
        var used = all.Select(node => items[node].Schema).Concat(found.Select(item => item.Schema));
        used = only is null ? used.Concat(await Read($"SELECT n.nspname FROM pg_namespace n WHERE {user}", reader => reader.GetString(0))) : used.Append(only);
        foreach (var schema in used.Distinct().Where(name => name != "pg_catalog").Order(StringComparer.Ordinal))
        {
            Schemas.Add(schema);
            Steps.Add(new(DumpPart.Create, "SCHEMA", schema, schema, $"CREATE SCHEMA IF NOT EXISTS {Quote(schema)}"));
        }
        foreach (var (_, name, schema) in found)
            Steps.Add(new(DumpPart.Create, "EXTENSION", schema, name, $"CREATE EXTENSION IF NOT EXISTS {Quote(name)} WITH SCHEMA {Quote(schema)}"));

        foreach (var link in links.Where(link => main.Any(node => items[node] is var item && item.Schema == link.Schema && item.Name == link.Name)))
            Steps.Add(link with { Part = DumpPart.Drop, Sql = $"ALTER TABLE IF EXISTS {Quote(link.Name)} DROP CONSTRAINT IF EXISTS {link.Into}", Into = "" });
        foreach (var node in Order(late: true).AsEnumerable().Reverse().Where(main.Contains))
            Steps.Add(new(DumpPart.Drop, definitions[node].Kind, items[node].Schema, items[node].Name, definitions[node].Drop));

        foreach (var late in new[] { false, true })
        {
            var part = order.Where(node => last.Contains(node) == late).ToArray();
            foreach (var node in part)
            {
                var (item, definition) = (items[node], definitions[node]);
                Steps.Add(new(DumpPart.Create, definition.Kind, item.Schema, item.Name, main.Contains(node) ? definition.Create
                    : Tolerant([definition.Create, .. definition.After.Length > 0 && !owned.Any(link => link.Sequence == node) ? [definition.After.Replace("SELECT ", "PERFORM ")] : Array.Empty<string>()],
                        "duplicate_object OR duplicate_table OR duplicate_function", "NULL")));
            }
            var tables = part.Where(node => node.Class == 'c').Select(node => (items[node].Schema, items[node].Name)).ToHashSet();
            Steps.AddRange(part.Where(rows.ContainsKey).Select(node => rows[node]));
            Steps.AddRange(checks.Concat(indexes).Concat(attached).Where(step => tables.Contains((step.Schema, step.Name))));
        }
        Steps.AddRange(links.Select(link => link with { Into = "" }));
        foreach (var node in main.Where(node => items[node].Kind == "S"))
        {
            foreach (var link in owned.Where(link => link.Sequence == node && main.Contains(link.Table)))
                numbers.Insert(0, new(DumpPart.Finish, "SEQUENCE", items[node].Schema, items[node].Name,
                    $"ALTER SEQUENCE {Quote(items[node].Name)} OWNED BY {(items[link.Table].Schema == items[node].Schema ? "" : Quote(items[link.Table].Schema) + ".")}{Quote(items[link.Table].Name)}.{Quote(link.Column)}"));
            if (definitions[node].After.Length > 0)
                numbers.Add(new(DumpPart.Finish, "NUMBER", items[node].Schema, items[node].Name, definitions[node].After));
        }
        Steps.AddRange(numbers);
        Steps.AddRange(triggers);
        Steps.AddRange(order.Where(node => definitions[node] is { Kind: "MATERIALIZED VIEW", After.Length: > 0 })
            .Select(node => new DumpStep(DumpPart.Finish, "REFRESH", items[node].Schema, items[node].Name, definitions[node].After)));
        Steps.AddRange(comments);

        foreach (var item in order.Where(listed.Contains).Select(node => items[node]).OrderBy(item => item.Name, StringComparer.Ordinal))
            if (item.Node.Class == 'c' && item.Kind != "S")
            {
                Relations.Add((item.Schema, item.Name, item.Kind is "v" or "m", Label(item)));
                if (item.Kind is "v" or "m")
                    Views.Add(Label(item));
                else
                    Tables.Add(new BackupTable(Label(item), "", item.Rows, item.Bytes));
            }
            else if (item.Node.Class == 'p')
                (item.Kind == "pp" ? Procedures : Functions).Add(Label(item));

        if (only is null || names is null)
        {
            var others = await Read($"""
                SELECT {TrSql("оператор ")} || o.oprname FROM pg_operator o JOIN pg_namespace n ON n.oid = o.oprnamespace WHERE {user}
                    AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_operator'::regclass AND d.objid = o.oid AND d.deptype = 'e')
                UNION ALL SELECT {TrSql("подредба ")} || c.collname FROM pg_collation c JOIN pg_namespace n ON n.oid = c.collnamespace WHERE {user}
                    AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_collation'::regclass AND d.objid = c.oid AND d.deptype = 'e')
                UNION ALL SELECT {TrSql("настройка за търсене ")} || c.cfgname FROM pg_ts_config c JOIN pg_namespace n ON n.oid = c.cfgnamespace WHERE {user}
                    AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_ts_config'::regclass AND d.objid = c.oid AND d.deptype = 'e')
                UNION ALL SELECT {TrSql("публикация ")} || pubname FROM pg_publication
                UNION ALL SELECT {TrSql("тригер за събития ")} || evtname FROM pg_event_trigger
                UNION ALL SELECT {TrSql("големи обекти")} WHERE EXISTS (SELECT 1 FROM pg_largeobject_metadata)
                """, reader => reader.GetString(0));
            if (others.Count > 0)
                Notes.Add(Tr($"Не влизат: {MySqlBrowser.Some(others)}."));
        }

        string Label(Item item) => item.Schema == (only ?? "public") ? item.Name : $"{item.Schema}.{item.Name}";

        async Task TypesAsync(string schema, Item[] types)
        {
            if (types.Length == 0)
                return;
            foreach (var (id, kind, body) in await Read("""
                SELECT t.oid::int8, CASE t.typtype WHEN 'd' THEN 'DOMAIN' ELSE 'TYPE' END, CASE t.typtype
                    WHEN 'e' THEN 'AS ENUM (' || COALESCE((SELECT string_agg(quote_literal(enumlabel), ', ' ORDER BY enumsortorder) FROM pg_enum WHERE enumtypid = t.oid), '') || ')'
                    WHEN 'c' THEN 'AS (' || COALESCE((SELECT string_agg(quote_ident(attname) || ' ' || format_type(atttypid, atttypmod), ', ' ORDER BY attnum)
                        FROM pg_attribute WHERE attrelid = t.typrelid AND attnum > 0 AND NOT attisdropped), '') || ')'
                    WHEN 'r' THEN (SELECT 'AS RANGE (SUBTYPE = ' || format_type(rngsubtype, NULL) ||
                        CASE WHEN rngsubdiff::oid <> 0 THEN ', SUBTYPE_DIFF = ' || rngsubdiff::regproc ELSE '' END || ')' FROM pg_range WHERE rngtypid = t.oid)
                    ELSE 'AS ' || format_type(t.typbasetype, t.typtypmod) ||
                        COALESCE((SELECT ' COLLATE ' || quote_ident(n.nspname) || '.' || quote_ident(c.collname) FROM pg_collation c JOIN pg_namespace n ON n.oid = c.collnamespace
                            JOIN pg_type b ON b.oid = t.typbasetype WHERE c.oid = t.typcollation AND t.typcollation <> b.typcollation), '') ||
                        COALESCE(' DEFAULT ' || pg_get_expr(t.typdefaultbin, 0), '') || CASE WHEN t.typnotnull THEN ' NOT NULL' ELSE '' END ||
                        COALESCE((SELECT string_agg(' CONSTRAINT ' || quote_ident(conname) || ' ' || pg_get_constraintdef(oid), '' ORDER BY conname)
                            FROM pg_constraint WHERE contypid = t.oid AND contype = 'c'), '')
                    END
                FROM pg_type t WHERE t.oid = ANY (@ids::oid[])
                """, reader => (reader.GetInt64(0), reader.GetString(1), reader.GetString(2)), types.Select(item => item.Node.Id)))
            {
                var node = new Node('t', id);
                var name = Quote(items[node].Name);
                definitions[node] = new(kind, $"CREATE {kind} {name} {body}", $"DROP {kind} IF EXISTS {name}");
            }
            await CommentsAsync(schema, "pg_type", types, """
                SELECT o.typname, format('COMMENT ON %s %s IS %L', CASE o.typtype WHEN 'd' THEN 'DOMAIN' ELSE 'TYPE' END, o.oid::regtype, d.description)
                FROM pg_description d JOIN pg_type o ON o.oid = d.objoid
                """);
        }

        async Task FunctionsAsync(string schema, Item[] functions)
        {
            if (functions.Length == 0)
                return;
            foreach (var (id, kind, body, prefix, signature) in await Read("""
                SELECT p.oid::int8, CASE p.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END, pg_get_functiondef(p.oid),
                    quote_ident(n.nspname) || '.' || quote_ident(p.proname), quote_ident(p.proname) || '(' || pg_get_function_identity_arguments(p.oid) || ')'
                FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE p.oid = ANY (@ids::oid[])
                """, reader => (reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)), functions.Select(item => item.Node.Id)))
            {
                var node = new Node('p', id);
                var at = body.IndexOf(prefix, StringComparison.Ordinal);
                var create = $"{(main.Contains(node) ? "CREATE OR REPLACE" : "CREATE")} {kind} {Quote(items[node].Name)}{body[(at + prefix.Length)..].TrimEnd()}";
                definitions[node] = new(kind, create, $"DROP {kind} IF EXISTS {signature}");
            }
            await CommentsAsync(schema, "pg_proc", functions, """
                SELECT o.proname, format('COMMENT ON %s %s IS %L', CASE o.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END, o.oid::regprocedure, d.description)
                FROM pg_description d JOIN pg_proc o ON o.oid = d.objoid
                """);
        }

        // pg_sequence_last_value е NULL и след RESTART или setval(..., false), докато някой не поиска следващия номер.
        // Само тогава четем самите последователности, на групи, включително тези на identity колоните.
        async Task<Dictionary<long, string>> SequenceValuesAsync()
        {
            var ids = all.Where(node => items[node].Kind == "S").Select(node => node.Id)
                .Concat(owned.Where(link => link.Identity && all.Contains(link.Table)).Select(link => link.Sequence.Id)).ToArray();
            Dictionary<long, string> values = [];
            if (ids.Length == 0)
                return values;
            var states = await Read("""
                SELECT s.seqrelid::int8, s.seqrelid::regclass::text, has_sequence_privilege(s.seqrelid, 'SELECT'),
                    CASE WHEN has_sequence_privilege(s.seqrelid, 'USAGE, SELECT') THEN pg_sequence_last_value(s.seqrelid) END
                FROM pg_sequence s WHERE s.seqrelid = ANY (@ids::oid[])
                """, reader => (Id: reader.GetInt64(0), Name: reader.GetString(1), CanRead: reader.GetBoolean(2), Value: reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3)), ids);
            foreach (var state in states)
                if (state.Value is { } value)
                    values[state.Id] = FormattableString.Invariant($"{value}, true");
            if (states.Where(state => state.Value is null && !state.CanRead).Select(state => state.Name).ToArray() is { Length: > 0 } missing)
                Notes.Add(Tr($"Без право SELECT не може да се запази точният следващ номер на {MySqlBrowser.Some(missing)}."));
            // Имената са изписани от regclass с кавичките и схемата им при search_path = pg_catalog.
            foreach (var group in states.Where(state => state.Value is null && state.CanRead).Chunk(64))
            {
                var sql = string.Join(" UNION ALL ", group.Select(state => $"SELECT {state.Id}::int8, last_value, is_called FROM {state.Name}"));
                foreach (var (id, value, called) in await Read(sql, reader => (reader.GetInt64(0), reader.GetInt64(1), reader.GetBoolean(2))))
                    values[id] = FormattableString.Invariant($"{value}, {(called ? "true" : "false")}");
            }
            return values;
        }

        async Task SequencesAsync(string schema, Item[] sequences)
        {
            if (sequences.Length == 0)
                return;
            foreach (var (id, options) in await Read($"""
                SELECT s.seqrelid::int8, 'AS ' || format_type(s.seqtypid, NULL) || ' ' || {SequenceOptions}
                FROM pg_sequence s WHERE s.seqrelid = ANY (@ids::oid[])
                """, reader => (reader.GetInt64(0), reader.GetString(1)), sequences.Select(item => item.Node.Id)))
            {
                var node = new Node('c', id);
                var name = Quote(items[node].Name);
                definitions[node] = new("SEQUENCE", $"CREATE SEQUENCE {name} {options}", $"DROP SEQUENCE IF EXISTS {name}")
                {
                    After = sequenceValues.TryGetValue(id, out var value) ? $"SELECT setval({Literal(name)}, {value})" : ""
                };
            }
        }

        async Task RelationsAsync(string schema, Item[] relations)
        {
            if (relations.Length == 0)
                return;
            var ids = relations.Select(item => item.Node.Id).ToArray();
            bool Attached(Node child) => parents.Any(link => link.Child == child && link.Partition && main.Contains(link.Parent));

            var columns = (await Read($"""
                SELECT a.attrelid::int8, a.attname, format_type(a.atttypid, a.atttypmod),
                    CASE WHEN a.attcollation <> t.typcollation THEN ' COLLATE ' || quote_ident(cn.nspname) || '.' || quote_ident(co.collname) ELSE '' END,
                    a.attnotnull AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conrelid = a.attrelid AND k.contype = 'n' AND NOT k.convalidated AND k.conkey[1] = a.attnum),
                    a.attidentity::text, a.attgenerated::text, COALESCE(pg_get_expr(d.adbin, d.adrelid), ''),
                    CASE WHEN s.seqrelid IS NULL THEN '' ELSE {SequenceOptions} END, s.seqrelid::int8
                FROM pg_attribute a JOIN pg_type t ON t.oid = a.atttypid LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                LEFT JOIN pg_collation co ON co.oid = a.attcollation LEFT JOIN pg_namespace cn ON cn.oid = co.collnamespace
                LEFT JOIN pg_depend o ON a.attidentity <> '' AND o.classid = 'pg_class'::regclass AND o.refclassid = 'pg_class'::regclass
                    AND o.refobjid = a.attrelid AND o.refobjsubid = a.attnum AND o.deptype = 'i'
                LEFT JOIN pg_sequence s ON s.seqrelid = o.objid
                WHERE a.attrelid = ANY (@ids::oid[]) AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attrelid, a.attnum
                """, reader => (Table: new Node('c', reader.GetInt64(0)), Name: reader.GetString(1), Type: reader.GetString(2), Collation: reader.GetString(3), Required: reader.GetBoolean(4),
                    Identity: reader.GetString(5), Generated: reader.GetString(6), Default: reader.GetString(7), Options: reader.GetString(8),
                    Sequence: reader.IsDBNull(9) ? (long?)null : reader.GetInt64(9)), ids)).ToLookup(column => column.Table);

            var constraints = (await Read("""
                SELECT k.conrelid::int8, k.conname, k.contype::text, pg_get_constraintdef(k.oid), k.convalidated, k.confrelid::int8, k.conparentid <> 0
                FROM pg_constraint k WHERE k.conrelid = ANY (@ids::oid[]) AND (k.contype IN ('c', 'f') OR k.contype = 'n' AND NOT k.convalidated) ORDER BY k.conrelid, k.conname
                """, reader => (Table: new Node('c', reader.GetInt64(0)), Name: reader.GetString(1), Kind: reader.GetString(2), Text: reader.GetString(3), Valid: reader.GetBoolean(4),
                    Target: new Node('c', reader.GetInt64(5)), Inherited: reader.GetBoolean(6)), ids)).ToLookup(key => key.Table);

            foreach (var (id, unlogged, options, secured, forced, key, bound, filled, view) in await Read("""
                SELECT c.oid::int8, c.relpersistence = 'u', COALESCE(c.reloptions, '{}'), c.relrowsecurity, c.relforcerowsecurity, COALESCE(pg_get_partkeydef(c.oid), ''),
                    COALESCE(pg_get_expr(c.relpartbound, c.oid), ''), c.relispopulated, CASE WHEN c.relkind IN ('v', 'm') THEN pg_get_viewdef(c.oid) ELSE '' END
                FROM pg_class c WHERE c.oid = ANY (@ids::oid[])
                """, reader => (reader.GetInt64(0), reader.GetBoolean(1), reader.GetFieldValue<string[]>(2), reader.GetBoolean(3), reader.GetBoolean(4), reader.GetString(5),
                    reader.GetString(6), reader.GetBoolean(7), reader.GetString(8)), ids))
            {
                var node = new Node('c', id);
                var item = items[node];
                var name = Quote(item.Name);
                var with = options.Length == 0 ? "" : $" WITH ({string.Join(", ", options.Select(option => option.Split('=', 2)).Select(option => $"{option[0]}={Literal(option.ElementAtOrDefault(1) ?? "true")}"))})";
                if (item.Kind is "v" or "m")
                {
                    var kind = item.Kind == "v" ? "VIEW" : "MATERIALIZED VIEW";
                    definitions[node] = new(kind, $"CREATE {kind} {name}{with} AS\n{view.TrimEnd().TrimEnd(';')}{(item.Kind == "m" ? "\nWITH NO DATA" : "")}", $"DROP {kind} IF EXISTS {name}")
                    {
                        After = item.Kind == "m" && filled ? $"REFRESH MATERIALIZED VIEW {name}" : ""
                    };
                    continue;
                }

                List<string> lines = [], copied = [];
                foreach (var column in columns[node])
                {
                    var line = $"{Quote(column.Name)} {column.Type}{column.Collation}";
                    if (column.Generated.Length > 0)
                        line += $" GENERATED ALWAYS AS ({column.Default}) {(column.Generated == "v" ? "VIRTUAL" : "STORED")}";
                    else
                    {
                        copied.Add(Quote(column.Name));
                        // Дялът получава номерацията от разделената таблица.
                        if (column.Identity.Length > 0 && !Attached(node))
                        {
                            line += $" GENERATED {(column.Identity == "a" ? "ALWAYS" : "BY DEFAULT")} AS IDENTITY{(column.Options.Length > 0 ? $" ({column.Options})" : "")}";
                            if (column.Sequence is { } sequence && sequenceValues.TryGetValue(sequence, out var value))
                                numbers.Add(new(DumpPart.Finish, "NUMBER", schema, item.Name, $"SELECT setval(pg_get_serial_sequence({Literal(name)}, {Literal(column.Name)}), {value})"));
                        }
                        else if (column.Default.Length > 0)
                            line += $" DEFAULT {column.Default}";
                    }
                    lines.Add(line + (column.Required ? " NOT NULL" : ""));
                }
                foreach (var constraint in constraints[node])
                {
                    if (constraint is { Kind: "c", Valid: true })
                        lines.Add($"CONSTRAINT {Quote(constraint.Name)} {constraint.Text}");
                    else if (constraint.Kind != "f")
                        checks.Add(new(DumpPart.Finish, "CONSTRAINT", schema, item.Name, $"ALTER TABLE {name} ADD CONSTRAINT {Quote(constraint.Name)} {constraint.Text}"));
                    else if (!constraint.Inherited || !Attached(node))
                    {
                        var sql = $"ALTER TABLE {name} ADD CONSTRAINT {Quote(constraint.Name)} {constraint.Text}";
                        // Свързаната таблица не е избрана и може да я няма на другото място.
                        if (!main.Contains(constraint.Target))
                            sql = Tolerant([sql], "undefined_table OR undefined_column OR invalid_schema_name OR invalid_foreign_key OR datatype_mismatch OR foreign_key_violation",
                                $"RAISE WARNING USING MESSAGE = {Literal(Tr($"Външният ключ {constraint.Name} на {item.Name} не е създаден: "))} || SQLERRM");
                        links.Add(new(DumpPart.Finish, "FOREIGN KEY", schema, item.Name, sql) { Into = Quote(constraint.Name) });
                    }
                }
                var create = $"CREATE {(unlogged ? "UNLOGGED " : "")}TABLE {name} ({(lines.Count == 0 ? "" : "\n  " + string.Join(",\n  ", lines) + "\n")})" +
                    (key.Length > 0 ? $" PARTITION BY {key}" : "") + with;
                foreach (var link in parents.Where(link => link.Child == node && main.Contains(link.Parent)))
                {
                    var parent = $"{Quote(items[link.Parent].Schema)}.{Quote(items[link.Parent].Name)}";
                    if (items[link.Parent].Schema == schema)
                        parent = Quote(items[link.Parent].Name);
                    create += link.Partition ? $";\nALTER TABLE {parent} ATTACH PARTITION {name} {bound}" : $";\nALTER TABLE {name} INHERIT {parent}";
                }
                definitions[node] = new("TABLE", create, $"DROP TABLE IF EXISTS {name}");
                if (item.Kind == "r")
                {
                    // Дори таблица само с изчисляеми колони или с нула колони има редове. COPY ги представя с празни редове.
                    var target = copied.Count == 0 ? name : $"{name} ({string.Join(", ", copied)})";
                    rows[node] = new(DumpPart.Rows, "TABLE", schema, item.Name, $"COPY {target} TO stdout") { Into = $"COPY {target} FROM stdin", Rows = item.Rows, Bytes = item.Bytes };
                }
                if (secured)
                    triggers.Add(new(DumpPart.Finish, "POLICY", schema, item.Name, $"ALTER TABLE {name} ENABLE ROW LEVEL SECURITY"));
                if (forced)
                    triggers.Add(new(DumpPart.Finish, "POLICY", schema, item.Name, $"ALTER TABLE {name} FORCE ROW LEVEL SECURITY"));
            }

            foreach (var (table, index, text, constraint, parentTable, parent) in await Read("""
                SELECT i.indrelid::int8, c.relname, pg_get_indexdef(i.indexrelid, 0, true), CASE WHEN k.oid IS NULL THEN '' ELSE quote_ident(k.conname) || ' ' || pg_get_constraintdef(k.oid) END,
                    COALESCE(p.indrelid, 0)::int8, COALESCE(h.inhparent::regclass::text, '')
                FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid
                LEFT JOIN pg_constraint k ON k.conindid = i.indexrelid AND k.conrelid = i.indrelid AND k.contype IN ('p', 'u', 'x')
                LEFT JOIN pg_inherits h ON h.inhrelid = i.indexrelid LEFT JOIN pg_index p ON p.indexrelid = h.inhparent
                WHERE i.indrelid = ANY (@ids::oid[]) AND (i.indisvalid OR c.relkind = 'I') ORDER BY i.indrelid, i.indisprimary DESC, c.relname
                """, reader => (new Node('c', reader.GetInt64(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), new Node('c', reader.GetInt64(4)), reader.GetString(5)), ids))
            {
                var name = items[table].Name;
                indexes.Add(new(DumpPart.Finish, "INDEX", schema, name, constraint.Length > 0 ? $"ALTER TABLE ONLY {Quote(name)} ADD CONSTRAINT {constraint}" : text));
                if (parent.Length > 0 && main.Contains(parentTable))
                    attached.Add(new(DumpPart.Finish, "INDEX", schema, name, $"ALTER INDEX {parent} ATTACH PARTITION {Quote(index)}"));
            }

            foreach (var (table, kind, name, sql) in await Read("""
                SELECT t.tgrelid::int8, 'TRIGGER', t.tgname::text, pg_get_triggerdef(t.oid, true) || CASE t.tgenabled WHEN 'O' THEN '' ELSE ';' || chr(10) || 'ALTER TABLE ' || t.tgrelid::regclass ||
                    CASE t.tgenabled WHEN 'D' THEN ' DISABLE' WHEN 'R' THEN ' ENABLE REPLICA' ELSE ' ENABLE ALWAYS' END || ' TRIGGER ' || quote_ident(t.tgname) END
                FROM pg_trigger t WHERE t.tgrelid = ANY (@ids::oid[]) AND NOT t.tgisinternal AND COALESCE(to_jsonb(t) ->> 'tgparentid', '0') = '0'
                UNION ALL
                SELECT r.ev_class::int8, 'RULE', r.rulename::text, pg_get_ruledef(r.oid, true) FROM pg_rewrite r WHERE r.ev_class = ANY (@ids::oid[]) AND r.rulename <> '_RETURN'
                UNION ALL
                SELECT p.polrelid::int8, 'POLICY', p.polname::text, format('CREATE POLICY %I ON %s AS %s FOR %s TO %s', p.polname, p.polrelid::regclass,
                    CASE WHEN p.polpermissive THEN 'PERMISSIVE' ELSE 'RESTRICTIVE' END,
                    CASE p.polcmd WHEN 'r' THEN 'SELECT' WHEN 'a' THEN 'INSERT' WHEN 'w' THEN 'UPDATE' WHEN 'd' THEN 'DELETE' ELSE 'ALL' END,
                    (SELECT string_agg(CASE WHEN role = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(role)) END, ', ') FROM unnest(p.polroles) role)) ||
                    COALESCE(' USING (' || pg_get_expr(p.polqual, p.polrelid) || ')', '') || COALESCE(' WITH CHECK (' || pg_get_expr(p.polwithcheck, p.polrelid) || ')', '')
                FROM pg_policy p WHERE p.polrelid = ANY (@ids::oid[])
                UNION ALL
                SELECT s.stxrelid::int8, 'STATISTICS', s.stxname::text, replace(pg_get_statisticsobjdef(s.oid), 'STATISTICS ' || quote_ident(n.nspname) || '.', 'STATISTICS ')
                FROM pg_statistic_ext s JOIN pg_namespace n ON n.oid = s.stxnamespace WHERE s.stxrelid = ANY (@ids::oid[])
                ORDER BY 2, 1, 3
                """, reader => (new Node('c', reader.GetInt64(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3).TrimEnd().TrimEnd(';')), ids))
            {
                triggers.Add(new(DumpPart.Finish, kind, schema, items[table].Name, sql) { Object = name });
                if (kind == "TRIGGER")
                    Triggers.Add(name);
            }
            await CommentsAsync(schema, "pg_class", relations, """
                SELECT o.relname, format('COMMENT ON %s %s IS %L', CASE WHEN d.objsubid > 0 THEN 'COLUMN' WHEN o.relkind = 'v' THEN 'VIEW' WHEN o.relkind = 'm' THEN 'MATERIALIZED VIEW' ELSE 'TABLE' END,
                    o.oid::regclass || COALESCE('.' || (SELECT quote_ident(attname) FROM pg_attribute WHERE attrelid = o.oid AND attnum = d.objsubid AND d.objsubid > 0), ''), d.description)
                FROM pg_description d JOIN pg_class o ON o.oid = d.objoid
                """);
        }

        async Task CommentsAsync(string schema, string catalog, Item[] of, string sql) =>
            comments.AddRange(await Read($"{sql} WHERE d.classoid = '{catalog}'::regclass AND d.objoid = ANY (@ids::oid[]) ORDER BY d.objoid, d.objsubid",
                reader => new DumpStep(DumpPart.Finish, "COMMENT", schema, reader.GetString(0), reader.GetString(1)), of.Where(item => main.Contains(item.Node)).Select(item => item.Node.Id)));
    }

    private const string SequenceOptions = "format('START WITH %s INCREMENT BY %s MINVALUE %s MAXVALUE %s CACHE %s%s', s.seqstart, s.seqincrement, s.seqmin, s.seqmax, s.seqcache, " +
        "CASE WHEN s.seqcycle THEN ' CYCLE' ELSE '' END)";

    /// <summary>Команди, които се прескачат, ако обектът вече е там.</summary>
    private static string Tolerant(IEnumerable<string> statements, string errors, string otherwise)
    {
        var body = string.Concat(statements.Select(sql => sql + ";\n"));
        var tag = "$handy$";
        for (var number = 1; body.Contains(tag); number++)
            tag = $"$handy{number}$";
        return $"DO {tag}BEGIN\n{body}EXCEPTION WHEN {errors} THEN {otherwise};\nEND{tag}";
    }

    public static string Literal(string text) => (text.Contains('\\') ? "E'" : "'") + text.Replace("\\", "\\\\").Replace("'", "''") + "'";

    private static string Quote(string name) => SqlDialect.Postgres.Quote(name);
}
