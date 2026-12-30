using System.Diagnostics;
using System.Globalization;
using Npgsql;

namespace HandyDb;

// Копие в .sql и връщане. Връщането е една транзакция: или минава целият файл, или базата остава каквато е била.
internal sealed partial class PostgresBrowser
{
    private PostgresBrowser Inside(string name) => opened.GetValueOrDefault(name) ?? new PostgresBrowser(this, name);

    public override string? NameProblem(string name) => name.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(name) > 63 ? Tr("Избери база или напиши име до 63 байта. На кирилица това са 31 знака.")
        : name is "template0" or "template1" ? Tr("Това е служебна база на сървъра. Избери друга.") : null;

    /// <summary>Отделна връзка за дълга работа, без ограничение на времето.</summary>
    private async Task<NpgsqlConnection> OpenTransferAsync(CancellationToken token, bool write)
    {
        var connection = await OpenAsync(null, token, write, transfer: true);
        try
        {
            // Без row_security = off липсата на част от редовете би останала незабелязана.
            await RunAsync(connection, "SET statement_timeout = 0; SET idle_in_transaction_session_timeout = 0; SET lock_timeout = '30s'; " +
                "SET IntervalStyle = 'postgres'; SET extra_float_digits = 3; SET row_security = off; SET check_function_bodies = off; SET xmloption = content; " +
                (write ? "BEGIN" : "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY"), token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static async Task RunAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        // Драйверът разделя командите по точка и запетая и не познава функции с тяло BEGIN ATOMIC.
        if (sql.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase) && sql.Contains("ATOMIC", StringComparison.OrdinalIgnoreCase))
        {
            var tag = "$handy$";
            for (var number = 1; sql.Contains(tag); number++)
                tag = $"$handy{number}$";
            sql = $"DO {tag}BEGIN EXECUTE {PostgresDump.Literal(sql)}; END{tag}";
        }
        command.CommandText = sql;
        command.CommandTimeout = 0;
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
    }

    public override async Task<BackupPlan> PlanBackupAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await (server is null ? Inside(schema) : this).OpenTransferAsync(linked.Token, write: false);
        return Plan(await PostgresDump.ReadAsync(connection, server is null ? null : schema, names, linked.Token), connection, schema, names);
    }

    private static BackupPlan Plan(PostgresDump dump, NpgsqlConnection connection, string schema, IReadOnlyList<string>? names) =>
        new(schema, names, "", connection.ServerVersion, dump.Tables, dump.Views, dump.Functions, dump.Procedures, dump.Triggers, dump.Notes);

