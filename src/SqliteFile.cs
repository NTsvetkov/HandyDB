using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Чете .sql файл за SQLite, също и от командата .dump. Коментарите в командите се пазят, защото SQLite ги помни в структурата.</summary>
internal sealed partial class SqliteFileReader(string path) : SqlFileReader(path)
{
    protected override bool StartsLineComment() => LooksAt("--");
    protected override bool StartsBlockComment() => LooksAt("/*");
    protected override string EncodingHint => Tr("Направи копието наново от Handy DB или с командата .dump.");

    protected override bool ReadStatement(StringBuilder text)
    {
        while (Has(1))
        {
            var special = Ahead.IndexOfAny("'\"`[;-/");
            Take(special < 0 ? Ahead.Length : special, text);
            if (special < 0)
                continue;
            switch (Current)
            {
                case '\'' or '"' or '`' or '[':
                    // Удвоената кавичка просто започва нов низ веднага след стария.
                    ReadUntil(Current == '[' ? ']' : Current, text);
                    break;
                case ';' when !InsideTrigger(text):
                    Take();
                    return true;
                case '-' when StartsLineComment():
                    text.Append(ReadLine(keepEnd: true));
                    break;
                case '/' when StartsBlockComment():
                    var line = Line;
                    Take(2, text);
                    while (!LooksAt("*/"))
                        if (Has(1))
                            Take(1, text);
                        else
                            throw new FormatException(Tr($"Файлът е непълен: коментарът на ред {line} няма край."));
                    Take(2, text);
                    break;
                default:
                    Take(1, text);
                    break;
            }
        }
        return false;
    }

    private void ReadUntil(char close, StringBuilder text)
    {
        var line = Line;
        Take(1, text);
        while (Has(1))
        {
            var end = Ahead.IndexOf(close);
            Take(end < 0 ? Ahead.Length : end + 1, text);
            if (end >= 0)
                return;
        }
        throw new FormatException(Tr($"Файлът е непълен: текстът, който започва на ред {line}, няма край."));
    }

    // Командите в тригера завършват с точка и запетая, а самият той с END след последната от тях.
    private static bool InsideTrigger(StringBuilder text)
    {
        if (!Trigger().IsMatch(text.ToString(0, Math.Min(text.Length, 200))))
            return false;
        var sql = text.ToString();
        var tokens = SqlText.Tokenize(sql, out _, SqlDialect.Sqlite).Where(token => token.Kind != SqlTokenKind.Comment).TakeLast(2).ToArray();
        return !(tokens is [var before, var last] && sql[before.Start] == ';' && sql.AsSpan(last.Start, last.Length).Equals("END", StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"^\s*CREATE\s+(?:TEMP(?:ORARY)?\s+)?TRIGGER\b", RegexOptions.IgnoreCase)]
    private static partial Regex Trigger();
}

/// <param name="Version">Команда, която важи само за цял празен файл, например номерът на версията.</param>
internal sealed record SqliteFileCommand(FileAction Action, string Kind = "", string Name = "", bool Tolerant = false, bool Version = false);

/// <summary>Съдържанието на файл за SQLite.</summary>
internal sealed partial class SqliteFile : SqlFile
{
    public new const string Header = "-- Handy DB: копие за SQLite 1";
    private const string Ident = """(?:"(?:[^"]|"")+"|`(?:[^`]|``)+`|\[[^\]]+\]|'(?:[^']|'')+'|[\p{L}_][\p{L}\p{N}_$]*)""";

    private SqliteFile(string path) : base(path) { }

    /// <summary>Виртуалните таблици във файла. Служебните им таблици идват с тях и не се показват отделно.</summary>
    public IEnumerable<string> Virtual => Objects.Where(item => item.Created == "VIRTUAL TABLE").Select(item => item.Name);

    /// <summary>Таблици с DELETE без условие. При IF NOT EXISTS може да са останали от получателя.</summary>
    public HashSet<string> Cleared { get; } = new(StringComparer.OrdinalIgnoreCase);

    public new static SqliteFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token)
    {
        using (var start = File.OpenRead(path))
        {
            var mark = new byte[15];
            if (start.ReadAtLeast(mark, 15, throwOnEndOfStream: false) == 15 && Encoding.ASCII.GetString(mark) == "SQLite format 3")
                throw new FormatException(Tr("Това е самата база, а не .sql копие. Отвори я от „Нова връзка“."));
        }
        var file = new SqliteFile(path);
        Dictionary<string, SqlFileObject> objects = new(StringComparer.OrdinalIgnoreCase);
        using var reader = new SqliteFileReader(path);
        while (reader.Next() is { } statement)
        {
            token.ThrowIfCancellationRequested();
            if (!statement.Terminated)
                throw new FormatException(Tr($"Файлът е непълен: командата на ред {statement.Line} не е завършена."));
            file.Statements++;
            file.Add(Read(statement), statement, objects);
            if (file.Statements % 5000 == 0)
                progress.Report(new(Tr("Проверка на файла…"), reader.Fraction));
        }
        if (reader.HasHeader && !reader.HasFooter)
            throw new FormatException(Tr("Файлът е непълен: краят на копието липсва."));
        if (file.Objects.Count == 0)
            throw new FormatException(Tr("Във файла няма таблици или други обекти за връщане."));
        return file;
    }

