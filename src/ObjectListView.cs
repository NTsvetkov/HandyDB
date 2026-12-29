using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace HandyDb;

/// <summary>Order е стойността за подреждане. Числата са вдясно и започват от най-голямото.</summary>
internal sealed record ListColumn<T>(string Title, string Width, Func<T, string> Text, Func<T, IComparable> Order, bool Number = false);

/// <summary>Списък с бази или таблици. В програмата е отворен само един.</summary>
internal interface IObjectList
{
    SqlBrowser Browser { get; }
    Task LoadAsync();
    /// <summary>Обновяване от бутона и F5. Чете и промените в дървото.</summary>
    Func<Task>? Refresh { get; set; }
    void FocusList();
    void Stop();
}

/// <summary>Общото за списъците вдясно: колони с подреждане, търсене по име и ред за състоянието.</summary>
internal abstract class ObjectListView<T> : UserControl, IObjectList, ISearches where T : class
{
    private readonly AvaloniaList<T> shown = [];
    private readonly TextBox search;
    private readonly ListColumn<T>[] columns;
    private readonly Button[] headers;
    private readonly string icon;
    private int sort;
    private bool descending;
    private CancellationTokenSource? loading;
    private readonly LateFocus late;

    public abstract SqlBrowser Browser { get; }
    protected ListBox List { get; }
    protected TextBlock Status { get; } = Ui.MutedText("");
    protected WrapPanel Tools { get; }
    protected IReadOnlyList<T> All { get; set; } = [];
    protected IReadOnlyList<T> Shown => shown;
    /// <summary>Търсенето гледа всички колони, а не само името.</summary>
    protected virtual bool SearchesAll => false;

    public void Find()
    {
        search.Focus();
        search.SelectAll();
    }