    /// <summary>Записва таблиците, схемата или цялата база към един момент. Файлът се появява на мястото си чак когато е пълен.</summary>
    public override Task<BackupResult> BackupAsync(string schema, IReadOnlyList<string>? names, string path, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        var from = server is null ? Inside(schema) : this;
        try
        {
            await using var connection = await from.OpenTransferAsync(token, write: false);
            var dump = await PostgresDump.ReadAsync(connection, server is null ? null : schema, names, token);
            await LockAsync(connection, dump, token);
            long rows = 0;
            await CsvExport.WriteAsync(path, async writer =>
            {
                static string OneLine(string text) => text.ReplaceLineEndings(" ");
                await writer.WriteAsync($"""
                    {PostgresFile.Header}
                    -- База: {OneLine(from.database + (server is null ? "" : "." + schema) + (names is null ? "" : $", само {MySqlBrowser.Some(names)}"))}
                    -- Сървър: {OneLine(connection.ServerVersion)}
                    -- Дата: {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}

                    SET client_encoding = 'UTF8';
                    SET standard_conforming_strings = on;
                    SET check_function_bodies = off;
                    SET xmloption = content;
                    SET DateStyle = 'ISO';
                    SET IntervalStyle = 'postgres';
                    BEGIN;


                    """.ReplaceLineEndings("\n"));
                var current = "";
                rows = await PlayAsync(connection, dump, async step =>
                {
                    if (step.Kind is not ("SCHEMA" or "EXTENSION") && step.Schema != current)
                        await writer.WriteAsync($"\n{PostgresDump.Path(current = step.Schema)};\n");
                    await writer.WriteAsync((step.Part == DumpPart.Rows ? step.Into : step.Sql) + ";\n");
                    return step.Part == DumpPart.Rows ? new Rows(writer, () => writer.WriteAsync("\\.\n")) : null;
                }, progress, token);
                await writer.WriteAsync($"\nCOMMIT;\n{SqlFile.Footer}\n");
                progress.Report(new(Tr("Довършване на файла…"), 1));
            }, bom: false, newLine: "\n");
            return new BackupResult(dump.Tables.Count, rows, dump.Views.Count, dump.Functions.Count + dump.Procedures.Count, dump.Triggers.Count, dump.Notes);
        }
        catch (PostgresException error) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException(Explain(error, Tr("Копието не е направено.")), error);
        }
        catch (Exception error) when (token.IsCancellationRequested && error is not OperationCanceledException)
        {
            throw new OperationCanceledException(null, error);
        }
    }, CancellationToken.None);

    /// <summary>Къде отиват редовете на една таблица и какво следва след тях.</summary>
    private sealed record Rows(TextWriter Writer, Func<Task> Finish, Func<Task>? Cancel = null);

    /// <summary>Пази структурата на таблиците, докато се четат. Не пречи на четене и запис.</summary>
    private static async Task LockAsync(NpgsqlConnection connection, PostgresDump dump, CancellationToken token)
    {
        var tables = dump.Relations.Where(item => !item.View).Select(item => $"{Quote(item.Schema)}.{Quote(item.Name)}").ToArray();
        if (tables.Length > 0)
            await RunAsync(connection, $"LOCK TABLE {string.Join(", ", tables)} IN ACCESS SHARE MODE", token);
    }

    /// <summary>Подава командите една по една, а редовете прехвърля направо, без да ги събира в паметта.</summary>
    private static async Task<long> PlayAsync(NpgsqlConnection from, PostgresDump dump, Func<DumpStep, Task<Rows?>> send, IProgress<TransferProgress> progress,
        CancellationToken token)
    {
        long total = 0, doneBytes = 0;
        var totalBytes = Math.Max(1, dump.Steps.Sum(step => step.Bytes));
        var tables = dump.Steps.Count(step => step.Part == DumpPart.Rows);
        var number = 0;
        var buffer = new char[1 << 16];
        var clock = Stopwatch.StartNew();
        foreach (var step in dump.Steps)
        {
            token.ThrowIfCancellationRequested();
            if (step.Part == DumpPart.Finish && clock.ElapsedMilliseconds > 200)
            {
                progress.Report(new(Tr($"Ключове, индекси и тригери · {step.Name}"), (double)doneBytes / totalBytes));
                clock.Restart();
            }
            if (await send(step) is not { } rows)
                continue;
            var label = tables == 1 ? step.Name : Tr($"{++number} от {tables} · {step.Name}");
            progress.Report(new(label, (double)doneBytes / totalBytes));
            await RunAsync(from, PostgresDump.Path(step.Schema), token);
            long count = 0;
            try
            {
                using var reader = await from.LoggedAsync(step.Sql, SqlDialect.Postgres, () => from.BeginTextExportAsync(step.Sql, token));
                while (await reader.ReadAsync(buffer, token) is var read and > 0)
                {
                    // Новият ред в стойност е изписан като \n, затова всеки истински край е край на ред от таблицата.
                    count += buffer.AsSpan(0, read).Count('\n');
                    await rows.Writer.WriteAsync(buffer.AsMemory(0, read), token);
                    if (clock.ElapsedMilliseconds <= 200)
                        continue;
                    progress.Report(new(Tr($"{label} · {count:N0} реда"), (doneBytes + step.Bytes * Math.Min(1, (double)count / Math.Max(1, step.Rows))) / totalBytes));
                    clock.Restart();
                }
            }
            catch
            {
                // Ако получателят вече е отказал ред, оттук излиза неговата грешка.
                if (rows.Cancel is not null)
                    await rows.Cancel();
                throw;
            }
            await rows.Finish();
            total += count;
            doneBytes += step.Bytes;
        }
        return total;
    }

    public override SqlFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token) => PostgresFile.Scan(path, progress, token);

    private sealed record Existing(string Kind, string Schema, string Name, string Label, string Table);

    private static string LostLabel(Existing item)
    {
        var table = item.Schema == "public" ? item.Table : $"{item.Schema}.{item.Table}";
        return $"{(item.Kind == "TRIGGER" ? Tr("тригер") : Tr("правило за достъп"))} {item.Name} ({table})";
    }

    /// <summary>Сравнява файла с наличното в базата, без да променя нищо.</summary>
    public override async Task<RestorePlan> PlanRestoreAsync(SqlFile file, string schema, CancellationToken cancellationToken)
    {
        RequireWrites();
        var source = (PostgresFile)file;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var found = await ExistsAsync(schema);
        List<Existing> there = [];
        List<string> problems = [];
        if (found)
        {
            await using var connection = await Inside(schema).OpenAsync(null, linked.Token);
            there = await ReadExistingAsync(connection, linked.Token);
            problems.AddRange(await ForeignSequencesAsync(connection, source, linked.Token));
        }
        var available = (await ReadAsync("SELECT name::text FROM pg_available_extensions", reader => reader.GetString(0), linked.Token)).ToHashSet();
        if (source.Extensions.Except(available).ToArray() is { Length: > 0 } missing)
            problems.Add(Tr($"На сървъра не са инсталирани разширенията {string.Join(", ", missing)}, които файлът ползва."));

        List<string> replaced = [], added = [], created = [];
        foreach (var item in file.Objects)
        {
            var existing = there.FirstOrDefault(other => Group(other.Kind) == item.Kind && $"{other.Schema}.{other.Name}" == item.Name);
            // Последователностите следват таблиците си и само биха удължили списъка.
            var hidden = (item.Created ?? existing?.Kind) == "SEQUENCE";
            var label = Label(existing?.Label ?? item.Created ?? "", item.Name);
            if (existing is null)
            {
                if (item.Created is null && item.DroppedFirst.Count == 0)
                    problems.Add(Tr($"Файлът променя {Short(item.Name)}, но такава таблица няма нито в него, нито в „{schema}“."));
                else if (item.Created is not null && !hidden)
                    created.Add(label);
            }
            else if (item.DroppedFirst.Contains(existing.Kind))
            {
                if (!hidden)
                    replaced.Add(label);
            }
            else if (item.Tolerant || item.Created is null)
            {
                if (item.Created is null || item.HasRows)
                    added.Add(label);
            }
            // Функция със същото име може да е с други параметри. Ако е същата, сървърът ще откаже и нищо няма да се промени.
            else if (item.Kind != "FUNCTION" || item.DroppedFirst.Count > 0)
                problems.Add(item.DroppedFirst.Count == 0
                    ? Tr($"{label} вече съществува, а файлът не съдържа команда, която да я замени. Избери нова база.")
                    : Tr($"{Short(item.Name)} е от друг вид в „{schema}“. Избери друга база."));
        }
        var dropped = file.Objects.Where(item => item.Kind == "TABLE" && item.DroppedFirst.Count > 0).Select(item => item.Name).ToHashSet();
        var lost = there.Where(other => other.Table.Length > 0 && dropped.Contains($"{other.Schema}.{other.Table}") &&
            !source.Attached.Contains((other.Schema, other.Table, other.Kind, other.Name))).Select(LostLabel).ToArray();
        return new RestorePlan(schema, !found, replaced, added, created, lost, file.Objects.Where(item => item.Kind == "TABLE").Select(item => item.Name.Split('.', 2)[1]).ToHashSet(),
            problems.Count == 0 ? null : MySqlBrowser.Some(problems, 3))
        {
            Notes = source.HasOwners ? [Tr("Собствениците и правата от файла не се прилагат. Новите таблици ще са на потребителя на връзката.")] : []
        };

        static string Group(string kind) => kind is "FUNCTION" or "PROCEDURE" ? "FUNCTION" : kind is "TYPE" or "DOMAIN" ? "TYPE" : kind is "TRIGGER" or "POLICY" ? "" : "TABLE";
        static string Short(string name) => name.StartsWith("public.", StringComparison.Ordinal) ? name[7..] : name;
        static string Label(string kind, string name) => kind switch
        {
            "VIEW" or "MATERIALIZED VIEW" => Tr($"{Short(name)} (изглед)"), "PROCEDURE" => Tr($"{Short(name)} (процедура)"), "FUNCTION" => Tr($"{Short(name)} (функция)"),
            "TYPE" or "DOMAIN" => Tr($"{Short(name)} (тип)"), "" or "TABLE" => Short(name), _ => $"{Short(name)} ({kind})"
        };
    }

    private static Task<List<Existing>> ReadExistingAsync(NpgsqlConnection connection, CancellationToken token) => ReadAsync(connection, $"""
        WITH n AS (SELECT oid, nspname FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema')
        SELECT CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' WHEN 'S' THEN 'SEQUENCE' WHEN 'f' THEN 'FOREIGN TABLE' WHEN 'i' THEN 'INDEX' WHEN 'I' THEN 'INDEX' ELSE 'TABLE' END,
            n.nspname, c.relname, CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'VIEW' WHEN 'S' THEN 'SEQUENCE' WHEN 'i' THEN {TrSql("индекс")} WHEN 'I' THEN {TrSql("индекс")}
                ELSE CASE WHEN c.reltuples > 0 THEN '≈ ' || c.reltuples::int8 || {TrSql(" реда")} ELSE {TrSql("броят редове не е известен")} END END, ''
        FROM pg_class c JOIN n ON n.oid = c.relnamespace WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S', 'i', 'I')
        UNION ALL SELECT CASE t.typtype WHEN 'd' THEN 'DOMAIN' ELSE 'TYPE' END, n.nspname, t.typname, 'TYPE', ''
            FROM pg_type t JOIN n ON n.oid = t.typnamespace LEFT JOIN pg_class c ON c.oid = t.typrelid WHERE t.typtype IN ('d', 'e', 'r') OR c.relkind = 'c'
        UNION ALL SELECT DISTINCT CASE p.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END, n.nspname, p.proname, 'FUNCTION', '' FROM pg_proc p JOIN n ON n.oid = p.pronamespace
        UNION ALL SELECT 'TRIGGER', n.nspname, t.tgname, '', c.relname FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN n ON n.oid = c.relnamespace WHERE NOT t.tgisinternal
        UNION ALL SELECT 'POLICY', n.nspname, p.polname, '', c.relname FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN n ON n.oid = c.relnamespace
        """, reader => new Existing(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)), token, timeout: 60);

    /// <summary>
    /// Собственикът и правата на таблиците, които ще се създадат наново. Без тях други потребители и програми биха останали без достъп.
    /// </summary>
    private static async Task<List<string>> ReadAccessAsync(NpgsqlConnection connection, IEnumerable<(string Schema, string Name)> relations, CancellationToken token)
    {
        var all = relations.ToArray();
        await RunAsync(connection, "SET search_path = pg_catalog", token);
        return await ReadAsync(connection, """
            WITH c AS (
                SELECT c.* FROM unnest(@schemas, @names) w (s, t) JOIN pg_namespace n ON n.nspname = w.s JOIN pg_class c ON c.relnamespace = n.oid AND c.relname = w.t
                WHERE c.relkind IN ('r', 'p', 'v', 'm', 'S'))
            SELECT 1, format('GRANT %s ON %s%s TO %s%s', string_agg(a.privilege_type, ', '), CASE WHEN c.relkind = 'S' THEN 'SEQUENCE ' ELSE '' END, c.oid::regclass,
                CASE a.grantee WHEN 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(a.grantee)) END, CASE WHEN a.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END)
            FROM c CROSS JOIN aclexplode(c.relacl) a WHERE a.grantee <> c.relowner GROUP BY c.relkind, c.oid, a.grantee, a.is_grantable
            UNION ALL
            SELECT 2, format('ALTER TABLE %s OWNER TO %I', c.oid::regclass, pg_get_userbyid(c.relowner)) FROM c
            WHERE c.relkind <> 'S' AND pg_get_userbyid(c.relowner) <> current_user AND pg_has_role(c.relowner, 'MEMBER')
            ORDER BY 1, 2
            """, reader => reader.GetString(1), token, [("schemas", all.Select(item => item.Schema).ToArray()), ("names", all.Select(item => item.Name).ToArray())]);
    }

    private static async Task GiveAccessAsync(NpgsqlConnection connection, List<string> access, List<string> warnings, CancellationToken token)
    {
        await RunAsync(connection, "SET search_path = pg_catalog", token);
        foreach (var sql in access)
            if (await TryRunAsync(connection, sql, token) is { } error)
                warnings.Add(Tr($"Старото право не е върнато: {sql}. {error.MessageText}"));
    }

    /// <summary>Изпълнява командата така, че грешката ѝ да не проваля останалото от транзакцията.</summary>
    private static async Task<PostgresException?> TryRunAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await RunAsync(connection, "SAVEPOINT handy_step", token);
        try
        {
            await RunAsync(connection, sql, token);
            await RunAsync(connection, "RELEASE SAVEPOINT handy_step", token);
            return null;
        }
        catch (PostgresException error) when (!token.IsCancellationRequested)
        {
            await RunAsync(connection, "ROLLBACK TO SAVEPOINT handy_step", token);
            return error;
        }
    }

    /// <summary>Изпълнява прегледания файл. Базата се създава, ако я няма, и се маха, ако връщането не успее.</summary>
    public override Task<RestoreResult> RestoreAsync(SqlFile file, RestorePlan plan, IProgress<TransferProgress> progress, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        RequireWrites();
        if (plan.Problem is not null)
            throw new InvalidOperationException(plan.Problem);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        var current = await PlanRestoreAsync(file, plan.Schema, token);
        static IEnumerable<string> Names(IEnumerable<string> labels) => labels.Select(label => label.Split(" (")[0]).Order();
        if (!file.IsSame() || current.Problem is not null || current.NewDatabase != plan.NewDatabase || !Names(current.Replaced).SequenceEqual(Names(plan.Replaced)) ||
            !Names(current.Added).SequenceEqual(Names(plan.Added)) || !current.Lost.Order().SequenceEqual(plan.Lost.Order()))
            throw new InvalidOperationException(Tr("Файлът или базата са променени след прегледа. Нищо не е изпълнено. Избери файла отново."));
        return await InDatabaseAsync(plan.Schema, plan.NewDatabase, Tr("Връщането"), (connection, warnings) => RestoreAsync(connection, (PostgresFile)file, warnings, progress, token), token);
    }, CancellationToken.None);

    /// <summary>Изпълнява работата в една транзакция. Новата база се маха, ако работата не успее.</summary>
    private async Task<T> InDatabaseAsync<T>(string name, bool create, string what, Func<NpgsqlConnection, List<string>, Task<T>> work, CancellationToken token)
    {
        if (create)
            await CreateDatabaseAsync(PostgresStructure.NewDatabase(name));
        var target = Inside(name);
        var committing = false;
        List<string> warnings = [];
        try
        {
            await using var connection = await target.OpenTransferAsync(token, write: true);
            connection.Notice += (_, e) =>
            {
                if (e.Notice.InvariantSeverity == "WARNING" && warnings.Count < 20)
                    warnings.Add(e.Notice.MessageText);
            };
            var result = await work(connection, warnings);
            committing = true;
            await RunAsync(connection, "COMMIT", lifetime.Token);
            return result;
        }
        catch (Exception error) when (error is NpgsqlException or OperationCanceledException or InvalidOperationException or FormatException or IOException)
        {
            if (committing)
                throw new InvalidOperationException(Tr($"Връзката прекъсна точно при приключването. Провери дали „{name}“ е готова."), error);
            var unchanged = Tr($"Нищо в „{name}“ не е променено.");
            if (create)
                try
                {
                    target.ClearPool();
                    await ExecuteAloneAsync($"DROP DATABASE {Quote(name)}", connectionString, "", lifetime.Token);
                    unchanged = Tr($"Новата база „{name}“ не е останала.");
                }
                catch (Exception left) when (left is InvalidOperationException or OperationCanceledException)
                {
                    unchanged = Tr($"Базата „{name}“ е създадена, но е празна.");
                }
            if (token.IsCancellationRequested)
                throw new OperationCanceledException(Tr($"{what} е прекъснато. {unchanged}"), error);
            // Липсващ помощен обект често е истинската причина за следващата грешка.
            if (warnings.Count > 0)
                unchanged += Tr(" Преди това: ") + string.Join(" ", warnings.Take(3).Select(warning => warning.TrimEnd('.') + "."));
            throw new InvalidOperationException(error is PostgresException known ? Tr($"{what} спря. {Explain(known, unchanged)}") : Tr($"{what} спря. {error.Message.TrimEnd('.')}. {unchanged}"), error);
        }
    }

    private static async Task<RestoreResult> RestoreAsync(NpgsqlConnection connection, PostgresFile file, List<string> warnings, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var access = await ReadAccessAsync(connection, file.Objects.Where(item => item.Kind == "TABLE" && item.DroppedFirst.Count > 0)
            .Select(item => item.Name.Split('.', 2)).Select(parts => (parts[0], parts[1])), token);
        await RunAsync(connection, "SET search_path = public", token);
        var schemas = (await ReadAsync(connection, "SELECT nspname::text FROM pg_catalog.pg_namespace", reader => reader.GetString(0), token)).ToHashSet();
        var done = 0;
        var clock = Stopwatch.StartNew();
        using var reader = new PostgresFileReader(file.Path);
        var path = "public";
        var last = "";
        while (reader.Next() is { } statement)
        {
            token.ThrowIfCancellationRequested();
            var command = PostgresFile.Read(statement, ref path);
            // Самото право да се създава схема се проверява и когато тя вече е там.
            if (command.Action == FileAction.Skip || command is { Action: FileAction.Create, Kind: "SCHEMA" } && !schemas.Add(command.Name))
                continue;
            last = command.Name.Length > 0 ? command.Name : last;
            try
            {
                if (command.Action == FileAction.Rows)
                    await WriteRowsAsync(connection, statement.Text, writer =>
                    {
                        reader.ReadRows(writer, () =>
                        {
                            token.ThrowIfCancellationRequested();
                            Report();
                        });
                        return Task.CompletedTask;
                    }, token);
                else
                {
                    if (command.Kind == "NUMBER")
                        await HoldSequenceAsync(connection, PostgresFile.Sequence(statement), token);
                    await RunAsync(connection, statement.Text, token);
                }
            }
            catch (PostgresException error) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException(Tr($"Грешка на ред {statement.Line} от файла{(last.Length > 0 ? Tr($", при {last}") : "")}: {Explain(error, error.Where?.StartsWith("COPY", StringComparison.Ordinal) == true ? error.Where.Split('\n')[0] : "")}"), error);
            }
            done++;
            Report();
        }
        await GiveAccessAsync(connection, access, warnings, token);
        return new RestoreResult(done, warnings);

        void Report()
        {
            if (clock.ElapsedMilliseconds <= 100)
                return;
            progress.Report(new(last, reader.Fraction));
            clock.Restart();
        }
    }

    /// <summary>
    /// Номерът се мести с възможност за отмяна само от собственика на последователността. Тези, които файлът създава наново, ще са на текущия потребител.
    /// </summary>
    private static async Task<List<string>> ForeignSequencesAsync(NpgsqlConnection connection, PostgresFile file, CancellationToken token)
    {
        var dropped = file.Objects.Where(item => item.DroppedFirst.Count > 0).Select(item => item.Name).ToHashSet();
        foreach (var sequence in file.Numbers)
            try
            {
                foreach (var (name, table, owner) in await ReadAsync(connection, $"""
                    SELECT n.nspname || '.' || c.relname, COALESCE((SELECT m.nspname || '.' || t.relname FROM pg_catalog.pg_depend d JOIN pg_catalog.pg_class t ON t.oid = d.refobjid
                            JOIN pg_catalog.pg_namespace m ON m.oid = t.relnamespace
                            WHERE d.classid = 'pg_catalog.pg_class'::regclass AND d.refclassid = 'pg_catalog.pg_class'::regclass AND d.objid = c.oid AND d.deptype IN ('a', 'i') LIMIT 1), ''),
                        pg_catalog.pg_get_userbyid(c.relowner)::text
                    FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE c.oid = {sequence}::regclass AND NOT pg_catalog.pg_has_role(c.relowner, 'USAGE')
                    """, reader => (reader.GetString(0), reader.GetString(1), reader.GetString(2)), token))
                    if (!dropped.Contains(name) && !dropped.Contains(table))
                        return [Tr($"Файлът мести номера на {name}, а това може само собственикът ѝ {owner}. Свържи се с него или с администратор.")];
            }
            catch (PostgresException) when (!token.IsCancellationRequested)
            {
                // Още я няма. Ще я създаде самият файл.
            }
        return [];
    }

    /// <summary>
    /// setval сам по себе си остава и след отменена транзакция. ALTER SEQUENCE … RESTART дава на последователността ново съдържание само за тази
    /// транзакция, затова след него и setval се отменя заедно с всичко останало.
    /// </summary>
    private static async Task HoldSequenceAsync(NpgsqlConnection connection, string sequence, CancellationToken token)
    {
        foreach (var name in await ReadAsync(connection, "SELECT format('%I.%I', n.nspname, c.relname) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +
            $"WHERE c.relkind = 'S' AND c.oid = {sequence}::regclass", reader => reader.GetString(0), token))
            await RunAsync(connection, $"ALTER SEQUENCE {name} RESTART", token);
    }

    /// <summary>Подава редове към COPY … FROM stdin. При грешка сървърът ги отхвърля всичките.</summary>
    private static async Task WriteRowsAsync(NpgsqlConnection connection, string sql, Func<TextWriter, Task> write, CancellationToken token)
    {
        var writer = await connection.LoggedAsync(sql, SqlDialect.Postgres, () => connection.BeginTextImportAsync(sql, token));
        try
        {
            await write(writer);
        }
        catch
        {
            // Ако сървърът вече е отказал ред, оттук излиза неговата грешка.
            await writer.CancelAsync();
            throw;
        }
        await writer.DisposeAsync();
    }
}
