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

/// <summary>Мястото и правото за прозореца „Кой има достъп“ в SQL Server.</summary>
internal sealed class SqlServerAccess : IAccessSource
{
    private readonly SqlServerBrowser browser;
    private readonly string database;
    private readonly MsPlace place;
    private MsAccess? access;

    /// <param name="schema">Null е за цялата база, а table null е за цялата схема.</param>
    public SqlServerAccess(SqlServerBrowser browser, string database, string? schema, string? table)
    {
        this.browser = browser;
        this.database = database;
        place = schema is null ? MsPlace.Whole : table is null ? new(MsKind.Schema, schema) : new(MsKind.Object, schema, table);
        Columns = place.Kind == MsKind.Database ? ["CONNECT", .. MsAccess.Write, "EXECUTE", "CONTROL"] : place.Kind == MsKind.Schema ? [.. MsAccess.Write, "EXECUTE", "CONTROL"] : [.. MsAccess.Write, "ALTER", "CONTROL"];
        Title = schema is null ? database : table is null ? $"{database}.{schema}" : $"{schema}.{table}";
    }

    public SqlBrowser Browser => browser;
    public string Title { get; }
    public IReadOnlyList<string> Columns { get; }
    public bool Denied => true;
    public string Note => (place.Kind switch
    {
        MsKind.Database => Tr("Даденото за базата важи за всички таблици в нея, и за бъдещите. CONNECT само пуска в базата."),
        MsKind.Schema => Tr("Даденото за схемата важи за всички таблици в нея, и за бъдещите."),
        _ => Tr("Тук се вижда и това, което идва от схемата и базата. То се маха там, а не за отделната таблица.")
    }) + Tr(" CONTROL е пълна власт над мястото.");

    public async Task<IAccessRow[]> LoadAsync()
    {
        access = await browser.AccessAsync(database, default);
        return access.Places.ContainsKey(place) ? access.Accounts.Where(account => !account.System).OrderBy(account => !account.IsEveryone)
            .Select(account => new Row(new MsDraft(access, account), Columns, place)).ToArray() : [];
    }

    public Task SaveAsync(IReadOnlyList<(IAccessRow Row, UserPlan Plan)> changes) => browser.ChangeUsersAsync(access!, changes.Select(change => (((Row)change.Row).Draft, change.Plan)).ToArray());

    private sealed record Row(MsDraft Draft, IReadOnlyList<string> Columns, MsPlace Place) : IAccessRow
    {
        public string Name => Draft.Account.Key;
        public string Label => Draft.Account.Label + (Draft.Own ? Tr(" (ти)") : Draft.Account is { IsRole: true, IsEveryone: false } ? Tr(" (роля)") : "");
        public int Changes => Draft.Changes;
        public RightState State(int column) => Draft.State(Place, Columns[column]);
        public IEnumerable<string> Sources(int column) => State(column) switch
        {
            RightState.Inherited => [Draft.Source(Place, Columns[column])!],
            RightState.Denied => [Tr("забрана: ") + Draft.Denied(Place, Columns[column])],
            _ => []
        };
        public RightCell Cell(int column, bool writable, Action changed) => SqlServerUsersView.Cell(Draft, Place, Columns[column], writable, changed);
        public void GiveReading() => Draft.GiveReading(Place);
        public UserPlan Plan() => Draft.Plan();
    }
}

/// <summary>Входовете в SQL Server и правата им в избраната база. Промените се събират и се изпълняват заедно след преглед.</summary>
internal sealed class SqlServerUsersView : UserControl, IUsersView
{
    private const string Widths = "*,60,56,56,58,56,64,110";
    private static readonly string[] Main = [Tr("ДОСТЪП"), "SELECT", "INSERT", "UPDATE", "DELETE", "EXECUTE"];

    private static readonly Dictionary<string, string> About = new()
    {
        ["CONNECT"] = Tr("влиза в базата"), ["SELECT"] = Tr("чете редове"), ["INSERT"] = Tr("добавя редове"), ["UPDATE"] = Tr("променя редове"), ["DELETE"] = Tr("изтрива редове"),
        ["EXECUTE"] = Tr("изпълнява процедури и функции"), ["CONTROL"] = Tr("пълна власт, все едно е собственик"), ["ALTER"] = Tr("променя структурата и изтрива"), ["REFERENCES"] = Tr("прави външни ключове насам"),
        ["VIEW DEFINITION"] = Tr("вижда как е създадено"), ["CREATE TABLE"] = Tr("създава таблици, ако има и ALTER за схемата"), ["CREATE VIEW"] = Tr("създава изгледи, ако има и ALTER за схемата"),
        ["CREATE PROCEDURE"] = Tr("създава процедури, ако има и ALTER за схемата"), ["CREATE FUNCTION"] = Tr("създава функции, ако има и ALTER за схемата"), ["CREATE SCHEMA"] = Tr("създава схеми"),
        ["BACKUP DATABASE"] = Tr("прави архив на базата на самия сървър")
    };