    protected ObjectListView(string searchHint, string hint, string path, SqlBrowser browser, string icon, SelectionMode selection, params ListColumn<T>[] columns)
    {
        this.columns = columns;
        this.icon = icon;
        late = new LateFocus(this);
        List = new ListBox
        {
            ItemsSource = shown, SelectionMode = selection, Background = Brushes.Transparent, Padding = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<T>((item, _) => item is null ? null : Row(item), false)
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);
        List.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(PaddingProperty, new Thickness(10, 0)),
                new Setter(MinHeightProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Ui.RowHeight))
            }
        });

        var reload = Ui.Button(Tr("Обнови"), Ui.Icons.Refresh, tip: "F5");
        reload.Click += async (_, _) => await (Refresh ?? LoadAsync)();
        search = new TextBox { PlaceholderText = searchHint, Width = 220 };
        ToolTip.SetTip(search, "Ctrl+F");
        search.TextChanged += (_, _) => Show();
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            search.Text = "";
            e.Handled = true;
        };
        Tools = Ui.Tools(reload, search);
        var toolbar = Ui.Toolbar(Tools, Ui.Context(path, Ui.WriteChip(browser)));
        var help = Ui.MutedText(hint);
        help.TextTrimming = TextTrimming.CharacterEllipsis;
        var bottom = Ui.StatusBar(help, Status);

        headers = columns.Select((column, index) =>
        {
            var button = new Button
            {
                Classes = { "header", "flat" }, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), FontWeight = FontWeight.SemiBold,
                HorizontalContentAlignment = column.Number ? HorizontalAlignment.Right : HorizontalAlignment.Left
            };
            button.Click += (_, _) =>
            {
                (sort, descending) = (index, sort == index ? !descending : column.Number);
                Show();
            };
            Grid.SetColumn(button, index);
            return button;
        }).ToArray();
        var header = new Grid { ColumnDefinitions = Widths(), ColumnSpacing = 10, Height = 26, Margin = new Thickness(10, 0) };
        header.Children.AddRange(headers);
        var headerBorder = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BorderBrushProperty, Ui.Line);

        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(headerBorder, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Children = { toolbar, headerBorder, bottom, List } };

        List.SelectionChanged += (_, _) => ShowStatus();
        List.DoubleTapped += (_, e) =>
        {
            if (ItemAt(e.Source) is not null)
                OpenSelected();
        };
        List.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
                return;
            e.Handled = true;
            OpenSelected();
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Чете списъка на части и обновява All. Извиква Show, когато има какво да се види по-рано.</summary>
    protected abstract Task ReadAsync(CancellationToken token);
    protected abstract string Describe(T[] selected);
    /// <summary>Подсказка за реда. Празна, когато всичко се вижда в колоните.</summary>
    protected virtual string Tip(T item) => "";
    protected abstract void Open(T item);

    /// <summary>Бутон след „Обнови“, който работи само при разрешен запис.</summary>
    protected void AddCreate(string label, Action create)
    {
        var button = Ui.Button(label + "…", Ui.Icons.Plus);
        button.Click += (_, _) => create();
        Ui.RequireWrites(button, Browser);
        Tools.Children.Insert(1, button);
    }

    /// <summary>Менюто се прави при всяко отваряне според избраното.</summary>
    protected void AddMenu(Func<T[], IReadOnlyList<Control>> items)
    {
        var menu = List.ContextMenu = new ContextMenu();
        menu.Opening += (_, e) =>
        {
            menu.Items.Clear();
            foreach (var item in items(Selected()))
                menu.Items.Add(item);
            e.Cancel = menu.Items.Count == 0;
        };
    }

    /// <summary>Клавиш Delete за избраното. Самото изтриване се потвърждава в отделен прозорец.</summary>
    protected void AddDrop(Action<T[]> drop)
    {
        List.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Delete || e.KeyModifiers != KeyModifiers.None)
                return;
            e.Handled = true;
            if (Selected() is { Length: > 0 } selected)
                drop(selected);
        };
    }

    public void Stop() => loading?.Cancel();

    public Func<Task>? Refresh { get; set; }

    public void FocusList()
    {
        if (shown.Count == 0)
        {
            late.Request();
            return;
        }
        if (List.SelectedIndex < 0)
            List.SelectedIndex = 0;
        List.UpdateLayout();
        List.ScrollIntoView(List.SelectedIndex);
        (List.ContainerFromIndex(List.SelectedIndex) ?? List).Focus();
    }

    public Task LoadAsync() => RunAsync(ReadAsync);

    /// <summary>Прекъсва предишното четене и започва новото.</summary>
    protected async Task RunAsync(Func<CancellationToken, Task> read)
    {
        loading?.Cancel();
        using var source = loading = new CancellationTokenSource();
        string? problem = null;
        try
        {
            await read(source.Token);
        }
        catch (Exception) when (loading != source)
        {
            return;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException)
        {
            problem = Tr("Списъкът не се зареди докрай: ") + error.Message;
        }
        finally
        {
            if (loading == source)
                loading = null;
        }
        Show();
        if (problem is not null)
            Status.Text = problem;
    }

    protected void Show()
    {
        for (var index = 0; index < headers.Length; index++)
            headers[index].Content = columns[index].Title + (index != sort ? "" : descending ? " ↓" : " ↑");
        var text = search.Text?.Trim() ?? "";
        var found = All.Where(item => (SearchesAll ? columns : columns.Take(1)).Any(column => column.Text(item).Contains(text, StringComparison.CurrentCultureIgnoreCase)));
        var order = columns[sort].Order;
        var ordered = (descending ? found.OrderByDescending(order) : found.OrderBy(order)).ThenBy(columns[0].Text).ToArray();
        // Изборът се пази по име, защото след обновяване редовете са нови.
        var selected = Selected().Select(columns[0].Text).ToHashSet();
        // Старите редове изчезват заедно с фокуса си.
        var focused = List.IsKeyboardFocusWithin;
        shown.Clear();
        shown.AddRange(ordered);
        for (var index = 0; index < ordered.Length; index++)
            if (selected.Contains(columns[0].Text(ordered[index])))
                List.Selection.Select(index);
        ShowStatus();
        if (focused || shown.Count > 0 && late.Take())
            FocusList();
    }

    private void ShowStatus() => Status.Text = Describe(Selected());

    // При SelectionMode.Single колекцията SelectedItems е празна.
    protected T[] Selected() => List.Selection.SelectedItems.OfType<T>().ToArray();

    protected void OpenSelected()
    {
        if (Selected() is [var item])
            Open(item);
    }

    protected static T? ItemAt(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as T;

    private ColumnDefinitions Widths() => new(string.Join(',', columns.Select(column => column.Width)));

    private Grid Row(T item)
    {
        var row = new Grid { ColumnDefinitions = Widths(), ColumnSpacing = 10, Background = Brushes.Transparent };
        for (var index = 0; index < columns.Length; index++)
        {
            var text = Ui.Text(columns[index].Text(item));
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            if (columns[index].Number)
                text.HorizontalAlignment = HorizontalAlignment.Right;
            Control cell = text;
            if (index == 0)
            {
                var symbol = Ui.Icon(icon).Use(TextBlock.ForegroundProperty, Ui.Muted);
                symbol.Margin = new Thickness(0, 0, 6, 0);
                cell = new DockPanel { Children = { symbol, text } };
            }
            else
                text.Use(TextBlock.ForegroundProperty, Ui.Muted);
            Grid.SetColumn(cell, index);
            row.Children.Add(cell);
        }
        if (Tip(item) is { Length: > 0 } tip)
            ToolTip.SetTip(row, tip);
        return row;
    }
}
