using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Съставя заявките за структурата в SQL Server. Изпълняват се в една транзакция.</summary>
internal static partial class SqlServerStructure
{
    /// <summary>Допълнение към изключена проверка или външен ключ. Такова нещо не се пресъздава оттук.</summary>
    public static readonly string Disabled = Tr(" (изключено)");

    public static readonly string ForeignUse = Tr("външния ключ "), CheckUse = Tr("проверката "), IndexUse = Tr("индекса "), InboundUse = Tr("външният ключ "), FilterUse = Tr("индексът с условие ");

    /// <summary>Връща null, ако няма промени. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan? Plan(SqlTable table, StructureEdit edit)
    {
        var from = edit.From;
        var target = Name(table);
        // Първо се маха старото, после се сменят имената и типовете и накрая се добавя новото, вече с новите имена.
        List<string> keyDrops = [], indexDrops = [], defaultDrops = [], columnDrops = [], renames = [], alters = [], adds = [], defaults = [], checks = [],
            foreign = [], comments = [], warnings = [];

        var goneKeys = edit.DroppedForeignKeys.Select(key => key.Name).ToHashSet();
        foreach (var key in edit.DroppedForeignKeys)
        {
            keyDrops.Add(DropConstraint(key.Name));
            warnings.Add(Tr($"Без външния ключ {key.Name} сървърът вече не пази връзката между таблиците."));
        }

        var dropped = edit.Columns.Where(column => column.Draft is null).Select(column => column.Original!).ToArray();
        bool IsDropped(string column) => dropped.Any(item => item.Values.Name == column);
        // Индексите, които ще ги няма. Условието им вече не пази колоните.
        var goneFilters = edit.Indexes.Where(index => index.Original is { } old && (index.Draft is null || old.Locked && old.Values.Parts.Any(part => IsDropped(part.Column))))
            .Select(index => FilterUse + index.Original!.Values.Name).ToHashSet();
        var kept = edit.Columns.Where(column => column.Draft is not null).Select(column => column with { Draft = Trimmed(column.Draft!) }).ToArray();
        var names = Names(kept.Select(column => column.Draft!));
        if (kept.Count(column => column.Draft!.DefaultKind == DefaultKind.AutoIncrement) > 1)
            throw new FormatException(Tr("Само една колона в таблицата може да е IDENTITY."));
        var newNames = kept.Where(column => column.Original is not null).ToDictionary(column => column.Original!.Values.Name, column => column.Draft!.Name);

        // Проверка, която пречи на промяната, се маха и се добавя наново с новото име на колоната.
        HashSet<string> goneChecks = [], movedChecks = [];
        void MoveChecks(string column)
        {
            foreach (var name in UsedBy(column, CheckUse).Where(name => !goneChecks.Contains(name) && movedChecks.Add(name)))
            {
                var definition = CheckDefinition(name);
                if (definition.EndsWith(Disabled, StringComparison.Ordinal))
                    throw new FormatException(Tr($"Проверката {name} ползва {column} и е изключена. Първо я включи или махни на сървъра."));
                keyDrops.Add(DropConstraint(name));
                // Без EXEC целият показан текст не може да се изпълни наведнъж: сървърът търси новото име, преди да го е сменил.
                checks.Add($"EXEC({Literal($"ALTER TABLE {target} ADD {Renamed(definition, newNames)}")})");
            }
        }

        // Изчислимите са първи, защото пазят колоните, от които се смятат.
        foreach (var column in dropped.OrderByDescending(column => column.Locked))
        {
            var name = column.Values.Name;
            RequireFree(name, Tr("махнеш"), inbound: true);
            columnDrops.Add($"ALTER TABLE {target} DROP COLUMN {Quote(name)}");
            warnings.Add(Tr($"Данните в {name} ще се изтрият и не могат да се върнат."));
            foreach (var key in UsedBy(name, ForeignUse).Where(goneKeys.Add))
            {
                keyDrops.Add(DropConstraint(key));
                warnings.Add(Tr($"Заедно с {name} се маха и външният ключ {key}."));
            }
            foreach (var check in UsedBy(name, CheckUse).Where(goneChecks.Add))
            {
                keyDrops.Add(DropConstraint(check));
                warnings.Add(Tr($"Заедно с {name} се маха и проверката {check}."));
            }
            if (column.DefaultName.Length > 0)
                defaultDrops.Add(DropConstraint(column.DefaultName));
        }

        Rename();
        // Колоните, чиито индекси пречат на промяната.
        HashSet<string> rebuilt = [], widened = [];
        foreach (var (original, draft) in kept)
        {
            if (original is null)
            {
                adds.Add($"ALTER TABLE {target} ADD {Definition(draft!)}" +
                    // Иначе наличните редове остават с NULL въпреки стойността по подразбиране.
                    (draft!.Nullable && DefaultSql(draft).Length > 0 ? " WITH VALUES" : ""));
                if (draft.Comment.Length > 0)
                    comments.Add(CommentSql(table, draft.Name, "", draft.Comment));
                if (!draft.Nullable && draft.DefaultKind == DefaultKind.None && Canonical(draft.Type) != "timestamp")
                    warnings.Add(Tr($"{draft.Name} не допуска NULL и няма стойност по подразбиране. Ако в таблицата има редове, сървърът отказва цялата промяна."));
            }
            else if (original.Values != draft)
                Change(original, original.Values, draft!);
        }

        List<IndexEdit> added = [];
        // Индекс, който не е споменат, остава, но може да се наложи да се създаде наново.
        var untouched = from.Indexes.Where(index => !edit.Indexes.Any(item => item.Original == index)).Select(index => new IndexEdit(index, index.Values with
        {
            Parts = index.Values.Parts.Where(part => !IsDropped(part.Column)).Select(part => part with { Column = newNames.GetValueOrDefault(part.Column, part.Column) }).ToArray()
        }));
        foreach (var index in edit.Indexes.Concat(untouched))
        {
            if (index.Original is not { } original)
            {
                added.Add(index);
                continue;
            }
            var label = original.Values.Kind == IndexKind.Primary ? Tr("Първичният ключ") : Tr($"Индексът {original.Values.Name}");
            var lost = original.Values.Parts.Where(part => IsDropped(part.Column)).Select(part => part.Column).ToArray();
            var touched = original.Values.Parts.Any(part => rebuilt.Contains(part.Column) || original.Values.Kind == IndexKind.Primary && widened.Contains(part.Column));
            if (index.Draft is { } draft)
            {
                if (original.Locked && lost.Length == 0)
                {
                    if (touched || !draft.Parts.Select(part => part.Column).SequenceEqual(original.Values.Parts.Select(part => newNames[part.Column])))
                        throw new FormatException(Tr($"{label} е с настройки, които не могат да се пресъздадат оттук. Първо го махни."));
                    continue;
                }
                if (!touched && lost.Length == 0 && IsSame(index, edit.Columns))
                    continue;
                if (!touched && lost.Length == 0 && IsSame(index with { Draft = draft with { Name = original.Values.Name } }, edit.Columns))
                {
                    renames.Add(RenameSql($"{target}.{Quote(original.Values.Name)}", draft.Name, Tr("индекса"), "INDEX"));
                    continue;
                }
                if (lost.Length > 0)
                    warnings.Add(original.Locked || draft.Parts.Count == 0 ? Tr($"Заедно с {string.Join(", ", lost)} изчезва и {(original.Values.Kind == IndexKind.Primary ? Tr("първичният ключ") : Tr($"индексът {original.Values.Name}"))}.")
                        : Tr($"{label} остава без {string.Join(", ", lost)}."));
                if (!original.Locked && (draft.Parts.Count > 0 || lost.Length == 0))
                    added.Add(index);
            }
            else if (original.Values.Kind == IndexKind.Primary && !edit.Indexes.Any(other => other.Draft?.Kind == IndexKind.Primary))
                warnings.Add(Tr("Без първичен ключ редовете могат да се редактират в Handy DB само ако има уникален индекс върху колони без NULL."));
            var drop = IsConstraint(original) ? DropConstraint(original.Values.Name) : $"DROP INDEX {Quote(original.Values.Name)} ON {target}";
            // Групиращият индекс подрежда самата таблица. Ако се махне пръв, останалите се създават два пъти.
            if (IsClustered(original))
                indexDrops.Add(drop);
            else
                indexDrops.Insert(0, drop);
        }

        List<string> created = [];
        foreach (var (original, draft) in added.OrderBy(index => index.Original is null || !IsClustered(index.Original)))
        {
            Check(draft!, names);
            created.Add(IndexSql(table, draft!, original, from.Indexes.Select(index => index.Values.Name), alter: true));
            if (draft!.Kind is IndexKind.Primary or IndexKind.Unique && (original is null || !original.Values.Parts.Select(part => part.Column).ToHashSet()
                .SetEquals(draft.Parts.Select(part => newNames.FirstOrDefault(name => name.Value == part.Column).Key ?? ""))))
                warnings.Add(Tr($"Ако в {WriteParts(draft.Parts)} има повтарящи се стойности, сървърът отказва цялата промяна."));
            WarnNull(draft, names, warnings);
        }
        if (added.Count > 0)
            warnings.Add(Tr("Докато индексът се създава, останалите чакат, за да четат и пишат в таблицата."));

        foreach (var key in edit.NewForeignKeys)
        {
            foreign.Add($"ALTER TABLE {target} ADD {ForeignSql(table, key, names)}");
            warnings.Add(Tr($"Ако в {WriteParts(key.Columns)} има стойност, която липсва в {key.Table.Trim()}, сървърът отказва цялата промяна.") +
                (key.OnDelete == "CASCADE" ? " " + Cascade(key) : ""));
        }
        WarnUnindexed(edit, warnings);
        if (edit.Comment != from.Comment)
            comments.Add(CommentSql(table, null, from.Comment, edit.Comment));
        // Сървърът не следи кои колони ползват обикновените изгледи и процедури.
        if ((columnDrops.Count > 0 || renames.Any(sql => sql.EndsWith("'COLUMN'", StringComparison.Ordinal))) &&
            from.Uses.Where(use => use.Column.Length == 0).Select(use => use.What).ToArray() is { Length: > 0 } users)
            warnings.Add(Tr($"Таблицата се ползва от {MySqlBrowser.Some(users)}. Ако там се споменава махната или преименувана колона, ще спрат да работят."));

        string[] statements = [.. keyDrops, .. indexDrops, .. defaultDrops, .. columnDrops, .. renames, .. alters, .. adds, .. defaults, .. created, .. checks, .. foreign, .. comments];
        return statements.Length == 0 ? null : Build(statements, statements.Length, warnings.Distinct().ToArray());

        string DropConstraint(string name) => $"ALTER TABLE {target} DROP CONSTRAINT {Quote(name)}";

        IEnumerable<string> UsedBy(string column, string what) => from.Uses.Where(use => use.Column == column && !use.Blocks && use.What.StartsWith(what, StringComparison.Ordinal))
            .Select(use => use.What[what.Length..]).Distinct().ToArray();

        string CheckDefinition(string name) => from.Checks.First(check => check.StartsWith($"CONSTRAINT {Quote(name)} ", StringComparison.Ordinal));

        // Сървърът отказва такава промяна. По-добре да се разбере веднага.
        void RequireFree(string column, string action, bool inbound = false, bool keys = false)
        {
            var users = from.Uses.Where(use => use.Column == column && use.Blocks && !(use.Generated is { } other && IsDropped(other)) && !goneFilters.Contains(use.What) &&
                (inbound || !use.What.StartsWith(InboundUse, StringComparison.Ordinal))).Select(use => use.What)
                .Concat(keys ? UsedBy(column, ForeignUse).Where(key => !goneKeys.Contains(key)).Select(key => InboundUse + key) : []).Distinct().ToArray();
            if (users.Length > 0)
                throw new FormatException(Tr($"Не можеш да {action} {column}, докато я ползва {string.Join(", ", users)}. Първо махни или промени това, което я ползва."));
        }

        void Rename()
        {
            bool Same(string one, string other) => one.Equals(other, StringComparison.OrdinalIgnoreCase);
            var taken = from.Columns.Select(column => column.Values.Name).Where(name => !IsDropped(name)).ToList();
            var waiting = kept.Where(column => column.Original is not null && column.Original.Values.Name != column.Draft!.Name)
                .Select(column => (Old: column.Original!.Values.Name, New: column.Draft!.Name)).ToList();
            while (waiting.Count > 0)
            {
                var next = waiting.FindIndex(item => Same(item.Old, item.New) || !taken.Any(name => Same(name, item.New)));
                if (next < 0)
                    throw new FormatException(Tr("Две колони не могат да си разменят имената наведнъж. Преименувай ги на два пъти."));
                var (old, name) = waiting[next];
                waiting.RemoveAt(next);
                taken.Remove(old);
                taken.Add(name);
                RequireFree(old, Tr("преименуваш"));
                MoveChecks(old);
                renames.Add(RenameSql($"{target}.{Quote(old)}", name, Tr("колоната"), "COLUMN"));
                warnings.Add(Tr($"Изгледите, процедурите и програмите, които ползват {old}, няма да я намират с новото име."));
            }
        }

        void Change(ExistingColumn original, ColumnDraft old, ColumnDraft draft)
        {
            if (original.Locked && (draft with { Name = old.Name, Comment = old.Comment }) != old)
                throw new FormatException(Tr($"Колоната {old.Name} може само да се преименува или махне: {original.Kept}."));
            if (draft.DefaultKind == DefaultKind.AutoIncrement != (old.DefaultKind == DefaultKind.AutoIncrement))
                throw new FormatException(Tr($"SQL Server не може да добави или махне IDENTITY на налична колона. Вместо {old.Name} добави нова колона с номер."));
            if (draft.DefaultKind == DefaultKind.AutoIncrement)
                RequireCounter(draft);
            var type = original.Locked ? old.Type : TypeSql(draft);
            var retyped = Canonical(old.Type) != Canonical(type);
            var recollated = IsText(type) && draft.Collation.Trim() != old.Collation;
            var redefault = draft.DefaultKind != old.DefaultKind || draft.Default != old.Default;
            var tightened = old.Nullable && !draft.Nullable;
            var altered = retyped || recollated || old.Nullable != draft.Nullable;
            var wider = !recollated && !tightened && (!retyped || IsWider(old.Type, type));
            if (altered)
            {
                RequireFree(old.Name, Tr("промениш типа на"), inbound: true, keys: retyped || recollated);
                (wider ? widened : rebuilt).Add(old.Name);
                if ((retyped || recollated) && !wider)
                    MoveChecks(old.Name);
                alters.Add($"ALTER TABLE {target} ALTER COLUMN {Quote(draft.Name)} {type}{CollationSql(draft)}{(draft.Nullable ? " NULL" : " NOT NULL")}");
                if (retyped && !wider)
                    warnings.Add(Tr($"{old.Name}: {old.Type} става {type}. Ако стойност не се побира или не може да се преобразува, сървърът отказва цялата промяна, " +
                        $"но дробна част или час може да се закръглят или отрежат."));
                if (IsText(type) && Base(type)[0] != 'n' && (IsText(old.Type) && Base(old.Type)[0] == 'n' || recollated))
                    warnings.Add(Tr($"{old.Name}: знаците, които ги няма в кодировката на {type}, стават на въпросителни без грешка. За кирилица обикновено трябва nvarchar."));
                if (tightened)
                    warnings.Add(Tr($"Ако в {old.Name} вече има NULL, сървърът отказва цялата промяна."));
            }
            if (original.DefaultName.Length > 0 && (redefault || altered && !wider))
                defaultDrops.Add(DropConstraint(original.DefaultName));
            else if (!redefault)
                original = original with { DefaultName = "" };
            if ((redefault || original.DefaultName.Length > 0) && DefaultSql(draft) is { Length: > 0 } value)
                defaults.Add($"ALTER TABLE {target} ADD {(original.DefaultName.Length > 0 ? $"CONSTRAINT {Quote(original.DefaultName)} " : "")}{value} FOR {Quote(draft.Name)}");
            if (draft.Comment != old.Comment)
                comments.Add(CommentSql(table, draft.Name, old.Comment, draft.Comment));
        }
    }

