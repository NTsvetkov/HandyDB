using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace HandyDb;

/// <summary>Поле, в което може да се пише, и списък с всички възможности от стрелката или F4.</summary>
internal static class PickBox
{
    /// <param name="empty">Ред в списъка, който изчиства полето.</param>
    /// <param name="merge">Съчетава избраното с вече написаното, например запазва дължината на типа.</param>
    public static AutoCompleteBox Create(string label, string text, IEnumerable<string> items, string? empty = null,
        Func<string, string, string>? merge = null)
    {
        var box = new AutoCompleteBox
        {
            Text = text, ItemsSource = items.ToArray(), FilterMode = AutoCompleteFilterMode.Contains, MinimumPrefixLength = 1,
            IsTextCompletionEnabled = false
        };
        AutomationProperties.SetName(box, label);
        var arrow = Ui.IconButton(Ui.Icons.Down, Tr("Избери от списъка"), 10);
        ToolTip.SetTip(arrow, Tr("Избери от списъка · F4"));
        arrow.MinHeight = 22;
        arrow.Padding = new Thickness(6, 0);
        arrow.Focusable = false;
        arrow.Click += (_, _) => Open(box, arrow, empty, merge);
        box.InnerRightContent = arrow;
        box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.F4 || e.KeyModifiers != KeyModifiers.None)
                return;
            e.Handled = true;
            Open(box, arrow, empty, merge);
        }, RoutingStrategies.Tunnel);
        return box;
    }

    private static void Open(AutoCompleteBox box, Control arrow, string? empty, Func<string, string, string>? merge)
    {
        box.IsDropDownOpen = false;
        var all = (empty is null ? [] : new[] { empty }).Concat((box.ItemsSource ?? Array.Empty<string>()).Cast<string>()).ToArray();
        var typed = box.Text?.Trim() ?? "";
        var list = new ListBox { ItemsSource = all, MaxHeight = 300, Width = 260 };
        list.SelectedItem = typed.Length == 0 ? empty : all.FirstOrDefault(item => item == typed) ??
            all.FirstOrDefault(item => Base(item).Equals(Base(typed), StringComparison.OrdinalIgnoreCase));
        var content = new StackPanel { Spacing = 6 };
        var search = new TextBox { PlaceholderText = Tr("Търси") };
        if (all.Length > 40)
            content.Children.Add(search);
        content.Children.Add(list);
        var flyout = new Flyout { Content = content, Placement = PlacementMode.BottomEdgeAlignedRight };

        void Pick(object? chosen)
        {
            if (chosen is not string value)
                return;
            box.Text = value == empty ? "" : merge?.Invoke(typed, value) ?? value;
            flyout.Hide();
            // Дължината или стойностите в скобите се избират, за да се напишат направо.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (box.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is not { Text: { } result } inner)
                    return;
                inner.Focus();
                var open = result.IndexOf('(');
                var close = result.LastIndexOf(')');
                inner.SelectionStart = open < 0 || close < open ? result.Length : open + 1;
                inner.SelectionEnd = open < 0 || close < open ? result.Length : close;
            });
        }

        search.TextChanged += (_, _) =>
        {
            var found = all.Where(item => item.Contains(search.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = found;
            list.SelectedItem = found.FirstOrDefault();
        };
        list.Tapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } item)
                Pick(item.DataContext);
        };
        content.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Pick(list.SelectedItem);
            }
            else if (e.Key == Key.Down && search.IsFocused)
            {
                e.Handled = true;
                (list.ContainerFromIndex(Math.Max(0, list.SelectedIndex)) ?? list).Focus();
            }
        }, RoutingStrategies.Tunnel);
        flyout.Opened += (_, _) =>
        {
            if (list.SelectedItem is { } current)
                list.ScrollIntoView(current);
            list.UpdateLayout();
            if (all.Length > 40)
                search.Focus();
            else
                (list.ContainerFromIndex(Math.Max(0, list.SelectedIndex)) ?? list).Focus();
        };
        flyout.ShowAt(arrow);
    }

    private static string Base(string text) => text.Split('(')[0].Trim();

    /// <summary>varchar(80) и избор на char остават с дължина 80, а същият тип не губи написаното в скобите.</summary>
    public static string MergeType(string typed, string chosen)
    {
        var from = Base(typed).ToLowerInvariant();
        var to = Base(chosen).ToLowerInvariant();
        string[][] alike = [["varchar", "char"], ["varbinary", "binary"], ["enum", "set"]];
        var open = typed.IndexOf('(');
        return open > 0 && typed.EndsWith(')') && chosen.EndsWith(')') && (from == to || alike.Any(group => group.Contains(from) && group.Contains(to)))
            ? to + typed[open..] : chosen;
    }
}
