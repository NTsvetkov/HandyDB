using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Съставя заявките за структурата в PostgreSQL. Изпълняват се в една транзакция и никога не ползват CASCADE.</summary>
internal static partial class PostgresStructure
{
    /// <summary>Връща null, ако няма промени. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan? Plan(SqlTable table, StructureEdit edit)
    {
        var from = edit.From;
        var target = Name(table);
        // Първо се маха старото, после се сменят имената и накрая се добавя новото, вече с новите имена.
        List<string> indexDrops = [], drops = [], sequences = [], renames = [], changes = [], after = [], comments = [], warnings = [];

        foreach (var key in edit.DroppedForeignKeys)
        {
            drops.Add($"DROP CONSTRAINT {Quote(key.Name)}");
            warnings.Add(Tr($"Без външния ключ {key.Name} сървърът вече не пази връзката между таблиците."));
        }

        var dropped = edit.Columns.Where(column => column.Draft is null).Select(column => column.Original!).ToArray();
        bool IsDropped(string column) => dropped.Any(item => item.Values.Name == column);
        List<IndexEdit> added = [];
        foreach (var index in edit.Indexes)
        {
            if (index.Original is not { } original)
            {
                added.Add(index);
                continue;
            }
            var lost = original.Values.Parts.Any(part => IsDropped(part.Column));
            // Сървърът сам маха целия индекс заедно с всяка негова колона.
            if (index.Draft is { } left && lost && (original.Locked || left.Parts.Count == 0))
                continue;
            if (index.Draft is not null && IsSame(index, edit.Columns))
                continue;
            if (index.Draft is { } renamed && !lost && IsSame(index with { Draft = renamed with { Name = original.Values.Name } }, edit.Columns))
            {
                after.Add($"ALTER INDEX {Quote(table.Schema)}.{Quote(original.Values.Name)} RENAME TO {NewName(renamed.Name, Tr("индекса"))}");
                continue;
            }
            if (original.Options.Length > 0)
                drops.Add($"DROP CONSTRAINT {Quote(original.Options)}");
            else
                indexDrops.Add($"DROP INDEX {Quote(table.Schema)}.{Quote(original.Values.Name)}");
            if (index.Draft is not null)
                added.Add(index);
            else if (original.Values.Kind == IndexKind.Primary && !edit.Indexes.Any(other => other.Draft?.Kind == IndexKind.Primary))
                warnings.Add(Tr("Без първичен ключ редовете могат да се редактират в Handy DB само ако има уникален индекс върху колони без NULL."));
        }

        // Изчислимите са първи, защото пазят колоните, от които се смятат.
        foreach (var column in dropped.OrderByDescending(column => column.Locked))
        {
            var name = column.Values.Name;
            RequireFree(name, Tr("махнеш"));
            drops.Add($"DROP COLUMN {Quote(name)}");
            warnings.Add(Tr($"Данните в {name} ще се изтрият и не могат да се върнат."));
            var gone = from.Uses.Where(use => use.Column == name && !use.Blocks).Select(use => use.What).Distinct().ToArray();
            if (gone.Length > 0)
                warnings.Add(Tr($"Заедно с {name} сървърът маха и {string.Join(", ", gone)}."));
        }

        var kept = edit.Columns.Where(column => column.Draft is not null).ToArray();
        var names = Names(kept.Select(column => column.Draft!));
        Rename();
        List<string> rewritten = [];
        foreach (var (original, given) in kept)
        {
            var draft = given! with { Name = given.Name.Trim() };
            if (original is null)
            {
                changes.Add("ADD COLUMN " + Definition(draft));
                if (draft.Comment.Length > 0)
                    comments.Add(ColumnComment(draft));
                if (!draft.Nullable && draft.DefaultKind == DefaultKind.None)
                    warnings.Add(Tr($"{draft.Name} не допуска NULL и няма стойност по подразбиране. Ако в таблицата има редове, сървърът отказва цялата промяна."));
                if (draft.DefaultKind == DefaultKind.AutoIncrement || draft.DefaultKind == DefaultKind.Expression && Volatile().IsMatch(draft.Default))
                    rewritten.Add(draft.Name);
                continue;
            }
            if (original.Values != given)
                Change(original, original.Values, draft);
        }
        if (rewritten.Count > 0)
            warnings.Add(Tr($"Заради {string.Join(", ", rewritten)} сървърът презаписва цялата таблица и индексите ѝ. " +
                $"Дотогава никой не може да я чете, а на диска трябва място за още едно нейно копие."));

        foreach (var (original, draft) in added)
        {
            var index = draft!;
            Check(index, names);
            var sql = IndexSql(table, index, original);
            if (sql.StartsWith("CREATE", StringComparison.Ordinal))
                after.Add(sql);
            else
                changes.Add("ADD " + sql);
            if (index.Kind is IndexKind.Primary or IndexKind.Unique)
                warnings.Add(Tr($"Ако в {WriteParts(index.Parts)} има повтарящи се стойности, сървърът отказва цялата промяна."));
        }
        if (added.Count > 0)
            warnings.Add(Tr("Докато индексът се създава, записите в таблицата чакат."));

        foreach (var key in edit.NewForeignKeys)
        {
            changes.Add("ADD " + ForeignSql(table, key, names));
            warnings.Add(Tr($"Ако в {WriteParts(key.Columns)} има стойност, която липсва в {key.Table.Trim()}, сървърът отказва цялата промяна.") +
                (key.OnDelete == "CASCADE" ? " " + Cascade(key) : ""));
        }
        WarnUnindexed(edit, warnings);
        if (edit.Comment != from.Comment)
            comments.Add($"COMMENT ON TABLE {target} IS {CommentSql(edit.Comment)}");

        List<string> statements = [.. indexDrops, .. Alter(drops), .. sequences, .. renames, .. Alter(changes), .. after, .. comments];
        return statements.Count == 0 ? null
            : Build(statements, indexDrops.Count + drops.Count + sequences.Count + renames.Count + changes.Count + after.Count + comments.Count, warnings);

        IEnumerable<string> Alter(List<string> actions) => actions.Count == 0 ? [] : [$"ALTER TABLE {target}\n  {string.Join(",\n  ", actions)}"];

        string ColumnComment(ColumnDraft draft) => $"COMMENT ON COLUMN {target}.{Quote(draft.Name)} IS {CommentSql(draft.Comment)}";

        // Сървърът отказва такава промяна, докато изгледът съществува. По-добре да се разбере веднага.
        void RequireFree(string column, string action)
        {
            if (from.Uses.Where(use => use.Column == column && use.Blocks && !(use.Generated is { } other && IsDropped(other)))
                .Select(use => use.What).Distinct().ToArray() is { Length: > 0 } users)
                throw new FormatException(Tr($"Не можеш да {action} {column}, докато я ползва {string.Join(", ", users)}. " +
                    $"Първо махни или промени това, което я ползва."));
        }

        void Rename()
        {
            var taken = from.Columns.Select(column => column.Values.Name).Where(name => !IsDropped(name)).ToHashSet();
            var waiting = kept.Where(column => column.Original is not null && column.Original.Values.Name != column.Draft!.Name.Trim())
                .Select(column => (Old: column.Original!.Values.Name, New: column.Draft!.Name.Trim())).ToList();
            while (waiting.Count > 0)
            {
                var next = waiting.FindIndex(item => !taken.Contains(item.New));
                if (next < 0)
                    throw new FormatException(Tr("Две колони не могат да си разменят имената наведнъж. Преименувай ги на два пъти."));
                var (old, name) = waiting[next];
                waiting.RemoveAt(next);
                taken.Remove(old);
                taken.Add(name);
                renames.Add($"ALTER TABLE {target} RENAME COLUMN {Quote(old)} TO {NewName(name, Tr("колоната"))}");
                warnings.Add(Tr($"Изгледите ще следват новото име на {old}, но функциите и програмите, които я ползват, няма да я намират."));
            }
        }

        void Change(ExistingColumn original, ColumnDraft old, ColumnDraft draft)
        {
            var column = $"ALTER COLUMN {Quote(draft.Name)} ";
            if (original.Locked && (draft with { Name = old.Name, Comment = old.Comment }) != old)
                throw new FormatException(Tr($"Колоната {old.Name} е изчислима. Може само да се преименува или махне."));
            var type = TypeSql(draft);
            var retyped = Canonical(old.Type) != Canonical(type);
            var recollated = IsText(type) && draft.Collation.Trim() != old.Collation;
            var redefault = draft.DefaultKind != old.DefaultKind || draft.Default != old.Default;
            var hadDefault = old.DefaultKind is DefaultKind.Value or DefaultKind.Expression;
            if (old.DefaultKind == DefaultKind.AutoIncrement && redefault)
                changes.Add(column + "DROP IDENTITY");
            // Старата стойност може да не става за новия тип, затова се маха и се задава наново.
            if (original.Sequence.Length > 0 && draft.DefaultKind == DefaultKind.AutoIncrement)
            {
                // Две последователности за една колона объркват функциите, които търсят нейната.
                RequireCounter(draft);
                drops.Add($"ALTER COLUMN {Quote(old.Name)} DROP DEFAULT");
                sequences.Add($"DROP SEQUENCE {original.Sequence}");
            }
            else if (hadDefault && (redefault || retyped))
                changes.Add(column + "DROP DEFAULT");
            if (retyped || recollated)
            {
                RequireFree(old.Name, Tr("смениш типа на"));
                changes.Add(column + "TYPE " + type + CollationSql(draft) + (retyped && NeedsUsing(old.Type, type) ? $" USING {Quote(draft.Name)}::{type}" : ""));
                if (retyped && !IsCheap(old.Type, type))
                {
                    rewritten.Add(draft.Name);
                    warnings.Add(Tr($"{old.Name}: {old.Type} става {type}. Ако стойност не се побира или не може да се преобразува, сървърът отказва цялата промяна, " +
                        $"но дробна част или час може да се закръглят или отрежат."));
                }
                else if (recollated)
                    warnings.Add(Tr($"Индексите върху {old.Name} се създават наново заради другата подредба."));
            }
            if (old.Nullable && !draft.Nullable)
            {
                changes.Add(column + "SET NOT NULL");
                warnings.Add(Tr($"Ако в {old.Name} вече има NULL, сървърът отказва цялата промяна."));
            }
            else if (!old.Nullable && draft.Nullable)
                changes.Add(column + "DROP NOT NULL");
            if (redefault && draft.DefaultKind == DefaultKind.AutoIncrement)
            {
                RequireCounter(draft);
                changes.Add(column + "ADD GENERATED BY DEFAULT AS IDENTITY");
                // Иначе номерата започват от 1 и се повтарят с наличните.
                after.Add($"SELECT setval(pg_get_serial_sequence({Literal(target)}, {Literal(draft.Name)}), " +
                    $"COALESCE((SELECT max({Quote(draft.Name)}) FROM {target}), 0) + 1, false)");
            }
            else if (redefault || retyped)
                if (DefaultSql(draft) is { Length: > 0 } value)
                    changes.Add(column + "SET " + value);
            if (draft.Comment != old.Comment)
                comments.Add(ColumnComment(draft));
        }
    }

