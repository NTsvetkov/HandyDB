using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Съставя заявките за структурата във Firebird. Изпълняват се в една транзакция, но всяка е отделна заявка.</summary>
internal static partial class FirebirdStructure
{
    // Така започва ColumnUse.What за проверките. Те се махат заедно с колоната, а външният ключ само изрично.
    public static readonly string Check = Tr("проверката ");
    public static readonly string Foreign = Tr("външния ключ ");

    /// <summary>Връща null, ако няма промени. Грешно въведеното се посочва с FormatException.</summary>
    /// <param name="version">Основната версия на сървъра. При 2.5 възможностите са по-малко.</param>
    public static StructurePlan? Plan(SqlTable table, StructureEdit edit, int version)
    {
        var from = edit.From;
        var alter = $"ALTER TABLE {Quote(table.Name)} ";
        // Първо се маха старото, после се сменят имената и накрая се добавя новото, вече с новите имена.
        List<string> drops = [], columnDrops = [], renames = [], changes = [], moves = [], after = [], comments = [], warnings = [];

        foreach (var key in edit.DroppedForeignKeys)
        {
            drops.Add($"{alter}DROP CONSTRAINT {Quote(key.Name)}");
            warnings.Add(Tr($"Без външния ключ {key.Name} сървърът вече не пази връзката между таблиците."));
        }

        var dropped = edit.Columns.Where(column => column.Draft is null).Select(column => column.Original!).ToArray();
        bool IsDropped(string column) => dropped.Any(item => item.Values.Name == column);
        var kept = edit.Columns.Where(column => column.Draft is not null)
            .Select(column => (column.Original, Draft: Folded(column.Draft!, column.Original), Typed: column.Draft!.Name.Trim())).ToArray();
        var names = Names(kept.Select(column => (column.Typed, column.Draft)));

        // Колона в първичен или уникален ключ не може нито да се преименува, нито да смени типа си, докато ключът съществува.
        var touched = kept.Where(column => column.Original is { Values: var old } && (old.Name != column.Draft.Name || Canonical(old.Type) != Canonical(column.Draft.Type)))
            .Select(column => column.Original!.Values.Name).ToHashSet();
        List<(TableIndex? Original, IndexDraft Draft)> added = [];
        foreach (var index in edit.Indexes)
        {
            if (index.Original is not { } original)
            {
                added.Add((null, index.Draft!));
                continue;
            }
            var lost = original.Values.Parts.Any(part => IsDropped(part.Column));
            var constraint = original.Options.Length > 0;
            var rebuilt = constraint && original.Values.Parts.Any(part => touched.Contains(part.Column));
            if (index.Draft is not null && !lost && !rebuilt && IsSame(index, edit.Columns))
                continue;
            if (rebuilt && original.Locked && index.Draft is not null)
                throw new FormatException(Tr($"Ключът {original.Values.Name} не може да се създаде наново оттук, затова колоните му не могат да се променят."));
            drops.Add(constraint ? $"{alter}DROP CONSTRAINT {Quote(original.Options)}" : $"DROP INDEX {Quote(original.Values.Name)}");
            if (index.Draft is { Parts.Count: > 0 } left && !original.Locked)
            {
                added.Add((original, left));
                if (rebuilt)
                    warnings.Add(Tr($"{(original.Values.Kind == IndexKind.Primary ? Tr("Първичният") : Tr("Уникалният"))} ключ върху {WriteParts(original.Values.Parts)} се маха и създава наново, " +
                        $"защото Firebird не позволява колона в него да се промени."));
            }
            else if (original.Values.Kind == IndexKind.Primary && !edit.Indexes.Any(other => other.Draft?.Kind == IndexKind.Primary))
                warnings.Add(Tr("Без първичен ключ редовете могат да се редактират в Handy DB само ако има уникално ограничение върху колони без NULL."));
        }

        foreach (var check in from.Uses.Where(use => IsDropped(use.Column) && use.What.StartsWith(Check, StringComparison.Ordinal)).Select(use => use.What[Check.Length..]).Distinct())
        {
            drops.Add($"{alter}DROP CONSTRAINT {Quote(check)}");
            warnings.Add(Tr($"Заедно с колоната се маха и проверката {check}."));
        }
        // Изчислимите са първи, защото пазят колоните, от които се смятат.
        foreach (var column in dropped.OrderByDescending(column => column.Locked))
        {
            RequireFree(column.Values.Name, Tr("махнеш"), false);
            columnDrops.Add($"{alter}DROP {Quote(column.Values.Name)}");
            warnings.Add(Tr($"Данните в {column.Values.Name} ще се изтрият и не могат да се върнат."));
        }

        Rename();
        foreach (var (original, draft, _) in kept)
        {
            if (original is null)
            {
                if (draft.DefaultKind == DefaultKind.AutoIncrement)
                    throw new FormatException(Tr($"{draft.Name} може да получава номер от сървъра само в нова таблица, защото наличните редове биха останали без номер."));
                if (!draft.Nullable && draft.DefaultKind == DefaultKind.None)
                    throw new FormatException(Tr($"{draft.Name} не допуска NULL. Задай стойност по подразбиране, за да има какво да получат наличните редове."));
                changes.Add($"{alter}ADD {Definition(draft, version)}");
                if (draft.Comment.Length > 0)
                    comments.Add(ColumnComment(table, draft));
            }
            else if (original.Values != draft)
                Change(original, original.Values, draft);
        }
        Move();

        foreach (var (original, draft) in added.OrderBy(index => index.Draft.Kind != IndexKind.Primary))
        {
            after.Add(IndexSql(table.Name, draft, original, names, version));
            if (draft.Kind is IndexKind.Primary or IndexKind.Unique && original is null)
                warnings.Add(Tr($"Ако в {WriteParts(draft.Parts)} има повтарящи се стойности, сървърът отказва цялата промяна."));
        }
        foreach (var key in edit.NewForeignKeys)
        {
            after.Add($"{alter}ADD {ForeignSql(key, names, version)}");
            warnings.Add(Tr($"Ако в {WriteParts(key.Columns)} има стойност, която липсва в {key.Table.Trim()}, сървърът отказва цялата промяна.") +
                (key.OnDelete == "CASCADE" ? " " + Cascade(key) : ""));
        }
        if (edit.Comment != from.Comment)
            comments.Add($"COMMENT ON TABLE {Quote(table.Name)} IS {CommentSql(edit.Comment)}");

        List<string> statements = [.. drops, .. columnDrops, .. renames, .. changes, .. moves, .. after, .. comments];
        return statements.Count == 0 ? null : Build(statements, statements.Count, warnings);

        // Сървърът отказва такава промяна, докато зависимото съществува. По-добре да се разбере веднага.
        void RequireFree(string column, string action, bool checks)
        {
            if (from.Uses.Where(use => use.Column == column && (use.Blocks || checks) && !(use.Generated is { } other && IsDropped(other)) &&
                    !edit.DroppedForeignKeys.Any(key => use.What == Foreign + key.Name) &&
                    !edit.Indexes.Any(index => index is { Original: { } gone, Draft: null } && use.What == Tr("индекса ") + gone.Values.Name))
                .Select(use => use.What).Distinct().ToArray() is { Length: > 0 } users)
                throw new FormatException(Tr($"Не можеш да {action} {column}, докато я ползва {string.Join(", ", users)}. Първо махни или промени това, което я ползва."));
        }

        void Rename()
        {
            var taken = from.Columns.Select(column => column.Values.Name).Where(name => !IsDropped(name)).ToHashSet();
            var waiting = kept.Where(column => column.Original is { } original && original.Values.Name != column.Draft.Name)
                .Select(column => (Old: column.Original!.Values.Name, New: column.Draft.Name)).ToList();
            while (waiting.Count > 0)
            {
                var next = waiting.FindIndex(item => !taken.Contains(item.New));
                if (next < 0)
                    throw new FormatException(Tr("Две колони не могат да си разменят имената наведнъж. Преименувай ги на два пъти."));
                var (old, name) = waiting[next];
                waiting.RemoveAt(next);
                RequireFree(old, Tr("преименуваш"), true);
                taken.Remove(old);
                taken.Add(name);
                renames.Add($"{alter}ALTER {Quote(old)} TO {NewName(name, Tr("колоната"), version)}");
                warnings.Add(Tr($"Програмите, които ползват {old}, няма да я намират под новото име."));
            }
        }

        void Change(ExistingColumn original, ColumnDraft old, ColumnDraft draft)
        {
            var column = $"{alter}ALTER {Quote(draft.Name)} ";
            if (original.Locked && (draft with { Name = old.Name, Comment = old.Comment }) != old)
                throw new FormatException(Tr($"Типът и стойността на {old.Name} не могат да се променят. Колоната може само да се преименува или махне."));
            if (draft.Collation.Trim() != old.Collation)
                throw new FormatException(Tr($"Firebird не може да смени подредбата на налична колона. Направи нова колона вместо {old.Name}."));
            var type = TypeSql(draft);
            if (Canonical(old.Type) != Canonical(type))
            {
                if (from.Uses.FirstOrDefault(use => use.Column == old.Name && use.What.StartsWith(Foreign, StringComparison.Ordinal) &&
                    !edit.DroppedForeignKeys.Any(key => use.What == Foreign + key.Name)) is { } key)
                    throw new FormatException(Tr($"Не можеш да смениш типа на {old.Name}, докато я ползва {key.What}."));
                changes.Add($"{column}TYPE {type}");
                warnings.Add(Tr($"{old.Name}: {old.Type} става {type}. Ако типът не може да побере всички възможни стойности на стария, сървърът отказва цялата промяна."));
                if (from.Uses.Where(use => use.Column == old.Name && !use.What.StartsWith(Foreign, StringComparison.Ordinal)).Select(use => use.What).Distinct().ToArray() is { Length: > 0 } users)
                    warnings.Add(Tr($"{old.Name} се ползва от {string.Join(", ", users)}. Провери ги след промяната, защото помнят стария тип."));
            }
            if (draft.DefaultKind != old.DefaultKind || draft.Default != old.Default)
            {
                if (draft.DefaultKind == DefaultKind.AutoIncrement)
                    throw new FormatException(Tr("Firebird не може да добави номер от сървъра на налична колона."));
                if (old.DefaultKind == DefaultKind.AutoIncrement)
                    changes.Add(version >= 4 ? $"{column}DROP IDENTITY" : throw new FormatException(Tr("Тази версия на Firebird не може да махне номера от сървъра.")));
                if (DefaultSql(draft) is { Length: > 0 } value)
                    changes.Add($"{column}SET {value}");
                else if (old.DefaultKind != DefaultKind.AutoIncrement)
                    changes.Add($"{column}DROP DEFAULT");
                if (version < 3 && !old.Nullable)
                    warnings.Add(Tr($"Ако {old.Name} е добавена към таблица с редове, във Firebird 2.5 старите редове показват текущата стойност по подразбиране. Тя ще се смени и в тях."));
            }
            if (old.Nullable != draft.Nullable)
            {
                if (version < 3)
                    throw new FormatException(Tr($"Firebird 2.5 не може да смени дали {old.Name} допуска NULL. Това е възможно от версия 3 нататък."));
                changes.Add(column + (draft.Nullable ? "DROP NOT NULL" : "SET NOT NULL"));
                if (!draft.Nullable)
                    warnings.Add(Tr($"Ако в {old.Name} вече има NULL, сървърът отказва цялата промяна."));
            }
            if (draft.Comment != old.Comment)
                comments.Add(ColumnComment(table, draft));
        }

        // Новите колони застават последни, а после всяка отива на мястото си.
        void Move()
        {
            // След изтрита колона номерата на местата остават с празнини, затова се смята с номерата от сървъра.
            var current = from.Columns.Where(column => !IsDropped(column.Values.Name))
                .Select(column => (kept.First(item => ReferenceEquals(item.Original, column)).Draft.Name, column.Position)).ToList();
            foreach (var column in kept.Where(column => column.Original is null))
                current.Add((column.Draft.Name, current.Count == 0 ? 0 : current[^1].Position + 1));
            var wanted = kept.Select(column => column.Draft.Name).ToArray();
            for (var at = 0; at < wanted.Length; at++)
            {
                if (current[at].Name == wanted[at])
                    continue;
                // Преместване надолу се вижда като една стъпка, а не като местене на всички след него.
                var here = Array.IndexOf(wanted, current[at].Name);
                var down = current.Skip(at + 1).Take(here - at).Select(column => column.Name).SequenceEqual(wanted.Skip(at).Take(here - at));
                var (source, target) = down ? (at, here) : (current.FindIndex(column => column.Name == wanted[at]), at);
                var (name, position) = (current[source].Name, current[target].Position);
                // Както в сървъра: колоните между старото и новото място се изместват с едно.
                for (var i = Math.Min(source, target); i <= Math.Max(source, target); i++)
                    current[i] = (current[i].Name, current[i].Position + (down ? -1 : 1));
                current.RemoveAt(source);
                current.Insert(target, (name, position));
                moves.Add($"{alter}ALTER {Quote(name)} POSITION {position + 1}");
            }
        }
    }

