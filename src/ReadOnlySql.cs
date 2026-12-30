namespace HandyDb;

internal static class ReadOnlySql
{
    public const int BatchLimit = 20;

    /// <summary>Разделителят следва режима NO_BACKSLASH_ESCAPES на сесията.</summary>
    public static IReadOnlyList<string> SplitBatch(string sql) => Split(sql, SqlDialect.MySql);

    public static string RunningComment => Tr("Махни коментарите /*! … */ и /*M! … */. Сървърът изпълнява написаното в тях.");

    public static bool HasRunningComment(string sql, IEnumerable<SqlToken> tokens) => tokens.Any(token => token.Kind == SqlTokenKind.Comment &&
        sql.AsSpan(token.Start, token.Length) is var text && (text.StartsWith("/*!") || text.StartsWith("/*M!", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Проверява заявката за четене и я връща без коментари. Към сървъра отива точно провереният текст.</summary>
    public static string ForMySql(string sql)
    {
        if (HasRunningComment(sql, SqlText.Tokenize(sql, out _)))
            throw new InvalidOperationException(RunningComment);
        sql = WithoutComments(sql, SqlDialect.MySql);
        Validate(sql);
        return sql;
    }

    // Matches the query session's NO_BACKSLASH_ESCAPES mode.
    public static void Validate(string sql)
    {
        var index = 0;
        SkipWhitespace(sql, ref index);
        var first = index;
        while (index < sql.Length && IsWord(sql[index]))
            index++;
        var start = sql[first..index].ToUpperInvariant();
        if (start is not ("SELECT" or "WITH" or "SHOW"))
            throw new InvalidOperationException(Tr("SQL табът приема заявки за четене: SELECT, WITH и SHOW."));

        while (index < sql.Length)
        {
            var c = sql[index++];
            if (c is '\'' or '"' or '`')
            {
                SkipQuoted(sql, ref index, c);
                continue;
            }

            if (c == ';')
            {
                SkipWhitespace(sql, ref index);
                if (index != sql.Length)
                    throw new InvalidOperationException(Tr("Избери една заявка за изпълнение."));
                return;
            }

            if (c is '#' or '@' || (c == '-' && index < sql.Length && sql[index] == '-') ||
                (c == '/' && index < sql.Length && sql[index] == '*'))
                throw new InvalidOperationException(Tr("При четене заявката е без сесийни променливи. Пред „--“ и след него сложи интервал."));

            if (!IsWord(c))
                continue;

            var from = index - 1;
            while (index < sql.Length && IsWord(sql[index]))
                index++;
            var word = sql.AsSpan(from, index - from);
            // SHOW само показва, а в него PROCEDURE е обикновена дума.
            if (start == "SHOW")
                continue;
            if (word.Equals("INTO", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("FOR", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("LOCK", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase) ||
                start == "WITH" && (word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) || word.Equals("DELETE", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(Tr("Това не е само четене: има INTO, FOR UPDATE, LOCK, PROCEDURE, UPDATE или DELETE."));
        }
    }

    private static readonly string[] PostgresStarts = ["SELECT", "WITH", "VALUES", "TABLE", "SHOW", "EXPLAIN"];

    /// <summary>В PostgreSQL коментарите са позволени, защото сървърът сам отказва всеки запис в сесията.</summary>
    public static IReadOnlyList<string> SplitPostgres(string sql) => Split(sql, SqlDialect.Postgres);

    /// <summary>В SQLite файлът е отворен само за четене.</summary>
    public static IReadOnlyList<string> SplitSqlite(string sql) => Split(sql, SqlDialect.Sqlite);

    private static IReadOnlyList<string> Split(string sql, SqlDialect dialect)
    {
        var tokens = SqlText.Tokenize(sql, out var complete, dialect);
        if (!complete)
            throw new InvalidOperationException(Tr("Текстът съдържа незатворен низ, кавички или коментар."));
        List<string> statements = [];
        int? start = null;
        var end = 0;
        foreach (var token in tokens.Where(token => token.Kind != SqlTokenKind.Comment))
        {
            if (sql[token.Start] == ';' || dialect.IsSqlServer && IsGo(sql, token))
                AddStatement();
            else
            {
                start ??= token.Start;
                end = token.End;
            }
        }
        AddStatement();
        return statements;

        void AddStatement()
        {
            if (start is not { } from)
                return;
            if (statements.Count == BatchLimit)
                throw new InvalidOperationException(Tr($"Избери до {BatchLimit} заявки за едно изпълнение."));
            statements.Add(sql[from..end]);
            start = null;
        }
    }

    // Скриптовете за SQL Server разделят частите си с GO на отделен ред. След него може да има коментар.
    private static bool IsGo(string sql, SqlToken token)
    {
        if (token.Length != 2 || token.Kind != SqlTokenKind.Word || !sql.AsSpan(token.Start, 2).Equals("GO", StringComparison.OrdinalIgnoreCase))
            return false;
        var before = sql.AsSpan(0, token.Start).TrimEnd(" \t");
        if (!before.IsEmpty && before[^1] is not ('\r' or '\n'))
            return false;
        var after = sql.AsSpan(token.End).TrimStart(" \t");
        if (after is [>= '0' and <= '9', ..])
            throw new InvalidOperationException(Tr("GO с брой повторения не се поддържа. Махни числото."));
        return after is "" or ['\r' or '\n', ..] || after.StartsWith("--") || after.StartsWith("/*");
    }

    /// <summary>Частите между редовете GO, заедно с коментарите в тях.</summary>
    public static IEnumerable<string> SplitGo(string sql, IReadOnlyList<SqlToken> tokens)
    {
        var start = 0;
        foreach (var go in tokens.Where(token => IsGo(sql, token)).Append(new SqlToken(SqlTokenKind.Word, sql.Length, 0)))
        {
            if (tokens.Any(token => token.Kind != SqlTokenKind.Comment && token.Start >= start && token.End <= go.Start))
                yield return sql[start..go.Start].Trim();
            start = go.End;
        }
    }

    public static void ValidatePostgres(string sql)
    {
        if (SplitPostgres(sql) is not [var statement] ||
            !PostgresStarts.Contains(new string(statement.TakeWhile(IsWord).ToArray()), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(Tr("SQL табът приема заявки за четене: SELECT, WITH, VALUES, TABLE, SHOW и EXPLAIN."));
    }

    private static readonly string[] SqliteStarts = ["SELECT", "WITH", "VALUES", "EXPLAIN", "PRAGMA"];

    public static void ValidateSqlite(string sql)
    {
        if (SplitSqlite(sql) is not [var statement] ||
            !SqliteStarts.Contains(new string(statement.TakeWhile(IsWord).ToArray()), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(Tr("SQL табът приема заявки за четене: SELECT, WITH, VALUES, EXPLAIN и PRAGMA."));
    }

    // Думи, с които започва заявка за промяна. SQL Server не иска „;“ между заявките, затова се търсят навсякъде в текста.
    private static readonly HashSet<string> SqlServerWrites = new((
        "ADD ALTER BACKUP BEGIN BULK CHECKPOINT COMMIT CREATE DBCC DEALLOCATE DECLARE DELETE DENY DROP DUMP EXEC EXECUTE GOTO GRANT IF INSERT INTO " +
        "KILL LOAD OPENDATASOURCE OPENQUERY OPENROWSET PRINT PROC PROCEDURE RAISERROR READTEXT RECONFIGURE RESTORE RETURN REVERT REVOKE ROLLBACK SAVE " +
        "SET SETUSER SHUTDOWN TRAN TRANSACTION TRIGGER TRUNCATE UPDATE UPDATETEXT WAITFOR WHILE WRITETEXT").Split(' '), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> SplitSqlServer(string sql) => Split(sql, SqlDialect.SqlServer);

    /// <summary>SQL Server няма сесия само за четене. Затова заявката се проверява дума по дума, а после върви в транзакция, която винаги се отменя.</summary>
    public static void ValidateSqlServer(string sql)
    {
        if (SplitSqlServer(sql) is not [var statement] ||
            !new[] { "SELECT", "WITH" }.Contains(new string(statement.TakeWhile(IsWord).ToArray()), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(Tr("SQL табът приема заявки за четене: SELECT и WITH."));
        var tokens = SqlText.Tokenize(statement, out _, SqlDialect.SqlServer).Where(token => token.Kind != SqlTokenKind.Comment).ToArray();
        for (var i = 0; i < tokens.Length; i++)
        {
            // За сървъра „1DELETE“ е число и нова заявка.
            if (tokens[i].Kind == SqlTokenKind.Number && i + 1 < tokens.Length && tokens[i + 1].Start == tokens[i].End &&
                tokens[i + 1].Kind is SqlTokenKind.Word or SqlTokenKind.Keyword)
                throw new InvalidOperationException(Tr($"Сложи интервал след числото {Text(i)}."));
            if (tokens[i].Kind is not (SqlTokenKind.Word or SqlTokenKind.Keyword))
                continue;
            var word = Text(i).ToUpperInvariant();
            if (SqlServerWrites.Contains(word) || word == "MERGE" && Text(i + 1).ToUpperInvariant() is not ("JOIN" or "UNION") ||
                word == "USE" && !Text(i + 1).Equals("HINT", StringComparison.OrdinalIgnoreCase) ||
                word == "NEXT" && Text(i + 1).Equals("VALUE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Tr($"SQL табът само чете и не приема {word}. Ако това е име на колона или таблица, напиши го като [{Text(i)}]."));
        }

        string Text(int index) => index < tokens.Length ? statement.Substring(tokens[index].Start, tokens[index].Length) : "";
    }

    public static IReadOnlyList<string> SplitFirebird(string sql) => Split(sql, SqlDialect.Firebird);

    /// <summary>Firebird сам отказва записа, защото транзакцията е само за четене. Единствено следващият номер на генератор се сменя и в нея.</summary>
    public static void ValidateFirebird(string sql)
    {
        if (SplitFirebird(sql) is not [var statement] ||
            !new[] { "SELECT", "WITH" }.Contains(new string(statement.TakeWhile(IsWord).ToArray()), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(Tr("SQL табът приема заявки за четене: SELECT и WITH."));
        var tokens = SqlText.Tokenize(statement, out _, SqlDialect.Firebird).Where(token => token.Kind != SqlTokenKind.Comment).ToArray();
        for (var i = 0; i < tokens.Length; i++)
            if (Text(i) == "NEXT" && Text(i + 1) == "VALUE" ||
                Text(i) == "GEN_ID" && Text(i + 1) == "(" && !(Text(i + 3) == "," && Text(i + 4) == "0" && Text(i + 5) == ")"))
                throw new InvalidOperationException(Tr("SQL табът само чете, а това би сменило следващия номер на генератора. Текущият се вижда с GEN_ID(име, 0)."));

        string Text(int index) => index < tokens.Length ? statement.Substring(tokens[index].Start, tokens[index].Length).ToUpperInvariant() : "";
    }

    /// <summary>Коментарите стават на интервали. Местата на останалото не се променят, за да са верни редът и колоната в грешките.</summary>
    public static string WithoutComments(string sql, SqlDialect dialect)
    {
        var text = sql.ToCharArray();
        foreach (var token in SqlText.Tokenize(sql, out _, dialect).Where(token => token.Kind == SqlTokenKind.Comment))
            for (var i = token.Start; i < token.End; i++)
                if (text[i] is not ('\r' or '\n'))
                    text[i] = ' ';
        return new string(text);
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' || c >= '\u0080';

    private static void SkipWhitespace(string sql, ref int index)
    {
        while (index < sql.Length && sql[index] is ' ' or '\t' or '\r' or '\n')
            index++;
    }

    private static void SkipQuoted(string sql, ref int index, char quote)
    {
        while (index < sql.Length)
        {
            if (sql[index++] != quote)
                continue;
            if (index == sql.Length || sql[index] != quote)
                return;
            index++;
        }
        throw new InvalidOperationException(Tr("Заявката съдържа незатворен кавичков израз."));
    }
}