    /// <summary>Заявките за нова таблица. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan Create(SqlTable table, StructureEdit edit)
    {
        var target = $"{Quote(table.Schema)}.{NewName(table.Name, Tr("таблицата"))}";
        var columns = edit.Columns.Select(column => column.Draft! with { Name = column.Draft!.Name.Trim() }).ToArray();
        var names = Names(columns);
        var lines = columns.Select(Definition).ToList();
        List<string> after = [], warnings = [];
        foreach (var index in edit.Indexes.Select(index => index.Draft!))
        {
            Check(index, names);
            var sql = IndexSql(table, index, null);
            (sql.StartsWith("CREATE", StringComparison.Ordinal) ? after : lines).Add(sql);
        }
        foreach (var key in edit.NewForeignKeys)
        {
            lines.Add(ForeignSql(table, key, names));
            if (key.OnDelete == "CASCADE")
                warnings.Add(Cascade(key));
        }
        WarnUnindexed(edit, warnings);
        if (edit.Comment.Length > 0)
            after.Add($"COMMENT ON TABLE {target} IS {CommentSql(edit.Comment)}");
        after.AddRange(columns.Where(column => column.Comment.Length > 0)
            .Select(column => $"COMMENT ON COLUMN {target}.{Quote(column.Name)} IS {CommentSql(column.Comment)}"));
        return Build([$"CREATE TABLE {target} (\n  {string.Join(",\n  ", lines)}\n)", .. after], 1, warnings);
    }

