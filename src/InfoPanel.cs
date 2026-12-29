using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Колоната вдясно с информация за избраното в дървото.</summary>
internal sealed class InfoPanel : UserControl
{
    private readonly ContentControl place = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private InfoTarget? target;
    private InfoView? view;

    public InfoPanel(Action close)
    {
        var hide = Ui.IconButton(Ui.Icons.Close, Tr("Скрий информацията"));
        hide.Click += (_, _) => close();
        var header = new DockPanel { Height = 34, Margin = new Thickness(12, 0, 4, 0) };
        DockPanel.SetDock(hide, Dock.Right);
        header.Children.Add(hide);
        header.Children.Add(new TextBlock { Text = Tr("Информация"), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(header, Dock.Top);
        Content = new DockPanel { Children = { header, place } }.Use(Panel.BackgroundProperty, Ui.Side);
        Avalonia.Automation.AutomationProperties.SetName(this, Tr("Информация"));
        Clear();
    }

    /// <param name="again">Чете наново и когато избраното е същото.</param>
    public void Show(InfoTarget? wanted, Button[] actions, bool again = false)
    {
        if (!again && wanted == target && wanted is not null)
            return;
        Stop();
        if (wanted is null)
        {
            Clear();
            return;
        }
        target = wanted;
        view = new InfoView(wanted, narrow: true);
        var icon = Ui.Icon(wanted.Icon, 22);
        icon.Margin = new Thickness(0, 2, 10, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        view.Copy.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(view.Copy, Dock.Right);
        var under = Ui.MutedText(wanted.Place);
        under.TextWrapping = TextWrapping.Wrap;
        var title = new DockPanel
        {
            Children =
            {
                icon, view.Copy,
                new StackPanel { Children = { new SelectableTextBlock { Text = wanted.Name, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap }, under } }
            }
        };
        var top = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 14), Children = { title } };
        if (actions.Length > 0)
            top.Children.Add(Ui.Tools([.. actions]));
        DockPanel.SetDock(top, Dock.Top);
        view.Status.Margin = new Thickness(0, 10, 0, 0);
        DockPanel.SetDock(view.Status, Dock.Bottom);
        place.Content = new DockPanel { Margin = new Thickness(12, 4, 6, 12), Children = { top, view.Status, view } };
        _ = view.LoadAsync();
    }

    public void Stop() => view?.Stop();

    private void Clear()
    {
        (target, view) = (null, null);
        var hint = Ui.MutedText(Tr("Избери връзка, база или таблица в дървото."));
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(12, 4);
        hint.VerticalAlignment = VerticalAlignment.Top;
        place.Content = hint;
    }
}
