using System.Globalization;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Заявките за запис в SQL Server. Стойностите се подават като текст, а сървърът ги чете като типа на колоната.</summary>
internal static partial class SqlServerRowWriter
{
    // Стойности на SqlColumn.Extra.
    public static readonly string Computed = Tr("изчислена");
    public static readonly string ServerKey = Tr("ключ от сървъра");
    public static readonly string HasDefault = Tr("стойност по подразбиране");

    // Двоичните данни се виждат само като размер, а при sql_variant не се вижда типът на стойността.
    public static bool IsComparable(SqlColumn column) => !SqlServerBrowser.IsBinary(column.Type) && column.Type != "sql_variant";

    // Текстът на geography и geometry е без координатната система (SRID) и записът би я сменил.
    public static bool CanWrite(SqlColumn column) => IsComparable(column) && column.Extra != Computed && column.Extra != ServerKey &&
        column.Type is not ("geography" or "geometry" or "clr");

    /// <param name="output">Частта OUTPUT, с която се взимат ключовете на записаните редове.</param>
    public static SqlStatement Save(SqlTable table, SqlColumn[] columns, DemoRow row, string output = "")
    {
        var changed = row.Changes.Keys.Order().ToArray();
        if (changed.Any(i => !CanWrite(columns[i]) || columns[i].Primary && !row.IsNew))
            throw new InvalidOperationException(Tr("Тази колона не може да се променя."));

        Dictionary<string, object?> parameters = [];
        foreach (var i in changed)
            parameters.Add($"@new{i}", Value(columns[i], row.Changes[i]));

        if (!row.IsNew)
        {
            var assignments = string.Join(", ", changed.Select(i => $"{Name(columns[i])} = @new{i}"));
            return Statement($"UPDATE {Name(table)} SET {assignments}{output}\nWHERE {Original(columns, row, parameters)}", parameters);
        }

        if (columns.Where((column, i) => column.Primary && column.Extra.Length == 0 && row.Changes.GetValueOrDefault(i) is null).Any())
            throw new InvalidOperationException(Tr("Попълни всички части на ключа."));
        return Statement($"INSERT INTO {Name(table)}" + (changed.Length == 0 ? $"{output} DEFAULT VALUES"
            : $" ({string.Join(", ", changed.Select(i => Name(columns[i])))}){output}\nVALUES ({string.Join(", ", changed.Select(i => $"@new{i}"))})"), parameters);
    }

    public static SqlStatement Delete(SqlTable table, SqlColumn[] columns, DemoRow row)
    {
        Dictionary<string, object?> parameters = [];
        return Statement($"DELETE FROM {Name(table)}\nWHERE {Original(columns, row, parameters)}", parameters);
    }

    private static SqlStatement Statement(string text, Dictionary<string, object?> parameters) =>
        new(text, parameters) { BackslashEscapes = false, UnicodePrefix = true };

    // Редът се намира по ключа, а останалите условия спират записа, ако друг го е променил междувременно.
    private static string Original(SqlColumn[] columns, DemoRow row, Dictionary<string, object?> parameters)
    {
        List<string> conditions = [];
        foreach (var i in Enumerable.Range(0, columns.Length).OrderBy(i => !columns[i].Primary))
        {
            var column = columns[i];
            // Изчислената стойност следва от другите колони, а може и да се сменя сама, както при GETDATE().
            if (!IsComparable(column) || column.Extra == Computed && !column.Primary)
                continue;
            var field = Name(column);
            if (row.Values[i] is not { } original)
            {
                conditions.Add($"{field} IS NULL");
                continue;
            }
            parameters.Add($"@old{i}", Value(column, original));
            var exact = ComparesExactly(column);
            if (column.Primary || exact)
                conditions.Add($"{field} = @old{i}");
            // Равенството при текста пропуска разлика в главни букви и интервали накрая, а xml и geography изобщо го нямат.
            if (!exact)
                conditions.Add($"CAST({SqlServerBrowser.AsText(column, field)} AS varbinary(max)) = CAST(CAST(@old{i} AS nvarchar(max)) AS varbinary(max))");
        }
        return string.Join("\n  AND ", conditions);
    }

    private static bool ComparesExactly(SqlColumn column) => SqlServerBrowser.IsNumeric(column.Type) || column.Type is "bit" or "uniqueidentifier" or
        "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "time" or "hierarchyid";

    public static object? Value(SqlColumn column, string? value)
    {
        if (value is null)
            return null;
        // Само с „T“ датата в datetime не зависи от езика на потребителя, също и ако показаната заявка се изпълни другаде.
        if (column.Type is "datetime" or "smalldatetime" && Moment().Match(value.Trim()) is { Success: true } moment)
            return moment.Groups[1].Value + "T" + (moment.Groups[2].Success ? moment.Groups[2].Value : "00:00:00");
        if (!SqlServerBrowser.IsNumeric(column.Type))
            return value;
        var number = NumberText.Normalize(value).Trim();
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) || !double.IsFinite(real))
            throw new FormatException(Tr($"Невалидна числова стойност за {column.Name}. Десетичният знак е „{NumberText.Separator}“."));
        // Останалите числа остават текст, защото decimal на сървъра побира повече цифри от този в програмата.
        return column.Type switch
        {
            "float" => real,
            "real" when float.IsFinite((float)real) => float.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture),
            _ => number
        };
    }

    private static string Name(SqlTable table) => $"{SqlDialect.SqlServer.Quote(table.Schema)}.{SqlDialect.SqlServer.Quote(table.Name)}";

    private static string Name(SqlColumn column) => SqlDialect.SqlServer.Quote(column.Name);

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d)(?: (\d\d:\d\d:\d\d(?:\.\d+)?))?$")]
    private static partial Regex Moment();
}