    private void Add(SqliteFileCommand command, SqlFileStatement statement, Dictionary<string, SqlFileObject> objects)
    {
        if (command.Action is not (FileAction.Create or FileAction.Drop or FileAction.Alter or FileAction.Insert or FileAction.Rows))
            return;
        var group = command.Kind is "INDEX" or "TRIGGER" ? command.Kind : "TABLE";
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
                item.Tolerant |= item.Created is null && command.Tolerant;
                item.Created ??= command.Kind;
                break;
            // Изпразва се само таблица от същия файл.
            case FileAction.Rows when item.Created is null:
                throw Refuse(statement, Tr("командата изтрива редове от таблица, която не е от файла"));
            case FileAction.Rows:
                Cleared.Add(command.Name);
                break;
            case FileAction.Insert or FileAction.Alter:
                item.HasRows = true;
                break;
        }
    }

    /// <summary>Разпознава командата. Отказва всичко, което би пипнало друг файл или не е част от копие.</summary>
    public static SqliteFileCommand Read(SqlFileStatement statement)
    {
        var head = statement.Text.Length > 4000 ? statement.Text[..4000] : statement.Text;
        if (Version().IsMatch(head))
            return new(FileAction.Run, Version: true);
        if (Session().IsMatch(head))
            return new(FileAction.Skip);
        if (Writable().IsMatch(head))
            throw Refuse(statement, Tr("командата .dump записва виртуалните таблици направо в схемата, а това не се поддържа. Направи копието от Handy DB"));
        if (Rollback().IsMatch(head))
            throw Refuse(statement, Tr("копието е било прекъснато от грешка и не е пълно"));
        if (Counter().Match(head) is { Success: true } counter)
            return counter.Groups["name"].Success ? new(FileAction.Path, Name: counter.Groups["name"].Value.Replace("''", "'")) : new(FileAction.Skip);
        if (Command().Match(head) is not { Success: true } match)
            throw Refuse(statement, head.Contains("/*!") || head.StartsWith("SET ", StringComparison.OrdinalIgnoreCase) || head.StartsWith("COPY ", StringComparison.OrdinalIgnoreCase)
                ? Tr("файлът изглежда е за MySQL или PostgreSQL, а връзката е към SQLite") : Tr("тази команда не се поддържа при връщане"));
        if (match.Groups["schema"].Success && !Unquote(match.Groups["schema"].Value).Equals("main", StringComparison.OrdinalIgnoreCase))
            throw Refuse(statement, Tr("командата посочва друга база"));
        if (MySqlTable().IsMatch(head))
            throw Refuse(statement, Tr("файлът изглежда е за MySQL, а връзката е към SQLite"));
        var action = match.Groups["action"].Value.ToUpperInvariant();
        var kind = match.Groups["kind"].Success ? Spaces().Replace(match.Groups["kind"].Value.ToUpperInvariant(), " ") : "TABLE";
        var rest = head[match.Length..];
        if (action is "DROP" or "DELETE" && rest.Trim().Length > 0 || action == "ALTER" && Rename().IsMatch(rest))
            throw Refuse(statement, Tr("тази команда не се поддържа при връщане"));
        return new(action switch
        {
            "CREATE" => FileAction.Create, "DROP" => FileAction.Drop, "ALTER" => FileAction.Alter, "DELETE" => FileAction.Rows, _ => FileAction.Insert
        }, kind, Unquote(match.Groups["name"].Value), match.Groups["exists"].Success);
    }

    private static string Unquote(string name) => name[0] switch
    {
        '[' => name[1..^1], '"' or '`' or '\'' => name[1..^1].Replace(new string(name[0], 2), name[..1]), _ => name
    };

    [GeneratedRegex(@"^PRAGMA\s+(?:user_version|application_id)\s*=\s*-?\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex Version();
    [GeneratedRegex(@"^(?:PRAGMA\s+(?!writable_schema)|(?:BEGIN|COMMIT|END)\b[^;]*$|ANALYZE\b|(?:INSERT\s+INTO|DELETE\s+FROM|DROP\s+TABLE)\s+[""'\[`]?sqlite_stat)", RegexOptions.IgnoreCase)]
    private static partial Regex Session();
    [GeneratedRegex(@"^(?:PRAGMA\s+writable_schema|\w+\s+(?:INTO|FROM)\s+[""'\[`]?sqlite_(?:schema|master))", RegexOptions.IgnoreCase)]
    private static partial Regex Writable();
    [GeneratedRegex(@"^ROLLBACK\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rollback();
    // DELETE без условие от .dump би забравило номерата и на другите таблици, затова се пропуска.
    [GeneratedRegex(@"^(?:DELETE\s+FROM\s+""?sqlite_sequence""?|INSERT\s+INTO\s+""?sqlite_sequence""?\s*(?:\(\s*name\s*,\s*seq\s*\))?\s*VALUES\s*\(\s*'(?<name>(?:[^']|'')*)'\s*,\s*-?\d+\s*\))$", RegexOptions.IgnoreCase)]
    private static partial Regex Counter();
    [GeneratedRegex(@"\bRENAME\s+TO\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rename();
    [GeneratedRegex(@"\)\s*ENGINE\s*=\s*\w+|\bAUTO_INCREMENT\b(?=[^']*$)", RegexOptions.IgnoreCase)]
    private static partial Regex MySqlTable();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"^(?:(?<action>CREATE)\s+(?:UNIQUE\s+(?=INDEX))?(?<kind>TABLE|VIEW|INDEX|TRIGGER|VIRTUAL\s+TABLE)\s+(?<exists>IF\s+NOT\s+EXISTS\s+)?" +
        @"|(?<action>DROP)\s+(?<kind>TABLE|VIEW|INDEX|TRIGGER)\s+(?:IF\s+EXISTS\s+)?|(?<action>ALTER)\s+TABLE\s+|(?<action>DELETE)\s+FROM\s+" +
        @"|(?<action>INSERT|REPLACE)\s+(?:OR\s+\w+\s+)?INTO\s+)(?:(?<schema>" + Ident + @")\s*\.\s*)?(?<name>" + Ident + ")", RegexOptions.IgnoreCase)]
    private static partial Regex Command();
}
