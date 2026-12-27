using Npgsql;

namespace HandyDb;

// Изгледи, тригери, процедури и функции в PostgreSQL.
internal sealed partial class PostgresBrowser
{
    // Функциите от разширенията са на самите тях. Частите на разделена таблица повтарят тригерите ѝ.
    private const string Routines = """
        (SELECT c.oid, 0 AS kind, n.nspname::text AS schema, c.relname::text AS name, '' AS on_table, '' AS signature
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind IN ('v', 'm')
        UNION ALL SELECT t.oid, 1, n.nspname::text, t.tgname::text, c.relname::text, ''
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE NOT t.tgisinternal AND COALESCE(to_jsonb(t) ->> 'tgparentid', '0') = '0'
        UNION ALL SELECT p.oid, CASE p.prokind WHEN 'p' THEN 2 ELSE 3 END, n.nspname::text, p.proname::text, '', '(' || pg_get_function_identity_arguments(p.oid) || ')'
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE p.prokind IN ('f', 'p', 'w') AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')) r
        """;

    public override async Task<IReadOnlyList<SqlRoutine>> RoutinesAsync(string? schema = null) => await ReadAsync($"""
        SELECT r.schema, r.kind, r.name, r.on_table, r.signature FROM {Routines}
        WHERE {(schema is null ? "r.schema !~ '^pg_' AND r.schema <> 'information_schema'" : "r.schema = @schema")}
        ORDER BY r.schema, r.kind, r.name, r.on_table, r.signature
        """, reader => new SqlRoutine(this, reader.GetString(0), (RoutineKind)reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)),
        lifetime.Token, schema is null ? [] : [("schema", schema)]);

    private static async Task<uint> OidAsync(NpgsqlConnection connection, SqlRoutine routine, CancellationToken token) => await ReadAsync(connection,
        $"SELECT r.oid FROM {Routines} WHERE r.schema = @schema AND r.kind = @kind AND r.name = @name AND r.on_table = @table AND r.signature = @signature", reader => reader.GetFieldValue<uint>(0), token,
        [("schema", routine.Schema), ("kind", (int)routine.Kind), ("name", routine.Name), ("table", routine.Table), ("signature", routine.Signature)]) is [var oid] ? oid : throw Gone(routine);

    private static string Path(string schema, string name) => $"{Quote(schema)}.{Quote(name)}";

    public override async Task<RoutineCode> RoutineCodeAsync(SqlRoutine routine)
    {
        await using var connection = await OpenAsync(null, lifetime.Token);
        return await RoutineCodeAsync(connection, routine, lifetime.Token);
    }

    private static async Task<RoutineCode> RoutineCodeAsync(NpgsqlConnection connection, SqlRoutine routine, CancellationToken token)
    {
        (string, object)[] id = [("id", (long)await OidAsync(connection, routine, token))];
        var path = Path(routine.Schema, routine.Name);
        if (routine.Kind == RoutineKind.View)
        {
            var (materialized, options, body) = (await ReadAsync(connection, "SELECT relkind = 'm', COALESCE(array_to_string(reloptions, ', '), ''), pg_get_viewdef(oid, true) FROM pg_class WHERE oid = @id::oid",
                reader => (reader.GetBoolean(0), reader.GetString(1), reader.GetString(2)), token, id)).Single();
            return new RoutineCode($"CREATE {(materialized ? "MATERIALIZED" : "OR REPLACE")} VIEW {path}{(options.Length > 0 ? $" WITH ({options})" : "")} AS\n{body}",
                materialized ? Tr("Материализираният изглед не може да се замени. Изтрий го и го създай с новия код.") : null);
        }
        if (routine.Kind != RoutineKind.Trigger)
            return new RoutineCode((await ReadAsync(connection, "SELECT pg_get_functiondef(@id::oid)", reader => reader.GetString(0), token, id)).Single().TrimEnd());
        var (sql, enabled, comment) = (await ReadAsync(connection, "SELECT pg_get_triggerdef(oid), tgenabled::text, obj_description(oid, 'pg_trigger') FROM pg_trigger WHERE oid = @id::oid",
            reader => (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)), token, id)).Single();
        var table = Path(routine.Schema, routine.Table);
        List<string> after = [];
        if (enabled != "O")
            after.Add($"ALTER TABLE {table} {enabled switch { "D" => "DISABLE", "R" => "ENABLE REPLICA", _ => "ENABLE ALWAYS" }} TRIGGER {Quote(routine.Name)}");
        if (comment is not null)
            after.Add($"COMMENT ON TRIGGER {Quote(routine.Name)} ON {table} IS '{comment.Replace("'", "''")}'");
        return new RoutineCode(sql) { After = after };
    }

    protected override string DropSql(SqlRoutine routine) => routine.Kind == RoutineKind.Trigger
        ? $"DROP TRIGGER {Quote(routine.Name)} ON {Path(routine.Schema, routine.Table)}"
        : $"DROP {routine.Kind.ToString().ToUpperInvariant()} {Path(routine.Schema, routine.Name)}{routine.Signature}";

    protected override Task<(IReadOnlyList<string> Statements, string? Warning)> ReplaceAsync(SqlRoutine routine, RoutineCode from, RoutineHeader header, string sql) =>
        Task.FromResult<(IReadOnlyList<string>, string?)>(routine.Kind == RoutineKind.Trigger
            ? ([DropSql(routine), header.Rewrite(sql, "CREATE", Quote(routine.Name)), .. from.After], null)
            : ([header.Rewrite(sql, "CREATE OR REPLACE", Path(routine.Schema, routine.Name))], null));

    public override Task RunRoutineAsync(RoutinePlan plan, CancellationToken cancellationToken)
    {
        var before = 0L;
        async Task<long> Count(NpgsqlConnection connection, CancellationToken token) => (await ReadAsync(connection,
            "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @schema AND p.proname = @name",
            reader => reader.GetInt64(0), token, [("schema", plan.Schema), ("name", plan.Name)])).Single();
        var replaces = plan is { Routine: not null, Drops: false, Kind: RoutineKind.Procedure or RoutineKind.Function };
        return ExecuteAsync(plan.Statements.Select(Whole).ToArray(), plan.Routine is null ? null : async (connection, token) =>
        {
            RequireSame(plan.From, await RoutineCodeAsync(connection, plan.Routine, token));
            before = await Count(connection, token);
        }, plan.Unchanged, cancellationToken, !replaces ? null : async (connection, token) =>
        {
            // При други параметри PostgreSQL прави втора функция със същото име, а старата остава.
            if (await Count(connection, token) != before)
                throw new InvalidOperationException(Tr("Видовете на параметрите са други и PostgreSQL би направил втора функция със същото име, вместо да смени тази. Нищо не е променено. " +
                    "Създай я като нова и изтрий старата."));
        });
    }

    public override async Task<RoutineCallInfo> CallInfoAsync(SqlRoutine routine)
    {
        await using var connection = await OpenAsync(null, lifetime.Token);
        var token = lifetime.Token;
        (string, object)[] id = [("id", (long)await OidAsync(connection, routine, token))];
        if ((await ReadAsync(connection, "SELECT prorettype::regtype::text FROM pg_proc WHERE oid = @id::oid", reader => reader.GetString(0), token, id)).Single() is "trigger" or "event_trigger")
            return new RoutineCallInfo([], Blocked: Tr("Тази функция се вика само от тригер."));
        // Колоните на RETURNS TABLE и върнатите параметри на функция не се подават.
        var parameters = await ReadAsync(connection, """
            SELECT COALESCE(p.proargnames[u.n], ''), format_type(u.type, NULL), COALESCE(p.proargmodes[u.n]::text, 'i'), t.typname::text, t.typcategory::text, pg_get_function_arg_default(p.oid, u.n::int)
            FROM pg_proc p CROSS JOIN LATERAL unnest(COALESCE(p.proallargtypes, p.proargtypes::oid[])) WITH ORDINALITY u (type, n) JOIN pg_type t ON t.oid = u.type
            WHERE p.oid = @id::oid AND COALESCE(p.proargmodes[u.n]::text, 'i') <> 't' AND (p.prokind = 'p' OR COALESCE(p.proargmodes[u.n]::text, 'i') <> 'o') ORDER BY u.n
            """, reader =>
            {
                var (mode, type) = (reader.GetString(2), reader.GetString(3));
                return new RoutineParameter(reader.GetString(0), reader.GetString(1) + (mode == "v" ? Variadic : ""), mode switch { "o" => ArgumentWay.Out, "b" => ArgumentWay.InOut, _ => ArgumentWay.In },
                    type is "int2" or "int4" or "int8" or "numeric" or "float4" or "float8" ? ArgumentKind.Number : reader.GetString(4) == "S" ? ArgumentKind.Text : ArgumentKind.Other,
                    !reader.IsDBNull(5), reader.IsDBNull(5) ? null : reader.GetString(5));
            }, token, id);
        return new RoutineCallInfo(parameters.Select((parameter, index) => parameter.Name.Length > 0 ? parameter : parameter with { Name = $"${index + 1}" }).ToArray(), routine.Kind == RoutineKind.Function);
    }

    private const string Variadic = " (VARIADIC)";

    public override IReadOnlyList<string> CallStatements(SqlRoutine routine, RoutineCallInfo info, IReadOnlyList<RoutineArgument> arguments)
    {
        var named = arguments.All(argument => !argument.Parameter.Name.StartsWith('$'));
        var values = (named ? arguments.Where(argument => !argument.Omitted) : WithoutTail(arguments)).Select(argument =>
        {
            var parameter = argument.Parameter;
            var variadic = parameter.Type.EndsWith(Variadic, StringComparison.Ordinal);
            var value = ValueSql(argument);
            // С типа сървърът избира точната от няколко функции с едно име.
            return (variadic ? "VARIADIC " : "") + (named ? $"{Quote(parameter.Name)} => " : "") + (value[0] == '-' ? $"({value})" : value) + "::" + (variadic ? parameter.Type[..^Variadic.Length] : parameter.Type);
        });
        return [$"{(info.Rows ? "SELECT * FROM" : "CALL")} {Path(routine.Schema, routine.Name)}({string.Join(", ", values)})"];
    }

    public override async Task<RoutineResult> CallAsync(SqlRoutine routine, IReadOnlyList<string> statements, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var unchanged = Tr("Промените са отменени, освен тези, които процедурата сама е потвърдила с COMMIT.");
        List<SqlQueryResult> results = [];
        List<string> messages = [];
        try
        {
            // Без обща транзакция, защото в нея процедура с COMMIT не може да работи.
            await using var connection = await OpenAsync(null, linked.Token, write: true, transfer: true);
            connection.Notice += (_, e) => messages.Add(e.Notice.MessageText);
            foreach (var sql in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.AllResultTypesAreUnknown = true;
                await ReadResultsAsync(command, results, linked.Token);
            }
            return new RoutineResult(results, messages);
        }
        catch (OperationCanceledException error)
        {
            throw new OperationCanceledException(Tr("Прекъснато. ") + unchanged, error, linked.Token);
        }
        catch (PostgresException error)
        {
            throw new InvalidOperationException(Explain(error, unchanged), error);
        }
    }
}
