using System.Text;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace HandyDb;

internal enum SqlTokenKind { Keyword, Word, Quoted, Name, Number, Comment, Symbol }

internal readonly record struct SqlToken(SqlTokenKind Kind, int Start, int Length)
{
    public int End => Start + Length;
}

/// <summary>Разделяне на SQL текст на части, за оцветяване и подреждане.</summary>
internal static class SqlText
{
    private static readonly HashSet<string> SelectModifiers = new(["DISTINCT", "ALL", "STRAIGHT_JOIN"], StringComparer.OrdinalIgnoreCase);
    private static readonly string[] Operators = ["<=>", "->>", "->", "<=", ">=", "<>", "!=", "||", "&&", "<<", ">>", ":="];

    /// <summary>Незатворен низ или коментар обхваща остатъка от текста и прави <paramref name="complete"/> лъжа.</summary>
    public static List<SqlToken> Tokenize(string sql, out bool complete, SqlDialect? dialect = null)
    {
        dialect ??= SqlDialect.MySql;
        complete = true;
        List<SqlToken> tokens = [];
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            var start = i;
            var afterDot = tokens.Count > 0 && tokens[^1].Length == 1 && sql[tokens[^1].Start] == '.';
            SqlTokenKind kind;
            if (dialect.IsPostgres && PostgresToken(sql, i, out kind, out var length, out var ended))
            {
                i += length;
                complete &= ended;
            }
            else if (dialect.IsSqlite && SqliteToken(sql, i, out kind, out length, out ended))
            {
                i += length;
                complete &= ended;
            }
            else if (dialect.IsSqlServer && SqlServerToken(sql, i, afterDot, dialect, out kind, out length, out ended))
            {
                i += length;
                complete &= ended;
            }
            else if (dialect.IsFirebird && FirebirdToken(sql, i, out kind, out length, out ended))
            {
                i += length;
                complete &= ended;
            }
            else if (c is '\'' or '"' or '`')
            {
                // Заявките се изпълняват с NO_BACKSLASH_ESCAPES: кавичка се повтаря, а „\“ е обикновен знак.
                kind = c == '`' ? SqlTokenKind.Name : SqlTokenKind.Quoted;
                var closed = false;
                for (i++; i < sql.Length && !closed; i++)
                {
                    if (sql[i] != c)
                        continue;
                    if (i + 1 < sql.Length && sql[i + 1] == c)
                        i++;
                    else
                        closed = true;
                }
                complete &= closed;
            }
            else if (c == '#' || c == '-' && At(i + 1) == '-' && (i + 2 >= sql.Length || char.IsWhiteSpace(sql[i + 2])))
            {
                kind = SqlTokenKind.Comment;
                while (i < sql.Length && sql[i] is not ('\r' or '\n'))
                    i++;
            }
            else if (c == '/' && At(i + 1) == '*')
            {
                kind = SqlTokenKind.Comment;
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                complete &= end >= 0;
                i = end < 0 ? sql.Length : end + 2;
            }
            else if (!afterDot && (char.IsAsciiDigit(c) || c == '.' && char.IsAsciiDigit(At(i + 1)) && !JoinsName(start)))
            {
                kind = SqlTokenKind.Number;
                while (char.IsAsciiDigit(At(i)))
                    i++;
                if (At(i) == '.')
                    for (i++; char.IsAsciiDigit(At(i));)
                        i++;
                if (At(i) is 'e' or 'E' && (char.IsAsciiDigit(At(i + 1)) || At(i + 1) is '+' or '-' && char.IsAsciiDigit(At(i + 2))))
                    for (i += 2; char.IsAsciiDigit(At(i));)
                        i++;
                // Име като 2024_data или шестнайсетично число като 0xFF.
                if (IsWord(At(i)))
                {
                    kind = At(start + 1) is 'x' or 'X' or 'b' or 'B' ? SqlTokenKind.Number : SqlTokenKind.Word;
                    while (IsWord(At(i)))
                        i++;
                }
            }
            else if (IsWord(c) || c == '@')
            {
                while (At(i) == '@')
                    i++;
                while (IsWord(At(i)))
                    i++;
                kind = !afterDot && c != '@' && dialect.Reserved.Contains(sql[start..i]) ? SqlTokenKind.Keyword : SqlTokenKind.Word;
            }
            else
            {
                kind = SqlTokenKind.Symbol;
                i += Operators.FirstOrDefault(item => string.CompareOrdinal(sql, start, item, 0, item.Length) == 0)?.Length ?? 1;
            }
            tokens.Add(new SqlToken(kind, start, i - start));
        }
        return tokens;

