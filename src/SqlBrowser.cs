using System.Data.Common;

namespace HandyDb;

internal sealed record SqlColumn(string Name, string Type, bool Primary, bool Nullable = true, string Extra = "")
{
    /// <summary>Възможните стойности от enum, set или просто ограничение CHECK.</summary>
    public IReadOnlyList<string>? Choices { get; init; }
    /// <summary>SQL Server: varchar или nvarchar с дължина, а не max. При останалите се вижда от типа.</summary>
    public bool Short { get; init; }
}
internal sealed record SqlTable(SqlBrowser Browser, string Schema, string Name);

/// <summary>Ред от списъка с таблици. Празните стойности още не са прочетени или ги няма, както при изгледите.</summary>
internal sealed record SqlTableSummary(SqlTable Table, bool View, string Engine = "", long? Rows = null, long? Bytes = null,
    bool Approximate = false)
{
    /// <summary>Размерът е сборът на частите на разделена таблица, а те са и отделни редове в списъка.</summary>
    public bool OfParts { get; init; }
}

internal enum FilterOperator { Equal, Contains, Greater, Less, IsNull, IsNotNull }
internal sealed record SqlFilter(int Column, FilterOperator Operator, string Value);
internal sealed record SqlFilterGroup(bool MatchAny, IReadOnlyList<SqlFilter> Conditions)
{
    /// <summary>При търсене на редове по ключ: колко поредни условия описват един ред. Иначе е 0.</summary>
    public int KeyParts { get; init; }

    public string Join(IEnumerable<string> clauses) => KeyParts > 0
        ? string.Join(" OR ", clauses.Chunk(KeyParts).Select(row => $"({string.Join(" AND ", row)})"))
        : string.Join(MatchAny ? " OR " : " AND ", clauses);
}
/// <param name="Partial">Клетките, в които се вижда само част от стойността: дълъг текст или размерът на двоични данни.</param>
internal sealed record SqlQueryResult(string[] Columns, string?[][] Rows, bool Truncated, bool[]? Numeric = null, IReadOnlySet<(int Row, int Column)>? Partial = null);
internal sealed record SqlPage(string?[][] Rows, bool HasNext);

/// <summary>Reason е null, когато записът е позволен. WithoutRollback значи, че потребителят може да го отключи.</summary>
internal sealed record WriteAccess(string Label, string? Reason, bool WithoutRollback = false)
{
    public static readonly WriteAccess Full = new("", null);
}

/// <summary>
/// Общото за всички видове бази: дърво, преглед на таблици, SQL заявки, запис на редове и структура.
/// </summary>
internal abstract partial class SqlBrowser(string name, bool allowWrites)
{
    protected const int QueryRowLimit = 1000;

    public string Name { get; } = name;
    private bool writes = allowWrites;
    public bool AllowWrites => ReferenceEquals(Connection, this) ? writes : Connection.AllowWrites;

    /// <summary>Разрешен ли е записът във връзката. Може да се смени, докато тя е отворена.</summary>
    public virtual bool Writable
    {
        get => AllowWrites;
        set => writes = value;
    }

    /// <summary>Защо промените са изключени, когато AllowWrites е false.</summary>
    public virtual string NoWrites => Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“.");
    public abstract SqlDialect Dialect { get; }

    /// <summary>Имената, които могат да стоят пред таблица: базите в MySQL, схемите на базата в PostgreSQL, main в SQLite.</summary>
    public IReadOnlyList<string> Databases { get; protected set; } = [];

    /// <summary>Връзката от дървото. В PostgreSQL всяка база е отделен вход към сървъра и сочи към общата връзка.</summary>
    public virtual SqlBrowser Connection => this;

    /// <summary>Търсенето в дървото може да прочете и таблиците в неотворени бази.</summary>
    public virtual bool SearchesUnopened => true;

    /// <summary>Има ли потребители и права, които се управляват от програмата.</summary>
    public virtual bool HasUsers => true;

    /// <summary>Прекъснатото връщане или копиране не променя нищо налично.</summary>
    public virtual bool TransfersAtOnce => true;

    /// <summary>Връзката е към една база, затова в дървото се показват направо таблиците ѝ.</summary>
    public virtual bool SingleDatabase => false;

    /// <summary>Къде SQL табът търси имената без схема.</summary>
    public virtual string QuerySchema(string schema) => schema;

    /// <summary>Името, с което табовете различават еднакви таблици.</summary>
    public virtual string Title(string schema) => schema;

