using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using Avalonia.VisualTree;

namespace HandyDb;

internal sealed class SqlQueryView : UserControl, ISearches, ISaves
{
    public SqlBrowser Browser { get; }
    private readonly string schema;
    public string Schema => schema;
    private readonly Dictionary<string, IReadOnlyList<SqlTableInfo>?> knownTables = [];
    private CompletionWindow? completion;
    private string inHistory = "";
    private readonly TextEditor editor;
    private readonly Button format = Ui.Button(Tr("Подреди"), Ui.Icons.Format,
        tip: Tr("Подрежда маркирания текст или целия редактор · Shift+Alt+F"));
    private readonly Button history = Ui.Button(Tr("История"), Ui.Icons.History, tip: Tr("Изпълнени заявки · Ctrl+H"));
    private readonly Button run = Ui.Button(Tr("Изпълни"), Ui.Icons.Run, primary: true, tip: Tr("Ctrl+Enter или F5"));
    private readonly Button cancel = Ui.Button(Tr("Прекъсни"), Ui.Icons.Stop);
    private readonly TextBlock status = Ui.MutedText("");
    private readonly Button copy = Ui.Button(Tr("Копирай"), Ui.Icons.Copy, tip: "Ctrl+C");
    private readonly Button edit = Ui.Button(Tr("Редактирай"), Ui.Icons.Edit,
        tip: Tr("Редовете могат да се променят, когато заявката е към една таблица и в нея е първичният ѝ ключ · F2 или двоен клик върху клетка"));
    private readonly TabControl results;
    private bool opening;
    private readonly StackPanel messages = new() { Spacing = 6, Margin = new Thickness(12, 8) };
    private readonly TabItem messagesTab = Ui.Tab(Tr("Съобщения"), null, result: true);
    private CancellationTokenSource? running;
    private readonly Func<Task>? changed;
    private readonly Button files = Ui.Button(Tr("Файл"), Ui.Icons.File, tip: Tr("Отваря и записва SQL текста като файл"));
    private SqlTextFile? file;
    private bool saving;

    /// <summary>Файлът, от който е текстът, ако има такъв.</summary>
    public SqlTextFile? File => file;
    public bool HasUnsavedFile => file is not null && !editor.Document.UndoStack.IsOriginalFile;
    public bool IsSaving => saving || Results.Any(view => view.Editor.IsSaving);
    /// <summary>Сменен е файлът или това дали е записан.</summary>
    public event Action? FileChanged;
    /// <summary>Показва таба, в който файлът вече е отворен. False, ако няма такъв.</summary>
    public Func<string, bool>? ShowOpened { get; init; }
    /// <summary>Отваря файла в нов таб.</summary>
    public Action<SqlTextFile>? OpenInNew { get; init; }
    /// <summary>В момента се изпълнява запис.</summary>
    public bool IsWriting { get; private set; }

    private readonly ContentControl context = new();

    /// <summary>Показва дали записът е разрешен, след като се смени.</summary>
    public void ShowContext()
    {
        context.Content = Ui.Context($"{schema} · {Browser.Name}", Ui.WriteChip(Browser));
        if (Browser.AllowWrites)
            return;
        foreach (var view in Results.Where(view => view.Edit is not null))
            Fill(view, view.Result with { Rows = view.Editor.StoredRows });
        ShowActions();
    }

