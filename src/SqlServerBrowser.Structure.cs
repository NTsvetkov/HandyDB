using Microsoft.Data.SqlClient;

namespace HandyDb;

// Структурата се чете от системните таблици. Промяната е една транзакция, така че при грешка всичко остава както е било.
internal sealed partial class SqlServerBrowser
{
    public override StructureRules Structure => StructureRules.SqlServer;

    public override Task<TableStructure> NewStructureAsync(string schema) => Task.FromResult(new TableStructure("", "", "", "", "", [], [], [], []));

    // Всичките са над 5500. Остават съвременните, без вариантите за японски и за точни интервали, и тези, които вече се ползват.
    public override async Task<IReadOnlyList<string>> CollationsAsync() => await ReadAsync("""
        SELECT name COLLATE DATABASE_DEFAULT FROM fn_helpcollations()
        WHERE name LIKE '%[_]1[0-9]0[_]%' AND name NOT LIKE '%[_]KS%' AND name NOT LIKE '%[_]WS%' AND name NOT LIKE '%[_]VSS%' AND name NOT LIKE '%[_]BIN'
        UNION SELECT collation_name COLLATE DATABASE_DEFAULT FROM sys.databases WHERE collation_name IS NOT NULL
        UNION SELECT collation_name COLLATE DATABASE_DEFAULT FROM sys.columns WHERE collation_name IS NOT NULL
        UNION SELECT CONVERT(sysname, SERVERPROPERTY('Collation')) COLLATE DATABASE_DEFAULT ORDER BY 1
        """, reader => reader.GetString(0));

    public async Task<string> NewDatabaseCollationAsync() =>
        (await ReadAsync("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('Collation'))", reader => reader.GetString(0))).Single();

    public override Task<TableStructure> StructureAsync(SqlTable table) => UseAsync((connection, token) => StructureAsync(connection, null, table, token));

