using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Чете .sql файл за SQL Server, също и от „Generate Scripts“ в SQL Server Management Studio. Частите се делят с GO на отделен ред.</summary>
internal sealed partial class SqlServerFileReader(string path) : SqlFileReader(path)
{
    private readonly Queue<SqlFileStatement> ready = [];

    protected override string EncodingHint => Tr("Запиши го като Unicode или UTF-8 и опитай отново.");

    public override SqlFileStatement? Next()
    {
        while (ready.Count == 0)
        {
            if (!Has(1))
                return null;
            var line = Line;
            foreach (var (text, at) in SqlServerFile.Split(ReadPart(), line))
                ready.Enqueue(new SqlFileStatement(text, at, true));
        }
        return ready.Dequeue();
    }

    /// <summary>Текстът до следващото GO, което не е в низ или коментар.</summary>
    private string ReadPart()
    {
        var text = new StringBuilder();
        // Дотук на реда има само празно място.
        var fresh = true;
        while (Has(1))
        {
            if (fresh && IsGo())
            {
                ReadLine();
                break;
            }
            var c = Current;
            if (c is '\'' or '"' or '[')
                ReadUntil(c == '[' ? ']' : c, text);
            else if (LooksAt("--"))
            {
                var comment = ReadLine(keepEnd: true);
                Note(comment);
                text.Append(comment);
                fresh = true;
                continue;
            }
            else if (LooksAt("/*"))
                ReadComment(text);
            else
            {
                Take(1, text);
                fresh = c == '\n' || fresh && char.IsWhiteSpace(c);
                continue;
            }
            fresh = false;
        }
        return text.ToString();
    }

    private bool IsGo()
    {
        if (Current is not ('g' or 'G'))
            return false;
        Has(200);
        var line = Ahead[..Math.Min(200, Ahead.Length)];
        if (line.IndexOf('\n') is var end and >= 0)
            line = line[..end];
        if (Go().Match(line.ToString()) is not { Success: true } match)
            return false;
        if (match.Groups["count"].Success)
            throw new FormatException(Tr($"Ред {Line}: GO с брой повторения не се поддържа."));
        return true;
    }

    private void ReadUntil(char close, StringBuilder text)
    {
        var line = Line;
        Take(1, text);
        while (Has(1))
        {
            // Удвоеният знак просто започва нов низ веднага след стария.
            var end = Ahead.IndexOf(close);
            Take(end < 0 ? Ahead.Length : end + 1, text);
            if (end >= 0)
                return;
        }
        throw new FormatException(Tr($"Файлът е непълен: текстът, който започва на ред {line}, няма край."));
    }

    private void ReadComment(StringBuilder text)
    {
        var line = Line;
        var depth = 0;
        while (Has(2))
        {
            var change = LooksAt("/*") ? 1 : LooksAt("*/") ? -1 : 0;
            depth += change;
            Take(change == 0 ? 1 : 2, text);
            if (depth == 0)
                return;
        }
        throw new FormatException(Tr($"Файлът е непълен: коментарът на ред {line} няма край."));
    }

