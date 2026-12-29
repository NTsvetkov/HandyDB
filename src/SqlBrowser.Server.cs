using Microsoft.Data.SqlClient;
using MySqlConnector;

namespace HandyDb;

/// <param name="Global">С какво започва нова връзка. Null, когато променливата е само за сесията.</param>
/// <param name="Session">Стойността за връзката на програмата. Null, когато променливата е само за целия сървър.</param>
internal sealed record ServerVariable(string Name, string? Global, string? Session, string About = "");

/// <param name="Seconds">От колко време е в това състояние.</param>
internal sealed record ServerProcess(long Id, string User, string Host, string Program, string Database, string State, long? Seconds, string Sql);

internal abstract partial class SqlBrowser
{
    /// <summary>Има списък с променливи и с връзки към сървъра.</summary>
    public virtual bool HasProcesses => false;
    /// <summary>Сървърът казва коя програма е отворила връзката.</summary>
    public virtual bool ProcessesHaveProgram => true;
    /// <summary>Сървърът описва променливите си.</summary>
    public virtual bool VariablesHaveAbout => true;
    public virtual Task<List<ServerVariable>> VariablesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    /// <summary>Без право за чуждите сървърът дава само връзките на същия потребител или скрива заявките им.</summary>
    public virtual Task<List<ServerProcess>> ProcessesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

internal sealed partial class MySqlBrowser
{
    public override bool HasProcesses => true;
    public override bool ProcessesHaveProgram => false;
    public override bool VariablesHaveAbout => false;

    public override async Task<List<ServerVariable>> VariablesAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        async Task<Dictionary<string, string>> Read(string sql)
        {
            Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in await ReadInfoAsync(connection, sql, "", null, reader => (reader.GetString(0), InfoText(reader, 1) ?? ""), linked.Token))
                values[name] = value;
            return values;
        }
        var global = await Read("SHOW GLOBAL VARIABLES");
        var session = await Read("SHOW SESSION VARIABLES");
        return global.Keys.Union(session.Keys, StringComparer.OrdinalIgnoreCase)
            .Select(name => new ServerVariable(name, global.GetValueOrDefault(name), session.GetValueOrDefault(name))).ToList();
    }

    public override async Task<List<ServerProcess>> ProcessesAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = Connect();
        await connection.OpenAsync(linked.Token);
        // Първите осем колони са еднакви в MySQL и MariaDB.
        return await ReadInfoAsync(connection, "SHOW FULL PROCESSLIST", "", null, reader => new ServerProcess(InfoNumber(reader, 0) ?? 0, InfoText(reader, 1) ?? "",
            InfoText(reader, 2) ?? "", "", InfoText(reader, 3) ?? "",
            string.Join(" · ", new[] { InfoText(reader, 4), InfoText(reader, 6) }.Where(text => !string.IsNullOrWhiteSpace(text))),
            InfoNumber(reader, 5), InfoText(reader, 7) ?? ""), linked.Token);
    }
}

internal sealed partial class PostgresBrowser
{
    public override bool HasProcesses => true;

    public override async Task<List<ServerVariable>> VariablesAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        return await ReadAsync("SELECT name, reset_val, setting, concat_ws(' · ', unit, short_desc) FROM pg_settings",
            reader => new ServerVariable(reader.GetString(0), InfoText(reader, 1), InfoText(reader, 2), InfoText(reader, 3) ?? ""), linked.Token);
    }

    public override async Task<List<ServerProcess>> ProcessesAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        // Служебните процеси на сървъра нямат база. Порт -1 е връзка през локален сокет, а без право за чуждите връзки и той е скрит.
        return await ReadAsync("""
            SELECT pid, usename::text, CASE WHEN client_port = -1 THEN 'local' ELSE host(client_addr) END, application_name, datname::text, concat_ws(' · ', state, wait_event),
                floor(extract(epoch FROM clock_timestamp() - CASE WHEN state = 'active' THEN query_start ELSE state_change END))::bigint, query
            FROM pg_stat_activity WHERE datname IS NOT NULL
            """, reader => new ServerProcess(InfoNumber(reader, 0) ?? 0, InfoText(reader, 1) ?? "", InfoText(reader, 2) ?? "", InfoText(reader, 3) ?? "",
                InfoText(reader, 4) ?? "", InfoText(reader, 5) ?? "", InfoNumber(reader, 6) is { } seconds ? Math.Max(0, seconds) : null, InfoText(reader, 7) ?? ""), linked.Token);
    }
}

