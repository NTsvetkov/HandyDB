using System.Data.Common;
using System.Diagnostics;
using FirebirdSql.Data.FirebirdClient;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using SQLitePCL;

namespace HandyDb;

/// <param name="Number">Нула е потвърждаването на промените. Тогава няма резултати.</param>
/// <param name="Rows">Засегнатите редове според сървъра. Null, когато заявката не е от такива.</param>
/// <param name="Error">Null значи, че е изпълнена. Дали е и записана, казва краят на цялото изпълнение.</param>
internal sealed record SqlStepResult(int Number, double Milliseconds, IReadOnlyList<SqlQueryResult> Results, long? Rows, IReadOnlyList<string> Messages, string? Error = null);

/// <param name="Summary">Какво е останало записано.</param>
/// <param name="Touched">Възможно е да има промяна в базата.</param>
internal sealed record SqlRun(string Summary, bool Failed, bool Cancelled, bool Touched);

internal abstract partial class SqlBrowser
{
    /// <summary>Какво прави сесията за запис при всеки вид база.</summary>
    protected sealed class WriteSession
    {
        public required Func<string, DbCommand> Command { get; init; }
        public required Func<CancellationToken, Task> Begin { get; init; }
        public required Func<Task> Commit { get; init; }
        /// <summary>Връща бележка, ако нещо не е могло да се отмени.</summary>
        public required Func<Task<string?>> Rollback { get; init; }
        public Func<Exception, string> Explain { get; init; } = error => error.Message;
        /// <summary>Броят от самия сървър, когато драйверът не го дава точно.</summary>
        public Func<Task<long>>? Changed { get; init; }
        /// <summary>Няма работа извън транзакция, затова и самостоятелната заявка е в своя.</summary>
        public bool AlwaysInTransaction { get; init; }
        public List<string> Messages { get; } = [];
    }

