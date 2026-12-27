using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Чете .sql файл за Firebird, също и от isql -x. Командите завършват със знака от SET TERM.</summary>
internal sealed partial class FirebirdFileReader(string path) : SqlFileReader(path)
{
    private string term = ";";

    protected override bool StartsLineComment() => LooksAt("--");
    protected override bool StartsBlockComment() => LooksAt("/*");
    protected override string EncodingHint => Tr("Направи копието наново от Handy DB или запиши файла като UTF-8.");

    public override SqlFileStatement? Next()
    {
        while (SkipBlank())
        {
            var line = Line;
            var text = new StringBuilder();
            var terminated = ReadStatement(text);
            var sql = text.ToString().Trim();
            if (sql.Length == 0)
                continue;
            if (Term().Match(sql) is { Success: true } match)
            {
                term = match.Groups[1].Value;
                continue;
            }
            return new SqlFileStatement(sql, line, terminated);
        }
        return null;
    }

    protected override bool ReadStatement(StringBuilder text)
    {
        while (Has(1))
        {
            if (LooksAt(term))
            {
                Take(term.Length);
                return true;
            }
            if (Current is '\'' or '"')
                ReadQuoted(Current, text);
            // Коментарите в процедурите са част от кода им.
            else if (StartsLineComment())
                text.Append(ReadLine(keepEnd: true));
            else if (StartsBlockComment())
            {
                Take(2, text);
                ReadTo("*/", text);
            }
            else
                Take(1, text);
        }
        return false;
    }

    private void ReadQuoted(char quote, StringBuilder text)
    {
        // q'{ … }' от Firebird 3 нататък: кавичките вътре не се удвояват.
        var open = quote == '\'' && text.Length > 0 && text[^1] is 'q' or 'Q' && (text.Length == 1 || !char.IsLetterOrDigit(text[^2]) && text[^2] is not ('_' or '$')) && Has(2);
        Take(1, text);
        if (open)
        {
            var close = Current switch { '(' => ')', '[' => ']', '{' => '}', '<' => '>', var other => other };
            Take(1, text);
            ReadTo(close + "'", text);
        }
        else
            // Удвоената кавичка просто започва нов низ веднага след стария.
            ReadTo(quote.ToString(), text);
    }

    private void ReadTo(string close, StringBuilder text)
    {
        var line = Line;
        while (Has(1))
        {
            var next = Ahead.IndexOf(close[0]);
            Take(next < 0 ? Ahead.Length : next, text);
            if (next < 0)
                continue;
            if (LooksAt(close))
            {
                Take(close.Length, text);
                return;
            }
            Take(1, text);
        }
        throw new FormatException(Tr($"Файлът е непълен: текстът, който започва на ред {line}, няма край."));
    }

