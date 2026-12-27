using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>
/// Заявките за запис във Firebird. Дългите текстове и дробните числа се подават като параметри, а останалото стои в самата заявка.
/// Драйверът не може да подаде всички числа и часови зони, без да ги промени, а текст за колона без кодировка праща според езика на системата.
/// </summary>
internal static partial class FirebirdRowWriter
{
    // Стойности на SqlColumn.Extra.
    public static readonly string Computed = Tr("изчислена");
    public static readonly string ServerKey = Tr("ключ от сървъра");
    public static readonly string TriggerKey = Tr("ключ от тригер");
    public static readonly string HasDefault = Tr("стойност по подразбиране");

    // Двоичните данни се виждат само като размер, а масивите не се четат.
    public static bool IsComparable(SqlColumn column) => !FirebirdBrowser.IsBinary(column.Type) && !FirebirdBrowser.IsArray(column.Type) &&
        !column.Type.StartsWith(Tr("тип "), StringComparison.Ordinal);

    public static bool CanWrite(SqlColumn column) => IsComparable(column) && column.Extra != Computed && column.Extra != ServerKey;

    public static SqlStatement Save(SqlTable table, SqlColumn[] columns, DemoRow row)
    {
        var changed = row.Changes.Keys.Order().ToArray();
        if (changed.Any(i => !CanWrite(columns[i]) || columns[i].Primary && !row.IsNew))
            throw new InvalidOperationException(Tr("Тази колона не може да се променя."));

        Dictionary<string, object?> parameters = [];
        if (!row.IsNew)
        {
            var assignments = string.Join(", ", changed.Select(i => $"{Name(columns[i])} = {Value(columns[i], row.Changes[i], $"@new{i}", parameters)}"));
            return Statement($"UPDATE {Name(table)} SET {assignments}\nWHERE {Original(columns, row, parameters)}", parameters);
        }

        if (columns.Where((column, i) => column.Primary && column.Extra.Length == 0 && row.Changes.GetValueOrDefault(i) is null).Any())
            throw new InvalidOperationException(Tr("Попълни всички части на ключа."));
        return Statement($"INSERT INTO {Name(table)} " + (changed.Length == 0 ? "DEFAULT VALUES"
            : $"({string.Join(", ", changed.Select(i => Name(columns[i])))})\nVALUES " +
              $"({string.Join(", ", changed.Select(i => Value(columns[i], row.Changes[i], $"@new{i}", parameters)))})"), parameters);
    }

    public static SqlStatement Delete(SqlTable table, SqlColumn[] columns, DemoRow row)
    {
        Dictionary<string, object?> parameters = [];
        return Statement($"DELETE FROM {Name(table)}\nWHERE {Original(columns, row, parameters)}", parameters);
    }

    private static SqlStatement Statement(string text, Dictionary<string, object?> parameters) => new(text, parameters) { BackslashEscapes = false };

    // Редът се намира по ключа, а останалите условия спират записа, ако друг го е променил междувременно.
    private static string Original(SqlColumn[] columns, DemoRow row, Dictionary<string, object?> parameters) =>
        string.Join("\n  AND ", Enumerable.Range(0, columns.Length).OrderBy(i => !columns[i].Primary)
            // Изчислената стойност следва от другите колони.
            .Where(i => IsComparable(columns[i]) && (columns[i].Extra != Computed || columns[i].Primary))
            .Select(i => Is(columns[i], Name(columns[i]), row.Values[i], $"@old{i}", parameters)));

    /// <summary>Условие, че в колоната е точно показаната стойност.</summary>
    public static string Is(SqlColumn column, string field, string? value, string parameter, Dictionary<string, object?> parameters)
    {
        if (value is null)
            return $"{field} IS NULL";
        if (IsReal(column) || FirebirdBrowser.IsLongText(column.Type))
        {
            parameters.Add(parameter, IsReal(column) ? Real(column, value) : value);
            return $"{field} = {parameter}";
        }
        if (IsText(column))
            return $"{field} = {Literal(value)}";
        // При ключа преобразуването на колоната би попречило на индекса.
        if (column.Primary && column.Type.Contains('('))
            return $"{field} = CAST({Literal(value)} AS {column.Type})";
        // Тези стойности са прочетени като текст. Иначе сървърът може да ги сравни като дробни и да загуби цифри.
        return column.Type == "INT128" || FirebirdBrowser.IsShownAsText(column.Type) ? $"CAST({field} AS VARCHAR(80)) = {Literal(value)}"
            : $"{field} = {(IsWhole(column) ? value : Literal(value))}";
    }

