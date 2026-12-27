using Microsoft.Data.Sqlite;

namespace HandyDb;

// SQLite има само изгледи и тригери.
internal partial class SqliteBrowser
{
    public override IReadOnlyList<RoutineKind> RoutineKinds => [RoutineKind.View, RoutineKind.Trigger];

    public override async Task<IReadOnlyList<SqlRoutine>> RoutinesAsync(string? schema = null) => await ReadAsync(
        "SELECT type, name, tbl_name FROM sqlite_schema WHERE type IN ('view', 'trigger') ORDER BY type DESC, name COLLATE NOCASE",
        reader => reader.GetString(0) == "view" ? new SqlRoutine(this, Main, RoutineKind.View, reader.GetString(1))
            : new SqlRoutine(this, Main, RoutineKind.Trigger, reader.GetString(1), reader.GetString(2)));

    protected override Task<(IReadOnlyList<string> Statements, string? Warning)> ReplaceAsync(SqlRoutine routine, RoutineCode from, RoutineHeader header, string sql) =>
        Task.FromResult<(IReadOnlyList<string>, string?)>(([DropSql(routine), sql, .. from.After], null));

    public override Task RunRoutineAsync(RoutinePlan plan, CancellationToken cancellationToken) => ExecuteAsync(async (connection, token) =>
    {
        if (plan.Routine is not null)
            RequireSame(plan.From, await RoutineCodeAsync(connection, plan.Routine, token));
        return plan.Statements;
    }, plan.Unchanged, cancellationToken, plan.Drops || plan.Kind != RoutineKind.View ? null : async (connection, token) =>
        // SQLite приема и изглед към липсваща таблица. Грешката би излязла чак при отварянето му.
        await ReadAsync(connection, $"SELECT * FROM {Quote(plan.Name)} LIMIT 0", _ => 0, token));

    public override Task<RoutineCode> RoutineCodeAsync(SqlRoutine routine) => UseAsync((connection, token) => RoutineCodeAsync(connection, routine, token));

    private static async Task<RoutineCode> RoutineCodeAsync(SqliteConnection connection, SqlRoutine routine, CancellationToken token)
    {
        if (await ReadAsync(connection, "SELECT sql FROM sqlite_schema WHERE type = @type AND name = @name COLLATE NOCASE", reader => reader.GetString(0), token,
            ("@type", routine.Kind == RoutineKind.View ? "view" : "trigger"), ("@name", routine.Name)) is not [var sql])
            throw Gone(routine);
        // Заедно с изгледа SQLite изтрива и тригерите му.
        return new RoutineCode(sql)
        {
            After = routine.Kind != RoutineKind.View ? [] : await ReadAsync(connection, "SELECT sql FROM sqlite_schema WHERE type = 'trigger' AND tbl_name = @name COLLATE NOCASE ORDER BY rowid",
                reader => reader.GetString(0), token, ("@name", routine.Name))
        };
    }
}