    [GeneratedRegex(@"^SET\s+TERM\s+(\S+?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Term();
}

/// <summary>Съдържанието на файл за Firebird.</summary>
internal sealed partial class FirebirdFile : SqlFile
{
    public new const string Header = "-- Handy DB: копие за Firebird 1";
    private const string Ident = """(?:"(?:[^"]|"")+"|[A-Za-z][\w$]*)""";

    private FirebirdFile(string path) : base(path) { }

    /// <summary>Тригерите във файла.</summary>
    public HashSet<string> Triggers { get; } = [];
    /// <summary>Във файла има потребители или права. Те не се прилагат.</summary>
    public bool HasOwners { get; private set; }

    public new static FirebirdFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var file = new FirebirdFile(path);
        Dictionary<string, SqlFileObject> objects = [];
        using var reader = new FirebirdFileReader(path);
        while (reader.Next() is { } statement)
        {
            token.ThrowIfCancellationRequested();
            if (!statement.Terminated)
                throw new FormatException(Tr($"Файлът е непълен: командата на ред {statement.Line} не е завършена."));
            file.Statements++;
            file.Add(Read(statement), objects);
            if (file.Statements % 5000 == 0)
                progress.Report(new(Tr("Проверка на файла…"), reader.Fraction));
        }
        if (reader.HasHeader && !reader.HasFooter)
            throw new FormatException(Tr("Файлът е непълен: краят на копието липсва."));
        if (file.Objects.Count == 0)
            throw new FormatException(Tr("Във файла няма таблици или други обекти за връщане."));
        file.Collation = reader.Collation;
        return file;
    }

    private void Add(FileCommand command, Dictionary<string, SqlFileObject> objects)
    {
        HasOwners |= command.Kind == "OWNER";
        if (command.Kind == "TRIGGER" && command.Action == FileAction.Create)
            Triggers.Add(command.Name);
        if (command.Action is not (FileAction.Create or FileAction.Drop or FileAction.Alter or FileAction.Insert) || command.Kind is "TRIGGER" or "INDEX" or "PACKAGE BODY")
            return;
        var group = command.Kind == "VIEW" ? "TABLE" : command.Kind;
        if (!objects.TryGetValue($"{group} {command.Name}", out var item))
        {
            objects[$"{group} {command.Name}"] = item = new SqlFileObject(group, command.Name);
            Objects.Add(item);
        }
        switch (command.Action)
        {
            case FileAction.Drop when item.Created is null:
                item.DroppedFirst.Add(command.Kind);
                break;
            case FileAction.Create:
                if (command.Replaces && item.Created is null)
                    item.DroppedFirst.Add(command.Kind);
                item.Tolerant |= command.Tolerant;
                item.Created ??= command.Kind;
                break;
            case FileAction.Insert or FileAction.Alter:
                item.HasRows = true;
                break;
        }
    }

    /// <summary>Разпознава командата. Отказва всичко, което би пипнало нещо извън базата или не е част от копие.</summary>
    public static FileCommand Read(SqlFileStatement statement)
    {
        var head = LeadingComments().Replace(statement.Text.Length > 4000 ? statement.Text[..4000] : statement.Text, "");
        if (Number().Match(head) is { Success: true } number)
            return new(FileAction.Run, number.Groups["table"].Success ? "RESTART" : "NUMBER", Name: Unquote(number.Groups["name"].Value)) { Loose = true };
        if (Session().IsMatch(head))
            return new(FileAction.Skip);
        if (Owner().IsMatch(head))
            return new(FileAction.Skip, "OWNER");
        if (Comment().IsMatch(head))
            return new(FileAction.Run, "COMMENT") { Loose = true };
        if (Outside().IsMatch(head))
            throw Refuse(statement, Tr("командата работи с файл извън базата"));
        if (Command().Match(head) is not { Success: true } match)
            throw Refuse(statement, head.Contains("/*!") || head.StartsWith("COPY ", StringComparison.OrdinalIgnoreCase) || head.StartsWith("PRAGMA ", StringComparison.OrdinalIgnoreCase)
                ? Tr("файлът изглежда е за друг вид база, а връзката е към Firebird") : Tr("тази команда не се поддържа при връщане"));
        var action = match.Groups["action"].Value.ToUpperInvariant();
        var kind = match.Groups["kind"].Success ? Spaces().Replace(match.Groups["kind"].Value.ToUpperInvariant(), " ") : "TABLE";
        kind = kind switch { "GENERATOR" => "SEQUENCE", "GLOBAL TEMPORARY TABLE" => "TABLE", _ => kind };
        var rest = head[match.Length..];
        if (action == "DROP" && rest.Trim().Length > 0)
            throw Refuse(statement, Tr("тази команда не се поддържа при връщане"));
        if (action == "ALTER" && kind is "PROCEDURE" or "FUNCTION" or "TRIGGER" && action == "ALTER")
            // isql -x първо създава празни процедури, а после ги допълва.
            return new(FileAction.Run, kind, Name: Unquote(match.Groups["name"].Value));
        return new(action switch { "CREATE" or "RECREATE" or "DECLARE" => FileAction.Create, "DROP" => FileAction.Drop, "ALTER" => FileAction.Alter, _ => FileAction.Insert },
            kind, Name: Unquote(match.Groups["name"].Value), Tolerant: kind is "DOMAIN" or "SEQUENCE" or "EXCEPTION" or "EXTERNAL FUNCTION", Replaces: action == "RECREATE" || match.Groups["replace"].Success)
        {
            // Без тях таблиците пак са цели.
            Loose = kind is "INDEX" or "TRIGGER" || action == "ALTER" && Constraint().IsMatch(rest)
        };
    }

    /// <summary>Пише кодировката при всеки текстов тип без своя, също и в кода на процедурите. Низовете, имената в кавички и коментарите не се пипат.</summary>
    public static string WithCharset(string sql, string charset) => TextTypes().Replace(sql, match => match.Groups["type"].Success ? $"{match.Value} CHARACTER SET {charset}" : match.Value);

    /// <summary>Дължината на най-дългия текстов тип без своя кодировка.</summary>
    public static int LongestText(string sql) => TextTypes().Matches(sql).Where(match => match.Groups["size"].Success).Select(match => int.Parse(match.Groups["size"].ValueSpan)).DefaultIfEmpty().Max();

    /// <summary>
    /// С какво се заменя функция от старата библиотека ib_udf, която от Firebird 4 нататък я няма. Празно е, ако сървърът има вградена със същото име,
    /// а null, ако няма замяна.
    /// </summary>
    public static string? BuiltIn(string name, string sql, string? charset)
    {
        if (Entry().Match(sql) is not { Success: true } match)
            return null;
        var entry = match.Groups[1].Value.ToUpperInvariant();
        if (name == entry && entry is "ABS" or "ACOS" or "ASCII_CHAR" or "ASCII_VAL" or "ASIN" or "ATAN" or "ATAN2" or "BIN_AND" or "BIN_OR" or "BIN_XOR" or "CEILING" or "COS" or "COSH" or "COT" or "FLOOR"
            or "LN" or "LOG" or "LOG10" or "LOWER" or "LPAD" or "MOD" or "PI" or "RAND" or "RPAD" or "SIGN" or "SIN" or "SINH" or "SQRT" or "TAN" or "TANH")
            return "";
        const string text = "VARCHAR(8191)";
        (string Given, string Back, string Body)? code = entry switch
        {
            "RTRIM" => ($"S {text}", text, "TRIM(TRAILING FROM S)"),
            "LTRIM" => ($"S {text}", text, "TRIM(LEADING FROM S)"),
            "STRLEN" => ($"S {text}", "INTEGER", "CHAR_LENGTH(S)"),
            "SUBSTR" => ($"S {text}, M INTEGER, N INTEGER", text, "SUBSTRING(S FROM M FOR MAXVALUE(N - M + 1, 0))"),
            "SUBSTRLEN" => ($"S {text}, M INTEGER, N INTEGER", text, "SUBSTRING(S FROM M FOR N)"),
            "DIV" => ("A INTEGER, B INTEGER", "DOUBLE PRECISION", "A / B"),
            _ => null
        };
        if (code is not { } function)
            return null;
        var created = $"CREATE FUNCTION {SqlDialect.Firebird.Quote(name)} ({function.Given}) RETURNS {function.Back}\nAS\nBEGIN\n  RETURN {function.Body};\nEND";
        return charset is null ? created : WithCharset(created, charset);
    }

    private static string Unquote(string name) => name[0] == '"' ? name[1..^1].Replace("\"\"", "\"") : name.ToUpperInvariant();

    [GeneratedRegex(@"\bq'(?:\{.*?\}|\(.*?\)|\[.*?\]|<.*?>|([^\s{(\[<]).*?\1)'|'[^']*'|""[^""]*""|--[^\n]*|/\*.*?\*/|" +
        @"(?<type>(?<!\bNATIONAL\s+)\b(?:(?:VAR)?CHAR|CHARACTER(?:\s+VARYING)?|CHAR\s+VARYING|CSTRING)\s*\(\s*(?<size>\d+)\s*\)(?!\s*CHARACTER\s+SET\b)|\bSUB_TYPE\s+(?:TEXT|1)\b(?>(?:\s+SEGMENT\s+SIZE\s+\d+)?)(?!\s*CHARACTER\s+SET\b))",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TextTypes();
    [GeneratedRegex(@"\bENTRY_POINT\s+'(?:IB_UDF_)(\w+)'\s+MODULE_NAME\s+'(?:[^']*[/\\])?ib_udf(?:\.\w+)?'", RegexOptions.IgnoreCase)]
    private static partial Regex Entry();
    [GeneratedRegex(@"^(?:\s+|--[^\n]*(?:\n|$)|/\*.*?\*/)+", RegexOptions.Singleline)]
    private static partial Regex LeadingComments();
    [GeneratedRegex(@"^(?:SET\s+(?!GENERATOR\b)|COMMIT\b|INPUT\s*$)", RegexOptions.IgnoreCase)]
    private static partial Regex Session();
    [GeneratedRegex(@"^(?:GRANT|REVOKE|(?:CREATE|ALTER|RECREATE)\s+(?:OR\s+ALTER\s+)?(?:USER|ROLE|MAPPING)|COMMENT\s+ON\s+(?:USER|ROLE))\b", RegexOptions.IgnoreCase)]
    private static partial Regex Owner();
    [GeneratedRegex(@"^COMMENT\s+ON\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Comment();
    [GeneratedRegex(@"^CREATE\s+TABLE\s+" + Ident + @"\s+EXTERNAL\b|^RECREATE\s+TABLE\s+" + Ident + @"\s+EXTERNAL\b", RegexOptions.IgnoreCase)]
    private static partial Regex Outside();
    [GeneratedRegex(@"^(?:SET\s+GENERATOR\s+(?<name>" + Ident + @")\s+TO\s+-?\d+|ALTER\s+SEQUENCE\s+(?<name>" + Ident + @")\s+RESTART\s+WITH\s+-?\d+|(?<table>ALTER\s+TABLE)\s+(?<name>" + Ident + @")\s+ALTER\s+(?:COLUMN\s+)?" + Ident + @"\s+RESTART\s+WITH\s+-?\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Number();
    [GeneratedRegex(@"^\s*ADD\s+(?:CONSTRAINT\b|FOREIGN\b|CHECK\b|UNIQUE\b|PRIMARY\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Constraint();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"^(?:(?<action>CREATE|RECREATE)\s+(?<replace>OR\s+ALTER\s+)?(?:(?:UNIQUE|ASC(?:ENDING)?|DESC(?:ENDING)?)\s+)*(?<kind>GLOBAL\s+TEMPORARY\s+TABLE|TABLE|VIEW|INDEX|TRIGGER|PROCEDURE|FUNCTION|PACKAGE(?:\s+BODY)?|EXCEPTION|DOMAIN|SEQUENCE|GENERATOR)\s+" +
        @"|(?<action>DECLARE)\s+(?<kind>EXTERNAL\s+FUNCTION)\s+|(?<action>DROP)\s+(?<kind>TABLE|VIEW|TRIGGER|PROCEDURE|FUNCTION|EXCEPTION|DOMAIN|SEQUENCE|GENERATOR)\s+" +
        @"|(?<action>ALTER)\s+(?<kind>TABLE|INDEX|PROCEDURE|FUNCTION|TRIGGER)\s+|(?<action>INSERT)\s+INTO\s+)(?<name>" + Ident + ")", RegexOptions.IgnoreCase)]
    private static partial Regex Command();
}
