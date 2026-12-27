using MySqlConnector;

namespace HandyDb;

// Изгледи, тригери, процедури и функции в MySQL и MariaDB.
internal sealed partial class MySqlBrowser
{
    public override async Task<IReadOnlyList<SqlRoutine>> RoutinesAsync(string? schema = null)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(lifetime.Token);
        string In(string column) => schema is null ? $"{column} NOT IN ('information_schema', 'performance_schema', 'mysql', 'sys')" : $"{column} = @schema";
        var rows = await ReadAsync(connection, $"""
            SELECT 0, TABLE_SCHEMA, TABLE_NAME, '' FROM information_schema.TABLES WHERE TABLE_TYPE = 'VIEW' AND {In("TABLE_SCHEMA")}
            UNION ALL SELECT 1, TRIGGER_SCHEMA, TRIGGER_NAME, EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE {In("TRIGGER_SCHEMA")}
            UNION ALL SELECT CASE ROUTINE_TYPE WHEN 'PROCEDURE' THEN 2 ELSE 3 END, ROUTINE_SCHEMA, ROUTINE_NAME, '' FROM information_schema.ROUTINES
                WHERE ROUTINE_TYPE IN ('PROCEDURE', 'FUNCTION') AND {In("ROUTINE_SCHEMA")}
            ORDER BY 1, 2, 3
            """, lifetime.Token, schema is null ? [] : [("@schema", schema)]);
        return rows.Select(row => new SqlRoutine(this, row[1]!, (RoutineKind)int.Parse(row[0]!), row[2]!, row[3]!)).ToArray();
    }

    /// <summary>Отделна връзка към базата, в която настройките за кода не засягат другата работа.</summary>
    private async Task<MySqlConnection> OpenRoutineAsync(string schema, CancellationToken token)
    {
        var connection = new MySqlConnection(new MySqlConnectionStringBuilder(connectionString)
        {
            Database = schema, Pooling = false, AllowLoadLocalInfile = false, AllowUserVariables = true, DefaultCommandTimeout = 0
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(token);
            await ExecuteAsync(connection, "SET SESSION lock_wait_timeout = 10, sql_quote_show_create = 1", token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public override async Task<RoutineCode> RoutineCodeAsync(SqlRoutine routine)
    {
        await using var connection = await OpenRoutineAsync(routine.Schema, lifetime.Token);
        return await RoutineCodeAsync(connection, routine, lifetime.Token);
    }

    private static async Task<RoutineCode> RoutineCodeAsync(MySqlConnection connection, SqlRoutine routine, CancellationToken token)
    {
        List<string?[]> rows;
        try
        {
            rows = await ReadAsync(connection, $"SHOW CREATE {Command(routine.Kind)} {Quote(routine.Name)}", token);
        }
        catch (MySqlException error) when (error.ErrorCode is MySqlErrorCode.NoSuchTable or MySqlErrorCode.StoredProcedureDoesNotExist or MySqlErrorCode.TriggerDoesNotExist)
        {
            throw Gone(routine);
        }
        if (rows is not [var row])
            throw Gone(routine);
        if (routine.Kind == RoutineKind.View)
            return new RoutineCode(row[1]!);
        if (row[2] is not { } sql)
            return new RoutineCode("", Tr("Потребителят няма право да вижда кода. Той е на друг потребител."));
        if (routine.Kind == RoutineKind.Trigger)
            sql = await WithOrderAsync(connection, routine, sql, token);
        return new RoutineCode(sql)
        {
            // Сървърът пази тези настройки заедно с кода и той работи според тях.
            Before = [$"SET sql_mode = '{row[1]}'", $"SET collation_connection = '{row[4]}'"]
        };
    }

    /// <summary>При няколко тригера за едно и също събитие новият отива последен, освен ако не е казано преди кой е.</summary>
    private static async Task<string> WithOrderAsync(MySqlConnection connection, SqlRoutine routine, string sql, CancellationToken token)
    {
        var next = await ReadAsync(connection, """
            SELECT n.TRIGGER_NAME FROM information_schema.TRIGGERS t JOIN information_schema.TRIGGERS n ON n.TRIGGER_SCHEMA = t.TRIGGER_SCHEMA AND n.EVENT_OBJECT_TABLE = t.EVENT_OBJECT_TABLE
                AND n.ACTION_TIMING = t.ACTION_TIMING AND n.EVENT_MANIPULATION = t.EVENT_MANIPULATION AND n.ACTION_ORDER > t.ACTION_ORDER
            WHERE t.TRIGGER_SCHEMA = @schema AND n.TRIGGER_SCHEMA = @schema AND t.TRIGGER_NAME = @name ORDER BY n.ACTION_ORDER LIMIT 1
            """, token, ("@schema", routine.Schema), ("@name", routine.Name));
        if (next is not [[{ } after]])
            return sql;
        var tokens = SqlText.Tokenize(sql, out _).Where(item => item.Kind != SqlTokenKind.Comment).ToArray();
        bool Is(int index, string word) => index < tokens.Length && sql.AsSpan(tokens[index].Start, tokens[index].Length).Equals(word, StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < tokens.Length; i++)
            if (Is(i, "FOR") && Is(i + 1, "EACH") && Is(i + 2, "ROW"))
                return Is(i + 3, "PRECEDES") || Is(i + 3, "FOLLOWS") ? sql : sql.Insert(tokens[i + 2].End, $" PRECEDES {Quote(after)}");
        return sql;
    }

    private bool? mariaDb;

    /// <summary>MariaDB заменя кода с една команда. MySQL може така само за изгледите.</summary>
    private async Task<bool> IsMariaDbAsync()
    {
        if (mariaDb is null)
        {
            await using var connection = new MySqlConnection(connectionString);
            await connection.OpenAsync(lifetime.Token);
            mariaDb = connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        }
        return mariaDb.Value;
    }

    protected override async Task<(IReadOnlyList<string> Statements, string? Warning)> ReplaceAsync(SqlRoutine routine, RoutineCode from, RoutineHeader header, string sql)
    {
        if (routine.Kind == RoutineKind.View || await IsMariaDbAsync())
            return ([.. from.Before, header.Rewrite(sql, "CREATE OR REPLACE", Quote(routine.Name))], null);
        return ([.. from.Before, DropSql(routine), header.Rewrite(sql, "CREATE", Quote(routine.Name))], routine.Kind == RoutineKind.Trigger ? null
            : Tr("MySQL няма команда за замяна, затова старата се изтрива и новата се създава веднага след нея. Права, дадени точно за нея, се губят."));
    }

    public override async Task RunRoutineAsync(RoutinePlan plan, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        try
        {
            await using var connection = await OpenRoutineAsync(plan.Schema, token);
            if (plan.Routine is { } routine)
            {
                RequireSame(plan.From, await RoutineCodeAsync(connection, routine, token));
                if (!plan.Drops && plan.Statements.Contains(DropSql(routine)))
                {
                    await RecreateAsync(connection, plan, routine, token);
                    return;
                }
            }
            foreach (var sql in plan.Statements)
                await ExecuteAsync(connection, sql, token);
        }
        catch (MySqlException error)
        {
            throw new InvalidOperationException($"{error.Message} {plan.Unchanged}", error);
        }
    }

    /// <summary>Изтриването в MySQL не може да се отмени. Затова новият код първо се пробва под друго име, а при грешка се връща старият.</summary>
    private async Task RecreateAsync(MySqlConnection connection, RoutinePlan plan, SqlRoutine routine, CancellationToken token)
    {
        foreach (var sql in plan.From!.Before)
            await ExecuteAsync(connection, sql, token);
        var locked = false;
        if (routine.Kind == RoutineKind.Trigger)
        {
            try
            {
                // Докато трае смяната, никой не записва в таблицата без тригера.
                await ExecuteAsync(connection, $"LOCK TABLES {Quote(routine.Table)} WRITE", token);
                locked = true;
            }
            catch (MySqlException error) when (error.ErrorCode is MySqlErrorCode.DatabaseAccessDenied or MySqlErrorCode.TableAccessDenied or MySqlErrorCode.AccessDenied)
            {
            }
        }
        var create = plan.Statements[^1];
        if (routine.Kind != RoutineKind.Trigger || locked)
        {
            var trial = Quote($"handy_check_{Guid.NewGuid():N}");
            await ExecuteAsync(connection, RoutineHeader.Parse(create, Dialect)!.Rewrite(create, "CREATE", trial), token);
            await ExecuteAsync(connection, $"DROP {Command(routine.Kind)} {trial}", token);
        }
        // Оттук нататък прекъсване би оставило базата без кода.
        await ExecuteAsync(connection, DropSql(routine), lifetime.Token);
        try
        {
            await ExecuteAsync(connection, create, lifetime.Token);
        }
        catch (MySqlException error)
        {
            try
            {
                await ExecuteAsync(connection, plan.From.Sql, lifetime.Token);
            }
            catch (MySqlException second)
            {
                throw new InvalidOperationException(Tr($"{error.Message} Старият код също не можа да се върне: {second.Message} Той е в историята на заявките (Ctrl+H в SQL таб)."), second);
            }
            throw;
        }
    }

    private static string Command(RoutineKind kind) => kind.ToString().ToUpperInvariant();

    public override async Task<RoutineCallInfo> CallInfoAsync(SqlRoutine routine)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(lifetime.Token);
        // Място 0 е резултатът на функцията.
        var rows = await ReadAsync(connection, """
            SELECT PARAMETER_NAME, DTD_IDENTIFIER, PARAMETER_MODE, DATA_TYPE FROM information_schema.PARAMETERS
            WHERE SPECIFIC_SCHEMA = @schema AND SPECIFIC_NAME = @name AND ROUTINE_TYPE = @type AND ORDINAL_POSITION > 0 ORDER BY ORDINAL_POSITION
            """, lifetime.Token, ("@schema", routine.Schema), ("@name", routine.Name), ("@type", Command(routine.Kind)));
        return new RoutineCallInfo(rows.Select(row => new RoutineParameter(row[0]!, row[1]!, row[2] switch { "OUT" => ArgumentWay.Out, "INOUT" => ArgumentWay.InOut, _ => ArgumentWay.In },
            row[3]!.ToLowerInvariant() switch
            {
                "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "decimal" or "float" or "double" or "year" or "bit" => ArgumentKind.Number,
                "char" or "varchar" or "tinytext" or "text" or "mediumtext" or "longtext" or "enum" or "set" => ArgumentKind.Text,
                _ => ArgumentKind.Other
            })).ToArray());
    }

    public override IReadOnlyList<string> CallStatements(SqlRoutine routine, RoutineCallInfo info, IReadOnlyList<RoutineArgument> arguments)
    {
        var path = $"{Quote(routine.Schema)}.{Quote(routine.Name)}";
        if (routine.Kind == RoutineKind.Function)
            return [$"SELECT {path}({string.Join(", ", arguments.Select(argument => ValueSql(argument)))}) AS {Quote(routine.Name)}"];
        // Върнатите стойности минават през променливи на сесията.
        var returned = arguments.Index().Where(item => item.Item.Parameter.Way != ArgumentWay.In).ToArray();
        List<string> statements = [.. returned.Where(item => item.Item.Parameter.Way == ArgumentWay.InOut).Select(item => $"SET @p{item.Index + 1} = {ValueSql(item.Item)}"),
            $"CALL {path}({string.Join(", ", arguments.Select((argument, index) => argument.Parameter.Way == ArgumentWay.In ? ValueSql(argument) : $"@p{index + 1}"))})"];
        if (returned.Length > 0)
            statements.Add($"SELECT {string.Join(", ", returned.Select(item => $"@p{item.Index + 1} AS {Quote(item.Item.Parameter.Name)}"))}");
        return statements;
    }

    public override async Task<RoutineResult> CallAsync(SqlRoutine routine, IReadOnlyList<string> statements, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var unchanged = Tr("Незаписаните промени са отменени. Остават само тези в таблици MyISAM и тези, които кодът сам е потвърдил.");
        List<SqlQueryResult> results = [];
        try
        {
            await using var connection = await OpenRoutineAsync(routine.Schema, linked.Token);
            // В показаните стойности „\\“ е обикновен знак. Самата процедура работи със своите настройки.
            await ExecuteAsync(connection, "SET SESSION sql_mode = CONCAT(@@sql_mode, ',NO_BACKSLASH_ESCAPES')", linked.Token);
            await ExecuteAsync(connection, "START TRANSACTION", linked.Token);
            foreach (var sql in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await ReadResultsAsync(command, results, linked.Token);
            }
            await ExecuteAsync(connection, "COMMIT", lifetime.Token);
            return new RoutineResult(results, []);
        }
        catch (Exception error) when (error is MySqlException or OperationCanceledException && linked.IsCancellationRequested)
        {
            throw new OperationCanceledException(Tr("Прекъснато. ") + unchanged, error, linked.Token);
        }
        catch (MySqlException error)
        {
            throw new InvalidOperationException($"{error.Message} {unchanged}", error);
        }
    }
}
