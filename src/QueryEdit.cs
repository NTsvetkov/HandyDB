using System.Globalization;

namespace HandyDb;

/// <summary>
/// Резултат от заявка, чиито редове могат да се записват в таблицата си. Редовете се четат още веднъж от нея по ключа си,
/// защото резултатът е със съкратени стойности и само с избраните колони, а записът сравнява целия ред.
/// </summary>
internal sealed class QueryEdit
{
    // Един ред може да е описан от няколко условия, а SQLite и SQL Server имат граница за дължината на условието.
    private const int Batch = 100;

    public required SqlTable Table { get; init; }
    public required SqlColumn[] Columns { get; init; }
    /// <summary>За всяка колона от резултата: коя е в таблицата. Null, когато е изчислена.</summary>
    public required int?[] Places { get; init; }
    /// <summary>Как се показват колоните. Изчислените и повторените са заключени.</summary>
    public required Column[] Shown { get; init; }
    /// <summary>Редовете на резултата с целите стойности.</summary>
    public required string?[][] Rows { get; init; }

    // Пълният ред от таблицата за всеки показан ред.
    private readonly Dictionary<string?[], string?[]> stored = new(ReferenceEqualityComparer.Instance);

    public bool[] Primary => [.. Places.Select(place => place is { } index && Columns[index].Primary)];

    /// <summary>Колоните, които не могат да се променят оттук, без ключа.</summary>
    public string[] Locked => [.. Shown.Where((column, index) => column.Generated && !Primary[index]).Select(column => column.Name)];

    /// <summary>Подготвя резултата за редактиране. Когато не може, причината е в InvalidOperationException.</summary>
    public static async Task<QueryEdit> OpenAsync(SqlBrowser browser, string schema, string statement, SqlQueryResult result,
        Func<string, Task<IReadOnlyList<SqlTableInfo>>> tables)
    {
        if (!browser.AllowWrites)
            throw new InvalidOperationException(browser.NoWrites);
        if (QuerySource.Read(statement, browser.Dialect) is not { } source)
            throw new InvalidOperationException(Tr("Променя се само резултат от SELECT на една таблица, без JOIN, GROUP BY, DISTINCT, UNION и подзаявка след FROM."));
        if (result.Rows.Length == 0)
            throw new InvalidOperationException(Tr("В резултата няма редове за промяна."));

        var table = await browser.SourceAsync(schema, source.Schema, source.Table, tables) ??
            throw new InvalidOperationException(Tr($"Таблицата {source.Table.Text} не е намерена и резултатът е само за преглед."));
        var columns = await browser.ColumnsAsync(table);
        var access = await browser.WriteAccessAsync(table, columns);
        if (access.WithoutRollback)
            throw new InvalidOperationException(Tr($"Таблицата е {access.Label} и сървърът не може да отменя записаното в нея. Промени реда в таба на самата таблица."));
        if (access.Reason is { } reason)
            throw new InvalidOperationException(reason);

        var places = Match(source, columns, result, browser.Dialect);
        var keys = Enumerable.Range(0, columns.Length).Where(index => columns[index].Primary).ToArray();
        if (keys.Any(key => !places.Contains(key)))
            throw new InvalidOperationException(Tr($"За да се намери редът, в заявката трябва да е и ключът: {string.Join(", ", keys.Select(key => columns[key].Name))}. Добави го и я изпълни пак."));

        // По съкратена или закръглена стойност може да се намери друг ред.
        if (keys.Any(key => browser is MySqlBrowser && columns[key].Type == "float" ||
                Enumerable.Range(0, result.Rows.Length).Any(row => result.Partial?.Contains((row, Array.IndexOf(places, key))) == true)))
            throw new InvalidOperationException(Tr("Ключът не се вижда целият в резултата и редът не може да се посочи еднозначно. Промени го в таба на самата таблица."));

        var found = await ReadAsync(table, columns, keys, [.. result.Rows.Select(row => keys.Select(key => row[Array.IndexOf(places, key)]).ToArray())]);
        var edit = new QueryEdit
        {
            Table = table, Columns = columns, Places = places,
            Shown = [.. result.Columns.Select((name, index) => places[index] is { } place
                ? browser.Describe(columns[place]) is var column && Array.IndexOf(places, place) == index ? column with { Name = name } : column with { Name = name, Generated = true }
                : new Column(name, Generated: true, Numeric: result.Numeric?[index] == true))],
            Rows = new string?[result.Rows.Length][]
        };
        for (var row = 0; row < result.Rows.Length; row++)
            edit.Rows[row] = edit.Show(found[row], result.Rows[row]);
        return edit;
    }

    /// <summary>Коя колона на таблицата стои зад всяка от резултата.</summary>
    public static int?[] Match(QuerySource source, SqlColumn[] columns, SqlQueryResult result, SqlDialect dialect)
    {
        List<int?> places = [];
        // Името, под което трябва да излезе колона от звездата.
        List<string?> expected = [];
        foreach (var column in source.Columns)
        {
            if (!column.Star)
            {
                places.Add(column.Name?.Find(columns.Select(item => item.Name), dialect) is { } name ? Array.FindIndex(columns, item => item.Name == name) : null);
                expected.Add(null);
                continue;
            }
            // Скритият номер на реда излиза само ако е поискан по име.
            foreach (var (index, item) in columns.Index().Where(item => item.Item.Extra != SqliteRowWriter.HiddenKey))
            {
                places.Add(index);
                expected.Add(item.Name);
            }
        }
        // Невидима колона не излиза със звездата и би разместила останалите.
        if (places.Count != result.Columns.Length || expected.Where((name, index) => name is not null && name != result.Columns[index]).Any())
            throw new InvalidOperationException(Tr("Колоните на резултата не съвпадат с тези на таблицата. Изброй ги в заявката вместо „*“."));
        return [.. places];
    }

