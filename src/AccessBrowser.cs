using System.Data.Common;
using System.Globalization;
using JackcessDotNet;
using Microsoft.Data.Sqlite;

namespace HandyDb;

/// <summary>
/// Файл на Access. Данните се прехвърлят във временен файл на SQLite и всичко се чете от него, затова не е нужен инсталиран Access и
/// работи и под Linux. Когато файлът се промени, се прехвърля наново. Записват се само редове, в копие на файла, което после го замества.
/// </summary>
internal sealed class AccessBrowser : SqliteBrowser
{
    private readonly string source;
    private readonly string password;
    private bool allowRows;
    private readonly SemaphoreSlim refreshing = new(1);
    private (long Length, DateTime Written) stamp;
    private Dictionary<string, string> refusals = [];
    private bool backedUp;
    private string format = "";

    public AccessBrowser(string name, string path, string password = "", bool allowRows = false) : base(name, AccessCache.NewFile())
    {
        var full = System.IO.Path.GetFullPath(path);
        source = File.Exists(full) ? File.ResolveLinkTarget(full, true)?.FullName ?? full : full;
        (this.password, this.allowRows) = (password, allowRows);
    }

    public override string FilePath => source;
    public override string NoWrites => Tr("Във файл на Access се записват само редове. Структурата се променя с Access.");
    public override IReadOnlyList<RoutineKind> RoutineKinds => [];
    protected override bool AllowRowWrites => allowRows;
    public override bool Writable
    {
        get => allowRows;
        // При следващото четене файлът се зарежда наново, за да се види в кои таблици не може да се записва.
        set => (allowRows, stamp) = (value, default);
    }
    // Access не различава малки и големи букви в ключовете, затова връзките ги пази библиотеката, а не временният файл.
    protected override bool ChecksKeys => false;

    public override bool NeedsPassword(DbException error) => error is AccessPasswordException;

    public override void Disconnect()
    {
        base.Disconnect();
        AccessCache.Delete(path);
    }

    protected override Task AddFileInfoAsync(SqliteConnection connection, InfoLines lines, CancellationToken token)
    {
        lines.Add(Tr("Версия на файла"), format.Replace("Access", "Access "));
        lines.Add(Tr("Кодировка"), format == "Access97" ? Tr("кодова страница на Windows") : "Unicode");
        lines.Add(Tr("Парола"), password.Length > 0 ? Tr("да") : Tr("не"));
        return Task.CompletedTask;
    }

    // Таблица без ключ няма как да посочи ред и тук, защото скритият номер е само на временния файл.
    public override async Task<SqlColumn[]> ColumnsAsync(SqlTable table) =>
        (await base.ColumnsAsync(table)).Where(column => column.Extra != SqliteRowWriter.HiddenKey).ToArray();

    public override async Task<WriteAccess> WriteAccessAsync(SqlTable table, SqlColumn[] columns)
    {
        var access = await base.WriteAccessAsync(table, columns);
        return access.Reason is null && refusals.TryGetValue(table.Name, out var refusal) ? new(Tr("не може да се записва"), refusal) : access;
    }

    protected override async Task PrepareAsync(CancellationToken token)
    {
        await refreshing.WaitAsync(token);
        try
        {
            var now = Stamp();
            if (now == stamp)
                return;
            var fresh = password.Length > 0 && now.Length <= AccessCache.MemoryLimit ? AccessCache.NewMemory() : AccessCache.NewFile();
            try
            {
                refusals = Import(fresh, token);
            }
            catch
            {
                AccessCache.Delete(fresh);
                throw;
            }
            var old = path;
            (path, stamp) = (fresh, now);
            AccessCache.Delete(old);
        }
        finally
        {
            refreshing.Release();
        }
    }

    private (long Length, DateTime Written) Stamp()
    {
        var file = new FileInfo(source);
        return file.Exists ? (file.Length, file.LastWriteTimeUtc)
            : throw new InvalidOperationException(Tr($"Файлът {source} не е намерен. Може да е преместен или дискът да не е свързан."));
    }

    private Database Open(string file, bool write)
    {
        try
        {
            // Access 97 не казва с коя кодировка е писан файлът и ползва тази на компютъра.
            var codePage = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            return Database.Open(file, new DatabaseOpenOptions { ReadOnly = !write, Password = password, Access97CodePage = codePage is > 0 and < 1200 or > 1201 and < 1259 ? codePage : null });
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            throw Problem(error);
        }
    }

