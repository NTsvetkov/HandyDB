using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>За какво е информацията: връзка, база, схема, таблица, изглед или процедура.</summary>
/// <param name="Place">Къде е, под името.</param>
/// <param name="Browser">Null, докато връзката не е отворена.</param>
/// <param name="Schema">Null е цялата база, когато в нея има схеми.</param>
/// <param name="Profile">Само за самата връзка.</param>
/// <param name="Kind">За тригер, процедура и функция, за които няма какво друго да се прочете.</param>
internal sealed record InfoTarget(string Name, string Place, string Icon, SqlBrowser? Browser, SqlTable? Table = null, string? Schema = null,
    ConnectionProfile? Profile = null, string? Kind = null)
{
    public static InfoTarget Of(SqlTable table, bool view = false) =>
        new(table.Name, $"{table.Browser.Name} / {table.Browser.Title(table.Schema)}", view ? Ui.Icons.View : Ui.Icons.Table, table.Browser, table);

    public static InfoTarget Of(SqlSchema schema) => new(schema.Browser.Dialect.IsSqlite ? schema.Browser.Title(schema.Name) : schema.Name,
        schema.Browser.Name, schema.Browser is PostgresBrowser or SqlServerBrowser ? Ui.Icons.Schema : Ui.Icons.Database, schema.Browser, Schema: schema.Name);
}

/// <summary>Редовете с информация. Четат се при отваряне, а голяма таблица се брои само от бутона.</summary>
internal sealed class InfoView : UserControl
{
    // Базите без приблизителен брой се питат веднага, но само за малко. В колоната това е при всеки клик, затова е още по-кратко.
    private static readonly TimeSpan QuickCount = TimeSpan.FromSeconds(4), QuickClick = TimeSpan.FromSeconds(1);

    private readonly Grid grid;
    private readonly SelectableTextBlock rowsText = Value("");
    private readonly Button count = Ui.Button(Tr("Преброй точно"), tip: Tr("Сървърът чете цялата таблица. При много редове отнема време."));
    private readonly CancellationTokenSource closed = new();
    private readonly InfoTarget target;
    private readonly bool narrow;
    private readonly List<(string Label, Func<string> Value)> shown = [];

    public TextBlock Status { get; } = Ui.MutedText(Tr("Зареждане…"));

    /// <summary>Изключен е, докато всичко не се прочете.</summary>
    public Button Copy { get; }

    /// <param name="narrow">Името е над стойността, а не вляво от нея.</param>
    public InfoView(InfoTarget target, bool narrow = false)
    {
        (this.target, this.narrow) = (target, narrow);
        Copy = narrow ? Ui.IconButton(Ui.Icons.Copy, Tr("Копирай")) : Ui.Button(Tr("Копирай"), Ui.Icons.Copy);
        grid = new Grid { ColumnDefinitions = new(narrow ? "*" : "Auto,*"), RowSpacing = narrow ? 10 : 7, ColumnSpacing = 18, Margin = new Thickness(0, 0, 12, 0) };
        Status.TextWrapping = TextWrapping.Wrap;
        Copy.IsEnabled = false;
        Copy.Click += async (_, _) => await CopyAsync();
        count.Click += async (_, _) => await CountAsync(null);
        Content = new ScrollViewer { Content = grid };
    }

    /// <summary>Спира четенето, когато информацията вече не се вижда.</summary>
    public void Stop() => closed.Cancel();