    /// <summary>Заявките за нова таблица. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan Create(SqlTable table, StructureEdit edit, int version)
    {
        var name = Fold(table.Name.Trim());
        var target = NewName(name, Tr("таблицата"), version);
        var columns = edit.Columns.Select(column => (Typed: column.Draft!.Name.Trim(), Draft: Folded(column.Draft!, null))).ToArray();
        var names = Names(columns);
        var lines = columns.Select(column => Definition(column.Draft, version)).ToList();
        List<string> after = [], warnings = [];
        foreach (var index in edit.Indexes.Select(index => index.Draft!))
        {
            var sql = IndexSql(name, index, null, names, version);
            var prefix = $"ALTER TABLE {target} ADD ";
            if (sql.StartsWith(prefix, StringComparison.Ordinal))
                lines.Add(sql[prefix.Length..]);
            else
                after.Add(sql);
        }
        foreach (var key in edit.NewForeignKeys)
        {
            lines.Add(ForeignSql(key, names, version));
            if (key.OnDelete == "CASCADE")
                warnings.Add(Cascade(key));
        }
        // Преди версия 3 няма IDENTITY и номерът идва от генератор и тригер.
        foreach (var (_, draft) in columns.Where(column => version < 3 && column.Draft.DefaultKind == DefaultKind.AutoIncrement))
        {
            var (sequence, trigger) = (Quote(ShortName(name, "_SEQ")), Quote(ShortName(name, "_BI")));
            after.Add($"CREATE SEQUENCE {sequence}");
            after.Add($"CREATE TRIGGER {trigger} FOR {target} ACTIVE BEFORE INSERT AS\nBEGIN\n  IF (NEW.{Quote(draft.Name)} IS NULL) THEN NEW.{Quote(draft.Name)} = GEN_ID({sequence}, 1);\nEND");
        }
        if (edit.Comment.Length > 0)
            after.Add($"COMMENT ON TABLE {target} IS {CommentSql(edit.Comment)}");
        after.AddRange(columns.Where(column => column.Draft.Comment.Length > 0).Select(column => ColumnComment(table with { Name = name }, column.Draft)));
        return Build([$"CREATE TABLE {target} (\n  {string.Join(",\n  ", lines)}\n)", .. after], 1, warnings);
    }

