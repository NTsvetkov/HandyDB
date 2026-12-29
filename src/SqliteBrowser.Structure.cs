using Microsoft.Data.Sqlite;

namespace HandyDb;

// Структурата се чете от SQL текста, който SQLite пази за всяка таблица. Промяната и изтриването са по една транзакция.
internal partial class SqliteBrowser
{
    public override StructureRules Structure => StructureRules.Sqlite;

    public override Task<TableStructure> NewStructureAsync(string schema) => Task.FromResult(new TableStructure("", "", "", "", "", [], [], [], []));

    public override async Task<IReadOnlyList<string>> CollationsAsync() =>
        await ReadAsync("SELECT name FROM pragma_collation_list ORDER BY name", reader => reader.GetString(0));

    public override Task<TableStructure> StructureAsync(SqlTable table) => UseAsync((connection, token) => StructureAsync(connection, table, token));

    private static async Task<TableStructure> StructureAsync(SqliteConnection connection, SqlTable table, CancellationToken token)
    {
        switch ((await KindAsync(connection, table.Name, token))?.Type)
        {
            case null: throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
            case "view": throw new InvalidOperationException(Tr("Това е изглед. Структурата му се определя от неговата заявка."));
            case "virtual": throw new InvalidOperationException(Tr("Това е виртуална таблица. Структурата ѝ се управлява от разширение на SQLite."));
        }
        var found = await ReadAsync(connection, "SELECT type, name, sql FROM sqlite_schema WHERE tbl_name = @name COLLATE NOCASE AND sql IS NOT NULL ORDER BY rowid",
            reader => (Type: reader.GetString(0), Name: reader.GetString(1), Sql: reader.GetString(2)), token, ("@name", table.Name));
        var main = found.First(item => item.Type == "table");
        var parsed = SqliteStructure.Parse(main.Name, main.Sql) with { Triggers = found.Where(item => item.Type == "trigger").Select(item => item.Sql).ToArray() };
        // Ако SQLite вижда други колони, текстът не е разчетен правилно и по него не бива да се променя нищо.
        var columns = await ReadAsync(connection, "SELECT name FROM pragma_table_xinfo(@name) ORDER BY cid", reader => reader.GetString(0), token, ("@name", table.Name));
        if (!columns.SequenceEqual(parsed.Fields.Select(field => field.Name)))
            throw new InvalidOperationException(Tr("Структурата на таблицата не може да се разчете."));
        return SqliteStructure.Read(parsed, main.Sql, found.Where(item => item.Type == "index").Select(item => (item.Name, item.Sql)).ToArray());
    }