    public async Task LoadAsync()
    {
        TableInfo? info = null;
        try
        {
            if (target.Profile is { } profile)
            {
                AddProfile(profile);
                if (target.Browser is { } server)
                    AddAll(await server.ServerInfoAsync(closed.Token));
            }
            else if (target.Kind is { } kind)
                Add(Tr("Вид"), Value(kind), () => kind);
            else if (target.Table is { } table)
            {
                info = await table.Browser.InfoAsync(table, closed.Token);
                Add(Tr("Вид"), Value(info.Kind), () => info.Kind);
                rowsText.Text = info.Rows is { } rows ? (info.Approximate ? "≈ " : "") + $"{rows:N0}" : Tr("не са преброени");
                count.IsVisible = info.Rows is null || info.Approximate;
                rowsText.VerticalAlignment = VerticalAlignment.Center;
                Add(Tr("Редове"), Ui.Row(rowsText, count), () => rowsText.Text ?? "");
                AddAll(info.Lines);
            }
            else
                AddAll(await target.Browser!.InfoAsync(target.Schema, closed.Token));
            Status.Text = info is { Approximate: true, Rows: not null } ? Tr("≈ е приблизителният брой, който сървърът пази.")
                : target is { Profile: not null, Browser: null } ? Tr("Връзката не е отворена. Отваря се с двоен клик.") : "";
            Copy.IsEnabled = true;
        }
        catch (Exception error) when (IsProblem(error))
        {
            if (!closed.IsCancellationRequested)
                Status.Text = error is OperationCanceledException ? Tr("Връзката е прекъсната.") : error.Message;
            return;
        }
        // Изгледът може да е тежка заявка, затова се брои само от бутона.
        if (info is { Rows: null, View: false })
            await CountAsync(narrow ? QuickClick : QuickCount);
    }

    private void AddProfile(ConnectionProfile profile)
    {
        InfoLines lines = [];
        // При отворена връзка видът и версията идват от самия сървър.
        if (target.Browser is null)
            lines.Add(Tr("Вид"), profile.Kind switch
            {
                DatabaseKind.PostgreSql => "PostgreSQL", DatabaseKind.Sqlite => "SQLite", DatabaseKind.SqlServer => "SQL Server", DatabaseKind.Firebird => "Firebird",
                DatabaseKind.Access => "Access", _ => "MySQL / MariaDB"
            });
        if (profile.Kind is DatabaseKind.Sqlite or DatabaseKind.Access)
            lines.Add(Tr("Файл"), target.Browser is null ? profile.Database : null);
        else
        {
            lines.Add(Tr("Хост"), profile.Host);
            lines.Add(Tr("Порт"), profile.Port.ToString());
            lines.Add(Tr("Потребител"), profile.User.Length > 0 ? profile.User : Tr("с профила в системата"));
        }
        lines.Add(Tr("Запис"), target.Browser?.AllowWrites ?? profile.AllowWrites ? Tr("разрешен") : Tr("само за четене"));
        AddAll(lines);
    }

    private void AddAll(InfoLines lines)
    {
        foreach (var line in lines)
            Add(line.Label, Value(line.Value), () => line.Value);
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
            rowsText.Text = $"{await target.Browser!.CountAsync(target.Table!, [], null, time.Token):N0}";
            count.IsVisible = false;
            Status.Text = "";
        }
        catch (Exception error) when (IsProblem(error))
        {
            rowsText.Text = before;
            if (!closed.IsCancellationRequested)
                Status.Text = time.IsCancellationRequested ? Tr("Таблицата е голяма и броенето е спряно. „Преброй точно“ чака до края.") : error.Message;
        }
        finally
        {
            count.IsEnabled = true;
        }
    }

    private static bool IsProblem(Exception error) => error is DbException or InvalidOperationException or OperationCanceledException or IOException or UnauthorizedAccessException;

    private void Add(string label, Control value, Func<string> text)
    {
        shown.Add((label, text));
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var name = Ui.Text(label).Use(TextBlock.ForegroundProperty, Ui.Muted);
        if (narrow)
        {
            name.FontSize = Ui.SmallSize;
            var pair = new StackPanel { Spacing = 1, Children = { name, value } };
            Grid.SetRow(pair, row);
            grid.Children.Add(pair);
            return;
        }
        name.VerticalAlignment = value is SelectableTextBlock ? VerticalAlignment.Top : VerticalAlignment.Center;
        Grid.SetRow(name, row);
        Grid.SetRow(value, row);
        Grid.SetColumn(value, 1);
        grid.Children.AddRange([name, value]);
    }

    private static SelectableTextBlock Value(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private async Task CopyAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard,
            string.Join(Environment.NewLine, shown.Select(line => $"{line.Label}: {line.Value()}").Prepend(Tr($"Информация · {target.Name}"))));
        Status.Text = Tr("Копирано.");
    }
}