    private static StructurePlan Build(IReadOnlyList<string> statements, int count, IReadOnlyList<string> warnings) =>
        new(string.Join(";\n\n", statements), count, warnings, []) { Statements = statements };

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

    /// <summary>Както в самия Firebird име без кавички става с главни букви. С кавички или с други знаци остава каквото е.</summary>
    public static string Fold(string name) => name.Length > 2 && name[0] == '"' && name[^1] == '"' ? SqlDialect.Firebird.Unquote(name)
        : Simple().IsMatch(name) ? name.ToUpperInvariant() : name;

    private static ColumnDraft Folded(ColumnDraft draft, ExistingColumn? original) =>
        draft with { Name = draft.Name.Trim() is var name && name == original?.Values.Name ? name : Fold(name) };

    /// <summary>Чете списък като STATION_ID, "Дата" DESC.</summary>
    public static IReadOnlyList<IndexPart> ReadParts(string text)
    {
        List<IndexPart> parts = [];
        if (string.IsNullOrWhiteSpace(text))
            return parts;
        for (var at = 0; ;)
        {
            var match = Part().Match(text, at);
            if (!match.Success)
                throw new FormatException(Tr($"„{text[at..].Trim()}“ не е колона. Примери: NOTE или NOTE DESC. Име с особени знаци се пише в двойни кавички."));
            parts.Add(new IndexPart(Fold(match.Groups[1].Value), "", match.Groups[2].Value.Equals("DESC", StringComparison.OrdinalIgnoreCase)));
            at = match.Index + match.Length;
            if (match.Groups[3].Length == 0)
                return parts;
        }
    }