    /// <summary>Заявките за нова таблица. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan Create(SqlTable table, StructureEdit edit)
    {
        table = table with { Name = table.Name.Trim() };
        var target = $"{Quote(table.Schema)}.{NewName(table.Name, Tr("таблицата"))}";
        var columns = edit.Columns.Select(column => Trimmed(column.Draft!)).ToArray();
        var names = Names(columns);
        if (columns.Count(column => column.DefaultKind == DefaultKind.AutoIncrement) > 1)
            throw new FormatException(Tr("Само една колона в таблицата може да е IDENTITY."));
        var lines = columns.Select(Definition).ToList();
        List<string> after = [], warnings = [];
        foreach (var index in edit.Indexes.Select(index => index.Draft!))
        {
            Check(index, names);
            var sql = IndexSql(table, index, null, edit.Indexes.Select(other => other.Draft!.Name.Trim()), alter: false);
            (sql.StartsWith("CREATE", StringComparison.Ordinal) ? after : lines).Add(sql);
            WarnNull(index, names, warnings);
        }
        foreach (var key in edit.NewForeignKeys)
        {
            lines.Add(ForeignSql(table, key, names));
            if (key.OnDelete == "CASCADE")
                warnings.Add(Cascade(key));
        }
        WarnUnindexed(edit, warnings);
        if (edit.Comment.Length > 0)
            after.Add(CommentSql(table, null, "", edit.Comment));
        after.AddRange(columns.Where(column => column.Comment.Length > 0).Select(column => CommentSql(table, column.Name, "", column.Comment)));
        return Build([$"CREATE TABLE {target} (\n  {string.Join(",\n  ", lines)}\n)", .. after], 1, warnings);
    }

