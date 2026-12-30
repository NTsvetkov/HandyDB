using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Показва какво ще се изтрие и предлага копие. За цяла база или схема иска и изписване на името ѝ.</summary>
internal sealed class DropWindow : TransferWindow
{
    private readonly TextBox typed = new() { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button copy = Ui.Button(Tr("Направи копие в .sql…"), Ui.Icons.Save);
    private DropPlan? plan;
    private SavedBackup? saved;

    /// <param name="names">Null изтрива цялата база или схема.</param>
    /// <param name="guard">Пази отворените табове и после затваря тези на изтритото.</param>
    /// <param name="done">Получава съобщение след успешно изтриване.</param>
    public DropWindow(SqlBrowser browser, string schema, IReadOnlyList<string>? names, TabGuard guard, Action<string> done)
        : base(browser, names switch { null => Tr($"Изтриване на {browser.TheContainer} {schema}"), [var only] => Tr($"Изтриване на {only}"), _ => Tr($"Изтриване на {names.Count:N0} таблици") },
            Tr("Изтрий завинаги"))
    {
        Height = 520;
        AutomationProperties.SetName(typed, Tr($"Име на {browser.TheContainer} за потвърждение"));
        // При SQLite main не говори нищо, а името на файла казва коя е базата.
        var container = browser.Dialect.IsSqlite ? browser.Title(schema) : schema;
        var place = Line(Tr($"Връзка: {browser.Name}\n{(browser.HasContainerSchema ? Tr("Схема") : Tr("База"))}: {container}"));
        place.FontWeight = FontWeight.Bold;
        Body.Children.Add(place);
        copy.IsEnabled = typed.IsEnabled = false;

        Opened += async (_, _) =>
        {
            if (!await RunAsync(important: false, async (progress, token) =>
            {
                progress.Report(new(Tr("Преглед на съдържанието…"), 0));
                plan = await browser.PlanDropAsync(schema, names, token);
            }) || plan is null)
                return;
            Say("");
            ShowPlan(plan);
            Ready();
        };
        typed.TextChanged += (_, _) => Ready();
        copy.Click += async (_, _) =>
        {
            Start.IsEnabled = copy.IsEnabled = typed.IsEnabled = false;
            saved = await SaveBackupAsync(schema, names);
            Ready();
        };
        Start.Click += async (_, _) =>
        {
            if (plan is not { } reviewed || !Start.IsEnabled)
                return;
            if (saved is not null && !File.Exists(saved.Path))
                saved = null;
            if (saved is { Warnings.Count: > 0 } backup && !await Ui.ConfirmAsync(this, Tr("Изтрий завинаги"),
                Tr($"Копието в {backup.Path} може да е непълно. Да продължа ли с изтриването въпреки предупрежденията?"),
                Tr("Изтрий завинаги"), string.Join("\n", backup.Warnings)))
                return;
            // За база или схема вече е изписано името ѝ.
            if (names is not null && saved is null && !await Ui.ConfirmAsync(this, Tr("Изтриване без копие"),
                Tr($"Не е направено копие от този прозорец. Да изтрия ли завинаги {(names is [var one] ? one : Tr($"{names.Count:N0} таблици"))} от {container} във връзката {browser.Name}?"),
                Tr("Изтрий без копие")))
                return;
            copy.IsEnabled = typed.IsEnabled = false;
            var affected = names is null ? null : reviewed.Items.Select(item => item.Name).ToHashSet();
            if (!await RunAsync(important: true, (progress, token) =>
            {
                progress.Report(new(Tr("Изтривам…"), 0));
                return guard(browser, schema, affected, () => browser.DropAsync(reviewed, token));
            }))
            {
                // Преди следващ опит сървърът се сверява с прегледа наново.
                Ready();
                return;
            }
            done((names is null ? Tr($"{(browser.HasContainerSchema ? Tr("Схемата") : Tr("Базата"))} „{schema}“ е изтрита.") : names is [var single] ? Tr($"„{single}“ е изтрита.") : Tr($"Изтрити са {names.Count:N0} таблици от „{container}“.")) +
                (saved is null ? "" : Tr($" Копието е в {saved.Path}")));
            Close();
        };
    }

    private void Ready()
    {
        copy.IsEnabled = plan is { Items.Count: > 0 } or { Routines.Count: > 0 };
        typed.IsEnabled = plan is { Blocked: null };
        Start.IsEnabled = plan is { Blocked: null } && (plan.Names is not null || typed.Text?.Trim() == plan.Schema);
    }

    private void ShowPlan(DropPlan found)
    {
        var tables = found.Items.Count(item => !item.View);
        List<string> parts = [Tr($"таблици {tables:N0}") + (tables == 0 ? "" : Browser.SingleDatabase ? Tr($" ({found.Rows:N0} реда)") : $" ({(found.Rows > 0 ? Tr($"около {found.Rows:N0} реда, ") : "")}{MySqlBrowser.Size(found.Bytes)})")];
        void Count(string what, int count)
        {
            if (count > 0)
                parts.Add($"{what} {count:N0}");
        }
        Count(Tr("изгледи"), found.Items.Count - tables);
        Count(Tr("тригери"), found.Triggers.Count);
        Count(Tr("процедури и функции"), found.Routines.Count);
        Count(Tr("планирани събития"), found.Events.Count);
        Body.Children.Add(Line(Tr($"Ще се изтрият: {string.Join(", ", parts)}.")));
        Body.Children.Add(new TextBox
        {
            Text = string.Join("\n", found.Items.Select(item => $"{item.Name} · {item.Rows}").DefaultIfEmpty(Tr("Няма таблици."))),
            IsReadOnly = true, AcceptsReturn = true, MaxHeight = 130, VerticalContentAlignment = VerticalAlignment.Top
        });
        if (found.Blocked is not null)
        {
            Body.Children.Add(Line(found.Blocked, warning: true));
            return;
        }
        Body.Children.Add(Line(Tr("Изтриването не може да се отмени. Изгледите и програмите, които ползват тези данни, ще спрат да работят."), warning: true));
        foreach (var note in found.Notes)
            Body.Children.Add(Line(note, warning: true));
        Body.Children.Add(copy);
        if (found.Events.Count > 0)
            Body.Children.Add(Line(Tr("Планираните събития не влизат в копието."), warning: true));
        Body.Children.Add(new TextBox
        {
            Text = found.Sql, IsReadOnly = true, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap,
            MaxHeight = 90, VerticalContentAlignment = VerticalAlignment.Top
        });
        if (found.Names is null)
        {
            Body.Children.Add(Line(Tr($"За да изтриеш {Browser.TheContainer}, напиши името ѝ: {found.Schema}")));
            Body.Children.Add(typed);
        }
    }
}
