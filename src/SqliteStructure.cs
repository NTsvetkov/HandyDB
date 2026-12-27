using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Едно ограничение, например NOT NULL или FOREIGN KEY (…). Kind е първата му дума, а Text е дословно от дефиницията.</summary>
internal sealed record SqliteClause(string Kind, string Name, string Text, IReadOnlyList<SqliteWord> Words);

/// <summary>Text е без кавичките, когато е име в кавички.</summary>
internal readonly record struct SqliteWord(string Text, bool Bare, bool Quoted, int Start, int End)
{
    public bool Is(string word) => Bare && Text.Equals(word, StringComparison.OrdinalIgnoreCase);
}

internal sealed record SqliteField(string Name, string NameText, string Type, string Text, IReadOnlyList<SqliteClause> Clauses);

/// <summary>CREATE TABLE, разделена на части, които се пренасят дословно, когато таблицата се създава наново.</summary>
internal sealed record SqliteTable(string Name, IReadOnlyList<SqliteField> Fields, IReadOnlyList<SqliteClause> Constraints, string Options, bool HasComments)
{
    public IReadOnlyList<string> Triggers { get; init; } = [];
    /// <summary>От кое ограничение е показаният ключ. Останалите индекси са отделни команди.</summary>
    public Dictionary<object, SqliteClause> Origins { get; } = new(ReferenceEqualityComparer.Instance);
    public bool WithoutRowId => Options.Contains("ROWID", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Структурата в SQLite. ALTER TABLE там може само да преименува и да добави проста колона. За останалото таблицата се създава наново,
/// редовете се пренасят и индексите и тригерите се връщат, всичко в една транзакция.
/// </summary>
internal static partial class SqliteStructure
{
    private static readonly HashSet<string> ColumnStarts = new(["CONSTRAINT", "PRIMARY", "UNIQUE", "CHECK", "DEFAULT", "COLLATE", "REFERENCES", "GENERATED", "AS", "NOT", "NULL"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> TableStarts = new(["CONSTRAINT", "PRIMARY", "UNIQUE", "CHECK", "FOREIGN"], StringComparer.OrdinalIgnoreCase);

    public static SqliteTable Parse(string name, string sql)
    {
        var words = Words(sql, out var comments);
        var open = words.FindIndex(word => word.Is("("));
        if (open < 0)
            throw Unreadable();
        var end = Close(words, open);
        List<SqliteField> fields = [];
        List<SqliteClause> constraints = [];
        foreach (var item in Items(words, open + 1, end))
        {
            if (constraints.Count > 0 || item[0].Bare && TableStarts.Contains(item[0].Text))
            {
                // Запетаята между две ограничения на таблицата не е задължителна.
                constraints.AddRange(Clauses(sql, item, 0, TableStarts, out _));
                continue;
            }
            var clauses = Clauses(sql, item, 1, ColumnStarts, out var type);
            fields.Add(new SqliteField(item[0].Text, sql[item[0].Start..item[0].End], type > 1 ? Spaces().Replace(Slice(sql, item, 1, type), " ") : "",
                Slice(sql, item, 0, item.Count), clauses));
        }
        return new SqliteTable(name, fields, constraints, end + 1 < words.Count ? Slice(sql, words, end + 1, words.Count) : "", comments > words[open].Start);
    }

    /// <summary>Съставя показаното в прозореца от частите на таблицата и командите на индексите ѝ.</summary>
    public static TableStructure Read(SqliteTable table, string sql, IReadOnlyList<(string Name, string Sql)> indexes)
    {
        List<TableIndex> keys = [], uniques = [];
        List<ExistingForeignKey> foreignKeys = [];
        List<string> checks = [];
        string? counter = null;

        void Add(SqliteClause clause, SqliteField? field)
        {
            switch (clause.Kind)
            {
                case "PRIMARY" or "UNIQUE":
                {
                    var primary = clause.Kind == "PRIMARY";
                    var parts = field is null ? Parts(clause.Words, 0, out _) : [new IndexPart(field.Name, "", clause.Words.Any(word => word.Is("DESC")))];
                    if (primary && clause.Words.Any(word => word.Is("AUTOINCREMENT")))
                        counter = parts is [var only] ? only.Column : null;
                    var key = new TableIndex(new IndexDraft(primary ? "PRIMARY" : clause.Name, primary ? IndexKind.Primary : IndexKind.Unique, parts ?? []),
                        clause.Text, "", parts is null);
                    table.Origins.Add(key, clause);
                    (primary ? keys : uniques).Add(key);
                    break;
                }
                case "REFERENCES" or "FOREIGN":
                    var foreign = new ExistingForeignKey(clause.Name, (field is null ? "" : field.Name + " ") + clause.Text);
                    table.Origins.Add(foreign, clause);
                    foreignKeys.Add(foreign);
                    break;
                case "CHECK":
                    checks.Add(clause.Text);
                    break;
            }
        }
        foreach (var field in table.Fields)
            foreach (var clause in field.Clauses)
                Add(clause, field);
        foreach (var clause in table.Constraints)
            Add(clause, null);
        if (table.Options.Length > 0)
            checks.Add(table.Options);

        var primaryParts = keys.SelectMany(key => key.Values.Parts).ToArray();
        var columns = table.Fields.Select(field =>
        {
            var key = primaryParts.Any(part => Same(part.Column, field.Name));
            var (kind, value) = Same(counter ?? "", field.Name) ? (DefaultKind.AutoIncrement, "") : ReadDefault(field.Clauses.LastOrDefault(clause => clause.Kind == "DEFAULT"));
            var computed = field.Clauses.Any(clause => clause.Kind is "GENERATED" or "AS");
            var kept = field.Clauses.Where(clause => clause.Kind is "CHECK" or "GENERATED" or "AS").Select(clause => clause.Text).ToList();
            if (kind != DefaultKind.AutoIncrement && key && IsAlias(primaryParts, field.Type, table.WithoutRowId))
                kept.Insert(0, Tr("получава номер от SQLite"));
            return new ExistingColumn(new ColumnDraft(field.Name, field.Type, !key && !field.Clauses.Any(clause => clause.Kind == "NOT"), kind, value, "",
                field.Clauses.LastOrDefault(clause => clause.Kind == "COLLATE") is { } collate ? collate.Words[^1].Text : ""), field.Text, computed, string.Join(", ", kept));
        }).ToArray();

        var separate = indexes.Select(index =>
        {
            var words = Words(index.Sql, out _);
            var on = words.FindIndex(word => word.Is("ON"));
            var parts = Parts(words, on, out var end);
            var simple = parts is not null && end == words.Count - 1 && parts.All(part => table.Fields.Any(field => Same(field.Name, part.Column)));
            return new TableIndex(new IndexDraft(index.Name, words[1].Is("UNIQUE") ? IndexKind.Unique : IndexKind.Index, simple ? parts! : []), index.Sql, "", !simple);
        });
        return new TableStructure(string.Join('\n', [sql, .. indexes.Select(index => index.Sql), .. table.Triggers]), "", "", "", "", columns,
            [.. keys, .. uniques, .. separate], foreignKeys, checks) { Source = table };
    }

    /// <summary>Връща null, ако няма промени. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan? Plan(SqlTable table, StructureEdit edit)
    {
        var from = edit.From;
        var source = from.Source!;
        List<string> warnings = [];
        var count = 0;
        var rebuild = false;
        HashSet<SqliteClause> removed = new(ReferenceEqualityComparer.Instance);

        var kept = edit.Columns.Where(column => column.Draft is not null).Select(column => (column.Original, Draft: Trim(column.Draft!))).ToArray();
        var names = Names(kept.Select(column => column.Draft));
        // Таблицата се създава с досегашните имена, за да важат за нея старите ограничения, индекси и тригери. Преименува се накрая.
        string Old(string name) => kept.FirstOrDefault(column => Same(column.Draft.Name, name)).Original?.Values.Name ?? name;
        IndexPart[] OldParts(IEnumerable<IndexPart> parts) => parts.Select(part => part with { Column = Old(part.Column) }).ToArray();

        var dropped = edit.Columns.Where(column => column.Draft is null).Select(column => column.Original!.Values.Name).ToArray();
        string? Lost(IEnumerable<SqliteWord> words) => dropped.FirstOrDefault(name => words.Any(word => !word.Quoted && Same(word.Text, name)));
        foreach (var name in dropped)
        {
            rebuild = true;
            count++;
            warnings.Add(Tr($"Данните в {name} ще се изтрият и не могат да се върнат."));
        }

        // Ключовете и индексите.
        List<IndexDraft> added = [];
        List<string> drops = [], keptIndexes = [];
        IndexDraft? primary = null;
        var newPrimary = false;
        foreach (var index in edit.Indexes)
        {
            var origin = index.Original is null ? null : source.Origins.GetValueOrDefault(index.Original);
            if (index.Draft is not null && IsSame(index, edit.Columns))
            {
                var original = index.Original!;
                if (original.Locked && Lost(Words(original.Definition, out _)) is { } used)
                    throw new FormatException(Tr($"{(original.Values.Kind == IndexKind.Primary ? Tr("Първичният ключ") : Tr($"Индексът {original.Values.Name}"))} ползва {used}. Махни и него или остави колоната."));
                if (original.Values.Kind == IndexKind.Primary)
                    primary = index.Draft;
                else if (origin is null)
                    keptIndexes.Add(original.Definition);
                continue;
            }
            count++;
            if (origin is not null)
            {
                removed.Add(origin);
                rebuild = true;
            }
            else if (index.Original is { } separate)
                drops.Add($"DROP INDEX {Quote(separate.Values.Name)}");
            if (index.Draft is not { } draft)
                continue;
            if (draft.Parts.Count == 0 && index.Original is { Locked: false, Values.Parts.Count: > 0 } gone && gone.Values.Parts.All(part => dropped.Contains(part.Column)))
            {
                if (gone.Values.Kind != IndexKind.Primary)
                    warnings.Add(Tr($"Заедно с {gone.Values.Parts[0].Column} се маха и {(origin is null ? Tr("индексът ") + gone.Values.Name : origin.Text)}."));
                continue;
            }
            Check(draft, names);
            if (draft.Kind == IndexKind.Primary)
            {
                if (primary is not null)
                    throw new FormatException(Tr("Таблицата може да има само един първичен ключ."));
                primary = draft;
                newPrimary = rebuild = true;
            }
            else
                added.Add(draft);
            if (draft.Kind is IndexKind.Primary or IndexKind.Unique)
                warnings.Add(Tr($"Ако в {WriteParts(draft.Parts)} има повтарящи се стойности, SQLite отказва цялата промяна."));
        }
        var hadPrimary = from.Indexes.Any(index => index.Values.Kind == IndexKind.Primary);
        if (hadPrimary && primary is null)
        {
            newPrimary = true;
            if (source.WithoutRowId)
                throw new FormatException(Tr("Таблица WITHOUT ROWID трябва да има първичен ключ."));
            warnings.Add(Tr("Без първичен ключ Handy DB ще намира редовете по скрития им номер."));
        }

        // Външните ключове и проверките.
        foreach (var key in edit.DroppedForeignKeys)
        {
            removed.Add(source.Origins[key]);
            rebuild = true;
            count++;
            warnings.Add(Tr($"Без външния ключ {key.Definition} SQLite вече не пази връзката между таблиците."));
        }
        foreach (var clause in source.Constraints.Where(clause => clause.Kind is "CHECK" or "FOREIGN" && !removed.Contains(clause)))
            if (Lost(clause.Kind == "CHECK" ? clause.Words : clause.Words.TakeWhile(word => !word.Is("REFERENCES"))) is { } name)
            {
                removed.Add(clause);
                warnings.Add(Tr($"Заедно с {name} се маха и {clause.Text}"));
            }
        foreach (var field in source.Fields.Where(field => !dropped.Contains(field.Name)))
            foreach (var clause in field.Clauses.Where(clause => clause.Kind is "CHECK" or "GENERATED" or "AS"))
                if (Lost(clause.Words) is { } name)
                {
                    if (clause.Kind != "CHECK")
                        throw new FormatException(Tr($"Не можеш да махнеш {name}, докато я ползва изчислимата колона {field.Name}. Махни и нея."));
                    removed.Add(clause);
                    warnings.Add(Tr($"Заедно с {name} се маха и {clause.Text}"));
                }
        foreach (var trigger in source.Triggers.Select(sql => Words(sql, out _)))
            if (Lost(trigger.SkipWhile(word => !word.Is("OF")).TakeWhile(word => !word.Is("ON"))) is { } name)
                throw new FormatException(Tr($"Не можеш да махнеш {name}, докато тригер на таблицата следи промените в нея."));
        foreach (var key in edit.NewForeignKeys)
        {
            rebuild = true;
            count++;
            warnings.Add(Tr($"Ако в {WriteParts(key.Columns)} има стойност, която липсва в {key.Table.Trim()}, промяната се отказва.") +
                (key.OnDelete == "CASCADE" ? " " + Cascade(key) : ""));
        }
        WarnUnindexed(edit, warnings);

        // Колоните.
        var newIsAlias = primary is not null && names[primary.Parts.FirstOrDefault()?.Column ?? ""].FirstOrDefault() is { } first &&
            IsAlias(primary.Parts, first.Type, source.WithoutRowId);
        List<string> additions = [];
        List<(string Old, string New)> renames = [];
        var place = -1;
        var moved = false;
        var ended = false;
        foreach (var (original, draft) in kept)
        {
            RequireCounter(draft, primary, source.WithoutRowId);
            if (original is null)
            {
                ended = true;
                count++;
                if (draft.DefaultKind is DefaultKind.None or DefaultKind.Value && (draft.Nullable || draft.DefaultKind == DefaultKind.Value) &&
                    primary?.Parts.Any(part => Same(part.Column, draft.Name)) != true)
                    additions.Add($"ALTER TABLE {Quote(source.Name)} ADD COLUMN {Definition(draft, false)}");
                else
                    rebuild = true;
                if (!draft.Nullable && draft.DefaultKind == DefaultKind.None)
                    warnings.Add(Tr($"{draft.Name} не допуска NULL и няма стойност по подразбиране. Ако в таблицата има редове, SQLite отказва цялата промяна."));
                continue;
            }
            var at = from.Columns.TakeWhile(column => !ReferenceEquals(column, original)).Count();
            moved |= ended || at < place;
            place = at;
            var old = original.Values;
            if (draft.Name != old.Name)
            {
                NewName(draft.Name, Tr("колоната"));
                renames.Add((old.Name, draft.Name));
                count++;
                warnings.Add(Tr($"Изгледите и тригерите във файла ще следват новото име на {old.Name}, но програмите, които я ползват, няма да я намират."));
            }
            if (draft with { Name = old.Name } == old)
                continue;
            if (original.Locked)
                throw new FormatException(Tr($"Колоната {old.Name} е изчислима. Може само да се преименува, премести или махне."));
            rebuild = true;
            count++;
            if ((old.DefaultKind == DefaultKind.AutoIncrement) != (draft.DefaultKind == DefaultKind.AutoIncrement))
                newPrimary = true;
            if (!Same(draft.Type, old.Type))
                warnings.Add(Tr($"{old.Name}: {(old.Type.Length == 0 ? Tr("без тип") : old.Type)} става {(draft.Type.Length == 0 ? Tr("без тип") : draft.Type)}. ") +
                    (SqliteBrowser.AffinityOf(old.Type) is Affinity.Text or Affinity.None && SqliteBrowser.AffinityOf(draft.Type) is not (Affinity.Text or Affinity.None)
                        ? Tr("Текст, който е число, става число (007 става 7), а останалият остава текст.") : Tr("Стойностите, които не могат да се превърнат, остават каквито са.")));
            if (old.Nullable && !draft.Nullable)
                warnings.Add(Tr($"Ако в {old.Name} вече има NULL, SQLite отказва цялата промяна."));
        }
        if (moved)
        {
            rebuild = true;
            count++;
        }
        if (count == 0)
            return null;

        var renameSql = Renames(source.Name, from, dropped, renames);
        var indexSql = added.Select(index => IndexSql(source.Name, index)).ToArray();
        List<string> statements;
        if (!rebuild)
            statements = [.. drops, .. renameSql, .. additions, .. indexSql];
        else
        {
            if (kept.FirstOrDefault(column => column.Original is null && renames.Any(rename => Same(rename.Old, column.Draft.Name))) is { Draft: { } taken })
                throw new FormatException(Tr($"Името {taken.Name} се освобождава с тази промяна. Първо запиши преименуването и после добави новата колона."));
            var temporary = "handy_new_" + source.Name;
            var key = primary is null ? null : primary with { Parts = OldParts(primary.Parts) };
            // Единствената колона на ключа го носи при себе си, както обикновено се пише в SQLite.
            var inline = newPrimary && key is { Parts: [{ Descending: false } only] } ? only.Column : null;
            var lines = kept.Select(column =>
            {
                var suffix = column.Original is { } original ? original.Values.Name : column.Draft.Name;
                var keySql = Same(inline ?? "", suffix) ? " PRIMARY KEY" + (column.Draft.DefaultKind == DefaultKind.AutoIncrement ? " AUTOINCREMENT" : "") : "";
                var inKey = key?.Parts.Any(part => Same(part.Column, suffix)) == true;
                return column.Original is null ? Definition(column.Draft, inKey && newIsAlias, keySql)
                    : Changed(source.Fields.First(field => field.Name == column.Original.Values.Name), column.Original.Values, column.Draft, removed, newPrimary, keySql, inKey, newIsAlias);
            }).ToList();
            lines.AddRange(source.Constraints.Where(clause => !removed.Contains(clause) && !(newPrimary && clause.Kind == "PRIMARY")).Select(clause => clause.Text));
            if (newPrimary && key is not null && inline is null)
                lines.Add(IndexSql(source.Name, key));
            lines.AddRange(edit.NewForeignKeys.Select(foreign => ForeignSql(foreign with
            {
                Columns = OldParts(foreign.Columns), References = Same(foreign.Table.Trim(), source.Name) ? OldParts(foreign.References) : foreign.References
            }, names, foreign.Columns)));

            var copied = kept.Where(column => column.Original is { Locked: false }).Select(column => Quote(column.Original!.Values.Name)).ToList();
            // Скритите номера на редовете се пазят, защото друга програма може да разчита на тях.
            if (!source.WithoutRowId && !newIsAlias && new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(name =>
                !from.Columns.Any(column => Same(column.Values.Name, name)) && !names.Contains(name)) is { } hidden)
                copied.Insert(0, hidden);
            var list = string.Join(", ", copied);
            if (copied.Count == 0)
                throw new FormatException(Tr("Трябва да остане поне една от сегашните колони."));
            statements = [$"CREATE TABLE {Quote(temporary)} (\n  {string.Join(",\n  ", lines)}\n){(source.Options.Length > 0 ? " " + source.Options : "")}",
                $"INSERT INTO {Quote(temporary)} ({list})\nSELECT {list} FROM {Quote(source.Name)}"];
            // Номерата на изтритите последни редове не се дават отново.
            if (kept.Any(column => column.Draft.DefaultKind == DefaultKind.AutoIncrement) && from.Columns.Any(column => column.Values.DefaultKind == DefaultKind.AutoIncrement))
                statements.AddRange([$"DELETE FROM sqlite_sequence WHERE name = {Literal(temporary)}",
                    $"INSERT INTO sqlite_sequence (name, seq) SELECT {Literal(temporary)}, seq FROM sqlite_sequence WHERE name = {Literal(source.Name)}"]);
            statements.AddRange([$"DROP TABLE {Quote(source.Name)}",
                // Без това SQLite отказва преименуването, докато има изглед към таблицата.
                "PRAGMA legacy_alter_table = ON", $"ALTER TABLE {Quote(temporary)} RENAME TO {Quote(source.Name)}", "PRAGMA legacy_alter_table = OFF",
                .. keptIndexes, .. source.Triggers, .. renameSql, .. indexSql]);
            warnings.Add(Tr("SQLite не може да направи това направо. Handy DB създава таблицата наново, пренася редовете и връща индексите и тригерите. " +
                "На диска трябва място за още едно нейно копие."));
            if (source.HasComments)
                warnings.Add(Tr("Коментарите в SQL текста на таблицата може да се загубят."));
        }
        return new StructurePlan((rebuild ? "PRAGMA foreign_keys = OFF;\n\n" : "") + $"BEGIN IMMEDIATE;\n\n{string.Join(";\n\n", statements)};\n\nCOMMIT", count, warnings, [])
        {
            Statements = statements
        };
    }

    /// <summary>Заявките за нова таблица. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan Create(SqlTable table, StructureEdit edit)
    {
        var name = NewName(table.Name, Tr("таблицата"));
        var columns = edit.Columns.Select(column => Trim(column.Draft!)).ToArray();
        var names = Names(columns);
        var indexes = edit.Indexes.Select(index => index.Draft!).ToArray();
        foreach (var index in indexes)
            Check(index, names);
        var keys = indexes.Where(index => index.Kind == IndexKind.Primary).ToArray();
        if (keys.Length > 1)
            throw new FormatException(Tr("Таблицата може да има само един първичен ключ."));
        var primary = keys.FirstOrDefault();
        var inline = primary is { Parts: [{ Descending: false } only] } ? only.Column : null;
        var lines = columns.Select(column =>
        {
            RequireCounter(column, primary, false);
            var key = Same(inline ?? "", column.Name);
            return Definition(column, key && IsAlias(primary!.Parts, column.Type, false),
                key ? " PRIMARY KEY" + (column.DefaultKind == DefaultKind.AutoIncrement ? " AUTOINCREMENT" : "") : "");
        }).ToList();
        if (primary is not null && inline is null)
            lines.Add(IndexSql(table.Name, primary));
        lines.AddRange(edit.NewForeignKeys.Select(key => ForeignSql(key, names, key.Columns)));
        var warnings = edit.NewForeignKeys.Where(key => key.OnDelete == "CASCADE").Select(Cascade).ToList();
        WarnUnindexed(edit, warnings);
        string[] statements = [$"CREATE TABLE {name} (\n  {string.Join(",\n  ", lines)}\n)",
            .. indexes.Where(index => index.Kind != IndexKind.Primary).Select(index => IndexSql(table.Name, index))];
        return new StructurePlan(statements.Length == 1 ? statements[0] : $"BEGIN IMMEDIATE;\n\n{string.Join(";\n\n", statements)};\n\nCOMMIT", 1, warnings, [])
        {
            Statements = statements
        };
    }

    /// <summary>Индексът следва преименуваната колона, но не и махнатата.</summary>
    public static bool IsSame(IndexEdit index, IReadOnlyList<ColumnEdit> columns)
    {
        if (index.Original is not { } original)
            return false;
        if (original.Locked)
            return true;
        string Now(string name) => columns.FirstOrDefault(column => column.Original is not null && Same(column.Original.Values.Name, name))?.Draft?.Name.Trim() ?? "";
        return index.Draft is { } draft && draft.Kind == original.Values.Kind && (draft.Kind == IndexKind.Primary || draft.Name.Trim() == original.Values.Name) &&
            draft.Parts.Count == original.Values.Parts.Count && draft.Parts.Zip(original.Values.Parts).All(pair =>
                Same(pair.First.Column, Now(pair.Second.Column)) && pair.First.Descending == pair.Second.Descending);
    }

    public static bool IsText(string type) => SqliteBrowser.AffinityOf(type) is Affinity.Text or Affinity.None && !type.Contains("BLOB", StringComparison.OrdinalIgnoreCase);

    /// <summary>Дали SQL текстът споменава това име извън низовете и коментарите.</summary>
    public static bool Mentions(string sql, string name) => Words(sql, out _).Any(word => !word.Quoted && Same(word.Text, name));

    // Сменя само засегнатото, а останалото от колоната се пренася дословно.
    private static string Changed(SqliteField field, ColumnDraft old, ColumnDraft draft, HashSet<SqliteClause> removed, bool newPrimary, string keySql, bool inKey, bool alias)
    {
        if (draft with { Name = old.Name } == old && !newPrimary && !field.Clauses.Any(removed.Contains))
            return field.Text;
        var redefault = draft.DefaultKind != old.DefaultKind || draft.Default != old.Default;
        var recollated = draft.Collation != old.Collation;
        var type = draft.Type == old.Type ? old.Type : TypeSql(draft);
        List<string> words = [field.NameText];
        if (type.Length > 0)
            words.Add(type);
        words.AddRange(field.Clauses.Where(clause => !removed.Contains(clause) && clause.Kind switch
        {
            "PRIMARY" => !newPrimary, "NOT" => !draft.Nullable, "NULL" => draft.Nullable, "DEFAULT" => !redefault, "COLLATE" => !recollated, _ => true
        }).Select(clause => clause.Text));
        var sql = string.Join(' ', words) + keySql;
        // Колона от ключа, която досега е била без NOT NULL, остава такава, за да не се откажат наличните редове.
        if (!draft.Nullable && !field.Clauses.Any(clause => clause.Kind == "NOT") && (!inKey || old.Nullable) && !(inKey && alias))
            sql += " NOT NULL";
        return sql + (redefault ? DefaultSql(draft) : "") + (recollated ? CollationSql(draft) : "");
    }

    private static string Definition(ColumnDraft draft, bool alias, string keySql = "") => $"{NewName(draft.Name, Tr("колоната"))}{(TypeSql(draft) is { Length: > 0 } type ? " " + type : "")}" +
        keySql + (draft.Nullable || alias ? "" : " NOT NULL") + DefaultSql(draft) + CollationSql(draft);

    private static List<string> Renames(string table, TableStructure from, string[] dropped, List<(string Old, string New)> renames)
    {
        var taken = from.Columns.Select(column => column.Values.Name).Where(name => !dropped.Contains(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var waiting = renames.ToList();
        List<string> statements = [];
        while (waiting.Count > 0)
        {
            var next = waiting.FindIndex(item => Same(item.Old, item.New) || !taken.Contains(item.New));
            if (next < 0)
                throw new FormatException(Tr("Две колони не могат да си разменят имената наведнъж. Преименувай ги на два пъти."));
            var (old, name) = waiting[next];
            waiting.RemoveAt(next);
            taken.Remove(old);
            taken.Add(name);
            statements.Add($"ALTER TABLE {Quote(table)} RENAME COLUMN {Quote(old)} TO {Quote(name)}");
        }
        return statements;
    }

    private static ColumnDraft Trim(ColumnDraft draft) => draft with { Name = draft.Name.Trim(), Type = draft.Type.Trim(), Collation = draft.Collation.Trim() };

    /// <summary>Точно INTEGER PRIMARY KEY е самият номер на реда и SQLite го дава сам.</summary>
    private static bool IsAlias(IReadOnlyList<IndexPart> key, string type, bool withoutRowId) => key.Count == 1 && !withoutRowId && Same(type, "INTEGER");

    private static void RequireCounter(ColumnDraft draft, IndexDraft? primary, bool withoutRowId)
    {
        if (draft.DefaultKind == DefaultKind.AutoIncrement && !(primary is { Parts: [{ Descending: false } only] } && Same(only.Column, draft.Name) && IsAlias(primary.Parts, draft.Type, withoutRowId)))
            throw new FormatException(Tr($"{draft.Name} може да получава номер (AUTOINCREMENT) само ако е INTEGER и е единствената колона в първичния ключ."));
    }

    private static string TypeSql(ColumnDraft draft) => draft.Type.Length == 0 || TypeName().IsMatch(draft.Type) &&
        !Words(draft.Type, out _).Any(word => ColumnStarts.Contains(word.Text)) ? draft.Type
        : throw new FormatException(Tr($"Въведи валиден тип за {draft.Name}, например TEXT или DECIMAL(10,2)."));

    private static string CollationSql(ColumnDraft draft) => draft.Collation.Length == 0 || !IsText(draft.Type) ? "" : " COLLATE " + (Plain().IsMatch(draft.Collation) ? draft.Collation : Quote(draft.Collation));

    private static string DefaultSql(ColumnDraft draft)
    {
        switch (draft.DefaultKind)
        {
            case DefaultKind.Value:
                return " DEFAULT " + (SqliteBrowser.AffinityOf(draft.Type) != Affinity.Text && Number().IsMatch(draft.Default) ? draft.Default : Literal(draft.Default));
            case DefaultKind.Expression:
                var text = draft.Default.Trim();
                try
                {
                    // Изразът е в скоби и не може да излезе от тях, ако неговите са по двойки.
                    var words = Words($"({text})", out var comments);
                    if (text.Length > 0 && comments < 0 && !words.Any(word => word.Is(";")) && Close(words, 0) == words.Count - 1)
                        return Constant().IsMatch(text) ? " DEFAULT " + text : $" DEFAULT ({text})";
                }
                catch (InvalidOperationException)
                {
                }
                throw new FormatException(Tr($"Въведи валиден израз по подразбиране за {draft.Name}, например CURRENT_TIMESTAMP."));
            default:
                return "";
        }
    }

    private static (DefaultKind Kind, string Text) ReadDefault(SqliteClause? clause)
    {
        if (clause is null)
            return (DefaultKind.None, "");
        var words = clause.Words.SkipWhile(word => !word.Is("DEFAULT")).Skip(1).ToArray();
        var text = clause.Text[(words[0].Start - clause.Words[0].Start)..];
        if (Number().IsMatch(text))
            return (DefaultKind.Value, text.TrimStart('+'));
        if (words is [var only] && (only.Quoted || !only.Bare))
            return (DefaultKind.Value, only.Text);
        return (DefaultKind.Expression, text[0] == '(' && text[^1] == ')' ? text[1..^1].Trim() : text);
    }

    private static string IndexSql(string table, IndexDraft index)
    {
        var parts = string.Join(", ", index.Parts.Select(part => Quote(part.Column) + (part.Descending ? " DESC" : "")));
        if (index.Kind == IndexKind.Primary)
            return $"PRIMARY KEY ({parts})";
        // В SQLite всеки индекс трябва да има име и то е едно за целия файл.
        var name = index.Name.Trim() is { Length: > 0 } given ? given : $"{table}_{string.Join('_', index.Parts.Select(part => part.Column))}";
        return $"CREATE {(index.Kind == IndexKind.Unique ? "UNIQUE " : "")}INDEX {NewName(name, Tr("индекса"))} ON {Quote(table)} ({parts})";
    }

    /// <param name="typed">Колоните с имената от екрана, по които се проверяват.</param>
    private static string ForeignSql(ForeignKeyDraft key, ILookup<string, ColumnDraft> names, IReadOnlyList<IndexPart> typed)
    {
        Check(typed, Tr("външния ключ"), names);
        if (key.Table.Trim().Length == 0 || key.References.Count != key.Columns.Count)
            throw new FormatException(Tr("Избери таблица за външния ключ и същия брой колони в нея."));
        if (key.Columns.Concat(key.References).Any(part => part.Descending))
            throw new FormatException(Tr("Колоните на външния ключ нямат посока. Махни DESC."));
        static string List(IEnumerable<IndexPart> parts) => string.Join(", ", parts.Select(part => Quote(part.Column)));
        return (key.Name.Trim().Length == 0 ? "" : $"CONSTRAINT {NewName(key.Name, Tr("външния ключ"))} ") +
            $"FOREIGN KEY ({List(key.Columns)}) REFERENCES {Quote(key.Table.Trim())} ({List(key.References)}) ON DELETE {key.OnDelete} ON UPDATE {key.OnUpdate}";
    }

    private static string Cascade(ForeignKeyDraft key) => Tr($"След това изтриване на ред в {key.Table.Trim()} ще трие и свързаните редове тук.");

    private static void WarnUnindexed(StructureEdit edit, List<string> warnings)
    {
        foreach (var key in edit.NewForeignKeys.Where(key => key.Columns.Count > 0 &&
            !edit.Indexes.Any(index => Same(index.Draft?.Parts.FirstOrDefault()?.Column ?? "", key.Columns[0].Column))))
            warnings.Add(Tr($"SQLite не създава сам индекс за външния ключ. При повече редове добави индекс върху {WriteParts(key.Columns)}."));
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
    }

    private static void Check(IReadOnlyList<IndexPart> parts, string label, ILookup<string, ColumnDraft> names)
    {
        if (parts.Count == 0)
            throw new FormatException(Tr($"Избери колони за {label}."));
        if (parts.FirstOrDefault(part => !names.Contains(part.Column)) is { } missing)
            throw new FormatException(Tr($"Няма колона {missing.Column} за {label}."));
    }

    private static string NewName(string name, string what) => name.Trim() is not { Length: > 0 } given ? throw new FormatException(Tr($"Въведи име на {what}."))
        : given.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) ? throw new FormatException(Tr("Имената, които започват със sqlite_, са запазени за SQLite.")) : Quote(given);

    /// <summary>Чете списък като station_id, "Дата" DESC.</summary>
    public static IReadOnlyList<IndexPart> ReadParts(string text) => PostgresStructure.ReadParts(text);
    public static string WriteParts(IEnumerable<IndexPart> parts) => PostgresStructure.WriteParts(parts);

    // Първата скоба след дадената дума. Null, ако в нея има и друго освен имена и посока.
    private static IReadOnlyList<IndexPart>? Parts(IReadOnlyList<SqliteWord> words, int after, out int end)
    {
        end = -1;
        var open = after;
        while (open < words.Count && !words[open].Is("("))
            open++;
        if (open == words.Count)
            return null;
        end = Close(words, open);
        List<IndexPart> parts = [];
        foreach (var item in Items(words, open + 1, end))
        {
            var left = item.Skip(1).Where(word => !word.Is("AUTOINCREMENT") && !word.Is("ASC")).ToArray();
            if (item[0].Is("(") || left.Length > 1 || left is [var direction] && !direction.Is("DESC"))
                return null;
            parts.Add(new IndexPart(item[0].Text, "", left.Length == 1));
        }
        return parts;
    }

    private static List<SqliteClause> Clauses(string sql, IReadOnlyList<SqliteWord> words, int at, HashSet<string> starts, out int first)
    {
        List<int> found = [];
        var named = false;
        for (var i = at; i < words.Count; i++)
        {
            if (words[i].Is("("))
            {
                i = Close(words, i);
                continue;
            }
            var previous = i > at ? words[i - 1] : default;
            if (!words[i].Bare || !starts.Contains(words[i].Text) || previous.Text is not null && previous.Is("SET") ||
                words[i].Is("NOT") && !(i + 1 < words.Count && words[i + 1].Is("NULL")) ||
                previous.Text is not null && (words[i].Is("NULL") && previous.Is("NOT") || words[i].Is("AS") && previous.Is("ALWAYS")))
                continue;
            if (!named)
                found.Add(i);
            named = words[i].Is("CONSTRAINT");
            // След тези думи стои име или стойност, която може да съвпада с някоя от тях.
            if ((named || words[i].Is("DEFAULT") || words[i].Is("COLLATE") || words[i].Is("REFERENCES")) && i + 1 < words.Count && !words[i + 1].Is("("))
                i++;
        }
        first = found.Count > 0 ? found[0] : words.Count;
        return found.Select((start, index) =>
        {
            var end = index + 1 < found.Count ? found[index + 1] : words.Count;
            var constraint = words[start].Is("CONSTRAINT") && start + 2 < end;
            return new SqliteClause(words[constraint ? start + 2 : start].Text.ToUpperInvariant(), constraint ? words[start + 1].Text : "",
                Slice(sql, words, start, end), words.Skip(start).Take(end - start).ToArray());
        }).ToList();
    }

    private static IEnumerable<List<SqliteWord>> Items(IReadOnlyList<SqliteWord> words, int start, int end)
    {
        List<SqliteWord> item = [];
        for (var i = start; i < end; i++)
        {
            if (words[i].Is(","))
            {
                if (item.Count == 0)
                    throw Unreadable();
                yield return item;
                item = [];
                continue;
            }
            var last = words[i].Is("(") ? Close(words, i) : i;
            for (; i <= last; i++)
                item.Add(words[i]);
            i--;
        }
        yield return item.Count > 0 ? item : throw Unreadable();
    }

    private static int Close(IReadOnlyList<SqliteWord> words, int open)
    {
        var depth = 0;
        for (var i = open; i < words.Count; i++)
        {
            depth += words[i].Is("(") ? 1 : words[i].Is(")") ? -1 : 0;
            if (depth == 0)
                return i;
        }
        throw Unreadable();
    }

    private static string Slice(string sql, IReadOnlyList<SqliteWord> words, int start, int end) => sql[words[start].Start..words[end - 1].End];

    /// <param name="comment">Мястото на последния коментар или -1.</param>
    private static List<SqliteWord> Words(string sql, out int comment)
    {
        var tokens = SqlText.Tokenize(sql, out var complete, SqlDialect.Sqlite);
        if (!complete)
            throw Unreadable();
        comment = tokens.LastOrDefault(token => token.Kind == SqlTokenKind.Comment) is { Length: > 0 } last ? last.Start : -1;
        return tokens.Where(token => token.Kind != SqlTokenKind.Comment).Select(token =>
        {
            var text = sql.Substring(token.Start, token.Length);
            var quoted = token.Kind == SqlTokenKind.Quoted;
            var name = token.Kind == SqlTokenKind.Name;
            if (quoted || name)
                text = text[0] == '[' ? text[1..^1] : text[1..^1].Replace(new string(text[0], 2), text[..1]);
            return new SqliteWord(text, !quoted && !name, quoted, token.Start, token.End);
        }).ToList();
    }

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static string Literal(string text) => "'" + text.Replace("'", "''") + "'";

    private static string Quote(string name) => SqlDialect.Sqlite.Quote(name);

    private static InvalidOperationException Unreadable() => new(Tr("Структурата на таблицата не може да се разчете."));

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$")]
    private static partial Regex Number();
    [GeneratedRegex(@"^\w[\w ]*(\(\s*\d+\s*(,\s*\d+\s*)?\))?$")]
    private static partial Regex TypeName();
    [GeneratedRegex("^(CURRENT_(TIMESTAMP|DATE|TIME)|TRUE|FALSE|NULL)$", RegexOptions.IgnoreCase)]
    private static partial Regex Constant();
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Plain();
}