    public static StructurePlan NewSchema(string name) => Build([$"CREATE SCHEMA {NewName(name, Tr("схемата"))}"], 1, []);

    public static StructurePlan NewDatabase(string name, string collation) =>
        Build([$"CREATE DATABASE {NewName(name, Tr("базата"))}" + (collation.Length == 0 ? "" : " COLLATE " + CollationName(collation))], 1, []);

    private static StructurePlan Build(IReadOnlyList<string> statements, int count, IReadOnlyList<string> warnings) =>
        new(statements.Count == 1 ? statements[0] : $"SET XACT_ABORT ON;\nBEGIN TRANSACTION;\n\n{string.Join(";\n\n", statements)};\n\nCOMMIT", count, warnings, [])
        {
            Statements = statements
        };

    public static bool IsSame(IndexEdit index, IReadOnlyList<ColumnEdit> columns) => PostgresStructure.IsSame(index, columns);

    public static bool IsConstraint(TableIndex index) => index.Definition.StartsWith("CONSTRAINT ", StringComparison.Ordinal);

    private static bool IsClustered(TableIndex index) => index.Options.StartsWith("CLUSTERED", StringComparison.Ordinal);

    /// <summary>Чете списък като station_id, [Дата на запис] DESC.</summary>
    public static IReadOnlyList<IndexPart> ReadParts(string text)
    {
        List<IndexPart> parts = [];
        if (string.IsNullOrWhiteSpace(text))
            return parts;
        for (var at = 0; ;)
        {
            var match = Part().Match(text, at);
            if (!match.Success)
                throw new FormatException(Tr($"„{text[at..].Trim()}“ не е колона. Примери: note или note DESC. Име с особени знаци се пише в квадратни скоби."));
            var name = match.Groups[1].Value;
            parts.Add(new IndexPart(name[0] == '[' ? name[1..^1].Replace("]]", "]") : name, "", match.Groups[2].Value.Equals("DESC", StringComparison.OrdinalIgnoreCase)));
            at = match.Index + match.Length;
            if (match.Groups[3].Length == 0)
                return parts;
        }
    }

