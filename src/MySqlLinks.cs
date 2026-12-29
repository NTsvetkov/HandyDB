using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace HandyDb;

/// <summary>
/// Работата би оставила редове без съответствие по външен ключ. Нищо още не е променено и може да се продължи само след изрично съгласие.
/// </summary>
internal sealed class BrokenLinksException(IReadOnlyCollection<string> links) : InvalidOperationException(string.Join("\n", links))
{
    public IReadOnlyCollection<string> Links { get; } = links;

    /// <summary>Спира, ако има нарушение, което човекът още не е приел.</summary>
    public static void Require(IReadOnlyCollection<string> broken, IReadOnlyCollection<string> accepted)
    {
        if (broken.Except(accepted).Any())
            throw new BrokenLinksException(broken);
    }
}

// При копиране и връщане сървърът не проверява външните ключове, затова връзките между новите таблици и оставащите се проверяват тук, преди промяната.
internal sealed partial class MySqlBrowser
{
    private sealed record TableLink(string Schema, string Table, string ParentSchema, string ParentTable, IReadOnlyList<(string Child, string Parent)> Columns)
    {
        public string Child => Full(Schema, Table);
        public string Parent => Full(ParentSchema, ParentTable);
        public string ChildColumns => string.Join(", ", Columns.Select(pair => Quote(pair.Child)));
        public string ParentColumns => string.Join(", ", Columns.Select(pair => Quote(pair.Parent)));

        public string Label(string schema)
        {
            string Name(string place, string table) => place.Equals(schema, StringComparison.OrdinalIgnoreCase) ? table : $"{place}.{table}";
            return $"{Name(Schema, Table)} → {Name(ParentSchema, ParentTable)}";
        }
    }

    private static string Full(string schema, string table) => $"{Quote(schema)}.{Quote(table)}";

    private static string ProbeName() => "handy_probe_" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>Външните ключове от и към таблиците в базата, също и от други бази.</summary>
    private static async Task<List<TableLink>> LinksAsync(MySqlConnection connection, string schema, StringComparer names, CancellationToken token) =>
        (await ReadAsync(connection, """
            SELECT TABLE_SCHEMA, TABLE_NAME, CONSTRAINT_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME, COLUMN_NAME, REFERENCED_COLUMN_NAME
            FROM information_schema.KEY_COLUMN_USAGE
            WHERE REFERENCED_TABLE_NAME IS NOT NULL AND (TABLE_SCHEMA = @schema OR REFERENCED_TABLE_SCHEMA = @schema)
            ORDER BY TABLE_SCHEMA, TABLE_NAME, CONSTRAINT_NAME, ORDINAL_POSITION
            """, token, ("@schema", schema)))
        .GroupBy(row => (row[0], row[1], row[2]))
        .Select(rows => new TableLink(rows.Key.Item1!, rows.Key.Item2!, rows.First()[3]!, rows.First()[4]!, rows.Select(row => (row[5]!, row[6]!)).ToArray()))
        .Where(link => names.Equals(link.Schema, schema) || names.Equals(link.ParentSchema, schema)).ToList();

    private static async Task<StringComparer> TableNamesAsync(MySqlConnection connection, CancellationToken token) =>
        (await ReadAsync(connection, "SELECT @@lower_case_table_names", token))[0][0] == "0" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static async Task<bool> HasTableAsync(MySqlConnection connection, string schema, string table, CancellationToken token) =>
        (await ReadAsync(connection, "SELECT 1 FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table AND TABLE_TYPE <> 'VIEW'", token,
            ("@schema", schema), ("@table", table))).Count > 0;

    /// <summary>
    /// Резултатът от проверката. Заредените ключове остават до края на работата, за да се сравнят още веднъж в мига, в който старата таблица се изтрива.
    /// </summary>
    private sealed class LinkCheck(MySqlBrowser browser) : IAsyncDisposable
    {
        public List<string> Broken { get; } = [];
        public StringComparer Names { get; set; } = StringComparer.Ordinal;
        /// <summary>Връзките към таблици, които ще се подменят, и къде са новите им ключове.</summary>
        public List<(TableLink Link, string Keys)> Kept { get; } = [];
        /// <summary>Командите, които махат временното. С отделна връзка, защото първата може да е прекъсната.</summary>
        public List<string> Cleaning { get; } = [];

