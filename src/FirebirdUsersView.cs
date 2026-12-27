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

/// <summary>Кой има достъп до една таблица или изглед във Firebird.</summary>
internal sealed class FirebirdAccess(FirebirdBrowser browser, string table) : IAccessSource
{
    private readonly FbPlace place = new("TABLE", table);

    public SqlBrowser Browser => browser;
    public string Title => table;
    public IReadOnlyList<string> Columns { get; } = FbAccess.For(FbPlace.Tables);
    public string Note => Tr("Собственикът на таблицата и SYSDBA имат всички права. Правата на роля важат само когато програмата я посочи при свързването.");

    public async Task<IAccessRow[]> LoadAsync()
    {
        var access = await browser.AccessAsync(default);
        return access.Places.ContainsKey(place) ? access.Accounts.OrderBy(account => !account.IsEveryone).Select(account => new Row(new FbDraft(access, account), Columns, place)).ToArray() : [];
    }

    public Task SaveAsync(IReadOnlyList<(IAccessRow Row, UserPlan Plan)> changes) => browser.ChangeUsersAsync(changes.Select(change => (((Row)change.Row).Draft, change.Plan)).ToArray());

    private sealed record Row(FbDraft Draft, IReadOnlyList<string> Columns, FbPlace Place) : IAccessRow
    {
        public string Name => Draft.Account.Key;
        public string Label => Draft.Account.Label + (Draft.Own ? Tr(" (ти)") : Draft.Account.IsRole ? Tr(" (роля)") : "");
        public int Changes => Draft.Changes;
        public RightState State(int column) => Draft.State(Place, Columns[column]);
        public IEnumerable<string> Sources(int column) => State(column) == RightState.Inherited ? [Draft.Source(Place, Columns[column])!] : [];
        public RightCell Cell(int column, bool writable, Action changed) => FirebirdUsersView.Cell(Draft, Place, Columns[column], writable && !Draft.Full, changed);
        public void GiveReading() => Draft.GiveReading(Place);
        public UserPlan Plan() => Draft.Plan();
    }
}

/// <summary>Потребителите на Firebird и правата им в базата. Промените се събират и се изпълняват заедно след преглед.</summary>
internal sealed class FirebirdUsersView : UserControl, IUsersView
{
    private const string Widths = "*,64,64,64,64,92,72,70";
    private static readonly string[] Main = ["SELECT", "INSERT", "UPDATE", "DELETE", "REFERENCES", "EXECUTE"];

    private readonly FirebirdBrowser browser;
    private readonly Action<string> ownPassword;
    private readonly AvaloniaList<FbAccount> shown = [];
    private readonly ListBox users;
    private readonly TextBox search = new() { PlaceholderText = Tr("Търси потребител") };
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
    private readonly Button duplicate = Ui.Button(Tr("Дублирай…"), Ui.Icons.Copy, tip: Tr("Нов потребител със същите роли и същите права"));
    private readonly Button drop = Ui.Button(Tr("Изтрий…"), Ui.Icons.Delete);
    private readonly Button discard = Ui.Button(Tr("Отмени промените"));
    private readonly Button save = Ui.Button(Tr("Запиши…"), Ui.Icons.Save, primary: true, tip: Tr("Показва заявките и ги изпълнява след потвърждение · Ctrl+S"));

    private FbAccess? access;
    private readonly Dictionary<string, FbDraft> drafts = [];
    private readonly HashSet<FbPlace> pinned = [];
    private string? current;
    private bool filling;
    private FbPlace selected = FbPlace.Tables;
    private Action refreshRights = () => { };
    private IDisposable? highlight;

    public SqlBrowser Browser => browser;
    public bool HasChanges => drafts.Values.Any(draft => draft.Changes > 0);
    public bool IsBusy { get; private set; }

    private FbDraft? Draft => current is null ? null : drafts.GetValueOrDefault(current);

