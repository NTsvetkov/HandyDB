using System.Text;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.Data.Common;

namespace HandyDb;

internal delegate Task<long> CsvAction(char delimiter, string path, IProgress<long> progress, CancellationToken cancellationToken);
internal delegate Task<long> SqlAction(string path, IProgress<long> progress, CancellationToken cancellationToken);

internal static class CsvExport
{
    // Excel очаква „;“, когато десетичният знак е запетая.
    public static char Delimiter => NumberText.Separator == "," ? ';' : ',';

    /// <summary>NULL е празно поле, а празният текст е "".</summary>
    public static string Field(string? value, bool numeric, char delimiter)
    {
        if (value is null)
            return "";
        var text = numeric ? NumberText.Display(value)! : value;
        return text.Length == 0 || text.AsSpan().IndexOfAny("\"\r\n\t") >= 0 || text.Contains(delimiter) || text != text.Trim()
            ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }

    /// <summary>Записва във временен файл, за да не остане недовършен експорт на мястото на стар файл.</summary>
    public static async Task WriteAsync(string path, Func<TextWriter, Task> write, bool bom = true, string newLine = "\r\n")
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom)))
            {
                writer.NewLine = newLine;
                await write(writer);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Бутон с избор на вида файл. По време на експорта го прекъсва. Sql е null, когато редовете нямат таблица, в която да се върнат.</summary>
    public static Button Button(TextBlock status, string tip, Func<(string Name, CsvAction Csv, SqlAction? Sql)?> source)
    {
        var button = Ui.Button(Tr("Експорт"), Ui.Icons.Export, tip: tip);
        CancellationTokenSource? running = null;
        button.Click += (_, _) =>
        {
            if (running is not null)
            {
                running.Cancel();
                return;
            }
            if (source() is not { } export)
                return;
            var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
            void Add(string label, string extension, SqlAction run)
            {
                var item = new MenuItem { Header = label };
                item.Click += async (_, _) => await SaveAsync(export.Name, extension, run);
                menu.Items.Add(item);
            }
            void AddCsv(string label, string extension, char delimiter) =>
                Add(label, extension, (path, progress, token) => export.Csv(delimiter, path, progress, token));
            // Първи е този, който Excel отваря направо.
            foreach (var delimiter in Delimiter == ';' ? ";," : ",;")
                AddCsv(Tr($"CSV с „{delimiter}“{(delimiter == Delimiter ? Tr(" (за Excel)") : "")}…"), "csv", delimiter);
            AddCsv(Tr("Текст с табулации…"), "tsv", '\t');
            if (export.Sql is { } sql)
                Add(Tr("SQL с INSERT…"), "sql", sql);
            menu.ShowAt(button);
        };
        return button;

        async Task SaveAsync(string name, string extension, SqlAction run)
        {
            if (running is not null || TopLevel.GetTopLevel(button)?.StorageProvider is not { } storage)
                return;

            using var request = running = new CancellationTokenSource();
            var idle = button.Content;
            try
            {
                var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = Tr("Експорт"), SuggestedFileName = $"{name}.{extension}", DefaultExtension = extension,
                    ShowOverwritePrompt = true, FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = [$"*.{extension}"] }]
                });
                if (file?.TryGetLocalPath() is not { } path || request.IsCancellationRequested)
                    return;

                button.Content = Ui.Row(Ui.Icon(Ui.Icons.Stop), Ui.Text(Tr("Прекъсни експорта")));
                status.Text = Tr("Експорт…");
                var finished = false;
                var progress = new Progress<long>(rows =>
                {
                    if (!finished)
                        status.Text = Tr($"Експорт… {rows:N0} реда");
                });
                try
                {
                    var count = await run(path, progress, request.Token);
                    finished = true;
                    status.Text = Tr($"Експортирани редове: {count:N0} · {path}");
                }
                finally
                {
                    finished = true;
                }
            }
            catch (OperationCanceledException)
            {
                status.Text = Tr("Експортът е прекъснат. Файлът не е записан.");
            }
            catch (Exception error) when (error is DbException or IOException or UnauthorizedAccessException or
                                          InvalidOperationException or FormatException or OverflowException)
            {
                status.Text = Tr("Експортът не успя: ") + error.Message;
            }
            finally
            {
                running = null;
                button.Content = idle;
            }
        }
    }
}