    private static async Task<TableStructure> StructureAsync(SqlConnection connection, SqlTransaction? transaction, SqlTable table, CancellationToken token)
    {
        var found = await ReadAsync(connection, transaction, $"""
            SELECT o.object_id, CAST(CASE WHEN o.type = 'V' THEN 1 ELSE 0 END AS bit), COALESCE(CAST(p.value AS nvarchar(4000)), ''),
                COALESCE(HAS_PERMS_BY_NAME(@full, 'OBJECT', 'ALTER'), 0), COALESCE(OBJECTPROPERTY(o.object_id, 'TableIsMemoryOptimized'), 0),
                COALESCE(OBJECTPROPERTY(o.object_id, 'TableTemporalType'), 0)
            FROM {OneTable} LEFT JOIN sys.extended_properties p ON p.class = 1 AND p.major_id = o.object_id AND p.minor_id = 0 AND p.name = 'MS_Description'
            """, reader => (Id: reader.GetInt32(0), View: reader.GetBoolean(1), Comment: reader.GetString(2), Allowed: reader.GetInt32(3) == 1,
                Memory: reader.GetInt32(4) == 1, Temporal: reader.GetInt32(5) != 0),
            token, 15, ("@schema", table.Schema), ("@table", table.Name), ("@full", Target(table)));
        if (found is not [var target])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        if (target.View)
            throw new InvalidOperationException(Tr("Това е изглед. Структурата му се определя от неговата заявка."));
        Task<List<T>> Read<T>(string sql, Func<SqlDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token, 15, ("@id", target.Id));

        var columns = await Read("""
            SELECT c.name AS column_name, t.name AS type_name, t.is_user_defined, SCHEMA_NAME(t.schema_id) AS type_schema, COALESCE(d.definition, '') AS default_text,
                COALESCE(d.name, '') AS default_name, COALESCE(k.definition, '') AS computed_text, COALESCE(k.is_persisted, 0) AS persisted,
                CONCAT(CAST(i.seed_value AS nvarchar(40)), ',', CAST(i.increment_value AS nvarchar(40))) AS counter,
                CASE WHEN c.collation_name <> CONVERT(sysname, DATABASEPROPERTYEX(DB_NAME(), 'Collation')) THEN c.collation_name ELSE '' END AS own_collation,
                COALESCE(CAST(p.value AS nvarchar(4000)), '') AS comment, c.*
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
            LEFT JOIN sys.computed_columns k ON k.object_id = c.object_id AND k.column_id = c.column_id
            LEFT JOIN sys.identity_columns i ON i.object_id = c.object_id AND i.column_id = c.column_id
            LEFT JOIN sys.extended_properties p ON p.class = 1 AND p.major_id = c.object_id AND p.minor_id = c.column_id AND p.name = 'MS_Description'
            WHERE c.object_id = @id ORDER BY c.column_id
            """, reader =>
            {
                string Get(string name) => reader.GetString(reader.GetOrdinal(name));
                // Част от тези свойства ги няма в по-старите сървъри.
                var present = Enumerable.Range(0, reader.FieldCount).ToLookup(reader.GetName);
                bool Has(string name) => present[name].Any() && reader.GetValue(present[name].First()) is not DBNull and var value && Convert.ToInt32(value) != 0;
                var (expression, computed) = (Get("default_text"), Get("computed_text"));
                var type = Has("is_user_defined") ? $"{Quote(Get("type_schema"))}.{Quote(Get("type_name"))}"
                    : Get("type_name") == "timestamp" ? "rowversion"
                    : TypeText(Get("type_name"), reader.GetInt16(reader.GetOrdinal("max_length")), reader.GetByte(reader.GetOrdinal("precision")), reader.GetByte(reader.GetOrdinal("scale")));
                var closed = computed.Length > 0 ? $"AS {computed}{(Has("persisted") ? " PERSISTED" : "")}" : type == "rowversion" ? Tr("номерът се сменя от сървъра при всеки запис")
                    : string.Join(", ", new[] { ("is_sparse", "SPARSE"), ("is_column_set", "COLUMN_SET"), ("is_filestream", "FILESTREAM"), ("is_masked", Tr("маскирана")), ("encryption_type", Tr("шифрована")),
                        ("generated_always_type", "GENERATED ALWAYS"), ("xml_collection_id", Tr("XML схема")) }.Where(item => Has(item.Item1)).Select(item => item.Item2));
                // Стойност, зададена със стария sp_bindefault, е общ обект, а не част от таблицата.
                if (closed.Length == 0 && Has("default_object_id") && expression.Length == 0)
                    closed = Tr("обща стойност по подразбиране (sp_bindefault)");
                var identity = Has("is_identity");
                var (kind, value) = identity ? (DefaultKind.AutoIncrement, "") : SqlServerStructure.ReadDefault(expression);
                var kept = closed.Length > 0 ? closed : identity ? $"IDENTITY({Get("counter")})" : Has("is_rowguidcol") ? "ROWGUIDCOL" : "";
                var draft = new ColumnDraft(Get("column_name"), type, Has("is_nullable"), kind, value, Get("comment"), Get("own_collation"));
                return new ExistingColumn(draft, $"{draft} {expression} {kept}", closed.Length > 0, kept) { DefaultName = Get("default_name") };
            });

        var indexes = (await IndexesAsync(connection, transaction, $"i.object_id = {target.Id}", _ => Target(table), spaces: true, token)).Select(item => item.Index).ToArray();

        var links = (await Read("""
            SELECT f.object_id, f.name, f.is_disabled, f.delete_referential_action_desc, f.update_referential_action_desc,
                CAST(CASE WHEN f.parent_object_id = @id THEN 1 ELSE 0 END AS bit), CAST(CASE WHEN f.referenced_object_id = @id THEN 1 ELSE 0 END AS bit),
                OBJECT_SCHEMA_NAME(f.parent_object_id), OBJECT_NAME(f.parent_object_id), OBJECT_SCHEMA_NAME(f.referenced_object_id), OBJECT_NAME(f.referenced_object_id), c.name, r.name
            FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
            JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id
            JOIN sys.columns r ON r.object_id = k.referenced_object_id AND r.column_id = k.referenced_column_id
            WHERE f.parent_object_id = @id OR f.referenced_object_id = @id ORDER BY f.name, f.object_id, k.constraint_column_id
            """, reader => (Id: reader.GetInt32(0), Name: reader.GetString(1), Disabled: reader.GetBoolean(2), Delete: reader.GetString(3).Replace('_', ' '), Update: reader.GetString(4).Replace('_', ' '),
                Own: reader.GetBoolean(5), Inbound: reader.GetBoolean(6), From: $"{reader.GetString(7)}.{reader.GetString(8)}", To: $"{Quote(reader.GetString(9))}.{Quote(reader.GetString(10))}",
                Column: reader.GetString(11), Reference: reader.GetString(12)))).GroupBy(row => row.Id).Select(group => group.ToArray()).ToArray();
        var foreign = links.Where(rows => rows[0].Own).Select(rows => new ExistingForeignKey(rows[0].Name,
            $"CONSTRAINT {Quote(rows[0].Name)} FOREIGN KEY ({string.Join(", ", rows.Select(row => Quote(row.Column)))}) REFERENCES {rows[0].To} ({string.Join(", ", rows.Select(row => Quote(row.Reference)))}) " +
            $"ON DELETE {rows[0].Delete} ON UPDATE {rows[0].Update}{(rows[0].Disabled ? SqlServerStructure.Disabled : "")}")).ToArray();

        var checks = (await Read("""
            SELECT k.name, k.definition, k.is_disabled, COALESCE(c.name, '')
            FROM sys.check_constraints k
            LEFT JOIN sys.sql_expression_dependencies d ON d.referencing_id = k.object_id AND d.referenced_id = k.parent_object_id AND d.referenced_minor_id > 0
            LEFT JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = d.referenced_minor_id
            WHERE k.parent_object_id = @id ORDER BY k.name
            """, reader => (Name: reader.GetString(0), Definition: $"CONSTRAINT {Quote(reader.GetString(0))} CHECK {reader.GetString(1)}{(reader.GetBoolean(2) ? SqlServerStructure.Disabled : "")}",
                Column: reader.GetString(3)))).ToArray();

        // Изглед със SCHEMABINDING или изчислима колона пази колоната. За обикновените изгледи сървърът знае само таблицата.
        var users = await Read("""
            SELECT DISTINCT CASE WHEN d.is_schema_bound_reference = 1 THEN c.name ELSE '' END, d.is_schema_bound_reference, RTRIM(o.type), s.name + '.' + o.name, g.name
            FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id = d.referencing_id AND o.type NOT IN ('C', 'D') JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.columns c ON c.object_id = d.referenced_id AND c.column_id = d.referenced_minor_id
            LEFT JOIN sys.columns g ON o.type = 'U' AND g.object_id = d.referencing_id AND g.column_id = d.referencing_minor_id
            WHERE d.referencing_class = 1 AND d.referenced_id = @id AND (d.is_schema_bound_reference = 0 OR d.referenced_minor_id > 0) ORDER BY 1, 4
            """, reader => new ColumnUse(reader.GetString(0), reader.IsDBNull(4) ? $"{Kind(reader.GetString(2))} {reader.GetString(3)}" : Tr($"изчислимата колона {reader.GetString(4)}"),
                reader.GetBoolean(1), reader.IsDBNull(4) ? null : reader.GetString(4)));

        var filters = await Read("""
            SELECT c.name, i.name FROM sys.sql_expression_dependencies d
            JOIN sys.indexes i ON i.object_id = d.referencing_id AND i.index_id = d.referencing_minor_id
            JOIN sys.columns c ON c.object_id = d.referenced_id AND c.column_id = d.referenced_minor_id
            WHERE d.referencing_class = 7 AND d.referencing_id = @id AND d.referenced_id = @id ORDER BY 1, 2
            """, reader => new ColumnUse(reader.GetString(0), SqlServerStructure.FilterUse + reader.GetString(1), true));

        ColumnUse[] uses = [.. users, .. filters,
            .. indexes.SelectMany(index => index.Values.Parts.Select(part => new ColumnUse(part.Column, SqlServerStructure.IndexUse + index.Values.Name, false))),
            .. links.Where(rows => rows[0].Own).SelectMany(rows => rows.Select(row => new ColumnUse(row.Column, SqlServerStructure.ForeignUse + row.Name, false))),
            // Ключ на таблицата към самата нея може да се махне оттук, а чуждият не може.
            .. links.Where(rows => rows[0].Inbound).SelectMany(rows => rows.Select(row => row.Own ? new ColumnUse(row.Reference, SqlServerStructure.ForeignUse + row.Name, false)
                : new ColumnUse(row.Reference, Tr($"{SqlServerStructure.InboundUse}{row.Name} от таблицата {row.From}"), true))),
            .. checks.Where(check => check.Column.Length > 0).Select(check => new ColumnUse(check.Column, SqlServerStructure.CheckUse + check.Name, false))];
        var definitions = checks.Select(check => check.Definition).Distinct().ToArray();
        return new TableStructure(string.Join('\n', [target.Id.ToString(), target.Comment, .. columns.Select(column => $"{column.Definition} {column.DefaultName}"),
            .. indexes.Select(index => index.Definition), .. foreign.Select(key => key.Definition), .. definitions, .. uses.Select(use => use.ToString())]),
            "", target.Comment, "", "", columns, indexes, foreign, definitions)
        {
            Uses = uses,
            Notice = !target.Allowed ? Tr("Потребителят на тази връзка няма право да променя структурата на таблицата.")
                : target.Memory ? Tr("Таблицата е в паметта (MEMORY_OPTIMIZED). Сървърът не приема повечето промени оттук.")
                : target.Temporal ? Tr("Таблицата пази история (SYSTEM_VERSIONING). Сървърът може да откаже част от промените.") : ""
        };
    }

