using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Показва истинските заявки преди изпълнение. Паролата се вижда само като точки.</summary>
internal sealed class UserReviewWindow : Window
{
    /// <returns>True, ако заявките трябва да се изпълнят.</returns>
    public static Task<bool> AskAsync(Window owner, SqlBrowser browser, IReadOnlyList<UserPlan> plans, string title, string action) =>
        new UserReviewWindow(browser, plans, title, action).ShowDialog<bool>(owner);

    private UserReviewWindow(SqlBrowser browser, IReadOnlyList<UserPlan> plans, string title, string action)
    {
        Title = title;
        Width = 700;
        Height = 480;
        MinWidth = 460;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var statements = plans.SelectMany(plan => plan.Statements).ToArray();
        var sql = string.Join("\n", statements.Select(statement => statement.Shown + ";"));
        var head = Ui.Text(Tr($"Връзка: {browser.Name}. {(plans.Count == 1 ? Tr("Потребител") : Tr("Потребители"))}: {MySqlBrowser.Some(plans.Select(plan => plan.User.Label))}\n") +
            (statements.Length == 1 ? Tr("Ще се изпълни тази заявка:") : browser is MySqlBrowser ? Tr("Заявките се изпълняват в този ред. Сървърът не може да ги отмени.")
                : statements.Select(statement => statement.Database).Distinct().Count() > 1 ? Tr("Заявките се изпълняват в този ред, поотделно за всяка база.")
                : Tr("Заявките се изпълняват заедно. Ако една бъде отказана, нищо не се променя.")));
        head.TextWrapping = TextWrapping.Wrap;
        var warnings = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var warning in plans.SelectMany(plan => plan.Warnings).Distinct())
            warnings.Children.Add(new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap }.Use(TextBlock.ForegroundProperty, Ui.Warning));

        var run = Ui.Button(action, primary: true);
        if (statements.Any(statement => statement.OwnPassword is not null))
        {
            var understood = new CheckBox { Content = Tr("Разбирам, че променям собствения си вход") };
            run.IsEnabled = false;
            understood.IsCheckedChanged += (_, _) => run.IsEnabled = understood.IsChecked == true;
            warnings.Children.Add(understood);
        }
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(false);
        run.Click += (_, _) => Close(true);
        var copy = Ui.Button(sql.Contains('•') ? Tr("Копирай без паролата") : Tr("Копирай"), Ui.Icons.Copy);
        copy.HorizontalAlignment = HorizontalAlignment.Left;
        copy.Click += async (_, _) =>
        {
            if (Clipboard is { } clipboard)
                await clipboard.SetTextAsync(sql);
        };
        var confirm = Ui.Row(cancel, run);
        DockPanel.SetDock(confirm, Dock.Right);
        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0), Children = { confirm, copy } };

        head.Margin = new Thickness(0, 0, 0, 10);
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        var scroll = new ScrollViewer { Content = warnings, MaxHeight = 190 };
        DockPanel.SetDock(scroll, Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                head, buttons, scroll, new TextBox
                {
                    Text = sql, IsReadOnly = true, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap,
                    VerticalContentAlignment = VerticalAlignment.Top
                }
            }
        };
        Opened += (_, _) => cancel.Focus();
    }
}

/// <summary>Парола с „Покажи“ и „Измисли“.</summary>
internal sealed class PasswordField : DockPanel
{
    private readonly TextBox box = new() { PasswordChar = '●' };

    public event Action? Changed;

    public string Text
    {
        get => box.Text ?? "";
        set => box.Text = value;
    }

    public PasswordField(string label)
    {
        AutomationProperties.SetName(box, label);
        var show = Ui.Button(Tr("Покажи"));
        show.Click += (_, _) => Reveal(box.PasswordChar != default);
        var invent = Ui.Button(Tr("Измисли"), tip: Tr("Случайна парола от 20 знака. Запази я някъде, защото после не може да се прочете."));
        invent.Click += (_, _) =>
        {
            box.Text = Invent();
            Reveal(true);
        };
        void Reveal(bool visible)
        {
            box.PasswordChar = visible ? default : '●';
            ((TextBlock)show.Content!).Text = visible ? Tr("Скрий") : Tr("Покажи");
        }
        box.TextChanged += (_, _) => Changed?.Invoke();
        var buttons = Ui.Row(show, invent);
        buttons.Margin = new Thickness(6, 0, 0, 0);
        SetDock(buttons, Dock.Right);
        Children.Add(buttons);
        Children.Add(box);
    }

