using System.Text;
using Microsoft.Data.SqlClient;

namespace HandyDb;

/// <summary>Откъде се четат и къде се записват редовете на една таблица. Типът е този, който показва какъв литерал е нужен.</summary>
internal sealed record SqlServerRows(string From, string Into, (string Name, string Type)[] Columns, bool Identity)
{
    private static string Quote(string name) => SqlDialect.SqlServer.Quote(name);

    public string ColumnList => string.Join(", ", Columns.Select(column => Quote(column.Name)));

    /// <param name="variants">При sql_variant добавя накрая и вида на всяка стойност.</param>
    public string Select(bool variants) => "SELECT " + string.Join(", ", Columns.Select(column => column.Type switch
        {
            // Двоичният вид пази и координатната система, която я няма в текста.
            "geography" or "geometry" or "hierarchyid" => $"CAST({Quote(column.Name)} AS varbinary(max)) AS {Quote(column.Name)}",
            "json" or "vector" => $"CAST({Quote(column.Name)} AS nvarchar(max)) AS {Quote(column.Name)}",
            _ => Quote(column.Name)
        }).Concat(!variants ? [] : Columns.Where(column => column.Type == "sql_variant").SelectMany(column => new[] { "BaseType", "Precision", "Scale", "MaxLength" }
            .Select(part => $"CONVERT(nvarchar(128), SQL_VARIANT_PROPERTY({Quote(column.Name)}, '{part}'))")))) + $" FROM {From}";
}

/// <summary>
/// Описание на база, схема или таблици като поредица от команди в ред, в който всяка намира това, от което зависи.
/// Външните ключове, тригерите и коментарите са накрая. Всяка команда е отделна част (batch) за сървъра.
/// </summary>
internal sealed class SqlServerDump
{
    private sealed record Item(int Id, string Schema, string Name, string Type, long Rows, long Bytes, bool Readable)
    {
        public bool Relation => Type is "U" or "V";
        public string Word => Type switch { "U" => "TABLE", "V" => "VIEW", "P" => "PROCEDURE", "SO" => "SEQUENCE", "SN" => "SYNONYM", _ => "FUNCTION" };
    }

    private sealed record Definition(string Sql, bool Ansi = true, bool Quoted = true);

    public List<DumpStep> Steps { get; } = [];
    public Dictionary<DumpStep, SqlServerRows> Rows { get; } = new(ReferenceEqualityComparer.Instance);
    public List<BackupTable> Tables { get; } = [];
    public List<string> Views { get; } = [];
    public List<string> Functions { get; } = [];
    public List<string> Procedures { get; } = [];
    public List<string> Triggers { get; } = [];
    public List<string> Notes { get; } = [];
    /// <summary>Схемата в източника и името на всяка таблица и всеки изглед.</summary>
    public List<(string Schema, string Name, bool View, string Label)> Relations { get; } = [];
    public string Collation { get; private set; } = "";

    /// <param name="only">Null е цялата база.</param>
    /// <param name="names">Null е цялата схема.</param>
    /// <param name="skip">Таблици и изгледи, които да не влязат.</param>
    /// <param name="target">Новото име на схемата only. Null я оставя същата.</param>
    /// <param name="copy">За копиране в база, в която процедурите и функциите може вече да ги има. Тогава наличните остават.</param>
    public static async Task<SqlServerDump> ReadAsync(SqlConnection connection, SqlTransaction transaction, string? only, IReadOnlyList<string>? names,
        CancellationToken token, IReadOnlySet<string>? skip = null, string? target = null, bool copy = false)
    {
        var dump = new SqlServerDump();
        await dump.LoadAsync(connection, transaction, only, names, skip, target, copy, token);
        return dump;
    }

