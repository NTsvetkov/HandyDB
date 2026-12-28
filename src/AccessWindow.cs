using System.Data.Common;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Кой има достъп до една база или таблица. Правата се променят направо тук и се записват след преглед.</summary>
internal sealed class AccessWindow : Window
{
    private const string Widths = "*,60,60,62,60,60,56,56,56,150";
    private readonly MySqlBrowser browser;
    private readonly string schema;
    private readonly string? table;
    private readonly StackPanel panel = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button give = Ui.Button(Tr("Дай достъп на…"), Ui.Icons.Plus);
    private readonly Button save = Ui.Button(Tr("Запиши…"), primary: true, tip: Tr("Показва заявките и ги изпълнява след потвърждение"));
    private readonly HashSet<SqlUser> added = [];
    private UserList? list;
    private (UserDraft Draft, GrantScope Scope)[] all = [];
    private bool busy;

    public AccessWindow(MySqlBrowser browser, string schema, string? table)
    {
        this.browser = browser;
        this.schema = schema;
        this.table = table;
        Title = Tr($"Кой има достъп до {(table is null ? schema : $"{schema}.{table}")} · {browser.Name}");
        Width = 880;
        Height = 480;
        MinWidth = 560;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var close = Ui.Button(Tr("Затвори"));
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        save.Click += async (_, _) => await SaveAsync();
        give.Click += (_, _) => PickUser();
        var buttons = Ui.Row(close, save);
        DockPanel.SetDock(buttons, Dock.Right);
        buttons.VerticalAlignment = VerticalAlignment.Bottom;
        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0), Children = { buttons, status } };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var legend = RightCell.Legend();
        legend.HorizontalAlignment = HorizontalAlignment.Right;
        legend.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(give, Dock.Left);
        top.Children.Add(give);
        top.Children.Add(legend);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children = { top, bottom, RightCell.Scroll(panel, 760) }
        };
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

    private UserDraft[] Changed() => all.Select(item => item.Draft).Where(draft => draft.Changes > 0).ToArray();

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
            status.Text = error is OperationCanceledException ? Tr("Връзката е затворена.") : UserGrants.Hide(error.Message);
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
        if (await RunAsync(Tr("Четене на правата…"), async () =>
        {
            list = await browser.UsersAsync(default);
            all = (await browser.AllGrantsAsync(list, default)).Select(details =>
            {
                var draft = new UserDraft(details, list.Server, details.User.Is(list.Current));
                return (draft, table is null ? draft.AddDatabase(schema) : draft.AddTable(schema, table));
            }).ToArray();
        }))
            ShowUsers();
    }

    private void ShowUsers()
    {
        if (list is null)
            return;
        var writable = browser.AllowWrites && list.Limited is null;
        panel.Children.Clear();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), Height = 28 };
        Place(header, Ui.MutedText(Tr("Потребител")), 0);
        foreach (var (index, name) in RightCell.Main.Index())
        {
            var label = Ui.MutedText(name);
            label.FontSize = 11;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            Place(header, label, index + 1);
        }
        Place(header, Ui.MutedText(Tr("Идва от")), 9);
        panel.Children.Add(Line(header));

        var names = list.Server.For(new GrantScope(schema, table ?? "")).Select(item => item.Name).ToArray();
        var rows = all.Where(item => added.Contains(item.Draft.User) || names.Any(name => item.Draft.State(item.Scope, name) != RightState.None) ||
            item.Draft.Original.Grants.Extras.Any(extra => extra.Scope == item.Scope)).ToArray();
        foreach (var (draft, scope) in rows)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), MinHeight = 30 };
            var icon = Ui.Icon(Ui.Icons.User).Use(TextBlock.ForegroundProperty, Ui.Muted);
            icon.Margin = new Thickness(0, 0, 6, 0);
            var label = Ui.Text(draft.User.Label + (draft.User.Role ? Tr(" (роля)") : draft.Own ? Tr(" (ти)") : draft.User.Locked ? Tr(" (заключен)") : ""));
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(label, draft.User.Label);
            DockPanel.SetDock(icon, Dock.Left);
            Place(grid, new DockPanel { Children = { icon, label } }, 0);
            var from = Ui.MutedText("");
            from.TextTrimming = TextTrimming.CharacterEllipsis;
            foreach (var (index, name) in RightCell.Main.Index())
            {
                if (!names.Contains(name))
                    continue;
                RightCell? cell = null;
                cell = new RightCell(draft, scope, name, writable && !draft.ReadOnly, () =>
                {
                    cell!.Refresh();
                    From();
                    ShowState();
                });
                Place(grid, cell, index + 1);
            }
            From();
            Place(grid, from, 9);
            panel.Children.Add(Line(grid));

            void From()
            {
                List<string> parts = [];
                if (draft.Rights[scope].Count > 0)
                    parts.Add(table is null ? Tr("тази база") : Tr("тази таблица"));
                parts.AddRange(names.Select(name => draft.Source(scope, name)).OfType<GrantScope>().Distinct().Select(source => source.IsServer ? Tr("целия сървър") : Tr("база ") + source.Name));
                if (draft.Original.Grants.Extras.Any(extra => extra.Scope == scope))
                    parts.Add(Tr("отделни колони"));
                from.Text = string.Join(", ", parts);
                ToolTip.SetTip(from, from.Text);
            }
        }
        var note = Ui.MutedText(list.Limited ?? (rows.Length == 0 ? Tr("Никой освен служебните потребители няма права тук.") : "") +
            (all.Any(item => item.Draft.Original.Grants.Roles.Count > 0) ? Tr(" Правата, които идват през роли, не са показани при самите потребители.") : ""));
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(8);
        panel.Children.Add(note);
        give.IsEnabled = writable;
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

    private void PickUser()
    {
        var users = all.Select(item => item.Draft).Where(draft => !draft.ReadOnly).Select(draft => draft.User).ToArray();
        var pick = new ListBox { ItemsSource = users.Select(user => user.Label).ToArray(), MaxHeight = 280, MinWidth = 220 };
        AutomationProperties.SetName(pick, Tr("Потребител"));
        var flyout = new Flyout { Content = pick, Placement = PlacementMode.BottomEdgeAlignedLeft };
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedIndex < 0)
                return;
            var (draft, scope) = all.First(item => item.Draft.User == users[pick.SelectedIndex]);
            flyout.Hide();
            added.Add(draft.User);
            // Най-честото е четене. Останалото се добавя с щракване.
            if (draft.State(scope, "SELECT") == RightState.None)
                draft.Toggle(scope, "SELECT");
            ShowUsers();
        };
        flyout.ShowAt(give);
    }

    private async Task SaveAsync()
    {
        if (busy || list is null)
            return;
        UserPlan[] plans;
        try
        {
            plans = Changed().Select(draft => draft.Plan(list.Admins)).ToArray();
        }
        catch (InvalidOperationException error)
        {
            status.Text = error.Message;
            return;
        }
        var count = plans.Sum(plan => plan.Statements.Count);
        if (count == 0 || !await UserReviewWindow.AskAsync(this, browser, plans, Tr("Преглед на промените"), count == 1 ? Tr("Изпълни заявката") : Tr($"Изпълни {count} заявки")))
            return;
        var done = await RunAsync(Tr("Сървърът изпълнява заявките…"), () => browser.ChangeUsersAsync(plans));
        var text = done ? Tr($"Записано: {(count == 1 ? Tr("1 заявка") : Tr($"{count} заявки"))}.") : status.Text;
        // И при отказ се показва това, което наистина е останало на сървъра.
        await LoadAsync();
        status.Text = text;
    }
}
