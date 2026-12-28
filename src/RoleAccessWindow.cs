using System.Data.Common;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Един потребител или роля в прозореца с достъпа. Колоните са правата, които прозорецът показва.</summary>
internal interface IAccessRow
{
    string Name { get; }
    string Label { get; }
    int Changes { get; }
    RightState State(int column);
    /// <summary>Откъде идва правото, когато не е дадено точно тук.</summary>
    IEnumerable<string> Sources(int column);
    RightCell Cell(int column, bool writable, Action changed);
    void GiveReading();
    UserPlan Plan();
}

/// <summary>Откъде се четат и къде се записват правата в прозореца с достъпа.</summary>
internal interface IAccessSource
{
    SqlBrowser Browser { get; }
    string Title { get; }
    string Note { get; }
    IReadOnlyList<string> Columns { get; }
    /// <summary>Дали някоя колона е за много таблици наведнъж.</summary>
    bool Some => false;
    bool Denied => false;
    /// <returns>Празно е, когато мястото вече го няма на сървъра.</returns>
    Task<IAccessRow[]> LoadAsync();
    Task SaveAsync(IReadOnlyList<(IAccessRow Row, UserPlan Plan)> changes);
}

internal sealed class RoleAccess : IAccessSource
{
    private readonly PostgresBrowser browser;
    private readonly string database;
    private readonly PgPlace place;
    private readonly (string Privilege, PgPlace Place)[] columns;
    private PgAccess? access;

    /// <param name="schema">Null е за цялата база, а table null е за цялата схема.</param>
    public RoleAccess(PostgresBrowser browser, string database, string? schema, string? table)
    {
        this.browser = browser;
        this.database = database;
        place = schema is null ? new(PgKind.Database) : table is null ? new(PgKind.Schema, schema) : new(PgKind.Table, schema, table);
        columns = place.Kind switch
        {
            PgKind.Database => [("CONNECT", place), ("CREATE", place), ("TEMPORARY", place)],
            PgKind.Schema => [("USAGE", place), .. PgAccess.Write.Select(name => (name, new PgPlace(PgKind.Table, schema!))), ("CREATE", place)],
            _ => [.. PgAccess.Write.Concat(["TRUNCATE", "REFERENCES", "TRIGGER"]).Select(name => (name, place))]
        };
        Title = schema is null ? database : table is null ? $"{database}.{schema}" : $"{schema}.{table}";
    }

    public SqlBrowser Browser => browser;
    public string Title { get; }
    public IReadOnlyList<string> Columns => columns.Select(column => column.Privilege).ToArray();
    public bool Some => place.Kind == PgKind.Schema;
    public string Note => place.Kind switch
    {
        PgKind.Database => Tr("CONNECT само пуска в базата. Правата за таблиците са в схемите ѝ."),
        PgKind.Schema => Tr("SELECT, INSERT, UPDATE и DELETE тук са за всички сегашни таблици в схемата. „Дай достъп на…“ дава четене и на бъдещите. Те се виждат в „Потребители“."),
        _ => Tr("Освен правата тук потребителят трябва да има USAGE върху схемата и CONNECT към базата. „Дай достъп на…“ ги дава сам.")
    };

    public async Task<IAccessRow[]> LoadAsync()
    {
        access = await browser.AccessAsync(database, default);
        var all = access.Roles.Where(role => !role.System).OrderBy(role => !role.IsEveryone).Select(role => new Row(new RoleDraft(access, role), columns, place)).ToArray();
        return all[0].Draft.Objects(place).Length == 0 ? [] : all;
    }

    public Task SaveAsync(IReadOnlyList<(IAccessRow Row, UserPlan Plan)> changes) => browser.ChangeRolesAsync(access!, changes.Select(change => (((Row)change.Row).Draft, change.Plan)).ToArray());

