using Npgsql;

namespace HandyDb;

// Структурата се чете от системните таблици. Промяната е една транзакция, така че при грешка всичко остава както е било.
internal sealed partial class PostgresBrowser
{
    public override StructureRules Structure => StructureRules.Postgres;

    public override Task<TableStructure> NewStructureAsync(string schema) => Task.FromResult(new TableStructure("", "", "", "", "", [], [], [], []));

    public override async Task<IReadOnlyList<string>> CollationsAsync() => await ReadAsync("""
        SELECT collname FROM pg_collation
        WHERE collnamespace = 'pg_catalog'::regnamespace AND collname <> 'default' AND
            collencoding IN (-1, (SELECT encoding FROM pg_database WHERE datname = current_database()))
        ORDER BY collname
        """, reader => reader.GetString(0), lifetime.Token);

    public override async Task<TableStructure> StructureAsync(SqlTable table)
    {
        await using var connection = await OpenAsync(null, lifetime.Token);
        return await StructureAsync(connection, table, lifetime.Token);
    }

    private static async Task<TableStructure> StructureAsync(NpgsqlConnection connection, SqlTable table, CancellationToken token)
    {
        var found = await ReadAsync(connection, $"""
            SELECT c.oid::int8, c.relkind::text, COALESCE(obj_description(c.oid, 'pg_class'), ''), pg_has_role(c.relowner, 'USAGE') FROM {OneTable}
            """, reader => (Id: reader.GetInt64(0), Kind: reader.GetString(1), Comment: reader.GetString(2), Owner: reader.GetBoolean(3)),
            token, [("schema", table.Schema), ("table", table.Name)]);
        if (found is not [var target])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        if (target.Kind is "v" or "m")
            throw new InvalidOperationException(Tr("Това е изглед. Структурата му се определя от неговата заявка."));
        if (target.Kind == "f")
            throw new InvalidOperationException(Tr("Това е външна таблица. Структурата ѝ е на друг сървър."));
        Task<List<T>> Read<T>(string sql, Func<NpgsqlDataReader, T> read) => ReadAsync(connection, sql, read, token, [("id", target.Id)]);

        var columns = await Read("""
            SELECT a.attname, format_type(a.atttypid, a.atttypmod), NOT a.attnotnull, COALESCE(pg_get_expr(d.adbin, d.adrelid), ''),
                a.attidentity::text, a.attgenerated::text, COALESCE(col_description(a.attrelid, a.attnum), ''),
                CASE WHEN a.attcollation <> t.typcollation THEN co.collname ELSE '' END,
                CASE WHEN co.collnamespace <> 'pg_catalog'::regnamespace THEN n.nspname ELSE '' END,
                (SELECT s.oid::regclass::text FROM pg_depend p JOIN pg_class s ON s.oid = p.objid AND s.relkind = 'S'
                    WHERE p.classid = 'pg_class'::regclass AND p.refclassid = 'pg_class'::regclass AND p.refobjid = a.attrelid
                        AND p.refobjsubid = a.attnum AND p.deptype = 'a' LIMIT 1)
            FROM pg_attribute a JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            LEFT JOIN pg_collation co ON co.oid = a.attcollation LEFT JOIN pg_namespace n ON n.oid = co.collnamespace
            WHERE a.attrelid = @id::oid AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum
            """, reader =>
            {
                string Get(int index) => reader.IsDBNull(index) ? "" : reader.GetString(index);
                var (expression, identity, generated) = (Get(3), Get(4), Get(5));
                var (kind, value) = identity.Length > 0 ? (DefaultKind.AutoIncrement, "") : generated.Length > 0 ? (DefaultKind.None, "")
                    : PostgresStructure.ReadDefault(expression);
                var collation = Get(8).Length > 0 && Get(7).Length > 0 ? $"{Quote(Get(8))}.{Quote(Get(7))}" : Get(7);
                var kept = generated.Length > 0 ? $"GENERATED ALWAYS AS ({expression}) {(generated == "v" ? "VIRTUAL" : "STORED")}"
                    : identity == "a" ? "GENERATED ALWAYS AS IDENTITY" : expression.StartsWith("nextval(", StringComparison.Ordinal) ? Tr("номерата идват от последователност (serial)") : "";
                var draft = new ColumnDraft(Get(0), PostgresStructure.ShortType(Get(1)), reader.GetBoolean(2), kind, value, Get(6), collation);
                return new ExistingColumn(draft, $"{draft} {expression} {kept}", generated.Length > 0, kept) { Sequence = Get(9) };
            });

        var indexes = await Read("""
            SELECT ic.relname, i.indisprimary, i.indisunique, am.amname, pg_get_indexdef(i.indexrelid), COALESCE(k.conname, ''),
                COALESCE(pg_get_constraintdef(k.oid), ''), COALESCE(k.contype = 'x' OR k.condeferrable, false) OR ic.reltablespace <> 0 OR NOT i.indisvalid OR ic.relispartition,
                ARRAY(SELECT COALESCE(a.attname::text, '') FROM unnest(i.indkey::int2[]) WITH ORDINALITY p(n, at)
                    LEFT JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = p.n AND p.n > 0 ORDER BY p.at),
                ARRAY(SELECT COALESCE(quote_ident(a.attname), '') FROM unnest(i.indkey::int2[]) WITH ORDINALITY p(n, at)
                    LEFT JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = p.n AND p.n > 0 ORDER BY p.at),
                ARRAY(SELECT o::int4 FROM unnest(i.indoption::int2[]) WITH ORDINALITY p(o, at) ORDER BY p.at),
                ARRAY(SELECT DISTINCT a.attname::text FROM pg_depend d JOIN pg_attribute a ON a.attrelid = d.refobjid AND a.attnum = d.refobjsubid
                    WHERE d.classid = 'pg_class'::regclass AND d.objid = i.indexrelid AND d.refclassid = 'pg_class'::regclass AND d.refobjid = i.indrelid)
            FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_am am ON am.oid = ic.relam
            LEFT JOIN pg_constraint k ON k.conindid = i.indexrelid AND k.conrelid = i.indrelid AND k.contype IN ('p', 'u', 'x')
            WHERE i.indrelid = @id::oid ORDER BY i.indisprimary DESC, ic.relname
            """, reader =>
            {
                var (method, definition, constraint) = (reader.GetString(3), reader.GetString(4), reader.GetString(5));
                var (names, quoted, options) = (reader.GetFieldValue<string[]>(8), reader.GetFieldValue<string[]>(9), reader.GetFieldValue<int[]>(10));
                IndexKind? kind = (reader.GetBoolean(1), reader.GetBoolean(2), method) switch
                {
                    (true, _, _) => IndexKind.Primary, (_, true, "btree") => IndexKind.Unique, (_, false, "btree") => IndexKind.Index,
                    (_, _, "gin") => IndexKind.Gin, (_, _, "gist") => IndexKind.Gist, _ => null
                };
                // Всичко извън прости колони (израз, WHERE, INCLUDE, друг клас) се показва, но не може да се пресъздаде оттук.
                var simple = $" USING {method} ({string.Join(", ", quoted.Select((name, at) => name + (options.ElementAtOrDefault(at) == 3 ? " DESC" : "")))})";
                var locked = kind is null || reader.GetBoolean(7) || !definition.EndsWith(simple, StringComparison.Ordinal);
                var parts = names.Select((name, at) => new IndexPart(name, "", options.ElementAtOrDefault(at) == 3)).Where(part => part.Column.Length > 0).ToArray();
                return (Index: new TableIndex(new IndexDraft(reader.GetString(0), kind ?? IndexKind.Index, parts),
                    constraint.Length > 0 ? $"CONSTRAINT {Quote(constraint)} {reader.GetString(6)}" : definition, constraint, locked),
                    Uses: reader.GetFieldValue<string[]>(11).Union(names.Where(name => name.Length > 0)).ToArray());
            });

        var constraints = await Read("""
            SELECT conname, contype::text, pg_get_constraintdef(oid),
                ARRAY(SELECT a.attname::text FROM pg_attribute a WHERE a.attrelid = conrelid AND a.attnum = ANY (conkey))
            FROM pg_constraint WHERE conrelid = @id::oid AND contype IN ('c', 'f') ORDER BY conname
            """, reader => (Name: reader.GetString(0), Foreign: reader.GetString(1) == "f",
                Definition: $"CONSTRAINT {Quote(reader.GetString(0))} {reader.GetString(2)}", Columns: reader.IsDBNull(3) ? [] : reader.GetFieldValue<string[]>(3)));

        // Изглед или изчислима колона пази колоната от махане и от друг тип.
        var users = await Read($"""
            SELECT DISTINCT a.attname, CASE v.relkind WHEN 'm' THEN {TrSql("материализираният изглед ")} ELSE {TrSql("изгледът ")} END || n.nspname || '.' || v.relname, ''
            FROM pg_depend d JOIN pg_rewrite r ON r.oid = d.objid JOIN pg_class v ON v.oid = r.ev_class JOIN pg_namespace n ON n.oid = v.relnamespace
            JOIN pg_attribute a ON a.attrelid = d.refobjid AND a.attnum = d.refobjsubid
            WHERE d.classid = 'pg_rewrite'::regclass AND d.refclassid = 'pg_class'::regclass AND d.refobjid = @id::oid AND v.oid <> @id::oid
            UNION
            SELECT a.attname, {TrSql("изчислимата колона ")} || g.attname, g.attname
            FROM pg_attrdef e JOIN pg_attribute g ON g.attrelid = e.adrelid AND g.attnum = e.adnum AND g.attgenerated <> ''
            JOIN pg_depend d ON d.classid = 'pg_attrdef'::regclass AND d.objid = e.oid AND d.refclassid = 'pg_class'::regclass AND d.refobjid = e.adrelid AND d.refobjsubid <> e.adnum
            JOIN pg_attribute a ON a.attrelid = d.refobjid AND a.attnum = d.refobjsubid
            WHERE e.adrelid = @id::oid
            ORDER BY 1, 2
            """, reader => new ColumnUse(reader.GetString(0), reader.GetString(1), true, reader.GetString(2).Length > 0 ? reader.GetString(2) : null));

        ColumnUse[] uses = [.. users,
            .. indexes.SelectMany(item => item.Uses.Select(column => new ColumnUse(column, item.Index.Values.Kind == IndexKind.Primary ? Tr("първичния ключ")
                : Tr("индекса ") + item.Index.Values.Name, false))),
            .. constraints.SelectMany(item => item.Columns.Select(column => new ColumnUse(column, (item.Foreign ? Tr("външния ключ ") : Tr("проверката ")) + item.Name, false)))];
        var definition = string.Join('\n', [target.Id.ToString(), target.Comment, .. columns.Select(column => column.Definition),
            .. indexes.Select(item => $"{item.Index.Values.Name} {item.Index.Definition}"), .. constraints.Select(item => item.Definition),
            .. users.Select(use => $"{use.Column} {use.What}")]);
        return new TableStructure(definition, "", target.Comment, "", "", columns, indexes.Select(item => item.Index).ToArray(),
            constraints.Where(item => item.Foreign).Select(item => new ExistingForeignKey(item.Name, item.Definition)).ToArray(),
            constraints.Where(item => !item.Foreign).Select(item => item.Definition).ToArray())
        {
            Uses = uses,
            Notice = target.Owner ? "" : Tr("Таблицата е на друг потребител. Само собственикът ѝ може да променя структурата.")
        };
    }

