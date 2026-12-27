using System.Data.Common;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace HandyDb;

/// <summary>Потребителите на сървъра и правата им. Промените се събират и се изпълняват след преглед на заявките.</summary>
internal sealed class UsersView : UserControl, IUsersView
{
    private const string Widths = "*,54,54,56,56,56,50,50,50,100";

    // Правата с обяснение на български. За останалите се показва обяснението на сървъра.
    private static readonly (string Title, string Hint, (string Name, string Text)[] Main, (string Name, string Text)[] More)[] Groups =
    [
        (Tr("Данни"), Tr("четене и писане"),
            [("SELECT", Tr("чете редове")), ("INSERT", Tr("добавя редове")), ("UPDATE", Tr("променя редове")), ("DELETE", Tr("изтрива редове")), ("EXECUTE", Tr("пуска процедури и функции"))],
            [("SHOW VIEW", Tr("вижда кода на изгледите")), ("LOCK TABLES", Tr("заключва таблици")), ("CREATE TEMPORARY TABLES", Tr("прави временни таблици")), ("DELETE HISTORY", Tr("трие стари версии на редове"))]),
        (Tr("Структура"), Tr("таблици, изгледи, тригери"),
            [("CREATE", Tr("създава бази и таблици")), ("ALTER", Tr("променя таблици")), ("INDEX", Tr("добавя и маха индекси")), ("DROP", Tr("трие таблици и бази")), ("TRIGGER", Tr("създава и трие тригери"))],
            [("CREATE VIEW", Tr("създава изгледи")), ("REFERENCES", Tr("прави външни ключове")), ("CREATE ROUTINE", Tr("създава процедури и функции")), ("ALTER ROUTINE", Tr("променя и трие процедури")), ("EVENT", Tr("планира събития")),
                ("SHOW CREATE ROUTINE", Tr("вижда кода на процедурите"))]),
        (Tr("Управление"), Tr("давай само при нужда"),
            [("PROCESS", Tr("вижда чуждите заявки")), ("RELOAD", Tr("FLUSH на таблици и дневници")), ("CREATE USER", Tr("управлява потребителите")), ("FILE", Tr("чете и пише файлове на сървъра")), (UserServer.GrantOption, Tr("дава правата си на други"))],
            [("SUPER", Tr("почти пълна власт над сървъра")), ("SHUTDOWN", Tr("спира сървъра")), ("SHOW DATABASES", Tr("вижда имената на всички бази")), ("CREATE ROLE", Tr("създава роли")), ("DROP ROLE", Tr("трие роли"))])
    ];

    private static readonly (string Name, string Text)[] Risks =
    [
        ("PROCESS", Tr("С PROCESS потребителят вижда текста на заявките на всички останали, понякога и данни в тях.")),
        ("FILE", Tr("С FILE потребителят чете и пише файлове на самия сървър.")),
        ("SUPER", Tr("SUPER дава почти пълна власт над сървъра.")),
        ("CREATE USER", Tr("С CREATE USER потребителят управлява останалите, включително паролите им.")),
        (UserServer.GrantOption, Tr("С GRANT OPTION потребителят може да дава своите права на други.")),
        ("SHUTDOWN", Tr("Със SHUTDOWN потребителят може да спре сървъра."))
    ];

    private sealed record ScopeRow(GrantScope Scope, Border View, RightCell[] Cells, TextBlock Others);