    private sealed record Row(RoleDraft Draft, (string Privilege, PgPlace Place)[] Columns, PgPlace Place) : IAccessRow
    {
        public string Name => Draft.Role.Name;
        public string Label => Draft.Role.Label + (Draft.Own ? Tr(" (ти)") : Draft.Role is { Login: false, IsEveryone: false } ? Tr(" (роля)") : "");
        public int Changes => Draft.Changes;
        public RightState State(int column) => Draft.State(Columns[column].Place, Columns[column].Privilege);
        public IEnumerable<string> Sources(int column) => Draft.Sources(Columns[column].Place, Columns[column].Privilege);
        public RightCell Cell(int column, bool writable, Action changed) => RolesView.Cell(Draft, Columns[column].Place, Columns[column].Privilege, writable, changed);
        public void GiveReading() => Draft.GiveReading(Place);
        public UserPlan Plan() => Draft.Plan();
    }
}

/// <summary>Кой има достъп до база, схема или таблица в PostgreSQL и SQL Server. Правата се променят направо тук и се записват след преглед.</summary>
internal sealed class RoleAccessWindow : Window
{
    private readonly IAccessSource source;
    private readonly SqlBrowser browser;
    private readonly string widths;
    private readonly StackPanel panel = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button give = Ui.Button(Tr("Дай достъп на…"), Ui.Icons.Plus);
    private readonly Button save = Ui.Button(Tr("Запиши…"), primary: true, tip: Tr("Показва заявките и ги изпълнява след потвърждение"));
    private readonly HashSet<string> added = [];
    private IAccessRow[] all = [];
    private bool busy;

