using Microsoft.Data.SqlClient;

namespace HandyDb;

// Изгледи, тригери, процедури и функции в SQL Server.
internal sealed partial class SqlServerBrowser
{
    // Процедурите и функциите от .NET библиотеки нямат код в базата и не се показват.
    private const string Routines = """
        (SELECT o.object_id, CASE o.type WHEN 'V' THEN 0 WHEN 'TR' THEN 1 WHEN 'P' THEN 2 ELSE 3 END AS kind, s.name AS [schema], o.name, COALESCE(p.name, '') AS on_table
        FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id LEFT JOIN sys.objects p ON p.object_id = o.parent_object_id
        WHERE o.type IN ('V', 'TR', 'P', 'FN', 'IF', 'TF') AND o.is_ms_shipped = 0) r
        """;

    public override async Task<IReadOnlyList<SqlRoutine>> RoutinesAsync(string? schema = null) => await ReadAsync(
        $"SELECT r.[schema], r.kind, r.name, r.on_table FROM {Routines} WHERE @schema = '' OR r.[schema] = @schema ORDER BY r.[schema], r.kind, r.name",
        reader => new SqlRoutine(this, reader.GetString(0), (RoutineKind)reader.GetInt32(1), reader.GetString(2), reader.GetString(3)), parameters: ("@schema", schema ?? ""));

    protected override string DropSql(SqlRoutine routine) => $"DROP {routine.Kind.ToString().ToUpperInvariant()} {Quote(routine.Schema)}.{Quote(routine.Name)}";

    // ALTER запазва правата, за разлика от изтриване и ново създаване.
    protected override Task<(IReadOnlyList<string> Statements, string? Warning)> ReplaceAsync(SqlRoutine routine, RoutineCode from, RoutineHeader header, string sql) =>
        Task.FromResult<(IReadOnlyList<string>, string?)>(([.. from.Before, header.Rewrite(sql, "ALTER", $"{Quote(routine.Schema)}.{Quote(routine.Name)}"), .. from.After], null));

    public override async Task RunRoutineAsync(RoutinePlan plan, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (plan.Routine is not null)
            RequireSame(plan.From, await RoutineCodeAsync(plan.Routine));
        await ExecuteAsync(plan.Statements, null, plan.Unchanged, cancellationToken);
    }

    public override async Task<RoutineCode> RoutineCodeAsync(SqlRoutine routine)
    {
        if (await ReadAsync($"""
            SELECT m.definition, ISNULL(m.uses_ansi_nulls, 1), ISNULL(m.uses_quoted_identifier, 1), ISNULL(t.is_disabled, 0),
                CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = r.object_id AND i.index_id > 0) THEN 1 ELSE 0 END AS bit)
            FROM {Routines} LEFT JOIN sys.sql_modules m ON m.object_id = r.object_id LEFT JOIN sys.triggers t ON t.object_id = r.object_id
            WHERE r.[schema] = @schema AND r.kind = @kind AND r.name = @name
            """, reader => (Sql: reader.IsDBNull(0) ? null : reader.GetString(0), Ansi: reader.GetBoolean(1), Quoted: reader.GetBoolean(2), Disabled: reader.GetBoolean(3), Indexed: reader.GetBoolean(4)),
            parameters: [("@schema", routine.Schema), ("@kind", (int)routine.Kind), ("@name", routine.Name)]) is not [var found])
            throw Gone(routine);
        if (found.Sql is null)
            return new RoutineCode("", Tr("Кодът е шифрован или потребителят няма право да го вижда."));
        var path = $"{Quote(routine.Schema)}.{Quote(routine.Name)}";
        // След sp_rename в текста остава старото име.
        if (RoutineHeader.Parse(found.Sql, Dialect) is not { } header)
            return new RoutineCode(found.Sql, Tr("Началото на кода не беше разчетено, затова не може да се промени оттук."));
        var sql = header.Name.Equals(routine.Name, StringComparison.OrdinalIgnoreCase) && header.Schema?.Equals(routine.Schema, StringComparison.OrdinalIgnoreCase) == true && !header.Replaces
            ? found.Sql : header.Rewrite(found.Sql, "CREATE", path);
        return new RoutineCode(sql)
        {
            Before = found is { Ansi: true, Quoted: true } ? [] : [$"SET ANSI_NULLS {(found.Ansi ? "ON" : "OFF")}", $"SET QUOTED_IDENTIFIER {(found.Quoted ? "ON" : "OFF")}"],
            After = found.Disabled ? [$"DISABLE TRIGGER {path} ON {Quote(routine.Schema)}.{Quote(routine.Table)}"] : [],
            Warning = routine.Kind == RoutineKind.View && found.Indexed ? Tr("Този изглед има индекси. SQL Server ги изтрива при всяка промяна и трябва да се създадат наново.") : null
        };
    }

