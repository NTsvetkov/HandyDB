using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace HandyDb;

// Копие в .sql и връщане. Връщането е една транзакция: или минава целият файл, или базата остава каквато е била.
internal sealed partial class SqlServerBrowser
{
    // Най-много толкова редове и знаци в една команда INSERT. При повече сървърът я подготвя по-бавно, отколкото я изпълнява.
    private const int StatementRows = 50, StatementLength = 400_000;

    public override string? NameProblem(string name) => name.Length is 0 or > 128 ? Tr($"Избери {ContainerWord} или напиши име до 128 знака.")
        : server is null && name.ToLowerInvariant() is "master" or "model" or "msdb" or "tempdb" ? Tr("Това е служебна база на сървъра. Избери друга.")
        : server is not null && name.ToLowerInvariant() is "sys" or "information_schema" or "guest" ? Tr($"{name} е системна схема на сървъра. Избери друга.") : null;

    /// <summary>Чете базата към един момент. Без снимка на данните таблиците се пазят от запис, докато четенето свърши.</summary>
    private Task<T> ReadStillAsync<T>(Func<SqlConnection, SqlTransaction, bool, CancellationToken, Task<T>> work, string unchanged, CancellationToken cancellationToken) =>
        UseAsync(async (connection, token) =>
        {
            await RunAsync(connection, null, "SET LOCK_TIMEOUT 30000", token);
            var snapshot = (await ReadAsync(connection, null, "SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()", reader => reader.GetByte(0) == 1, token, 15)) is [true];
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(snapshot ? System.Data.IsolationLevel.Snapshot : System.Data.IsolationLevel.ReadCommitted, token);
            await using var ending = new TransactionEnd(transaction);
            return await work(connection, transaction, snapshot, token);
        }, cancellationToken, unchanged: unchanged);

    private SqlServerBrowser Source(string schema) => server is null ? Inside(schema) : this;

