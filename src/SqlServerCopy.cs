using System.Collections;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace HandyDb;

// Копиране на таблици, схема или цяла база, също и в друг сървър. В получателя всичко е една транзакция.
internal sealed partial class SqlServerBrowser
{
    public override Task<CopyPlan> PlanCopyAsync(SqlBrowser from, string schema, IReadOnlyList<string>? names, string target, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (from is not SqlServerBrowser source || source.server is null != server is null)
            throw new InvalidOperationException(Tr("Между различни видове бази още не може да се копира."));
        return source.Source(schema).ReadStillAsync(async (connection, transaction, snapshot, token) =>
            (await PlanCopyAsync(connection, transaction, snapshot, source, schema, names, target, null, token)).Plan, "", cancellationToken);
    }

    private async Task<(CopyPlan Plan, SqlServerDump Dump, int[] Replaced)> PlanCopyAsync(SqlConnection connection, SqlTransaction transaction, bool snapshot, SqlServerBrowser from, string schema,
        IReadOnlyList<string>? names, string target, IReadOnlySet<string>? skip, CancellationToken token)
    {
        if (NameProblem(target) is { } wrong)
            throw new InvalidOperationException(wrong);
        var found = server is not null || await ExistsAsync(target);
        var place = server is null ? Inside(target) : this;
        List<Existing> there = [];
        if (found)
        {
            // Две връзки може да сочат към една и съща база с различни адреси.
            const string identity = "SELECT CONCAT(CONVERT(nvarchar(256), SERVERPROPERTY('ServerName')), '|', DB_NAME(), '|', (SELECT CONVERT(nvarchar(40), create_date, 126) FROM sys.databases WHERE database_id = DB_ID()))";
            var same = (await ReadAsync(connection, transaction, identity, reader => reader.GetString(0), token, 15)).Single() == (await place.ReadAsync(identity, reader => reader.GetString(0), token)).Single();
            if (same && (server is null || schema.Equals(target, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(Tr($"„{target}“ е същата {ContainerWord}, от която копираш. Избери друга."));
            there = await place.ExistingAsync(token);
        }
        var fresh = server is null ? !found : !await ExistsAsync(target);

        var dump = await SqlServerDump.ReadAsync(connection, transaction, from.server is null ? null : schema, names, token, skip, from.server is null ? null : target, copy: true);
        var words = dump.Steps.Where(step => step is { Part: DumpPart.Create, Kind: "TABLE" or "VIEW" }).ToDictionary(step => (step.Schema, step.Name), step => step.Kind);
        bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
        string Moved(string name) => from.server is not null && name == schema ? target : name;
        var existing = new Dictionary<string, string>();
        List<string> blocked = [];
        Dictionary<int, (string Schema, string Name)> replaced = [];
        foreach (var relation in dump.Relations)
        {
            if (there.FirstOrDefault(item => item.Kind is not ("TYPE" or "XML SCHEMA COLLECTION") && Same(item.Schema, Moved(relation.Schema)) && Same(item.Name, relation.Name)) is not { } other)
                continue;
            if (words[(relation.Schema, relation.Name)] != other.Kind)
            {
                blocked.Add(relation.Label);
                continue;
            }
            existing[relation.Label] = $"{relation.Label} ({(other.Kind == "TABLE" ? other.Label : Tr("изглед"))})";
            replaced[other.Id] = (relation.Schema, relation.Name);
        }
        List<string> notes = [.. dump.Notes];
        var kept = dump.Steps.Where(step => step is { Part: DumpPart.Create, Kind: "FUNCTION" or "PROCEDURE" or "SEQUENCE" or "SYNONYM" } &&
            there.Any(item => Same(item.Schema, Moved(step.Schema)) && Same(item.Name, step.Name))).Select(step => step.Name).ToArray();
        if (kept.Length > 0)
            notes.Add(Tr($"Процедури, функции и други обекти, които вече ги има в „{target}“ и остават както са: {MySqlBrowser.Some(kept)}."));
        if (!snapshot && dump.Tables.Count > 0)
            notes.Add(Tr("Докато таблиците се четат, другите програми ще чакат, за да пишат в тях."));
        var own = dump.Steps.Where(step => step.Kind == "TRIGGER").Select(step => $"{Moved(step.Schema)}.{step.Name}.{step.Object}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lost = there.Where(item => item.Kind == "TRIGGER" && there.Any(table => replaced.ContainsKey(table.Id) && table.Schema == item.Schema && table.Name == item.Table) &&
            !own.Contains($"{item.Schema}.{item.Table}.{item.Name}")).Select(item => $"{item.Name} ({item.Table})").ToArray();
        var plan = new BackupPlan(schema, names is null ? null : dump.Relations.Select(relation => relation.Label).ToArray(), dump.Collation, connection.ServerVersion,
            dump.Tables, dump.Views, dump.Functions, dump.Procedures, dump.Triggers, dump.Notes);
        return (new CopyPlan(target, fresh, dump.Collation, plan, existing, blocked, lost, notes, null, new Encodings(new HashSet<string>(), new Dictionary<string, string>()), 0), dump, [.. replaced.Keys]);
    }

    public override Task<CopyResult> CopyAsync(SqlBrowser from, IReadOnlyList<string> names, CopyPlan reviewed, bool withRows, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        RequireWrites();
        var origin = (SqlServerBrowser)from;
        var schema = reviewed.Source.Schema;
        return origin.Source(schema).ReadStillAsync(async (source, reading, snapshot, token) =>
        {
            var (plan, dump, replaced) = await PlanCopyAsync(source, reading, snapshot, origin, schema, reviewed.Source.Names is null ? null : names, reviewed.Schema, reviewed.Names.Except(names).ToHashSet(), token);
            if (plan.NewDatabase != reviewed.NewDatabase || plan.Blocked.Count > 0 || !plan.Names.Order().SequenceEqual(names.Order()) ||
                !plan.Existing.Keys.Order().SequenceEqual(reviewed.Existing.Keys.Where(names.Contains).Order()) || plan.Lost.Except(reviewed.Lost).Any())
                throw new InvalidOperationException(Tr($"Нещо е променено след прегледа. Нищо в „{plan.Schema}“ не е копирано. Натисни „Провери“ и опитай отново."));
            if (!snapshot && withRows)
                await LockAsync(source, reading, dump, token);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            return await InDatabaseAsync(plan.Schema, server is null && plan.NewDatabase, dump.Collation, Tr("Копирането"), async (connection, transaction, warnings, inner) =>
            {
                if (replaced.Length > 0 && await ReadAsync(connection, transaction, OutsideUses(replaced), reader => reader.GetString(0), inner, 60) is { Count: > 0 } users)
                    throw new InvalidOperationException(Tr($"Таблиците не могат да се презапишат, защото ги ползват: {MySqlBrowser.Some(users)}"));
                var access = await ReadAccessAsync(connection, transaction, replaced, inner);
                await DropKeysAsync(connection, transaction, replaced, inner);
                var old = dump.Relations.Where(relation => plan.Existing.ContainsKey(relation.Label)).Select(relation => (relation.Schema, relation.Name)).ToHashSet();
                HashSet<(string, string)> failed = [];
                int views = 0, triggers = 0, routines = 0;
                var rows = await PlayAsync(dump, sql => RunAsync(connection, transaction, sql, inner), async (_, table, report) =>
                {
                    // SqlBulkCopy не пази точния вид на стойностите в sql_variant: decimal(5,2) става numeric(38,2).
                    if (table.Columns.Any(column => column.Type == "sql_variant"))
                        return await Insert();
                    await using (var command = source.CreateCommand())
                    {
                        command.Transaction = reading;
                        command.CommandText = table.Select(variants: false);
                        command.CommandTimeout = 0;
                        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(inner));
                        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock, transaction)
                        {
                            DestinationTableName = table.Into, BulkCopyTimeout = 0, BatchSize = 0, NotifyAfter = 5000
                        };
                        for (var i = 0; i < table.Columns.Length; i++)
                            bulk.ColumnMappings.Add(i, table.Columns[i].Name);
                        bulk.SqlRowsCopied += (_, e) => report(e.RowsCopied);
                        var values = new WholeValues(reader);
                        await connection.LoggedAsync($"INSERT BULK {table.Into}", SqlDialect.SqlServer, async () =>
                        {
                            await bulk.WriteToServerAsync(values, inner);
                            return true;
                        });
                        if (!values.Broken)
                            return bulk.RowsCopied64;
                    }
                    await RunAsync(connection, transaction, $"TRUNCATE TABLE {table.Into}", inner);
                    return await Insert();

                    async Task<long> Insert()
                    {
                        if (table.Identity)
                            await RunAsync(connection, transaction, $"SET IDENTITY_INSERT {table.Into} ON", inner);
                        var count = await WriteRowsAsync(source, reading, table, sql => RunAsync(connection, transaction, sql.ToString(), inner), report, inner);
                        if (table.Identity)
                            await RunAsync(connection, transaction, $"SET IDENTITY_INSERT {table.Into} OFF", inner);
                        return count;
                    }
                }, progress, inner,
                // Изтрива се само избраното за презаписване. Външните му ключове вече са махнати.
                use: step => !(step.Part == DumpPart.Drop && (step.Kind == "FOREIGN KEY" || !old.Contains((step.Schema, step.Name))) ||
                    !withRows && (step.Part == DumpPart.Rows || step.Kind == "NUMBER") || failed.Contains((step.Schema, step.Name))),
                run: async step =>
                {
                    var view = step is { Part: DumpPart.Create, Kind: "VIEW" };
                    var routine = step is { Part: DumpPart.Create, Kind: "FUNCTION" or "PROCEDURE" };
                    if (!view && !routine && !step.Loose && step.Kind is not ("TRIGGER" or "TRIGGER STATE" or "COMMENT") || view && old.Contains((step.Schema, step.Name)))
                        await RunAsync(connection, transaction, step.Sql, inner);
                    // Без тях таблиците пак са цели, затова не спират копирането.
                    else if (await TryRunAsync(connection, transaction, step.Sql, inner) is { } error)
                    {
                        warnings.Add(Tr($"{(view ? Tr("Изгледът") : step.Kind switch { "TRIGGER" => Tr("Тригерът"), "TRIGGER STATE" => Tr("Изключването на тригера"), "COMMENT" => Tr("Коментарът за"), "FOREIGN KEY" => Tr("Външният ключ"), _ => Tr("Процедурата или функцията") })} " +
                            $"{(step.Object.Length > 0 ? step.Object : step.Name)} липсва в копието: {error.Errors[0].Message}"));
                        if (view)
                            failed.Add((step.Schema, step.Name));
                        return;
                    }
                    views += view ? 1 : 0;
                    routines += routine ? 1 : 0;
                    triggers += step.Kind == "TRIGGER" ? 1 : 0;
                    // Копието не бива незабелязано да чете или променя старата схема.
                    if ((view || routine || step.Kind == "TRIGGER") && origin.server is not null && !schema.Equals(plan.Schema, StringComparison.OrdinalIgnoreCase) &&
                        Regex.IsMatch(step.Sql, $@"(?<![\w$.\]]){Regex.Escape(schema)}\s*\.|{Regex.Escape(Quote(schema))}\s*\.", RegexOptions.IgnoreCase))
                        warnings.Add(Tr($"{(step.Object.Length > 0 ? step.Object : step.Name)}: в текста си сочи изрично към схемата „{schema}“, а не към „{plan.Schema}“. Провери го."));
                });
                await GiveAccessAsync(connection, transaction, access, warnings, inner);
                progress.Report(new(Tr("Приключване…"), 1));
                return new CopyResult(dump.Tables.Count, rows, views, triggers, routines, warnings);
            }, linked.Token);
        }, "", cancellationToken);
    }
}

/// <summary>
/// Подава редовете на SqlBulkCopy и следи за половин емоджи: той го подменя с друг знак, без да каже.
/// </summary>
internal sealed class WholeValues(SqlDataReader reader) : DbDataReader
{
    // decimal в .NET побира 28 цифри, а в сървъра са до 38.
    private readonly bool[] exact = [.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetFieldType(i) == typeof(decimal))];

