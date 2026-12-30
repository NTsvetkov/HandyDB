using System.Globalization;

namespace HandyDb;

/// <summary>
/// Заявките за запис в PostgreSQL. Стойностите се подават като текст, а сървърът ги чете като типа на колоната.
/// Така се записва всичко, което може да се изпише: дати, uuid, json, масиви и собствени типове.
/// </summary>
internal static class PostgresRowWriter
{
    // Стойности на SqlColumn.Extra.
    public static readonly string Computed = Tr("изчислена");
    public static readonly string ServerKey = Tr("ключ от сървъра");
    public static readonly string HasDefault = Tr("стойност по подразбиране");

    // Двоичните данни се виждат само като размер.
    public static bool IsComparable(SqlColumn column) => column.Type != "bytea";

    public static bool CanWrite(SqlColumn column) => IsComparable(column) && column.Extra != Computed && column.Extra != ServerKey;

    public static SqlStatement Save(SqlTable table, SqlColumn[] columns, DemoRow row)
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
            return Statement($"UPDATE {Name(table)} SET {assignments}\nWHERE {Original(columns, row, parameters)}", parameters);
        }

        if (columns.Where((column, i) => column.Primary && column.Extra.Length == 0 && row.Changes.GetValueOrDefault(i) is null).Any())
            throw new InvalidOperationException(Tr("Попълни всички части на ключа."));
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
            var column = columns[i];
            if (!IsComparable(column))
                continue;
            if (row.Values[i] is not { } original)
            {
                conditions.Add($"{Name(column)} IS NULL");
                continue;
            }
            parameters.Add($"@old{i}", original);
            if (column.Primary)
                conditions.Add($"{Name(column)} = @old{i}");
            // json и point нямат равенство, а при citext и interval то приема и различно изписани стойности.
            // Недетерминирана подредба може да счита различни текстове за равни. Условието по ключа отгоре остава за индекса.
            if (column.Type is "text" or "varchar" or "bpchar")
                conditions.Add($"{Name(column)} COLLATE \"C\" = @old{i}");
            else if (!ComparesExactly(column))
                conditions.Add($"{Name(column)}::text COLLATE \"C\" = @old{i}");
            else if (!column.Primary)
                conditions.Add($"{Name(column)} = @old{i}");
        }
        return string.Join("\n  AND ", conditions);
    }

    private static bool ComparesExactly(SqlColumn column) => column.Type is "int2" or "int4" or "int8" or "numeric" or "float4" or "float8" or
        "bool" or "uuid" or "date" or "timestamp" or "timestamptz" or "inet" or "cidr";

    private static string? Value(SqlColumn column, string? value)
    {
        if (value is null || !PostgresBrowser.IsNumeric(column))
            return value;
        // Числото остава текст, защото numeric побира повече цифри от всеки тип в програмата.
        var number = NumberText.Normalize(value).Trim();
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? number
            : throw new FormatException(Tr($"Невалидна числова стойност за {column.Name}. Десетичният знак е „{NumberText.Separator}“."));
    }

    private static string Name(SqlTable table) => $"{SqlDialect.Postgres.Quote(table.Schema)}.{SqlDialect.Postgres.Quote(table.Name)}";

    private static string Name(SqlColumn column) => SqlDialect.Postgres.Quote(column.Name);
}