    private static readonly Dictionary<string, string> RoleTexts = new()
    {
        ["sysadmin"] = Tr("пълна власт над сървъра, без никакви проверки"), ["securityadmin"] = Tr("управлява входовете и правата им"), ["serveradmin"] = Tr("сменя настройките на сървъра и го спира"),
        ["setupadmin"] = Tr("добавя свързани сървъри"), ["processadmin"] = Tr("прекъсва чужди връзки"), ["diskadmin"] = Tr("управлява файловете на диска"), ["dbcreator"] = Tr("създава, променя и изтрива бази"),
        ["bulkadmin"] = Tr("зарежда данни от файлове на сървъра"),
        ["db_owner"] = Tr("пълна власт над базата"), ["db_datareader"] = Tr("чете всички таблици"), ["db_datawriter"] = Tr("пише във всички таблици, но само по себе си не чете"), ["db_ddladmin"] = Tr("създава и променя таблици, изгледи и процедури"),
        ["db_accessadmin"] = Tr("пуска и спира потребители в базата"), ["db_securityadmin"] = Tr("управлява ролите и правата в базата"), ["db_backupoperator"] = Tr("прави архив на базата"),
        ["db_denydatareader"] = Tr("забранява четенето, каквото и друго да е дадено"), ["db_denydatawriter"] = Tr("забранява писането, каквото и друго да е дадено")
    };

    private readonly SqlServerBrowser browser;
    private readonly Func<IEnumerable<string>> databases;
    private readonly Action<string> ownPassword;
    private readonly AvaloniaList<MsAccount> shown = [];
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

    private MsAccess? access;
    private string database;
    private readonly Dictionary<string, MsDraft> drafts = [];
    private readonly HashSet<MsPlace> pinned = [];
    private string? current;
    private bool filling;
    private MsPlace selected = MsPlace.Whole;
    private Action refreshRights = () => { };
    private IDisposable? highlight;

    public SqlBrowser Browser => browser;
    public bool HasChanges => drafts.Values.Any(draft => draft.Changes > 0);
    public bool IsBusy { get; private set; }

    private MsDraft? Draft => current is null ? null : drafts.GetValueOrDefault(current);

