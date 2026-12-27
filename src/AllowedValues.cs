using System.Text;

namespace HandyDb;

/// <summary>Стойностите, които колоната приема: от enum и set или от просто ограничение като CHECK (status IN ('нов', 'платен')).</summary>
internal static class AllowedValues
{
    private enum Part { Word, Name, Text, Number, Symbol }

    /// <summary>Стойностите от enum('a','b') и set('a','b') в MySQL и MariaDB.</summary>
    public static string[]? FromType(string type)
    {
        if (!type.StartsWith("enum(", StringComparison.OrdinalIgnoreCase) && !type.StartsWith("set(", StringComparison.OrdinalIgnoreCase))
            return null;
        List<string> values = [];
        for (var i = type.IndexOf('(') + 1; i < type.Length; i++)
            if (type[i] == '\'')
                // Сървърът удвоява обратната черта в описанието на типа.
                values.Add(Quoted(type, ref i).Replace(@"\\", @"\"));
        return values.Count > 0 ? values.ToArray() : null;
    }

    /// <summary>Първото ограничение, което само изброява стойности за колоната. По-сложните се пропускат и остава писането на ръка.</summary>
    /// <param name="brackets">Имената може да са в [скоби], както в SQL Server и SQLite.</param>
    public static string[]? FromChecks(IEnumerable<string> checks, string column, bool brackets = false) =>
        checks.Select(check => new Check(Split(check, brackets), column, brackets).Values()).FirstOrDefault(values => values is not null);

    // Връща текста без кавичките, а i остава на затварящата. Удвоената кавичка е част от текста.
    private static string Quoted(string sql, ref int i)
    {
        var close = sql[i] == '[' ? ']' : sql[i];
        var text = new StringBuilder();
        for (i++; i < sql.Length; i++)
        {
            if (sql[i] == close)
            {
                if (i + 1 >= sql.Length || sql[i + 1] != close)
                    break;
                i++;
            }
            text.Append(sql[i]);
        }
        return text.ToString();
    }

    private static List<(Part Kind, string Text)> Split(string sql, bool brackets)
    {
        List<(Part, string)> parts = [];
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c))
                continue;
            if (c is 'N' or 'n' && i + 1 < sql.Length && sql[i + 1] == '\'')
                c = sql[++i];
            if (c == '\'')
                parts.Add((Part.Text, Quoted(sql, ref i)));
            else if (c is '"' or '`' || c == '[' && brackets)
                parts.Add((Part.Name, Quoted(sql, ref i)));
            else if (char.IsLetterOrDigit(c) || c == '_')
            {
                var start = i;
                while (i + 1 < sql.Length && (char.IsLetterOrDigit(sql[i + 1]) || sql[i + 1] is '_' or '$' || sql[i + 1] == '.' && char.IsAsciiDigit(c)))
                    i++;
                parts.Add((char.IsAsciiDigit(c) ? Part.Number : Part.Word, sql[start..(i + 1)]));
            }
            else if (c == ':' && i + 1 < sql.Length && sql[i + 1] == ':')
            {
                parts.Add((Part.Symbol, "::"));
                i++;
            }
            else
                parts.Add((Part.Symbol, c.ToString()));
        }
        return parts;
    }

    /// <summary>
    /// Разпознава колона IN (…), колона = 'a' OR колона = 'b', както го пренаписва SQL Server, и колона = ANY (ARRAY[…]), както го пренаписва PostgreSQL.
    /// </summary>
    private sealed class Check(List<(Part Kind, string Text)> parts, string column, bool brackets)
    {
        private readonly List<string> values = [];
        private int at;

        public string[]? Values()
        {
            if (IsWord("CHECK") || IsWord("CONSTRAINT"))
                at = parts.FindIndex(part => part.Kind == Part.Word && part.Text.Equals("CHECK", StringComparison.OrdinalIgnoreCase)) + 1;
            return Any() && at == parts.Count && values.Count > 0 ? values.Distinct().ToArray() : null;
        }

        private bool Any()
        {
            do
            {
                if (!Try(Comparison) && !Try(() => Symbol("(") && Any() && Symbol(")")))
                    return false;
            } while (Word("OR"));
            return true;
        }

        private bool Try(Func<bool> read)
        {
            var (start, count) = (at, values.Count);
            if (read())
                return true;
            at = start;
            values.RemoveRange(count, values.Count - count);
            return false;
        }

        private bool Comparison() => Try(() => Column() && (Symbol("=") ? Word("ANY") ? Symbol("(") && Array() && Symbol(")") : Literal()
            : Word("IN") ? Symbol("(") && List() && Symbol(")") : Word("IS") && Word("NULL"))) || Try(() => Literal() && Symbol("=") && Column());

        private bool Column()
        {
            if (Symbol("("))
                return Column() && Symbol(")") && Cast();
            if (at >= parts.Count || parts[at].Kind is not (Part.Word or Part.Name) || !parts[at].Text.Equals(column,
                    parts[at].Kind == Part.Name && !brackets ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                return false;
            at++;
            return Cast();
        }

        private bool Array() => Symbol("(") ? Array() && Symbol(")") && Cast() : Word("ARRAY") && Symbol("[") && List() && Symbol("]") && Cast();

        private bool List()
        {
            do
            {
                if (!Literal())
                    return false;
            } while (Symbol(","));
            return true;
        }

        private bool Literal()
        {
            if (Symbol("("))
                return Literal() && Symbol(")") && Cast();
            var minus = Symbol("-");
            if (at >= parts.Count || parts[at].Kind != Part.Number && (minus || parts[at].Kind != Part.Text))
                return false;
            values.Add((minus ? "-" : "") + parts[at++].Text);
            return Cast();
        }

        // 'a'::character varying(20)[]
        private bool Cast()
        {
            while (Symbol("::"))
            {
                if (at >= parts.Count || parts[at].Kind != Part.Word)
                    return false;
                at++;
                _ = Word("varying") || Word("precision");
                if (Symbol("("))
                {
                    at++;
                    if (!Symbol(")"))
                        return false;
                }
                if (Symbol("[") && !Symbol("]"))
                    return false;
            }
            return true;
        }

        private bool IsWord(string word) => at < parts.Count && parts[at].Kind == Part.Word && parts[at].Text.Equals(word, StringComparison.OrdinalIgnoreCase);

        private bool Word(string word)
        {
            if (!IsWord(word))
                return false;
            at++;
            return true;
        }

        private bool Symbol(string symbol)
        {
            if (at >= parts.Count || parts[at] != (Part.Symbol, symbol))
                return false;
            at++;
            return true;
        }
    }
}
