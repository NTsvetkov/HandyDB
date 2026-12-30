using System.Text.RegularExpressions;

namespace HandyDb;

/// <param name="Alone">Не може да е в обща транзакция с останалите. Преди и след нея всичко се потвърждава.</param>
/// <param name="MayStay">При грешка част от работата ѝ може да остане.</param>
internal sealed record SqlStep(string Sql, bool Alone, bool MayStay = false);

/// <summary>Прегледаните заявки за запис от SQL таба. Изпълнява се точно това, което е показано.</summary>
internal sealed record SqlPlan(IReadOnlyList<SqlStep> Steps)
{
    /// <summary>Номерата на заявките с UPDATE или DELETE без WHERE.</summary>
    public IReadOnlyList<int> WithoutWhere { get; init; } = [];
    /// <summary>Колко заявки от текста вече са прочетени преди тези.</summary>
    public int Before { get; init; }
    public bool HasBackslash { get; init; }
}

/// <summary>Разделя и преценява заявките, които SQL табът изпълнява при разрешен запис.</summary>
internal static partial class SqlScript
{
    public const int Limit = 500;

    private readonly record struct Part(string Text, SqlTokenKind Kind, int Start, int End)
    {
        public bool IsWord => Kind is SqlTokenKind.Word or SqlTokenKind.Keyword;
        public bool Is(params ReadOnlySpan<string> words)
        {
            if (IsWord)
                foreach (var word in words)
                    if (Text == word)
                        return true;
            return false;
        }
        public bool Symbol(string text) => Kind == SqlTokenKind.Symbol && Text == text;
    }

    /// <summary>Думите са с главни букви, а коментарите ги няма.</summary>
    private static Part[] Parts(string sql, SqlDialect dialect) => SqlText.Tokenize(sql, out _, dialect).Where(token => token.Kind != SqlTokenKind.Comment)
        .Select(token => new Part(token.Kind is SqlTokenKind.Quoted or SqlTokenKind.Name ? "" : sql.Substring(token.Start, token.Length).ToUpperInvariant(), token.Kind, token.Start, token.End)).ToArray();

