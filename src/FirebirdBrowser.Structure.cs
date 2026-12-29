using FirebirdSql.Data.FirebirdClient;

namespace HandyDb;

// Структурата се чете от системните таблици. Промяната е една транзакция, така че при грешка всичко остава както е било.
internal sealed partial class FirebirdBrowser
{
    private StructureRules? structureRules;

    /// <summary>Възможностите зависят от версията, а тя е известна след първото свързване.</summary>
    public override StructureRules Structure => facts is { } known ? structureRules ??= StructureRules.Firebird(known.Version) : StructureRules.Firebird(3);

    public override async Task<TableStructure> NewStructureAsync(string schema)
    {
        await FactsAsync();
        return new TableStructure("", "", "", "", "", [], [], [], []);
    }

    // Подредбата трябва да е за кодировката на колоната, затова първи са тези за кодировката на базата.
    public override async Task<IReadOnlyList<string>> CollationsAsync() => await ReadAsync("""
        SELECT c.RDB$COLLATION_NAME FROM RDB$COLLATIONS c JOIN RDB$CHARACTER_SETS s ON s.RDB$CHARACTER_SET_ID = c.RDB$CHARACTER_SET_ID
        CROSS JOIN RDB$DATABASE d
        ORDER BY CASE WHEN s.RDB$CHARACTER_SET_NAME = d.RDB$CHARACTER_SET_NAME THEN 0 WHEN s.RDB$CHARACTER_SET_NAME IN ('UTF8', 'WIN1251') THEN 1 ELSE 2 END, 1
        """, reader => Word(reader, 0));

    public override Task<TableStructure> StructureAsync(SqlTable table) => UseAsync((connection, transaction, token) => StructureAsync(connection, transaction, table, token));

