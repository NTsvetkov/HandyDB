using Avalonia.Input.Platform;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace HandyDb;

internal sealed partial class TableEditor : UserControl, ISaves
{
    private readonly record struct Cell(int Row, int Column);

    private readonly DemoTable table;
    private readonly ListBox grid;
    private readonly ObservableCollection<DemoRow> pageRows = [];
    private readonly Button previous = Ui.IconButton(Ui.Icons.Previous, Tr("Предишна страница · Ctrl+←"));
    private readonly Button next = Ui.IconButton(Ui.Icons.Next, Tr("Следваща страница · Ctrl+→"));
    private readonly TextBlock pageInfo = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button[] sortHeaders;
    private int pageIndex;
    private int pageSize = 1000;
    private int sortColumn;
    private bool descending;
    private readonly TextBlock status;
    private readonly ScrollViewer headerScroll;
    private readonly Grid headerColumns;
    private readonly double[] widths;
    private bool measured;
    private readonly CheckBox reject = new() { Content = Tr("Симулиран отказ при запис") };
    private Cell current = new(0, 1);
    private Cell anchor = new(0, 1);
    private Cell? editing;
    private string buffer = "";
    private bool wholeRows;
    private bool dragging;
    private Point dragPoint;
    private readonly DispatcherTimer dragScroll = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Func<DemoRow[], Task<bool>>? saveLive;
    private readonly Func<DemoRow[], Task<bool>>? deleteLive;
    private readonly Func<int, Task>? sortLive;
    private readonly Func<int, Task<bool>>? pageLive;
    private readonly bool[] primary;
    private readonly bool readOnly;
    // Резултат от заявка: редовете се променят и изтриват, но нови се добавят само в самата таблица.
    private readonly bool fixedRows;
    private bool Sortable => sortLive is not null || !readOnly && saveLive is null;
    private readonly Func<RowBatch, Task<bool>>? commitLive;
    private readonly TextBlock saveLabel = Ui.Text(Tr("Запиши"));
    private readonly Button discard = Ui.Button(Tr("Откажи всички"), tip: Tr("Връща всички редове, както са в базата"));
    private bool saving;
    public bool IsSaving => saving;
    private bool wholeColumns;
    private bool picking;
    private bool editingLongText;
    private long liveOffset;

    /// <summary>Промените чакат, докато се запишат всички заедно. Иначе всеки ред се записва при преместване.</summary>
    public bool Collecting { get; private set; }

    /// <summary>Може ли изобщо да се събират промени. Само за четене и при таблици без транзакции не може.</summary>
    public bool CanCollect => commitLive is not null;

    /// <summary>Прави INSERT от редовете. Втората стойност са пропуснатите колони. Null, когато редовете нямат своя таблица.</summary>
    public Func<IReadOnlyList<DemoRow>, (string Text, string[] Skipped)>? Inserts { get; init; }

