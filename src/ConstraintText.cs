namespace HandyDb;

/// <summary>Наличен външен ключ, разделен по колоните на прозореца. Rest са допълненията, например DEFERRABLE.</summary>
internal sealed record ForeignKeyText(string Columns, string Table, string References, string OnDelete, string OnUpdate, string Rest);

/// <summary>Разделя текста на ограниченията, както го дават различните сървъри. Служи само за показване.</summary>
internal static class ConstraintText
{
    /// <summary>Името на ограничението и правилото след него. Без CONSTRAINT отпред името е празно.</summary>
    public static (string Name, string Rule) Name(string definition)
    {
        var parts = Parts(definition);
        return parts is [var first, var name, var rule, ..] && Is(definition, first, "CONSTRAINT")
            ? (Unquote(definition[name]), definition[rule.Start..].Trim()) : ("", definition.Trim());
    }

    /// <summary>Връща null, ако текстът не е във вида … REFERENCES таблица (…) и трябва да се покаже цял.</summary>
    public static ForeignKeyText? Foreign(string definition)
    {
        // Бележката за изключен ключ в SQL Server се дописва от програмата накрая.
        var disabled = definition.EndsWith(SqlServerStructure.Disabled, StringComparison.Ordinal);
        if (disabled)
            definition = definition[..^SqlServerStructure.Disabled.Length];
        var parts = Parts(definition);
        bool At(int index, string word) => index < parts.Count && Is(definition, parts[index], word);
        string Text(int index) => definition[parts[index]];
        bool IsList(int index) => index < parts.Count && definition[parts[index].Start] == '(';

        var to = parts.FindIndex(part => Is(definition, part, "REFERENCES"));
        if (to < 0 || to + 1 >= parts.Count)
            return null;
        // В SQLite ключът може да е до самата колона: колона REFERENCES таблица(…).
        var list = parts.FindIndex(0, to, part => Is(definition, part, "KEY")) + 1;
        string columns;
        if (list > 0)
        {
            if (!IsList(list))
                list++;
            if (list >= to || !IsList(list))
                return null;
            columns = Names(Text(list));
        }
        else
        {
            var end = parts.FindIndex(0, to, part => Is(definition, part, "CONSTRAINT"));
            columns = definition[..parts[end >= 0 ? end : to].Start.Value].Trim();
        }

        var table = Unquote(Text(to + 1));
        var at = to + 2;
        var references = IsList(at) ? Names(Text(at++)) : "";
        var (delete, update) = ("NO ACTION", "NO ACTION");
        List<string> rest = [];
        while (at < parts.Count)
        {
            if (!At(at, "ON") || !At(at + 1, "DELETE") && !At(at + 1, "UPDATE") || at + 2 >= parts.Count)
            {
                rest.Add(Text(at++));
                continue;
            }
            var deleting = At(at + 1, "DELETE");
            at += 2;
            var action = Text(at++).ToUpperInvariant();
            if (action is "SET" or "NO" && at < parts.Count)
                action += " " + Text(at++).ToUpperInvariant();
            // PostgreSQL може да изброи кои колони да станат NULL.
            if (IsList(at))
                action += " " + Text(at++);
            if (deleting)
                delete = action;
            else
                update = action;
        }
        if (disabled)
            rest.Add(SqlServerStructure.Disabled.Trim());
        return new(columns, table, references, delete, update, string.Join(' ', rest));
    }

    private static bool Is(string text, Range part, string word) => text.AsSpan(part).Equals(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>Думите и цитираните имена, заедно с точките между тях, а всичко в скоби е една част.</summary>
    private static List<Range> Parts(string text)
    {
        List<Range> parts = [];
        var at = 0;
        while (at < text.Length)
        {
            if (char.IsWhiteSpace(text[at]))
            {
                at++;
                continue;
            }
            var start = at;
            if (text[at] == '(')
                at = Close(text, at);
            else
                while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] != '(')
                    at = Next(text, at);
            parts.Add(start..at);
        }
        return parts;
    }

    private static int Close(string text, int at)
    {
        var depth = 0;
        while (at < text.Length)
        {
            depth += text[at] switch { '(' => 1, ')' => -1, _ => 0 };
            at = Next(text, at);
            if (depth == 0)
                break;
        }
        return at;
    }

    /// <summary>Следващият знак, като цитираното се прескача цяло. Удвоената кавичка просто започва ново цитиране.</summary>
    private static int Next(string text, int at)
    {
        var end = text[at] switch { '"' => '"', '`' => '`', '\'' => '\'', '[' => ']', _ => '\0' };
        return end == '\0' ? at + 1 : text.IndexOf(end, at + 1) is >= 0 and var close ? close + 1 : text.Length;
    }

    private static string Names(string list)
    {
        List<string> names = [];
        var inside = list[1..^1];
        for (int start = 0, at = 0; start <= inside.Length; at = start)
        {
            while (at < inside.Length && inside[at] != ',')
                at = inside[at] == '(' ? Close(inside, at) : Next(inside, at);
            names.Add(Unquote(inside[start..at].Trim()));
            start = at + 1;
        }
        return string.Join(", ", names);
    }

    /// <summary>Маха кавичките около всяка част на името: "public"."orders" става public.orders.</summary>
    private static string Unquote(string name)
    {
        var text = new System.Text.StringBuilder();
        for (var at = 0; at < name.Length;)
        {
            var end = name[at] switch { '"' => '"', '`' => '`', '[' => ']', _ => '\0' };
            if (end == '\0')
            {
                text.Append(name[at++]);
                continue;
            }
            for (at++; at < name.Length; at++)
            {
                if (name[at] == end)
                {
                    at++;
                    if (at >= name.Length || name[at] != end)
                        break;
                }
                text.Append(name[at]);
            }
        }
        return text.ToString();
    }
}
