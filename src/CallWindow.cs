using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Попълване на параметрите, преглед на заявката и пускане на процедура или функция.</summary>
internal sealed class CallWindow : TransferWindow
{
    private readonly SqlRoutine routine;
    private readonly StackPanel form = new() { Spacing = 6 };
    private readonly TextBox preview = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap, MaxHeight = 130, IsVisible = false };
    private readonly TabControl results = Ui.Tabs(null, results: true);
    private readonly List<Func<RoutineArgument>> inputs = [];
    private RoutineCallInfo? info;
    private IReadOnlyList<string>? statements;

    public CallWindow(SqlRoutine routine) : base(routine.Browser, Tr($"Пускане на {routine.Name}"), Tr("Пусни"))
    {
        this.routine = routine;
        Width = 760;
        Height = 680;
        var place = Line(Tr($"Връзка: {Browser.Name}\nБаза: {Browser.Title(routine.Schema)}"));
        place.FontWeight = FontWeight.Bold;
        Body.Children.AddRange([place, Line(Tr($"{(routine.Kind == RoutineKind.Procedure ? Tr("Процедурата") : Tr("Функцията"))} може да промени данни. Промените се записват веднага."), warning: true), form, preview, results]);
        results.Height = 280;
        results.IsVisible = false;
        AutomationProperties.SetName(preview, Tr("Заявка за изпълнение"));
        Opened += async (_, _) =>
        {
            if (!await RunAsync(important: false, async (progress, _) =>
                {
                    progress.Report(new(Tr("Четене на параметрите…"), 0));
                    info = await Browser.CallInfoAsync(routine);
                }) || info is null)
                return;
            Say(info.Blocked ?? "", warning: true);
            if (info.Blocked is not null)
                return;
            foreach (var parameter in info.Parameters)
                AddInput(parameter);
            if (info.Parameters.Count == 0)
                form.Children.Add(Line(Tr("Няма параметри.")));
            Build();
        };
        Start.Click += async (_, _) => await CallAsync();
    }

    private void AddInput(RoutineParameter parameter)
    {
        var name = new TextBlock { Text = parameter.Name, Width = 170, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        ToolTip.SetTip(name, $"{parameter.Name} {parameter.Type}");
        var type = Ui.MutedText(parameter.Type + parameter.Way switch { ArgumentWay.Out => Tr(" · връща се"), ArgumentWay.InOut => Tr(" · и се връща"), _ => "" });
        type.Width = 170;
        type.TextTrimming = TextTrimming.CharacterEllipsis;
        if (parameter.Way == ArgumentWay.Out)
        {
            form.Children.Add(Ui.Row(name, type));
            inputs.Add(() => new RoutineArgument(parameter, null));
            return;
        }
        var value = new TextBox { Width = 200, AcceptsReturn = parameter.Kind == ArgumentKind.Text, MaxHeight = 80 };
        AutomationProperties.SetName(value, parameter.Name);
        var empty = new CheckBox { Content = "NULL" };
        AutomationProperties.SetName(empty, parameter.Name + Tr(" е NULL"));
        var skip = new CheckBox { Content = Tr("По подразбиране"), IsVisible = parameter.Optional, IsChecked = parameter is { Optional: true, Default: not null } };
        AutomationProperties.SetName(skip, parameter.Name + Tr(" по подразбиране"));
        ToolTip.SetTip(skip, parameter.Default is { } standard ? standard : Tr("Параметърът не се подава. Ако няма стойност по подразбиране, сървърът ще откаже."));
        void Changed()
        {
            empty.IsEnabled = skip.IsChecked != true;
            value.IsEnabled = skip.IsChecked != true && empty.IsChecked != true;
            Build();
        }
        value.TextChanged += (_, _) => Build();
        empty.IsCheckedChanged += (_, _) => Changed();
        skip.IsCheckedChanged += (_, _) => Changed();
        value.IsEnabled = empty.IsEnabled = skip.IsChecked != true;
        form.Children.Add(Ui.Row(name, type, value, empty, skip));
        inputs.Add(() => new RoutineArgument(parameter, empty.IsChecked == true ? null : value.Text ?? "", skip.IsChecked == true));
    }

    /// <summary>Съставя заявката наново след всяка промяна.</summary>
    private void Build()
    {
        if (info is null || inputs.Count != info.Parameters.Count || IsRunning)
            return;
        statements = null;
        try
        {
            statements = Browser.CallStatements(routine, info, inputs.Select(input => input()).ToArray());
            preview.Text = Browser.Script(statements);
            preview.IsVisible = true;
            Say("");
        }
        catch (FormatException error)
        {
            preview.IsVisible = false;
            Say(error.Message);
        }
        Start.IsEnabled = statements is not null && Browser.AllowWrites;
        if (!Browser.AllowWrites)
            Say(Tr("Записът не е разрешен за тази връзка. Включи го от надписа „Само за четене“ горе вдясно или от „Редактирай връзката“."), warning: true);
    }

    private async Task CallAsync()
    {
        if (statements is not { } reviewed || !Start.IsEnabled)
            return;
        form.IsEnabled = false;
        results.IsVisible = false;
        results.Items.Clear();
        RoutineResult? found = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var done = await RunAsync(important: true, async (progress, token) =>
        {
            progress.Report(new(Tr("Изпълнение…"), 0));
            found = await Browser.CallAsync(routine, reviewed, token);
        });
        form.IsEnabled = true;
        Start.IsEnabled = true;
        if (!done || found is null)
            return;
        foreach (var (index, result) in found.Results.Index())
        {
            var model = new DemoTable(Browser.Name, routine.Schema, "SQL", result.Columns.Select((name, column) => new Column(name, Numeric: result.Numeric?[column] == true)).ToArray(), []);
            var grid = new TableEditor(model, readOnly: true, hostStatus: new TextBlock());
            grid.ShowLivePage(new SqlPage(result.Rows, false), 0, null, false);
            results.Items.Add(Ui.Tab(Tr($"Резултат {index + 1}{(result.Truncated ? Tr($" (първите {result.Rows.Length:N0})") : "")}"), grid, result: true));
        }
        if (found.Messages.Count > 0)
            results.Items.Add(Ui.Tab(Tr("Съобщения"), new TextBox { Text = string.Join("\n", found.Messages), IsReadOnly = true, AcceptsReturn = true }, result: true));
        results.IsVisible = results.Items.Count > 0;
        if (results.IsVisible)
        {
            results.SelectedIndex = 0;
            Avalonia.Threading.Dispatcher.UIThread.Post(results.BringIntoView);
        }
        Say(Tr($"Готово за {clock.Elapsed.TotalMilliseconds:N0} ms. {(found.Results.Count == 0 ? Tr("Няма върнати данни. ") : "")}Отворените таблици се обновяват с F5."));
    }
}
