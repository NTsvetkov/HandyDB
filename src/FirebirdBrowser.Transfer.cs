using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;

namespace HandyDb;

// Копие в .sql и връщане. В нова таблица може да се пише чак след потвърждаване, затова връщането е на три части:
// таблиците и кодът са една транзакция, редовете са втора, а индексите, ключовете и тригерите се добавят един по един.
internal sealed partial class FirebirdBrowser
{
    // Firebird 2.5 приема команда до 64 KB. Над толкова знака стойностите се подават отделно от нея.
    private const int BatchBytes = 30_000, LongValue = 500;

    public override string? NameProblem(string name) => name == database ? null : Tr($"Връзката е само към базата {database}. За друга база направи нова връзка.");

    public override Task<BackupPlan> PlanBackupAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken) =>
        UseAsync(async (connection, transaction, token) => (await DumpAsync(connection, transaction, names, token)).Plan(schema, names, facts!), cancellationToken, 0, snapshot: true);

    /// <summary>Записва таблиците или цялата база към един момент. Файлът се появява на мястото си чак когато е пълен.</summary>
    public override Task<BackupResult> BackupAsync(string schema, IReadOnlyList<string>? names, string path, IProgress<TransferProgress> progress, CancellationToken cancellationToken) =>
        UseAsync(async (connection, transaction, token) =>
        {
            var dump = await DumpAsync(connection, transaction, names, token);
            long rows = 0;
            await CsvExport.WriteAsync(path, async writer =>
            {
                static string OneLine(string text) => text.ReplaceLineEndings(" ");
                await writer.WriteAsync($"""
                    {FirebirdFile.Header}
                    -- База: {OneLine(schema + (names is null ? "" : $", само {MySqlBrowser.Some(names)}"))}
                    -- Firebird: {facts!.Version}
                    -- Дата: {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}
                    {SqlFile.CollationPrefix}{facts.Default}
                    -- Извън Handy DB се изпълнява в празна база с isql -ch UTF8 -i файл.sql база

                    SET SQL DIALECT 3;
                    SET NAMES UTF8;

                    """.ReplaceLineEndings("\n"));
                rows = await PlayAsync(dump, async step =>
                {
                    // В кода на процедурите има точка и запетая.
                    if (step.Kind is not ("PROCEDURE" or "FUNCTION" or "PACKAGE" or "PACKAGE BODY" or "TRIGGER"))
                    {
                        await writer.WriteAsync(End(step.Sql, ";"));
                        return;
                    }
                    var term = "^";
                    while (step.Sql.Contains(term))
                        term += "^";
                    await writer.WriteAsync($"SET TERM {term} ;\n{End(step.Sql, term)}SET TERM ; {term}\n");
                }, async (source, report) =>
                {
                    // isql вижда новата таблица чак след COMMIT.
                    await writer.WriteAsync("COMMIT;\n");
                    long count = 0;
                    await ReadRowsAsync(connection, transaction, source, async values =>
                    {
                        await writer.WriteAsync(source.Insert + string.Join(", ", values.Select(value => value.Literal)) + ");\n");
                        report(++count);
                    }, token);
                    return count;
                }, progress, token);
                await writer.WriteAsync($"COMMIT;\n{SqlFile.Footer}\n");
                progress.Report(new(Tr("Довършване на файла…"), 1));
            }, bom: false, newLine: "\n");
            return new BackupResult(dump.Tables.Count, rows, dump.Views.Count, dump.Functions.Count + dump.Procedures.Count, dump.Triggers.Count, dump.Notes);

            // Коментар в края на командата би скрил края ѝ.
            static string End(string sql, string term) => sql + (sql[(sql.LastIndexOf('\n') + 1)..].Contains("--") ? "\n" : "") + term + "\n";
        }, cancellationToken, 0, Tr("Копието не е направено."), snapshot: true);

    /// <summary>Подава командите една по една.</summary>
    /// <param name="rows">Прехвърля редовете на една таблица и връща броя им.</param>
    private static async Task<long> PlayAsync(Dump dump, Func<DumpStep, Task> send, Func<RowSource, Action<long>, Task<long>> rows, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var tables = dump.Steps.Where(step => step.Part == DumpPart.Rows).ToArray();
        long total = 0;
        var number = 0;
        var clock = Stopwatch.StartNew();
        foreach (var step in dump.Steps)
        {
            token.ThrowIfCancellationRequested();
            if (step.Part != DumpPart.Rows)
            {
                if (clock.ElapsedMilliseconds > 200)
                {
                    progress.Report(new(step.Part == DumpPart.Finish ? Tr($"Ключове, индекси и тригери · {step.Name}") : step.Name, step.Part == DumpPart.Finish ? 1 : 0));
                    clock.Restart();
                }
                await send(step);
                continue;
            }
            var label = tables.Length == 1 ? step.Name : Tr($"{number + 1} от {tables.Length} · {step.Name}");
            var fraction = (double)number++ / tables.Length;
            progress.Report(new(label, fraction));
            total += await rows(dump.Rows[step.Name], count =>
            {
                if (clock.ElapsedMilliseconds <= 200)
                    return;
                progress.Report(new(Tr($"{label} · {count:N0} реда"), fraction));
                clock.Restart();
            });
        }
        return total;
    }

    /// <summary>Стойност за запис. Дългите се подават като параметър Large, защото не се побират в командата.</summary>
    private readonly record struct RowValue(object? Value)
    {
        public object? Large => Value is string { Length: > LongValue } or byte[] { Length: > LongValue } ? Value : null;

        public string Literal => Value switch
        {
            null => "NULL",
            string text => FirebirdBrowser.Literal(text),
            byte[] bytes => $"x'{Convert.ToHexString(bytes)}'",
            bool flag => flag ? "TRUE" : "FALSE",
            short or int or long or decimal => ((IFormattable)Value).ToString(null, CultureInfo.InvariantCulture),
            double real => Real(real, real.ToString("R", CultureInfo.InvariantCulture)),
            float real => Real(real, ((double)real).ToString("R", CultureInfo.InvariantCulture)),
            DateTime moment => $"'{moment.ToString("yyyy-MM-dd HH:mm:ss.ffff", CultureInfo.InvariantCulture)}'",
            TimeSpan time => $"'{time.ToString(@"hh\:mm\:ss\.ffff", CultureInfo.InvariantCulture)}'",
            _ => throw new InvalidOperationException(Tr($"Стойност от вид {Value.GetType().Name} не може да се запише в .sql файл."))
        };
    }

    /// <summary>
    /// Число с плаваща запетая, което сървърът прочита до последния бит. Записаното със степен той закръгля неточно, затова се пише като точно десетично число,
    /// а когато и така не излиза същото, като цяло число по степен на двойката.
    /// </summary>
    internal static string Real(double value, string text)
    {
        if (value == 0)
            return "0";
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact) && exact.Scale <= 18 && Math.Abs(exact) < 1_000_000_000_000_000_000m)
        {
            var digits = Math.Abs(exact);
            for (var i = 0; i < exact.Scale && digits < 1_000_000_000_000_000_000m; i++)
                digits *= 10;
            if (digits < 1_000_000_000_000_000_000m && (double)(long)digits / Math.Pow(10, exact.Scale) == Math.Abs(value))
                return exact.ToString(CultureInfo.InvariantCulture);
        }
        var bits = BitConverter.DoubleToInt64Bits(value);
        var power = (int)(bits >> 52 & 0x7FF);
        var whole = bits & 0xFFFFFFFFFFFFF | (power == 0 ? 0 : 1L << 52);
        power = Math.Max(power, 1) - 1075;
        while ((whole & 1) == 0)
            (whole, power) = (whole >> 1, power + 1);
        return $"{(value < 0 ? "-" : "")}{whole}*POWER(2e0,{power})";
    }

    private static async Task ReadRowsAsync(FbConnection connection, FbTransaction transaction, RowSource source, Func<RowValue[], Task> write, CancellationToken token)
    {
        await using var command = Command(connection, transaction, source.Select);
        command.FetchSize = 1000;
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        var columns = source.Columns;
        while (await reader.ReadAsync(token))
        {
            var values = new RowValue[columns.Length];
            for (var i = 0; i < columns.Length; i++)
            {
                var place = Array.IndexOf(source.Blobs, i) is var blob and >= 0 && !reader.IsDBNull(columns.Length + blob) ? columns.Length + blob : i;
                if (reader.IsDBNull(place))
                    continue;
                var (name, type, raw) = columns[i];
                var value = reader.GetValue(place);
                var fixedLength = type.StartsWith("CHAR(", StringComparison.Ordinal);
                if (raw && value is byte[] bytes)
                    value = Decode(bytes) ?? (object)bytes;
                // Сървърът сам допълва CHAR с интервали.
                if (value is string text)
                    value = fixedLength ? text.TrimEnd(' ') : text;
                else if (value is DateTime day && type == "DATE")
                    value = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                else if (value is double number && !double.IsFinite(number) || value is float small && !float.IsFinite(small))
                    throw new InvalidOperationException(Tr($"{source.Name}.{name} съдържа безкрайност или невалидно число, което не може да се пренесе."));
                values[i] = new RowValue(value);
            }
            await write(values);
        }
    }

    public override SqlFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token) => FirebirdFile.Scan(path, progress, token);

    /// <param name="Kind">TABLE, VIEW, PROCEDURE, FUNCTION, PACKAGE, DOMAIN, SEQUENCE, EXCEPTION или EXTERNAL FUNCTION.</param>
    private readonly record struct Item(string Kind, string Name);

    private static int[] TypesOf(string kind) => kind switch
    {
        "TABLE" => [TableType], "VIEW" => [TableType, ViewType], "PROCEDURE" => [ProcedureType], "FUNCTION" => [FunctionType], "PACKAGE" => [PackageType, PackageBodyType], _ => []
    };

    private async Task<HashSet<Item>> ExistingAsync(FbConnection connection, FbTransaction transaction, CancellationToken token)
    {
        const string user = "COALESCE(RDB$SYSTEM_FLAG, 0) = 0";
        var modern = facts!.Version >= 3;
        List<string> parts =
        [
            $"SELECT CASE WHEN RDB$VIEW_BLR IS NULL THEN 'TABLE' ELSE 'VIEW' END, RDB$RELATION_NAME FROM RDB$RELATIONS WHERE {user}",
            $"SELECT 'PROCEDURE', RDB$PROCEDURE_NAME FROM RDB$PROCEDURES WHERE {user}{(modern ? " AND RDB$PACKAGE_NAME IS NULL" : "")}",
            modern ? $"SELECT CASE WHEN RDB$LEGACY_FLAG = 1 THEN 'EXTERNAL FUNCTION' ELSE 'FUNCTION' END, RDB$FUNCTION_NAME FROM RDB$FUNCTIONS WHERE {user} AND RDB$PACKAGE_NAME IS NULL"
                : $"SELECT 'EXTERNAL FUNCTION', RDB$FUNCTION_NAME FROM RDB$FUNCTIONS WHERE {user}",
            $"SELECT 'SEQUENCE', RDB$GENERATOR_NAME FROM RDB$GENERATORS WHERE {user}",
            $"SELECT 'EXCEPTION', RDB$EXCEPTION_NAME FROM RDB$EXCEPTIONS WHERE {user}",
            $"SELECT 'DOMAIN', RDB$FIELD_NAME FROM RDB$FIELDS WHERE {user} AND RDB$FIELD_NAME NOT STARTING WITH 'RDB$'"
        ];
        if (modern)
            parts.Add($"SELECT 'PACKAGE', RDB$PACKAGE_NAME FROM RDB$PACKAGES WHERE {user}");
        HashSet<Item> found = [];
        foreach (var sql in parts)
            found.UnionWith(await ReadAsync(connection, transaction, sql, reader => new Item(Word(reader, 0), Word(reader, 1)), token));
        return found;
    }

    /// <summary>
    /// Какво трябва да се изтрие, за да се създадат таблиците наново: те самите и процедурите от новото, които ги ползват.
    /// Това, което остава и не позволява изтриването, е в Outside.
    /// </summary>
    private async Task<(List<Item> Dropped, List<string> Outside, List<string> Triggers)> ReplaceAsync(FbConnection connection, FbTransaction transaction, IEnumerable<Item> replaced, IReadOnlySet<Item> coming, IReadOnlySet<Item> there, CancellationToken token)
    {
        var dropped = replaced.ToHashSet();
        List<string> outside = [];
        if (dropped.Count == 0)
            return ([], [], []);
        var depends = await DependsAsync(connection, transaction, token);
        var triggers = (await ReadAsync(connection, transaction, "SELECT RDB$TRIGGER_NAME, RDB$RELATION_NAME FROM RDB$TRIGGERS WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0", reader => (Name: Word(reader, 0), Table: reader.IsDBNull(1) ? "" : Word(reader, 1)), token))
            .ToDictionary(item => item.Name, item => item.Table);
        var computed = (await ReadAsync(connection, transaction, "SELECT RDB$FIELD_SOURCE, RDB$RELATION_NAME FROM RDB$RELATION_FIELDS WHERE RDB$FIELD_SOURCE STARTING WITH 'RDB$'", reader => (Source: Word(reader, 0), Table: Word(reader, 1)), token))
            .GroupBy(item => item.Source).ToDictionary(group => group.Key, group => group.First().Table);
        bool IsDropped(string table) => dropped.Contains(new("TABLE", table)) || dropped.Contains(new("VIEW", table));
        for (var before = 0; before < dropped.Count;)
        {
            before = dropped.Count;
            outside.Clear();
            foreach (var use in depends.Where(use => dropped.Any(item => item.Name == use.To && TypesOf(item.Kind).Contains(use.ToType))))
            {
                var user = use.FromType switch { ViewType => new Item("VIEW", use.From), ProcedureType => new("PROCEDURE", use.From), FunctionType => new("FUNCTION", use.From), PackageType or PackageBodyType => new("PACKAGE", use.From), _ => default };
                if (user.Kind is null)
                {
                    if (use.FromType == TriggerType && triggers.TryGetValue(use.From, out var owner) && !IsDropped(owner))
                        outside.Add(Tr($"тригерът {use.From}{(owner.Length > 0 ? Tr($" на {owner}") : "")}"));
                    else if (use.FromType == ComputedType && computed.TryGetValue(use.From, out var table) && !IsDropped(table))
                        outside.Add(Tr($"изчислима колона в {table}"));
                }
                else if (coming.Contains(user) && there.Contains(user))
                    dropped.Add(user);
                else if (there.Contains(user))
                    outside.Add($"{DependentWord(use.FromType)} {use.From}");
            }
        }
        outside.AddRange((await ForeignAsync(connection, transaction, token)).Where(key => IsDropped(key.To) && !IsDropped(key.From)).Select(key => Tr($"външният ключ {key.Name} на {key.From}")));
        return ([.. dropped], outside.Distinct().ToList(), triggers.Where(item => item.Value.Length > 0 && IsDropped(item.Value)).Select(item => item.Key).ToList());
    }

    private static Task<List<(string Name, string From, string To)>> ForeignAsync(FbConnection connection, FbTransaction transaction, CancellationToken token) => ReadAsync(connection, transaction, """
        SELECT k.RDB$CONSTRAINT_NAME, k.RDB$RELATION_NAME, p.RDB$RELATION_NAME FROM RDB$REF_CONSTRAINTS r
        JOIN RDB$RELATION_CONSTRAINTS k ON k.RDB$CONSTRAINT_NAME = r.RDB$CONSTRAINT_NAME JOIN RDB$RELATION_CONSTRAINTS p ON p.RDB$CONSTRAINT_NAME = r.RDB$CONST_NAME_UQ ORDER BY 2, 1
        """, reader => (Word(reader, 0), Word(reader, 1), Word(reader, 2)), token);

    /// <summary>Командите за изтриване. Взаимните зависимости не пречат, стига всичко да е в една транзакция.</summary>
    private static async Task<List<string>> DropSqlAsync(FbConnection connection, FbTransaction transaction, IReadOnlyCollection<Item> items, CancellationToken token)
    {
        if (items.Count == 0)
            return [];
        var tables = items.Where(item => item.Kind == "TABLE").Select(item => item.Name).ToHashSet();
        var statements = (await ForeignAsync(connection, transaction, token)).Where(key => tables.Contains(key.From)).Select(key => $"ALTER TABLE {Quote(key.From)} DROP CONSTRAINT {Quote(key.Name)}").ToList();
        void Add(params string[] kinds) => statements.AddRange(items.Where(item => kinds.Contains(item.Kind)).Select(item => $"DROP {item.Kind} {Quote(item.Name)}"));
        // Сървърът чете кода на изгледа, докато го трие, затова изгледите са преди процедурите.
        var between = (await DependsAsync(connection, transaction, token)).Where(use => use.FromType == ViewType && use.From != use.To).ToLookup(use => use.To, use => use.From);
        var waiting = items.Where(item => item.Kind == "VIEW").Select(item => item.Name).ToList();
        while (waiting.Count > 0)
        {
            var next = Math.Max(0, waiting.FindIndex(name => !between[name].Any(waiting.Contains)));
            statements.Add($"DROP VIEW {Quote(waiting[next])}");
            waiting.RemoveAt(next);
        }
        Add("PACKAGE", "PROCEDURE", "FUNCTION");
        Add("TABLE");
        Add("EXTERNAL FUNCTION", "EXCEPTION", "SEQUENCE", "DOMAIN");
        return statements;
    }

    /// <summary>Сравнява файла с наличното в базата, без да променя нищо.</summary>
    public override Task<RestorePlan> PlanRestoreAsync(SqlFile file, string schema, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, transaction, token) => (await PlanRestoreAsync(connection, transaction, (FirebirdFile)file, token)).Plan, cancellationToken, 0);
    }

    private async Task<(RestorePlan Plan, HashSet<Item> There, List<Item> Dropped)> PlanRestoreAsync(FbConnection connection, FbTransaction transaction, FirebirdFile file, CancellationToken token)
    {
        var there = await ExistingAsync(connection, transaction, token);
        List<string> problems = [], replaced = [], added = [], created = [], kept = [];
        List<Item> renewed = [];
        foreach (var item in file.Objects)
        {
            var kind = there.Contains(new("VIEW", item.Name)) && item.Kind == "TABLE" ? "VIEW" : item.Kind;
            var exists = there.Contains(new(kind, item.Name));
            var label = Label(exists ? kind : item.Created ?? kind, item.Name);
            if (!exists)
            {
                if (item.Created is not null)
                    created.Add(label);
                else if (item.DroppedFirst.Count == 0)
                    problems.Add(Tr($"Файлът променя {item.Name}, но такава таблица няма нито в него, нито в базата."));
            }
            else if (item.Tolerant)
                kept.Add(label);
            else if (item.DroppedFirst.Contains(kind))
            {
                replaced.Add(label);
                if (item.Kind == "TABLE")
                    renewed.Add(new(kind, item.Name));
            }
            else if (item.DroppedFirst.Count > 0)
                problems.Add(Tr($"{item.Name} е от друг вид в базата."));
            else if (item.Created is null)
                added.Add(label);
            else
                problems.Add(Tr($"{label} вече съществува, а в .sql файла няма команда, която да я замени. Върни файла в празна база."));
        }
        var coming = file.Objects.Where(item => item.Created is not null).Select(item => new Item(item.Created!, item.Name)).ToHashSet();
        var (dropped, outside, triggers) = await ReplaceAsync(connection, transaction, renewed, coming, there, token);
        if (outside.Count > 0)
            problems.Add(Tr($"Извън файла има обекти, които не позволяват да се презапише всичко: {MySqlBrowser.Some(outside)}. Върни файла в празна база."));
        List<string> notes = [];
        if (kept.Count > 0)
            notes.Add(Tr($"Вече ги има и остават както са: {MySqlBrowser.Some(kept)}."));
        if (file.HasOwners)
            notes.Add(Tr("Потребителите и правата от файла не се прилагат."));
        if (OwnCharset(file.Collation, Cyrillic) is { } charset)
            notes.Add(OtherCharset(file.Collation, charset));
        return (new RestorePlan(database, false, replaced, added, created, triggers.Where(name => !file.Triggers.Contains(name)).Select(name => Tr($"тригер {name}")).ToArray(),
            file.Objects.Where(item => item.Kind == "TABLE").Select(item => item.Name).ToHashSet(), problems.Count == 0 ? null : MySqlBrowser.Some(problems, 3)) { Notes = notes }, there, dropped);
    }

    /// <summary>
    /// Кодировката, която трябва да се напише при текстовете без своя, когато тази база е с друга. Иначе те биха минали в нейната, а в UTF8
    /// всеки знак се брои за 4 байта и дългите колони и индекси надхвърлят границите на Firebird.
    /// </summary>
    /// <param name="reading">С каква кодировка са прочетени текстовете, ако базата няма записана.</param>
    private string? OwnCharset(string from, string reading) => from.Length == 0 || from == facts!.Default ? null : (from == "NONE" ? reading : from) is var own && own != facts!.Default ? own : null;

    private string OtherCharset(string from, string own) => Tr($"Копието е от база с кодировка {from}, а тази е {facts!.Default}. Текстовите колони ще са с кодировка {own}, за да запазят дължината си.");

    private static string Label(string kind, string name) => kind switch
    {
        "TABLE" => name, "VIEW" => Tr($"{name} (изглед)"), "PROCEDURE" => Tr($"{name} (процедура)"), "FUNCTION" => Tr($"{name} (функция)"), "PACKAGE" => Tr($"{name} (пакет)"), "DOMAIN" => Tr($"{name} (домейн)"),
        "SEQUENCE" => Tr($"{name} (генератор)"), "EXCEPTION" => Tr($"{name} (изключение)"), _ => Tr($"{name} (външна функция)")
    };

    public override async Task<RestoreResult> RestoreAsync(SqlFile file, RestorePlan plan, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        if (plan.Problem is not null)
            throw new InvalidOperationException(plan.Problem);
        RequireWrites();
        List<string> warnings = [];
        var done = 0;
        await FillAsync(Tr("Връщането"), async (connection, transaction, token) =>
        {
            var (current, there, dropped) = await PlanRestoreAsync(connection, transaction, (FirebirdFile)file, token);
            if (!file.IsSame() || current.Problem is not null || !current.Replaced.SequenceEqual(plan.Replaced) || !current.Added.SequenceEqual(plan.Added) ||
                !current.Created.SequenceEqual(plan.Created) || !current.Lost.SequenceEqual(plan.Lost))
                throw new InvalidOperationException(Tr("Файлът или базата са променени след прегледа. Нищо не е изпълнено. Избери файла отново."));
            return new Filler(this, connection, transaction, there, dropped, current.Replaced.Count + current.Added.Count > 0, warnings, OwnCharset(file.Collation, Cyrillic), token);
        }, async (filler, token) =>
        {
            var clock = Stopwatch.StartNew();
            using var reader = new FirebirdFileReader(file.Path);
            var last = "";
            while (reader.Next() is { } statement)
            {
                token.ThrowIfCancellationRequested();
                var command = FirebirdFile.Read(statement);
                if (command.Action == FileAction.Skip)
                    continue;
                last = command.Name.Length > 0 ? command.Name : last;
                filler.Place = Tr($"Грешка на ред {statement.Line} от файла{(last.Length > 0 ? Tr($", при {last}") : "")}");
                if (command.Action == FileAction.Insert)
                    await filler.InsertAsync(command.Name, statement.Text, filler.Place);
                else
                    await filler.RunAsync(command, statement.Text);
                done++;
                if (clock.ElapsedMilliseconds <= 100)
                    continue;
                progress.Report(new(last, reader.Fraction));
                clock.Restart();
            }
        }, cancellationToken);
        return new RestoreResult(done, warnings);
    }

    /// <summary>
    /// Изпълнява работата в получателя. Ако спре по средата, а нищо налично не е пипано, създаденото се изтрива.
    /// </summary>
    private async Task FillAsync(string what, Func<FbConnection, FbTransaction, CancellationToken, Task<Filler>> prepare, Func<Filler, CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        Filler? filler = null;
        try
        {
            await UseAsync(async (connection, transaction, token) =>
            {
                filler = await prepare(connection, transaction, token);
                await using var closing = filler;
                await filler.StartAsync();
                await work(filler, token);
                await filler.FinishAsync();
                return true;
            }, cancellationToken, 0, "");
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException && filler is not null)
        {
            var ending = !filler.Committed ? Tr("Нищо в базата не е променено.")
                : filler.Changes ? Tr("Част от промените вече са записани: новите таблици са създадени, но може да са празни или непълни. Поправи причината и опитай пак.")
                : await CleanAsync(filler) ? Tr("Създаденото дотук е изтрито и базата е каквато беше.") : Tr("Създаденото дотук остана в базата, защото не можа да се изтрие.");
            var text = Tr($"{what} спря. {error.Message.TrimEnd().TrimEnd('.')}. {ending}");
            throw error is OperationCanceledException cancelled ? new OperationCanceledException(Tr($"Прекъснато. {ending}"), error, cancelled.CancellationToken) : new InvalidOperationException(text, error);
        }
    }

    private async Task<bool> CleanAsync(Filler filler)
    {
        try
        {
            return await UseAsync(async (connection, transaction, token) =>
            {
                var there = await ExistingAsync(connection, transaction, token);
                foreach (var sql in await DropSqlAsync(connection, transaction, filler.Created.Where(there.Contains).ToArray(), token))
                {
                    await using var command = Command(connection, transaction, sql);
                    await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                }
                await transaction.CommitAsync(CancellationToken.None);
                return true;
            }, default, 60, "");
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or FbException)
        {
            return false;
        }
    }

    /// <summary>Създава и пълни таблиците в получателя.</summary>
    private sealed partial class Filler(FirebirdBrowser browser, FbConnection connection, FbTransaction transaction, HashSet<Item> there, IReadOnlyList<Item> dropped, bool changes, List<string> warnings,
        string? charset, CancellationToken token) : IAsyncDisposable
    {
        private readonly Facts known = browser.facts!;
        private readonly HashSet<string> failed = [];
        private readonly Dictionary<string, bool[]> blobs = [];
        private readonly List<(string Sql, string Place)> batch = [];
        private readonly FbTransaction first = transaction;
        private FbTransaction? current;
        private List<string> access = [];
        private HashSet<string> taken = [];
        private int batchBytes, batchLimit = BatchBytes;
        // Структура, която още не е потвърдена, и редове, които още не са потвърдени.
        private bool defined, filled;

        /// <summary>Нещо вече е записано в базата за постоянно.</summary>
        public bool Committed { get; private set; }
        /// <summary>Променя се и нещо, което го е имало.</summary>
        public bool Changes => changes;
        public List<Item> Created { get; } = [];
        /// <summary>Какво да пише пред грешката.</summary>
        public string Place { get; set; } = "";
        public int Views { get; private set; }
        public int Triggers { get; private set; }
        public int Routines { get; private set; }

        public ValueTask DisposeAsync() => current is not null && current != first ? current.DisposeAsync() : default;

        public async Task StartAsync()
        {
            current = first;
            await DropAsync();
            taken = (await ReadAsync(connection, first, "SELECT RDB$TRIGGER_NAME FROM RDB$TRIGGERS WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0", reader => Word(reader, 0), token)).ToHashSet();
        }

        private async Task DropAsync()
        {
            if (dropped.Count == 0)
                return;
            Place = Tr("Старите таблици не могат да се презапишат");
            access = await GrantsAsync(connection, first, dropped, token);
            var gone = dropped.ToList();
            // Процедура не може да се изтрие и да се създаде пак в същата транзакция, затова само се изпразва.
            if (gone.Any(item => item.Kind is "PROCEDURE" or "FUNCTION"))
            {
                var empty = (await browser.DumpAsync(connection, first, null, token)).Empty;
                foreach (var item in gone.Where(empty.ContainsKey).ToArray())
                {
                    await ExecuteAsync(empty[item]);
                    gone.Remove(item);
                }
            }
            foreach (var sql in await DropSqlAsync(connection, first, gone, token))
                await ExecuteAsync(sql);
            there.ExceptWith(gone);
            defined = true;
        }

        public async Task RunAsync(FileCommand command, string sql)
        {
            await FlushAsync();
            if (charset is not null)
                sql = FirebirdFile.WithCharset(sql, charset);
            var item = new Item(command.Kind, command.Name);
            if (command is { Action: FileAction.Create, Kind: "EXTERNAL FUNCTION" } && known.Version >= 4 && !there.Contains(item) && FirebirdFile.BuiltIn(command.Name, sql, charset) is { } instead)
            {
                item = new("FUNCTION", command.Name);
                // Празно е, когато сървърът сам има функция с това име.
                if (instead.Length == 0 || there.Contains(item) || Created.Contains(item))
                    return;
                if (filled)
                    await CommitAsync();
                await ExecuteAsync(instead);
                defined = true;
                Created.Add(item);
                return;
            }
            if (command.Action == FileAction.Create && !command.Loose)
            {
                // Домейните, генераторите и изключенията, които ги има, остават както са.
                if (command.Tolerant && there.Contains(item))
                    return;
                if (filled)
                    await CommitAsync();
                var old = there.Contains(item);
                if (command.Kind is "TABLE" or "DOMAIN" or "SEQUENCE" or "EXCEPTION" or "EXTERNAL FUNCTION" || old)
                    await ExecuteAsync(sql);
                else if (await TryAsync(sql) is { } error)
                {
                    // Празната процедура, която вече е създадена, остава, за да работи това, което я ползва.
                    if (failed.Add($"{command.Kind} {command.Name}"))
                        warnings.Add($"{Label(command.Kind == "PACKAGE BODY" ? "PACKAGE" : command.Kind, command.Name)} {(Created.Contains(item) ? Tr("остава празна") : Tr("липсва"))}: {Explain(error)}");
                    return;
                }
                defined = true;
                if (!old && command.Kind != "PACKAGE BODY" && !Created.Contains(item))
                {
                    Created.Add(item);
                    Views += command.Kind == "VIEW" ? 1 : 0;
                }
                if (command.Kind is "PROCEDURE" or "FUNCTION" && Created.Contains(item) && counted.Add(item))
                    Routines++;
                return;
            }
            if (command.Action == FileAction.Drop)
            {
                // Изтритото преди началото вече го няма.
                if (!there.Contains(item) && !Created.Contains(item))
                    return;
                if (filled)
                    await CommitAsync();
                await ExecuteAsync(sql);
                there.Remove(item);
                Created.Remove(item);
                defined = true;
                return;
            }
            if (!command.Loose)
            {
                if (filled)
                    await CommitAsync();
                await ExecuteAsync(sql);
                defined = true;
                return;
            }
            // Имената на тригерите са общи за цялата база.
            if (command.Kind == "TRIGGER" && command.Action == FileAction.Create && taken.Contains(command.Name))
            {
                warnings.Add(Tr($"Тригерът {command.Name} не е създаден, защото там вече има такъв за друга таблица или за цялата база."));
                return;
            }
            // Оттук нататък таблиците вече са пълни. Това, което не може да се добави, само се отбелязва.
            await CommitAsync();
            if (command.Kind == "NUMBER" && there.Contains(new("SEQUENCE", command.Name)))
            {
                // Генератор, който го е имало, само се мести напред, за да не повтори номер в друга таблица.
                var now = (await ReadAsync(connection, await BeginAsync(), $"SELECT GEN_ID({Quote(command.Name)}, 0) FROM RDB$DATABASE", reader => reader.GetInt64(0), token)).Single();
                if (long.Parse(LastNumber().Match(sql).Value, CultureInfo.InvariantCulture) <= now)
                    return;
            }
            try
            {
                await using (var run = Command(connection, await BeginAsync(), sql))
                    await run.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                await current!.CommitAsync(token);
                await EndAsync();
                Triggers += command.Kind == "TRIGGER" ? 1 : 0;
            }
            catch (FbException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
            {
                await RollbackAsync();
                warnings.Add(Tr($"Не е изпълнено: {Short(sql)}. Причина: {Explain(error)}"));
            }
        }

        private readonly HashSet<Item> counted = [];

        private static string Short(string sql) => Regex.Replace(sql, @"\s+", " ") is { Length: > 120 } text ? text[..120] + "…" : Regex.Replace(sql, @"\s+", " ");

        /// <summary>Ред от файл. Дългите стойности за BLOB се вадят от командата и се подават отделно.</summary>
        public async Task InsertAsync(string table, string sql, string place)
        {
            if (sql.Length > LongValue && await LiftAsync(table, sql) is { } lifted)
                await InsertAsync(lifted.Sql, lifted.Values, place);
            else
                await InsertAsync(sql, [], place);
        }

        /// <param name="large">Стойностите на параметрите @p0, @p1…</param>
        public async Task InsertAsync(string sql, IReadOnlyList<object> large, string place)
        {
            if (defined)
                await CommitAsync();
            CheckText(sql);
            var bytes = Encoding.UTF8.GetByteCount(sql) + 2;
            if (large.Count > 0 || bytes > batchLimit)
            {
                await FlushAsync();
                Place = place;
                foreach (var text in large.OfType<string>())
                    CheckText(text);
                await ExecuteAsync(sql, large);
                filled = true;
                return;
            }
            if (batchBytes + bytes > batchLimit || batch.Count >= 200)
                await FlushAsync();
            batch.Add((sql, place));
            batchBytes += bytes;
        }

        /// <summary>Записва събраните редове наведнъж. Ако не стане, ги повтаря един по един, за да се види кой е виновен.</summary>
        public async Task FlushAsync()
        {
            if (batch.Count == 0)
                return;
            var rows = batch.ToArray();
            batch.Clear();
            batchBytes = 0;
            filled = true;
            if (rows.Length > 1)
            {
                if (await TryAsync($"EXECUTE BLOCK AS BEGIN\n{string.Join("\n", rows.Select(row => row.Sql + ";"))}\nEND") is null)
                    return;
                batchLimit = Math.Max(2_000, batchLimit / 2);
            }
            foreach (var row in rows)
            {
                Place = row.Place;
                await ExecuteAsync(row.Sql);
            }
        }

        public async Task FinishAsync()
        {
            await FlushAsync();
            await CommitAsync();
            foreach (var sql in access)
            {
                var grant = Command(connection, await BeginAsync(), sql);
                try
                {
                    await using (grant)
                        await grant.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                    await current!.CommitAsync(token);
                    await EndAsync();
                }
                catch (FbException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
                {
                    await RollbackAsync();
                    warnings.Add(Tr($"Старото право не е върнато: {sql}. {Explain(error)}"));
                }
            }
        }

        // Драйверът мълчаливо подменя с „?“ знаците, които ги няма в кодировката на връзката.
        private void CheckText(string text)
        {
            if (known.Charset != Cyrillic || System.Text.Ascii.IsValid(text))
                return;
            var encoding = Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            try
            {
                encoding.GetByteCount(text);
            }
            catch (EncoderFallbackException error)
            {
                var sign = error.CharUnknown != 0 ? error.CharUnknown.ToString() : $"{error.CharUnknownHigh}{error.CharUnknownLow}";
                throw new InvalidOperationException(Tr($"Знакът „{sign}“ го няма в кодировката на базата (Windows-1251)."));
            }
        }

        private async Task<FbTransaction> BeginAsync() => current ??= await FirebirdBrowser.BeginAsync(connection, token, write: true);

        private async Task ExecuteAsync(string sql, IReadOnlyList<object>? large = null)
        {
            CheckText(sql);
            await using var command = Command(connection, await BeginAsync(), sql);
            command.CommandTimeout = 0;
            foreach (var (index, value) in (large ?? []).Index())
                command.Parameters.AddWithValue($"@p{index}", value);
            try
            {
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            }
            catch (FbException error) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"{Place}: {Explain(error)}", error);
            }
        }

        private async Task<FbException?> TryAsync(string sql)
        {
            CheckText(sql);
            await using var command = Command(connection, await BeginAsync(), sql);
            command.CommandTimeout = 0;
            try
            {
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                return null;
            }
            catch (FbException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
            {
                return error;
            }
        }

        private async Task CommitAsync()
        {
            if (current is null || !defined && !filled)
                return;
            try
            {
                await current.CommitAsync(token);
            }
            catch (FbException error) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException(Explain(error), error);
            }
            await EndAsync();
            Committed = true;
            defined = filled = false;
        }

        private async Task EndAsync()
        {
            if (current != first && current is not null)
                await current.DisposeAsync();
            current = null;
            Committed = true;
        }

        private async Task RollbackAsync()
        {
            try
            {
                await current!.RollbackAsync(token);
            }
            catch (Exception error) when (error is FbException or InvalidOperationException)
            {
                // Неуспешното потвърждаване може вече да е затворило транзакцията.
            }
            if (current != first && current is not null)
                await current.DisposeAsync();
            current = null;
        }

        /// <summary>Изважда дългите низове, които отиват в колона BLOB. Null, ако няма такива.</summary>
        private async Task<(string Sql, List<object> Values)?> LiftAsync(string table, string sql)
        {
            if (InsertHead().Match(sql) is not { Success: true } head)
                return null;
            List<(int Start, int Length, int Column, bool Hex)> found = [];
            var (depth, column) = (0, 0);
            for (var i = head.Length; i < sql.Length; i++)
                switch (sql[i])
                {
                    case '\'':
                        var start = i;
                        for (i++; i < sql.Length && (sql[i] != '\'' || i + 1 < sql.Length && sql[i + 1] == '\'' && ++i > 0); i++) { }
                        var hex = sql[start - 1] is 'x' or 'X';
                        // Само цяла стойност, а не част от израз.
                        if (i - start > LongValue && depth == 0 && Before(hex ? start - 2 : start - 1) is ',' or '(' && After(i + 1) is ',' or ')')
                            found.Add((hex ? start - 1 : start, i + 1 - (hex ? start - 1 : start), column, hex));
                        break;
                    case '(':
                        depth++;
                        break;
                    case ')':
                        depth--;
                        break;
                    case ',' when depth == 0:
                        column++;
                        break;
                }
            if (found.Count == 0)
                return null;
            if (defined)
                await CommitAsync();
            var names = head.Groups["columns"].Success ? ReadNames().Matches(head.Groups["columns"].Value).Select(match => match.Value[0] == '"' ? match.Value[1..^1].Replace("\"\"", "\"") : match.Value.ToUpperInvariant()).ToArray() : null;
            var key = table + "\n" + string.Join("\n", names ?? []);
            if (!blobs.TryGetValue(key, out var large))
            {
                var types = await ReadAsync(connection, await BeginAsync(), $"SELECT rf.RDB$FIELD_NAME, f.RDB$FIELD_TYPE FROM {Columns} WHERE rf.RDB$RELATION_NAME = {FirebirdBrowser.Literal(table)} ORDER BY rf.RDB$FIELD_POSITION",
                    reader => (Name: Word(reader, 0), Blob: reader.GetInt32(1) == 261), token);
                blobs[key] = large = names is null ? types.Select(type => type.Blob).ToArray() : names.Select(name => types.Any(type => type.Name == name && type.Blob)).ToArray();
            }
            var text = new StringBuilder();
            List<object> values = [];
            var at = 0;
            foreach (var part in found.Where(part => part.Column < large.Length && large[part.Column]))
            {
                text.Append(sql, at, part.Start - at).Append($"@p{values.Count}");
                at = part.Start + part.Length;
                values.Add(part.Hex ? Convert.FromHexString(sql.AsSpan(part.Start + 2, part.Length - 3)) : sql.Substring(part.Start + 1, part.Length - 2).Replace("''", "'"));
            }
            return values.Count == 0 ? null : (text.Append(sql, at, sql.Length - at).ToString(), values);

            char Before(int index)
            {
                while (index > 0 && char.IsWhiteSpace(sql[index]))
                    index--;
                return sql[index];
            }
            char After(int index)
            {
                while (index < sql.Length && char.IsWhiteSpace(sql[index]))
                    index++;
                return index < sql.Length ? sql[index] : ' ';
            }
        }

        [GeneratedRegex(@"-?\d+\s*$")]
        private static partial Regex LastNumber();
        [GeneratedRegex(@"^INSERT\s+INTO\s+(?:""(?:[^""]|"""")+""|[\w$]+)\s*(?:\((?<columns>(?:""(?:[^""]|"""")+""|[^""()])+)\)\s*)?(?:OVERRIDING\s+\w+\s+VALUE\s+)?VALUES\s*\(", RegexOptions.IgnoreCase)]
        private static partial Regex InsertHead();
        [GeneratedRegex(@"""(?:[^""]|"""")+""|[\w$]+")]
        private static partial Regex ReadNames();
    }

    /// <summary>Правата върху обектите, които ще се създадат наново. Без тях други потребители и програми биха останали без достъп.</summary>
    private static async Task<List<string>> GrantsAsync(FbConnection connection, FbTransaction transaction, IReadOnlyCollection<Item> items, CancellationToken token)
    {
        var rights = await ReadAsync(connection, transaction, """
            SELECT RDB$USER, RDB$USER_TYPE, RDB$PRIVILEGE, COALESCE(RDB$GRANT_OPTION, 0), RDB$RELATION_NAME, RDB$FIELD_NAME, RDB$OBJECT_TYPE FROM RDB$USER_PRIVILEGES
            WHERE NOT (RDB$USER = CURRENT_USER AND RDB$USER_TYPE = 8) ORDER BY 5, 1, 3, 6
            """, reader => (User: Word(reader, 0), UserType: reader.GetInt32(1), Right: Word(reader, 2), Option: reader.GetInt32(3) > 0, Name: Word(reader, 4), Column: reader.IsDBNull(5) ? "" : Word(reader, 5),
                Type: reader.GetInt32(6)), token);
        return rights.Where(right => right.Right is "S" or "I" or "U" or "D" or "R" or "X" && items.Any(item => item.Name == right.Name && TypesOf(item.Kind).Contains(right.Type))).Select(right =>
        {
            var action = right.Right switch { "S" => "SELECT", "I" => "INSERT", "U" => "UPDATE", "D" => "DELETE", "R" => "REFERENCES", _ => "EXECUTE" };
            var target = right.Type switch { ProcedureType => "PROCEDURE ", FunctionType => "FUNCTION ", PackageType => "PACKAGE ", _ => "" };
            var who = right.UserType switch { ViewType => "VIEW ", TriggerType => "TRIGGER ", ProcedureType => "PROCEDURE ", FunctionType => "FUNCTION ", PackageType => "PACKAGE ", _ => "" };
            return $"GRANT {action}{(right.Column.Length > 0 ? $" ({Quote(right.Column)})" : "")} ON {target}{Quote(right.Name)} TO {(right is { User: "PUBLIC", UserType: 8 } ? "PUBLIC" : who + Quote(right.User))}{(right.Option ? " WITH GRANT OPTION" : "")}";
        }).Distinct().ToList();
    }
}