    /// <summary>Без знаците, които пречат в настройки и адреси, и с по един от всеки вид заради правилата на MySQL.</summary>
    private static string Invent()
    {
        const string lower = "abcdefghijkmnpqrstuvwxyz", upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", digits = "23456789", signs = "-_.";
        var password = (RandomNumberGenerator.GetString(lower, 1) + RandomNumberGenerator.GetString(upper, 1) + RandomNumberGenerator.GetString(digits, 1) +
            RandomNumberGenerator.GetString(signs, 1) + RandomNumberGenerator.GetString(lower + upper + digits, 16)).ToCharArray();
        RandomNumberGenerator.Shuffle(password.AsSpan());
        return new string(password);
    }
}

/// <summary>Нов потребител или копие на наличен. Връща null при отказ.</summary>
internal sealed class NewUserDialog : Window
{
    public static readonly string AnyHostHint = Tr("localhost е само от самия сървър, % е отвсякъде. Може и адрес или 192.168.1.%.");

    /// <param name="before">Вече въведеното, когато прозорецът се отваря отново.</param>
    public NewUserDialog(MySqlBrowser browser, UserList list, IReadOnlyList<string> databases, UserDetails? from, NewUser? before, string? problem)
    {
        Title = (from is null ? Tr("Нов потребител") : Tr($"Копие на {from.User.Label}")) + $" · {browser.Name}";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var server = list.Server;
        var name = new TextBox { Text = before?.Name ?? "", MaxLength = server.MariaDb ? 128 : 32 };
        AutomationProperties.SetName(name, Tr("Име"));
        var host = PickBox.Create(Tr("Откъде влиза"), before?.Host ?? from?.User.Host ?? "localhost", ["localhost", "%", "127.0.0.1"]);
        var password = new PasswordField(Tr("Парола")) { Text = before?.Password ?? "" };
        var plugin = new ComboBox
        {
            ItemsSource = server.Plugins, SelectedItem = before?.Plugin ?? (from is not null && server.Plugins.Contains(from.Plugin) ? from.Plugin : server.Plugins.FirstOrDefault()),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(plugin, Tr("Метод за вход"));
        var database = PickBox.Create(Tr("Права върху база"), before?.Scope?.Schema ?? "", databases, Tr("без права засега"));
        database.PlaceholderText = Tr("без права засега");
        RadioButton Preset(string label, int index) => new() { Content = label, GroupName = "rights", FontSize = Ui.TextSize, IsChecked = index == 0 };
        RadioButton[] presets = [Preset(Tr("Само четене"), 0), Preset(Tr("Четене и запис"), 1), Preset(Tr("Всичко"), 2)];
        if (before?.Privileges.Count > 0)
            presets[before.Privileges.Count == UserSql.Read.Length ? 0 : before.Privileges.Count == UserSql.Write.Length ? 1 : 2].IsChecked = true;

        var form = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*"), RowSpacing = 10 };
        Add(Tr("Име"), name);
        Add(Tr("Откъде влиза"), host, AnyHostHint);
        Add(Tr("Парола"), password);
        Add(Tr("Метод за вход"), plugin, server.MariaDb ? null : Tr("Старите програми, например с PHP под 7.4, може да не поддържат caching_sha2_password."));
        if (from is null)
        {
            Add(Tr("Права върху"), database);
            Add("", Ui.Row(presets), Tr("Останалото се нагласява после в таблицата с правата."));
        }
        else
            Add(Tr("Права"), Ui.Text(Tr($"същите като на {from.User.Label}")));

        var message = new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap }.Use(TextBlock.ForegroundProperty, Ui.Warning);
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(null);
        var next = Ui.Button(Tr("Покажи заявките…"), primary: true);
        next.IsDefault = true;
        next.Click += (_, _) =>
        {
            var user = new SqlUser(name.Text?.Trim() ?? "", host.Text?.Trim() ?? "");
            var schema = database.Text?.Trim() ?? "";
            message.Text = user.Name.Length == 0 ? Tr("Въведи име.")
                : user.Host.Length == 0 ? Tr("Въведи откъде влиза.")
                : list.Users.Any(user.Is) ? Tr($"Вече има потребител {user.Label}.")
                : password.Text.Length == 0 ? Tr("Въведи парола или натисни „Измисли“.")
                : schema.Length > 0 && !databases.Contains(schema) ? Tr($"Няма база {schema}.") : "";
            if (message.Text.Length > 0)
                return;
            GrantScope? scope = from is null && schema.Length > 0 ? new GrantScope(server.Exact(schema), "") : null;
            Close(new NewUser(user.Name, user.Host, password.Text, plugin.SelectedItem as string ?? "", scope,
                scope is null ? [] : presets[0].IsChecked == true ? UserSql.Read : presets[1].IsChecked == true ? UserSql.Write : [.. server.All(scope)], from));
        };
        var buttons = Ui.Row(cancel, next);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { form, message, buttons } };
        Opened += (_, _) => name.Focus();