    /// <summary>Изпълнява прегледаните заявки и записва промените. Грешката и прекъсването са в резултата, а не изключение.</summary>
    public virtual Task<SqlRun> ExecuteAsync(string schema, SqlPlan plan, IProgress<SqlStepResult> progress, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(NoWrites);

    /// <summary>Сървърът е отказал, защото сесията е само за четене.</summary>
    public virtual bool NeedsWrite(Exception error) => false;

    protected async Task<SqlRun> RunPlanAsync(WriteSession session, SqlPlan plan, IProgress<SqlStepResult> progress, CancellationToken token)
    {
        var steps = plan.Steps;
        var (at, kept) = (0, 0);
        // confirming е потвърждаване извън самата заявка: преди самостоятелна или в края.
        var (open, committing, confirming, started) = (false, false, false, false);
        var clock = new Stopwatch();
        List<SqlQueryResult> results = [];

        async Task Commit(int done)
        {
            committing = true;
            await session.Commit();
            committing = confirming = open = false;
            kept = done;
        }

        string[] Said()
        {
            string[] said = [.. session.Messages];
            session.Messages.Clear();
            return said;
        }

        try
        {
            for (; at < steps.Count; at++)
            {
                // Прекъсване между две заявки не бива да припише стария резултат на следващата.
                clock.Restart();
                results = [];
                started = false;
                token.ThrowIfCancellationRequested();
                var step = steps[at];
                if (step.Alone && open)
                {
                    confirming = true;
                    await Commit(at);
                }
                if (!open && (!step.Alone || session.AlwaysInTransaction))
                {
                    await session.Begin(token);
                    open = true;
                }
                started = true;
                long affected;
                await using (var command = session.Command(step.Sql))
                    affected = await ReadResultsAsync(command, results, token);
                long? rows = null;
                if (CountsRows(step.Sql) || Dialect.IsSqlServer && affected >= 0)
                    rows = session.Changed is { } changed ? await changed() : Math.Max(0, affected);
                if (step.Alone && open)
                    await Commit(at + 1);
                else if (step.Alone)
                    kept = at + 1;
                progress.Report(new SqlStepResult(at + 1, clock.Elapsed.TotalMilliseconds, results, rows, Said()));
            }
            token.ThrowIfCancellationRequested();
            if (open)
            {
                confirming = true;
                await Commit(steps.Count);
            }
            return new SqlRun(Tr("Промените са записани."), false, false, true);
        }
        catch (Exception error)
        {
            var cancelled = token.IsCancellationRequested;
            var unsure = committing;
            string? note = null;
            var lost = false;
            if (open)
                try
                {
                    note = await session.Rollback();
                }
                catch (Exception)
                {
                    lost = true;
                }
            // Без транзакция няма какво да се отменя, но при скъсана връзка не се знае докъде е стигнала заявката.
            else if (at < steps.Count && started && !session.AlwaysInTransaction)
                try
                {
                    await using var alive = session.Command("SELECT 1");
                    await alive.LoggedAsync(run => run.ExecuteScalarAsync(CancellationToken.None));
                }
                catch (Exception)
                {
                    lost = true;
                }
            var alone = at < steps.Count && started && steps[at].Alone;
            var number = confirming || at == steps.Count ? 0 : at + 1;
            var text = cancelled && !unsure ? Tr("Прекъснато.") : session.Explain(error);
            progress.Report(new SqlStepResult(number, clock.Elapsed.TotalMilliseconds, number == 0 ? [] : results, null, Said(), text));
            List<string> summary = [];
            var before = plan.Before;
            if (kept > 0)
                summary.Add(kept == 1 ? Tr($"Заявка {before + 1} е записана и остава.") : Tr($"Заявки {before + 1}–{before + kept} са записани и остават."));
            if (lost)
            {
                var (from, to) = (before + kept + 1, before + Math.Min(at + (started ? 1 : 0), steps.Count));
                summary.Add(Tr("Връзката прекъсна и не се знае какво е останало."));
                summary.Add(from == to ? Tr($"Провери в таблиците какво е направила заявка {from}.") : Tr($"Провери в таблиците какво са направили заявки {from}–{to}."));
            }
            else if (kept > 0 && at > kept)
                summary.Add(Tr("Промените след това са отменени."));
            else if (kept == 0)
                summary.Add(at > 0 || note is not null ? Tr("Промените са отменени.") : Tr("Нищо не е записано."));
            // Процедура в MySQL може сама да потвърди, без това да се разбере отвън.
            if (note is not null)
                summary.Add(note);
            if (alone && !lost && !session.AlwaysInTransaction && (steps[at].MayStay || cancelled))
                summary.Add(Tr($"Провери и какво е направила заявка {before + at + 1}, защото тя не се отменя."));
            return new SqlRun(string.Join(" ", summary), true, cancelled, kept > 0 || unsure || lost || note is not null || alone);
        }
    }

    // Другите заявки връщат нула или броя от предишната.
    private bool CountsRows(string sql)
    {
        var tokens = SqlText.Tokenize(sql, out _, Dialect).Where(token => token.Kind != SqlTokenKind.Comment).ToArray();
        string Word(int index) => sql.Substring(tokens[index].Start, tokens[index].Length).ToUpperInvariant();
        return Word(0) is "INSERT" or "UPDATE" or "DELETE" or "REPLACE" or "MERGE" or "LOAD" or "COPY" ||
            Word(0) == "WITH" && Enumerable.Range(1, tokens.Length - 1).Any(index => Word(index) is "INSERT" or "UPDATE" or "DELETE" or "MERGE");
    }
}

internal sealed partial class MySqlBrowser
{
    public override bool NeedsWrite(Exception error) => error is MySqlException { Number: 1792 };

