using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace HandyDb;

/// <summary>
/// Какво ще стане при копиране в друга база. Existing са наличните там със същото име и вид, а Blocked са от друг вид и винаги се пропускат.
/// Problem е причината копирането да не може да започне.
/// </summary>
internal sealed record CopyPlan(string Schema, bool NewDatabase, string Collation, BackupPlan Source, IReadOnlyDictionary<string, string> Existing,
    IReadOnlyList<string> Blocked, IReadOnlyList<string> Lost, IReadOnlyList<string> Notes, string? Problem, Encodings Encodings, long Packet)
{
    /// <summary>Избраните таблици и изгледи или всички, когато се копира цяла база.</summary>
    public IReadOnlyList<string> Names { get; } = Source.Names ?? [.. Source.Tables.Select(table => table.Name), .. Source.Views];

    /// <summary>Нарушените връзки, с които човекът се е съгласил, както ги е видял. За всяка друга се пита отново.</summary>
    public IReadOnlyCollection<string> AcceptedBroken { get; init; } = [];

    public int Routines => Source.Functions.Count + Source.Procedures.Count;
}

internal sealed record CopyResult(int Tables, long Rows, int Views, int Triggers, int Routines, IReadOnlyList<string> Warnings);

/// <summary>Замества кодировките, които сървърът получател не познава, и изписва подразбиращите се, защото те са различни при всеки сървър.</summary>
internal sealed partial class Encodings(IReadOnlySet<string> target, IReadOnlyDictionary<string, string> defaults)
{
    private readonly HashSet<string> charsets = target.Select(name => name.Split('_')[0]).ToHashSet();

    /// <summary>Най-близката налична кодировка или null, ако няма такава.</summary>
    public string? Collation(string name)
    {
        if (target.Contains(name))
            return name;
        var charset = name.Split('_')[0];
        // Старото и новото име на една и съща кодировка.
        var known = Charset(charset);
        if (known + name[charset.Length..] is var renamed && target.Contains(renamed))
            return renamed;
        string[] nearest = name.EndsWith("_bin") || name.EndsWith("_cs") ? ["bin"]
            : ["uca1400_ai_ci", "0900_ai_ci", "unicode_520_ci", "unicode_ci", "general_ci"];
        return nearest.Select(suffix => $"{known}_{suffix}").FirstOrDefault(target.Contains);
    }

    private string Charset(string name) => charsets.Contains(name) ? name : name switch
    {
        "utf8" when charsets.Contains("utf8mb3") => "utf8mb3",
        "utf8mb3" when charsets.Contains("utf8") => "utf8",
        _ => name
    };

    public string Rewrite(string sql, bool table) => Names().Replace(sql, match =>
    {
        if (match.Groups["alone"] is { Success: true } alone)
            return alone.Value + (Collation(match.Groups["name"].Value) ?? match.Groups["name"].Value);
        if (match.Groups["charset"] is not { Success: true } charset)
            return match.Value;
        var result = match.Groups["head"].Value + Charset(charset.Value);
        if (match.Groups["with"] is { Success: true } with)
            return result + match.Groups["join"].Value + (Collation(with.Value) ?? with.Value);
        return table && defaults.TryGetValue(charset.Value, out var standard) && Collation(standard) is { } collation
            ? $"{result} COLLATE {collation}" : result;
    });

