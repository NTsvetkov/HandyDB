using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HandyDb;

/// <summary>Списък с таблиците на една база. Имената се виждат веднага, а броят и размерът идват след тях.</summary>
internal sealed class TableListView : ObjectListView<SqlTableSummary>
{
    private readonly Action<SqlTable> open;
    // Натиснат избран ред не променя избора, докато не се разбере дали започва влачене.
    private SqlTableSummary? postponed;

    public SqlSchema Schema { get; }
    public override SqlBrowser Browser => Schema.Browser;

    public TableListView(SqlSchema schema, Action<SqlTable> open, Action<SqlTable> openStructure, Action<SqlSchema> create, Action<SqlSchema, string[]> drop)
        : base(Tr("Търси таблица"), schema.Browser switch
        {
            MySqlBrowser => Tr("Ctrl или Shift избира няколко · влачи ги върху база в дървото, за да ги копираш"),
            SqliteBrowser => Tr("Ctrl или Shift избира няколко · влачи ги върху друг отворен файл в дървото, за да ги копираш"),
            _ => Tr("Двоен клик отваря таблицата")
        }, $"{schema.Browser.Name} / {(schema.Browser is SqliteBrowser ? schema.Browser.Title(schema.Name) : schema.Name)}", schema.Browser.AllowWrites, Ui.Icons.Table, SelectionMode.Multiple,
            Columns(schema.Browser))
    {
        Schema = schema;
        this.open = open;
        var openItem = new MenuItem { Header = Tr("Отвори") };
        openItem.Click += (_, _) => OpenSelected();
        var structure = new MenuItem { Header = Tr("Структура на таблицата") };
        structure.Click += (_, _) =>
        {
            if (Selected() is [var item])
                openStructure(item.Table);
        };
        List.ContextMenu = new ContextMenu { Items = { openItem, structure } };
        AddDrop(Tr("Изтрий…"), items => drop(schema, items.Select(item => item.Table.Name).ToArray()));
        List.ContextMenu.Opening += (_, e) =>
        {
            e.Cancel = Selected().Length == 0;
            openItem.IsEnabled = structure.IsEnabled = Selected().Length == 1;
        };

        List.AddHandler(PointerPressedEvent, (_, e) =>
        {
            postponed = null;
            if (!e.GetCurrentPoint(List).Properties.IsLeftButtonPressed || e.KeyModifiers != KeyModifiers.None ||
                ItemAt(e.Source) is not { } item || Selected() is not { Length: > 1 } selected || !selected.Contains(item))
                return;
            postponed = item;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            if (postponed is { } item)
                List.SelectedItem = item;
            postponed = null;
        }, RoutingStrategies.Tunnel, true);
        AddCreate(Tr("Нова таблица"), () => create(schema));
        DraggedTables.StartFrom(List, source =>
        {
            postponed = null;
            return ItemAt(source) is null || Selected() is not { Length: > 0 } selected ? null
                : new DraggedTables(schema.Browser, schema.Name, selected.Select(item => item.Table.Name).ToArray());
        });
        Show();
    }

    private static ListColumn<SqlTableSummary>[] Columns(SqlBrowser browser)
    {
        ListColumn<SqlTableSummary>[] common =
        [
            new(Tr("Име"), "*", item => item.Table.Name, item => item.Table.Name),
            new(Tr("Тип"), "90", Kind, Kind),
            new(Tr("Редове"), "120", item => item.Rows is { } rows ? $"{(item.Approximate ? "≈ " : "")}{rows:N0}" : "", item => item.Rows ?? -1, Number: true)
        ];
        // SQLite и Firebird не казват кое колко място заема във файла.
        return browser.SingleDatabase ? common
            : [.. common, new(Tr("Размер"), "100", item => item.Bytes is { } bytes ? SqlBrowser.Size(bytes) : "", item => item.Bytes ?? -1, Number: true)];
    }

    protected override async Task ReadAsync(CancellationToken token)
    {
        if (All.Count == 0)
        {
            Status.Text = Tr("Зареждане…");
            All = await Schema.Browser.SummariesAsync(Schema.Name, details: false, token);
            token.ThrowIfCancellationRequested();
            Show();
        }
        if (All.Count > 0)
            Status.Text += Tr(" · четене на броя и размера…");
        var details = await Schema.Browser.SummariesAsync(Schema.Name, details: true, token);
        token.ThrowIfCancellationRequested();
        All = details;
    }

    protected override void Open(SqlTableSummary item) => open(item.Table);

    protected override string Describe(SqlTableSummary[] selected)
    {
        var bytes = (selected.Length > 0 ? selected : Shown).Sum(item => item.Bytes ?? 0);
        return (selected.Length > 0 ? Tr($"избрани {selected.Length:N0} от {Shown.Count:N0}") : Tr($"{Shown.Count:N0} таблици и изгледи")) +
            (bytes > 0 ? $" · {SqlBrowser.Size(bytes)}" : "");
    }

    private static string Kind(SqlTableSummary item) => item.View ? Tr("изглед") : item.Engine;
}