        public async ValueTask DisposeAsync()
        {
            if (Cleaning.Count == 0)
                return;
            try
            {
                await using var connection = await browser.OpenTransferAsync(null, TransferMode, CancellationToken.None);
                foreach (var sql in Cleaning)
                    await ExecuteAsync(connection, sql, CancellationToken.None);
            }
            catch (MySqlException)
            {
                // Без връзка няма как да се изчисти, а причината вече е показана от самата работа.
            }
        }
    }

    /// <summary>
    /// Изтрива таблица, която ще се подмени. Междувременно друга програма може да е добавила редове към нея, затова таблиците се заключват, връзките се
    /// сравняват пак и чак тогава се трие. След това самият сървър отказва редове към липсващ запис.
    /// </summary>
    private static async Task DropLinkedAsync(MySqlConnection connection, LinkCheck check, string schema, string table,
        IReadOnlyCollection<string> accepted, string sql, CancellationToken token)
    {
        var links = check.Kept.Where(item => check.Names.Equals(item.Link.ParentTable, table)).ToArray();
        if (links.Length == 0)
        {
            await ExecuteAsync(connection, sql, token);
            return;
        }
        try
        {
            try
            {
                await ExecuteAsync(connection, $"LOCK TABLES {Full(schema, table)} WRITE, " + string.Join(", ", links.Select((item, i) =>
                    $"{item.Link.Child} AS c{i} READ, {item.Keys} AS p{i}_0 READ, {item.Link.Parent} AS p{i}_1 READ")), token);
            }
            catch (MySqlException error) when (error.ErrorCode is MySqlErrorCode.DatabaseAccessDenied or MySqlErrorCode.TableAccessDenied or MySqlErrorCode.AccessDenied)
            {
                // Без право за заключване остава само повторната проверка непосредствено преди изтриването.
            }
            List<string> broken = [];
            for (var i = 0; i < links.Length; i++)
                if (await OrphansAsync(connection, links[i].Link, links[i].Link.Child, [links[i].Keys], links[i].Link.Parent, token, i) is > 0 and var rows)
                    broken.Add(Orphaned(links[i].Link, schema, rows));
            if (broken.Except(accepted).Any())
                throw new InvalidOperationException(Tr($"Друга програма току-що е променила свързаните таблици. {string.Join(" ", broken)} {table} не е изтрита."));
            await ExecuteAsync(connection, sql, token);
        }
        finally
        {
            if (connection.State == System.Data.ConnectionState.Open)
                await ExecuteAsync(connection, "UNLOCK TABLES", CancellationToken.None);
        }
    }

    /// <summary>Редовете от child, които ги няма в никоя от without. С had се броят само тези, които досега са имали съответствие.</summary>
    private static async Task<long> OrphansAsync(MySqlConnection connection, TableLink link, string child, IEnumerable<string> without, string? had, CancellationToken token, int number = 0)
    {
        // Заключването иска всяка таблица в заявката да е с точно това име.
        var (row, count) = ($"c{number}", 0);
        string In(string parent)
        {
            var place = $"p{number}_{count++}";
            return $"EXISTS (SELECT 1 FROM {parent} {place} WHERE {string.Join(" AND ", link.Columns.Select(pair => $"{place}.{Quote(pair.Parent)} = {row}.{Quote(pair.Child)}"))})";
        }
        var conditions = link.Columns.Select(pair => $"{row}.{Quote(pair.Child)} IS NOT NULL").Concat(without.Select(parent => "NOT " + In(parent)).ToArray()).Concat(had is null ? [] : [In(had)]);
        return long.Parse((await ReadAsync(connection, $"SELECT COUNT(*) FROM {child} {row} WHERE {string.Join(" AND ", conditions)}", token))[0][0]!);
    }

    private static string Orphaned(TableLink link, string schema, long rows) => Tr($"{link.Label(schema)}: {rows:N0} реда ще останат без съответствие.");

