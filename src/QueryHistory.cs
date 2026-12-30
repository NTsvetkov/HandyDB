using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

internal sealed record HistoryEntry(DateTime Time, string Connection, string Schema, string Sql, double Milliseconds, bool Failed);

internal static class QueryHistory
{
    private const int Limit = 500;
    // Общо знаци в заявките. Без това няколко огромни заявки биха направили всеки следващ запис бавен.
    private const int TextLimit = 5_000_000;
    private static readonly SemaphoreSlim Writing = new(1);
    private static readonly string PathToHistory = AppFolder.File("history.json");

    // След изчистване или отпадане на стари заявки табът отново пита преди затваряне.
    // Подменяме целия списък след успешен запис. Четенето от прозореца не чака диска.
    private static volatile HashSet<string> savedSql = [];
    public static bool Contains(string sql) => savedSql.Contains(sql);

    /// <summary>Най-новите са първи.</summary>
    public static List<HistoryEntry> Read()
    {
        try
        {
            return Load(PathToHistory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal static List<HistoryEntry> Load(string path)
    {
        try
        {
            // Повредената история е грешка при добавяне. Само изричното изчистване може да я замени.
            var entries = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(path));
            if (entries is null || entries.Any(entry => entry?.Sql is null || entry.Connection is null || entry.Schema is null))
                throw new JsonException(Tr("Файлът с историята съдържа невалидни записи."));
            return entries;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>
    /// Добавя изпълнението извън нишката на прозореца. Повторената заявка се мести най-отгоре. Връща текст на грешка едва след като е записано,
    /// защото старият код на процедура трябва да е тук, преди тя да се промени.
    /// </summary>
    public static Task<string?> AddAsync(HistoryEntry entry) => entry.Sql.Length > TextLimit
        ? Task.FromResult<string?>(Tr($"Текстът е над {TextLimit:N0} знака и не се пази в историята.")) : ChangeAsync(() =>
    {
        // Ако файлът в момента не се чете, записът спира, вместо да изтрие старата история.
        var entries = Load(PathToHistory);
        entries.RemoveAll(old => old.Sql == entry.Sql && old.Connection == entry.Connection && old.Schema == entry.Schema);
        entries.Insert(0, entry);
        return Newest(entries);
    });

    public static Task<string?> ClearAsync() => ChangeAsync(() => []);

    public static IEnumerable<HistoryEntry> Newest(IEnumerable<HistoryEntry> entries)
    {
        long length = 0;
        return entries.Take(Limit).TakeWhile(entry => (length += entry.Sql.Length) <= TextLimit);
    }

    private static Task<string?> ChangeAsync(Func<IEnumerable<HistoryEntry>> change) => Task.Run(async () =>
    {
        await Writing.WaitAsync();
        try
        {
            // Два прозореца от отделни процеси не бива да заменят един и същ стар списък.
            AppFolder.Create();
            using var guard = File.Open(PathToHistory + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Save(PathToHistory, change().ToArray());
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return Tr("Историята не беше записана: ") + error.Message;
        }
        finally
        {
            Writing.Release();
        }
    });

    internal static void Save(string path, IReadOnlyList<HistoryEntry> entries)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(entries));
            File.Move(temporary, path, overwrite: true);
            savedSql = entries.Select(entry => entry.Sql).ToHashSet(StringComparer.Ordinal);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

/// <summary>Връща избраната заявка или null.</summary>
internal sealed class HistoryDialog : Window
{
    // По-дълъг текст би забавил прозореца. „Вмъкни“ винаги дава целия.
    private const int PreviewLimit = 100_000;

    public HistoryDialog(List<HistoryEntry> entries)
    {
        Title = Tr("История на заявките");
        Width = 760;
        Height = 520;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var search = new TextBox { PlaceholderText = Tr("Търсене в заявка, база или връзка") };
        var list = new ListBox { ItemTemplate = new FuncDataTemplate<HistoryEntry>((entry, _) => entry is null ? null : Row(entry), false) };
        var preview = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        var insert = Ui.Button(Tr("Вмъкни"), primary: true, tip: Tr("Добавя заявката в края на редактора, без да я изпълнява"));
        insert.IsDefault = true;
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        var clear = Ui.Button(Tr("Изчисти историята"), Ui.Icons.Delete);
        clear.IsEnabled = entries.Count > 0;

        void Filter()
        {
            var text = search.Text?.Trim() ?? "";
            list.ItemsSource = entries.Where(entry => new[] { entry.Sql, entry.Schema, entry.Connection }
                .Any(part => part.Contains(text, StringComparison.OrdinalIgnoreCase))).ToArray();
            list.SelectedIndex = list.ItemCount > 0 ? 0 : -1;
        }

        void Insert()
        {
            if (list.SelectedItem is HistoryEntry entry)
                Close(entry.Sql);
        }

        list.SelectionChanged += (_, _) =>
        {
            var sql = (list.SelectedItem as HistoryEntry)?.Sql ?? "";
            preview.Text = sql.Length > PreviewLimit ? sql[..PreviewLimit] + "…" : sql;
            insert.IsEnabled = list.SelectedItem is HistoryEntry;
        };
        list.DoubleTapped += (_, _) => Insert();
        search.TextChanged += (_, _) => Filter();
        search.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Down or Key.Up) || list.ItemCount == 0)
                return;
            list.SelectedIndex = Math.Clamp(list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, list.ItemCount - 1);
            e.Handled = true;
        };
        insert.Click += (_, _) => Insert();
        cancel.Click += (_, _) => Close();
        clear.Click += async (_, _) =>
        {
            if (!await Ui.ConfirmAsync(this, Tr("Изчистване на историята"), Tr($"Да изтрия ли всички записани заявки ({entries.Count})?"), Tr("Изчисти")))
                return;
            if (await QueryHistory.ClearAsync() is { } error)
            {
                preview.Text = error;
                return;
            }
            entries.Clear();
            clear.IsEnabled = false;
            Filter();
        };

        var body = new Grid { RowDefinitions = new RowDefinitions("3*,8,2*"), Margin = new Thickness(0, 10) };
        body.Children.Add(list);
        Grid.SetRow(preview, 2);
        body.Children.Add(preview);
        var actions = new DockPanel();
        var confirm = Ui.Row(cancel, insert);
        DockPanel.SetDock(confirm, Dock.Right);
        actions.Children.Add(confirm);
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        actions.Children.Add(clear);
        var layout = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(search);
        layout.Children.Add(actions);
        layout.Children.Add(body);
        Content = layout;
        Filter();
        insert.IsEnabled = list.SelectedItem is not null;
        Opened += (_, _) => search.Focus();
    }

    private static Control Row(HistoryEntry entry)
    {
        var sql = new TextBlock
        {
            Text = string.Join(' ', entry.Sql.Split((char[]?)null, 60, StringSplitOptions.RemoveEmptyEntries)),
            FontFamily = Ui.Mono, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
        };
        var details = Ui.MutedText($"{entry.Time.ToLocalTime():g} · {entry.Connection} / {entry.Schema} · " +
            (entry.Failed ? Tr("с грешка") : $"{entry.Milliseconds:N0} ms"));
        return new StackPanel { Spacing = 2, Children = { sql, details } };
    }
}