    public static SqlBrowser Create(ConnectionProfile profile, string password) => profile.Kind switch
    {
        DatabaseKind.Sqlite => new SqliteBrowser(profile.Name, profile.Database, profile.AllowWrites),
        DatabaseKind.Access => new AccessBrowser(profile.Name, profile.Database, password, profile.AllowWrites),
        DatabaseKind.PostgreSql => new PostgresBrowser(profile.Name, profile.Host, profile.Port, profile.User, password, profile.Database, profile.AllowWrites,
            ServerCertificate.Of(profile)),
        DatabaseKind.SqlServer => new SqlServerBrowser(profile.Name, profile.Host, profile.Port, profile.User, password, profile.Database,
            profile.TrustCertificate, profile.AllowWrites),
        DatabaseKind.Firebird => new FirebirdBrowser(profile.Name, profile.Host, profile.Port, profile.User, password, profile.Database, profile.Charset, profile.AllowWrites, profile.AllowUnencrypted),
        _ => new MySqlBrowser(profile.Name, profile.Host, profile.Port, profile.User, password, profile.AllowWrites, ServerCertificate.Of(profile))
    };

    public abstract Task TestAsync();
    public abstract void Disconnect();

    /// <summary>Паролата липсва или не е приета.</summary>
    public abstract bool NeedsPassword(DbException error);

    public abstract Task<NavigationNode> DiscoverAsync();

    /// <summary>Схемите на базата заедно с таблиците им, когато има такова ниво.</summary>
    public virtual Task<NavigationNode[]> SchemaNodesAsync() => Task.FromResult<NavigationNode[]>([]);

    /// <summary>Таблиците на една база или на всички, ако не е посочена.</summary>
    public abstract Task<ILookup<string, NavigationNode>> TableNodesAsync(string? schema = null);

    /// <summary>Таблиците на базата. Без details идват само имената, защото броят и размерът се смятат по-бавно.</summary>
    public abstract Task<IReadOnlyList<SqlTableSummary>> SummariesAsync(string schema, bool details, CancellationToken cancellationToken);

    /// <summary>Колко таблици има във всяка база. Null, когато за това трябва отделен вход във всяка от тях.</summary>
    public virtual Task<IReadOnlyDictionary<string, long>?> TableCountsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, long>?>(null);

    public abstract Task<SqlQueryResult> QueryAsync(string schema, string sql, CancellationToken cancellationToken);

    /// <summary>Таблиците и колоните на базата, за дописване в SQL редактора.</summary>
    public abstract Task<IReadOnlyList<SqlTableInfo>> TablesAsync(string schema);

    public abstract Task<SqlColumn[]> ColumnsAsync(SqlTable table);

    /// <summary>Как колоната се показва и редактира в таблицата.</summary>
    public abstract Column Describe(SqlColumn column);

    public abstract Task<SqlPage> PageAsync(SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, int size, long offset, SqlFilterGroup? filters, bool fullValues = false);

    /// <summary>Брой на редовете по филтъра. При голяма таблица отнема време, затова не се чака при отваряне.</summary>
    public abstract Task<long> CountAsync(SqlTable table, SqlColumn[] columns, SqlFilterGroup? filters, CancellationToken cancellationToken);

    /// <summary>Приблизителният брой от сървъра, без да се четат редовете. Null, когато го няма, както при изглед.</summary>
    public abstract Task<long?> EstimateAsync(SqlTable table, CancellationToken cancellationToken);

    /// <summary>Записва всички редове по филтъра, а не само показаната страница.</summary>
    public abstract Task<long> ExportAsync(SqlTable table, SqlColumn[] columns, int? sort, bool descending,
        SqlFilterGroup? filters, char delimiter, string path, IProgress<long> progress, CancellationToken cancellationToken);

    /// <summary>Изпълнява заявката отново, за да запише всички редове и целите стойности.</summary>
    public abstract Task<long> ExportAsync(string schema, string sql, char delimiter, string path, IProgress<long> progress,
        CancellationToken cancellationToken);

    /// <summary>Проверява дали таблицата може да се редактира и дали грешка отменя цялата операция.</summary>
    public abstract Task<WriteAccess> WriteAccessAsync(SqlTable table, SqlColumn[] columns);
    /// <summary>Заявката, с която редът се записва или изтрива. Показва се преди изпълнение.</summary>
    public abstract SqlStatement SaveStatement(SqlTable table, SqlColumn[] columns, DemoRow row);
    public abstract SqlStatement DeleteStatement(SqlTable table, SqlColumn[] columns, DemoRow row);

