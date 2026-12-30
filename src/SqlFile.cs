using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Terminated е false, когато файлът свършва, без командата да е завършена.</summary>
internal readonly record struct SqlFileStatement(string Text, int Line, bool Terminated);

/// <summary>Чете .sql файл команда по команда, без да го зарежда целия. Разбира и файлове от mysqldump и phpMyAdmin.</summary>
internal class SqlFileReader(string path) : IDisposable
{
    private readonly StreamReader reader = Open(path);

    // При автоматично разпознаване на BOM StreamReader сменя и строгия декодер.
    // Избираме го сами, за да не попадне подменен текст в базата.
    private static StreamReader Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        try
        {
            Span<byte> start = stackalloc byte[4];
            var count = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            stream.Position = 0;
            Encoding encoding = start[..count] switch
            {
                [0xff, 0xfe, 0, 0] => new UTF32Encoding(false, true, true),
                [0, 0, 0xfe, 0xff] => new UTF32Encoding(true, true, true),
                [0xff, 0xfe, ..] => new UnicodeEncoding(false, true, true),
                [0xfe, 0xff, ..] => new UnicodeEncoding(true, true, true),
                _ => new UTF8Encoding(true, true)
            };
            return new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private char[] buffer = new char[1 << 16];
    private int at, end;
    private string delimiter = ";";

    public int Line { get; private set; } = 1;
    public double Fraction => reader.BaseStream.Length == 0 ? 1 : (double)reader.BaseStream.Position / reader.BaseStream.Length;

    /// <summary>Последният прочетен коментар на Handy DB и подредбата на базата, ако ги има.</summary>
    public bool HasHeader { get; private set; }
    public bool HasFooter { get; private set; }
    public string Collation { get; private set; } = "";

    public void Dispose() => reader.Dispose();

    protected ReadOnlySpan<char> Ahead => buffer.AsSpan(at, end - at);
    protected char Current => buffer[at];
    protected virtual string EncodingHint => Tr("При mysqldump помага --hex-blob --default-character-set=utf8mb4.");

    public virtual SqlFileStatement? Next()
    {
        while (SkipBlank())
        {
            if (LooksAt("DELIMITER", ignoreCase: true) && at + 9 < end && buffer[at + 9] is ' ' or '\t')
            {
                var value = ReadLine()[9..].Trim();
                delimiter = value.Length > 0 ? value : throw new FormatException(Tr($"Ред {Line - 1}: след DELIMITER няма знак."));
                continue;
            }
            var line = Line;
            var text = new StringBuilder();
            var terminated = delimiter == ";" ? ReadStatement(text) : ReadBody(text);
            var sql = text.ToString().Trim();
            if (sql.Length > 0)
                return new SqlFileStatement(sql, line, terminated);
        }
        return null;
    }

    /// <summary>Прескача празното място и обикновените коментари между командите.</summary>
    protected bool SkipBlank()
    {
        while (Has(1))
        {
            if (char.IsWhiteSpace(buffer[at]))
                Take();
            else if (StartsLineComment())
                Note(ReadLine());
            // /*!999999 и /*M!999999 не се изпълняват от никой сървър. MariaDB започва с него файловете си.
            else if (LooksAt("/*!999999") || LooksAt("/*M!999999") || StartsBlockComment())
                SkipBlockComment();
            else
                return true;
        }
        return false;
    }

    /// <summary>Познава коментарите, които Handy DB оставя във файла.</summary>
    protected void Note(string line)
    {
        var comment = line.TrimEnd();
        HasHeader |= comment is SqlFile.Header or PostgresFile.Header or SqliteFile.Header or SqlServerFile.Header or FirebirdFile.Header;
        HasFooter |= comment == SqlFile.Footer;
        if (comment.StartsWith(SqlFile.CollationPrefix, StringComparison.Ordinal))
            Collation = comment[SqlFile.CollationPrefix.Length..].Trim();
    }

    protected virtual bool ReadStatement(StringBuilder text)
    {
        while (Has(1))
        {
            var special = buffer.AsSpan(at, end - at).IndexOfAny("'\"`;#-/");
            Take(special < 0 ? end - at : special, text);
            if (special < 0)
                continue;
            var c = buffer[at];
            if (c is '\'' or '"' or '`')
                ReadQuoted(c, text);
            else if (c == ';')
            {
                Take();
                return true;
            }
            else if (StartsLineComment())
            {
                ReadLine();
                text.Append('\n');
            }
            else if (StartsBlockComment())
            {
                SkipBlockComment();
                text.Append(' ');
            }
            else
                Take(1, text);
        }
        return false;
    }

    /// <summary>Тяло на процедура или тригер: до ред, който завършва с разделителя.</summary>
    private bool ReadBody(StringBuilder text)
    {
        while (Has(1))
        {
            var line = ReadLine(keepEnd: true);
            var trimmed = line.TrimEnd();
            if (trimmed.EndsWith(delimiter, StringComparison.Ordinal))
            {
                text.Append(trimmed[..^delimiter.Length]);
                return true;
            }
            text.Append(line);
        }
        return false;
    }

    private void ReadQuoted(char quote, StringBuilder text)
    {
        var line = Line;
        Take(1, text);
        while (Has(1))
        {
            var special = buffer.AsSpan(at, end - at).IndexOfAny(quote, quote == '`' ? quote : '\\');
            Take(special < 0 ? end - at : special, text);
            if (special < 0)
                continue;
            if (buffer[at] == quote)
            {
                Take(1, text);
                return;
            }
            if (!Has(2))
                break;
            Take(2, text);
        }
        throw new FormatException(Tr($"Файлът е непълен: текстът, който започва на ред {line}, няма край."));
    }

    protected virtual bool StartsLineComment() => buffer[at] == '#' ||
        LooksAt("--") && (!Has(3) || char.IsWhiteSpace(buffer[at + 2]));

    protected virtual bool StartsBlockComment() => LooksAt("/*") && !LooksAt("/*!") && !LooksAt("/*M!");

    protected virtual void SkipBlockComment()
    {
        var line = Line;
        Take(2);
        while (Has(2))
        {
            if (LooksAt("*/"))
            {
                Take(2);
                return;
            }
            Take();
        }
        throw new FormatException(Tr($"Файлът е непълен: коментарът на ред {line} няма край."));
    }

    protected string ReadLine(bool keepEnd = false)
    {
        var line = new StringBuilder();
        while (Has(1))
        {
            var found = buffer.AsSpan(at, end - at).IndexOf('\n');
            Take(found < 0 ? end - at : found, line);
            if (found < 0)
                continue;
            Take(1, keepEnd ? line : null);
            break;
        }
        return line.ToString();
    }

    protected bool LooksAt(string value, bool ignoreCase = false) => Has(value.Length) &&
        buffer.AsSpan(at, value.Length).Equals(value, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    protected void Take(int count = 1, StringBuilder? target = null)
    {
        var taken = buffer.AsSpan(at, count);
        Line += taken.Count('\n');
        target?.Append(taken);
        at += count;
    }

    /// <summary>Осигурява поне толкова знаци напред, ако файлът ги има.</summary>
    protected bool Has(int count)
    {
        while (end - at < count)
        {
            if (at > 0)
            {
                Array.Copy(buffer, at, buffer, 0, end - at);
                end -= at;
                at = 0;
            }
            int read;
            try
            {
                read = reader.Read(buffer, end, buffer.Length - end);
            }
            catch (DecoderFallbackException)
            {
                throw new FormatException(Tr($"След ред {Line} има невалиден текст за {reader.CurrentEncoding.WebName}. Файлът е с друга кодировка или съдържа двоични данни " +
                    $"в суров вид. ") + EncodingHint);
            }
            if (read == 0)
                return false;
            end += read;
        }
        return true;
    }
}

/// <summary>Таблица, изглед, тригер, процедура или функция, които файлът създава, маха или попълва.</summary>
internal sealed class SqlFileObject(string kind, string name)
{
    public string Kind => kind;
    public string Name => name;
    public HashSet<string> DroppedFirst { get; } = [];
    public string? Created { get; set; }
    public bool Tolerant { get; set; }
    public bool HasRows { get; set; }
}

/// <summary>Съдържанието на файла, прочетено изцяло, преди нещо да се изпълни.</summary>
internal partial class SqlFile
{
    public const string Header = "-- Handy DB: копие 1";
    public const string Footer = "-- Handy DB: край на копието";
    public const string CollationPrefix = "-- Подредба на базата: ";
    private const string Ident = @"(?:`(?:[^`]|``)+`|[\w$]+)";

    public string Path { get; }
    public long Length { get; }
    public DateTime Modified { get; }
    public string Collation { get; protected set; } = "";
    public int LargestStatement { get; private set; }
    public int LargestLine { get; private set; }
    public int Statements { get; protected set; }

    /// <summary>Подредбите, които командите посочват, и редът на първото им споменаване.</summary>
    public Dictionary<string, int> Collations { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Таблиците и изгледите са с общи имена, затова видът им е TABLE и при двете.</summary>
    public List<SqlFileObject> Objects { get; } = [];

    protected SqlFile(string path)
    {
        var info = new FileInfo(path);
        (Path, Length, Modified) = (path, info.Length, info.LastWriteTimeUtc);
    }

    public bool IsSame()
    {
        var info = new FileInfo(Path);
        return info.Exists && info.Length == Length && info.LastWriteTimeUtc == Modified;
    }

    /// <summary>Проверява всяка команда. Отказва файл, който би пипнал нещо извън избраната база.</summary>
    public static SqlFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var file = new SqlFile(path);
        Dictionary<(string, string), SqlFileObject> objects = [];
        using var reader = new SqlFileReader(path);
        while (reader.Next() is { } statement)
        {
            token.ThrowIfCancellationRequested();
            if (!statement.Terminated)
                throw new FormatException(Tr($"Файлът е непълен: командата на ред {statement.Line} не е завършена."));
            file.Statements++;
            var size = Encoding.UTF8.GetByteCount(statement.Text);
            if (size > file.LargestStatement)
                (file.LargestStatement, file.LargestLine) = (size, statement.Line);
            file.Read(statement, objects);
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

    /// <summary>Таблицата или друг обект, за който се отнася командата. Null при настройка на сесията.</summary>
    public static (string Action, string Kind, string Name, string Head)? Target(SqlFileStatement statement)
    {
        var head = Unwrap(statement.Text);
        if (Session().IsMatch(head))
        {
            if (Global().Match(Quoted().Replace(head, "''")) is { Success: true } global)
                throw Refuse(statement, Tr($"{global.Value.ToUpperInvariant()} променя настройка на целия сървър"));
            return null;
        }
        var match = Command().Match(head);
        if (!match.Success)
            throw Refuse(statement, Tr("тази команда не се поддържа при връщане"));
        if (match.Groups["dot"].Success)
            throw Refuse(statement, Tr("командата посочва база по име и може да пише извън избраната"));
        var action = match.Groups["action"].Value.ToUpperInvariant();
        var kind = match.Groups["kind"].Success ? match.Groups["kind"].Value.ToUpperInvariant() : "TABLE";
        if (action == "DROP" && !DropEnd().IsMatch(head[match.Length..]) ||
            action == "ALTER" && Rename().IsMatch(Quoted().Replace(head, "''")))
            throw Refuse(statement, Tr("тази команда не се поддържа при връщане"));
        var name = match.Groups["name"].Value;
        return (action, kind, name[0] == '`' ? name[1..^1].Replace("``", "`") : name, head);
    }

    private void Read(SqlFileStatement statement, Dictionary<(string, string), SqlFileObject> objects)
    {
        var target = Target(statement);
        if (target?.Action is not ("INSERT" or "REPLACE"))
            foreach (Match match in CollationUse().Matches(statement.Text))
                if (match.Groups["name"] is { Success: true, Value: var used } && !used.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase))
                    Collations.TryAdd(used, statement.Line + statement.Text.AsSpan(0, match.Index).Count('\n'));
        if (target is not var (action, kind, name, head))
            return;
        var group = kind is "VIEW" ? "TABLE" : kind;
        if (!objects.TryGetValue((group, name), out var item))
        {
            objects[(group, name)] = item = new SqlFileObject(group, name);
            Objects.Add(item);
        }
        switch (action)
        {
            case "DROP" when item.Created is null:
                item.DroppedFirst.Add(kind);
                break;
            case "CREATE":
                item.Tolerant |= item.Created is null && Existing().IsMatch(head);
                item.Created = kind;
                break;
            case "INSERT" or "REPLACE" or "ALTER":
                item.HasRows = true;
                break;
        }
    }

    // Командите за определена версия са в /*!50003 … */. Значение има съдържанието им.
    private static string Unwrap(string sql)
    {
        var head = sql.Length > 4000 ? sql[..4000] : sql;
        return Versioned().Replace(head, " ").Trim();
    }

    protected static FormatException Refuse(SqlFileStatement statement, string reason)
    {
        var text = statement.Text.ReplaceLineEndings(" ");
        return new FormatException(Tr($"Ред {statement.Line}: {reason}. Нищо не е изпълнено.\n{(text.Length > 160 ? text[..160] + "…" : text)}"));
    }

    [GeneratedRegex(@"/\*M?!\d*|\*/")]
    private static partial Regex Versioned();
    [GeneratedRegex(@"^(?:SET\s|(?:UN)?LOCK\s+TABLES\b|START\s+TRANSACTION\b|BEGIN$|COMMIT\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Session();
    [GeneratedRegex(@"\b(?:GLOBAL|PERSIST|PERSIST_ONLY|PASSWORD|ROLE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Global();
    [GeneratedRegex(@"'(?:[^'\\]|\\.|'')*'?|`[^`]*`?|""(?:[^""\\]|\\.)*""?", RegexOptions.Singleline)]
    private static partial Regex Quoted();
    // Текстовете, имената и коментарите се прескачат цели, за да не се вземе дума от тях за подредба.
    [GeneratedRegex(@"\b(?:COLLATE\s*=?|COLLATION_CONNECTION\s*:?=)\s*['""`]?(?<name>[a-z]\w*)|'(?:[^'\\]|\\.)*'|`[^`]*`|""(?:[^""\\]|\\.)*""|" +
        @"--\s[^\n]*|\#[^\n]*|/\*(?!M?!).*?\*/", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CollationUse();
    [GeneratedRegex(@"^\s*(?:RESTRICT|CASCADE)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DropEnd();
    [GeneratedRegex(@"\b(?:RENAME(?!\s+(?:COLUMN|INDEX|KEY)\b)|EXCHANGE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rename();
    [GeneratedRegex(@"^CREATE\s+(?:OR\s+REPLACE\b|[^(]*?\bIF\s+NOT\s+EXISTS\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Existing();
    [GeneratedRegex(
        @"^(?:(?<action>CREATE)\s+(?:(?:OR\s+REPLACE|AGGREGATE|UNIQUE|FULLTEXT|SPATIAL|ALGORITHM\s*=\s*\w+|SQL\s+SECURITY\s+\w+|" +
        @"DEFINER\s*=\s*(?:`[^`]*`|'[^']*'|\w+)(?:\s*@\s*(?:`[^`]*`|'[^']*'|[\w.%-]+)|\s*\(\s*\))?)\s+)*" +
        @"(?<kind>TABLE|VIEW|TRIGGER|PROCEDURE|FUNCTION)\s+(?:IF\s+NOT\s+EXISTS\s+)?" +
        @"|(?<action>DROP)\s+(?<kind>TABLE|VIEW|TRIGGER|PROCEDURE|FUNCTION)\s+(?:IF\s+EXISTS\s+)?" +
        @"|(?<action>ALTER)\s+(?:IGNORE\s+)?TABLE\s+" +
        @"|(?<action>INSERT|REPLACE)\s+(?:(?:LOW_PRIORITY|DELAYED|HIGH_PRIORITY|IGNORE)\s+)*(?:INTO\s+)?" +
        @")(?<name>" + Ident + @")(?<dot>\s*\.)?", RegexOptions.IgnoreCase)]
    private static partial Regex Command();
}