    private async Task<TableStructure> StructureAsync(FbConnection connection, FbTransaction transaction, SqlTable table, CancellationToken token)
    {
        var known = facts!;
        var name = Literal(table.Name);
        Task<List<T>> Read<T>(string sql, Func<System.Data.Common.DbDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token);
        static string Get(System.Data.Common.DbDataReader reader, int index) => reader.IsDBNull(index) ? "" : Word(reader, index);

        var found = await Read($"SELECT CASE WHEN r.RDB$VIEW_BLR IS NULL THEN 0 ELSE 1 END, r.RDB$DESCRIPTION, r.RDB$RELATION_ID FROM {Listed} AND r.RDB$RELATION_NAME = {name}",
            reader => (View: reader.GetInt32(0) == 1, Comment: Get(reader, 1), Id: reader.GetInt32(2)));
        if (found is not [var target])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        if (target.View)
            throw new InvalidOperationException(Tr("Това е изглед. Структурата му се определя от неговата заявка."));

        var numbered = await NumberedAsync(connection, transaction, table, token);
        var columns = await Read($"""
            SELECT rf.RDB$FIELD_NAME, rf.RDB$FIELD_SOURCE, COALESCE(rf.RDB$NULL_FLAG, 0), COALESCE(f.RDB$NULL_FLAG, 0), rf.RDB$DEFAULT_SOURCE, f.RDB$DEFAULT_SOURCE,
                f.RDB$COMPUTED_SOURCE, f.RDB$VALIDATION_SOURCE, rf.RDB$DESCRIPTION, {(known.Identity ? "rf.RDB$IDENTITY_TYPE" : "NULL")},
                (SELECT o.RDB$COLLATION_NAME FROM RDB$COLLATIONS o WHERE o.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
                    AND o.RDB$COLLATION_ID = COALESCE(rf.RDB$COLLATION_ID, f.RDB$COLLATION_ID) AND o.RDB$COLLATION_NAME <> c.RDB$DEFAULT_COLLATE_NAME),
                CASE WHEN f.RDB$COMPUTED_BLR IS NULL THEN 0 ELSE 1 END, rf.RDB$FIELD_POSITION, {Fields}
            FROM {Columns} WHERE rf.RDB$RELATION_NAME = {name} ORDER BY rf.RDB$FIELD_POSITION
            """, reader =>
            {
                var (source, type) = (Get(reader, 1), TypeText(reader, 13, known.Default));
                var computed = reader.GetInt32(11) == 1;
                var domain = !computed && !source.StartsWith("RDB$", StringComparison.Ordinal);
                var (kind, value) = !reader.IsDBNull(9) ? (DefaultKind.AutoIncrement, "") : computed ? (DefaultKind.None, "") : FirebirdStructure.ReadDefault(Get(reader, 4));
                var column = Get(reader, 0);
                List<string> kept = [];
                if (computed)
                    kept.Add($"COMPUTED BY {Get(reader, 6)}");
                if (domain)
                    kept.Add(Tr($"{source} е собствен тип (домейн): {string.Join(" ", new[] { type, Get(reader, 5), reader.GetInt32(3) == 1 ? "NOT NULL" : "", Get(reader, 7) }.Where(part => part.Length > 0))}"));
                if (!reader.IsDBNull(9) && reader.GetInt32(9) == 0)
                    kept.Add("GENERATED ALWAYS AS IDENTITY");
                if (numbered.Contains(column))
                    kept.Add(Tr("номера го слага тригер"));
                var draft = new ColumnDraft(column, domain ? DomainName(source) : type, reader.GetInt32(2) == 0 && reader.GetInt32(3) == 0, kind, value, Get(reader, 8), Get(reader, 10));
                var position = reader.IsDBNull(12) ? 0 : reader.GetInt32(12);
                return new ExistingColumn(draft, $"{position} {draft} {string.Join(" ", kept)}", computed || IsArray(type), string.Join(" · ", kept)) { Position = position };
            });

        var segments = await Read($"""
            SELECT i.RDB$INDEX_NAME, COALESCE(i.RDB$UNIQUE_FLAG, 0), COALESCE(i.RDB$INDEX_TYPE, 0), COALESCE(i.RDB$INDEX_INACTIVE, 0), k.RDB$CONSTRAINT_NAME, k.RDB$CONSTRAINT_TYPE,
                i.RDB$EXPRESSION_SOURCE, {(known.Version >= 5 ? "i.RDB$CONDITION_SOURCE" : "NULL")}, s.RDB$FIELD_NAME
            FROM RDB$INDICES i LEFT JOIN RDB$RELATION_CONSTRAINTS k ON k.RDB$INDEX_NAME = i.RDB$INDEX_NAME LEFT JOIN RDB$INDEX_SEGMENTS s ON s.RDB$INDEX_NAME = i.RDB$INDEX_NAME
            WHERE i.RDB$RELATION_NAME = {name} ORDER BY CASE WHEN k.RDB$CONSTRAINT_TYPE = 'PRIMARY KEY' THEN 0 ELSE 1 END, i.RDB$INDEX_NAME, s.RDB$FIELD_POSITION
            """, reader => (Name: Get(reader, 0), Unique: reader.GetInt32(1) == 1, Descending: reader.GetInt32(2) == 1, Inactive: reader.GetInt32(3) == 1,
                Constraint: Get(reader, 4), Type: Get(reader, 5), Expression: Get(reader, 6), Condition: Get(reader, 7), Column: Get(reader, 8)));
        // Индексът на външния ключ върви заедно с него и не се показва отделно.
        var indexes = segments.Where(segment => segment.Type != "FOREIGN KEY").GroupBy(segment => segment.Name).Select(group =>
        {
            var index = group.First();
            var kind = index.Type == "PRIMARY KEY" ? IndexKind.Primary : index.Unique ? IndexKind.Unique : IndexKind.Index;
            var parts = group.Where(segment => segment.Column.Length > 0).Select(segment => new IndexPart(segment.Column, "", index.Descending)).ToArray();
            var list = parts.Length > 0 ? $"({string.Join(", ", parts.Select(part => Quote(part.Column)))})" : $"COMPUTED BY {index.Expression}";
            var definition = index.Constraint.Length > 0 ? $"CONSTRAINT {Quote(index.Constraint)} {index.Type} {list}{(index.Descending ? " USING DESCENDING INDEX " + Quote(index.Name) : "")}"
                : $"CREATE {(index.Unique ? "UNIQUE " : "")}{(index.Descending ? "DESCENDING " : "")}INDEX {Quote(index.Name)} ON {Quote(table.Name)} {list}{(index.Condition.Length > 0 ? " " + index.Condition : "")}";
            return new TableIndex(new IndexDraft(index.Constraint.Length > 0 ? index.Constraint : index.Name, kind, parts), definition + (index.Inactive ? Tr(" (изключен)") : ""), index.Constraint,
                parts.Length == 0 || index.Condition.Length > 0 || index.Inactive || index.Descending && index.Constraint.Length > 0);
        }).ToArray();

        var keys = (await Read($"""
            SELECT k.RDB$CONSTRAINT_NAME, k.RDB$RELATION_NAME, p.RDB$RELATION_NAME, r.RDB$DELETE_RULE, r.RDB$UPDATE_RULE, s.RDB$FIELD_NAME, ps.RDB$FIELD_NAME
            FROM RDB$REF_CONSTRAINTS r JOIN RDB$RELATION_CONSTRAINTS k ON k.RDB$CONSTRAINT_NAME = r.RDB$CONSTRAINT_NAME
            JOIN RDB$RELATION_CONSTRAINTS p ON p.RDB$CONSTRAINT_NAME = r.RDB$CONST_NAME_UQ
            JOIN RDB$INDEX_SEGMENTS s ON s.RDB$INDEX_NAME = k.RDB$INDEX_NAME
            JOIN RDB$INDEX_SEGMENTS ps ON ps.RDB$INDEX_NAME = p.RDB$INDEX_NAME AND ps.RDB$FIELD_POSITION = s.RDB$FIELD_POSITION
            WHERE k.RDB$RELATION_NAME = {name} OR p.RDB$RELATION_NAME = {name} ORDER BY k.RDB$CONSTRAINT_NAME, s.RDB$FIELD_POSITION
            """, reader => (Name: Get(reader, 0), From: Get(reader, 1), To: Get(reader, 2), Delete: Get(reader, 3), Update: Get(reader, 4), Column: Get(reader, 5), Reference: Get(reader, 6))))
            .GroupBy(key => key.Name).ToArray();
        var foreign = keys.Where(key => key.First().From == table.Name).Select(key =>
        {
            var first = key.First();
            static string Action(string when, string rule) => rule is "" or "RESTRICT" or "NO ACTION" ? "" : $" ON {when} {rule}";
            return new ExistingForeignKey(key.Key, $"CONSTRAINT {Quote(key.Key)} FOREIGN KEY ({string.Join(", ", key.Select(part => Quote(part.Column)))}) REFERENCES {Quote(first.To)} " +
                $"({string.Join(", ", key.Select(part => Quote(part.Reference)))}){Action("DELETE", first.Delete)}{Action("UPDATE", first.Update)}");
        }).ToArray();

        var checks = await Read($"""
            SELECT DISTINCT k.RDB$CONSTRAINT_NAME, CAST(g.RDB$TRIGGER_SOURCE AS VARCHAR(8000))
            FROM RDB$RELATION_CONSTRAINTS k JOIN RDB$CHECK_CONSTRAINTS c ON c.RDB$CONSTRAINT_NAME = k.RDB$CONSTRAINT_NAME JOIN RDB$TRIGGERS g ON g.RDB$TRIGGER_NAME = c.RDB$TRIGGER_NAME
            WHERE k.RDB$RELATION_NAME = {name} AND k.RDB$CONSTRAINT_TYPE = 'CHECK' ORDER BY 1
            """, reader => $"CONSTRAINT {Quote(Get(reader, 0))} {Get(reader, 1)}");

        // Проверките и действията на външните ключове сървърът пази като тригери със служебни имена.
        var users = await Read($"""
            SELECT DISTINCT d.RDB$FIELD_NAME, d.RDB$DEPENDENT_TYPE, d.RDB$DEPENDENT_NAME, k.RDB$CONSTRAINT_NAME, k.RDB$CONSTRAINT_TYPE, k.RDB$RELATION_NAME, cf.RDB$FIELD_NAME
            FROM RDB$DEPENDENCIES d
            LEFT JOIN (RDB$CHECK_CONSTRAINTS c JOIN RDB$RELATION_CONSTRAINTS k ON k.RDB$CONSTRAINT_NAME = c.RDB$CONSTRAINT_NAME AND k.RDB$CONSTRAINT_TYPE IN ('CHECK', 'FOREIGN KEY'))
                ON d.RDB$DEPENDENT_TYPE = 2 AND c.RDB$TRIGGER_NAME = d.RDB$DEPENDENT_NAME
            LEFT JOIN RDB$RELATION_FIELDS cf ON d.RDB$DEPENDENT_TYPE = 3 AND cf.RDB$FIELD_SOURCE = d.RDB$DEPENDENT_NAME
            WHERE d.RDB$DEPENDED_ON_NAME = {name} AND d.RDB$DEPENDED_ON_TYPE = 0 AND d.RDB$FIELD_NAME IS NOT NULL ORDER BY 1, 2, 3
            """, reader =>
            {
                var (dependent, constraint, computed) = (Get(reader, 2), Get(reader, 3), Get(reader, 6));
                return new ColumnUse(Get(reader, 0), Get(reader, 4) == "CHECK" ? FirebirdStructure.Check + constraint : constraint.Length > 0 ? ForeignLabel(constraint, Get(reader, 5))
                    : computed.Length > 0 ? Tr("изчислимата колона ") + computed : reader.GetInt32(1) == 6 ? Tr("индекса ") + dependent : $"{DependentWord(reader.GetInt32(1))} {dependent}",
                    Get(reader, 4) != "CHECK", computed.Length > 0 ? computed : null);
            });
        string ForeignLabel(string constraint, string owner) => FirebirdStructure.Foreign + constraint + (owner == table.Name ? "" : Tr($" на {owner}"));
        ColumnUse[] uses = [.. users, .. keys.SelectMany(key => key.SelectMany(part => new[] { (Table: part.From, part.Column), (Table: part.To, Column: part.Reference) }
            .Where(end => end.Table == table.Name).Select(end => new ColumnUse(end.Column, ForeignLabel(key.Key, part.From), true))))];
        var definition = string.Join('\n', [target.Id.ToString(), target.Comment, .. columns.Select(column => column.Definition), .. indexes.Select(index => index.Definition),
            .. foreign.Select(key => key.Definition), .. checks, .. uses.Select(use => $"{use.Column} {use.What}")]);
        return new TableStructure(definition, "", target.Comment, "", "", columns, indexes, foreign, checks) { Uses = uses };
    }