    /// <param name="ownPassword">Получава новата парола на потребителя, с който връзката е отворена.</param>
    public FirebirdUsersView(FirebirdBrowser browser, Action<string> ownPassword)
    {
        this.browser = browser;
        this.ownPassword = ownPassword;
        AutomationProperties.SetName(search, Tr("Търси потребител"));
        ToolTip.SetTip(search, "Ctrl+F");
        users = new ListBox
        {
            ItemsSource = shown, Background = Brushes.Transparent, Padding = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<FbAccount>((account, _) => account is null ? null : AccountRow(account), false)
        };
        AutomationProperties.SetName(users, Tr("Потребители"));
        ScrollViewer.SetHorizontalScrollBarVisibility(users, ScrollBarVisibility.Disabled);
        users.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(10, 0)), new Setter(MinHeightProperty, 26d) }
        });
        users.SelectionChanged += (_, _) =>
        {
            if (filling || users.SelectedItem is not FbAccount account)
                return;
            Say("");
            Show(account.Key);
        };
        search.TextChanged += (_, _) => ShowList();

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

        var bottom = new StackPanel { Margin = new Thickness(10, 4, 10, 8), Children = { count } };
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
        await LoadAsync();
    }

    private async Task<bool> LoadAsync()
    {
        FbAccess? found = null;
        if (!await RunAsync(Tr("Четене на потребителите…"), async () => found = await browser.AccessAsync(default)))
            return false;
        access = found;
        drafts.Clear();
        if (current is null || found!.Find(current) is null)
            current = "U:" + found!.Current;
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
            drafts[key] = new FbDraft(access, account);
        selected = FbPlace.Tables;
        details.IsVisible = true;
        title.Text = account.Label;
        var draft = drafts[key];
        kind.Text = account.IsEveryone ? Tr("Това не е потребител. Правата тук важат за всички, които влизат в базата, и за бъдещите.")
            : account.IsRole ? Tr($"Роля в базата {access.Database}. Правата ѝ важат само когато програмата я посочи при свързването.")
            : account.IsOwner ? Tr("Главният администратор на сървъра. Има всички права и те не могат да се отнемат.")
            : !account.Known ? access.SeesAll ? Tr("Има права в тази база, но такъв потребител на сървъра няма. Така остава след изтриване или след пренасяне на файла от друг сървър.")
                : Tr("Има права в тази база. Дали го има на сървъра, вижда само администраторът.")
            : draft.Own && browser.AllowWrites ? Tr("С този потребител е отворена връзката. Не може да се изтрие оттук.") : "";
        kind.IsVisible = kind.Text.Length > 0;
        ShowMatrix();
        loginArea.Content = LoginSection(draft);
        ShowState();
    }

    private void ShowList()
    {
        if (access is null)
            return;
        version.Text = $"{browser.Name} · Firebird {access.Version}";
        var text = search.Text?.Trim() ?? "";
        filling = true;
        shown.Clear();
        shown.AddRange(access.Accounts.Where(account => account.Label.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(account => account.IsEveryone ? 0 : account.IsRole ? 3 : !account.Known ? 2 : 1));
        users.SelectedItem = shown.FirstOrDefault(account => account.Key == current);
        filling = false;
        var real = shown.Count(account => account.Kind == FbAccountKind.User);
        var roles = shown.Count(account => account.IsRole);
        count.Text = $"{(real == 1 ? Tr("1 потребител") : Tr($"{real:N0} потребители"))}, {(roles == 1 ? Tr("1 роля") : Tr($"{roles:N0} роли"))}" + (access.SeesAll ? "" : Tr(". Всички потребители вижда само администраторът."));
        count.TextWrapping = TextWrapping.Wrap;
    }

    private Control AccountRow(FbAccount account)
    {
        var icon = Ui.Icon(Ui.Icons.User).Use(TextBlock.ForegroundProperty, Ui.Muted);
        icon.Margin = new Thickness(0, 0, 6, 0);
        var name = Ui.Text(account.Label);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var marks = Ui.Row();
        marks.Spacing = 4;
        if (account.Key == "U:" + access?.Current)
            marks.Children.Add(Badge(Tr("ти"), Ui.Accent, Tr("С този потребител е отворена връзката")));
        if (account.IsOwner)
            marks.Children.Add(Badge(Tr("всичко"), Ui.Warning, Tr("Пълна власт над сървъра")));
        else if (account.Admin)
            marks.Children.Add(Badge(Tr("админ"), Ui.Warning, Tr("Управлява потребителите на сървъра")));
        if (!account.Active)
            marks.Children.Add(Badge(Tr("спрян"), Ui.Muted, Tr("С този потребител не може да се влиза")));
        if (account.IsRole)
            marks.Children.Add(Badge(Tr("роля"), Ui.Muted, Tr("Група с общи права в тази база. С нея не се влиза")));
        else if (!account.Known && access?.SeesAll == true)
            marks.Children.Add(Badge(Tr("няма го"), Ui.Muted, Tr("Има права в базата, но го няма на сървъра")));
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(marks, Dock.Right);
        var row = new DockPanel { Background = Brushes.Transparent, Children = { icon, marks, name } };
        ToolTip.SetTip(row, account.Label);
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

    private bool Editable(FbDraft draft) => browser.AllowWrites && !draft.Full;

    /// <summary>Квадратче за едно право с обяснение откъде идва.</summary>
    public static RightCell Cell(FbDraft draft, FbPlace place, string privilege, bool writable, Action changed) =>
        new(privilege, place.FullName, () => draft.State(place, privilege), state => draft.Describe(place, privilege, state), () => draft.Toggle(place, privilege), writable, changed);

    /// <summary>Таблицата с правата: общият ред за всеки вид и тези с отделни права.</summary>
    private void ShowMatrix()
    {
        if (Draft is not { } draft || access is not { } found)
            return;
        var writable = Editable(draft);
        List<(FbPlace Place, Border View, RightCell[] Cells, TextBlock Columns)> rows = [];
        highlight = null;
        var panel = new StackPanel();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), Height = 28 };
        Place(header, Ui.MutedText(Tr("Къде важи")), 0);
        foreach (var (index, name) in Main.Index())
        {
            var label = Ui.MutedText(name);
            label.FontSize = 11;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            Place(header, label, index + 1);
        }
        panel.Children.Add(new Border { Child = header, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BorderBrushProperty, Ui.Line));

        // Таблица се показва поотделно, само ако нещо е дадено точно за нея, но не заедно с всички останали.
        var separate = draft.Used.Union(pinned).Where(found.Places.ContainsKey).ToLookup(place => place.Kind);
        foreach (var all in found.Kinds)
        {
            var number = found.Inside(all).Count();
            AddRow(all, $"{char.ToUpper(all.FullName[0])}{all.FullName[1..]} ({number:N0})", all.Kind == "TABLE" ? Ui.Icons.Database : Ui.Icons.Run, 0);
            var single = separate[all.Kind].Where(place => pinned.Contains(place) || draft.Columns.Any(column => column.Place == place) ||
                FbAccess.For(all).Any(privilege => draft.State(place, privilege) is var state && state is not (RightState.None or RightState.Inherited) && draft.State(all, privilege) != state)).OrderBy(place => place.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            foreach (var place in single.Take(200))
                AddRow(place, place.Name, all.Kind == "TABLE" ? Ui.Icons.Table : Ui.Icons.Run, 1);
            if (single.Length > 200)
                panel.Children.Add(new Border { Child = Ui.MutedText(Tr($"и още {single.Length - 200:N0} с отделни права. Всички са в раздела SQL.")), Padding = new Thickness(54, 6) });
        }

        var info = new StackPanel { Spacing = 6 };
        var box = new Border { Child = info, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 8) }.Use(Border.BorderBrushProperty, Ui.Line);
        var addTable = Ui.Button(Tr("Таблица…"), Ui.Icons.Plus, tip: Tr("Ред с права само за една таблица, изглед или процедура"));
        addTable.Click += (_, _) => PickTable(addTable);
        Button Preset(string label, string tip, string[] rights)
        {
            var button = Ui.Button(label, tip: tip);
            button.Click += (_, _) =>
            {
                draft.Set(selected, selected.Kind == "TABLE" || rights.Length == 0 ? rights : ["EXECUTE"]);
                ShowMatrix();
            };
            button.IsEnabled = writable && !draft.Full;
            return button;
        }
        var tools = Ui.Tools(addTable, Ui.MutedText(Tr("За избрания ред:")), Preset(Tr("Само четене"), Tr("SELECT. При процедура е EXECUTE."), FbAccess.Read),
            Preset(Tr("Четене и запис"), Tr("SELECT, INSERT, UPDATE и DELETE. При процедура е EXECUTE."), FbAccess.Write), Preset(Tr("Нищо"), Tr("Отнема дадените права. Ролите остават"), []));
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
                row.Columns.Text = draft.Columns.Any(item => item.Place == row.Place) ? Tr("колони") : "";
            }
            info.Children.Clear();
            foreach (var (index, text) in Explain(draft, selected).Index())
                info.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = index == 0 ? FontWeight.SemiBold : FontWeight.Normal });
            ShowState();
        };
        if (rows.All(row => row.Place != selected))
            selected = FbPlace.Tables;
        if (rows.Any(row => row.Place == selected))
            Select(selected);
        else
            info.Children.Add(Ui.MutedText(Tr("В базата още няма таблици.")));

        void AddRow(FbPlace place, string text, string symbol, int depth)
        {
            var available = FbAccess.For(place);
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
                if (!available.Contains(column))
                    continue;
                var cell = Cell(draft, place, column, writable, () => Select(place));
                cells.Add(cell);
                Place(grid, cell, index + 1);
            }
            var columns = Ui.MutedText("");
            Place(grid, columns, 7);
            var border = new Border { Child = grid, Padding = new Thickness(8, 0), BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent }.Use(Border.BorderBrushProperty, Ui.Line);
            border.PointerPressed += (_, _) => Select(place);
            rows.Add((place, border, [.. cells], columns));
            panel.Children.Add(border);
        }

        void Select(FbPlace place)
        {
            selected = place;
            highlight?.Dispose();
            var view = rows.First(row => row.Place == place).View;
            highlight = view.Bind(Border.BackgroundProperty, view.GetResourceObservable(Ui.Selection));
            refreshRights();
        }
    }

    /// <summary>Какво значи редът и откъде идват правата в него. Първият текст е заглавието.</summary>
    private static IEnumerable<string> Explain(FbDraft draft, FbPlace place)
    {
        yield return char.ToUpper(place.FullName[0]) + place.FullName[1..];
        yield return place.Name.Length > 0 ? Tr("Важи само за този обект.") : Tr("Firebird няма право за цялата база. Щракването тук дава или отнема правото на всички сегашни. За нова таблица то се дава отделно.");
        if (draft.Full)
            yield return Tr("SYSDBA има всички права.");
        foreach (var source in FbAccess.For(place).Where(name => place.Name.Length > 0 && draft.State(place, name) == RightState.Inherited).GroupBy(name => draft.Source(place, name)!))
            yield return Tr($"{string.Join(", ", source)} {(source.Count() == 1 ? Tr("идва") : Tr("идват"))} от {source.Key}.");
        if (draft.Roles.Count > 0)
            yield return Tr($"Правата на ролите му ({string.Join(", ", draft.Roles.Order())}) са при самите роли и важат, когато програмата посочи ролята при свързването.");
        foreach (var column in draft.Columns.Where(item => item.Place == place))
            yield return Tr($"Само за отделна колона: {column.Privilege} ({column.Column}). Показва се и се пази, но не се редактира оттук.");
    }

    private void PickTable(Control at)
    {
        if (access is not { } found || Draft is not { } draft)
            return;
        var names = found.Places.Keys.OrderBy(item => item.Kind != "TABLE").ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        static string Shown(FbPlace place) => place.Name + place.Kind switch { "PROCEDURE" => Tr(" (процедура)"), "FUNCTION" => Tr(" (функция)"), "PACKAGE" => Tr(" (пакет)"), _ => "" };
        var filter = new TextBox { PlaceholderText = Tr("Търси таблица") };
        var pick = new ListBox { Height = 260, Width = 280 };
        AutomationProperties.SetName(pick, Tr("Таблица"));
        void Fill() => pick.ItemsSource = names.Select(Shown).Where(name => name.Contains(filter.Text?.Trim() ?? "", StringComparison.CurrentCultureIgnoreCase)).ToArray();
        filter.TextChanged += (_, _) => Fill();
        Fill();
        var flyout = new Flyout { Content = new StackPanel { Spacing = 6, Children = { filter, pick } }, Placement = PlacementMode.BottomEdgeAlignedLeft };
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedItem is not string text || names.FirstOrDefault(item => Shown(item) == text) is not { } table || Draft != draft)
                return;
            flyout.Hide();
            pinned.Add(selected = table);
            ShowMatrix();
        };
        flyout.ShowAt(at);
        filter.Focus();
    }

    private Control LoginSection(FbDraft draft)
    {
        var account = draft.Account;
        if (account.IsEveryone || access is not { } found)
            return new TextBlock { Text = Tr("PUBLIC не е потребител и няма вход, парола или роли."), Margin = new Thickness(0, 14) };
        var form = new FieldGrid(130) { MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12) };
        CheckBox Check(string text, bool value, bool enabled, Action<bool> changed)
        {
            var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = value, IsEnabled = enabled };
            AutomationProperties.SetName(box, text);
            box.IsCheckedChanged += (_, _) => { changed(box.IsChecked == true); refreshRights(); ShowState(); };
            return box;
        }
        TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        form.Add(Tr("Име"), Text(account.Name), Tr("Firebird не може да преименува потребител или роля."));
        if (account is { IsRole: false, Known: true })
        {
            // Всеки може да смени своята парола. Чуждите сменя само администраторът.
            var login = browser.AllowWrites && (found.SeesAll || draft.Own);
            var password = new PasswordField(Tr("Нова парола")) { Text = draft.Password, IsEnabled = login };
            password.Changed += () => { draft.Password = password.Text; ShowState(); };
            form.Add(Tr("Нова парола"), password, Tr("Празно поле запазва сегашната. Тя не може да се прочете от сървъра.") + (found.Version < 3 ? Tr(" Firebird 2.5 гледа само първите 8 знака.") : ""));
            if (found.Version >= 3)
            {
                var other = login && found.SeesAll && !draft.Own && !account.IsOwner;
                form.Add(Tr("Вход"), Check(Tr("Може да влиза"), draft.Active, other, value => draft.Active = value));
                form.Add(Tr("За целия сървър"), Check(Tr("Управлява потребителите"), draft.Admin, other, value => draft.Admin = value));
            }
        }
        if (account is { IsOwner: false, IsRole: false } || account.IsRole && found.Version >= 4)
        {
            var member = new StackPanel();
            foreach (var role in found.Accounts.Where(role => role.IsRole && role.Name != account.Name))
                member.Children.Add(Check(role.Name, draft.Roles.Contains(role.Name), Editable(draft), value =>
                {
                    if (value)
                        draft.Roles.Add(role.Name);
                    else
                        draft.Roles.Remove(role.Name);
                }));
            if (member.Children.Count == 0)
                member.Children.Add(Text(Tr("В базата няма други роли.")));
            form.Add(Tr("Роли в базата"), new ScrollViewer { Content = member, MaxHeight = 280 }, Tr("Правата на ролята важат, когато програмата я посочи при свързването."));
        }
        if (account.IsRole)
            form.Add(Tr("Членове"), Text(found.Members.Where(item => item.Role == account.Name).Select(item => item.User[2..]).ToArray() is { Length: > 0 } members ? string.Join(", ", members) : Tr("няма")));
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
        duplicate.IsEnabled = browser.AllowWrites && access?.SeesAll == true && draft is { Account: { IsEveryone: false, IsOwner: false } };
        drop.IsEnabled = browser.AllowWrites && draft is { Own: false, Account: { IsOwner: false, IsEveryone: false } };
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
        if (IsBusy || !HasChanges || access is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        Say("");
        (FbDraft Draft, UserPlan Plan)[] changes;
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
        if (!await RunAsync(Tr("Сървърът изпълнява заявките…"), () => browser.ChangeUsersAsync(changes, ownPassword)))
            return;
        if (!await LoadAsync())
            return;
        selected = place;
        ShowMatrix();
        status.Text = Tr($"Записано: {(number == 1 ? Tr("1 заявка") : Tr($"{number} заявки"))}.");
    }

    private async Task CreateAsync(FbAccount? from)
    {
        if (access is null || TopLevel.GetTopLevel(this) is not Window owner || !await LeaveChangesAsync(owner))
            return;
        NewFbAccount? added = null;
        string? reason = null;
        while (true)
        {
            added = await new NewFbAccountDialog(browser, access!, from, added, reason).ShowDialog<NewFbAccount?>(owner);
            if (added is null)
                return;
            reason = null;
            var draft = new FbDraft(access!, new(added.Name, added.Role ? FbAccountKind.Role : FbAccountKind.User), isNew: true) { Password = added.Password };
            if (from is not null)
                draft.CopyFrom(from);
            else if (added.Rights.Length > 0)
                foreach (var kind in access!.Kinds)
                    draft.Set(kind, kind.Kind == "TABLE" ? added.Rights : ["EXECUTE"]);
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
                plan = plan with { Warnings = [.. plan.Warnings, Tr($"Копират се ролите и правата в базата {access!.Database}. Правата на {from.Name} в другите бази не се копират.")] };
            if (!await UserReviewWindow.AskAsync(owner, browser, [plan], Tr("Нов потребител"), Tr("Създай")))
                continue;
            if (await RunAsync(Tr("Сървърът създава потребителя…"), () => browser.ChangeUsersAsync([(draft, plan)])))
            {
                current = draft.Account.Key;
                if (await LoadAsync())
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
        if (Draft is not { } draft || TopLevel.GetTopLevel(this) is not Window owner || !await LeaveChangesAsync(owner))
            return;
        draft = Draft ?? draft;
        var plan = draft.Drop();
        if (!await UserReviewWindow.AskAsync(owner, browser, [plan], Tr($"Изтриване на {draft.Account.Label}"), Tr("Изтрий завинаги")))
            return;
        if (!await RunAsync(Tr("Сървърът изтрива…"), () => browser.DropUserAsync(draft, plan)))
            return;
        if (await LoadAsync())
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

/// <param name="Rights">Правата върху всички сегашни таблици. Празно е без права засега.</param>
internal sealed record NewFbAccount(string Name, bool Role, string Password, string[] Rights);

/// <summary>Нов потребител, роля или копие на наличен. Връща null при отказ.</summary>
internal sealed class NewFbAccountDialog : Window
{
    /// <param name="before">Вече въведеното, когато прозорецът се отваря отново.</param>
    public NewFbAccountDialog(FirebirdBrowser browser, FbAccess access, FbAccount? from, NewFbAccount? before, string? problem)
    {
        Title = (from is null ? Tr("Нов потребител") : Tr($"Копие на {from.Name}")) + $" · {browser.Name}";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var name = new TextBox { Text = before?.Name ?? "", MaxLength = 63 };
        AutomationProperties.SetName(name, Tr("Име"));
        var password = new PasswordField(Tr("Парола")) { Text = before?.Password ?? "" };
        RadioButton Choice(string label, string group, bool chosen) => new() { Content = new TextBlock { Text = label }, GroupName = group, FontSize = Ui.TextSize, IsChecked = chosen };
        var isRole = before?.Role ?? from?.IsRole ?? false;
        var (user, role) = (Choice(Tr("Потребител"), "type", !isRole), Choice(Tr($"Роля в {access.Database}"), "type", isRole));
        RadioButton[] presets = [Choice(Tr("Без права засега"), "rights", before is null or { Rights.Length: 0 }), Choice(Tr("Само четене"), "rights", before?.Rights.Length == 1), Choice(Tr("Четене и запис"), "rights", before?.Rights.Length > 1)];
        void Fit() => password.IsEnabled = role.IsChecked != true;
        role.IsCheckedChanged += (_, _) => Fit();

        var form = new FieldGrid(120);
        form.Add(Tr("Име"), name, Tr("Латински букви, цифри и _. Записва се с главни букви."));
        if (from is null)
            form.Add(Tr("Вид"), Ui.Row(user, role), Tr("Ролята е група с общи права само в тази база. С нея не се влиза."));
        if (from is not { IsRole: true })
            form.Add(Tr("Парола"), password, access.Version < 3 ? Tr("Firebird 2.5 гледа само първите 8 знака.") : null);
        if (from is null)
            form.Add(Tr("Права"), Ui.Row(presets), Tr("За всички сегашни таблици и процедури в базата. Останалото се нагласява после."));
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
            var wanted = (name.Text?.Trim() ?? "").ToUpperInvariant();
            var group = from is { IsRole: true } || role.IsChecked == true;
            message.Text = FbDraft.NameProblem(wanted, access.Version) ??
                // Потребител и роля с едно име се объркват при даването на права.
                (access.Accounts.Any(other => other.Known && other.Name == wanted) ? Tr($"Вече има {wanted}.")
                : access.Accounts.Any(other => other.Name == wanted) ? Tr($"{wanted} има останали права в тази база и новият потребител би ги получил. Първо ги изтрий от списъка.")
                : !group && password.Text.Length == 0 ? Tr("Въведи парола или натисни „Измисли“.") : "");
            if (message.Text.Length == 0)
                Close(new NewFbAccount(wanted, group, group ? "" : password.Text, from is not null || presets[0].IsChecked == true ? [] : presets[1].IsChecked == true ? FbAccess.Read : FbAccess.Write));
        };
        var buttons = Ui.Row(cancel, next);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { form, message, buttons } };
        Opened += (_, _) => name.Focus();
    }
}
