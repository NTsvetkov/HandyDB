using System.Collections.ObjectModel;
using System.Globalization;

namespace HandyDb;

internal sealed record Column(string Name, bool Nullable = true, bool Generated = false,
    bool Multiline = false, string? Default = null, bool Numeric = false)
{
    /// <summary>За дата клетката предлага календар.</summary>
    public DateKind Date { get; init; }
    /// <summary>Възможните стойности, когато са изброени в базата.</summary>
    public IReadOnlyList<string>? Choices { get; init; }
    /// <summary>Могат да се изберат няколко от стойностите, както при set в MySQL.</summary>
    public bool Many { get; init; }
    /// <summary>Текст с ограничена дължина. Във формата Enter минава на следващото поле, вместо да слага нов ред.</summary>
    public bool Short { get; init; }
}

internal sealed class DemoRow(string?[] values, bool isNew = false)
{
    public string?[] Values { get; set; } = values;
    public bool IsNew { get; set; } = isNew;
    public Dictionary<int, string?> Changes { get; } = [];
    /// <summary>Чака общия запис, за да се изтрие.</summary>
    public bool Deleted { get; set; }
    public bool IsDirty => IsNew || Deleted || Changes.Count > 0;
    public string? Value(int column) => Changes.GetValueOrDefault(column, Values[column]);

    public void Set(int column, string? value)
    {
        if (!IsNew && value == Values[column])
            Changes.Remove(column);
        else
            Changes[column] = value;
    }

    /// <summary>Редът вече е в базата с тези стойности.</summary>
    public void Accept(string?[] stored)
    {
        Values = stored;
        IsNew = false;
        Changes.Clear();
    }
}

internal sealed record DemoTable(string Connection, string Database, string Name,
    Column[] Columns, ObservableCollection<DemoRow> Rows)
{
    public string Context => $"{Connection} / {Database}";

    public DemoRow[] OrderedRows(int column, bool descending)
    {
        var comparer = Comparer<string?>.Create(Columns[column].Generated || Columns[column].Numeric
            ? CompareNumbers
            : StringComparer.CurrentCultureIgnoreCase.Compare);

        var sorted = descending
            ? Rows.OrderByDescending(row => row.Values[column], comparer)
            : Rows.OrderBy(row => row.Values[column], comparer);
        return sorted.ThenBy(row => int.Parse(row.Values[0]!, CultureInfo.InvariantCulture)).ToArray();
    }

    private static int CompareNumbers(string? left, string? right)
    {
        if (left is null || right is null)
            return left is null ? (right is null ? 0 : -1) : 1;

        var leftIsNumber = decimal.TryParse(left, NumberStyles.Number, CultureInfo.InvariantCulture, out var a);
        var rightIsNumber = decimal.TryParse(right, NumberStyles.Number, CultureInfo.InvariantCulture, out var b);
        if (leftIsNumber != rightIsNumber)
            return leftIsNumber ? -1 : 1;

        return leftIsNumber ? a.CompareTo(b) : StringComparer.CurrentCultureIgnoreCase.Compare(left, right);
    }

    public string? Save(IEnumerable<DemoRow> candidates, bool reject)
    {
        var pending = candidates.Where(row => row.IsDirty).Distinct().ToArray();
        if (pending.Length == 0)
            return null;

        if (reject)
            return "Симулиран отказ. Изключи отметката и опитай отново.";

        List<(DemoRow Row, string?[] Values)> updates = [];
        var nextId = Rows.Where(row => !row.IsNew)
            .Select(row => int.Parse(row.Values[0]!)).DefaultIfEmpty().Max() + 1;

        foreach (var row in pending)
        {
            var values = (string?[])row.Values.Clone();
            for (var index = 0; index < Columns.Length; index++)
            {
                var column = Columns[index];
                if (row.Changes.TryGetValue(index, out var changed))
                    values[index] = changed;
                else if (row.IsNew)
                    values[index] = column.Generated ? nextId++.ToString() : column.Default;

                if (!column.Nullable && values[index] is null)
                    return $"Колоната {column.Name} изисква стойност.";
            }
            updates.Add((row, values));
        }

        foreach (var (row, values) in updates)
        {
            row.Values = values;
            row.IsNew = false;
            row.Changes.Clear();
        }
        return null;
    }

    public static DemoTable[] Create() =>
    [
        new("Локален MySQL", "weather_demo", "measurements",
            [new("id", false, true, Numeric: true), new("station", false), new("temperature", Numeric: true), new("humidity", Numeric: true),
             new("note", Multiline: true)],
            new(Enumerable.Range(1, 20000).Select(id => new DemoRow(
                [id.ToString(), id % 2 == 0 ? "София" : "Боровец",
                 (14 + id % 19).ToString(), (50 + id % 37).ToString(),
                 id % 3 == 0 ? "" : id % 3 == 1 ? null : "NULL"])))),
        new("Локален MySQL", "weather_demo", "stations",
            [new("id", false, true, Numeric: true), new("name", false), new("region"), new("note", Multiline: true)],
            new([new(["1", "София", "София", null]), new(["2", "Боровец", null, "Планинска станция"])])),
        new("Тестов MariaDB", "shop_demo", "products",
            [new("id", false, true, Numeric: true), new("name", false), new("code"),
             new("status", false, Default: "draft"), new("description", Multiline: true)],
            new([new(["1", "Ръкавици", "GL-01", "active", null]),
                 new(["2", "Каска", "HM-02", "active", "Размер M"])]))
    ];
}
