using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace HandyDb;

/// <summary>Колоните и настройките на една таблица. Промените се събират и се изпълняват с една заявка.</summary>
internal sealed partial class StructureView : UserControl, ISaves
{
    private const string Widths = "28,200,190,56,60,*";
    private sealed class ColumnRow(ExistingColumn? original, ColumnDraft draft)
    {
        public ExistingColumn? Original { get; } = original;
        public ColumnDraft Draft { get; set; } = draft;
        public bool Dropped { get; set; }
        public bool Editable => !Dropped && Original?.Locked != true;
        public TextBlock Mark { get; } = NewMark();
        public TextBlock Key { get; } = Ui.MutedText("");
        public Border? View { get; set; }
        public TextBox? NameBox { get; set; }
        public CheckBox? NullBox { get; set; }
        public Control[] Inputs { get; set; } = [];
    }

    private readonly Func<Func<Task>, Task> alter;
    private readonly Func<string, Task>? created;
    private readonly TextBox tableName = new() { Width = 300, IsUndoEnabled = false, PlaceholderText = Tr("например orders") };
    private State? initial;
    private readonly List<ColumnRow> rows = [];
    private readonly StackPanel rowPanel = new();
    private readonly TextBlock status = Ui.MutedText("");
    private readonly Button save = Ui.Button(Tr("Запиши…"), Ui.Icons.Save, primary: true, tip: Tr("Показва заявката и я изпълнява след потвърждение · Ctrl+S"));
    private readonly Button stop = Ui.Button(Tr("Прекъсни"), Ui.Icons.Stop);
    private readonly Button add = Ui.Button(Tr("Колона"), Ui.Icons.Plus);
    private readonly Button primary = Ui.Button(Tr("Ключ"), tip: Tr("Добавя избраната колона към първичния ключ или я вади от него"));
    private readonly Button insert = Ui.Button(Tr("Вмъкни преди"), tip: Tr("Нова колона преди избраната"));
    private readonly Button remove = Ui.Button(Tr("Махни"), Ui.Icons.Delete, tip: Tr("Отбелязва избраното за махане"));
    private readonly Button up = Ui.Button("↑", tip: Tr("Премести нагоре · Alt+↑"));
    private readonly Button down = Ui.Button("↓", tip: Tr("Премести надолу · Alt+↓"));
    private readonly Button reload = Ui.Button(Tr("Обнови"), Ui.Icons.Refresh);
    private readonly TextBlock details = Ui.Text("");
    private readonly ComboBox defaultKind = new() { MinWidth = 150 };
    private readonly TextBox defaultValue = new() { Width = 300 };
    private readonly TextBlock keptText = Ui.MutedText("");
    private readonly ComboBox engine = new() { MinWidth = 150, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox comment = new() { Width = 460, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox nextNumber = new() { Width = 150, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly AutoCompleteBox columnCollation;
    private readonly AutoCompleteBox collation = PickBox.Create(Tr("Кодировка"), "", []);
    private readonly CheckBox convert = new() { Content = Tr("Преобразувай и наличните текстове"), IsChecked = true };
    private readonly TextBlock sqlHeader = Ui.Text("SQL");
    private readonly TextBlock warningText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 10, 14, 0) };
    private readonly TextBox sqlText = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 10),
        VerticalContentAlignment = VerticalAlignment.Top
    };
    private readonly TabControl editorArea;
    private readonly ContentControl infoPlace = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly TabItem infoTab;
    private InfoView? info;

    private TableStructure? structure;
    private ColumnRow? selected;
    private IDisposable? highlight;
    private StructurePlan? plan;
    private string? problem;
    private string? shownProblem;
    private bool filling;
    private bool loading;
    private CancellationTokenSource? running;

    public SqlTable Table { get; }
    private SqlBrowser Browser => Table.Browser;
    private StructureRules Rules => Browser.Structure;
    private bool CanMove => Rules.CanMove || IsNew;
    /// <summary>Таблицата още не е създадена и Table е без име.</summary>
    public bool IsNew => created is not null;
    public bool HasChanges => IsNew ? initial is not null && current?.Same(initial) == false : plan is not null || problem is not null;

    /// <param name="alter">Изпълнява промяната, докато табът с данните е заключен.</param>
    /// <param name="created">Подава се при нова таблица и получава името ѝ, след като е създадена.</param>
    public StructureView(SqlTable table, Func<Func<Task>, Task> alter, Func<string, Task>? created = null)
    {
        Table = table;
        this.alter = alter;
        this.created = created;
        defaultKind.ItemsSource = Rules.Defaults.Select(item => item.Label).ToArray();
        columnCollation = PickBox.Create(Rules.CollationLabel + Tr(" на колоната"), "", [], Rules.HasTableOptions ? Tr("като на таблицата") : Rules.DefaultCollation);
        if (Rules.HasTableOptions)
            tableName.MaxLength = 64;
        if (IsNew)
            SetLabel(save, Tr("Създай…"));
        Avalonia.Automation.AutomationProperties.SetName(tableName, Tr("Име на таблицата"));
        tableName.TextChanged += (_, _) => Recalculate();

        save.Click += async (_, _) => await SaveAsync();
        stop.Click += (_, _) => running?.Cancel();
        add.Click += (_, _) =>
        {
            switch (editorArea!.SelectedIndex)
            {
                case 1: AddIndex(); break;
                case 2: AddForeign(); break;
                default: AddColumn(rows.Count); break;
            }
        };
        primary.Click += (_, _) => TogglePrimary();
        insert.Click += (_, _) => AddColumn(selected is null ? rows.Count : rows.IndexOf(selected));
        remove.Click += (_, _) =>
        {
            switch (editorArea!.SelectedIndex)
            {
                case 1: ToggleKeyRemoved(selectedIndex); break;
                case 2: ToggleKeyRemoved(selectedForeign); break;
                default: ToggleRemoved(); break;
            }
        };
        up.Click += (_, _) => Move(-1);
        down.Click += (_, _) => Move(1);
        reload.Click += async (_, _) => await ReloadAsync();
        ToolTip.SetTip(reload, Tr("Чете структурата наново · F5. Ctrl+Z връща една промяна, Ctrl+Y я повтаря."));
        Focusable = true;
        IsTabStop = false;
        defaultKind.SelectionChanged += (_, _) =>
        {
            if (filling || selected is null || defaultKind.SelectedIndex < 0)
                return;
            var kind = Rules.Defaults[defaultKind.SelectedIndex].Kind;
            Edit(selected, draft => draft with
            {
                DefaultKind = kind, Default = kind is DefaultKind.Value or DefaultKind.Expression ? defaultValue.Text ?? "" : "",
                Nullable = kind != DefaultKind.AutoIncrement && (kind == DefaultKind.Null || draft.Nullable)
            });
            ShowDetails();
        };
        defaultValue.TextChanged += (_, _) =>
        {
            if (!filling && selected is not null)
                Edit(selected, draft => draft with { Default = defaultValue.Text ?? "" });
        };
        columnCollation.TextChanged += (_, _) =>
        {
            if (!filling && selected is not null && (columnCollation.Text ?? "") != selected.Draft.Collation)
                Edit(selected, draft => draft with { Collation = columnCollation.Text ?? "" });
        };
        collation.TextChanged += (_, _) => Recalculate();
        convert.IsCheckedChanged += (_, _) => Recalculate();
        foreach (var box in new[] { columnCollation, collation })
        {
            box.Width = 300;
            box.HorizontalAlignment = HorizontalAlignment.Left;
        }
        engine.SelectionChanged += (_, _) => Recalculate();
        comment.TextChanged += (_, _) => Recalculate();
        nextNumber.TextChanged += (_, _) => Recalculate();

        // Заключените полета остават като останалите редове, без сивия фон на темата.
        foreach (var panel in new[] { rowPanel, indexPanel, foreignPanel })
            panel.Styles.Add(new Style(s => s.OfType<TextBox>().Class(":disabled").Template().OfType<Border>())
            {
                Setters = { new Setter(Border.BackgroundProperty, Brushes.Transparent) }
            });
        var header = Line(Widths, "", Tr("Име"), Tr("Тип"), "NULL", Tr("Ключ"), Rules.HasComments ? Tr("Коментар") : "");
        var detailGrid = Form((Tr("Колона"), details), (Tr("По подразбиране"), Ui.Row(defaultKind, defaultValue)), (Rules.CollationLabel, columnCollation), (Tr("Запазва се"), keptText));
        var detailPanel = new Border { Child = detailGrid, BorderThickness = new Thickness(0, 1, 0, 0) }
            .Use(Border.BorderBrushProperty, Ui.Line).Use(Border.BackgroundProperty, Ui.Side);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(detailPanel, Dock.Bottom);
        var columns = new DockPanel { Children = { header, detailPanel, new ScrollViewer { Content = rowPanel } } };

        var settings = !Rules.HasTableOptions ? Form((Tr("Коментар"), comment)) : Form((Tr("Тип на таблицата"), engine), (Tr("Коментар"), comment), (Tr("Следващ номер"), nextNumber), (Tr("Кодировка"), collation), ("", convert));
        convert.IsVisible = !IsNew;
        warningText.Use(TextBlock.ForegroundProperty, Ui.Warning);
        DockPanel.SetDock(warningText, Dock.Top);
        var sql = new DockPanel { Children = { warningText, sqlText } };

        var sections = Ui.Tabs(null, results: true);
        sections.Items.Add(Ui.Tab(Tr("Колони"), columns, result: true));
        sections.Items.Add(Ui.Tab(Tr("Индекси"), IndexSection(), result: true));
        sections.Items.Add(Ui.Tab(Tr("Външни ключове"), ForeignSection(), result: true));
        sections.Items.Add(Ui.Tab(checkHeader, CheckSection(), result: true));
        infoTab = Ui.Tab(Tr("Информация"), infoPlace, result: true);
        infoTab.IsVisible = !IsNew;
        sections.Items.Add(infoTab);
        var options = Ui.Tab(Tr("Настройки"), settings, result: true);
        options.IsVisible = Rules.HasTableOptions || Rules.HasComments;
        sections.Items.Add(options);
        sections.Items.Add(Ui.Tab(sqlHeader, sql, result: true));
        editorArea = sections;
        sections.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, sections))
                return;
            UpdateControls();
            ShowInfo();
        };

        var toolbar = Ui.Toolbar(Ui.Tools(save, stop, add, insert, remove, primary, up, down, reload), Ui.Context($"{table.Browser.Name} / {(table.Browser.Dialect.IsSqlite ? table.Browser.Title(table.Schema) : table.Schema)}", Ui.WriteChip(table.Browser)));
        var statusBar = Ui.StatusBar(status, null);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        var content = new DockPanel { Children = { toolbar, statusBar } };
        if (IsNew)
        {
            var label = Ui.MutedText(Tr("Име на таблицата"));
            var line = Ui.Row(label, tableName);
            line.Margin = new Thickness(14, 8);
            DockPanel.SetDock(line, Dock.Top);
            content.Children.Add(line);
        }
        content.Children.Add(sections);
        Content = content;

        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.Alt)
            {
                e.Handled = true;
                Move(e.Key == Key.Up ? -1 : 1);
            }
            else if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                Step(undo, redo);
            }
            else if (e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control ||
                e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                e.Handled = true;
                Step(redo, undo);
            }
            else if (OnCellKey(e.Key, e.KeyModifiers))
                e.Handled = true;
            else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
                e.Handled = CancelField();
        }, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, (_, e) =>
        {
            // Списъкът на клетката и връщането от него са част от същата редакция.
            if (e.Source is not Visual visual || visual == editing || !this.IsVisualAncestorOf(visual))
                return;
            OnFieldFocused(visual);
            OnCellFocused(visual);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        InstallCells();
        AttachedToVisualTree += async (_, _) =>
        {
            if (structure is null && !loading)
                await LoadAsync();
            else
                ShowInfo();
        };
        DetachedFromVisualTree += (_, _) => ForgetInfo();
        UpdateControls();
    }

    /// <summary>Информацията се чете чак когато разделът ѝ се вижда.</summary>
    private void ShowInfo()
    {
        if (editorArea.SelectedItem != infoTab || info is not null || loading || structure is null)
            return;
        info = new InfoView(InfoTarget.Of(Table));
        info.Status.Margin = new Thickness(0, 0, 12, 0);
        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(info.Copy, Dock.Right);
        bottom.Children.AddRange([info.Copy, info.Status]);
        DockPanel.SetDock(bottom, Dock.Bottom);
        infoPlace.Content = new DockPanel { Margin = new Thickness(14, 12), Children = { bottom, info } };
        _ = info.LoadAsync();
    }

    private void ForgetInfo()
    {
        info?.Stop();
        info = null;
    }

    public void WarnUnsaved() => status.Text = IsNew ? Tr("Новата таблица още не е създадена. Създай я или затвори таба.") : Tr("Има неизпълнени промени в структурата. Запиши ги или ги отмени.");

    /// <summary>Таблицата се променя в момента.</summary>
    public bool IsBusy => running is not null;

    /// <summary>Отваря същия раздел като в предишната структура и взема прочетените от нея списъци за избор, ако е от същата схема.</summary>
    public void Follow(StructureView other)
    {
        editorArea.SelectedIndex = other.editorArea.SelectedIndex;
        if (!ReferenceEquals(other.Browser, Browser) || other.Table.Schema != Table.Schema || other.collation.ItemsSource is not string[] { Length: > 0 } read)
            return;
        collation.ItemsSource = columnCollation.ItemsSource = read;
        tableNames = other.tableNames;
    }

    public async Task<bool> CloseAsync()
    {
        if (running is not null)
        {
            status.Text = Tr("Таблицата още се променя. Изчакай или натисни „Прекъсни“.");
            return false;
        }
        return !HasChanges || TopLevel.GetTopLevel(this) is not Window owner ||
            await Ui.ConfirmAsync(owner, Tr("Затваряне на структурата"),
                IsNew ? Tr("Новата таблица не е създадена. Да затворя ли таба без нея?")
                    : Tr($"Промените в структурата на {Table.Name} не са изпълнени. Да затворя ли таба без тях?"), Tr("Затвори"));
    }

    /// <summary>Чете структурата от сървъра и отменя неизпълнените промени.</summary>
    /// <param name="changed">Промените са изпълнени и вече не могат да се отменят оттук.</param>
    public async Task<bool> LoadAsync(bool changed = false)
    {
        if (loading)
            return false;
        loading = true;
        UpdateControls();
        status.Text = Tr("Зареждане…");
        try
        {
            var loaded = IsNew ? await Browser.NewStructureAsync(Table.Schema) : await Browser.StructureAsync(Table);
            if (collation.ItemsSource is string[] { Length: 0 })
            {
                collation.ItemsSource = columnCollation.ItemsSource = await Browser.CollationsAsync();
                tableNames = await Table.Browser.TablesAsync(Table.Schema);
            }
            Show(loaded, changed);
            if (IsNew)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => tableName.Focus());
            status.Text = loaded.Notice.Length > 0 ? loaded.Notice : IsNew ? Tr("Въведи име и колони. Преди създаването ще видиш заявката.") : Table.Browser.AllowWrites ? Tr("Промените се изпълняват наведнъж, след като прегледаш заявката.") : Tr("Структурата е само за преглед.");
            return true;
        }
        catch (OperationCanceledException)
        {
            status.Text = Tr("Връзката е затворена.");
        }
        catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException)
        {
            status.Text = Tr("Структурата не се зареди: ") + error.Message;
        }
        finally
        {
            loading = false;
            UpdateControls();
            ForgetInfo();
            ShowInfo();
        }
        return false;
    }

    private void Show(TableStructure loaded, bool changed)
    {
        // Ако структурата е същата, отменените промени могат да се върнат с Ctrl+Z.
        var same = !changed && structure is not null && structure.Definition == loaded.Definition;
        if (same)
            loaded = structure! with { NextNumber = loaded.NextNumber };
        initial = IsNew ? FirstColumn(loaded, Rules) : Initial(loaded, Rules);
        if (!same)
            undo.Clear();
        else if (current is not null && !current.Same(initial))
            undo.Push(current);
        redo.Clear();
        filling = true;
        structure = loaded;
        engine.ItemsSource = new[] { loaded.Engine, "InnoDB", "MyISAM" }.Distinct().ToArray();
        nextNumber.IsEnabled = IsNew || loaded.Columns.Any(column => column.Values.DefaultKind == DefaultKind.AutoIncrement);
        nextNumber.PlaceholderText = nextNumber.IsEnabled ? "1" : Tr("няма AUTO_INCREMENT");
        ShowChecks(loaded.Checks);
        filling = false;
        Restore(initial);
    }

    private static Grid Line(string widths, params string[] labels)
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), Height = 28 };
        for (var i = 0; i < labels.Length; i++)
        {
            var label = Ui.MutedText(labels[i]);
            label.Margin = new Thickness(i is 1 or 2 or 5 ? 9 : 4, 0);
            Grid.SetColumn(label, i);
            line.Children.Add(label);
        }
        return line;
    }

    private static Grid Form(params (string Label, Control Field)[] fields)
    {
        var form = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*"), RowSpacing = 8, Margin = new Thickness(14, 10) };
        for (var i = 0; i < fields.Length; i++)
        {
            form.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = Ui.MutedText(fields[i].Label);
            Grid.SetRow(label, i);
            Grid.SetRow(fields[i].Field, i);
            Grid.SetColumn(fields[i].Field, 1);
            Avalonia.Automation.AutomationProperties.SetName(fields[i].Field, fields[i].Label);
            form.Children.Add(label);
            form.Children.Add(fields[i].Field);
        }
        return form;
    }

    private void BuildRows()
    {
        rowPanel.Children.Clear();
        foreach (var row in rows)
            rowPanel.Children.Add(row.View ??= BuildRow(row));
    }

    private Border BuildRow(ColumnRow row)
    {
        var draft = row.Draft;
        TextBox Box(string label, string text, Func<ColumnDraft, string, ColumnDraft> change)
        {
            var box = new TextBox
            {
                Text = text, IsUndoEnabled = false, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            Avalonia.Automation.AutomationProperties.SetName(box, label);
            box.TextChanged += (_, _) => Edit(row, current => change(current, box.Text ?? ""));
            return box;
        }
        var name = row.NameBox = Box(Tr("Име"), draft.Name, (current, text) => current with { Name = text });
        var type = PickBox.Create(Tr("Тип"), draft.Type, Rules.Types, merge: PickBox.MergeType);
        type.FilterMode = AutoCompleteFilterMode.StartsWith;
        type.BorderThickness = new Thickness(0);
        type.Background = Brushes.Transparent;
        type.TextChanged += (_, _) => Edit(row, current => current with { Type = type.Text ?? "" });
        var nullable = row.NullBox = new CheckBox { IsChecked = draft.Nullable, MinWidth = 0, Margin = new Thickness(6, 0) };
        Avalonia.Automation.AutomationProperties.SetName(nullable, "NULL");
        nullable.IsCheckedChanged += (_, _) =>
        {
            Edit(row, current => current with
            {
                Nullable = nullable.IsChecked == true,
                DefaultKind = nullable.IsChecked != true && current.DefaultKind == DefaultKind.Null ? DefaultKind.None : current.DefaultKind
            });
            if (row == selected)
                ShowDetails();
        };
        var note = Box(Tr("Коментар"), draft.Comment, (current, text) => current with { Comment = text });
        note.IsVisible = Rules.HasComments;
        row.Inputs = [name, type, nullable, note];

        var line = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths) };
        Control[] cells = [row.Mark, name, type, nullable, row.Key, note];
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            line.Children.Add(cells[i]);
        }
        line.Background = Brushes.Transparent;
        var view = new Border { Child = line, BorderThickness = new Thickness(0, 0, 0, 1) }
            .Use(Border.BorderBrushProperty, Ui.Line);
        view.AddHandler(PointerPressedEvent, (_, _) => Select(row), RoutingStrategies.Tunnel);
        view.AddHandler(GotFocusEvent, (_, _) => Select(row), RoutingStrategies.Bubble);
        return view;
    }

    private void Select(ColumnRow? row)
    {
        if (row is not null && row == selected && rows.Contains(row))
            return;
        highlight?.Dispose();
        selected = row;
        highlight = row?.View!.Bind(Border.BackgroundProperty, this.GetResourceObservable(Ui.Selection));
        ShowDetails();
        UpdateControls();
    }

    private void ShowDetails()
    {
        filling = true;
        var draft = selected?.Draft;
        details.Text = DetailText();
        defaultKind.SelectedIndex = draft is null ? -1 : Array.FindIndex(Rules.Defaults, item => item.Kind == draft.DefaultKind);
        defaultValue.Text = draft?.Default ?? "";
        defaultValue.IsVisible = draft?.DefaultKind is DefaultKind.Value or DefaultKind.Expression;
        defaultValue.PlaceholderText = draft?.DefaultKind == DefaultKind.Expression ? "CURRENT_TIMESTAMP" : Tr("празен текст");
        keptText.Text = selected?.Original is { } existing
            ? existing.Locked ? CanMove ? Tr("Изчислима колона. Може само да се премести или махне.") : Tr($"Може само да се махне: {existing.Kept}") : existing.Kept.Length > 0 ? existing.Kept : Tr("няма други свойства")
            : Tr("нова колона");
        columnCollation.Text = draft?.Collation ?? "";
        columnCollation.PlaceholderText = Rules.HasTableOptions ? Tr($"като на таблицата ({structure?.Collation})") : Rules.DefaultCollation;
        filling = false;
    }

    private string DetailText() => selected is null ? "" : selected.Original is { } original && original.Values != selected.Draft
        ? Tr($"{selected.Draft.Name}, преди {original.Values.Name} {original.Values.Type}") : selected.Draft.Name;

    private void Edit(ColumnRow row, Func<ColumnDraft, ColumnDraft> change)
    {
        if (filling)
            return;
        row.Draft = change(row.Draft);
        if (row.NullBox is { } box && box.IsChecked != row.Draft.Nullable)
            box.IsChecked = row.Draft.Nullable;
        details.Text = DetailText();
        RefreshParts();
        Recalculate();
    }

    private void AddColumn(int index)
    {
        if (structure is null || !add.IsEnabled)
            return;
        var row = new ColumnRow(null, new ColumnDraft("", Rules.NewType, true, Rules.NewDefault, "", ""));
        rows.Insert(index, row);
        BuildRows();
        Select(row);
        Recalculate();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => row.NameBox?.Focus());
    }

    private void ToggleRemoved()
    {
        if (selected is null)
            return;
        if (selected.Original is null)
        {
            var index = rows.IndexOf(selected);
            foreach (var key in indexes.Cast<KeyRow>().Concat(foreignKeys))
                key.Parts.RemoveAll(part => part.Column == selected);
            rows.RemoveAt(index);
            BuildRows();
            Select(rows.Count == 0 ? null : rows[Math.Min(index, rows.Count - 1)]);
        }
        else
            selected.Dropped = !selected.Dropped;
        RefreshParts();
        Recalculate();
    }

    private void Move(int step)
    {
        if (selected is null || !(step < 0 ? up : down).IsEnabled)
            return;
        var row = selected;
        var index = rows.IndexOf(row);
        rows.RemoveAt(index);
        rows.Insert(index + step, row);
        BuildRows();
        Recalculate();
        row.View!.BringIntoView();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => row.NameBox?.Focus());
    }

    private ColumnEdit[] CurrentColumns() => rows.Select(row => new ColumnEdit(row.Original, row.Dropped ? null : row.Draft)).ToArray();

    private StructureEdit CurrentEdit() => WithKeys(new(structure!, CurrentColumns(),
        engine.SelectedItem as string ?? structure!.Engine, comment.Text ?? "", nextNumber.Text ?? "")
    {
        Collation = collation.Text ?? "", ConvertColumns = convert.IsChecked == true
    });

    /// <summary>Съставя заявката след всяка промяна, за да се вижда винаги това, което ще се изпълни.</summary>
    private void Recalculate()
    {
        if (filling || structure is null)
            return;
        Remember();
        try
        {
            problem = null;
            plan = IsNew ? Rules.Create(Table with { Name = tableName.Text?.Trim() ?? "" }, CurrentEdit())
                : Rules.Plan(Table, CurrentEdit());
        }
        catch (FormatException error)
        {
            plan = null;
            problem = error.Message;
        }
        if (problem is not null)
            status.Text = shownProblem = problem;
        else if (status.Text == shownProblem)
            status.Text = "";
        sqlHeader.Text = plan is null || IsNew ? "SQL" : $"SQL ({plan.Count})";
        sqlText.Text = plan is null ? "" : plan.Sql + ";";
        sqlText.PlaceholderText = problem ?? Tr("Няма промени.");
        warningText.Text = plan is null ? "" : string.Join("\n", plan.Warnings);
        warningText.IsVisible = warningText.Text.Length > 0;
        UpdateControls();
    }

    private static void SetLabel(Button button, string label)
    {
        ((TextBlock)((StackPanel)button.Content!).Children[1]).Text = label;
        Avalonia.Automation.AutomationProperties.SetName(button, label);
    }

    private void UpdateControls()
    {
        var ready = structure is not null && !loading && running is null;
        var editable = ready && Table.Browser.AllowWrites;
        var index = selected is null ? -1 : rows.IndexOf(selected);
        editorArea.IsEnabled = running is null && !loading;
        tableName.IsEnabled = editable;
        save.IsEnabled = editable && (IsNew || HasChanges);
        stop.IsVisible = running is not null;
        var section = editorArea.SelectedIndex;
        primary.IsVisible = section == 0;
        insert.IsVisible = up.IsVisible = down.IsVisible = section == 0 && CanMove;
        add.IsVisible = remove.IsVisible = section is >= 0 and <= 2;
        SetLabel(add, section switch { 1 => Tr("Индекс"), 2 => Tr("Външен ключ"), _ => Tr("Колона") });
        add.IsEnabled = editable;
        insert.IsEnabled = editable && index >= 0;
        primary.IsEnabled = insert.IsEnabled && !selected!.Dropped && selected.Original?.Locked != true;
        remove.IsEnabled = editable && section switch { 1 => selectedIndex is not null, 2 => selectedForeign is not null, _ => index >= 0 };
        var dropped = section switch { 1 => selectedIndex?.Dropped, 2 => selectedForeign?.Dropped, _ => selected?.Dropped };
        SetLabel(remove, dropped == true ? Tr("Върни") : Tr("Махни"));
        up.IsEnabled = editable && CanMove && index > 0;
        down.IsEnabled = editable && CanMove && index >= 0 && index < rows.Count - 1;
        reload.IsEnabled = !loading && running is null;
        SetLabel(reload, HasChanges ? Tr("Отмени промените") : Tr("Обнови"));
        engine.IsEnabled = editable && structure!.Engine is "InnoDB" or "MyISAM" or "Aria";
        comment.IsReadOnly = nextNumber.IsReadOnly = !editable;
        defaultKind.IsEnabled = editable && selected?.Editable == true;
        defaultValue.IsReadOnly = !defaultKind.IsEnabled;
        columnCollation.IsEnabled = defaultKind.IsEnabled && Rules.IsText(selected!.Draft.Type.Trim());
        collation.IsEnabled = editable;
        convert.IsEnabled = editable && structure is not null && collation.Text != structure.Collation;

        foreach (var row in rows.Where(row => row.View is not null))
        {
            foreach (var input in row.Inputs)
            {
                input.IsEnabled = editable && row.Editable;
                input.Opacity = row.Dropped ? 0.5 : 1;
            }
            var part = KeyPart(row);
            row.Key.Text = part > 0 ? $"PK {part}" : "";
            row.NullBox!.IsEnabled &= part == 0;
            SetMark(row.Mark, row.Dropped, row.Original is null && !IsNew, row.Original is { } before && before.Values != row.Draft,
                Tr($"Преди: {row.Original?.Values.Name} {row.Original?.Values.Type}"));
        }
        UpdateKeys(editable);
    }

    public async Task SaveAsync()
    {
        if (!save.IsEnabled || structure is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (problem is not null || plan is not { } approved)
        {
            status.Text = problem;
            return;
        }
        var edit = CurrentEdit();
        var question = Tr($"Да променя ли {(Browser.Dialect.IsSqlite ? Table.Name : $"{Table.Schema}.{Table.Name}")}? {Rules.Risk}");
        var name = tableName.Text?.Trim() ?? "";
        if (IsNew)
            question = Tr($"Да създам ли таблицата {name} в {(Browser.Dialect.IsSqlite ? Browser.Title(Table.Schema) : Table.Schema)}?");
        if (approved.Warnings.Count > 0)
            question += "\n\n• " + string.Join("\n• ", approved.Warnings);

        var request = running = new CancellationTokenSource();
        UpdateControls();
        var done = false;
        try
        {
            if (approved.Converted.Count > 0)
            {
                status.Text = Tr("Проверявам текстовете преди смяната на кодировката…");
                foreach (var warning in await Browser.CheckTextAsync(Table, approved.Converted, request.Token))
                    question += "\n\n" + warning;
            }
            if (!await Ui.ConfirmAsync(owner, IsNew ? Tr("Нова таблица") : Tr("Промяна на структурата"), question, IsNew ? Tr("Създай") : Tr("Изпълни"), approved.Sql + ";"))
            {
                status.Text = Tr("Нищо не е изпълнено.");
                return;
            }
            status.Text = IsNew ? Tr("Създавам таблицата…") : Tr("Променям таблицата…");
            await alter(async () =>
            {
                await (IsNew ? Browser.CreateTableAsync(Table with { Name = name }, edit, approved, request.Token)
                    : Browser.ChangeStructureAsync(Table, edit, approved, request.Token));
                done = true;
            });
        }
        catch (OperationCanceledException)
        {
            status.Text = request.IsCancellationRequested ? Tr("Прекъснато. Нищо не е изпълнено.")
                : Tr("Връзката е затворена. Провери структурата при следващото свързване.");
        }
        catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException)
        {
            status.Text = error.Message;
            ToolTip.SetTip(status, error.Message);
        }
        finally
        {
            running = null;
            UpdateControls();
        }
        if (done && created is not null)
            await created(name);
        else if (done && await LoadAsync(changed: true))
            status.Text = Tr("Структурата е променена.");
    }
}