    public override async Task<SqlRun> ExecuteAsync(string schema, SqlPlan plan, IProgress<SqlStepResult> progress, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect(new MySqlConnectionStringBuilder(connectionString)
        {
            Database = schema, Pooling = false, AllowLoadLocalInfile = false, AllowUserVariables = true, DefaultCommandTimeout = 0,
            // Брои наистина променените редове, а не само намерените.
            UseAffectedRows = true
        }.ConnectionString);
        await connection.OpenAsync(linked.Token);
        await ExecuteAsync(connection, "SET SESSION lock_wait_timeout = 10, innodb_lock_wait_timeout = 10", linked.Token);
        // Текстът е разделен по този режим. Без „\“ той няма значение и процедурите остават с настройките на сървъра.
        if (plan.HasBackslash)
            await ExecuteAsync(connection, "SET SESSION sql_mode = CONCAT(@@sql_mode, ',NO_BACKSLASH_ESCAPES')", linked.Token);
        var calls = plan.Steps.Any(step => step.Sql.StartsWith("CALL", StringComparison.OrdinalIgnoreCase));
        return await RunPlanAsync(new WriteSession
        {
            Command = sql => new MySqlCommand(sql, connection),
            Begin = token => ExecuteAsync(connection, "START TRANSACTION", token),
            Commit = () => ExecuteAsync(connection, "COMMIT", default),
            Rollback = async () =>
            {
                await ExecuteAsync(connection, "ROLLBACK", default);
                // Така сървърът казва, че е имало запис в MyISAM, Aria и подобни.
                var stayed = (await ReadAsync(connection, "SHOW WARNINGS", default)).Any(row => row[1] == "1196");
                return string.Join(" ", new[]
                {
                    stayed ? Tr("Промените в таблици MyISAM, Aria и други без транзакции обаче са останали.") : "",
                    calls ? Tr("Остава и това, което процедура сама е потвърдила.") : ""
                }.Where(text => text.Length > 0)) is { Length: > 0 } note ? note : null;
            }
        }, plan, progress, linked.Token);
    }
}

internal sealed partial class PostgresBrowser
{
    public override bool NeedsWrite(Exception error) => error is PostgresException { SqlState: PostgresErrorCodes.ReadOnlySqlTransaction };

    public override async Task<SqlRun> ExecuteAsync(string schema, SqlPlan plan, IProgress<SqlStepResult> progress, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenAsync(schema, linked.Token, write: true, transfer: true);
        NpgsqlCommand Command(string sql) => new(Whole(sql), connection) { AllResultTypesAreUnknown = true };
        async Task Run(string sql, CancellationToken token)
        {
            await using var command = Command(sql);
            await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
        }
        var session = new WriteSession
        {
            Command = Command,
            Begin = token => Run("BEGIN", token),
            Commit = () => Run("COMMIT", default),
            Rollback = async () =>
            {
                await Run("ROLLBACK", default);
                return null;
            },
            Explain = error => error is PostgresException known ? Explain(known, "") : error.Message
        };
        connection.Notice += (_, e) => session.Messages.Add(e.Notice.MessageText);
        return await RunPlanAsync(session, plan, progress, linked.Token);
    }