    private async Task LoadAsync(SqlConnection connection, SqlTransaction transaction, string? only, IReadOnlyList<string>? names, IReadOnlySet<string>? skip,
        string? target, bool copy, CancellationToken token)
    {
        Task<List<T>> Read<T>(string sql, Func<SqlDataReader, T> read) => SqlServerBrowser.ReadAsync(connection, transaction, sql, read, token, 120);
        string Moved(string schema) => target is not null && schema == only ? target : schema;
        string Path(string schema, string name) => $"{Quote(Moved(schema))}.{Quote(name)}";
        string Label(Item item) => item.Schema == (only ?? "dbo") ? item.Name : $"{item.Schema}.{item.Name}";

        var (collation, visible, unmasked, version) = (await Read("""
            SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation')), COALESCE(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION'), 0),
                COALESCE(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'UNMASK'), 1), CONVERT(int, SERVERPROPERTY('ProductMajorVersion'))
            """, reader => (reader.GetString(0), reader.GetInt32(1) == 1, reader.GetInt32(2) == 1, reader.IsDBNull(3) ? 0 : reader.GetInt32(3)))).Single();
        Collation = collation;
        // Без това право сървърът премълчава стойностите по подразбиране и текста на изгледите.
        if (!visible)
            throw new InvalidOperationException(Tr("Потребителят на връзката няма правото VIEW DEFINITION в тази база, затова копието не би било пълно."));

        var items = (await Read("""
            SELECT o.object_id, s.name, o.name, RTRIM(o.type), COALESCE((SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id < 2), 0),
                COALESCE((SELECT SUM(a.total_pages) * 8192 FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id = p.partition_id
                    WHERE p.object_id = o.object_id AND p.index_id < 2), 0),
                CAST(CASE WHEN o.type <> 'U' THEN 1 ELSE COALESCE(HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'SELECT'), 0) END AS bit)
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF', 'SO', 'SN') ORDER BY s.name, o.name
            """, reader => new Item(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetBoolean(6))))
            .ToDictionary(item => item.Id);

        // Какво не може да се опише. Част от свойствата ги няма в по-старите сървъри.
        static bool Has(SqlDataReader reader, string name)
        {
            for (var i = 0; i < reader.FieldCount; i++)
                if (reader.GetName(i) == name)
                    return !reader.IsDBNull(i) && Convert.ToInt32(reader.GetValue(i)) != 0;
            return false;
        }
        HashSet<int> excluded = [];
        HashSet<int> temporal = [];
        await Read("SELECT * FROM sys.tables", reader =>
        {
            var id = reader.GetInt32(reader.GetOrdinal("object_id"));
            if (new[] { "is_memory_optimized", "is_external", "is_filetable", "is_node", "is_edge" }.Any(name => Has(reader, name)))
                excluded.Add(id);
            if (Has(reader, "temporal_type"))
                temporal.Add(id);
            return id;
        });

        var types = (await Read("""
            SELECT t.user_type_id, s.name, t.name, COALESCE(b.name, ''), t.max_length, t.precision, t.scale, t.is_nullable, COALESCE(x.type_table_object_id, 0), t.is_assembly_type
            FROM sys.types t JOIN sys.schemas s ON s.schema_id = t.schema_id LEFT JOIN sys.types b ON b.user_type_id = t.system_type_id
            LEFT JOIN sys.table_types x ON x.user_type_id = t.user_type_id WHERE t.is_user_defined = 1 ORDER BY t.user_type_id
            """, reader => (Id: reader.GetInt32(0), Schema: reader.GetString(1), Name: reader.GetString(2),
                Base: SqlServerBrowser.TypeText(reader.GetString(3), reader.GetInt16(4), reader.GetByte(5), reader.GetByte(6)), Nullable: reader.GetBoolean(7), Table: reader.GetInt32(8), Clr: reader.GetBoolean(9))))
            .ToDictionary(type => type.Id);
        var typed = new HashSet<(int Object, int Type)>();
        var schemasOfXml = new HashSet<(int Object, int Collection)>();

        var masks = version >= 13 ? (await Read("SELECT object_id, column_id, masking_function FROM sys.masked_columns WHERE is_masked = 1",
            reader => (Key: (reader.GetInt32(0), reader.GetInt32(1)), Text: reader.GetString(2)))).ToDictionary(mask => mask.Key, mask => mask.Text) : [];
        var columns = (await Read("""
            SELECT c.name AS column_name, t.name AS type_name, COALESCE(b.name, t.name) AS base_name, t.is_user_defined, t.is_assembly_type, SCHEMA_NAME(t.schema_id) AS type_schema,
                COALESCE(d.name, '') AS default_name, COALESCE(OBJECT_DEFINITION(c.default_object_id), '') AS default_text, COALESCE(d.parent_object_id, 0) AS own_default,
                COALESCE(k.definition, '') AS computed_text, COALESCE(k.is_persisted, 0) AS persisted, COALESCE(CAST(i.seed_value AS nvarchar(40)), '') AS seed,
                COALESCE(CAST(i.increment_value AS nvarchar(40)), '') AS increment, 
                -- След RESEED на още неползвана таблица last_value е NULL, а следващият номер се вижда само в IDENT_CURRENT.
                COALESCE(CAST(i.last_value AS nvarchar(40)), CASE WHEN c.is_identity = 1 AND CAST(i.seed_value AS decimal(38)) <> IDENT_CURRENT(QUOTENAME(OBJECT_SCHEMA_NAME(c.object_id)) + '.' + QUOTENAME(OBJECT_NAME(c.object_id)))
                    THEN CAST(IDENT_CURRENT(QUOTENAME(OBJECT_SCHEMA_NAME(c.object_id)) + '.' + QUOTENAME(OBJECT_NAME(c.object_id))) - CAST(i.increment_value AS decimal(38)) AS nvarchar(40)) END, '') AS last, COALESCE(i.is_not_for_replication, 0) AS quiet,
                COALESCE(SCHEMA_NAME(x.schema_id), '') AS xml_schema, COALESCE(x.name, '') AS xml_name, c.*
            FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id AND o.type IN ('U', 'TT') JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.types b ON b.user_type_id = c.system_type_id LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
            LEFT JOIN sys.computed_columns k ON k.object_id = c.object_id AND k.column_id = c.column_id
            LEFT JOIN sys.identity_columns i ON i.object_id = c.object_id AND i.column_id = c.column_id
            LEFT JOIN sys.xml_schema_collections x ON x.xml_collection_id = c.xml_collection_id AND c.xml_collection_id > 0
            ORDER BY c.object_id, c.column_id
            """, reader =>
            {
                string Get(string name) => reader.GetString(reader.GetOrdinal(name));
                var (table, id) = (reader.GetInt32(reader.GetOrdinal("object_id")), reader.GetInt32(reader.GetOrdinal("column_id")));
                var (name, computed, own) = (Get("column_name"), Get("computed_text"), Has(reader, "is_user_defined"));
                if (own)
                    typed.Add((table, reader.GetInt32(reader.GetOrdinal("user_type_id"))));
                if (Has(reader, "encryption_type") || own && Has(reader, "is_assembly_type"))
                    excluded.Add(table);
                var type = own ? $"{Quote(Moved(Get("type_schema")))}.{Quote(Get("type_name"))}" : Get("type_name") == "timestamp" ? "rowversion"
                    : SqlServerBrowser.TypeText(Get("type_name"), reader.GetInt16(reader.GetOrdinal("max_length")), reader.GetByte(reader.GetOrdinal("precision")), reader.GetByte(reader.GetOrdinal("scale")));
                if (Get("xml_name") is { Length: > 0 } collection)
                {
                    type = $"xml({(Has(reader, "is_xml_document") ? "DOCUMENT" : "CONTENT")} {Quote(Moved(Get("xml_schema")))}.{Quote(collection)})";
                    schemasOfXml.Add((table, reader.GetInt32(reader.GetOrdinal("xml_collection_id"))));
                }
                var required = !Has(reader, "is_nullable");
                string line;
                if (computed.Length > 0)
                    line = $"AS {computed}{(Has(reader, "persisted") ? required ? " PERSISTED NOT NULL" : " PERSISTED" : "")}";
                else
                {
                    var at = reader.GetOrdinal("collation_name");
                    line = type + (own || reader.IsDBNull(at) ? "" : $" COLLATE {reader.GetString(at)}") + (Has(reader, "is_sparse") ? " SPARSE" : "") +
                        (Has(reader, "is_column_set") ? " COLUMN_SET FOR ALL_SPARSE_COLUMNS" : "") + (masks.TryGetValue((table, id), out var mask) ? $" MASKED WITH (FUNCTION = {Literal(mask)})" : "") +
                        (Has(reader, "is_identity") ? $" IDENTITY({Get("seed")},{Get("increment")}){(Has(reader, "quiet") ? " NOT FOR REPLICATION" : "")}" : "") +
                        (required ? " NOT NULL" : " NULL") + (Has(reader, "is_rowguidcol") ? " ROWGUIDCOL" : "");
                    // Стойност от стария sp_bindefault е команда CREATE DEFAULT, а не израз.
                    if (Has(reader, "own_default"))
                        line += (Get("default_name") is { Length: > 0 } label && items.ContainsKey(table) ? $" CONSTRAINT {Quote(label)}" : "") + $" DEFAULT {Get("default_text")}";
                }
                return (Table: table, Id: id, Name: name, Line: $"{Quote(name)} {line}", Type: Get("base_name"), Written: computed.Length == 0 && type != "rowversion" && !Has(reader, "is_column_set"),
                    Identity: Has(reader, "is_identity"), Last: Get("last"), Step: Get("increment"), Kind: Get("base_name"), Masked: masks.ContainsKey((table, id)));
            })).ToLookup(column => column.Table);

        var modules = (await Read("""
            SELECT m.object_id, m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id AND o.is_ms_shipped = 0
            """, reader => (Id: reader.GetInt32(0), Text: reader.IsDBNull(1) ? null : reader.GetString(1), Ansi: reader.GetBoolean(2), Quoted: reader.GetBoolean(3))))
            .ToDictionary(module => module.Id);
        excluded.UnionWith(items.Values.Where(item => item.Type is "V" or "P" or "FN" or "IF" or "TF" && (!modules.TryGetValue(item.Id, out var module) || module.Text is null)).Select(item => item.Id));

        // Процедура или обикновена функция може да се създаде и преди това, което ползва. Останалото трябва да намери всичко готово.
        var edges = (await Read("""
            SELECT DISTINCT COALESCE(NULLIF(o.parent_object_id, 0), o.object_id), d.referenced_id,
                CAST(CASE WHEN o.type IN ('P', 'FN', 'TF') AND d.is_schema_bound_reference = 0 THEN 0 ELSE 1 END AS bit)
            FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id = d.referencing_id AND o.type <> 'TR'
            WHERE d.referencing_class = 1 AND d.referenced_class = 1 AND d.referenced_id IS NOT NULL
            """, reader => (From: reader.GetInt32(0), To: reader.GetInt32(1), Strong: reader.GetBoolean(2)))).Where(edge => edge.From != edge.To && items.ContainsKey(edge.To)).ToLookup(edge => edge.From);
        typed.UnionWith(await Read("""
            SELECT DISTINCT d.referencing_id, d.referenced_id FROM sys.sql_expression_dependencies d WHERE d.referencing_class = 1 AND d.referenced_class = 6 AND d.referenced_id IS NOT NULL
            UNION SELECT object_id, user_type_id FROM sys.parameters WHERE user_type_id > 256
            """, reader => (reader.GetInt32(0), reader.GetInt32(1))));

        // Какво е избрано.
        var main = items.Values.Where(item => names is null ? only is null || item.Schema == only : item.Relation && item.Schema == only && names.Contains(item.Name)).Select(item => item.Id).ToHashSet();
        if (names?.Except(main.Select(id => items[id].Name)).ToArray() is { Length: > 0 } missing)
            throw new InvalidOperationException(Tr($"В „{only}“ вече ги няма: {MySqlBrowser.Some(missing)}."));
        main.RemoveWhere(id => items[id].Relation && skip?.Contains(Label(items[id])) == true);
        for (var before = -1; before != excluded.Count;)
        {
            before = excluded.Count;
            excluded.UnionWith(items.Keys.Where(id => edges[id].Any(edge => edge.Strong && excluded.Contains(edge.To))).ToArray());
        }
        if (main.Where(excluded.Contains).Select(id => Label(items[id])).ToArray() is { Length: > 0 } skipped)
            Notes.Add(Tr($"Не влизат шифровани обекти, таблици в паметта, външни таблици, графи и това, което зависи от тях: {MySqlBrowser.Some(skipped)}."));
        main.ExceptWith(excluded);
        if (main.Select(id => items[id]).Where(item => !item.Readable).Select(Label).ToArray() is { Length: > 0 } hidden)
            throw new InvalidOperationException(Tr($"Потребителят на връзката няма право да чете {MySqlBrowser.Some(hidden)}, затова копието не би било пълно."));
        if (!unmasked && main.Where(id => columns[id].Any(column => column.Masked)).Select(id => Label(items[id])).ToArray() is { Length: > 0 } masked)
            throw new InvalidOperationException(Tr($"Сървърът показва на този потребител скрити стойности (MASKED) в {MySqlBrowser.Some(masked)}, затова копието не би било вярно."));

        // Процедурите, функциите и последователностите, без които избраното не може да се създаде. Те се добавят само ако ги няма.
        var support = !copy ? [] : main.Where(id => !items[id].Relation).ToHashSet();
        main.ExceptWith(support);
        var listed = main.Concat(support).ToHashSet();
        var queue = new Queue<int>(listed);
        while (queue.TryDequeue(out var id))
            foreach (var edge in edges[id])
                if (edge.Strong && !main.Contains(edge.To) && !excluded.Contains(edge.To) && !items[edge.To].Relation && support.Add(edge.To))
                    queue.Enqueue(edge.To);
        var all = main.Concat(support).ToHashSet();
        List<int> order = [];
        HashSet<int> seen = [];
        void Visit(int id)
        {
            if (!all.Contains(id) || !seen.Add(id))
                return;
            foreach (var edge in edges[id])
                if (edge.Strong)
                    Visit(edge.To);
            order.Add(id);
        }
        foreach (var item in all.Select(id => items[id]).OrderBy(item => Array.IndexOf(["SN", "SO", "FN", "TF", "U", "IF", "V", "P"], item.Type)).ThenBy(item => item.Schema, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.Ordinal))
            Visit(item.Id);

        // Типовете се ползват и от това, което не се избира, затова никога не се трият.
        var usedTypes = types.Values.Where(type => names is null && (only is null || type.Schema == only) || typed.Any(use => use.Type == type.Id && all.Contains(use.Object))).ToDictionary(type => type.Id);
        foreach (var use in typed.Where(use => usedTypes.Values.Any(type => type.Table == use.Object)).ToArray())
            if (types.TryGetValue(use.Type, out var inner))
                usedTypes[inner.Id] = inner;
        if (usedTypes.Values.Where(type => type.Clr).Select(type => type.Name).ToArray() is { Length: > 0 } assemblies)
            Notes.Add(Tr($"Не влизат типове от .NET: {MySqlBrowser.Some(assemblies)}."));
        var collections = (await Read("""
            SELECT x.xml_collection_id, s.name, x.name FROM sys.xml_schema_collections x JOIN sys.schemas s ON s.schema_id = x.schema_id WHERE x.xml_collection_id > 1 ORDER BY x.xml_collection_id
            """, reader => (Id: reader.GetInt32(0), Schema: reader.GetString(1), Name: reader.GetString(2))))
            .Where(item => names is null && (only is null || item.Schema == only) || schemasOfXml.Any(use => use.Collection == item.Id && (all.Contains(use.Object) || usedTypes.Values.Any(type => type.Table == use.Object)))).ToArray();

        // Схемите.
        var schemas = all.Select(id => items[id].Schema).Concat(usedTypes.Values.Select(type => type.Schema)).Concat(collections.Select(item => item.Schema));
        schemas = only is not null ? schemas.Append(only) : schemas.Concat(await Read("SELECT name FROM sys.schemas WHERE schema_id < 16384 AND name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest')", reader => reader.GetString(0)));
        foreach (var schema in schemas.Distinct().Order(StringComparer.Ordinal).Where(schema => Moved(schema) != "dbo"))
            Steps.Add(new(DumpPart.Create, "SCHEMA", schema, schema, Unless($"SCHEMA_ID({Literal(Moved(schema))})", $"CREATE SCHEMA {Quote(Moved(schema))}")));

        // Външните ключове.
        var foreign = (await Read("""
            SELECT f.object_id, f.name, f.parent_object_id, f.referenced_object_id, f.is_disabled, f.is_not_trusted, f.is_not_for_replication, f.delete_referential_action_desc, f.update_referential_action_desc,
                c.name, r.name, OBJECT_SCHEMA_NAME(f.referenced_object_id), OBJECT_NAME(f.referenced_object_id)
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
            JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id
            JOIN sys.columns r ON r.object_id = k.referenced_object_id AND r.column_id = k.referenced_column_id ORDER BY f.object_id, k.constraint_column_id
            """, reader => (Id: reader.GetInt32(0), Name: reader.GetString(1), From: reader.GetInt32(2), To: reader.GetInt32(3), Disabled: reader.GetBoolean(4), Loose: reader.GetBoolean(5), Quiet: reader.GetBoolean(6),
                Delete: reader.GetString(7).Replace('_', ' '), Update: reader.GetString(8).Replace('_', ' '), Column: reader.GetString(9), Reference: reader.GetString(10),
                Schema: reader.GetString(11), Table: reader.GetString(12)))).Where(key => main.Contains(key.From)).GroupBy(key => key.Id).Select(group => group.ToArray()).ToArray();

        // Първо се маха старото.
        foreach (var key in foreign.Select(rows => rows[0]))
            if (items[key.From] is var item)
                Steps.Add(new(DumpPart.Drop, "FOREIGN KEY", item.Schema, item.Name,
                    $"IF OBJECT_ID({Literal(Path(item.Schema, key.Name))}, 'F') IS NOT NULL ALTER TABLE {Path(item.Schema, item.Name)} DROP CONSTRAINT {Quote(key.Name)}") { Object = key.Name });
        foreach (var item in order.AsEnumerable().Reverse().Where(main.Contains).Select(id => items[id]))
            Steps.Add(new(DumpPart.Drop, item.Word, item.Schema, item.Name, $"DROP {item.Word} IF EXISTS {Path(item.Schema, item.Name)}"));

        var indexes = (await SqlServerBrowser.IndexesAsync(connection, transaction, "(OBJECTPROPERTY(i.object_id, 'IsMSShipped') = 0 OR EXISTS (SELECT 1 FROM sys.table_types t WHERE t.type_table_object_id = i.object_id))",
            id => items.TryGetValue(id, out var item) ? Path(item.Schema, item.Name) : "", spaces: false, token)).ToLookup(index => index.Table);
        var checks = (await Read("SELECT parent_object_id, name, definition, is_disabled, is_not_trusted FROM sys.check_constraints ORDER BY parent_object_id, name", reader =>
            (Table: reader.GetInt32(0), Name: reader.GetString(1), Text: reader.GetString(2), Disabled: reader.GetBoolean(3), Loose: reader.GetBoolean(4)))).ToLookup(check => check.Table);

        // Типовете.
        foreach (var type in usedTypes.Values.Where(type => type is { Table: 0, Clr: false }))
            Steps.Add(new(DumpPart.Create, "TYPE", type.Schema, type.Name, Unless($"TYPE_ID({Literal(Path(type.Schema, type.Name))})",
                $"CREATE TYPE {Path(type.Schema, type.Name)} FROM {type.Base}{(type.Nullable ? " NULL" : " NOT NULL")}")));
        foreach (var item in collections)
        {
            var text = (await Read($"SELECT CAST(XML_SCHEMA_NAMESPACE({Literal(item.Schema)}, {Literal(item.Name)}) AS nvarchar(max))", reader => reader.GetString(0))).Single();
            Steps.Add(new(DumpPart.Create, "XML SCHEMA COLLECTION", item.Schema, item.Name,
                Unless($"(SELECT xml_collection_id FROM sys.xml_schema_collections WHERE name = {Literal(item.Name)} AND schema_id = SCHEMA_ID({Literal(Moved(item.Schema))}))",
                    $"CREATE XML SCHEMA COLLECTION {Path(item.Schema, item.Name)} AS {Literal(text)}")));
        }
        foreach (var type in usedTypes.Values.Where(type => type.Table != 0))
        {
            // В тип таблица ключовете и проверките са без имена.
            var lines = columns[type.Table].Select(column => column.Line)
                .Concat(indexes[type.Table].Where(index => SqlServerStructure.IsConstraint(index.Index)).Select(index => index.Index.Definition[$"CONSTRAINT {Quote(index.Index.Values.Name)} ".Length..]))
                .Concat(indexes[type.Table].Where(index => !SqlServerStructure.IsConstraint(index.Index)).Select(index => index.Index.Definition is var text
                    ? $"INDEX {Quote(index.Index.Values.Name)}{(text.StartsWith("CREATE UNIQUE", StringComparison.Ordinal) ? " UNIQUE" : "")} {(index.Type == 1 ? "CLUSTERED" : "NONCLUSTERED")} {text[(text.IndexOf(" ON  (", StringComparison.Ordinal) + 5)..]}" : ""))
                .Concat(checks[type.Table].Select(check => $"CHECK {check.Text}"));
            Steps.Add(new(DumpPart.Create, "TYPE", type.Schema, type.Name, Unless($"TYPE_ID({Literal(Path(type.Schema, type.Name))})",
                $"CREATE TYPE {Path(type.Schema, type.Name)} AS TABLE (\n  {string.Join(",\n  ", lines)}\n)")));
        }

        // Самите обекти.
        var sequences = (await Read("SELECT CAST(start_value AS nvarchar(40)) first_text, CAST(increment AS nvarchar(40)) step_text, CAST(minimum_value AS nvarchar(40)) low_text, " +
            "CAST(maximum_value AS nvarchar(40)) high_text, CAST(current_value AS nvarchar(40)) now_text, TYPE_NAME(system_type_id) type_text, * FROM sys.sequences", reader =>
            {
                string Get(string name) => reader.GetString(reader.GetOrdinal(name));
                var cache = reader.GetOrdinal("cache_size");
                var type = Get("type_text") is "decimal" or "numeric" ? $"{Get("type_text")}({reader.GetByte(reader.GetOrdinal("precision"))},0)" : Get("type_text");
                // Преди SQL Server 2017 не личи дали последователността изобщо е ползвана.
                var known = Enumerable.Range(0, reader.FieldCount).Any(i => reader.GetName(i) == "last_used_value");
                var used = known ? !reader.IsDBNull(reader.GetOrdinal("last_used_value")) : Get("now_text") != Get("first_text");
                var (next, low, high) = (Next(Get("now_text"), Get("step_text")), decimal.Parse(Get("low_text"), System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(Get("high_text"), System.Globalization.CultureInfo.InvariantCulture));
                return (Id: reader.GetInt32(reader.GetOrdinal("object_id")), Text: $"AS {type} START WITH {Get("first_text")} INCREMENT BY {Get("step_text")} MINVALUE {Get("low_text")} MAXVALUE {Get("high_text")}" +
                    (Has(reader, "is_cycling") ? " CYCLE" : " NO CYCLE") + (!Has(reader, "is_cached") ? " NO CACHE" : reader.IsDBNull(cache) ? " CACHE" : $" CACHE {reader.GetInt32(cache)}"),
                    Restart: used && next >= low && next <= high ? Text(next) : "");
            })).ToDictionary(sequence => sequence.Id);
        var synonyms = (await Read("SELECT object_id, base_object_name FROM sys.synonyms", reader => (reader.GetInt32(0), reader.GetString(1)))).ToDictionary();
        List<DumpStep> rows = [], finish = [], numbers = [];
        List<string> lostIndexes = [], partitioned = [];
        foreach (var item in order.Select(id => items[id]))
        {
            var path = Path(item.Schema, item.Name);
            var optional = support.Contains(item.Id);
            void Create(Definition definition) => Steps.Add(new(DumpPart.Create, item.Word, item.Schema, item.Name,
                optional ? Unless($"OBJECT_ID({Literal(path)})", definition.Sql) : definition.Sql) { Ansi = definition.Ansi, Quoted = definition.Quoted });
            if (item.Type == "SO")
            {
                Create(new($"CREATE SEQUENCE {path} {sequences[item.Id].Text}"));
                if (sequences[item.Id].Restart.Length > 0 && !optional)
                    numbers.Add(new(DumpPart.Finish, "NUMBER", item.Schema, item.Name, $"ALTER SEQUENCE {path} RESTART WITH {sequences[item.Id].Restart}"));
            }
            else if (item.Type == "SN")
                Create(new($"CREATE SYNONYM {path} FOR {synonyms[item.Id]}"));
            else if (item.Type != "U")
            {
                var module = modules[item.Id];
                Create(new(Renamed(module.Text!, path), module.Ansi, module.Quoted));
            }
            else
            {
                Create(new($"CREATE TABLE {path} (\n  {string.Join(",\n  ", columns[item.Id].Select(column => column.Line))}\n)"));
                var written = columns[item.Id].Where(column => column.Written).ToArray();
                var counter = written.FirstOrDefault(column => column.Identity);
                if (written.Length > 0)
                {
                    var step = new DumpStep(DumpPart.Rows, "TABLE", item.Schema, item.Name, "") { Rows = item.Rows, Bytes = item.Bytes };
                    Rows[step] = new($"{Quote(item.Schema)}.{Quote(item.Name)}", path, written.Select(column => (column.Name, column.Type)).ToArray(), counter.Name is not null);
                    rows.Add(step);
                }
                if (counter.Name is not null && counter.Last.Length > 0)
                {
                    // Ако таблицата е празна, сървърът дава първо самата посочена стойност, а не следващата.
                    string Reseed(string value) => $"DBCC CHECKIDENT ({Literal(path)}, RESEED, {value})";
                    var (next, limit) = (Next(counter.Last, counter.Step), counter.Kind switch { "tinyint" => 255m, "smallint" => short.MaxValue, "int" => int.MaxValue, "bigint" => long.MaxValue, _ => decimal.MaxValue });
                    numbers.Add(new(DumpPart.Finish, "NUMBER", item.Schema, item.Name, $"IF EXISTS (SELECT 1 FROM {path}) {Reseed(counter.Last)}{(next <= limit ? $" ELSE {Reseed(Text(next))}" : "")}"));
                }
                foreach (var check in checks[item.Id])
                    finish.Add(new(DumpPart.Finish, "CONSTRAINT", item.Schema, item.Name, $"ALTER TABLE {path} WITH {(check.Loose ? "NOCHECK" : "CHECK")} ADD CONSTRAINT {Quote(check.Name)} CHECK {check.Text}" +
                        (check.Disabled ? $";\nALTER TABLE {path} NOCHECK CONSTRAINT {Quote(check.Name)}" : "")));
            }
            if (!item.Relation)
                continue;
            // Подреждащият индекс е преди редовете, за да не се пренареждат после. Останалите се строят по-бързо накрая. Изглед с индекс чака редовете.
            foreach (var index in indexes[item.Id].OrderBy(index => index.Type is 1 or 5 ? 0 : 1).ThenBy(index => index.Index.Values.Kind))
            {
                if (index.Type is not (1 or 2 or 5 or 6))
                {
                    lostIndexes.Add($"{index.Index.Values.Name} ({Label(item)})");
                    continue;
                }
                if (index.Partitioned)
                    partitioned.Add(Label(item));
                var text = index.Disabled ? index.Index.Definition[..^SqlServerStructure.Disabled.Length] : index.Index.Definition;
                var sql = (SqlServerStructure.IsConstraint(index.Index) ? $"ALTER TABLE {path} ADD {text}" : text) + (index.Disabled ? $";\nALTER INDEX {Quote(index.Index.Values.Name)} ON {path} DISABLE" : "");
                if (item.Type == "U" && index is { Type: 1, Disabled: false })
                    Steps.Add(new(DumpPart.Create, "INDEX", item.Schema, item.Name, sql));
                else
                    finish.Insert(item.Type == "U" ? finish.TakeWhile(step => step.Kind != "VIEW INDEX").Count() : finish.Count, new(DumpPart.Finish, item.Type == "U" ? "INDEX" : "VIEW INDEX", item.Schema, item.Name, sql));
            }
        }
        Steps.AddRange(rows);
        Steps.AddRange(finish.Select(step => step.Kind == "VIEW INDEX" ? step with { Kind = "INDEX" } : step));

        foreach (var parts in foreign)
        {
            var (key, item) = (parts[0], items[parts[0].From]);
            var (path, to) = (Path(item.Schema, item.Name), Path(key.Schema, key.Table));
            var sql = $"ALTER TABLE {path} WITH {(key.Loose ? "NOCHECK" : "CHECK")} ADD CONSTRAINT {Quote(key.Name)} FOREIGN KEY ({string.Join(", ", parts.Select(part => Quote(part.Column)))}) " +
                $"REFERENCES {to} ({string.Join(", ", parts.Select(part => Quote(part.Reference)))}) ON DELETE {key.Delete} ON UPDATE {key.Update}{(key.Quiet ? " NOT FOR REPLICATION" : "")}" +
                (key.Disabled ? $";\nALTER TABLE {path} NOCHECK CONSTRAINT {Quote(key.Name)}" : "");
            // Свързаната таблица не е избрана и може да я няма на другото място.
            var outside = !main.Contains(key.To);
            Steps.Add(new(DumpPart.Finish, "FOREIGN KEY", item.Schema, item.Name, !outside ? sql : Unless($"OBJECT_ID({Literal(to)}, 'U')", sql, not: true,
                otherwise: Tr($"Външният ключ {key.Name} на {item.Name} не е създаден, защото тук няма таблица {key.Table}."))) { Object = key.Name, Loose = outside });
        }
        Steps.AddRange(numbers);

        foreach (var trigger in await Read("""
            SELECT t.object_id, t.parent_id, t.name, t.is_disabled FROM sys.triggers t WHERE t.parent_class = 1 AND t.is_ms_shipped = 0 ORDER BY t.parent_id, t.name
            """, reader => (Id: reader.GetInt32(0), Table: reader.GetInt32(1), Name: reader.GetString(2), Disabled: reader.GetBoolean(3))))
        {
            if (!main.Contains(trigger.Table))
                continue;
            var item = items[trigger.Table];
            if (!modules.TryGetValue(trigger.Id, out var module) || module.Text is null)
            {
                Notes.Add(Tr($"Тригерът {trigger.Name} е шифрован и не влиза."));
                continue;
            }
            Triggers.Add(trigger.Name);
            var path = Path(item.Schema, item.Name);
            Steps.Add(new(DumpPart.Finish, "TRIGGER", item.Schema, item.Name, Renamed(module.Text, Path(item.Schema, trigger.Name), path)) { Object = trigger.Name, Ansi = module.Ansi, Quoted = module.Quoted });
            if (trigger.Disabled)
                Steps.Add(new(DumpPart.Finish, "TRIGGER STATE", item.Schema, item.Name, $"ALTER TABLE {path} DISABLE TRIGGER {Quote(trigger.Name)}"));
        }

        foreach (var (id, name, value, column) in await Read("""
            SELECT p.major_id, p.name, CAST(p.value AS nvarchar(max)), COALESCE(c.name, '') FROM sys.extended_properties p
            LEFT JOIN sys.columns c ON c.object_id = p.major_id AND c.column_id = p.minor_id WHERE p.class = 1 AND (p.minor_id = 0 OR c.name IS NOT NULL) ORDER BY p.major_id, p.minor_id, p.name
            """, reader => (reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2), reader.GetString(3))))
            if (main.Contains(id) && name != "microsoft_database_tools_support" && items[id] is var item)
                Steps.Add(new(DumpPart.Finish, "COMMENT", item.Schema, item.Name, $"EXEC sys.sp_addextendedproperty {Literal(name)}, {Literal(value.Replace("\\\n", "\\ \n").Replace("\\\r", "\\ \r"))}, N'SCHEMA', {Literal(Moved(item.Schema))}, " +
                    $"N'{item.Word}', {Literal(item.Name)}{(column.Length > 0 ? $", N'COLUMN', {Literal(column)}" : "")}"));

        foreach (var item in order.Where(listed.Contains).Select(id => items[id]).OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            if (item.Relation)
                Relations.Add((item.Schema, item.Name, item.Type == "V", Label(item)));
            if (item.Type == "V")
                Views.Add(Label(item));
            else if (item.Type == "U")
                Tables.Add(new BackupTable(Label(item), "", item.Rows, item.Bytes));
            else if (item.Type is not ("SO" or "SN"))
                (item.Type == "P" ? Procedures : Functions).Add(Label(item));
        }

        // Това, което иначе би липсвало незабелязано.
        if (lostIndexes.Count > 0)
            Notes.Add(Tr($"Не влизат индекси за XML, координати и други особени видове: {MySqlBrowser.Some(lostIndexes)}."));
        if (partitioned.Count > 0)
            Notes.Add(Tr($"Таблици, разделени на дялове, стават обикновени: {MySqlBrowser.Some(partitioned.Distinct())}."));
        if (main.Where(temporal.Contains).Select(id => Label(items[id])).ToArray() is { Length: > 0 } histories)
            Notes.Add(Tr($"Таблици с история (SYSTEM_VERSIONING) стават обикновени и сървърът спира да я пази: {MySqlBrowser.Some(histories)}."));
        if (version >= 13 && (await Read("SELECT DISTINCT r.target_object_id FROM sys.security_predicates r JOIN sys.security_policies p ON p.object_id = r.object_id WHERE p.is_enabled = 1 AND r.predicate_type = 0",
            reader => reader.GetInt32(0))).Where(main.Contains).Select(id => Label(items[id])).ToArray() is { Length: > 0 } filtered)
            Notes.Add(Tr($"Правило за достъп (SECURITY POLICY) може да крие редове от тази връзка. Влизат само видимите редове, а самото правило не влиза: {MySqlBrowser.Some(filtered)}."));
        if (only is null)
        {
            var others = await Read($"""
                SELECT N{TrSql("тригер на базата ")} + name FROM sys.triggers WHERE parent_class = 0 AND is_ms_shipped = 0
                UNION ALL SELECT N{TrSql("модул от .NET ")} + name FROM sys.assemblies WHERE is_user_defined = 1
                UNION ALL SELECT N{TrSql("каталог за търсене ")} + name FROM sys.fulltext_catalogs
                UNION ALL SELECT N{TrSql("опашка ")} + name FROM sys.service_queues WHERE is_ms_shipped = 0
                """, reader => reader.GetString(0));
            if (others.Count > 0)
                Notes.Add(Tr($"Не влизат: {MySqlBrowser.Some(others)}."));
        }
    }

    private static decimal Next(string value, string step) =>
        decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var now) && decimal.TryParse(step, System.Globalization.CultureInfo.InvariantCulture, out var add) && Math.Abs(now) < 1e28m ? now + add : decimal.MaxValue;