    public override Task CreateTableAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken) =>
        ExecuteAsync(plan.Statements, null, Tr("Таблицата не е създадена."), cancellationToken);

    /// <summary>Изпълнява прегледаната промяна, ако структурата още е същата, от която е съставена.</summary>
    public override Task ChangeStructureAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken) =>
        ExecuteAsync(plan.Statements, async (connection, token) =>
        {
            // Спира чуждите промени на структурата от проверката до края, без да пречи на четенето и записа.
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"LOCK TABLE {Quote(table.Schema)}.{Quote(table.Name)} IN SHARE UPDATE EXCLUSIVE MODE";
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            }
            if ((await StructureAsync(connection, table, token)).Definition != edit.From.Definition)
                throw new InvalidOperationException(Tr("Структурата е променена междувременно. Нищо не е изпълнено. Обнови и направи промените отново."));
        }, Tr("Таблицата не е променена."), cancellationToken);

    /// <summary>Изпълнява всичко в една транзакция.</summary>
    /// <param name="check">Проверка в началото на същата транзакция.</param>
    private async Task ExecuteAsync(IReadOnlyList<string> statements, Func<NpgsqlConnection, CancellationToken, Task>? check, string unchanged,
        CancellationToken cancellationToken, Func<NpgsqlConnection, CancellationToken, Task>? verify = null)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var committing = false;
        try
        {
            await using var connection = await OpenAsync(null, linked.Token, write: true);
            await using var transaction = await connection.BeginTransactionAsync(linked.Token);
            if (check is not null)
                await check(connection, linked.Token);
            foreach (var sql in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = 0;
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(linked.Token));
            }
            if (verify is not null)
                await verify(connection, linked.Token);
            // Оттук нататък прекъсване би оставило неясно дали промяната е приета.
            committing = true;
            await transaction.CommitAsync(lifetime.Token);
        }
        catch (PostgresException error)
        {
            throw new InvalidOperationException(Explain(error, unchanged), error);
        }
        catch (Exception error) when (error is NpgsqlException or OperationCanceledException && !lifetime.IsCancellationRequested)
        {
            throw new InvalidOperationException(committing ? Tr("Връзката прекъсна точно при приключването. Обнови и провери дали промяната е приета.")
                : (error is OperationCanceledException ? Tr("Прекъснато. ") : error.Message + " ") + unchanged, error);
        }
    }

    private void RequireWrites()
    {
        if (!AllowWrites)
            throw new InvalidOperationException(Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
    }
}
