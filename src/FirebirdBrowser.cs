using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;

namespace HandyDb;

/// <summary>
/// Преглед на Firebird от 2.5 нагоре. Всяка връзка е към една база, а схеми няма. Всичко се чете в транзакция само за четене.
/// </summary>
internal sealed partial class FirebirdBrowser : SqlBrowser
{
    public const string Automatic = "";
    private const string Cyrillic = "WIN1251";

    private const int Seconds = 15;
    // Толкова знаци се показват от дълъг текст в таблицата.
    private const int Preview = 400;
    // Редът, който сървърът праща, е ограничен. При повече дълги текстове те се четат отделно и по-бавно.
    private const int InlineTexts = 10;

    private string connectionString;
    private readonly string database;
    private readonly string charset;
    private readonly CancellationTokenSource lifetime = new();
    private Facts? facts;
    // Драйверът спазва изискването за шифроване само при Firebird 3 и по-нов. При по-стар сървър без предупреждение праща всичко открито.
    private bool checkEncryption;

    /// <param name="Charset">Кодировката на връзката.</param>
    /// <param name="Default">Кодировката на базата. NONE значи, че сървърът не знае в каква кодировка са текстовете.</param>
    private sealed record Facts(string Charset, string Default, int Version, bool Identity);

    static FirebirdBrowser() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <param name="database">Пътят до файла на самия сървър или името му от aliases.conf / databases.conf.</param>
    /// <param name="charset">Празно е според базата.</param>
    /// <param name="allowUnencrypted">Без него връзка към друг компютър минава само шифрована. Firebird 2.5 не може да шифрова.</param>
    public FirebirdBrowser(string name, string host, uint port, string user, string password, string database, string charset = Automatic,
        bool allowWrites = false, bool allowUnencrypted = false) : base(name, allowWrites)
    {
        this.database = FileName(database.Trim());
        Databases = [this.database];
        this.charset = charset;
        checkEncryption = !allowUnencrypted && !SqlServerBrowser.IsLocal(host);
        connectionString = new FbConnectionStringBuilder
        {
            DataSource = host, Port = (int)port, Database = database.Trim(), UserID = user, Password = password, Dialect = 3, Charset = "UTF8",
            ConnectionTimeout = 5, WireCrypt = checkEncryption ? FbWireCrypt.Required : FbWireCrypt.Enabled, ApplicationName = "Handy DB",
            // След прекъсване или непрочетена стойност драйверът връща повредената връзка в общия запас и следващата заявка се проваля.
            Pooling = false
        }.ConnectionString;
    }

