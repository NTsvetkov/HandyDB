using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Чете SHOW CREATE TABLE и съставя един ALTER TABLE. Непознатите свойства на колоните се пренасят дословно.</summary>
internal static partial class MySqlStructure
{
    /// <param name="collations">Действителната подредба на текстовите колони, защото SHOW CREATE TABLE я пропуска понякога.</param>
    public static TableStructure Parse(string sql, string collation, IReadOnlyDictionary<string, string> collations)
    {
        // „CREATE TABLE `име` ( … ) ENGINE=…“. Името може да съдържа скоба.
        var start = sql.IndexOf('(', Skip(sql, sql.IndexOf('`')));
        var end = Skip(sql, start);
        List<ExistingColumn> columns = [];
        List<TableIndex> indexes = [];
        List<ExistingForeignKey> foreignKeys = [];
        List<string> checks = [];
        foreach (var item in Split(sql[(start + 1)..(end - 1)], ','))
        {
            var tokens = Split(item, null);
            if (item.StartsWith('`'))
            {
                columns.Add(Column(item, tokens, collations));
                // MariaDB изписва проверката до самата колона.
                if (tokens.IndexOf("CHECK") is > 0 and var check && check + 1 < tokens.Count)
                    checks.Add("CHECK " + tokens[check + 1]);
            }
            else if (tokens is ["CONSTRAINT", _, "FOREIGN", ..])
                foreignKeys.Add(new ExistingForeignKey(Name(tokens[1]), item));
            else if (tokens[0] is "CONSTRAINT" or "CHECK" or "PERIOD")
                checks.Add(item);
            else
                indexes.Add(Index(item, tokens));
        }

        var options = Split(sql[end..], null);
        string Option(string key) => options.FirstOrDefault(token => token.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? "";
        var number = Option("AUTO_INCREMENT");
        return new TableStructure(
            sql[..end] + " " + string.Join(' ', options.Where(token => !token.StartsWith("AUTO_INCREMENT=", StringComparison.Ordinal))),
            Option("ENGINE"), Option("COMMENT") is { Length: > 0 } comment ? Unquote(comment) : "", number,
            collation, columns, indexes, foreignKeys, checks);
    }

    private static TableIndex Index(string definition, List<string> tokens)
    {
        IndexKind? kind = tokens[0] switch
        {
            "PRIMARY" => IndexKind.Primary, "UNIQUE" => IndexKind.Unique, "KEY" => IndexKind.Index,
            "FULLTEXT" => IndexKind.FullText, "SPATIAL" => IndexKind.Spatial, _ => null
        };
        var at = tokens.FindIndex(token => token.StartsWith('('));
        var name = tokens.Take(at).FirstOrDefault(token => token.StartsWith('`'));
        IReadOnlyList<IndexPart> parts = [];
        var locked = kind is null;
        try
        {
            parts = ReadParts(tokens[at][1..^1]);
        }
        catch (FormatException)
        {
            // Индекс по израз се показва, но може само да се махне.
            locked = true;
        }
        return new TableIndex(new IndexDraft(name is null ? "PRIMARY" : Name(name), kind ?? IndexKind.Index, parts), definition,
            string.Join(' ', tokens.Skip(at + 1)), locked);
    }

    /// <summary>Чете списък като station_id, note(20) DESC. Имената с особени знаци са в обратни апострофи.</summary>
    public static IReadOnlyList<IndexPart> ReadParts(string text)
    {
        List<string> items;
        try
        {
            items = Split(text, ',');
        }
        catch (InvalidOperationException)
        {
            throw new FormatException(Tr("Колоните имат незатворена скоба или апостроф."));
        }
        return items.Select(item =>
        {
            var match = Part().Match(item);
            if (!match.Success)
                throw new FormatException(Tr($"„{item}“ не е колона. Примери: note или note(20)."));
            var name = match.Groups[1].Value;
            return new IndexPart(name[0] == '`' ? Name(name) : name, match.Groups[2].Value,
                match.Groups[3].Value.Equals("DESC", StringComparison.OrdinalIgnoreCase));
        }).ToArray();
    }

    public static string WriteParts(IEnumerable<IndexPart> parts) => string.Join(", ", parts.Select(part =>
        (Plain().IsMatch(part.Column) ? part.Column : MySqlBrowser.Quote(part.Column)) + part.Length + (part.Descending ? " DESC" : "")));

    private static string PartsSql(IEnumerable<IndexPart> parts) => string.Join(", ", parts.Select(part =>
        MySqlBrowser.Quote(part.Column) + part.Length + (part.Descending ? " DESC" : "")));

    private static ExistingColumn Column(string definition, List<string> tokens, IReadOnlyDictionary<string, string> collations)
    {
        var parts = Parts.Read(tokens);
        var kind = parts.AutoIncrement ? DefaultKind.AutoIncrement : parts.Default switch
        {
            null => DefaultKind.None,
            "NULL" => DefaultKind.Null,
            ['\'', ..] => DefaultKind.Value,
            var text when Number().IsMatch(text) => DefaultKind.Value,
            _ => DefaultKind.Expression
        };
        var value = kind switch
        {
            DefaultKind.Value => parts.Default![0] == '\'' ? Unquote(parts.Default) : parts.Default,
            DefaultKind.Expression => parts.Default!,
            _ => ""
        };
        var draft = new ColumnDraft(Name(tokens[0]), parts.Type, parts.Nullable, kind, value,
            parts.Comment is null ? "" : Unquote(parts.Comment),
            parts.Charset.Length > 0 ? collations.GetValueOrDefault(Name(tokens[0]), "") : "");
        var kept = string.Join(' ', new[] { parts.AfterType, parts.OnUpdate is null ? "" : "ON UPDATE " + parts.OnUpdate, parts.Rest }
            .Where(text => text.Length > 0));
        // Знак U+FFFD значи, че двоична стойност не е прочетена точно и не може да се върне същата.
        return new ExistingColumn(draft, definition, parts.Generated || definition.Contains('\uFFFD'), kept);
    }

    private sealed class Parts
    {
        public string Type = "", Charset = "", AfterType = "", Rest = "";
        public string? Default, OnUpdate, Comment;
        public bool Nullable = true, AutoIncrement, Generated;

        public static Parts Read(List<string> tokens)
        {
            var parts = new Parts { Type = tokens[1] };
            var i = 2;
            while (i < tokens.Count && tokens[i].ToLowerInvariant() is "unsigned" or "zerofill")
                parts.Type += " " + tokens[i++];
            var afterType = true;
            for (; i < tokens.Count; i++)
            {
                string Next(int step = 1) => i + step < tokens.Count ? tokens[i + step] : "";
                switch (tokens[i])
                {
                    case "CHARACTER" when Next() == "SET":
                        parts.Charset = Join(parts.Charset, "CHARACTER SET " + Next(2));
                        i += 2;
                        continue;
                    case "COLLATE":
                        parts.Charset = Join(parts.Charset, "COLLATE " + Next());
                        i++;
                        continue;
                    case "NOT" when Next() == "NULL":
                        parts.Nullable = false;
                        i++;
                        break;
                    case "NULL":
                        break;
                    case "DEFAULT":
                        parts.Default = Next();
                        i++;
                        // Например _binary 'текст'.
                        if (parts.Default.StartsWith('_') && Next().StartsWith('\''))
                            parts.Default += " " + tokens[++i];
                        break;
                    case "ON" when Next() == "UPDATE":
                        parts.OnUpdate = Next(2);
                        i += 2;
                        break;
                    case "AUTO_INCREMENT":
                        parts.AutoIncrement = true;
                        break;
                    case "COMMENT":
                        parts.Comment = Next();
                        i++;
                        break;
                    default:
                        parts.Generated |= tokens[i] is "GENERATED" or "AS";
                        if (afterType)
                            parts.AfterType = Join(parts.AfterType, tokens[i]);
                        else
                            parts.Rest = Join(parts.Rest, tokens[i]);
                        continue;
                }
                afterType = false;
            }
            return parts;
        }

        private static string Join(string left, string right) => left.Length == 0 ? right : left + " " + right;
    }

    /// <summary>Връща null, ако няма промени. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan? Plan(SqlTable table, StructureEdit edit)
    {
        List<string> actions = [], warnings = [];
        foreach (var foreignKey in edit.DroppedForeignKeys)
        {
            actions.Add($"DROP FOREIGN KEY {MySqlBrowser.Quote(foreignKey.Name)}");
            warnings.Add(Tr($"Без външния ключ {foreignKey.Name} сървърът вече не пази връзката между таблиците."));
        }
        var changedIndexes = edit.Indexes.Where(index => index.Draft is null || !IsSame(index, edit.Columns)).ToArray();
        foreach (var (original, draft) in changedIndexes.Where(index => index.Original is not null))
        {
            var primary = original!.Values.Kind == IndexKind.Primary;
            actions.Add(primary ? "DROP PRIMARY KEY" : $"DROP INDEX {MySqlBrowser.Quote(original.Values.Name)}");
            if (primary && draft is null && !changedIndexes.Any(index => index.Draft?.Kind == IndexKind.Primary))
                warnings.Add(Tr("Без първичен ключ редовете на таблицата не могат да се редактират в Handy DB."));
        }
        foreach (var (original, _) in edit.Columns.Where(item => item.Draft is null))
        {
            var name = original!.Values.Name;
            actions.Add($"DROP COLUMN {MySqlBrowser.Quote(name)}");
            warnings.Add(Tr($"Данните в {name} ще се изтрият и не могат да се върнат."));
            foreach (var index in edit.From.Indexes.Select(index => index.Values).Where(index => index.Parts.Any(part => part.Column == name)))
                warnings.Add(index.Kind == IndexKind.Primary ? Tr($"{name} е част от първичния ключ.")
                    : Tr($"{name} участва в индекса {index.Name}, който също ще се промени."));
        }

        var kept = edit.Columns.Where(item => item.Draft is not null).ToArray();
        if (kept.Length == 0)
            throw new FormatException(Tr("Таблицата трябва да има поне една колона."));
        List<string> converted = [];
        var names = kept.ToLookup(item => item.Draft!.Name.Trim(), item => item.Draft!, StringComparer.OrdinalIgnoreCase);
        var still = Unmoved(kept.Select(item => item.Original is null ? -1 : edit.From.Columns.IndexOf(item.Original)).ToArray());
        for (var i = 0; i < kept.Length; i++)
        {
            var (original, draft) = (kept[i].Original, kept[i].Draft!);
            var changed = original?.Values != draft;
            if (!changed && still[i])
                continue;
            var place = still[i] ? "" : i == 0 ? " FIRST" : $" AFTER {MySqlBrowser.Quote(kept[i - 1].Draft!.Name.Trim())}";
            if (original is null)
            {
                actions.Add($"ADD COLUMN {Definition(draft, null)}{place}");
                continue;
            }

            var old = original.Values;
            if (changed && original.Locked)
                throw new FormatException(Tr($"Колоната {old.Name} може само да се премести или махне."));
            var definition = changed ? Definition(draft, original) : original.Definition;
            actions.Add((draft.Name == old.Name || !changed ? "MODIFY COLUMN " : $"CHANGE COLUMN {MySqlBrowser.Quote(old.Name)} ") + definition + place);
            if (draft.Name != old.Name)
                warnings.Add(Tr($"Заявките, изгледите и програмите, които ползват {old.Name}, няма да намират колоната под старото име."));
            if (draft.Type != old.Type && !IsLonger(old.Type, draft.Type))
                warnings.Add(Tr($"{old.Name}: {old.Type} става {draft.Type}. Ако стойност не се побира, сървърът отказва цялата промяна, " +
                    $"но дробна част или час може да се закръглят или отрежат."));
            if (IsText(old.Type) && IsText(draft.Type) &&
                Charset(Actual(old.Collation)) != Charset(Actual(draft.Collation)))
            {
                converted.Add(old.Name);
                warnings.Add(Tr($"Текстът в {old.Name} минава от {Charset(Actual(old.Collation))} на {Charset(Actual(draft.Collation))}. " +
                    $"Ако някой знак го няма в новата кодировка, сървърът отказва цялата промяна."));
            }
            if (old.Nullable && !draft.Nullable)
                warnings.Add(Tr($"Ако в {old.Name} вече има NULL, сървърът отказва цялата промяна."));
        }

        foreach (var (original, draft) in changedIndexes.Where(index => index.Draft is not null))
        {
            var (_, kind, parts) = draft!;
            Check(draft, names);
            actions.Add("ADD " + IndexSql(draft) + (original is { Options.Length: > 0 } ? " " + original.Options : ""));
            if (kind is IndexKind.Primary or IndexKind.Unique)
                warnings.Add(Tr($"Ако в {WriteParts(parts)} има повтарящи се стойности, сървърът отказва цялата промяна."));
        }
        foreach (var key in edit.NewForeignKeys)
        {
            var name = key.Name.Trim();
            if (edit.From.ForeignKeys.Any(existing => existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new FormatException(Tr($"Вече има външен ключ {name}. Избери друго име, дори ако махаш стария."));
            actions.Add("ADD " + ForeignSql(key, edit.Engine, names));
            warnings.Add(Tr($"Ако в {WriteParts(key.Columns)} има стойност, която липсва в {key.Table.Trim()}, сървърът отказва цялата промяна.") +
                (key.OnDelete == "CASCADE" ? " " + Cascade(key) : ""));
        }

        if (edit.Engine != edit.From.Engine)
        {
            actions.Add($"ENGINE = {edit.Engine}");
            if (edit.Engine == "MyISAM")
                warnings.Add(Tr("При MyISAM сървърът не може да отменя записаното при грешка."));
        }
        if (edit.Comment != edit.From.Comment)
            actions.Add($"COMMENT = {Literal(edit.Comment)}");
        if (edit.NextNumber.Trim() is var number && number != edit.From.NextNumber)
        {
            if (!ulong.TryParse(number, System.Globalization.NumberStyles.None, null, out var next) || next == 0)
                throw new FormatException(Tr("Следващият номер трябва да е цяло положително число."));
            actions.Add($"AUTO_INCREMENT = {next}");
        }

        if (edit.Collation.Trim() is var collation && collation != edit.From.Collation)
        {
            // Заедно с промяна на колона сървърът може да приложи грешната кодировка към нея.
            if (actions.Count > 0)
                throw new FormatException(Tr("Кодировката на таблицата се сменя отделно. Първо запиши или отмени останалите промени."));
            var charset = CharsetSql(collation);
            actions.Add(edit.ConvertColumns ? "CONVERT TO " + charset : "DEFAULT " + charset);
            var texts = edit.From.Columns.Select(column => column.Values).Where(column => IsText(column.Type)).ToArray();
            if (edit.ConvertColumns)
            {
                converted.AddRange(texts.Where(column => Charset(Actual(column.Collation)) != Charset(collation)).Select(column => column.Name));
                warnings.Add(Tr("Наличните текстове се преобразуват. Ако някой знак го няма в новата кодировка, сървърът отказва цялата промяна."));
                if (texts.Where(column => column.Collation.Length > 0 && column.Collation != collation).Select(column => column.Name).ToArray() is { Length: > 0 } own)
                    warnings.Add(Tr($"{string.Join(", ", own)}: собствената кодировка и правилата за сравнение (например главни и малки букви) се губят."));
                if (texts.Any(column => BaseType(column.Type) is "tinytext" or "text" or "mediumtext") && converted.Count > 0)
                    warnings.Add(Tr("Сървърът може да увеличи типа на текстовите колони, например text да стане mediumtext."));
            }
            else
                warnings.Add(Tr("Сменя се само кодировката за колоните, които ще добавяш. Наличните остават, каквито са."));
        }

        return actions.Count == 0 ? null : new StructurePlan(
            $"ALTER TABLE {MySqlBrowser.Quote(table.Schema)}.{MySqlBrowser.Quote(table.Name)}\n  {string.Join(",\n  ", actions)}",
            actions.Count, warnings, converted);

        string Actual(string own) => own.Length > 0 ? own : edit.From.Collation;
    }

    /// <summary>Заявката за нова таблица. Грешно въведеното се посочва с FormatException.</summary>
    public static StructurePlan Create(SqlTable table, StructureEdit edit)
    {
        if (table.Name.Length == 0)
            throw new FormatException(Tr("Въведи име на таблицата."));
        var columns = edit.Columns.Select(column => column.Draft!).ToArray();
        if (columns.Length == 0)
            throw new FormatException(Tr("Таблицата трябва да има поне една колона."));
        var names = columns.ToLookup(column => column.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var lines = columns.Select(column => Definition(column, null)).ToList();
        if (names.FirstOrDefault(group => group.Count() > 1) is { } twice)
            throw new FormatException(Tr($"Има две колони с име {twice.Key}."));
        var indexes = edit.Indexes.Select(index => index.Draft!).ToArray();
        foreach (var index in indexes)
        {
            Check(index, names);
            lines.Add(IndexSql(index));
        }
        if (columns.FirstOrDefault(column => column.DefaultKind == DefaultKind.AutoIncrement) is { } counter && !indexes.Any(index =>
            index.Parts.Any(part => part.Column.Equals(counter.Name.Trim(), StringComparison.OrdinalIgnoreCase))))
            throw new FormatException(Tr($"{counter.Name.Trim()} е AUTO_INCREMENT и трябва да е в първичния ключ или в индекс."));
        lines.AddRange(edit.NewForeignKeys.Select(key => ForeignSql(key, edit.Engine, names)));

        var options = $"ENGINE = {edit.Engine} {CharsetSql(edit.Collation.Trim())}";
        if (edit.Comment.Length > 0)
            options += $" COMMENT = {Literal(edit.Comment)}";
        if (edit.NextNumber.Trim() is { Length: > 0 } number)
        {
            if (!ulong.TryParse(number, System.Globalization.NumberStyles.None, null, out var next) || next == 0)
                throw new FormatException(Tr("Следващият номер трябва да е цяло положително число."));
            options += $" AUTO_INCREMENT = {next}";
        }
        return new StructurePlan($"CREATE TABLE {MySqlBrowser.Quote(table.Schema)}.{MySqlBrowser.Quote(table.Name)} (\n  " +
            $"{string.Join(",\n  ", lines)}\n) {options}", 1, edit.NewForeignKeys.Where(key => key.OnDelete == "CASCADE").Select(Cascade).ToArray(), []);
    }

    private static string IndexSql(IndexDraft index) => index.Kind switch
    {
        IndexKind.Primary => "PRIMARY KEY", IndexKind.Unique => "UNIQUE INDEX", IndexKind.FullText => "FULLTEXT INDEX",
        IndexKind.Spatial => "SPATIAL INDEX", _ => "INDEX"
    } + (index.Kind == IndexKind.Primary || index.Name.Trim().Length == 0 ? "" : " " + MySqlBrowser.Quote(index.Name.Trim())) +
        $" ({PartsSql(index.Parts)})";

    private static string ForeignSql(ForeignKeyDraft key, string engine, ILookup<string, ColumnDraft> names)
    {
        if (engine != "InnoDB")
            throw new FormatException(Tr("Външните ключове работят само при InnoDB."));
        Check(key.Columns, Tr("външния ключ"), names);
        if (key.Table.Trim().Length == 0 || key.References.Count != key.Columns.Count)
            throw new FormatException(Tr("Избери таблица за външния ключ и същия брой колони в нея."));
        var target = key.Table.Trim().Split('.', 2).Select(MySqlBrowser.Quote);
        return (key.Name.Trim().Length == 0 ? "" : $"CONSTRAINT {MySqlBrowser.Quote(key.Name.Trim())} ") +
            $"FOREIGN KEY ({PartsSql(key.Columns)}) REFERENCES {string.Join('.', target)} ({PartsSql(key.References)}) " +
            $"ON DELETE {key.OnDelete} ON UPDATE {key.OnUpdate}";
    }

    private static string Cascade(ForeignKeyDraft key) =>
        Tr($"След това изтриване на ред в {key.Table.Trim()} ще трие и свързаните редове тук.");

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

    // Преименувана или махната колона не е промяна на индекса: сървърът я отразява сам.
    public static bool IsSame(IndexEdit index, IReadOnlyList<ColumnEdit> columns)
    {
        if (index.Original is not { } original)
            return false;
        if (original.Locked)
            return true;
        var current = columns.Where(column => column.Original is not null)
            .ToDictionary(column => column.Original!.Values.Name, column => column.Draft?.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var parts = original.Values.Parts.Where(part => current.GetValueOrDefault(part.Column) is not null)
            .Select(part => part with { Column = current[part.Column]! });
        return index.Draft!.Name.Trim() == original.Values.Name && index.Draft.Kind == original.Values.Kind && index.Draft.Parts.SequenceEqual(parts);
    }

    /// <summary>Връща откъс, ако текстът прилича на кирилица, прочетена с грешна кодировка, например „Ñîôèÿ“ или „РЎРѕС„РёСЏ“.</summary>
    public static string? WrongCharset(string text) => Garbled().Match(text) is { Success: true } match
        ? text.Substring(match.Index, Math.Min(24, text.Length - match.Index)) : null;

    public static string Charset(string collation) => collation.Split('_')[0];

    private static string CharsetSql(string collation) => Plain().IsMatch(collation)
        ? $"CHARACTER SET {Charset(collation)} COLLATE {collation}"
        : throw new FormatException(Tr("Избери кодировка от списъка, например utf8mb4_unicode_ci."));

    public static StructurePlan DatabaseCollation(string schema, string collation) => new(
        $"ALTER DATABASE {MySqlBrowser.Quote(schema)} {CharsetSql(collation.Trim())}", 1, [], []);

    public static StructurePlan NewDatabase(string schema, string collation) => new(
        $"CREATE DATABASE {MySqlBrowser.Quote(schema)} {CharsetSql(collation.Trim())}", 1, [], []);

    private static string Definition(ColumnDraft draft, ExistingColumn? original)
    {
        var name = draft.Name.Trim();
        if (name.Length == 0)
            throw new FormatException(Tr("Въведи име на всяка колона."));
        var type = Fragment(draft.Type, Tr($"Въведи валиден тип за {name}, например varchar(80)."));
        var parts = original is null ? new Parts() : Parts.Read(Split(original.Definition, null));
        var old = original?.Values;
        var typeChanged = old is not null && old.Type != draft.Type;

        List<string> words = [MySqlBrowser.Quote(name), type];
        if (IsText(type) && draft.Collation != (old?.Collation ?? ""))
        {
            if (draft.Collation.Trim().Length > 0)
                words.Add(CharsetSql(draft.Collation.Trim()));
        }
        else if (parts.Charset.Length > 0 && IsText(type))
            words.Add(parts.Charset);
        if (parts.AfterType.Length > 0)
            words.Add(parts.AfterType);
        words.Add(draft.Nullable ? "NULL" : "NOT NULL");
        // Непроменената стойност се връща точно както я е дал сървърът.
        if (old is not null && old.DefaultKind == draft.DefaultKind && old.Default == draft.Default)
        {
            if (parts.Default is not null && !(parts.Default == "NULL" && !draft.Nullable))
                words.Add("DEFAULT " + parts.Default);
        }
        else if (draft.DefaultKind == DefaultKind.Null)
        {
            if (!draft.Nullable)
                throw new FormatException(Tr($"{name} не допуска NULL и не може да има NULL по подразбиране."));
            words.Add("DEFAULT NULL");
        }
        else if (draft.DefaultKind == DefaultKind.Value)
            words.Add("DEFAULT " + Literal(draft.Default));
        else if (draft.DefaultKind == DefaultKind.Expression)
            words.Add("DEFAULT " + Fragment(draft.Default, Tr($"Въведи валиден израз по подразбиране за {name}.")));
        if (parts.OnUpdate is not null && BaseType(type) is "datetime" or "timestamp")
            words.Add("ON UPDATE " + (typeChanged ? "CURRENT_TIMESTAMP" + Precision().Match(type).Value : parts.OnUpdate));
        if (draft.DefaultKind == DefaultKind.AutoIncrement)
            words.Add("AUTO_INCREMENT");
        if (draft.Comment.Length > 0)
            words.Add("COMMENT " + (old?.Comment == draft.Comment ? parts.Comment : Literal(draft.Comment)));
        if (parts.Rest.Length > 0)
            words.Add(old!.Name == name ? parts.Rest : parts.Rest.Replace(MySqlBrowser.Quote(old.Name), MySqlBrowser.Quote(name)));
        return string.Join(' ', words);
    }

    /// <summary>Най-дългата поредица колони, които могат да останат на място, за да се местят възможно най-малко.</summary>
    private static bool[] Unmoved(int[] order)
    {
        var length = new int[order.Length];
        var previous = new int[order.Length];
        var best = -1;
        for (var i = 0; i < order.Length; i++)
        {
            previous[i] = -1;
            if (order[i] < 0)
                continue;
            length[i] = 1;
            for (var j = 0; j < i; j++)
                if (order[j] >= 0 && order[j] < order[i] && length[j] + 1 > length[i])
                    (length[i], previous[i]) = (length[j] + 1, j);
            if (best < 0 || length[i] > length[best])
                best = i;
        }
        var result = new bool[order.Length];
        for (; best >= 0; best = previous[best])
            result[best] = true;
        return result;
    }

    private static int IndexOf(this IReadOnlyList<ExistingColumn> columns, ExistingColumn column)
    {
        for (var i = 0; i < columns.Count; i++)
            if (ReferenceEquals(columns[i], column))
                return i;
        return -1;
    }

    // Въведеният тип или израз не трябва да може да добави друго действие към заявката.
    private static string Fragment(string text, string problem)
    {
        text = text.Trim();
        var bare = Quoted().Replace(text, "x");
        var depth = 0;
        var valid = text.Length > 0 && !bare.Contains("--") && !bare.Contains("/*") && bare.IndexOfAny(['\'', '"', '`', ';', '#', '\\']) < 0;
        foreach (var c in bare)
        {
            depth += c == '(' ? 1 : c == ')' ? -1 : 0;
            valid &= depth >= 0 && !(c == ',' && depth == 0);
        }
        return valid && depth == 0 ? text : throw new FormatException(problem);
    }

    private static string BaseType(string type) => new(type.TakeWhile(char.IsLetter).Select(char.ToLowerInvariant).ToArray());

    public static bool IsText(string type) => BaseType(type) is "char" or "varchar" or "tinytext" or "text" or "mediumtext" or
        "longtext" or "enum" or "set";

    // varchar(40) → varchar(80) не може да загуби данни.
    private static bool IsLonger(string from, string to) => BaseType(from) == BaseType(to) && BaseType(to) is "varchar" or "char" &&
        int.TryParse(Precision().Match(from).Value.Trim('(', ')'), out var old) &&
        int.TryParse(Precision().Match(to).Value.Trim('(', ')'), out var next) && next >= old;

    private static string Name(string quoted) => quoted[1..^1].Replace("``", "`");

    private static string Literal(string text) => "'" + text.Replace("\\", "\\\\").Replace("'", "''") + "'";

    private static string Unquote(string literal)
    {
        var text = new StringBuilder();
        for (var i = 1; i < literal.Length - 1; i++)
        {
            if (literal[i] == '\'')
                i++;
            else if (literal[i] == '\\')
            {
                text.Append(literal[++i] switch { '0' => '\0', 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'Z' => '\x1A', var c => c });
                continue;
            }
            text.Append(literal[i]);
        }
        return text.ToString();
    }

    /// <summary>Дели текста извън кавички, скоби и коментари. Без разделител дели по интервали.</summary>
    private static List<string> Split(string text, char? separator)
    {
        List<string> parts = [];
        var start = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (separator is { } mark ? text[i] == mark : char.IsWhiteSpace(text[i]))
            {
                Add(i);
                start = ++i;
            }
            else
                i = Skip(text, i);
        }
        Add(text.Length);
        return parts;

        void Add(int end)
        {
            if (text[start..end].Trim() is { Length: > 0 } part)
                parts.Add(part);
        }
    }

    /// <summary>Позицията след знака, низа, коментара или цялата скоба, които започват на това място.</summary>
    private static int Skip(string text, int at)
    {
        if (at < 0 || at >= text.Length)
            throw Unreadable();
        var open = text[at];
        if (open is '\'' or '"' or '`')
        {
            for (var i = at + 1; i < text.Length; i++)
            {
                if (text[i] == '\\' && open != '`')
                    i++;
                else if (text[i] == open)
                {
                    if (i + 1 < text.Length && text[i + 1] == open)
                        i++;
                    else
                        return i + 1;
                }
            }
            throw Unreadable();
        }
        if (open == '/' && at + 1 < text.Length && text[at + 1] == '*')
            return text.IndexOf("*/", at + 2, StringComparison.Ordinal) is var end and >= 0 ? end + 2 : throw Unreadable();
        if (open != '(')
            return at + 1;
        for (var i = at + 1; i < text.Length;)
        {
            if (text[i] == ')')
                return i + 1;
            i = Skip(text, i);
        }
        throw Unreadable();
    }

    private static InvalidOperationException Unreadable() => new(Tr("Структурата на таблицата не може да се разчете."));

    [GeneratedRegex(@"'(?:[^'\\]|\\.|'')*'|`(?:[^`]|``)*`|""(?:[^""\\]|\\.|"""")*""", RegexOptions.Singleline)]
    private static partial Regex Quoted();
    [GeneratedRegex(@"^-?\d+(\.\d+)?$")]
    private static partial Regex Number();
    [GeneratedRegex(@"^(`(?:[^`]|``)+`|[^\s`(),]+)\s*(\(\d+\))?(?:\s+(ASC|DESC))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Part();
    // cp1251 като latin1, UTF-8 като latin1 и UTF-8 като cp1251.
    [GeneratedRegex(@"[\u00C0-\u00FF]{4,}|(?:[\u00D0\u00D1][\u0080-\u00BF\u0152-\u02DC\u2013-\u2122]){2,}|(?:[РС][\u0080-\uFFFF]){4,}")]
    private static partial Regex Garbled();
    [GeneratedRegex(@"^[\w$]+$")]
    private static partial Regex Plain();
    [GeneratedRegex(@"\(\d+\)")]
    private static partial Regex Precision();
}