    private static async Task<string?[][]> ReadAsync(SqlTable table, SqlColumn[] columns, int[] keys, string?[][] wanted)
    {
        var numeric = keys.Select(key => table.Browser.Describe(columns[key]).Numeric).ToArray();
        // Повторен ключ значи, че заявката връща един ред няколко пъти.
        if (wanted.Select(Key).Distinct().Count() != wanted.Length)
            throw new InvalidOperationException(Tr("Един и същ ред излиза няколко пъти в резултата, затова той е само за преглед."));
        Dictionary<string, string?[]> found = [];
        foreach (var part in wanted.Chunk(Math.Max(1, Batch / keys.Length)))
        {
            var filter = new SqlFilterGroup(true, [.. part.SelectMany(row => row.Select((value, index) =>
                new SqlFilter(keys[index], FilterOperator.Equal, value ?? throw Changed())))]) { KeyParts = keys.Length };
            var page = await table.Browser.PageAsync(table, columns, null, false, part.Length, 0, filter, fullValues: true);
            // Два ключа може да се изписват еднакво, например 7 и '7' в колона без тип при SQLite.
            if (page.HasNext || page.Rows.Any(row => !found.TryAdd(Key(keys.Select(key => row[key])), row)))
                throw new InvalidOperationException(Tr("Няколко реда в таблицата имат ключ, който се изписва еднакво, затова резултатът е само за преглед."));
            if (page.Rows.Length != part.Length)
                throw Changed();
        }
        return [.. wanted.Select(Resolve)];

        string?[] Resolve(string?[] row)
        {
            var current = found.GetValueOrDefault(Key(row)) ?? throw Changed();
            // Между заявката и отключването за редакция числото 7 може да е заменено с текста '7'.
            if (table.Browser.Dialect.IsSqlite)
                for (var i = 0; i < keys.Length; i++)
                    if (!Equals(SqliteRowWriter.KeyValue(row[i]!), SqliteRowWriter.KeyValue(current[keys[i]]!)))
                        throw Changed();
            return current;
        }

        // Дължината отделя частите на ключа дори когато съдържат нулев знак.
        string Key(IEnumerable<string?> values) => string.Concat(values.Select((value, index) =>
        {
            if (value is null)
                throw Changed();
            // Firebird изписва 1.50 в таблицата, а в заявката 1.5. По-дългите числа не се събират точно в decimal.
            if (!table.Browser.Dialect.IsSqlite && numeric[index] && value.Length <= 28 && decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var number))
                value = number.ToString("0.############################", CultureInfo.InvariantCulture);
            return $"{value.Length}:{value}";
        }));
        static InvalidOperationException Changed() => new(Tr("Някой от редовете вече не се намира в таблицата по ключа си. Изпълни заявката отново."));
    }

    private string?[] Show(string?[] row, string?[] before)
    {
        var shown = before.Select((value, index) => Places[index] is { } place ? row[place] : value).ToArray();
        stored[shown] = row;
        return shown;
    }

    // Същите промени върху целия ред на таблицата.
    private DemoRow Whole(DemoRow row)
    {
        var whole = new DemoRow(stored[row.Values]) { Deleted = row.Deleted };
        foreach (var (index, value) in row.Changes)
            whole.Set(Places[index]!.Value, value);
        return whole;
    }

    /// <param name="save">Получава целите редове.</param>
    public async Task<bool> SaveAsync(DemoRow[] rows, Func<DemoRow[], Task<bool>> save)
    {
        var whole = rows.Select(Whole).ToArray();
        if (!await save(whole))
            return false;
        for (var index = 0; index < rows.Length; index++)
            Accept(rows[index], whole[index]);
        return true;
    }

    public Task<bool> DeleteAsync(DemoRow[] rows, Func<DemoRow[], Task<bool>> delete) => delete([.. rows.Select(Whole)]);

    public async Task<bool> CommitAsync(RowBatch batch, Func<RowBatch, Task<bool>> commit)
    {
        var pairs = batch.Deleted.Concat(batch.Saved).ToDictionary(row => row, Whole);
        var whole = new RowBatch(batch.Deleted.Select(row => pairs[row]), batch.Saved.Select(row => pairs[row]));
        try
        {
            if (!await commit(whole))
                return false;
        }
        catch
        {
            batch.Failed = pairs.FirstOrDefault(pair => pair.Value == whole.Failed).Key;
            throw;
        }
        foreach (var row in batch.Saved)
            Accept(row, pairs[row]);
        return true;
    }

    private void Accept(DemoRow row, DemoRow whole)
    {
        var before = row.Values;
        row.Accept(Show(whole.Values, before));
        stored.Remove(before);
    }
}