    public static StructurePlan NewSchema(string name) => Build([$"CREATE SCHEMA {NewName(name, Tr("схемата"))}"], 1, []);

    public static StructurePlan NewDatabase(string name) => Build([$"CREATE DATABASE {NewName(name, Tr("базата"))}"], 1, []);

    private static StructurePlan Build(IReadOnlyList<string> statements, int count, IReadOnlyList<string> warnings) =>
        new(statements.Count == 1 ? statements[0] : $"BEGIN;\n\n{string.Join(";\n\n", statements)};\n\nCOMMIT", count, warnings, [])
        {
            Statements = statements
        };

    /// <summary>Индексът не се създава наново при преименувана колона, но изчезва с всяка махната.</summary>
    public static bool IsSame(IndexEdit index, IReadOnlyList<ColumnEdit> columns)
    {
        if (index.Original is not { } original)
            return false;
        if (original.Locked)
            return true;
        var current = columns.Where(column => column.Original is not null).ToDictionary(column => column.Original!.Values.Name, column => column.Draft?.Name.Trim());
        return index.Draft is { } draft && (draft.Name.Trim() == original.Values.Name || draft.Kind == IndexKind.Primary) && draft.Kind == original.Values.Kind &&
            draft.Parts.SequenceEqual(original.Values.Parts.Select(part => part with { Column = current.GetValueOrDefault(part.Column) ?? "" }));
    }