    // Текстовете и имената в кавички се прескачат.
    [GeneratedRegex("""
        '(?:[^'\\]|\\.|'')*'|"(?:[^"\\]|\\.|"")*"|`(?:[^`]|``)*`|\b(?:(?<head>CHARACTER\ SET\ |CHARSET[\ =])(?<charset>\w+)(?:(?<join>\ COLLATE[\ =])(?<with>\w+))?|(?<alone>COLLATE[\ =])(?<name>\w+))
        """, RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Names();
}

internal sealed partial class MySqlBrowser
{
    public override Task<CopyPlan> PlanCopyAsync(SqlBrowser from, string schema, IReadOnlyList<string>? names, string target, CancellationToken cancellationToken) =>
        PlanCopyAsync(Same(from), schema, names, this, target, cancellationToken);

    public override Task<CopyResult> CopyAsync(SqlBrowser from, IReadOnlyList<string> names, CopyPlan reviewed, bool withRows, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken) => CopyAsync(Same(from), names, this, reviewed, withRows, progress, cancellationToken);

    private static MySqlBrowser Same(SqlBrowser from) => from as MySqlBrowser ?? throw new InvalidOperationException(Tr("Между MySQL и PostgreSQL още не може да се копира."));

    /// <summary>Сравнява избраните таблици с базата, в която ще се копират, без да променя нищо. Без names се копира цялата база.</summary>
    public static async Task<CopyPlan> PlanCopyAsync(MySqlBrowser from, string schema, IReadOnlyList<string>? names, MySqlBrowser to,
        string target, CancellationToken cancellationToken)
    {
        to.RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(from.lifetime.Token, to.lifetime.Token, cancellationToken);
        await using var source = await from.OpenTransferAsync(schema, "NO_DIR_IN_CREATE", linked.Token);
        await using var connection = await to.OpenTransferAsync(null, TransferMode, linked.Token);
        return await PlanCopyAsync(source, schema, names, names is null, to, connection, target, linked.Token);
    }

    private static async Task<CopyPlan> PlanCopyAsync(MySqlConnection source, string schema, IReadOnlyList<string>? selected, bool whole, MySqlBrowser to,
        MySqlConnection connection, string target, CancellationToken token)
    {
        Task<List<string?[]>> There(string sql) => ReadAsync(connection, sql, token, ("@schema", target));

        var settings = (await There("SELECT @@lower_case_table_names, @@max_allowed_packet"))[0];
        var comparer = settings[0] == "0" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        // Две връзки може да сочат към един и същ сървър с различни адреси. Заключването се вижда само от същия сървър.
        var mark = "handy_" + Guid.NewGuid().ToString("N");
        await ReadAsync(source, $"SELECT GET_LOCK('{mark}', 0)", token);
        var sameServer = (await There($"SELECT IS_USED_LOCK('{mark}')"))[0][0] is not null;
        await ReadAsync(source, $"SELECT RELEASE_LOCK('{mark}')", token);
        if (sameServer && comparer.Equals(schema, target))
            throw new InvalidOperationException(Tr($"„{target}“ е същата база, от която копираш. Избери друга."));

        var plan = await PlanBackupAsync(source, schema, selected, token, whole);
        var names = selected ?? [.. plan.Tables.Select(table => table.Name), .. plan.Views];
        Task<List<string?[]>> Here(string sql) => ReadAsync(source, sql, token, WithNames(schema, selected));
        List<string> notes = [.. plan.Notes], problems = [];
        if (names.GroupBy(name => name, comparer).FirstOrDefault(group => group.Count() > 1) is { } twins)
            problems.Add(Tr($"{string.Join(Tr(" и "), twins)} се различават само по главни и малки букви, а сървърът получател ги смята за едно име. Копирай ги поотделно."));

        var found = (await There("SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @schema")).Any(row => comparer.Equals(row[0], target));
        var there = new Dictionary<string, (bool View, string Label)>(comparer);
        foreach (var row in await There("SELECT TABLE_NAME, TABLE_TYPE, TABLE_ROWS FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema"))
            there[row[0]!] = row[1] == "VIEW" ? (true, Tr($"{row[0]} (изглед)"))
                : (false, Tr($"{row[0]} (≈ {(long.TryParse(row[2], CultureInfo.InvariantCulture, out var rows) ? rows : 0):N0} реда)"));
        var existing = new Dictionary<string, string>();
        List<string> blocked = [];
        foreach (var name in names)
        {
            if (!there.TryGetValue(name, out var item))
                continue;
            if (item.View == plan.Views.Contains(name))
                existing[name] = item.Label;
            else
                blocked.Add(name);
        }

        // Името на тригера е едно за цялата база, затова може вече да е заето от друга таблица.
        var triggers = (await There("SELECT TRIGGER_NAME, EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @schema"))
            .Select(row => (Name: row[0]!, Table: row[1]!)).ToArray();
        var replaced = existing.Keys.ToHashSet(comparer);
        var taken = plan.Triggers.Where(name => triggers.Any(other => other.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && !replaced.Contains(other.Table))).ToArray();
        if (taken.Length > 0)
            notes.Add(Tr($"Няма да влязат тригери, чиито имена в „{target}“ вече са на други таблици: {Some(taken)}."));
        plan = plan with { Triggers = plan.Triggers.Except(taken).ToArray() };
        // Наличните процедури не се презаписват: за разлика от таблиците в тях няма данни, които да се опреснят.
        var routines = (await There("SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @schema")).ToLookup(row => row[1], row => row[0]!);
        string[] Kept(string kind, IReadOnlyList<string> all) => all.Intersect(routines[kind], StringComparer.OrdinalIgnoreCase).ToArray();
        string[] functions = Kept("FUNCTION", plan.Functions), procedures = Kept("PROCEDURE", plan.Procedures);
        if (functions.Length + procedures.Length > 0)
            notes.Add(Tr($"Процедури и функции, които вече ги има в „{target}“ и остават както са: {Some(functions.Concat(procedures))}."));
        plan = plan with { Functions = plan.Functions.Except(functions).ToArray(), Procedures = plan.Procedures.Except(procedures).ToArray() };
        var lost = triggers.Where(other => replaced.Contains(other.Table) && !plan.Triggers.Contains(other.Name, StringComparer.OrdinalIgnoreCase))
            .Select(other => $"{other.Name} ({other.Table})").ToArray();

        var parents = (await Here($"""
            SELECT DISTINCT TABLE_NAME, UNIQUE_CONSTRAINT_SCHEMA, REFERENCED_TABLE_NAME FROM information_schema.REFERENTIAL_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = @schema{Only(selected)}
            """)).Where(row => row[1] == schema && !names.Contains(row[2]!) && !there.ContainsKey(row[2]!)).ToArray();
        if (parents.Length > 0)
            notes.Add(Tr($"Външни ключове сочат към таблици, които ги няма в „{target}“: {Some(parents.Select(row => $"{row[0]} → {row[2]}"))}. " +
                $"Докато не ги копираш, новите редове ще бъдат отказвани."));

        var engines = (await There("SELECT ENGINE FROM information_schema.ENGINES WHERE SUPPORT IN ('YES', 'DEFAULT')")).Select(row => row[0]!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unsupported = plan.Tables.Where(table => table.Engine.Length > 0 && !engines.Contains(table.Engine)).ToArray();
        if (unsupported.Length > 0)
            problems.Add(Tr($"Сървърът получател не поддържа типа на {Some(unsupported.Select(table => $"{table.Name} ({table.Engine})"))}. Смени типа или ги махни от избора."));

        var defaults = (await Here("SELECT CHARACTER_SET_NAME, DEFAULT_COLLATE_NAME FROM information_schema.CHARACTER_SETS")).ToDictionary(row => row[0]!, row => row[1]!);
        var encodings = new Encodings((await to.CollationsAsync()).ToHashSet(), defaults);
        var changes = (await Here($"""
            SELECT TABLE_COLLATION FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema{Only(selected)} AND TABLE_COLLATION IS NOT NULL
            UNION SELECT COLLATION_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @schema{Only(selected)} AND COLLATION_NAME IS NOT NULL
            """)).Select(row => (From: row[0]!, To: encodings.Collation(row[0]!))).Where(item => item.From != item.To).ToArray();
        foreach (var (before, after) in changes)
        {
            if (after is null)
                problems.Add(Tr($"Сървърът получател не поддържа кодировката {before}."));
            // utf8 и utf8mb3 са две имена на едно и също.
            else if (before.Replace("utf8mb3_", "utf8_") != after.Replace("utf8mb3_", "utf8_"))
                notes.Add(Tr($"Сървърът получател няма {before}. Вместо нея ще се ползва {after}: текстовете остават същите, но подредбата и сравнението може леко да се различават."));
        }
        return new CopyPlan(target, !found, encodings.Collation(plan.Collation) ?? "", plan, existing, blocked, lost, notes,
            problems.Count == 0 ? null : string.Join(" ", problems), encodings, long.Parse(settings[1]!, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Копира таблиците направо от едната връзка в другата, без да ги събира в паметта. Existing от прегледа се презаписват само ако са сред names.
    /// </summary>
    public static Task<CopyResult> CopyAsync(MySqlBrowser from, IReadOnlyList<string> names, MySqlBrowser to, CopyPlan reviewed, bool withRows,
        IProgress<TransferProgress> progress, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        to.RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(from.lifetime.Token, to.lifetime.Token, cancellationToken);
        var token = linked.Token;
        var schema = reviewed.Source.Schema;
        var whole = reviewed.Source.Names is null;
        await using var source = await from.OpenTransferAsync(schema, "NO_DIR_IN_CREATE", token);
        await using var check = new LinkCheck(to);
        await using var connection = await to.OpenTransferAsync(null, TransferMode, token);
        var plan = await PlanCopyAsync(source, schema, names, whole, to, connection, reviewed.Schema, token);
        if (plan.Problem is not null)
            throw new InvalidOperationException(plan.Problem);
        if (plan.NewDatabase != reviewed.NewDatabase || plan.Blocked.Count > 0 ||
            !plan.Existing.Keys.Order().SequenceEqual(reviewed.Existing.Keys.Where(names.Contains).Order()) || plan.Lost.Except(reviewed.Lost).Any())
            throw new InvalidOperationException(Tr($"„{plan.Schema}“ е променена след прегледа. Нищо не е копирано. Натисни „Провери“ и опитай отново."));

        List<string> finished = [], warnings = [];
        string? current = null;
        var created = false;
        var databaseCreated = false;
        int views = 0, triggers = 0, routines = 0;
        var inserting = "";
        connection.InfoMessage += (_, e) =>
        {
            // При запис предупреждение значи, че сървърът е подменил стойност.
            if (inserting.Length > 0 && warnings.Count < 20)
                warnings.AddRange(e.Errors.Where(error => error.Level != "Note").Take(3).Select(error => $"{inserting}: {error.Message}"));
        };
        Task Execute(string sql) => ExecuteAsync(connection, sql, token);
        try
        {
            if (plan.NewDatabase)
            {
                await Execute($"CREATE DATABASE {Quote(plan.Schema)}{(plan.Collation.Length > 0 ? $" COLLATE {plan.Collation}" : "")}");
                databaseCreated = true;
            }
            await connection.ChangeDatabaseAsync(plan.Schema, token);
            await Execute("SET SESSION foreign_key_checks = 0, unique_checks = 0");
            var links = await CopyLinksAsync(source, connection, plan, token);
            await ProbeAsync(links);
            if (!plan.NewDatabase)
            {
                progress.Report(new(Tr("Проверка на връзките…"), 0));
                await CheckCopyAsync(source, connection, plan, links, check, withRows, token);
                BrokenLinksException.Require(check.Broken, reviewed.AcceptedBroken);
            }
            var content = plan.Source with { Tables = plan.Source.Tables.Select(table => table with { WithoutRows = !withRows }).ToArray() };
            var result = await CopyAsync(source, content, SendAsync, progress, token, table =>
            {
                finished.Add(table);
                current = null;
            });
            var orphans = await LeftOrphansAsync(connection, links.Inbound.Concat(withRows ? links.Outbound : []), plan.Schema, token);
            return new CopyResult(result.Tables, result.Rows, views, triggers, routines, [.. result.Warnings, .. warnings, .. orphans]);
        }
        catch (BrokenLinksException)
        {
            throw;
        }
        catch (Exception error) when (error is OperationCanceledException or MySqlException or InvalidOperationException)
        {
            if (token.IsCancellationRequested)
                throw new OperationCanceledException(Tr("Копирането е прекъснато. ") + Partial(), error);
            throw new InvalidOperationException(Tr($"Копирането спря. {error.Message.TrimEnd('.')}. {Partial()}"), error);
        }

        // Пробва новата структура под друго име, преди да се изтрие наличната таблица.
        async Task ProbeAsync(CopyLinks links)
        {
            foreach (var table in plan.Source.Tables.Where(table => plan.Existing.ContainsKey(table.Name)))
            {
                progress.Report(new(Tr($"Проверка на {table.Name}…"), 0));
                var create = plan.Encodings.Rewrite((await ReadAsync(source, $"SHOW CREATE TABLE {Quote(table.Name)}", token))[0][1]!, table: true);
                var probe = Quote(ProbeName());
                var at = create.IndexOf(Quote(table.Name), StringComparison.Ordinal);
                // Имената на ограниченията са заети от наличната таблица.
                create = Constraint().Replace(create[..at] + probe + create[(at + Quote(table.Name).Length)..], "");
                try
                {
                    await Execute(create);
                    foreach (var link in links.Inbound.Where(link => links.Names.Equals(link.ParentTable, table.Name)))
                        await RequireFitAsync(connection, link, plan.Schema, probe, null, token);
                    foreach (var link in links.Outbound.Where(link => links.Names.Equals(link.Table, table.Name)))
                        await RequireKeyAsync(connection, link, plan.Schema, probe, link.Parent, token);
                }
                catch (MySqlException error) when (!token.IsCancellationRequested)
                {
                    throw new InvalidOperationException(Tr($"Сървърът получател отказва структурата на {table.Name}: {error.Message}"), error);
                }
                finally
                {
                    // Пробата не бива да остане и при прекъсване.
                    if (connection.State == ConnectionState.Open)
                        await ExecuteAsync(connection, $"DROP TABLE IF EXISTS {probe}", CancellationToken.None);
                }
            }
        }

        async Task SendAsync(SqlPart part, string name, string sql)
        {
            token.ThrowIfCancellationRequested();
            var drop = sql.StartsWith("DROP ", StringComparison.Ordinal);
            if (part == SqlPart.Table)
            {
                // Таблица, появила се след прегледа, не се изтрива: създаването ще бъде отказано.
                if (drop && !plan.Existing.ContainsKey(name))
                    return;
                if (drop)
                {
                    (current, created) = (name, false);
                    try
                    {
                        await DropLinkedAsync(connection, check, plan.Schema, name, reviewed.AcceptedBroken, sql, token);
                    }
                    catch (InvalidOperationException)
                    {
                        // Спряла е проверката, а не сървърът: таблицата е цяла.
                        current = null;
                        throw;
                    }
                    return;
                }
                var create = sql.StartsWith("CREATE ", StringComparison.Ordinal);
                if (create)
                    sql = plan.Encodings.Rewrite(sql, table: true);
                var insert = sql.StartsWith("INSERT ", StringComparison.Ordinal);
                // Командата пътува с един байт повече от текста си.
                if (insert && sql.Length * 3L >= plan.Packet && Encoding.UTF8.GetByteCount(sql) + 1L is var bytes && bytes > plan.Packet)
                    throw new InvalidOperationException(Tr($"Ред от {name} е {Size(bytes)}, а сървърът получател приема до {Size(plan.Packet)}. " +
                        $"Увеличи max_allowed_packet в настройките му и се свържи отново."));
                inserting = insert ? name : "";
                await Execute(sql);
                if (create)
                    (current, created) = (name, true);
                return;
            }

            // Наличните тригери вече са изтрити заедно с таблиците си, а изгледите се подменят наведнъж.
            if (drop)
                return;
            inserting = "";
            if (part == SqlPart.View)
                sql = (plan.Existing.ContainsKey(name) ? "CREATE OR REPLACE" : "CREATE") + plan.Encodings.Rewrite(sql, table: false)["CREATE".Length..];
            else if (part != SqlPart.Setting)
                sql = plan.Encodings.Rewrite(sql, table: false);
            else if (Quoted().Match(sql) is { Success: true } value)
            {
                // MySQL 8 не познава този режим, а той важи само за GRANT.
                var setting = sql.Contains("sql_mode") ? string.Join(',', value.Groups[1].Value.Split(',').Where(mode => mode != "NO_AUTO_CREATE_USER"))
                    : plan.Encodings.Collation(value.Groups[1].Value) ?? value.Groups[1].Value;
                sql = $"{sql[..value.Index]}'{setting}'";
            }
            try
            {
                await Execute(sql);
                if (part == SqlPart.View)
                {
                    views++;
                    finished.Add(name);
                }
                else if (part == SqlPart.Trigger)
                    triggers++;
                else if (part == SqlPart.Routine)
                    routines++;
                // Копието не бива незабелязано да чете или променя старата база.
                if (part is SqlPart.Trigger or SqlPart.Routine && !schema.Equals(plan.Schema, StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(sql, $@"(?<![\w$.`]){Regex.Escape(schema)}\s*\.|{Regex.Escape(Quote(schema))}\s*\.", RegexOptions.IgnoreCase))
                    warnings.Add(Tr($"{name}: в текста си сочи изрично към базата „{schema}“, а не към „{plan.Schema}“. Провери го."));
            }
            catch (MySqlException error) when (!token.IsCancellationRequested && connection.State == ConnectionState.Open)
            {
                // Таблиците вече са готови, затова останалите обекти не спират копирането.
                var label = part == SqlPart.View ? Tr("Изгледът") : plan.Source.Triggers.Contains(name) ? Tr("Тригерът") : Tr("Процедурата или функцията");
                warnings.Add($"{label} {name} {(part == SqlPart.Setting ? Tr("е с друга настройка") : Tr("липсва в копието"))}: {error.Message}");
            }
        }

        string Partial()
        {
            if (finished.Count == 0 && current is null && routines == 0)
                return databaseCreated ? Tr($"Базата „{plan.Schema}“ е създадена, но е празна.") : Tr($"Нищо в „{plan.Schema}“ не е променено.");
            var left = plan.Source.Tables.Select(table => table.Name).Concat(plan.Source.Views).Except(finished).Where(name => name != current).ToArray();
            return Tr($"Изпълненото дотук остава в „{plan.Schema}“.") +
                (current is null ? "" : created ? Tr($" {current} е непълна.") : Tr($" Старата {current} може вече да е изтрита.")) +
                (finished.Count > 0 ? Tr($" Готови са: {Some(finished, 10)}.") : "") +
                (left.Length > 0 ? Tr($" Не са копирани: {Some(left, 10)}.") : "") +
                (current is null ? "" : Tr($" За да я довършиш, натисни „Провери“ и копирай отново с презаписване."));
        }
    }, CancellationToken.None);

    [GeneratedRegex(@",\n  CONSTRAINT [^\n]*?(?=,\n|\n\))")]
    private static partial Regex Constraint();

    [GeneratedRegex("'([^']*)'$")]
    private static partial Regex Quoted();
}
