using System.Globalization;
using System.Text;

namespace HandyDb;

internal sealed record SqlStatement(string Text, IReadOnlyDictionary<string, object?> Parameters)
{
    /// <summary>В MySQL обратната черта в низ е специален знак, а в PostgreSQL е обикновен.</summary>
    public bool BackslashEscapes { get; init; } = true;

    /// <summary>В SQL Server низ без N отпред губи кирилицата, ако базата е с друга кодировка.</summary>
    public bool UnicodePrefix { get; init; }

    // Само за показване и копиране. Изпълнява се параметризираният текст.
    /// <param name="anyMode">Обратната черта се изписва така, че да значи същото и при NO_BACKSLASH_ESCAPES, както е в SQL таба.</param>
    public string Render(bool anyMode = false)
    {
        if (Parameters.Count == 0)
            return Text + ";";

        // @old1 може да е част от име в кавички, а при Firebird и от вече изписан текст.
        // Генерираните заявки ползват удвоени кавички, в SQL Server имената са в квадратни скоби.
        var rendered = new StringBuilder();
        var start = 0;
        foreach (var token in SqlText.Tokenize(Text, out _, UnicodePrefix ? SqlDialect.SqlServer : SqlDialect.MySql))
        {
            if (token.Kind != SqlTokenKind.Word || Text[token.Start] != '@' ||
                !Parameters.TryGetValue(Text[token.Start..token.End], out var value))
                continue;
            rendered.Append(Text, start, token.Start - start).Append(Literal(value, anyMode));
            start = token.End;
        }
        return rendered.Append(Text, start, Text.Length - start).Append(';').ToString();
    }

    private string Literal(object? value, bool anyMode) => value switch
    {
        null => "NULL",
        // SQLite връща и безкрайни числа. В заявката се изписват като при копие на файла.
        double.PositiveInfinity => "1e999",
        double.NegativeInfinity => "-1e999",
        string text when anyMode && BackslashEscapes && text.Contains('\\') =>
            $"CONCAT({string.Join(", CHAR(92 USING utf8mb4), ", text.Split('\\').Select(part => $"'{part.Replace("'", "''")}'"))})",
        string text => (UnicodePrefix ? "N'" : "'") + (BackslashEscapes ? text.Replace("\\", "\\\\") : text).Replace("'", "''") + "'",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };
}

internal static class RowWriter
{
    public static bool CanWrite(SqlColumn column) => !MySqlBrowser.IsGenerated(column) && IsComparable(column);

    // Останалите типове се показват, но не се променят и не участват в проверката за чужда промяна.
    public static bool IsComparable(SqlColumn column) => MySqlBrowser.IsNumeric(column) || IsText(column) ||
        column.Type is "date" or "datetime" or "timestamp" or "time" or "json";

    public static bool IsText(SqlColumn column) => column.Type is "char" or "varchar" or "tinytext" or "text" or
        "mediumtext" or "longtext" or "enum" or "set";

    public static bool IsMultiline(SqlColumn column) =>
        column.Type is "tinytext" or "text" or "mediumtext" or "longtext" or "json";

    public static SqlStatement Save(SqlTable table, SqlColumn[] columns, DemoRow row)
    {
        var changed = row.Changes.Keys.Order().ToArray();
        if (changed.Any(i => !CanWrite(columns[i]) || (columns[i].Primary && !row.IsNew)))
            throw new InvalidOperationException(Tr("Тази колона не може да се променя."));

        Dictionary<string, object?> parameters = [];
        foreach (var i in changed)
            parameters.Add($"@new{i}", Value(columns[i], row.Changes[i]));

        if (!row.IsNew)
        {
            var assignments = string.Join(", ", changed.Select(i => $"{Name(columns[i])} = @new{i}"));
            return new($"UPDATE {Name(table)} SET {assignments}\nWHERE {Original(columns, row, parameters)}", parameters);
        }

        if (columns.Where((column, i) => column.Primary && !MySqlBrowser.IsGenerated(column) &&
            row.Changes.GetValueOrDefault(i) is null).Any())
            throw new InvalidOperationException(Tr("Попълни всички части на първичния ключ."));
        return new($"INSERT INTO {Name(table)} ({string.Join(", ", changed.Select(i => Name(columns[i])))})\n" +
            $"VALUES ({string.Join(", ", changed.Select(i => $"@new{i}"))})", parameters);
    }

    public static SqlStatement Delete(SqlTable table, SqlColumn[] columns, DemoRow row)
    {
        Dictionary<string, object?> parameters = [];
        return new($"DELETE FROM {Name(table)}\nWHERE {Original(columns, row, parameters)}", parameters);
    }

    // Редът се намира по ключа, а останалите условия спират записа, ако друг го е променил междувременно.
    private static string Original(SqlColumn[] columns, DemoRow row, Dictionary<string, object?> parameters)
    {
        List<string> conditions = [];
        foreach (var i in Enumerable.Range(0, columns.Length).OrderBy(i => !columns[i].Primary))
        {
            var column = columns[i];
            if (!IsComparable(column))
                continue;
            var field = Name(column);
            if (row.Values[i] is not { } original)
            {
                conditions.Add($"{field} IS NULL");
                continue;
            }

            var parameter = $"@old{i}";
            // Точната стойност на четирибайтовото число, каквато я сравнява сървърът.
            parameters.Add(parameter, column.Type == "float" ? (double)float.Parse(original, CultureInfo.InvariantCulture) : Value(column, original));
            if (column.Primary)
                conditions.Add($"{field} = {parameter}");
            if (IsText(column))
                // Точно сравнение и при колони с друга кодировка или без разлика между главни и малки букви.
                conditions.Add($"CAST(CONVERT({field} USING utf8mb4) AS BINARY) = CAST(CONVERT({parameter} USING utf8mb4) AS BINARY)");
            else if (column.Type == "json")
                conditions.Add($"{field} = CAST({parameter} AS JSON)");
            else if (!column.Primary)
                conditions.Add($"{field} = {parameter}");
        }
        return string.Join("\n  AND ", conditions);
    }

    public static object? Value(SqlColumn column, string? value)
    {
        if (value is null || !MySqlBrowser.IsNumeric(column))
            return value;
        if (column.Type is "float" or "double")
        {
            if (double.TryParse(NumberText.Normalize(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var real) &&
                double.IsFinite(real))
                return real;
        }
        else if (NumberText.TryParse(value, out var number) &&
            (column.Type == "decimal" || number == decimal.Truncate(number)))
            return number;
        throw new FormatException(Tr($"Невалидна числова стойност за {column.Name}. Десетичният знак е „{NumberText.Separator}“."));
    }

    private static string Name(SqlTable table) => $"{MySqlBrowser.Quote(table.Schema)}.{MySqlBrowser.Quote(table.Name)}";

    private static string Name(SqlColumn column) => MySqlBrowser.Quote(column.Name);
}