    /// <summary>Индексите и ключовете заедно с пълната им команда.</summary>
    /// <param name="where">Условие за sys.indexes i.</param>
    /// <param name="target">Името на таблицата в командата според object_id.</param>
    /// <param name="spaces">Да посочи ли и мястото на диска, когато не е обичайното.</param>
    internal static async Task<List<(int Table, TableIndex Index, byte Type, bool Disabled, bool Partitioned)>> IndexesAsync(SqlConnection connection, SqlTransaction? transaction,
        string where, Func<int, string> target, bool spaces, CancellationToken token) => (await ReadAsync(connection, transaction, $"""
            SELECT i.object_id, i.index_id, i.name, i.type, i.is_primary_key, i.is_unique_constraint, i.is_unique, COALESCE(i.filter_definition, ''), i.is_disabled, i.fill_factor, i.is_padded,
                i.ignore_dup_key, i.allow_row_locks, i.allow_page_locks, i.type_desc, COALESCE(s.type, 'FG'), COALESCE(s.name, ''), ISNULL(s.is_default, 1),
                COALESCE((SELECT MAX(p.data_compression_desc) FROM sys.partitions p WHERE p.object_id = i.object_id AND p.index_id = i.index_id), 'NONE'),
                COALESCE(c.name, ''), ISNULL(k.is_descending_key, 0), CAST(CASE WHEN k.key_ordinal > 0 THEN 1 ELSE 0 END AS bit)
            FROM sys.indexes i LEFT JOIN sys.data_spaces s ON s.data_space_id = i.data_space_id
            LEFT JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id
            LEFT JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id
            WHERE {where} AND i.type > 0 AND i.is_hypothetical = 0
            ORDER BY i.object_id, i.is_primary_key DESC, i.name, CASE WHEN k.key_ordinal > 0 THEN 0 ELSE 1 END, k.key_ordinal, k.index_column_id
            """, reader => (Table: reader.GetInt32(0), Id: reader.GetInt32(1), Name: reader.GetString(2), Type: reader.GetByte(3), Primary: reader.GetBoolean(4), Constraint: reader.GetBoolean(5), Unique: reader.GetBoolean(6),
                Filter: reader.GetString(7), Disabled: reader.GetBoolean(8), Fill: reader.GetByte(9), Padded: reader.GetBoolean(10), Ignore: reader.GetBoolean(11), RowLocks: reader.GetBoolean(12),
                PageLocks: reader.GetBoolean(13), Kind: reader.GetString(14), Space: reader.GetString(15).Trim(), SpaceName: reader.GetString(16), DefaultSpace: reader.GetBoolean(17), Compression: reader.GetString(18),
                Column: reader.GetString(19), Descending: reader.GetBoolean(20), Key: reader.GetBoolean(21)), token, 60))
            .GroupBy(row => (row.Table, row.Id)).Select(group =>
            {
                var index = group.First();
                var layout = index.Type switch { 1 => "CLUSTERED", 2 => "NONCLUSTERED", _ => index.Kind };
                var settings = string.Join(", ", new[]
                {
                    index.Fill is > 0 and < 100 ? $"FILLFACTOR = {index.Fill}" : "", index.Padded ? "PAD_INDEX = ON" : "", index.Ignore ? "IGNORE_DUP_KEY = ON" : "",
                    index.RowLocks || index.Type > 2 ? "" : "ALLOW_ROW_LOCKS = OFF", index.PageLocks || index.Type > 2 ? "" : "ALLOW_PAGE_LOCKS = OFF", index.Compression is "ROW" or "PAGE" ? $"DATA_COMPRESSION = {index.Compression}" : ""
                }.Where(text => text.Length > 0));
                settings = (settings.Length > 0 ? $" WITH ({settings})" : "") + (index.DefaultSpace || !spaces ? "" : $" ON {Quote(index.SpaceName)}");
                var parts = group.Where(row => row.Column.Length > 0).ToArray();
                var keys = string.Join(", ", parts.Where(row => row.Key).Select(row => Quote(row.Column) + (row.Descending ? " DESC" : "")));
                var included = string.Join(", ", parts.Where(row => !row.Key).Select(row => Quote(row.Column)));
                var constraint = index.Primary || index.Constraint;
                var definition = constraint ? $"CONSTRAINT {Quote(index.Name)} {(index.Primary ? "PRIMARY KEY" : "UNIQUE")} {layout} ({keys}){settings}"
                    : $"CREATE {(index.Unique ? "UNIQUE " : "")}{layout} INDEX {Quote(index.Name)} ON {target(index.Table)}{(index.Type == 5 ? "" : $" ({(keys.Length > 0 ? keys : included)})")}" +
                        (keys.Length > 0 && included.Length > 0 ? $" INCLUDE ({included})" : "") + (index.Filter.Length > 0 ? $" WHERE {index.Filter}" : "") + settings;
                var locked = index.Type is not (1 or 2) || included.Length > 0 || index.Filter.Length > 0 || index.Disabled || index.Space != "FG";
                return (index.Table, new TableIndex(new IndexDraft(index.Name, index.Primary ? IndexKind.Primary : index.Unique ? IndexKind.Unique : IndexKind.Index,
                    parts.Select(row => new IndexPart(row.Column, "", row.Descending)).ToArray()), definition + (index.Disabled ? SqlServerStructure.Disabled : ""), layout + settings, locked), index.Type, index.Disabled, index.Space == "PS");
            }).ToList();

