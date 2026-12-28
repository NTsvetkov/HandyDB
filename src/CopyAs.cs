namespace HandyDb;

/// <summary>Избраните клетки като текст за друга програма.</summary>
internal static class CopyAs
{
    /// <summary>Таблица на Markdown, каквато показват Slack, Mattermost и GitHub.</summary>
    public static string Markdown(IReadOnlyList<Column> columns, IEnumerable<string?[]> rows)
    {
        List<string> lines =
        [
            Line(columns.Select(column => Escape(column.Name))),
            Line(columns.Select(column => column.Numeric ? "---:" : "---"))
        ];
        lines.AddRange(rows.Select(row => Line(row.Select((value, index) =>
            value is null ? "NULL" : Escape(columns[index].Numeric ? NumberText.Display(value)! : value)))));
        return string.Join(Environment.NewLine, lines);

        static string Line(IEnumerable<string> cells) => $"| {string.Join(" | ", cells)} |";
        // Нов ред или черта в стойността биха развалили таблицата.
        static string Escape(string text) => text.Replace("|", "\\|").ReplaceLineEndings("<br>");
    }

    /// <summary>Същото като експорта в CSV: със заглавия, а NULL е празно поле.</summary>
    public static string Csv(IReadOnlyList<Column> columns, IEnumerable<string?[]> rows, char delimiter) =>
        string.Join(Environment.NewLine, rows.Select(row => string.Join(delimiter, row.Select((value, index) => CsvExport.Field(value, columns[index].Numeric, delimiter))))
            .Prepend(string.Join(delimiter, columns.Select(column => CsvExport.Field(column.Name, false, delimiter)))));

    /// <summary>По една заявка за всеки ред. Колоните, които сървърът попълва сам или стойността им не се вижда цяла, се пропускат.</summary>
    /// <param name="shortened">Стойностите са прочетени само за преглед и дългите са съкратени.</param>
    public static (string Text, string[] Skipped) Inserts(SqlTable table, SqlColumn[] columns, IEnumerable<DemoRow> rows, bool shortened)
    {
        var writable = columns.Select(column => !table.Browser.Describe(column).Generated).ToArray();
        var statements = rows.Select(row =>
        {
            var copy = new DemoRow(new string?[columns.Length], isNew: true);
            for (var index = 0; index < columns.Length; index++)
            {
                if (!writable[index] || row.IsNew && !row.Changes.ContainsKey(index))
                    continue;
                if (shortened && row.Value(index) is { Length: >= ShownLength })
                    throw new InvalidOperationException(Tr($"В {columns[index].Name} има дълъг текст, който тук може да е съкратен. Разреши записа за връзката, за да се прочете целият."));
                copy.Set(index, row.Value(index));
            }
            return table.Browser.SaveStatement(table, columns, copy).Render(anyMode: true);
        });
        return (string.Join(Environment.NewLine, statements), columns.Where((_, index) => !writable[index]).Select(column => column.Name).ToArray());
    }

    /// <summary>Толкова знака от дългите текстове се четат, когато таблицата е само за преглед.</summary>
    public const int ShownLength = 400;
}