    /// <param name="databases">Базите от дървото.</param>
    /// <param name="ownPassword">Получава новата парола на потребителя, с който връзката е отворена.</param>
    public SqlServerUsersView(SqlServerBrowser browser, Func<IEnumerable<string>> databases, Action<string> ownPassword)
    {
        this.browser = browser;
        this.databases = databases;
        this.ownPassword = ownPassword;
        database = browser.DatabaseName.Length > 0 ? browser.DatabaseName : databases().FirstOrDefault() ?? "master";
        AutomationProperties.SetName(search, Tr("Търси потребител"));
        ToolTip.SetTip(search, "Ctrl+F");
        users = new ListBox
        {
            ItemsSource = shown, Background = Brushes.Transparent, Padding = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<MsAccount>((account, _) => account is null ? null : AccountRow(account), false)
        };
        AutomationProperties.SetName(users, Tr("Потребители"));
        ScrollViewer.SetHorizontalScrollBarVisibility(users, ScrollBarVisibility.Disabled);
        users.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(10, 0)), new Setter(MinHeightProperty, 26d) }
        });
        users.SelectionChanged += (_, _) =>
        {
            if (filling || users.SelectedItem is not MsAccount account)
                return;
            Say("");
            Show(account.Key);
        };
        search.TextChanged += (_, _) => ShowList();
        system.IsCheckedChanged += (_, _) => ShowList();

        var reload = Ui.Button(Tr("Обнови"), Ui.Icons.Refresh, tip: "F5");
        reload.Click += async (_, _) => await ReloadAsync();
        add.Click += async (_, _) => await CreateAsync(null);
        duplicate.Click += async (_, _) => await CreateAsync(Draft?.Account);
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
        MsAccess? found = null;
        if (!await RunAsync(Tr("Четене на потребителите…"), async () => found = await browser.AccessAsync(name, default)))
            return false;
        if (name != database)
            pinned.Clear();
        (access, database) = (found, name);
        drafts.Clear();
        if (current is null || found!.Find(current) is null)
            current = found!.Accounts.FirstOrDefault(account => account.Login == found.Current)?.Key ?? "U:" + MsAccount.Everyone;
        if (found!.Find(current) is { System: true })
            system.IsChecked = true;
        ShowList();
        Show(current);
        return true;
    }

    private void Show(string key)
    {
        if (access?.Find(key) is not { } account)
            return;
        current = key;
        if (!drafts.ContainsKey(key))
            drafts[key] = new MsDraft(access, account);
        selected = MsPlace.Whole;
        details.IsVisible = true;
        title.Text = account.Label;
        var draft = drafts[key];
        kind.Text = account.IsEveryone ? Tr("Това не е потребител. Правата тук важат за всички, които имат достъп до базата, и за бъдещите.")
            : account.System ? account.IsRole ? Tr("Вградена роля. Сама не се променя, но може да я дадеш на потребител от неговия раздел „Вход и роли“.") : Tr("Служебен вход на сървъра. Само се показва.")
            : account.IsRole ? Tr($"Роля в базата {access.Database}. Правата ѝ стигат до всички нейни членове.")
            : account.IsOwner ? Tr($"Собственик на базата {access.Database}. В нея се казва dbo, има всички права и те не могат да се отнемат.")
            : account.Login is null ? access.SeesAll ? draft.CanLink ? Tr("Потребител без вход. Така остава след пренасяне на базата от друг сървър. В „Вход и роли“ може да се свърже с входа със същото име.")
                : Tr("Потребител без вход: има права в базата, но никой не влиза с него.") : Tr("Входът му не се вижда с твоите права.")
            : draft.Own && browser.AllowWrites ? Tr("С този вход е отворена връзката. Не може да се изтрие или преименува оттук.")
            : account.User is null && !draft.Full ? Tr($"Още няма достъп до базата {access.Database}. С първото дадено право в нея се създава и потребител.")
            : account.User is not null && account.User != account.Login ? Tr($"В базата {access.Database} потребителят му се казва {account.User}.") : "";
        kind.IsVisible = kind.Text.Length > 0;
        ShowMatrix();
        loginArea.Content = LoginSection(draft);
        ShowState();
    }

    private void ShowList()
    {
        if (access is null)
            return;
        system.Content = Tr($"Покажи служебните ({access.Accounts.Count(account => account.System)})");
        version.Text = $"{browser.Name} · SQL Server {access.Version}";
        var text = search.Text?.Trim() ?? "";
        filling = true;
        shown.Clear();
        shown.AddRange(access.Accounts.Where(account => account.Label.Contains(text, StringComparison.CurrentCultureIgnoreCase) && (system.IsChecked == true || !account.System))
            .OrderBy(account => account.IsEveryone ? 0 : account.System ? 4 : account.IsRole ? 3 : account.Login is null ? 2 : 1));
        users.SelectedItem = shown.FirstOrDefault(account => account.Key == current);
        filling = false;
        var real = shown.Count(account => !account.IsRole);
        var roles = shown.Count(account => account is { IsRole: true, IsEveryone: false });
        count.Text = $"{(real == 1 ? Tr("1 потребител") : Tr($"{real:N0} потребители"))}, {(roles == 1 ? Tr("1 роля") : Tr($"{roles:N0} роли"))}" + (access.SeesAll ? "" : Tr(". С твоите права се вижда само част от тях."));
        count.TextWrapping = TextWrapping.Wrap;
    }

    private Control AccountRow(MsAccount account)
    {
        var icon = Ui.Icon(Ui.Icons.User).Use(TextBlock.ForegroundProperty, Ui.Muted);
        icon.Margin = new Thickness(0, 0, 6, 0);
        var name = Ui.Text(account.Label);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var marks = Ui.Row();
        marks.Spacing = 4;
        if (account.Login is not null && account.Login == access?.Current)
            marks.Children.Add(Badge(Tr("ти"), Ui.Accent, Tr("С този вход е отворена връзката")));
        if (access?.IsAdmin(account) == true)
            marks.Children.Add(Badge(Tr("всичко"), Ui.Warning, Tr("sysadmin: пълна власт над сървъра")));
        if (account.Disabled)
            marks.Children.Add(Badge(Tr("спрян"), Ui.Muted, Tr("С този вход не може да се влиза")));
        if (account.IsWindows)
            marks.Children.Add(Badge(account.Type == 'G' ? Tr("група") : "Windows", Ui.Muted, Tr("Влиза с профила си в Windows, без отделна парола")));
        if (account is { IsRole: true, IsEveryone: false })
            marks.Children.Add(Badge(Tr("роля"), Ui.Muted, Tr("Група с общи права в тази база. С нея не се влиза")));
        else if (account is { Login: null, IsEveryone: false, System: false, Contained: false } && access?.SeesAll == true)
            marks.Children.Add(Badge(Tr("без вход"), Ui.Muted, Tr("Има го в базата, но никой не може да влезе с него")));
        else if (account is { User: null, IsRole: false } && access is { } found && !found.IsAdmin(account))
            name.Opacity = 0.65;
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(marks, Dock.Right);
        var row = new DockPanel { Background = Brushes.Transparent, Children = { icon, marks, name } };
        ToolTip.SetTip(row, account.Label + (name.Opacity < 1 ? Tr($": няма достъп до базата {access?.Database}") : ""));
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

    private bool Editable(MsDraft draft) => browser.AllowWrites && !draft.ReadOnly;

    /// <summary>Квадратче за едно право с обяснение откъде идва.</summary>
    public static RightCell Cell(MsDraft draft, MsPlace place, string privilege, bool writable, Action changed) =>
        new(privilege, place.FullName, () => draft.State(place, privilege), state => draft.Describe(place, privilege, state), () => draft.Toggle(place, privilege), writable, changed);

    /// <summary>Таблицата с правата: базата, схемите и таблиците в тях.</summary>
    private void ShowMatrix()
    {
        if (Draft is not { } draft || access is not { } found)
            return;
        var writable = Editable(draft);
        List<(MsPlace Place, Border View, RightCell[] Cells, TextBlock Others)> rows = [];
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
                ToolTip.SetTip(label, Tr("CONNECT: влиза в базата"));
            Place(header, label, index + 1);
        }
        Place(header, Ui.MutedText(Tr("Други")), 7);
        panel.Children.Add(new Border { Child = header, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BorderBrushProperty, Ui.Line));

        AddRow(MsPlace.Whole, Tr($"База {found.Database}"), Ui.Icons.Database, 0);
        // Таблица се показва поотделно, само ако нещо е дадено или забранено точно за нея.
        var separate = draft.Used.Union(draft.Columns.Select(column => column.Place)).Union(pinned).Where(place => place.Kind == MsKind.Object).ToLookup(place => place.Schema);
        foreach (var schema in found.Schemas)
        {
            AddRow(new(MsKind.Schema, schema), schema, Ui.Icons.Schema, 0);
            var tables = separate[schema].OrderBy(place => place.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            foreach (var table in tables.Take(200))
                AddRow(table, table.Name, Ui.Icons.Table, 1);
            if (tables.Length > 200)
                panel.Children.Add(new Border { Child = Ui.MutedText(Tr($"и още {tables.Length - 200:N0} с отделни права. Всички са в раздела SQL.")), Padding = new Thickness(54, 6) });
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
        var addTable = Ui.Button(Tr("Таблица…"), Ui.Icons.Plus, tip: Tr("Ред с права само за една таблица, изглед или процедура"));
        addTable.Click += (_, _) => PickTable(addTable);
        Button Preset(string label, string tip, string[]? rights)
        {
            var button = Ui.Button(label, tip: tip);
            button.Click += (_, _) =>
            {
                draft.Set(selected, rights);
                ShowMatrix();
            };
            button.IsEnabled = writable && !draft.Full;
            return button;
        }
        var reach = Tr(" Дава и достъпа до базата. За схема и база важи и за бъдещите таблици.");
        var tools = Ui.Tools(Ui.MutedText(Tr("База")), where, addTable, Ui.MutedText(Tr("За избрания ред:")), Preset(Tr("Само четене"), "SELECT." + reach, MsAccess.Read),
            Preset(Tr("Четене и запис"), Tr("SELECT, INSERT, UPDATE и DELETE.") + reach, MsAccess.Write), Preset(Tr("Всичко"), Tr("CONTROL: пълна власт над избраното и всичко в него"), null),
            Preset(Tr("Нищо"), Tr("Отнема дадените права върху избраното и всичко в него. Забраните и ролите остават"), []));
        tools.Margin = new Thickness(0, 10, 0, 6);
        var scroll = RightCell.Scroll(new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 12), Children = { box, panel, RightCell.Legend(denied: true) } }, 700);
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
            selected = MsPlace.Whole;
        Select(selected);

        void AddRow(MsPlace place, string text, string symbol, int depth)
        {
            var available = found.For(place);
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
                var privilege = index > 0 ? column : "CONNECT";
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

        void Select(MsPlace place)
        {
            selected = place;
            highlight?.Dispose();
            var view = rows.First(row => row.Place == place).View;
            highlight = view.Bind(Border.BackgroundProperty, view.GetResourceObservable(Ui.Selection));
            refreshRights();
        }
    }

    private static bool InMain(string privilege) => privilege == "CONNECT" || Main.Contains(privilege);

    private static string Others(MsDraft draft, MsAccess access, MsPlace place)
    {
        var states = access.For(place).Where(name => !InMain(name)).Select(name => draft.State(place, name)).ToArray();
        int Count(params RightState[] wanted) => states.Count(wanted.Contains);
        List<string> parts = [];
        if (Count(RightState.Given, RightState.Inherited) is > 0 and var given)
            parts.Add(Tr($"още {given}"));
        if (Count(RightState.WillGive) is > 0 and var give)
            parts.Add($"+{give}");
        if (Count(RightState.WillTake) is > 0 and var take)
            parts.Add($"−{take}");
        if (Count(RightState.Denied) is > 0 and var denied)
            parts.Add(Tr($"забранени {denied}"));
        if (draft.Columns.Any(item => item.Place == place))
            parts.Add(Tr("колони"));
        return parts.Count == 0 ? Tr("други…") : string.Join(", ", parts);
    }

    private void ShowOthers(Control at, MsDraft draft, MsPlace place, IReadOnlyList<string> available, bool writable)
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
            list.Children.Add(Ui.Row(cell, Ui.Text(name), Ui.MutedText(About[name])));
        }
        new Flyout { Content = list, Placement = PlacementMode.BottomEdgeAlignedRight }.ShowAt(at);
    }

    /// <summary>Какво значи редът и откъде идват правата в него. Първият текст е заглавието.</summary>
    private static IEnumerable<string> Explain(MsDraft draft, MsAccess access, MsPlace place)
    {
        yield return char.ToUpper(place.FullName[0]) + place.FullName[1..] + (place.Kind == MsKind.Database ? " " + access.Database : "");
        yield return place.Kind switch
        {
            MsKind.Database => Tr("Входът е общ за сървъра, а правата се дават във всяка база поотделно. SELECT и другите права на този ред важат за всички таблици в базата, и за бъдещите."),
            MsKind.Schema => Tr("Даденото тук важи за всички таблици в схемата, и за бъдещите. За да се създават таблици в нея, трябват ALTER тук и CREATE TABLE за базата."),
            _ => Tr("Важи само за този обект. Даденото за схемата или базата не може да се отнеме само за него.")
        };
        if (draft.Account.Type == 'U')
            yield return Tr("Правата, които идват от групите му в Windows, не се виждат тук. Те са при самите групи, ако имат вход.");
        var states = access.For(place).Select(name => (Name: name, State: draft.State(place, name))).ToArray();
        foreach (var source in states.Where(item => item.State == RightState.Inherited).GroupBy(item => draft.Source(place, item.Name)!))
            yield return Tr($"{string.Join(", ", source.Select(item => item.Name))} {(source.Count() == 1 ? Tr("идва") : Tr("идват"))} от {source.Key}.");
        foreach (var source in access.For(place).Select(name => (Name: name, From: draft.Denied(place, name))).Where(item => item.From is not null).GroupBy(item => item.From))
            yield return Tr($"{string.Join(", ", source.Select(item => item.Name))} {(source.Count() == 1 ? Tr("е забранено") : Tr("са забранени"))}: {source.Key}. Забраната е по-силна от всяко дадено право.") +
                (source.Key == Tr("DENY точно тук") ? Tr(" Щракването я маха.") : "");
        if (place != MsPlace.Whole && states.Any(item => item.State is RightState.Given or RightState.WillGive) && !draft.Account.IsRole && !draft.Has(MsPlace.Whole, "CONNECT"))
            yield return Tr("Засега не действа: липсва CONNECT към базата.");
        foreach (var column in draft.Columns.Where(item => item.Place == place))
            yield return Tr($"Само за отделни колони: {(column.State == 'D' ? Tr("забранено ") : "")}{column.Privilege} ({column.Columns}). Показва се и се пази, но не се редактира оттук.");
        if (draft.Now(place).Any(right => right.Value == 'W'))
            yield return Tr("Част от правата са дадени WITH GRANT OPTION: потребителят може да ги дава и на други. При отнемане ги губят и те.");
    }

    private void PickTable(Control at)
    {
        if (access is not { } found || Draft is not { } draft)
            return;
        var names = found.Places.Keys.Where(item => item.Kind == MsKind.Object).OrderBy(item => item.Schema).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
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
            pinned.Add(selected = table);
            ShowMatrix();
        };
        flyout.ShowAt(at);
        filter.Focus();
    }

    private Control LoginSection(MsDraft draft)
    {
        var account = draft.Account;
        if (account.IsEveryone || access is not { } found)
            return new TextBlock { Text = Tr("public не е потребител и няма вход, парола или роли."), Margin = new Thickness(0, 14) };
        var editable = Editable(draft);
        var form = new FieldGrid(130) { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12) };
        CheckBox Check(string text, bool value, bool enabled, Action<bool> changed)
        {
            var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = value, IsEnabled = enabled };
            AutomationProperties.SetName(box, text);
            box.IsCheckedChanged += (_, _) => { changed(box.IsChecked == true); refreshRights(); ShowState(); };
            return box;
        }
        TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        string Named(string role) => role + (RoleTexts.TryGetValue(role, out var about) ? ": " + about : "");
        var name = new TextBox { Text = draft.Name, IsEnabled = editable && !draft.Own && (account.IsRole || account is { Login: not null, Type: 'S' }) };
        AutomationProperties.SetName(name, Tr("Име"));
        name.TextChanged += (_, _) => { draft.Name = name.Text ?? ""; ShowState(); };
        form.Add(Tr("Име"), name);
        if (account.Login is not null)
        {
            form.Add(Tr("Вход"), Check(Tr("Може да влиза"), !draft.Disabled, editable && !draft.Own, value => draft.Disabled = !value), account.IsWindows ? Tr("Влиза с профила си в Windows.") : null);
            if (account.Type == 'S')
            {
                var password = new PasswordField(Tr("Нова парола")) { Text = draft.Password, IsEnabled = editable };
                password.Changed += () => { draft.Password = password.Text; ShowState(); };
                form.Add(Tr("Нова парола"), password, Tr("Празно поле запазва сегашната. Тя не може да се прочете от сървъра."));
            }
            var roles = new StackPanel();
            foreach (var role in found.ServerRoles.Where(role => !role.StartsWith("##", StringComparison.Ordinal) || draft.ServerRoles.Contains(role)))
                roles.Children.Add(Check(Named(role), draft.ServerRoles.Contains(role), editable && account.Login != "sa" && !(draft.Own && draft.ServerRoles.Contains(role) && role is "sysadmin" or "securityadmin"),
                    value => { if (value) draft.ServerRoles.Add(role); else draft.ServerRoles.Remove(role); }));
            form.Add(Tr("За целия сървър"), roles);
            if (found.ServerRights.Where(right => right.Login == account.Login).Select(right => right.Text).ToArray() is { Length: > 0 } rights)
                form.Add(Tr("Други права"), Text(string.Join("\n", rights)), Tr("Важат за целия сървър. Само се показват."));
        }
        else if (draft.CanLink)
            form.Add(Tr("Вход"), Check(Tr($"Свържи с входа {account.User}"), draft.Link, editable, value => draft.Link = value), Tr("Правата в базата остават, а влизането става с паролата на входа."));
        if (!account.IsOwner)
        {
            var member = new StackPanel();
            foreach (var role in found.Accounts.Where(role => role is { IsRole: true, IsEveryone: false } && role.User != account.User).OrderBy(role => role.Fixed))
                member.Children.Add(Check(Named(role.User!), draft.Roles.Contains(role.User!), editable, value => draft.SetRole(role.User!, value)));
            form.Add(Tr("Роли в базата"), new ScrollViewer { Content = member, MaxHeight = 280 }, Tr($"Само в {found.Database}. Правата на отметнатите роли стигат и до него."));
        }
        if (account.IsRole)
            form.Add(Tr("Членове"), Text(found.Members.Where(item => item.Role == account.User).Select(item => item.Member).ToArray() is { Length: > 0 } members ? string.Join(", ", members) : Tr("няма")));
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
        duplicate.IsEnabled = browser.AllowWrites && draft is { Account: { System: false, IsEveryone: false } } && (draft.Account.Login is not null && draft.Account.Type == 'S' || draft.Account.IsRole);
        drop.IsEnabled = browser.AllowWrites && draft is { Own: false, Account: { System: false, IsEveryone: false } } && draft.Account.Login != "sa" && draft.Account is not { Login: null, IsOwner: true };
        discard.IsVisible = save.IsVisible = changes > 0;
        ((TextBlock)((StackPanel)save.Content!).Children[1]).Text = Tr($"Запиши {RightCell.Count(changes)}…");
        status.Text = changes == 0 ? !browser.AllowWrites ? Tr("Само за преглед.") : Tr("Правата се сменят с щракване. Нищо не се изпълнява преди прегледа на заявките.")
            : Tr($"{RightCell.Count(changes)}{(changed.Length > 1 ? Tr($" при {changed.Length} потребители") : changed[0].Account.Key == current ? "" : Tr($" при {changed[0].Account.Label}"))} · още нищо не е изпълнено");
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
        sqlText.Text = Tr($"-- Сегашните права на {draft.Account.Label} в база {access.Database}\n") + string.Join("\n", draft.Describe().Select(line => line + ";")) + pending;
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
        (MsDraft Draft, UserPlan Plan)[] changes;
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
        var name = Draft is { Account.IsEveryone: false } draft ? (draft.Account.Login is null ? "U:" : "L:") + draft.Name.Trim() : current;
        if (!await RunAsync(Tr("Сървърът изпълнява заявките…"), () => browser.ChangeUsersAsync(reviewed, changes, ownPassword)))
            return;
        current = name;
        if (!await LoadAsync(database))
            return;
        selected = place;
        ShowMatrix();
        status.Text = Tr($"Записано: {(number == 1 ? Tr("1 заявка") : Tr($"{number} заявки"))}.");
    }

    private async Task CreateAsync(MsAccount? from)
    {
        if (access is null || TopLevel.GetTopLevel(this) is not Window owner || !await LeaveChangesAsync(owner))
            return;
        NewAccount? added = null;
        string? reason = null;
        while (true)
        {
            added = await new NewAccountDialog(browser, access!, databases().ToArray(), from, added, reason).ShowDialog<NewAccount?>(owner);
            if (added is null)
                return;
            reason = null;
            if (added.Database is { Length: > 0 } wanted && wanted != database && !await LoadAsync(wanted))
                return;
            var draft = new MsDraft(access!, added.Type == 'R' ? new(null, added.Name, 'R') : new(added.Name, null, added.Type), isNew: true) { Password = added.Password };
            if (from is not null)
                draft.CopyFrom(from);
            else if (added.Database.Length > 0)
                draft.Set(MsPlace.Whole, added.Rights);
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
                plan = plan with { Warnings = [.. plan.Warnings, Tr($"Копират се ролите и правата в базата {access!.Database}") + (from.IsRole ? "." : Tr($" и ролите за целия сървър. Правата на {from.Name} в другите бази не се копират."))] };
            if (!await UserReviewWindow.AskAsync(owner, browser, [plan], Tr("Нов потребител"), Tr("Създай")))
                continue;
            if (await RunAsync(Tr("Сървърът създава потребителя…"), () => browser.ChangeUsersAsync(access!, [(draft, plan)])))
            {
                current = draft.Account.Key;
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
        if (!await RunAsync(Tr("Преглед…"), async () => plan = await browser.PlanDropUserAsync(reviewed, draft.Account, default)) || plan is null ||
            !await UserReviewWindow.AskAsync(owner, browser, [plan], Tr($"Изтриване на {draft.Account.Label}"), Tr("Изтрий завинаги")))
            return;
        if (!await RunAsync(Tr("Сървърът изтрива…"), () => browser.DropUserAsync(reviewed, draft.Account, plan)))
            return;
        if (await LoadAsync(database))
            status.Text = Tr($"{draft.Account.Label} е изтрит.");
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

/// <param name="Type">S е вход с парола, U е от Windows, R е роля в базата.</param>
/// <param name="Database">Празно е без права засега. Ролята е винаги в избраната база.</param>
/// <param name="Rights">Null са всички права.</param>
internal sealed record NewAccount(string Name, char Type, string Password, string Database, string[]? Rights);

/// <summary>Нов вход, роля или копие на наличен. Връща null при отказ.</summary>
internal sealed class NewAccountDialog : Window
{
    /// <param name="before">Вече въведеното, когато прозорецът се отваря отново.</param>
    public NewAccountDialog(SqlServerBrowser browser, MsAccess access, IReadOnlyList<string> databases, MsAccount? from, NewAccount? before, string? problem)
    {
        Title = (from is null ? Tr("Нов потребител") : Tr($"Копие на {from.Name}")) + $" · {browser.Name}";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var name = new TextBox { Text = before?.Name ?? "", MaxLength = 128 };
        AutomationProperties.SetName(name, Tr("Име"));
        var password = new PasswordField(Tr("Парола")) { Text = before?.Password ?? "" };
        var type = before?.Type ?? from?.Type ?? 'S';
        RadioButton Choice(string label, string group, bool chosen) => new() { Content = new TextBlock { Text = label }, GroupName = group, FontSize = Ui.TextSize, IsChecked = chosen };
        var (sql, windows, role) = (Choice(Tr("С парола"), "type", type == 'S'), Choice(Tr("От Windows"), "type", type == 'U'), Choice(Tr($"Роля в {access.Database}"), "type", type == 'R'));
        var none = Tr("без права засега");
        var database = new ComboBox { ItemsSource = databases.Prepend(none).ToArray(), HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = before is { Database: { Length: > 0 } chosen } && databases.Contains(chosen) ? chosen : none };
        AutomationProperties.SetName(database, Tr("Права върху база"));
        RadioButton[] presets = [Choice(Tr("Само четене"), "rights", before is not { Rights: null } and not { Rights.Length: > 1 }), Choice(Tr("Четене и запис"), "rights", before?.Rights?.Length > 1), Choice(Tr("Всичко"), "rights", before is { Rights: null })];
        void Fit()
        {
            password.IsEnabled = sql.IsChecked == true;
            database.IsEnabled = role.IsChecked != true;
            if (role.IsChecked == true && databases.Contains(access.Database))
                database.SelectedItem = access.Database;
        }
        foreach (var choice in new[] { sql, windows, role })
            choice.IsCheckedChanged += (_, _) => Fit();

        var form = new FieldGrid(120);
        form.Add(Tr("Име"), name);
        if (from is null)
            form.Add(Tr("Вид"), Ui.Row(sql, windows, role), Tr(@"От Windows се пише като ФИРМА\ivan и влиза без отделна парола. Роля е група с общи права само в една база, с нея не се влиза."));
        if (from is not { IsRole: true })
            form.Add(Tr("Парола"), password, Tr("Сървърът обикновено иска поне 8 знака с главни и малки букви, цифри или други знаци."));
        if (from is null)
        {
            form.Add(Tr("Права върху"), database);
            form.Add("", Ui.Row(presets), Tr("Важи за всички таблици в базата, и за бъдещите. Останалото се нагласява после."));
        }
        else
            form.Add(Tr("Права"), Ui.Text(Tr($"същите като на {from.Name} в базата {access.Database}")));
        Fit();

        var message = new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap }.Use(TextBlock.ForegroundProperty, Ui.Warning);
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(null);
        var next = Ui.Button(Tr("Покажи заявките…"), primary: true);
        next.IsDefault = true;
        next.Click += (_, _) =>
        {
            var wanted = name.Text?.Trim() ?? "";
            var kind = from is { IsRole: true } || role.IsChecked == true ? 'R' : windows.IsChecked == true ? 'U' : 'S';
            var account = kind == 'R' ? new MsAccount(null, wanted, kind) : new MsAccount(wanted, null, kind);
            message.Text = MsDraft.NameProblem(wanted, account) ??
                (access.Accounts.Any(other => (kind == 'R' ? other.User : other.Login)?.Equals(wanted, StringComparison.OrdinalIgnoreCase) == true) ? Tr($"Вече има {wanted}.")
                : kind == 'S' && password.Text.Length == 0 ? Tr("Въведи парола или натисни „Измисли“.") : "");
            if (message.Text.Length > 0)
                return;
            var where = from is null && database.SelectedItem is string selected && selected != none ? kind == 'R' ? access.Database : selected : "";
            Close(new NewAccount(wanted, kind, kind == 'S' ? password.Text : "", where, presets[0].IsChecked == true ? MsAccess.Read : presets[1].IsChecked == true ? MsAccess.Write : null));
        };
        var buttons = Ui.Row(cancel, next);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { form, message, buttons } };
        Opened += (_, _) => name.Focus();
    }
}
