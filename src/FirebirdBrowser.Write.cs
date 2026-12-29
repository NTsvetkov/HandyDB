using System.Data;
using System.Text;
using FirebirdSql.Data.FirebirdClient;

namespace HandyDb;

internal sealed partial class FirebirdBrowser
{
    private static readonly string Unchanged = Tr("Нищо не е записано.");

    public override async Task<WriteAccess> WriteAccessAsync(SqlTable table, SqlColumn[] columns)
    {
        if (!AllowWrites)
            return new(Tr("записът е изключен"), Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."));
        var found = await ReadAsync($"""
            SELECT CASE WHEN r.RDB$VIEW_BLR IS NULL THEN 0 ELSE 1 END, COALESCE(r.RDB$RELATION_TYPE, 0), d.MON$READ_ONLY
            FROM RDB$RELATIONS r CROSS JOIN MON$DATABASE d WHERE r.RDB$RELATION_NAME = {Literal(table.Name)}
            """, reader => (View: reader.GetInt32(0) == 1, Kind: reader.GetInt32(1), Closed: reader.GetInt32(2) == 1));
        if (found is not [var target])
            return new(Tr("няма я"), Tr("Таблицата вече не съществува."));
        if (target.View)
            return new(Tr("изглед"), Tr("Изгледите са само за четене."));
        if (target.Closed)
            return new(Tr("базата е само за четене"), Tr("Базата е отбелязана на сървъра като само за четене."));
        if (target.Kind is 4 or 5)
            return new(Tr("временна таблица"), Tr("Редовете във временната таблица се виждат само от връзката, която ги е записала."));
        if (target.Kind == 2)
            return new(Tr("външна таблица"), Tr("Данните ѝ са в отделен файл на сървъра и не могат да се променят оттук."));
        if (!columns.Any(column => column.Primary))
            return new(Tr("няма ключ"), Tr("Таблицата няма първичен ключ или уникално ограничение без NULL, затова един ред не може да се посочи еднозначно."));
        if (columns.Any(column => column.Primary && !FirebirdRowWriter.IsComparable(column)))
            return new(Tr("неподдържан ключ"), Tr("Ключът е двоичен и не се поддържа при запис."));
        return WriteAccess.Full;
    }

    public override SqlStatement SaveStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => FirebirdRowWriter.Save(table, columns, row);
    public override SqlStatement DeleteStatement(SqlTable table, SqlColumn[] columns, DemoRow row) => FirebirdRowWriter.Delete(table, columns, row);

    public override async Task WriteRowsAsync(SqlTable table, SqlColumn[] columns, RowBatch batch)
    {
        batch.Prepare(row => FirebirdRowWriter.Save(table, columns, row), row => FirebirdRowWriter.Delete(table, columns, row));
        if ((await WriteAccessAsync(table, columns)).Reason is { } reason)
            throw new InvalidOperationException(reason);
        CheckCharset((await FactsAsync()).Charset, columns, batch.Saved);
        var key = columns.Index().Where(item => item.Item.Primary).ToArray();
        var saved = await UseAsync(async (connection, transaction, token) =>
        {
            Dictionary<DemoRow, string?[]> keys = [];
            await batch.RunAsync(new RowCommands
            {
                Save = async (row, statement) =>
                {
                    await using var command = Of(statement);
                    if (row.IsNew)
                    {
                        // Номерът може да идва от тригер. RETURNING го връща такъв, какъвто е записан.
                        command.CommandText += $"\nRETURNING {string.Join(", ", key.Select(item => Quote(item.Item.Name)))}";
                        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
                        if (!await reader.ReadAsync(token))
                            throw new InvalidOperationException(Tr($"Тригер в базата е спрял операцията. {Unchanged}"));
                        keys[row] = Enumerable.Range(0, key.Length).Select(index => reader.IsDBNull(index) ? null : Text(reader, index)).ToArray();
                        return;
                    }
                    if (await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token)) is var affected && affected != 1)
                        throw Refused(affected);
                    keys[row] = key.Select(item => row.Values[item.Index]).ToArray();
                },
                Delete = async (_, statement) =>
                {
                    await using var command = Of(statement);
                    return await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                },
                Finds = async statement =>
                {
                    await using var command = Of(statement);
                    return await command.LoggedAsync(run => run.ExecuteScalarAsync(token)) is not null;
                },
                Run = async sql =>
                {
                    await using var command = Command(connection, transaction, sql);
                    await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                },
                // Външен ключ и повтаряща се стойност.
                DependsOnOthers = error => error is FbException { ErrorCode: 335544466 or 335544665 or 335544349 },
                Refused = Refused
            });
            Dictionary<DemoRow, string?[]> saved = [];
            foreach (var row in batch.Saved)
            {
                batch.Failed = row;
                Dictionary<string, object?> parameters = [];
                var where = string.Join(" AND ", key.Select((item, i) => FirebirdRowWriter.Is(item.Item, Field(item.Item), keys[row][i], $"@old{i}", parameters)));
                await using var command = Of(new($"SELECT {string.Join(", ", columns.Select(column => Shown(column, fullValues: true, inline: false)))} FROM {Quote(table.Name)} t WHERE {where}", parameters));
                if ((await ReadPageAsync(command, columns.Length, 1, token)).Rows is not [var values])
                    throw new InvalidOperationException(Tr($"Тригер в базата е преместил или изтрил записания ред. {Unchanged}"));
                saved[row] = values;
            }
            // Прекъсване точно тук би оставило неясно дали е записано.
            await batch.CommitAsync(() => transaction.CommitAsync(CancellationToken.None), _ => false);
            return saved;

            FbCommand Of(SqlStatement statement)
            {
                var command = Command(connection, transaction, statement.Text);
                foreach (var (name, value) in statement.Parameters)
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                return command;
            }
        }, seconds: 60 + batch.Saved.Count + batch.Deleted.Count, unchanged: Unchanged);
        foreach (var row in batch.Saved)
            row.Accept(saved[row]);

        static InvalidOperationException Refused(int found) => new(found > 1 ? Tr($"Ключът сочи към повече от един ред. {Unchanged}")
            : Tr($"Редът е променен или изтрит от друга програма. {Unchanged}"));
    }

    // Драйверът мълчаливо подменя с „?“ знаците, които ги няма в Windows-1251.
    private static void CheckCharset(string charset, SqlColumn[] columns, IEnumerable<DemoRow> rows)
    {
        if (charset != Cyrillic)
            return;
        var encoding = Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        foreach (var (index, value) in rows.SelectMany(row => row.Changes))
            try
            {
                encoding.GetByteCount(value ?? "");
            }
            catch (EncoderFallbackException error)
            {
                var sign = error.CharUnknown != 0 ? error.CharUnknown.ToString() : $"{error.CharUnknownHigh}{error.CharUnknownLow}";
                throw new InvalidOperationException(Tr($"Знакът „{sign}“ в {columns[index].Name} го няма в кодировката на връзката (Windows-1251). {Unchanged}"));
            }
    }
}
