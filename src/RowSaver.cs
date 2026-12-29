using Avalonia.Controls;

namespace HandyDb;

/// <summary>Пита и записва редовете на една таблица. Общо за таба на таблицата и за резултата от заявка.</summary>
/// <param name="host">Контролата, над чийто прозорец се появяват въпросите.</param>
internal sealed class RowSaver(Control host, SqlTable table, SqlColumn[] columns, TextBlock status, bool unlocked = false)
{
    public async Task<bool> SaveAsync(DemoRow[] rows)
    {
        if (AppSettings.Current.PreviewSql && !await ConfirmAsync(Tr("Преглед преди запис"),
                Tr($"Да запиша ли тези промени в {table.Schema}.{table.Name}?"), Tr("Запиши"),
                rows.Select(row => table.Browser.SaveStatement(table, columns, row))))
            return false;
        status.Text = Tr("Записване…");
        await table.Browser.SaveRowsAsync(table, columns, rows, unlocked);
        return true;
    }

    /// <summary>Записва събраните промени в една транзакция.</summary>
    public async Task<bool> CommitAsync(RowBatch batch)
    {
        // Грешна стойност се хваща още тук, преди въпроса.
        var statements = batch.Prepare(row => table.Browser.SaveStatement(table, columns, row), row => table.Browser.DeleteStatement(table, columns, row));
        if ((AppSettings.Current.PreviewSql || batch.Deleted.Count > 0) && !await ConfirmAsync(Tr("Преглед преди запис"),
                Tr($"Да запиша ли всички промени в {table.Schema}.{table.Name}? Минават заедно, в една транзакция.") +
                (batch.Deleted.Count > 0 ? Tr($" Редове за изтриване: {batch.Deleted.Count}. Това не може да се върне.") : ""),
                Tr("Запиши всички"), statements))
            return false;
        status.Text = Tr("Записване…");
        await table.Browser.WriteRowsAsync(table, columns, batch);
        return true;
    }

    public async Task<bool> DeleteAsync(DemoRow[] rows)
    {
        if (!await ConfirmAsync(Tr("Изтриване на редове"),
                Tr($"Да изтрия ли избраните редове ({rows.Length}) от {table.Schema}.{table.Name}? Това не може да се върне.") +
                (unlocked && rows.Length > 1 ? Tr(" При грешка по средата вече изтритите редове остават изтрити.") : ""),
                Tr("Изтрий"), rows.Select(row => table.Browser.DeleteStatement(table, columns, row))))
            return false;
        status.Text = Tr("Изтриване…");
        await table.Browser.DeleteRowsAsync(table, columns, rows, unlocked);
        return true;
    }

    private async Task<bool> ConfirmAsync(string title, string question, string action, IEnumerable<SqlStatement> statements) =>
        TopLevel.GetTopLevel(host) is Window owner && await Ui.ConfirmAsync(owner, title, question, action,
            string.Join("\n\n", statements.Select(statement => statement.Render())));
}