        char At(int index) => index < sql.Length ? sql[index] : '\0';
        bool JoinsName(int start) => tokens.Count > 0 && tokens[^1].End == start &&
            tokens[^1].Kind is SqlTokenKind.Word or SqlTokenKind.Name;
    }

    /// <summary>Частите, които PostgreSQL пише по друг начин: "име", E'низ', $$низ$$, вложени коментари и оператори като @> и ::.</summary>
    private static bool PostgresToken(string sql, int start, out SqlTokenKind kind, out int length, out bool complete)
    {
        const string operators = "+-*/<>=~!@#%^&|`?";
        complete = true;
        kind = SqlTokenKind.Quoted;
        length = 0;
        var c = sql[start];
        var next = At(start + 1);
        if (c is 'e' or 'E' && next == '\'')
            return Quoted(start + 1, backslash: true, out length, out complete);
        if (c is 'u' or 'U' && next == '&' && At(start + 2) is '\'' or '"')
        {
            kind = At(start + 2) == '"' ? SqlTokenKind.Name : SqlTokenKind.Quoted;
            return Quoted(start + 2, backslash: false, out length, out complete);
        }
        if (c == '"')
        {
            kind = SqlTokenKind.Name;
            return Quoted(start, backslash: false, out length, out complete);
        }
        if (c == '$')
        {
            var tag = start + 1;
            while (tag < sql.Length && IsWord(sql[tag]) && sql[tag] != '$')
                tag++;
            if (At(tag) == '$' && !char.IsAsciiDigit(next))
            {
                var end = sql.IndexOf(sql[start..(tag + 1)], tag + 1, StringComparison.Ordinal);
                complete = end >= 0;
                length = (complete ? end + tag + 1 - start : sql.Length) - start;
                return true;
            }
        }
        if (c == '/' && next == '*')
        {
            kind = SqlTokenKind.Comment;
            var depth = 0;
            var i = start;
            do
            {
                var pair = i + 1 < sql.Length ? (sql[i], sql[i + 1]) : default;
                depth += pair == ('/', '*') ? 1 : pair == ('*', '/') ? -1 : 0;
                i += pair is ('/', '*') or ('*', '/') ? 2 : 1;
            } while (depth > 0 && i < sql.Length);
            complete = depth == 0;
            length = Math.Min(i, sql.Length) - start;
            return true;
        }
        if (c == '-' && next == '-')
        {
            kind = SqlTokenKind.Comment;
            var end = sql.AsSpan(start).IndexOfAny('\r', '\n');
            length = end < 0 ? sql.Length - start : end;
            return true;
        }
        if (c == ':' && next is ':' or '=')
        {
            kind = SqlTokenKind.Symbol;
            length = 2;
            return true;
        }
        if (operators.Contains(c))
        {
            kind = SqlTokenKind.Symbol;
            length = 1;
            while (operators.Contains(At(start + length)) && !(At(start + length) == '-' && At(start + length + 1) == '-') &&
                   !(At(start + length) == '/' && At(start + length + 1) == '*'))
                length++;
            // „=-1“ е равенство и отрицателно число, а „@-“ е един оператор.
            while (length > 1 && sql[start + length - 1] is '+' or '-' && sql.AsSpan(start, length).IndexOfAny("~!@#%^&|`?") < 0)
                length--;
            return true;
        }
        return false;

        char At(int index) => index < sql.Length ? sql[index] : '\0';

        bool Quoted(int open, bool backslash, out int size, out bool closed)
        {
            closed = false;
            var i = open + 1;
            for (; i < sql.Length && !closed; i++)
            {
                if (backslash && sql[i] == '\\')
                    i++;
                else if (sql[i] == sql[open] && At(i + 1) == sql[open])
                    i++;
                else if (sql[i] == sql[open])
                    closed = true;
            }
            size = Math.Min(i, sql.Length) - start;
            return true;
        }
    }

    /// <summary>В SQLite имената са в "…", `…` или […], а -- започва коментар и без интервал след него.</summary>
    private static bool SqliteToken(string sql, int start, out SqlTokenKind kind, out int length, out bool complete)
    {
        complete = true;
        kind = SqlTokenKind.Name;
        length = 1;
        var c = sql[start];
        if (c is '"' or '`' or '[')
        {
            var close = c == '[' ? ']' : c;
            var i = start + 1;
            for (complete = false; i < sql.Length && !complete; i++)
            {
                if (sql[i] != close)
                    continue;
                if (c != '[' && i + 1 < sql.Length && sql[i + 1] == close)
                    i++;
                else
                    complete = true;
            }
            length = i - start;
            return true;
        }
        if (c == '-' && start + 1 < sql.Length && sql[start + 1] == '-')
        {
            kind = SqlTokenKind.Comment;
            var end = sql.AsSpan(start).IndexOfAny('\r', '\n');
            length = end < 0 ? sql.Length - start : end;
            return true;
        }
        kind = SqlTokenKind.Symbol;
        return c == '#';
    }

    /// <summary>Във Firebird имената са в "…", низ може да се пише и като q'{…}', а @, # и ` не значат нищо особено.</summary>
    private static bool FirebirdToken(string sql, int start, out SqlTokenKind kind, out int length, out bool complete)
    {
        complete = true;
        kind = SqlTokenKind.Quoted;
        length = 1;
        var c = sql[start];
        if (c is 'q' or 'Q' && start + 2 < sql.Length && sql[start + 1] == '\'')
        {
            var close = sql[start + 2] switch { '(' => ')', '[' => ']', '{' => '}', '<' => '>', var same => same };
            var end = sql.IndexOf(close + "'", start + 3, StringComparison.Ordinal);
            complete = end >= 0;
            length = (complete ? end + 2 : sql.Length) - start;
            return true;
        }
        if (c == '"' || c == '-' && start + 1 < sql.Length && sql[start + 1] == '-')
            return SqliteToken(sql, start, out kind, out length, out complete);
        kind = SqlTokenKind.Symbol;
        return c is '#' or '`' or '@';
    }

    /// <summary>В SQL Server имената са в […] или "…", #име е временна таблица, коментарите се влагат, а числото свършва и без интервал.</summary>
    private static bool SqlServerToken(string sql, int start, bool afterDot, SqlDialect dialect, out SqlTokenKind kind, out int length, out bool complete)
    {
        complete = true;
        kind = SqlTokenKind.Name;
        length = 1;
        var c = sql[start];
        if (c is '"' or '[')
        {
            var close = c == '[' ? ']' : c;
            var i = start + 1;
            for (complete = false; i < sql.Length && !complete; i++)
            {
                if (sql[i] != close)
                    continue;
                if (At(i + 1) == close)
                    i++;
                else
                    complete = true;
            }
            length = i - start;
            return true;
        }
        if (c == '-' && At(start + 1) == '-' || c == '/' && At(start + 1) == '*')
            return PostgresToken(sql, start, out kind, out length, out complete);
        if (char.IsLetter(c) || c is '_' or '#' or '@')
        {
            while (char.IsLetterOrDigit(At(start + length)) || At(start + length) is '_' or '#' or '@' or '$')
                length++;
            kind = !afterDot && dialect.Reserved.Contains(sql.Substring(start, length)) ? SqlTokenKind.Keyword : SqlTokenKind.Word;
            return true;
        }
        if (char.IsAsciiDigit(c) || c == '.' && char.IsAsciiDigit(At(start + 1)) && !(start > 0 && (sql[start - 1] is ']' or '"' || IsWord(sql[start - 1]))))
        {
            kind = SqlTokenKind.Number;
            if (c == '0' && At(start + 1) is 'x' or 'X')
            {
                for (length = 2; char.IsAsciiHexDigit(At(start + length));)
                    length++;
                return true;
            }
            while (char.IsAsciiDigit(At(start + length)))
                length++;
            if (c != '.' && At(start + length) == '.')
                for (length++; char.IsAsciiDigit(At(start + length));)
                    length++;
            if (At(start + length) is 'e' or 'E')
            {
                length++;
                if (At(start + length) is '+' or '-')
                    length++;
                while (char.IsAsciiDigit(At(start + length)))
                    length++;
            }
            return true;
        }
        if (c == '\'')
            return false;
        kind = SqlTokenKind.Symbol;
        if (sql.AsSpan(start) is ['<' or '>' or '!' or '+' or '-' or '*' or '/' or '%' or '&' or '|' or '^', '=', ..] or ['<', '>', ..] or
            ['!', '<' or '>', ..] or [':', ':', ..] or ['|', '|', ..])
            length = 2;
        return true;

        char At(int index) => index < sql.Length ? sql[index] : '\0';
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' || c >= '\u0080';

    /// <summary>
    /// Подрежда заявките на редове. Сменя само интервалите и регистъра на запазените думи.
    /// Връща null, ако текстът има незатворен низ или скоба, или ако резултатът би имал друг смисъл.
    /// </summary>
    public static string? Format(string sql, SqlDialect? dialect = null)
    {
        dialect ??= SqlDialect.MySql;
        var tokens = Tokenize(sql, out var complete, dialect);
        if (!complete)
            return null;

        var output = new StringBuilder();
        var frames = new Stack<Frame>();
        frames.Push(new Frame(0, Inline: false));
        var statement = "";
        var newLine = false;
        var pendingIndent = 0;
        var lineIndent = 0;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var text = Text(i);
            var frame = frames.Peek();
            var clause = !frame.Inline && frame.Cases == 0 && token.Kind is SqlTokenKind.Keyword or SqlTokenKind.Word &&
                (i == 0 || Text(i - 1) != ".");
            var upper = clause || token.Kind == SqlTokenKind.Keyword ? text.ToUpperInvariant() : "";
            var previous = i > 0 ? Text(i - 1).ToUpperInvariant() : "";
            if (statement.Length == 0 && upper.Length > 0)
                statement = upper;

            if (text == ")")
            {
                if (frames.Count == 1)
                    return null;
                frames.Pop();
                if (!frame.Inline)
                    Break(frame.Indent - 1);
            }
            else if (clause && StartsClause(i, upper, previous))
            {
                if (output.Length > 0)
                    Break(frame.Indent);
                frame.Clause = upper;
            }
            else if (upper is "AND" or "OR" && !frame.Inline && frame.Cases == 0)
            {
                if (upper == "AND" && frame.Between)
                    frame.Between = false;
                else
                    Break(frame.Indent + 1);
            }

            if (token.Kind == SqlTokenKind.Keyword && upper == "BETWEEN")
                frame.Between = true;
            if (token.Kind == SqlTokenKind.Keyword && upper == "CASE")
                frame.Cases++;
            var endsCase = frame.Cases > 0 && token.Kind == SqlTokenKind.Word && text.Equals("END", StringComparison.OrdinalIgnoreCase);
            if (endsCase)
                frame.Cases--;

            if (newLine)
            {
                lineIndent = pendingIndent;
                output.Append('\n').Append(' ', lineIndent * 4);
            }
            else if (output.Length > 0 && NeedsSpace(i))
                output.Append(' ');
            newLine = false;
            var offset = frame.Clause == "LIMIT" && upper == "OFFSET";
            output.Append(token.Kind == SqlTokenKind.Keyword || endsCase || offset ? text.ToUpperInvariant() : text);

            if (token.Kind == SqlTokenKind.Comment && !text.StartsWith("/*", StringComparison.Ordinal))
            {
                Break(frame.Indent + (frame.Clause.Length > 0 ? 1 : 0));
            }
            else if (text == "(")
            {
                var subquery = i + 1 < tokens.Count && Text(i + 1).ToUpperInvariant() is "SELECT" or "WITH";
                frames.Push(new Frame(subquery ? lineIndent + 1 : frame.Indent, Inline: !subquery));
                if (subquery)
                    Break(lineIndent + 1);
            }
            else if (text == "," && !frame.Inline && (frame.Clause == "SELECT" && frame.List || frame.Clause is "SET" or "WITH"))
            {
                Break(frame.Indent + (frame.Clause == "WITH" ? 0 : 1));
            }
            else if (text == ";")
            {
                if (frames.Count > 1)
                    return null;
                frames.Clear();
                frames.Push(new Frame(0, Inline: false));
                statement = "";
                if (i + 1 < tokens.Count)
                {
                    output.Append('\n');
                    Break(0);
                }
            }
            else if (!frame.Inline && frame.Clause == "SELECT" && !frame.List && !frame.ListChecked &&
                     (upper == "SELECT" || SelectModifiers.Contains(text)) &&
                     !(i + 1 < tokens.Count && SelectModifiers.Contains(Text(i + 1))))
            {
                frame.ListChecked = true;
                frame.List = HasSeveralColumns(i + 1);
                if (frame.List)
                    Break(frame.Indent + 1);
            }
        }

        if (frames.Count != 1)
            return null;
        var result = output.ToString();
        return SameMeaning(result) ? result : null;

        string Text(int index) => sql.Substring(tokens[index].Start, tokens[index].Length);

        void Break(int indent)
        {
            newLine = true;
            pendingIndent = indent;
        }

        bool StartsClause(int index, string word, string before)
        {
            var next = index + 1 < tokens.Count ? Text(index + 1).ToUpperInvariant() : "";
            var starts = word switch
            {
                "SELECT" or "WHERE" or "HAVING" or "LIMIT" or "UNION" or "WITH" => true,
                "INTERSECT" or "EXCEPT" => next is "SELECT" or "ALL" or "DISTINCT" or "(",
                "FROM" => before != "DELETE" && !(dialect.HasFullJoin && before == "DISTINCT"),
                "GROUP" or "ORDER" => next == "BY",
                "SET" => statement == "UPDATE",
                "JOIN" => before is not ("LEFT" or "RIGHT" or "OUTER" or "INNER" or "CROSS" or "NATURAL") && !(dialect.HasFullJoin && before == "FULL"),
                "FULL" => dialect.HasFullJoin && next is "JOIN" or "OUTER" && before != "NATURAL",
                "LEFT" or "RIGHT" => next is "JOIN" or "OUTER" && before != "NATURAL",
                "INNER" or "CROSS" => next == "JOIN" && before != "NATURAL" || dialect.IsSqlServer && next == "APPLY",
                "OUTER" => dialect.IsSqlServer && next == "APPLY",
                "NATURAL" => true,
                "STRAIGHT_JOIN" => frames.Peek().Clause != "SELECT",
                _ => false
            };
            if (starts && word == "SELECT")
                frames.Peek().List = frames.Peek().ListChecked = false;
            if (starts)
                frames.Peek().Between = false;
            return starts;
        }

        bool HasSeveralColumns(int index)
        {
            var depth = 0;
            for (; index < tokens.Count; index++)
            {
                var text = Text(index);
                if (text == "(")
                    depth++;
                else if (text == ")" && --depth < 0 || text == ";")
                    return false;
                else if (depth == 0 && text == ",")
                    return true;
                else if (depth == 0 && tokens[index].Kind == SqlTokenKind.Keyword && text.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return false;
        }

        bool NeedsSpace(int index)
        {
            var left = Text(index - 1);
            var right = Text(index);
            var touching = tokens[index - 1].End == tokens[index].Start;
            if (left is "(" or "." || right is ")" or "," or ";" or ".")
                return false;
            // Преобразуване a::int и елемент от масив a[1] остават слепени.
            if (dialect.IsSqlServer && touching && (left == "::" || right == "::"))
                return false;
            if (dialect.IsPostgres && touching && (left is "::" or "[" or ":" || right is "::" or "[" or "]" or ":"))
                return false;
            // COUNT( и COUNT ( не са едно и също за сървъра, а X'41' и _utf8'а' са една стойност.
            if (right == "(" || tokens[index].Kind == SqlTokenKind.Quoted && tokens[index - 1].Kind == SqlTokenKind.Word)
                return !touching || tokens[index - 1].Kind == SqlTokenKind.Symbol && left != ")";
            return !(left is "-" or "+" or "~" or "!" && IsUnary(index - 1) && right is not ("-" or "+"));
        }

        bool IsUnary(int index) => index == 0 || tokens[index - 1].Kind == SqlTokenKind.Keyword ||
            tokens[index - 1].Kind == SqlTokenKind.Symbol && Text(index - 1) is not (")" or ".");

        // Предпазна проверка: частите и слепените скоби и кавички трябва да са същите като преди подреждането.
        bool SameMeaning(string formatted)
        {
            var after = Tokenize(formatted, out var closed, dialect);
            if (!closed || after.Count != tokens.Count)
                return false;
            for (var index = 0; index < after.Count; index++)
            {
                var text = formatted.Substring(after[index].Start, after[index].Length);
                var original = Text(index);
                if (after[index].Kind != tokens[index].Kind || !(text == original ||
                    tokens[index].Kind is SqlTokenKind.Keyword or SqlTokenKind.Word && text.Equals(original, StringComparison.OrdinalIgnoreCase)))
                    return false;
                if (index > 0 && tokens[index - 1].Kind is SqlTokenKind.Word or SqlTokenKind.Keyword &&
                    (text == "(" || tokens[index].Kind == SqlTokenKind.Quoted) &&
                    (after[index - 1].End == after[index].Start) != (tokens[index - 1].End == tokens[index].Start) &&
                    tokens[index - 1].Kind == SqlTokenKind.Word)
                    return false;
            }
            return true;
        }
    }

    private sealed record Frame(int Indent, bool Inline)
    {
        public string Clause { get; set; } = "";
        public bool List { get; set; }
        public bool ListChecked { get; set; }
        public bool Between { get; set; }
        public int Cases { get; set; }
    }
}

/// <summary>Оцветява редовете в SQL редактора с цветовете на текущата тема.</summary>
internal sealed class SqlColorizer(Func<string, IBrush?> brush, SqlDialect dialect) : DocumentColorizingTransformer
{
    private ITextSourceVersion? version;
    private List<SqlToken> tokens = [];

    protected override void ColorizeLine(DocumentLine line)
    {
        var document = CurrentContext.Document;
        if (version is null || !ReferenceEquals(document.Version, version))
        {
            version = document.Version;
            tokens = SqlText.Tokenize(document.Text, out _, dialect);
        }

        var low = 0;
        var high = tokens.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (tokens[middle].End <= line.Offset)
                low = middle + 1;
            else
                high = middle;
        }
        for (; low < tokens.Count && tokens[low].Start < line.EndOffset; low++)
        {
            var key = tokens[low].Kind switch
            {
                SqlTokenKind.Keyword => Ui.Accent,
                SqlTokenKind.Quoted => Ui.Ok,
                SqlTokenKind.Number => Ui.Warning,
                SqlTokenKind.Comment => Ui.Muted,
                _ => null
            };
            if (key is not null && brush(key) is { } color)
                ChangeLinePart(Math.Max(line.Offset, tokens[low].Start), Math.Min(line.EndOffset, tokens[low].End),
                    part => part.TextRunProperties.SetForegroundBrush(color));
        }
    }
}
