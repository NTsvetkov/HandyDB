using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace HandyDb;

/// <summary>Заявките, които програмата праща към сървърите, докато е пусната. Най-новите са отгоре.</summary>
internal sealed class QueryPanel : UserControl
{
    private const string Widths = "56,120,*,96";
    private readonly AvaloniaList<LoggedQuery> shown = [];
    private readonly ListBox list;
    private readonly TextBox search = new() { PlaceholderText = Tr("Търси в заявките"), Width = 200, FontSize = Ui.SmallSize };
    private readonly CheckBox service = new() { Content = Tr("Без служебните"), IsChecked = AppSettings.Current.HideServiceQueries };
    private readonly TextBlock count = Ui.MutedText("");
    private readonly TextBox text = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, AcceptsReturn = true, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap,
        BorderThickness = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(10, 6)
    };

    public QueryPanel(Action close)
    {
        list = new ListBox
        {
            ItemsSource = shown, Background = Brushes.Transparent, AutoScrollToSelectedItem = false,
            ItemTemplate = new FuncDataTemplate<LoggedQuery>((entry, _) => entry is null ? null : Row(entry), false)
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(8, 0)), new Setter(MinHeightProperty, 22d) }
        });
        Avalonia.Automation.AutomationProperties.SetName(list, Tr("Заявки в сесията"));
        Avalonia.Automation.AutomationProperties.SetName(search, Tr("Търси в заявките"));
        Avalonia.Automation.AutomationProperties.SetName(text, Tr("Пълният текст на заявката"));
        list.SelectionChanged += (_, _) => ShowText();
        search.TextChanged += (_, _) => Refresh();
        ToolTip.SetTip(service, Tr("Скрива заявките, с които програмата чете каталога и настройва връзката"));
        service.IsCheckedChanged += (_, _) =>
        {
            AppSettings.Change(AppSettings.Current with { HideServiceQueries = service.IsChecked == true });
            Refresh();
        };

        var copy = Ui.IconButton(Ui.Icons.Copy, Tr("Копирай заявката"));
        copy.Click += async (_, _) =>
        {
            if (list.SelectedItem is LoggedQuery entry && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(entry.Sql);
        };
        var clear = Ui.IconButton(Ui.Icons.Delete, Tr("Изчисти списъка"));
        clear.Click += (_, _) => QueryLog.Clear();
        var hide = Ui.IconButton(Ui.Icons.Close, Tr("Скрий заявките"));
        hide.Click += (_, _) => close();
        var title = new TextBlock { Text = Tr("Заявки в сесията"), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(title, Tr("Списъкът е само в паметта и изчезва със затварянето на програмата. Стойностите на параметрите не се показват, а в заявка с парола всички текстове са скрити. " +
            "BEGIN и COMMIT, които драйверът праща сам, не се виждат."));
        var tools = Ui.Row(search, service, copy, clear, hide);
        var header = new DockPanel { Margin = new Thickness(12, 4, 6, 4) };
        DockPanel.SetDock(tools, Dock.Right);
        count.Margin = new Thickness(10, 0);
        header.Children.Add(tools);
        header.Children.Add(Ui.Row(title, count));
        DockPanel.SetDock(header, Dock.Top);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,4,2*") };
        body.Children.Add(list);
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 4 }.Use(BackgroundProperty, Ui.Line);
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);
        Grid.SetColumn(text, 2);
        body.Children.Add(text);
        Content = new DockPanel { Children = { header, body } }.Use(Panel.BackgroundProperty, Ui.Main);

        AttachedToVisualTree += (_, _) =>
        {
            QueryLog.Changed += Refresh;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) => QueryLog.Changed -= Refresh;
    }

    private static Control Row(LoggedQuery entry)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(Widths), ColumnSpacing = 8, Background = Brushes.Transparent };
        TextBlock Add(int column, TextBlock cell)
        {
            cell.TextTrimming = TextTrimming.CharacterEllipsis;
            cell.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
            return cell;
        }
        Add(0, Ui.MutedText($"{entry.Time:HH:mm:ss}"));
        Add(1, Ui.MutedText(entry.Place));
        Add(2, new TextBlock { Text = entry.Line, FontFamily = Ui.Mono });
        var took = Add(3, Ui.MutedText(""));
        took.HorizontalAlignment = HorizontalAlignment.Right;
        took.Bind(TextBlock.TextProperty, new Binding(nameof(LoggedQuery.Took)) { Source = entry });
        took.Bind(TextBlock.FontWeightProperty, new Binding(nameof(LoggedQuery.Failed))
        {
            Source = entry, Converter = new FuncValueConverter<bool, FontWeight>(failed => failed ? FontWeight.Bold : FontWeight.Normal)
        });
        return row;
    }

    private void Refresh()
    {
        var filter = search.Text?.Trim() ?? "";
        var all = QueryLog.Read();
        var found = all.Where(entry => !(service.IsChecked == true && entry.Service) &&
            (filter.Length == 0 || entry.Sql.Contains(filter, StringComparison.CurrentCultureIgnoreCase) || entry.Place.Contains(filter, StringComparison.CurrentCultureIgnoreCase))).ToArray();
        count.Text = found.Length == all.Length ? $"{all.Length:N0}" : Tr($"{found.Length:N0} от {all.Length:N0}");
        // Добавя и маха само разликата, за да останат изборът и превъртането.
        var kept = found.ToHashSet();
        var known = shown.Count(kept.Contains);
        if (known == 0 || found.Length - known > 200 || shown.Count - known > 200)
        {
            var chosen = list.SelectedItem;
            shown.Clear();
            shown.AddRange(found);
            list.SelectedItem = chosen is LoggedQuery entry && kept.Contains(entry) ? entry : null;
        }
        else
        {
            for (var i = shown.Count - 1; i >= 0; i--)
                if (!kept.Contains(shown[i]))
                    shown.RemoveAt(i);
            for (var i = 0; i < found.Length; i++)
                if (i >= shown.Count || shown[i] != found[i])
                    shown.Insert(i, found[i]);
        }
        ShowText();
    }

    private void ShowText()
    {
        var wanted = list.SelectedItem is not LoggedQuery entry ? "" : entry.Error is { } error ? $"{entry.Sql}\n\n{Tr("Грешка:")} {error}" : entry.Sql;
        if (text.Text != wanted)
            text.Text = wanted;
        text.PlaceholderText = Tr("Избери заявка, за да видиш целия ѝ текст.");
    }
}