    public static string WriteParts(IEnumerable<IndexPart> parts) => string.Join(", ", parts.Select(part =>
        (Plain().IsMatch(part.Column) ? part.Column : Quote(part.Column)) + (part.Descending ? " DESC" : "")));

    /// <summary>Стойността от сървъра, например DEFAULT 'нов', разделена на вид и текст.</summary>
    public static (DefaultKind Kind, string Text) ReadDefault(string source)
    {
        var text = DefaultWord().Replace(source.Trim(), "").Trim();
        return text.Length == 0 || text.Equals("NULL", StringComparison.OrdinalIgnoreCase) ? (DefaultKind.None, "")
            : TextLiteral().IsMatch(text) ? (DefaultKind.Value, text[1..^1].Replace("''", "'"))
            : Number().IsMatch(text) ? (DefaultKind.Value, text) : (DefaultKind.Expression, text);
    }

    public static bool IsText(string type) => Canonical(type) is var known &&
        (known.StartsWith("VARCHAR", StringComparison.Ordinal) || known.StartsWith("CHAR", StringComparison.Ordinal));

    private static string Canonical(string type)
    {
        type = Spaces().Replace(type.Trim().ToUpperInvariant(), " ").Replace(" (", "(").Replace(", ", ",");
        foreach (var (name, known) in new[] { ("CHARACTER VARYING", "VARCHAR"), ("CHAR VARYING", "VARCHAR"), ("CHARACTER(", "CHAR("), ("DEC(", "DECIMAL(") })
            if (type.StartsWith(name, StringComparison.Ordinal))
                return known + type[name.Length..];
        return type == "INT" ? "INTEGER" : type;
    }

