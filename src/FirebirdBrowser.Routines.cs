using FirebirdSql.Data.FirebirdClient;

namespace HandyDb;

// Изгледи, тригери, процедури и функции във Firebird. Пакетите не се показват.
internal sealed partial class FirebirdBrowser
{
    public override Task<IReadOnlyList<SqlRoutine>> RoutinesAsync(string? schema = null) => UseAsync<IReadOnlyList<SqlRoutine>>(async (connection, transaction, token) =>
    {
        const string user = "COALESCE(RDB$SYSTEM_FLAG, 0) = 0";
        var modern = facts!.Version >= 3;
        List<SqlRoutine> found = [];
        async Task Add(RoutineKind kind, string sql) => found.AddRange(await ReadAsync(connection, transaction, sql,
            reader => new SqlRoutine(this, database, kind, Word(reader, 0), reader.IsDBNull(1) ? "" : Word(reader, 1)), token));
        await Add(RoutineKind.View, $"SELECT RDB$RELATION_NAME, NULL FROM RDB$RELATIONS WHERE {user} AND RDB$VIEW_BLR IS NOT NULL ORDER BY 1");
        await Add(RoutineKind.Trigger, $"SELECT RDB$TRIGGER_NAME, RDB$RELATION_NAME FROM RDB$TRIGGERS WHERE {user} ORDER BY 1");
        await Add(RoutineKind.Procedure, $"SELECT RDB$PROCEDURE_NAME, NULL FROM RDB$PROCEDURES WHERE {user} {(modern ? "AND RDB$PACKAGE_NAME IS NULL" : "")} ORDER BY 1");
        if (modern)
            await Add(RoutineKind.Function, $"SELECT RDB$FUNCTION_NAME, NULL FROM RDB$FUNCTIONS WHERE {user} AND RDB$PACKAGE_NAME IS NULL AND COALESCE(RDB$LEGACY_FLAG, 0) = 0 ORDER BY 1");
        return found;
    });

    protected override Task<(IReadOnlyList<string> Statements, string? Warning)> ReplaceAsync(SqlRoutine routine, RoutineCode from, RoutineHeader header, string sql) =>
        Task.FromResult<(IReadOnlyList<string>, string?)>(([header.Rewrite(sql, "CREATE OR ALTER", Quote(routine.Name))], null));

    public override Task RunRoutineAsync(RoutinePlan plan, CancellationToken cancellationToken)
    {
        // Драйверът приема @име извън кавички за параметър и би развалил кода.
        if (!plan.Drops && plan.Statements.Any(sql => SqlText.Tokenize(sql, out _, Dialect).Any(item => item.Kind is not (SqlTokenKind.Quoted or SqlTokenKind.Name) && sql.AsSpan(item.Start, item.Length).Contains('@'))))
            throw new InvalidOperationException(Tr("Драйверът за Firebird не приема знака @ в кода и в коментарите. Махни го. Нищо не е изпълнено."));
        return ExecuteAsync(plan.Statements, plan.Routine is null ? null : async (connection, transaction, token) =>
            RequireSame(plan.From, await RoutineCodeAsync(connection, transaction, plan.Routine, token)), plan.Unchanged, cancellationToken);
    }

    public override Task<RoutineCode> RoutineCodeAsync(SqlRoutine routine) => UseAsync((connection, transaction, token) => RoutineCodeAsync(connection, transaction, routine, token));

    private async Task<RoutineCode> RoutineCodeAsync(FbConnection connection, FbTransaction transaction, SqlRoutine routine, CancellationToken token)
    {
        Task<List<T>> Read<T>(string sql, Func<System.Data.Common.DbDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token);
        var name = Literal(routine.Name);
        var security = facts!.Version >= 4 ? "RDB$SQL_SECURITY" : "NULL";
        static string Security(System.Data.Common.DbDataReader reader, int index) => reader.IsDBNull(index) ? "" : reader.GetBoolean(index) ? " SQL SECURITY DEFINER" : " SQL SECURITY INVOKER";
        var hidden = Tr("Кодът е скрит от създателя си и го няма в базата.");
        if (routine.Kind == RoutineKind.View)
        {
            if (await Read($"SELECT {Raw("RDB$VIEW_SOURCE")} FROM RDB$RELATIONS WHERE RDB$RELATION_NAME = {name} AND RDB$VIEW_BLR IS NOT NULL", reader => Text(reader, 0, true)) is not [var source])
                throw Gone(routine);
            var columns = await Read($"SELECT RDB$FIELD_NAME FROM RDB$RELATION_FIELDS WHERE RDB$RELATION_NAME = {name} ORDER BY RDB$FIELD_POSITION", reader => Quote(Word(reader, 0)));
            return source.Length == 0 ? new RoutineCode("", hidden) : new RoutineCode($"CREATE OR ALTER VIEW {Quote(routine.Name)} (\n  {string.Join(",\n  ", columns)}\n)\nAS\n{source.Trim()}");
        }
        if (routine.Kind == RoutineKind.Trigger)
        {
            if (await Read($"SELECT RDB$RELATION_NAME, RDB$TRIGGER_TYPE, COALESCE(RDB$TRIGGER_SEQUENCE, 0), COALESCE(RDB$TRIGGER_INACTIVE, 0), {Raw("RDB$TRIGGER_SOURCE")}, {security} FROM RDB$TRIGGERS WHERE RDB$TRIGGER_NAME = {name}",
                reader => (Table: reader.IsDBNull(0) ? "" : Word(reader, 0), Type: reader.GetInt64(1), Place: reader.GetInt32(2), Inactive: reader.GetInt32(3) == 1, Source: Text(reader, 4, true), Security: Security(reader, 5))) is not [var trigger])
                throw Gone(routine);
            if (trigger.Source.Length == 0)
                return new RoutineCode("", hidden);
            if (trigger.Type >= 8197)
                return new RoutineCode(trigger.Source.Trim(), Tr("Тригерът следи промените на структурата. Тук се вижда само тялото му."));
            return new RoutineCode($"CREATE OR ALTER TRIGGER {Quote(routine.Name)}{(trigger.Table.Length > 0 ? $" FOR {Quote(trigger.Table)}" : "")}\n" +
                $"{(trigger.Inactive ? "INACTIVE" : "ACTIVE")} {When(trigger.Type)} POSITION {trigger.Place}{trigger.Security}\n{trigger.Source.Trim()}");
        }
        var dump = await DumpAsync(connection, transaction, null, token, only: routine);
        return dump.Steps.Count > 0 ? new RoutineCode(dump.Steps[0].Sql) : dump.Notes.Count > 0 ? new RoutineCode("", dump.Notes[0].Contains(Tr("е извън базата")) ? Tr("Кодът е във външна библиотека до сървъра.") : hidden)
            : throw Gone(routine);
    }