    /// <summary>Чете списък като station_id, "Дата" DESC.</summary>
    public static IReadOnlyList<IndexPart> ReadParts(string text)
    {
        List<IndexPart> parts = [];
        if (string.IsNullOrWhiteSpace(text))
            return parts;
        for (var at = 0; ;)
        {
            var match = Part().Match(text, at);
            if (!match.Success)
                throw new FormatException(Tr($"„{text[at..].Trim()}“ не е колона. Примери: note или note DESC. Име с особени знаци се пише в двойни кавички."));
            var name = match.Groups[1].Value;
            parts.Add(new IndexPart(name[0] == '"' ? SqlDialect.Postgres.Unquote(name) : name, "", match.Groups[2].Value.Equals("DESC", StringComparison.OrdinalIgnoreCase)));
            at = match.Index + match.Length;
            if (match.Groups[3].Length == 0)
                return parts;
        }
    }

    public static string WriteParts(IEnumerable<IndexPart> parts) => string.Join(", ", parts.Select(part =>
        (Plain().IsMatch(part.Column) ? part.Column : Quote(part.Column)) + (part.Descending ? " DESC" : "")));

    /// <summary>Кратките имена на типовете, както ги пишат хората: varchar(80) вместо character varying(80).</summary>
    public static string ShortType(string type)
    {
        foreach (var (name, alias) in new[] { ("character varying", "varchar"), ("character(", "char("), ("bit varying", "varbit") })
            if (type.StartsWith(name, StringComparison.Ordinal))
                return alias + type[name.Length..];
        return Time().Replace(type, match => match.Groups[1].Value + (match.Groups[3].Value == "with" ? "tz" : "") + match.Groups[2].Value);
    }

    /// <summary>Стойността от сървъра, например 'нов'::text, разделена на вид и текст.</summary>
    public static (DefaultKind Kind, string Text) ReadDefault(string expression) => expression.Length == 0 ? (DefaultKind.None, "")
        : DefaultLiteral().Match(expression) is { Success: true } literal ? (DefaultKind.Value, literal.Groups[1].Value.Replace("''", "'"))
        : Number().IsMatch(expression) ? (DefaultKind.Value, expression) : (DefaultKind.Expression, expression);

    public static bool IsText(string type) => Base(type) is "varchar" or "char" or "text" or "bpchar" or "citext";

    private static string Canonical(string type)
    {
        type = ShortType(Spaces().Replace(type.Trim().ToLowerInvariant(), " ")).Replace(" (", "(").Replace(", ", ",");
        var name = type.Split('(', '[')[0].TrimEnd();
        var known = name switch
        {
            "int" or "int4" => "integer", "int8" => "bigint", "int2" => "smallint", "bool" => "boolean", "decimal" => "numeric",
            "float8" or "float" => "double precision", "float4" => "real", "char" when !type.Contains('(') => "char(1)", _ => name
        };
        return known + type[name.Length..];
    }