    public TableEditor(DemoTable table, Func<DemoRow[], Task<bool>>? saveLive = null,
        Func<int, Task>? sortLive = null, bool[]? primary = null, bool readOnly = false,
        TextBlock? hostStatus = null, Func<DemoRow[], Task<bool>>? deleteLive = null,
        Func<int, Task<bool>>? pageLive = null, Func<RowBatch, Task<bool>>? commitLive = null, bool collecting = false, string? cannotCollect = null, bool fixedRows = false)
    {
        this.fixedRows = fixedRows;
        this.table = table;
        this.readOnly = readOnly;
        this.saveLive = saveLive;
        this.deleteLive = deleteLive;
        this.sortLive = sortLive;
        this.pageLive = pageLive;
        this.commitLive = commitLive;
        Collecting = collecting && commitLive is not null;
        this.primary = primary ?? new bool[table.Columns.Length];
        sortHeaders = new Button[table.Columns.Length];
        status = hostStatus ?? Ui.MutedText("");
        status.TextWrapping = TextWrapping.Wrap;
        widths = table.Columns.Select(_ => 120d).ToArray();
        grid = new ListBox
        {
            ItemsSource = pageRows,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            Focusable = true
        };
        grid.Use(FontFamilyProperty, Ui.DataFont);
        grid.PropertyChanged += (_, change) =>
        {
            if (change.Property != FontFamilyProperty || !measured)
                return;
            // Другият шрифт е с друга ширина и стойностите биха се отрязали.
            measured = false;
            MeasureColumns(pageRows.Select(row => row.Values).ToArray());
            foreach (var view in grid.GetVisualDescendants().OfType<RowView>())
                view.ApplyWidths();
        };
        grid.Styles.Add(new Avalonia.Styling.Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(Avalonia.Controls.Primitives.TemplatedControl.PaddingProperty, new Thickness(0)),
                new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(FocusableProperty, false)
            }
        });
        // Клетките са в шаблона на реда, а не в съдържанието му. Така при превъртане редът се рисува с други данни,
        // вместо да се създава наново. Името е това, по което темата оцветява реда под мишката.
        // Класът е нужен, защото стиловете важат и за списъка с възможни стойности, който се отваря от клетка.
        grid.Styles.Add(new Avalonia.Styling.Style(selector => selector.OfType<ListBoxItem>().Class("row"))
        {
            Setters =
            {
                new Setter(TemplateProperty, new FuncControlTemplate<ListBoxItem>((_, scope) =>
                    new ContentPresenter { Name = "PART_ContentPresenter", Content = new RowView(this) }.RegisterInNameScope(scope)))
            }
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(grid, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        grid.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.Source is not ScrollViewer viewer || !ReferenceEquals(viewer, GridScroll))
                return;
            headerScroll!.Offset = new Vector(viewer.Offset.X, 0);
            // Редовете рисуват само колоните, които се виждат.
            var range = (viewer.Offset.X, viewer.Offset.X + viewer.Viewport.Width);
            if (range == VisibleRange)
                return;
            VisibleRange = range;
            foreach (var view in grid.GetVisualDescendants().OfType<RowView>())
                view.InvalidateVisual();
        });
        // Списъкът знае номера на реда чак след подреждането, затова се помни тук.
        grid.ContainerPrepared += (_, e) =>
        {
            e.Container.Tag = e.Index;
            e.Container.Classes.Add("row");
            ViewOf(e.Container)?.Paint();
        };
        grid.ContainerIndexChanged += (_, e) => e.Container.Tag = e.NewIndex;
        grid.ContainerClearing += (_, e) =>
        {
            e.Container.Tag = null;
            ViewOf(e.Container)?.DropOverlay();
        };
        grid.AddHandler(KeyDownEvent, OnGridKey, RoutingStrategies.Tunnel);
        // Менюто не бива да наследи шрифта на данните.
        var menu = grid.ContextMenu = new ContextMenu { FontFamily = FontFamily.Default };
        menu.Opening += (_, e) =>
        {
            menu.Items.Clear();
            e.Cancel = saving || picking || editing is not null || pageRows.Count == 0;
            if (!e.Cancel)
                foreach (var item in MenuItems())
                    menu.Items.Add(item);
        };
        AttachedToVisualTree += (_, _) => AppSettings.DecimalSignChanged += OnDecimalSignChanged;
        DetachedFromVisualTree += (_, _) => StopDragging();
        DetachedFromVisualTree += (_, _) => AppSettings.DecimalSignChanged -= OnDecimalSignChanged;
        grid.AddHandler(TextInputEvent, OnGridText, RoutingStrategies.Tunnel);
        grid.AddHandler(PointerMovedEvent, OnGridPointerMoved, RoutingStrategies.Tunnel, true);
        grid.AddHandler(PointerReleasedEvent, (_, _) => StopDragging(), RoutingStrategies.Tunnel, true);
        dragScroll.Tick += (_, _) =>
        {
            if (dragging && !saving && GridScroll is { } viewer)
                ExtendTo(viewer, dragPoint);
            else
                StopDragging();
        };

        var hosted = saveLive is not null || readOnly;
        if (!readOnly)
        {
            if (!fixedRows)
                AddButton(Tr("Нов ред"), Ui.Icons.Plus, Insert, tip: "Insert");
            var save = AddButton(Tr("Запиши"), Ui.Icons.Save, SaveCommand, primaryAction: true);
            save.Content = Ui.Row(Ui.Icon(Ui.Icons.Save), saveLabel);
            void Explain() => ToolTip.SetTip(save, Collecting ? Tr("Commit: всички промени в таба минават заедно в една транзакция. При грешка не се записва нищо · Ctrl+S")
                : Tr("Записва избраните редове · Ctrl+S"));
            Explain();
            if (commitLive is not null || cannotCollect is not null)
            {
                discard.Click += async (_, _) => await DiscardAllAsync();
                Buttons.Children.Add(discard);
                Buttons.Children.Add(CollectButton(cannotCollect, Explain));
            }
            if (!fixedRows)
                AddButton(Tr("Дублирай"), null, Duplicate, tip: "Ctrl+D");
            AddButton(Tr("Изтрий ред"), Ui.Icons.Delete, DeleteRows, tip: Tr("Delete при избрани цели редове или Ctrl+Delete"));
            AddButton(Tr("Задай NULL"), null, () => { SetNull(); return Task.CompletedTask; }, tip: Tr("Delete при избрани клетки"));
        }
        if (!readOnly || sortLive is not null)
            AddButton(Tr("Копирай"), Ui.Icons.Copy, CopySelection, tip: Tr("Ctrl+C · Markdown, CSV и INSERT са в менюто с десен бутон"));
        if (HasFormButton)
        {
            formToggle.Content = Ui.Text(Tr("Форма"));
            ToolTip.SetTip(formToggle, Tr("Показва избрания ред в колоната вдясно, с всички полета едно под друго · F6"));
            formToggle.Click += (_, _) => ShowForm(formToggle.IsChecked == true);
            Buttons.Children.Add(formToggle);
        }
        if (!hosted)
            Buttons.Children.Add(reject);

        Button AddButton(string label, string? icon, Func<Task> action, bool primaryAction = false, string? tip = null)
        {
            var button = Ui.Button(label, icon, primaryAction, tip);
            button.Click += async (_, _) => await action();
            Buttons.Children.Add(button);
            return button;
        }

        // Отстоянието вдясно позволява заглавията да се превъртат заедно с редовете докрай.
        var columns = headerColumns = new Grid
        {
            ColumnDefinitions = ColumnWidths(), Height = 26,
            Margin = new Thickness(0, 0, 40, 0), HorizontalAlignment = HorizontalAlignment.Left
        };
        columns.Children.Add(new TextBlock
        {
            Text = "#", FontWeight = FontWeight.SemiBold, Margin = new Thickness(7, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        });
        headerScroll = new ScrollViewer
        {
            Content = columns,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        for (var index = 0; index < table.Columns.Length; index++)
        {
            var column = index;
            var button = new Button
            {
                Classes = { "flat", "header" }, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = AlignsRight(index) ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                BorderThickness = new Thickness(0, 0, 1, 0), FontWeight = FontWeight.SemiBold
            };
            ToolTip.SetTip(button, !Sortable
                ? Tr("Щракване: избор на колона · Shift+щракване: диапазон")
                : Tr("Щракване: сортиране нагоре, надолу или без · Ctrl/Shift+щракване: избор на колони"));
            button.AddHandler(PointerPressedEvent, (_, e) =>
            {
                if (saving || pageRows.Count == 0 || !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed ||
                    (Sortable &&
                     (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) == 0))
                    return;
                AcceptCell();
                var start = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && wholeColumns ? anchor.Column : column;
                anchor = new Cell(0, start);
                current = new Cell(pageRows.Count - 1, column);
                wholeRows = false;
                wholeColumns = true;
                FocusGrid();
                Refresh();
                e.Handled = true;
            }, RoutingStrategies.Tunnel);
            button.Click += async (_, _) =>
            {
                if (!Sortable || !CanChangePage())
                    return;

                if (sortLive is not null)
                {
                    await sortLive(column);
                    return;
                }

                // Без подредба примерните редове са по първата колона.
                (sortColumn, descending) = sortColumn != column ? (column, false) : descending ? (0, false) : (column, true);
                LoadPage(0);
            };
            button.Use(BorderBrushProperty, Ui.Line);
            Grid.SetColumn(button, index + 1);
            columns.Children.Add(button);
            sortHeaders[index] = button;
            columns.Children.Add(ResizeGrip(column));
        }

        previous.Click += (_, _) => { if (CanChangePage()) LoadPage(pageIndex - 1); };
        next.Click += (_, _) => { if (CanChangePage()) LoadPage(pageIndex + 1); };
        var sizes = new ComboBox
        {
            ItemsSource = new[] { 100, 250, 500, 1000 }, SelectedItem = pageSize,
            MinWidth = 75
        };
        var restoringSize = false;
        sizes.SelectionChanged += (_, _) =>
        {
            if (restoringSize || sizes.SelectedItem is not int size || size == pageSize)
                return;
            if (!CanChangePage())
            {
                restoringSize = true;
                sizes.SelectedItem = pageSize;
                restoringSize = false;
                return;
            }

            pageSize = size;
            LoadPage(0);
        };
        var layout = new DockPanel();
        void Top(Control control)
        {
            DockPanel.SetDock(control, Dock.Top);
            layout.Children.Add(control);
        }
        if (!hosted)
        {
            Top(Ui.Toolbar(Buttons, Ui.Context(table.Context, Ui.Chip(Tr("Примерни данни"), Ui.Icons.Edit, Ui.Muted))));
            var footer = Ui.StatusBar(status, Ui.Row(previous, pageInfo, next, sizes, Ui.MutedText(Tr("реда"))));
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(footer);
        }
        var header = new Border { Child = headerScroll, BorderThickness = new Thickness(0, 0, 0, 1) }
            .Use(Border.BorderBrushProperty, Ui.Line).Use(Border.BackgroundProperty, Ui.Window);
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(new DockPanel { Children = { header, grid } });
        layout.Children.Add(body);
        Content = layout;
        if (saveLive is null && !readOnly)
        {
            LoadPage(0);
            Report("");
        }
    }

    /// <param name="keepPlace">Същата страница е прочетена наново и избраната клетка остава.</param>
    public void ShowLivePage(SqlPage page, long offset, int? sort, bool descending, bool keepPlace = false)
    {
        var place = current;
        liveOffset = offset;
        MeasureColumns(page.Rows);
        pageRows.Clear();
        foreach (var values in page.Rows)
            pageRows.Add(new DemoRow(values));
        for (var index = 0; index < sortHeaders.Length; index++)
            SetHeader(index, table.Columns[index].Name +
                (sort == index ? (descending ? " ↓" : " ↑") : sort is null && primary[index] ? " ↑" : ""));
        Select(keepPlace ? place with { Row = Math.Clamp(place.Row, 0, Math.Max(0, pageRows.Count - 1)) }
            : new Cell(0, readOnly ? 0 : FirstEditable(isNew: false)));
        Report("");
    }

    // TextBlock пази „_“ в името. Като текст в бутон би означавало клавиш за достъп.
    private void SetHeader(int index, string text) =>
        sortHeaders[index].Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };

    private int FirstEditable(bool isNew)
    {
        for (var column = 0; column < table.Columns.Length; column++)
            if (!table.Columns[column].Generated && (isNew || !primary[column]))
                return column;
        return 0;
    }

    private bool CanEdit(Cell cell) => !readOnly && cell.Row >= 0 && cell.Row < pageRows.Count &&
        !table.Columns[cell.Column].Generated && !pageRows[cell.Row].Deleted &&
        (!primary[cell.Column] || pageRows[cell.Row].IsNew);

    private DemoRow[] SelectedRows => [.. pageRows.Skip(Math.Min(anchor.Row, current.Row)).Take(Math.Abs(anchor.Row - current.Row) + 1)];

    private int[] SelectedColumns => wholeRows ? [.. Enumerable.Range(0, table.Columns.Length)]
        : [.. Enumerable.Range(Math.Min(anchor.Column, current.Column), Math.Abs(anchor.Column - current.Column) + 1)];

    /// <summary>Менюто с десен бутон върху избраните клетки.</summary>
    private IEnumerable<Control> MenuItems()
    {
        var copy = new MenuItem { Header = Tr("Копирай"), InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
        copy.Click += async (_, _) => await CopySelection();
        yield return copy;
        yield return CopyItem(Tr("Копирай като Markdown"), () => (CopyAs.Markdown(Chosen(), Cells()), []));
        yield return CopyItem(Tr("Копирай като CSV"), () => (CopyAs.Csv(Chosen(), Cells(), CsvExport.Delimiter), []));
        if (Inserts is { } inserts)
            yield return CopyItem(Tr("Копирай редовете като INSERT"), () => inserts(SelectedRows));
        yield return new Separator();
        var asForm = new MenuItem { Header = Tr("Покажи реда във форма"), InputGesture = new KeyGesture(Key.F6) };
        asForm.Click += (_, _) => EnterForm();
        yield return asForm;
        if (!readOnly)
        {
            yield return new Separator();
            var empty = new MenuItem { Header = Tr("Задай NULL"), InputGesture = wholeRows ? null : new KeyGesture(Key.Delete) };
            empty.Click += (_, _) => SetNull();
            yield return empty;
            var columns = SelectedColumns;
            var editable = columns.All(column => !table.Columns[column].Generated && (!primary[column] || SelectedRows.All(row => row.IsNew)));
            var texts = editable && columns.All(column => table.Columns[column] is { Numeric: false, Date: DateKind.None, Choices: null });
            yield return ValueItem(Tr("Празен текст"), texts, (_, _) => "");
            // Всяка клетка получава свой UUID, а часът е един за целия избор.
            yield return ValueItem(Tr("Нов UUID"), texts, (_, _) => Guid.NewGuid().ToString());
            var onlyDates = columns.All(column => table.Columns[column].Date == DateKind.Date);
            yield return ValueItem(onlyDates ? Tr("Текуща дата") : Tr("Текуща дата и час"), texts || editable && columns.All(column => table.Columns[column].Date != DateKind.None),
                (row, column) => DateText.Now(table.Columns[column].Date is var kind && kind == DateKind.None ? DateKind.Moment : kind, kind == DateKind.None ? null : row.Value(column)));
        }

        Column[] Chosen() => [.. SelectedColumns.Select(column => table.Columns[column])];
        IEnumerable<string?[]> Cells() => SelectedRows.Select(row => SelectedColumns.Select(row.Value).ToArray());

        MenuItem ValueItem(string label, bool enabled, Func<DemoRow, int, string> value)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            item.Click += (_, _) => SetValues(value);
            return item;
        }

        MenuItem CopyItem(string label, Func<(string Text, string[] Skipped)> make)
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) =>
            {
                try
                {
                    var (text, skipped) = make();
                    await CopyAsync(text, skipped.Length == 0 ? "" : Tr($" Без колоните {string.Join(", ", skipped)}: сървърът ги попълва сам или стойностите им не могат да се запишат оттук."));
                }
                catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException)
                {
                    Report(Tr("Копирането не успя: ") + error.Message);
                }
            };
            return item;
        }
    }

    public async Task CopySelection()
    {
        if (saving || pageRows.Count == 0)
            return;
        AcceptCell();
        var columns = SelectedColumns;
        await CopyAsync(string.Join(Environment.NewLine, SelectedRows.Select(row => string.Join("\t", columns.Select(column => Tsv(Shown(row, column)))))));

        static string Tsv(string? value) => value is null ? "NULL" :
            value.IndexOfAny(['\t', '\r', '\n', '"']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private async Task CopyAsync(string text, string note = "")
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        try
        {
            await clipboard.SetTextAsync(text);
            FocusGrid();
            Report(Tr("Изборът е копиран.") + note);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Report(Tr("Копирането не успя: ") + error.Message);
        }
    }

    public bool CanClose()
    {
        if (saving || editingLongText)
            return false;
        AcceptCell();
        if (!pageRows.Any(IsPending))
            return true;

        Report(Tr("Запиши или отмени промените, преди да затвориш таба."));
        FocusGrid();
        return false;
    }

    /// <summary>Приема клетката, която се редактира, и връща броя на незаписаните редове.</summary>
    public int CountChanges()
    {
        if (!saving)
            AcceptCell();
        return pageRows.Count(IsPending);
    }

    public async Task<bool> SaveChangesAsync() => !saving && await (Collecting ? CommitAsync() : SaveRows(pageRows));

    /// <summary>Пита при незаписани промени. Връща true, ако табът може да се затвори.</summary>
    public async Task<bool> CloseAsync()
    {
        if (saving || editingLongText)
            return false;
        var changes = CountChanges();
        if (changes == 0)
            return true;
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return false;

        var answer = await Ui.AskSaveAsync(owner, Tr($"Има незаписани промени в „{table.Name}“ (редове: {changes}). Да ги запиша ли?"));
        if (answer == true && await SaveChangesAsync())
            return true;
        if (answer == false)
        {
            // Редовете на примерните таблици остават в паметта и след затварянето.
            Discard();
            return true;
        }
        FocusGrid();
        return false;
    }

    private void Discard()
    {
        foreach (var row in pageRows)
        {
            row.Changes.Clear();
            row.Deleted = false;
        }
        Remove(row => row.IsNew);
    }

    private void Remove(Func<DemoRow, bool> which)
    {
        foreach (var row in pageRows.Where(which).ToArray())
            pageRows.Remove(row);
        Select(current with { Row = Math.Clamp(current.Row, 0, Math.Max(0, pageRows.Count - 1)) });
    }

    // Нов ред, в който нищо не е въведено, при общ запис се пропуска. Иначе стрелка надолу в края би добавила празен ред в базата.
    private bool IsPending(DemoRow row) => row.IsDirty && !(Collecting && IsBlank(row));

    private static bool IsBlank(DemoRow row) => row.IsNew && row.Changes.Count == 0;

    private Avalonia.Controls.Primitives.ToggleButton CollectButton(string? refused, Action changed)
    {
        var button = new Avalonia.Controls.Primitives.ToggleButton
        {
            Content = Ui.Text(Tr("Събирай промените")), IsChecked = Collecting, IsEnabled = refused is null,
            MinHeight = 28, Padding = new Thickness(10, 0), VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(button, refused ?? Tr("Нищо не тръгва към базата, докато не натиснеш „Запиши всички“. Без това редът се записва, щом минеш на друг"));
        ToolTip.SetShowOnDisabled(button, true);
        button.Click += async (_, _) =>
        {
            // Без общия запис отбелязаното за изтриване няма смисъл, затова събраното първо се решава.
            if (saving || Collecting && !await CloseAsync())
            {
                button.IsChecked = Collecting;
                return;
            }
            if (Collecting)
                Remove(IsBlank);
            Collecting = !Collecting;
            button.IsChecked = Collecting;
            changed();
            FocusGrid();
            Refresh();
            ReportPending("");
        };
        return button;
    }

    private async Task DiscardAllAsync()
    {
        if (saving || CountChanges() is var changes && changes == 0 || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (await Ui.ConfirmAsync(owner, Tr("Отказ от промените"), Tr($"Да откажа ли всички незаписани промени в „{table.Name}“ (редове: {changes})?"), Tr("Откажи всички")))
        {
            Discard();
            Report(Tr("Всички промени са отменени."));
        }
        FocusGrid();
    }

    /// <summary>При общ запис показва колко редове чакат, а иначе посочения текст.</summary>
    private void ReportPending(string otherwise)
    {
        if (!Collecting)
            Report(otherwise);
        else if (!pageRows.Any(IsPending))
            Report("");
        else
        {
            var (changed, added, deleted) = CountKinds();
            Report(Tr($"Чакат запис · променени: {changed}, нови: {added}, за изтриване: {deleted} · Ctrl+S записва всички заедно, Esc връща избраното"));
        }
    }

    private (int Changed, int Added, int Deleted) CountKinds()
    {
        var pending = pageRows.Where(IsPending).ToArray();
        return (pending.Count(row => row is { IsNew: false, Deleted: false }), pending.Count(row => row.IsNew), pending.Count(row => row.Deleted));
    }

    private bool CanChangePage()
    {
        if (saving)
            return false;
        AcceptCell();
        // При общ запис таблицата сама пита какво да стане със събраното.
        if (Collecting || !pageRows.Any(row => row.IsDirty))
            return true;

        Report(Tr("Запиши или отмени промените на страницата, преди да продължиш."));
        FocusGrid();
        return false;
    }

    private int PageCount => Math.Max(1, (table.Rows.Count + pageSize - 1) / pageSize);

    private void LoadPage(int requestedPage, DemoRow? selected = null)
    {
        var sorted = table.OrderedRows(sortColumn, descending);
        var selectedIndex = selected is null ? -1 : Array.IndexOf(sorted, selected);
        pageIndex = Math.Clamp(selectedIndex < 0 ? requestedPage : selectedIndex / pageSize, 0, PageCount - 1);

        var offset = pageIndex * pageSize;
        MeasureColumns(sorted.Skip(offset).Take(200).Select(row => row.Values).ToArray());
        pageRows.Clear();
        foreach (var row in sorted.Skip(offset).Take(pageSize))
            pageRows.Add(row);

        previous.IsEnabled = pageIndex > 0;
        next.IsEnabled = pageIndex + 1 < PageCount;
        pageInfo.Text = Tr($"{offset + 1:N0}–{offset + pageRows.Count:N0} от {sorted.Length:N0}");
        for (var index = 0; index < sortHeaders.Length; index++)
        {
            var indicator = index == sortColumn ? (descending ? " ↓" : " ↑") : "";
            SetHeader(index, table.Columns[index].Name + indicator);
        }

        var rowIndex = selectedIndex < 0 ? 0 : selectedIndex - offset;
        Select(new Cell(rowIndex, current.Column));
    }

    public WrapPanel Buttons { get; } = Ui.Tools();

    private ScrollViewer? GridScroll => grid.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private bool AlignsRight(int column) => table.Columns[column].Numeric;

    private const double NumberWidth = 52;

    /// <summary>Частта от реда, която се вижда. До първото подреждане се рисува целият.</summary>
    private (double Left, double Right) VisibleRange { get; set; } = (0, double.PositiveInfinity);

    private ColumnDefinitions ColumnWidths()
    {
        var definition = new ColumnDefinitions();
        definition.Add(new ColumnDefinition(new GridLength(NumberWidth)));
        foreach (var width in widths)
            definition.Add(new ColumnDefinition(new GridLength(width)));
        return definition;
    }

    /// <summary>Нагласява ширините по първите редове. После не ги мени, за да не скачат колоните при прелистване.</summary>
    private void MeasureColumns(IReadOnlyList<string?[]> rows)
    {
        if (measured)
            return;
        measured = rows.Count > 0;
        for (var index = 0; index < widths.Length; index++)
        {
            var column = index;
            widths[index] = Math.Max(FitWidth(index, rows.Take(200).Select(row => row[column]), 360),
                table.Columns[index].Multiline ? 200 : table.Columns[index].Numeric ? 56 : 90);
        }
        headerColumns.ColumnDefinitions = ColumnWidths();
    }

    private double FitWidth(int column, IEnumerable<string?> values, double limit)
    {
        var longest = values.Select(value => value is null or "NULL" ? "\"NULL\"" : value)
            .OrderByDescending(value => value.Length).Take(3).Select(value => value.Length > 200 ? value[..200] : value);
        var width = longest.Select(value => Measure(value, grid.FontFamily, FontWeight.Normal)).DefaultIfEmpty().Max();
        width = Math.Max(width, Measure(table.Columns[column].Name + " ↑", FontFamily.Default, FontWeight.SemiBold));
        // Стрелката за избор не бива да закрива стойността.
        return Math.Min(Math.Ceiling(width) + (!readOnly && !table.Columns[column].Generated && CellPicker.Supports(table.Columns[column]) ? 40 : 18), limit);

        static double Measure(string value, FontFamily font, FontWeight weight)
        {
            using var layout = new Avalonia.Media.TextFormatting.TextLayout(value.Replace('\n', ' ').Replace('\r', ' '),
                new Typeface(font, FontStyle.Normal, weight), Ui.TextSize, null);
            return layout.Width;
        }
    }

    /// <summary>Лента върху десния край на заглавието: влачене сменя ширината, двоен клик я нагласява по данните.</summary>
    private Border ResizeGrip(int column)
    {
        var grip = new Border
        {
            Width = 8, HorizontalAlignment = HorizontalAlignment.Right, Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeWestEast)
        };
        ToolTip.SetTip(grip, Tr("Влачене: ширина · двоен клик: според данните"));
        Grid.SetColumn(grip, column + 1);
        double? startX = null;
        var startWidth = 0d;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            if (e.ClickCount == 2)
            {
                startX = null;
                SetWidth(column, FitWidth(column, pageRows.Select(row => Shown(row, column)), 800));
                return;
            }
            startX = e.GetPosition(this).X;
            startWidth = widths[column];
            e.Pointer.Capture(grip);
        };
        grip.PointerMoved += (_, e) =>
        {
            if (startX is { } x)
                SetWidth(column, startWidth + e.GetPosition(this).X - x);
        };
        grip.PointerReleased += (_, e) =>
        {
            startX = null;
            e.Pointer.Capture(null);
        };
        grip.PointerCaptureLost += (_, _) => startX = null;
        return grip;
    }

    private void SetWidth(int column, double width)
    {
        widths[column] = Math.Clamp(Math.Round(width), 40, 1600);
        ApplyWidths(headerColumns);
        foreach (var view in grid.GetVisualDescendants().OfType<RowView>())
            view.ApplyWidths();
    }

    private void ApplyWidths(Grid target)
    {
        for (var index = 0; index < widths.Length; index++)
        {
            var definition = target.ColumnDefinitions[index + 1];
            if (definition.Width.Value != widths[index])
                definition.Width = new GridLength(widths[index]);
        }
    }

    private void ShowColumn(int column)
    {
        if (GridScroll is not { } viewer || viewer.Viewport.Width <= 0)
            return;
        var left = NumberWidth + widths.Take(column).Sum();
        var right = left + widths[column];
        var x = viewer.Offset.X;
        if (column == 0)
            x = 0;
        else if (left < x)
            x = left;
        else if (right > x + viewer.Viewport.Width)
            x = Math.Min(left, right - viewer.Viewport.Width);
        if (x != viewer.Offset.X)
            viewer.Offset = new Vector(x, viewer.Offset.Y);
    }

    public void FocusGrid() => grid.Focus();

    /// <summary>Редовете, както са в базата, без незаписаните промени.</summary>
    public string?[][] StoredRows => [.. pageRows.Where(row => !row.IsNew).Select(row => row.Values)];

    public int SelectedColumn => current.Column;

    /// <summary>Избира същата клетка, както в другата таблица.</summary>
    public void SelectAs(TableEditor other)
    {
        if (pageRows.Count > 0)
            Select(new Cell(Math.Min(other.current.Row, pageRows.Count - 1), Math.Min(other.current.Column, table.Columns.Length - 1)));
    }

    /// <summary>Започва редакцията на избраната клетка. Връща false, ако тя е заключена.</summary>
    public bool Edit()
    {
        if (saving || picking || editing is not null || pageRows.Count == 0 || !CanEdit(current))
            return false;
        if (table.Columns[current.Column].Multiline)
            OpenLongEditor();
        else
            StartEdit(Shown(pageRows[current.Row], current.Column) ?? "");
        return true;
    }

    private void Report(string message) => status.Text = message.Length > 0 ? message : Hint;

    public string Hint => readOnly
        ? Tr("Влачене или Shift + стрелки избира диапазон · Ctrl+C копира")
        : fixedRows ? Collecting ? Tr("Enter следващо поле · Esc отмяна · Delete NULL или отбелязване за изтриване · Ctrl+S записва всички промени заедно")
            : Tr("Enter следващо поле, запис на последното · Esc отмяна · Delete NULL или изтриване на избрани редове")
        : Collecting ? Tr("Insert нов ред · Enter следващо поле · Esc отмяна · Delete NULL или отбелязване за изтриване · Ctrl+S записва всички промени заедно")
        : Tr("Insert нов ред · Enter следващо поле, запис на последното · Esc отмяна · Delete NULL или изтриване на избрани редове");

    private static RowView? ViewOf(Control container) => container.GetVisualDescendants().OfType<RowView>().FirstOrDefault();

    private void Refresh()
    {
        if (commitLive is not null)
        {
            var count = Collecting ? pageRows.Count(IsPending) : 0;
            saveLabel.Text = !Collecting ? Tr("Запиши") : count == 0 ? Tr("Запиши всички") : Tr($"Запиши всички ({count})");
            Avalonia.Automation.AutomationProperties.SetName((Control)saveLabel.Parent!.Parent!, saveLabel.Text);
            discard.IsEnabled = count > 0;
        }
        discard.IsVisible = Collecting;
        foreach (var view in grid.GetVisualDescendants().OfType<RowView>())
            view.Paint();
        form?.Invalidate();
    }

    private void Select(Cell cell, bool extend = false, bool rows = false, bool scroll = true)
    {
        current = cell;
        if (!extend)
            anchor = cell;
        wholeRows = rows;
        wholeColumns = false;
        if (scroll && pageRows.Count > 0)
        {
            grid.ScrollIntoView(cell.Row);
            ShowColumn(cell.Column);
        }
        Refresh();
    }

    private bool Includes(Cell cell) =>
        Between(cell.Row, anchor.Row, current.Row) &&
        (wholeRows || Between(cell.Column, anchor.Column, current.Column));

    private static bool Between(int value, int a, int b) =>
        value >= Math.Min(a, b) && value <= Math.Max(a, b);

    private void OnGridText(object? sender, TextInputEventArgs e)
    {
        if (picking)
            return;
        // Символите, въведени преди полето да получи фокуса, се добавят към него, за да не се губят.
        if (editing is not null && !saving && !string.IsNullOrEmpty(e.Text) && !e.Text.Any(char.IsControl) &&
            (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is null &&
            grid.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } pendingEditor)
        {
            pendingEditor.Text += e.Text;
            e.Handled = true;
            return;
        }
        if (saving || pageRows.Count == 0 || editing is not null || string.IsNullOrEmpty(e.Text) ||
            e.Text.Any(char.IsControl) || !CanEdit(current))
            return;

        StartEdit(e.Text);
        e.Handled = true;
    }

    private async void OnGridKey(object? sender, KeyEventArgs e)
    {
        // Клавишите в календара и списъка са само за тях.
        if (picking)
            return;
        if (saving)
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && editing is null)
        {
            e.Handled = true;
            await CopySelection();
            return;
        }
        // Докато се редактира клетка, Ctrl+стрелка мести курсора по думите в нея.
        if (editing is null && e.KeyModifiers == KeyModifiers.Control && e.Key is (Key.Left or Key.Right))
        {
            e.Handled = true;
            await ChangePage(e.Key == Key.Left ? -1 : 1);
            return;
        }
        if (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            ToggleForm();
            return;
        }
        if (pageRows.Count == 0 && (readOnly || fixedRows || e.Key is not (Key.Insert or Key.Down)))
            return;

        if (!readOnly && editing is null && e.KeyModifiers == KeyModifiers.Control && e.Key is (Key.D or Key.Delete))
        {
            e.Handled = true;
            if (e.Key == Key.Delete)
                await DeleteRows();
            else if (!fixedRows)
                await Duplicate();
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if ((e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            return;

        switch (e.Key)
        {
            case Key.Insert when !readOnly && !fixedRows:
                e.Handled = true;
                await Insert();
                break;
            case Key.F2 when editing is null && CanEdit(current):
                StartEdit(Shown(pageRows[current.Row], current.Column) ?? "");
                break;
            case Key.F4 when CanPick(current):
                OpenPicker(current);
                break;
            case Key.F4 when CanEdit(current) && table.Columns[current.Column].Multiline:
                OpenLongEditor();
                break;
            case Key.Tab when !readOnly:
                AcceptCell();
                // Shift+Tab от първото поле излиза към бутоните над таблицата.
                if (!MoveToEditableField(shift ? -1 : 1) && shift)
                    return;
                break;
            case Key.Enter when !readOnly:
                e.Handled = true;
                AcceptCell();
                if (MoveToEditableField(1))
                    break;
                if (!Collecting)
                    await SaveCommand();
                else if (current.Row < pageRows.Count - 1)
                    Select(new Cell(current.Row + 1, FirstEditable(pageRows[current.Row + 1].IsNew)));
                break;
            case Key.Down when !readOnly && !fixedRows && !shift && current.Row >= pageRows.Count - 1:
                e.Handled = true;
                await Insert();
                break;
            case Key.Up:
            case Key.Down:
                if (pageRows.Count == 0)
                    return;
                AcceptCell();
                e.Handled = true;
                if (shift || await LeaveRowAsync())
                    Select(current with
                    {
                        Row = Math.Clamp(current.Row + (e.Key == Key.Up ? -1 : 1), 0, pageRows.Count - 1)
                    }, shift, shift && wholeRows);
                break;
            case Key.Home when editing is null:
            case Key.End when editing is null:
            case Key.PageUp when editing is null:
            case Key.PageDown when editing is null:
                e.Handled = true;
                var target = e.Key switch
                {
                    Key.Home => 0,
                    Key.End => pageRows.Count - 1,
                    Key.PageUp => current.Row - VisibleRows,
                    _ => current.Row + VisibleRows
                };
                if (shift || await LeaveRowAsync())
                    Select(current with { Row = Math.Clamp(target, 0, pageRows.Count - 1) }, shift, wholeRows);
                break;
            case Key.Left when editing is null:
            case Key.Right when editing is null:
                Select(current with
                {
                    Column = Math.Clamp(current.Column + (e.Key == Key.Left ? -1 : 1), 0, table.Columns.Length - 1)
                }, shift, shift && wholeRows);
                break;
            case Key.Delete when !readOnly && editing is null:
                e.Handled = true;
                if (wholeRows)
                    await DeleteRows();
                else
                    SetNull();
                break;
            case Key.Escape when !readOnly:
                Cancel();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    // Един ред от предишния екран остава видим, за да не се губи мястото.
    private int VisibleRows => GridScroll is { } viewer && grid.GetRealizedContainers().FirstOrDefault() is { Bounds.Height: > 0 } row
        ? Math.Max(1, (int)(viewer.Viewport.Height / row.Bounds.Height) - 1) : 1;

    private async Task ChangePage(int direction)
    {
        var (column, rows) = (current.Column, wholeRows);
        if (saveLive is null && !readOnly)
        {
            if (pageIndex + direction < 0 || pageIndex + direction >= PageCount || !CanChangePage())
                return;
            LoadPage(pageIndex + direction);
        }
        else if (pageLive is null || !CanChangePage() || !await pageLive(direction))
        {
            return;
        }
        if (pageRows.Count > 0)
            Select(new Cell(0, column), rows: rows);
    }

    private bool MoveToEditableField(int direction)
    {
        for (var index = current.Column + direction; index >= 0 && index < table.Columns.Length; index += direction)
        {
            var next = current with { Column = index };
            if (!CanEdit(next))
                continue;

            Select(next);
            return true;
        }
        return false;
    }

    /// <summary>Записва реда, преди изборът да мине на друг. При общ запис той остава да чака.</summary>
    private Task<bool> LeaveRowAsync() => readOnly || Collecting ? Task.FromResult(true) : SaveRows([pageRows[current.Row]]);

    private async Task Insert()
    {
        AcceptCell();
        if (saving || pageRows.Count > 0 && !await LeaveRowAsync())
            return;
        if (Collecting && pageRows.Count > 0 && IsBlank(pageRows[^1]))
        {
            Select(new Cell(pageRows.Count - 1, FirstEditable(isNew: true)));
            return;
        }

        AddDraft(new DemoRow(new string?[table.Columns.Length], isNew: true));
    }

    private async Task Duplicate()
    {
        AcceptCell();
        if (saving || pageRows.Count == 0)
            return;
        var source = pageRows[current.Row];
        if (!await LeaveRowAsync())
            return;

        var draft = new DemoRow(new string?[table.Columns.Length], isNew: true);
        for (var column = 0; column < table.Columns.Length; column++)
            if (!table.Columns[column].Generated)
                draft.Set(column, source.Value(column));
        AddDraft(draft);
    }

    private async Task DeleteRows()
    {
        AcceptCell();
        if (saving || pageRows.Count == 0)
            return;
        var first = Math.Min(anchor.Row, current.Row);
        var rows = pageRows.Skip(first).Take(Math.Abs(anchor.Row - current.Row) + 1).ToArray();
        if (Collecting)
        {
            foreach (var row in rows)
                row.Deleted = !row.IsNew;
            foreach (var row in rows.Where(row => row.IsNew))
                pageRows.Remove(row);
            Select(new Cell(Math.Clamp(first, 0, Math.Max(0, pageRows.Count - 1)), current.Column));
            FocusGrid();
            ReportPending("");
            return;
        }
        // Незаписаните нови редове още не са в базата и само се махат от таблицата.
        var stored = rows.Where(row => !row.IsNew).ToArray();

        saving = true;
        try
        {
            if (stored.Length > 0 && !await (deleteLive?.Invoke(stored) ?? ConfirmDemoDelete(stored.Length)))
            {
                Report(Tr("Изтриването е отказано."));
                return;
            }
            Remove(rows);
            if (saveLive is null && !pageRows.Any(row => row.IsNew))
                LoadPage(pageIndex);
            Select(new Cell(Math.Clamp(first, 0, Math.Max(0, pageRows.Count - 1)), current.Column));
            Report(Tr($"Изтрити редове: {rows.Length}"));
        }
        catch (Exception error) when (error is System.Data.Common.DbException or
                                      InvalidOperationException or OperationCanceledException or FormatException)
        {
            if (error is PartialWriteException partial)
            {
                Remove(stored[..partial.Done]);
                Select(new Cell(Math.Clamp(first, 0, pageRows.Count - 1), current.Column));
            }
            Report((error is OutcomeException ? "" : Tr("Изтриването не успя: ")) + error.Message);
        }
        finally
        {
            saving = false;
            FocusGrid();
        }

        void Remove(IEnumerable<DemoRow> removed)
        {
            foreach (var row in removed)
            {
                pageRows.Remove(row);
                table.Rows.Remove(row);
            }
        }
    }

    private async Task<bool> ConfirmDemoDelete(int count) =>
        TopLevel.GetTopLevel(this) is Window owner && await Ui.ConfirmAsync(owner, Tr("Изтриване на редове"),
            Tr($"Да изтрия ли избраните редове ({count}) от примерната таблица {table.Name}?"), Tr("Изтрий"));

    private void AddDraft(DemoRow draft)
    {
        pageRows.Add(draft);
        FocusGrid();
        Select(new Cell(pageRows.Count - 1, FirstEditable(isNew: true)));
        Report(Collecting ? Tr("Нов ред · Enter за следващо поле, Esc за отмяна · Ctrl+S записва всички промени заедно") : Tr("Нов ред · Enter за следващо поле или запис на последното, Esc за отмяна"));
    }

    private void StartEdit(string initial)
    {
        editing = current;
        buffer = initial;
        Refresh();
    }

    private string? Shown(DemoRow row, int column) =>
        table.Columns[column].Numeric ? NumberText.Display(row.Value(column)) : row.Value(column);

    private void OnDecimalSignChanged(string previousSeparator)
    {
        AcceptCell(previousSeparator);
        Refresh();
    }

    private void AcceptCell(string? separator = null)
    {
        if (editing is not { } cell)
            return;

        ApplyText(pageRows[cell.Row], cell.Column, table.Columns[cell.Column], buffer, separator);
        StopEditing();
        ReportPending(pageRows[cell.Row].IsDirty ? Tr("Незаписана промяна · Enter на последното поле или „Запиши“") : "");
    }

    /// <summary>Писането в клетката, дългия текст и формата има едно и също значение.</summary>
    internal static void ApplyText(DemoRow row, int index, Column column, string text, string? separator = null)
    {
        // F2 и излизане без писане не заменя NULL, празен текст или стойност по подразбиране.
        // Менюто задава изрично NULL и празен текст, включително в нов ред.
        if (text == (row.Value(index) ?? ""))
            return;
        if (text.Length == 0 && row.IsNew)
            row.Changes.Remove(index);
        else
            row.Set(index, text.Length == 0 && column.Nullable &&
                (column.Numeric || column.Date != DateKind.None || row.Values[index] is null) ? null
                : column.Numeric ? NumberText.Normalize(text, separator) : text);
    }

    private void StopEditing()
    {
        editing = null;
        ReturnFocus(InForm);
        Refresh();
    }

    private void Cancel()
    {
        if (editing is not null)
        {
            StopEditing();
            Report(Tr("Редакцията на клетката е отменена."));
            return;
        }

        // При една клетка се отменя целият ред, а при по-голям избор само избраното.
        var single = anchor == current;
        var (first, last) = (Math.Min(anchor.Row, current.Row), Math.Max(anchor.Row, current.Row));
        for (var row = last; row >= first; row--)
        {
            if (!single && !wholeRows)
            {
                for (var column = Math.Min(anchor.Column, current.Column); column <= Math.Max(anchor.Column, current.Column); column++)
                    pageRows[row].Changes.Remove(column);
                pageRows[row].Deleted = false;
            }
            else if (pageRows[row].IsNew)
                pageRows.RemoveAt(row);
            else
            {
                pageRows[row].Changes.Clear();
                pageRows[row].Deleted = false;
            }
        }

        var lastRow = Math.Max(0, pageRows.Count - 1);
        anchor = anchor with { Row = Math.Min(anchor.Row, lastRow) };
        current = current with { Row = Math.Min(current.Row, lastRow) };
        Refresh();
        Report(first == last ? Tr("Промените в реда са отменени.") : Tr("Промените в избора са отменени."));
    }

    /// <summary>Записът с Ctrl+S.</summary>
    public Task SaveAsync() => readOnly || picking ? Task.CompletedTask : SaveCommand();

    private async Task SaveCommand()
    {
        if (saving || pageRows.Count == 0)
            return;
        if (Collecting)
        {
            await CommitAsync();
            return;
        }
        var inForm = InForm;
        AcceptCell();
        ReturnFocus(inForm);
        var rows = Enumerable.Range(Math.Min(anchor.Row, current.Row), Math.Abs(anchor.Row - current.Row) + 1)
            .Select(index => pageRows[index]);
        await SaveRows(rows);
        // Прозорецът с прегледа на заявката е взел фокуса.
        if (inForm)
            ReturnFocus(toForm: true);
    }

    /// <summary>Общият запис: всичко чакащо минава заедно или нищо не се записва и редовете остават да чакат.</summary>
    private async Task<bool> CommitAsync()
    {
        var inForm = InForm;
        AcceptCell();
        ReturnFocus(inForm);
        var pending = pageRows.Where(IsPending).ToArray();
        if (pending.Length == 0)
        {
            Report(Tr("Няма незаписани промени."));
            return true;
        }
        var (changed, added, deleted) = CountKinds();
        var batch = new RowBatch(pending.Where(row => row.Deleted), pending.Where(row => !row.Deleted));
        saving = true;
        try
        {
            if (!await commitLive!(batch))
            {
                Report(Tr("Записът е отказан. Промените остават незаписани."));
                return false;
            }
            Remove(row => row.Deleted || IsBlank(row));
            Report(Tr($"Записано наведнъж · променени: {changed}, нови: {added}, изтрити: {deleted} · Обнови за нов ред на подреждане"));
            return true;
        }
        catch (Exception error) when (error is System.Data.Common.DbException or
                                      InvalidOperationException or OperationCanceledException or FormatException)
        {
            var place = batch.Failed is { } failed ? pageRows.IndexOf(failed) : -1;
            if (place >= 0)
                Select(current with { Row = place });
            else
                Refresh();
            // Повечето съобщения вече завършват така, а тук то е в началото.
            var reason = error.Message.Replace(Tr("Нищо не е записано."), "").Trim();
            Report(error is OutcomeException ? error.Message
                : place < 0 ? Tr($"Нищо не е записано. {reason}")
                : pageRows[place].IsNew ? Tr($"Нищо не е записано. Нов ред: {reason}")
                : Tr($"Нищо не е записано. Ред {liveOffset + place + 1}: {reason}"));
            return false;
        }
        finally
        {
            saving = false;
            ReturnFocus(inForm);
        }
    }

    private async Task<bool> SaveRows(IEnumerable<DemoRow> rows)
    {
        var pending = rows.Where(row => row.IsDirty).ToArray();
        if (pending.Length == 0)
            return true;

        if (saveLive is not null)
        {
            saving = true;
            try
            {
                if (!await saveLive(pending))
                {
                    Report(Tr("Записът е отказан. Промените остават незаписани."));
                    return false;
                }
                Refresh();
                Report(Tr($"Записани редове: {pending.Length} · Обнови за нов ред на подреждане"));
                return true;
            }
            catch (Exception error) when (error is System.Data.Common.DbException or
                                          InvalidOperationException or OperationCanceledException or FormatException)
            {
                Refresh();
                Report((error is OutcomeException ? "" : Tr("Записът не успя: ")) + error.Message);
                return false;
            }
            finally
            {
                saving = false;
            }
        }

        var inserted = pending.FirstOrDefault(row => row.IsNew);
        var demoError = table.Save(pending, reject.IsChecked == true);
        if (demoError is null && inserted is not null)
        {
            table.Rows.Add(inserted);
            LoadPage(pageIndex, inserted);
        }
        else
        {
            Refresh();
        }
        Report(demoError ?? Tr($"Записани редове: {pending.Length}"));
        return demoError is null;
    }

    private void SetNull()
    {
        if (saving || pageRows.Count == 0)
            return;
        AcceptCell();
        FocusGrid();
        var columns = (wholeRows
                ? Enumerable.Range(0, table.Columns.Length).Where(index => !table.Columns[index].Generated && !primary[index])
                : Enumerable.Range(Math.Min(anchor.Column, current.Column), Math.Abs(anchor.Column - current.Column) + 1))
            .ToArray();

        foreach (var index in columns)
        {
            if (table.Columns[index] is { } column && (!column.Nullable || column.Generated || primary[index]))
            {
                Report(Tr($"Колоната {column.Name} не допуска NULL. Изборът е запазен без промени."));
                return;
            }
        }

        foreach (var row in SelectedRows.Where(row => !row.Deleted))
            foreach (var column in columns)
                row.Set(column, null);

        Refresh();
        ReportPending(Tr("Зададено NULL в избраните клетки · „Запиши“ за целия избор, Esc за отмяна"));
    }

    private void SetValues(Func<DemoRow, int, string> value)
    {
        if (saving || pageRows.Count == 0)
            return;
        var (rows, columns) = (SelectedRows, SelectedColumns);
        if (columns.FirstOrDefault(column => rows.Any(row => IsNumberDate(row, column)), -1) is var number and >= 0)
        {
            Report(Tr($"Датата в {table.Columns[number].Name} е записана като число и се променя само с писане."));
            return;
        }
        foreach (var row in rows.Where(row => !row.Deleted))
            foreach (var column in columns)
                row.Set(column, value(row, column));
        FocusGrid();
        Refresh();
        ReportPending(Tr("Незаписана промяна · „Запиши“ за целия избор, Esc за отмяна"));
    }

    // SQLite може да пази датата и като брой секунди или дни. Текст на нейно място би я развалил.
    private bool IsNumberDate(DemoRow row, int column) => table.Columns[column].Date != DateKind.None &&
        double.TryParse(row.Value(column), System.Globalization.CultureInfo.InvariantCulture, out _);

    private bool CanPick(Cell cell) => CanEdit(cell) && CellPicker.Supports(table.Columns[cell.Column]);

    /// <summary>Отваря календара или списъка под клетката. Избраното е незаписана промяна, както при писане.</summary>
    /// <param name="from">Полето във формата. Без него изборът е под самата клетка.</param>
    private void OpenPicker(Cell cell, Control? from = null)
    {
        if (saving || picking || !CanPick(cell) ||
            (from ?? grid.GetVisualDescendants().OfType<RowView>().FirstOrDefault(view => view.Index == cell.Row)?.CellAt(cell.Column)) is not { } place)
            return;
        var row = pageRows[cell.Row];
        var column = table.Columns[cell.Column];
        if (IsNumberDate(row, cell.Column))
        {
            Report(Tr($"Датата в {column.Name} е записана като число и се променя само с писане."));
            return;
        }
        var value = editing != cell ? row.Value(cell.Column) : column.Numeric ? NumberText.Normalize(buffer) : buffer;
        var picker = CellPicker.Create(column, value, chosen =>
        {
            if (!pageRows.Contains(row))
                return;
            editing = null;
            row.Set(cell.Column, chosen);
            Refresh();
            ReportPending(Tr("Незаписана промяна · Enter на последното поле или „Запиши“"));
        });
        picker.Closed += (_, _) =>
        {
            picking = false;
            if (from is not null)
                from.Focus();
            else if (editing is not null && grid.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } editor)
                editor.Focus();
            else
                FocusGrid();
        };
        picking = true;
        picker.ShowAt(place);
    }

    private void OpenLongEditor()
    {
        var inForm = InForm;
        AcceptCell();
        var cell = current;
        var row = pageRows[cell.Row];
        var editor = new TextBox
        {
            Text = row.Value(cell.Column),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 120, VerticalAlignment = VerticalAlignment.Stretch
        };
        var dialog = new Window
        {
            Title = table.Columns[cell.Column].Name, Width = 560, Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var apply = Ui.Button(Tr("Приложи"), primary: true);
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        var buttons = Ui.Row(cancel, apply);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 10, 0, 0);
        apply.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        var layout = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(editor);
        dialog.Content = layout;
        dialog.Opened += (_, _) => editor.Focus();
        _ = FinishLongEdit();

        async Task FinishLongEdit()
        {
            editingLongText = true;
            try
            {
                if (TopLevel.GetTopLevel(this) is Window window && await dialog.ShowDialog<bool>(window) && pageRows.Contains(row))
                {
                    ApplyText(row, cell.Column, table.Columns[cell.Column], editor.Text ?? "");
                    Refresh();
                    ReportPending(row.IsDirty ? Tr("Незаписана промяна · Enter на последното поле или „Запиши“") : "");
                }
            }
            finally
            {
                editingLongText = false;
                ReturnFocus(inForm);
            }
        }
    }

    private void OnGridPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed)
        {
            StopDragging();
            return;
        }
        if (saving || !dragging || GridScroll is not { } viewer)
            return;

        // Натиснатата клетка държи мишката, затова редът и колоната се намират по мястото на показалеца.
        dragPoint = e.GetPosition(viewer);
        var before = current;
        ExtendTo(viewer, dragPoint);
        // Ако клетката излезе от екрана при превъртане, мишката трябва да остане при таблицата.
        if (current != before)
            e.Pointer.Capture(grid);
        dragScroll.IsEnabled = !new Rect(viewer.Viewport).Contains(dragPoint);
    }

    private void StopDragging()
    {
        dragging = false;
        dragScroll.Stop();
    }

    private void ExtendTo(ScrollViewer viewer, Point point)
    {
        if (pageRows.Count == 0)
            return;
        var (width, height) = (viewer.Viewport.Width, viewer.Viewport.Height);

        // Извън таблицата изборът продължава с превъртане, по-бързо при по-голямо отдалечаване.
        int? end = null;
        var outside = point.Y < 0 ? point.Y : point.Y > height ? point.Y - height : 0;
        if (outside != 0)
        {
            var step = Math.Sign(outside) * (24 + Math.Abs(outside));
            var y = Math.Clamp(viewer.Offset.Y + step, 0, Math.Max(0, viewer.Extent.Height - height));
            if (y == viewer.Offset.Y)
                end = outside < 0 ? 0 : pageRows.Count - 1;
            else
            {
                viewer.Offset = new Vector(viewer.Offset.X, y);
                viewer.UpdateLayout();
            }
        }
        var inside = Math.Clamp(point.Y, 0, Math.Max(0, height - 1));
        var row = end ?? grid.GetRealizedContainers()
            .Where(item => item.IsVisible && item.TranslatePoint(default, viewer) is { } top &&
                inside >= top.Y && inside < top.Y + item.Bounds.Height)
            .Select(grid.IndexFromContainer).FirstOrDefault(pageRows.Count - 1);
        row = Math.Clamp(row, 0, pageRows.Count - 1);

        var column = 0;
        if (!wholeRows)
            for (var right = NumberWidth + widths[0] - viewer.Offset.X;
                 column < widths.Length - 1 && Math.Clamp(point.X, 0, width) >= right; right += widths[column])
                column++;

        var cell = new Cell(row, column);
        if (cell != current)
            Select(cell, extend: true, rows: wholeRows, scroll: false);
        if (end is not null)
            grid.ScrollIntoView(row);
        if (!wholeRows && (point.X < 0 || point.X > width))
            ShowColumn(column);
    }

    /// <summary>
    /// Един ред. Клетките се рисуват направо, защото по няколко контроли за всяка правят превъртането бавно,
    /// когато на екрана се виждат много колони. Контроли има само в клетката, която се редактира или предлага избор.
    /// </summary>
    private sealed class RowView : Control
    {
        private readonly record struct Look(string Text, double Width, FontStyle Style, FontWeight Weight, bool Faded, bool Right, bool Struck);

        private const double Gap = 7;
        private const double Faded = 0.65;

        private readonly TableEditor owner;
        private readonly (Look Look, TextLayout Layout)?[] texts;
        private Control? overlay;
        private int overlayColumn = -1;

        public RowView(TableEditor owner)
        {
            this.owner = owner;
            texts = new (Look, TextLayout)?[owner.table.Columns.Length + 1];
            HorizontalAlignment = HorizontalAlignment.Left;
            ClipToBounds = true;
            this.Use(HeightProperty, Ui.RowHeight);
            AttachedToVisualTree += (_, _) => Paint();
            DetachedFromVisualTree += (_, _) => ForgetTexts();
            PointerPressed += OnPressed;
            DoubleTapped += OnDoubleTapped;
        }

        public int Index => this.FindAncestorOfType<ListBoxItem>()?.Tag is int index ? index : -1;

        /// <summary>Мястото на клетката, ако в нея има поле за писане или стрелка за избор.</summary>
        public Control? CellAt(int column) => column == overlayColumn ? overlay : null;

        // Не взима фокуса, за да продължат клавишите да работят в таблицата.
        private Button PickerButton(int column)
        {
            var label = owner.table.Columns[column].Date != DateKind.None ? Tr("Избери от календара") : Tr("Избери от списъка");
            var button = Ui.IconButton(Ui.Icons.Down, label, 10);
            ToolTip.SetTip(button, label + " · F4");
            button.MinHeight = 0;
            button.Padding = new Thickness(5, 0);
            button.VerticalAlignment = VerticalAlignment.Stretch;
            button.Focusable = false;
            button.Click += (_, _) => owner.OpenPicker(new Cell(Index, column));
            return button;
        }

        private int ColumnAt(double x)
        {
            var column = -1;
            for (var right = NumberWidth; x >= right && column < owner.widths.Length - 1; right += owner.widths[column])
                column++;
            return column;
        }

        private Rect Place(int column) => column < 0 ? new Rect(0, 0, NumberWidth, Bounds.Height)
            : new Rect(NumberWidth + owner.widths.Take(column).Sum(), 0, owner.widths[column], Bounds.Height);

        private void OnPressed(object? sender, PointerPressedEventArgs e)
        {
            if (owner.saving || (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null ||
                Index < 0)
                return;
            var column = ColumnAt(e.GetPosition(this).X);
            var button = e.GetCurrentPoint(this).Properties;
            if (button.IsRightButtonPressed)
            {
                // Менюто е за избраното. Клетка извън него става нов избор.
                owner.AcceptCell();
                owner.FocusGrid();
                if (column < 0 ? !owner.wholeRows || !Between(Index, owner.anchor.Row, owner.current.Row) : !owner.Includes(new Cell(Index, column)))
                    owner.Select(new Cell(Index, Math.Max(0, column)), rows: column < 0, scroll: false);
                e.Handled = true;
                return;
            }
            if (!button.IsLeftButtonPressed)
                return;
            owner.AcceptCell();
            owner.FocusGrid();
            owner.dragging = true;
            owner.Select(new Cell(Index, column < 0 ? 0 : column),
                e.KeyModifiers.HasFlag(KeyModifiers.Shift), rows: column < 0, scroll: false);
            e.Handled = true;
        }

        private void OnDoubleTapped(object? sender, TappedEventArgs e)
        {
            var column = ColumnAt(e.GetPosition(this).X);
            if (owner.saving || column < 0 || Index < 0 || !owner.CanEdit(new Cell(Index, column)))
                return;
            owner.Select(new Cell(Index, column), scroll: false);
            if (owner.table.Columns[column].Multiline)
                owner.OpenLongEditor();
            else if (owner.editing is null)
                owner.StartEdit(owner.Shown(owner.pageRows[Index], column) ?? "");
            e.Handled = true;
        }

        public void ApplyWidths()
        {
            InvalidateMeasure();
            InvalidateArrange();
            InvalidateVisual();
        }

        /// <summary>Показва наново реда, който списъкът е сложил тук.</summary>
        public void Paint()
        {
            var index = Index;
            if (index < 0 || index >= owner.pageRows.Count)
                return;
            var position = owner.current;
            if (owner.editing is { } edited && edited.Row == index)
            {
                if (overlay is not TextBox || overlayColumn != edited.Column)
                    ShowOverlay(Editor(edited), edited.Column);
            }
            else if (position.Row == index && owner.CanPick(position))
            {
                // Рамката заема цялата клетка, за да се отвори изборът под нея, а щракванията минават през нея към реда.
                if (overlay is not Border || overlayColumn != position.Column)
                {
                    var arrow = PickerButton(position.Column);
                    arrow.HorizontalAlignment = HorizontalAlignment.Right;
                    ShowOverlay(new Border { Child = arrow }, position.Column);
                }
            }
            else
                DropOverlay();
            InvalidateVisual();
        }

        private TextBox Editor(Cell position)
        {
            var editor = new TextBox
            {
                Text = owner.buffer, MinHeight = 0, Padding = new Thickness(5, 0),
                VerticalContentAlignment = VerticalAlignment.Center, FontSize = Ui.TextSize,
                VerticalAlignment = VerticalAlignment.Stretch, CornerRadius = new CornerRadius(0),
                TextAlignment = owner.AlignsRight(position.Column) ? TextAlignment.Right : TextAlignment.Left
            };
            if (owner.CanPick(position))
                editor.InnerRightContent = PickerButton(position.Column);
            editor.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty && owner.editing == position)
                    owner.buffer = editor.Text ?? "";
            };
            Dispatcher.UIThread.Post(() =>
            {
                if (editor.IsAttachedToVisualTree() && owner.editing == position)
                {
                    editor.Focus();
                    editor.CaretIndex = editor.Text?.Length ?? 0;
                }
            });
            return editor;
        }

        private void ShowOverlay(Control control, int column)
        {
            DropOverlay();
            overlay = control;
            overlayColumn = column;
            LogicalChildren.Add(control);
            VisualChildren.Add(control);
            InvalidateMeasure();
        }

        /// <summary>Полето за писане не бива да остава в ред, който чака да се използва за други данни.</summary>
        public void DropOverlay()
        {
            if (overlay is not { } control)
                return;
            overlay = null;
            overlayColumn = -1;
            VisualChildren.Remove(control);
            LogicalChildren.Remove(control);
        }

        private Size Inside(int column) => new(Math.Max(0, owner.widths[column] - 1), Math.Max(0, Height - 1));

        protected override Size MeasureOverride(Size availableSize)
        {
            overlay?.Measure(Inside(overlayColumn));
            return new Size(NumberWidth + owner.widths.Sum(), 0);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            overlay?.Arrange(new Rect(Place(overlayColumn).Position, Inside(overlayColumn)));
            return finalSize;
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property != TextElement.ForegroundProperty && change.Property != TextElement.FontFamilyProperty)
                return;
            ForgetTexts();
            InvalidateVisual();
        }

        private void ForgetTexts()
        {
            for (var index = 0; index < texts.Length; index++)
            {
                texts[index]?.Layout.Dispose();
                texts[index] = null;
            }
        }

        public override void Render(DrawingContext context)
        {
            var index = Index;
            if (index < 0 || index >= owner.pageRows.Count)
                return;
            var row = owner.pageRows[index];
            // Линиите се слагат точно върху пикселите на екрана, за да не се размиват при 125% и 150%.
            var scale = LayoutHelper.GetLayoutScale(this);
            var line = Math.Max(1, Math.Round(scale)) / scale;
            double Snap(double value) => Math.Round(value * scale) / scale;
            var height = Bounds.Height;
            var (first, last) = owner.VisibleRange;
            // Щракванията се хващат само там, където е рисувано.
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

            // Първо всички фонове, после линиите и накрая текстът. Разбъркани се рисуват няколко пъти по-бавно от видеокартата.
            var visible = new List<(int Column, double Left, double Right)>();
            var left = 0d;
            for (var column = -1; column < owner.widths.Length && left < last; column++)
            {
                var right = left + (column < 0 ? NumberWidth : owner.widths[column]);
                if (right > first)
                    visible.Add((column, left, right));
                left = right;
            }
            if (visible.Count == 0)
                return;

            IBrush? background = null;
            var from = Snap(visible[0].Left);
            var to = from;
            foreach (var (column, _, right) in visible)
            {
                var position = new Cell(index, column);
                var selected = column < 0
                    ? owner.wholeRows && Between(index, owner.anchor.Row, owner.current.Row)
                    : owner.Includes(position);
                var own = position == owner.current ? Active : selected ? Selected
                    : row.Deleted ? Removed : column >= 0 && row.Changes.ContainsKey(column) ? Changed : index % 2 == 0 ? Stripe : null;
                if (own != background)
                {
                    FillBackground();
                    (background, from) = (own, to);
                }
                to = Snap(right);
            }
            FillBackground();

            void FillBackground()
            {
                if (background is not null && to > from)
                    context.FillRectangle(background, new Rect(from, 0, to - from, height));
            }

            var start = Snap(visible[0].Left);
            context.FillRectangle(Lines, new Rect(start, height - line, Snap(visible[^1].Right) - start, line));
            foreach (var (_, _, right) in visible)
                context.FillRectangle(Lines, new Rect(Snap(right) - line, 0, line, height - line));

            foreach (var (column, x, right) in visible)
            {
                if (column >= 0 && overlay is TextBox && column == overlayColumn)
                    continue;

                var changed = column >= 0 && row.Changes.ContainsKey(column);
                var value = column < 0 ? (row.IsNew ? "+" : (owner.liveOffset + owner.pageIndex * owner.pageSize + index + 1).ToString()) : owner.Shown(row, column);
                var unset = column >= 0 && row.IsNew && !changed;
                var room = right - x - line - 2 * Gap - (column >= 0 && column == overlayColumn && overlay is Border { Child: { } arrow } ? arrow.DesiredSize.Width : 0);
                if (room <= 0)
                    continue;
                var layout = Layout(column + 1, new Look(
                    unset ? "—" : value is null ? "NULL" : value.Length == 0 ? "\"\"" : value == "NULL" ? "\"NULL\"" : OneLine(value), room,
                    unset || value is null ? FontStyle.Italic : FontStyle.Normal,
                    (column < 0 ? row.IsDirty : changed) ? FontWeight.Bold : FontWeight.Normal,
                    unset || value is null || column < 0, column < 0 || owner.AlignsRight(column), column >= 0 && row.Deleted));
                layout.Draw(context, new Point(x + Gap, Snap((height - line - Math.Ceiling(layout.Height * scale) / scale) / 2)));
            }
        }

        private TextLayout Layout(int slot, Look look)
        {
            if (texts[slot] is { } ready)
            {
                if (ready.Look == look)
                    return ready.Layout;
                ready.Layout.Dispose();
            }
            var brush = GetValue(TextElement.ForegroundProperty);
            if (look.Faded && brush is ISolidColorBrush solid)
                brush = new SolidColorBrush(solid.Color, solid.Opacity * Faded);
            var layout = new TextLayout(look.Text, new Typeface(GetValue(TextElement.FontFamilyProperty), look.Style, look.Weight),
                Ui.TextSize, brush, look.Right ? TextAlignment.Right : TextAlignment.Left, TextWrapping.NoWrap,
                TextTrimming.CharacterEllipsis, look.Struck ? TextDecorations.Strikethrough : null, maxWidth: look.Width, maxLines: 1);
            texts[slot] = (look, layout);
            return layout;
        }

        // Дългият текст се подрежда целият, дори да се вижда само началото му. Толкова знака стигат и за най-широката колона.
        private const int ShownLength = 1000;

        private static string OneLine(string value) =>
            (value.Length > ShownLength ? value[..ShownLength] + "…" : value).Replace('\n', ' ').Replace('\r', ' ');

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        /// <summary>Екранните четци виждат реда като текст със стойностите му.</summary>
        private sealed class Peer(RowView view) : ControlAutomationPeer(view)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

            protected override string? GetNameCore() => view.Index is var index && index >= 0 && index < view.owner.pageRows.Count
                ? (view.owner.pageRows[index].Deleted ? Tr("За изтриване") + "; " : "") + string.Join("; ", view.owner.table.Columns.Select((column, at) =>
                    column.Name + ": " + OneLine(view.owner.Shown(view.owner.pageRows[index], at) ?? "NULL")))
                : null;
        }

        private static readonly IBrush Lines = new ImmutableSolidColorBrush(Color.FromArgb(32, 132, 145, 161));
        private static readonly IBrush Active = new ImmutableSolidColorBrush(Color.FromArgb(114, 55, 144, 222));
        private static readonly IBrush Selected = new ImmutableSolidColorBrush(Color.FromArgb(61, 55, 144, 222));
        private static readonly IBrush Changed = new ImmutableSolidColorBrush(Color.FromArgb(56, 240, 180, 92));
        private static readonly IBrush Removed = new ImmutableSolidColorBrush(Color.FromArgb(64, 226, 84, 84));
        private static readonly IBrush Stripe = new ImmutableSolidColorBrush(Color.FromArgb(13, 118, 137, 161));
    }
}