    [GeneratedRegex(@"^GO(?:\s+(?<count>\d+))?\s*;?\s*(?:--.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Go();
}

/// <summary>Съдържанието на файл за SQL Server. Имената в Objects са „схема.име“, а без схема се приема dbo.</summary>
internal sealed partial class SqlServerFile : SqlFile
{
    public new const string Header = "-- Handy DB: копие за SQL Server 1";
    private const string Ident = """(?:\[(?:[^\]]|\]\])+\]|"(?:[^"]|"")+"|[\p{L}_#][\p{L}\p{N}_@#$]*)""";
    private const string Place = $@"(?:(?<schema>{Ident})\s*\.\s*)?(?<name>{Ident})(?<more>\s*\.)?";

    // SQL Server не иска „;“ между командите, затова нова команда започва с някоя от тези думи.
    private static readonly HashSet<string> Starts = new((
        "ALTER BACKUP BEGIN BULK COMMIT CREATE DBCC DECLARE DELETE DENY DISABLE DROP ENABLE EXEC EXECUTE GRANT IF INSERT KILL MERGE PRINT RECONFIGURE " +
        "RESTORE REVOKE ROLLBACK SAVE SET SHUTDOWN TRUNCATE UPDATE USE WAITFOR WHILE").Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Тригерите, които файлът създава, като „схема.таблица.име“.</summary>
    public HashSet<string> Attached { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Файлът съдържа потребители и права, които не се прилагат.</summary>
    public bool HasOwners { get; private set; }

    private SqlServerFile(string path) : base(path) { }

    public new static SqlServerFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var file = new SqlServerFile(path);
        Dictionary<string, SqlFileObject> objects = new(StringComparer.OrdinalIgnoreCase);
        using var reader = new SqlServerFileReader(path);
        var database = "";
        while (reader.Next() is { } statement)
        {
            token.ThrowIfCancellationRequested();
            file.Statements++;
            var command = Read(statement);
            if (command.Kind == "DATABASE" && command.Name.Length > 0 && !command.Name.Equals("master", StringComparison.OrdinalIgnoreCase))
            {
                if (database.Length > 0 && !database.Equals(command.Name, StringComparison.OrdinalIgnoreCase))
                    throw Refuse(statement, Tr("файлът съдържа повече от една база. Направи копие на всяка поотделно"));
                database = command.Name;
            }
            file.Add(command, objects);
            if (file.Statements % 50 == 0)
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
        if (command.Kind == "TRIGGER" && command.Action == FileAction.Run)
            Attached.Add($"{command.Schema}.{command.Name}");
        if (command.Action is not (FileAction.Create or FileAction.Drop or FileAction.Alter or FileAction.Insert) || command.Kind == "SCHEMA")
            return;
        // Типовете са с отделни имена, а всичко останало е с общи.
        var group = command.Kind is "TYPE" or "XML SCHEMA COLLECTION" ? "TYPE" : "TABLE";
        var name = $"{command.Schema}.{command.Name}";
        if (!objects.TryGetValue($"{group} {name}", out var item))
        {
            objects[$"{group} {name}"] = item = new SqlFileObject(group, name);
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
            case FileAction.Insert:
                item.HasRows = true;
                break;
        }
    }

    /// <summary>Разделя текста между две GO на команди. Изглед, процедура, функция или тригер е винаги сам и остава цял.</summary>
    public static List<(string Text, int Line)> Split(string sql, int line)
    {
        if (Module().IsMatch(WithoutComments(sql, 4000)))
            return [(sql.Trim(), line + sql.AsSpan(0, sql.Length - sql.TrimStart().Length).Count('\n'))];
        var tokens = SqlText.Tokenize(sql, out _, SqlDialect.SqlServer);
        List<(string, int)> found = [];
        int? start = null;
        var (end, depth, counted) = (0, 0, 0);
        // body чака командата след IF или ELSE, а acted показва, че ALTER TABLE вече има действие.
        var (first, previous, body, acted, granted) = ("", "", false, false, false);
        foreach (var token in tokens)
        {
            if (token.Kind == SqlTokenKind.Comment)
                continue;
            var c = sql[token.Start];
            var word = token.Kind is SqlTokenKind.Word or SqlTokenKind.Keyword && previous != "." ? sql.Substring(token.Start, token.Length).ToUpperInvariant() : "";
            if (depth == 0 && c == ';')
            {
                Finish();
                continue;
            }
            if (depth == 0 && start is not null && Starts.Contains(word) && !Continues(word))
                Finish();
            if (start is null)
            {
                start = token.Start;
                (first, body, acted, granted) = (word, word == "IF", false, false);
            }
            else if (depth == 0 && word.Length > 0)
            {
                if (body && Starts.Contains(word))
                    (first, body, acted) = (word, false, false);
                else if (word == "ELSE")
                    body = true;
                acted |= word is "ADD" or "DROP" or "ALTER" or "SET" or "CHECK" or "NOCHECK" or "ENABLE" or "DISABLE" && token.Start != start && word != first;
                granted |= word is "TO" or "FROM";
            }
            depth += c == '(' ? 1 : c == ')' ? -1 : 0;
            previous = c == '.' && token.Length == 1 ? "." : word;
            end = token.End;
        }
        Finish();
        return found;

        bool Continues(string word) => body || previous == "ON" && word is "DELETE" or "UPDATE" || previous == "WITH" && word == "GRANT" || word == "SET" && previous is "DELETE" or "UPDATE" ||
            first == "ALTER" && !acted && word is "DROP" or "ALTER" or "SET" or "ENABLE" or "DISABLE" ||
            // DROP TABLE IF EXISTS
            word == "IF" && first == "DROP" && previous is "TABLE" or "VIEW" or "SEQUENCE" or "SYNONYM" or "FUNCTION" or "PROC" or "PROCEDURE" or "TYPE" or "INDEX" or "TRIGGER" ||
            first is "GRANT" or "DENY" or "REVOKE" && !granted;

        void Finish()
        {
            if (start is not { } from)
                return;
            line += sql.AsSpan(counted, from - counted).Count('\n');
            counted = from;
            found.Add((sql[from..end], line));
            start = null;
            previous = "";
        }
    }

    /// <summary>Разпознава командата. Отказва всичко, което би пипнало нещо извън базата или не е част от копие.</summary>
    public static FileCommand Read(SqlFileStatement statement)
    {
        var head = WithoutComments(statement.Text, 4000);
        if (Guarded().Match(head) is { Success: true } guard)
        {
            // IF … IS NULL EXEC(N'CREATE …') е начинът да се създаде нещо само ако го няма.
            var rest = head[guard.Length..];
            var loose = guard.Groups["not"].Success && rest.StartsWith("EXEC", StringComparison.OrdinalIgnoreCase);
            var parts = Quoted().Match(rest) is { Success: true } quoted ? Split(Text(quoted.Groups["text"].Value), 1).Select(part => part.Text).ToArray() : [Otherwise().Replace(rest, "")];
            var inner = parts.Select(part => Read(statement with { Text = part })).ToArray();
            if (inner is not [var command, ..] || command.Action is FileAction.Skip || inner.Skip(1).Any(other => other.Action != FileAction.Alter))
                throw Refuse(statement, Tr("тази команда не се поддържа при връщане"));
            return command.Action == FileAction.Create ? command with { Tolerant = true } : command with { Action = command.Action == FileAction.Alter ? FileAction.Run : command.Action, Loose = loose };
        }
        if (Session().Match(head) is { Success: true } session)
            return new(session.Groups["run"].Success ? FileAction.Run : FileAction.Skip, "SET");
        if (Use().Match(head) is { Success: true } use)
            return new(FileAction.Skip, "DATABASE", Name: Name(use.Groups["name"].Value));
        if (Owner().IsMatch(head))
            return new(FileAction.Skip, "OWNER");
        if (Number().IsMatch(head))
            return new(FileAction.Run, "NUMBER");
        if (Comment().IsMatch(head))
            return new(FileAction.Run, "COMMENT");
        if (Trigger().Match(head) is { Success: true } trigger)
            return new(FileAction.Run, "TRIGGER", Schema(trigger), $"{Name(trigger.Groups["name"].Value)}.{Name(trigger.Groups["own"].Value)}", Replaces: trigger.Groups["replace"].Success);
        if (Command().Match(head) is { Success: true } match)
        {
            var action = match.Groups["action"].Value.ToUpperInvariant();
            var kind = match.Groups["kind"].Success ? Spaces().Replace(match.Groups["kind"].Value.ToUpperInvariant(), " ") : "TABLE";
            var after = head[match.Length..];
            if (match.Groups["more"].Success)
                throw Refuse(statement, Tr("командата посочва база по име и може да пише извън избраната"));
            if (action == "DROP" && after.Trim().Length > 0)
                throw Refuse(statement, Tr("командата трие повече от един обект"));
            if (action == "INSERT" && !Values().IsMatch(after))
                throw Refuse(statement, Tr("INSERT се поддържа само с редове в самия файл"));
            if (action == "ALTER" && Moves().IsMatch(after))
                throw Refuse(statement, Tr("местене на данни не се поддържа при връщане"));
            return new(action switch { "CREATE" => FileAction.Create, "DROP" => FileAction.Drop, "ALTER" => FileAction.Alter, _ => FileAction.Insert },
                kind == "PROC" ? "PROCEDURE" : kind, kind == "SCHEMA" ? "" : Schema(match), Name(match.Groups["name"].Value), Replaces: match.Groups["replace"].Success);
        }
        if (Other().IsMatch(head))
            return new(FileAction.Run);
        throw Refuse(statement, head.Contains('`') || head.Contains("/*!") ? Tr("файлът изглежда е за MySQL, а връзката е към SQL Server") : Tr("тази команда не се поддържа при връщане"));

        static string Schema(Match match) => match.Groups["schema"].Success ? Name(match.Groups["schema"].Value) : "dbo";
        static string Text(string literal) => literal.Replace("\\' + N'", "\\").Replace("''", "'");
    }

    private static string Name(string text) => text[0] switch { '[' => text[1..^1].Replace("]]", "]"), '"' => text[1..^1].Replace("\"\"", "\""), _ => text };

    /// <summary>Началото на командата без коментарите в него.</summary>
    private static string WithoutComments(string sql, int length)
    {
        // Пред процедура понякога има дълго описание.
        var start = 0;
        while (true)
        {
            start += sql.AsSpan(start).Length - sql.AsSpan(start).TrimStart().Length;
            if (Blank().Match(sql, start) is not { Success: true } comment)
                break;
            start += comment.Length;
        }
        var head = sql.Length - start > length ? sql.Substring(start, length) : sql[start..];
        return Comments().Replace(head, match => match.Value[0] is '-' or '/' ? " " : match.Value);
    }

    [GeneratedRegex(@"\G(?:--[^\n]*(?:\n|$)|/\*[\s\S]*?\*/)")]
    private static partial Regex Blank();
    [GeneratedRegex(@"'(?:[^']|'')*'?|\[(?:[^\]]|\]\])*\]?|""(?:[^""]|"""")*""?|--[^\n]*|/\*[\s\S]*?(?:\*/|$)")]
    private static partial Regex Comments();
    [GeneratedRegex(@"^(?:CREATE(?:\s+OR\s+ALTER)?|ALTER)\s+(?:VIEW|PROC(?:EDURE)?|FUNCTION|TRIGGER)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Module();
    [GeneratedRegex(@"^IF\s+(?:(?:OBJECT_ID|TYPE_ID|SCHEMA_ID)\s*\(\s*N?'(?:[^']|'')*'\s*(?:,\s*N?'\w+'\s*)?\)\s+IS\s+(?<not>NOT\s+)?NULL" +
        @"|\(SELECT xml_collection_id FROM sys\.xml_schema_collections WHERE name = N'(?:[^']|'')*' AND schema_id = SCHEMA_ID\(N'(?:[^']|'')*'\)\) IS NULL" +
        @"|(?:NOT\s+)?EXISTS\s*\(\s*SELECT\b(?:[^()']|'(?:[^']|'')*'|\((?:[^()']|'(?:[^']|'')*')*\))*\))\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Guarded();
    [GeneratedRegex(@"^EXEC(?:UTE)?\s*\(\s*N?'(?<text>(?:[^']|''|(?<=\\)' \+ N')*)(?:'\s*\)(?:\s+ELSE\s+PRINT\s+N'(?:[^']|'')*')?\s*$|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Quoted();
    [GeneratedRegex(@"\s+ELSE\s+DBCC\s+CHECKIDENT\s*\([^()]*\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Otherwise();
    [GeneratedRegex(@"^(?:SET\s+(?:(?<run>(?:ANSI_NULLS|QUOTED_IDENTIFIER|ANSI_PADDING)\s+(?:ON|OFF)|IDENTITY_INSERT\s+\S.*?\s+(?:ON|OFF))|(?:XACT_ABORT|NOCOUNT|ANSI_WARNINGS|ANSI_NULL_DFLT_ON|ARITHABORT|CONCAT_NULL_YIELDS_NULL|NUMERIC_ROUNDABORT|NOEXEC)\s+(?:ON|OFF))" +
        @"|PRINT\s+N?'(?:[^']|'')*'|BEGIN\s+TRAN(?:SACTION)?|COMMIT(?:\s+TRAN(?:SACTION)?)?)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Session();
    [GeneratedRegex("^(?:USE|(?:CREATE|ALTER)\\s+DATABASE(?!\\s+SCOPED))\\s+(?<name>" + Ident + ")", RegexOptions.IgnoreCase)]
    private static partial Regex Use();
    [GeneratedRegex(@"^(?:GRANT|DENY|REVOKE|(?:CREATE|ALTER)\s+(?:USER|ROLE|LOGIN|APPLICATION\s+ROLE|SERVER\s+ROLE|AUTHORIZATION)|EXEC(?:UTE)?\s+(?:\[?sys\]?\.|\[?dbo\]?\.)?\[?sp_addrolemember)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Owner();
    [GeneratedRegex(@"^DBCC\s+CHECKIDENT\s*\(\s*N?'(?:[^']|'')*'\s*,\s*RESEED\s*,\s*-?\d+\s*\)(?:\s+WITH\s+NO_INFOMSGS)?$|^ALTER\s+SEQUENCE\s+" + Ident + @"(?:\s*\.\s*" + Ident + @")?\s+RESTART\s+WITH\s+-?\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex Number();
    [GeneratedRegex(@"^EXEC(?:UTE)?\s+(?:\[?sys\]?\.|\[?dbo\]?\.)?\[?sp_addextendedproperty\b", RegexOptions.IgnoreCase)]
    private static partial Regex Comment();
    [GeneratedRegex(@"^CREATE\s+(?<replace>OR\s+ALTER\s+)?TRIGGER\s+(?:" + Ident + @"\s*\.\s*)?(?<own>" + Ident + @")\s+ON\s+(?!(?:DATABASE|ALL\s+SERVER)\b)" + Place, RegexOptions.IgnoreCase)]
    private static partial Regex Trigger();
    [GeneratedRegex(@"^\s*(?:WITH\s*\([^()]*\)\s*)?(?:\((?:[^()\[\]""]|\[(?:[^\]]|\]\])*\]|""(?:[^""]|"""")*"")*(?:\)\s*(?:VALUES\b|SELECT\b|DEFAULT\s+VALUES\b)|$)|VALUES\b|SELECT\b|DEFAULT\s+VALUES\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Values();
    [GeneratedRegex(@"^\s*SWITCH\b", RegexOptions.IgnoreCase)]
    private static partial Regex Moves();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"^(?:(?<action>CREATE)\s+(?<replace>OR\s+ALTER\s+)?(?<kind>TABLE|VIEW|SEQUENCE|SYNONYM|FUNCTION|PROC(?:EDURE)?|TYPE|XML\s+SCHEMA\s+COLLECTION|SCHEMA)\s+" +
        @"|(?<action>DROP)\s+(?<kind>TABLE|VIEW|SEQUENCE|SYNONYM|FUNCTION|PROC(?:EDURE)?|TYPE)\s+(?:IF\s+EXISTS\s+)?" +
        @"|(?<action>ALTER)\s+(?<kind>TABLE)\s+|(?<action>INSERT)\s+(?:INTO\s+)?)" + Place, RegexOptions.IgnoreCase)]
    private static partial Regex Command();
    [GeneratedRegex(@"^(?:CREATE\s+(?:UNIQUE\s+)?(?:(?:CLUSTERED|NONCLUSTERED|PRIMARY\s+XML|XML|SPATIAL)\s+)?(?:COLUMNSTORE\s+)?INDEX\b|CREATE\s+STATISTICS\b|ALTER\s+INDEX\b.*\bDISABLE$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Other();
}
