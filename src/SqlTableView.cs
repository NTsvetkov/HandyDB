using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;

namespace HandyDb;

internal sealed class SqlTableView : UserControl, ISaves, ISearches
{
    private readonly SqlTable table;
    private readonly TextBlock status = Ui.MutedText("");
    private readonly TextBlock range = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button previous = Ui.IconButton(Ui.Icons.Previous, Tr("Предишна страница · Ctrl+←"));
    private readonly Button next = Ui.IconButton(Ui.Icons.Next, Tr("Следваща страница · Ctrl+→"));
    private readonly Button reload = Ui.Button(Tr("Обнови"), Ui.Icons.Refresh, tip: "F5");
    private readonly LateFocus late;
    private readonly TextBlock filterLabel = Ui.Text(Tr("Филтър"));
    private readonly Avalonia.Controls.Primitives.ToggleButton filterToggle = new()
    {
        MinHeight = 28, Padding = new Thickness(10, 0), VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly WrapPanel tools = Ui.Tools();
    private readonly ContentControl context = new();
    private readonly ComboBox sizes = new() { ItemsSource = new[] { 100, 250, 500, 1000 }, SelectedItem = 1000 };
    private readonly DockPanel content = new();
    private static readonly string[] OperatorLabels = ["=", Tr("съдържа"), ">", "<", "IS NULL", "IS NOT NULL"];
    private const int MaxConditions = 32;
    private readonly ComboBox match = new()
    {
        ItemsSource = new[] { Tr("Всички условия (AND)"), Tr("Поне едно условие (OR)") }, SelectedIndex = 0
    };
    private readonly Button addFilter = Ui.Button(Tr("Условие"), Ui.Icons.Plus);
    private readonly Button applyFilter = Ui.Button(Tr("Приложи"), primary: true);
    private readonly Button clearFilter = Ui.Button(Tr("Изчисти"));
    private readonly WrapPanel filterBar = new() { ItemSpacing = 12, LineSpacing = 4, Margin = new Thickness(10, 5) };
    private readonly StackPanel conditionRows = new() { Spacing = 4 };
    private readonly List<ConditionEditor> conditions = [];
    private SqlFilterGroup? activeFilter;

    private sealed record ConditionEditor(WrapPanel Row, ComboBox Column, ComboBox Operator, TextBox Value, Button Remove);

    private TableEditor? editor;
    private bool editable;
    // Само за таблици без отмяна (MyISAM, Aria), след изрично потвърждение в този таб.
    private bool unlocked;
    private WriteAccess? access;
    // Изборът остава, когато редакторът се създава наново.
    private bool collecting = AppSettings.Current.CollectChanges;
    private Control[] editorButtons = [];
    private readonly Button unlock = Ui.Button(Tr("Разреши запис"), Ui.Icons.Edit, tip: Tr("Отключва редактирането на тази таблица"));
    private SqlColumn[] columns = [];
    private long offset;
    private int size = 1000;
    private int? sort;
    private bool descending;
    private bool hasNext;
    private int shown;
    private long? total;
    private bool approximate;
    private CancellationTokenSource? counting;
    private bool loaded;
    private TaskCompletionSource? loading;
    private bool Busy => loading is not null;

    public bool CanClose() => editor?.CanClose() ?? true;
    public async Task<bool> CloseAsync()
    {
        if (editor is not null && !await editor.CloseAsync())
            return false;
        StopCounting();
        return true;
    }
    public void StopCounting() => counting?.Cancel();
    public TableEditor? Editor => editor;
    public Task SaveAsync() => Busy || editor is null ? Task.CompletedTask : editor.SaveAsync();

    /// <summary>Отваря филтъра с курсор в първата стойност.</summary>
    public void Find()
    {
        if (!filterToggle.IsEnabled)
            return;
        if (filterToggle.IsChecked == true && conditions.Count > 0)
            conditions[0].Value.Focus();
        filterToggle.IsChecked = true;
    }
    public void FocusGrid()
    {
        if (Busy || editor is null)
            late.Request();
        else
            editor.FocusGrid();
    }

    /// <summary>Чете страницата наново. При незаписани промени първо пита.</summary>
    public async Task ReloadAsync()
    {
        if (Busy || editor is not null && !await editor.CloseAsync())
            return;
        if (await LoadPageAsync(offset, size, sort, descending, activeFilter, keepPlace: true))
            _ = CountAsync();
    }

    public SqlTableView(SqlTable table)
    {
        this.table = table;
        late = new LateFocus(this);
        filterToggle.Content = Ui.Row(Ui.Icon(Ui.Icons.Filter), filterLabel);
        filterBar.Children.Add(new ScrollViewer
        {
            MaxHeight = 124, Content = conditionRows,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        });
        var filterActions = Ui.Row(addFilter, match, clearFilter, applyFilter);
        filterActions.VerticalAlignment = VerticalAlignment.Top;
        filterBar.Children.Add(filterActions);
        var filterPanel = new Border { Child = filterBar, IsVisible = false, BorderThickness = new Thickness(0, 0, 0, 1) }
            .Use(Border.BorderBrushProperty, Ui.Line).Use(Border.BackgroundProperty, Ui.Side);
        filterToggle.IsCheckedChanged += (_, _) =>
        {
            filterPanel.IsVisible = filterToggle.IsChecked == true;
            if (filterPanel.IsVisible && conditions.Count > 0)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => conditions[0].Value.Focus());
        };
        addFilter.Click += (_, _) => AddCondition();
        applyFilter.Click += async (_, _) => await ApplyFilterAsync();
        clearFilter.Click += async (_, _) =>
        {
            if (activeFilter is not null && !await LoadPageAsync(0, size, sort, descending, null))
                return;
            ResetConditions();
        };

        unlock.IsVisible = false;
        unlock.Click += async (_, _) => await UnlockAsync();
        tools.Children.Add(unlock);
        tools.Children.Add(reload);
        tools.Children.Add(filterToggle);
        tools.Children.Add(CsvExport.Button(status, Tr("Записва във файл всички редове по текущия филтър и подредба"), () =>
        {
            if (columns.Length == 0)
                return null;
            var (exportSort, exportDescending, exportFilter) = (sort, descending, activeFilter);
            return (table.Name, (delimiter, path, progress, token) => table.Browser.ExportAsync(table, columns,
                exportSort, exportDescending, exportFilter, delimiter, path, progress, token),
                table.Browser is MySqlBrowser browser ? (path, progress, token) => browser.ExportSqlAsync(table, columns,
                    exportSort, exportDescending, exportFilter, path, progress, token) : null);
        }));
        var info = Ui.IconButton(Ui.Icons.Info, Tr("Информация за таблицата"));
        info.Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window owner)
                new InfoWindow(InfoTarget.Of(table)).Show(owner);
        };
        tools.Children.Add(info);
        ShowContext();
        var pager = Ui.Row(previous, range, next, sizes, Ui.MutedText(Tr("реда")));

        previous.Click += async (_, _) => await LoadAsync(Math.Max(0, offset - size), size, sort, descending);
        next.Click += async (_, _) => await LoadAsync(offset + size, size, sort, descending);
        reload.Click += async (_, _) => await ReloadAsync();
        sizes.SelectionChanged += async (_, _) =>
        {
            if (!Busy && sizes.SelectedItem is int selected && selected != size)
                await LoadAsync(0, selected, sort, descending);
        };

        var layout = new DockPanel();
        var toolbar = Ui.Toolbar(tools, context);
        var statusBar = Ui.StatusBar(status, pager);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(filterPanel, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        layout.Children.Add(toolbar);
        layout.Children.Add(filterPanel);
        layout.Children.Add(statusBar);
        layout.Children.Add(content);
        Content = layout;

        AttachedToVisualTree += async (_, _) =>
        {
            if (!loaded && !Busy)
                await LoadAsync(0, size, sort, descending);
        };
        UpdateControls();
    }

    private void ShowContext()
    {
        var chip = editable ? Ui.Chip(unlocked ? Tr("Запис без отмяна") : Tr("Записът е разрешен"), Ui.Icons.Edit, Ui.Warning)
            : Ui.Chip(Tr("Само за четене") + (access is null ? "" : $" · {access.Label}"), Ui.Icons.Lock, Ui.Muted);
        var about = unlocked ? Tr($"{access!.Label}: при грешка вече записаните редове остават.") : access?.Reason;
        ToolTip.SetTip(chip, about);
        Control shown = access is null ? chip
            : !table.Browser.Writable || editable ? Ui.SwitchChip(chip, table.Browser, editable ? about : null)
            : access.WithoutRollback ? Ui.ChipButton(chip, about!, _ => UnlockAsync()) : chip;
        unlock.IsVisible = !editable && access?.WithoutRollback == true;
        context.Content = Ui.Context($"{table.Browser.Name} / {table.Schema}", shown);
    }

    private async Task UnlockAsync()
    {
        if (Busy || access is not { WithoutRollback: true } ||
            !await ConfirmAsync(Tr("Запис без отмяна"),
                Tr($"Таблицата {table.Name} е {access.Label}. При нея сървърът не може да отмени вече записаното: ако записваш или " +
                $"изтриваш няколко реда и възникне грешка, готовите дотогава остават. Handy DB ще покаже колко са.\n\n" +
                $"Проверката за чужда промяна работи и тук. Преди по-големи промени направи копие на таблицата."), Tr("Разреши запис")))
            return;
        unlocked = editable = true;
        await ReopenAsync();
        FocusGrid();
    }

    /// <summary>Проверява наново дали таблицата може да се редактира, след като типът ѝ е сменен.</summary>
    public Task RefreshAccessAsync() => RefreshAsync();

    /// <summary>След като записът за връзката е разрешен или забранен. Незаписаните промени вече са решени.</summary>
    public Task WritesSwitchedAsync() => RefreshAsync(loadedOnly: true);

    /// <summary>Зарежда таблицата отначало, след като колоните ѝ са променени.</summary>
    public Task RefreshColumnsAsync() => RefreshAsync(resetColumns: true);

    private async Task RefreshAsync(bool resetColumns = false, bool loadedOnly = false)
    {
        // Започнатото четене още ползва колоните и бутоните на стария редактор.
        // Изчакваме и при застъпване на няколко обновявания след промяна на структурата.
        while (loading is { } page)
            await page.Task;
        if (loadedOnly && !loaded || !CanClose())
            return;
        if (resetColumns)
        {
            columns = [];
            conditions.Clear();
            conditionRows.Children.Clear();
            activeFilter = null;
            sort = null;
            descending = false;
        }
        unlocked = editable = false;
        access = null;
        await ReopenAsync();
        _ = CountAsync();
    }

    /// <summary>След запис от SQL таб. При същите колони филтърът, подредбата и страницата остават.</summary>
    public async Task RefreshChangedAsync()
    {
        try
        {
            var found = await table.Browser.ColumnsAsync(table);
            if (columns.Length > 0 && found.Length == columns.Length && found.Zip(columns).All(pair => pair.First with { Choices = null } == pair.Second with { Choices = null } &&
                (pair.First.Choices ?? []).SequenceEqual(pair.Second.Choices ?? [])))
            {
                await ReloadAsync();
                return;
            }
        }
        catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException or OperationCanceledException)
        {
            // Причината ще излезе в самия таб при четенето.
        }
        if (CanClose())
            await RefreshColumnsAsync();
    }

    private async Task ReopenAsync()
    {
        // Редакторът се създава наново, вече с бутоните за запис и с пълните стойности.
        tools.Children.RemoveAll(editorButtons);
        content.Children.Clear();
        // Редакторът само за четене не знае какво е избрано, затова не променя запомненото.
        if (editor is { CanCollect: true })
            collecting = editor.Collecting;
        editor = null;
        await LoadAsync(offset, size, sort, descending);
    }

    private RowSaver Saver => new(this, table, columns, status, unlocked);

    private async Task<bool> SaveAsync(DemoRow[] rows)
    {
        var added = rows.Count(row => row.IsNew);
        try
        {
            return await Saver.SaveAsync(rows);
        }
        finally
        {
            // Записаният ред вече не е нов.
            ChangeTotal(added - rows.Count(row => row.IsNew));
        }
    }

    private async Task<bool> CommitAsync(RowBatch batch)
    {
        var added = batch.Saved.Count(row => row.IsNew);
        if (!await Saver.CommitAsync(batch))
            return false;
        ChangeTotal(added - batch.Deleted.Count);
        return true;
    }

    private async Task<bool> DeleteAsync(DemoRow[] rows)
    {
        try
        {
            if (!await Saver.DeleteAsync(rows))
                return false;
        }
        catch (PartialWriteException partial)
        {
            ChangeTotal(-partial.Done);
            throw;
        }
        ChangeTotal(-rows.Length);
        return true;
    }

    private async Task<bool> ConfirmAsync(string title, string question, string action, IEnumerable<SqlStatement>? statements = null) =>
        TopLevel.GetTopLevel(this) is Window owner && await Ui.ConfirmAsync(owner, title, question, action,
            statements is null ? null : string.Join("\n\n", statements.Select(statement => statement.Render())));

    private void AddCondition()
    {
        if (conditions.Count >= MaxConditions)
            return;

        var column = new ComboBox
        {
            ItemsSource = columns.Select(item => item.Name).ToArray(),
            SelectedIndex = 0, MinWidth = 135, MaxWidth = 240
        };
        var operation = new ComboBox { ItemsSource = OperatorLabels, SelectedIndex = 0, MinWidth = 120 };
        var value = new TextBox { PlaceholderText = Tr("Стойност"), Width = 165 };
        var remove = Ui.IconButton(Ui.Icons.Close, Tr("Премахни условието"));
        var row = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, Children = { column, operation, value, remove } };
        var condition = new ConditionEditor(row, column, operation, value, remove);
        conditions.Add(condition);
        conditionRows.Children.Add(row);
        operation.SelectionChanged += (_, _) =>
            value.IsEnabled = (FilterOperator)operation.SelectedIndex is not (FilterOperator.IsNull or FilterOperator.IsNotNull);
        remove.Click += (_, _) =>
        {
            conditions.Remove(condition);
            conditionRows.Children.Remove(row);
            UpdateControls();
        };
        value.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            await ApplyFilterAsync();
        };
        UpdateControls();
    }

    private void ResetConditions()
    {
        conditions.Clear();
        conditionRows.Children.Clear();
        match.SelectedIndex = 0;
        AddCondition();
    }

    private Task ApplyFilterAsync()
    {
        List<SqlFilter> filters = [];
        foreach (var condition in conditions)
        {
            if (condition.Column.SelectedIndex < 0 || condition.Operator.SelectedIndex < 0)
                return Task.CompletedTask;

            var operation = (FilterOperator)condition.Operator.SelectedIndex;
            var value = condition.Value.Text ?? "";
            if (value.Length == 0 && operation is FilterOperator.Greater or FilterOperator.Less or FilterOperator.Contains)
            {
                status.Text = Tr($"Въведи стойност за условие {filters.Count + 1}.");
                condition.Value.Focus();
                return Task.CompletedTask;
            }
            filters.Add(new SqlFilter(condition.Column.SelectedIndex, operation, value));
        }

        return LoadPageAsync(0, size, sort, descending, filters.Count == 0
            ? null : new SqlFilterGroup(match.SelectedIndex == 1, filters.ToArray()));
    }

    private async Task<bool> MovePageAsync(int direction)
    {
        if (Busy || (direction < 0 ? offset == 0 : !hasNext))
            return false;
        var moved = await LoadAsync(Math.Max(0, offset + direction * size), size, sort, descending);
        FocusGrid();
        return moved;
    }

    private Task<bool> LoadAsync(long requestedOffset, int requestedSize, int? requestedSort, bool requestedDescending) =>
        LoadPageAsync(requestedOffset, requestedSize, requestedSort, requestedDescending, activeFilter);

    private async Task<bool> LoadPageAsync(long requestedOffset, int requestedSize, int? requestedSort,
        bool requestedDescending, SqlFilterGroup? requestedFilter, bool keepPlace = false)
    {
        if (Busy)
            return false;
        if (!(editor is { Collecting: true } ? await editor.CloseAsync() : CanClose()) || Busy)
        {
            if (!Busy)
                sizes.SelectedItem = size;
            return false;
        }

        var request = loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Таблицата е изключена, докато зарежда, и губи фокуса.
        var focused = editor?.HasFocus == true;
        UpdateControls();
        if (focused)
            late.Request();
        status.Text = Tr("Зареждане…");
        try
        {
            if (columns.Length == 0)
            {
                columns = await table.Browser.ColumnsAsync(table);
                if (columns.Length > 0)
                    AddCondition();
            }
            if (columns.Length == 0)
                throw new InvalidOperationException(Tr("Таблицата няма достъпни колони."));

            if (access is null)
            {
                access = await table.Browser.WriteAccessAsync(table, columns);
                editable = access.Reason is null;
            }

            var page = await table.Browser.PageAsync(table, columns, requestedSort,
                requestedDescending, requestedSize, requestedOffset, requestedFilter, fullValues: editable);
            if (page.Rows.Length == 0 && requestedOffset > 0)
            {
                requestedOffset = 0;
                page = await table.Browser.PageAsync(table, columns, requestedSort,
                    requestedDescending, requestedSize, requestedOffset, requestedFilter, fullValues: editable);
            }

            offset = requestedOffset;
            size = requestedSize;
            sort = requestedSort;
            descending = requestedDescending;
            hasNext = page.HasNext;
            var recount = !loaded || activeFilter != requestedFilter;
            activeFilter = requestedFilter;
            if (activeFilter is { } group)
            {
                var details = group.Conditions.Select(filter =>
                {
                    var valueLabel = filter.Operator is FilterOperator.IsNull or FilterOperator.IsNotNull
                        ? "" : $" „{filter.Value}“";
                    return $"{columns[filter.Column].Name} {OperatorLabels[(int)filter.Operator]}{valueLabel}";
                });
                ToolTip.SetTip(filterToggle, Tr("Активен филтър: ") + string.Join(group.MatchAny ? " OR " : " AND ", details));
            }
            if (editor is null)
            {
                var model = new DemoTable(table.Browser.Name, table.Schema, table.Name,
                    columns.Select(table.Browser.Describe).ToArray(), []);
                editor = new TableEditor(model,
                    editable ? SaveAsync : null,
                    async column =>
                    {
                        // Нагоре, надолу и пак без подредба. Без нея редовете са по ключа, затова той започва направо от надолу.
                        // При ключ от няколко колони подредбата е по всички заедно и всяка от тях започва от нагоре.
                        var sorted = sort == column || sort is null && columns[column].Primary && columns.Count(other => other.Primary) == 1;
                        await LoadAsync(0, size, sorted && descending ? null : column, sorted && !descending);
                    },
                    columns.Select(column => column.Primary).ToArray(), readOnly: !editable, hostStatus: status,
                    deleteLive: editable ? DeleteAsync : null, pageLive: MovePageAsync,
                    commitLive: editable && !unlocked ? CommitAsync : null, collecting: collecting,
                    cannotCollect: unlocked ? Tr($"Таблицата е {access!.Label}. Сървърът не може да отмени част от промените при грешка, затова общ запис няма.") : null)
                {
                    Inserts = rows => CopyAs.Inserts(table, columns, rows, shortened: !editable),
                    Shortened = !editable
                };
                editorButtons = editor.Buttons.Children.ToArray();
                editor.Buttons.Children.Clear();
                tools.Children.InsertRange(0, editorButtons);
                content.Children.Add(editor);
                ShowContext();
            }
            editor.ShowLivePage(page, offset, sort, descending, keepPlace);

            shown = page.Rows.Length;
            if (recount)
                _ = CountAsync();
            ShowRange();
            if (page.Rows.Length == 0)
                status.Text = activeFilter is null ? Tr("Таблицата е празна.") : Tr("Няма редове по филтъра.");
            if (!columns.Any(column => column.Primary))
                status.Text = Tr("Таблицата няма първичен ключ. Редът между страниците може да се променя.");
            loaded = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            status.Text = Tr("Връзката е затворена.");
            return false;
        }
        catch (Exception error) when (error is System.Data.Common.DbException or
                                      InvalidOperationException or FormatException or OverflowException)
        {
            status.Text = Tr("Грешка при четене: ") + error.Message;
            return false;
        }
        finally
        {
            sizes.SelectedItem = size;
            loading = null;
            request.SetResult();
            UpdateControls();
            if (late.Take())
            {
                // Новата таблица влиза в прозореца едва след подреждането.
                UpdateLayout();
                editor?.FocusGrid();
            }
        }
    }

    // Страницата се показва веднага, а броят се допълва, когато сървърът го изчисли.
    private async Task CountAsync(bool changed = false)
    {
        counting?.Cancel();
        total = null;
        approximate = false;
        if (!changed && !hasNext && (shown > 0 || offset == 0))
        {
            total = offset + shown;
            ShowRange();
            return;
        }

        var request = counting = new CancellationTokenSource();
        ShowRange();
        try
        {
            if (activeFilter is null && await table.Browser.EstimateAsync(table, request.Token) is { } estimate && request == counting)
            {
                (total, approximate) = (estimate, true);
                ShowRange();
            }
            var exact = await table.Browser.CountAsync(table, columns, activeFilter, request.Token);
            if (request == counting)
                (total, approximate) = (exact, false);
        }
        catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException or OperationCanceledException
            or FormatException or OverflowException)
        {
            // Без точен брой остава приблизителният, ако сървърът го е дал.
        }
        finally
        {
            if (request == counting)
            {
                counting = null;
                ShowRange();
            }
        }
    }

    private void ChangeTotal(long difference)
    {
        if (difference == 0)
            return;
        // Новият ред може да не отговаря на филтъра, затова тогава се брои наново.
        if (counting is not null || activeFilter is not null)
            _ = CountAsync(changed: true);
        else if (total is { } known)
            total = known + difference;
        ShowRange();
    }

    private void ShowRange()
    {
        var page = shown == 0 ? "0" : $"{offset + 1:N0}–{offset + shown:N0}";
        var count = total is { } known ? (approximate ? "≈" : "") + known.ToString("N0") : counting is null ? "?" : "…";
        range.Text = Tr($"{page} от {count}") + (activeFilter is null ? "" : Tr(" по филтъра"));
        ToolTip.SetTip(range, (activeFilter is null ? Tr("Редове в цялата таблица") : Tr("Редове, които отговарят на филтъра")) +
            (counting is not null ? Tr(" · броенето продължава") : approximate ? Tr(" · приблизителен брой от сървъра") : ""));
    }

    private void UpdateControls()
    {
        // Бутоните за запис и изтриване са преместени извън редактора. Старите редове
        // не бива да се променят, докато се чете страницата, която ще ги замени.
        tools.IsEnabled = !Busy;
        previous.IsEnabled = !Busy && offset > 0;
        next.IsEnabled = !Busy && hasNext;
        reload.IsEnabled = !Busy;
        sizes.IsEnabled = !Busy;
        if (editor is not null)
            editor.IsEnabled = !Busy;
        filterBar.IsEnabled = !Busy && columns.Length > 0;
        addFilter.IsEnabled = conditions.Count < MaxConditions;
        applyFilter.IsEnabled = conditions.Count > 0 || activeFilter is not null;
        clearFilter.IsEnabled = conditions.Count > 0 || activeFilter is not null;
        match.IsVisible = conditions.Count > 1;
        filterToggle.IsEnabled = columns.Length > 0;
        filterLabel.Text = activeFilter is { } active ? Tr($"Филтър ({active.Conditions.Count})") : Tr("Филтър");
        if (activeFilter is null)
            ToolTip.SetTip(filterToggle, "Ctrl+F");
    }
}
