using System.Diagnostics;
using System.Text.RegularExpressions;
using Npgsql;

namespace HandyDb;

// Копиране на таблици, схема или цяла база, също и в друг сървър. В получателя всичко е една транзакция.
internal sealed partial class PostgresBrowser
{
    /// <summary>Настройките на вече направения преглед, с които копието се описва наново.</summary>
    private static Task<PostgresDump> DescribeAsync(NpgsqlConnection source, PostgresBrowser from, string schema, IReadOnlyList<string>? names,
        IReadOnlySet<string>? skip, CancellationToken token) => PostgresDump.ReadAsync(source, from.server is null ? null : schema, names, token, skip, copy: true);

    /// <summary>Къде отива всичко от копираната схема. При цяла база имената на схемите остават.</summary>
    private static Func<string, string> Moved(PostgresBrowser from, string schema, string target) => name => from.server is not null && name == schema ? target : name;

    public override async Task<CopyPlan> PlanCopyAsync(SqlBrowser from, string schema, IReadOnlyList<string>? names, string target, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (from is not PostgresBrowser source || source.server is null != server is null)
            throw new InvalidOperationException(Tr("Между MySQL и PostgreSQL още не може да се копира."));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.lifetime.Token, lifetime.Token, cancellationToken);
        var origin = source.server is null ? source.Inside(schema) : source;
        await using var connection = await origin.OpenTransferAsync(linked.Token, write: false);
        return (await PlanCopyAsync(connection, source, schema, names, target, null, linked.Token)).Plan;
    }

    private async Task<(CopyPlan Plan, PostgresDump Dump)> PlanCopyAsync(NpgsqlConnection source, PostgresBrowser from, string schema, IReadOnlyList<string>? names,
        string target, IReadOnlySet<string>? skip, CancellationToken token)
    {
        var found = server is not null || await ExistsAsync(target);
        List<Existing> there = [];
        HashSet<string> schemas = [];
        if (found)
        {
            await using var connection = await (server is null ? Inside(target) : this).OpenAsync(null, token);
            // Две връзки може да сочат към една и съща база с различни адреси. Заключването се вижда само в нея.
            var key = Random.Shared.NextInt64();
            await RunAsync(source, $"SELECT pg_advisory_lock({key})", token);
            var same = !(await ReadAsync(connection, $"SELECT pg_try_advisory_lock({key})", reader => reader.GetBoolean(0), token)).Single();
            await RunAsync(source, $"SELECT pg_advisory_unlock({key})", token);
            if (!same)
                await RunAsync(connection, $"SELECT pg_advisory_unlock({key})", token);
            if (same && (server is null || schema == target))
                throw new InvalidOperationException(Tr($"„{target}“ е същата {ContainerWord}, от която копираш. Избери друга."));
            there = await ReadExistingAsync(connection, token);
            schemas = (await ReadAsync(connection, "SELECT nspname::text FROM pg_namespace", reader => reader.GetString(0), token)).ToHashSet();
        }
        if (server is not null && IsSystemSchema(target))
            throw new InvalidOperationException(Tr($"{target} е системна схема на сървъра. Избери друга."));

        var dump = await DescribeAsync(source, from, schema, names, skip, token);
        // Дял в трета схема остава свързан със старата таблица. При ново име на схемата той не може да се премести с нея.
        string[] outside = from.server is null || schema == target ? [] : dump.Relations.Where(relation => relation.Schema != schema).Select(relation => relation.Label).ToArray();
        if (outside.Length > 0)
            dump = await DescribeAsync(source, from, schema, names, outside.Concat(skip ?? new HashSet<string>()).ToHashSet(), token);
        var moved = Moved(from, schema, target);
        var existing = new Dictionary<string, string>();
        List<string> blocked = [], problems = [], notes = [.. dump.Notes];
        if (outside.Length > 0)
            notes.Add(Tr($"Не влизат заедно с редовете си дяловете, които са в други схеми: {MySqlBrowser.Some(outside)}."));
        var kinds = dump.Steps.Where(step => step.Part == DumpPart.Create && step.Kind is "TABLE" or "VIEW" or "MATERIALIZED VIEW").ToLookup(step => (step.Schema, step.Name), step => step.Kind);
        var replaced = new HashSet<(string, string)>();
        foreach (var relation in dump.Relations)
        {
            var place = (Schema: moved(relation.Schema), relation.Name);
            if (there.FirstOrDefault(item => item.Schema == place.Schema && item.Name == place.Name && item.Kind is not ("FUNCTION" or "PROCEDURE" or "TRIGGER" or "POLICY")) is not { } other)
                continue;
            if (!kinds[(relation.Schema, relation.Name)].Contains(other.Kind))
            {
                blocked.Add(relation.Label);
                continue;
            }
            existing[relation.Label] = $"{relation.Label} ({(other.Kind == "TABLE" ? other.Label : Tr("изглед"))})";
            replaced.Add(place);
        }
        var kept = dump.Functions.Concat(dump.Procedures).Where(name => there.Any(item => item.Kind is "FUNCTION" or "PROCEDURE" &&
            (item.Name == name && item.Schema == (server is null ? "public" : target) || $"{item.Schema}.{item.Name}" == name))).Distinct().ToArray();
        if (kept.Length > 0)
            notes.Add(Tr($"Процедури и функции, които вече ги има в „{target}“ и остават както са: {MySqlBrowser.Some(kept)}."));
        var own = dump.Steps.Where(step => step.Kind is "TRIGGER" or "POLICY").Select(step => (moved(step.Schema), step.Name, step.Kind, step.Object)).ToHashSet();
        var lost = there.Where(item => item.Table.Length > 0 && replaced.Contains((item.Schema, item.Table)) && !own.Contains((item.Schema, item.Table, item.Kind, item.Name)))
            .Select(item => $"{item.Name} ({item.Table})").ToArray();
        var extensions = dump.Steps.Where(step => step.Kind == "EXTENSION").Select(step => step.Name).ToArray();
        if (extensions.Except(await ReadAsync("SELECT name::text FROM pg_available_extensions", reader => reader.GetString(0), token)).ToArray() is { Length: > 0 } missing)
            problems.Add(Tr($"На сървъра получател не са инсталирани разширенията {string.Join(", ", missing)}."));

        var plan = new BackupPlan(schema, names is null ? null : dump.Relations.Select(relation => relation.Label).ToArray(), "", source.ServerVersion,
            dump.Tables, dump.Views, dump.Functions, dump.Procedures, dump.Triggers, dump.Notes);
        return (new CopyPlan(target, server is null ? !found : !schemas.Contains(target), "", plan, existing, blocked, lost, notes, problems.Count == 0 ? null : string.Join(" ", problems),
            new Encodings(new HashSet<string>(), new Dictionary<string, string>()), 0), dump);
    }

    public override Task<CopyResult> CopyAsync(SqlBrowser from, IReadOnlyList<string> names, CopyPlan reviewed, bool withRows, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        RequireWrites();
        var origin = (PostgresBrowser)from;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(origin.lifetime.Token, lifetime.Token, cancellationToken);
        var token = linked.Token;
        var schema = reviewed.Source.Schema;
        await using var source = await (origin.server is null ? origin.Inside(schema) : origin).OpenTransferAsync(token, write: false);
        var skip = reviewed.Names.Except(names).ToHashSet();
        var (plan, dump) = await PlanCopyAsync(source, origin, schema, reviewed.Source.Names is null ? null : names, reviewed.Schema, skip, token);
        if (plan.Problem is not null)
            throw new InvalidOperationException(plan.Problem);
        if (plan.NewDatabase != reviewed.NewDatabase || plan.Blocked.Count > 0 || !plan.Names.Order().SequenceEqual(names.Order()) ||
            !plan.Existing.Keys.Order().SequenceEqual(reviewed.Existing.Keys.Where(names.Contains).Order()) || plan.Lost.Except(reviewed.Lost).Any())
            throw new InvalidOperationException(Tr($"Нещо е променено след прегледа. Нищо в „{plan.Schema}“ не е копирано. Натисни „Провери“ и опитай отново."));
        await LockAsync(source, dump, token);

        var moved = Moved(origin, schema, plan.Schema);
        var replaced = dump.Relations.Where(relation => plan.Existing.ContainsKey(relation.Label)).Select(relation => (relation.Schema, relation.Name)).ToHashSet();
        return await (server ?? this).InDatabaseAsync(server is null ? plan.Schema : database, server is null && plan.NewDatabase, Tr("Копирането"), async (connection, warnings) =>
        {
            var access = await ReadAccessAsync(connection, replaced.Select(item => (moved(item.Schema), item.Name)), token);
            var schemas = (await ReadAsync(connection, "SELECT nspname::text FROM pg_namespace", reader => reader.GetString(0), token)).ToHashSet();
            var (current, extra) = ("", "");
            HashSet<(string, string)> failed = [];
            int views = 0, triggers = 0, routines = 0;
            var rows = await PlayAsync(source, dump, async step =>
            {
                var place = moved(step.Schema);
                if (step.Kind == "SCHEMA")
                {
                    if (schemas.Add(place))
                        await RunAsync(connection, $"CREATE SCHEMA {Quote(place)}", token);
                    return null;
                }
                if (step.Kind == "EXTENSION")
                {
                    await RunAsync(connection, $"CREATE EXTENSION IF NOT EXISTS {Quote(step.Name)} WITH SCHEMA {Quote(place)}", token);
                    // Разширението може вече да е в друга схема, а типовете му се търсят по име.
                    var at = (await ReadAsync(connection, "SELECT n.nspname::text FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = @name",
                        reader => reader.GetString(0), token, [("name", step.Name)])).Single();
                    if (origin.server is not null && at != plan.Schema && !extra.Contains(Quote(at)))
                        extra += ", " + Quote(at);
                    return null;
                }
                // Изтрива се само избраното за презаписване. Последователностите на таблицата си отиват с нея.
                if (step.Part == DumpPart.Drop && !replaced.Contains((step.Schema, step.Name)) ||
                    !withRows && (step.Part == DumpPart.Rows || step.Kind == "NUMBER") || failed.Contains((step.Schema, step.Name)))
                    return null;
                if (current != place)
                    await RunAsync(connection, PostgresDump.Path(current = place) + extra, token);
                if (step.Part == DumpPart.Rows)
                {
                    var writer = await connection.LoggedAsync(step.Into, SqlDialect.Postgres, () => connection.BeginTextImportAsync(step.Into, token));
                    return new Rows(writer, async () => await writer.DisposeAsync(), async () => await writer.CancelAsync());
                }
                var view = step.Part == DumpPart.Create && step.Kind is "VIEW" or "MATERIALIZED VIEW";
                if (view || step.Part == DumpPart.Create && step.Kind is "FUNCTION" or "PROCEDURE" || step.Kind is "TRIGGER" or "RULE" or "POLICY" or "REFRESH" or "COMMENT" or "STATISTICS")
                {
                    // Без тях таблиците пак са цели, затова не спират копирането.
                    if (await TryRunAsync(connection, step.Sql, token) is { } error)
                    {
                        warnings.Add(Tr($"{(view ? Tr("Изгледът") : step.Kind switch { "TRIGGER" => Tr("Тригерът"), "POLICY" => Tr("Правилото за достъп"), "REFRESH" => Tr("Съдържанието на изгледа"), "COMMENT" => Tr("Коментарът за"),
                            "FUNCTION" or "PROCEDURE" => Tr("Процедурата или функцията"), _ => Tr("Правилото") })} {(step.Object.Length > 0 ? step.Object : step.Name)} липсва в копието: {error.MessageText}"));
                        if (view)
                            failed.Add((step.Schema, step.Name));
                        return null;
                    }
                    if (view)
                        views++;
                    if (step.Kind == "TRIGGER")
                        triggers++;
                    if (step.Kind is "FUNCTION" or "PROCEDURE")
                    {
                        routines++;
                        // Копието не бива незабелязано да чете или променя старата схема.
                        if (place != step.Schema && Regex.IsMatch(step.Sql, $@"(?<![\w$.""]){Regex.Escape(step.Schema)}\s*\.|{Regex.Escape(Quote(step.Schema))}\s*\.", RegexOptions.IgnoreCase))
                            warnings.Add(Tr($"{step.Name}: в текста си сочи изрично към схемата „{step.Schema}“, а не към „{place}“. Провери го."));
                    }
                }
                else
                    await RunAsync(connection, step.Sql, token);
                return null;
            }, progress, token);
            await GiveAccessAsync(connection, access, warnings, token);
            progress.Report(new(Tr("Приключване…"), 1));
            return new CopyResult(dump.Tables.Count, rows, views, triggers, routines, warnings);
        }, token);
    }, CancellationToken.None);
}