    private static string TypeSql(ColumnDraft draft) => Fragment(draft.Type, Tr($"Въведи валиден тип за {draft.Name}, например VARCHAR(80)."));

    private static string Definition(ColumnDraft draft, int version)
    {
        var sql = $"{NewName(draft.Name, Tr("колоната"), version)} {TypeSql(draft)}";
        if (draft.DefaultKind == DefaultKind.AutoIncrement)
        {
            if (Canonical(draft.Type) is not ("INTEGER" or "BIGINT" or "SMALLINT"))
                throw new FormatException(Tr($"{draft.Name} трябва да е INTEGER, BIGINT или SMALLINT, за да получава номер от сървъра."));
            if (draft.Nullable)
                throw new FormatException(Tr($"{draft.Name} получава номер от сървъра и не може да допуска NULL."));
            return sql + (version >= 3 ? " GENERATED BY DEFAULT AS IDENTITY" : " NOT NULL");
        }
        // Подредбата е накрая, след NOT NULL.
        return sql + (DefaultSql(draft) is { Length: > 0 } value ? " " + value : "") + (draft.Nullable ? "" : " NOT NULL") +
            (draft.Collation.Trim() is { Length: > 0 } collation && IsText(draft.Type) ? $" COLLATE {Quote(collation)}" : "");
    }