    private static string DependentWord(int type) => type switch
    {
        1 => Tr("изгледът"), 2 => Tr("тригерът"), 5 => Tr("процедурата"), 15 => Tr("функцията"), 18 or 19 => Tr("пакетът"), _ => Tr("обектът")
    };

    // Името на домейна стои на мястото на типа. С кавички е само ако без тях сървърът не би го познал.
    private static string DomainName(string name) => FirebirdStructure.WriteParts([new IndexPart(name)]);

    /// <summary>Колоните, които получават стойност от тригер преди добавяне. Така се слага номерът в по-старите бази.</summary>
    private static async Task<HashSet<string>> NumberedAsync(FbConnection connection, FbTransaction transaction, SqlTable table, CancellationToken token)
    {
        var name = Literal(table.Name);
        return (await ReadAsync(connection, transaction, $"""
            SELECT DISTINCT d.RDB$FIELD_NAME, g.RDB$TRIGGER_TYPE FROM RDB$TRIGGERS g JOIN RDB$DEPENDENCIES d ON d.RDB$DEPENDENT_NAME = g.RDB$TRIGGER_NAME AND d.RDB$DEPENDENT_TYPE = 2
            WHERE g.RDB$RELATION_NAME = {name} AND COALESCE(g.RDB$TRIGGER_INACTIVE, 0) = 0 AND COALESCE(g.RDB$SYSTEM_FLAG, 0) = 0
                AND d.RDB$DEPENDED_ON_NAME = {name} AND d.RDB$FIELD_NAME IS NOT NULL
                AND EXISTS (SELECT 1 FROM RDB$DEPENDENCIES s WHERE s.RDB$DEPENDENT_NAME = g.RDB$TRIGGER_NAME AND s.RDB$DEPENDENT_TYPE = 2 AND s.RDB$DEPENDED_ON_TYPE = 14)
            """, reader => (Column: Word(reader, 0), Type: reader.GetInt64(1)), token)).Where(item => IsBeforeInsert(item.Type)).Select(item => item.Column).ToHashSet();
    }

