using System.Data.Common;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit;

namespace HandyDb;

/// <summary>Кодът на изглед, тригер, процедура или функция: преглед, промяна и създаване. Преди запис се виждат заявките.</summary>
internal sealed class RoutineView : UserControl, ISaves, ISearches
{
    public SqlBrowser Browser { get; }
    public string Schema { get; }
    public RoutineKind Kind { get; }
    /// <summary>Null, докато новият обект не е създаден.</summary>
    public SqlRoutine? Routine { get; private set; }

    private readonly TextEditor editor;
    private readonly TextBlock status = Ui.MutedText("");
    private readonly Button save;
    private readonly Func<RoutineView, SqlRoutine, Task> saved;
    private RoutineCode? code;
    private string original = "";

    public bool IsBusy { get; private set; }
    public bool HasChanges => editor.Text != original;

    /// <param name="saved">Извиква се след успешен запис.</param>
    /// <param name="call">Отваря прозореца за пускане на процедура или функция.</param>
    public RoutineView(SqlBrowser browser, string schema, RoutineKind kind, SqlRoutine? routine, Func<RoutineView, SqlRoutine, Task> saved, Action<SqlRoutine>? call = null)
    {
        (Browser, Schema, Kind, Routine, this.saved) = (browser, schema, kind, routine, saved);
        editor = SqlQueryView.NewEditor(browser.Dialect);
        // MySQL връща целия изглед на един ред.
        editor.WordWrap = kind == RoutineKind.View;
        editor.IsReadOnly = !browser.AllowWrites;
        editor.TextChanged += (_, _) => Update();
        status.TextWrapping = TextWrapping.Wrap;
        save = Ui.Button(routine is null ? Tr("Създай…") : Tr("Запиши…"), Ui.Icons.Save, primary: true, tip: Tr("Показва заявките и ги изпълнява след потвърждение · Ctrl+S"));
        Ui.RequireWrites(save, browser);
        save.Click += async (_, _) => await SaveAsync();
        var tools = Ui.Tools(save);
        if (routine is not null)
        {
            var refresh = Ui.Button(Tr("Обнови"), Ui.Icons.Refresh, tip: Tr("Чете кода от сървъра · F5"));
            refresh.Click += async (_, _) => await ReloadAsync();
            tools.Children.Add(refresh);
            if (kind is RoutineKind.Procedure or RoutineKind.Function)
            {
                var start = Ui.Button(Tr("Пусни…"), Ui.Icons.Run);
                Ui.RequireWrites(start, browser);
                start.Click += (_, _) =>
                {
                    // Пуска се кодът от сървъра, а не незаписаният текст.
                    if (HasChanges || IsBusy)
                        WarnUnsaved();
                    else
                        call?.Invoke(Routine!);
                };
                tools.Children.Add(start);
            }
        }
        var toolbar = Ui.Toolbar(tools, Ui.Context($"{browser.Title(schema)} · {browser.Name}",
            browser.AllowWrites ? Ui.Chip(Tr("Записът е разрешен"), Ui.Icons.Edit, Ui.Ok) : Ui.Chip(Tr("Само за четене"), Ui.Icons.Lock, Ui.Muted)));
        var bar = Ui.StatusBar(status, null);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { toolbar, bar, editor } };
        if (routine is null)
        {
            editor.Text = original = browser.RoutineTemplate(schema, kind);
            status.Text = Tr("Това е пример. Смени имената и кода и натисни „Създай…“.");
        }
        else
            _ = LoadAsync();
        Update();
    }

    public void FocusEditor() => editor.TextArea.Focus();
    public void Find() => SqlQueryView.Find(editor);
    public void WarnUnsaved() => status.Text = IsBusy ? Tr("Записът още тече. Изчакай го.") : Tr("Има незаписани промени в кода. Запиши ги или затвори таба.");

    private void Update() => save.IsEnabled = Browser.AllowWrites && !IsBusy && (Routine is null || code is { Blocked: null } && HasChanges);

    public async Task<bool> CloseAsync()
    {
        if (!IsBusy)
            return !HasChanges || TopLevel.GetTopLevel(this) is not Window owner ||
                await Ui.ConfirmAsync(owner, Tr("Затваряне на кода"), Tr("Промените в кода не са записани. Да затворя ли таба без тях?"), Tr("Затвори"));
        WarnUnsaved();
        return false;
    }

    public async Task ReloadAsync()
    {
        if (Routine is null || IsBusy || HasChanges && TopLevel.GetTopLevel(this) is Window owner &&
            !await Ui.ConfirmAsync(owner, Tr("Обновяване на кода"), Tr("Промените в кода не са записани. Да ги заменя ли с кода от сървъра?"), Tr("Обнови")))
            return;
        await LoadAsync();
    }

    private async Task LoadAsync(string done = "")
    {
        status.Text = Tr("Зареждане…");
        try
        {
            code = await Browser.RoutineCodeAsync(Routine!);
            editor.Text = original = code.Sql;
            editor.IsReadOnly = !Browser.AllowWrites || code.Blocked is not null;
            status.Text = code.Blocked ?? done;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is DbException or InvalidOperationException)
        {
            status.Text = Tr("Кодът не се зареди: ") + error.Message;
        }
        Update();
    }

    public async Task SaveAsync()
    {
        if (!save.IsEnabled || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        IsBusy = true;
        editor.IsReadOnly = true;
        Update();
        var done = false;
        SqlRoutine? found = null;
        try
        {
            var plan = await Browser.PlanRoutineAsync(Schema, Kind, Routine, code, editor.Text);
            var question = Tr($"{(Routine is null ? Tr("Ще се създаде") : Tr("Ще се промени"))} {SqlRoutine.Word(Kind)} {plan.Name} в „{Browser.Title(Schema)}“, връзка {Browser.Name}.") +
                (string.IsNullOrEmpty(plan.Warning) ? "" : "\n\n" + plan.Warning);
            if (!await Ui.ConfirmAsync(owner, Routine is null ? Tr("Създаване") : Tr("Промяна на кода"), question, Tr("Изпълни"), Browser.Script(plan.Statements)))
                return;
            // Старият код остава в историята, за да може да се върне.
            if (Routine is not null && await QueryHistory.AddAsync(new HistoryEntry(DateTime.UtcNow, Browser.Name, Schema, original, 0, false)) is { } problem)
                throw new InvalidOperationException(problem + Tr(" Нищо не е променено."));
            status.Text = Tr("Записване…");
            await Browser.RunRoutineAsync(plan, default);
            done = true;
            original = editor.Text;
            found = await Browser.FindRoutineAsync(plan);
        }
        catch (OperationCanceledException)
        {
            status.Text = Tr("Връзката е затворена.");
        }
        catch (Exception error) when (error is DbException or InvalidOperationException)
        {
            status.Text = done ? Tr("Промяната е записана, но не се прочете отново: ") + error.Message : error.Message;
        }
        finally
        {
            IsBusy = false;
            editor.IsReadOnly = !Browser.AllowWrites;
            Update();
        }
        if (found is null)
            return;
        if (Routine is not null)
        {
            Routine = found;
            await LoadAsync(Tr("Промяната е записана. Предишният код е в историята на заявките (Ctrl+H в SQL таб)."));
        }
        await saved(this, found);
    }
}
