using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Чете .sql файл за PostgreSQL, също и от pg_dump в текстов вид. След COPY … FROM stdin редовете се взимат с ReadRows.</summary>
internal sealed partial class PostgresFileReader(string path) : SqlFileReader(path)
{
    protected override bool StartsLineComment() => LooksAt("--");
    protected override bool StartsBlockComment() => LooksAt("/*");
    protected override string EncodingHint => Tr("Направи копието с pg_dump --encoding=UTF8.");

    public override SqlFileStatement? Next()
    {
        while (SkipBlank())
        {
            if (Current == '\\')
            {
                var line = Line;
                var command = ReadLine().Trim();
                // pg_dump огражда файла с тях, за да не се изпълни друга команда на psql.
                if (command.StartsWith("\\restrict", StringComparison.Ordinal) || command.StartsWith("\\unrestrict", StringComparison.Ordinal))
                    continue;
                throw new FormatException(Tr($"Ред {line}: {command.Split(' ')[0]} е команда на psql и не се поддържа. Ако файлът съдържа няколко бази, направи копие на всяка поотделно."));
            }
            var start = Line;
            var text = new StringBuilder();
            var terminated = ReadStatement(text);
            if (text.ToString().Trim() is { Length: > 0 } sql)
                return new SqlFileStatement(sql, start, terminated);
        }
        return null;
    }

    /// <summary>Редовете до „\.“. Връща броя им.</summary>
    public long ReadRows(TextWriter? target, Action? each = null)
    {
        var start = Line;
        // Остатъкът от реда на самата команда.
        ReadLine();
        for (long count = 0; ; count++)
        {
            if (!Has(1))
                throw new FormatException(Tr($"Файлът е непълен: редовете след ред {start} нямат край."));
            var line = ReadLine(keepEnd: true);
            if (line.TrimEnd('\r', '\n') == "\\.")
                return count;
            target?.Write(line);
            each?.Invoke();
        }
    }

    protected override bool ReadStatement(StringBuilder text)
    {
        var depth = 0;
        while (Has(1))
        {
            var special = Ahead.IndexOfAny("'\"$;-/()");
            Take(special < 0 ? Ahead.Length : special, text);
            if (special < 0)
                continue;
            switch (Current)
            {
                case '\'':
                    var escaped = text.Length > 0 && text[^1] is 'e' or 'E' && (text.Length == 1 || !IsName(text[^2]));
                    ReadUntil('\'', text, escaped);
                    break;
                case '"':
                    ReadUntil('"', text, escaped: false);
                    break;
                case '$' when text.Length == 0 || !IsName(text[^1]):
                    Has(130);
                    if (Tag().Match(Ahead[..Math.Min(130, Ahead.Length)].ToString()) is { Success: true } tag)
                        ReadBody(tag.Value, text);
                    else
                        Take(1, text);
                    break;
                case '(' or ')':
                    depth += Current == '(' ? 1 : -1;
                    Take(1, text);
                    break;
                // Правило с няколко действия ги огражда в скоби.
                case ';' when depth > 0:
                    Take(1, text);
                    break;
                case ';':
                    // Функция с тяло BEGIN ATOMIC съдържа точка и запетая извън кавички.
                    if (InsideBody(text))
                    {
                        Take(1, text);
                        break;
                    }
                    Take();
                    return true;
                case '-' when StartsLineComment():
                    ReadLine();
                    text.Append('\n');
                    break;
                case '/' when StartsBlockComment():
                    SkipBlockComment();
                    text.Append(' ');
                    break;
                default:
                    Take(1, text);
                    break;
            }
        }
        return false;
    }

    private void ReadUntil(char quote, StringBuilder text, bool escaped)
    {
        var line = Line;
        Take(1, text);
        while (Has(1))
        {
            var special = escaped ? Ahead.IndexOfAny(quote, '\\') : Ahead.IndexOf(quote);
            Take(special < 0 ? Ahead.Length : special, text);
            if (special < 0)
                continue;
            var end = Current == quote;
            if (!end && !Has(2))
                break;
            Take(end ? 1 : 2, text);
            // Удвоената кавичка започва нов низ, който се чете по същия начин.
            if (end && !(Has(1) && Current == quote))
                return;
            if (end)
                Take(1, text);
        }
        throw new FormatException(Tr($"Файлът е непълен: текстът, който започва на ред {line}, няма край."));
    }

