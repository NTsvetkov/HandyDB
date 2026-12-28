using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Информация за една таблица, схема или база. Чете се при отваряне, а редовете на голяма таблица се броят само от бутона.</summary>
internal sealed class InfoWindow : Window
{
    // Базите без приблизителен брой се питат веднага, но само колкото списъкът с таблици чака Firebird.
    private static readonly TimeSpan QuickCount = TimeSpan.FromSeconds(4);

    private readonly Grid grid = new() { ColumnDefinitions = new("Auto,*"), RowSpacing = 7, ColumnSpacing = 18, Margin = new Thickness(0, 0, 12, 0) };
    private readonly TextBlock status = Ui.MutedText(Tr("Зареждане…"));
    private readonly Button copy = Ui.Button(Tr("Копирай"), Ui.Icons.Copy);
    private readonly SelectableTextBlock rowsText = Value("");
    private readonly Button count = Ui.Button(Tr("Преброй точно"), tip: Tr("Сървърът чете цялата таблица. При много редове отнема време."));
    private readonly CancellationTokenSource closed = new();
    private readonly SqlBrowser browser;
    private readonly SqlTable? table;
    private readonly List<(string Label, Func<string> Value)> shown = [];

    public InfoWindow(SqlTable table) : this(table.Browser, table, table.Name, $"{table.Browser.Name} / {table.Browser.Title(table.Schema)}", null) { }

    /// <param name="schema">Null е цялата база, когато в нея има схеми.</param>
    public InfoWindow(SqlBrowser browser, string? schema, string name) : this(browser, null, name, browser.Name, schema) { }

    private InfoWindow(SqlBrowser browser, SqlTable? table, string name, string place, string? schema)
    {
        (this.browser, this.table) = (browser, table);
        Title = Tr($"Информация · {name}");
        Width = 560;
        Height = 520;
        MinWidth = 380;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var title = new SelectableTextBlock { Text = name, FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var top = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 14), Children = { title, Ui.MutedText(place) } };
        DockPanel.SetDock(top, Dock.Top);
        copy.IsEnabled = false;
        copy.Click += async (_, _) => await CopyAsync();
        count.Click += async (_, _) => await CountAsync(null);
        var close = Ui.Button(Tr("Затвори"));
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        var buttons = Ui.Row(copy, close);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(0, 0, 12, 0);
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.AddRange([buttons, status]);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(16), Children = { top, bottom, new ScrollViewer { Content = grid } } };
        Opened += async (_, _) =>
        {
            close.Focus();
            await LoadAsync(schema);
        };
        Closed += (_, _) => closed.Cancel();
    }

    private async Task LoadAsync(string? schema)
    {
        TableInfo? info = null;
        try
        {
            if (table is null)
                foreach (var line in await browser.InfoAsync(schema, closed.Token))
                    Add(line.Label, Value(line.Value), () => line.Value);
            else
            {
                info = await browser.InfoAsync(table, closed.Token);
                Add(Tr("Вид"), Value(info.Kind), () => info.Kind);
                rowsText.Text = info.Rows is { } rows ? (info.Approximate ? "≈ " : "") + $"{rows:N0}" : Tr("не са преброени");
                count.IsVisible = info.Rows is null || info.Approximate;
                rowsText.VerticalAlignment = VerticalAlignment.Center;
                Add(Tr("Редове"), Ui.Row(rowsText, count), () => rowsText.Text ?? "");
                foreach (var line in info.Lines)
                    Add(line.Label, Value(line.Value), () => line.Value);
            }
            status.Text = info is { Approximate: true, Rows: not null } ? Tr("≈ е приблизителният брой, който сървърът пази.") : "";
            copy.IsEnabled = true;
        }
        catch (Exception error) when (IsProblem(error))
        {
            if (!closed.IsCancellationRequested)
                status.Text = error is OperationCanceledException ? Tr("Връзката е прекъсната.") : error.Message;
            return;
        }
        // Изгледът може да е тежка заявка, затова се брои само от бутона.
        if (info is { Rows: null, View: false })
            await CountAsync(QuickCount);
    }

    /// <param name="limit">Null чака до край.</param>
    private async Task CountAsync(TimeSpan? limit)
    {
        var before = rowsText.Text;
        using var time = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        if (limit is { } most)
            time.CancelAfter(most);
        count.IsEnabled = false;
        rowsText.Text = Tr("броене…");
        try
        {
            rowsText.Text = $"{await browser.CountAsync(table!, [], null, time.Token):N0}";
            count.IsVisible = false;
            status.Text = "";
        }
        catch (Exception error) when (IsProblem(error))
        {
            rowsText.Text = before;
            if (!closed.IsCancellationRequested)
                status.Text = time.IsCancellationRequested ? Tr("Таблицата е голяма и броенето е спряно. „Преброй точно“ чака до края.") : error.Message;
        }
        finally
        {
            count.IsEnabled = true;
        }
    }

    private static bool IsProblem(Exception error) => error is DbException or InvalidOperationException or OperationCanceledException or IOException or UnauthorizedAccessException;

    private void Add(string label, Control value, Func<string> text)
    {
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var name = Ui.Text(label).Use(TextBlock.ForegroundProperty, Ui.Muted);
        name.VerticalAlignment = value is SelectableTextBlock ? VerticalAlignment.Top : VerticalAlignment.Center;
        Grid.SetRow(name, row);
        Grid.SetRow(value, row);
        Grid.SetColumn(value, 1);
        grid.Children.AddRange([name, value]);
        shown.Add((label, text));
    }

    private static SelectableTextBlock Value(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private async Task CopyAsync()
    {
        if (Clipboard is not { } clipboard)
            return;
        await clipboard.SetTextAsync(string.Join(Environment.NewLine, shown.Select(line => $"{line.Label}: {line.Value()}").Prepend(Title!)));
        status.Text = Tr("Копирано.");
    }
}