    public override Task CreateTableAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken) =>
        ExecuteAsync(plan.Statements, null, Tr("Таблицата не е създадена."), cancellationToken);

    /// <summary>Изпълнява прегледаната промяна, ако структурата още е същата, от която е съставена.</summary>
    public override Task ChangeStructureAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken) =>
        ExecuteAsync(plan.Statements, async (connection, transaction, token) =>
        {
            if ((await StructureAsync(connection, transaction, table, token)).Definition != edit.From.Definition)
                throw new InvalidOperationException(Tr("Структурата е променена междувременно. Нищо не е изпълнено. Обнови и направи промените отново."));
        }, Tr("Таблицата не е променена."), cancellationToken);

    /// <summary>Изпълнява всичко в една транзакция. Част от проверките сървърът прави едва при потвърждаването ѝ.</summary>
    private Task ExecuteAsync(IReadOnlyList<string> statements, Func<FbConnection, FbTransaction, CancellationToken, Task>? check, string unchanged, CancellationToken cancellationToken)
    {
        RequireWrites();
        return UseAsync(async (connection, transaction, token) =>
        {
            if (check is not null)
                await check(connection, transaction, token);
            foreach (var sql in statements)
            {
                await using var command = Command(connection, transaction, sql);
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
            }
            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }, cancellationToken, 0, unchanged);
    }

    private void RequireWrites()
    {
        if (!AllowWrites)
            throw new InvalidOperationException(Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
    }

    /// <summary>Таблиците и изгледите се трият поотделно. Цялата база е файл на сървъра и не се трие оттук.</summary>
    public override Task<DropPlan> PlanDropAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (names is null)
            throw new InvalidOperationException(Tr("Базата е файл на сървъра и не може да се изтрие оттук."));
        return UseAsync((connection, transaction, token) => PlanDropAsync(connection, transaction, schema, names, token), cancellationToken, 120);
    }

    private async Task<DropPlan> PlanDropAsync(FbConnection connection, FbTransaction transaction, string schema, IReadOnlyList<string> names, CancellationToken token)
    {
        Task<List<T>> Read<T>(string sql, Func<System.Data.Common.DbDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token);
        var found = (await Read($"SELECT r.RDB$RELATION_NAME, CASE WHEN r.RDB$VIEW_BLR IS NULL THEN 0 ELSE 1 END FROM {Listed} ORDER BY 1",
            reader => (Name: Word(reader, 0), View: reader.GetInt32(1) == 1))).Where(item => names.Contains(item.Name)).ToArray();
        if (found.Length == 0)
            throw new InvalidOperationException(Tr("Избраното вече не съществува."));
        var chosen = found.Select(item => item.Name).ToHashSet();
        var keys = (await Read("""
            SELECT k.RDB$CONSTRAINT_NAME, k.RDB$RELATION_NAME, p.RDB$RELATION_NAME FROM RDB$REF_CONSTRAINTS r
            JOIN RDB$RELATION_CONSTRAINTS k ON k.RDB$CONSTRAINT_NAME = r.RDB$CONSTRAINT_NAME JOIN RDB$RELATION_CONSTRAINTS p ON p.RDB$CONSTRAINT_NAME = r.RDB$CONST_NAME_UQ ORDER BY 2, 1
            """, reader => (Name: Word(reader, 0), From: Word(reader, 1), To: Word(reader, 2)))).Where(key => chosen.Contains(key.To) && key.From != key.To).ToArray();
        // При тригер има значение на коя таблица е: този на изтритата изчезва с нея. Изчислимите колони са с името на служебния си тип.
        var uses = (await Read("""
            SELECT DISTINCT d.RDB$DEPENDENT_NAME, d.RDB$DEPENDENT_TYPE, d.RDB$DEPENDED_ON_NAME, COALESCE(g.RDB$RELATION_NAME, cf.RDB$RELATION_NAME), COALESCE(g.RDB$SYSTEM_FLAG, 0)
            FROM RDB$DEPENDENCIES d LEFT JOIN RDB$TRIGGERS g ON d.RDB$DEPENDENT_TYPE = 2 AND g.RDB$TRIGGER_NAME = d.RDB$DEPENDENT_NAME
            LEFT JOIN RDB$RELATION_FIELDS cf ON d.RDB$DEPENDENT_TYPE = 3 AND cf.RDB$FIELD_SOURCE = d.RDB$DEPENDENT_NAME
            WHERE d.RDB$DEPENDED_ON_TYPE IN (0, 1) AND d.RDB$DEPENDENT_TYPE <> 6 ORDER BY 1, 3
            """, reader => (Name: Word(reader, 0), Type: reader.GetInt32(1), To: Word(reader, 2), Owner: reader.IsDBNull(3) ? "" : Word(reader, 3), System: reader.GetInt32(4) != 0)))
            .Where(use => chosen.Contains(use.To) && !use.System && !chosen.Contains(use.Type == 1 ? use.Name : use.Owner)).ToArray();
        var links = keys.Where(key => !chosen.Contains(key.From)).Select(key => Tr($"{key.From} (външен ключ към {key.To})"))
            .Concat(uses.Select(use => Tr($"{(use.Type == 3 ? Tr("изчислима колона в") : DependentWord(use.Type))} {(use.Type == 3 ? use.Owner : use.Name)} (ползва {use.To})"))).Distinct().ToArray();
        var blocked = links.Length == 0 ? null : Tr($"Извън избраното има обекти, които зависят от него: {MySqlBrowser.Some(links)}. Първо махни връзката или изтрий и тях.");

        // Таблиците, които сочат една към друга, не могат да се изтрият, докато връзките са там.
        var statements = keys.Where(key => chosen.Contains(key.From)).Select(key => $"ALTER TABLE {Quote(key.From)} DROP CONSTRAINT {Quote(key.Name)}").ToList();
        var between = (await Read("SELECT DISTINCT d.RDB$DEPENDENT_NAME, d.RDB$DEPENDED_ON_NAME FROM RDB$DEPENDENCIES d WHERE d.RDB$DEPENDENT_TYPE = 1 AND d.RDB$DEPENDED_ON_TYPE IN (0, 1)",
            reader => (From: Word(reader, 0), To: Word(reader, 1)))).Where(use => use.From != use.To).ToLookup(use => use.To, use => use.From);
        // Първо се трие изгледът, който никой от останалите не ползва.
        var waiting = found.OrderBy(item => !item.View).ToList();
        while (waiting.Count > 0)
        {
            var next = Math.Max(0, waiting.FindIndex(item => !between[item.Name].Any(user => waiting.Any(other => other.Name == user))));
            statements.Add($"DROP {(waiting[next].View ? "VIEW" : "TABLE")} {Quote(waiting[next].Name)}");
            waiting.RemoveAt(next);
        }
        var triggers = (await Read("SELECT RDB$TRIGGER_NAME, RDB$RELATION_NAME FROM RDB$TRIGGERS WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0 AND RDB$RELATION_NAME IS NOT NULL ORDER BY 1",
            reader => (Name: Word(reader, 0), Table: Word(reader, 1)))).Where(item => chosen.Contains(item.Table)).Select(item => item.Name).ToArray();
        List<DropItem> items = [];
        long total = 0;
        foreach (var item in found.OrderBy(item => item.View))
        {
            var rows = item.View ? 0 : (await Read($"SELECT COUNT(*) FROM {Quote(item.Name)}", reader => reader.GetInt64(0))).Single();
            total += rows;
            items.Add(new DropItem(item.Name, item.View, item.View ? Tr("изглед") : rows > 0 ? Tr($"{rows:N0} реда") : Tr("празна")));
        }
        return new DropPlan(schema, names, items, total, 0, triggers, [], [], blocked, statements)
        {
            Notes = triggers.Length > 0 ? [Tr("Генераторите, от които тригерите взимат номера, остават.")] : []
        };
    }

    public override async Task DropAsync(DropPlan plan, CancellationToken cancellationToken)
    {
        // Прегледът брои редовете. Ако е в същата транзакция, сървърът приема, че таблицата още се ползва, и отказва да я изтрие.
        var now = await PlanDropAsync(plan.Schema, plan.Names, cancellationToken);
        if (now.Blocked is not null)
            throw new InvalidOperationException(now.Blocked);
        if (!plan.Same(now))
            throw new InvalidOperationException(Tr("Съдържанието е променено след прегледа. Нищо не е изтрито. Затвори прозореца и прегледай отново."));
        await ExecuteAsync(plan.Statements, null, Tr("Нищо не е изтрито."), cancellationToken);
    }

    public override Task<bool> ExistsAsync(string schema) => Task.FromResult(true);
}