    private static string Base(string type) => Canonical(type) is var known && known.Contains('[') ? known : known.Split('(')[0];

    private static int[] Limits(string type) => Precision().Match(type) is { Success: true } match
        ? match.Groups[1].Value.Split(',').Select(int.Parse).ToArray() : [];

    // При тези промени сървърът сменя само описанието на колоната.
    private static bool IsCheap(string from, string to)
    {
        var (old, next) = (Limits(from), Limits(to));
        return (Base(from), Base(to)) switch
        {
            ("varchar" or "text", "text") => true,
            ("varchar" or "text", "varchar") => next.Length == 0 || old.Length > 0 && next[0] >= old[0],
            ("numeric", "numeric") => next.Length == 0 || old.Length > 0 && next[0] >= old[0] && next.ElementAtOrDefault(1) == old.ElementAtOrDefault(1),
            _ => false
        };
    }

    // Изричното преобразуване би отрязало дълъг текст без грешка, затова се ползва само когато без него не може.
    private static bool NeedsUsing(string from, string to) => IsText(from) && !IsText(to) || Base(from) == "boolean" != (Base(to) == "boolean") && !IsText(to);

    private static string TypeSql(ColumnDraft draft) => Fragment(draft.Type, Tr($"Въведи валиден тип за {draft.Name}, например varchar(80)."));

    private static string CollationSql(ColumnDraft draft) => draft.Collation.Trim() is not { Length: > 0 } name || !IsText(draft.Type) ? ""
        // Подредба извън системните идва с името на схемата си и вече е в кавички.
        : " COLLATE " + (QualifiedName().IsMatch(name) ? name : Quote(name));

    private static string Definition(ColumnDraft draft)
    {
        var sql = $"{NewName(draft.Name, Tr("колоната"))} {TypeSql(draft)}{CollationSql(draft)}{(draft.Nullable ? "" : " NOT NULL")}";
        if (draft.DefaultKind == DefaultKind.AutoIncrement)
        {
            RequireCounter(draft);
            return sql + " GENERATED BY DEFAULT AS IDENTITY";
        }
        return DefaultSql(draft) is { Length: > 0 } value ? $"{sql} {value}" : sql;
    }

    private static string DefaultSql(ColumnDraft draft) => draft.DefaultKind switch
    {
        DefaultKind.Value => "DEFAULT " + Literal(draft.Default),
        DefaultKind.Expression => "DEFAULT " + Fragment(draft.Default, Tr($"Въведи валиден израз по подразбиране за {draft.Name}.")),
        _ => ""
    };

    private static void RequireCounter(ColumnDraft draft)
    {
        if (Base(draft.Type) is not ("integer" or "bigint" or "smallint"))
            throw new FormatException(Tr($"{draft.Name} трябва да е integer, bigint или smallint, за да получава номер от сървъра."));
        if (draft.Nullable)
            throw new FormatException(Tr($"{draft.Name} получава номер от сървъра и не може да допуска NULL."));
    }

    /// <summary>Уникалният и първичният ключ са ограничения на таблицата, а останалите индекси се създават отделно.</summary>
    private static string IndexSql(SqlTable table, IndexDraft index, TableIndex? original)
    {
        var parts = string.Join(", ", index.Parts.Select(part => Quote(part.Column) + (part.Descending ? " DESC" : "")));
        var descending = index.Parts.Any(part => part.Descending);
        var name = index.Name.Trim();
        if (index.Kind == IndexKind.Primary)
        {
            if (descending)
                throw new FormatException(Tr("Първичният ключ няма посока. Махни DESC."));
            return (original?.Values.Kind == IndexKind.Primary ? $"CONSTRAINT {Quote(original.Values.Name)} " : "") + $"PRIMARY KEY ({parts})";
        }
        if (index.Kind is IndexKind.Gin or IndexKind.Gist && descending)
            throw new FormatException(Tr("GIN и GiST индексите нямат посока. Махни DESC."));
        // Наличен уникален индекс остава индекс, а ограничението остава ограничение.
        if (index.Kind == IndexKind.Unique && !descending && !(original is { Values.Kind: IndexKind.Unique, Options.Length: 0 }))
            return (name.Length == 0 ? "" : $"CONSTRAINT {NewName(name, Tr("индекса"))} ") + $"UNIQUE ({parts})";
        var method = index.Kind switch { IndexKind.Gin => " USING gin", IndexKind.Gist => " USING gist", _ => "" };
        return $"CREATE {(index.Kind == IndexKind.Unique ? "UNIQUE " : "")}INDEX {(name.Length == 0 ? "" : NewName(name, Tr("индекса")) + " ")}ON {Name(table)}{method} ({parts})";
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
            warnings.Add(Tr($"PostgreSQL не създава сам индекс за външния ключ. При повече редове добави индекс върху {WriteParts(key.Columns)}."));
    }