    private static string Text(decimal value) => value.ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Команда, която се изпълнява само ако изразът е NULL, тоест обектът още го няма.</summary>
    private static string Unless(string expression, string sql, bool not = false, string otherwise = "") =>
        $"IF {expression} IS {(not ? "NOT " : "")}NULL EXEC({Literal(sql)})" + (otherwise.Length > 0 ? $" ELSE PRINT {Literal(otherwise)}" : "");

    /// <summary>
    /// Текстът на изглед, процедура, функция или тригер с новото му име. Сървърът пази какъвто текст е написан,
    /// затова след преименуване в него стои старото име, а схемата често липсва.
    /// </summary>
    /// <param name="on">Таблицата на тригера.</param>
    public static string Renamed(string definition, string path, string? on = null)
    {
        var tokens = SqlText.Tokenize(definition, out _, SqlDialect.SqlServer).Where(token => token.Kind != SqlTokenKind.Comment).ToArray();
        string Word(int index) => index < tokens.Length ? definition.Substring(tokens[index].Start, tokens[index].Length) : "";
        var at = Array.FindIndex(tokens, token => definition.AsSpan(token.Start, token.Length).Equals("CREATE", StringComparison.OrdinalIgnoreCase));
        var create = at;
        // CREATE OR ALTER VIEW
        at += Word(at + 1).Equals("OR", StringComparison.OrdinalIgnoreCase) ? 4 : 2;
        var name = Take();
        var text = new StringBuilder(definition);
        if (on is not null && Word(at).Equals("ON", StringComparison.OrdinalIgnoreCase))
        {
            at++;
            var table = Take();
            text.Remove(table.Start, table.End - table.Start).Insert(table.Start, on);
        }
        text.Remove(name.Start, name.End - name.Start).Insert(name.Start, path);
        if (create >= 0 && Word(create + 1).Equals("OR", StringComparison.OrdinalIgnoreCase))
            text.Remove(tokens[create + 1].Start, tokens[create + 3].Start - tokens[create + 1].Start);
        return text.ToString().Trim();

        (int Start, int End) Take()
        {
            if (create < 0 || at >= tokens.Length)
                throw new InvalidOperationException(Tr($"Текстът на {path} не се разпознава: {(definition.Length > 80 ? definition[..80] + "…" : definition)}"));
            var start = tokens[at].Start;
            var end = tokens[at++].End;
            while (Word(at) == ".")
            {
                while (Word(at) == ".")
                    at++;
                end = tokens[at++].End;
            }
            return (start, end);
        }
    }

    /// <summary>Низ, който сървърът чете точно както е. Наклонена черта в края на ред иначе би изчезнала заедно с новия ред.</summary>
    public static string Literal(string text) => "N'" + text.Replace("'", "''").Replace("\\\n", "\\' + N'\n").Replace("\\\r", "\\' + N'\r") + "'";

    private static string Quote(string name) => SqlDialect.SqlServer.Quote(name);
}