    private static string Value(SqlColumn column, string? value, string parameter, Dictionary<string, object?> parameters)
    {
        if (value is null)
            return "NULL";
        if (IsText(column))
        {
            var limit = FirebirdBrowser.Length(column.Type);
            if (limit > 0 && value.EnumerateRunes().Count() is var length && length > limit)
                throw new FormatException(Tr($"{column.Name} побира {limit} знака, а текстът е {length}."));
            if (limit > 0)
                return Literal(value);
            parameters.Add(parameter, value);
            return parameter;
        }
        if (IsReal(column))
        {
            parameters.Add(parameter, Real(column, NumberText.Normalize(value).Trim()));
            return parameter;
        }
        if (FirebirdBrowser.IsNumeric(column.Type))
        {
            var number = NumberText.Normalize(value).Trim();
            // Сървърът би закръглил 12.5 до 13, без да каже.
            if (IsWhole(column) || column.Type == "INT128" ? !Whole().IsMatch(number) : !FirebirdBrowser.IsNumber(number))
                throw Invalid(column);
            return IsWhole(column) ? number : Literal(number);
        }
        if (column.Type == "BOOLEAN")
            return value.Trim().ToLowerInvariant() is "true" or "false" ? value.Trim().ToUpperInvariant()
                : throw new FormatException(Tr($"В {column.Name} се пише true или false."));
        // Иначе 01/02/2026 е 2 януари, а думи като TODAY стават на дата.
        if ((column.Type == "DATE" || column.Type.StartsWith("TIMESTAMP", StringComparison.Ordinal)) && !Date().IsMatch(value))
            throw new FormatException(Tr($"Датата в {column.Name} се пише като 2026-12-31 или 31.12.2026."));
        if (column.Type.StartsWith("TIME", StringComparison.Ordinal) && !column.Type.StartsWith("TIMESTAMP", StringComparison.Ordinal) && !Time().IsMatch(value))
            throw new FormatException(Tr($"Часът в {column.Name} се пише като 09:05:03."));
        return Literal(value.Trim());
    }

    private static bool IsText(SqlColumn column) => column.Type.StartsWith("BLOB", StringComparison.Ordinal) ||
        column.Type.StartsWith("CHAR", StringComparison.Ordinal) || column.Type.StartsWith("VARCHAR", StringComparison.Ordinal);

    private static bool IsReal(SqlColumn column) => column.Type is "DOUBLE PRECISION" or "FLOAT";

    private static bool IsWhole(SqlColumn column) => column.Type is "SMALLINT" or "INTEGER" or "BIGINT";

    private static object Real(SqlColumn column, string value) =>
        column.Type == "FLOAT" ? float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var small) && float.IsFinite(small) ? small : throw Invalid(column)
            : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real) ? real : throw Invalid(column);

    private static FormatException Invalid(SqlColumn column) => new(IsWhole(column) || column.Type == "INT128" ? Tr($"В {column.Name} се пише цяло число.")
        : Tr($"Невалидна числова стойност за {column.Name}. Десетичният знак е „{NumberText.Separator}“."));

    private static string Name(SqlTable table) => SqlDialect.Firebird.Quote(table.Name);
    private static string Name(SqlColumn column) => SqlDialect.Firebird.Quote(column.Name);
    private static string Literal(string text) => $"'{text.Replace("'", "''")}'";

    [GeneratedRegex(@"^[+-]?\d+$")]
    private static partial Regex Whole();
    [GeneratedRegex(@"^\s*(\d{4}-\d{1,2}-\d{1,2}|\d{1,2}\.\d{1,2}\.\d{4})(\s|$)")]
    private static partial Regex Date();
    [GeneratedRegex(@"^\s*\d{1,2}:\d{1,2}")]
    private static partial Regex Time();
}
