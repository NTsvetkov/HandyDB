using Microsoft.Data.Sqlite;

namespace HandyDb;

internal partial class SqliteBrowser
{
    /// <summary>Свойствата на самия файл. При Access те са други.</summary>
    protected virtual async Task AddFileInfoAsync(SqliteConnection connection, InfoLines lines, CancellationToken token)
    {
        async Task<string?> Pragma(string name) => (await ReadAsync(connection, "PRAGMA " + name, reader => InfoText(reader, 0), token)).FirstOrDefault();
        lines.Add(Tr("Кодировка"), await Pragma("encoding"));
        lines.Add(Tr("Журнал"), await Pragma("journal_mode"));
        long.TryParse(await Pragma("page_size"), out var page);
        long.TryParse(await Pragma("freelist_count"), out var free);
        lines.Add(Tr("Размер на страницата"), $"{page:N0} B");
        lines.AddSize(Tr("Празно място във файла"), page * free);
        lines.Add(Tr("Версия на структурата (user_version)"), await Pragma("user_version") is { } version and not "0" ? version : null);
        lines.Add(Tr("Чете се с"), "SQLite " + connection.ServerVersion);
    }

    public override Task<InfoLines> InfoAsync(string? schema, CancellationToken cancellationToken) => UseAsync(async (connection, token) =>
    {
        InfoLines lines = [];
        var file = new FileInfo(FilePath);
        lines.Add(Tr("Файл"), file.FullName);
        lines.AddSize(Tr("Общ размер"), file.Length);
        lines.Add(Tr("Последна промяна"), file.LastWriteTime);
        await AddFileInfoAsync(connection, lines, token);
        var kinds = await ReadAsync(connection, $"SELECT l.type = 'view' FROM {Listed}", reader => reader.GetBoolean(0), token);
        lines.Add(Tr("Таблици"), kinds.Count(view => !view));
        lines.AddSome(Tr("Изгледи"), kinds.Count(view => view));
        foreach (var (type, count) in await ReadAsync(connection, "SELECT type, count(*) FROM sqlite_schema WHERE type IN ('index', 'trigger') AND sql IS NOT NULL GROUP BY type",
                     reader => (reader.GetString(0), reader.GetInt64(1)), token))
            lines.AddSome(type == "index" ? Tr("Индекси") : Tr("Тригери"), count);
        return lines;
    }, cancellationToken);

    protected override Task<TableInfo> ReadInfoAsync(SqlTable table, CancellationToken cancellationToken) => UseAsync(async (connection, token) =>
    {
        InfoLines lines = [];
        if (await ReadAsync(connection, "SELECT type, wr, strict FROM pragma_table_list WHERE schema = 'main' AND name = @name COLLATE NOCASE", reader =>
            {
                lines.Add(Tr("Особености"), string.Join(", ", new[] { reader.GetInt64(1) != 0 ? "WITHOUT ROWID" : "", reader.GetInt64(2) != 0 ? "STRICT" : "" }.Where(part => part.Length > 0)));
                return reader.GetString(0);
            }, token, ("@name", table.Name)) is not [var type])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        lines.AddSome(Tr("Тригери"), (await ReadAsync(connection, "SELECT count(*) FROM sqlite_schema WHERE type = 'trigger' AND tbl_name = @name COLLATE NOCASE",
            reader => reader.GetInt64(0), token, ("@name", table.Name))).Single());
        return new TableInfo(type switch { "view" => Tr("изглед"), "virtual" => Tr("виртуална таблица"), _ => Tr("таблица") }, type == "view", null, false, lines);
    }, cancellationToken);
}
