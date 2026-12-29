namespace HandyDb;

/// <summary>Име от заявка: без кавичките, но с това дали е било в тях.</summary>
internal sealed record SqlName(string Text, bool Quoted)
{
    /// <summary>Намира името сред наличните по правилата на базата. Null, ако го няма или не е еднозначно.</summary>
    public string? Find(IEnumerable<string> names, SqlDialect dialect)
    {
        var all = names.ToArray();
        // PostgreSQL и Firebird сменят регистъра само на имената без кавички, а останалите не различават главни и малки букви.
        if (dialect.IsPostgres || dialect.IsFirebird)
        {
            var exact = Quoted ? Text : string.Concat(Text.Select(sign => dialect.IsPostgres ? char.IsAsciiLetterUpper(sign) ? char.ToLowerInvariant(sign) : sign : char.ToUpperInvariant(sign)));
            return all.FirstOrDefault(name => name == exact);
        }
        if (all.Contains(Text))
            return Text;
        var similar = all.Where(name => name.Equals(Text, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return similar.Length == 1 ? similar[0] : null;
    }
}

/// <summary>Една част от списъка след SELECT: колона, всички колони (Star) или изчислена стойност, която няма име на колона.</summary>
internal sealed record QueryColumn(SqlName? Name, bool Star = false);

/// <summary>Откъде идват редовете на SELECT, когато е само от една таблица и всеки неин ред излиза най-много веднъж.</summary>
internal sealed record QuerySource(SqlName? Schema, SqlName Table, IReadOnlyList<QueryColumn> Columns)
{
    // Думите, с които може да продължи заявката след таблицата.
    private static readonly HashSet<string> Continues = Set("WHERE ORDER LIMIT OFFSET FETCH ROWS PLAN OPTION");
    // Тези събират, повтарят или сменят редовете. FOR в SQL Server и MariaDB може да чете и стари версии на реда.
    private static readonly HashSet<string> Refused = Set("SELECT GROUP HAVING UNION INTERSECT EXCEPT MINUS JOIN APPLY PIVOT UNPIVOT INTO FOR RETURNING PROCEDURE LOCK");
    // Без скоби и кавички това са функции или стойности, дори таблицата да има колона с такова име.
    private static readonly HashSet<string> Values = Set("USER CURRENT_USER SESSION_USER SYSTEM_USER CURRENT_ROLE CURRENT_CATALOG CURRENT_SCHEMA CURRENT_DATE CURRENT_TIME " +
        "CURRENT_TIMESTAMP CURRENT_CONNECTION CURRENT_TRANSACTION LOCALTIME LOCALTIMESTAMP UTC_DATE UTC_TIME UTC_TIMESTAMP SYSDATE ROWNUM ROW_COUNT TRUE FALSE NULL DEFAULT");

    private static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Null, когато заявката не е такава.</summary>
    public static QuerySource? Read(string sql, SqlDialect dialect)
    {
        var tokens = SqlText.Tokenize(sql, out var complete, dialect).Where(token => token.Kind != SqlTokenKind.Comment).ToList();
        while (tokens.Count > 0 && Is(tokens.Count - 1, ";"))
            tokens.RemoveAt(tokens.Count - 1);
        var at = 1;
        if (!complete || !Is(0, "SELECT") || Is(1, "DISTINCT") || Is(1, "DISTINCTROW"))
            return null;
        if (Is(at, "ALL"))
            at++;
        if (dialect.IsSqlServer && Is(at, "TOP"))
        {
            at = Skip(at + 1);
            if (Is(at, "PERCENT"))
                at++;
            if (Is(at, "WITH") && Is(at + 1, "TIES"))
                at += 2;
        }
        while (dialect.IsFirebird && (Is(at, "FIRST") || Is(at, "SKIP")) && (Is(at + 1, "(") || at + 1 < tokens.Count && tokens[at + 1].Kind == SqlTokenKind.Number))
            at = Skip(at + 1);

        // Частите до FROM, разделени със запетаи извън скоби.
        List<(int From, int To)> parts = [];
        var (start, depth) = (at, 0);
        for (; at < tokens.Count; at++)
        {
            if (Opens(at))
                depth++;
            else if (Closes(at))
                depth--;
            else if (depth == 0 && Is(at, ","))
            {
                parts.Add((start, at));
                start = at + 1;
            }
            // В „a IS DISTINCT FROM b“ това не е началото на таблиците.
            else if (depth == 0 && Is(at, "FROM") && !Is(at - 1, "DISTINCT"))
                break;
            else if (depth == 0 && Is(at, "INTO"))
                return null;
        }
        if (at >= tokens.Count || depth != 0)
            return null;
        parts.Add((start, at));
        at++;
        if (dialect.IsPostgres && Is(at, "ONLY"))
            at++;

        List<SqlName> path = [];
        at = Path(at, path);
        if (path.Count is 0 or > 2)
            return null;
        var table = path[^1];
        var alias = table;
        if (Is(at, "AS"))
        {
            if (Name(at + 1) is not { } named)
                return null;
            (alias, at) = (named, at + 2);
        }
        else if (at < tokens.Count && !Continues.Contains(Text(at)) && !Refused.Contains(Text(at)) && Name(at) is { } named)
            (alias, at) = (named, at + 1);
        // Подсказка като WITH (NOLOCK) не сменя редовете.
        if (dialect.IsSqlServer && Is(at, "WITH") && Is(at + 1, "("))
            at = Skip(at + 1);
        if (at < tokens.Count && !Continues.Contains(Text(at)))
            return null;
        for (; at < tokens.Count; at++)
        {
            if (Opens(at))
                depth++;
            else if (Closes(at))
                depth--;
            else if (depth == 0 && (Is(at, ";") || tokens[at].Kind is SqlTokenKind.Keyword or SqlTokenKind.Word && !Is(at - 1, ".") && Refused.Contains(Text(at))))
                return null;
        }
        return depth == 0 ? new(path.Count == 2 ? path[0] : null, table, [.. parts.Select(Column)]) : null;

        string Text(int index) => index >= 0 && index < tokens.Count ? sql.Substring(tokens[index].Start, tokens[index].Length) : "";
        bool Is(int index, string text) => Text(index).Equals(text, StringComparison.OrdinalIgnoreCase);
        bool Opens(int index) => tokens[index].Kind == SqlTokenKind.Symbol && Text(index) is "(" or "[" or "{";
        bool Closes(int index) => tokens[index].Kind == SqlTokenKind.Symbol && Text(index) is ")" or "]" or "}";

        // Числото, променливата или скобите на това място.
        int Skip(int index)
        {
            if (!Is(index, "("))
                return index + 1;
            var open = 0;
            for (; index < tokens.Count; index++)
            {
                open += Opens(index) ? 1 : Closes(index) ? -1 : 0;
                if (open == 0)
                    return index + 1;
            }
            return index;
        }

        SqlName? Name(int index)
        {
            if (index >= tokens.Count)
                return null;
            var text = Text(index);
            if (tokens[index].Kind == SqlTokenKind.Word)
                return text[0] is '@' or ':' or '$' or '#' or '?' ? null : new(text, false);
            if (tokens[index].Kind != SqlTokenKind.Name || text.Length < 3 || text[0] is not ('"' or '`' or '['))
                return null;
            var close = text[0] == '[' ? ']' : text[0];
            return new(text[1..^1].Replace($"{close}{close}", $"{close}"), true);
        }

        // Имена, разделени с точки. Връща мястото след тях.
        int Path(int index, List<SqlName> names)
        {
            while (Name(index) is { } name)
            {
                names.Add(name);
                if (!Is(index + 1, "."))
                    return index + 1;
                index += 2;
            }
            return index;
        }

        QueryColumn Column((int From, int To) part)
        {
            var computed = new QueryColumn(null);
            List<SqlName> names = [];
            var end = Path(part.From, names);
            var star = end < part.To && Is(end, "*") && (names.Count == 0 || Is(end - 1, "."));
            var owner = star ? names.LastOrDefault() : names.Count > 1 ? names[^2] : null;
            // Точката може да сочи и към част от стойност, а не към колона на таблицата.
            if (owner is not null && !owner.Text.Equals(alias.Text, StringComparison.OrdinalIgnoreCase))
                return computed;
            if (star)
                return end + 1 == part.To ? new(null, Star: true) : computed;
            if (names.Count == 0 || Is(end - 1, ".") || names.Count == 1 && !names[0].Quoted && Values.Contains(names[0].Text))
                return computed;
            // „id ISNULL“ е проверка, а не друго име.
            var renamed = end + 2 == part.To && Is(end, "AS") ||
                end + 1 == part.To && Name(end) is { } other && (other.Quoted || !Is(end, "ISNULL") && !Is(end, "NOTNULL"));
            return end == part.To || renamed ? new(names[^1]) : computed;
        }
    }
}