    /// <summary>Имало е текст, който не се пренася точно.</summary>
    public bool Broken { get; private set; }

    public override object GetValue(int i)
    {
        if (reader.IsDBNull(i))
            return DBNull.Value;
        if (exact[i])
            return reader.GetSqlDecimal(i);
        var value = reader.GetValue(i);
        if (!Broken && value is string text)
            for (var at = 0; at < text.Length; at++)
                if (char.IsSurrogate(text[at]) && !(char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[++at])))
                {
                    Broken = true;
                    break;
                }
        return value;
    }
    public override bool IsDBNull(int i) => reader.IsDBNull(i);
    public override bool Read() => reader.Read();
    public override Task<bool> ReadAsync(CancellationToken token) => reader.ReadAsync(token);
    public override int FieldCount => reader.FieldCount;
    public override string GetName(int i) => reader.GetName(i);
    public override int GetOrdinal(string name) => reader.GetOrdinal(name);
    public override Type GetFieldType(int i) => exact[i] ? typeof(System.Data.SqlTypes.SqlDecimal) : reader.GetFieldType(i);
    public override string GetDataTypeName(int i) => reader.GetDataTypeName(i);
    public override int GetValues(object[] values)
    {
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++)
            values[i] = GetValue(i);
        return count;
    }
    public override object this[int i] => GetValue(i);
    public override object this[string name] => GetValue(GetOrdinal(name));
    public override int Depth => reader.Depth;
    public override bool HasRows => reader.HasRows;
    public override bool IsClosed => reader.IsClosed;
    public override int RecordsAffected => reader.RecordsAffected;
    public override bool NextResult() => reader.NextResult();
    public override IEnumerator GetEnumerator() => new DbEnumerator(this);
    public override bool GetBoolean(int i) => reader.GetBoolean(i);
    public override byte GetByte(int i) => reader.GetByte(i);
    public override long GetBytes(int i, long from, byte[]? buffer, int at, int length) => reader.GetBytes(i, from, buffer, at, length);
    public override char GetChar(int i) => reader.GetChar(i);
    public override long GetChars(int i, long from, char[]? buffer, int at, int length) => reader.GetChars(i, from, buffer, at, length);
    public override DateTime GetDateTime(int i) => reader.GetDateTime(i);
    public override decimal GetDecimal(int i) => reader.GetDecimal(i);
    public override double GetDouble(int i) => reader.GetDouble(i);
    public override float GetFloat(int i) => reader.GetFloat(i);
    public override Guid GetGuid(int i) => reader.GetGuid(i);
    public override short GetInt16(int i) => reader.GetInt16(i);
    public override int GetInt32(int i) => reader.GetInt32(i);
    public override long GetInt64(int i) => reader.GetInt64(i);
    public override string GetString(int i) => reader.GetString(i);
}
