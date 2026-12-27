using Avalonia.Controls;

namespace HandyDb;

internal sealed record DatabaseSummary(string Name, long? Tables = null, long? Bytes = null);

/// <summary>Списък с базите на една връзка.</summary>
internal sealed class DatabaseListView : ObjectListView<DatabaseSummary>
{
    private readonly Func<IEnumerable<string>> names;
    private readonly Action<string> open;

    /// <summary>Връзката от дървото.</summary>
    public override SqlBrowser Browser { get; }

    public DatabaseListView(SqlBrowser browser, Func<IEnumerable<string>> names, Action<string> open, Action create, Action<string> drop)
        : base(Tr("Търси база"), Tr("Двоен клик отваря базата" + " · влачи я върху връзка в дървото, за да я копираш"),
            browser.Name, browser.AllowWrites, Ui.Icons.Database, SelectionMode.Single, Columns(browser))
    {
        Browser = browser;
        this.names = names;
        this.open = open;
        List.ContextMenu = new ContextMenu();
        List.ContextMenu.Opening += (_, e) => e.Cancel = Selected().Length == 0;
        AddDrop(Tr("Изтрий базата…"), items => drop(items[0].Name));
        AddCreate(Tr("Нова база"), create);
        DraggedTables.StartFrom(List, pressed => ItemAt(pressed) is { } item ? new DraggedTables(browser, item.Name, null) : null);
        if (browser is MySqlBrowser)
        {
            var sizes = Ui.Button(Tr("Покажи размерите"), tip: Tr("Сървърът отваря всички таблици, затова при много бази отнема време"));
            sizes.Click += async (_, _) => await RunAsync(ReadSizesAsync);
            Tools.Children.Add(sizes);
        }
        Show();
    }

    private static ListColumn<DatabaseSummary>[] Columns(SqlBrowser browser)
    {
        ListColumn<DatabaseSummary> name = new(Tr("Име"), "*", item => item.Name, item => item.Name);
        return browser is not MySqlBrowser ? [name] : [name,
            new(Tr("Таблици"), "100", item => $"{item.Tables:N0}", item => item.Tables ?? -1, Number: true),
            new(Tr("Размер"), "110", item => item.Bytes is { } bytes ? SqlBrowser.Size(bytes) : "", item => item.Bytes ?? -1, Number: true)];
    }

    protected override async Task ReadAsync(CancellationToken token)
    {
        All = names().Select(name => All.FirstOrDefault(item => item.Name == name) ?? new DatabaseSummary(name)).ToArray();
        Show();
        var counts = await Browser.TableCountsAsync(token);
        token.ThrowIfCancellationRequested();
        if (counts is not null)
            All = All.Select(item => item with { Tables = counts.GetValueOrDefault(item.Name) }).ToArray();
    }

    private async Task ReadSizesAsync(CancellationToken token)
    {
        foreach (var name in All.Select(item => item.Name).ToArray())
        {
            Status.Text = Tr($"Размер на {name}…");
            var bytes = (await Browser.SummariesAsync(name, details: true, token)).Sum(table => table.Bytes ?? 0);
            token.ThrowIfCancellationRequested();
            All = All.Select(item => item.Name == name ? item with { Bytes = bytes } : item).ToArray();
            Show();
        }
    }

    protected override void Open(DatabaseSummary item) => open(item.Name);

    protected override string Describe(DatabaseSummary[] selected)
    {
        var bytes = (selected.Length > 0 ? selected : Shown).Sum(item => item.Bytes ?? 0);
        return Tr($"{Shown.Count:N0} бази") + (bytes > 0 ? $" · {SqlBrowser.Size(bytes)}" : "");
    }
}