    public static string WriteParts(IEnumerable<IndexPart> parts) => string.Join(", ", parts.Select(part =>
        (Plain().IsMatch(part.Column) ? part.Column : Quote(part.Column)) + (part.Descending ? " DESC" : "")));

    /// <summary>Стойността от сървъра, например (N'нов') или ((0)), разделена на вид и текст.</summary>
    public static (DefaultKind Kind, string Text) ReadDefault(string expression)
    {
        while (Enclosed(expression))
            expression = expression[1..^1].Trim();
        return expression.Length == 0 ? (DefaultKind.None, "")
            : DefaultLiteral().Match(expression) is { Success: true } literal ? (DefaultKind.Value, literal.Groups[1].Value.Replace("''", "'"))
            : Number().IsMatch(expression) ? (DefaultKind.Value, expression) : (DefaultKind.Expression, expression);
    }

    // Първата скоба се затваря чак с последната.
    private static bool Enclosed(string text)
    {
        if (text is not ['(', .., ')'])
            return false;
        var depth = 0;
        var bare = Quoted().Replace(text, match => new string('x', match.Length));
        for (var at = 0; at < bare.Length; at++)
        {
            depth += bare[at] == '(' ? 1 : bare[at] == ')' ? -1 : 0;
            if (depth == 0)
                return at == bare.Length - 1;
        }
        return false;
    }

