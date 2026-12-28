namespace HandyDb;

internal sealed partial class FirebirdBrowser
{
    // В база без кодировка сървърът не знае каква е тя, затова се вижда и с коя се четат текстовете.
    private static string CharsetText(Facts known) => known.Default == "NONE" ? Tr($"NONE (текстовете се четат като {known.Charset})") : known.Default;

    public override Task<InfoLines> InfoAsync(string? schema, CancellationToken cancellationToken) => UseAsync(async (connection, transaction, token) =>
    {
        InfoLines lines = [];
        await ReadAsync(connection, transaction, """
            SELECT m.MON$DATABASE_NAME, RDB$GET_CONTEXT('SYSTEM', 'ENGINE_VERSION'), m.MON$ODS_MAJOR, m.MON$ODS_MINOR, m.MON$PAGE_SIZE, m.MON$PAGES,
                m.MON$SQL_DIALECT, CAST(m.MON$CREATION_DATE AS TIMESTAMP), m.MON$FORCED_WRITES,
                (SELECT r.RDB$OWNER_NAME FROM RDB$RELATIONS r WHERE r.RDB$RELATION_NAME = 'RDB$DATABASE')
            FROM MON$DATABASE m
            """, reader =>
            {
                lines.Add(Tr("Сървър"), "Firebird " + InfoText(reader, 1));
                lines.Add(Tr("Файл на сървъра"), InfoText(reader, 0));
                lines.Add(Tr("Собственик"), InfoText(reader, 9));
                lines.Add(Tr("Кодировка"), CharsetText(facts!));
                lines.AddSize(Tr("Общ размер"), InfoNumber(reader, 4) * InfoNumber(reader, 5));
                lines.Add(Tr("Размер на страницата"), $"{InfoNumber(reader, 4):N0} B");
                lines.Add(Tr("Версия на файла"), $"ODS {InfoText(reader, 2)}.{InfoText(reader, 3)}");
                lines.Add(Tr("Диалект"), InfoText(reader, 6));
                // При връщане от архив датата е на връщането.
                lines.Add(Tr("Създадена"), InfoMoment(reader, 7));
                lines.Add(Tr("Веднага на диска (Forced Writes)"), InfoNumber(reader, 8) == 1 ? Tr("да") : Tr("не"));
                return 0;
            }, token);
        await ReadAsync(connection, transaction, """
            SELECT (SELECT COUNT(*) FROM RDB$RELATIONS r WHERE COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0 AND r.RDB$VIEW_BLR IS NULL),
                (SELECT COUNT(*) FROM RDB$RELATIONS r WHERE COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0 AND r.RDB$VIEW_BLR IS NOT NULL),
                (SELECT COUNT(*) FROM RDB$TRIGGERS r WHERE COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0),
                (SELECT COUNT(*) FROM RDB$PROCEDURES r WHERE COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0),
                (SELECT COUNT(*) FROM RDB$GENERATORS r WHERE COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0)
            FROM RDB$DATABASE
            """, reader =>
            {
                lines.Add(Tr("Таблици"), reader.GetInt64(0));
                lines.AddSome(Tr("Изгледи"), reader.GetInt64(1));
                lines.AddSome(Tr("Тригери"), reader.GetInt64(2));
                lines.AddSome(Tr("Процедури"), reader.GetInt64(3));
                lines.AddSome(Tr("Генератори"), reader.GetInt64(4));
                return 0;
            }, token);
        return lines;
    }, cancellationToken);

    protected override Task<TableInfo> ReadInfoAsync(SqlTable table, CancellationToken cancellationToken) => UseAsync(async (connection, transaction, token) =>
    {
        InfoLines lines = [];
        if (await ReadAsync(connection, transaction, $"""
            SELECT CASE WHEN r.RDB$VIEW_BLR IS NULL THEN 0 ELSE 1 END, r.RDB$RELATION_TYPE, r.RDB$OWNER_NAME, r.RDB$EXTERNAL_FILE,
                (SELECT COUNT(*) FROM RDB$TRIGGERS g WHERE g.RDB$RELATION_NAME = r.RDB$RELATION_NAME AND COALESCE(g.RDB$SYSTEM_FLAG, 0) = 0)
            FROM {Listed} AND r.RDB$RELATION_NAME = {Literal(table.Name)}
            """, reader =>
            {
                lines.Add(Tr("Собственик"), InfoText(reader, 2));
                lines.Add(Tr("Кодировка на базата"), CharsetText(facts!));
                lines.Add(Tr("Външен файл"), InfoText(reader, 3));
                lines.AddSome(Tr("Тригери"), reader.GetInt64(4));
                return (View: reader.GetInt32(0) == 1, Type: InfoNumber(reader, 1) ?? 0);
            }, token) is not [var found])
            throw new InvalidOperationException(Tr("Таблицата вече не съществува."));
        return new TableInfo(found.View ? Tr("изглед") : found.Type switch { 2 => Tr("външна таблица"), 4 or 5 => Tr("временна таблица"), _ => Tr("таблица") }, found.View, null, false, lines);
    }, cancellationToken);
}