    public override Task CreateTableAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken) =>
        ExecuteAsync((_, _) => Task.FromResult(plan.Statements), Tr("Таблицата не е създадена."), cancellationToken);

    /// <summary>Изпълнява прегледаната промяна, ако структурата още е същата и нищо друго във файла не спира да работи заради нея.</summary>
    public override Task ChangeStructureAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken)
    {
        Dictionary<string, string> broken = [];
        Dictionary<string, long> orphans = [];
        return ExecuteAsync(async (connection, token) =>
        {
            if ((await StructureAsync(connection, table, token)).Definition != edit.From.Definition)
                throw new InvalidOperationException(Tr("Структурата е променена междувременно. Нищо не е изпълнено. Обнови и направи промените отново."));
            broken = await BrokenAsync(connection, token);
            orphans = await OrphansAsync(connection, table.Name, token);
            return plan.Statements;
        }, Tr("Таблицата не е променена."), cancellationToken, async (connection, token) =>
        {
            foreach (var (what, error) in await BrokenAsync(connection, token))
                if (!broken.ContainsKey(what))
                    throw new InvalidOperationException(Tr($"След промяната {what} няма да работи ({error}). Таблицата не е променена."));
            foreach (var (link, rows) in await OrphansAsync(connection, table.Name, token))
                if (rows > orphans.GetValueOrDefault(link))
                    throw new InvalidOperationException((rows == long.MaxValue ? Tr($"Външният ключ {link} трябва да сочи към първичен ключ или уникален индекс.")
                        : Tr($"По външния ключ {link} има редове без съответствие: {rows:N0}.")) + Tr(" Таблицата не е променена."));
        });
    }

    /// <summary>Изгледите и тригерите, които в момента дават грешка. SQLite ги проверява чак когато се ползват.</summary>
    private static async Task<Dictionary<string, string>> BrokenAsync(SqliteConnection connection, CancellationToken token)
    {
        Dictionary<string, string> broken = [];
        var objects = await ReadAsync(connection, """
            SELECT name, type FROM sqlite_schema WHERE type = 'view' UNION ALL SELECT DISTINCT tbl_name, type FROM sqlite_schema WHERE type = 'trigger'
            """, reader => (Name: reader.GetString(0), View: reader.GetString(1) == "view"), token);
        foreach (var (name, view) in objects)
        {
            List<string> queries = [$"SELECT * FROM {Quote(name)}"];
            try
            {
                if (!view)
                {
                    var columns = await ReadAsync(connection, "SELECT name FROM pragma_table_xinfo(@name) WHERE hidden = 0", reader => Quote(reader.GetString(0)), token, ("@name", name));
                    queries = [$"INSERT INTO {Quote(name)} DEFAULT VALUES", $"DELETE FROM {Quote(name)}",
                        $"UPDATE {Quote(name)} SET {string.Join(", ", columns.Select(column => $"{column} = {column}"))}"];
                }
                foreach (var sql in queries)
                    await ReadAsync(connection, "EXPLAIN " + sql, _ => 0, token);
            }
            catch (SqliteException error) when (error.SqliteErrorCode == SQLitePCL.raw.SQLITE_ERROR)
            {
                broken[view ? Tr($"изгледът {name}") : Tr($"тригер на {name}")] = Explain(error).TrimEnd('.');
            }
        }
        return broken;
    }

    /// <summary>Редовете без съответствие по всеки външен ключ от и към таблицата.</summary>
    private static async Task<Dictionary<string, long>> OrphansAsync(SqliteConnection connection, string table, CancellationToken token)
    {
        Dictionary<string, long> orphans = [];
        var tables = await ReadAsync(connection, """
            SELECT DISTINCT m.name FROM sqlite_schema m JOIN pragma_foreign_key_list(m.name) f
            WHERE m.type = 'table' AND (m.name = @name COLLATE NOCASE OR f."table" = @name COLLATE NOCASE)
            """, reader => reader.GetString(0), token, ("@name", table));
        foreach (var name in tables)
        {
            try
            {
                foreach (var (parent, rows) in await ReadAsync(connection, "SELECT parent, count(*) FROM pragma_foreign_key_check(@name) GROUP BY parent",
                    reader => (reader.GetString(0), reader.GetInt64(1)), token, ("@name", name)))
                    orphans[$"{name} → {parent}"] = rows;
            }
            catch (SqliteException error) when (error.SqliteErrorCode == SQLitePCL.raw.SQLITE_ERROR)
            {
                orphans[Tr($"на {name}")] = long.MaxValue;
            }
        }
        return orphans;
    }

    /// <summary>Изпълнява всичко в една транзакция.</summary>
    /// <param name="prepare">Проверява в началото на транзакцията и връща заявките.</param>
    private Task ExecuteAsync(Func<SqliteConnection, CancellationToken, Task<IReadOnlyList<string>>> prepare, string unchanged,
        CancellationToken cancellationToken, Func<SqliteConnection, CancellationToken, Task>? verify = null)
    {
        RequireWrites();
        return UseAsync(async (connection, token) =>
        {
            async Task Run(string sql)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            }
            // Иначе DROP TABLE изтрива и свързаните редове. Връзките се проверяват накрая.
            await Run("PRAGMA foreign_keys = OFF");
            await using var transaction = connection.BeginTransaction();
            foreach (var sql in await prepare(connection, token))
                await Run(sql);
            if (verify is not null)
                await verify(connection, token);
            await transaction.CommitAsync(token);
            return true;
        }, cancellationToken, write: true, unchanged: unchanged);
    }

    public override Task<bool> ExistsAsync(string schema) => Task.FromResult(File.Exists(path));

    public override Task<DropPlan> PlanDropAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (names is null)
            throw new InvalidOperationException(Tr("Базата е самият файл. За да я изтриеш, затвори връзката и изтрий файла."));
        return UseAsync((connection, token) => PlanDropAsync(connection, names, token), cancellationToken);
    }

    private async Task<DropPlan> PlanDropAsync(SqliteConnection connection, IReadOnlyList<string> names, CancellationToken token)
    {
        var chosen = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var small = IsSmall;
        List<DropItem> items = [];
        long total = 0;
        foreach (var (name, type) in await ReadAsync(connection, $"SELECT l.name, l.type FROM {Listed} ORDER BY l.type = 'view', l.name COLLATE NOCASE",
            reader => (Name: reader.GetString(0), Type: reader.GetString(1)), token))
        {
            if (!chosen.Contains(name))
                continue;
            var rows = type == "table" && small ? (await ReadAsync(connection, $"SELECT count(*) FROM {Quote(name)}", reader => reader.GetInt64(0), token)).Single() : -1;
            total += Math.Max(0, rows);
            items.Add(new DropItem(name, type == "view", type switch { "view" => Tr("изглед"), "virtual" => Tr("виртуална таблица"), _ => rows < 0 ? Tr("без преброени редове") : rows == 0 ? Tr("празна") : Tr($"{rows:N0} реда") }));
        }
        if (items.Count == 0)
            throw new InvalidOperationException(Tr("Избраните таблици вече не съществуват."));

        var others = await ReadAsync(connection, "SELECT type, name, tbl_name, sql FROM sqlite_schema WHERE type IN ('view', 'trigger') ORDER BY name",
            reader => (Type: reader.GetString(0), Name: reader.GetString(1), Table: reader.GetString(2), Sql: reader.GetString(3)), token);
        var links = (await ReadAsync(connection, """
            SELECT DISTINCT m.name, f."table" FROM sqlite_schema m JOIN pragma_foreign_key_list(m.name) f WHERE m.type = 'table' ORDER BY 1, 2
            """, reader => (From: reader.GetString(0), To: reader.GetString(1)), token)).Where(link => chosen.Contains(link.To) && !chosen.Contains(link.From)).ToArray();
        var blocked = links.Length == 0 ? null : Tr($"Други таблици сочат насам с външен ключ и след изтриването записите в тях ще дават грешка: " +
            $"{string.Join(", ", links.Select(link => Tr($"{link.From} към {link.To}")))}. Първо махни ключа от структурата им или изтрий и тях.");
        List<string> notes = [];
        foreach (var other in others.Where(other => !chosen.Contains(other.Table)))
            if (items.FirstOrDefault(item => SqliteStructure.Mentions(other.Sql, item.Name)) is { } used)
                notes.Add(other.Type == "view" ? Tr($"Изгледът {other.Name} ползва {used.Name} и ще спре да работи.")
                    : Tr($"Тригерът {other.Name} ползва {used.Name}. След изтриването записите в {other.Table} може да дават грешка."));
        notes.Add(Tr("Файлът не намалява веднага: освободеното място се ползва за следващите данни."));
        return new DropPlan(Main, names, items, total, 0, others.Where(other => other.Type == "trigger" && chosen.Contains(other.Table)).Select(other => other.Name).ToArray(),
            [], [], blocked, items.Select(item => $"DROP {(item.View ? "VIEW" : "TABLE")} {Quote(item.Name)}").ToArray()) { Notes = notes };
    }

    public override Task DropAsync(DropPlan plan, CancellationToken cancellationToken) => ExecuteAsync(async (connection, token) =>
    {
        var now = await PlanDropAsync(connection, plan.Names!, token);
        if (now.Blocked is not null)
            throw new InvalidOperationException(now.Blocked);
        return plan.Same(now) ? now.Statements
            : throw new InvalidOperationException(Tr("Съдържанието е променено след прегледа. Нищо не е изтрито. Затвори прозореца и прегледай отново."));
    }, Tr("Нищо не е изтрито."), cancellationToken);
}