internal sealed partial class SqlServerBrowser
{
    public override bool HasProcesses => true;

    public override async Task<List<ServerVariable>> VariablesAsync(CancellationToken cancellationToken)
    {
        var session = await ReadAsync("""
            SELECT v.name, v.value FROM sys.dm_exec_sessions s CROSS APPLY (VALUES
                (N'LANGUAGE', CONVERT(nvarchar(200), s.language)), (N'DATEFORMAT', CONVERT(nvarchar(200), s.date_format)), (N'DATEFIRST', CONVERT(nvarchar(200), s.date_first)),
                (N'QUOTED_IDENTIFIER', CONVERT(nvarchar(200), s.quoted_identifier)), (N'ARITHABORT', CONVERT(nvarchar(200), s.arithabort)),
                (N'ANSI_NULL_DFLT_ON', CONVERT(nvarchar(200), s.ansi_null_dflt_on)), (N'ANSI_WARNINGS', CONVERT(nvarchar(200), s.ansi_warnings)),
                (N'ANSI_PADDING', CONVERT(nvarchar(200), s.ansi_padding)), (N'ANSI_NULLS', CONVERT(nvarchar(200), s.ansi_nulls)),
                (N'CONCAT_NULL_YIELDS_NULL', CONVERT(nvarchar(200), s.concat_null_yields_null)), (N'TEXTSIZE', CONVERT(nvarchar(200), s.text_size)),
                (N'LOCK_TIMEOUT', CONVERT(nvarchar(200), s.lock_timeout)), (N'DEADLOCK_PRIORITY', CONVERT(nvarchar(200), s.deadlock_priority)),
                (N'TRANSACTION ISOLATION LEVEL', CASE s.transaction_isolation_level WHEN 1 THEN N'READ UNCOMMITTED' WHEN 2 THEN N'READ COMMITTED'
                    WHEN 3 THEN N'REPEATABLE READ' WHEN 4 THEN N'SERIALIZABLE' WHEN 5 THEN N'SNAPSHOT' END)) v(name, value)
            WHERE s.session_id = @@SPID
            """, reader => new ServerVariable(reader.GetString(0), null, InfoText(reader, 1) ?? ""), cancellationToken);
        try
        {
            return [.. await ReadAsync("SELECT name, CONVERT(nvarchar(200), value_in_use), CONVERT(nvarchar(400), description) FROM sys.configurations",
                reader => new ServerVariable(reader.GetString(0), InfoText(reader, 1) ?? "", null, InfoText(reader, 2) ?? ""), cancellationToken), .. session];
        }
        catch (SqlException error) when (IsDenied(error))
        {
            // От SQL Server 2022 настройките на сървъра искат право, а тези на собствената сесия не.
            return session;
        }
    }

    // Съобщението за липсващо право може да не е първото.
    private static bool IsDenied(SqlException error) => error.Errors.Cast<SqlError>().Any(item => item.Number is 229 or 262 or 297 or 300 or 371);

    public override async Task<List<ServerProcess>> ProcessesAsync(CancellationToken cancellationToken)
    {
        Task<List<ServerProcess>> Read(string sql, string from) => ReadAsync($"""
            SELECT s.session_id, s.login_name, s.host_name, s.program_name, DB_NAME(s.database_id), s.status,
                DATEDIFF_BIG(second, CASE WHEN s.status = 'running' THEN s.last_request_start_time ELSE COALESCE(s.last_request_end_time, s.login_time) END, SYSDATETIME()), {sql}
            FROM sys.dm_exec_sessions s {from} WHERE s.is_user_process = 1
            """, reader => new ServerProcess(InfoNumber(reader, 0) ?? 0, InfoText(reader, 1) ?? "", InfoText(reader, 2) ?? "", InfoText(reader, 3) ?? "",
                InfoText(reader, 4) ?? "", InfoText(reader, 5) ?? "", InfoNumber(reader, 6) is { } seconds ? Math.Max(0, seconds) : null, InfoText(reader, 7) ?? ""), cancellationToken);
        try
        {
            return await Read("t.text", """
                OUTER APPLY (SELECT TOP (1) c.most_recent_sql_handle FROM sys.dm_exec_connections c WHERE c.session_id = s.session_id AND c.parent_connection_id IS NULL) c
                OUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) t
                """);
        }
        catch (SqlException error) when (IsDenied(error))
        {
            // Без VIEW SERVER STATE се виждат само собствените сесии и без заявките.
            return await Read("NULL", "");
        }
    }
}
