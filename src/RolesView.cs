using System.Data.Common;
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

/// <summary>Табът с потребителите, независимо от вида на сървъра.</summary>
internal interface IUsersView : ISaves, ISearches
{
    SqlBrowser Browser { get; }
    bool HasChanges { get; }
    /// <summary>Сървърът изпълнява заявки и табът не може да се затвори.</summary>
    bool IsBusy { get; }
    void WarnUnsaved();
    Task<bool> CloseAsync();
    Task ReloadAsync(bool ask = true);
}

/// <summary>Етикети вляво и полета вдясно, с обяснение под полето.</summary>
internal sealed class FieldGrid : Grid
{
    public FieldGrid(double labels)
    {
        ColumnDefinitions = [new ColumnDefinition(labels, GridUnitType.Pixel), new ColumnDefinition(GridLength.Star)];
        RowSpacing = 10;
    }

    public void Add(string label, Control control, string? hint = null)
    {
        var row = RowDefinitions.Count;
        RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var caption = Ui.Text(label).Use(TextBlock.ForegroundProperty, Ui.Muted);
        caption.VerticalAlignment = VerticalAlignment.Top;
        caption.Margin = new Thickness(0, 6, 0, 0);
        SetRow(caption, row);
        Children.Add(caption);
        if (hint is not null)
        {
            var text = Ui.MutedText(hint);
            text.TextWrapping = TextWrapping.Wrap;
            control = new StackPanel { Spacing = 4, Children = { control, text } };
        }
        SetRow(control, row);
        SetColumn(control, 1);
        Children.Add(control);
    }
}

/// <summary>Ролите в PostgreSQL и правата им в избраната база. Промените се събират и се изпълняват заедно след преглед.</summary>
internal sealed class RolesView : UserControl, IUsersView
{
    private const string Widths = "*,60,56,56,58,56,56,110";
    // CONNECT за база и USAGE за схема са едно и също за човека: дали изобщо стига дотам.
    private static readonly string[] Main = [Tr("ДОСТЪП"), "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE"];

    private static readonly Dictionary<string, string> About = new()
    {
        ["CONNECT"] = Tr("влиза в базата"), ["TEMPORARY"] = Tr("прави временни таблици"), ["USAGE"] = Tr("стига до обектите вътре"), ["SELECT"] = Tr("чете редове"), ["INSERT"] = Tr("добавя редове"),
        ["UPDATE"] = Tr("променя редове"), ["DELETE"] = Tr("изтрива редове"), ["TRUNCATE"] = Tr("изпразва таблицата наведнъж"), ["REFERENCES"] = Tr("прави външни ключове към таблицата"),
        ["TRIGGER"] = Tr("създава тригери"), ["MAINTAIN"] = Tr("пуска VACUUM, ANALYZE и REINDEX"), ["CREATE"] = Tr("създава нови обекти")
    };

    private static readonly (string Flag, string Text)[] FlagTexts =
    [
        ("SUPERUSER", Tr("пълна власт над сървъра, без никакви проверки")), ("CREATEDB", Tr("създава бази")), ("CREATEROLE", Tr("създава и управлява роли")),
        ("REPLICATION", Tr("чете дневника на сървъра за репликация")), ("BYPASSRLS", Tr("вижда всички редове въпреки правилата за достъп"))
    ];

    private static readonly Dictionary<string, string> SystemRoles = new()
    {
        ["pg_read_all_data"] = Tr("чете всичко във всички бази"), ["pg_write_all_data"] = Tr("пише във всички таблици във всички бази"), ["pg_monitor"] = Tr("вижда натоварването и чуждите заявки"),
        ["pg_signal_backend"] = Tr("спира чужди заявки"), ["pg_read_server_files"] = Tr("чете файлове на сървъра"), ["pg_write_server_files"] = Tr("пише файлове на сървъра"),
        ["pg_execute_server_program"] = Tr("пуска програми на сървъра"), ["pg_maintain"] = Tr("пуска VACUUM и ANALYZE навсякъде")
    };