    public static bool IsText(string type) => Base(type) is "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext" or "sysname";

    private static string Canonical(string type)
    {
        type = Spaces().Replace(type.Trim().ToLowerInvariant(), "");
        var name = type.Split('(')[0];
        var limits = type[name.Length..];
        return (name, limits) switch
        {
            ("integer", _) => "int",
            ("dec" or "numeric" or "decimal", "") => "decimal(18,0)",
            ("dec" or "numeric" or "decimal", _) => "decimal" + (limits.Contains(',') ? limits : limits.Replace(")", ",0)")),
            ("datetime2" or "datetimeoffset" or "time", "") => name + "(7)",
            ("float", { Length: > 0 }) => int.TryParse(limits.Trim('(', ')'), out var bits) && bits <= 24 ? "real" : "float",
            ("rowversion", _) => "timestamp",
            _ => type
        };
    }

    private static string Base(string type) => Canonical(type).Split('(')[0];

    // При тези промени сървърът сменя само описанието на колоната и не пипа индексите.
    private static bool IsWider(string from, string to) => Base(from) == Base(to) && Base(to) is "varchar" or "nvarchar" or "varbinary" &&
        int.TryParse(Canonical(from).Split('(', ')').ElementAtOrDefault(1), out var old) && int.TryParse(Canonical(to).Split('(', ')').ElementAtOrDefault(1), out var next) &&
        Base(from) == Base(to) && next >= old;

