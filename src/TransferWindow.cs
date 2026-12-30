using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace HandyDb;

/// <summary>Пази отворените табове на изброените таблици, докато подаденото действие променя базата. Null значи всички в нея.</summary>
internal delegate Task TabGuard(SqlBrowser browser, string schema, IReadOnlySet<string>? tables, Func<Task> change);

/// <summary>Общ прозорец за копие, връщане и копиране между връзки: преглед, напредък с прекъсване и резултат.</summary>
internal abstract class TransferWindow : Window
{
    private readonly ProgressBar bar = new() { Minimum = 0, Maximum = 1, IsVisible = false, MinHeight = 6 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button stop = Ui.Button(Tr("Затвори"));
    private CancellationTokenSource? cancellation;
    private Task running = Task.CompletedTask;

    public SqlBrowser Browser { get; }

    /// <summary>Работата ползва връзката и тя не бива да се затваря преди края ѝ.</summary>
    public virtual bool Uses(SqlBrowser browser) => ReferenceEquals(Browser.Connection, browser.Connection);

    /// <summary>Работи нещо, което не бива да се губи незабелязано. Прегледът не е такова.</summary>
    public bool IsRunning { get; private set; }

    protected Button Start { get; }
    protected StackPanel Body { get; } = new() { Spacing = 10 };

    protected TransferWindow(SqlBrowser browser, string title, string action)
    {
        Browser = browser;
        Title = title;
        Width = 600;
        Height = 460;
        MinWidth = 440;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Start = Ui.Button(action, primary: true);
        Start.IsEnabled = false;
        stop.IsCancel = true;
        stop.Click += (_, _) => Close();
        var buttons = Ui.Row(stop, Start);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var bottom = new StackPanel { Spacing = 10, Margin = new Thickness(0, 12, 0, 0), Children = { status, bar, buttons } };
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(16), Children = { bottom, new ScrollViewer { Content = Body } } };

        Closing += (_, e) =>
        {
            if (cancellation is not { } work)
                return;
            // Прозорецът остава, за да се види какво е станало с прекъснатата работа.
            e.Cancel = IsRunning;
            work.Cancel();
            if (IsRunning)
                Say(Tr("Прекъсване…"));
        };
    }

    public Task StopAsync()
    {
        cancellation?.Cancel();
        return running;
    }

    protected void Say(string text, bool warning = false)
    {
        status.IsVisible = text.Length > 0;
        status.Text = text;
        status.Use(TextBlock.ForegroundProperty, warning ? Ui.Warning : "TextControlForeground");
    }

    protected static TextBlock Line(string text, bool warning = false)
    {
        var line = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        return warning ? line.Use(TextBlock.ForegroundProperty, Ui.Warning) : line;
    }

    protected sealed record SavedBackup(string Path, IReadOnlyList<string> Warnings);