    private readonly Func<IEnumerable<string>> databases;
    private readonly Action<string> ownPassword;
    private readonly AvaloniaList<SqlUser> shown = [];
    private readonly ListBox users;
    private readonly TextBox search = new() { PlaceholderText = Tr("Търси потребител") };
    private readonly CheckBox system = new();
    private readonly TextBlock count = Ui.MutedText("");
    private readonly TextBlock limited = new() { TextWrapping = TextWrapping.Wrap, FontSize = Ui.SmallSize };
    private readonly TextBlock version = Ui.MutedText("");
    private readonly TextBlock title = new() { FontSize = 16, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock kind = new() { TextWrapping = TextWrapping.Wrap, FontSize = Ui.SmallSize };
    private readonly ContentControl rightsArea = new(), loginArea = new();
    private readonly TextBox sqlText = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10),
        VerticalContentAlignment = VerticalAlignment.Top
    };
    private readonly DockPanel details;
    private readonly TextBlock status = Ui.MutedText("");
    private readonly TextBlock problem = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 6), IsVisible = false };
    private readonly Button add = Ui.Button(Tr("Нов потребител…"), Ui.Icons.Plus);
    private readonly Button duplicate = Ui.Button(Tr("Дублирай…"), Ui.Icons.Copy, tip: Tr("Нов потребител със същите права"));
    private readonly Button drop = Ui.Button(Tr("Изтрий…"), Ui.Icons.Delete);
    private readonly Button discard = Ui.Button(Tr("Отмени промените"));
    private readonly Button save = Ui.Button(Tr("Запиши…"), Ui.Icons.Save, primary: true, tip: Tr("Показва заявките и ги изпълнява след потвърждение · Ctrl+S"));
    private readonly DockPanel body;

    private UserList? list;
    private readonly Dictionary<SqlUser, UserDraft> drafts = [];
    private SqlUser? current;
    private bool filling;
    private List<ScopeRow> rows = [];
    private GrantScope selected = GrantScope.Server;
    private Action refreshRights = () => { };
    private IDisposable? highlight;

    public MySqlBrowser Browser { get; }
    SqlBrowser IUsersView.Browser => Browser;
    Task IUsersView.ReloadAsync(bool ask) => ReloadAsync(ask);
    public bool HasChanges => drafts.Values.Any(draft => draft.Changes > 0);
    /// <summary>Сървърът изпълнява заявки и табът не може да се затвори.</summary>
    public bool IsBusy { get; private set; }

    private UserDraft? Draft => current is null ? null : drafts.GetValueOrDefault(current);
    private bool Writable => Browser.AllowWrites && list?.Limited is null;

    /// <param name="databases">Базите от дървото.</param>
    /// <param name="ownPassword">Получава новата парола на потребителя, с който връзката е отворена.</param>
    public UsersView(MySqlBrowser browser, Func<IEnumerable<string>> databases, Action<string> ownPassword)
    {
        Browser = browser;
        this.databases = databases;
        this.ownPassword = ownPassword;
        AutomationProperties.SetName(search, Tr("Търси потребител"));
        ToolTip.SetTip(search, "Ctrl+F");
        users = new ListBox
        {
            ItemsSource = shown, Background = Brushes.Transparent, Padding = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<SqlUser>((user, _) => user is null ? null : UserRow(user), false)
        };
        AutomationProperties.SetName(users, Tr("Потребители"));
        ScrollViewer.SetHorizontalScrollBarVisibility(users, ScrollBarVisibility.Disabled);
        users.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(10, 0)), new Setter(MinHeightProperty, 26d) }
        });
        users.SelectionChanged += async (_, _) =>
        {
            if (filling || users.SelectedItem is not SqlUser user)
                return;
            Say("");
            await ShowAsync(user);
        };
        search.TextChanged += (_, _) => ShowList();
        system.IsCheckedChanged += (_, _) => ShowList();

        var reload = Ui.Button(Tr("Обнови"), Ui.Icons.Refresh, tip: "F5");
        reload.Click += async (_, _) => await ReloadAsync();
        add.Click += async (_, _) => await CreateAsync(null);
        duplicate.Click += async (_, _) => await CreateAsync(Draft?.Original);
        drop.Click += async (_, _) => await DropAsync();
        discard.Click += async (_, _) => await ReloadAsync(ask: false);
        save.Click += async (_, _) => await SaveAsync();
        var chip = browser.AllowWrites ? Ui.Chip(Tr("Записът е разрешен"), Ui.Icons.Edit, Ui.Warning) : Ui.Chip(Tr("Само за четене"), Ui.Icons.Lock, Ui.Muted);
        if (!browser.AllowWrites)
            ToolTip.SetTip(chip, Tr("Записът не е разрешен за тази връзка. Включи го от „Редактирай връзката“."));
        var toolbar = Ui.Toolbar(Ui.Tools(reload, add, duplicate, drop), Ui.Context(version, chip));

        var bottom = new StackPanel { Margin = new Thickness(10, 4, 10, 8), Children = { limited, system, count } };
        limited.Use(TextBlock.ForegroundProperty, Ui.Warning);
        var line = new Border { Child = bottom, BorderThickness = new Thickness(0, 1, 0, 0) }.Use(Border.BorderBrushProperty, Ui.Line);
        search.Margin = new Thickness(8);
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(line, Dock.Bottom);
        var left = new DockPanel { Children = { search, line, users } };

        var sections = Ui.Tabs(null, results: true);
        sections.Items.Add(Ui.Tab(Tr("Права"), rightsArea, result: true));
        sections.Items.Add(Ui.Tab(Tr("Вход и ограничения"), loginArea, result: true));
        sections.Items.Add(Ui.Tab("SQL", sqlText, result: true));
        kind.Use(TextBlock.ForegroundProperty, Ui.Warning);
        var head = new StackPanel { Margin = new Thickness(0, 10, 0, 2), Spacing = 4, Children = { title, kind } };
        DockPanel.SetDock(head, Dock.Top);
        details = new DockPanel { Margin = new Thickness(14, 0), Children = { head, sections }, IsVisible = false };
        rightsArea.HorizontalContentAlignment = loginArea.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        rightsArea.VerticalContentAlignment = loginArea.VerticalContentAlignment = VerticalAlignment.Stretch;

        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("230,4,*") };
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 4 }.Use(BackgroundProperty, Ui.Line);
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(details, 2);
        split.Children.AddRange([left, splitter, details]);

        problem.Use(TextBlock.ForegroundProperty, Ui.Warning);
        var actions = Ui.Row(discard, save);
        actions.Margin = new Thickness(0, 5);
        var statusBar = Ui.StatusBar(status, actions);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        DockPanel.SetDock(problem, Dock.Bottom);
        Content = body = new DockPanel { Children = { toolbar, statusBar, problem, split } };
        ShowState();
    }

    public void Find()
    {
        search.Focus();
        search.SelectAll();
    }

    public void WarnUnsaved() => Say(IsBusy ? Tr("Сървърът още изпълнява заявките.") : Tr("Има незаписани промени в правата. Запиши ги или ги отмени."));

    public async Task<bool> CloseAsync()
    {
        if (IsBusy)
        {
            WarnUnsaved();
            return false;
        }
        return !HasChanges || TopLevel.GetTopLevel(this) is not Window owner ||
            await Ui.ConfirmAsync(owner, Tr("Затваряне на потребителите"), Tr("Промените в потребителите не са изпълнени. Да затворя ли таба без тях?"), Tr("Затвори"));
    }

    /// <summary>Чете списъка наново и отменя неизпълнените промени.</summary>
    public async Task ReloadAsync(bool ask = true, SqlUser? select = null)
    {
        if (IsBusy || ask && HasChanges && TopLevel.GetTopLevel(this) is Window owner &&
            !await Ui.ConfirmAsync(owner, Tr("Обновяване"), Tr("Промените не са изпълнени и ще се изгубят. Да прочета ли потребителите наново?"), Tr("Обнови")))
            return;
        Say("");
        await RunAsync(Tr("Четене на потребителите…"), async () =>
        {
            var found = await Browser.UsersAsync(default);
            drafts.Clear();
            list = found;
        });
        await SelectAsync(select ?? current);
    }

    /// <summary>Избира потребителя в списъка и показва правата му.</summary>
    private async Task SelectAsync(SqlUser? user)
    {
        if (list is null)
            return;
        var target = (user is null ? null : list.Users.FirstOrDefault(user.Is)) ?? list.Users.FirstOrDefault(item => item.Is(list.Current)) ?? list.Users.FirstOrDefault();
        if (target is not null && (target.System || target.Role))
            system.IsChecked = true;
        current = target;
        ShowList();
        if (target is not null)
            await ShowAsync(target);
    }

    private async Task ShowAsync(SqlUser user)
    {
        current = user;
        if (!drafts.ContainsKey(user) && list is { } from)
        {
            try
            {
                var found = await Browser.UserAsync(from, user, default);
                if (list != from)
                    return;
                drafts.TryAdd(user, new UserDraft(found, from.Server, user.Is(from.Current)));
            }
            catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
            {
                if (current == user && error is not OperationCanceledException)
                {
                    details.IsVisible = false;
                    Say(Tr($"Правата на {user.Label} не се заредиха: {UserGrants.Hide(error.Message)}"));
                }
                ShowState();
                return;
            }
            // Докато сървърът отговаря, може да е избран друг.
            if (current != user)
                return;
        }
        selected = GrantScope.Server;
        ShowDetails();
    }

    private void ShowList()
    {
        if (list is null)
            return;
        var hidden = list.Users.Count(user => user.System || user.Role);
        system.Content = Tr($"Покажи системните и ролите ({hidden})");
        system.IsVisible = hidden > 0;
        limited.Text = list.Limited;
        limited.IsVisible = list.Limited is not null;
        version.Text = $"{Browser.Name} · {list.Server.Text}";
        var text = search.Text?.Trim() ?? "";
        filling = true;
        shown.Clear();
        shown.AddRange(list.Users.Where(user => user.Label.Contains(text, StringComparison.CurrentCultureIgnoreCase) && (system.IsChecked == true || !user.System && !user.Role)));
        users.SelectedItem = current is null ? null : shown.FirstOrDefault(user => user == current);
        filling = false;
        count.Text = shown.Count == 1 ? Tr("1 потребител") : Tr($"{shown.Count:N0} потребители");
    }

    private Control UserRow(SqlUser user)
    {
        var icon = Ui.Icon(Ui.Icons.User).Use(TextBlock.ForegroundProperty, Ui.Muted);
        icon.Margin = new Thickness(0, 0, 6, 0);
        var name = Ui.Text(user.Label);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var marks = Ui.Row();
        marks.Spacing = 4;
        if (list?.Current.Is(user) == true)
            marks.Children.Add(Badge(Tr("ти"), Ui.Accent, Tr("С този потребител е отворена връзката")));
        if (user.Admin)
            marks.Children.Add(Badge(Tr("всичко"), Ui.Warning, Tr("Има пълни права върху целия сървър")));
        if (user.Role)
            marks.Children.Add(Badge(Tr("роля"), Ui.Muted, Tr("Ролите засега само се показват")));
        if (user.Locked && !user.Role)
        {
            var locked = Ui.Icon(Ui.Icons.Lock, 12).Use(TextBlock.ForegroundProperty, Ui.Muted);
            ToolTip.SetTip(locked, Tr("Заключен: не може да влиза"));
            marks.Children.Add(locked);
        }
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(marks, Dock.Right);
        var row = new DockPanel { Background = Brushes.Transparent, Children = { icon, marks, name } };
        ToolTip.SetTip(row, user.Label);
        return row;

        static Border Badge(string text, string color, string tip)
        {
            var label = Ui.MutedText(text).Use(TextBlock.ForegroundProperty, color);
            label.FontSize = 11;
            var badge = new Border { Child = label, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center }
                .Use(Border.BorderBrushProperty, color);
            ToolTip.SetTip(badge, tip);
            return badge;
        }
    }

    private void ShowDetails()
    {
        if (Draft is not { } draft || list is null)
            return;
        details.IsVisible = true;
        title.Text = draft.User.Label;
        kind.Text = draft.User.Role ? Tr("Роля. Засега само се показва.") : draft.User.System ? Tr("Служебен потребител на сървъра. Само се показва.")
            : draft.Own && Writable ? Tr("С този потребител е отворена връзката. Не може да се изтрие, заключи или преименува оттук.") : "";
        kind.IsVisible = kind.Text.Length > 0;
        ShowMatrix();
        loginArea.Content = LoginSection(draft, list.Server);
        ShowState();
    }

    private bool Editable(UserDraft draft) => Writable && !draft.ReadOnly;

    /// <summary>Таблицата с правата: редове за сървъра, базите и таблиците.</summary>
    private void ShowMatrix()
    {
        if (Draft is not { } draft || list is null)
            return;
        var server = list.Server;
        var writable = Editable(draft);
        rows = [];
        highlight = null;

        var panel = new StackPanel();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), Height = 28 };
        Place(header, Ui.MutedText(Tr("Къде важи")), 0);
        for (var index = 0; index < RightCell.Main.Length; index++)
        {
            var label = Ui.MutedText(RightCell.Main[index]);
            label.FontSize = 11;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            Place(header, label, index + 1);
        }
        Place(header, Ui.MutedText(Tr("Други")), 9);
        panel.Children.Add(new Border { Child = header, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BorderBrushProperty, Ui.Line));

        // Таблица без права за цялата база също стои под реда на базата си.
        foreach (var table in draft.Rights.Keys.Where(scope => scope.IsTable).ToArray())
            draft.AddDatabase(table.Database);
        AddRow(GrantScope.Server, 0);
        var tables = draft.Rights.Keys.Where(scope => scope.IsTable).ToLookup(scope => server.Applied(draft.Rights.Keys, scope.Database));
        foreach (var database in draft.Rights.Keys.Where(scope => scope is { IsServer: false, IsTable: false }).OrderBy(scope => scope.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            AddRow(database, 0);
            foreach (var table in tables[database].OrderBy(scope => scope.Table, StringComparer.CurrentCultureIgnoreCase))
                AddRow(table, 1);
        }

        var info = new StackPanel { Spacing = 6 };
        var box = new Border { Child = info, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8) }.Use(Border.BorderBrushProperty, Ui.Line);
        var addBase = Ui.Button(Tr("База…"), Ui.Icons.Plus, tip: Tr("Ред с права за цяла база"));
        addBase.Click += async (_, _) => await AddPlaceAsync(table: false);
        var addTable = Ui.Button(Tr("Таблица…"), Ui.Icons.Plus, tip: Tr("Ред с права само за една таблица"));
        addTable.Click += async (_, _) => await AddPlaceAsync(table: true);
        Button Preset(string label, string tip, Func<GrantScope, IEnumerable<string>> rights)
        {
            var button = Ui.Button(label, tip: tip);
            button.Click += (_, _) =>
            {
                draft.Set(selected, rights(selected));
                refreshRights();
            };
            return button;
        }
        var tools = Ui.Tools(addBase, addTable, Ui.MutedText(Tr("За избрания ред:")), Preset(Tr("Само четене"), Tr("SELECT и SHOW VIEW"), _ => UserSql.Read),
            Preset(Tr("Четене и запис"), Tr("SELECT, SHOW VIEW, INSERT, UPDATE и DELETE"), _ => UserSql.Write),
            Preset(Tr("Всичко"), Tr("Всички права без правото да ги дава на други"), scope => server.All(scope)), Preset(Tr("Нищо"), Tr("Отнема всички права в реда"), _ => []));
        tools.IsEnabled = writable;
        tools.Margin = new Thickness(0, 10, 0, 6);
        var legend = RightCell.Legend();
        var scroll = RightCell.Scroll(new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 12), Children = { panel, legend, box } }, 700);
        DockPanel.SetDock(tools, Dock.Top);
        rightsArea.Content = new DockPanel { Children = { tools, scroll } };
        refreshRights = () =>
        {
            foreach (var row in rows)
            {
                foreach (var cell in row.Cells)
                    cell.Refresh();
                row.Others.Text = Others(draft, row.Scope);
            }
            info.Children.Clear();
            foreach (var (index, text) in Explain(draft, selected).Index())
                info.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = index == 0 ? FontWeight.SemiBold : FontWeight.Normal });
            ShowState();
        };
        if (rows.All(row => row.Scope != selected))
            selected = GrantScope.Server;
        Select(selected);

        void AddRow(GrantScope scope, int depth)
        {
            var available = server.For(scope).Select(item => item.Name).ToHashSet();
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), MinHeight = 30 };
            var icon = Ui.Icon(scope.IsServer ? Ui.Icons.Server : scope.IsTable ? Ui.Icons.Table : Ui.Icons.Database).Use(TextBlock.ForegroundProperty, Ui.Muted);
            icon.Margin = new Thickness(depth * 20, 0, 6, 0);
            var missing = draft.Original.Missing.Contains(scope.Sql);
            var name = Ui.Text(scope.Name + (missing ? Tr(" (вече я няма)") : server.IsWide(scope) ? Tr(" (и подобни)") : ""));
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(name, name.Text);
            if (missing)
                name.Use(TextBlock.ForegroundProperty, Ui.Muted);
            DockPanel.SetDock(icon, Dock.Left);
            Place(grid, new DockPanel { Children = { icon, name } }, 0);
            List<RightCell> cells = [];
            foreach (var (index, privilege) in RightCell.Main.Index())
            {
                if (!available.Contains(privilege))
                    continue;
                var cell = new RightCell(draft, scope, privilege, writable, () => Select(scope));
                cells.Add(cell);
                Place(grid, cell, index + 1);
            }
            var others = Ui.MutedText("");
            var more = new Button { Classes = { "link" }, Content = others };
            ToolTip.SetTip(more, Tr("Всички права за ") + scope.FullName);
            AutomationProperties.SetName(more, Tr("Всички права за ") + scope.FullName);
            more.Click += (_, _) =>
            {
                selected = scope;
                ShowScope(scope, all: !scope.IsServer);
            };
            Place(grid, more, 9);
            var border = new Border { Child = grid, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent }.Use(Border.BorderBrushProperty, Ui.Line);
            border.PointerPressed += (_, _) => Select(scope);
            rows.Add(new ScopeRow(scope, border, [.. cells], others));
            panel.Children.Add(border);
        }

        void Select(GrantScope scope)
        {
            selected = scope;
            highlight?.Dispose();
            var view = rows.First(row => row.Scope == scope).View;
            highlight = view.Bind(Border.BackgroundProperty, view.GetResourceObservable(Ui.Selection));
            refreshRights();
        }
    }

    private static string Others(UserDraft draft, GrantScope scope)
    {
        var states = (draft.Rights.GetValueOrDefault(scope) ?? []).Concat(draft.Original.Grants.Rights.GetValueOrDefault(scope) ?? []).Distinct()
            .Where(name => !RightCell.Main.Contains(name)).Select(name => draft.State(scope, name)).ToArray();
        int Count(RightState state) => states.Count(item => item == state);
        List<string> parts = [];
        if (Count(RightState.Given) is > 0 and var given)
            parts.Add(Tr($"още {given}"));
        if (Count(RightState.WillGive) is > 0 and var give)
            parts.Add($"+{give}");
        if (Count(RightState.WillTake) is > 0 and var take)
            parts.Add($"−{take}");
        var columns = draft.Original.Grants.Extras.Where(extra => extra.Scope == scope).SelectMany(extra => extra.Columns)
            .SelectMany(item => Regex.Matches(item.Columns, "`(?:[^`]|``)+`").Select(found => found.Value)).Distinct().Count();
        if (columns > 0)
            parts.Add(columns == 1 ? Tr("1 колона") : Tr($"{columns} колони"));
        return parts.Count == 0 ? Tr("всички…") : string.Join(", ", parts);
    }

    /// <summary>Откъде идват правата в реда. Първият текст е заглавието.</summary>
    private IEnumerable<string> Explain(UserDraft draft, GrantScope scope)
    {
        yield return scope.IsServer ? Tr("Целият сървър") : scope.IsTable ? $"{scope.Database}.{scope.Table}" : Tr($"База {scope.Name}");
        if (list is null)
            yield break;
        var server = list.Server;
        if (scope.IsServer)
            yield return Tr("Правата тук важат за всяка база, и за бъдещите.");
        var inherited = server.For(scope).Select(item => item.Name).Where(name => draft.Source(scope, name) is not null).ToLookup(name => draft.Source(scope, name)!);
        foreach (var source in inherited)
            yield return Tr($"{(source.Count() > 8 ? Tr($"{source.Count()} права") : string.Join(", ", source))} {(source.Count() == 1 ? Tr("идва") : Tr("идват"))} от правата за {source.Key.FullName}.");
        if (inherited.Count > 0)
            yield return scope.IsTable ? Tr("За да ги махнеш само от тази таблица, първо ги махни по-горе и ги дай на останалите таблици поотделно. Сървърът няма „всички без една“.")
                : Tr("За да ги махнеш само от тази база, първо ги махни от целия сървър и ги дай на останалите бази поотделно.");
        if (server.IsWide(scope))
            yield return Tr($"На сървъра редът е записан като {scope.Database}. Знаците _ и % в него заместват други, затова важи и за бази с подобно име.");
        if (!scope.IsServer && !scope.IsTable && server.Applied(draft.Rights.Where(item => item.Value.Count > 0).Select(item => item.Key), scope.Schema) is { } applied && applied != scope && !server.IsWide(scope))
            yield return Tr($"Сега за тази база важи по-широкият ред {applied.Database}. Ако дадеш права тук, той спира да важи за нея.");
        if (draft.Original.Missing.Contains(scope.Sql))
            yield return Tr("Вече я няма на сървъра, но правата са останали. Ако създадеш нова със същото име, те ще важат за нея. „Нищо“ ги изчиства.");
        foreach (var extra in draft.Original.Grants.Extras.Where(extra => extra.Scope == scope))
            yield return Tr($"Само за отделни колони: {string.Join(", ", extra.Columns.Select(item => $"{item.Privilege} {item.Columns}"))}. Показват се и се пазят, но не се редактират оттук.");
        if (!scope.IsServer)
            yield break;
        var grants = draft.Original.Grants;
        if (grants.Roles.Count > 0)
            yield return Tr($"Има и роли: {string.Join(", ", grants.Roles)}. Правата от тях не са в таблицата.");
        foreach (var extra in grants.Extras.Where(extra => extra.Scope is null))
            yield return Tr($"{extra.Privileges} върху {extra.Target}. Показва се и се пази, но не се редактира оттук.");
        foreach (var (database, names) in grants.Restrictions)
            yield return Tr($"За {database} сървърът отнема: {string.Join(", ", names)}.");
        foreach (var (_, text) in Risks.Where(risk => draft.State(scope, risk.Name) == RightState.WillGive))
            yield return text;
    }

    /// <summary>Всички права за едно място, с обяснение.</summary>
    private void ShowScope(GrantScope scope, bool all)
    {
        if (Draft is not { } draft || list is null)
            return;
        var available = list.Server.For(scope).ToDictionary(item => item.Name, item => item.Comment);
        var writable = Editable(draft);
        List<RightCell> cells = [];
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 14 };
        var known = Groups.SelectMany(group => group.Main.Concat(group.More)).Select(item => item.Name).ToHashSet();
        var hidden = 0;
        foreach (var (index, group) in Groups.Index())
        {
            var hint = Ui.MutedText(group.Hint);
            var panel = new StackPanel { Children = { new TextBlock { Text = group.Title, FontWeight = FontWeight.SemiBold }, hint } };
            hint.Margin = new Thickness(0, 0, 0, 6);
            var more = group.More.Concat(index < Groups.Length - 1 ? [] : available.Keys.Where(name => !known.Contains(name)).Select(name => (Name: name, Text: available[name]))).Where(item => available.ContainsKey(item.Name)).ToArray();
            foreach (var (name, text) in group.Main.Where(item => available.ContainsKey(item.Name)).Concat(all ? more : []))
            {
                var cell = new RightCell(draft, scope, name, writable, () => refreshRights()) { VerticalAlignment = VerticalAlignment.Top };
                cells.Add(cell);
                var about = Ui.MutedText(text);
                about.TextWrapping = TextWrapping.Wrap;
                DockPanel.SetDock(cell, Dock.Left);
                var label = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap };
                panel.Children.Add(new DockPanel { Margin = new Thickness(0, 0, 0, 8), Children = { cell, new StackPanel { Margin = new Thickness(4, 2, 0, 0), Children = { label, about } } } });
            }
            hidden += all ? 0 : more.Length;
            Place(columns, panel, index);
        }
        var back = Ui.Button(Tr("Към таблицата"), Ui.Icons.Previous);
        back.Click += (_, _) => ShowMatrix();
        var top = Ui.Row(back, new TextBlock { Text = scope.IsServer ? Tr("Целият сървър") : scope.IsTable ? $"{scope.Database}.{scope.Table}" : Tr($"База {scope.Name}"), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
            Ui.MutedText(scope.IsServer ? Tr("важи за всяка база, и за бъдещите") : scope.IsTable ? Tr("важи само за тази таблица") : Tr("важи за всички таблици в базата")));
        top.Margin = new Thickness(0, 10);
        var content = new StackPanel { Spacing = 8, Children = { columns } };
        if (hidden > 0)
        {
            var rest = new Button { Content = Tr($"Покажи останалите {hidden} права на този сървър"), Classes = { "link" } }.Use(ForegroundProperty, Ui.Accent);
            rest.Click += (_, _) => ShowScope(scope, all: true);
            content.Children.Add(rest);
        }
        var risks = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) }.Use(TextBlock.ForegroundProperty, Ui.Warning);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(risks, Dock.Bottom);
        rightsArea.Content = new DockPanel { Children = { top, risks, RightCell.Scroll(content, 600) } };
        refreshRights = () =>
        {
            foreach (var cell in cells)
                cell.Refresh();
            risks.Text = string.Join("\n", Risks.Where(risk => draft.State(scope, risk.Name) == RightState.WillGive).Select(risk => risk.Text));
            risks.IsVisible = risks.Text.Length > 0;
            ShowState();
        };
        refreshRights();
    }

    private Control LoginSection(UserDraft draft, UserServer server)
    {
        var editable = Editable(draft);
        var name = new TextBox { Text = draft.Name, IsEnabled = editable && !draft.Own };
        AutomationProperties.SetName(name, Tr("Име"));
        var host = PickBox.Create(Tr("Откъде влиза"), draft.Host, ["localhost", "%", "127.0.0.1"]);
        host.IsEnabled = name.IsEnabled;
        var password = new PasswordField(Tr("Нова парола")) { Text = draft.Password, IsEnabled = editable };
        var plugin = new ComboBox { ItemsSource = server.Plugins, SelectedItem = draft.Plugin, IsEnabled = editable, MinWidth = 220 };
        AutomationProperties.SetName(plugin, Tr("Метод за вход"));
        var locked = new CheckBox { Content = Tr("Заключен: не може да влиза"), IsChecked = draft.Locked, IsEnabled = editable && !draft.Own && server.CanLock };
        // Празното поле се оправя при следващата буква, затова грешката идва чак при запис.
        name.TextChanged += (_, _) => { draft.Name = name.Text ?? ""; ShowState(); };
        host.TextChanged += (_, _) => { draft.Host = host.Text ?? ""; ShowState(); };
        password.Changed += () => { draft.Password = password.Text; ShowState(); };
        plugin.SelectionChanged += (_, _) => { draft.Plugin = plugin.SelectedItem as string ?? ""; ShowState(); };
        locked.IsCheckedChanged += (_, _) => { draft.Locked = locked.IsChecked == true; ShowState(); };

        var form = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*"), RowSpacing = 10, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12) };
        Add(Tr("Име"), name);
        Add(Tr("Откъде влиза"), host, NewUserDialog.AnyHostHint);
        if (!draft.User.Role)
        {
            Add(Tr("Нова парола"), password, Tr("Празно поле запазва сегашната. Тя не може да се прочете от сървъра."));
            Add(Tr("Метод за вход"), plugin, (draft.Original.Plugin.Length == 0 ? "" : Tr($"Сега: {draft.Original.Plugin}. ")) + Tr("Сменя се само заедно с нова парола."));
            Add("", locked);
        }
        var create = draft.Original.Create ?? "";
        string Part(string pattern) => Regex.Match(create, pattern).Groups[1].Value.Trim();
        var limits = new[] { Part(@"\bREQUIRE ((?!NONE).*?)(?= WITH | PASSWORD | ACCOUNT |$)"), Part(@"\bWITH ((?:MAX_\w+ [\d.]+ ?)+)") }.Where(text => text.Length > 0).ToArray();
        Add(Tr("SSL и лимити"), Text(create.Length == 0 ? Tr("сървърът не ги показва") : limits.Length == 0 ? Tr("няма") : string.Join(" · ", limits)));
        Add(Tr("Роли"), Text(draft.Original.Grants.Roles.Count == 0 ? Tr("няма") : string.Join(", ", draft.Original.Grants.Roles)), Tr("Ролите, SSL и лимитите се показват и се пазят, но засега не се редактират."));
        return new ScrollViewer { Content = form };

        static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

        void Add(string label, Control control, string? hint = null)
        {
            var row = form.RowDefinitions.Count;
            form.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var caption = Ui.Text(label).Use(TextBlock.ForegroundProperty, Ui.Muted);
            caption.VerticalAlignment = VerticalAlignment.Top;
            caption.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetRow(caption, row);
            form.Children.Add(caption);
            if (hint is not null)
            {
                var text = Ui.MutedText(hint);
                text.TextWrapping = TextWrapping.Wrap;
                control = new StackPanel { Spacing = 4, Children = { control, text } };
            }
            Grid.SetRow(control, row);
            Grid.SetColumn(control, 1);
            form.Children.Add(control);
        }
    }

    private static void Place(Grid grid, Control control, int column)
    {
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }

    /// <summary>Бутоните, броят на промените и SQL текстът.</summary>
    private void ShowState()
    {
        var changed = drafts.Values.Where(draft => draft.Changes > 0).ToArray();
        var changes = changed.Sum(draft => draft.Changes);
        var draft = Draft;
        add.IsEnabled = Writable && list is not null;
        duplicate.IsEnabled = Writable && draft is { ReadOnly: false };
        drop.IsEnabled = Writable && draft is { ReadOnly: false, Own: false };
        discard.IsVisible = save.IsVisible = changes > 0;
        ((TextBlock)((StackPanel)save.Content!).Children[1]).Text = Tr($"Запиши {RightCell.Count(changes)}…");
        status.Text = changes == 0 ? !Writable ? Tr("Само за преглед.") : Tr("Правата се сменят с щракване. Нищо не се изпълнява преди прегледа на заявките.")
            : Tr($"{RightCell.Count(changes)}{(changed.Length > 1 ? Tr($" при {changed.Length} потребители") : changed[0].User == current ? "" : Tr($" при {changed[0].User.Label}"))} · още нищо не е изпълнено");
        if (draft is null)
            return;
        var pending = "";
        if (draft.Changes > 0)
            try
            {
                pending = Tr("\n\n-- Още неизпълнено\n") + string.Join("\n", draft.Plan(list!.Admins).Statements.Select(statement => statement.Shown + ";"));
            }
            catch (InvalidOperationException error)
            {
                pending = "\n\n-- " + error.Message;
            }
        sqlText.Text = string.Join("\n", (draft.Original.Create is { } create ? new[] { create } : []).Concat(draft.Original.Grants.Lines).Select(line => UserGrants.Hide(line) + ";")) + pending;
    }

    private void Say(string text)
    {
        problem.Text = text;
        problem.IsVisible = text.Length > 0;
    }

    private async Task AddPlaceAsync(bool table)
    {
        if (Draft is not { } draft || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (await new PlaceDialog(Browser, databases().ToArray(), table, selected.IsServer ? null : selected.Schema).ShowDialog<GrantScope?>(owner) is not { } place || Draft != draft)
            return;
        selected = place.IsTable ? draft.AddTable(place.Database, place.Table) : draft.AddDatabase(place.Database);
        ShowMatrix();
    }

    /// <summary>Работата със сървъра. Докато трае, табът е заключен.</summary>
    private async Task<bool> RunAsync(string text, Func<Task> work)
    {
        IsBusy = true;
        body.IsEnabled = false;
        status.Text = text;
        try
        {
            await work();
            return true;
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
        {
            if (error is not OperationCanceledException)
                Say(UserGrants.Hide(error.Message));
            if (error is UserChangeException { Done: > 0 })
                await RebaseAsync();
            return false;
        }
        finally
        {
            IsBusy = false;
            body.IsEnabled = true;
            ShowState();
        }
    }

    /// <summary>След спиране по средата оставя като промени само това, което още не е изпълнено.</summary>
    private async Task RebaseAsync()
    {
        try
        {
            var found = await Browser.UsersAsync(default);
            foreach (var (user, draft) in drafts.ToArray())
            {
                drafts.Remove(user);
                if (draft.Changes > 0 && found.Users.FirstOrDefault(user.Is) is { } now)
                    drafts[now] = draft.Rebase(await Browser.UserAsync(found, now, default));
            }
            list = found;
            await SelectAsync(current);
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
        {
            Say(problem.Text + Tr(" Правата не се прочетоха отново. Натисни „Обнови“."));
        }
    }

    public async Task SaveAsync()
    {
        if (IsBusy || !HasChanges || list is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        Say("");
        UserPlan[] plans;
        try
        {
            plans = drafts.Values.Where(draft => draft.Changes > 0).Select(draft => draft.Plan(list.Admins)).ToArray();
        }
        catch (InvalidOperationException error)
        {
            Say(error.Message);
            return;
        }
        var count = plans.Sum(plan => plan.Statements.Count);
        if (!await UserReviewWindow.AskAsync(owner, Browser, plans, Tr("Преглед на промените"), count == 1 ? Tr("Изпълни заявката") : Tr($"Изпълни {count} заявки")))
            return;
        var renamed = Draft is { } draft ? new SqlUser(draft.Name.Trim(), draft.Host.Trim()) : null;
        var (place, was) = (selected, current);
        if (!await RunAsync(Tr("Сървърът изпълнява заявките…"), () => Browser.ChangeUsersAsync(plans, ownPassword)))
            return;
        await ReloadAsync(ask: false, select: was?.Role == true ? was : renamed);
        if (Draft?.Rights.ContainsKey(place) == true)
        {
            selected = place;
            ShowMatrix();
        }
        status.Text = Tr($"Записано: {(count == 1 ? Tr("1 заявка") : Tr($"{count} заявки"))}.");
    }

    private async Task CreateAsync(UserDetails? from)
    {
        if (list is null || TopLevel.GetTopLevel(this) is not Window owner || !await LeaveChangesAsync(owner))
            return;
        NewUser? added = null;
        string? reason = null;
        while (true)
        {
            added = await new NewUserDialog(Browser, list, databases().ToArray(), from, added, reason).ShowDialog<NewUser?>(owner);
            if (added is null)
                return;
            reason = null;
            var plan = list.Server.Create(added);
            if (!await UserReviewWindow.AskAsync(owner, Browser, [plan], Tr("Нов потребител"), Tr("Създай")))
                continue;
            if (await RunAsync(Tr("Сървърът създава потребителя…"), () => Browser.ChangeUsersAsync([plan])))
            {
                await ReloadAsync(ask: false, select: plan.User);
                status.Text = Tr($"{plan.User.Label} е създаден.");
                return;
            }
            // Въведеното остава, докато потребителят още го няма. Например паролата може да е твърде слаба за сървъра.
            reason = problem.Text;
            await ReloadAsync(ask: false, select: plan.User);
            if (list.Users.Any(plan.User.Is))
            {
                Say(reason ?? "");
                return;
            }
            Say("");
        }
    }

    private async Task DropAsync()
    {
        if (list is null || Draft is not { } draft || TopLevel.GetTopLevel(this) is not Window owner || !await LeaveChangesAsync(owner))
            return;
        UserPlan? plan = null;
        if (!await RunAsync(Tr("Преглед…"), async () => plan = await Browser.PlanDropUserAsync(list, draft.Original, default)) || plan is null ||
            !await UserReviewWindow.AskAsync(owner, Browser, [plan], Tr($"Изтриване на {draft.User.Label}"), Tr("Изтрий завинаги")))
            return;
        if (!await RunAsync(Tr("Сървърът изтрива…"), () => Browser.ChangeUsersAsync([plan])))
            return;
        await ReloadAsync(ask: false);
        status.Text = Tr($"{draft.User.Label} е изтрит.");
    }

    /// <summary>Създаването и изтриването четат списъка наново, затова чакащите промени се решават преди това.</summary>
    private async Task<bool> LeaveChangesAsync(Window owner)
    {
        if (IsBusy)
            return false;
        Say("");
        if (!HasChanges)
            return true;
        if (!await Ui.ConfirmAsync(owner, Tr("Незаписани промени"), Tr("Има промени, които още не са изпълнени. Да ги отменя ли и да продължа?"), Tr("Отмени ги")))
            return false;
        await ReloadAsync(ask: false);
        return true;
    }
}
