using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace HandyDb;

/// <summary>Табът на една връзка: базите, променливите и процесите на сървъра.</summary>
internal sealed class ConnectionView : UserControl, IObjectList, ISearches
{
    private readonly DatabaseListView databases;
    private readonly TabControl sections = Ui.Tabs(null, results: true);
    private readonly HashSet<IObjectList> read = [];

    public SqlBrowser Browser => databases.Browser;

    public ConnectionView(DatabaseListView databases)
    {
        this.databases = databases;
        if (!Browser.HasProcesses)
        {
            Content = databases;
            return;
        }
        sections.Items.Add(Ui.Tab(Tr("Бази"), databases, result: true));
        sections.Items.Add(Ui.Tab(Tr("Променливи"), new VariableListView(Browser), result: true));
        sections.Items.Add(Ui.Tab(Tr("Процеси"), new ProcessListView(Browser), result: true));
        sections.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, sections) || Shown == databases)
                return;
            // Процесите се сменят непрекъснато, затова се четат при всяко показване.
            if (read.Add(Shown) || Shown is ProcessListView)
                _ = Shown.LoadAsync();
        };
        Content = sections;
    }

    private IObjectList Shown => (sections.SelectedItem as TabItem)?.Content as IObjectList ?? databases;

    /// <summary>Показва базите, когато връзката се отваря от дървото.</summary>
    public void ShowDatabases() => sections.SelectedIndex = Browser.HasProcesses ? 0 : -1;

    /// <summary>Обновява променливите или процесите. False, когато се виждат базите, защото с тях се обновява и дървото.</summary>
    public async Task<bool> ReloadServerAsync()
    {
        if (Shown == databases)
            return false;
        await Shown.LoadAsync();
        return true;
    }

    public Task LoadAsync() => databases.LoadAsync();

    public Func<Task>? Refresh { get => databases.Refresh; set => databases.Refresh = value; }

    public void FocusList() => Shown.FocusList();

    public void Find() => (Shown as ISearches)?.Find();

    public void Stop()
    {
        foreach (var list in read)
            list.Stop();
        databases.Stop();
    }
}

/// <summary>Списък само за четене, от който се копира.</summary>
internal abstract class ServerListView<T> : ObjectListView<T> where T : class
{
    public override SqlBrowser Browser { get; }

    protected ServerListView(string searchHint, string hint, SqlBrowser browser, string icon, params ListColumn<T>[] columns)
        : base(searchHint, hint, browser.Name, browser, icon, SelectionMode.Multiple, columns)
    {
        Browser = browser;
        List.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control)
                return;
            e.Handled = true;
            Copy(string.Join(Environment.NewLine, Selected().Select(Line)));
        }, RoutingStrategies.Tunnel);
    }

    protected override bool SearchesAll => true;

    /// <summary>Редът, както се копира.</summary>
    protected abstract string Line(T item);

    protected override void Open(T item)
    {
    }

    protected MenuItem CopyItem(string label, string text, KeyGesture? keys = null)
    {
        var item = new MenuItem { Header = label, InputGesture = keys, IsEnabled = text.Length > 0 };
        item.Click += (_, _) => Copy(text);
        return item;
    }

    protected MenuItem CopyRows(T[] items) => CopyItem(Tr("Копирай"), string.Join(Environment.NewLine, items.Select(Line)), new KeyGesture(Key.C, KeyModifiers.Control));

    private async void Copy(string text)
    {
        if (text.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }
}

internal sealed class VariableListView : ServerListView<ServerVariable>
{
    public VariableListView(SqlBrowser browser)
        : base(Tr("Търси променлива"), Tr("Сесията е връзката на Handy DB · Ctrl+C копира избраните"), browser, Ui.Icons.Settings, Columns(browser)) =>
        AddMenu(items => items.Length == 0 ? [] : [CopyRows(items)]);

    private static ListColumn<ServerVariable>[] Columns(SqlBrowser browser)
    {
        ListColumn<ServerVariable>[] columns = [
            new(Tr("Име"), "2*", item => item.Name, item => item.Name),
            new(Tr("Глобална"), "2*", item => item.Global ?? "", item => item.Global ?? ""),
            new(Tr("За сесията"), "2*", item => item.Session ?? "", item => item.Session ?? "")];
        return browser.VariablesHaveAbout ? [.. columns, new(Tr("Описание"), "3*", item => item.About, item => item.About)] : columns;
    }

    protected override async Task ReadAsync(CancellationToken token)
    {
        Status.Text = Tr("Зареждане…");
        var read = await Browser.VariablesAsync(token);
        token.ThrowIfCancellationRequested();
        All = read;
    }

    protected override string Line(ServerVariable item) => string.Join('\t', item.Name, item.Global, item.Session);

    protected override string Tip(ServerVariable item) =>
        string.Join("\n", new[] { item.Name, Tr("Глобална") + ": " + (item.Global ?? "—"), Tr("За сесията") + ": " + (item.Session ?? "—"), item.About }.Where(line => line.Length > 0));

    protected override string Describe(ServerVariable[] selected) => Tr($"Променливи: {Shown.Count:N0}") +
        (All.Count > 0 && All.All(item => item.Global is null) ? " · " + Tr("потребителят няма право за глобалните") : "");
}

internal sealed class ProcessListView : ServerListView<ServerProcess>
{
    public ProcessListView(SqlBrowser browser)
        : base(Tr("Търси процес"), Tr("F5 чете наново · задръж мишката върху ред за цялата заявка"), browser, Ui.Icons.Plug, Columns(browser)) =>
        AddMenu(items => items.Length == 0 ? [] : [CopyRows(items), CopyItem(Tr("Копирай заявката"), string.Join(";" + Environment.NewLine, items.Select(item => item.Sql).Where(sql => sql.Length > 0)))]);

    private static ListColumn<ServerProcess>[] Columns(SqlBrowser browser)
    {
        List<ListColumn<ServerProcess>> columns = [
            new("ID", "100", item => item.Id.ToString(), item => item.Id),
            new(Tr("Потребител"), "2*", item => item.User, item => item.User),
            new(Tr("Хост"), "2*", item => item.Host, item => item.Host),
            new(Tr("Програма"), "2*", item => item.Program, item => item.Program),
            new(Tr("База"), "2*", item => item.Database, item => item.Database),
            new(Tr("Състояние"), "2*", item => item.State, item => item.State),
            new(Tr("Време"), "90", item => item.Seconds is { } seconds ? Time(seconds) : "", item => item.Seconds ?? -1, Number: true),
            new(Tr("Заявка"), "4*", item => OneLine(item.Sql), item => item.Sql)];
        if (!browser.ProcessesHaveProgram)
            columns.RemoveAt(3);
        return [.. columns];
    }

    internal static string Time(long seconds) => seconds < 86400 ? TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss") : Tr($"{seconds / 86400:N0} дни");

    private static string OneLine(string sql) => string.Join(' ', (sql.Length > 300 ? sql[..300] : sql).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    protected override async Task ReadAsync(CancellationToken token)
    {
        Status.Text = Tr("Зареждане…");
        var read = await Browser.ProcessesAsync(token);
        token.ThrowIfCancellationRequested();
        All = read;
    }

    protected override string Line(ServerProcess item) =>
        string.Join('\t', item.Id, item.User, item.Host, item.Program, item.Database, item.State, item.Seconds, OneLine(item.Sql));

    protected override string Tip(ServerProcess item) => item.Sql.Length > 2000 ? item.Sql[..2000] + "…" : item.Sql;

    protected override string Describe(ServerProcess[] selected) => Tr($"Процеси: {Shown.Count:N0}");
}
