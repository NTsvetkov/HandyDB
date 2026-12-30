using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Data.Common;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Controls.Shapes;
using Avalonia.VisualTree;

namespace HandyDb;

internal sealed record SqlSchema(SqlBrowser Browser, string Name);

internal sealed record NavigationNode(string Label, DemoTable? Table = null, NavigationNode[]? Children = null, SqlTable? LiveTable = null, ConnectionProfile? Profile = null,
    SqlBrowser? Browser = null, SqlSchema? SqlSchema = null, SqlBrowser? Database = null, SqlBrowser? Users = null,
    SqlRoutine? Routine = null, RoutineGroup? Group = null) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Visible { get; private set; } = true;

    /// <summary>При база и схема null значи, че таблиците още не са заредени.</summary>
    public NavigationNode[]? Children { get; set; } = Children;

    /// <summary>Базите на връзката, без реда за потребителите.</summary>
    public IEnumerable<NavigationNode> Databases => (Children ?? []).Where(child => child.Users is null);

    public bool CanExpand => Children is { Length: > 0 } || Children is null && (SqlSchema is not null || Database is not null);

    /// <summary>Нивото в дървото: връзка, база, таблица. В PostgreSQL между базата и таблицата има и схема.</summary>
    public int Depth { get; private set; }

    // След свързване се виждат само базите.
    private bool expanded = SqlSchema is null && Database is null && Group is null;
    // Търсенето отваря съвпаденията временно, без да променя отвореното от потребителя.
    private bool searching;

    public bool Expanded
    {
        get => expanded || searching;
        set
        {
            expanded = value;
            searching = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Expanded)));
        }
    }

    /// <summary>Сменя съдържанието, а отворените групи остават отворени.</summary>
    public void Refill(NavigationNode[] children)
    {
        foreach (var group in children.Where(child => child.Group is not null))
            group.expanded = Children?.FirstOrDefault(child => child.Group?.Kind == group.Group!.Kind)?.expanded == true;
        // Досегашните размери стоят, докато се прочетат новите.
        var sizes = Tables.Where(table => table.Size.Length > 0).ToLookup(table => table.Label, table => table.Size);
        Children = children;
        foreach (var table in Tables)
            table.Size = sizes[table.Label].FirstOrDefault() ?? "";
    }

    /// <summary>Видимите редове под този възел, заедно с него, в реда на показване.</summary>
    public void AddRows(List<NavigationNode> rows, int depth = 0)
    {
        if (!Visible)
            return;
        Depth = depth;
        rows.Add(this);
        if (Expanded)
            foreach (var child in Children ?? [])
                child.AddRows(rows, depth + 1);
    }

    private string size = "";

    /// <summary>Размерът на таблицата заедно с индексите ѝ. Празен е, докато не се прочете и когато сървърът не го дава.</summary>
    public string Size
    {
        get => size;
        set
        {
            if (size == value)
                return;
            size = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Size)));
        }
    }

    /// <summary>Таблиците, чиито размери вече са поискани.</summary>
    public NavigationNode[]? Measured { get; set; }

    /// <summary>Отворен е от човека, а не само от търсенето.</summary>
    public bool Opened => expanded;

    /// <summary>Таблиците и материализираните изгледи вътре.</summary>
    public IEnumerable<NavigationNode> Tables => (Children ?? []).SelectMany(child => child.Group is null ? [child] : child.Children ?? []).Where(child => child.LiveTable is not null);

    private bool current;

    /// <summary>Редът отговаря на активния таб.</summary>
    public bool Current
    {
        get => current;
        set
        {
            if (current == value)
                return;
            current = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
        }
    }

    private bool connecting;

    /// <summary>Програмата още се свързва и може да се откаже.</summary>
    public bool Connecting
    {
        get => connecting;
        set
        {
            connecting = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Connecting)));
        }
    }

    /// <summary>Оставя видими съвпаденията, пътя до тях и всичко под съвпаднала връзка или база.</summary>
    public bool Filter(string search, bool parentMatches = false)
    {
        searching = search.Length > 0;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Expanded)));
        var matches = parentMatches || Label.Contains(search, StringComparison.CurrentCultureIgnoreCase);
        var any = matches;
        foreach (var child in Children ?? [])
            any |= child.Filter(search, matches);
        return Visible = any;
    }

    // Два възела с еднакви имена са различни места в дървото.
    public bool Equals(NavigationNode? other) => ReferenceEquals(this, other);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    public override string ToString() => Label;
}

internal sealed partial class MainWindow : Window, IRowFormHost
{
    private readonly TabControl tabs;
    private sealed record TabTitle(string Name, string Database, TextBlock Text, Func<Task> Close);
    private readonly Dictionary<DemoTable, TabItem> openTabs = [];

    private readonly Dictionary<SqlTable, TabItem> liveTabs = [];

