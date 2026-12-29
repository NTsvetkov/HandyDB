using System.ComponentModel;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Threading;

namespace HandyDb;

/// <summary>Една заявка, изпратена към сървъра. Повторенията на същата команда, например при копиране на редове, са в един запис.</summary>
internal sealed partial class LoggedQuery(string connection, string database, string sql, bool service, bool secret) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public DateTime Time { get; } = DateTime.Now;
    /// <summary>Връзката и базата, както се виждат в дървото.</summary>
    public string Place { get; } = database.Length == 0 || connection.EndsWith("/ " + database, StringComparison.Ordinal) ? connection
        : connection.Length == 0 ? database : $"{connection} / {database}";
    public string Sql { get; } = sql;
    /// <summary>Началото на заявката на един ред.</summary>
    public string Line { get; } = Spaces().Replace(sql.Length > 400 ? sql[..400] : sql, " ").Trim();
    /// <summary>В заявката може да има парола и текстовете ѝ са скрити.</summary>
    public bool Secret { get; } = secret;
    /// <summary>Програмата я е пуснала сама, за да прочете каталога или да настрои сесията.</summary>
    public bool Service { get; } = service;

    private int count, running;
    private double milliseconds;
    private string? error;

    public bool Failed => error is not null;
    public string? Error => error;
    public string Took => (count > 1 ? $"×{count:N0} · " : "") + (running > 0 ? Tr("изпълнява се…") : error is not null ? Tr("с грешка") : $"{milliseconds:N0} ms");

    public void Start()
    {
        Interlocked.Increment(ref count);
        Interlocked.Increment(ref running);
    }

    public void Finish(double took, string? problem)
    {
        lock (this)
            milliseconds += took;
        error = problem ?? error;
        Interlocked.Decrement(ref running);
    }

    public void Raise()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Took)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Failed)));
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>
/// Заявките от пускането на програмата досега. Стоят само в паметта и са без стойностите на параметрите,
/// а в заявка, която може да съдържа парола, всички текстове са скрити.
/// </summary>
internal static partial class QueryLog
{
    private const int Limit = 1000;
    // Многото вмъквания при връщане на копие са по мегабайт всяко.
    private const int TextLimit = 20_000, TotalLimit = 5_000_000;

    private static readonly object Gate = new();
    private static readonly LinkedList<LoggedQuery> Entries = new();
    private static readonly ConditionalWeakTable<DbConnection, string> Names = new();
    private static readonly ConditionalWeakTable<DbCommand, Repeated> Commands = new();
    private static readonly HashSet<LoggedQuery> Touched = [];
    private static long length;
    private static bool posted;
    private static Action? changed;

    private sealed record Repeated(string Sql, LoggedQuery Entry);

    private static readonly AsyncLocal<string?> Text = new();

    /// <summary>Текстът от SQL таба, който се изпълнява сега. Заявките от него не са служебни, макар да четат каталога.</summary>
    public static string? Typed { get => Text.Value; set => Text.Value = value; }

    /// <summary>Идва в нишката на прозореца. Без отворен панел не се прави нищо.</summary>
    public static event Action? Changed
    {
        add { lock (Gate) changed += value; }
        remove { lock (Gate) changed -= value; }
    }