    /// <summary>Записва и изтрива всичко в една транзакция. Всеки ред трябва да засегне точно един в базата, иначе нищо не остава записано.</summary>
    public abstract Task WriteRowsAsync(SqlTable table, SqlColumn[] columns, RowBatch batch);
    public virtual Task SaveRowsAsync(SqlTable table, SqlColumn[] columns, DemoRow[] rows, bool withoutRollback = false) =>
        WriteRowsAsync(table, columns, new([], rows));
    public virtual Task DeleteRowsAsync(SqlTable table, SqlColumn[] columns, DemoRow[] rows, bool withoutRollback = false) =>
        WriteRowsAsync(table, columns, new(rows, []));

    /// <summary>Възможностите на прозореца за структурата.</summary>
    public abstract StructureRules Structure { get; }
    public abstract Task<TableStructure> StructureAsync(SqlTable table);
    /// <summary>Празна структура, от която започва нова таблица.</summary>
    public abstract Task<TableStructure> NewStructureAsync(string schema);
    public abstract Task<IReadOnlyList<string>> CollationsAsync();
    /// <summary>Предупреждения за текста в колоните, които минават в друга кодировка.</summary>
    public virtual Task<IReadOnlyList<string>> CheckTextAsync(SqlTable table, IReadOnlyList<string> columns, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);
    public abstract Task CreateTableAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken);
    public abstract Task ChangeStructureAsync(SqlTable table, StructureEdit edit, StructurePlan plan, CancellationToken cancellationToken);

    /// <summary>Какво събира таблиците тук: база или схема.</summary>
    public string ContainerWord => HasContainerSchema ? Tr("схема") : Tr("база");
    public string TheContainer => HasContainerSchema ? Tr("схемата") : Tr("базата");
    public virtual bool HasContainerSchema => false;
    /// <summary>Таблицата е в тази база или схема.</summary>
    public virtual bool Owns(SqlTable table, string schema) => ReferenceEquals(table.Browser, this) && Structure.Names.Equals(table.Schema, schema);
    public abstract Task<bool> ExistsAsync(string schema);
    /// <param name="names">Null е цялата база или схема.</param>
    public abstract Task<DropPlan> PlanDropAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken);
    /// <summary>Изтрива точно прегледаното.</summary>
    public abstract Task DropAsync(DropPlan plan, CancellationToken cancellationToken);

    /// <summary>Защо в база с това име не може да се връща или копира.</summary>
    public abstract string? NameProblem(string name);
    /// <param name="names">Null е цялата база или схема.</param>
    public abstract Task<BackupPlan> PlanBackupAsync(string schema, IReadOnlyList<string>? names, CancellationToken cancellationToken);
    public abstract Task<BackupResult> BackupAsync(string schema, IReadOnlyList<string>? names, string path, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken);
    /// <summary>Проверява всяка команда във файла, без да изпълнява нищо.</summary>
    public abstract SqlFile Scan(string path, IProgress<TransferProgress> progress, CancellationToken token);
    /// <param name="schema">Базата, в която се връща.</param>
    public abstract Task<RestorePlan> PlanRestoreAsync(SqlFile file, string schema, CancellationToken cancellationToken);
    public abstract Task<RestoreResult> RestoreAsync(SqlFile file, RestorePlan plan, IProgress<TransferProgress> progress, CancellationToken cancellationToken);

    /// <summary>Сравнява избраното с мястото, където ще се копира, без да променя нищо. Тази връзка е получателят.</summary>
    /// <param name="schema">Базата или схемата, от която се копира.</param>
    /// <param name="names">Null е цялата.</param>
    public abstract Task<CopyPlan> PlanCopyAsync(SqlBrowser from, string schema, IReadOnlyList<string>? names, string target, CancellationToken cancellationToken);
    /// <summary>Копира направо от едната връзка в другата, без да събира редовете в паметта. Existing от прегледа се презаписват само ако са сред names.</summary>
    public abstract Task<CopyResult> CopyAsync(SqlBrowser from, IReadOnlyList<string> names, CopyPlan reviewed, bool withRows, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken);

    /// <summary>Свободно име за копие: shop-copy, shop-copy2… Ако името още не е заето, остава същото.</summary>
    public string FreeName(string schema)
    {
        var name = schema;
        for (var number = 1; Databases.Contains(name, Structure.Names); number++)
        {
            var suffix = number == 1 ? "-copy" : $"-copy{number}";
            var length = schema.Length;
            while (NameProblem(name = schema[..length] + suffix) is not null && length > 1)
                length--;
        }
        return name;
    }

    protected abstract bool IsNumeric(DbDataReader reader, int index);
    protected abstract string? Text(DbDataReader reader, int index);

    /// <summary>Колко секунди може да трае експортът. В SQLite това е само чакането за зает файл.</summary>
    protected virtual int ExportTimeout => 0;

    protected async Task<SqlQueryResult> ReadQueryAsync(DbCommand command, CancellationToken token)
    {
        string[] columns;
        bool[] numeric;
        List<string?[]> rows = [];
        HashSet<(int, int)> partial = [];
        bool truncated;
        await using (var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, token)))
        {
            columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            numeric = Enumerable.Range(0, reader.FieldCount).Select(index => IsNumeric(reader, index)).ToArray();
            while (rows.Count < QueryRowLimit && await reader.ReadAsync(token))
            {
                rows.Add(await ReadValuesAsync(reader, columns.Length, index => partial.Add((rows.Count, index)), token));
            }
            truncated = rows.Count == QueryRowLimit && await reader.ReadAsync(token);
            if (truncated)
                command.Cancel();
            // В SQL Server две заявки може да са една след друга и без „;“.
            else if (await reader.NextResultAsync(token))
                throw new InvalidOperationException(Tr("Това са няколко заявки. Раздели ги с „;“, за да се покажат всички резултати."));
        }

        return new SqlQueryResult(columns, rows.ToArray(), truncated, numeric, partial);
    }

    private async Task<string?[]> ReadValuesAsync(DbDataReader reader, int count, Action<int> partial, CancellationToken token)
    {
        var values = new string?[count];
        for (var index = 0; index < values.Length; index++)
        {
            if (await reader.IsDBNullAsync(index, token))
                continue;

            var binary = IsBinaryValue(reader, index);
            // Запазваме и вида на стойността при SQLite, както при четенето на цял ред.
            var display = Cell(reader, index);
            values[index] = display is { Length: > CopyAs.ShownLength } ? display[..CopyAs.ShownLength] + "…" : display;
            if (binary || display is { Length: > CopyAs.ShownLength })
                partial(index);
        }
        return values;
    }

    /// <summary>Стойността е двоична, въпреки че колоната може да пази и друго. Нужно е само където видът е на всяка стойност поотделно.</summary>
    protected virtual bool IsBinaryValue(DbDataReader reader, int index) => false;

    /// <summary>
    /// Таблицата, която сървърът сам избира за това име в заявка от SQL таба. Null, когато я няма.
    /// Когато за един ред не е ясно от коя таблица е, причината е в InvalidOperationException.
    /// </summary>
    /// <param name="owner">Схемата, ако е написана в заявката.</param>
    public virtual async Task<SqlTable?> SourceAsync(string schema, SqlName? owner, SqlName table, Func<string, Task<IReadOnlyList<SqlTableInfo>>> tables)
    {
        var place = owner is null ? schema : owner.Find(Databases, Dialect);
        return place is not null && table.Find((await tables(place)).Select(item => item.Name), Dialect) is { } name ? new(this, place, name) : null;
    }

    /// <summary>Стойност за клетка, която може да се променя и копира.</summary>
    protected virtual string? Cell(DbDataReader reader, int index) => Text(reader, index);

    protected async Task<SqlPage> ReadPageAsync(DbCommand command, int columns, int size, CancellationToken token)
    {
        List<string?[]> rows = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        while (await reader.ReadAsync(token))
        {
            if (rows.Count == size)
                return new SqlPage(rows.ToArray(), true);

            var values = new string?[columns];
            for (var index = 0; index < values.Length; index++)
            {
                if (!reader.IsDBNull(index))
                    values[index] = Cell(reader, index);
            }
            rows.Add(values);
        }
        return new SqlPage(rows.ToArray(), false);
    }

    protected async Task<long> WriteCsvAsync(DbCommand command, char delimiter, string path, IProgress<long> progress,
        CancellationToken token)
    {
        // Големият експорт може да трае дълго и се спира от бутона.
        command.CommandTimeout = ExportTimeout;
        long count = 0;
        await CsvExport.WriteAsync(path, async writer =>
        {
            await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, token));
            var numeric = Enumerable.Range(0, reader.FieldCount).Select(index => IsNumeric(reader, index)).ToArray();
            await writer.WriteLineAsync(string.Join(delimiter, Enumerable.Range(0, reader.FieldCount)
                .Select(index => CsvExport.Field(reader.GetName(index), false, delimiter))));
            while (await reader.ReadAsync(token))
            {
                for (var index = 0; index < numeric.Length; index++)
                {
                    if (index > 0)
                        await writer.WriteAsync(delimiter);
                    if (!await reader.IsDBNullAsync(index, token))
                        await writer.WriteAsync(CsvExport.Field(Text(reader, index), numeric[index], delimiter));
                }
                await writer.WriteLineAsync();
                if (++count % 5000 == 0)
                    progress.Report(count);
            }
        });
        return count;
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):N2} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):N2} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):N2} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):N2} KB",
        _ => $"{bytes:N0} B"
    };
}