    public override async Task<RoutineCallInfo> CallInfoAsync(SqlRoutine routine)
    {
        (string, object)[] target = [("@schema", routine.Schema), ("@name", routine.Name)];
        const string one = "sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id AND s.name = @schema AND o.name = @name";
        if (await ReadAsync($"SELECT o.type FROM {one}", reader => reader.GetString(0).Trim(), parameters: target) is not [var type])
            throw Gone(routine);
        // Без име е резултатът на функцията. Сървърът не казва кои параметри имат стойност по подразбиране.
        var parameters = await ReadAsync($"""
            SELECT p.name, t.name, t.is_user_defined, p.max_length, p.precision, p.scale, p.is_output, t.is_table_type, SCHEMA_NAME(t.schema_id), COALESCE(b.name, t.name)
            FROM {one} JOIN sys.parameters p ON p.object_id = o.object_id AND p.parameter_id > 0 JOIN sys.types t ON t.user_type_id = p.user_type_id
            LEFT JOIN sys.types b ON b.user_type_id = t.system_type_id ORDER BY p.parameter_id
            """, reader =>
            {
                var native = reader.GetString(9);
                return (Table: reader.GetBoolean(7), Parameter: new RoutineParameter(reader.GetString(0), reader.GetBoolean(2) ? $"{Quote(reader.GetString(8))}.{Quote(reader.GetString(1))}"
                    : TypeText(reader.GetString(1), reader.GetInt16(3), reader.GetByte(4), reader.GetByte(5)), reader.GetBoolean(6) ? ArgumentWay.InOut : ArgumentWay.In,
                    IsNumeric(native) ? ArgumentKind.Number : IsBinary(native) ? ArgumentKind.Binary : native is "nvarchar" or "varchar" or "nchar" or "char" or "text" or "ntext" ? ArgumentKind.Text : ArgumentKind.Other, true));
            }, parameters: target);
        return new RoutineCallInfo(parameters.Select(item => item.Parameter).ToArray(), type is "IF" or "TF",
            parameters.FirstOrDefault(item => item.Table).Parameter is { } table ? Tr($"Параметърът {table.Name} е цяла таблица и не може да се попълни оттук.") : null);
    }

    public override IReadOnlyList<string> CallStatements(SqlRoutine routine, RoutineCallInfo info, IReadOnlyList<RoutineArgument> arguments)
    {
        var path = $"{Quote(routine.Schema)}.{Quote(routine.Name)}";
        if (routine.Kind == RoutineKind.Function)
        {
            var values = string.Join(", ", arguments.Select(argument => argument.Omitted ? "DEFAULT" : ValueSql(argument, "N")));
            return [info.Rows ? $"SELECT * FROM {path}({values})" : $"SELECT {path}({values}) AS {Quote(routine.Name)}"];
        }
        // Върнатите стойности минават през променливи, които живеят само в една и съща заявка.
        var given = arguments.Where(argument => !argument.Omitted).ToArray();
        var returned = given.Where(argument => argument.Parameter.Way != ArgumentWay.In).ToArray();
        string Variable(RoutineArgument argument) => $"@out{Array.IndexOf(returned, argument) + 1}";
        return [$"DECLARE @result int{string.Concat(returned.Select(argument => $", {Variable(argument)} {argument.Parameter.Type} = {ValueSql(argument, "N")}"))};\nEXEC @result = {path}" +
            string.Join(",", given.Select(argument => $" {argument.Parameter.Name} = {(returned.Contains(argument) ? Variable(argument) + " OUTPUT" : ValueSql(argument, "N"))}")) +
            $";\nSELECT {string.Concat(returned.Select(argument => $"{Variable(argument)} AS {Quote(argument.Parameter.Name)}, "))}@result AS [RETURN];"];
    }

    public override Task<RoutineResult> CallAsync(SqlRoutine routine, IReadOnlyList<string> statements, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, token) =>
        {
            List<SqlQueryResult> results = [];
            List<string> messages = [];
            connection.InfoMessage += (_, e) => messages.Add(e.Message);
            foreach (var sql in statements)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = 0;
                await ReadResultsAsync(command, results, token);
            }
            return new RoutineResult(results, messages);
        }, cancellationToken, unchanged: Tr("Това, което кодът е записал преди грешката, може да е останало."));
    }
}
