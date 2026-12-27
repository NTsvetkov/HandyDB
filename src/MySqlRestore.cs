using System.Globalization;
using System.Text;
using MySqlConnector;

namespace HandyDb;

/// <summary>Какво ще стане в избраната база. Problem е причината връщането да не може да започне.</summary>
internal sealed record RestorePlan(string Schema, bool NewDatabase, IReadOnlyList<string> Replaced, IReadOnlyList<string> Added,
    IReadOnlyList<string> Created, IReadOnlyList<string> Lost, IReadOnlySet<string> Tables, string? Problem)
{
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Нарушените връзки, с които човекът се е съгласил, както ги е видял. За всяка друга се пита отново.</summary>
    public IReadOnlyCollection<string> AcceptedBroken { get; init; } = [];
}

internal sealed record RestoreResult(int Statements, IReadOnlyList<string> Warnings);

internal sealed partial class MySqlBrowser
{
    public override SqlFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token) => SqlFile.Scan(path, progress, token);

    /// <summary>Сравнява файла с наличното в базата, без да променя нищо.</summary>
    public override async Task<RestorePlan> PlanRestoreAsync(SqlFile file, string schema, CancellationToken cancellationToken)
    {
        RequireWrites();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenTransferAsync(null, TransferMode, linked.Token);
        Task<List<string?[]>> Read(string sql) => ReadAsync(connection, sql, linked.Token, ("@schema", schema));

        var settings = (await Read("SELECT @@lower_case_table_names, @@max_allowed_packet"))[0];
        var names = settings[0] == "0" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var found = (await Read("SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @schema"))
            .Any(row => names.Equals(row[0], schema));
        var tables = new Dictionary<string, (string Kind, string Rows)>(names);
        foreach (var row in await Read("SELECT TABLE_NAME, TABLE_TYPE, TABLE_ROWS FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema"))
            tables[row[0]!] = row[1] == "VIEW" ? ("VIEW", Tr("изглед"))
                : ("TABLE", Tr($"таблица, ≈ {(long.TryParse(row[2], CultureInfo.InvariantCulture, out var rows) ? rows : 0):N0} реда"));
        var others = (await Read("""
            SELECT ROUTINE_TYPE, ROUTINE_NAME, '' FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @schema
            UNION ALL SELECT 'TRIGGER', TRIGGER_NAME, EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @schema
            """)).Select(row => (Kind: row[0]!, Name: row[1]!, Table: row[2]!)).ToArray();

        List<string> replaced = [], added = [], created = [], problems = [];
        var touched = new HashSet<string>(names);
        foreach (var item in file.Objects)
        {
            var label = Label(item.Created ?? item.Kind, item.Name);
            string? kind;
            if (item.Kind == "TABLE")
            {
                var exists = tables.TryGetValue(item.Name, out var existing);
                kind = exists ? existing.Kind : null;
                label = exists ? $"{item.Name} ({existing.Rows})" : label;
                touched.Add(item.Name);
            }
            else
                kind = others.Any(other => other.Kind == item.Kind && other.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)) ? item.Kind : null;

            if (kind is null)
            {
                if (item.Created is not null)
                    created.Add(label);
                else if (item.HasRows)
                    problems.Add(Tr($"Файлът попълва {item.Name}, но такава таблица няма нито в него, нито в „{schema}“."));
            }
            else if (item.DroppedFirst.Contains(kind))
                replaced.Add(label);
            else if (item.Created is null || item.Tolerant)
                added.Add(label);
            else
                problems.Add(kind == item.Created
                    ? Tr($"{label} вече съществува, а файлът не съдържа команда, която да я замени. Избери нова база.")
                    : Tr($"{item.Name} е от друг вид в „{schema}“: там е {(kind == "VIEW" ? Tr("изглед") : Tr("таблица"))}. Избери друга база."));
        }
        // Тригерите изчезват заедно с таблицата, дори файлът да не ги съдържа.
        var dropped = file.Objects.Where(item => item.Kind == "TABLE" && item.DroppedFirst.Contains("TABLE")).Select(item => item.Name).ToHashSet(names);
        var lost = others.Where(other => other.Kind == "TRIGGER" && dropped.Contains(other.Table) &&
            !file.Objects.Any(item => item.Kind == "TRIGGER" && item.Name.Equals(other.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(other => Tr($"тригер {other.Name} ({other.Table})")).ToArray();

        // Командата пътува с един байт повече от текста си.
        if (long.TryParse(settings[1], CultureInfo.InvariantCulture, out var packet) && file.LargestStatement + 1 > packet)
            problems.Insert(0, Tr($"Командата на ред {file.LargestLine} е {Size(file.LargestStatement)}, а сървърът приема до {Size(packet)}. " +
                $"Увеличи max_allowed_packet в настройките му и се свържи отново."));
        List<string> unknown = [];
        foreach (var (name, line) in file.Collations)
        {
            try
            {
                // Пита се сървърът, защото MariaDB приема и имена, които не показва в списъка си.
                await ExecuteAsync(connection, $"SELECT '' COLLATE {name}", linked.Token);
            }
            catch (MySqlException error) when (error.ErrorCode == MySqlErrorCode.UnknownCollation)
            {
                unknown.Add(Tr($"{name} (ред {line})"));
            }
            catch (MySqlException error) when (error.ErrorCode == MySqlErrorCode.CollationCharsetMismatch)
            {
                // Подредбата е позната, но е за друга кодировка от тази на връзката.
            }
        }
        if (unknown.Count > 0)
            problems.Insert(0, Tr($"Файлът ползва подредба, която този сървър не познава: {Some(unknown)}. Върни го на сървър, който я познава, " +
                $"или я замени в копие на файла, например с utf8mb4_unicode_ci за utf8mb4."));
        return new RestorePlan(schema, !found, replaced, added, created, lost, touched,
            problems.Count == 0 ? null : string.Join(" ", problems.Take(3)) + (problems.Count > 3 ? Tr($" Има и още {problems.Count - 3} причини.") : ""));

        static string Label(string kind, string name) => kind switch
        {
            "VIEW" => Tr($"{name} (изглед)"), "TRIGGER" => Tr($"{name} (тригер)"), "PROCEDURE" => Tr($"{name} (процедура)"),
            "FUNCTION" => Tr($"{name} (функция)"), _ => name
        };
    }

    /// <summary>Изпълнява прегледания файл. Базата се създава, ако я няма.</summary>
    public override Task<RestoreResult> RestoreAsync(SqlFile file, RestorePlan plan, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        RequireWrites();
        if (plan.Problem is not null)
            throw new InvalidOperationException(plan.Problem);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        var current = await PlanRestoreAsync(file, plan.Schema, token);
        // Броят на редовете е приблизителен и се мени сам, затова се сравняват само имената.
        static IEnumerable<string> Names(IEnumerable<string> labels) => labels.Select(label => label.Split(" (")[0]).Order();
        if (!file.IsSame() || current.Problem is not null || current.NewDatabase != plan.NewDatabase || !Names(current.Replaced).SequenceEqual(Names(plan.Replaced)) ||
            !Names(current.Added).SequenceEqual(Names(plan.Added)) || !Names(current.Lost).SequenceEqual(Names(plan.Lost)))
            throw new InvalidOperationException(Tr("Файлът или базата са променени след прегледа. Нищо не е изпълнено. Избери файла отново."));

        await using var check = new LinkCheck(this);
        if (!plan.NewDatabase)
        {
            await CheckRestoreAsync(file, plan.Schema, check, progress, token);
            BrokenLinksException.Require(check.Broken, plan.AcceptedBroken);
        }
        if (plan.NewDatabase)
        {
            var known = file.Collation.Length > 0 && (await CollationsAsync()).Contains(file.Collation);
            await using var server = await OpenTransferAsync(null, TransferMode, token);
            await ExecuteAsync(server, $"CREATE DATABASE {Quote(plan.Schema)}{(known ? $" COLLATE {file.Collation}" : "")}", token);
        }

        await using var connection = await OpenTransferAsync(plan.Schema, TransferMode, token);
        List<string> warnings = [];
        var last = "";
        var inserting = false;
        connection.InfoMessage += (_, e) =>
        {
            // При запис предупреждение значи, че сървърът е подменил стойност.
            if (inserting && warnings.Count < 20)
                warnings.AddRange(e.Errors.Where(error => error.Level != "Note").Take(3).Select(error => $"{last}: {error.Message}"));
        };
        var done = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var reader = new SqlFileReader(file.Path);
        try
        {
            while (reader.Next() is { } statement)
            {
                token.ThrowIfCancellationRequested();
                var target = SqlFile.Target(statement);
                if (target is { } known)
                    last = known.Name;
                inserting = target?.Action is "INSERT" or "REPLACE";
                if (clock.ElapsedMilliseconds > 100 || target?.Action == "DROP")
                {
                    progress.Report(new(last, reader.Fraction));
                    clock.Restart();
                }
                try
                {
                    if (target is { Action: "DROP", Kind: "TABLE" } old)
                        await DropLinkedAsync(connection, check, plan.Schema, old.Name, plan.AcceptedBroken, statement.Text, token);
                    else
                        await ExecuteAsync(connection, statement.Text, token);
                }
                catch (Exception error) when (error is MySqlException or InvalidOperationException && !token.IsCancellationRequested)
                {
                    throw new InvalidOperationException(Tr($"Връщането спря на ред {statement.Line} от файла{(last.Length > 0 ? Tr($", при {last}") : "")}: {error.Message} ") +
                        Partial(), error);
                }
                done++;
            }
        }
        catch (Exception error) when (error is OperationCanceledException || token.IsCancellationRequested && error is MySqlException)
        {
            throw new OperationCanceledException(Tr("Връщането е прекъснато. ") + Partial(), error);
        }
        warnings.AddRange(await LeftOrphansAsync(connection, file, plan.Schema, token));
        return new RestoreResult(done, warnings);

        string Partial() => done == 0 ? plan.NewDatabase ? Tr($"Базата „{plan.Schema}“ е създадена, но е празна.") : Tr("Нищо не е променено.")
            : Tr($"Изпълненото дотук остава в „{plan.Schema}“{(last.Length > 0 ? Tr($", а {last} може да е непълна") : "")}. Пусни връщането отново, за да я довършиш.");
    }, CancellationToken.None);
}