    private static ColumnDraft Trimmed(ColumnDraft draft) => draft with { Name = draft.Name.Trim() };

    private static string TypeSql(ColumnDraft draft)
    {
        var type = draft.Type.Trim();
        if (!TypeName().IsMatch(type))
            throw new FormatException(Tr($"Въведи валиден тип за {draft.Name}, например nvarchar(80)."));
        // Без дължина сървърът приема един знак.
        return type.ToLowerInvariant() is "varchar" or "nvarchar" or "varbinary" or "char" or "nchar" or "binary"
            ? throw new FormatException(Tr($"Въведи дължина за {draft.Name}, например {type}(50){(type.Contains("var", StringComparison.OrdinalIgnoreCase) ? Tr($" или {type}(max)") : "")}.")) : type;
    }

    private static string CollationSql(ColumnDraft draft) =>
        draft.Collation.Trim() is not { Length: > 0 } name || !IsText(draft.Type) ? "" : " COLLATE " + CollationName(name);

    private static string CollationName(string name) => Plain().IsMatch(name) ? name : throw new FormatException(Tr($"Няма подредба {name}."));

    private static string Definition(ColumnDraft draft)
    {
        var sql = $"{NewName(draft.Name, Tr("колоната"))} {TypeSql(draft)}{CollationSql(draft)}";
        var nullable = draft.Nullable ? " NULL" : " NOT NULL";
        if (draft.DefaultKind == DefaultKind.AutoIncrement)
        {
            RequireCounter(draft);
            return sql + " IDENTITY(1,1)" + nullable;
        }
        return DefaultSql(draft) is { Length: > 0 } value ? $"{sql}{nullable} {value}" : sql + nullable;
    }

    private static string DefaultSql(ColumnDraft draft)
    {
        if (draft.DefaultKind == DefaultKind.Expression)
            return $"DEFAULT ({Fragment(draft.Default, Tr($"Въведи валиден израз по подразбиране за {draft.Name}."))})";
        if (draft.DefaultKind != DefaultKind.Value)
            return "";
        var type = Base(draft.Type);
        if (type != "bit" && !SqlServerBrowser.IsNumeric(type))
            return "DEFAULT " + Literal(draft.Default);
        // Иначе сървърът приема стойността, но после отказва всеки нов ред.
        var value = draft.Default.Trim();
        return type == "bit" ? value.ToLowerInvariant() switch
        {
            "1" or "true" => "DEFAULT 1", "0" or "false" => "DEFAULT 0", _ => throw new FormatException(Tr($"Стойността по подразбиране на {draft.Name} трябва да е 0 или 1."))
        } : Number().IsMatch(value) ? "DEFAULT " + value : throw new FormatException(Tr($"Стойността по подразбиране на {draft.Name} трябва да е число, с точка пред дробната част."));
    }

    private static void RequireCounter(ColumnDraft draft)
    {
        if (Base(draft.Type) is not ("int" or "bigint" or "smallint" or "tinyint") && !(Canonical(draft.Type) is var type && type.StartsWith("decimal(", StringComparison.Ordinal) && type.EndsWith(",0)", StringComparison.Ordinal)))
            throw new FormatException(Tr($"{draft.Name} трябва да е int, bigint, smallint или tinyint, за да получава номер от сървъра."));
        if (draft.Nullable)
            throw new FormatException(Tr($"{draft.Name} получава номер от сървъра и не може да допуска NULL."));
    }