    private int nextQueryNumber = 1;
    private readonly ObservableCollection<NavigationNode> roots;
    // Плосък списък с отстъп вместо TreeView: създават се само редовете на екрана.
    // TreeView прави контрола за всяка таблица и замръзва при сървър с хиляди таблици.
    private readonly AvaloniaList<NavigationNode> rows = [];
    private readonly ListBox tree;
    private readonly HashSet<NavigationNode> loading = [];
    private readonly HashSet<SqlTable> altering = [];
    private Action? showActions, refreshInfo, showSide;
    private Action<bool>? showForm;
    private const double NarrowSide = 200;
    /// <summary>Таблицата в активния таб и тази, чиято форма е в колоната вдясно.</summary>
    private TableEditor? shownEditor, placedForm;
    private readonly List<TransferWindow> transfers = [];
    private NavigationNode? currentNode;
    private bool refreshing;
    private readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };

    /// <param name="demo">Добавя примерните таблици в паметта. Включва се с --demo.</param>
    public MainWindow(bool demo = false)
    {
        Title = "Handy DB";
        Width = 1240;
        Height = 760;
        MinWidth = 740;
        MinHeight = 450;

        var tables = demo ? DemoTable.Create() : [];
        roots = new ObservableCollection<NavigationNode>(
            tables.GroupBy(table => table.Connection).Select(connection =>
                new NavigationNode(connection.Key, Children: connection.GroupBy(table => table.Database)
                    .Select(database => new NavigationNode(database.Key, Children: database
                        .Select(table => new NavigationNode(table.Name, table)).ToArray())).ToArray())));
        ConnectionProfile[] profiles = [];
        var canSaveProfiles = true;
        try
        {
            profiles = ProfileStore.Read();
            foreach (var profile in profiles)
                roots.Add(Disconnected(profile));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            canSaveProfiles = false;
            notice.Text = Tr("Профилите не се заредиха: ") + error.Message;
        }

        var dialogOpen = false;
        Dictionary<Guid, CancellationTokenSource> connecting = [];
        tree = new ListBox
        {
            ItemsSource = rows, Background = Brushes.Transparent,
            // Иначе сгъването на друг възел превърта до избрания ред.
            AutoScrollToSelectedItem = false
        };
        // Дългите имена се съкращават, вместо дървото да се измества настрани.
        ScrollViewer.SetHorizontalScrollBarVisibility(tree, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        tree.ItemTemplate = new FuncDataTemplate<NavigationNode>((node, _) => node is null ? null : BuildRow(node), false);
        // Чака малко, за да не се отваря структура преди двойния клик.
        var peek = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        NavigationNode? peeked = null;
        peek.Tick += (_, _) =>
        {
            peek.Stop();
            if (!dialogOpen && peeked is { LiveTable: { } table } && tree.SelectedItem == (object)peeked && rows.Contains(peeked))
                PeekStructure(table);
        };
        tree.Tapped += (_, e) =>
        {
            peek.Stop();
            if (!AppSettings.Current.ClickStructure || e.KeyModifiers != KeyModifiers.None ||
                (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not NavigationNode { LiveTable: not null, Routine: null } node)
                return;
            peeked = node;
            peek.Start();
        };
        tree.AddHandler(KeyDownEvent, (_, _) => peek.Stop(), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        tree.DoubleTapped += (_, _) =>
        {
            peek.Stop();
            if (!OpenSelected() && tree.SelectedItem is NavigationNode node)
                Toggle(node);
        };
        tree.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None)
                return;
            if (e.Key == Key.Enter && tree.SelectedItem is NavigationNode entered)
            {
                e.Handled = true;
                if (!OpenSelected())
                    Toggle(entered);
            }
            else if (e.Key is Key.Left or Key.Right && tree.SelectedItem is NavigationNode at)
            {
                e.Handled = true;
                var open = e.Key == Key.Right;
                if (at.CanExpand && at.Expanded != open)
                    _ = Expand(at, open);
                else if (open ? at.Children?.FirstOrDefault(child => child.Visible) is { } next
                         : (next = PathTo(node => node == at).SkipLast(1).LastOrDefault()) is not null)
                    Reveal(PathTo(node => node == next))?.Focus();
            }
            else if (e.Key == Key.Delete && tree.SelectedItem is NavigationNode target && (target.LiveTable?.Browser ?? target.SqlSchema?.Browser ?? target.Database?.Connection) is { } owner)
            {
                e.Handled = true;
                Drop(owner, target.LiveTable?.Schema ?? target.SqlSchema?.Name ?? target.Label, target.LiveTable is { } live ? [live.Name] : null);
            }
            else if (e.Key == Key.Delete && tree.SelectedItem is NavigationNode { Routine: { } removed })
            {
                e.Handled = true;
                _ = DropRoutineAsync(removed);
            }
            else if (e.Key == Key.Escape && tree.SelectedItem is NavigationNode
                { Browser: { } browser, Profile: { } profile } node)
            {
                e.Handled = true;
                _ = DisconnectAsync(node, browser, profile);
            }
            else if (e.Key == Key.Escape && tree.SelectedItem is NavigationNode { Connecting: true, Profile: { } pending })
            {
                e.Handled = true;
                StopConnecting(pending);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        void StopConnecting(ConnectionProfile profile)
        {
            if (connecting.TryGetValue(profile.Id, out var stop))
                stop.Cancel();
        }

        async Task DisconnectAsync(NavigationNode node, SqlBrowser browser, ConnectionProfile profile)
        {
            if (dialogOpen)
                return;
            dialogOpen = true;
            try
            {
                if (!await CanCloseConnectionAsync(browser) || !roots.Contains(node))
                    return;
                CloseConnection(browser);
                var closed = Disconnected(profile);
                roots[roots.IndexOf(node)] = closed;
                if (tabs!.SelectedItem is null && tabs.Items.Count > 0)
                    tabs.SelectedIndex = 0;
                // Избраният таб мести избора в дървото, затова връзката се избира накрая.
                tree.SelectedItem = closed;
                notice.Text = Tr($"Връзката „{profile.Name}“ е прекъсната.");
            }
            finally
            {
                dialogOpen = false;
            }
        }

        Control BuildRow(NavigationNode node)
        {
            var arrow = new Border { Width = 20, Background = Brushes.Transparent };
            if (node.CanExpand)
            {
                Control closed = Ui.Icon(Ui.Icons.Next, 12), open = Ui.Icon(Ui.Icons.Down, 12);
                closed.Bind(IsVisibleProperty, new Avalonia.Data.Binding("!" + nameof(NavigationNode.Expanded)) { Source = node });
                open.Bind(IsVisibleProperty, new Avalonia.Data.Binding(nameof(NavigationNode.Expanded)) { Source = node });
                arrow.Child = new Panel { Children = { closed, open } };
                arrow.PointerPressed += (_, e) =>
                {
                    e.Handled = true;
                    _ = Expand(node, !node.Expanded);
                };
                arrow.DoubleTapped += (_, e) => e.Handled = true;
            }
            DockPanel.SetDock(arrow, Dock.Left);
            return new DockPanel { Margin = new Thickness(node.Depth * 16, 0, 0, 0), Children = { arrow, BuildNode(node) } };
        }

        Control BuildNode(NavigationNode node)
        {
            var label = new TextBlock
            {
                Text = node.Label, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (ObjectMenu(node) is { Count: > 0 } items)
            {
                label.ContextMenu = new ContextMenu();
                foreach (var item in items)
                    label.ContextMenu.Items.Add(item);
            }
            if (node.Profile is not { } profile)
            {
                var isTable = node.Table is not null || node.LiveTable is not null;
                var isConnection = node.Database is null && node.SqlSchema is null && node.Group is null && node.Children?.Any(child => child.Children is not null) == true;
                var symbol = Ui.Icon((node.Routine?.Kind ?? node.Group?.Kind) is { } kind ? SqlRoutine.Icon(kind) : isTable ? Ui.Icons.Table : isConnection ? Ui.Icons.Plug
                    : node.Users is not null ? Ui.Icons.User
                    : node.SqlSchema?.Browser is PostgresBrowser or SqlServerBrowser ? Ui.Icons.Schema : Ui.Icons.Database)
                    .Use(TextBlock.ForegroundProperty, Ui.Muted);
                symbol.Margin = new Thickness(0, 0, 6, 0);
                // Черта и удебелено име показват реда на активния таб, независимо кой ред е избран.
                var marker = new Border
                {
                    Width = 3, Height = 14, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 0, 5, 0)
                }.Use(Border.BackgroundProperty, Ui.Accent);
                marker.Bind(IsVisibleProperty, new Avalonia.Data.Binding(nameof(NavigationNode.Current)) { Source = node });
                label.Bind(TextBlock.FontWeightProperty, new Avalonia.Data.Binding(nameof(NavigationNode.Current))
                {
                    Source = node,
                    Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, FontWeight>(value => value ? FontWeight.Bold : FontWeight.Normal)
                });
                var size = Ui.MutedText("");
                size.FontSize = Ui.SmallSize;
                size.Margin = new Thickness(8, 0, 4, 0);
                size.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(NavigationNode.Size)) { Source = node });
                DockPanel.SetDock(size, Dock.Right);
                var line = new DockPanel { Background = Brushes.Transparent, Children = { marker, symbol, size, label }, ContextMenu = label.ContextMenu };
                label.ContextMenu = null;
                ToolTip.SetTip(line, node.Label);
                if (node.LiveTable is { } dragged)
                    DraggedTables.StartFrom(line, _ => new DraggedTables(dragged.Browser, dragged.Schema, [dragged.Name]));
                else if (node.SqlSchema is { } draggedSchema)
                    DraggedTables.StartFrom(line, _ => new DraggedTables(draggedSchema.Browser, draggedSchema.Name, null));
                else if (node.Database is { } draggedBase)
                    DraggedTables.StartFrom(line, _ => new DraggedTables(draggedBase.Connection, node.Label, null));
                return line;
            }

            var active = node.Browser is not null;
            if (!active)
                label.Use(TextBlock.ForegroundProperty, Ui.Muted);
            var icon = Ui.Icon(Ui.Icons.Plug).Use(TextBlock.ForegroundProperty, active ? Ui.Ok : Ui.Muted);
            icon.Margin = new Thickness(0, 0, 6, 0);
            var row = new DockPanel { Background = Brushes.Transparent };
            Button RowButton(string symbol, string tip, bool strong = false)
            {
                var button = Ui.IconButton(symbol, tip, strong ? 14 : 12);
                button.MinHeight = 20;
                button.Padding = new Thickness(5, 0);
                button.Margin = new Thickness(4, 0, 2, 0);
                button.Focusable = false;
                if (!strong)
                    button.Use(ForegroundProperty, Ui.Muted);
                // Двоен клик върху бутона не трябва да отваря връзката.
                button.DoubleTapped += (_, e) => e.Handled = true;
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
                return button;
            }
            if (profiles.Any(item => item.Id == profile.Id))
            {
                var change = RowButton(Ui.Icons.Edit, Tr("Редактирай връзката"));
                change.Click += async (_, _) => await ConnectAsync(profile, node, editing: true);
            }
            if (node.Browser is { } opened)
                RowButton(Ui.Icons.Unplug, Tr("Прекъсни връзката · Esc"), strong: true).Click += async (_, _) => await DisconnectAsync(node, opened, profile);
            else
            {
                var stop = RowButton(Ui.Icons.Stop, Tr("Откажи свързването · Esc"), strong: true);
                stop.Click += (_, _) => StopConnecting(profile);
                var progress = Ui.MutedText(Tr("свързване…"));
                progress.Margin = new Thickness(6, 0, 0, 0);
                DockPanel.SetDock(progress, Dock.Right);
                row.Children.Add(progress);
                foreach (var control in new Control[] { stop, progress })
                    control.Bind(IsVisibleProperty, new Avalonia.Data.Binding(nameof(NavigationNode.Connecting)) { Source = node });
            }
            row.Children.Add(icon);
            row.Children.Add(label);
            ToolTip.SetTip(row, profile.Name + (profile.Kind is DatabaseKind.Sqlite or DatabaseKind.Access or DatabaseKind.Firebird ? "\n" + profile.Database : "") + (active ? Tr("\nАктивна връзка") : Tr("\nДвоен клик или Enter за свързване")));
            if (profiles.Any(item => item.Id == profile.Id))
            {
                var edit = new MenuItem { Header = Tr("Редактирай връзката") };
                edit.Click += async (_, _) => await ConnectAsync(profile, node, editing: true);
                var remove = new MenuItem { Header = Tr("Изтрий профила…") };
                remove.Click += async (_, _) => await DeleteAsync(node, profile);
                row.ContextMenu = new ContextMenu { Items = { edit, remove } };
            }
            if (node.Browser is { SingleDatabase: false } open)
            {
                row.ContextMenu ??= new ContextMenu();
                var database = new MenuItem { Header = Tr("Нова база…") };
                Ui.RequireWrites(database, open);
                database.Click += async (_, _) => await CreateDatabaseAsync(open);
                row.ContextMenu.Items.Insert(0, database);
                row.ContextMenu.Items.Insert(1, RestoreItem(open, ""));
            }
            if (node.Browser is MySqlBrowser connected)
            {
                var users = new MenuItem { Header = Tr("Потребители и права") };
                users.Click += (_, _) => OpenUsers(connected);
                row.ContextMenu!.Items.Insert(2, users);
            }
            if (node.Browser is { } current)
            {
                var disconnect = new MenuItem { Header = Tr("Прекъсни връзката"), InputGesture = new KeyGesture(Key.Escape) };
                disconnect.Click += async (_, _) => await DisconnectAsync(node, current, profile);
                row.ContextMenu ??= new ContextMenu();
                row.ContextMenu.Items.Insert(0, disconnect);
                if (row.ContextMenu.Items.Count > 1)
                    row.ContextMenu.Items.Insert(1, new Separator());
            }
            return row;
        }

        async Task DeleteAsync(NavigationNode node, ConnectionProfile profile)
        {
            if (dialogOpen || !canSaveProfiles)
                return;

            dialogOpen = true;
            try
            {
                if (node.Browser is { } active && !await CanCloseConnectionAsync(active))
                    return;
                if (!await ConfirmDeleteAsync(profile))
                    return;

                if (!SaveProfiles(profiles.Where(item => item.Id != profile.Id).ToArray()))
                    return;

                if (node.Browser is { } browser)
                    CloseConnection(browser);
                roots.Remove(node);
                if (tabs!.SelectedItem is null && tabs.Items.Count > 0)
                    tabs.SelectedIndex = 0;
                notice.Text = Tr("Профилът е изтрит.");
                _ = UpdatePasswordAsync(profile, null, forget: true);
            }
            finally
            {
                dialogOpen = false;
            }
        }

        bool SaveProfiles(ConnectionProfile[] updated)
        {
            try
            {
                ProfileStore.Save(updated);
                profiles = updated;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                notice.Text = Tr("Промените в профилите не бяха записани: ") + error.Message;
                return false;
            }
        }

        async Task UpdatePasswordAsync(ConnectionProfile profile, string? password, bool forget)
        {
            try
            {
                if (password is not null)
                    await PasswordStore.WriteAsync(profile.Id, password);
                else if (forget)
                    await PasswordStore.DeleteAsync(profile.Id);
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                notice.Text = PasswordStore.Name + (password is null
                    ? Tr(" не премахна запомнената парола: ")
                    : Tr(" не запази паролата: ")) + error.Message;
            }
        }

        bool OpenSelected()
        {
            if (tree.SelectedItem is not NavigationNode node)
                return false;
            if (node.Table is { } sample)
                Open(sample, focus: true);
            else if (node.LiveTable is { } live)
                OpenLive(live);
            else if (node.Routine is { } routine)
                OpenRoutine(routine);
            else if (node.Users is { } server)
                OpenUsers(server);
            else if (node.Profile is { } profile && node.Browser is null)
                _ = ConnectDirectlyAsync(profile, node);
            else
                return false;
            return true;
        }

        // Свързва със запомнената парола. Прозорецът се показва само когато трябва да се въведе парола.
        async Task ConnectDirectlyAsync(ConnectionProfile profile, NavigationNode node)
        {
            if (dialogOpen || connecting.ContainsKey(profile.Id))
                return;
            using var stop = new CancellationTokenSource();
            connecting.Add(profile.Id, stop);
            node.Connecting = true;
            var passwordHint = Tr("Въведи паролата. Ако я запомниш, следващия път връзката се отваря направо.");
            SqlBrowser? browser = null;
            string? problem = null;
            var askPassword = false;
            try
            {
                string? password = null;
                try
                {
                    if (profile.HasPassword)
                        password = await PasswordStore.ReadAsync(profile.Id);
                }
                catch (InvalidOperationException error) when (!OperatingSystem.IsWindows())
                {
                    // Ключодържателят може да е заключен. Тогава паролата се въвежда при свързване.
                    passwordHint = Tr("Запомнената парола не се зареди: ") + error.Message;
                }
                // Локалните сървъри често са без парола, например XAMPP.
                if (password is null && profile.HasPassword && profile.Kind != DatabaseKind.Access && profile.Host is not ("localhost" or "127.0.0.1" or "::1"))
                {
                    askPassword = true;
                    problem = passwordHint;
                    return;
                }

                notice.Text = Tr($"Свързване с „{profile.Name}“…");
                browser = SqlBrowser.Create(profile, password ?? "");
                try
                {
                    var discovery = browser.DiscoverAsync();
                    NavigationNode found;
                    try
                    {
                        // Не всеки драйвер спира веднага, затова отказът не го чака.
                        found = await discovery.WaitAsync(stop.Token);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        _ = AbandonAsync(browser, discovery);
                        browser = null;
                        notice.Text = Tr($"Свързването с „{profile.Name}“ е отказано.");
                        return;
                    }
                    // Междувременно връзката може да е редактирана или изтрита.
                    if (roots.Contains(node))
                    {
                        notice.Text = "";
                        Activate(profile, browser, found.Children ?? [], node);
                        browser = null;
                    }
                }
                catch (DbException error) when (browser?.NeedsPassword(error) == true)
                {
                    notice.Text = "";
                    askPassword = roots.Contains(node);
                    problem = password is null ? passwordHint : Tr("Запомнената парола не беше приета: ") + error.Message;
                }
            }
            catch (Exception error) when (error is DbException or ArgumentException or InvalidOperationException or Win32Exception)
            {
                notice.Text = Tr($"Връзката „{profile.Name}“ не беше отворена: {ServerCertificate.Reason(error, profile.Host)}");
            }
            finally
            {
                browser?.Disconnect();
                connecting.Remove(profile.Id);
                node.Connecting = false;
                if (askPassword)
                    await ConnectAsync(profile, node, problem: problem);
            }
        }

        void Activate(ConnectionProfile profile, SqlBrowser? browser, NavigationNode[] databases, NavigationNode? previous)
        {
            var node = browser is null
                ? Disconnected(profile)
                : new NavigationNode(profile.Name, Children: WithUsers(browser, databases), Profile: profile, Browser: browser);
            if (previous is null)
                roots.Add(node);
            else
                roots[roots.IndexOf(previous)] = node;
            tree.SelectedItem = node;
            tree.UpdateLayout();
            tree.ScrollIntoView(node);
            (tree.ContainerFromItem(node) ?? tree).Focus();
            if (browser is not null)
                OpenConnection(browser);
            if (browser is not null && databases.Length == 0 && string.IsNullOrEmpty(notice.Text))
                notice.Text = Tr("Връзката е активна. Няма достъпни бази.");
        }

        async Task ConnectAsync(ConnectionProfile? existing = null, NavigationNode? previous = null, bool editing = false,
            string? problem = null)
        {
            if (dialogOpen)
                return;
            dialogOpen = true;
            try
            {
                if (editing && previous?.Browser is { } active && !await CanCloseConnectionAsync(active))
                    return;
                var saved = existing is not null && profiles.Any(profile => profile.Id == existing.Id);
                var takenNames = profiles.Concat(roots.Select(root => root.Profile).OfType<ConnectionProfile>())
                    .Where(profile => profile.Id != existing?.Id).Select(profile => profile.Name).ToArray();
                string? storedPassword = null;
                try
                {
                    if (saved && existing is { HasPassword: true })
                        storedPassword = await PasswordStore.ReadAsync(existing.Id);
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                {
                    if (OperatingSystem.IsWindows())
                        problem ??= Tr("Запомнената парола не се зареди. Въведи я отново.");
                }
                if (await new ConnectDialog(existing, saved, editing, problem, takenNames, storedPassword).ShowDialog<ConnectionResult?>(this) is not { } result)
                    return;

                if (canSaveProfiles)
                    notice.Text = "";
                if (editing)
                {
                    if (existing is not null &&
                        (!string.Equals(existing.Host, result.Profile.Host, StringComparison.OrdinalIgnoreCase) ||
                         existing.Port != result.Profile.Port || existing.User != result.Profile.User ||
                         existing.Kind == DatabaseKind.Access && existing.Database != result.Profile.Database))
                    {
                        try
                        {
                            await PasswordStore.DeleteAsync(existing.Id);
                        }
                        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                        {
                            notice.Text = PasswordStore.Name + Tr(" не премахна паролата за стария адрес: ") + error.Message;
                            return;
                        }
                    }

                    var updated = profiles.Select(item => item.Id == result.Profile.Id ? result.Profile : item).ToArray();
                    if (!SaveProfiles(updated))
                        return;

                    if (previous?.Browser is { } activeBrowser)
                        CloseConnection(activeBrowser);
                    if (tabs!.SelectedItem is null && tabs.Items.Count > 0)
                        tabs.SelectedIndex = 0;
                }
                else if (!saved && result.RememberProfile && canSaveProfiles)
                {
                    saved = SaveProfiles([.. profiles, result.Profile]);
                }

                if (saved)
                    await UpdatePasswordAsync(result.Profile, result.PasswordToSave, result.ForgetPassword);

                Activate(result.Profile, result.Browser, result.Databases, previous);
            }
            finally
            {
                dialogOpen = false;
            }
        }

        AllowDrop(tree);
        tree.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(PaddingProperty, new Thickness(4, 0)),
                new Setter(MinHeightProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Ui.RowHeight))
            }
        });

        var light = new CheckBox { Content = Tr("Светла тема"), IsChecked = AppSettings.Current.LightTheme };
        var compact = new CheckBox { Content = Tr("Сбит изглед (редове по 20 вместо 24)"), IsChecked = AppSettings.Current.CompactRows };
        light.IsCheckedChanged += (_, _) => ChangeSettings(AppSettings.Current with { LightTheme = light.IsChecked == true });
        compact.IsCheckedChanged += (_, _) => ChangeSettings(AppSettings.Current with { CompactRows = compact.IsChecked == true });
        var mono = new CheckBox { Content = Tr("Равноширок шрифт за данните"), IsChecked = AppSettings.Current.MonoData };
        ToolTip.SetTip(mono, Tr("Знаците в таблиците са с еднаква ширина и стойностите се сравняват по-лесно."));
        mono.IsCheckedChanged += (_, _) => ChangeSettings(AppSettings.Current with { MonoData = mono.IsChecked == true });
        var previewSql = new CheckBox { Content = Tr("Показвай SQL заявката преди запис"), IsChecked = AppSettings.Current.PreviewSql };
        previewSql.IsCheckedChanged += (_, _) => ChangeSettings(AppSettings.Current with { PreviewSql = previewSql.IsChecked == true });
        var collect = new CheckBox { Content = Tr("Събирай промените в таблиците до общ запис"), IsChecked = AppSettings.Current.CollectChanges };
        ToolTip.SetTip(collect, Tr("Важи за новите табове. Във всеки таб се сменя и с бутона „Събирай промените“."));
        collect.IsCheckedChanged += (_, _) => ChangeSettings(AppSettings.Current with { CollectChanges = collect.IsChecked == true });
        var history = new CheckBox { Content = Tr("Пази история на SQL заявките"), IsChecked = AppSettings.Current.KeepHistory };
        ToolTip.SetTip(history, Tr("Старият код на променена или изтрита процедура се пази и без отметката, за да може да се върне."));
        history.IsCheckedChanged += (_, _) => ChangeSettings(AppSettings.Current with { KeepHistory = history.IsChecked == true });
        Release[] newer = [];
        var update = Ui.Button("");
        update.Classes.Add("link");
        update.IsVisible = false;
        update.Margin = new Thickness(9, 4);
        update.Use(ForegroundProperty, Ui.Accent);
        ToolTip.SetTip(update, Tr("Какво е новото"));
        update.Click += async (_, _) => await new UpdateWindow(newer).ShowDialog(this);
        void ShowNewer(Release[] found)
        {
            newer = found;
            update.IsVisible = found.Length > 0;
            if (found.Length == 0)
                return;
            var text = Tr($"Има нова версия {found[0].Version}");
            update.Content = Ui.Text(text);
            Avalonia.Automation.AutomationProperties.SetName(update, text);
        }
        var updates = new CheckBox { Content = Tr("Проверявай за нова версия"), IsChecked = AppSettings.Current.CheckUpdates };
        ToolTip.SetTip(updates, Tr("При пускане, най-много веднъж на ден, пита GitHub коя е последната версия. Не изпраща данни за теб или за връзките ти и не сваля нищо."));
        updates.IsCheckedChanged += (_, _) =>
        {
            ChangeSettings(AppSettings.Current with { CheckUpdates = updates.IsChecked == true });
            if (updates.IsChecked != true)
                ShowNewer([]);
        };
        Opened += async (_, _) =>
        {
            if (AppSettings.Current.CheckUpdates && await UpdateCheck.AtStartAsync() is { Length: > 0 } found && AppSettings.Current.CheckUpdates)
                ShowNewer(found);
        };
        var decimalSign = new ComboBox
        {
            ItemsSource = new[]
            {
                (OperatingSystem.IsWindows() ? Tr("Според Windows") : Tr("Според системата")) + $" ({NumberText.For(DecimalSign.System)})",
                Tr("Точка (.)"), Tr("Запетая (,)")
            },
            SelectedIndex = (int)AppSettings.Current.DecimalSign
        };
        decimalSign.SelectionChanged += (_, _) =>
        {
            if (decimalSign.SelectedIndex >= 0)
                ChangeSettings(AppSettings.Current with { DecimalSign = (DecimalSign)decimalSign.SelectedIndex });
        };
        var fontSize = new ComboBox
        {
            ItemsSource = Zoom.Choices.Select(percent => percent == Zoom.Normal ? Tr("Нормален") : $"{percent}%").ToArray(),
            SelectedIndex = Zoom.Index
        };
        Avalonia.Automation.AutomationProperties.SetName(fontSize, Tr("Размер на шрифта"));
        fontSize.SelectionChanged += (_, _) =>
        {
            if (fontSize.SelectedIndex >= 0)
                ChangeSettings(AppSettings.Current with { FontPercent = Zoom.Choices[fontSize.SelectedIndex] });
        };
        void ChangeSettings(AppSettings changed)
        {
            if (AppSettings.Change(changed) is { } error)
                notice.Text = error;
        }
        var languages = Lang.All();
        var language = new ComboBox { ItemsSource = languages.Select(item => item.Name).ToArray(), SelectedIndex = IndexOfLanguage() };
        Avalonia.Automation.AutomationProperties.SetName(language, Tr("Език"));
        var restart = Ui.MutedText(Tr("Новият език важи след следващото пускане на програмата."));
        restart.TextWrapping = TextWrapping.Wrap;
        restart.MaxWidth = 300;
        restart.IsVisible = false;
        var started = AppSettings.Current.Language;
        int IndexOfLanguage() => languages.ToList().FindIndex(item => item.Code.Equals(AppSettings.Current.Language, StringComparison.OrdinalIgnoreCase)) is >= 0 and var index ? index : 1;
        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedIndex < 0 || languages[language.SelectedIndex].Code == AppSettings.Current.Language)
                return;
            ChangeSettings(AppSettings.Current with { Language = languages[language.SelectedIndex].Code });
            restart.IsVisible = AppSettings.Current.Language != started;
        };
        var translate = Ui.Button(Tr("Нов превод…"), tip: Tr("Създава файл, в който можеш да преведеш програмата на друг език"));
        var settings = Ui.IconButton(Ui.Icons.Settings, Tr("Настройки"));
        // Имената са вляво, а списъците са в обща колона вдясно с еднаква ширина.
        var choices = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16, RowSpacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        void AddChoice(string? label, Control control)
        {
            var row = choices.RowDefinitions.Count;
            choices.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            if (label is not null)
            {
                var text = Ui.Text(label);
                Grid.SetRow(text, row);
                choices.Children.Add(text);
            }
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetRow(control, row);
            Grid.SetColumn(control, 1);
            choices.Children.Add(control);
        }
        var click = new ComboBox { ItemsSource = new[] { Tr("Структура"), Tr("Информация") }, SelectedIndex = AppSettings.Current.ClickStructure ? 0 : 1 };
        ToolTip.SetTip(click, Tr("Структурата е в един общ таб, който се сменя със следващата таблица, а двоен клик върху таба го задържа. Информацията е в колона вдясно. Двоен клик върху таблицата винаги отваря данните ѝ."));
        Avalonia.Automation.AutomationProperties.SetName(click, Tr("Клик върху таблица"));
        click.SelectionChanged += (_, _) =>
        {
            if (click.SelectedIndex < 0)
                return;
            var structure = click.SelectedIndex == 0;
            // Колоната с информацията идва и си отива с избора, а после се показва и скрива и сама.
            ChangeSettings(AppSettings.Current with { ClickStructure = structure, InfoPanel = !structure });
            showSide?.Invoke();
        };
        AddChoice(Tr("Клик върху таблица"), click);
        AddChoice(Tr("Размер на шрифта"), fontSize);
        AddChoice(Tr("Десетичен знак"), decimalSign);
        AddChoice(Tr("Език"), language);
        AddChoice(null, translate);
        translate.HorizontalContentAlignment = HorizontalAlignment.Center;
        var licenses = Ui.Button(Tr("Лицензи…"), tip: Tr("Лицензите на Handy DB и на вградените библиотеки"));
        AddChoice(Tr("Версия") + " " + LicensesWindow.Version, licenses);
        licenses.HorizontalContentAlignment = HorizontalAlignment.Center;
        var checkNow = Ui.Button(Tr("Провери сега"));
        checkNow.HorizontalContentAlignment = HorizontalAlignment.Center;
        AddChoice(Tr("Нова версия"), checkNow);
        var checkResult = Ui.MutedText("");
        checkResult.TextWrapping = TextWrapping.Wrap;
        checkResult.MaxWidth = 300;
        checkResult.IsVisible = false;
        settings.Flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            Content = new StackPanel { Spacing = 4, Children = { light, compact, mono, previewSql, collect, history, updates, choices, checkResult, restart } }
        };

        // При отваряне от клавиатурата се вижда кое е избрано. С мишката рамката само би пречила.
        var byKeyboard = false;
        ((Flyout)settings.Flyout).Opening += (_, _) => byKeyboard = settings.Classes.Contains(":focus-visible");
        settings.Flyout.Opened += (_, _) =>
        {
            if (byKeyboard)
                light.Focus(NavigationMethod.Tab);
        };
        settings.Flyout.Closed += (_, _) =>
        {
            // Прозорчето вече е върнало фокуса на бутона, но без рамка, а повторен фокус не променя нищо.
            if (!byKeyboard || !settings.IsFocused)
                return;
            FocusManager?.Focus(null);
            settings.Focus(NavigationMethod.Tab);
        };

        checkNow.Click += async (_, _) =>
        {
            checkNow.IsEnabled = false;
            checkResult.IsVisible = true;
            checkResult.Text = Tr("Проверка…");
            try
            {
                var found = await UpdateCheck.NowAsync();
                ShowNewer(found);
                checkResult.Text = found.Length > 0 ? Tr($"Има нова версия {found[0].Version}") : Tr($"Ползваш последната версия, {UpdateCheck.Current}.");
                // Ако настройките вече са затворени, остава само надписът под дървото.
                if (found.Length > 0 && settings.Flyout.IsOpen)
                {
                    settings.Flyout.Hide();
                    await new UpdateWindow(found).ShowDialog(this);
                }
            }
            catch (Exception error) when (UpdateCheck.IsExpected(error))
            {
                checkResult.Text = Tr("Проверката не успя. Виж дали има интернет и опитай пак по-късно.");
                ToolTip.SetTip(checkResult, error.Message);
            }
            finally
            {
                checkNow.IsEnabled = true;
            }
        };
        licenses.Click += async (_, _) =>
        {
            settings.Flyout.Hide();
            await new LicensesWindow().ShowDialog(this);
        };
        translate.Click += async (_, _) =>
        {
            settings.Flyout.Hide();
            await new TranslationDialog().ShowDialog(this);
            languages = Lang.All();
            language.ItemsSource = languages.Select(item => item.Name).ToArray();
            language.SelectedIndex = IndexOfLanguage();
        };

        var sql = Ui.Button("SQL", Ui.Icons.Plus, tip: Tr("Нов SQL таб за избраната база · Ctrl+T"));
        sql.IsEnabled = false;
        ToolTip.SetShowOnDisabled(sql, true);
        SqlSchema? SelectedSchema() => tree.SelectedItem is NavigationNode selected
            ? SchemaOf(selected) ?? (selected.Database is { } database ? new SqlSchema(database, database.QuerySchema("public")) : null)
            : null;
        tree.SelectionChanged += (_, _) => sql.IsEnabled = SelectedSchema() is not null;
        void NewQuery()
        {
            if (SelectedSchema() is { } schema)
                OpenQuery(schema);
        }
        sql.Click += (_, _) => NewQuery();

        var queries = Ui.Button(Tr("Заявки"), Ui.Icons.History, tip: Tr("Показва всички заявки, които минават в сесията"));
        var infoToggle = Ui.IconButton(Ui.Icons.Info, Tr("Показва или скрива колоната вдясно"));
        var extras = Ui.Row(sql, queries, infoToggle, settings);
        extras.Margin = new Thickness(8, 0);
        tabs = Ui.Tabs(extras);

        var connect = Ui.IconButton(Ui.Icons.Plus, Tr("Нова връзка"));
        connect.Click += async (_, _) => await ConnectAsync();
        var title = new DockPanel { Height = 34, Margin = new Thickness(12, 0, 4, 0) };
        DockPanel.SetDock(connect, Dock.Right);
        title.Children.Add(connect);
        title.Children.Add(new TextBlock
        {
            Text = Tr("Връзки"), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center
        });
        notice.Margin = new Thickness(12, 8);
        notice.FontSize = Ui.SmallSize;
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(notice, Dock.Bottom);
        DockPanel.SetDock(update, Dock.Bottom);
        var search = new TextBox
        {
            PlaceholderText = Tr("Търси таблица"), Margin = new Thickness(8, 0, 8, 6), FontSize = Ui.SmallSize,
            InnerLeftContent = Ui.Icon(Ui.Icons.Search, 12).Use(TextBlock.ForegroundProperty, Ui.Muted)
        };
        ((Control)search.InnerLeftContent).Margin = new Thickness(8, 0, 0, 0);
        Avalonia.Automation.AutomationProperties.SetName(search, Tr("Търси таблица"));
        ToolTip.SetTip(search, Tr("Търси в отворените връзки · Ctrl+F от дървото · Enter към първата таблица · Esc изчиства"));
        var nothing = Ui.MutedText(Tr("Няма съвпадения в отворените връзки."));
        nothing.Margin = new Thickness(12, 4);
        nothing.TextWrapping = TextWrapping.Wrap;
        nothing.IsVisible = false;
        void ApplySearch()
        {
            var text = search.Text?.Trim() ?? "";
            var any = false;
            foreach (var root in roots)
                any |= root.Filter(text);
            nothing.IsVisible = !any && text.Length > 0;
            if (text.Length > 0)
                foreach (var browser in roots.Select(root => root.Browser).OfType<SqlBrowser>().Where(browser => browser.SearchesUnopened).ToArray())
                    _ = LoadForSearchAsync(browser);
            RefreshRows();
            if (tree.SelectedItem is { } selected)
                tree.ScrollIntoView(selected);
            else if (text.Length == 0)
                MarkCurrent();
        }
        // Търсенето намира и таблици в бази, които още не са отваряни.
        HashSet<SqlBrowser> searched = [];
        async Task LoadForSearchAsync(SqlBrowser browser)
        {
            if (!searched.Add(browser))
                return;
            try
            {
                var contents = await browser.ContentsAsync();
                foreach (var database in roots.FirstOrDefault(root => root.Browser == browser)?.Databases ?? [])
                    database.Children ??= contents(database.Label);
                ApplySearch();
            }
            catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
            {
                searched.Remove(browser);
                if (error is not OperationCanceledException)
                    notice.Text = Tr("Търсенето обхваща само отворените бази: ") + error.Message;
            }
        }
        search.TextChanged += (_, _) => ApplySearch();
        roots.CollectionChanged += (_, _) => ApplySearch();
        RefreshRows();
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                search.Text = "";
                e.Handled = true;
            }
            else if (e.Key is Key.Enter or Key.Down && FirstTable(roots) is { } first)
            {
                (Reveal(PathTo(node => node == first)) ?? tree).Focus();
                e.Handled = true;
            }

            static NavigationNode? FirstTable(IEnumerable<NavigationNode> nodes) => nodes.Where(node => node.Visible)
                .Select(node => node.Children is { Length: > 0 } children ? FirstTable(children)
                    : node.Table is not null || node.LiveTable is not null || node.Routine is not null ? node : null)
                .FirstOrDefault(node => node is not null);
        };
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(nothing, Dock.Top);
        var sidebar = new DockPanel { Children = { title, search, nothing, update, notice, tree } }.Use(Panel.BackgroundProperty, Ui.Side);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("240,4,*,Auto,Auto") };
        body.Children.Add(sidebar);
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 4 }
            .Use(BackgroundProperty, Ui.Line);
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);
        var work = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto") };
        work.Children.Add(tabs);
        Grid.SetColumn(work, 2);
        body.Children.Add(work);
        var logSplitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 5, IsVisible = false
        }.Use(BackgroundProperty, Ui.Line);
        Grid.SetRow(logSplitter, 1);
        work.Children.Add(logSplitter);
        QueryPanel? log = null;
        void ShowQueries(bool show)
        {
            if (log is not null)
            {
                AppSettings.Change(AppSettings.Current with { QueryPanelHeight = log.Bounds.Height > 0 ? log.Bounds.Height : AppSettings.Current.QueryPanelHeight });
                work.Children.Remove(log);
                log = null;
            }
            logSplitter.IsVisible = show;
            var row = work.RowDefinitions[2];
            row.MinHeight = show ? 90 : 0;
            row.Height = show ? new GridLength(Math.Clamp(AppSettings.Current.QueryPanelHeight, 90, 600)) : GridLength.Auto;
            if (show)
            {
                log = new QueryPanel(() => ToggleQueries());
                Grid.SetRow(log, 2);
                work.Children.Add(log);
            }
        }
        void ToggleQueries()
        {
            var show = log is null;
            ShowQueries(show);
            ChangeSettings(AppSettings.Current with { QueryPanel = show });
        }
        queries.Click += (_, _) => ToggleQueries();
        InfoPanel? info = null;
        var infoSplitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Columns, HorizontalAlignment = HorizontalAlignment.Stretch, Width = 4, MinWidth = 4, IsVisible = false
        }.Use(BackgroundProperty, Ui.Line);
        Grid.SetColumn(infoSplitter, 3);
        body.Children.Add(infoSplitter);
        var infoColumn = body.ColumnDefinitions[4];
        infoSplitter.DragCompleted += (_, _) => ChangeSettings(AppSettings.Current with { SideWidth = Math.Round(infoColumn.ActualWidth) });
        // При бързо обикаляне с мишката или стрелките се чете само последното.
        var infoDelay = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var stale = false;
        void ReadInfo(bool again)
        {
            infoDelay.Stop();
            stale |= again;
            // Докато се вижда формата, сървърът не се пита за информация.
            if (info is null || placedForm is not null)
                return;
            var node = tree.SelectedItem as NavigationNode;
            info.Show(node is null ? null : InfoOf(node), node is null ? [] : InfoActions(node), stale);
            stale = false;
        }
        infoDelay.Tick += (_, _) => ReadInfo(again: false);
        // Избраното в дървото е по-важно от реда в таблицата, докато човекът не се върне в нея.
        var fromTree = false;
        void ShowSide()
        {
            var chosen = AppSettings.Current;
            var form = chosen.RowForm && !(fromTree && chosen.InfoPanel) ? shownEditor : null;
            var show = chosen.InfoPanel || form is not null;
            var before = placedForm;
            var inside = before is { HasFocus: true, IsKeyboardFocusWithin: false };
            placedForm = form;
            if (show != info is not null)
            {
                infoSplitter.IsVisible = show;
                infoColumn.Width = show ? new GridLength(Math.Clamp(chosen.SideWidth, NarrowSide, 900)) : GridLength.Auto;
                LimitInfo();
                if (show)
                {
                    info = new InfoPanel(ToggleSide, asForm =>
                    {
                        fromTree = false;
                        ChangeSettings(AppSettings.Current with { InfoPanel = AppSettings.Current.InfoPanel || !asForm, RowForm = asForm });
                        ShowSide();
                    });
                    Grid.SetColumn(info, 4);
                    body.Children.Add(info);
                }
                else
                {
                    info!.Stop();
                    info.ShowForm(null, false);
                    body.Children.Remove(info);
                    info = null;
                    stale = true;
                }
            }
            info?.ShowForm(form?.TakeForm(), shownEditor is not null);
            if (before != form)
            {
                before?.FormPlaced(false);
                if (inside && before == shownEditor)
                    before!.FocusGrid();
            }
            form?.FormPlaced(true);
            ReadInfo(again: false);
        }
        // В тесен прозорец първо се свива тази колона, за да остане място за таба.
        void LimitInfo()
        {
            infoColumn.MaxWidth = body.Bounds.Width > 0 ? Math.Max(NarrowSide, body.Bounds.Width - body.ColumnDefinitions[0].ActualWidth - 440) : double.PositiveInfinity;
            infoColumn.MinWidth = infoSplitter.IsVisible ? NarrowSide : 0;
        }
        void ToggleSide()
        {
            ChangeSettings(AppSettings.Current with { InfoPanel = info is null, RowForm = false });
            fromTree = false;
            ShowSide();
        }
        void ChooseFromTree(bool chosen)
        {
            if (fromTree == chosen)
                return;
            fromTree = chosen;
            ShowSide();
        }
        showSide = ShowSide;
        showForm = show =>
        {
            fromTree = false;
            ChangeSettings(AppSettings.Current with { RowForm = show });
            ShowSide();
            // Полетата трябва да са подредени, преди да вземат фокуса.
            body.UpdateLayout();
        };
        tree.Tapped += (_, _) => ChooseFromTree(true);
        work.AddHandler(GotFocusEvent, (_, _) => ChooseFromTree(false), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        body.SizeChanged += (_, _) => LimitInfo();
        infoToggle.Click += (_, _) => ToggleSide();
        tree.SelectionChanged += (_, _) =>
        {
            infoDelay.Stop();
            infoDelay.Start();
            if (tree.IsKeyboardFocusWithin)
                ChooseFromTree(true);
        };
        refreshInfo = () => ReadInfo(again: true);
        Closed += (_, _) => info?.Stop();
        ShowSide();
        if (AppSettings.Current.QueryPanel)
            ShowQueries(true);
        var start = Ui.Button(Tr("Нова връзка"), Ui.Icons.Plus, primary: true);
        start.HorizontalAlignment = HorizontalAlignment.Center;
        start.Click += async (_, _) => await ConnectAsync();
        var hint = Ui.MutedText("");
        hint.TextAlignment = TextAlignment.Center;
        hint.TextWrapping = TextWrapping.Wrap;
        var empty = new StackPanel
        {
            Spacing = 12, MaxWidth = 460, Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { hint, start }
        };
        work.Children.Add(empty);
        void ShowHint()
        {
            empty.IsVisible = tabs.Items.Count == 0;
            start.IsVisible = roots.Count == 0;
            hint.Text = roots.Count == 0
                ? Tr("Още няма връзки. Добави първата си MySQL, MariaDB, PostgreSQL, SQL Server, Firebird или SQLite база.")
                : Tr("Отвори връзка и избери база или таблица с двоен клик в дървото. Какво показва единичният клик, се избира в настройките.");
        }
        roots.CollectionChanged += (_, _) => ShowHint();
        ShowHint();

        var actions = Ui.Tools();
        var chosenName = new TextBlock { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
        // Лентата стои винаги, за да не се мести всичко под нея при всеки избор.
        var bar = new Border { MinHeight = 36, Padding = new Thickness(12, 3), BorderThickness = new Thickness(0, 0, 0, 1), Child = actions }
            .Use(Border.BackgroundProperty, Ui.Side).Use(Border.BorderBrushProperty, Ui.Line);
        Avalonia.Automation.AutomationProperties.SetName(actions, Tr("Действия с избраното"));
        void ShowActions()
        {
            actions.Children.Clear();
            var node = tree.SelectedItem as NavigationNode;
            if (node?.Routine is { } routine)
            {
                chosenName.Text = routine.Name;
                ToolTip.SetTip(chosenName, routine.Name);
                actions.Children.Add(Ui.MutedText(routine.Kind switch
                    { RoutineKind.View => Tr("Изглед"), RoutineKind.Trigger => Tr("Тригер"), RoutineKind.Procedure => Tr("Процедура"), _ => Tr("Функция") }));
                actions.Children.Add(chosenName);
                if (node.LiveTable is not null)
                    Add(Tr("Данни"), Ui.Icons.Table, () => OpenSelected(), Tr("Отваря редовете, които изгледът показва"));
                Add(routine.Browser.AllowWrites ? Tr("Редактирай кода") : Tr("Виж кода"), Ui.Icons.Edit, () => OpenRoutine(routine), Tr("Отваря кода в таб"));
                if (routine.Kind is RoutineKind.Procedure or RoutineKind.Function)
                    Ui.RequireWrites(Add(Tr("Пусни…"), Ui.Icons.Run, () => ShowTransfer(new CallWindow(routine))), routine.Browser);
                Ui.RequireWrites(Add(Tr("Изтрий…"), Ui.Icons.Delete, () =>
                {
                    if (node.LiveTable is { } view)
                        Drop(view.Browser, view.Schema, [view.Name]);
                    else
                        _ = DropRoutineAsync(routine);
                }), routine.Browser);
            }
            if (node is { Browser: { } connected, Profile: { } profile })
                Add(Tr("Прекъсни връзката"), Ui.Icons.Unplug, () => _ = DisconnectAsync(node, connected, profile), Tr("Затваря връзката и табовете ѝ · Esc"));
            if (node?.Group is { } group)
                Ui.RequireWrites(Add(((string)NewItem(group.Schema, group.Kind).Header!), Ui.Icons.Plus, () => CreateRoutine(group.Schema, group.Kind)), group.Schema.Browser);
            else if (node is not null && SchemaOf(node) is { Browser.RoutineKinds.Count: > 0 } place)
            {
                var create = Add(Tr("Създай"), Ui.Icons.Plus, null);
                create.Content = Ui.Row(Ui.Icon(Ui.Icons.Plus), Ui.Text(Tr("Създай")), Ui.Icon(Ui.Icons.Down, 10));
                var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
                foreach (var kind in place.Browser.RoutineKinds)
                    menu.Items.Add(NewItem(place, kind));
                create.Flyout = menu;
                Ui.RequireWrites(create, place.Browser);
            }
            if (actions.Children.Count == 0)
                actions.Children.Add(Ui.MutedText(Tr("Избери база, изглед, тригер, процедура или функция в дървото и действията ще са тук.")));

            Button Add(string label, string icon, Action? run, string? tip = null)
            {
                var button = Ui.Button(label, icon, tip: tip);
                button.Click += (_, _) => run?.Invoke();
                actions.Children.Add(button);
                return button;
            }
        }
        tree.SelectionChanged += (_, _) => ShowActions();
        showActions = ShowActions;
        ShowActions();
        DockPanel.SetDock(bar, Dock.Top);
        Content = new DockPanel { Children = { bar, body } };
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                if (tree.IsKeyboardFocusWithin && tree.SelectedItem is NavigationNode chosen && BrowserOf(chosen) is { } source)
                    await RefreshNodeAsync(chosen, source);
                else if ((tabs.SelectedItem as TabItem)?.Content is { } shown)
                    await RefreshAsync(shown);
                return;
            }
            if (e.Key == Key.Tab && (e.KeyModifiers & ~KeyModifiers.Shift) == KeyModifiers.Control)
            {
                e.Handled = true;
                if (tabs.Items.Count > 1)
                {
                    var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? tabs.Items.Count - 1 : 1;
                    tabs.SelectedIndex = (tabs.SelectedIndex + step) % tabs.Items.Count;
                    FocusTab();
                }
                return;
            }
            if (e.KeyModifiers != KeyModifiers.Control)
                return;
            var content = (tabs.SelectedItem as TabItem)?.Content;
            switch (e.Key)
            {
                case Key.W or Key.F4:
                    e.Handled = true;
                    if (tabs.SelectedItem is TabItem active)
                        await CloseTabsAsync([active]);
                    break;
                case Key.S:
                    e.Handled = true;
                    if (content is ISaves saves)
                        await saves.SaveAsync();
                    break;
                case Key.T:
                    e.Handled = true;
                    NewQuery();
                    break;
                case Key.F:
                    e.Handled = true;
                    if (content is ISearches searches && !tree.IsKeyboardFocusWithin)
                        searches.Find();
                    else
                    {
                        search.Focus();
                        search.SelectAll();
                    }
                    break;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var closeAllowed = false;
        var askingToClose = false;
        Closing += async (_, e) =>
        {
            if (askingToClose || SaveInProgress())
            {
                e.Cancel = true;
                return;
            }
            var running = transfers.FirstOrDefault(window => window.IsRunning);
            if (closeAllowed || running is null && !HasUnsavedTabs())
                return;
            e.Cancel = true;
            askingToClose = true;
            try
            {
                if (running is not null && !await Ui.ConfirmAsync(this, Tr("Затваряне на Handy DB"),
                    Tr($"„{running.Title}“ още не е завършило. Да го прекъсна ли и да затворя програмата?"), Tr("Прекъсни и затвори")))
                    return;
                if (HasUnsavedTabs() && !await ConfirmCloseAsync())
                    return;
                foreach (var window in transfers.ToArray())
                    await window.StopAsync();
                closeAllowed = true;
            }
            finally
            {
                askingToClose = false;
            }
            if (closeAllowed)
                Close();
        };
        tabs.Items.CollectionChanged += (_, _) =>
        {
            RefreshTitles();
            ShowHint();
        };
        tabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, tabs))
                return;
            MarkCurrent();
            ChooseFromTree(false);
        };

        if (tables.Length > 0)
        {
            Open(tables[^1]);
            Open(tables[0]);
        }
    }

    void IRowFormHost.EditorShown(TableEditor editor) => ChangeEditor(editor);

    void IRowFormHost.EditorHidden(TableEditor editor)
    {
        if (shownEditor == editor)
            ChangeEditor(null);
    }

    void IRowFormHost.ShowForm(TableEditor editor, bool show)
    {
        shownEditor = editor;
        showForm?.Invoke(show);
    }

    // При смяна на таб едната таблица излиза, а другата влиза. Колоната се подрежда веднъж, след двете.
    private void ChangeEditor(TableEditor? editor)
    {
        shownEditor = editor;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => showSide?.Invoke(), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private static TableEditor? EditorOf(TabItem tab) => tab.Content as TableEditor ?? (tab.Content as SqlTableView)?.Editor;

    private bool SaveInProgress(SqlBrowser? connection = null)
    {
        // При незабавно изтриване няма променени клетки, но заявката още може да не е завършила.
        if (!tabs.Items.OfType<TabItem>().Any(item => item.Content is SqlQueryView { IsSaving: true } view &&
            (connection is null || ReferenceEquals(view.Browser.Connection, connection)) ||
            connection is null && EditorOf(item)?.IsSaving == true))
            return false;
        notice.Text = Tr("Записът още тече. Изчакай го.");
        return true;
    }

    private static bool CanSaveOnClose(TabItem tab) => EditorOf(tab)?.CountChanges() > 0 ||
        tab.Content is SqlQueryView { HasUnsavedFile: true } or SqlQueryView { HasUnsavedRows: true };

    private static bool IsUnsaved(TabItem tab) =>
        CanSaveOnClose(tab) || tab.Content is SqlQueryView { HasUnsavedText: true } or StructureView { HasChanges: true } or RoutineView { HasChanges: true } or IUsersView { HasChanges: true };

    private bool HasUnsavedTabs() => tabs.Items.OfType<TabItem>().Any(IsUnsaved);

    private static string TabNames(TabItem[] items) => string.Join(", ", items.Select(tab => $"„{((TabTitle)tab.Tag!).Text.Text}“"));

    /// <summary>Един общ въпрос за всички табове. Връща true, ако прозорецът може да се затвори.</summary>
    private async Task<bool> ConfirmCloseAsync()
    {
        var all = tabs.Items.OfType<TabItem>().ToArray();
        // И незаписаните SQL файлове, защото и те могат да се запишат преди затварянето.
        var tables = all.Where(CanSaveOnClose).ToArray();
        var queries = all.Where(tab => tab.Content is SqlQueryView { HasUnsavedText: true, IsWriting: false, File: null }).ToArray();
        var writing = all.Where(tab => tab.Content is SqlQueryView { IsWriting: true }).ToArray();
        var structures = all.Where(tab => tab.Content is StructureView { HasChanges: true }).ToArray();
        var users = all.Where(tab => tab.Content is IUsersView { HasChanges: true }).ToArray();
        var routines = all.Where(tab => tab.Content is RoutineView { HasChanges: true }).ToArray();
        var lost = string.Join(" ", new[]
        {
            writing.Length == 0 ? "" : Tr($"В {TabNames(writing)} още се записва. Ако продължиш, записът се прекъсва."),
            queries.Length == 0 ? "" : Tr($"SQL текстът в {TabNames(queries)} не е в историята и ще се изгуби."),
            structures.Length == 0 ? "" : Tr($"Промените на структурата в {TabNames(structures)} не са изпълнени и ще се изгубят."),
            routines.Length == 0 ? "" : Tr($"Промените в кода на {TabNames(routines)} не са записани и ще се изгубят."),
            users.Length == 0 ? "" : Tr("Промените на потребителите и правата не са изпълнени и ще се изгубят.")
        }.Where(text => text.Length > 0));
        if (tables.Length == 0)
            return await Ui.ConfirmAsync(this, Tr("Затваряне на Handy DB"), lost + Tr(" Да затворя ли програмата?"), Tr("Затвори"));

        var question = Tr($"Има незаписани промени в {TabNames(tables)}. Да ги запиша ли, преди да затворя програмата?");
        var answer = await Ui.AskSaveAsync(this, lost.Length == 0 ? question : question + "\n\n" + lost);
        if (answer != true)
            return answer == false;
        foreach (var tab in tables)
        {
            // Прегледът на SQL преди запис се показва само над видим таб.
            tabs.SelectedItem = tab;
            tabs.UpdateLayout();
            if (await (tab.Content is SqlQueryView view ? view.SaveAllAsync() : EditorOf(tab)!.SaveChangesAsync()))
                continue;
            // Причината е в лентата за състояние на този таб.
            return false;
        }
        // Записът на всички табове може да отнеме време. Не губим междувременно направени промени.
        return !tabs.Items.OfType<TabItem>().Any(CanSaveOnClose);
    }

    /// <summary>Отбелязва и показва в дървото таблицата или базата на активния таб.</summary>
    /// <param name="reveal">Премества избора в дървото върху този ред.</param>
    private void MarkCurrent(bool reveal = true)
    {
        var tab = tabs.SelectedItem as TabItem;
        var shown = tab?.Content is SqlQueryView query ? new SqlSchema(query.Browser, query.Schema) : (tab?.Content as TableListView)?.Schema;
        var demo = openTabs.FirstOrDefault(item => ReferenceEquals(item.Value, tab)).Key;
        var live = liveTabs.FirstOrDefault(item => ReferenceEquals(item.Value, tab)).Key ?? (tab?.Content as StructureView)?.Table;
        var routine = (tab?.Content as RoutineView)?.Routine;
        var listed = (tab?.Content as ConnectionView)?.Browser;
        var users = (tab?.Content as IUsersView)?.Browser;
        var path = tab is null ? [] : PathTo(node => users is not null && node.Users == users || listed is not null && node.Browser == listed || demo is not null && node.Table == demo ||
            live is not null && node.LiveTable == live || routine is not null && node.Routine == routine || shown is not null && node.SqlSchema == shown);
        if (currentNode is not null)
            currentNode.Current = false;
        currentNode = path.LastOrDefault();
        if (currentNode is null)
            return;
        currentNode.Current = true;
        if (reveal)
            Reveal(path);
    }

    private List<NavigationNode> PathTo(Func<NavigationNode, bool> match)
    {
        var path = new List<NavigationNode>();
        Find(roots);
        return path;

        bool Find(IEnumerable<NavigationNode> nodes)
        {
            foreach (var node in nodes)
            {
                path.Add(node);
                if (match(node) || Find(node.Children ?? []))
                    return true;
                path.RemoveAt(path.Count - 1);
            }
            return false;
        }
    }

    /// <summary>Избира последния ред от пътя и го превърта на екрана.</summary>
    private Control? Reveal(List<NavigationNode> path)
    {
        if (path.Count == 0)
            return null;
        foreach (var parent in path.SkipLast(1))
            parent.Expanded = true;
        RefreshRows();
        tree.SelectedItem = path[^1];
        tree.ScrollIntoView(path[^1]);
        return tree.ContainerFromItem(path[^1]);
    }

    /// <summary>Първото отваряне на връзка или база показва и списъка ѝ вдясно. Следващото я затваря, ако списъкът вече се вижда.</summary>
    private async void Toggle(NavigationNode node)
    {
        if (node.Database is not null)
        {
            var opening = !node.Expanded;
            await Expand(node, opening);
            // При една схема, обикновено public, базата се държи като в MySQL.
            if (opening && node.Children is [{ SqlSchema: { } only }] && ReferenceEquals(tree.SelectedItem, node))
                OpenList(only);
            return;
        }
        if (node.SqlSchema is not { } schema)
        {
            if (node.Browser is { SingleDatabase: true })
            {
                if (node.Expanded && node.Databases.FirstOrDefault() is { } main)
                    Toggle(main);
                else
                    _ = Expand(node, true);
            }
            else if (node.Browser is { } browser)
                Switch(() => OpenDatabases(browser), (tabs.SelectedItem as TabItem)?.Content is ConnectionView databases && databases.Browser == browser);
            else
                _ = Expand(node, !node.Expanded);
            return;
        }
        Switch(() => OpenList(schema), (tabs.SelectedItem as TabItem)?.Content is TableListView view && view.Schema == schema);

        void Switch(Action openList, bool visible)
        {
            if (!node.Expanded || visible)
                _ = Expand(node, !node.Expanded);
            if (node.Expanded)
                openList();
        }
    }

    private TabItem? ListTab() => tabs.Items.OfType<TabItem>().FirstOrDefault(tab => tab.Content is IObjectList);

    private void OpenList(SqlSchema schema)
    {
        if (ListTab() is { Content: TableListView view } open && view.Schema == schema)
        {
            tabs.SelectedItem = open;
            FocusTab();
        }
        else
            ShowList(new TableListView(schema, OpenLive, CreateTable,
                (from, names) => Drop(from.Browser, from.Name, names), TablesMenu), schema.Browser.Title(schema.Name), schema.Name, Ui.Icons.Database);
    }

    private void OpenConnection(SqlBrowser browser)
    {
        if (browser.SingleDatabase && roots.FirstOrDefault(root => root.Browser == browser)?.Databases.FirstOrDefault() is { SqlSchema: { } main } node)
        {
            _ = Expand(node, true);
            OpenList(main);
        }
        else
            OpenDatabases(browser);
    }

    private void OpenDatabases(SqlBrowser browser)
    {
        if (ListTab() is { Content: ConnectionView view } open && view.Browser == browser)
        {
            view.ShowDatabases();
            tabs.SelectedItem = open;
            FocusTab();
            return;
        }
        NavigationNode[] Nodes() => roots.FirstOrDefault(root => root.Browser == browser)?.Databases.ToArray() ?? [];
        ShowList(new ConnectionView(new DatabaseListView(browser, () => Nodes().Select(node => node.Label), name =>
        {
            if (Nodes().FirstOrDefault(node => node.Label == name) is not { } node)
                return;
            tree.SelectedItem = node;
            // Отворена база в PostgreSQL не бива да се затвори от списъка.
            if (node is { Database: not null, Expanded: true })
            {
                if (node.Children is [{ SqlSchema: { } only }])
                    OpenList(only);
            }
            else
                Toggle(node);
        }, () => _ = CreateDatabaseAsync(browser), name => Drop(browser, name, null),
            name => Nodes().FirstOrDefault(node => node.Label == name) is { } node ? ObjectMenu(node) : [])), browser.Name, Tr("бази"), Ui.Icons.Plug);
    }

    /// <summary>Списъкът е само един таб, който се сменя с отворената връзка или база.</summary>
    private void ShowList<T>(T view, string name, string database, string icon) where T : Control, IObjectList
    {
        var old = ListTab();
        TabItem? tab = null;
        tab = CreateClosableTab(name, database, view.Browser.Name, icon, view, () =>
        {
            view.Stop();
            RemoveTab(tab!);
            return Task.CompletedTask;
        });
        tabs.Items.Insert(old is null ? tabs.Items.Count : tabs.Items.IndexOf(old), tab);
        tabs.SelectedItem = tab;
        if (old is not null)
        {
            ((IObjectList)old.Content!).Stop();
            tabs.Items.Remove(old);
        }
        view.Refresh = () => RefreshAsync(view);
        FocusTab();
        _ = view.LoadAsync();
    }

    /// <summary>Приема таблици върху база или отворена връзка. Цяла база отива във връзката под свободно име, върху който и неин ред да е пусната.</summary>
    private void AllowDrop(ListBox target)
    {
        DragDrop.SetAllowDrop(target, true);
        ListBoxItem? marked = null;
        string? before = null;
        void Mark(ListBoxItem? row)
        {
            if (row == marked)
                return;
            marked?.ClearValue(BorderThicknessProperty);
            marked = row;
            if (marked is not null)
                marked.Use(BorderBrushProperty, Ui.Accent).BorderThickness = new Thickness(1);
        }
        void Leave()
        {
            Mark(null);
            if (before is not null)
                notice.Text = before;
            before = null;
        }
        // Връща null и причината, когато тук не може да се копира.
        (SqlBrowser Browser, string Schema)? Target(ListBoxItem? row, DraggedTables tables, out string text)
        {
            var node = row?.DataContext as NavigationNode;
            var schema = node?.SqlSchema ?? (node?.LiveTable is { } table ? new SqlSchema(table.Browser, table.Schema) : null);
            var browser = schema?.Browser ?? node?.Browser ?? node?.Database;
            if (tables.Browser is PostgresBrowser && browser is PostgresBrowser || tables.Browser is SqlServerBrowser && browser is SqlServerBrowser)
                return SchemaTarget(browser, schema?.Name, tables, out text);
            text = node is null ? tables.Names is null ? Tr("Пусни базата върху отворена връзка.") : Tr("Пусни таблиците върху база или отворена връзка.")
                : browser is null ? node.Profile is null ? Tr("Тук не може да се копира.") : Tr($"Първо отвори връзката „{node.Label}“.")
                : browser.GetType() != tables.Browser.GetType() && !(browser is SqliteBrowser && tables.Browser is SqliteBrowser) ? Tr("Между различни видове бази още не може да се копира.")
                : browser is AccessBrowser ? browser.NoWrites
                : !browser.AllowWrites ? Tr($"Записът не е разрешен за връзка „{browser.Name}“. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“.")
                : (tables.Names is not null && schema?.Name == tables.Schema || browser.SingleDatabase) && ReferenceEquals(browser, tables.Browser) ? Tr("Това е базата, от която копираш.") : "";
            if (text.Length > 0)
                return null;
            // Връзката е към една база и друга през нея не може да се създаде.
            if (browser is { SingleDatabase: true, Databases: [var main, ..] })
            {
                text = Tr($"Копиране в {browser.Name} / {browser.Title(main)}");
                return (browser, main);
            }
            if (tables.Names is null)
            {
                var name = browser!.FreeName(tables.Schema);
                text = Tr($"Копиране на базата в {browser.Name} като {name}");
                return (browser, name);
            }
            text = Tr($"Копиране в {browser!.Name}{(schema is null ? Tr(": базата се избира след пускането") : " / " + schema.Name)}");
            return (browser, schema?.Name ?? (ReferenceEquals(browser, tables.Browser) ? browser.FreeName(tables.Schema) : tables.Schema));
        }
        // Цяла база отива във връзка, схема в база, а таблиците в схема.
        (SqlBrowser Browser, string Schema)? SchemaTarget(SqlBrowser browser, string? schema, DraggedTables tables, out string text)
        {
            var whole = !tables.Browser.HasContainerSchema;
            if (whole)
                browser = browser.Connection;
            var same = ReferenceEquals(browser, tables.Browser);
            text = !browser.AllowWrites ? Tr($"Записът не е разрешен за връзка „{browser.Connection.Name}“. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“.")
                : browser.HasContainerSchema != tables.Browser.HasContainerSchema ? tables.Names is null ? Tr("Пусни схемата върху база.") : Tr("Пусни таблиците върху схема или база.")
                : tables.Names is not null && same && (schema ?? tables.Schema) == tables.Schema ? Tr("Това е схемата, от която копираш.") : "";
            if (text.Length > 0)
                return null;
            // public и dbo ги има във всяка база. Схемата отива в едноименната и прозорецът показва какво вече има там.
            var name = tables.Names is null ? whole || same ? browser.FreeName(tables.Schema) : tables.Schema : schema ?? tables.Schema;
            text = tables.Names is null ? Tr($"Копиране на {browser.TheContainer} в {browser.Name} като {name}") : Tr($"Копиране в {browser.Name} / {name}");
            return (browser, name);
        }
        void Over(object? sender, DragEventArgs e)
        {
            e.DragEffects = DragDropEffects.None;
            if (e.DataTransfer.TryGetValue(DraggedTables.Format) is not { } tables)
                return;
            var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
            before ??= notice.Text ?? "";
            var found = Target(row, tables, out var text);
            notice.Text = text;
            Mark(found is null ? null : row);
            if (found is not null)
                e.DragEffects = DragDropEffects.Copy;
            // Близо до края дървото се превърта само, за да се стигне и до скрита база.
            var at = e.GetPosition(target).Y;
            if (target.Scroll is ScrollViewer scroll && (at < 24 || at > target.Bounds.Height - 24))
                scroll.Offset = scroll.Offset.WithY(Math.Clamp(scroll.Offset.Y + (at < 24 ? -12 : 12), 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
        }
        target.AddHandler(DragDrop.DragEnterEvent, Over);
        target.AddHandler(DragDrop.DragOverEvent, Over);
        target.AddHandler(DragDrop.DragLeaveEvent, (_, _) => Leave());
        target.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
            var tables = e.DataTransfer.TryGetValue(DraggedTables.Format);
            Leave();
            if (tables is null || Target(row, tables, out var _) is not { } found)
                return;
            // Прозорецът се отваря, след като влаченето приключи.
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    // Базата може още да не е отворена, а прозорецът предлага схемите ѝ.
                    if (found.Browser is PostgresBrowser or SqlServerBrowser && found.Browser is { HasContainerSchema: true, Databases.Count: 0 } closed)
                        await closed.SchemaNodesAsync();
                }
                catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
                {
                    notice.Text = error.Message;
                    return;
                }
                ShowTransfer(new CopyWindow(tables, found.Browser, found.Schema, ChangeTablesAsync));
            });
        });
    }

    private Task Expand(NavigationNode node, bool expanded)
    {
        node.Expanded = expanded;
        // Скрит избран ред предава избора на свития възел.
        if (!expanded && tree.SelectedItem is NavigationNode selected && selected != node &&
            PathTo(item => item == selected).Contains(node))
            tree.SelectedItem = node;
        RefreshRows();
        if (expanded && node.Children is null && (node.SqlSchema is not null || node.Database is not null))
            return LoadTablesAsync(node);
        notice.Text = "";
        return Task.CompletedTask;
    }

    private async Task LoadTablesAsync(NavigationNode node)
    {
        if (!loading.Add(node))
            return;
        notice.Text = Tr($"Зареждане на „{node.Label}“…");
        try
        {
            if (node.Database is { } database)
            {
                node.Children ??= await database.SchemaNodesAsync();
                if (node.Children is [var only])
                    only.Expanded = true;
            }
            else
            {
                var contents = await node.SqlSchema!.Browser.ContentsAsync(node.Label);
                node.Children ??= contents(node.Label);
            }
            notice.Text = node.Children.Length == 0 ? Tr($"В „{node.Label}“ няма таблици.") : "";
            RefreshRows();
        }
        catch (OperationCanceledException)
        {
            notice.Text = "";
        }
        catch (Exception error) when (error is DbException or InvalidOperationException)
        {
            node.Expanded = false;
            notice.Text = Tr($"„{node.Label}“ не се зареди: {error.Message}");
        }
        finally
        {
            loading.Remove(node);
        }
    }

    /// <summary>Сменя само разликата, за да останат изборът и превъртането.</summary>
    private void RefreshRows()
    {
        List<NavigationNode> updated = [];
        foreach (var root in roots)
            root.AddRows(updated);
        var start = 0;
        while (start < rows.Count && start < updated.Count && rows[start] == updated[start])
            start++;
        var end = 0;
        while (end < rows.Count - start && end < updated.Count - start && rows[^(end + 1)] == updated[^(end + 1)])
            end++;
        if (rows.Count - start - end is var removed and > 0)
            rows.RemoveRange(start, removed);
        if (updated.Count - start - end is var added and > 0)
            rows.InsertRange(start, updated.GetRange(start, added));
        foreach (var node in updated)
            if (node is { SqlSchema.Browser.SingleDatabase: false, Opened: true, Children: { } tables } && node.Measured != tables)
            {
                node.Measured = tables;
                _ = LoadSizesAsync(node);
            }
    }

    /// <summary>Дописва размерите, след като таблиците вече се виждат. На голям сървър четенето им е по-бавно от списъка.</summary>
    private static async Task LoadSizesAsync(NavigationNode node)
    {
        var tables = node.Tables.ToArray();
        if (tables.Length == 0)
            return;
        try
        {
            var found = (await node.SqlSchema!.Browser.SummariesAsync(node.SqlSchema.Name, details: true, default)).ToLookup(item => item.Table.Name);
            foreach (var table in tables)
                table.Size = found[table.LiveTable!.Name].FirstOrDefault()?.Bytes is { } bytes ? SqlBrowser.Size(bytes) : "";
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
        {
            // Дървото работи и без размери. Следващото обновяване опитва пак.
        }
    }

    private static NavigationNode Disconnected(ConnectionProfile profile) =>
        new(profile.Name, Profile: profile);

    private Task<bool> ConfirmDeleteAsync(ConnectionProfile profile)
    {
        var dialog = new Window
        {
            Title = Tr("Изтриване на профил"), Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = cancel.IsDefault = true;
        var remove = Ui.Button(Tr("Изтрий профила"));
        cancel.Click += (_, _) => dialog.Close(false);
        remove.Click += (_, _) => dialog.Close(true);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, remove },
            HorizontalAlignment = HorizontalAlignment.Right
        };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = Tr($"Да изтрия ли профила „{profile.Name}“") + (profile.Kind is DatabaseKind.Sqlite or DatabaseKind.Access ? Tr("? Самият файл остава.") : Tr(" и запомнената му парола?")),
                    TextWrapping = TextWrapping.Wrap
                },
                buttons
            }
        };
        dialog.Opened += (_, _) => cancel.Focus();
        return dialog.ShowDialog<bool>(this);
    }

    private void ShowTransfer(TransferWindow window)
    {
        transfers.Add(window);
        window.Closed += (_, _) => transfers.Remove(window);
        // Не е модален, за да се работи в програмата, докато копието тече.
        window.Show(this);
    }

    /// <param name="names">Null изтрива цялата база или схема.</param>
    private void Drop(SqlBrowser browser, string schema, string[]? names)
    {
        if (!browser.AllowWrites)
        {
            notice.Text = browser.NoWrites;
            return;
        }
        if (browser.SingleDatabase && names is null)
        {
            notice.Text = browser is FirebirdBrowser ? Tr("Връзката е към тази база. Цяла база на Firebird се изтрива на сървъра.") : Tr("Базата е самият файл. За да я изтриеш, затвори връзката и изтрий файла.");
            return;
        }
        DropWindow? window = null;
        window = new DropWindow(browser, schema, names, (_, _, tables, change) =>
        {
            if (transfers.FirstOrDefault(other => other != window && other.IsRunning && other.Uses(browser)) is { } running)
                throw new InvalidOperationException(Tr($"„{running.Title}“ още не е завършило. Изчакай го или го прекъсни."));
            return ChangeTablesAsync(browser, schema, tables, async () =>
            {
                try
                {
                    await change();
                }
                finally
                {
                    await CloseDroppedAsync(browser, schema, tables, names is null);
                }
            });
        }, text => notice.Text = text);
        ShowTransfer(window);
    }

    /// <summary>Затваря табовете на таблиците, които вече ги няма на сървъра. SQL табовете остават заради текста в тях.</summary>
    private async Task CloseDroppedAsync(SqlBrowser browser, string schema, IReadOnlySet<string>? names, bool whole)
    {
        HashSet<string> left;
        try
        {
            if (whole)
                whole = !await browser.ExistsAsync(schema);
            // В PostgreSQL и SQL Server неуспешното изтриване не е махнало нищо.
            if (!whole && names is null && browser is PostgresBrowser or SqlServerBrowser)
                return;
            left = whole ? [] : (await browser.TableNodesAsync(schema))[schema].Select(node => node.Label).ToHashSet();
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
        {
            return;
        }
        foreach (var tab in tabs.Items.OfType<TabItem>().ToArray())
        {
            var live = liveTabs.FirstOrDefault(item => item.Value == tab).Key;
            var table = live ?? (tab.Content as StructureView)?.Table;
            // Празното име е табът „Нова таблица“, който остава без база.
            if (table is not null && browser.Owns(table, schema) && names?.Contains(table.Name) != false &&
                !left.Contains(table.Name) && (table.Name.Length > 0 || whole))
            {
                // Между изтриването и прочитането на новия списък може да има нова редакция.
                if (tab.Content is StructureView { HasChanges: true } or StructureView { IsBusy: true } ||
                    tab.Content is SqlTableView data && !data.CanClose())
                    continue;
                if (live is not null)
                    liveTabs.Remove(live);
                RemoveTab(tab);
            }
            else if (tab.Content is RoutineView { Routine: { } code, HasChanges: false, IsBusy: false } && browser.Owns(new SqlTable(code.Browser, code.Schema, code.Name), schema) &&
                (whole || !left.Contains(code.Kind == RoutineKind.Trigger ? code.Table : code.Name) && names?.Contains(code.Kind == RoutineKind.Trigger ? code.Table : code.Name) == true))
                RemoveTab(tab);
            else if (whole && tab.Content is TableListView list && browser.Owns(new SqlTable(list.Browser, list.Schema.Name, ""), schema))
            {
                list.Stop();
                RemoveTab(tab);
            }
        }
    }

    private async Task DuplicateFileAsync(SqliteBrowser browser)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = Tr("Дублиране в нов файл"), ShowOverwritePrompt = true, DefaultExtension = "db",
            SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(browser.FilePath) + (browser is AccessBrowser ? ".db" : "-copy" + System.IO.Path.GetExtension(browser.FilePath)),
            FileTypeChoices = [new Avalonia.Platform.Storage.FilePickerFileType("SQLite") { Patterns = ["*.db", "*.sqlite", "*.sqlite3", "*.db3"] }]
        });
        if (file is null || Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(file) is not { } path)
            return;
        notice.Text = Tr("Копиране на файла…");
        try
        {
            await browser.DuplicateAsync(path);
            notice.Text = Tr($"Копието е в {path}. Отвори го от „Нова връзка“.");
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            notice.Text = error.Message;
        }
    }

    private async Task RestoreAsync(SqlBrowser browser, string schema)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = Tr("Връщане от .sql файл"),
            FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType("SQL") { Patterns = ["*.sql"] },
                new Avalonia.Platform.Storage.FilePickerFileType(Tr("Всички файлове")) { Patterns = ["*"] }]
        });
        if (files.Count == 0 || Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(files[0]) is not { } path)
            return;
        ShowTransfer(new RestoreWindow(browser, schema, path, ChangeTablesAsync));
    }

    /// <summary>Заключва отворените табове на таблиците, докато се презаписват, и после ги зарежда наново.</summary>
    private async Task ChangeTablesAsync(SqlBrowser browser, string schema, IReadOnlySet<string>? names, Func<Task> change)
    {
        bool Affected(SqlTable table) => browser.Owns(table, schema) && names?.Contains(table.Name) != false;
        var open = tabs.Items.OfType<TabItem>().Where(tab => tab.Content is StructureView view && Affected(view.Table) ||
            liveTabs.Any(item => item.Value == tab && Affected(item.Key))).ToArray();
        foreach (var tab in open)
        {
            if (tab.Content is not (StructureView { HasChanges: true }) && (tab.Content as SqlTableView)?.CanClose() != false)
                continue;
            tabs.SelectedItem = tab;
            throw new InvalidOperationException(Tr($"В таба „{((TabTitle)tab.Tag!).Name}“ има незаписани промени. Първо ги запиши или отмени."));
        }
        if (altering.Any(Affected))
            throw new InvalidOperationException(Tr("Една от таблиците се променя в момента. Изчакай промяната да завърши."));
        var locked = open.Select(tab => (Control)tab.Content!).ToArray();
        foreach (var view in locked)
        {
            view.IsEnabled = false;
            (view as SqlTableView)?.StopCounting();
        }
        try
        {
            await change();
        }
        finally
        {
            foreach (var view in locked)
                view.IsEnabled = true;
            await RefreshDatabaseAsync(browser, schema);
            foreach (var tab in tabs.Items.OfType<TabItem>().ToArray())
            {
                if (tab.Content is StructureView { HasChanges: false } structure && Affected(structure.Table))
                    await structure.LoadAsync();
                else if (tab.Content is SqlTableView view && liveTabs.Any(item => item.Value == tab && Affected(item.Key)) && view.CanClose())
                    await view.RefreshColumnsAsync();
            }
        }
    }

    /// <summary>Обновява след запис от SQL таб. Заявката може да е засегнала всичко във връзката. Табовете с незаписани промени не се пипат.</summary>
    private async Task SqlChangedAsync(SqlBrowser browser, string schema)
    {
        SqlTable? Clean(TabItem tab) => tab.Content switch
        {
            StructureView { HasChanges: false, IsNew: false } view => view.Table,
            SqlTableView view when view.CanClose() => liveTabs.FirstOrDefault(item => item.Value == tab).Key,
            _ => null
        } is { } table && ReferenceEquals(table.Browser.Connection, browser.Connection) ? table : null;

        await RefreshDatabaseAsync(browser, schema, keepSelection: true);
        var open = tabs.Items.OfType<TabItem>().Select(Clean).OfType<SqlTable>().Distinct().ToArray();
        foreach (var group in open.GroupBy(table => (table.Browser, table.Schema)))
        {
            if (group.Key != (browser, schema))
                await RefreshDatabaseAsync(group.Key.Browser, group.Key.Schema, keepSelection: true);
            var busy = tabs.Items.OfType<TabItem>().Where(tab => Clean(tab) is null).Select(tab => (tab.Content as StructureView)?.Table ?? liveTabs.FirstOrDefault(item => item.Value == tab).Key)
                .OfType<SqlTable>().Where(table => ReferenceEquals(table.Browser, group.Key.Browser) && table.Schema == group.Key.Schema).Select(table => table.Name).ToHashSet();
            await CloseDroppedAsync(group.Key.Browser, group.Key.Schema, group.Select(table => table.Name).Where(name => !busy.Contains(name)).ToHashSet(), whole: false);
        }
        foreach (var tab in tabs.Items.OfType<TabItem>().ToArray())
        {
            if (Clean(tab) is null)
                continue;
            if (tab.Content is StructureView structure)
                await structure.LoadAsync();
            else if (tab.Content is SqlTableView view)
                await view.RefreshChangedAsync();
        }
    }

    private static SqlBrowser? BrowserOf(NavigationNode node) =>
        node.Browser ?? node.Users ?? node.Database ?? SchemaOf(node)?.Browser;

    /// <summary>Базата или схемата, в която е избраният ред.</summary>
    private static SqlSchema? SchemaOf(NavigationNode node) => node.SqlSchema ?? node.Group?.Schema ??
        (node.LiveTable is { } table ? new SqlSchema(table.Browser, table.Schema) : node.Routine is { } routine ? new SqlSchema(routine.Browser, routine.Schema) : null);

    /// <summary>Какво показва колоната вдясно за този ред. Null е за примерните таблици в паметта.</summary>
    private InfoTarget? InfoOf(NavigationNode node)
    {
        if (node.Users is { } users && roots.FirstOrDefault(root => ReferenceEquals(root.Browser, users)) is { } owner)
            node = owner;
        if (node.Profile is { } profile)
            return new InfoTarget(node.Label, node.Browser is null ? Tr("Връзка") : Tr("Свързана"), Ui.Icons.Server, node.Browser, Profile: profile);
        if (node.LiveTable is { } table)
            return InfoTarget.Of(table, node.Routine is not null);
        if (node.Routine is { } routine)
            return new InfoTarget(routine.Name, $"{routine.Browser.Name} / {routine.Browser.Title(routine.Schema)}", routine.Kind == RoutineKind.Trigger ? Ui.Icons.Trigger : Ui.Icons.Code, routine.Browser,
                Kind: routine.Kind switch { RoutineKind.View => Tr("Изглед"), RoutineKind.Trigger => Tr("Тригер"), RoutineKind.Procedure => Tr("Процедура"), _ => Tr("Функция") });
        if (node.Database is { } database)
            return new InfoTarget(node.Label, database.Connection.Name, Ui.Icons.Database, database);
        return SchemaOf(node) is { } schema ? InfoTarget.Of(schema) : null;
    }

    private Button[] InfoActions(NavigationNode node)
    {
        List<Button> buttons = [];
        if (node.LiveTable is { } table)
        {
            Add(Tr("Данни"), Ui.Icons.Table, () => OpenLive(table));
            if (node.Routine is null)
                Add(Tr("Структура"), Ui.Icons.Edit, () => OpenStructure(table));
        }
        if (node.Routine is { } routine)
            Add(Tr("Код"), Ui.Icons.Code, () => OpenRoutine(routine));
        return [.. buttons];

        void Add(string label, string icon, Action run)
        {
            var button = Ui.Button(label, icon);
            button.Click += (_, _) => run();
            buttons.Add(button);
        }
    }

    /// <summary>Чете наново избраното в дървото. При връзка обновява и отворените ѝ бази. Нищо не се затваря и изборът остава.</summary>
    private async Task RefreshNodeAsync(NavigationNode node, SqlBrowser browser)
    {
        if (refreshing)
            return;
        refreshing = true;
        var message = notice.Text = Tr($"Обновяване на „{node.Label}“…");
        try
        {
            await RefreshDatabaseAsync(browser, SchemaOf(node)?.Name ?? "", keepSelection: true);
            if (node.Browser is not null)
                foreach (var opened in node.Databases.Where(item => item.Expanded && item.Children is not null).ToArray())
                    await RefreshDatabaseAsync(opened.Database ?? browser, opened.SqlSchema?.Name ?? "", keepSelection: true);
        }
        finally
        {
            refreshing = false;
            refreshInfo?.Invoke();
            // При грешка причината остава на екрана.
            if (notice.Text == message)
                notice.Text = "";
        }
    }

    /// <summary>Показва новата база и новите таблици в дървото.</summary>
    private async Task RefreshDatabaseAsync(SqlBrowser browser, string schema, bool keepSelection = false)
    {
        try
        {
            var databases = (await browser.Connection.DiscoverAsync()).Children ?? [];
            if (roots.FirstOrDefault(root => ReferenceEquals(root.Browser, browser.Connection)) is not { } root)
                return;
            // Връщане и копиране на цяла база вървят през връзката, а таблиците се виждат през самата база.
            if (databases.Any(node => node.Label == schema) && root.Databases.FirstOrDefault(node => node.Label == schema)?.Database is { } inside)
                browser = inside;
            var schemas = root.Databases.FirstOrDefault(node => ReferenceEquals(node.Database, browser)) is { Children: not null }
                ? await browser.SchemaNodesAsync() : null;
            var tables = schemas is null && root.Databases.FirstOrDefault(node => node.Label.Equals(schema, StringComparison.OrdinalIgnoreCase)) is
                { Database: null, Children: not null } listed ? (await browser.ContentsAsync(listed.Label))(listed.Label) : null;
            var focused = tree.IsKeyboardFocusWithin;
            var chosen = tree.SelectedItem as NavigationNode;
            var chosenPath = PathTo(node => node == chosen);
            // Наличните възли остават, за да не се затворят отворените бази.
            root.Children = [.. (root.Children ?? []).Where(node => node.Users is not null),
                .. databases.Select(found => root.Databases.FirstOrDefault(node => node.Label == found.Label) ?? found)];
            // В PostgreSQL отворената база има свои схеми. И техните възли остават.
            if (schemas is not null && root.Databases.FirstOrDefault(node => ReferenceEquals(node.Database, browser)) is { Children: { } known } opened)
                opened.Children = [.. schemas.Select(found =>
                {
                    if (known.FirstOrDefault(node => node.Label == found.Label) is not { } node)
                        return found;
                    node.Refill(found.Children ?? []);
                    return node;
                })];
            else if (tables is not null && root.Databases.FirstOrDefault(node => node.Label.Equals(schema, StringComparison.OrdinalIgnoreCase)) is { } database)
                database.Refill(tables);
            RefreshRows();
            MarkCurrent(reveal: !keepSelection);
            if (keepSelection && chosenPath.Count > 0)
                Reselect(chosenPath, focused);
            if (ListTab()?.Content is IObjectList list && list.Browser == browser &&
                (schemas is not null || list is not TableListView view || view.Schema.Name.Equals(schema, StringComparison.OrdinalIgnoreCase)))
                await list.LoadAsync();
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
        {
            if (error is not OperationCanceledException)
                notice.Text = Tr("Дървото не се обнови: ") + error.Message;
        }
    }

    /// <summary>Връща избора след обновяване. Редовете на таблиците са нови и се намират по име, а на мястото на изчезнал ред се избира горният.</summary>
    private void Reselect(List<NavigationNode> path, bool focus)
    {
        List<NavigationNode> found = [];
        IEnumerable<NavigationNode> level = roots;
        foreach (var old in path)
        {
            if ((level.FirstOrDefault(node => node == old) ?? level.FirstOrDefault(node => node.Label == old.Label && node.Users == old.Users)) is not { } node)
                break;
            found.Add(node);
            level = node.Children ?? [];
        }
        var row = Reveal(found);
        if (focus && !tree.IsKeyboardFocusWithin)
        {
            tree.UpdateLayout();
            (row ?? tree.ContainerFromItem(tree.SelectedItem!) ?? tree).Focus();
        }
    }

    /// <summary>Пита за незаписаните промени във всеки таб на връзката, без SQL текста. False спира действието.</summary>
    private async Task<bool> CloseEditsAsync(SqlBrowser browser)
    {
        foreach (var tab in tabs.Items.OfType<TabItem>().ToArray())
        {
            Func<Task<bool>>? close = tab.Content switch
            {
                SqlTableView view when liveTabs.Any(item => item.Value == tab && ReferenceEquals(item.Key.Browser.Connection, browser)) &&
                    view.Editor is { } editor && (editor.IsSaving || editor.CountChanges() > 0) => editor.CloseAsync,
                SqlQueryView { HasUnsavedRows: true } view when ReferenceEquals(view.Browser.Connection, browser) => view.CloseRowsAsync,
                StructureView { HasChanges: true } view when ReferenceEquals(view.Table.Browser.Connection, browser) => view.CloseAsync,
                RoutineView view when ReferenceEquals(view.Browser.Connection, browser) && (view.HasChanges || view.IsBusy) => view.CloseAsync,
                IUsersView view when ReferenceEquals(view.Browser, browser) && (view.HasChanges || view.IsBusy) => view.CloseAsync,
                _ => null
            };
            if (close is null)
                continue;
            tabs.SelectedItem = tab;
            tabs.UpdateLayout();
            if (!await close())
                return false;
        }
        return true;
    }

    private bool switching;

    /// <summary>Разрешава или забранява записа в отворена връзка. Запазената ѝ настройка не се променя.</summary>
    public async Task SwitchWritesAsync(SqlBrowser browser)
    {
        if (switching)
            return;
        switching = true;
        try
        {
            var allow = !browser.Writable;
            if (allow)
            {
                if (!await Ui.ConfirmAsync(this, Tr("Разрешаване на запис"), Tr($"Да разреша ли записа във връзката „{browser.Name}“? " +
                    $"Ще може да се променя всичко, за което потребителят има права.\n\nВажи, докато затвориш връзката. Запазената ѝ настройка остава същата."), Tr("Разреши запис")))
                    return;
            }
            else
            {
                if (transfers.FirstOrDefault(window => window.IsRunning && window.Uses(browser)) is { } running)
                {
                    running.Activate();
                    notice.Text = Tr($"„{running.Title}“ още не е завършило. Изчакай го или го прекъсни.");
                    return;
                }
                if (altering.Any(table => ReferenceEquals(table.Browser.Connection, browser)))
                {
                    notice.Text = Tr("Една от таблиците се променя в момента. Изчакай промяната да завърши.");
                    return;
                }
                if (tabs.Items.OfType<TabItem>().FirstOrDefault(tab => tab.Content is SqlQueryView { IsWriting: true } view && ReferenceEquals(view.Browser.Connection, browser)) is { } writing)
                {
                    tabs.SelectedItem = writing;
                    notice.Text = Tr($"В {TabNames([writing])} още се записва. Изчакай или го прекъсни.");
                    return;
                }
                if (!await CloseEditsAsync(browser))
                    return;
                // Прозорците за копиране и връщане са отворени с досегашните права.
                foreach (var window in transfers.Where(window => window.Uses(browser)).ToArray())
                    window.Close();
            }
            // Междувременно връзката може да е затворена.
            if (!roots.Any(root => ReferenceEquals(root.Browser, browser)))
                return;
            browser.Writable = allow;
            await ShowWritesAsync(browser);
            notice.Text = allow ? Tr($"Записът в „{browser.Name}“ е разрешен.") : Tr($"Записът в „{browser.Name}“ е забранен.");
        }
        finally
        {
            switching = false;
        }
    }

    /// <summary>Табовете и менютата на връзката се правят наново с новите права. SQL текстът остава.</summary>
    private async Task ShowWritesAsync(SqlBrowser browser)
    {
        var selected = tabs.SelectedItem as TabItem;
        List<Task> reading = [];
        bool Ours(SqlBrowser other) => ReferenceEquals(other.Connection, browser);
        foreach (var tab in tabs.Items.OfType<TabItem>().ToArray())
        {
            switch (tab.Content)
            {
                case SqlTableView view when liveTabs.Any(item => item.Value == tab && Ours(item.Key.Browser)):
                    reading.Add(view.WritesSwitchedAsync());
                    break;
                case SqlQueryView view when Ours(view.Browser):
                    view.ShowContext();
                    break;
                case StructureView view when Ours(view.Table.Browser):
                    var peeking = tab == previewTab;
                    Reopen(tab, view.IsNew ? null : () => ShowStructure(view.Table, peeking));
                    break;
                case RoutineView view when Ours(view.Browser):
                    Reopen(tab, view.Routine is { } routine ? () => OpenRoutine(routine) : null);
                    break;
                case IUsersView view when Ours(view.Browser):
                    Reopen(tab, () => OpenUsers(view.Browser));
                    break;
                case IObjectList list when Ours(list.Browser):
                    list.Stop();
                    Reopen(tab, list is TableListView tables ? () => OpenList(tables.Schema) : () => OpenDatabases(list.Browser));
                    break;
            }
        }
        if (selected is not null && tabs.Items.Contains(selected))
            tabs.SelectedItem = selected;
        // Менютата в дървото също зависят от правото на запис.
        (var template, tree.ItemTemplate) = (tree.ItemTemplate, null);
        tree.ItemTemplate = template;
        showActions?.Invoke();
        refreshInfo?.Invoke();
        FocusTab();
        await Task.WhenAll(reading);

        void Reopen(TabItem tab, Action? open)
        {
            var index = tabs.Items.IndexOf(tab);
            tabs.Items.Remove(tab);
            if (open is null)
                return;
            open();
            var fresh = (TabItem)tabs.SelectedItem!;
            tabs.Items.Remove(fresh);
            tabs.Items.Insert(index, fresh);
            tabs.SelectedItem = fresh;
            if (tab == selected)
                selected = fresh;
        }
    }

    private async Task<bool> CanCloseConnectionAsync(SqlBrowser browser)
    {
        if (SaveInProgress(browser))
            return false;
        if (transfers.FirstOrDefault(window => window.IsRunning && window.Uses(browser)) is { } running)
        {
            running.Activate();
            notice.Text = Tr($"„{running.Title}“ още не е завършило. Изчакай го или го прекъсни.");
            return false;
        }
        if (!await CloseEditsAsync(browser))
            return false;
        foreach (var tab in tabs.Items.OfType<TabItem>().ToArray())
        {
            if (tab.Content is not SqlQueryView { HasUnsavedFile: true } edited || !ReferenceEquals(edited.Browser.Connection, browser))
                continue;
            tabs.SelectedItem = tab;
            tabs.UpdateLayout();
            if (!await edited.CloseFileAsync())
                return false;
        }
        var queries = tabs.Items.OfType<TabItem>().Where(tab => tab.Content is SqlQueryView view && (view.IsWriting || view.File is null && view.HasUnsavedText) && ReferenceEquals(view.Browser.Connection, browser)).ToArray();
        if (queries.Length == 0)
            return true;
        tabs.SelectedItem = queries[0];
        return await Ui.ConfirmAsync(this, Tr("Затваряне на връзката"), (queries.Any(tab => tab.Content is SqlQueryView { IsWriting: true })
            ? Tr($"В {TabNames(queries.Where(tab => tab.Content is SqlQueryView { IsWriting: true }).ToArray())} още се записва. Ако продължиш, записът се прекъсва.")
            : Tr($"SQL текстът в {TabNames(queries)} не е в историята и ще се изгуби.")) + Tr(" Да затворя ли връзката?"), Tr("Затвори"));
    }

    /// <summary>Прекъсва отказано свързване и прибира каквото е останало, след като драйверът спре.</summary>
    private static async Task AbandonAsync(SqlBrowser browser, Task discovery)
    {
        browser.Disconnect();
        try
        {
            await discovery;
        }
        catch (Exception)
        {
            // Потребителят вече се е отказал и причината не е важна.
        }
        browser.Disconnect();
    }

    private void CloseConnection(SqlBrowser browser)
    {
        foreach (var window in transfers.Where(window => window.Uses(browser)).ToArray())
            window.Close();
        foreach (var table in liveTabs.Keys.Where(table => ReferenceEquals(table.Browser.Connection, browser)).ToArray())
        {
            tabs.Items.Remove(liveTabs[table]);
            liveTabs.Remove(table);
        }
        foreach (var tab in tabs.Items.OfType<TabItem>()
            .Where(item => item.Content is SqlQueryView view && ReferenceEquals(view.Browser.Connection, browser)).ToArray())
        {
            ((SqlQueryView)tab.Content!).Stop();
            tabs.Items.Remove(tab);
        }
        foreach (var tab in tabs.Items.OfType<TabItem>()
            .Where(item => item.Content is StructureView view && ReferenceEquals(view.Table.Browser.Connection, browser) ||
                item.Content is RoutineView routine && ReferenceEquals(routine.Browser.Connection, browser) ||
                item.Content is IUsersView users && ReferenceEquals(users.Browser, browser) ||
                item.Content is IObjectList list && ReferenceEquals(list.Browser.Connection, browser)).ToArray())
            tabs.Items.Remove(tab);
        browser.Disconnect();
    }

    /// <summary>Добавя ред за потребителите над базите.</summary>
    private static NavigationNode[] WithUsers(SqlBrowser browser, NavigationNode[] databases) =>
        !browser.HasUsers ? databases : [new NavigationNode(Tr("Потребители"), Users: browser), .. databases];

    private TabItem? UsersTab(SqlBrowser browser) => tabs.Items.OfType<TabItem>()
        .FirstOrDefault(tab => tab.Content is IUsersView view && ReferenceEquals(view.Browser, browser));

    private void OpenUsers(SqlBrowser browser)
    {
        if (UsersTab(browser) is { } open)
        {
            tabs.SelectedItem = open;
            FocusTab();
            return;
        }
        IEnumerable<string> Databases() => roots.FirstOrDefault(root => root.Browser == browser)?.Databases.Select(node => node.Label) ?? [];
        void Remember(string password) => RememberOwnPassword(browser, password);
        IUsersView view = browser is PostgresBrowser postgres ? new RolesView(postgres, Databases, Remember)
            : browser is SqlServerBrowser sqlServer ? new SqlServerUsersView(sqlServer, Databases, Remember)
            : browser is FirebirdBrowser firebird ? new FirebirdUsersView(firebird, Remember) : new UsersView((MySqlBrowser)browser, Databases, Remember);
        TabItem? tab = null;
        tab = CreateClosableTab(Tr("Потребители"), browser.Name, browser.Name, Ui.Icons.User, (Control)view, async () =>
        {
            if (await view.CloseAsync())
                RemoveTab(tab!);
        });
        tabs.Items.Add(tab);
        tabs.SelectedItem = tab;
        FocusTab();
        _ = view.ReloadAsync();
    }

    /// <summary>Обновява запомнената парола, ако има такава, след като е сменена на сървъра.</summary>
    private async void RememberOwnPassword(SqlBrowser browser, string password)
    {
        if (roots.FirstOrDefault(root => root.Browser == browser)?.Profile is not { } profile)
            return;
        try
        {
            if (await PasswordStore.ReadAsync(profile.Id) is not null)
                await PasswordStore.WriteAsync(profile.Id, password);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            notice.Text = Tr($"Паролата е сменена на сървъра, но {(OperatingSystem.IsWindows() ? "Windows" : Tr("ключодържателят"))} не обнови запомнената: ") + error.Message;
        }
    }

    private async void ShowAccess(SqlBrowser browser, string schema, string? table)
    {
        if (UsersTab(browser.Connection) is { Content: IUsersView { HasChanges: true } } changed)
        {
            tabs.SelectedItem = changed;
            ((IUsersView)changed.Content!).WarnUnsaved();
            return;
        }
        // При PostgreSQL и SQL Server през връзката се пита за цяла база, а през самата база за схема или таблица в нея.
        var whole = !browser.HasContainerSchema;
        Window access = browser switch
        {
            PostgresBrowser postgres => new RoleAccessWindow(new RoleAccess((PostgresBrowser)postgres.Connection, whole ? schema : postgres.DatabaseName, whole ? null : schema, table)),
            SqlServerBrowser sqlServer => new RoleAccessWindow(new SqlServerAccess((SqlServerBrowser)sqlServer.Connection, whole ? schema : sqlServer.DatabaseName, whole ? null : schema, table)),
            FirebirdBrowser firebird => new RoleAccessWindow(new FirebirdAccess(firebird, table!)),
            _ => new AccessWindow((MySqlBrowser)browser, schema, table)
        };
        await access.ShowDialog(this);
        // Правата може да са сменени в прозореца.
        if (UsersTab(browser.Connection)?.Content is IUsersView view)
            await view.ReloadAsync(ask: false);
    }

    private async Task CreateDatabaseAsync(SqlBrowser browser)
    {
        var name = "";
        try
        {
            CollationDialog dialog;
            var taken = roots.FirstOrDefault(root => root.Browser == browser)?.Databases.Select(node => node.Label).ToArray();
            if (browser is MySqlBrowser server)
            {
                var collations = await server.CollationsAsync();
                dialog = new CollationDialog(null, await server.NewDatabaseCollationAsync(collations), collations, server.Databases);
            }
            else if (browser is SqlServerBrowser sqlServer)
                dialog = new CollationDialog(null, await sqlServer.NewDatabaseCollationAsync(), await sqlServer.CollationsAsync(), taken,
                    hint: Tr("Подредбата решава как се сравнява и подрежда текстът и коя кодировка ползва varchar. За кирилица във varchar избери " +
                        "Cyrillic_General_100_CI_AS. В nvarchar се побират всички езици при всяка подредба."), names: browser.Structure.Names);
            else
            {
                var encoding = await ((PostgresBrowser)browser).NewDatabaseEncodingAsync();
                dialog = new CollationDialog(null, "", [], taken,
                    hint: Tr($"Кодировката е {encoding}, както е настроен сървърът. ") + (encoding == "UTF8" ? Tr("Побира всички езици.") : Tr("Провери дали побира кирилица.")) +
                        Tr(" Базата започва с празна схема public."), names: browser.Structure.Names);
            }
            if (await dialog.ShowDialog<DatabaseChoice?>(this) is not { } choice)
                return;
            name = choice.Name;
            var plan = browser switch
            {
                PostgresBrowser => PostgresStructure.NewDatabase(name),
                SqlServerBrowser => SqlServerStructure.NewDatabase(name, choice.Collation),
                _ => MySqlStructure.NewDatabase(name, choice.Collation)
            };
            if (!await Ui.ConfirmAsync(this, Tr("Нова база"), Tr($"Да създам ли базата {name} във връзката {browser.Name}?"), Tr("Създай"), plan.Sql + ";"))
                return;
            await (browser switch
            {
                PostgresBrowser postgres => postgres.CreateDatabaseAsync(plan),
                SqlServerBrowser owner => owner.CreateDatabaseAsync(plan),
                _ => ((MySqlBrowser)browser).CreateDatabaseAsync(name, plan)
            });
            await RefreshDatabaseAsync(browser, name);
            // Сървърът под Windows може да запише името с малки букви.
            if (roots.FirstOrDefault(root => ReferenceEquals(root.Browser, browser)) is not { } root ||
                root.Databases.FirstOrDefault(node => browser.Structure.Names.Equals(node.Label, name)) is not { } created)
                return;
            await Expand(root, true);
            await Expand(created, true);
            tree.SelectedItem = created;
            if ((created.SqlSchema ?? created.Children?.FirstOrDefault()?.SqlSchema) is { } schema)
                OpenList(schema);
            notice.Text = Tr($"Базата „{created.Label}“ е създадена.");
        }
        catch (OperationCanceledException)
        {
            notice.Text = Tr("Връзката е затворена.");
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or FormatException)
        {
            notice.Text = name.Length == 0 ? error.Message : Tr($"Базата „{name}“ не е създадена: {error.Message}");
        }
    }

    private async Task CreateSchemaAsync(SqlBrowser browser, NavigationNode database)
    {
        var name = "";
        try
        {
            await Expand(database, true);
            var dialog = new CollationDialog(null, "", [], browser.Databases, true,
                Tr("Схемата е папка за таблици вътре в базата. Една заявка може да ползва таблици от всички схеми."), browser.Structure.Names);
            if (await dialog.ShowDialog<DatabaseChoice?>(this) is not { } choice)
                return;
            name = choice.Name;
            var plan = browser is SqlServerBrowser ? SqlServerStructure.NewSchema(name) : PostgresStructure.NewSchema(name);
            if (!await Ui.ConfirmAsync(this, Tr("Нова схема"), Tr($"Да създам ли схемата {name} в базата {database.Label}?"), Tr("Създай"), plan.Sql + ";"))
                return;
            await (browser is SqlServerBrowser sqlServer ? sqlServer.CreateSchemaAsync(plan) : ((PostgresBrowser)browser).CreateSchemaAsync(plan));
            await RefreshDatabaseAsync(browser, name);
            if (database.Children?.FirstOrDefault(node => browser.Structure.Names.Equals(node.Label, name)) is not { SqlSchema: { } schema } created)
                return;
            tree.SelectedItem = created;
            OpenList(schema);
            notice.Text = Tr($"Схемата „{name}“ е създадена.");
        }
        catch (OperationCanceledException)
        {
            notice.Text = Tr("Връзката е затворена.");
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or FormatException)
        {
            notice.Text = name.Length == 0 ? error.Message : Tr($"Схемата „{name}“ не е създадена: {error.Message}");
        }
    }

    private void CreateTable(SqlSchema schema)
    {
        var browser = schema.Browser;
        TabItem? tab = null;
        var view = new StructureView(new SqlTable(browser, schema.Name, ""), create => create(), async name =>
        {
            var table = new SqlTable(browser, schema.Name, name);
            try
            {
                await RefreshDatabaseAsync(browser, schema.Name);
                // Сървърът под Windows може да запише името с малки букви.
                table = (await browser.TableNodesAsync(schema.Name))[schema.Name].Select(node => node.LiveTable!)
                    .FirstOrDefault(found => browser.Structure.Names.Equals(found.Name, name)) ?? table;
            }
            catch (Exception error) when (error is DbException or InvalidOperationException or OperationCanceledException)
            {
            }
            if (!tabs.Items.Contains(tab))
                return;
            RemoveTab(tab!);
            OpenStructure(table);
            notice.Text = Tr($"Таблицата „{table.Name}“ е създадена.");
        });
        tab = CreateClosableTab(Tr("Нова таблица"), browser.Title(schema.Name), browser.Name, Ui.Icons.Plus, view, async () =>
        {
            if (await view.CloseAsync())
                RemoveTab(tab!);
        });
        tabs.Items.Add(tab);
        tabs.SelectedItem = tab;
    }

    private async Task ChangeDatabaseAsync(SqlSchema schema)
    {
        if (schema.Browser is not MySqlBrowser browser)
            return;
        try
        {
            var current = await browser.DatabaseCollationAsync(schema.Name);
            var dialog = new CollationDialog(schema.Name, current, await browser.CollationsAsync());
            if (await dialog.ShowDialog<DatabaseChoice?>(this) is not { Collation: var chosen } || chosen == current)
                return;
            var plan = MySqlStructure.DatabaseCollation(schema.Name, chosen);
            if (!await Ui.ConfirmAsync(this, Tr("Кодировка на базата"), Tr($"Да сменя ли кодировката на {schema.Name} от {current} на {chosen}? " +
                $"Тя важи само за таблиците, които ще създаваш. Наличните таблици и текстовете в тях остават същите."), Tr("Изпълни"), plan.Sql + ";"))
                return;
            await browser.ChangeDatabaseAsync(plan);
            notice.Text = Tr($"Новите таблици в „{schema.Name}“ ще са с {chosen}.");
        }
        catch (OperationCanceledException)
        {
            notice.Text = Tr("Връзката е затворена.");
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or FormatException)
        {
            notice.Text = Tr($"Кодировката на „{schema.Name}“ не е сменена: {error.Message}");
        }
    }

    private StructureView? StructureOf(SqlTable table) => tabs.Items.OfType<TabItem>()
        .Select(tab => tab.Content).OfType<StructureView>().FirstOrDefault(view => view.Table == table);

    /// <summary>Общият таб за структура, който се сменя при един клик върху друга таблица.</summary>
    private TabItem? previewTab;

    private void OpenStructure(SqlTable table) => ShowStructure(table, preview: false);

    /// <summary>Показва структурата на мястото на предишната, без да мести фокуса от дървото.</summary>
    private void PeekStructure(SqlTable table)
    {
        if (StructureOf(table) is { } existing)
            tabs.SelectedItem = existing.Parent;
        else
            ShowStructure(table, preview: true);
    }

    /// <summary>Табът вече не се сменя с друга таблица.</summary>
    private void KeepPreview()
    {
        if (previewTab?.Tag is TabTitle title)
            title.Text.FontStyle = FontStyle.Normal;
        previewTab = null;
    }

    private void ShowStructure(SqlTable table, bool preview)
    {
        if (StructureOf(table) is { } existing)
        {
            if (!preview && existing.Parent == previewTab)
                KeepPreview();
            tabs.SelectedItem = existing.Parent;
            FocusTab();
            return;
        }
        // Табът с незаписани промени остава, а новата таблица е в нов.
        if (preview && previewTab?.Content is StructureView { HasChanges: true } or StructureView { IsBusy: true })
            KeepPreview();
        var old = preview && previewTab is not null && tabs.Items.Contains(previewTab) ? previewTab : null;
        var view = new StructureView(table, alter => AlterAsync(table, alter));
        TabItem? tab = null;
        tab = CreateClosableTab(Tr($"{table.Name} · структура"), table.Browser.Title(table.Schema), table.Browser.Name, Ui.Icons.Edit, view, async () =>
        {
            if (await view.CloseAsync())
                RemoveTab(tab!);
        });
        if (old?.Content is StructureView before)
            view.Follow(before);
        tabs.Items.Insert(old is null ? tabs.Items.Count : tabs.Items.IndexOf(old), tab);
        tabs.SelectedItem = tab;
        if (!preview)
        {
            FocusTab();
            return;
        }
        if (old is not null)
            tabs.Items.Remove(old);
        previewTab = tab;
        ((TabTitle)tab.Tag!).Text.FontStyle = FontStyle.Italic;
        ToolTip.SetTip(tab, ToolTip.GetTip(tab) + "\n" + Tr("Сменя се със следващата таблица. Двоен клик го задържа."));
        tab.DoubleTapped += (_, _) =>
        {
            if (tab == previewTab)
                KeepPreview();
        };
    }

    /// <summary>Заключва таба с данните, докато сървърът променя колоните, и после го зарежда наново.</summary>
    private async Task AlterAsync(SqlTable table, Func<Task> alter)
    {
        if (liveTabs.TryGetValue(table, out var tab) && !((SqlTableView)tab.Content!).CanClose())
            throw new InvalidOperationException(Tr($"В таба с данните на „{table.Name}“ има незаписани промени. Първо ги запиши или отмени."));
        if (!altering.Add(table))
            throw new InvalidOperationException(Tr("Таблицата вече се променя."));
        var view = tab?.Content as SqlTableView;
        try
        {
            if (view is not null)
            {
                view.IsEnabled = false;
                view.StopCounting();
            }
            await alter();
            if ((tree.SelectedItem as NavigationNode)?.LiveTable == table)
                refreshInfo?.Invoke();
            if (liveTabs.TryGetValue(table, out var current) && ((SqlTableView)current.Content!).CanClose())
                await ((SqlTableView)current.Content!).RefreshColumnsAsync();
        }
        finally
        {
            altering.Remove(table);
            if (view is not null)
                view.IsEnabled = true;
        }
    }

    private void OpenRoutine(SqlRoutine routine)
    {
        if (tabs.Items.OfType<TabItem>().FirstOrDefault(item => item.Content is RoutineView view && view.Routine == routine) is { } existing)
        {
            tabs.SelectedItem = existing;
            FocusTab();
            return;
        }
        ShowRoutine(new RoutineView(routine.Browser, routine.Schema, routine.Kind, routine, (_, saved) => RoutineChangedAsync(saved), called => ShowTransfer(new CallWindow(called))),
            routine.Kind == RoutineKind.View ? Tr($"{routine.Name} · код") : routine.Name);
    }

    private void CreateRoutine(SqlSchema place, RoutineKind kind) => ShowRoutine(new RoutineView(place.Browser, place.Name, kind, null, async (view, saved) =>
    {
        await RoutineChangedAsync(saved);
        if (tabs.Items.OfType<TabItem>().FirstOrDefault(item => item.Content == view) is not { } tab)
            return;
        RemoveTab(tab);
        OpenRoutine(saved);
        notice.Text = Tr($"„{saved.Name}“: създаването е готово.");
    }), kind switch { RoutineKind.View => Tr("Нов изглед"), RoutineKind.Trigger => Tr("Нов тригер"), RoutineKind.Procedure => Tr("Нова процедура"), _ => Tr("Нова функция") });

    private void ShowRoutine(RoutineView view, string title)
    {
        TabItem? tab = null;
        tab = CreateClosableTab(title, view.Browser.Title(view.Schema), view.Browser.Name, SqlRoutine.Icon(view.Kind), view, async () =>
        {
            if (await view.CloseAsync())
                RemoveTab(tab!);
        });
        tabs.Items.Add(tab);
        tabs.SelectedItem = tab;
        FocusTab();
    }

    /// <summary>Показва промяната в дървото и чете наново отворените данни на изгледа.</summary>
    private async Task RoutineChangedAsync(SqlRoutine routine)
    {
        await RefreshDatabaseAsync(routine.Browser, routine.Schema, keepSelection: true);
        if (routine.Kind == RoutineKind.View && liveTabs.FirstOrDefault(item => routine.Browser.Owns(item.Key, routine.Schema) && item.Key.Name == routine.Name).Value is { Content: SqlTableView data } && data.CanClose())
            await data.RefreshColumnsAsync();
    }

    private async Task DropRoutineAsync(SqlRoutine routine)
    {
        var browser = routine.Browser;
        if (!browser.AllowWrites)
        {
            notice.Text = browser.NoWrites;
            return;
        }
        if (tabs.Items.OfType<TabItem>().FirstOrDefault(tab => tab.Content is RoutineView view && view.Routine == routine &&
            (view.HasChanges || view.IsBusy)) is { Content: RoutineView editing } dirty)
        {
            tabs.SelectedItem = dirty;
            editing.WarnUnsaved();
            return;
        }
        try
        {
            var code = await browser.RoutineCodeAsync(routine);
            var plan = browser.PlanDropRoutine(routine, code);
            if (!await Ui.ConfirmAsync(this, Tr("Изтриване"), Tr($"Да изтрия ли {SqlRoutine.Word(routine.Kind)} {routine.Name}{(routine.Table.Length > 0 ? Tr($" на {routine.Table}") : "")} от „{browser.Title(routine.Schema)}“ във връзката {browser.Name}? ") +
                (code.Sql.Length > 0 ? Tr("Кодът ще остане в историята на заявките (Ctrl+H в SQL таб). Дадените права се губят.") : Tr("Кодът не може да се прочете и няма да може да се върне.")), Tr("Изтрий"), browser.Script(plan.Statements)))
                return;
            if (code.Sql.Length > 0 && await QueryHistory.AddAsync(new HistoryEntry(DateTime.UtcNow, browser.Name, routine.Schema, code.Sql, 0, false)) is { } problem)
                throw new InvalidOperationException(problem + Tr(" Нищо не е изтрито."));
            await browser.RunRoutineAsync(plan, default);
            foreach (var tab in tabs.Items.OfType<TabItem>().Where(item => item.Content is RoutineView { HasChanges: false, IsBusy: false } view && view.Routine == routine).ToArray())
                RemoveTab(tab);
            await RefreshDatabaseAsync(browser, routine.Schema, keepSelection: true);
            notice.Text = Tr($"„{routine.Name}“: изтриването е готово.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is DbException or InvalidOperationException)
        {
            notice.Text = Tr($"„{routine.Name}“ не е изтрито: {error.Message}");
        }
    }

    private void OpenQuery(SqlSchema schema, SqlTextFile? file = null)
    {
        var (browser, name) = (schema.Browser, schema.Browser.QuerySchema(schema.Name));
        schema = schema with { Name = name };
        var view = new SqlQueryView(browser, name, () => SqlChangedAsync(browser, name))
        {
            ShowOpened = path =>
            {
                if (tabs.Items.OfType<TabItem>().FirstOrDefault(item => item.Content is SqlQueryView { File: { } opened } && opened.Is(path)) is not { } existing)
                    return false;
                tabs.SelectedItem = existing;
                FocusTab();
                return true;
            },
            OpenInNew = opened => OpenQuery(schema, opened)
        };
        TabItem? tab = null;
        tab = CreateClosableTab($"SQL {nextQueryNumber++}", schema.Browser.Title(schema.Name), schema.Browser.Name, Ui.Icons.Run, view, async () =>
        {
            if (!await view.CloseAsync())
                return;
            view.Stop();
            RemoveTab(tab!);
        });
        view.FileChanged += () =>
        {
            if (view.File is not { } shown)
                return;
            tab.Tag = (TabTitle)tab.Tag! with { Name = shown.Name + (view.HasUnsavedFile ? " *" : "") };
            ToolTip.SetTip(tab, $"{browser.Name} / {browser.Title(name)}\n{shown.Path}");
            RefreshTitles();
        };
        if (file is not null)
            view.Show(file);
        tabs.Items.Add(tab);
        tabs.SelectedItem = tab;
        Avalonia.Threading.Dispatcher.UIThread.Post(view.FocusEditor);
    }

    private TabItem CreateClosableTab(string name, string database, string connection, string icon, Control view, Func<Task> onClose)
    {
        var close = Ui.IconButton(Ui.Icons.Close, Tr("Затвори таба"), 11);
        ToolTip.SetTip(close, Tr("Затвори таба · Ctrl+W, Ctrl+F4 или среден бутон"));
        close.MinHeight = 22;
        close.Padding = new Thickness(5, 0);
        var text = Ui.Text(name);
        var tab = Ui.Tab(Ui.Row(Ui.Icon(icon), text, close), view);
        tab.Tag = new TabTitle(name, database, text, onClose);
        ToolTip.SetTip(tab, $"{connection} / {database} / {name}");
        // И кръстчето на фонов таб минава през избора му, за да има прозорец за въпроса.
        close.Click += async (_, _) => await CloseTabsAsync([tab]);
        tab.PointerReleased += async (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Middle || !new Rect(tab.Bounds.Size).Contains(e.GetPosition(tab)))
                return;
            e.Handled = true;
            await CloseTabsAsync([tab]);
        };
        var only = new MenuItem { Header = Tr("Затвори"), InputGesture = new KeyGesture(Key.W, KeyModifiers.Control) };
        only.Click += async (_, _) => await CloseTabsAsync([tab]);
        var others = new MenuItem { Header = Tr("Затвори останалите") };
        others.Click += async (_, _) => await CloseTabsAsync([.. tabs.Items.OfType<TabItem>().Where(item => item != tab)], tab);
        var right = new MenuItem { Header = Tr("Затвори всички вдясно") };
        right.Click += async (_, _) => await CloseTabsAsync([.. tabs.Items.OfType<TabItem>().Skip(tabs.Items.IndexOf(tab) + 1)], tab);
        var menu = new ContextMenu { Items = { only, others, right } };
        menu.Opening += (_, _) =>
        {
            others.IsEnabled = tabs.Items.Count > 1;
            right.IsEnabled = tabs.Items.IndexOf(tab) < tabs.Items.Count - 1;
        };
        tab.ContextMenu = menu;
        return tab;
    }

    private bool closingTabs;

    /// <summary>Затваря табовете един по един. Отказът за незаписан таб спира и останалите.</summary>
    /// <param name="keep">Табът, който остава отворен и избран.</param>
    private async Task CloseTabsAsync(TabItem[] closing, TabItem? keep = null)
    {
        if (closingTabs)
            return;
        closingTabs = true;
        try
        {
            // Иначе всеки следващ таб би се показвал и зареждал, преди да се затвори.
            if (keep is not null && closing.Contains(tabs.SelectedItem))
                tabs.SelectedItem = keep;
            foreach (var tab in closing)
            {
                if (!tabs.Items.Contains(tab) || tab.Tag is not TabTitle title)
                    continue;
                var asks = IsUnsaved(tab);
                if (asks)
                {
                    // Въпросът се отнася за видимия таб.
                    tabs.SelectedItem = tab;
                    tabs.UpdateLayout();
                }
                await title.Close();
                if (tabs.Items.Contains(tab))
                {
                    // Причината е в самия таб.
                    tabs.SelectedItem = tab;
                    return;
                }
                if (asks && keep is not null && tabs.Items.Contains(keep))
                    tabs.SelectedItem = keep;
            }
        }
        finally
        {
            closingTabs = false;
        }
    }

    // Базата се вижда в таба само когато два таба са с еднакво име.
    private void RefreshTitles()
    {
        var titles = tabs.Items.OfType<TabItem>().Select(tab => tab.Tag).OfType<TabTitle>().ToArray();
        foreach (var title in titles)
            title.Text.Text = titles.Count(other => other.Name == title.Name) > 1
                ? $"{title.Name} · {title.Database}" : title.Name;
    }

    private void RemoveTab(TabItem tab)
    {
        var index = tabs.Items.IndexOf(tab);
        var selected = ReferenceEquals(tabs.SelectedItem, tab);
        tabs.Items.Remove(tab);
        if (tab == previewTab)
            previewTab = null;
        if (selected && tabs.Items.Count > 0)
            tabs.SelectedIndex = Math.Min(index, tabs.Items.Count - 1);
        if (!selected)
            return;
        // Клавишите продължават в таба, който се вижда след затварянето.
        FocusTab();
    }

    /// <summary>Мести фокуса в активния таб, за да работят веднага клавишите му.</summary>
    private void FocusTab() =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            switch ((tabs.SelectedItem as TabItem)?.Content)
            {
                case SqlQueryView query: query.FocusEditor(); break;
                case RoutineView routine: routine.FocusEditor(); break;
                case SqlTableView live: live.FocusGrid(); break;
                case TableEditor demo: demo.FocusGrid(); break;
                case IObjectList list: list.FocusList(); break;
                case StructureView or IUsersView:
                    var view = (Control)((TabItem)tabs.SelectedItem!).Content!;
                    (view.Focusable, view.IsTabStop) = (true, false);
                    view.Focus();
                    break;
            }
        });

    private Task RefreshAsync(object content) => content switch
    {
        SqlTableView live => live.ReloadAsync(),
        StructureView structure => structure.ReloadAsync(),
        RoutineView routine => routine.ReloadAsync(),
        IUsersView users => users.ReloadAsync(),
        SqlQueryView query => query.RunAsync(),
        ConnectionView view => RefreshConnectionAsync(view),
        // Заедно със списъка се обновява и дървото.
        IObjectList list => RefreshDatabaseAsync(list.Browser, (list as TableListView)?.Schema.Name ?? ""),
        _ => Task.CompletedTask
    };

    private async Task RefreshConnectionAsync(ConnectionView view)
    {
        if (!await view.ReloadServerAsync())
            await RefreshDatabaseAsync(view.Browser, "");
    }

    private void OpenLive(SqlTable table)
    {
        if (!liveTabs.TryGetValue(table, out var item))
        {
            var view = new SqlTableView(table);
            item = CreateClosableTab(table.Name, table.Browser.Title(table.Schema), table.Browser.Name, Ui.Icons.Table, view, async () =>
            {
                if (await view.CloseAsync() && liveTabs.Remove(table, out var closed))
                    RemoveTab(closed);
            });
            liveTabs.Add(table, item);
            tabs.Items.Add(item);
        }
        tabs.SelectedItem = item;
        FocusTab();
    }

    private async Task ChangeEngineAsync(SqlTable table)
    {
        if (table.Browser is not MySqlBrowser browser || !altering.Add(table))
            return;
        SqlTableView? view = null;
        try
        {
            var change = await browser.PlanEngineChangeAsync(table);
            if (liveTabs.TryGetValue(table, out var tab))
            {
                view = (SqlTableView)tab.Content!;
                if (!view.CanClose())
                {
                    tabs.SelectedItem = tab;
                    return;
                }
            }
            if (!await Ui.ConfirmAsync(this, Tr("Смяна на типа"), change.Question, Tr($"Смени на {change.To}"), change.Sql + ";"))
                return;

            if (view is not null)
            {
                view.IsEnabled = false;
                // Броенето държи таблицата заета и би спряло промяната.
                view.StopCounting();
            }
            notice.Text = Tr($"„{table.Name}“ се променя на {change.To}…");
            await browser.ChangeEngineAsync(table, change);
            notice.Text = Tr($"„{table.Name}“ вече е {change.To}.");
            // Табът може да е отворен, докато сървърът е работил.
            if (liveTabs.TryGetValue(table, out var current) && ((SqlTableView)current.Content!).CanClose())
                await ((SqlTableView)current.Content!).RefreshAccessAsync();
            if (StructureOf(table) is { HasChanges: false } structure)
                await structure.LoadAsync();
        }
        catch (OperationCanceledException)
        {
            notice.Text = Tr($"Връзката е затворена. Провери типа на „{table.Name}“ при следващото свързване.");
        }
        catch (Exception error) when (error is DbException or InvalidOperationException)
        {
            notice.Text = Tr($"Типът на „{table.Name}“ не е сменен: {error.Message}");
        }
        finally
        {
            altering.Remove(table);
            if (view is not null)
                view.IsEnabled = true;
        }
    }

    private void Open(DemoTable table, bool focus = false)
    {
        if (!openTabs.TryGetValue(table, out var item))
        {
            var view = new TableEditor(table);
            item = CreateClosableTab(table.Name, table.Database, table.Connection, Ui.Icons.Table, view, async () =>
            {
                if (await view.CloseAsync() && openTabs.Remove(table, out var closed))
                    RemoveTab(closed);
            });
            openTabs.Add(table, item);
            tabs.Items.Add(item);
        }

        tabs.SelectedItem = item;
        if (focus)
            Avalonia.Threading.Dispatcher.UIThread.Post(((TableEditor)item.Content!).FocusGrid);
    }
}
