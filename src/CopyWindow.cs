using Avalonia.Controls;

namespace HandyDb;

/// <summary>Копира избраните таблици в друга база или схема, включително през друга връзка.</summary>
internal sealed class CopyWindow : TransferWindow
{
    private readonly SqlBrowser from;
    private readonly ComboBox charset = new() { ItemsSource = FirebirdBrowser.Charsets.Select(item => item.Label).ToArray(), MinWidth = 260 };
    private readonly StackPanel encoding;
    // Същата база, прочетена с избраната кодировка.
    private SqlBrowser source;
    private readonly StackPanel summary = new() { Spacing = 10 };
    private readonly RadioButton withRows = Choice(Tr("Структура и данни"), "what", true), structureOnly = Choice(Tr("Само структурата"), "what", false);
    private readonly RadioButton skip = Choice(Tr("Пропусни ги"), "existing", true), replace = Choice(Tr("Презапиши ги"), "existing", false);
    private readonly StackPanel existing;
    private readonly bool whole;
    private readonly string? place;
    private CopyPlan? plan;

    public override bool Uses(SqlBrowser browser) => base.Uses(browser) || ReferenceEquals(from.Connection, browser.Connection);

    public CopyWindow(DraggedTables tables, SqlBrowser to, string schema, TabGuard into)
        : base(to, tables.Names is null ? Tr($"Копиране на {to.TheContainer} {(to.SingleDatabase ? tables.Browser.Title(tables.Schema) : tables.Schema)}") : tables.Names.Length == 1 ? Tr($"Копиране на {tables.Names[0]}") : Tr($"Копиране на {tables.Names.Length:N0} таблици"), Tr("Копирай"))
    {
        source = from = tables.Browser;
        Avalonia.Automation.AutomationProperties.SetName(charset, Tr("Кодировка на текстовете"));
        encoding = new StackPanel { Spacing = 4, IsVisible = false, Children = { Ui.Row(Ui.Text(Tr("Кодировка на текстовете")), charset), Ui.MutedText(Tr("Базата, от която копираш, няма записана кодировка.")) } };
        whole = tables.Names is null;
        existing = Ui.Row(skip, replace);
        Height = 520;
        var target = PickBox.Create(to.HasContainerSchema ? Tr("Схема") : Tr("База"), schema, to.Databases);
        target.MinWidth = 260;
        var check = Ui.Button(Tr("Провери"));
        // Връзката е към една база и няма какво да се избира.
        var file = to.SingleDatabase;
        place = file ? to.Title(schema) : null;
        Body.Children.Add(Line(Tr($"От: {from.Name} / {(file ? from.Title(tables.Schema) : tables.Schema)}")));
        Body.Children.Add(Line(Tr($"Към: {to.Name}{(file ? " / " + place : "")}")));
        Body.Children.Add(file ? Ui.Row(check) : Ui.Row(Ui.Text(Tr($"В {to.ContainerWord}")), target, check));
        if (!file)
            Body.Children.Add(Ui.MutedText(Tr($"Може да избереш друга {to.ContainerWord} или да напишеш ново име, за да се създаде нова.")));
        Body.Children.Add(Ui.Row(withRows, structureOnly));
        Body.Children.Add(encoding);
        Body.Children.Add(summary);

        Opened += async (_, _) => await CheckAsync();
        charset.SelectionChanged += async (_, _) =>
        {
            if (!encoding.IsVisible || charset.SelectedIndex < 0)
                return;
            source = ((FirebirdBrowser)from).Reading(FirebirdBrowser.Charsets[charset.SelectedIndex].Code);
            await CheckAsync();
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
        withRows.IsCheckedChanged += (_, _) => ShowPlan();
        replace.IsCheckedChanged += (_, _) => ShowPlan();
        Start.Click += async (_, _) =>
        {
            if (plan is not { } reviewed)
                return;
            var chosen = Chosen(reviewed);
            var rows = withRows.IsChecked == true;
            var replaced = chosen.Where(reviewed.Existing.ContainsKey).ToArray();
            if (replaced.Length > 0 && !await Ui.ConfirmAsync(this, Tr("Презаписване на таблици"),
                    Tr($"Да презапиша ли таблиците в „{place ?? reviewed.Schema}“ на връзка „{to.Name}“{(rows ? "" : Tr(" с празни"))}? Старите данни в тях се изтриват и не могат да се върнат. ") +
                    (!to.TransfersAtOnce ? Tr("Ако копирането спре по средата, част от тях може да липсват.") : Tr("Ако копирането спре по средата, всичко остава каквото е било.")), Tr("Презапиши"),
                    Tr("Ще се презапишат:\n") + string.Join("\n", replaced.Select(name => "  " + reviewed.Existing[name])) +
                    (reviewed.Lost.Count == 0 ? "" : Tr("\n\nТригери и правила, които ще се изтрият и няма да се върнат:\n") + string.Join("\n", reviewed.Lost.Select(name => "  " + name)))))
                return;
            CopyResult? result = null;
            Enable(false);
            var success = await RunCheckedAsync((accepted, progress, token) => into(to, reviewed.Schema, chosen.Concat(chosen.Select(name => name[(name.IndexOf('.') + 1)..])).ToHashSet(to.Structure.Names),
                async () => result = await to.CopyAsync(source, chosen, reviewed with { AcceptedBroken = accepted }, rows, progress, token)));
            Enable(true);
            // След работата базата вече е друга и прегледът не важи.
            plan = null;
            summary.Children.Clear();
            if (!success)
                return;
            foreach (var warning in result!.Warnings)
                summary.Children.Add(Line(warning, warning: true));
            Say(Tr($"Готово в „{place ?? reviewed.Schema}“: таблици {result.Tables:N0}, редове {result.Rows:N0}, изгледи {result.Views:N0}, тригери {result.Triggers:N0}") +
                (whole && to is not SqliteBrowser ? Tr($", процедури и функции {result.Routines:N0}") : "") + "." +
                (result.Warnings.Count > 0 ? Tr(" Виж предупрежденията по-горе.") : ""), result.Warnings.Count > 0);
        };

        void Enable(bool enabled) =>
            charset.IsEnabled = target.IsEnabled = check.IsEnabled = withRows.IsEnabled = structureOnly.IsEnabled = skip.IsEnabled = replace.IsEnabled = enabled;

        async Task CheckAsync()
        {
            var name = target.Text?.Trim() ?? "";
            plan = null;
            summary.Children.Clear();
            Start.IsEnabled = false;
            if (to.NameProblem(name) is { } wrong)
            {
                Say(wrong, warning: true);
                return;
            }
            Enable(false);
            CopyPlan? found = null;
            string? unknown = null;
            var success = await RunAsync(important: false, async (progress, token) =>
            {
                progress.Report(new(Tr("Сравняване…"), 1));
                if (!encoding.IsVisible && from is FirebirdBrowser old && to is FirebirdBrowser newer)
                    unknown = await old.UnknownCharsetAsync(newer);
                found = await to.PlanCopyAsync(source, tables.Schema, tables.Names, name, token);
            });
            Enable(true);
            if (unknown is not null)
            {
                charset.SelectedIndex = Math.Max(0, Array.FindIndex(FirebirdBrowser.Charsets, item => item.Code == unknown));
                encoding.IsVisible = true;
            }
            if (!success)
                return;
            plan = found;
            // Презаписването се избира наново за всяка база.
            skip.IsChecked = true;
            ShowPlan();
        }
    }

    private string[] Chosen(CopyPlan reviewed) => reviewed.Names.Except(reviewed.Blocked)
        .Where(name => replace.IsChecked == true || !reviewed.Existing.ContainsKey(name)).ToArray();

    private void ShowPlan()
    {
        if (plan is not { } found)
            return;
        summary.Children.Clear();
        void Add(string label, IReadOnlyList<string> items, bool warning)
        {
            if (items.Count > 0)
                summary.Children.Add(Line($"{label} ({items.Count:N0}): {MySqlBrowser.Some(items, 12)}.", warning));
        }
        var chosen = Chosen(found);
        if (found.NewDatabase)
            summary.Children.Add(Line(Tr($"Ще се създаде нова {Browser.ContainerWord} „{found.Schema}“.")));
        Add(Tr("Ще се създадат"), chosen.Where(name => !found.Existing.ContainsKey(name)).ToArray(), false);
        if (found.Existing.Count > 0)
        {
            Add(Tr("Вече ги има там"), found.Existing.Values.ToArray(), true);
            summary.Children.Add(existing);
            if (replace.IsChecked == true)
                Add(Tr("Тригери и правила, които ще се изтрият и няма да се върнат"), found.Lost, true);
        }
        Add(Tr("Ще се пропуснат, защото там името е на обект от друг вид"), found.Blocked, true);
        if (withRows.IsChecked == true && found.Source.Tables.Where(table => chosen.Contains(table.Name)).Sum(table => table.Bytes) is var bytes and > 0)
            summary.Children.Add(Line(Tr($"Данни: около {MySqlBrowser.Size(bytes)}.")));
        foreach (var note in found.Notes)
            summary.Children.Add(Line(note, warning: true));
        if (found.Routines > 0)
            summary.Children.Add(Line(Tr($"Процедури и функции: {found.Routines:N0}.")));
        // Празна база също може да се копира.
        var any = chosen.Length + found.Routines > 0 || whole && found.NewDatabase;
        Say(found.Problem ?? (any ? "" : Tr("Няма какво да се копира.")), warning: true);
        Start.IsEnabled = found.Problem is null && any;
    }

    private static RadioButton Choice(string text, string group, bool chosen) => new() { Content = text, GroupName = group, IsChecked = chosen, MinHeight = 28 };
}