    /// <summary>Options на наличен индекс са CLUSTERED или NONCLUSTERED и след интервал останалите настройки.</summary>
    private static string IndexSql(SqlTable table, IndexDraft index, TableIndex? original, IEnumerable<string> taken, bool alter)
    {
        var parts = string.Join(", ", index.Parts.Select(part => Quote(part.Column) + (part.Descending ? " DESC" : "")));
        var name = index.Name.Trim();
        var (layout, settings) = original?.Options.Split(' ', 2) switch { [var first, var rest] => (first + " ", " " + rest), [var only] when only.Length > 0 => (only + " ", ""), _ => ("", "") };
        if (index.Kind == IndexKind.Primary)
            return $"{(alter ? $"ALTER TABLE {Name(table)} ADD " : "")}{(original?.Values.Kind == IndexKind.Primary ? $"CONSTRAINT {Quote(original.Values.Name)} " : "")}PRIMARY KEY {layout}({parts}){settings}";
        // Наличен уникален индекс остава индекс, а ограничението остава ограничение.
        if (index.Kind == IndexKind.Unique && (original is null || IsConstraint(original) || original.Values.Kind != IndexKind.Unique))
            return $"{(alter ? $"ALTER TABLE {Name(table)} ADD " : "")}{(name.Length == 0 ? "" : $"CONSTRAINT {NewName(name, Tr("индекса"))} ")}UNIQUE {layout}({parts}){settings}";
        if (name.Length == 0)
        {
            // За обикновен индекс сървърът не измисля име.
            var free = $"IX_{table.Name}_{string.Join('_', index.Parts.Select(part => part.Column))}";
            free = free.Length > 120 ? free[..120] : free;
            name = Enumerable.Range(1, 1000).Select(number => number == 1 ? free : $"{free}_{number}").First(name => !taken.Contains(name, StringComparer.OrdinalIgnoreCase));
        }
        return $"CREATE {(index.Kind == IndexKind.Unique ? "UNIQUE " : "")}{layout}INDEX {NewName(name, Tr("индекса"))} ON {Name(table)} ({parts}){settings}";
    }

    private static string ForeignSql(SqlTable table, ForeignKeyDraft key, ILookup<string, ColumnDraft> names)
    {
        Check(key.Columns, Tr("външния ключ"), names);
        var target = key.Table.Trim();
        if (target.Length == 0 || key.References.Count != key.Columns.Count)
            throw new FormatException(Tr("Избери таблица за външния ключ и същия брой колони в нея."));
        if (key.Columns.Concat(key.References).Any(part => part.Descending))
            throw new FormatException(Tr("Колоните на външния ключ нямат посока. Махни DESC."));
        var path = target.Contains('.') ? target.Split('.', 2) : [table.Schema, target];
        static string List(IEnumerable<IndexPart> parts) => string.Join(", ", parts.Select(part => Quote(part.Column)));
        return (key.Name.Trim().Length == 0 ? "" : $"CONSTRAINT {NewName(key.Name, Tr("външния ключ"))} ") +
            $"FOREIGN KEY ({List(key.Columns)}) REFERENCES {string.Join('.', path.Select(Quote))} ({List(key.References)}) " +
            $"ON DELETE {key.OnDelete} ON UPDATE {key.OnUpdate}";
    }

    private static string Cascade(ForeignKeyDraft key) => Tr($"След това изтриване на ред в {key.Table.Trim()} ще трие и свързаните редове тук.");

    private static void WarnUnindexed(StructureEdit edit, List<string> warnings)
    {
        foreach (var key in edit.NewForeignKeys.Where(key => key.Columns.Count > 0 &&
            !edit.Indexes.Any(index => index.Draft?.Parts.FirstOrDefault()?.Column == key.Columns[0].Column)))
            warnings.Add(Tr($"SQL Server не създава сам индекс за външния ключ. При повече редове добави индекс върху {WriteParts(key.Columns)}."));
    }

    private static void WarnNull(IndexDraft index, ILookup<string, ColumnDraft> names, List<string> warnings)
    {
        if (index.Kind == IndexKind.Unique && index.Parts.All(part => names[part.Column].First().Nullable))
            warnings.Add(Tr($"В SQL Server уникалният индекс върху {WriteParts(index.Parts)} допуска само един ред с NULL."));
    }