    private static ILookup<string, ColumnDraft> Names(IEnumerable<ColumnDraft> columns)
    {
        var names = columns.ToLookup(column => column.Name.Trim());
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
    }

    private static void Check(IReadOnlyList<IndexPart> parts, string label, ILookup<string, ColumnDraft> names)
    {
        if (parts.Count == 0)
            throw new FormatException(Tr($"Избери колони за {label}."));
        if (parts.FirstOrDefault(part => !names.Contains(part.Column)) is { } missing)
            throw new FormatException(Tr($"Няма колона {missing.Column} за {label}."));
    }

    // По-дълго име сървърът отрязва, без да каже.
    private static string NewName(string name, string what)
    {
        name = name.Trim();
        if (name.Length == 0)
            throw new FormatException(Tr($"Въведи име на {what}."));
        return Encoding.UTF8.GetByteCount(name) <= 63 ? Quote(name)
            : throw new FormatException(Tr($"Името {name} е твърде дълго. Побират се 63 латински букви или 31 на кирилица."));
    }

    // Въведеният тип или израз не трябва да може да добави друго действие към заявката.
    private static string Fragment(string text, string problem)
    {
        text = text.Trim();
        var bare = Quoted().Replace(text, "x");
        var depth = 0;
        var valid = text.Length > 0 && !text.Contains('\\') && !bare.Contains("--") && !bare.Contains("/*") && bare.IndexOfAny(['\'', '"', ';', '$']) < 0;
        foreach (var c in bare)
        {
            depth += c is '(' or '[' ? 1 : c is ')' or ']' ? -1 : 0;
            valid &= depth >= 0 && !(c == ',' && depth == 0);
        }
        return valid && depth == 0 ? text : throw new FormatException(problem);
    }

    private static string CommentSql(string text) => text.Length == 0 ? "NULL" : Literal(text);

    private static string Literal(string text) => "'" + text.Replace("'", "''") + "'";

    private static string Quote(string name) => SqlDialect.Postgres.Quote(name);

    private static string Name(SqlTable table) => $"{Quote(table.Schema)}.{Quote(table.Name)}";

    [GeneratedRegex(@"'(?:[^']|'')*'|""(?:[^""]|"""")*""")]
    private static partial Regex Quoted();
    [GeneratedRegex(@"\G\s*(""(?:[^""]|"""")+""|[^\s""(),]+)(?:\s+(ASC|DESC))?\s*(,|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Part();
    [GeneratedRegex("^[a-z_][a-z0-9_]*$")]
    private static partial Regex Plain();
    [GeneratedRegex(@"^(""(?:[^""]|"""")+""\.)""(?:[^""]|"""")+""$")]
    private static partial Regex QualifiedName();
    [GeneratedRegex(@"^(timestamp|time)(\(\d+\))? (with|without) time zone")]
    private static partial Regex Time();
    [GeneratedRegex(@"\((\d+(?:\s*,\s*\d+)?)\)")]
    private static partial Regex Precision();
    [GeneratedRegex(@"^'((?:[^']|'')*)'(?:::[\w\s""().,\[\]]+)?$")]
    private static partial Regex DefaultLiteral();
    [GeneratedRegex(@"^-?\d+(\.\d+)?$")]
    private static partial Regex Number();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex("random|nextval|clock_timestamp|uuid|timeofday", RegexOptions.IgnoreCase)]
    private static partial Regex Volatile();
}