    private static string DefaultSql(ColumnDraft draft) => draft.DefaultKind switch
    {
        // Число в кавички разваля стойността по подразбиране във Firebird 2.5.
        DefaultKind.Value => "DEFAULT " + (Number().IsMatch(draft.Default) && !IsText(draft.Type) && !Canonical(draft.Type).StartsWith("BLOB", StringComparison.Ordinal)
            ? draft.Default : Literal(draft.Default)),
        DefaultKind.Expression => "DEFAULT " + Fragment(draft.Default, Tr($"Въведи валиден израз по подразбиране за {draft.Name}.")),
        _ => ""
    };

    private static string IndexSql(string table, IndexDraft index, TableIndex? original, IReadOnlyDictionary<string, ColumnDraft> names, int version)
    {
        // Име, което сървърът сам е измислил, не се пренася.
        var name = index.Name.Trim() is var typed && typed == original?.Values.Name ? AutomaticName().IsMatch(typed) ? "" : typed
            // Имената на ключовете са общи за цялата база, затова новият първичен ключ е без име.
            : index.Kind == IndexKind.Primary ? "" : Fold(typed);
        var columns = Columns(index.Parts, index.Kind == IndexKind.Primary ? Tr("първичния ключ") : name.Length > 0 ? Tr($"индекса {name}") : Tr("новия индекс"), names);
        if (index.Kind == IndexKind.Primary && columns.FirstOrDefault(column => column.Nullable) is { } nullable)
            throw new FormatException(Tr($"{nullable.Name} е в първичния ключ и не може да допуска NULL."));
        var descending = index.Parts.Count(part => part.Descending);
        if (descending > 0 && descending < index.Parts.Count)
            throw new FormatException(Tr("Във Firebird целият индекс е в една посока. Сложи DESC на всички колони или на нито една."));
        var parts = string.Join(", ", columns.Select(column => Quote(column.Name)));
        if (index.Kind == IndexKind.Primary && descending > 0)
            throw new FormatException(Tr("Първичният ключ няма посока. Махни DESC."));
        // Наличен уникален индекс остава индекс, а ограничението остава ограничение.
        if (index.Kind == IndexKind.Primary || index.Kind == IndexKind.Unique && descending == 0 && original is not { Values.Kind: IndexKind.Unique, Options.Length: 0 })
            return $"ALTER TABLE {Quote(table)} ADD {(name.Length == 0 ? "" : $"CONSTRAINT {NewName(name, Tr("ключа"), version)} ")}" +
                $"{(index.Kind == IndexKind.Primary ? "PRIMARY KEY" : "UNIQUE")} ({parts})";
        return $"CREATE {(index.Kind == IndexKind.Unique ? "UNIQUE " : "")}{(descending > 0 ? "DESCENDING " : "")}INDEX {NewName(name, Tr("индекса"), version)} ON {Quote(table)} ({parts})";
    }

    private static string ForeignSql(ForeignKeyDraft key, IReadOnlyDictionary<string, ColumnDraft> names, int version)
    {
        var columns = Columns(key.Columns, Tr("външния ключ"), names);
        var target = key.Table.Trim();
        if (target.Length == 0 || key.References.Count != key.Columns.Count)
            throw new FormatException(Tr("Избери таблица за външния ключ и същия брой колони в нея."));
        if (key.Columns.Concat(key.References).Any(part => part.Descending))
            throw new FormatException(Tr("Колоните на външния ключ нямат посока. Махни DESC."));
        return (key.Name.Trim().Length == 0 ? "" : $"CONSTRAINT {NewName(Fold(key.Name.Trim()), Tr("външния ключ"), version)} ") +
            $"FOREIGN KEY ({string.Join(", ", columns.Select(column => Quote(column.Name)))}) REFERENCES {Quote(target)} ({string.Join(", ", key.References.Select(part => Quote(part.Column)))})" +
            (key.OnDelete == "NO ACTION" ? "" : $" ON DELETE {key.OnDelete}") + (key.OnUpdate == "NO ACTION" ? "" : $" ON UPDATE {key.OnUpdate}");
    }