    /// <summary>Пита за файл и връща пътя заедно с предупрежденията от самото копиране.</summary>
    protected async Task<SavedBackup?> SaveBackupAsync(string schema, IReadOnlyList<string>? names)
    {
        var place = Browser.SingleDatabase ? Path.GetFileNameWithoutExtension(Browser.Title(schema)) : schema;
        var what = names switch { null => place, [var only] => $"{place}.{only}", _ => Tr($"{place} {names.Count} таблици") };
        var chosen = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Title, SuggestedFileName = $"{what} {DateTime.Now:yyyy-MM-dd HH-mm}.sql",
            DefaultExtension = "sql", ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("SQL") { Patterns = ["*.sql"] }]
        });
        if (chosen?.TryGetLocalPath() is not { } path)
            return null;
        BackupResult? result = null;
        if (!await RunAsync(important: true, async (progress, token) => result = await Browser.BackupAsync(schema, names, path, progress, token)))
            return null;
        var shown = Body.Children.OfType<TextBlock>().Select(line => line.Text).ToHashSet();
        foreach (var warning in result!.Warnings)
            if (shown.Add(warning))
                Body.Children.Add(Line(warning, warning: true));
        Say(Tr($"Готово: таблици {result.Tables:N0}, редове {result.Rows:N0}, изгледи {result.Views:N0}, тригери {result.Triggers:N0}") +
            (Browser is SqliteBrowser ? "" : Tr($", процедури и функции {result.Routines:N0}")) + Tr($". {MySqlBrowser.Size(new FileInfo(path).Length)} в {path}") +
            (result.Warnings.Count > 0 ? Tr("\nВиж предупрежденията по-горе.") : ""), result.Warnings.Count > 0);
        return new SavedBackup(path, result.Warnings);
    }

    /// <summary>Изпълнява работата. Ако тя би нарушила връзки между таблиците, показва кои са и продължава само след потвърждение.</summary>
    /// <param name="work">Първият ѝ параметър са нарушенията, с които човекът вече се е съгласил. При други се пита отново.</param>
    protected async Task<bool> RunCheckedAsync(Func<IReadOnlyCollection<string>, IProgress<TransferProgress>, CancellationToken, Task> work)
    {
        for (IReadOnlyCollection<string> accepted = []; ;)
        {
            BrokenLinksException? broken = null;
            var done = await RunAsync(important: true, async (progress, token) =>
            {
                try
                {
                    await work(accepted, progress, token);
                }
                catch (BrokenLinksException error)
                {
                    broken = error;
                }
            });
            if (broken is null)
                return done;
            Say(Tr("Спряно преди промяната: ще се нарушат връзки между таблиците."), warning: true);
            if (await Ui.ConfirmAsync(this, Tr("Нарушени връзки между таблиците"), Tr("Нищо още не е променено. Ако продължиш, тези външни ключове няма да са изпълнени. " +
                    "Обикновено помага да включиш и свързаните таблици. Ако старата база вече е била с такива редове, може да продължиш."), Tr("Продължи въпреки това"), broken.Message))
            {
                accepted = broken.Links;
                continue;
            }
            Say(Tr("Спряно. Нищо не е променено."), warning: true);
            return false;
        }
    }

    /// <summary>Изпълнява работата и показва напредъка ѝ. Връща false при грешка или прекъсване.</summary>
    protected async Task<bool> RunAsync(bool important, Func<IProgress<TransferProgress>, CancellationToken, Task> work)
    {
        using var source = cancellation = new CancellationTokenSource();
        var finished = new TaskCompletionSource();
        running = finished.Task;
        IsRunning = important;
        Start.IsEnabled = false;
        bar.Value = 0;
        bar.IsVisible = true;
        stop.Content = Ui.Text(Tr("Прекъсни"));
        var progress = new Progress<TransferProgress>(value =>
        {
            if (cancellation != source || source.IsCancellationRequested)
                return;
            bar.Value = value.Fraction;
            Say(value.Text);
        });
        try
        {
            await work(progress, source.Token);
            return true;
        }
        catch (OperationCanceledException error)
        {
            Say(error.InnerException is not null && error.Message.Length > 0 && important ? error.Message : Tr("Прекъснато."), warning: true);
        }
        catch (Exception error) when (error is System.Data.Common.DbException or IOException or UnauthorizedAccessException or
                                      InvalidOperationException or FormatException or NotSupportedException)
        {
            Say(error.Message, warning: true);
        }
        finally
        {
            cancellation = null;
            IsRunning = false;
            bar.IsVisible = false;
            stop.Content = Ui.Text(Tr("Затвори"));
            finished.SetResult();
        }
        return false;
    }
}

/// <summary>Дублира базата на Firebird в нов файл на същия сървър.</summary>
internal sealed class DuplicateWindow : TransferWindow
{
    public DuplicateWindow(FirebirdBrowser browser, string schema) : base(browser, Tr($"Дублиране на {browser.Title(schema)}"), Tr("Дублирай"))
    {
        var target = new TextBox { MaxLength = 250, IsEnabled = false };
        Avalonia.Automation.AutomationProperties.SetName(target, Tr("Нов файл на сървъра"));
        Body.Children.Add(Line($"{browser.Name} / {browser.Title(schema)}"));
        Body.Children.Add(Ui.Text(Tr("Нов файл на сървъра")));
        Body.Children.Add(target);
        Body.Children.Add(Line(Tr("Пътят е на компютъра със сървъра. Копието е към един момент и влиза всичко, също и правата. Нужен е SYSDBA или собственикът на базата.")));
        target.TextChanged += (_, _) => Start.IsEnabled = target.IsEnabled && target.Text?.Trim().Length > 0;
        Opened += async (_, _) =>
        {
            var path = "";
            if (await RunAsync(important: false, async (_, token) => path = await browser.DuplicatePathAsync(token)))
                Say("");
            target.IsEnabled = true;
            target.Text = path;
            target.Focus();
        };
        Start.Click += async (_, _) =>
        {
            var path = target.Text!.Trim();
            target.IsEnabled = false;
            if (await RunAsync(important: true, (progress, token) => browser.DuplicateAsync(path, progress, token)))
                Say(Tr($"Готово. Копието е в {path} на сървъра. Отвори го от „Нова връзка“."));
            target.IsEnabled = Start.IsEnabled = true;
        };
    }
}