    public override Task<RoutineCallInfo> CallInfoAsync(SqlRoutine routine) => UseAsync(async (connection, transaction, token) =>
    {
        var known = facts!;
        Task<List<T>> Read<T>(string sql, Func<System.Data.Common.DbDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token);
        var (name, function) = (Literal(routine.Name), routine.Kind == RoutineKind.Function);
        // Процедура със SUSPEND се чете като таблица. Другите връщат най-много един ред.
        var kinds = await Read(function ? $"SELECT 0 FROM RDB$FUNCTIONS WHERE RDB$FUNCTION_NAME = {name} AND RDB$PACKAGE_NAME IS NULL"
            : $"SELECT COALESCE(RDB$PROCEDURE_TYPE, 0) FROM RDB$PROCEDURES WHERE RDB$PROCEDURE_NAME = {name}{(known.Version >= 3 ? " AND RDB$PACKAGE_NAME IS NULL" : "")}", reader => reader.GetInt32(0));
        if (kinds is not [var type])
            throw Gone(routine);
        var parameters = await Read($"""
            SELECT {(function ? "p.RDB$ARGUMENT_NAME" : "p.RDB$PARAMETER_NAME")}, {Raw("COALESCE(p.RDB$DEFAULT_SOURCE, f.RDB$DEFAULT_SOURCE)")}, {Fields}
            FROM {(function ? "RDB$FUNCTION_ARGUMENTS" : "RDB$PROCEDURE_PARAMETERS")} p JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = p.RDB$FIELD_SOURCE
            LEFT JOIN RDB$CHARACTER_SETS c ON c.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
            WHERE {(function ? $"p.RDB$FUNCTION_NAME = {name} AND p.RDB$ARGUMENT_NAME IS NOT NULL" : $"p.RDB$PROCEDURE_NAME = {name} AND p.RDB$PARAMETER_TYPE = 0")}{(known.Version >= 3 ? " AND p.RDB$PACKAGE_NAME IS NULL" : "")}
            ORDER BY {(function ? "p.RDB$ARGUMENT_POSITION" : "p.RDB$PARAMETER_NUMBER")}
            """, reader =>
            {
                var (text, standard) = (TypeText(reader, 2, known.Default), Text(reader, 1, true).Trim());
                return new RoutineParameter(Word(reader, 0), text, ArgumentWay.In, IsNumeric(text) ? ArgumentKind.Number
                    : text.StartsWith("CHAR", StringComparison.Ordinal) || text.StartsWith("VARCHAR", StringComparison.Ordinal) || text.StartsWith("BLOB SUB_TYPE TEXT", StringComparison.Ordinal) ? ArgumentKind.Text : ArgumentKind.Other,
                    standard.Length > 0, standard.Length > 0 ? standard : null);
            });
        return new RoutineCallInfo(parameters, type == 1);
    });

    public override IReadOnlyList<string> CallStatements(SqlRoutine routine, RoutineCallInfo info, IReadOnlyList<RoutineArgument> arguments)
    {
        var values = string.Join(", ", WithoutTail(arguments).Select(argument => ValueSql(argument)));
        var given = values.Length > 0 ? $"({values})" : "";
        return [routine.Kind == RoutineKind.Function ? $"SELECT {Quote(routine.Name)}({values}) FROM RDB$DATABASE" : (info.Rows ? "SELECT * FROM " : "EXECUTE PROCEDURE ") + Quote(routine.Name) + given];
    }

    public override Task<RoutineResult> CallAsync(SqlRoutine routine, IReadOnlyList<string> statements, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, transaction, token) =>
        {
            if (facts!.Version >= 4)
                await BindWideAsync(connection, transaction, token);
            List<SqlQueryResult> results = [];
            foreach (var sql in statements)
            {
                await using var command = Command(connection, transaction, sql);
                await ReadResultsAsync(command, results, token);
            }
            await transaction.CommitAsync(CancellationToken.None);
            return new RoutineResult(results, []);
        }, cancellationToken, 0, Tr("Промените са отменени."));
    }
}