    /// <summary>Само чете и може да мине през защитената сесия, без да се пита.</summary>
    public static bool IsRead(string sql, SqlDialect dialect)
    {
        try
        {
            if (dialect.IsPostgres)
                ReadOnlySql.ValidatePostgres(sql);
            else if (dialect.IsSqlite)
                ReadOnlySql.ValidateSqlite(sql);
            else if (dialect.IsSqlServer)
                ReadOnlySql.ValidateSqlServer(sql);
            else if (dialect.IsFirebird)
                ReadOnlySql.ValidateFirebird(sql);
            else
                ReadOnlySql.ForMySql(sql);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        var parts = Parts(sql, dialect);
        // WITH и EXPLAIN започват като четене, но може да съдържат запис.
        if (dialect.IsPostgres)
            return !parts.Any(part => part.Is("INSERT", "UPDATE", "DELETE", "MERGE", "INTO", "CREATE", "EXECUTE"));
        if (dialect.IsSqlite)
            return parts[0].Is("PRAGMA") ? !parts.Any(part => part.Symbol("=")) : !parts.Any(part => part.Is("INSERT", "UPDATE", "DELETE", "INTO"));
        return true;
    }

    public static SqlPlan Plan(string sql, SqlDialect dialect)
    {
        var statements = Split(sql, dialect);
        List<SqlStep> steps = [];
        List<int> withoutWhere = [];
        foreach (var (index, statement) in statements.Index())
        {
            var parts = Parts(statement, dialect);
            var module = IsModule(parts, 0, dialect);
            if (!module && ControlsTransaction(parts, dialect))
                throw new InvalidOperationException(Tr($"Заявка {index + 1}: програмата сама започва и потвърждава транзакцията. Махни BEGIN, START TRANSACTION, COMMIT, ROLLBACK и SAVEPOINT от текста."));
            if (dialect.IsFirebird && parts.Any(part => part.Text.Contains('@')))
                throw new InvalidOperationException(Tr("Драйверът за Firebird не приема знака @ в кода и в коментарите. Махни го. Нищо не е изпълнено."));
            // Иначе сървърът би разделил низовете другояче от показаното във въпроса.
            if (!module && parts[0].Is("SET") && sql.Contains('\\') && parts.Any(part => part.Text.EndsWith("SQL_MODE", StringComparison.Ordinal) || part.Is("STANDARD_CONFORMING_STRINGS")))
                throw new InvalidOperationException(Tr($"Заявка {index + 1} сменя значението на знака \\, а той се среща в текста. Махни я от текста."));
            steps.Add(Step(statement, parts, module, statements.Count, dialect));
            if (!module && MissesWhere(parts, dialect))
                withoutWhere.Add(index + 1);
        }
        return new SqlPlan(steps) { WithoutWhere = withoutWhere, HasBackslash = sql.Contains('\\') };
    }

    /// <summary>Има парола като текст. Важи и за заявки, които няма да се изпълнят, защото и те влизат в историята.</summary>
    public static bool HasPassword(string sql, SqlDialect dialect)
    {
        // И в коментари, и във вложен SQL като DO $$ … $$ и EXEC('…').
        if (dialect.IsSqlServer && PasswordCall().IsMatch(sql) || ConnectionPassword().IsMatch(sql))
            return true;
        var parts = Parts(sql, dialect);
        for (var i = 0; i < parts.Length; i++)
            // И MASTER_PASSWORD, SOURCE_PASSWORD, @rmtpassword и подобни.
            if (parts[i].IsWord && parts[i].Text.EndsWith("PASSWORD", StringComparison.Ordinal) || parts[i].Is("IDENTIFIED", "SECRET", "SP_ADDLOGIN"))
                for (var next = i + 1; next < parts.Length && next <= i + 5; next++)
                    if (parts[next].Kind == SqlTokenKind.Quoted || dialect.IsSqlServer && parts[next].Kind == SqlTokenKind.Number &&
                        parts[next].Text.StartsWith("0X", StringComparison.Ordinal))
                        return true;
        return false;
    }

    /// <summary>Извикване, в което паролата е само поредна стойност и нищо до нея не го казва.</summary>
    [GeneratedRegex(@"\b(sp_setapprole|sp_addapprole|sp_approlepassword|sp_addlogin|sp_password|sp_addlinkedsrvlogin|openrowset\W*\((?!\s*bulk\b))", RegexOptions.IgnoreCase)]
    internal static partial Regex PasswordCall();
    [GeneratedRegex(@"\b(password|pwd)\s*=\s*[^\s;]|://[^\s/:@]+:[^\s/@]+@|\b(password|identified\s+by|secret)\s+([en]?['""]|\$)", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionPassword();

    private static bool ControlsTransaction(Part[] parts, SqlDialect dialect)
    {
        bool Next(int index, params ReadOnlySpan<string> words) => index < parts.Length && parts[index].Is(words);
        if (dialect.IsSqlServer)
        {
            for (var i = 0; i < parts.Length; i++)
                if (parts[i].Is("COMMIT", "ROLLBACK", "IMPLICIT_TRANSACTIONS") || parts[i].Is("BEGIN", "SAVE") && Next(i + 1, "TRAN", "TRANSACTION", "DISTRIBUTED"))
                    return true;
            return false;
        }
        var first = parts[0];
        if (first.Is("COMMIT", "ROLLBACK", "SAVEPOINT", "RELEASE") || first.Is("SET") && Next(1, "TRANSACTION") && dialect.IsFirebird)
            return true;
        if (dialect.IsFirebird)
            return false;
        return first.Is("BEGIN", "END", "ABORT", "XA") || first.Is("START", "PREPARE") && Next(1, "TRANSACTION") ||
            first.Is("SET") && parts.Any(part => part.Is("AUTOCOMMIT", "@@AUTOCOMMIT", "COMPLETION_TYPE"));
    }

    private static SqlStep Step(string sql, Part[] parts, bool module, int count, SqlDialect dialect)
    {
        var first = parts[0];
        bool At(int index, params ReadOnlySpan<string> words) => index < parts.Length && parts[index].Is(words);
        bool Has(params ReadOnlySpan<string> words)
        {
            foreach (var part in parts)
                if (part.Is(words))
                    return true;
            return false;
        }
        if (dialect.IsSqlServer)
        {
            var alone = false;
            for (var i = 0; !module && i < parts.Length; i++)
                alone |= parts[i].Is("CREATE", "ALTER", "DROP") && At(i + 1, "DATABASE", "FULLTEXT") && !At(i + 2, "SCOPED") ||
                    parts[i].Is("BACKUP", "RESTORE") && At(i + 1, "DATABASE", "LOG") || parts[i].Is("RECONFIGURE", "SHUTDOWN");
            return new(sql, alone, alone);
        }
        if (dialect.IsPostgres)
        {
            var alone = !module && (first.Is("VACUUM", "CALL", "DISCARD") || first.Is("CREATE", "DROP") && At(1, "DATABASE", "TABLESPACE", "SUBSCRIPTION") ||
                first.Is("ALTER") && (At(1, "SYSTEM", "SUBSCRIPTION") || At(1, "DATABASE") && Has("TABLESPACE") || At(1, "TYPE") && Has("ADD")) ||
                first.Is("REINDEX") && Has("DATABASE", "SYSTEM", "SCHEMA") || first.Is("CLUSTER") && parts.Length == 1 ||
                !first.Is("REFRESH") && Has("CONCURRENTLY") ||
                // Кодът в DO може сам да потвърждава, но само извън обща транзакция.
                first.Is("DO") && count == 1);
            return new(sql, alone, alone);
        }
        if (dialect.IsSqlite)
            return new(sql, first.Is("VACUUM", "ATTACH", "DETACH", "PRAGMA"));
        if (dialect.IsFirebird)
            // Новата таблица се вижда от следващите заявки чак след потвърждаване.
            return new(sql, module ? !first.Is("EXECUTE") : first.Is("CREATE", "ALTER", "DROP", "RECREATE", "COMMENT", "GRANT", "REVOKE", "DECLARE") || first.Is("SET") && At(1, "GENERATOR", "STATISTICS"));
        // В MySQL и MariaDB всички останали потвърждават сами и няма как да се отменят.
        var together = first.Is("SELECT", "INSERT", "UPDATE", "DELETE", "REPLACE", "WITH", "VALUES", "TABLE", "SHOW", "EXPLAIN", "DESCRIBE", "DESC", "DO", "USE", "CALL", "HANDLER") ||
            first.Is("LOAD") && !At(1, "INDEX") || first.Is("CREATE", "DROP") && At(1, "TEMPORARY") ||
            first.Is("SET") && !Has("GLOBAL", "PERSIST", "PERSIST_ONLY", "@@GLOBAL", "@@PERSIST", "@@PERSIST_ONLY") && !At(1, "PASSWORD", "DEFAULT", "ROLE") ||
            first.Symbol("(");
        return new(sql, !together, !together && (first.Is("DROP", "BEGIN", "OPTIMIZE", "REPAIR")));
    }

    /// <summary>Търси UPDATE и DELETE, които не са ограничени с WHERE на същото ниво.</summary>
    private static bool MissesWhere(Part[] parts, SqlDialect dialect)
    {
        var start = 0;
        // В PostgreSQL CREATE TABLE … AS WITH може да променя други таблици.
        if (dialect.IsPostgres && parts[0].Is("CREATE") && parts.Take(4).Any(part => part.Is("TABLE")))
            start = Array.FindIndex(parts, part => part.Is("AS")) is >= 0 and var from ? from : parts.Length;
        else if (!dialect.IsSqlServer && parts[0].Is("GRANT", "REVOKE", "DENY", "COMMENT", "CREATE", "ALTER", "RECREATE", "DROP"))
            return false;
        for (var i = start; i < parts.Length; i++)
        {
            // STATISTICS е име на таблица в другите диалекти. В SQL Server след правата
            // в същата група до GO може да има и истински UPDATE или DELETE.
            if (!parts[i].Is("UPDATE", "DELETE") || i + 1 == parts.Length ||
                parts[i].Is("UPDATE") && (dialect.IsSqlServer && parts[i + 1].Is("STATISTICS") || dialect.IsFirebird && parts[i + 1].Is("OR")) ||
                dialect.IsSqlServer && i > 0 && parts[i - 1].Is("GRANT", "REVOKE", "DENY") ||
                i > 0 && (parts[i - 1].Symbol(".") || parts[i - 1].Symbol(",") || parts[i - 1].Is("ON", "FOR", "KEY", "THEN", "DO", "OR", "AFTER", "BEFORE", "OF", "NO")))
                continue;
            var depth = 0;
            var found = false;
            for (var next = i + 1; next < parts.Length && !found; next++)
            {
                if (parts[next].Symbol("("))
                    depth++;
                else if (parts[next].Symbol(")") && --depth < 0 || parts[next].Symbol(";") ||
                    // В SQL Server следващата заявка може да започва и без „;“.
                    dialect.IsSqlServer && depth == 0 && parts[next].Is("INSERT", "UPDATE", "DELETE", "SELECT", "EXEC", "EXECUTE", "DECLARE", "IF", "PRINT", "MERGE", "TRUNCATE", "CREATE", "ALTER", "DROP"))
                    break;
                found = depth == 0 && parts[next].Is("WHERE");
            }
            if (!found)
                return true;
        }
        return false;
    }

    /// <summary>Създава код, в който „;“ не е край на заявката.</summary>
    private static bool IsModule(Part[] parts, int start, SqlDialect dialect)
    {
        var first = parts[start];
        bool At(int index, params ReadOnlySpan<string> words) => index < parts.Length && parts[index].Is(words);
        if (dialect.IsFirebird && first.Is("EXECUTE") && At(start + 1, "BLOCK") || !dialect.IsPostgres && !dialect.IsSqlServer && !dialect.IsSqlite && first.Is("BEGIN") && At(start + 1, "NOT"))
            return true;
        if (!first.Is("CREATE", "ALTER", "RECREATE"))
            return false;
        // Пред вида може да стоят OR REPLACE, DEFINER = `a`@`b`, DEFINER = CURRENT_USER(), TEMP и подобни.
        for (var i = start + 1; i < parts.Length && i < start + 16; i++)
        {
            if (parts[i].Is("PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "EVENT", "PACKAGE"))
                return true;
            if (parts[i].Symbol("(") && i + 1 < parts.Length && parts[i + 1].Symbol(")"))
            {
                i++;
                continue;
            }
            if (parts[i].Is("TABLE", "VIEW", "INDEX", "DATABASE", "SCHEMA", "USER", "ROLE", "LOGIN", "SEQUENCE", "TYPE", "DOMAIN", "SELECT", "ON", "AS") || parts[i].Symbol("(") || parts[i].Symbol(";"))
                return false;
        }
        return false;
    }

    /// <summary>
    /// Отделя заявките. Кодът на процедури и тригери остава цял и без DELIMITER или SET TERM, а и двете се разбират.
    /// В SQL Server всяка част до GO е една заявка, защото променливите важат за цялата част.
    /// </summary>
    public static IReadOnlyList<string> Split(string sql, SqlDialect dialect)
    {
        var tokens = SqlText.Tokenize(sql, out var complete, dialect);
        if (!complete)
            throw new InvalidOperationException(Tr("Текстът съдържа незатворен низ, кавички или коментар."));
        var mySql = !dialect.IsPostgres && !dialect.IsSqlServer && !dialect.IsSqlite && !dialect.IsFirebird;
        if (mySql && ReadOnlySql.HasRunningComment(sql, tokens))
            throw new InvalidOperationException(ReadOnlySql.RunningComment);
        List<string> statements = [];
        if (dialect.IsSqlServer)
        {
            foreach (var batch in ReadOnlySql.SplitGo(sql, tokens))
                Add(batch);
            return statements;
        }

        var parts = Parts(sql, dialect);
        var delimiter = ";";
        var at = 0;
        while (at < parts.Length)
        {
            if (mySql && parts[at].Is("DELIMITER"))
            {
                var end = sql.AsSpan(parts[at].End).IndexOfAny('\r', '\n') is >= 0 and var line ? parts[at].End + line : sql.Length;
                Change(sql[parts[at].End..end], end);
            }
            else if (dialect.IsFirebird && parts[at].Is("SET") && at + 1 < parts.Length && parts[at + 1].Is("TERM"))
            {
                var end = Find(parts[at + 1].End);
                Change(sql[parts[at + 1].End..end], Math.Min(sql.Length, end + delimiter.Length));
            }
            else if (delimiter == ";")
                at = One(at);
            else
            {
                var end = Find(parts[at].Start);
                var last = at;
                while (last + 1 < parts.Length && parts[last + 1].Start < end)
                    last++;
                var text = sql[parts[at].Start..Math.Min(parts[last].End, end)];
                if (parts[at].Start < end)
                {
                    if (IsModule(parts, at, dialect))
                        Add(text.TrimEnd().TrimEnd(';'));
                    else
                        foreach (var inner in Split(text, dialect))
                            Add(inner);
                }
                Skip(end + delimiter.Length);
            }
        }
        return statements;

        void Add(string statement)
        {
            if (statements.Count == Limit)
                throw new InvalidOperationException(Tr($"Избери до {Limit} заявки за едно изпълнение."));
            statements.Add(statement);
        }

        void Change(string text, int next)
        {
            delimiter = text.Trim().Split(' ', '\t')[0];
            if (delimiter.Length == 0)
                throw new InvalidOperationException(Tr("След DELIMITER или SET TERM липсва новият разделител."));
            Skip(next);
        }

        void Skip(int position)
        {
            while (at < parts.Length && parts[at].Start < position)
                at++;
        }

        // Разделителят не се търси в низове, имена и коментари.
        int Find(int from)
        {
            while (sql.IndexOf(delimiter, from, StringComparison.OrdinalIgnoreCase) is >= 0 and var found)
            {
                if (tokens.FirstOrDefault(token => token.Kind is SqlTokenKind.Quoted or SqlTokenKind.Name or SqlTokenKind.Comment && token.Start <= found && found < token.End) is not { Length: > 0 } inside)
                    return found;
                from = inside.End;
            }
            return sql.Length;
        }

        // Връща мястото след края на заявката.
        int One(int start)
        {
            if (parts[start].Symbol(";"))
                return start + 1;
            var module = IsModule(parts, start, dialect);
            var blocks = new Stack<bool>(); // true е CASE в израз
            var (depth, body, i) = (0, false, start);
            for (; i < parts.Length; i++)
            {
                var part = parts[i];
                Part previous = i > start ? parts[i - 1] : default, next = i + 1 < parts.Length ? parts[i + 1] : default;
                if (part.Symbol("("))
                    depth++;
                else if (part.Symbol(")"))
                    depth--;
                else if (part.Symbol(";"))
                {
                    if (blocks.Count == 0 && depth <= 0 && (!body || previous.Is("END")))
                        break;
                }
                else if (module && part.IsWord && !previous.Symbol("."))
                {
                    var starts = previous.Symbol(";") || previous.Symbol(":") || previous.Symbol(")") || previous.Is("BEGIN", "THEN", "ELSE", "DO", "LOOP", "REPEAT", "ROW");
                    if (part.Is("END"))
                        blocks.TryPop(out _);
                    else if (part.Is("BEGIN") && (!dialect.IsPostgres || next.Is("ATOMIC")))
                        blocks.Push(false);
                    else if (part.Is("CASE") && !previous.Is("END") && (!dialect.IsPostgres || blocks.Count > 0))
                        blocks.Push(!starts || blocks.TryPeek(out var inside) && inside);
                    else if (mySql && starts && part.Is("IF", "WHILE", "LOOP", "REPEAT") && !(blocks.TryPeek(out var expression) && expression))
                        blocks.Push(false);
                    else if (dialect.IsFirebird && depth == 0 && part.Is("AS") && next.Kind != SqlTokenKind.Quoted)
                        // Между AS и BEGIN са променливите, всяка с „;“.
                        body = true;
                }
            }
            Add(sql[parts[start].Start..parts[i - 1].End]);
            return i + 1;
        }
    }
}