        void Add(string label, Control control, string? hint = null)
        {
            var row = form.RowDefinitions.Count;
            form.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var caption = Ui.Text(label).Use(TextBlock.ForegroundProperty, Ui.Muted);
            caption.VerticalAlignment = VerticalAlignment.Top;
            caption.Margin = new Thickness(0, 6, 0, 0);
            Grid.SetRow(caption, row);
            form.Children.Add(caption);
            if (hint is not null)
            {
                var text = Ui.MutedText(hint);
                text.TextWrapping = TextWrapping.Wrap;
                control = new StackPanel { Spacing = 4, Children = { control, text } };
            }
            Grid.SetRow(control, row);
            Grid.SetColumn(control, 1);
            form.Children.Add(control);
        }
    }
}

/// <summary>Избор на база или таблица, за която да се добави ред с права. Връща null при отказ.</summary>
internal sealed class PlaceDialog : Window
{
    public PlaceDialog(MySqlBrowser browser, IReadOnlyList<string> databases, bool table, string? schema)
    {
        Title = table ? Tr("Права за таблица") : Tr("Права за база");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var database = PickBox.Create(Tr("База"), schema ?? "", databases);
        database.PlaceholderText = Tr("База");
        var name = PickBox.Create(Tr("Таблица"), "", []);
        name.PlaceholderText = Tr("Таблица");
        name.IsVisible = table;
        var message = Ui.MutedText("");
        message.TextWrapping = TextWrapping.Wrap;
        var add = Ui.Button(Tr("Добави"), primary: true);
        add.IsDefault = true;
        string[] tables = [];
        void Check() => add.IsEnabled = databases.Contains(database.Text?.Trim()) && (!table || tables.Contains(name.Text?.Trim()));
        async Task LoadAsync()
        {
            tables = [];
            name.ItemsSource = tables;
            Check();
            if (!table || database.Text?.Trim() is not { } chosen || !databases.Contains(chosen))
                return;
            try
            {
                var found = (await browser.TableNodesAsync(chosen))[chosen].Select(node => node.Label).ToArray();
                if (database.Text?.Trim() != chosen)
                    return;
                tables = found;
                name.ItemsSource = tables;
                message.Text = tables.Length == 0 ? Tr($"В {chosen} няма таблици.") : "";
            }
            catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException or OperationCanceledException)
            {
                message.Text = Tr("Таблиците не се заредиха: ") + error.Message;
            }
            Check();
        }
        database.TextChanged += async (_, _) => await LoadAsync();
        name.TextChanged += (_, _) => Check();
        add.Click += (_, _) => Close(new GrantScope(database.Text!.Trim(), table ? name.Text!.Trim() : ""));
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(null);
        var buttons = Ui.Row(cancel, add);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = { database, name, message, buttons } };
        Opened += async (_, _) =>
        {
            (table && databases.Contains(schema ?? "") ? name : database).Focus();
            await LoadAsync();
        };
    }
}
