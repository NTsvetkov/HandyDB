using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace HandyDb;

/// <summary>Прозорчето под клетката: календар за дата или списък с възможните стойности.</summary>
internal static class CellPicker
{
    public static bool Supports(Column column) => column.Date != DateKind.None || column.Choices is { Count: > 0 };

    /// <param name="pick">Получава избраната стойност. Null е SQL NULL.</param>
    public static Flyout Create(Column column, string? value, Action<string?> pick)
    {
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Pick(string? chosen)
        {
            pick(chosen);
            flyout.Hide();
        }
        flyout.Content = column.Date != DateKind.None ? Dates(column, value, Pick, flyout)
            : column.Many ? Checks(column, value, Pick, flyout) : Choices(column, value, Pick, flyout);
        return flyout;
    }

    private static Control Dates(Column column, string? value, Action<string?> pick, Flyout flyout)
    {
        var timed = column.Date != DateKind.Date;
        var (day, hour) = DateText.Read(value);
        var calendar = new Avalonia.Controls.Calendar
        {
            SelectionMode = CalendarSelectionMode.SingleDate, SelectedDate = day ?? DateTime.Today, DisplayDate = day ?? DateTime.Today,
            FirstDayOfWeek = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek, HorizontalAlignment = HorizontalAlignment.Center
        };
        var time = new TextBox { Text = hour, Width = 130 };
        AutomationProperties.SetName(time, Tr("Час"));
        var error = new TextBlock { Text = Tr("Часът се пише като 09:05:03."), IsVisible = false }.Use(TextBlock.ForegroundProperty, Ui.Warning);
        time.TextChanged += (_, _) => error.IsVisible = false;

        void Apply()
        {
            if (calendar.SelectedDate is not { } chosen)
                return;
            // Непипнатият час остава точно както е записан.
            if ((time.Text == hour ? hour : DateText.Time(time.Text ?? "")) is { } clock)
                pick(DateText.Write(column.Date, value, chosen, clock));
            else
            {
                time.Focus();
                error.IsVisible = true;
            }
        }

        // При дата с час едно щракване само избира деня, за да може да се поправи и часът.
        calendar.AddHandler(timed ? InputElement.DoubleTappedEvent : InputElement.TappedEvent, (object? _, TappedEventArgs e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<CalendarDayButton>(includeSelf: true) is not null)
                Apply();
        }, RoutingStrategies.Bubble, true);

        var content = new StackPanel { Spacing = 8, Children = { calendar } };
        if (timed)
        {
            content.Children.Add(Ui.Row(Ui.Text(Tr("Час")), time));
            content.Children.Add(error);
        }
        var now = Ui.Button(timed ? Tr("Сега") : Tr("Днес"));
        now.Click += (_, _) => pick(DateText.Now(column.Date, value));
        var buttons = Ui.Row(now);
        if (column.Nullable)
            buttons.Children.Add(Null(pick));
        if (timed)
        {
            var apply = Ui.Button(Tr("Приложи"), primary: true);
            apply.Click += (_, _) => Apply();
            buttons.Children.Add(apply);
        }
        content.Children.Add(buttons);
        content.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            // В изгледа с месеци и години Enter отваря избраното, а върху бутон го натиска.
            if (e.Key != Key.Enter || calendar.DisplayMode != CalendarMode.Month || buttons.IsKeyboardFocusWithin)
                return;
            e.Handled = true;
            Apply();
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) => calendar.Focus();
        return content;
    }

    private static Control Choices(Column column, string? value, Action<string?> pick, Flyout flyout)
    {
        var all = column.Choices!.Select(choice => Item(column.Numeric ? NumberText.Display(choice)! : choice.Length == 0 ? "\"\"" : choice, choice)).ToList();
        if (column.Nullable)
        {
            var none = Item("NULL", null);
            none.FontStyle = FontStyle.Italic;
            none.Opacity = 0.65;
            all.Add(none);
        }
        var list = new ListBox { ItemsSource = all, MaxHeight = 300, MinWidth = 180, MaxWidth = 460 };
        list.SelectedItem = all.FirstOrDefault(item => (string?)item.Tag == value) ??
            all.FirstOrDefault(item => item.Tag is string text && text.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? all[0];
        var content = new StackPanel { Spacing = 6 };
        var search = new TextBox { PlaceholderText = Tr("Търси") };
        var many = all.Count > 40;
        if (many)
            content.Children.Add(search);
        content.Children.Add(list);

        search.TextChanged += (_, _) =>
        {
            var found = all.Where(item => ((string)item.Content!).Contains(search.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = found;
            list.SelectedItem = found.FirstOrDefault();
        };
        list.Tapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } item)
                pick((string?)item.Tag);
        };
        content.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is ListBoxItem item)
            {
                e.Handled = true;
                pick((string?)item.Tag);
            }
            else if (e.Key == Key.Down && search.IsFocused)
            {
                e.Handled = true;
                FocusSelected(list);
            }
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) =>
        {
            if (many)
                search.Focus();
            else
                FocusSelected(list);
        };
        return content;

        static ListBoxItem Item(string label, string? choice)
        {
            // Прозорчето наследява стиловете на таблицата, а в нея редовете не взимат фокуса.
            var item = new ListBoxItem { Content = label, Tag = choice, Padding = new Thickness(8, 4), Focusable = true };
            TextSearch.SetText(item, label);
            return item;
        }
    }

    private static void FocusSelected(ListBox list)
    {
        if (list.SelectedItem is { } selected)
            list.ScrollIntoView(selected);
        list.UpdateLayout();
        (list.SelectedItem as Control ?? list).Focus();
    }

    /// <summary>Тип set в MySQL: няколко стойности, разделени със запетая.</summary>
    private static Control Checks(Column column, string? value, Action<string?> pick, Flyout flyout)
    {
        var chosen = (value ?? "").Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase);
        var boxes = column.Choices!.Select(choice => new CheckBox
        {
            Content = new TextBlock { Text = choice }, Tag = choice, IsChecked = chosen.Contains(choice)
        }).ToArray();
        var list = new StackPanel();
        list.Children.AddRange(boxes);
        void Apply() => pick(string.Join(',', boxes.Where(box => box.IsChecked == true).Select(box => (string)box.Tag!)));

        var apply = Ui.Button(Tr("Приложи"), primary: true);
        apply.Click += (_, _) => Apply();
        var buttons = Ui.Row(apply);
        if (column.Nullable)
            buttons.Children.Insert(0, Null(pick));
        list.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            // Интервалът слага отметката, а Enter приема всички.
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            Apply();
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) => boxes[0].Focus();
        return new StackPanel { Spacing = 8, Children = { new ScrollViewer { Content = list, MaxHeight = 300 }, buttons } };
    }

    private static Button Null(Action<string?> pick)
    {
        var button = Ui.Button("NULL");
        button.Click += (_, _) => pick(null);
        return button;
    }
}