    /// <param name="changed">Обновява дървото и отворените табове след запис.</param>
    public SqlQueryView(SqlBrowser browser, string schema, Func<Task>? changed = null)
    {
        this.changed = changed;
        Browser = browser;
        this.schema = schema;
        editor = NewEditor(browser.Dialect);
        status.TextWrapping = TextWrapping.Wrap;
        cancel.IsEnabled = false;
        copy.IsVisible = false;
        copy.Click += async (_, _) =>
        {
            if (Selected is { } shown)
                await shown.Editor.CopySelection();
        };
        var export = CsvExport.Button(status, Tr("Изпълнява заявката отново и записва всички редове във файл"), () =>
            Selected?.Statement is { } statement
                ? (Tr("заявка"), (delimiter, path, progress, token) => Browser.ExportAsync(schema, statement, delimiter, path, progress, token), null) : null);
        export.IsVisible = false;
        edit.IsVisible = false;
        edit.Click += async (_, _) =>
        {
            if (Selected is { } shown)
                await EditAsync(shown);
        };
        var extras = Ui.Row(edit, copy, export);
        extras.Margin = new Thickness(0, 0, 10, 0);
        results = Ui.Tabs(extras, results: true);
        results.SelectionChanged += (_, _) =>
        {
            ShowActions();
            export.IsVisible = Selected?.Statement is not null;
        };
        var toolbar = Ui.Toolbar(Ui.Tools(run, cancel, format, history, files, Ui.MutedText(Tr("Ctrl+Enter или F5"))),
            context);
        ShowContext();
        run.Click += async (_, _) => await RunAsync();
        cancel.Click += (_, _) => Stop();
        format.Click += (_, _) => FormatSql();
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void AddFile(string label, KeyGesture gesture, Func<Task> action)
        {
            var item = new MenuItem { Header = label, InputGesture = gesture };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        AddFile(Tr("Отвори…"), new KeyGesture(Key.O, KeyModifiers.Control), OpenFileAsync);
        AddFile(Tr("Запиши"), new KeyGesture(Key.S, KeyModifiers.Control), SaveAsync);
        AddFile(Tr("Запиши като…"), new KeyGesture(Key.S, KeyModifiers.Control | KeyModifiers.Shift), () => SaveFileAsync(choose: true));
        files.Flyout = menu;
        // Ctrl+S идва от прозореца.
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.O && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                await OpenFileAsync();
            }
            else if (e.Key == Key.S && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                e.Handled = true;
                await SaveFileAsync(choose: true);
            }
        }, RoutingStrategies.Tunnel);
        editor.Document.UndoStack.PropertyChanged += (_, e) =>
        {
            if (file is not null && e.PropertyName == nameof(AvaloniaEdit.Document.UndoStack.IsOriginalFile))
                FileChanged?.Invoke();
        };
        history.Click += async (_, _) => await ShowHistoryAsync();
        editor.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Shift | KeyModifiers.Alt))
            {
                e.Handled = true;
                FormatSql();
                return;
            }
            if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                ShowCompletion(requested: true);
                return;
            }
            if (e.Key == Key.H && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                await ShowHistoryAsync();
                return;
            }
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Control)
                return;
            e.Handled = true;
            await RunAsync();
        }, RoutingStrategies.Tunnel);

        editor.TextArea.TextEntered += (_, e) =>
        {
            if (e.Text is not { Length: > 0 } text)
                return;
            if (text == "." || completion is null && (char.IsLetterOrDigit(text[^1]) || text[^1] == '_'))
                ShowCompletion(requested: false);
            else if (completion is { } open && (!char.IsLetterOrDigit(text[^1]) && text[^1] != '_' ||
                     !IsUseful(open, editor.Document.GetText(open.StartOffset, editor.CaretOffset - open.StartOffset))))
                open.Hide();
        };
        DetachedFromVisualTree += (_, _) => completion?.Hide();
        _ = TablesOf(schema);

        messagesTab.Content = new ScrollViewer
        {
            Content = messages,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        results.Items.Add(messagesTab);
        results.SelectedItem = messagesTab;

        var body = new Grid { RowDefinitions = new RowDefinitions("2*,5,3*") };
        body.Children.Add(editor);
        var splitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        }.Use(BackgroundProperty, Ui.Line);
        Grid.SetRow(splitter, 1);
        body.Children.Add(splitter);
        Grid.SetRow(results, 2);
        body.Children.Add(results);

        var layout = new DockPanel();
        var statusBar = Ui.StatusBar(status, null);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        status.Text = Tr("Маркирай заявките за изпълнение или изпълни целия редактор.");
        layout.Children.Add(toolbar);
        layout.Children.Add(statusBar);
        layout.Children.Add(body);
        Content = layout;
    }

    /// <summary>Редактор с цветовете и номерата на редовете, общ за SQL таба и кода на процедурите.</summary>
    public static TextEditor NewEditor(SqlDialect dialect)
    {
        var editor = new TextEditor
        {
            FontFamily = Ui.Mono, FontSize = 14, ShowLineNumbers = true, WordWrap = false, Padding = new Thickness(4, 6),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Options = { ConvertTabsToSpaces = true, IndentationSize = 4, EnableHyperlinks = false, EnableEmailHyperlinks = false }
        };
        editor.Use(ForegroundProperty, "TextControlForeground").Use(BackgroundProperty, Ui.Main);
        editor.Use(TextEditor.LineNumbersForegroundProperty, Ui.Muted);
        editor.TextArea.TextView.Margin = new Thickness(8, 0, 0, 0);
        editor.TextArea.TextView.LineTransformers.Add(new SqlColorizer(key =>
            editor.TryFindResource(key, editor.ActualThemeVariant, out var value) ? value as IBrush : null, dialect));
        // Отворена кавичка или коментар променя цвета и на следващите редове.
        editor.TextChanged += (_, _) => editor.TextArea.TextView.Redraw();
        editor.ActualThemeVariantChanged += (_, _) => editor.TextArea.TextView.Redraw();
        return editor;
    }

    public void FocusEditor() => editor.TextArea.Focus();
    public void Find() => Find(editor);

    public static void Find(TextEditor editor)
    {
        if (editor.SearchPanel is not { } panel)
            return;
        panel.Open();
        // Полето за търсене се появява чак след подредбата.
        Avalonia.Threading.Dispatcher.UIThread.Post(panel.Reactivate, Avalonia.Threading.DispatcherPriority.Input);
    }

    // Първото извикване за дадена база започва зареждането. Списъкът се показва отново, ако курсорът още чака.
    private IReadOnlyList<SqlTableInfo>? TablesOf(string database)
    {
        if (!knownTables.TryGetValue(database, out var tables))
        {
            knownTables[database] = null;
            _ = LoadAsync();
        }
        return tables;

        async Task LoadAsync()
        {
            var caret = editor.CaretOffset;
            try
            {
                knownTables[database] = await Browser.TablesAsync(database);
                if (editor.TextArea.IsFocused && caret > 0 && editor.CaretOffset == caret)
                    ShowCompletion(requested: false);
            }
            catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException or OperationCanceledException)
            {
                // Без списъка остават командите. Следващото дописване опитва отново.
                knownTables.Remove(database);
            }
        }
    }

    private void ShowCompletion(bool requested)
    {
        completion?.Hide();
        var caret = editor.CaretOffset;
        var sql = editor.Text;
        var items = SqlCompletion.Suggest(sql, caret, schema, Browser.Databases, TablesOf, out var start, Browser.Dialect);
        var word = sql[start..caret];
        if (!requested && word.Length < 2 && (start == 0 || sql[start - 1] != '.'))
            return;
        var matches = items.Where(item => item.Text.Contains(word, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length == 0 || !requested && matches.Length == 1 && matches[0].Insert.Equals(word, StringComparison.OrdinalIgnoreCase))
        {
            if (requested)
                status.Text = Tr("Няма предложения за това място.");
            return;
        }

        var window = new CompletionWindow(editor.TextArea)
        {
            StartOffset = start, EndOffset = caret, Width = 360, MaxHeight = 260, CloseWhenCaretAtBeginning = !requested
        };
        foreach (var item in items)
            window.CompletionList.CompletionData.Add(new SqlCompletionItem(item));
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(completion, window))
                completion = null;
        };
        completion = window;
        Zoom.ScaleOffset(window);
        window.Show();
        window.CompletionList.SelectItem(word);
    }

    // Когато думата вече е написана докрай, списъкът само би задържал Enter.
    private static bool IsUseful(CompletionWindow window, string word) => window.CompletionList.CurrentList is not { } items ||
        items.Count > 1 || items.Count == 1 && !(items[0] is SqlCompletionItem item &&
            item.Suggestion.Insert.Equals(word, StringComparison.OrdinalIgnoreCase));

    private void FormatSql()
    {
        var selected = editor.SelectionLength > 0;
        var start = selected ? editor.SelectionStart : 0;
        var length = selected ? editor.SelectionLength : editor.Document.TextLength;
        var source = editor.Document.GetText(start, length);
        if (string.IsNullOrWhiteSpace(source))
            return;
        if (SqlText.Format(source, Browser.Dialect) is not { } formatted)
        {
            status.Text = Tr("Заявката не беше подредена. Провери дали всички кавички и скоби са затворени.");
            return;
        }
        // Една замяна, за да я върне едно Ctrl+Z.
        if (formatted != source)
            editor.Document.Replace(start, length, formatted);
        if (selected)
            editor.Select(start, formatted.Length);
        status.Text = Tr("Заявката е подредена. Ctrl+Z връща предишния вид.");
        FocusEditor();
    }

    private async Task ShowHistoryAsync()
    {
        completion?.Hide();
        if (TopLevel.GetTopLevel(this) is not Window owner || await new HistoryDialog(await Task.Run(QueryHistory.Read)).ShowDialog<string?>(owner) is not { } sql)
            return;
        // Добавя се в края, за да не изтрие вече написаното, и остава маркирана за Ctrl+Enter.
        var current = editor.Document.Text;
        var separator = string.IsNullOrWhiteSpace(current) ? "" : current.TrimEnd().EndsWith(';') ? "\n\n" : ";\n\n";
        var start = current.TrimEnd().Length;
        editor.Document.Replace(start, current.Length - start, separator + sql);
        editor.Select(start + separator.Length, sql.Length);
        editor.TextArea.Caret.BringCaretToView();
        FocusEditor();
    }

    public void Stop() => running?.Cancel();

    /// <summary>Показва текста на файла вместо сегашния.</summary>
    public void Show(SqlTextFile opened)
    {
        completion?.Hide();
        editor.Text = opened.Text;
        file = opened;
        editor.Document.UndoStack.MarkAsOriginalFile();
        status.Text = Tr($"Отворен е {opened.Path} ({opened.EncodingName}).");
        FileChanged?.Invoke();
    }

    private static readonly FilePickerFileType[] FileTypes = [new("SQL") { Patterns = ["*.sql"] }, new(Tr("Всички файлове")) { Patterns = ["*"] }];

    private async Task OpenFileAsync()
    {
        completion?.Hide();
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;
        var chosen = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = Tr("Отваряне на SQL файл"), FileTypeFilter = FileTypes });
        if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path)
            await OpenFileAsync(path);
    }

    /// <summary>Отваря файла тук, ако редакторът е празен, а иначе в нов таб.</summary>
    public async Task OpenFileAsync(string path)
    {
        if (ShowOpened?.Invoke(path) == true)
            return;
        try
        {
            var opened = await Task.Run(() => SqlTextFile.Read(path));
            if (OpenInNew is null || file is null && !saving && !IsWriting && string.IsNullOrWhiteSpace(editor.Text))
            {
                Show(opened);
                FocusEditor();
            }
            else
                OpenInNew(opened);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            status.Text = Tr("Файлът не беше отворен: ") + error.Message;
        }
    }

    /// <summary>В редактиран резултат записва редовете, а иначе текста.</summary>
    public Task SaveAsync() => Selected is { Edit: not null } view && (view.IsKeyboardFocusWithin || view.Editor.HasFocus) ? view.Editor.SaveAsync() : SaveFileAsync();

    /// <summary>Записва текста във файла му. Ако още няма файл или choose е true, първо пита къде.</summary>
    public async Task<bool> SaveFileAsync(bool choose = false)
    {
        if (saving || TopLevel.GetTopLevel(this) is not Window owner)
            return false;
        saving = true;
        try
        {
            var path = file?.Path;
            string? replaced = null;
            var picked = choose || path is null;
            if (picked)
            {
                var chosen = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = Tr("Записване на SQL файл"), SuggestedFileName = file?.Name ?? Tr("заявка") + ".sql", DefaultExtension = "sql",
                    ShowOverwritePrompt = true, FileTypeChoices = FileTypes
                });
                path = chosen?.TryGetLocalPath();
                if (path is null)
                    return false;
            }
            else if ((replaced = await Task.Run(() => SqlTextFile.PrintOf(path!))) != file!.Print && !await Ui.ConfirmAsync(owner, Tr("Файлът е променен"),
                Tr($"Друга програма е променила или изтрила {path}, след като е отворен тук. Да запиша ли текста от таба на негово място?"), Tr("Запиши")))
                return false;
            if (Browser is SqliteBrowser local)
                local.CheckOutputPath(path!);
            var (text, previous) = (editor.Text, file);
            var saved = await Task.Run(() => SqlTextFile.Write(path!, text, previous, checkVersion: !picked, replaced));
            file = saved;
            var current = FinishFileSave(editor.Document, saved.Text);
            status.Text = previous is not null && previous.EncodingName != saved.EncodingName
                ? Tr($"Записано в {saved.Path}. Има знаци извън {previous.EncodingName}, затова файлът вече е {saved.EncodingName}.")
                : Tr($"Записано в {saved.Path}.");
            if (!current)
                status.Text += Tr(" По-новите промени в таба още не са записани.");
            FileChanged?.Invoke();
            return current;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            status.Text = Tr("Файлът не беше записан: ") + error.Message;
            return false;
        }
        finally
        {
            saving = false;
        }
    }

    // Успешният запис на стара версия не е разрешение да се затвори табът.
    internal static bool FinishFileSave(AvaloniaEdit.Document.TextDocument document, string saved)
    {
        if (document.Text != saved)
        {
            document.UndoStack.DiscardOriginalFileMarker();
            return false;
        }
        document.UndoStack.MarkAsOriginalFile();
        return true;
    }

    /// <summary>Пита за незаписания файл. Връща true, ако е записан или промените не са нужни.</summary>
    public async Task<bool> CloseFileAsync()
    {
        if (saving)
            return false;
        if (!HasUnsavedFile)
            return true;
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return false;
        return await Ui.AskSaveAsync(owner, Tr($"Има незаписани промени в „{file!.Name}“. Да ги запиша ли?")) switch
        {
            true => await SaveFileAsync(),
            false => true,
            null => false
        };
    }

    /// <summary>Затварянето би загубило текст: незаписан файл или заявка, която не е в историята.</summary>
    public bool HasUnsavedText => IsWriting || (file is null ? HasUnsavedQuery : HasUnsavedFile);

    private bool HasUnsavedQuery => editor.Text.Trim() is { Length: > 0 } text && (text != inHistory || !QueryHistory.Contains(text));

    /// <summary>В резултат от заявка има променени редове, които още не са записани.</summary>
    public bool HasUnsavedRows => Results.Any(view => view.Editor.IsSaving || view.Editor.CountChanges() > 0);

    /// <summary>Пита за променените редове в резултатите. Връща true, ако са записани или вече не са нужни.</summary>
    public async Task<bool> CloseRowsAsync()
    {
        foreach (var view in Results.Where(view => view.Editor.IsSaving || view.Editor.CountChanges() > 0).ToArray())
        {
            Show(view);
            if (!await view.Editor.CloseAsync())
                return false;
        }
        // Докато друг резултат се записва, в предишния може да има нова промяна.
        return !HasUnsavedRows;
    }

    /// <summary>Записва променените редове, без да пита за тях, а после и файла.</summary>
    public async Task<bool> SaveAllAsync()
    {
        foreach (var view in Results.Where(view => view.Editor.IsSaving || view.Editor.CountChanges() > 0).ToArray())
        {
            Show(view);
            if (!await view.Editor.SaveChangesAsync())
                return false;
        }
        return !saving && (!HasUnsavedFile || await SaveFileAsync()) && !HasUnsavedRows;
    }

    // Въпросът се отнася за видимия резултат, а и редакторът пита само когато е в прозореца.
    private void Show(ResultView view)
    {
        results.SelectedItem = results.Items.OfType<TabItem>().Single(tab => tab.Content == view);
        results.UpdateLayout();
    }

    /// <summary>Изпълнената заявка остава в историята. За друг текст пита, защото затварянето го губи.</summary>
    public async Task<bool> CloseAsync()
    {
        if (saving)
        {
            status.Text = Tr("Записът още тече. Изчакай го.");
            return false;
        }
        if (IsWriting)
        {
            status.Text = Tr("Още се записва. Изчакай или натисни „Прекъсни“, за да видиш какво е останало.");
            return false;
        }
        if (!await CloseRowsAsync())
            return false;
        if (file is not null)
        {
            if (await CloseFileAsync())
                return !HasUnsavedRows;
            FocusEditor();
            return false;
        }
        if (!HasUnsavedText || TopLevel.GetTopLevel(this) is Window owner &&
            await Ui.ConfirmAsync(owner, Tr("Затваряне на SQL таб"),
                Tr("Текстът не е изпълнен в този вид и не е в историята. Да затворя ли таба без него?"), Tr("Затвори")))
            return true;
        FocusEditor();
        return false;
    }

    /// <summary>Изпълнява избраното или целия текст. Четенето минава през защитена сесия, а за всичко останало се иска потвърждение.</summary>
    public async Task RunAsync()
    {
        // Новото изпълнение маха резултатите.
        if (running is not null || opening || !await CloseRowsAsync() || running is not null)
            return;
        completion?.Hide();
        var sql = editor.SelectionLength > 0 ? editor.SelectedText : editor.Text;
        if (string.IsNullOrWhiteSpace(sql))
        {
            status.Text = Tr("Въведи заявка.");
            return;
        }

        using var request = new CancellationTokenSource();
        running = request;
        QueryLog.Typed = sql;
        run.IsEnabled = false;
        cancel.IsEnabled = true;
        status.Text = Tr("Изпълнение…");
        while (results.Items.Count > 1)
            results.Items.RemoveAt(results.Items.Count - 1);
        messages.Children.Clear();
        results.SelectedItem = messagesTab;
        var success = 0;
        var failures = 0;
        var executed = false;
        SqlPlan? plan = null;
        var total = Stopwatch.StartNew();
        try
        {
            var statements = Reads(sql);
            if (statements is null)
            {
                plan = SqlScript.Plan(sql, Browser.Dialect);
                statements = plan.Steps.Select(step => step.Sql).ToArray();
            }
            if (statements.Count == 0)
            {
                status.Text = Tr("Въведи поне една заявка.");
                return;
            }

            if (plan is not null)
            {
                (executed, var failed) = await WriteAsync(plan, request.Token);
                failures = failed ? 1 : 0;
                return;
            }

            executed = true;
            for (var index = 0; index < statements.Count; index++)
            {
                request.Token.ThrowIfCancellationRequested();
                var number = index + 1;
                status.Text = Tr($"Заявка {number} от {statements.Count}…");
                var clock = Stopwatch.StartNew();
                try
                {
                    var result = await Browser.QueryAsync(schema, statements[index], request.Token);
                    var count = result.Truncated ? Tr($"показани първите {result.Rows.Length:N0} реда") :
                        Tr($"редове: {result.Rows.Length:N0}");
                    AddMessage(Tr($"Заявка {number} · {clock.Elapsed.TotalMilliseconds:N0} ms · {count}"));
                    var tab = Ui.Tab(Tr($"Резултат {number}"), ResultGrid(result, statements[index]), result: true);
                    results.Items.Add(tab);
                    if (index == 0 && results.SelectedItem == messagesTab)
                        results.SelectedItem = tab;
                    success++;
                }
                catch (Exception error) when (error is System.Data.Common.DbException or
                                              InvalidOperationException or FormatException or OverflowException)
                {
                    request.Token.ThrowIfCancellationRequested();
                    if (Browser.AllowWrites && Browser.NeedsWrite(error))
                    {
                        // Започва като четене, но променя, например през функция. Дотук нищо не е записано.
                        plan = SqlScript.Plan(string.Join(Browser.Dialect.IsSqlServer ? "\nGO\n" : ";\n", statements.Skip(index)), Browser.Dialect) with { Before = index };
                        var (ran, failed) = await WriteAsync(plan, request.Token);
                        executed = ran || index > 0;
                        failures += failed ? 1 : 0;
                        return;
                    }
                    AddMessage(Tr($"Заявка {number} · {clock.Elapsed.TotalMilliseconds:N0} ms · грешка: {error.Message}"));
                    if (!Browser.AllowWrites && !SqlScript.IsRead(statements[index], Browser.Dialect))
                        AddMessage(Browser.NoWrites);
                    failures++;
                    results.SelectedItem = messagesTab;
                }
            }

            status.Text = Tr($"Успешни: {success} · грешки: {failures}");
        }
        catch (OperationCanceledException)
        {
            AddMessage(Tr($"Изпълнението е прекъснато. Успешни: {success} · грешки: {failures}"));
            results.SelectedItem = messagesTab;
            status.Text = Tr("Изпълнението е прекъснато.");
        }
        catch (InvalidOperationException error)
        {
            AddMessage(error.Message);
            status.Text = Tr("Заявките не бяха изпълнени.");
        }
        finally
        {
            running = null;
            cancel.IsEnabled = false;
            run.IsEnabled = true;
            // Без история текстът остава само в таба и затварянето му пита.
            // Паролата се търси и в отказаните заявки.
            if (executed && AppSettings.Current.KeepHistory && SqlScript.HasPassword(sql, Browser.Dialect))
                AddMessage(Tr("Текстът не е добавен в историята, защото в него има парола."));
            else if (executed && AppSettings.Current.KeepHistory)
            {
                if (await QueryHistory.AddAsync(new HistoryEntry(DateTime.UtcNow, Browser.Name, schema, sql.Trim(),
                        total.Elapsed.TotalMilliseconds, failures > 0)) is { } historyError)
                    AddMessage(historyError);
                else
                    inHistory = sql.Trim();
            }
        }
    }

    /// <summary>Отделните заявки, ако всички само четат. Null, когато има и запис, а той е разрешен.</summary>
    private IReadOnlyList<string>? Reads(string sql)
    {
        if (!Browser.AllowWrites)
            return Browser.Dialect.SplitBatch(sql);
        try
        {
            var statements = Browser.Dialect.SplitBatch(sql);
            return statements.All(statement => SqlScript.IsRead(statement, Browser.Dialect)) ? statements : null;
        }
        catch (InvalidOperationException)
        {
            // Планът казва какво не е наред, а при повече от двайсет заявки продължава.
            return null;
        }
    }

    /// <summary>Пита, изпълнява и показва какво е записано.</summary>
    private async Task<(bool Ran, bool Failed)> WriteAsync(SqlPlan plan, CancellationToken token)
    {
        var before = plan.Before;
        if (TopLevel.GetTopLevel(this) is not Window owner || !await ConfirmAsync(owner, plan))
        {
            status.Text = Tr("Нищо не е изпълнено.");
            return (false, false);
        }
        token.ThrowIfCancellationRequested();
        long rows = 0;
        var counted = false;
        var reported = false;
        var shown = results.Items.Count - 1;
        var number = before;
        // Напредъкът идва от друга нишка. Опашката пази реда и всичко се показва преди крайния резултат.
        var waiting = new System.Collections.Concurrent.ConcurrentQueue<SqlStepResult>();
        IsWriting = true;
        SqlRun run;
        try
        {
            status.Text = Tr($"Заявка {before + 1} от {before + plan.Steps.Count}…");
            run = await Browser.ExecuteAsync(schema, plan, new Queued(waiting, Drain), token);
        }
        catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException && !token.IsCancellationRequested)
        {
            // Обикновено връзката не се е отворила. Ако вече има напредък, краят не е известен.
            Drain();
            AddMessage(error.Message);
            status.Text = reported ? Tr("Връзката прекъсна и не се знае какво е останало.") : Tr("Нищо не е записано.");
            return (true, true);
        }
        finally
        {
            IsWriting = false;
        }
        Drain();
        var summary = run.Summary + (counted && !run.Failed ? " " + Tr($"Засегнати редове: {rows:N0}.") : "");
        AddMessage(summary);
        status.Text = summary;
        if (run.Failed || results.Items.Count == 1)
            results.SelectedItem = messagesTab;
        if (run.Touched)
        {
            knownTables.Clear();
            _ = TablesOf(schema);
            if (changed is not null)
                await changed();
        }
        return (true, run.Failed);

        void Drain()
        {
            while (waiting.TryDequeue(out var step))
                Show(step);
        }

        void Show(SqlStepResult step)
        {
            reported = true;
            number = before + step.Number;
            var took = $"{step.Milliseconds:N0} ms";
            var what = step.Error is { } problem ? Tr($"грешка: {problem}") : step.Rows is { } count ? Tr($"засегнати редове: {count:N0}")
                : step.Results.Count > 0 ? Tr($"редове: {step.Results.Sum(result => result.Rows.Length):N0}") : Tr("изпълнена");
            AddMessage(step.Number == 0 ? Tr($"Потвърждаване на промените · {what}") : Tr($"Заявка {number} · {took} · {what}"));
            foreach (var message in step.Messages)
                AddMessage(message);
            if (step.Rows is { } more)
            {
                rows += more;
                counted = true;
            }
            // Потвърждаването е с номер 0 и няма своя заявка.
            foreach (var (index, result) in step.Number == 0 ? [] : step.Results.Index())
            {
                if (shown >= ReadOnlySql.BatchLimit)
                    break;
                shown++;
                if (result.Truncated)
                    AddMessage(Tr($"Заявка {number}: показани са първите {result.Rows.Length:N0} реда"));
                var sql = plan.Steps[step.Number - 1].Sql;
                // Експортът изпълнява заявката отново, затова е само за чисто четене.
                var tab = Ui.Tab(Tr($"Резултат {number}") + (step.Results.Count > 1 ? $".{index + 1}" : ""),
                    ResultGrid(result, step.Results.Count == 1 && SqlScript.IsRead(sql, Browser.Dialect) ? sql : null), result: true);
                results.Items.Add(tab);
                if (shown == 1)
                    results.SelectedItem = tab;
            }
            if (step.Number > 0 && step.Number < plan.Steps.Count && step.Error is null)
                status.Text = Tr($"Заявка {number + 1} от {before + plan.Steps.Count}…");
        }
    }

    private sealed class Queued(System.Collections.Concurrent.ConcurrentQueue<SqlStepResult> queue, Action drain) : IProgress<SqlStepResult>
    {
        public void Report(SqlStepResult value)
        {
            queue.Enqueue(value);
            Avalonia.Threading.Dispatcher.UIThread.Post(drain);
        }
    }

    private async Task<bool> ConfirmAsync(Window owner, SqlPlan plan)
    {
        var steps = plan.Steps;
        var alone = steps.Index().Where(step => step.Item.Alone).Select(step => plan.Before + step.Index + 1).ToArray();
        List<string> question = [steps.Count == 1 ? Tr($"Да изпълня ли заявката в „{Browser.Title(schema)}“ във връзката {Browser.Name}?")
            : Tr($"Да изпълня ли {steps.Count} заявки в „{Browser.Title(schema)}“ във връзката {Browser.Name}?")];
        if (alone.Length == 0)
            question.Add(Tr("При грешка или прекъсване промените се отменят, но броячите за нови номера може да останат напреднали."));
        else if (steps.Count == 1)
            question.Add(Tr("Тя се записва веднага и не може да се отмени."));
        else
            question.Add(Tr($"Заявки, които се записват веднага и не могат да се отменят: {Numbers(alone)}. Преди всяка от тях се записва и всичко дотогава. При грешка се отменя само останалото."));
        if (ReferenceEquals(Browser.Dialect, SqlDialect.MySql) && alone.Length < steps.Count)
            question.Add(Tr("Промените в таблици MyISAM и Aria не се отменят."));
        if (ReferenceEquals(Browser.Dialect, SqlDialect.MySql) && plan.HasBackslash)
            question.Add(Tr("Знакът \\ в текста се записва такъв, какъвто е. Например \\n не е нов ред."));
        if (!await Ui.ConfirmAsync(owner, Tr("Изпълнение на SQL"), string.Join(" ", question), Tr("Изпълни"),
                steps.Count == 1 ? steps[0].Sql : string.Join("\n\n", steps.Select((step, index) => $"-- {plan.Before + index + 1}\n{step.Sql}"))))
            return false;
        // Без текста на заявката прозорецът е по-малък и двоен клик върху „Изпълни“ в първия не попада върху бутона тук.
        return plan.WithoutWhere.Count == 0 || await Ui.ConfirmAsync(owner, Tr("UPDATE или DELETE без WHERE"),
            Tr($"Няма WHERE в заявка номер {Numbers([.. plan.WithoutWhere.Select(index => plan.Before + index)])}. Така може да се променят или изтрият всички редове в таблицата. Наистина ли да продължа?"), Tr("Изпълни за всички редове"));

        static string Numbers(int[] all) => string.Join(", ", all.Take(20)) + (all.Length > 20 ? "…" : "");
    }

    private void AddMessage(string text) => messages.Children.Add(new TextBlock
    {
        Text = text, TextWrapping = TextWrapping.Wrap
    });

    /// <summary>Един резултат: таблицата, а докато се редактира, и бутоните над нея.</summary>
    private sealed class ResultView(SqlQueryResult result, string? statement) : UserControl
    {
        public SqlQueryResult Result { get; set; } = result;
        /// <summary>Заявката, която може да се изпълни отново. Null, когато резултатът е от запис.</summary>
        public string? Statement { get; } = statement;
        public TableEditor Editor { get; set; } = null!;
        public QueryEdit? Edit { get; set; }
    }

    private IEnumerable<ResultView> Results => results.Items.OfType<TabItem>().Select(tab => tab.Content).OfType<ResultView>();

    private ResultView? Selected => (results.SelectedItem as TabItem)?.Content as ResultView;

    private void ShowActions()
    {
        edit.IsVisible = copy.IsVisible = Selected is { Edit: null };
    }

    private ResultView ResultGrid(SqlQueryResult result, string? statement)
    {
        var view = new ResultView(result, statement);
        Fill(view, result);
        return view;
    }

    /// <summary>Показва редовете само за преглед.</summary>
    private void Fill(ResultView view, SqlQueryResult result)
    {
        var model = new DemoTable(Browser.Name, schema, "SQL",
            result.Columns.Select((name, index) => new Column(name, Numeric: result.Numeric?[index] == true)).ToArray(), []);
        var grid = new TableEditor(model, readOnly: true, hostStatus: status);
        grid.ShowLivePage(new SqlPage(result.Rows, false), 0, null, false);
        // Опитът за редакция я започва или казва защо не може.
        grid.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None)
                await EditAsync(view, start: true);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        grid.AddHandler(DoubleTappedEvent, async (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
                await EditAsync(view, start: true);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        (view.Result, view.Editor, view.Edit, view.Content) = (result, grid, null, grid);
    }

    /// <summary>Отключва редовете на резултата, ако те могат да се намерят в таблицата си.</summary>
    /// <param name="start">Отваря и избраната клетка.</param>
    private async Task EditAsync(ResultView view, bool start = false)
    {
        if (opening || running is not null || view.Edit is not null)
            return;
        opening = true;
        status.Text = Tr("Подготвям редовете за промяна…");
        try
        {
            if (view.Statement is not { } statement)
                throw new InvalidOperationException(Tr("Променя се само резултат от отделна заявка SELECT."));
            var open = await QueryEdit.OpenAsync(Browser, schema, statement, view.Result,
                async place => knownTables.GetValueOrDefault(place) ?? (knownTables[place] = await Browser.TablesAsync(place))!);
            // Докато се чете, записът може да е забранен или табът да е затворен.
            if (!Browser.AllowWrites)
                throw new InvalidOperationException(Browser.NoWrites);
            if (!Results.Contains(view))
                return;

            var saver = new RowSaver(view, open.Table, open.Columns, status);
            var before = view.Editor;
            var editing = new TableEditor(new DemoTable(Browser.Name, open.Table.Schema, open.Table.Name, open.Shown, []),
                rows => open.SaveAsync(rows, saver.SaveAsync), primary: open.Primary, hostStatus: status,
                deleteLive: rows => open.DeleteAsync(rows, saver.DeleteAsync), commitLive: batch => open.CommitAsync(batch, saver.CommitAsync),
                collecting: AppSettings.Current.CollectChanges, fixedRows: true);
            var bar = Ui.Toolbar(editing.Buttons, null);
            DockPanel.SetDock(bar, Dock.Top);
            (view.Editor, view.Edit, view.Content) = (editing, open, new DockPanel { Children = { bar, editing } });
            editing.ShowLivePage(new SqlPage(open.Rows, false), 0, null, false);
            editing.SelectAs(before);
            ShowActions();
            var hint = Tr($"Промените отиват в {open.Table.Schema}.{open.Table.Name}.") +
                (open.Locked is { Length: > 0 } locked ? " " + Tr($"Заключени колони: {string.Join(", ", locked)}.") : "");
            status.Text = hint;
            if (Selected != view)
                return;
            // Новата таблица влиза в прозореца едва след подреждането.
            UpdateLayout();
            editing.FocusGrid();
            if (start && !editing.Edit() && open.Primary[editing.SelectedColumn])
                status.Text = Tr("Ключът не се променя оттук.") + " " + hint;
        }
        catch (OperationCanceledException)
        {
            status.Text = Tr("Връзката е затворена.");
        }
        catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException or FormatException or OverflowException)
        {
            status.Text = error.Message;
        }
        finally
        {
            opening = false;
        }
    }
}
