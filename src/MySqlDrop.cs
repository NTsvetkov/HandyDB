using MySqlConnector;

namespace HandyDb;

/// <summary>Rows е готов за показване текст, защото при InnoDB сървърът знае броя само приблизително.</summary>
internal sealed record DropItem(string Name, bool View, string Rows);

/// <summary>Какво ще се изтрие. Names са избраните таблици, а null е цялата база или схема. Blocked казва защо не може.</summary>
internal sealed record DropPlan(string Schema, IReadOnlyList<string>? Names, IReadOnlyList<DropItem> Items, long Rows, long Bytes,
    IReadOnlyList<string> Triggers, IReadOnlyList<string> Routines, IReadOnlyList<string> Events, string? Blocked, IReadOnlyList<string> Statements)
{
    /// <summary>Какво още трябва да се знае преди изтриването.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public string Sql => string.Join(";\n", Statements) + ";";

    /// <summary>Броят на редовете се мени в жива база и не прави прегледа стар.</summary>
    public bool Same(DropPlan other) => Statements.SequenceEqual(other.Statements) && Items.Select(item => item.Name).SequenceEqual(other.Items.Select(item => item.Name)) &&
        Triggers.SequenceEqual(other.Triggers) && Routines.SequenceEqual(other.Routines) && Events.SequenceEqual(other.Events);
}

internal sealed partial class MySqlBrowser
{
    public static bool IsSystem(string schema) =>
        schema.ToLowerInvariant() is "mysql" or "sys" or "information_schema" or "performance_schema";

    public override async Task<bool> ExistsAsync(string schema) => (await DatabaseCollationAsync(schema)).Length > 0;

    public override async Task<DropPlan> PlanDropAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (IsSystem(schema))
            throw new InvalidOperationException(Tr($"{schema} е системна база на сървъра и не може да се трие оттук."));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = linked.Token;
        await using var connection = await OpenTransferAsync(schema, "NO_DIR_IN_CREATE", token);
        var content = await PlanBackupAsync(connection, schema, names, token);
        Task<List<string?[]>> Read(string sql) => ReadAsync(connection, sql, token, WithNames(schema, names));

        List<DropItem> items = [];
        foreach (var table in content.Tables)
        {
            var rows = table.Rows > 0 ? Tr($"{(table.Snapshot ? Tr("около ") : "")}{table.Rows:N0} реда") : Tr("празна");
            // При InnoDB нулата може да е стара сметка, а точно тук не бива да подвежда.
            if (table.Rows == 0)
                try
                {
                    if ((await ReadAsync(connection, $"SELECT 1 FROM {Quote(schema)}.{Quote(table.Name)} LIMIT 1", token)).Count > 0)
                        rows = Tr("има редове, сървърът не знае колко");
                }
                catch (MySqlException)
                {
                    rows = Tr("не се чете");
                }
            items.Add(new DropItem(table.Name, false, rows));
        }
        items.AddRange(content.Views.Select(view => new DropItem(view, true, Tr("изглед"))));

        var links = (await Read($"""
            SELECT DISTINCT TABLE_SCHEMA, TABLE_NAME, REFERENCED_TABLE_NAME FROM information_schema.KEY_COLUMN_USAGE
            WHERE REFERENCED_TABLE_SCHEMA = @schema{Only(names, "REFERENCED_TABLE_NAME")}
            """)).ToLookup(row => row[0] == schema && names?.Contains(row[1]!) != false);
        var blocked = links[false].Any() ? Tr($"Други таблици сочат насам с външен ключ и сървърът не позволява изтриването: " +
            $"{Some(links[false].Select(row => Tr($"{(row[0] == schema ? "" : row[0] + ".")}{row[1]} към {row[2]}")))}. " +
            $"Първо махни ключа от структурата им или изтрий и тях.") : null;

        List<string> statements = [];
        if (names is null)
            statements.Add($"DROP DATABASE {Quote(schema)}");
        else
        {
            string List(IEnumerable<string> found) => string.Join(", ", found.Select(name => $"{Quote(schema)}.{Quote(name)}"));
            if (content.Views.Count > 0)
                statements.Add($"DROP VIEW {List(content.Views)}");
            // Избраните таблици сочат само една към друга, затова редът им няма значение.
            if (links[true].Any(row => row[1] != row[2]))
                statements.Add("SET SESSION foreign_key_checks = 0");
            if (content.Tables.Count > 0)
                statements.Add($"DROP TABLE {List(content.Tables.Select(table => table.Name))}");
        }
        var events = names is not null ? [] : (await Read("SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA = @schema ORDER BY EVENT_NAME"))
            .Select(row => row[0]!).ToArray();
        return new DropPlan(schema, names, items, content.Tables.Sum(table => table.Rows), content.Bytes, content.Triggers,
            content.Functions.Concat(content.Procedures).ToArray(), events, blocked, statements);
    }

    /// <summary>Изтрива точно прегледаното. При грешка казва какво е останало, защото MariaDB не връща вече изтритите таблици.</summary>
    public override async Task DropAsync(DropPlan plan, CancellationToken cancellationToken)
    {
        var now = await PlanDropAsync(plan.Schema, plan.Names, cancellationToken);
        if (now.Blocked is not null)
            throw new InvalidOperationException(now.Blocked);
        if (!plan.Same(now))
            throw new InvalidOperationException(Tr("Съдържанието е променено след прегледа. Нищо не е изтрито. Затвори прозореца и прегледай отново."));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        try
        {
            await using var connection = await OpenStrictAsync();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 0;
            foreach (var sql in plan.Statements.Prepend("SET SESSION lock_wait_timeout = 10"))
            {
                command.CommandText = sql;
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(linked.Token));
            }
        }
        catch (Exception error) when (error is MySqlException or OperationCanceledException && !lifetime.IsCancellationRequested)
        {
            var reason = error is OperationCanceledException ? Tr("Изтриването е прекъснато.") : error.Message;
            string[] left;
            bool exists;
            try
            {
                exists = (await DatabaseCollationAsync(plan.Schema)).Length > 0;
                var found = (await SummariesAsync(plan.Schema, details: false, default)).Select(item => item.Table.Name).ToHashSet();
                left = plan.Items.Select(item => item.Name).Where(found.Contains).ToArray();
            }
            catch (MySqlException)
            {
                throw new InvalidOperationException(Tr($"{reason} Не е ясно какво е изтрито. Обнови дървото и провери."), error);
            }
            if (plan.Names is null ? !exists : left.Length == 0)
                return;
            throw new InvalidOperationException(reason + (left.Length == plan.Items.Count ? Tr(" Таблиците не са изтрити.")
                : Tr($" Изтрити са {plan.Items.Count - left.Length} от {plan.Items.Count}. Останаха: {Some(left)}.")), error);
        }
    }
}