    private static string Cascade(ForeignKeyDraft key) => Tr($"След това изтриване на ред в {key.Table.Trim()} ще трие и свързаните редове тук.");

    /// <summary>Колоните по името, както е въведено.</summary>
    private static Dictionary<string, ColumnDraft> Names(IEnumerable<(string Typed, ColumnDraft Draft)> columns)
    {
        Dictionary<string, ColumnDraft> names = [];
        HashSet<string> final = [];
        foreach (var (typed, draft) in columns)
        {
            if (typed.Length == 0)
                throw new FormatException(Tr("Въведи име на всяка колона."));
            if (!final.Add(draft.Name) || !names.TryAdd(typed, draft))
                throw new FormatException(Tr($"Има две колони с име {draft.Name}."));
        }
        return names.Count > 0 ? names : throw new FormatException(Tr("Таблицата трябва да има поне една колона."));
    }

    private static ColumnDraft[] Columns(IReadOnlyList<IndexPart> parts, string label, IReadOnlyDictionary<string, ColumnDraft> names) =>
        parts.Count == 0 ? throw new FormatException(Tr($"Избери колони за {label}."))
            : parts.Select(part => names.GetValueOrDefault(part.Column) ?? throw new FormatException(Tr($"Няма колона {part.Column} за {label}."))).ToArray();

    private static bool Fits(string name, int version) => version >= 4 ? name.Length <= 63 : Encoding.UTF8.GetByteCount(name) <= 31;

    private static string NewName(string name, string what, int version) => name.Length == 0 ? throw new FormatException(Tr($"Въведи име на {what}."))
        : Fits(name, version) ? Quote(name) : throw new FormatException(version >= 4 ? Tr($"Името {name} е твърде дълго. Побират се 63 знака.")
            : Tr($"Името {name} е твърде дълго. Побират се 31 латински букви или 15 на кирилица."));

    private static string ShortName(string name, string suffix)
    {
        while (!Fits(name + suffix, 2))
            name = name[..^1];
        return name + suffix;
    }

    // Въведеният тип или израз не трябва да може да добави друго действие към заявката.
    private static string Fragment(string text, string problem)
    {
        text = text.Trim();
        var bare = Quoted().Replace(text, "x");
        var depth = 0;
        var valid = text.Length > 0 && !bare.Contains("--") && !bare.Contains("/*") && bare.IndexOfAny(['\'', '"', ';', '@']) < 0;
        foreach (var c in bare)
        {
            depth += c is '(' or '[' ? 1 : c is ')' or ']' ? -1 : 0;
            valid &= depth >= 0 && !(c == ',' && depth == 0);
        }
        return valid && depth == 0 ? text : throw new FormatException(problem);
    }

    private static string ColumnComment(SqlTable table, ColumnDraft draft) => $"COMMENT ON COLUMN {Quote(table.Name)}.{Quote(draft.Name)} IS {CommentSql(draft.Comment)}";
    private static string CommentSql(string text) => text.Length == 0 ? "NULL" : Literal(text);
    private static string Literal(string text) => "'" + text.Replace("'", "''") + "'";
    private static string Quote(string name) => SqlDialect.Firebird.Quote(name);

    [GeneratedRegex(@"'(?:[^']|'')*'|""(?:[^""]|"""")*""")]
    private static partial Regex Quoted();
    [GeneratedRegex(@"\G\s*(""(?:[^""]|"""")+""|[^\s""(),]+)(?:\s+(ASC|DESC))?\s*(,|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Part();
    [GeneratedRegex("^[A-Z][A-Z0-9_$]*$")]
    private static partial Regex Plain();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_$]*$")]
    private static partial Regex Simple();
    [GeneratedRegex(@"^INTEG_\d+$")]
    private static partial Regex AutomaticName();
    [GeneratedRegex(@"^(DEFAULT\b|=)", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultWord();
    [GeneratedRegex(@"^'(?:[^']|'')*'$")]
    private static partial Regex TextLiteral();
    [GeneratedRegex(@"^-?\d+(\.\d+)?$")]
    private static partial Regex Number();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