    private static ILookup<string, ColumnDraft> Names(IEnumerable<ColumnDraft> columns)
    {
        var names = columns.ToLookup(column => column.Name, StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
            throw new FormatException(Tr("Таблицата трябва да има поне една колона."));
        if (names.Contains(""))
            throw new FormatException(Tr("Въведи име на всяка колона."));
        return names.FirstOrDefault(group => group.Count() > 1) is { } twice ? throw new FormatException(Tr($"Има две колони с име {twice.Key}.")) : names;
    }

    private static void Check(IndexDraft index, ILookup<string, ColumnDraft> names)
    {
        var name = index.Name.Trim();
        Check(index.Parts, index.Kind == IndexKind.Primary ? Tr("първичния ключ") : name.Length > 0 ? Tr($"индекса {name}") : Tr("новия индекс"), names);
        if (index.Kind == IndexKind.Primary && index.Parts.FirstOrDefault(part => names[part.Column].First().Nullable) is { } nullable)
            throw new FormatException(Tr($"{nullable.Column} е в първичния ключ и не може да допуска NULL."));
        // Кодът на текста без граница не се събира в индекс.
        if (index.Parts.FirstOrDefault(part => Canonical(names[part.Column].First().Type) is var type && (type.EndsWith("(max)", StringComparison.Ordinal) || type is "text" or "ntext" or "image" or "xml")) is { } large)
            throw new FormatException(Tr($"{large.Column} е {names[large.Column].First().Type.Trim()} и не може да е в индекс. Задай дължина, например nvarchar(200)."));
    }

    private static void Check(IReadOnlyList<IndexPart> parts, string label, ILookup<string, ColumnDraft> names)
    {
        if (parts.Count == 0)
            throw new FormatException(Tr($"Избери колони за {label}."));
        if (parts.FirstOrDefault(part => !names.Contains(part.Column)) is { } missing)
            throw new FormatException(Tr($"Няма колона {missing.Column} за {label}."));
    }

    private static string RenameSql(string path, string name, string what, string kind)
    {
        NewName(name, what);
        return $"EXEC sys.sp_rename {Literal(path)}, {Literal(name.Trim())}, '{kind}'";
    }

    // Сървърът пише имената в проверката винаги в скоби.
    private static string Renamed(string definition, Dictionary<string, string> names) => Quoted().Replace(definition, match =>
        match.Value[0] == '[' && match.Index > 0 && names.TryGetValue(match.Value[1..^1].Replace("]]", "]"), out var name) && !definition[..match.Index].EndsWith("CONSTRAINT ", StringComparison.Ordinal)
            ? Quote(name) : match.Value);

    /// <summary>Коментарите са в свойството MS_Description, което показват и другите програми.</summary>
    /// <param name="column">Null е самата таблица.</param>
    private static string CommentSql(SqlTable table, string? column, string before, string text)
    {
        if (text.Length > 3750)
            throw new FormatException(Tr("Коментарът може да е до 3750 знака."));
        var action = text.Length == 0 ? "drop" : before.Length == 0 ? "add" : "update";
        return $"EXEC sys.sp_{action}extendedproperty N'MS_Description', {(text.Length == 0 ? "" : Literal(text) + ", ")}'SCHEMA', {Literal(table.Schema)}, 'TABLE', {Literal(table.Name)}" +
            (column is null ? "" : $", 'COLUMN', {Literal(column)}");
    }

    private static string NewName(string name, string what)
    {
        name = name.Trim();
        return name.Length == 0 ? throw new FormatException(Tr($"Въведи име на {what}."))
            : name.Length <= 128 ? Quote(name) : throw new FormatException(Tr($"Името {name} е твърде дълго. Побират се 128 знака."));
    }

    // Въведеният израз не трябва да може да добави друго действие към заявката. Стои в скоби, затова е достатъчно неговите да са затворени.
    private static string Fragment(string text, string problem)
    {
        text = text.Trim();
        var bare = Quoted().Replace(text, "x");
        var depth = 0;
        var valid = text.Length > 0 && !bare.Contains("--") && !bare.Contains("/*") && bare.IndexOfAny(['\'', '"', ';', '[', ']']) < 0;
        foreach (var c in bare)
        {
            depth += c == '(' ? 1 : c == ')' ? -1 : 0;
            valid &= depth >= 0 && !(c == ',' && depth == 0);
        }
        return valid && depth == 0 ? text : throw new FormatException(problem);
    }

    private static string Literal(string text) => "N'" + text.Replace("'", "''") + "'";

    private static string Quote(string name) => SqlDialect.SqlServer.Quote(name);

    private static string Name(SqlTable table) => $"{Quote(table.Schema)}.{Quote(table.Name)}";

    [GeneratedRegex(@"'(?:[^']|'')*'|""(?:[^""]|"""")*""|\[(?:[^\]]|\]\])*\]")]
    private static partial Regex Quoted();
    [GeneratedRegex(@"\G\s*(\[(?:[^\]]|\]\])+\]|[^\s\[\](),]+)(?:\s+(ASC|DESC))?\s*(,|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Part();
    [GeneratedRegex(@"^[A-Za-z_]\w*$")]
    private static partial Regex Plain();
    [GeneratedRegex(@"^(?:(?:\[(?:[^\]]|\]\])+\]|\w+)\s*\.\s*)?(?:\[(?:[^\]]|\]\])+\]|\w+)(?:\s*\(\s*(?:max|\d+(?:\s*,\s*\d+)?)\s*\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex TypeName();
    [GeneratedRegex(@"^N?'((?:[^']|'')*)'$")]
    private static partial Regex DefaultLiteral();
    [GeneratedRegex(@"^[+-]?\d+(\.\d*)?(e[+-]?\d+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Number();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