    public RoleAccessWindow(IAccessSource source)
    {
        this.source = source;
        browser = source.Browser;
        var columns = source.Columns;
        widths = "*," + string.Concat(columns.Select(_ => "82,")) + "230";
        Title = Tr($"Кой има достъп до {source.Title} · {browser.Name}");
        Width = 1000;
        Height = 480;
        MinWidth = 560;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var close = Ui.Button(Tr("Затвори"));
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        save.Click += async (_, _) => await SaveAsync();
        give.Click += (_, _) => PickRole();
        var buttons = Ui.Row(close, save);
        buttons.VerticalAlignment = VerticalAlignment.Bottom;
        DockPanel.SetDock(buttons, Dock.Right);
        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0), Children = { buttons, status } };
        var legend = RightCell.Legend(source.Some, source.Denied);
        legend.HorizontalAlignment = HorizontalAlignment.Right;
        legend.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(give, Dock.Left);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Children = { give, legend } };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(16), Children = { top, bottom, RightCell.Scroll(panel, 180 + columns.Count * 82 + 230) } };
        give.IsEnabled = save.IsEnabled = false;
        Opened += async (_, _) => await LoadAsync();
        var leave = false;
        Closing += async (_, e) =>
        {
            if (leave || !busy && Changed().Length == 0)
                return;
            e.Cancel = true;
            if (!busy && await Ui.ConfirmAsync(this, Tr("Затваряне"), Tr("Промените не са изпълнени. Да затворя ли без тях?"), Tr("Затвори")))
            {
                leave = true;
                Close();
            }
        };
    }

    private IAccessRow[] Changed() => all.Where(draft => draft.Changes > 0).ToArray();

    private async Task<bool> RunAsync(string text, Func<Task> work)
    {
        busy = true;
        status.Text = text;
        panel.IsEnabled = give.IsEnabled = save.IsEnabled = false;
        try
        {
            await work();
            status.Text = "";
            return true;
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
        {
            status.Text = error is OperationCanceledException ? Tr("Връзката е затворена.") : error.Message;
            return false;
        }
        finally
        {
            busy = false;
            panel.IsEnabled = true;
        }
    }

    private async Task LoadAsync()
    {
        if (!await RunAsync(Tr("Четене на правата…"), async () => all = await source.LoadAsync()))
            return;
        if (all.Length == 0)
            status.Text = Tr("Вече го няма на сървъра.");
        else
            ShowRoles();
    }

    private void ShowRoles()
    {
        var columns = source.Columns;
        panel.Children.Clear();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), Height = 28 };
        Place(header, Ui.MutedText(Tr("Потребител")), 0);
        foreach (var (index, column) in columns.Index())
        {
            var label = Ui.MutedText(column);
            label.FontSize = 11;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            Place(header, label, index + 1);
        }
        Place(header, Ui.MutedText(Tr("Идва от")), columns.Count + 1);
        panel.Children.Add(Line(header));
        foreach (var draft in all.Where(draft => added.Contains(draft.Name) || Enumerable.Range(0, columns.Count).Any(column => draft.State(column) != RightState.None)))
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), MinHeight = 30 };
            var icon = Ui.Icon(Ui.Icons.User).Use(TextBlock.ForegroundProperty, Ui.Muted);
            icon.Margin = new Thickness(0, 0, 6, 0);
            var label = Ui.Text(draft.Label);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(label, draft.Label);
            DockPanel.SetDock(icon, Dock.Left);
            Place(grid, new DockPanel { Children = { icon, label } }, 0);
            var from = Ui.MutedText("");
            from.TextTrimming = TextTrimming.CharacterEllipsis;
            for (var index = 0; index < columns.Count; index++)
            {
                RightCell? cell = null;
                cell = draft.Cell(index, browser.AllowWrites, () =>
                {
                    cell!.Refresh();
                    From();
                    ShowState();
                });
                Place(grid, cell, index + 1);
            }
            From();
            Place(grid, from, columns.Count + 1);
            panel.Children.Add(Line(grid));

            void From()
            {
                from.Text = string.Join("; ", Enumerable.Range(0, columns.Count).SelectMany(draft.Sources).Distinct()
                    .Prepend(Enumerable.Range(0, columns.Count).Any(column => draft.State(column) is RightState.Given or RightState.WillGive) ? Tr("дадено тук") : "").Where(text => text.Length > 0));
                ToolTip.SetTip(from, from.Text);
            }
        }
        var note = Ui.MutedText(source.Note);
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(8);
        panel.Children.Add(note);
        give.IsEnabled = browser.AllowWrites;
        ShowState();

        static Border Line(Control child) => new Border { Child = child, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BorderBrushProperty, Ui.Line);
        static void Place(Grid grid, Control control, int column)
        {
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }
    }

    private void ShowState()
    {
        var changes = Changed().Sum(draft => draft.Changes);
        save.IsEnabled = changes > 0;
        ((TextBlock)save.Content!).Text = changes == 0 ? Tr("Запиши…") : Tr($"Запиши {RightCell.Count(changes)}…");
        status.Text = changes > 0 ? Tr("Още нищо не е изпълнено.") : browser.AllowWrites ? "" : Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“.");
    }

    private void PickRole()
    {
        var pick = new ListBox { ItemsSource = all.Select(draft => draft.Label).ToArray(), MaxHeight = 280, MinWidth = 220 };
        AutomationProperties.SetName(pick, Tr("Потребител"));
        var flyout = new Flyout { Content = pick, Placement = PlacementMode.BottomEdgeAlignedLeft };
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedIndex < 0)
                return;
            var draft = all[pick.SelectedIndex];
            flyout.Hide();
            added.Add(draft.Name);
            // Най-честото е четене. Останалото се добавя с щракване.
            draft.GiveReading();
            ShowRoles();
        };
        flyout.ShowAt(give);
    }

    private async Task SaveAsync()
    {
        if (busy)
            return;
        (IAccessRow Row, UserPlan Plan)[] changes;
        try
        {
            changes = Changed().Select(draft => (draft, draft.Plan())).ToArray();
        }
        catch (InvalidOperationException error)
        {
            status.Text = error.Message;
            return;
        }
        var count = changes.Sum(change => change.Plan.Statements.Count);
        if (count == 0 || !await UserReviewWindow.AskAsync(this, browser, changes.Select(change => change.Plan).ToArray(), Tr("Преглед на промените"), count == 1 ? Tr("Изпълни заявката") : Tr($"Изпълни {count} заявки")))
            return;
        if (!await RunAsync(Tr("Сървърът изпълнява заявките…"), () => source.SaveAsync(changes)))
        {
            // Нищо не е записано, затова отбелязаното остава.
            var reason = status.Text;
            ShowRoles();
            status.Text = reason;
            return;
        }
        await LoadAsync();
        status.Text = Tr($"Записано: {(count == 1 ? Tr("1 заявка") : Tr($"{count} заявки"))}.");
    }
}