    /// <summary>Добавя какво би се нарушило. Ако връзката не може да се провери, и това се казва, вместо да се премълчи.</summary>
    private static async Task<bool> TryLinkAsync(MySqlConnection connection, TableLink link, string schema, List<string> broken, Func<Task<long>> count, CancellationToken token)
    {
        try
        {
            if (await count() is > 0 and var rows)
                broken.Add(Orphaned(link, schema, rows));
            return true;
        }
        catch (MySqlException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
        {
            broken.Add(Unchecked(link, schema, error));
            return false;
        }
    }

    // Временните имена са различни всеки път, а съгласието важи за точно този текст.
    private static string Unchecked(TableLink link, string schema, MySqlException error) =>
        Tr($"{link.Label(schema)}: връзката не може да се провери ({Probe().Replace(error.Message, "handy_probe").TrimEnd('.')}).");

    [GeneratedRegex("handy_probe_[0-9a-f]{12}")]
    private static partial Regex Probe();

    /// <summary>
    /// Пробва дали новата структура приема външния ключ. Иначе сървърът би отказал да я създаде чак след като старата таблица е изтрита.
    /// </summary>
    /// <param name="probe">Временна база или null за текущата.</param>
    private static async Task RequireFitAsync(MySqlConnection connection, TableLink link, string schema, string parent, string? probe, CancellationToken token)
    {
        var copy = (probe is null ? "" : Quote(probe) + ".") + Quote(ProbeName());
        try
        {
            await ExecuteAsync(connection, $"CREATE TABLE {copy} LIKE {link.Child}", token);
            await RequireKeyAsync(connection, link, schema, copy, parent, token);
        }
        finally
        {
            if (connection.State == System.Data.ConnectionState.Open)
                await ExecuteAsync(connection, $"DROP TABLE IF EXISTS {copy}", CancellationToken.None);
        }
    }

    private static async Task RequireKeyAsync(MySqlConnection connection, TableLink link, string schema, string child, string parent, CancellationToken token)
    {
        try
        {
            await ExecuteAsync(connection, $"ALTER TABLE {child} ADD FOREIGN KEY ({link.ChildColumns}) REFERENCES {parent} ({link.ParentColumns})", token);
        }
        catch (MySqlException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
        {
            throw new InvalidOperationException(Tr($"Новата структура не пасва на външния ключ {link.Label(schema)}: {error.Message.TrimEnd('.')}. " +
                $"Първо махни този ключ или изравни колоните и типа на таблиците."), error);
        }
    }

    /// <summary>Връзките между копираните таблици и тези, които остават в получателя.</summary>
    private sealed record CopyLinks(IReadOnlyList<TableLink> Inbound, IReadOnlyList<TableLink> Outbound, StringComparer Names);

    private static async Task<CopyLinks> CopyLinksAsync(MySqlConnection source, MySqlConnection connection, CopyPlan plan, CancellationToken token)
    {
        var names = await TableNamesAsync(connection, token);
        var copied = plan.Source.Tables.Select(table => table.Name).ToHashSet(names);
        var inbound = plan.NewDatabase ? [] : (await LinksAsync(connection, plan.Schema, names, token)).Where(link => names.Equals(link.ParentSchema, plan.Schema) &&
            copied.Contains(link.ParentTable) && !(names.Equals(link.Schema, plan.Schema) && copied.Contains(link.Table))).ToArray();
        List<TableLink> outbound = [];
        foreach (var link in await LinksAsync(source, plan.Source.Schema, StringComparer.Ordinal, token))
        {
            if (link.Schema != plan.Source.Schema || !copied.Contains(link.Table))
                continue;
            var own = link.ParentSchema == plan.Source.Schema;
            var moved = link with { Schema = plan.Schema, ParentSchema = own ? plan.Schema : link.ParentSchema };
            // За липсваща таблица прегледът вече предупреждава.
            if (!(own && copied.Contains(link.ParentTable)) && await HasTableAsync(connection, moved.ParentSchema, moved.ParentTable, token))
                outbound.Add(moved);
        }
        return new(inbound, outbound, names);
    }

    /// <summary>Сравнява само ключовете: новите се зареждат в отделна таблица в получателя, за да ги сравни той по своите правила.</summary>
    private static async Task CheckCopyAsync(MySqlConnection source, MySqlConnection connection, CopyPlan plan, CopyLinks links, LinkCheck check, bool withRows, CancellationToken token)
    {
        check.Names = links.Names;
        foreach (var link in links.Inbound)
        {
            var kept = "";
            if (await TryLinkAsync(connection, link, plan.Schema, check.Broken, () => WithKeysAsync(
                $"SELECT {string.Join(", ", link.Columns.Select(pair => $"{Quote(pair.Child)} AS {Quote(pair.Parent)}"))} FROM {link.Child}",
                plan.Source.Tables.First(table => links.Names.Equals(table.Name, link.ParentTable)), link.Columns.Select(pair => pair.Parent).ToArray(),
                keys => OrphansAsync(connection, link, link.Child, [kept = keys], link.Parent, token)), token))
                check.Kept.Add((link, kept));
        }
        if (withRows)
            foreach (var link in links.Outbound)
                await TryLinkAsync(connection, link, plan.Schema, check.Broken, () => WithKeysAsync(
                    $"SELECT {string.Join(", ", link.Columns.Select(pair => $"{Quote(pair.Parent)} AS {Quote(pair.Child)}"))} FROM {link.Parent}",
                    plan.Source.Tables.First(table => links.Names.Equals(table.Name, link.Table)), link.Columns.Select(pair => pair.Child).ToArray(),
                    keys => OrphansAsync(connection, link, keys, [link.Parent], null, token)), token);

        async Task<long> WithKeysAsync(string like, BackupTable table, string[] columns, Func<string, Task<long>> count)
        {
            var keys = Full(plan.Schema, ProbeName());
            check.Cleaning.Add($"DROP TABLE IF EXISTS {keys}");
            await ExecuteAsync(connection, $"CREATE TABLE {keys} (KEY ({string.Join(", ", columns.Select(Quote))})) ENGINE = InnoDB AS {like} LIMIT 0", token);
            if (withRows && !table.StructureOnly)
                await SendKeysAsync(source, plan.Source.Schema, table.Name, columns, connection, keys, token);
            return await count(keys);
        }
    }

    private static async Task SendKeysAsync(MySqlConnection source, string schema, string table, string[] columns, MySqlConnection target, string keys, CancellationToken token)
    {
        var types = (await ReadAsync(source, "SELECT COLUMN_NAME, DATA_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table", token,
            ("@schema", schema), ("@table", table))).ToDictionary(row => row[0]!, row => new CopiedField(row[0]!, row[1]!.ToLowerInvariant(), null), StringComparer.OrdinalIgnoreCase);
        // Всяка стойност идва вече изписана като SQL.
        string Literal(string column) => types[column] switch
        {
            { IsText: true } => $"CONCAT('_utf8mb4 X''', HEX(CONVERT({Quote(column)} USING utf8mb4)), '''')",
            { IsBytes: true } or { Type: "bit" } => $"CONCAT('X''', HEX({Quote(column)}), '''')",
            _ => $"QUOTE(CAST({Quote(column)} AS CHAR))"
        };
        await using var command = source.CreateCommand();
        command.CommandTimeout = 0;
        command.CommandText = $"SELECT DISTINCT {string.Join(", ", columns.Select(Literal))} FROM {Quote(table)} WHERE {string.Join(" AND ", columns.Select(column => $"{Quote(column)} IS NOT NULL"))}";
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        var insert = new StringBuilder();
        while (await reader.ReadAsync(token))
        {
            insert.Append(insert.Length == 0 ? $"INSERT INTO {keys} ({string.Join(", ", columns.Select(Quote))}) VALUES (" : ",(")
                .AppendJoin(',', Enumerable.Range(0, columns.Length).Select(reader.GetString)).Append(')');
            if (insert.Length < StatementBytes)
                continue;
            await ExecuteAsync(target, insert.ToString(), token);
            insert.Clear();
        }
        if (insert.Length > 0)
            await ExecuteAsync(target, insert.ToString(), token);
    }

    /// <summary>Какво наистина е останало без съответствие след работата, също и ако някой е писал в базата междувременно.</summary>
    private static async Task<List<string>> LeftOrphansAsync(MySqlConnection connection, IEnumerable<TableLink> links, string schema, CancellationToken token)
    {
        List<string> left = [];
        foreach (var link in links)
            try
            {
                if (await OrphansAsync(connection, link, link.Child, [link.Parent], null, token) is > 0 and var rows)
                    left.Add(Tr($"По външния ключ {link.Label(schema)} има редове без съответствие: {rows:N0}."));
            }
            catch (MySqlException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
            {
                left.Add(Unchecked(link, schema, error));
            }
        return left;
    }

    /// <summary>
    /// Зарежда нужното от файла във временна база на същия сървър и го сравнява с таблиците, които остават.
    /// </summary>
    private async Task CheckRestoreAsync(SqlFile file, string schema, LinkCheck check, IProgress<TransferProgress> progress, CancellationToken token)
    {
        await using var connection = await OpenTransferAsync(null, TransferMode, token);
        var names = check.Names = await TableNamesAsync(connection, token);
        var there = (await ReadAsync(connection, "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_TYPE <> 'VIEW'", token, ("@schema", schema)))
            .Select(row => row[0]!).ToHashSet(names);
        var tables = file.Objects.Where(item => item.Kind == "TABLE" && item.Created != "VIEW").ToArray();
        // Наличните таблици, които файлът подменя, и тези, които само допълва.
        var replaced = tables.Where(item => item.DroppedFirst.Contains("TABLE")).Select(item => item.Name).ToHashSet(names);
        var added = tables.Where(item => item.HasRows && there.Contains(item.Name) && !replaced.Contains(item.Name)).Select(item => item.Name).ToHashSet(names);
        var links = await LinksAsync(connection, schema, names, token);
        bool Here(string place) => names.Equals(place, schema);
        var inbound = links.Where(link => Here(link.ParentSchema) && replaced.Contains(link.ParentTable) && !(Here(link.Schema) && replaced.Contains(link.Table))).ToArray();
        if (inbound.Length == 0 && !there.Except(replaced, names).Any())
            return;

        var broken = check.Broken;
        var probe = ProbeName();
        var collation = (await ReadAsync(connection, "SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @schema", token, ("@schema", schema)))[0][0];
        try
        {
            await ExecuteAsync(connection, $"CREATE DATABASE {Quote(probe)} COLLATE {collation}", token);
        }
        catch (MySqlException error) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
        {
            // Без право за нова база остава да се каже кои връзки може да пострадат.
            broken.AddRange(inbound.Concat(links.Where(link => Here(link.Schema) && (added.Contains(link.Table) || replaced.Contains(link.Table)) && !(Here(link.ParentSchema) && replaced.Contains(link.ParentTable))))
                .Select(link => Unchecked(link, schema, error)).Distinct());
            return;
        }
        check.Cleaning.Add($"DROP DATABASE IF EXISTS {Quote(probe)}");
        await connection.ChangeDatabaseAsync(probe, token);
        await ExecuteAsync(connection, "SET SESSION foreign_key_checks = 0, unique_checks = 0", token);
        foreach (var name in added)
            await ExecuteAsync(connection, $"CREATE TABLE {Quote(name)} LIKE {Full(schema, name)}", token);
        await PlayAsync((action, name) => action is "CREATE" or "ALTER" && !added.Contains(name));

        var ready = (await ReadAsync(connection, "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema", token, ("@schema", probe))).Select(row => row[0]!).ToHashSet(names);
        // Ключовете на допълваните таблици са в самата база, а на новите са във файла.
        List<TableLink> outbound = [];
        foreach (var link in (await LinksAsync(connection, probe, names, token)).Where(link => names.Equals(link.Schema, probe))
            .Select(link => link with { Schema = schema, ParentSchema = names.Equals(link.ParentSchema, probe) ? schema : link.ParentSchema })
            .Concat(links.Where(link => Here(link.Schema) && added.Contains(link.Table))))
            if (!(Here(link.ParentSchema) && replaced.Contains(link.ParentTable)) && await HasTableAsync(connection, link.ParentSchema, link.ParentTable, token))
                outbound.Add(link);

        foreach (var link in inbound.Where(link => ready.Contains(link.ParentTable)))
            await RequireFitAsync(connection, link, schema, Full(probe, link.ParentTable), probe, token);
        var load = inbound.Select(link => link.ParentTable).Concat(outbound.Select(link => link.Table))
            .Concat(outbound.Where(link => Here(link.ParentSchema) && added.Contains(link.ParentTable)).Select(link => link.ParentTable)).Where(ready.Contains).ToHashSet(names);
        HashSet<string> failed = new(names);
        if (load.Count > 0)
        {
            await ExecuteAsync(connection, "SET SESSION foreign_key_checks = 0, unique_checks = 0", token);
            await PlayAsync((action, name) => action is "INSERT" or "REPLACE" && load.Contains(name), failed);
        }
        foreach (var link in inbound)
            if (!ready.Contains(link.ParentTable) || failed.Contains(link.ParentTable))
                broken.Add(Unread(link, link.ParentTable));
            else if (await TryLinkAsync(connection, link, schema, broken, () => OrphansAsync(connection, link, link.Child, [Full(probe, link.ParentTable)], link.Parent, token), token))
                check.Kept.Add((link, Full(probe, link.ParentTable)));
        foreach (var link in outbound)
            if (failed.Contains(link.Table))
                broken.Add(Unread(link, link.Table));
            else
                await TryLinkAsync(connection, link, schema, broken, () => OrphansAsync(connection, link, Full(probe, link.Table),
                    Here(link.ParentSchema) && added.Contains(link.ParentTable) ? [link.Parent, Full(probe, link.ParentTable)] : [link.Parent], null, token), token);

        string Unread(TableLink link, string table) => Tr($"{link.Label(schema)}: връзката не може да се провери, защото {table} не се зарежда отделно от файла.");

        async Task PlayAsync(Func<string, string, bool> wanted, HashSet<string>? failed = null)
        {
            using var reader = new SqlFileReader(file.Path);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (reader.Next() is { } statement)
            {
                token.ThrowIfCancellationRequested();
                if (clock.ElapsedMilliseconds > 100)
                {
                    progress.Report(new(Tr("Проверка на връзките…"), reader.Fraction));
                    clock.Restart();
                }
                var target = SqlFile.Target(statement);
                if (target is { } known ? known.Kind != "TABLE" || !wanted(known.Action, known.Name) : !Settings().IsMatch(statement.Text))
                    continue;
                try
                {
                    await ExecuteAsync(connection, statement.Text, token);
                }
                catch (MySqlException) when (!token.IsCancellationRequested && connection.State == System.Data.ConnectionState.Open)
                {
                    // Същата грешка ще се покаже при самото връщане. Тук само не може да се провери връзката.
                    if (target is { } item)
                        failed?.Add(item.Name);
                }
            }
        }
    }

    /// <summary>Връзките между таблиците от файла и останалите, след връщането.</summary>
    private static async Task<List<string>> LeftOrphansAsync(MySqlConnection connection, SqlFile file, string schema, CancellationToken token)
    {
        var names = await TableNamesAsync(connection, token);
        var touched = file.Objects.Where(item => item.Kind == "TABLE").Select(item => item.Name).ToHashSet(names);
        bool Touched(string place, string table) => names.Equals(place, schema) && touched.Contains(table);
        List<TableLink> links = [];
        foreach (var link in await LinksAsync(connection, schema, names, token))
            if (Touched(link.Schema, link.Table) != Touched(link.ParentSchema, link.ParentTable) && await HasTableAsync(connection, link.ParentSchema, link.ParentTable, token))
                links.Add(link);
        return await LeftOrphansAsync(connection, links, schema, token);
    }

    // LOCK TABLES и транзакциите от файла не трябват при проверката.
    [GeneratedRegex(@"^\s*(?:/\*M?!\d*\s*)?SET\s", RegexOptions.IgnoreCase)]
    private static partial Regex Settings();
}