    private static string Kind(string type) => type switch
    {
        "V" => Tr("изгледът"), "P" or "PC" => Tr("процедурата"), "TR" => Tr("тригерът"), "FN" or "IF" or "TF" or "FS" or "FT" or "AF" => Tr("функцията"),
        "U" => Tr("таблицата"), "SN" => Tr("синонимът"), "SO" => Tr("последователността"), _ => Tr("обектът")
    };

    public override Task CreateTableAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken) =>
        ExecuteAsync(plan.Statements, null, Tr("Таблицата не е създадена."), cancellationToken);

    /// <summary>Изпълнява прегледаната промяна, ако структурата още е същата, от която е съставена.</summary>
    public override Task ChangeStructureAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken) =>
        ExecuteAsync(plan.Statements, async (connection, transaction, token) =>
        {
            // Заключва таблицата от проверката до края. Самото четене на един ред не е важно.
            await ReadAsync(connection, transaction, $"SELECT TOP 1 1 FROM {Target(table)} WITH (TABLOCKX, HOLDLOCK)", reader => reader.GetInt32(0), token, 15);
            if ((await StructureAsync(connection, transaction, table, token)).Definition != edit.From.Definition)
                throw new InvalidOperationException(Tr("Структурата е променена междувременно. Нищо не е изпълнено. Обнови и направи промените отново."));
        }, Tr("Таблицата не е променена."), cancellationToken);

    public Task CreateSchemaAsync(StructurePlan plan) => ExecuteAsync(plan.Statements, null, Tr("Схемата не е създадена."), default);

    public Task CreateDatabaseAsync(StructurePlan plan) => ExecuteAloneAsync(plan.Statements[0], Tr("Базата не е създадена."), default);

    /// <summary>Изпълнява всичко в една транзакция.</summary>
    /// <param name="check">Проверка в началото на същата транзакция.</param>
    private Task ExecuteAsync(IReadOnlyList<string> statements, Func<SqlConnection, SqlTransaction, CancellationToken, Task>? check, string unchanged, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, token) =>
        {
            await RunAsync(connection, null, "SET XACT_ABORT ON", token);
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using var ending = new TransactionEnd(transaction);
            if (check is not null)
                await check(connection, transaction, token);
            foreach (var sql in statements)
                await RunAsync(connection, transaction, sql, token);
            token.ThrowIfCancellationRequested();
            try
            {
                // Оттук нататък прекъсване би оставило неясно дали промяната е приета.
                await transaction.CommitAsync(lifetime.Token);
            }
            catch (SqlException error)
            {
                throw new InvalidOperationException(Tr("Връзката прекъсна точно при приключването. Обнови и провери дали промяната е приета."), error);
            }
            return true;
        }, cancellationToken, unchanged: unchanged);
    }

    /// <summary>За бази сървърът не приема транзакция: заявката или минава цялата, или не прави нищо.</summary>
    private Task ExecuteAloneAsync(string sql, string unchanged, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, token) =>
        {
            await RunAsync(connection, null, sql, token);
            return true;
        }, cancellationToken, unchanged: unchanged);
    }

    private static async Task RunAsync(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 0;
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
    }

    private void RequireWrites()
    {
        if (!AllowWrites)
            throw new InvalidOperationException(Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
    }
}