    /// <summary>Най-новите са първи.</summary>
    public static LoggedQuery[] Read()
    {
        lock (Gate)
            return [.. Entries];
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
            Commands.Clear();
            length = 0;
        }
        Touch(null);
    }

    /// <summary>Запомня името на връзката от дървото, за да се вижда до заявките ѝ.</summary>
    public static T Named<T>(this T connection, string name) where T : DbConnection
    {
        Names.AddOrUpdate(connection, name);
        return connection;
    }

    /// <summary>Изпълнява командата и я записва в панела.</summary>
    public static async Task<T> LoggedAsync<TCommand, T>(this TCommand command, Func<TCommand, Task<T>> run) where TCommand : DbCommand
    {
        var entry = Start(command);
        return await FinishAsync(entry, () => run(command)).ConfigureAwait(false);
    }

    /// <summary>За данни, които минават извън обикновените команди, например COPY.</summary>
    public static Task<T> LoggedAsync<T>(this DbConnection connection, string sql, SqlDialect dialect, Func<Task<T>> run) =>
        FinishAsync(Add(connection, sql, dialect), run);

    private static async Task<T> FinishAsync<T>(LoggedQuery entry, Func<Task<T>> run)
    {
        var clock = Stopwatch.StartNew();
        string? problem = null;
        try
        {
            return await run().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Сървърът повтаря част от заявката в грешката си, а там може да е паролата.
            problem = entry.Secret ? Tr("Причината е скрита, защото в заявката може да има парола.") : error.Message;
            throw;
        }
        finally
        {
            entry.Finish(clock.Elapsed.TotalMilliseconds, problem);
            Touch(entry);
        }
    }

    private static LoggedQuery Start(DbCommand command)
    {
        var sql = command.CommandText;
        lock (Gate)
            if (Commands.TryGetValue(command, out var known) && ReferenceEquals(known.Sql, sql))
            {
                known.Entry.Start();
                return known.Entry;
            }
        var entry = Add(command.Connection, sql, command switch
        {
            Npgsql.NpgsqlCommand => SqlDialect.Postgres,
            Microsoft.Data.SqlClient.SqlCommand => SqlDialect.SqlServer,
            Microsoft.Data.Sqlite.SqliteCommand => SqlDialect.Sqlite,
            FirebirdSql.Data.FirebirdClient.FbCommand => SqlDialect.Firebird,
            _ => SqlDialect.MySql
        });
        lock (Gate)
            Commands.AddOrUpdate(command, new(sql, entry));
        return entry;
    }

    private static LoggedQuery Add(DbConnection? connection, string sql, SqlDialect dialect)
    {
        var name = connection is not null && Names.TryGetValue(connection, out var known) ? known : "";
        // При SQLite и Firebird базата е самата връзка.
        var database = dialect.IsSqlite || dialect.IsFirebird ? "" : connection?.Database ?? "";
        var entry = new LoggedQuery(name, database, Safe(sql, dialect),
            Service().IsMatch(sql.Length > TextLimit ? sql[..TextLimit] : sql) && Typed?.Contains(sql.Trim(), StringComparison.Ordinal) != true, Sensitive().IsMatch(sql) || dialect.IsSqlServer && SqlScript.PasswordCall().IsMatch(sql));
        entry.Start();
        lock (Gate)
        {
            Entries.AddFirst(entry);
            length += entry.Sql.Length;
            while (Entries.Count > Limit || length > TotalLimit && Entries.Count > 1)
            {
                length -= Entries.Last!.Value.Sql.Length;
                Entries.RemoveLast();
            }
        }
        Touch(entry);
        return entry;
    }

    private static void Touch(LoggedQuery? entry)
    {
        lock (Gate)
        {
            if (changed is null)
                return;
            if (entry is not null)
                Touched.Add(entry);
            if (posted)
                return;
            posted = true;
        }
        // При копиране минават хиляди заявки в секунда.
        Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(Flush, TimeSpan.FromMilliseconds(150)));
    }

    private static void Flush()
    {
        LoggedQuery[] touched;
        Action? listeners;
        lock (Gate)
        {
            posted = false;
            touched = [.. Touched];
            Touched.Clear();
            listeners = changed;
        }
        foreach (var entry in touched)
            entry.Raise();
        listeners?.Invoke();
    }

    /// <summary>Текстът за показване. При съмнение за парола всички низове, коментари и двоични стойности стават •••.</summary>
    public static string Safe(string sql, SqlDialect dialect)
    {
        // Тук и дума без кавички може да е парола, затова остава само името.
        if (dialect.IsSqlServer && SqlScript.PasswordCall().Match(sql) is { Success: true } call)
            return sql[..call.Index].Length > TextLimit ? "•••" : Safe(sql[..call.Index], dialect) + " " + call.Value + " •••";
        var secret = Sensitive().IsMatch(sql);
        // Отрязан низ остава незатворен и се скрива до края.
        var cut = sql.Length > TextLimit;
        if (cut)
            sql = sql[..TextLimit];
        if (secret)
        {
            var text = new System.Text.StringBuilder();
            var at = 0;
            foreach (var token in SqlText.Tokenize(sql, out _, dialect))
            {
                var hex = token.Length > 2 && sql[token.Start] == '0' && sql[token.Start + 1] is 'x' or 'X';
                if (token.Kind is not (SqlTokenKind.Quoted or SqlTokenKind.Comment) && !hex)
                    continue;
                text.Append(sql, at, token.Start - at).Append(token.Kind == SqlTokenKind.Quoted ? "'•••'" : "•••");
                at = token.End;
            }
            sql = text.Append(sql, at, sql.Length - at).ToString();
        }
        return cut ? sql + "…" : sql.Trim();
    }

    [GeneratedRegex(@"passw|pwd|pass\b|identified|secret|credential|sp_addlogin|sp_addapprole|authentication_string|crypt|gen_salt|\bmd5\b|\bsha\d*\s*\(|://[^\s/]*@", RegexOptions.IgnoreCase)]
    private static partial Regex Sensitive();
    [GeneratedRegex(@"^\s*(SET|SHOW|PRAGMA|EXPLAIN|LOCK)\b|^\s*SELECT\s+1\s*$|\bpg_[a-z]+|information_schema|\bsys\.|SERVERPROPERTY|RDB\$|MON\$|sqlite_schema|sqlite_master|\bmysql\.", RegexOptions.IgnoreCase)]
    private static partial Regex Service();
}