    public override Task<BackupPlan> PlanBackupAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken) =>
        Source(schema).ReadStillAsync(async (connection, transaction, snapshot, token) =>
        {
            var dump = await SqlServerDump.ReadAsync(connection, transaction, server is null ? null : schema, names, token);
            return Plan(dump, connection, schema, names, snapshot);
        }, "", cancellationToken);

    private static BackupPlan Plan(SqlServerDump dump, SqlConnection connection, string schema, IReadOnlyList<string>? names, bool snapshot) =>
        new(schema, names, dump.Collation, connection.ServerVersion, dump.Tables, dump.Views, dump.Functions, dump.Procedures, dump.Triggers,
            snapshot || dump.Tables.Count == 0 ? dump.Notes : [.. dump.Notes, Tr("Докато таблиците се четат, другите програми ще чакат, за да пишат в тях. Така всичко е към един и същ момент. " +
                "Това отпада, ако за базата е включено ALLOW_SNAPSHOT_ISOLATION.")]);

    /// <summary>Записва таблиците, схемата или цялата база. Файлът се появява на мястото си чак когато е пълен.</summary>
    public override Task<BackupResult> BackupAsync(string schema, IReadOnlyList<string>? names, string path, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        var from = Source(schema);
        return from.ReadStillAsync(async (connection, transaction, snapshot, token) =>
        {
            var dump = await SqlServerDump.ReadAsync(connection, transaction, server is null ? null : schema, names, token);
            if (!snapshot)
                await LockAsync(connection, transaction, dump, token);
            long rows = 0;
            // Без знака в началото sqlcmd и Management Studio биха прочели кирилицата грешно.
            await CsvExport.WriteAsync(path, async writer =>
            {
                static string OneLine(string text) => text.ReplaceLineEndings(" ");
                await writer.WriteAsync($"""
                    {SqlServerFile.Header}
                    -- База: {OneLine(from.database + (server is null ? "" : "." + schema) + (names is null ? "" : $", само {MySqlBrowser.Some(names)}"))}
                    -- Сървър: {OneLine(connection.ServerVersion)}
                    -- Дата: {DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}
                    {SqlFile.CollationPrefix}{dump.Collation}
                    -- Извън Handy DB се изпълнява със sqlcmd -b -x -i файл.sql -d база

                    SET ANSI_NULLS ON;
                    SET QUOTED_IDENTIFIER ON;
                    SET ANSI_PADDING ON;
                    SET XACT_ABORT ON;
                    SET NOCOUNT ON;
                    BEGIN TRANSACTION;
                    GO

                    """.ReplaceLineEndings("\n"));
                rows = await PlayAsync(dump, async sql => await writer.WriteAsync(sql + "\nGO\n"), async (step, source, report) =>
                {
                    if (source.Identity)
                        await writer.WriteAsync($"SET IDENTITY_INSERT {source.Into} ON;\nGO\n");
                    var count = await WriteRowsAsync(connection, transaction, source, async sql => await writer.WriteAsync(sql.Append("\nGO\n"), token), report, token);
                    if (source.Identity)
                        await writer.WriteAsync($"SET IDENTITY_INSERT {source.Into} OFF;\nGO\n");
                    return count;
                }, progress, token);
                await writer.WriteAsync($"COMMIT TRANSACTION;\nGO\n{SqlFile.Footer}\n");
                progress.Report(new(Tr("Довършване на файла…"), 1));
            }, bom: true, newLine: "\n");
            return new BackupResult(dump.Tables.Count, rows, dump.Views.Count, dump.Functions.Count + dump.Procedures.Count, dump.Triggers.Count, dump.Notes);
        }, Tr("Копието не е направено."), cancellationToken);
    }

    private static async Task LockAsync(SqlConnection connection, SqlTransaction transaction, SqlServerDump dump, CancellationToken token)
    {
        foreach (var source in dump.Rows.Values)
            await ReadAsync(connection, transaction, $"SELECT TOP 1 1 FROM {source.From} WITH (TABLOCK, HOLDLOCK)", reader => reader.GetInt32(0), token, 60);
    }

    /// <summary>Подава командите една по една заедно с настройките, с които обектът е бил създаден.</summary>
    /// <param name="rows">Прехвърля редовете на една таблица и връща броя им.</param>
    private static async Task<long> PlayAsync(SqlServerDump dump, Func<string, Task> send, Func<DumpStep, SqlServerRows, Action<long>, Task<long>> rows,
        IProgress<TransferProgress> progress, CancellationToken token, Func<DumpStep, bool>? use = null, Func<DumpStep, Task>? run = null)
    {
        long total = 0, doneBytes = 0;
        var totalBytes = Math.Max(1, dump.Steps.Sum(step => step.Bytes));
        var tables = dump.Rows.Count;
        var number = 0;
        var clock = Stopwatch.StartNew();
        var (ansi, quoted) = (true, true);
        foreach (var step in dump.Steps)
        {
            token.ThrowIfCancellationRequested();
            if (use?.Invoke(step) == false)
                continue;
            if (step.Part == DumpPart.Finish && clock.ElapsedMilliseconds > 200)
            {
                progress.Report(new(Tr($"Ключове, индекси и тригери · {step.Name}"), (double)doneBytes / totalBytes));
                clock.Restart();
            }
            if (step.Part != DumpPart.Rows)
            {
                if (step.Ansi != ansi)
                    await send($"SET ANSI_NULLS {((ansi = step.Ansi) ? "ON" : "OFF")}");
                if (step.Quoted != quoted)
                    await send($"SET QUOTED_IDENTIFIER {((quoted = step.Quoted) ? "ON" : "OFF")}");
                await (run is null ? send(step.Sql) : run(step));
                continue;
            }
            var label = tables == 1 ? step.Name : Tr($"{++number} от {tables} · {step.Name}");
            progress.Report(new(label, (double)doneBytes / totalBytes));
            total += await rows(step, dump.Rows[step], count =>
            {
                if (clock.ElapsedMilliseconds <= 200)
                    return;
                progress.Report(new(Tr($"{label} · {count:N0} реда"), (doneBytes + step.Bytes * Math.Min(1, (double)count / Math.Max(1, step.Rows))) / totalBytes));
                clock.Restart();
            });
            doneBytes += step.Bytes;
        }
        return total;
    }

    private static async Task<long> WriteRowsAsync(SqlConnection connection, SqlTransaction transaction, SqlServerRows source, Func<StringBuilder, Task> send, Action<long> report, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = source.Select(variants: true);
        command.CommandTimeout = 0;
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        long count = 0;
        var text = new StringBuilder();
        var pending = 0;
        while (await reader.ReadAsync(token))
        {
            text.Append(pending == 0 ? $"INSERT INTO {source.Into} ({source.ColumnList}) VALUES\n(" : ",\n(");
            var extra = source.Columns.Length;
            for (var i = 0; i < source.Columns.Length; i++)
            {
                if (i > 0)
                    text.Append(", ");
                var variant = source.Columns[i].Type == "sql_variant";
                if (reader.IsDBNull(i))
                    text.Append("NULL");
                // Без външния CAST сървърът търси общ вид за всички редове в командата.
                else if (variant)
                    text.Append($"CAST(CAST({Literal(reader.GetValue(i), reader.GetString(extra))} AS {VariantType(reader, extra)}) AS sql_variant)");
                else
                    text.Append(Literal(source.Columns[i].Type is "decimal" or "numeric" ? reader.GetSqlDecimal(i) : reader.GetValue(i), source.Columns[i].Type));
                if (variant)
                    extra += 4;
            }
            text.Append(')');
            count++;
            if (++pending < StatementRows && text.Length < StatementLength)
                continue;
            await Flush();
            report(count);
        }
        await Flush();
        return count;

        async Task Flush()
        {
            if (pending == 0)
                return;
            await send(text.Append(';'));
            text.Clear();
            pending = 0;
        }
    }

    private static string VariantType(SqlDataReader reader, int at)
    {
        int Part(int offset) => reader.IsDBNull(at + offset) ? 0 : int.Parse(reader.GetString(at + offset), CultureInfo.InvariantCulture);
        return TypeText(reader.GetString(at), Part(3), Part(1), Part(2));
    }

    /// <summary>Стойността, както се пише в заявка. Датите са с „T“, за да не зависят от езика на потребителя.</summary>
    private static string Literal(object value, string type) => value switch
    {
        bool flag => flag ? "1" : "0",
        byte or short or int or long => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        // Без кавички 1.5 и 12.25 са от различен вид и сървърът подготвя командата пет пъти по-бавно.
        System.Data.SqlTypes.SqlDecimal number => $"N'{number}'",
        decimal number => $"N'{number.ToString(CultureInfo.InvariantCulture)}'",
        // Без степен числото би било decimal и би загубило цифри.
        double number => Real(number),
        float number => Real(number),
        DateTime moment => "N'" + moment.ToString(type switch { "date" => "yyyy-MM-dd", "datetime2" => "yyyy-MM-ddTHH:mm:ss.fffffff", _ => "yyyy-MM-ddTHH:mm:ss.fff" }, CultureInfo.InvariantCulture) + "'",
        DateTimeOffset moment => "N'" + moment.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture) + "'",
        TimeSpan time => "N'" + time.ToString(@"hh\:mm\:ss\.fffffff", CultureInfo.InvariantCulture) + "'",
        Guid id => $"N'{id}'",
        byte[] bytes when type is "geography" or "geometry" or "hierarchyid" => $"CAST(0x{Convert.ToHexString(bytes)} AS {type})",
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        // Стил 1 пази и празното място между елементите.
        string text when type == "xml" => $"CONVERT(xml, {TextLiteral(text)}, 1)",
        string text => TextLiteral(text),
        _ => throw new InvalidOperationException(Tr($"Стойност от вид {type} не може да се запише в .sql файл."))
    };

    private static string Real(double value) => value.ToString("R", CultureInfo.InvariantCulture) is var text && text.Contains('E') ? text : text + "E0";

    /// <summary>
    /// Наклонена черта в края на ред изчезва заедно с новия ред, а знак 0 и половин емоджи не могат да се запишат във файла.
    /// Такъв текст се пише с кодовете на знаците си.
    /// </summary>
    private static string TextLiteral(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            if (text[i] == '\0' || char.IsSurrogate(text[i]) && !pair || text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '\r' or '\n')
                return $"CAST(0x{Convert.ToHexString(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()))} AS nvarchar(max))";
            if (pair)
                i++;
        }
        return "N'" + text.Replace("'", "''") + "'";
    }

    public override SqlFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token) => SqlServerFile.Scan(path, progress, token);

    private sealed record Existing(int Id, string Kind, string Schema, string Name, string Label, string Table);

    /// <summary>Сравнява файла с наличното в базата, без да променя нищо.</summary>
    public override async Task<RestorePlan> PlanRestoreAsync(SqlFile file, string schema, CancellationToken cancellationToken)
    {
        RequireWrites();
        var source = (SqlServerFile)file;
        var found = await ExistsAsync(schema);
        var there = found ? await Inside(schema).ExistingAsync(cancellationToken) : [];
        List<string> problems = [], replaced = [], added = [], created = [];
        static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
        HashSet<int> dropped = [];
        foreach (var item in file.Objects)
        {
            var existing = there.FirstOrDefault(other => other.Kind != "TRIGGER" && other.Kind is "TYPE" or "XML SCHEMA COLLECTION" == (item.Kind == "TYPE") && Same($"{other.Schema}.{other.Name}", item.Name));
            var label = KindLabel(existing?.Label ?? item.Created ?? "", item.Name);
            if (existing is null)
            {
                if (item.Created is null && item.DroppedFirst.Count == 0)
                    problems.Add(Tr($"Файлът променя {Short(item.Name)}, но такава таблица няма нито в него, нито в „{schema}“."));
                else if (item.Created is not null)
                    created.Add(label);
            }
            else if (item.DroppedFirst.Contains(existing.Kind))
            {
                replaced.Add(label);
                dropped.Add(existing.Id);
            }
            else if (item.Tolerant || item.Created is null)
            {
                if (item.Created is null || item.HasRows)
                    added.Add(label);
            }
            else
                problems.Add(item.DroppedFirst.Count == 0
                    ? Tr($"{label} вече съществува, а файлът не съдържа команда, която да я замени. Избери нова база.")
                    : Tr($"{Short(item.Name)} е от друг вид в „{schema}“. Избери друга база."));
        }
        if (dropped.Count > 0)
            problems.AddRange(await Inside(schema).ReadAsync(OutsideUses(dropped), reader => reader.GetString(0), cancellationToken, 60) is { Count: > 0 } users
                ? [Tr($"Извън файла има обекти, които не позволяват да се презапише всичко: {MySqlBrowser.Some(users)}. Избери друга база или първо махни връзката")] : []);
        var lost = there.Where(other => other.Kind == "TRIGGER" && there.Any(table => table.Name == other.Table && table.Schema == other.Schema && dropped.Contains(table.Id)) &&
            !source.Attached.Contains($"{other.Schema}.{other.Table}.{other.Name}")).Select(other => Tr($"тригер {other.Name} ({other.Table})")).ToArray();
        return new RestorePlan(schema, !found, replaced, added, created, lost, file.Objects.Where(item => item.Kind == "TABLE").Select(item => item.Name.Split('.', 2)[1]).ToHashSet(StringComparer.OrdinalIgnoreCase),
            problems.Count == 0 ? null : MySqlBrowser.Some(problems, 3))
        {
            Notes = source.HasOwners ? [Tr("Потребителите и правата от файла не се прилагат.")] : []
        };
    }

    private static string Short(string name) => name.StartsWith("dbo.", StringComparison.OrdinalIgnoreCase) ? name[4..] : name;

    private static string KindLabel(string kind, string name) => kind switch
    {
        "VIEW" => Tr($"{Short(name)} (изглед)"), "PROCEDURE" => Tr($"{Short(name)} (процедура)"), "FUNCTION" => Tr($"{Short(name)} (функция)"), "SEQUENCE" => Tr($"{Short(name)} (последователност)"),
        "SYNONYM" => Tr($"{Short(name)} (синоним)"), "TYPE" => Tr($"{Short(name)} (тип)"), "XML SCHEMA COLLECTION" => Tr($"{Short(name)} (XML схема)"), "" or "TABLE" => Short(name), _ => $"{Short(name)} ({kind})"
    };

    /// <summary>Какво извън тези обекти не позволява да се изтрият: външни ключове и изгледи или функции със SCHEMABINDING.</summary>
    private static string OutsideUses(IReadOnlyCollection<int> ids) => $"""
        SELECT DISTINCT N{TrSql("външният ключ ")} + f.name + N{TrSql(" на ")} + OBJECT_NAME(f.parent_object_id) FROM sys.foreign_keys f
        WHERE f.referenced_object_id IN ({string.Join(", ", ids)}) AND f.parent_object_id NOT IN ({string.Join(", ", ids)})
        UNION SELECT OBJECT_SCHEMA_NAME(d.referencing_id) + '.' + OBJECT_NAME(COALESCE(NULLIF(o.parent_object_id, 0), o.object_id)) FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id = d.referencing_id
        WHERE d.referencing_class = 1 AND d.referenced_class = 1 AND d.is_schema_bound_reference = 1 AND d.referenced_id IN ({string.Join(", ", ids)})
            AND COALESCE(NULLIF(o.parent_object_id, 0), o.object_id) NOT IN ({string.Join(", ", ids)})
        """;

    private Task<List<Existing>> ExistingAsync(CancellationToken token) => ReadAsync("""
        SELECT o.object_id, CASE o.type WHEN 'U' THEN 'TABLE' WHEN 'V' THEN 'VIEW' WHEN 'P' THEN 'PROCEDURE' WHEN 'PC' THEN 'PROCEDURE' WHEN 'SO' THEN 'SEQUENCE' WHEN 'SN' THEN 'SYNONYM' WHEN 'TR' THEN 'TRIGGER'
                WHEN 'FN' THEN 'FUNCTION' WHEN 'IF' THEN 'FUNCTION' WHEN 'TF' THEN 'FUNCTION' ELSE RTRIM(o.type) END, s.name, o.name,
            CASE WHEN o.type = 'U' THEN CONVERT(varchar(20), COALESCE((SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id < 2), 0)) ELSE '' END, COALESCE(OBJECT_NAME(NULLIF(o.parent_object_id, 0)), '')
        FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE o.is_ms_shipped = 0 AND o.type NOT IN ('D', 'C', 'F', 'PK', 'UQ', 'TT', 'IT', 'S')
        UNION ALL SELECT -t.user_type_id, 'TYPE', s.name, t.name, '', '' FROM sys.types t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE t.is_user_defined = 1
        UNION ALL SELECT -x.xml_collection_id, 'XML SCHEMA COLLECTION', s.name, x.name, '', '' FROM sys.xml_schema_collections x JOIN sys.schemas s ON s.schema_id = x.schema_id WHERE x.xml_collection_id > 1
        """, reader => new Existing(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4) is { Length: > 0 } rows ? Rows("U", long.Parse(rows, CultureInfo.InvariantCulture)) : reader.GetString(1), reader.GetString(5)), token, 60);

    /// <summary>Правата върху обектите, които ще се създадат наново. Без тях други потребители и програми биха останали без достъп.</summary>
    private static Task<List<string>> ReadAccessAsync(SqlConnection connection, SqlTransaction transaction, IEnumerable<int> ids, CancellationToken token) => ReadAsync(connection, transaction, $"""
        SELECT CASE p.state WHEN 'D' THEN 'DENY ' ELSE 'GRANT ' END + p.permission_name COLLATE DATABASE_DEFAULT + ' ON OBJECT::' + QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + '.' + QUOTENAME(OBJECT_NAME(p.major_id)) +
            COALESCE(' (' + QUOTENAME(c.name) + ')', '') + ' TO ' + QUOTENAME(g.name) + CASE p.state WHEN 'W' THEN ' WITH GRANT OPTION' ELSE '' END
        FROM sys.database_permissions p JOIN sys.database_principals g ON g.principal_id = p.grantee_principal_id
        LEFT JOIN sys.columns c ON c.object_id = p.major_id AND c.column_id = p.minor_id AND p.minor_id > 0
        WHERE p.class = 1 AND p.major_id IN ({string.Join(", ", ids.Append(0))}) AND p.state IN ('G', 'W', 'D') ORDER BY p.major_id, p.minor_id, p.permission_name
        """, reader => reader.GetString(0), token, 60);

    private static async Task GiveAccessAsync(SqlConnection connection, SqlTransaction transaction, List<string> access, List<string> warnings, CancellationToken token)
    {
        foreach (var sql in access)
            if (await TryRunAsync(connection, transaction, sql, token) is { } error)
                warnings.Add(Tr($"Старото право не е върнато: {sql}. {error.Errors[0].Message}"));
    }

    /// <summary>Ключовете на самите презаписвани таблици, които иначе биха попречили да се изтрият.</summary>
    private static async Task DropKeysAsync(SqlConnection connection, SqlTransaction transaction, IEnumerable<int> ids, CancellationToken token)
    {
        foreach (var sql in await ReadAsync(connection, transaction, $"""
            SELECT 'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(parent_object_id)) + ' DROP CONSTRAINT ' + QUOTENAME(name)
            FROM sys.foreign_keys WHERE parent_object_id IN ({string.Join(", ", ids.Append(0))})
            """, reader => reader.GetString(0), token, 60))
            await RunAsync(connection, transaction, sql, token);
    }

    /// <summary>Изпълнява командата така, че грешката ѝ да не проваля останалото от транзакцията.</summary>
    private static async Task<SqlException?> TryRunAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken token)
    {
        transaction.Save("handy_step");
        try
        {
            await RunAsync(connection, transaction, sql, token);
            return null;
        }
        catch (SqlException error) when (!token.IsCancellationRequested)
        {
            // При тежка грешка сървърът вече е отменил всичко и връщане до точката няма.
            if (await ReadAsync(connection, transaction, "SELECT CONVERT(int, XACT_STATE())", reader => reader.GetInt32(0), token, 15) is not [1])
                throw;
            transaction.Rollback("handy_step");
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
        var current = await PlanRestoreAsync(file, plan.Schema, linked.Token);
        static IEnumerable<string> Names(IEnumerable<string> labels) => labels.Select(label => label.Split(" (")[0]).Order();
        if (!file.IsSame() || current.Problem is not null || current.NewDatabase != plan.NewDatabase || !Names(current.Replaced).SequenceEqual(Names(plan.Replaced)) ||
            !Names(current.Added).SequenceEqual(Names(plan.Added)) || !Names(current.Lost).SequenceEqual(Names(plan.Lost)))
            throw new InvalidOperationException(Tr("Файлът или базата са променени след прегледа. Нищо не е изпълнено. Избери файла отново."));
        return await InDatabaseAsync(plan.Schema, plan.NewDatabase, file.Collation, Tr("Връщането"),
            (connection, transaction, warnings, token) => RestoreAsync(connection, transaction, (SqlServerFile)file, warnings, progress, token), linked.Token);
    }, CancellationToken.None);

    /// <summary>Изпълнява работата в една транзакция. Новата база се маха, ако работата не успее.</summary>
    private async Task<T> InDatabaseAsync<T>(string name, bool create, string collation, string what, Func<SqlConnection, SqlTransaction, List<string>, CancellationToken, Task<T>> work, CancellationToken token)
    {
        if (create)
            await Inside("master").CreateDatabaseAsync(SqlServerStructure.NewDatabase(name, collation.Length > 0 ? collation : await NewDatabaseCollationAsync()));
        var target = server is null ? Inside(name) : this;
        var committing = false;
        List<string> warnings = [];
        try
        {
            return await target.UseAsync(async (connection, inner) =>
            {
                // Номер 0 са съобщенията от PRINT, с които файлът казва какво е пропуснал.
                connection.InfoMessage += (_, e) => warnings.AddRange(e.Errors.Cast<SqlError>().Where(message => message is { Number: 0 } && warnings.Count < 20).Select(message => message.Message));
                await RunAsync(connection, null, "SET LOCK_TIMEOUT 30000", inner);
                var transaction = (SqlTransaction)await connection.BeginTransactionAsync(inner);
                await using var ending = new TransactionEnd(transaction);
                var result = await work(connection, transaction, warnings, inner);
                inner.ThrowIfCancellationRequested();
                committing = true;
                await transaction.CommitAsync(lifetime.Token);
                return result;
            }, token);
        }
        catch (Exception error) when (error is SqlException or OperationCanceledException or InvalidOperationException or FormatException or IOException)
        {
            if (committing)
                throw new InvalidOperationException(Tr($"Връзката прекъсна точно при приключването. Провери дали „{name}“ е готова."), error);
            var unchanged = Tr($"Нищо в „{name}“ не е променено.");
            if (create)
                try
                {
                    target.ClearPool();
                    await Inside("master").ExecuteAloneAsync($"DROP DATABASE {Quote(name)}", "", lifetime.Token);
                    unchanged = Tr($"Новата база „{name}“ не е останала.");
                }
                catch (Exception left) when (left is InvalidOperationException or OperationCanceledException or SqlException)
                {
                    unchanged = Tr($"Базата „{name}“ е създадена, но е празна.");
                }
            if (token.IsCancellationRequested)
                throw new OperationCanceledException(Tr($"{what} е прекъснато. {unchanged}"), error);
            if (warnings.Count > 0)
                unchanged += Tr(" Преди това: ") + string.Join(" ", warnings.Take(3).Select(warning => warning.TrimEnd('.') + "."));
            throw new InvalidOperationException(Tr($"{what} спря. {(error is SqlException known ? Refusal(known) + known.Errors[0].Message : error.Message).TrimEnd('.')}. {unchanged}"), error);
        }
    }

    private static async Task<RestoreResult> RestoreAsync(SqlConnection connection, SqlTransaction transaction, SqlServerFile file, List<string> warnings, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var dropped = file.Objects.Where(item => item is { Kind: "TABLE", DroppedFirst.Count: > 0 }).Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var old = (await ReadAsync(connection, transaction, "SELECT o.object_id, s.name + '.' + o.name FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE o.is_ms_shipped = 0",
            reader => (Id: reader.GetInt32(0), Name: reader.GetString(1)), token, 60)).Where(item => dropped.Contains(item.Name)).ToArray();
        var replaced = old.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var access = await ReadAccessAsync(connection, transaction, old.Select(item => item.Id), token);
        await DropKeysAsync(connection, transaction, old.Select(item => item.Id), token);
        var done = 0;
        var clock = Stopwatch.StartNew();
        using var reader = new SqlServerFileReader(file.Path);
        var last = "";
        while (reader.Next() is { } statement)
        {
            token.ThrowIfCancellationRequested();
            var command = SqlServerFile.Read(statement);
            if (command.Action == FileAction.Skip)
                continue;
            last = command.Name.Length > 0 ? command.Name : last;
            // Без тях таблиците пак са цели, затова не спират връщането. Старото обаче не бива да изчезне без замяна.
            var spare = command.Loose || command.Kind == "COMMENT" || command.Kind == "TRIGGER" ||
                command is { Action: FileAction.Create, Kind: "VIEW" or "FUNCTION" or "PROCEDURE" } && !replaced.Contains($"{command.Schema}.{command.Name}");
            try
            {
                if (!spare)
                    await RunAsync(connection, transaction, statement.Text, token);
                else if (await TryRunAsync(connection, transaction, statement.Text, token) is { } skipped)
                    warnings.Add(Tr($"Ред {statement.Line}: {(command.Name.Length > 0 ? command.Name + Tr(" липсва") : Tr("командата е пропусната"))}: {skipped.Errors[0].Message}"));
            }
            catch (SqlException error) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException(Tr($"Грешка на ред {statement.Line} от файла{(command.Name.Length > 0 ? Tr($", при {command.Name}") : "")}: {Refusal(error)}{error.Errors[0].Message}"), error);
            }
            done++;
            if (clock.ElapsedMilliseconds <= 100)
                continue;
            progress.Report(new(last, reader.Fraction));
            clock.Restart();
        }
        await GiveAccessAsync(connection, transaction, access, warnings, token);
        return new RestoreResult(done, warnings);
    }
}