internal sealed class BackupWindow : TransferWindow
{
    /// <param name="names">Null прави копие на цялата база или схема.</param>
    public BackupWindow(SqlBrowser browser, string schema, string[]? names)
        : base(browser, Tr($"Копие на {Chosen(names) ?? (browser.SingleDatabase ? browser.Title(schema) : schema)}"), Tr("Избери файл и започни…"))
    {
        Body.Children.Add(Line($"{browser.Name} / {(browser.SingleDatabase ? browser.Title(schema) : schema)}{(names is null ? "" : " / " + string.Join(", ", names))}"));
        Opened += async (_, _) =>
        {
            BackupPlan? plan = null;
            if (!await RunAsync(important: false, async (progress, token) =>
            {
                progress.Report(new(Tr($"Преглед на {browser.TheContainer}…"), 0));
                plan = await browser.PlanBackupAsync(schema, names, token);
            }) || plan is null)
                return;
            Say("");
            var routines = plan.Functions.Count + plan.Procedures.Count;
            Body.Children.Add(Line(Tr($"Ще влязат: таблици {plan.Tables.Count:N0}{(browser.SingleDatabase ? "" : Tr($" (данни около {MySqlBrowser.Size(plan.Bytes)})"))}, изгледи {plan.Views.Count:N0}, " +
                $"тригери {plan.Triggers.Count:N0}") + (names is null && browser is not SqliteBrowser ? Tr($", процедури и функции {routines:N0}") : "") +
                Tr(". Файлът може да е по-голям от данните в базата.")));
            foreach (var note in plan.Notes)
                Body.Children.Add(Line(note, warning: true));
            Body.Children.Add(Line(browser is SqliteBrowser ? Tr("Копието е към един момент. Докато тече, записите във файла може да чакат.")
                : Tr("Потребителите и правата им не влизат в копието. Можеш да работиш в програмата, докато то тече.")));
            Start.IsEnabled = plan.Tables.Count + plan.Views.Count + routines > 0;
            if (!Start.IsEnabled)
                Say(browser.HasContainerSchema ? Tr("Схемата е празна.") : Tr("Базата е празна."));
        };
        Start.Click += async (_, _) =>
        {
            await SaveBackupAsync(schema, names);
            Start.IsEnabled = true;
        };
    }

    private static string? Chosen(string[]? names) => names switch { null => null, [var only] => only, _ => Tr($"{names.Length:N0} таблици") };
}

internal sealed class RestoreWindow : TransferWindow
{
    private readonly StackPanel summary = new() { Spacing = 10 };
    private SqlFile? file;
    private RestorePlan? plan;

