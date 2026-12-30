using System.Globalization;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>
/// Заявките за запис в SQLite. Там типът на колоната е само предпочитание и всяка стойност носи свой вид, затова видът се избира тук:
/// числата се подават като числа, а останалото като текст.
/// </summary>
internal static partial class SqliteRowWriter
{
    // Стойности на SqlColumn.Extra.
    public static readonly string Computed = Tr("изчислена");
    public static readonly string ServerKey = Tr("номер от SQLite");
    public static readonly string HiddenKey = Tr("скрит номер на реда");
    public static readonly string HasDefault = Tr("стойност по подразбиране");

    // Двоичните данни се виждат само като размер.
    public static bool IsComparable(SqlColumn column) => !column.Type.Contains("BLOB", StringComparison.OrdinalIgnoreCase);

    public static bool CanWrite(SqlColumn column) => IsComparable(column) && column.Extra != Computed && column.Extra != ServerKey && column.Extra != HiddenKey;

    public static SqlStatement Save(SqlTable table, SqlColumn[] columns, DemoRow row)
    {
        var changed = row.Changes.Keys.Order().ToArray();
        if (changed.Any(i => !CanWrite(columns[i]) || columns[i].Primary && !row.IsNew))
            throw new InvalidOperationException(Tr("Тази колона не може да се променя."));
        // Двоична стойност може да има във всяка колона, а на екрана от нея е само размерът.
        if (changed.FirstOrDefault(i => !row.IsNew && IsBinary(row.Values[i]) || IsBinary(row.Changes[i]), -1) is var binary and >= 0)
            throw new InvalidOperationException(Tr($"В {columns[binary].Name} има двоични данни, които не могат да се променят или копират оттук."));

        Dictionary<string, object?> parameters = [];
        foreach (var i in changed)
            parameters.Add($"@new{i}", Value(columns[i], row.Changes[i]));

        if (!row.IsNew)
        {
            var assignments = string.Join(", ", changed.Select(i => $"{Name(columns[i])} = @new{i}"));
            return Statement($"UPDATE {Name(table)} SET {assignments}\nWHERE {Original(columns, row, parameters)}", parameters);
        }

        if (columns.Where((column, i) => column.Primary && column.Extra.Length == 0 && row.Changes.GetValueOrDefault(i) is null).Any())
            throw new InvalidOperationException(Tr("Попълни всички части на първичния ключ."));
        return Statement($"INSERT INTO {Name(table)} " + (changed.Length == 0 ? "DEFAULT VALUES"
            : $"({string.Join(", ", changed.Select(i => Name(columns[i])))})\nVALUES ({string.Join(", ", changed.Select(i => $"@new{i}"))})"), parameters);
    }

    public static SqlStatement Delete(SqlTable table, SqlColumn[] columns, DemoRow row)
    {
        Dictionary<string, object?> parameters = [];
        return Statement($"DELETE FROM {Name(table)}\nWHERE {Original(columns, row, parameters)}", parameters);
    }

    private static SqlStatement Statement(string text, Dictionary<string, object?> parameters) =>
        new(text, parameters) { BackslashEscapes = false };

    // Редът се намира по ключа, а останалите условия спират записа, ако друг го е променил междувременно.
    private static string Original(SqlColumn[] columns, DemoRow row, Dictionary<string, object?> parameters)
    {
        List<string> conditions = [];
        foreach (var i in Enumerable.Range(0, columns.Length).OrderBy(i => !columns[i].Primary))
        {
            var (column, field) = (columns[i], Name(columns[i]));
            if (row.Values[i] is not { } original)
            {
                if (column.Primary)
                    throw MissingKey();
                conditions.Add($"{field} IS NULL");
                continue;
            }
            var parameter = $"@old{i}";
            var value = column.Primary ? KeyValue(original) : StoredValue(original);
            parameters.Add(parameter, value);
            if (IsBinary(original))
                conditions.Add($"CASE typeof({field}) WHEN 'blob' THEN '[' || length({field}) || ' bytes]' ELSE CAST({field} AS TEXT) END = {parameter} COLLATE BINARY");
            else
                conditions.Add(Matches(field, parameter, value));
        }
        return string.Join("\n  AND ", conditions);
    }

    // В обикновена таблица SQLite допуска няколко еднакви ключа с NULL. Размерът на двоична стойност също не е ключ.
    public static InvalidOperationException MissingKey() => new(Tr("Ключ с NULL или с двоична стойност не може да посочи еднозначно реда."));

    public static object KeyValue(string text) => IsBinary(text) ? throw MissingKey() : StoredValue(text);

    private static object StoredValue(string text) => ReadAsText.TryGetValue(text, out _) ? text : text switch
    {
        "Inf" => double.PositiveInfinity,
        "-Inf" => double.NegativeInfinity,
        _ => StoredNumber(text) ?? text
    };

    private static string StorageType(object value) => value switch { long => "integer", double => "real", _ => "text" };

    // При запис и изтриване NOCASE не бива да скрива чужда промяна.
    private static string Matches(string field, string parameter, object value) =>
        $"typeof({field}) = '{StorageType(value)}' AND {field} = {parameter} COLLATE BINARY";

    private static object? Value(SqlColumn column, string? value) => value is null ? null
        : SqliteBrowser.IsNumeric(column.Type) ? Number(value) ??
            throw new FormatException(Tr($"Невалидна числова стойност за {column.Name}. Десетичният знак е „{NumberText.Separator}“."))
        // В колона без тип 007 остава текст, а 7 е число, освен ако точно тази стойност е прочетена от базата като текст.
        : SqliteBrowser.AffinityOf(column.Type) == Affinity.None && !ReadAsText.TryGetValue(value, out _) && StoredNumber(value) is { } number ? number : value;

    // Прочетените текстове, които изглеждат като числа. Сравнява се самият обект, затова написаното от човек никога не е тук.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, object> ReadAsText = [];

    /// <summary>Стойността е текст в базата и така се и копира, въпреки че на екрана не се различава от число.</summary>
    public static void RememberText(string value)
    {
        if (value is "Inf" or "-Inf" || StoredNumber(value) is not null)
            ReadAsText.AddOrUpdate(value, ReadAsText);
    }

    /// <summary>Цяло число, когато се побира, иначе дробно. Null, ако текстът не е число.</summary>
    public static object? Number(string value) => Parse(NumberText.Normalize(value).Trim());

    /// <summary>Числото, което на екрана се изписва точно с този текст.</summary>
    private static object? StoredNumber(string text) => Parse(text) switch
    {
        long whole when whole.ToString(CultureInfo.InvariantCulture) == text => whole,
        double real when SqliteBrowser.RealText(real) == text => real,
        _ => null
    };

    private static object? Parse(string text) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) ? whole
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real) ? real : null;

    private static bool IsBinary(string? value) => value is not null && Binary().IsMatch(value);

    private static string Name(SqlTable table) => $"{SqlDialect.Sqlite.Quote(table.Schema)}.{SqlDialect.Sqlite.Quote(table.Name)}";

    private static string Name(SqlColumn column) => SqlDialect.Sqlite.Quote(column.Name);

    [GeneratedRegex(@"^\[\d+ bytes\]$")]
    private static partial Regex Binary();
}