    private static Exception Problem(Exception error) => error switch
    {
        AccessPasswordException => error,
        System.Security.Authentication.InvalidCredentialException => new AccessPasswordException(Tr("Файлът иска парола или въведената не е вярна."), error),
        DatabaseInUseException => new InvalidOperationException(Tr("Файлът е зает от друга програма, например Access. Затвори го там и опитай пак."), error),
        UnauthorizedAccessException => new InvalidOperationException(Tr("Няма права върху файла или папката му. ") + error.Message, error),
        ConstraintViolationException or ColumnValueTooLongException => new InvalidOperationException(Tr("Правило в базата не допуска промяната. Нищо не е записано. ") + error.Message, error),
        _ when error.GetType() == typeof(InvalidOperationException) => error,
        _ => new InvalidOperationException(Tr("Файлът на Access не може да се ползва: ") + error.Message, error)
    };

    private static string Quote(string name) => SqlDialect.Sqlite.Quote(name);
    private static string Literal(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>Прехвърля целия файл. Връща таблиците, в които не може да се записва, и защо.</summary>
    private Dictionary<string, string> Import(string file, CancellationToken token)
    {
        using var database = Open(source, write: false);
        format = database.FileFormat.ToString();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, ForeignKeys = false }.ConnectionString);
        connection.Open();
        void Run(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        // Файлът е временен и при прекъсване просто се прави наново.
        Run("PRAGMA journal_mode = MEMORY; PRAGMA synchronous = OFF; BEGIN");
        Dictionary<string, string> refused = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var relations = database.GetRelationships().Where(relation => relation.HasReferentialIntegrity).ToArray();
            var tables = database.GetTableNames().Select(database.GetTable).ToArray();
            var names = tables.Select(table => table.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var table in tables)
            {
                token.ThrowIfCancellationRequested();
                if (format == "Access97")
                    refused[table.Name] = Tr("Файловете от Access 97 са само за четене.");
                else if (HasRule(table.Properties))
                    refused[table.Name] = Tr("Таблицата има правило за проверка, което само Access може да изчисли.");

                var key = table.Indexes.FirstOrDefault(index => index.IsPrimaryKey)?.Columns.Select(column => column.Column.Name).ToArray() ?? [];
                List<string> lines = [];
                foreach (var column in table.Columns)
                {
                    var numbered = key is [var only] && only == column.Name && IsCounter(column);
                    lines.Add($"{Quote(column.Name)} " + (numbered ? "INTEGER PRIMARY KEY AUTOINCREMENT" : TypeOf(column) + (column.IsRequired || key.Contains(column.Name) ? " NOT NULL" : "") +
                        (DefaultOf(column) is { Length: > 0 } standard ? $" DEFAULT {standard}" : "")));
                }
                if (key.Length > 0 && !(key.Length == 1 && IsCounter(table.Columns.Single(column => column.Name == key[0]))))
                    lines.Add($"PRIMARY KEY ({string.Join(", ", key.Select(Quote))})");
                foreach (var relation in relations.Where(relation => relation.ToTableName.Equals(table.Name, StringComparison.OrdinalIgnoreCase) && names.Contains(relation.FromTableName)))
                    lines.Add($"FOREIGN KEY ({string.Join(", ", relation.ToColumnNames.Select(Quote))}) REFERENCES {Quote(relation.FromTableName)} ({string.Join(", ", relation.FromColumnNames.Select(Quote))})" +
                        (relation.CascadeUpdates ? " ON UPDATE CASCADE" : "") + (relation.CascadeDeletes ? " ON DELETE CASCADE" : relation.CascadeNullOnDelete ? " ON DELETE SET NULL" : ""));
                Run($"CREATE TABLE {Quote(table.Name)} (\n  {string.Join(",\n  ", lines)}\n)");

                using (var insert = connection.CreateCommand())
                {
                    insert.CommandText = $"INSERT INTO {Quote(table.Name)} VALUES ({string.Join(", ", table.Columns.Select((_, i) => $"@p{i}"))})";
                    var parameters = table.Columns.Select((_, i) => insert.Parameters.Add(new SqliteParameter { ParameterName = $"@p{i}" })).ToArray();
                    foreach (var row in table.Rows)
                    {
                        token.ThrowIfCancellationRequested();
                        for (var i = 0; i < parameters.Length; i++)
                            parameters[i].Value = Stored(row[table.Columns[i].Name]);
                        insert.ExecuteNonQuery();
                    }
                }
                // Следващият номер е след последния, който Access е дал, дори редът да е изтрит.
                if (key is [var single] && IsCounter(table.Columns.Single(column => column.Name == single)))
                    Run($"DELETE FROM sqlite_sequence WHERE name = {Literal(table.Name)}; INSERT INTO sqlite_sequence VALUES ({Literal(table.Name)}, {table.LastAutoNumber})");
            }
            // Имената на индексите в SQLite са общи за целия файл.
            foreach (var table in tables)
                foreach (var index in table.Indexes.Where(index => !index.IsPrimaryKey && !index.IsForeignKey))
                {
                    var name = index.Name;
                    if (!names.Add(name))
                        for (var number = 1; !names.Add(name = $"{table.Name}_{index.Name}{(number > 1 ? number : "")}"); number++) { }
                    Run($"CREATE {(index.IsUnique ? "UNIQUE " : "")}INDEX {Quote(name)} ON {Quote(table.Name)} ({string.Join(", ", index.Columns.Select(column => Quote(column.Column.Name) + (!column.IsAscending ? " DESC" : "")))})");
                }
            Run("COMMIT");
            if (allowRows && refused.Count < tables.Length)
                AddRefusals(refused);
            return refused;
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            throw Problem(error);
        }
    }

    // Дали таблицата приема записи се разбира само от файл, отворен за запис, а истинският не бива да се отваря така.
    private void AddRefusals(Dictionary<string, string> refused)
    {
        var copy = AccessCache.NewFile();
        try
        {
            File.Copy(source, copy);
            File.SetAttributes(copy, FileAttributes.Normal);
            using var database = Open(copy, write: true);
            foreach (var name in database.GetTableNames())
                if (database.GetTable(name).InsertRefusal is { } refusal)
                    refused.TryAdd(name, Refusal(refusal));
        }
        finally
        {
            AccessCache.Delete(copy);
        }
    }

    private static string Refusal(string text) => text.Contains("sorts in order", StringComparison.Ordinal)
        ? Tr("Таблицата има текстов индекс, подреден по правилата на определен език, например кирилица. Само Access може да го поддържа.")
        : Tr("В тази таблица може да записва само Access. ") + text;

    private static bool IsCounter(JackcessDotNet.Column column) => column is { IsAutoNumber: true, DataType: DataType.Int32 };

    private static bool HasRule(PropertyMap properties) => properties["ValidationRule"] is string { Length: > 0 };

    // INT, а не INTEGER, защото SQLite сам би номерирал ключ от тип INTEGER.
    private static string TypeOf(JackcessDotNet.Column column) => column.DataType switch
    {
        DataType.Boolean => "BOOLEAN",
        DataType.Byte => "TINYINT",
        DataType.Int16 => "SMALLINT",
        DataType.Int32 => "INT",
        DataType.Int64 => "BIGINT",
        DataType.Currency => "CURRENCY",
        DataType.Single => "REAL",
        DataType.Double => "DOUBLE",
        DataType.Decimal => $"DECIMAL({column.Precision},{column.Scale})",
        DataType.DateTime or DataType.DateTimeExtended => "DATETIME",
        DataType.Text => $"VARCHAR({column.MaxLength})",
        DataType.Memo => "TEXT",
        DataType.Guid => "GUID",
        _ => "BLOB"
    };

    /// <summary>Стойността по подразбиране за SQLite. Празно, когато я няма, и null, когато само Access може да я изчисли.</summary>
    private static string? DefaultOf(JackcessDotNet.Column column)
    {
        var text = (column.Properties["DefaultValue"] as string ?? "").Trim().TrimStart('=').Trim();
        if (text.Length == 0 || column.IsAutoNumber)
            return "";
        if (text.Length > 1 && text[0] == text[^1] && text[0] is '"' or '\'' && !text[1..^1].Contains(text[0]))
            return Literal(text[1..^1]);
        return text.ToUpperInvariant() switch
        {
            "NULL" => "",
            "TRUE" or "YES" or "ON" => "1",
            "FALSE" or "NO" or "OFF" => "0",
            "NOW()" => "(datetime('now', 'localtime'))",
            "DATE()" => "(date('now', 'localtime') || ' 00:00:00')",
            _ => decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(CultureInfo.InvariantCulture) : null
        };
    }

    private static object Stored(object? value) => value switch
    {
        null or DBNull => DBNull.Value,
        bool flag => flag ? 1L : 0L,
        byte or short or int or long => Convert.ToInt64(value),
        // Иначе 0.1 от тип Single би се видяло като 0.10000000149.
        float real => double.Parse(real.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        double real => real,
        decimal number => (double)number,
        DateTime moment => moment.ToString(moment.Millisecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        Guid guid => guid.ToString("D"),
        string or byte[] => value,
        _ => DBNull.Value
    };

    /// <param name="typed">Числото е написано от човек, с неговия десетичен знак.</param>
    private static object? Parse(JackcessDotNet.Column column, string? text, bool typed)
    {
        if (text is null)
            return null;
        var number = (typed ? NumberText.Normalize(text) : text).Trim();
        try
        {
            decimal Exact() => decimal.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
            // Дробно число не бива да се закръгли незабелязано.
            decimal Whole() => Exact() is var value && value == decimal.Truncate(value) ? value : throw new FormatException();
            return column.DataType switch
            {
                DataType.Boolean => Exact() != 0,
                DataType.Byte => (byte)Whole(),
                DataType.Int16 => (short)Whole(),
                DataType.Int32 => (int)Whole(),
                DataType.Int64 => (long)Whole(),
                DataType.Currency => Exact() is var money && decimal.Round(money, 4) == money ? money : throw new FormatException(),
                DataType.Decimal => Exact() is var value && decimal.Round(value, column.Scale) == value ? value : throw new FormatException(),
                DataType.Single => float.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture),
                DataType.Double => double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture),
                DataType.DateTime => DateTime.ParseExact(text.Trim(), ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd'T'HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None),
                DataType.Guid => Guid.Parse(text),
                DataType.Text or DataType.Memo => text,
                _ => throw new InvalidOperationException(Tr($"{column.Name} не може да се променя оттук."))
            };
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            throw new FormatException(Tr($"„{text}“ не става за {column.Name} ({TypeOf(column)}).") +
                (column.DataType == DataType.DateTime ? Tr(" Датата се пише като 2026-12-31 или 2026-12-31 23:59:00.") : ""), error);
        }
    }

    protected override async Task StoreAsync(SqliteConnection connection, SqlTable table, SqlColumn[] columns, RowBatch batch, IReadOnlyList<DemoRow> done, Dictionary<DemoRow, object[]> keys,
        CancellationToken token)
    {
        // Държи се до самата подмяна, за да не може друга програма да запише нещо, което копието би изтрило.
        using var held = Hold();
        if (Stamp() != stamp)
            throw new InvalidOperationException(Tr("Файлът току-що е променен от друга програма. Обнови с F5 и опитай пак. Нищо не е записано."));
        // Копието е до файла, за да го замести наведнъж.
        var copy = $"{source}.{Guid.NewGuid():N}.tmp";
        try
        {
            CopyTo(copy);
            using (var database = Open(copy, write: true))
            {
                database.VerifyIndexes = true;
                var target = database.GetTable(table.Name);
                if (target.InsertRefusal is { } refusal)
                    throw new InvalidOperationException(Refusal(refusal) + Tr(" Нищо не е записано."));
                foreach (var row in done)
                {
                    batch.Failed = row;
                    if (batch.Deletes(row))
                        target.Delete(Find(target, keys[row]));
                    else
                        keys[row] = await SaveAsync(connection, table, target, columns, row, keys[row], token);
                }
                batch.Failed = null;
            }
            using (var database = Open(copy, write: false))
            {
                // Прочита се наново от диска, преди да замести истинския файл.
                var target = database.GetTable(table.Name);
                RowId? Place(DemoRow row) => target.FindRowByPrimaryKey(Key(target, keys[row]))?.Id;
                // Нов ред може да е получил ключа на изтрит. Кои ключове са еднакви, решава индексът: за Access „ABC“ и „abc“ са едно.
                var present = batch.Saved.Select(Place).ToHashSet();
                if (present.Contains(null) || batch.Deleted.Any(row => keys.ContainsKey(row) && Place(row) is { } found && !present.Contains(found)) || target.Rows.LongCount() != target.RowCount)
                    throw new InvalidOperationException(Tr("Проверката на записания файл не мина. Нищо не е записано."));
            }
            token.ThrowIfCancellationRequested();
            // Под Linux заключването се спазва само от програми, които го проверяват.
            RequireNoLockFile();
            if (Stamp() != stamp)
                throw new InvalidOperationException(Tr("Файлът току-що е променен от друга програма. Нищо не е записано."));
            if (!backedUp)
            {
                // Старото копие може да е с по-широки права или на друг потребител, затова не се пише върху него.
                File.Delete(BackupPath);
                CopyTo(BackupPath);
            }
            backedUp = true;
            File.Replace(copy, source, null);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException or FormatException))
        {
            throw error is IOException and not DatabaseInUseException ? new InvalidOperationException(Tr($"{error.Message} Нищо не е записано."), error) : Problem(error);
        }
        finally
        {
            File.Delete(copy);
        }

        void CopyTo(string file)
        {
            held.Position = 0;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var target = new FileStream(file, options);
            // Копието не бива да е достъпно за повече хора от самия файл, още преди в него да има данни.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(target.SafeFileHandle, File.GetUnixFileMode(held.SafeFileHandle));
            held.CopyTo(target);
        }
    }

    /// <summary>Файлът, какъвто е бил преди първия запис в тази връзка.</summary>
    public string BackupPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(source)!,
        Tr($"{System.IO.Path.GetFileNameWithoutExtension(source)} (преди Handy DB){System.IO.Path.GetExtension(source)}"));

    protected override void Stored(bool deleting) =>
        // Изтриването може да е повлякло и редове от други таблици, затова всичко се чете наново.
        stamp = deleting ? default : Stamp();

    private static string Busy => Tr("Файлът е отворен в Access или в друга програма. Затвори го там и опитай пак. Нищо не е записано.");

    private void RequireNoLockFile()
    {
        // Под Linux не личи кой държи файла, а само че до него има заключване от Access.
        if (!OperatingSystem.IsWindows() && new[] { ".ldb", ".laccdb" }.Any(end => File.Exists(System.IO.Path.ChangeExtension(source, end))))
            throw new InvalidOperationException(Busy);
    }

    /// <summary>Отваря файла така, че никой друг да не може да пише в него. Под Windows разрешението за изтриване е нужно за самата подмяна.</summary>
    private FileStream Hold()
    {
        RequireNoLockFile();
        try
        {
            return new FileStream(source, FileMode.Open, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException(Busy);
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Tr("Файлът е само за четене или нямаш права върху него. Нищо не е записано."));
        }
    }

    private static object?[] Key(Table table, object[] key) => table.Indexes.Single(index => index.IsPrimaryKey).Columns
        .Select(part => table.Columns.Single(column => column.Name == part.Column.Name))
        // Ключовете идват в реда на колоните, а индексът може да ги подрежда иначе.
        .Select(column => Parse(column, Convert.ToString(key[KeyColumns(table).IndexOf(column.Name)], CultureInfo.InvariantCulture), typed: false)).ToArray();

    private static List<string> KeyColumns(Table table)
    {
        var parts = table.Indexes.Single(index => index.IsPrimaryKey).Columns.Select(part => part.Column.Name).ToHashSet();
        return table.Columns.Select(column => column.Name).Where(parts.Contains).ToList();
    }

    private static Row Find(Table table, object[] key) => table.FindRowByPrimaryKey(Key(table, key)!) ??
        throw new InvalidOperationException(Tr("Редът не е намерен във файла на Access. Нищо не е записано."));

    /// <summary>Записва реда във файла и връща във временната база точно това, което е записано.</summary>
    private static async Task<object[]> SaveAsync(SqliteConnection connection, SqlTable table, Table target, SqlColumn[] columns, DemoRow edited, object[] key, CancellationToken token)
    {
        var fields = columns.Select(column => target.Columns.Single(field => field.Name == column.Name)).ToArray();
        if (edited.Changes.Keys.Select(i => fields[i]).FirstOrDefault(field => HasRule(field.Properties)) is { } ruled)
            throw new InvalidOperationException(Tr($"{ruled.Name} има правило за проверка, което само Access може да изчисли. Нищо не е записано."));
        var names = KeyColumns(target);
        var where = string.Join(" AND ", names.Select((name, i) => $"{Quote(name)} IS @key{i}"));
        Row row;
        if (edited.IsNew)
        {
            row = new Row();
            for (var i = 0; i < fields.Length; i++)
            {
                if (edited.Changes.TryGetValue(i, out var typed))
                {
                    row[fields[i].Name] = Parse(fields[i], typed, typed: true);
                    continue;
                }
                var standard = DefaultOf(fields[i]);
                if (standard is null)
                    throw new InvalidOperationException(Tr($"Попълни {fields[i].Name}. Стойността по подразбиране е {fields[i].Properties["DefaultValue"]} и само Access може да я изчисли."));
                if (standard.Length == 0)
                    continue;
                await using var read = connection.CreateCommand();
                read.CommandText = $"SELECT CAST({Quote(fields[i].Name)} AS TEXT) FROM {Quote(table.Name)} WHERE {where}";
                for (var part = 0; part < key.Length; part++)
                    read.Parameters.AddWithValue($"@key{part}", key[part]);
                row[fields[i].Name] = Parse(fields[i], await read.ExecuteScalarAsync(token) as string, typed: false);
            }
            target.Insert(row);
        }
        else
        {
            row = Find(target, key);
            foreach (var (i, value) in edited.Changes)
                row[fields[i].Name] = Parse(fields[i], value, typed: true);
            target.Update(row);
        }

        await using var update = connection.CreateCommand();
        update.CommandText = $"UPDATE {Quote(table.Name)} SET {string.Join(", ", fields.Select((field, i) => $"{Quote(field.Name)} = @p{i}"))} WHERE {where}";
        for (var i = 0; i < fields.Length; i++)
            update.Parameters.AddWithValue($"@p{i}", Stored(row.TryGetValue(fields[i].Name, out var saved) ? saved : fields[i].DataType == DataType.Boolean ? false : null));
        for (var part = 0; part < key.Length; part++)
            update.Parameters.AddWithValue($"@key{part}", key[part]);
        await update.ExecuteNonQueryAsync(token);
        return names.Select(name => Stored(row[name])).ToArray();
    }
}