    /// <summary>Драйверът разделя текста по „;“ и в BEGIN ATOMIC … END. В низ такъв код минава цял.</summary>
    private static string Whole(string sql)
    {
        var tokens = SqlText.Tokenize(sql, out _, SqlDialect.Postgres).Where(token => token.Kind is not SqlTokenKind.Comment).ToArray();
        bool Is(int index, string word) => sql.AsSpan(tokens[index].Start, tokens[index].Length).Equals(word, StringComparison.OrdinalIgnoreCase);
        if (!Enumerable.Range(0, Math.Max(0, tokens.Length - 1)).Any(index => Is(index, "BEGIN") && Is(index + 1, "ATOMIC")))
            return sql;
        var tag = $"handy_{Guid.NewGuid():N}";
        return $"DO $do_{tag}$ BEGIN EXECUTE ${tag}${sql}${tag}$; END $do_{tag}$";
    }
}

internal sealed partial class SqlServerBrowser
{
    public override Task<SqlRun> ExecuteAsync(string schema, SqlPlan plan, IProgress<SqlStepResult> progress, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, token) =>
        {
            SqlCommand Command(string sql) => new(sql, connection) { CommandTimeout = 0 };
            async Task Run(string sql, CancellationToken stop)
            {
                await using var command = Command(sql);
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(stop));
            }
            var session = new WriteSession
            {
                Command = Command,
                Begin = stop => Run("BEGIN TRANSACTION", stop),
                Commit = () => Run("COMMIT", default),
                Rollback = async () =>
                {
                    await Run("IF @@TRANCOUNT > 0 ROLLBACK", default);
                    return null;
                },
                Explain = error => error is SqlException known ? Explain(known, true) ?? Refusal(known) + string.Join(" ", known.Errors.Cast<SqlError>().Select(item => item.Message).Distinct()) : error.Message
            };
            connection.InfoMessage += (_, e) => session.Messages.Add(e.Message);
            try
            {
                await Run("SET LOCK_TIMEOUT 10000", token);
                return await RunPlanAsync(session, plan, progress, token);
            }
            finally
            {
                // Настройките, които текстът е сменил, да не стигнат до следващата работа.
                SqlConnection.ClearPool(connection);
            }
        }, cancellationToken, query: true);
    }
}

internal sealed partial class FirebirdBrowser
{
    public override bool NeedsWrite(Exception error) => error.InnerException is FbException { ErrorCode: 335544361 };

    public override Task<SqlRun> ExecuteAsync(string schema, SqlPlan plan, IProgress<SqlStepResult> progress, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, first, token) =>
        {
            if (facts!.Version >= 4)
                await BindWideAsync(connection, first, token);
            await first.CommitAsync(CancellationToken.None);
            FbTransaction? transaction = null;
            async Task End(Func<FbTransaction, Task> end)
            {
                await end(transaction!);
                await transaction!.DisposeAsync();
                transaction = null;
            }
            try
            {
                return await RunPlanAsync(new WriteSession
                {
                    Command = sql => Command(connection, transaction!, sql),
                    Begin = async stop => transaction = await BeginAsync(connection, stop, write: true),
                    Commit = () => End(open => open.CommitAsync(CancellationToken.None)),
                    Rollback = async () =>
                    {
                        await End(open => open.RollbackAsync(CancellationToken.None));
                        return null;
                    },
                    Explain = error => error is FbException known ? Explain(known) : error.Message,
                    AlwaysInTransaction = true
                }, plan, progress, token);
            }
            finally
            {
                if (transaction is not null)
                    await transaction.DisposeAsync();
            }
        }, cancellationToken, 0, "");
    }
}

internal partial class SqliteBrowser
{
    public override bool NeedsWrite(Exception error) => error.InnerException is SqliteException { SqliteErrorCode: raw.SQLITE_READONLY };

    public override Task<SqlRun> ExecuteAsync(string schema, SqlPlan plan, IProgress<SqlStepResult> progress, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, token) =>
        {
            SqliteCommand Command(string sql)
            {
                var command = connection.CreateCommand();
                command.CommandText = sql;
                return command;
            }
            async Task Run(string sql)
            {
                await using var command = Command(sql);
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(CancellationToken.None));
            }
            return await RunPlanAsync(new WriteSession
            {
                Command = Command,
                Begin = _ => Run("BEGIN IMMEDIATE"),
                Commit = () => Run("COMMIT"),
                Rollback = async () =>
                {
                    // При някои грешки SQLite вече е отменил всичко сам.
                    if (raw.sqlite3_get_autocommit(connection.Handle) == 0)
                        await Run("ROLLBACK");
                    return null;
                },
                Explain = error => error is SqliteException known ? Explain(known) : error.Message,
                Changed = async () =>
                {
                    await using var command = Command("SELECT changes()");
                    return (long)(await command.LoggedAsync(run => run.ExecuteScalarAsync(CancellationToken.None)))!;
                }
            }, plan, progress, token);
        }, cancellationToken, write: true);
    }
}