    private readonly PostgresBrowser browser;
    private readonly Func<IEnumerable<string>> databases;
    private readonly Action<string> ownPassword;
    private readonly AvaloniaList<PgRole> shown = [];
    private readonly ListBox users;
    private readonly TextBox search = new() { PlaceholderText = Tr("Търси потребител") };
    private readonly CheckBox system = new();
    private readonly TextBlock count = Ui.MutedText(""), version = Ui.MutedText(""), status = Ui.MutedText("");
    private readonly TextBlock title = new() { FontSize = 16, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock kind = new() { TextWrapping = TextWrapping.Wrap, FontSize = Ui.SmallSize };
    private readonly ContentControl rightsArea = new(), loginArea = new();
    private readonly TextBox sqlText = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10),
        VerticalContentAlignment = VerticalAlignment.Top
    };
    private readonly DockPanel details, body;
    private readonly TextBlock problem = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 6), IsVisible = false };
    private readonly Button add = Ui.Button(Tr("Нов потребител…"), Ui.Icons.Plus);
    private readonly Button duplicate = Ui.Button(Tr("Дублирай…"), Ui.Icons.Copy, tip: Tr("Нов потребител със същите роли и същите права в избраната база"));
    private readonly Button drop = Ui.Button(Tr("Изтрий…"), Ui.Icons.Delete);
    private readonly Button discard = Ui.Button(Tr("Отмени промените"));
    private readonly Button save = Ui.Button(Tr("Запиши…"), Ui.Icons.Save, primary: true, tip: Tr("Показва заявките и ги изпълнява след потвърждение · Ctrl+S"));

    private PgAccess? access;
    private string database;
    private readonly Dictionary<string, RoleDraft> drafts = [];
    private readonly HashSet<PgPlace> pinned = [];
    private string? current;
    private bool filling;
    private PgPlace selected = new(PgKind.Database);
    private Action refreshRights = () => { };
    private IDisposable? highlight;

    public SqlBrowser Browser => browser;
    public bool HasChanges => drafts.Values.Any(draft => draft.Changes > 0);
    public bool IsBusy { get; private set; }

    private RoleDraft? Draft => current is null ? null : drafts.GetValueOrDefault(current);

    /// <param name="databases">Базите от дървото.</param>
    /// <param name="ownPassword">Получава новата парола на потребителя, с който връзката е отворена.</param>
    public RolesView(PostgresBrowser browser, Func<IEnumerable<string>> databases, Action<string> ownPassword)
    {
        this.browser = browser;
        this.databases = databases;
        this.ownPassword = ownPassword;
        database = browser.DatabaseName;
        AutomationProperties.SetName(search, Tr("Търси потребител"));
        ToolTip.SetTip(search, "Ctrl+F");
        users = new ListBox
        {
            ItemsSource = shown, Background = Brushes.Transparent, Padding = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<PgRole>((role, _) => role is null ? null : RoleRow(role), false)
        };
        AutomationProperties.SetName(users, Tr("Потребители"));
        ScrollViewer.SetHorizontalScrollBarVisibility(users, ScrollBarVisibility.Disabled);
        users.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(10, 0)), new Setter(MinHeightProperty, 26d) }
        });
        users.SelectionChanged += (_, _) =>
        {
            if (filling || users.SelectedItem is not PgRole role)
                return;
            Say("");
            Show(role.Name);
        };
        search.TextChanged += (_, _) => ShowList();
        system.IsCheckedChanged += (_, _) => ShowList();

        var reload = Ui.Button(Tr("Обнови"), Ui.Icons.Refresh, tip: "F5");
        reload.Click += async (_, _) => await ReloadAsync();
        add.Click += async (_, _) => await CreateAsync(null);
        duplicate.Click += async (_, _) => await CreateAsync(Draft?.Role);
        drop.Click += async (_, _) => await DropAsync();
        discard.Click += async (_, _) => await ReloadAsync(ask: false);
        save.Click += async (_, _) => await SaveAsync();
        var chip = browser.AllowWrites ? Ui.Chip(Tr("Записът е разрешен"), Ui.Icons.Edit, Ui.Warning) : Ui.Chip(Tr("Само за четене"), Ui.Icons.Lock, Ui.Muted);
        if (!browser.AllowWrites)
            ToolTip.SetTip(chip, Tr("Записът не е разрешен за тази връзка. Включи го от „Редактирай връзката“."));
        var toolbar = Ui.Toolbar(Ui.Tools(reload, add, duplicate, drop), Ui.Context(version, chip));

        var bottom = new StackPanel { Margin = new Thickness(10, 4, 10, 8), Children = { system, count } };
        var line = new Border { Child = bottom, BorderThickness = new Thickness(0, 1, 0, 0) }.Use(Border.BorderBrushProperty, Ui.Line);
        search.Margin = new Thickness(8);
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(line, Dock.Bottom);
        var left = new DockPanel { Children = { search, line, users } };

        var sections = Ui.Tabs(null, results: true);
        sections.Items.Add(Ui.Tab(Tr("Права"), rightsArea, result: true));
        sections.Items.Add(Ui.Tab(Tr("Вход и роли"), loginArea, result: true));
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

    /// <summary>Чете ролите и правата наново и отменя неизпълнените промени.</summary>
    public async Task ReloadAsync(bool ask = true)
    {
        if (IsBusy || ask && HasChanges && TopLevel.GetTopLevel(this) is Window owner &&
            !await Ui.ConfirmAsync(owner, Tr("Обновяване"), Tr("Промените не са изпълнени и ще се изгубят. Да прочета ли потребителите наново?"), Tr("Обнови")))
            return;
        Say("");
        await LoadAsync(database);
    }

    private async Task<bool> LoadAsync(string name)
    {
        PgAccess? found = null;
        if (!await RunAsync(Tr("Четене на потребителите…"), async () => found = await browser.AccessAsync(name, default)))
            return false;
        if (name != database)
            pinned.Clear();
        (access, database) = (found, name);
        drafts.Clear();
        if (current is null || found!.Role(current) is null)
            current = found!.Current;
        if (found!.Role(current) is { System: true })
            system.IsChecked = true;
        ShowList();
        Show(current);
        return true;
    }

    private void Show(string name)
    {
        if (access?.Role(name) is not { } role)
            return;
        current = name;
        if (!drafts.ContainsKey(name))
            drafts[name] = new RoleDraft(access, role);
        selected = new(PgKind.Database);
        details.IsVisible = true;
        title.Text = role.Label;
        var draft = drafts[name];
        kind.Text = role.IsEveryone ? Tr("Това не е потребител. Правата тук важат за всички, които влизат в сървъра, и за бъдещите.")
            : role.System ? Tr("Служебна роля на сървъра. Сама не се променя, но може да я дадеш на потребител от неговия раздел „Вход и роли“.")
            : draft.Own && browser.AllowWrites ? Tr("С този потребител е отворена връзката. Не може да се изтрие или преименува оттук.")
            : !role.Login ? Tr("Роля без вход. Служи за група: правата ѝ стигат до всички нейни членове.") : "";
        kind.IsVisible = kind.Text.Length > 0;
        ShowMatrix();
        loginArea.Content = LoginSection(draft);
        ShowState();
    }

    private void ShowList()
    {
        if (access is null)
            return;
        var hidden = access.Roles.Count(role => role.System);
        system.Content = Tr($"Покажи служебните роли ({hidden})");
        version.Text = $"{browser.Name} · PostgreSQL {(access.Version.Major >= 10 ? access.Version.Major : access.Version)}";
        var text = search.Text?.Trim() ?? "";
        filling = true;
        shown.Clear();
        shown.AddRange(access.Roles.Where(role => role.Label.Contains(text, StringComparison.CurrentCultureIgnoreCase) && (system.IsChecked == true || !role.System))
            .OrderBy(role => role.IsEveryone ? 0 : role.System ? 2 : 1));
        users.SelectedItem = shown.FirstOrDefault(role => role.Name == current);
        filling = false;
        var real = shown.Count(role => role is { Login: true });
        count.Text = $"{(real == 1 ? Tr("1 потребител") : Tr($"{real:N0} потребители"))}, {(shown.Count(role => role is { Login: false, IsEveryone: false }) is 1 ? Tr("1 роля") : Tr($"{shown.Count(role => role is { Login: false, IsEveryone: false }):N0} роли"))}";
    }

    private Control RoleRow(PgRole role)
    {
        var icon = Ui.Icon(Ui.Icons.User).Use(TextBlock.ForegroundProperty, Ui.Muted);
        icon.Margin = new Thickness(0, 0, 6, 0);
        var name = Ui.Text(role.Label);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var marks = Ui.Row();
        marks.Spacing = 4;
        if (role.Name == access?.Current)
            marks.Children.Add(Badge(Tr("ти"), Ui.Accent, Tr("С този потребител е отворена връзката")));
        if (role.Super)
            marks.Children.Add(Badge(Tr("всичко"), Ui.Warning, Tr("SUPERUSER: пълна власт над сървъра")));
        if (role is { Login: false, IsEveryone: false })
            marks.Children.Add(Badge(Tr("роля"), Ui.Muted, Tr("Не може да влиза. Служи за група с общи права")));
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(marks, Dock.Right);
        var row = new DockPanel { Background = Brushes.Transparent, Children = { icon, marks, name } };
        ToolTip.SetTip(row, role.Label);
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

    private bool Editable(RoleDraft draft) => browser.AllowWrites && !draft.ReadOnly;

    /// <summary>Квадратче за едно право с обяснение откъде идва.</summary>
    public static RightCell Cell(RoleDraft draft, PgPlace place, string privilege, bool writable, Action changed) =>
        new(privilege, place.FullName, () => draft.State(place, privilege), state => state == RightState.Inherited
            ? Tr($"идва от {string.Join("; ", draft.Sources(place, privilege))}") : RightCell.Text(state), () => draft.Toggle(place, privilege), writable, changed);

    /// <summary>Таблицата с правата: базата, схемите и таблиците в тях.</summary>
    private void ShowMatrix()
    {
        if (Draft is not { } draft || access is not { } found)
            return;
        var writable = Editable(draft);
        List<(PgPlace Place, Border View, RightCell[] Cells, TextBlock Others)> rows = [];
        highlight = null;
        var panel = new StackPanel();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), Height = 28 };
        Place(header, Ui.MutedText(Tr("Къде важи")), 0);
        foreach (var (index, name) in Main.Index())
        {
            var label = Ui.MutedText(name);
            label.FontSize = 11;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            if (index == 0)
                ToolTip.SetTip(label, Tr("CONNECT за база и USAGE за схема и последователност"));
            Place(header, label, index + 1);
        }
        Place(header, Ui.MutedText(Tr("Други")), 7);
        panel.Children.Add(new Border { Child = header, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BorderBrushProperty, Ui.Line));

        AddRow(new(PgKind.Database), Tr($"База {found.Database}"), Ui.Icons.Database, 0);
        foreach (var schema in found.Schemas)
        {
            AddRow(new(PgKind.Schema, schema), schema, Ui.Icons.Schema, 0);
            var tables = draft.Objects(new(PgKind.Table, schema));
            if (tables.Length > 0)
                AddRow(new(PgKind.Table, schema), Tr($"Всички таблици ({tables.Length:N0})"), Ui.Icons.Table, 1);
            // Поотделно се показват само таблиците, чиито права се различават от общите.
            var common = tables.Select(draft.Now).Aggregate((IEnumerable<string>?)null, (all, next) => all is null ? next : all.Intersect(next))?.ToHashSet() ?? [];
            var separate = tables.Where(item => !draft.Now(item).SetEquals(common) || found.Columns.Any(column => column.Table == item && column.Role == draft.Role.Name) ||
                pinned.Contains(new(PgKind.Table, schema, item.Name))).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            foreach (var table in separate.Take(100))
                AddRow(new(PgKind.Table, schema, table.Name), table.Name, Ui.Icons.Table, 2);
            if (separate.Length > 100)
                panel.Children.Add(new Border { Child = Ui.MutedText(Tr($"и още {separate.Length - 100:N0} таблици с отделни права. „Таблица…“ показва всяка от тях.")), Padding = new Thickness(54, 6) });
            AddRow(new(PgKind.FutureTables, schema), Tr("Бъдещи таблици"), Ui.Icons.Plus, 1);
            var sequences = draft.Objects(new(PgKind.Sequence, schema));
            if (sequences.Length > 0)
                AddRow(new(PgKind.Sequence, schema), Tr($"Последователности ({sequences.Length:N0})"), Ui.Icons.Table, 1);
            if (sequences.Length > 0 || draft.Objects(new(PgKind.FutureSequences, schema)).Any(item => draft.Now(item).Count > 0))
                AddRow(new(PgKind.FutureSequences, schema), Tr("Бъдещи последователности"), Ui.Icons.Plus, 1);
        }

        var info = new StackPanel { Spacing = 6 };
        var box = new Border { Child = info, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8) }.Use(Border.BorderBrushProperty, Ui.Line);
        var where = new ComboBox { ItemsSource = databases().Append(found.Database).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToArray(), SelectedItem = found.Database, MinWidth = 150 };
        AutomationProperties.SetName(where, Tr("База"));
        where.SelectionChanged += async (_, _) =>
        {
            if (where.SelectedItem is not string name || name == database)
                return;
            if (HasChanges)
            {
                where.SelectedItem = database;
                Say(Tr("Първо запиши или отмени промените. Правата във всяка база се записват отделно."));
                return;
            }
            Say("");
            if (!await LoadAsync(name))
                where.SelectedItem = database;
        };
        var addTable = Ui.Button(Tr("Таблица…"), Ui.Icons.Plus, tip: Tr("Ред с права само за една таблица"));
        addTable.Click += (_, _) => PickTable(addTable);
        Button Preset(string label, string tip, string[]? rights)
        {
            var button = Ui.Button(label, tip: tip);
            button.Click += (_, _) =>
            {
                draft.Set(selected, rights);
                ShowMatrix();
            };
            button.IsEnabled = writable;
            return button;
        }
        var reach = Tr(" Дава и достъпа до базата и схемата, без който правата не действат. За схема и база важи и за бъдещите таблици.");
        var tools = Ui.Tools(Ui.MutedText(Tr("База")), where, addTable, Ui.MutedText(Tr("За избрания ред:")), Preset(Tr("Само четене"), "SELECT." + reach, PgAccess.Read),
            Preset(Tr("Четене и запис"), Tr("SELECT, INSERT, UPDATE и DELETE.") + reach, PgAccess.Write), Preset(Tr("Всичко"), Tr("Всички права върху избраното и всичко в него"), null),
            Preset(Tr("Нищо"), Tr("Отнема дадените права върху избраното и всичко в него"), []));
        tools.Margin = new Thickness(0, 10, 0, 6);
        var scroll = RightCell.Scroll(new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 12), Children = { box, panel, RightCell.Legend(some: true) } }, 700);
        // Обяснението е над дългия списък, за да се вижда при избор на ред.
        DockPanel.SetDock(tools, Dock.Top);
        var before = (rightsArea.Content as DockPanel)?.Children.OfType<ScrollViewer>().FirstOrDefault()?.Offset;
        rightsArea.Content = new DockPanel { Children = { tools, scroll } };
        if (before is { } offset)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => scroll.Offset = offset, Avalonia.Threading.DispatcherPriority.Loaded);
        refreshRights = () =>
        {
            foreach (var row in rows)
            {
                foreach (var cell in row.Cells)
                    cell.Refresh();
                row.Others.Text = Others(draft, found, row.Place);
            }
            info.Children.Clear();
            foreach (var (index, text) in Explain(draft, found, selected).Index())
                info.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = index == 0 ? FontWeight.SemiBold : FontWeight.Normal });
            ShowState();
        };
        if (rows.All(row => row.Place != selected))
            selected = new(PgKind.Database);
        Select(selected);

        void AddRow(PgPlace place, string text, string symbol, int depth)
        {
            var available = found.For(place.Kind);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), MinHeight = 28 };
            var icon = Ui.Icon(symbol).Use(TextBlock.ForegroundProperty, Ui.Muted);
            icon.Margin = new Thickness(depth * 18, 0, 6, 0);
            var name = Ui.Text(text);
            if (depth == 0)
                name.FontWeight = FontWeight.SemiBold;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(name, text);
            DockPanel.SetDock(icon, Dock.Left);
            Place(grid, new DockPanel { Children = { icon, name } }, 0);
            List<RightCell> cells = [];
            foreach (var (index, column) in Main.Index())
            {
                var privilege = index > 0 ? column : place.Kind == PgKind.Database ? "CONNECT" : "USAGE";
                if (!available.Contains(privilege))
                    continue;
                var cell = Cell(draft, place, privilege, writable, () => Select(place));
                cells.Add(cell);
                Place(grid, cell, index + 1);
            }
            var others = Ui.MutedText("");
            var more = new Button { Classes = { "link" }, Content = others, IsVisible = available.Any(right => !InMain(right)) };
            AutomationProperties.SetName(more, Tr("Други права за ") + place.FullName);
            more.Click += (_, _) =>
            {
                Select(place);
                ShowOthers(more, draft, place, available, writable);
            };
            Place(grid, more, 7);
            var border = new Border { Child = grid, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent }.Use(Border.BorderBrushProperty, Ui.Line);
            border.PointerPressed += (_, _) => Select(place);
            rows.Add((place, border, [.. cells], others));
            panel.Children.Add(border);
        }

        void Select(PgPlace place)
        {
            selected = place;
            highlight?.Dispose();
            var view = rows.First(row => row.Place == place).View;
            highlight = view.Bind(Border.BackgroundProperty, view.GetResourceObservable(Ui.Selection));
            refreshRights();
        }
    }

    private static bool InMain(string privilege) => privilege is "CONNECT" or "USAGE" || Main.Contains(privilege);

    private static string Others(RoleDraft draft, PgAccess access, PgPlace place)
    {
        var states = access.For(place.Kind).Where(name => !InMain(name)).Select(name => draft.State(place, name)).ToArray();
        int Count(params RightState[] wanted) => states.Count(wanted.Contains);
        List<string> parts = [];
        if (Count(RightState.Given, RightState.Inherited, RightState.Some) is > 0 and var given)
            parts.Add(Tr($"още {given}"));
        if (Count(RightState.WillGive) is > 0 and var give)
            parts.Add($"+{give}");
        if (Count(RightState.WillTake) is > 0 and var take)
            parts.Add($"−{take}");
        if (place.Name.Length > 0 && access.Columns.Any(item => item.Role == draft.Role.Name && item.Table == new PgObject(place.Kind, place.Schema, place.Name)))
            parts.Add(Tr("колони"));
        return parts.Count == 0 ? Tr("други…") : string.Join(", ", parts);
    }

    private void ShowOthers(Control at, RoleDraft draft, PgPlace place, IReadOnlyList<string> available, bool writable)
    {
        var list = new StackPanel { Spacing = 6, MinWidth = 260 };
        List<RightCell> cells = [];
        foreach (var name in available)
        {
            var cell = Cell(draft, place, name, writable, () =>
            {
                cells.ForEach(item => item.Refresh());
                refreshRights();
            });
            cells.Add(cell);
            list.Children.Add(Ui.Row(cell, Ui.Text(name), Ui.MutedText(place.Kind == PgKind.Database && name == "CREATE" ? Tr("създава схеми") : About[name])));
        }
        new Flyout { Content = list, Placement = PlacementMode.BottomEdgeAlignedRight }.ShowAt(at);
    }

    /// <summary>Какво значи редът и откъде идват правата в него. Първият текст е заглавието.</summary>
    private static IEnumerable<string> Explain(RoleDraft draft, PgAccess access, PgPlace place)
    {
        var all = draft.Objects(place);
        yield return char.ToUpper(place.FullName[0]) + place.FullName[1..] + (place.Kind == PgKind.Database ? " " + access.Database : "");
        yield return place.Kind switch
        {
            PgKind.Database => Tr("Потребителите са общи за сървъра, а правата се дават във всяка база поотделно. CONNECT само пуска в базата. „Само четене“ и другите бутони над таблицата важат за всички схеми в нея."),
            PgKind.Schema => Tr("USAGE пуска в схемата, но още не дава право върху таблиците. CREATE позволява да се създават нови. Който създаде таблица, става неин собственик и има всички права върху нея."),
            PgKind.Table when place.Name.Length == 0 => Tr("Важи за таблиците и изгледите, които ги има сега. Новите се нагласяват в реда „Бъдещи таблици“."),
            PgKind.Table => Tr($"Собственик е {access.Objects[all[0]].Owner}. Само той или SUPERUSER може да променя структурата и да изтрие таблицата. За това отделно право няма."),
            PgKind.Sequence => Tr("От тях идват номерата на новите редове. Без USAGE INSERT в таблица с колона serial се отказва."),
            _ => Tr($"Новите започват без права за другите. Избраното тук се дава само, когато ги създаде: {MySqlBrowser.Some(all.Select(item => item.Name))}. За създаденото от други роли не важи.")
        };
        foreach (var source in access.For(place.Kind).Where(name => draft.State(place, name) == RightState.Inherited)
            .SelectMany(name => draft.Sources(place, name).Select(from => (Name: name, From: from))).GroupBy(item => item.From))
            yield return Tr($"{string.Join(", ", source.Select(item => item.Name))} {(source.Count() == 1 ? Tr("идва") : Tr("идват"))} от {source.Key}.") +
                (source.Key.StartsWith(PgRole.Everyone, StringComparison.Ordinal) ? Tr(" За да го махнеш, избери „всички (PUBLIC)“ в списъка вляво.") : "");
        if (place.Kind == PgKind.Table && access.For(place.Kind).Any(name => draft.State(place, name) is RightState.Given or RightState.WillGive))
        {
            if (!draft.Has(new(PgKind.Schema, place.Schema), "USAGE"))
                yield return Tr($"Засега не действа: липсва USAGE върху схемата {place.Schema}.");
            if (!draft.Has(new(PgKind.Database), "CONNECT"))
                yield return Tr("Засега не действа: липсва CONNECT към базата.");
        }
        foreach (var column in access.Columns.Where(item => item.Role == draft.Role.Name && place.Name.Length > 0 && place.Covers(item.Table)))
            yield return Tr($"Само за отделни колони: {column.Privilege} ({column.Columns}). Показва се и се пази, но не се редактира оттук.");
        if (all.Where(item => !access.CanGive(item) && access.Objects[item].Owner != draft.Role.Name).ToArray() is { Length: > 0 } closed)
            yield return Tr($"Собственик на {(all.Length == 1 ? Tr("това") : Tr($"{closed.Length:N0} от тях"))} е {MySqlBrowser.Some(closed.Select(item => access.Objects[item].Owner).Distinct())}. С {access.Current} не можеш да сменяш правата там.");
        if (all.Any(item => access.Objects[item].Passing.Contains(draft.Role.Name)))
            yield return Tr("Част от правата са дадени WITH GRANT OPTION: потребителят може да ги дава и на други. Ако вече го е направил, сървърът отказва да ги отнеме.");
    }

    private void PickTable(Control at)
    {
        if (access is not { } found || Draft is not { } draft)
            return;
        var names = found.Objects.Keys.Where(item => item.Kind == PgKind.Table).OrderBy(item => item.Schema).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var filter = new TextBox { PlaceholderText = Tr("Търси таблица") };
        var pick = new ListBox { Height = 260, Width = 280 };
        AutomationProperties.SetName(pick, Tr("Таблица"));
        void Fill() => pick.ItemsSource = names.Select(item => $"{item.Schema}.{item.Name}").Where(name => name.Contains(filter.Text?.Trim() ?? "", StringComparison.CurrentCultureIgnoreCase)).ToArray();
        filter.TextChanged += (_, _) => Fill();
        Fill();
        var flyout = new Flyout { Content = new StackPanel { Spacing = 6, Children = { filter, pick } }, Placement = PlacementMode.BottomEdgeAlignedLeft };
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedItem is not string text || names.FirstOrDefault(item => $"{item.Schema}.{item.Name}" == text) is not { } table || Draft != draft)
                return;
            flyout.Hide();
            pinned.Add(selected = new(PgKind.Table, table.Schema, table.Name));
            ShowMatrix();
        };
        flyout.ShowAt(at);
        filter.Focus();
    }

    private Control LoginSection(RoleDraft draft)
    {
        if (draft.Role.IsEveryone || access is not { } found)
            return new TextBlock { Text = Tr("PUBLIC не е потребител и няма вход, парола или роли."), Margin = new Thickness(0, 14) };
        var editable = Editable(draft);
        var form = new FieldGrid(130) { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12) };
        TextBox Field(string label, string text, bool enabled, Action<string> changed, string? placeholder = null)
        {
            var box = new TextBox { Text = text, IsEnabled = enabled, PlaceholderText = placeholder };
            AutomationProperties.SetName(box, label);
            box.TextChanged += (_, _) => { changed(box.Text ?? ""); ShowState(); };
            return box;
        }
        CheckBox Check(string text, bool value, bool enabled, Action<bool> changed)
        {
            var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = value, IsEnabled = enabled };
            AutomationProperties.SetName(box, text);
            box.IsCheckedChanged += (_, _) => { changed(box.IsChecked == true); refreshRights(); ShowState(); };
            return box;
        }
        var password = new PasswordField(Tr("Нова парола")) { Text = draft.Password, IsEnabled = editable };
        password.Changed += () => { draft.Password = password.Text; ShowState(); };
        form.Add(Tr("Име"), Field(Tr("Име"), draft.Name, editable && !draft.Own, text => draft.Name = text));
        form.Add(Tr("Вход"), Check(Tr("Може да влиза"), draft.Login, editable && !draft.Own, value => draft.Login = value),
            Tr("Без вход това е група: правата ѝ стигат до членовете ѝ. Откъде може да се влиза, се определя във файла pg_hba.conf на сървъра, а не тук."));
        form.Add(Tr("Нова парола"), password, Tr("Празно поле запазва сегашната. Тя не може да се прочете от сървъра."));
        form.Add(Tr("Паролата важи до"), Field(Tr("Паролата важи до"), draft.Until, editable, text => draft.Until = text, Tr("без край")), Tr("Например 2027-12-31. След това с паролата вече не се влиза."));
        form.Add(Tr("Най-много връзки"), Field(Tr("Най-много връзки"), draft.Limit, editable, text => draft.Limit = text, Tr("без ограничение")));
        var flags = new StackPanel();
        foreach (var (flag, text) in FlagTexts)
            flags.Children.Add(Check($"{flag}: {text}", draft.Flags.Contains(flag), editable && !(draft.Own && draft.Role.Flags.Contains(flag) && flag is "SUPERUSER" or "CREATEROLE"),
                value => { if (value) draft.Flags.Add(flag); else draft.Flags.Remove(flag); }));
        form.Add(Tr("Власт"), flags, Tr("Важи за целия сървър и не се предава на членовете."));
        var roles = new StackPanel();
        foreach (var role in found.Roles.Where(role => !role.IsEveryone && role.Name != draft.Role.Name && (draft.MemberOf.Contains(role.Name) || SystemRoles.ContainsKey(role.Name) || !role.System))
            .OrderBy(role => role.System).ThenBy(role => role.Login))
        {
            var member = found.Members.FirstOrDefault(item => item.Member == draft.Role.Name && item.Role == role.Name);
            roles.Children.Add(Check(role.Name + (SystemRoles.TryGetValue(role.Name, out var text) ? ": " + text : role.Login ? Tr(" (потребител)") : "") + (member is { Inherits: false } ? Tr(" · само след SET ROLE") : ""),
                draft.MemberOf.Contains(role.Name), editable, value => { if (value) draft.MemberOf.Add(role.Name); else draft.MemberOf.Remove(role.Name); }));
        }
        form.Add(Tr("Член на"), new ScrollViewer { Content = roles, MaxHeight = 260 }, Tr("Потребителят получава правата на отметнатите роли."));
        TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        form.Add(Tr("Нейни членове"), Text(found.Members.Where(item => item.Role == draft.Role.Name).Select(item => item.Member).ToArray() is { Length: > 0 } members ? string.Join(", ", members) : Tr("няма")));
        if (draft.Role.Settings.Count > 0)
            form.Add(Tr("Настройки"), Text(string.Join("\n", draft.Role.Settings)), Tr("Прилагат се при всяко влизане. Само се показват."));
        return new ScrollViewer { Content = form };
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
        add.IsEnabled = browser.AllowWrites && access is not null;
        duplicate.IsEnabled = browser.AllowWrites && draft is { Role: { System: false, IsEveryone: false } };
        drop.IsEnabled = duplicate.IsEnabled && !draft!.Own;
        discard.IsVisible = save.IsVisible = changes > 0;
        ((TextBlock)((StackPanel)save.Content!).Children[1]).Text = Tr($"Запиши {RightCell.Count(changes)}…");
        status.Text = changes == 0 ? !browser.AllowWrites ? Tr("Само за преглед.") : Tr("Правата се сменят с щракване. Нищо не се изпълнява преди прегледа на заявките.")
            : Tr($"{RightCell.Count(changes)}{(changed.Length > 1 ? Tr($" при {changed.Length} потребители") : changed[0].Role.Name == current ? "" : Tr($" при {changed[0].Role.Label}"))} · още нищо не е изпълнено");
        if (draft is null || access is null)
            return;
        var pending = "";
        if (draft.Changes > 0)
            try
            {
                pending = Tr("\n\n-- Още неизпълнено\n") + string.Join("\n", draft.Plan().Statements.Select(statement => statement.Shown + ";"));
            }
            catch (InvalidOperationException error)
            {
                pending = "\n\n-- " + error.Message;
            }
        sqlText.Text = Tr($"-- Сегашните права на {draft.Role.Label} в база {access.Database}\n") + string.Join("\n", draft.Describe().Select(line => line + ";")) + pending;
    }

    private void Say(string text)
    {
        problem.Text = text;
        problem.IsVisible = text.Length > 0;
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
                Say(error.Message);
            return false;
        }
        finally
        {
            IsBusy = false;
            body.IsEnabled = true;
            ShowState();
        }
    }

    public async Task SaveAsync()
    {
        if (IsBusy || !HasChanges || access is not { } reviewed || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        Say("");
        (RoleDraft Draft, UserPlan Plan)[] changes;
        try
        {
            changes = drafts.Values.Where(draft => draft.Changes > 0).Select(draft => (draft, draft.Plan())).ToArray();
        }
        catch (InvalidOperationException error)
        {
            Say(error.Message);
            return;
        }
        var number = changes.Sum(change => change.Plan.Statements.Count);
        if (!await UserReviewWindow.AskAsync(owner, browser, changes.Select(change => change.Plan).ToArray(), Tr("Преглед на промените"), number == 1 ? Tr("Изпълни заявката") : Tr($"Изпълни {number} заявки")))
            return;
        var place = selected;
        var name = Draft is { Role.IsEveryone: false } draft ? draft.Name.Trim() : current;
        if (!await RunAsync(Tr("Сървърът изпълнява заявките…"), () => browser.ChangeRolesAsync(reviewed, changes, ownPassword)))
            return;
        current = name;
        if (!await LoadAsync(database))
            return;
        selected = place;
        ShowMatrix();
        status.Text = Tr($"Записано: {(number == 1 ? Tr("1 заявка") : Tr($"{number} заявки"))}.");
    }

    private async Task CreateAsync(PgRole? from)
    {
        if (access is null || TopLevel.GetTopLevel(this) is not Window owner || !await LeaveChangesAsync(owner))
            return;
        NewRole? added = null;
        string? reason = null;
        while (true)
        {
            added = await new NewRoleDialog(browser, access!, databases().ToArray(), from, added, reason).ShowDialog<NewRole?>(owner);
            if (added is null)
                return;
            reason = null;
            if (added.Database is { Length: > 0 } wanted && wanted != database && !await LoadAsync(wanted))
                return;
            var draft = new RoleDraft(access!, PgRole.New(added.Name, false), isNew: true) { Login = added.Login, Password = added.Password };
            if (from is not null)
                draft.CopyFrom(from);
            else if (added.Database.Length > 0)
                draft.Set(new(PgKind.Database), added.Rights);
            UserPlan plan;
            try
            {
                plan = draft.Plan();
            }
            catch (InvalidOperationException error)
            {
                reason = error.Message;
                continue;
            }
            if (from is not null)
                plan = plan with { Warnings = [.. plan.Warnings, Tr($"Копират се ролите и правата в базата {access!.Database}. Правата на {from.Name} в другите бази и собствеността му не се копират.")] };
            if (!await UserReviewWindow.AskAsync(owner, browser, [plan], Tr("Нов потребител"), Tr("Създай")))
                continue;
            if (await RunAsync(Tr("Сървърът създава потребителя…"), () => browser.ChangeRolesAsync(access!, [(draft, plan)])))
            {
                current = added.Name;
                if (await LoadAsync(database))
                    status.Text = Tr($"{added.Name} е създаден.");
                return;
            }
            // Всичко е отменено, затова въведеното остава за нов опит.
            reason = problem.Text;
            Say("");
        }
    }

    private async Task DropAsync()
    {
        if (access is not { } reviewed || Draft is not { } draft || TopLevel.GetTopLevel(this) is not Window owner || !await LeaveChangesAsync(owner))
            return;
        UserPlan? plan = null;
        if (!await RunAsync(Tr("Преглед…"), async () => plan = await browser.PlanDropRoleAsync(reviewed, draft.Role, default)) || plan is null ||
            !await UserReviewWindow.AskAsync(owner, browser, [plan], Tr($"Изтриване на {draft.Role.Label}"), Tr("Изтрий завинаги")))
            return;
        if (!await RunAsync(Tr("Сървърът изтрива…"), () => browser.DropRoleAsync(reviewed, draft.Role, plan)))
            return;
        if (await LoadAsync(database))
            status.Text = Tr($"{draft.Role.Label} е изтрит.");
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

/// <param name="Database">Празно е без права засега.</param>
/// <param name="Rights">Null са всички права.</param>
internal sealed record NewRole(string Name, string Password, bool Login, string Database, string[]? Rights);

/// <summary>Нов потребител или копие на наличен. Връща null при отказ.</summary>
internal sealed class NewRoleDialog : Window
{
    /// <param name="before">Вече въведеното, когато прозорецът се отваря отново.</param>
    public NewRoleDialog(PostgresBrowser browser, PgAccess access, IReadOnlyList<string> databases, PgRole? from, NewRole? before, string? problem)
    {
        Title = (from is null ? Tr("Нов потребител") : Tr($"Копие на {from.Name}")) + $" · {browser.Name}";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var name = new TextBox { Text = before?.Name ?? "", MaxLength = 63 };
        AutomationProperties.SetName(name, Tr("Име"));
        var password = new PasswordField(Tr("Парола")) { Text = before?.Password ?? "" };
        var login = new CheckBox { Content = Tr("Може да влиза"), IsChecked = before?.Login ?? from?.Login ?? true };
        login.IsCheckedChanged += (_, _) => password.IsEnabled = login.IsChecked == true;
        password.IsEnabled = login.IsChecked == true;
        var none = Tr("без права засега");
        var database = new ComboBox { ItemsSource = databases.Prepend(none).ToArray(), HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = before is { Database: { Length: > 0 } chosen } && databases.Contains(chosen) ? chosen : none };
        AutomationProperties.SetName(database, Tr("Права върху база"));
        RadioButton Preset(string label, int index) => new() { Content = label, GroupName = "rights", FontSize = Ui.TextSize, IsChecked = index == 0 };
        RadioButton[] presets = [Preset(Tr("Само четене"), 0), Preset(Tr("Четене и запис"), 1), Preset(Tr("Всичко"), 2)];
        if (before is { Database.Length: > 0 })
            presets[before.Rights is null ? 2 : before.Rights.Length > 1 ? 1 : 0].IsChecked = true;

        var form = new FieldGrid(120);
        form.Add(Tr("Име"), name, Tr("Ролята е една за целия сървър. Малките и главните букви се различават, затова ползвай само малки."));
        form.Add(Tr("Вход"), login, Tr("Без вход е група, чиито права получават членовете ѝ."));
        form.Add(Tr("Парола"), password);
        if (from is null)
        {
            form.Add(Tr("Права върху"), database);
            form.Add("", Ui.Row(presets), Tr("Важи за всички схеми в базата и за бъдещите таблици. Останалото се нагласява после."));
        }
        else
            form.Add(Tr("Права"), Ui.Text(Tr($"същите като на {from.Name} в базата {access.Database}")));

        var message = new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap }.Use(TextBlock.ForegroundProperty, Ui.Warning);
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(null);
        var next = Ui.Button(Tr("Покажи заявките…"), primary: true);
        next.IsDefault = true;
        next.Click += (_, _) =>
        {
            var wanted = name.Text?.Trim() ?? "";
            var enters = login.IsChecked == true;
            message.Text = wanted.Length == 0 ? Tr("Въведи име.")
                : access.Role(wanted) is not null ? Tr($"Вече има роля {wanted}.")
                : enters && password.Text.Length == 0 ? Tr("Въведи парола или натисни „Измисли“.") : "";
            if (message.Text.Length > 0)
                return;
            Close(new NewRole(wanted, enters ? password.Text : "", enters, from is null && database.SelectedItem is string where && where != none ? where : "",
                presets[0].IsChecked == true ? PgAccess.Read : presets[1].IsChecked == true ? PgAccess.Write : null));
        };
        var buttons = Ui.Row(cancel, next);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { form, message, buttons } };
        Opened += (_, _) => name.Focus();
    }
}