internal sealed class AccessPasswordException(string message, Exception inner) : DbException(message, inner);

/// <summary>
/// Временните копия. Името на файла носи номера на програмата, за да се изтрие и след прекъсване. Базите с парола се държат само в паметта,
/// за да не остане съдържанието им на диска без защита.
/// </summary>
internal static class AccessCache
{
    private static readonly string Folder = AppFolder.File("access");
    private static readonly Lazy<bool> Clean = new(() =>
    {
        AppFolder.Create();
        Directory.CreateDirectory(Folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove(own: true);
        Remove(own: false);
        return true;
    });

    public static string NewFile() => Clean.Value ? Path.Combine(Folder, $"{Environment.ProcessId}-{Guid.NewGuid():N}.db") : "";

    // SQLite побира до 1 GB в паметта, а прехвърлената база може да е по-голяма от файла.
    public const long MemoryLimit = 400L << 20;
    private const string MemoryPrefix = "file:/handy-";
    // Базата в паметта съществува, докато има отворена връзка към нея.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SqliteConnection> Memory = new();

    public static bool InMemory(string file) => file.StartsWith(MemoryPrefix, StringComparison.Ordinal);

    public static bool Exists(string file) => InMemory(file) ? Memory.ContainsKey(file) : File.Exists(file);

    public static string NewMemory()
    {
        var file = $"{MemoryPrefix}{Guid.NewGuid():N}?vfs=memdb";
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString);
        connection.Open();
        Memory[file] = connection;
        return file;
    }

    /// <summary>Изтрива останалото от прекъсната програма, без да чака следващото отваряне на Access.</summary>
    public static void Sweep()
    {
        try
        {
            if (Directory.Exists(Folder))
                _ = Clean.Value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Ще се опита пак при отваряне на файл на Access.
        }
    }

    public static void Delete(string file)
    {
        if (InMemory(file))
        {
            if (Memory.TryRemove(file, out var connection))
                connection.Dispose();
            return;
        }
        try
        {
            File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Още се чете. Изтрива се при затваряне на програмата.
        }
    }

    private static void Remove(bool own)
    {
        foreach (var file in Directory.GetFiles(Folder))
            if (int.TryParse(Path.GetFileName(file).Split('-')[0], out var id) && (own ? id == Environment.ProcessId : id != Environment.ProcessId && !IsRunning(id)))
                Delete(file);
    }

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(id);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