    /// <summary>Пътят е на сървъра, затова може да е с „/“ или с „\“, каквато и да е системата тук.</summary>
    public static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..] is { Length: > 0 } name ? name : path;

    public override SqlDialect Dialect => SqlDialect.Firebird;
    public override bool TransfersAtOnce => false;
    public override bool SingleDatabase => true;

    public override Task TestAsync() => ReadAsync("SELECT 1 FROM RDB$DATABASE", reader => reader.GetInt32(0));

    public override void Disconnect() => lifetime.Cancel();

    public override bool NeedsPassword(DbException error) => error is FbException { ErrorCode: LoginRefused };

    public override async Task<NavigationNode> DiscoverAsync()
    {
        await TestAsync();
        return new NavigationNode(Name, Children: [new NavigationNode(database, SqlSchema: new SqlSchema(this, database))]);
    }

    private const string Listed = "RDB$RELATIONS r WHERE COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0";

    public override async Task<ILookup<string, NavigationNode>> TableNodesAsync(string? schema = null) =>
        (await ReadAsync($"SELECT r.RDB$RELATION_NAME FROM {Listed} ORDER BY 1", reader => new SqlTable(this, database, Word(reader, 0))))
        .ToLookup(table => table.Schema, table => new NavigationNode(table.Name, LiveTable: table));

    // Firebird не пази броя на редовете. Преброяват се таблиците, за които стига това време.
    private static readonly TimeSpan CountingTime = TimeSpan.FromSeconds(4);

    public override Task<IReadOnlyList<SqlTableSummary>> SummariesAsync(string schema, bool details, CancellationToken cancellationToken) =>
        UseAsync<IReadOnlyList<SqlTableSummary>>(async (connection, transaction, token) =>
        {
            var found = await ReadAsync(connection, transaction,
                $"SELECT r.RDB$RELATION_NAME, r.RDB$RELATION_TYPE, CASE WHEN r.RDB$VIEW_BLR IS NULL THEN 0 ELSE 1 END FROM {Listed} ORDER BY 1",
                reader => new SqlTableSummary(new SqlTable(this, database, Word(reader, 0)), reader.GetInt32(2) == 1,
                    (reader.IsDBNull(1) ? 0 : reader.GetInt32(1)) switch { 2 => Tr("външна"), 4 or 5 => Tr("временна"), _ => Tr("таблица") }), token);
            if (!details)
                return found;
            using var time = CancellationTokenSource.CreateLinkedTokenSource(token);
            time.CancelAfter(CountingTime);
            try
            {
                for (var i = 0; i < found.Count; i++)
                    if (found[i] is { View: false } item && item.Engine == Tr("таблица"))
                        found[i] = item with { Rows = (await ReadAsync(connection, transaction, $"SELECT COUNT(*) FROM {Quote(item.Table.Name)}",
                            reader => reader.GetInt64(0), time.Token)).Single() };
            }
            catch (Exception error) when (!token.IsCancellationRequested && (time.IsCancellationRequested || error is FbException))
            {
                // Останалите таблици се показват без брой: времето е изтекло или потребителят няма право да чете някоя.
            }
            return found;
        }, cancellationToken);

    // Собственият тип (домейн) се показва с това, което стои зад него.
    private const string Fields = """
        f.RDB$FIELD_TYPE, f.RDB$FIELD_SUB_TYPE, COALESCE(f.RDB$CHARACTER_LENGTH, f.RDB$FIELD_LENGTH), f.RDB$FIELD_PRECISION, f.RDB$FIELD_SCALE,
        c.RDB$CHARACTER_SET_NAME, f.RDB$DIMENSIONS
        """;
    private const string Columns = """
        RDB$RELATION_FIELDS rf JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = rf.RDB$FIELD_SOURCE
        LEFT JOIN RDB$CHARACTER_SETS c ON c.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
        """;

    private static string TypeText(DbDataReader reader, int from, string defaultCharset)
    {
        int Number(int index) => reader.IsDBNull(from + index) ? 0 : reader.GetInt32(from + index);
        return TypeText(Number(0), Number(1), Number(2), Number(3), Number(4), reader.IsDBNull(from + 5) ? "" : Word(reader, from + 5), defaultCharset) +
            (Number(6) > 0 ? " []" : "");
    }

    /// <summary>Типът, както се пише в CREATE TABLE. Кодировката се посочва само ако не е тази на базата.</summary>
    public static string TypeText(int type, int subType, int length, int precision, int scale, string charset, string defaultCharset)
    {
        var suffix = charset.Length == 0 || charset == defaultCharset ? "" : $" CHARACTER SET {charset}";
        // Старите бази с диалект 1 пазят точните числа над 9 цифри като DOUBLE със знаци след запетаята.
        if (type is 7 or 8 or 16 or 26 && (scale < 0 || subType is 1 or 2) || type == 27 && scale < 0)
            return $"{(subType == 2 ? "DECIMAL" : "NUMERIC")}({(precision > 0 ? precision : type switch { 7 => 4, 8 => 9, 26 => 38, 27 => 15, _ => 18 })},{-scale})";
        return type switch
        {
            7 => "SMALLINT",
            8 => "INTEGER",
            10 => "FLOAT",
            12 => "DATE",
            13 => "TIME",
            14 => $"CHAR({length}){suffix}",
            16 => "BIGINT",
            17 or 23 => "BOOLEAN",
            24 => "DECFLOAT(16)",
            25 => "DECFLOAT(34)",
            26 => "INT128",
            27 => "DOUBLE PRECISION",
            28 => "TIME WITH TIME ZONE",
            29 => "TIMESTAMP WITH TIME ZONE",
            35 => "TIMESTAMP",
            37 => $"VARCHAR({length}){suffix}",
            261 => subType == 1 ? "BLOB SUB_TYPE TEXT" + suffix : subType == 0 ? "BLOB" : $"BLOB SUB_TYPE {subType}",
            _ => Tr($"тип {type}")
        };
    }

    public override async Task<IReadOnlyList<SqlTableInfo>> TablesAsync(string schema)
    {
        var known = await FactsAsync();
        return (await ReadAsync($"SELECT rf.RDB$RELATION_NAME, rf.RDB$FIELD_NAME, {Fields} FROM {Columns} WHERE COALESCE(rf.RDB$SYSTEM_FLAG, 0) = 0 " +
                "ORDER BY rf.RDB$RELATION_NAME, rf.RDB$FIELD_POSITION",
                reader => (Table: Word(reader, 0), Column: Word(reader, 1), Type: TypeText(reader, 2, known.Default))))
            .GroupBy(item => item.Table).Select(table => new SqlTableInfo(table.Key, table.Select(item => (item.Column, item.Type)).ToArray())).ToArray();
    }

    public override Task<SqlColumn[]> ColumnsAsync(SqlTable table) => UseAsync(async (connection, transaction, token) =>
    {
        var known = facts!;
        var name = Literal(table.Name);
        var found = await ReadAsync(connection, transaction, $"""
            SELECT rf.RDB$FIELD_NAME, CASE WHEN rf.RDB$NULL_FLAG = 1 OR f.RDB$NULL_FLAG = 1 THEN 1 ELSE 0 END,
                CASE WHEN f.RDB$COMPUTED_BLR IS NULL THEN 0 ELSE 1 END, CASE WHEN rf.RDB$DEFAULT_VALUE IS NULL AND f.RDB$DEFAULT_VALUE IS NULL THEN 0 ELSE 1 END,
                {(known.Identity ? "CASE WHEN rf.RDB$IDENTITY_TYPE IS NULL THEN 0 ELSE 1 END" : "0")}, {Fields}
            FROM {Columns} WHERE rf.RDB$RELATION_NAME = {name} ORDER BY rf.RDB$FIELD_POSITION
            """, reader => (Name: Word(reader, 0), Required: reader.GetInt32(1) == 1, Computed: reader.GetInt32(2) == 1, Default: reader.GetInt32(3) == 1,
                Identity: reader.GetInt32(4) == 1, Type: TypeText(reader, 5, known.Default)), token);
        if (found.Count == 0)
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        var keys = (await ReadAsync(connection, transaction, $"""
            SELECT k.RDB$CONSTRAINT_TYPE, k.RDB$CONSTRAINT_NAME, s.RDB$FIELD_NAME
            FROM RDB$RELATION_CONSTRAINTS k JOIN RDB$INDEX_SEGMENTS s ON s.RDB$INDEX_NAME = k.RDB$INDEX_NAME
            WHERE k.RDB$RELATION_NAME = {name} AND k.RDB$CONSTRAINT_TYPE IN ('PRIMARY KEY', 'UNIQUE')
            """, reader => (Type: Word(reader, 0), Name: Word(reader, 1), Column: Word(reader, 2)), token)).GroupBy(item => (item.Type, item.Name));
        // Без първичен ключ редът се намира по уникално ограничение, в което не може да има NULL.
        var key = keys.OrderBy(item => item.Key.Type == "PRIMARY KEY" ? 0 : 1).ThenBy(item => item.Key.Name, StringComparer.Ordinal)
            .FirstOrDefault(item => item.All(part => found.Any(column => column.Name == part.Column && (column.Required || item.Key.Type == "PRIMARY KEY"))))?
            .Select(part => part.Column).ToHashSet() ?? [];
        // В по-старите бази номера го слага тригер с генератор. Познава се по тригер преди добавяне, който ползва и колоната на ключа, и генератор.
        var numbered = key.Count == 0 ? [] : await NumberedAsync(connection, transaction, table, token);
        var (checks, domains) = await ChecksAsync(connection, transaction, name, token);
        return found.Select(column =>
        {
            var primary = key.Contains(column.Name);
            return new SqlColumn(column.Name, column.Type, primary, !column.Required && !primary,
                column.Computed ? FirebirdRowWriter.Computed : column.Identity ? primary ? FirebirdRowWriter.ServerKey : FirebirdRowWriter.HasDefault
                    : primary && numbered.Contains(column.Name) ? FirebirdRowWriter.TriggerKey : column.Default ? FirebirdRowWriter.HasDefault : "")
            {
                Choices = AllowedValues.FromChecks(checks, column.Name) ?? AllowedValues.FromChecks(domains[column.Name], "VALUE")
            };
        }).ToArray();
    });

    /// <summary>Ограниченията CHECK на таблицата и на домейните на колоните ѝ.</summary>
    private static async Task<(List<string> Table, ILookup<string, string> Domains)> ChecksAsync(FbConnection connection, FbTransaction transaction, string table, CancellationToken token)
    {
        try
        {
            var checks = await ReadAsync(connection, transaction, $"""
                SELECT DISTINCT k.RDB$CONSTRAINT_NAME, CAST(SUBSTRING(g.RDB$TRIGGER_SOURCE FROM 1 FOR 8000) AS VARCHAR(8000))
                FROM RDB$RELATION_CONSTRAINTS k JOIN RDB$CHECK_CONSTRAINTS c ON c.RDB$CONSTRAINT_NAME = k.RDB$CONSTRAINT_NAME JOIN RDB$TRIGGERS g ON g.RDB$TRIGGER_NAME = c.RDB$TRIGGER_NAME
                WHERE k.RDB$RELATION_NAME = {table} AND k.RDB$CONSTRAINT_TYPE = 'CHECK' AND g.RDB$TRIGGER_SOURCE IS NOT NULL ORDER BY 1
                """, reader => reader.GetString(1), token);
            var domains = await ReadAsync(connection, transaction, $"""
                SELECT rf.RDB$FIELD_NAME, CAST(SUBSTRING(f.RDB$VALIDATION_SOURCE FROM 1 FOR 8000) AS VARCHAR(8000)) FROM {Columns}
                WHERE rf.RDB$RELATION_NAME = {table} AND f.RDB$VALIDATION_SOURCE IS NOT NULL
                """, reader => (Column: Word(reader, 0), Check: reader.GetString(1)), token);
            return (checks, domains.ToLookup(item => item.Column, item => item.Check));
        }
        catch (FbException)
        {
            // В старите бази текстът може да е в друга кодировка. Без него само няма списък за избор.
            return ([], Array.Empty<string>().ToLookup(item => item));
        }
    }

    // Нечетните видове са преди промяната. Един тригер може да е за до три действия, всяко записано в по два бита: 1 е добавяне.
    private static bool IsBeforeInsert(long type) => type % 2 == 1 && type < 8192 && new[] { 1, 3, 5 }.Any(shift => (type + 1 >> shift & 3) == 1);

    public static bool IsNumeric(string type) => type is "SMALLINT" or "INTEGER" or "BIGINT" or "INT128" or "FLOAT" or "DOUBLE PRECISION" ||
        type.StartsWith("DECFLOAT", StringComparison.Ordinal) || type.StartsWith("NUMERIC", StringComparison.Ordinal) || type.StartsWith("DECIMAL", StringComparison.Ordinal);

    public static bool IsBinary(string type) => type.StartsWith("BLOB", StringComparison.Ordinal) && !IsLongText(type) ||
        type.EndsWith("CHARACTER SET OCTETS", StringComparison.Ordinal);

    public static bool IsLongText(string type) => type.StartsWith("BLOB SUB_TYPE TEXT", StringComparison.Ordinal);
    public static bool IsArray(string type) => type.EndsWith("[]", StringComparison.Ordinal);

    public override Column Describe(SqlColumn column) => new(column.Name, column.Nullable, !FirebirdRowWriter.CanWrite(column),
        IsLongText(column.Type) || column.Type.StartsWith("VARCHAR", StringComparison.Ordinal) && !IsBinary(column.Type) && column.Choices is null,
        Numeric: IsNumeric(column.Type) && !IsArray(column.Type))
    {
        Date = IsArray(column.Type) ? DateKind.None : column.Type == "DATE" ? DateKind.Date
            : !column.Type.StartsWith("TIMESTAMP", StringComparison.Ordinal) ? DateKind.None
            : column.Type.Contains("ZONE", StringComparison.Ordinal) ? DateKind.OffsetMoment : DateKind.Moment,
        Choices = column.Choices, Short = column.Type.StartsWith("VARCHAR", StringComparison.Ordinal)
    };

    public override Task<SqlPage> PageAsync(SqlTable table, SqlColumn[] columns, int? sort,
        bool descending, int size, long offset, SqlFilterGroup? filters, bool fullValues = false) => UseAsync(async (connection, transaction, token) =>
    {
        var inline = columns.Count(column => IsLongText(column.Type)) <= InlineTexts;
        await using var command = Command(connection, transaction, SelectRows(table, columns, sort, descending, filters, column => Shown(column, fullValues, inline)) +
            $" ROWS {offset + 1} TO {offset + size + 1}");
        return await ReadPageAsync(command, columns.Length, size, token);
    });

    private static string SelectRows(SqlTable table, SqlColumn[] columns, int? sort, bool descending, SqlFilterGroup? filters, Func<SqlColumn, string> shown)
    {
        List<string> order = [];
        if (sort is int sortIndex)
            order.Add(Sorted(columns[sortIndex]) + (descending ? " DESC" : " ASC"));
        order.AddRange(columns.Where((column, i) => column.Primary && i != sort).Select(column => Field(column) + " ASC"));
        return $"SELECT {string.Join(", ", columns.Select(column => $"{shown(column)} AS {Quote(column.Name)}"))} FROM {Quote(table.Name)} t" +
            Where(columns, filters) + (order.Count > 0 ? $" ORDER BY {string.Join(", ", order)}" : "");
    }

    private static string Field(SqlColumn column) => "t." + Quote(column.Name);

    // Големите двоични данни се броят, без да се четат. Точните числа идват като текст, за да се запазят нулите в края и всичките им цифри.
    private static string Shown(SqlColumn column, bool fullValues, bool inline)
    {
        var field = Field(column);
        return IsArray(column.Type) || IsBinary(column.Type) ? Size(column)
            : IsShownAsText(column.Type) ? $"CAST({field} AS VARCHAR(80))"
            : fullValues ? field
            : IsLongText(column.Type) ? inline ? Start(column) : $"SUBSTRING({field} FROM 1 FOR {Preview})"
            : Length(column.Type) > Preview ? $"SUBSTRING({field} FROM 1 FOR {Preview})" : field;
    }

    public static bool IsShownAsText(string type) => type.Contains('(') && IsNumeric(type) || type.EndsWith("TIME ZONE", StringComparison.Ordinal);

    public static bool IsNumber(string text) => Number().IsMatch(text);

    // При CSV числата остават числа, за да получат избрания десетичен знак. Само тези с 38 цифри не се събират в .NET.
    private static string Exported(SqlColumn column) => IsWide(column.Type) || column.Type.EndsWith("TIME ZONE", StringComparison.Ordinal)
        ? $"CAST({Field(column)} AS VARCHAR(80))" : IsArray(column.Type) || IsBinary(column.Type) ? Size(column) : Field(column);

    private static bool IsWide(string type) => type.StartsWith("DECFLOAT", StringComparison.Ordinal) || Length(type) > 18 && IsNumeric(type);

    // Първото число в скобите: дължина или брой цифри.
    public static int Length(string type) => LengthPart().Match(type) is { Success: true } match ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : 0;

    private static string Size(SqlColumn column) => IsArray(column.Type) ? $"CASE WHEN {Field(column)} IS NULL THEN NULL ELSE {TrSql("[масив]")} END"
        : $"'[' || OCTET_LENGTH({Field(column)}) || ' bytes]'";

    /// <summary>Началото на дългия текст заедно с реда. Иначе всеки текст е отделно питане до сървъра.</summary>
    private static string Start(SqlColumn column) => $"CAST(SUBSTRING({Field(column)} FROM 1 FOR {Preview}) AS VARCHAR({Preview}){column.Type["BLOB SUB_TYPE TEXT".Length..]})";

    private static string Sorted(SqlColumn column) => IsArray(column.Type) ? Size(column) : IsBinary(column.Type) ? $"OCTET_LENGTH({Field(column)})"
        : IsLongText(column.Type) ? Start(column) : Field(column);

    private static string Where(SqlColumn[] columns, SqlFilterGroup? filters)
    {
        if (filters is not { Conditions.Count: > 0 })
            return "";
        // Стойностите са в текста на заявката, защото при параметър сървърът отказва търсен текст, по-дълъг от колоната.
        return " WHERE (" + string.Join(filters.MatchAny ? " OR " : " AND ", filters.Conditions.Select(filter =>
        {
            var column = columns[filter.Column];
            var name = Field(column);
            if (filter.Operator is FilterOperator.IsNull or FilterOperator.IsNotNull)
                return filter.Operator == FilterOperator.IsNull ? $"{name} IS NULL" : $"{name} IS NOT NULL";
            if (IsArray(column.Type) || IsBinary(column.Type))
                name = Size(column);
            var numeric = IsNumeric(column.Type) && !IsArray(column.Type);
            if (filter.Operator == FilterOperator.Contains)
                // CONTAINING не различава главни и малки букви.
                return $"{name} CONTAINING {Literal(numeric ? filter.Value.Replace(NumberText.Separator, ".") : filter.Value)}";
            var value = Literal(filter.Value);
            if (numeric)
            {
                value = NumberText.Normalize(filter.Value).Trim();
                if (!Number().IsMatch(value))
                    throw new FormatException(Tr($"Въведи валидна числова стойност за филтъра. Десетичният знак е „{NumberText.Separator}“."));
                // 21.1 във FLOAT не е съвсем 21.1.
                if (column.Type == "FLOAT")
                    value = $"CAST({value} AS FLOAT)";
                // Число със степен в самата заявка минава през DOUBLE и губи точност.
                else if (column.Type.StartsWith("DECFLOAT", StringComparison.Ordinal))
                    value = Literal(value);
            }
            return $"{name} {filter.Operator switch
            {
                FilterOperator.Equal => "=",
                FilterOperator.Greater => ">",
                FilterOperator.Less => "<",
                _ => throw new ArgumentOutOfRangeException(nameof(filters))
            }} {value}";
        })) + ")";
    }

    public override Task<long> CountAsync(SqlTable table, SqlColumn[] columns, SqlFilterGroup? filters, CancellationToken cancellationToken) =>
        UseAsync(async (connection, transaction, token) =>
            (await ReadAsync(connection, transaction, $"SELECT COUNT(*) FROM {Quote(table.Name)} t" + Where(columns, filters), reader => reader.GetInt64(0), token)).Single(),
            cancellationToken, 120);

    public override Task<long?> EstimateAsync(SqlTable table, CancellationToken cancellationToken) => Task.FromResult<long?>(null);

    public override Task<long> ExportAsync(SqlTable table, SqlColumn[] columns, int? sort, bool descending,
        SqlFilterGroup? filters, char delimiter, string path, IProgress<long> progress, CancellationToken cancellationToken) =>
        UseAsync(async (connection, transaction, token) =>
        {
            await using var command = Command(connection, transaction, SelectRows(table, columns, sort, descending, filters, Exported));
            return await WriteCsvAsync(command, delimiter, path, progress, token);
        }, cancellationToken, 0);

    public override Task<SqlQueryResult> QueryAsync(string schema, string sql, CancellationToken cancellationToken) =>
        RunQueryAsync(sql, ReadQueryAsync, cancellationToken, Seconds);

    public override Task<long> ExportAsync(string schema, string sql, char delimiter, string path, IProgress<long> progress,
        CancellationToken cancellationToken) =>
        RunQueryAsync(sql, (command, token) => WriteCsvAsync(command, delimiter, path, progress, token), cancellationToken, 0);

    private async Task<T> RunQueryAsync<T>(string sql, Func<FbCommand, CancellationToken, Task<T>> read, CancellationToken cancellationToken, int seconds)
    {
        ReadOnlySql.ValidateFirebird(sql);
        sql = ReadOnlySql.WithoutComments(sql, Dialect);
        return await UseAsync(async (connection, transaction, token) =>
        {
            // Драйверът не чете всички часови зони и числа с над 28 цифри, а след това чака вечно отговор, който вече е получил.
            // Затова сървърът ги праща като текст. Преди това се пита кои колони са числа. По-старите от Firebird 4 нямат такива типове.
            if (facts!.Version >= 4)
            {
                await using (var described = Command(connection, transaction, sql))
                await using (var reader = await described.LoggedAsync(run => run.ExecuteReaderAsync(CommandBehavior.SchemaOnly, token)))
                    numbers.Value = Enumerable.Range(0, reader.FieldCount).Select(index => IsNumeric(reader.GetDataTypeName(index))).ToArray();
                await BindWideAsync(connection, transaction, token);
            }
            await using var command = Command(connection, transaction, sql);
            return await read(command, token);
        }, cancellationToken, seconds);
    }

    private static async Task BindWideAsync(FbConnection connection, FbTransaction transaction, CancellationToken token)
    {
        foreach (var type in new[] { "TIME ZONE", "DECFLOAT", "INT128" })
        {
            await using var bind = Command(connection, transaction, $"SET BIND OF {type} TO VARCHAR");
            await bind.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
        }
    }

    // Кои колони на текущата заявка са числа, макар да идват като текст.
    private readonly AsyncLocal<bool[]?> numbers = new();

    private async Task<Facts> FactsAsync()
    {
        if (facts is null)
            await TestAsync();
        return facts!;
    }

    /// <summary>Отваря връзка с транзакция само за четене, изпълнява работата извън нишката на прозореца и обяснява честите грешки.</summary>
    /// <param name="unchanged">При запис: какво да се каже след грешка. Транзакцията я потвърждава самата работа. Без него е само за четене.</param>
    /// <param name="snapshot">Четенето е към един момент.</param>
    /// <param name="seconds">След толкова време работата се прекъсва. Нула е без ограничение.</param>
    private Task<T> UseAsync<T>(Func<FbConnection, FbTransaction, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default,
        int seconds = Seconds, string? unchanged = null, bool snapshot = false) => Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            using var limited = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            if (seconds > 0)
                limited.CancelAfter(TimeSpan.FromSeconds(seconds));
            var token = limited.Token;
            // Грешката, от която е тръгнало всичко. Затварянето след нея може да хвърли друга, която не казва нищо.
            Exception? first = null;
            try
            {
                facts ??= await ReadFactsAsync(token);
                await using var connection = await OpenAsync(facts.Charset, token);
                await using var transaction = snapshot ? await BeginSnapshotAsync(connection, token) : await BeginAsync(connection, token, unchanged is not null);
                try
                {
                    return await work(connection, transaction, token);
                }
                catch (Exception error)
                {
                    first = error;
                    throw;
                }
            }
            catch (Exception) when (first is UnknownOutcomeException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
                throw;
            }
            catch (Exception error) when (linked.IsCancellationRequested)
            {
                throw new OperationCanceledException(Tr("Прекъснато."), error, linked.Token);
            }
            catch (Exception error) when (limited.IsCancellationRequested)
            {
                throw new InvalidOperationException(Tr("Сървърът не отговори навреме. Заявката е тежка или сървърът е натоварен."), error);
            }
            catch (Exception error) when ((first ?? error) is FbException found)
            {
                if (found.ErrorCode == LoginRefused)
                    throw found;
                throw new InvalidOperationException(Explain(found) + (unchanged is null ? "" : $" {unchanged}"), found);
            }
            catch (Exception error) when ((first ?? error) is OverflowException or ArgumentException or InvalidCastException or IndexOutOfRangeException)
            {
                throw new InvalidOperationException(Tr("Драйверът за Firebird не може да прочете някоя от стойностите. Превърни я в текст с CAST(колона AS VARCHAR(80))."), first ?? error);
            }
            catch (Exception) when (first is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
                throw;
            }
        });

    private async Task<FbConnection> OpenAsync(string wanted, CancellationToken token)
    {
        if (checkEncryption)
        {
            var address = new FbConnectionStringBuilder(connectionString);
            if (await IsTooOldToEncryptAsync(address.DataSource, address.Port, token))
                throw new InvalidOperationException(Tr("Сървърът не може да шифрова връзката и данните биха минали открито по мрежата. Паролата не е изпратена. " +
                    "Ако мрежата е твоя и ѝ имаш доверие, избери „Редактирай връзката“ и отметни „Позволи връзка без шифроване“."));
            checkEncryption = false;
        }
        var connection = new FbConnection(new FbConnectionStringBuilder(connectionString) { Charset = wanted }.ConnectionString).Named(Name);
        try
        {
            await connection.OpenAsync(token);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Предлага на сървъра само протоколите от Firebird 3 нататък (13, 15 и 16), които могат да шифроват. По-старият ги отказва още преди потребител и парола.
    /// </summary>
    private static async Task<bool> IsTooOldToEncryptAsync(string host, int port, CancellationToken token)
    {
        const int connect = 1, reject = 4, attach = 19, connectVersion = 3, generic = 1, lazySend = 5, modern = 0x8000;
        int[] versions = [13, 15, 16];
        // След версията и архитектурата са празни име на база, броят на протоколите и празни данни за потребителя.
        int[] words = [connect, attach, connectVersion, generic, 0, versions.Length, 0, .. versions.SelectMany((version, i) => (int[])[modern | version, generic, 0, lazySend, i])];
        var request = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(i * 4), words[i]);

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(token);
        limited.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new System.Net.Sockets.TcpClient();
        try
        {
            await client.ConnectAsync(host, port, limited.Token);
        }
        catch (Exception error) when (error is System.Net.Sockets.SocketException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            // До драйвера не се стига, защото следващият му опит може да успее и да прати паролата на непроверен сървър.
            throw new InvalidOperationException(NotFound, error);
        }
        try
        {
            var stream = client.GetStream();
            await stream.WriteAsync(request, limited.Token);
            var answer = new byte[4];
            await stream.ReadExactlyAsync(answer, limited.Token);
            return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(answer) == reject;
        }
        catch (Exception error) when (error is IOException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            // Без ясен отговор не се рискува паролата.
            throw new InvalidOperationException(Tr("Не може да се провери дали сървърът шифрова връзката. Паролата не е изпратена."), error);
        }
    }

    /// <summary>Вижда базата към един момент, без да спира записите в нея.</summary>
    private static async Task<FbTransaction> BeginSnapshotAsync(FbConnection connection, CancellationToken token) => await connection.BeginTransactionAsync(new FbTransactionOptions
    {
        TransactionBehavior = FbTransactionBehavior.Read | FbTransactionBehavior.Concurrency | FbTransactionBehavior.NoWait
    }, token);

    private static async Task<FbTransaction> BeginAsync(FbConnection connection, CancellationToken token, bool write = false) =>
        await connection.BeginTransactionAsync(write ? new FbTransactionOptions
        {
            // Ако друг в момента променя същия ред, се чака малко, вместо да се откаже веднага.
            TransactionBehavior = FbTransactionBehavior.Write | FbTransactionBehavior.ReadCommitted | FbTransactionBehavior.RecVersion | FbTransactionBehavior.Wait,
            WaitTimeout = TimeSpan.FromSeconds(10)
        } : new FbTransactionOptions
        {
            TransactionBehavior = FbTransactionBehavior.Read | FbTransactionBehavior.ReadCommitted | FbTransactionBehavior.RecVersion | FbTransactionBehavior.NoWait
        }, token);

    /// <summary>При първото свързване пита за кодировката и версията.</summary>
    private async Task<Facts> ReadFactsAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync("UTF8", token);
        await using var transaction = await BeginAsync(connection, token);
        var native = (await ReadAsync(connection, transaction, "SELECT RDB$CHARACTER_SET_NAME FROM RDB$DATABASE", reader => reader.IsDBNull(0) ? "" : Word(reader, 0), token)).Single();
        if (native.Length == 0)
            native = "NONE";
        var identity = (await ReadAsync(connection, transaction,
            "SELECT COUNT(*) FROM RDB$RELATION_FIELDS WHERE RDB$RELATION_NAME = 'RDB$RELATION_FIELDS' AND RDB$FIELD_NAME = 'RDB$IDENTITY_TYPE'",
            reader => reader.GetInt64(0), token)).Single() > 0;
        // В база без кодировка сървърът праща байтовете, както са записани. При нас те почти винаги са от програми за Windows с кирилица.
        return new Facts(charset.Length > 0 ? charset : native == "NONE" ? Cyrillic : "UTF8", native,
            Version().Match(connection.ServerVersion) is { Success: true } match ? int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) : 0, identity);
    }

    private static FbCommand Command(FbConnection connection, FbTransaction transaction, string sql) => new(sql, connection, transaction);

    private Task<List<T>> ReadAsync<T>(string sql, Func<DbDataReader, T> read, CancellationToken cancellationToken = default) =>
        UseAsync((connection, transaction, token) => ReadAsync(connection, transaction, sql, read, token), cancellationToken);

    private static async Task<List<T>> ReadAsync<T>(FbConnection connection, FbTransaction transaction, string sql, Func<DbDataReader, T> read, CancellationToken token)
    {
        await using var command = Command(connection, transaction, sql);
        List<T> rows = [];
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        while (await reader.ReadAsync(token))
            rows.Add(read(reader));
        return rows;
    }

    // Имената в системните таблици са допълнени с интервали.
    private static string Word(DbDataReader reader, int index) => reader.GetString(index).TrimEnd();

    private const int LoginRefused = 335544472;
    private static string NotFound => Tr("Сървърът не е намерен. Провери хоста и порта и дали Firebird е пуснат. Обичайният порт е 3050.");

    private static string Explain(FbException error)
    {
        var lines = error.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line != "Dynamic SQL Error" && !line.StartsWith("SQL error code", StringComparison.Ordinal)).ToArray();
        var text = lines.Length > 0 ? string.Join(" · ", lines) : error.Message;
        var reason = error.ErrorCode switch
        {
            335544721 => NotFound,
            335544344 => Tr("Сървърът не може да отвори файла на базата. Пътят е на самия сървър, а не на този компютър, и трябва да е целият или име от databases.conf."),
            335544375 => Tr("Базата не е достъпна в момента."),
            335544379 => Tr("Файлът на базата е от друга версия на Firebird и този сървър не може да го отвори."),
            335544336 or 335544345 => Tr("Друга програма променя същите данни. Опитай пак след малко."),
            335544453 => Tr("Таблицата се ползва от друга връзка или програма. Затвори я там и опитай пак."),
            335544352 => Tr("Потребителят няма нужното право."),
            335544347 => Tr("Задължителна колона е останала празна или стойността не е разрешена."),
            335544558 => Tr("Стойността не отговаря на проверка (CHECK) в таблицата."),
            335544665 or 335544349 => Tr("Вече има ред с тази стойност, а тя трябва да е уникална."),
            335544466 => Tr("Редът е свързан с друга таблица: липсва записът, към който сочи, или други редове сочат към него."),
            335544334 => Tr("Стойността не е от типа на колоната."),
            335544321 when text.Contains("transliterate", StringComparison.OrdinalIgnoreCase) || text.Contains("Malformed string", StringComparison.OrdinalIgnoreCase) =>
                Tr("Текстът има знаци, които ги няма в кодировката на връзката. Смени я от „Редактирай връзката“."),
            _ => null
        };
        return reason is null ? text : $"{reason} ({text})";
    }

    protected override bool IsNumeric(DbDataReader reader, int index) =>
        IsNumeric(reader.GetDataTypeName(index)) || numbers.Value is { } known && index < known.Length && known[index];

    protected override string? Text(DbDataReader reader, int index) => reader.GetValue(index) switch
    {
        string text => text,
        bool flag => flag ? "true" : "false",
        DateTime day when reader.GetDataTypeName(index) == "DATE" => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime moment => moment.ToString("yyyy-MM-dd HH:mm:ss.FFFF", CultureInfo.InvariantCulture),
        TimeSpan time => time.ToString(time.Ticks % TimeSpan.TicksPerSecond == 0 ? @"hh\:mm\:ss" : @"hh\:mm\:ss\.FFFF", CultureInfo.InvariantCulture),
        byte[] bytes => $"[{bytes.Length} bytes]",
        Array => Tr("[масив]"),
        double real => real.ToString("R", CultureInfo.InvariantCulture),
        float real => real.ToString("R", CultureInfo.InvariantCulture),
        IFormattable other => other.ToString(null, CultureInfo.InvariantCulture),
        var other => other.ToString()
    };

    private static string Quote(string identifier) => SqlDialect.Firebird.Quote(identifier);
    private static string Literal(string text) => $"'{text.Replace("'", "''")}'";

    [GeneratedRegex(@"\((\d+)")]
    private static partial Regex LengthPart();
    [GeneratedRegex(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$")]
    private static partial Regex Number();
    [GeneratedRegex(@"(?:Firebird|InterBase)\D*(\d+)")]
    private static partial Regex Version();
}