    /// <param name="into">Пази отворените табове, докато подаденото действие променя базата.</param>
    public RestoreWindow(SqlBrowser browser, string schema, string path, TabGuard into)
        : base(browser, Tr($"Връщане от {Path.GetFileName(path)}"), Tr("Върни…"))
    {
        var target = PickBox.Create(Tr("База"), schema, browser.Databases);
        target.MinWidth = 260;
        target.IsEnabled = false;
        var check = Ui.Button(Tr("Провери"));
        check.IsEnabled = false;
        Body.Children.Add(Line(path));
        // Връзката е към една база и няма какво да се избира.
        var container = browser.SingleDatabase ? browser.Title(schema) : null;
        Body.Children.Add(Line(Tr($"Връзка: {browser.Name}{(container is null ? "" : " / " + container)}")));
        Body.Children.Add(container is null ? Ui.Row(Ui.Text(Tr("В база")), target, check) : Ui.Row(check));
        if (container is null)
            Body.Children.Add(Ui.MutedText(Tr("Избери база или напиши ново име, за да се създаде нова.")));
        Body.Children.Add(summary);

        Opened += async (_, _) =>
        {
            if (!await RunAsync(important: false, async (progress, token) => file = await Task.Run(() => browser.Scan(path, progress, token), token)))
                return;
            Say("");
            target.IsEnabled = check.IsEnabled = true;
            if (schema.Length > 0)
                await CheckAsync();
            else
                target.Focus();
        };
        check.Click += async (_, _) => await CheckAsync();
        // Прегледът важи само за базата, за която е направен.
        target.TextChanged += (_, _) =>
        {
            if (plan is null || target.Text?.Trim() == plan.Schema)
                return;
            plan = null;
            summary.Children.Clear();
            Start.IsEnabled = false;
        };
        Start.Click += async (_, _) =>
        {
            if (plan is not { } reviewed || file is null)
                return;
            if (!await Ui.ConfirmAsync(this, Tr("Връщане от .sql файл"), Question(reviewed), Tr($"Върни в {container ?? reviewed.Schema}"), Details(reviewed)))
                return;
            RestoreResult? result = null;
            target.IsEnabled = check.IsEnabled = false;
            var success = await RunCheckedAsync((accepted, progress, token) => into(browser, reviewed.Schema, reviewed.Tables,
                async () => result = await browser.RestoreAsync(file, reviewed with { AcceptedBroken = accepted }, progress, token)));
            target.IsEnabled = check.IsEnabled = true;
            plan = null;
            summary.Children.Clear();
            if (!success)
                return;
            foreach (var warning in result!.Warnings)
                summary.Children.Add(Line(warning, warning: true));
            Say(Tr($"Готово. Файлът е върнат в „{container ?? reviewed.Schema}“.") + (result.Warnings.Count > 0 ? Tr(" Виж предупрежденията по-горе.") : ""), result.Warnings.Count > 0);
        };

        async Task CheckAsync()
        {
            var name = target.Text?.Trim() ?? "";
            plan = null;
            summary.Children.Clear();
            Start.IsEnabled = false;
            if (browser.NameProblem(name) is { } wrong)
            {
                Say(wrong, warning: true);
                return;
            }
            target.IsEnabled = check.IsEnabled = false;
            RestorePlan? found = null;
            var success = await RunAsync(important: false, async (progress, token) =>
            {
                progress.Report(new(Tr("Сравняване с базата…"), 1));
                found = await browser.PlanRestoreAsync(file!, name, token);
            });
            target.IsEnabled = check.IsEnabled = true;
            if (!success)
                return;
            Say("");
            void Add(string label, IReadOnlyList<string> items, bool warning)
            {
                if (items.Count > 0)
                    summary.Children.Add(Line($"{label} ({items.Count:N0}): {MySqlBrowser.Some(items, 12)}.", warning));
            }
            if (found!.NewDatabase)
                summary.Children.Add(Line(Tr($"Ще се създаде нова база „{name}“.")));
            Add(Tr("Ще се презапишат"), found.Replaced, true);
            Add(Tr("Ще се изтрият и няма да се върнат"), found.Lost, true);
            Add(Tr("Ще се допълнят или променят"), found.Added, true);
            Add(Tr("Ще се създадат"), found.Created, false);
            foreach (var note in found.Notes)
                summary.Children.Add(Line(note, warning: true));
            if (found.Problem is { } problem)
            {
                Say(problem, warning: true);
                return;
            }
            plan = found;
            Start.IsEnabled = true;
        }

        string Question(RestorePlan reviewed) =>
            Tr($"Да върна ли {Path.GetFileName(path)} във връзка „{browser.Name}“, {(reviewed.NewDatabase ? Tr("нова база") : Tr("база"))} „{container ?? reviewed.Schema}“?") +
            (reviewed.Replaced.Count + reviewed.Lost.Count + reviewed.Added.Count == 0 ? Tr(" Нищо налично не се променя.")
                : Tr(" Старите данни в презаписаните таблици се изтриват и не могат да се върнат. ") +
                  (!browser.TransfersAtOnce ? Tr($"Ако връщането спре по средата, част от тях може да липсват. По-безопасно е първо да го върнеш в {(browser.SingleDatabase ? Tr("празна") : Tr("нова"))} база.")
                      : Tr("Ако връщането спре по средата, всичко остава каквото е било.")));

        static string Details(RestorePlan reviewed)
        {
            (string Label, IReadOnlyList<string> Items)[] groups = [(Tr("Ще се презапишат"), reviewed.Replaced),
                (Tr("Ще се изтрият и няма да се върнат"), reviewed.Lost), (Tr("Ще се допълнят или променят"), reviewed.Added), (Tr("Ще се създадат"), reviewed.Created)];
            return string.Join("\n\n", groups.Where(group => group.Items.Count > 0)
                .Select(group => $"{group.Label}:\n" + string.Join("\n", group.Items.Select(item => "  " + item))));
        }
    }
}