    private void ReadBody(string tag, StringBuilder text)
    {
        var line = Line;
        Take(tag.Length, text);
        while (Has(tag.Length))
        {
            var at = Ahead.IndexOf(tag);
            if (at >= 0)
            {
                Take(at + tag.Length, text);
                return;
            }
            // Краят на прочетеното може да е началото на затварящия знак.
            Take(Ahead.Length - tag.Length + 1, text);
        }
        throw new FormatException(Tr($"Файлът е непълен: текстът, който започва на ред {line}, няма край."));
    }

    protected override void SkipBlockComment()
    {
        var line = Line;
        var depth = 0;
        while (Has(2))
        {
            var change = LooksAt("/*") ? 1 : LooksAt("*/") ? -1 : 0;
            depth += change;
            Take(change == 0 ? 1 : 2);
            if (depth == 0)
                return;
        }
        throw new FormatException(Tr($"Файлът е непълен: коментарът на ред {line} няма край."));
    }

    private static bool IsName(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    private static bool InsideBody(StringBuilder text)
    {
        if (text.Length < 40 || !text.ToString(0, 6).Equals("CREATE", StringComparison.OrdinalIgnoreCase))
            return false;
        var sql = PostgresFile.WithoutQuotes(text.ToString());
        return Atomic().Match(sql) is { Success: true } body &&
            Block().Matches(sql[body.Index..]).Sum(word => word.Value.Equals("END", StringComparison.OrdinalIgnoreCase) ? -1 : 1) > 0;
    }

    [GeneratedRegex(@"^\$(?:[\p{L}_][\p{L}\p{N}_]*)?\$")]
    private static partial Regex Tag();
    [GeneratedRegex(@"\bBEGIN\s+ATOMIC\b", RegexOptions.IgnoreCase)]
    private static partial Regex Atomic();
    [GeneratedRegex(@"\b(?:BEGIN|CASE|END)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Block();
}

internal enum FileAction { Skip, Run, Path, Create, Drop, Alter, Rows, Insert }

/// <param name="Tolerant">Командата не прави нищо, ако обектът вече съществува.</param>
/// <param name="Replaces">CREATE OR REPLACE.</param>
internal sealed record FileCommand(FileAction Action, string Kind = "", string Schema = "", string Name = "", bool Tolerant = false, bool Replaces = false)
{
    /// <summary>Командата зависи от нещо, което може да го няма. Ако не успее, остава само предупреждение.</summary>
    public bool Loose { get; init; }
    /// <summary>Таблицата на тригер или правило за достъп в PostgreSQL.</summary>
    public string OnTable { get; init; } = "";
}

/// <summary>Съдържанието на файл за PostgreSQL. Имената в Objects са „схема.име“.</summary>
internal sealed partial class PostgresFile : SqlFile
{
    public new const string Header = "-- Handy DB: копие за PostgreSQL 1";
    private const string Ident = """(?:"(?:[^"]|"")+"|[\p{L}_][\p{L}\p{N}_$]*)""";
    private const string Place = $@"(?:(?<schema>{Ident})\s*\.\s*)?(?<name>{Ident})";

    public HashSet<string> Extensions { get; } = [];
    /// <summary>Тригер и правило за достъп в една и съща таблица могат да имат едно и също име.</summary>
    public HashSet<(string Schema, string Table, string Kind, string Name)> Attached { get; } = [];
    /// <summary>Последователностите, чийто номер файлът мести, като SQL изрази.</summary>
    public HashSet<string> Numbers { get; } = [];
    /// <summary>Файлът съдържа собственици и права, които не се прилагат.</summary>
    public bool HasOwners { get; private set; }

    private PostgresFile(string path) : base(path) { }

    public new static PostgresFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token)
    {
        using (var start = File.OpenRead(path))
        {
            var mark = new byte[5];
            if (start.ReadAtLeast(mark, 5, throwOnEndOfStream: false) == 5 && Encoding.ASCII.GetString(mark) == "PGDMP")
                throw new FormatException(Tr("Това е двоично копие от pg_dump. Върни го с pg_restore или го направи наново в текстов вид: pg_dump -Fp."));
        }
        var file = new PostgresFile(path);
        Dictionary<(string, string), SqlFileObject> objects = [];
        using var reader = new PostgresFileReader(path);
        var schema = "public";
        while (reader.Next() is { } statement)
        {
            token.ThrowIfCancellationRequested();
            if (!statement.Terminated)
                throw new FormatException(Tr($"Файлът е непълен: командата на ред {statement.Line} не е завършена."));
            file.Statements++;
            var command = Read(statement, ref schema);
            if (command.Action == FileAction.Rows)
                reader.ReadRows(null, Report);
            file.Add(command, statement, objects);
            Report();
        }
        if (reader.HasHeader && !reader.HasFooter)
            throw new FormatException(Tr("Файлът е непълен: краят на копието липсва."));
        if (file.Objects.Count == 0)
            throw new FormatException(Tr("Във файла няма таблици или други обекти за връщане."));
        return file;

        void Report()
        {
            token.ThrowIfCancellationRequested();
            if (++file.reported % 5000 == 0)
                progress.Report(new(Tr("Проверка на файла…"), reader.Fraction));
        }
    }

    private int reported;

    private void Add(FileCommand command, SqlFileStatement statement, Dictionary<(string, string), SqlFileObject> objects)
    {
        if (command.Kind == "EXTENSION" && command.Action == FileAction.Create)
            Extensions.Add(command.Name);
        if (command.Kind is "TRIGGER" or "POLICY" && command.Action == FileAction.Run)
            Attached.Add((command.Schema, command.OnTable, command.Kind, command.Name));
        if (command.Kind == "NUMBER")
            Numbers.Add(Sequence(statement));
        HasOwners |= command is { Action: FileAction.Skip, Kind: "OWNER" };
        if (command.Action is not (FileAction.Create or FileAction.Drop or FileAction.Alter or FileAction.Rows or FileAction.Insert) || command.Kind is "SCHEMA" or "EXTENSION")
            return;
        // Таблиците, изгледите и последователностите са с общи имена.
        var group = command.Kind is "FUNCTION" or "PROCEDURE" or "AGGREGATE" ? "FUNCTION" : command.Kind is "TYPE" or "DOMAIN" ? "TYPE" : "TABLE";
        var name = $"{command.Schema}.{command.Name}";
        if (!objects.TryGetValue((group, name), out var item))
        {
            objects[(group, name)] = item = new SqlFileObject(group, name);
            Objects.Add(item);
        }
        switch (command.Action)
        {
            case FileAction.Drop when item.Created is null:
                item.DroppedFirst.Add(command.Kind);
                break;
            case FileAction.Create:
                item.Tolerant |= item.Created is null && command.Tolerant;
                if (command.Replaces)
                    item.DroppedFirst.Add(command.Kind);
                item.Created ??= command.Kind;
                break;
            case FileAction.Rows or FileAction.Insert:
                item.HasRows = true;
                break;
        }
    }

    /// <summary>Разпознава командата. Отказва всичко, което би пипнало нещо извън базата или не е част от копие.</summary>
    /// <param name="path">Първата схема в search_path на това място от файла.</param>
    public static FileCommand Read(SqlFileStatement statement, ref string path)
    {
        var head = statement.Text.Length > 4000 ? statement.Text[..4000] : statement.Text;
        if (Session().IsMatch(head))
            return new(FileAction.Skip);
        if (Setting().Match(head) is { Success: true } setting)
        {
            var name = setting.Groups["name"].Value.ToLowerInvariant();
            var value = setting.Groups["value"].Value.Trim();
            if (name == "client_encoding" && !EncodingName().IsMatch(value))
                throw Refuse(statement, Tr("файлът е с друга кодировка. Направи копието с pg_dump --encoding=UTF8"));
            if (name == "standard_conforming_strings" && value.Contains("off", StringComparison.OrdinalIgnoreCase))
                throw Refuse(statement, Tr("старият начин за изписване на низове не се поддържа"));
            if (name == "search_path")
                return Path(value, ref path);
            // Другите настройки може да липсват в тази версия на сървъра.
            return new(name is "check_function_bodies" or "xmloption" or "default_tablespace" or "default_table_access_method" or "row_security" or
                "datestyle" or "intervalstyle" or "timezone" or "time zone" or "extra_float_digits" ? FileAction.Run : FileAction.Skip);
        }
        if (PathCall().Match(head) is { Success: true } call)
            return Path(call.Groups["value"].Value, ref path);
        if (Number().IsMatch(head))
            return new(FileAction.Run, "NUMBER");
        if (Wrapped().Match(statement.Text) is { Success: true } wrapped)
        {
            var inner = Read(statement with { Text = wrapped.Groups["body"].Value }, ref path);
            return inner.Action is FileAction.Create or FileAction.Alter ? inner with { Tolerant = true, Action = inner.Action == FileAction.Alter ? FileAction.Run : inner.Action }
                : throw Refuse(statement, Tr("тази команда не се поддържа при връщане"));
        }

        var plain = WithoutQuotes(head);
        if (Owner().IsMatch(plain))
            return new(FileAction.Skip, "OWNER");
        if (Comment().Match(head) is { Success: true } comment)
            return new(comment.Groups["global"].Success ? FileAction.Skip : FileAction.Run, "COMMENT");
        if (Command().Match(head) is { Success: true } match)
        {
            var action = match.Groups["action"].Value.ToUpperInvariant();
            var kind = match.Groups["kind"].Success ? Spaces().Replace(match.Groups["kind"].Value.ToUpperInvariant(), " ") : "TABLE";
            var schema = match.Groups["schema"].Success ? Name(match.Groups["schema"].Value) : path;
            var name = Name(match.Groups["name"].Value);
            if (action == "DROP" && !DropEnd().IsMatch(plain))
                throw Refuse(statement, Tr("командата трие повече от един обект или и зависимите от него"));
            if (action == "ALTER" && Moves().IsMatch(plain))
                throw Refuse(statement, Tr("преименуване и местене не се поддържа при връщане"));
            // При много колони FROM stdin е след първите 4000 знака, включително в нашите собствени копия.
            if (action == "COPY" && !FromFile().IsMatch(head.Length == statement.Text.Length ? plain : WithoutQuotes(statement.Text)))
                throw Refuse(statement, Tr("COPY се поддържа само с редове в самия файл"));
            return new(action switch
            {
                "CREATE" => FileAction.Create, "DROP" => FileAction.Drop, "ALTER" => FileAction.Alter, "COPY" => FileAction.Rows, _ => FileAction.Insert
            }, kind, schema, name, match.Groups["exists"].Success && action == "CREATE", match.Groups["replace"].Success);
        }
        if (OnTable().Match(head) is { Success: true } on)
            return new(FileAction.Run, on.Groups["kind"].Value.ToUpperInvariant(), on.Groups["schema"].Success ? Name(on.Groups["schema"].Value) : path,
                Name(on.Groups["own"].Value)) { OnTable = Name(on.Groups["name"].Value) };
        if (Other().IsMatch(plain))
            return new(FileAction.Run);
        throw Refuse(statement, head.Contains('`') || head.Contains("/*!") ? Tr("файлът изглежда е за MySQL, а връзката е към PostgreSQL") : Tr("тази команда не се поддържа при връщане"));

        static FileCommand Path(string value, ref string path)
        {
            // pg_dump изпразва пътя и посочва схемата навсякъде.
            path = First().Match(value) is { Success: true } first ? Name(first.Value.Trim('\'')) : "public";
            return new(FileAction.Path);
        }
    }

    /// <summary>Коя последователност мести командата, като SQL израз.</summary>
    public static string Sequence(SqlFileStatement statement) => Number().Match(statement.Text).Groups["sequence"].Value;

    private static string Name(string text) => text[0] == '"' ? text[1..^1].Replace("\"\"", "\"") : text.ToLowerInvariant();

    /// <summary>Текстът без съдържанието на низовете и имената в кавички.</summary>
    public static string WithoutQuotes(string sql) => Quotes().Replace(sql, "''");

    [GeneratedRegex("""(?<![\w$])[eE]'(?:[^'\\]|\\.|'')*'?|'(?:[^']|'')*'?|"(?:[^"]|"")*"?|(?<![\w$])(\$(?:[\p{L}_][\p{L}\p{N}_]*)?\$)[\s\S]*?(?:\1|$)""", RegexOptions.Singleline)]
    private static partial Regex Quotes();
    [GeneratedRegex(@"^(?:BEGIN|COMMIT|END|START\s+TRANSACTION)(?:\s+(?:WORK|TRANSACTION))?$|^SET\s+(?:(?:SESSION|LOCAL)\s+)?(?:ROLE|SESSION\s+AUTHORIZATION)\b|^RESET\b", RegexOptions.IgnoreCase)]
    private static partial Regex Session();
    [GeneratedRegex(@"^SET\s+(?:SESSION\s+|LOCAL\s+)?(?<name>TIME\s+ZONE|\w+)\s*(?:=|\bTO\b|(?<=ZONE)\s)\s*(?<value>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Setting();
    [GeneratedRegex(@"UTF-?8|UNICODE", RegexOptions.IgnoreCase)]
    private static partial Regex EncodingName();
    [GeneratedRegex(@"^SELECT\s+(?:pg_catalog\.)?set_config\(\s*'search_path'\s*,\s*'(?<value>[^']*)'\s*,\s*(?:true|false)\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex PathCall();
    [GeneratedRegex(@"^SELECT\s+(?:pg_catalog\.)?setval\((?<sequence>(?:pg_catalog\.)?pg_get_serial_sequence\(\s*E?'(?:[^']|'')*'\s*,\s*E?'(?:[^']|'')*'\s*\)|\s*E?'(?:[^']|'')*'(?:::\w+)?)\s*,\s*-?\d+\s*(?:,\s*(?:true|false)\s*)?\)$", RegexOptions.IgnoreCase)]
    private static partial Regex Number();
    [GeneratedRegex(@"^DO (?<tag>\$handy\d*\$)BEGIN\n(?<body>[\s\S]+?);\n(?:PERFORM setval\([^;]*\);\n)?EXCEPTION WHEN (?:duplicate_object|undefined_table)[^;]* THEN [^;]*;\nEND\k<tag>$")]
    private static partial Regex Wrapped();
    [GeneratedRegex(@"^(?:GRANT|REVOKE|REASSIGN|SECURITY\s+LABEL|ALTER\s+DEFAULT\s+PRIVILEGES)\b|^ALTER\b[^;]*\bOWNER\s+TO\b", RegexOptions.IgnoreCase)]
    private static partial Regex Owner();
    [GeneratedRegex(@"^COMMENT\s+ON\s+(?<global>EXTENSION|SCHEMA|DATABASE|ROLE|TABLESPACE)?", RegexOptions.IgnoreCase)]
    private static partial Regex Comment();
    [GeneratedRegex(@"^DROP\s+(?:MATERIALIZED\s+|FOREIGN\s+)?\w+\s+(?:IF\s+EXISTS\s+)?[^,(]*(?:\([^)]*\))?\s*(?:RESTRICT)?$(?<!CASCADE)", RegexOptions.IgnoreCase)]
    private static partial Regex DropEnd();
    [GeneratedRegex(@"\bRENAME\b|\bSET\s+SCHEMA\b|\bDROP\b.*\bCASCADE$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Moves();
    [GeneratedRegex(@"\bFROM\s+STDIN\b", RegexOptions.IgnoreCase)]
    private static partial Regex FromFile();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex("^" + Ident + "|(?<=^')" + Ident)]
    private static partial Regex First();
    [GeneratedRegex(@"^(?:(?<action>CREATE)\s+(?<replace>OR\s+REPLACE\s+)?(?:(?:UNLOGGED|RECURSIVE|TRUSTED|FOREIGN(?=\s+TABLE))\s+)*(?<kind>TABLE|MATERIALIZED\s+VIEW|VIEW|SEQUENCE|FUNCTION|PROCEDURE|AGGREGATE|TYPE|DOMAIN|SCHEMA|EXTENSION)\s+(?<exists>IF\s+NOT\s+EXISTS\s+)?" +
        @"|(?<action>DROP)\s+(?<kind>TABLE|MATERIALIZED\s+VIEW|VIEW|SEQUENCE|FUNCTION|PROCEDURE|AGGREGATE|TYPE|DOMAIN|SCHEMA|EXTENSION)\s+(?:IF\s+EXISTS\s+)?" +
        @"|(?<action>ALTER)\s+(?:FOREIGN\s+)?(?<kind>TABLE)\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?" +
        @"|(?<action>COPY)\s+|(?<action>INSERT)\s+INTO\s+)" + Place, RegexOptions.IgnoreCase)]
    private static partial Regex Command();
    [GeneratedRegex(@"^CREATE\s+(?:OR\s+REPLACE\s+)?(?:CONSTRAINT\s+)?(?<kind>TRIGGER|POLICY)\s+(?<own>" + Ident + @")\s(?:[^""']|""[^""]*""|'[^']*')*?\bON\s+(?:ONLY\s+)?" + Place, RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OnTable();
    [GeneratedRegex(@"^(?:CREATE\s+(?:OR\s+REPLACE\s+)?(?:(?:UNIQUE\s+)?INDEX|RULE|STATISTICS|OPERATOR|CAST|COLLATION|CONVERSION|TEXT\s+SEARCH|TRANSFORM|PUBLICATION|EVENT\s+TRIGGER|FOREIGN\s+DATA\s+WRAPPER|(?:PROCEDURAL\s+)?LANGUAGE|TRIGGER)\b" +
        @"|ALTER\s+(?:SEQUENCE|VIEW|MATERIALIZED\s+VIEW|INDEX|TYPE|DOMAIN|FUNCTION|PROCEDURE|STATISTICS|OPERATOR|PUBLICATION|EVENT\s+TRIGGER|TEXT\s+SEARCH)\b(?!.*(?:\bRENAME\b|\bSET\s+SCHEMA\b))" +
        @"|DROP\s+(?:INDEX|TRIGGER|POLICY|RULE|STATISTICS|OPERATOR|CAST|COLLATION|TEXT\s+SEARCH|PUBLICATION|EVENT\s+TRIGGER)\b(?!.*\bCASCADE\b)" +
        @"|REFRESH\s+MATERIALIZED\s+VIEW\b)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Other();
}
