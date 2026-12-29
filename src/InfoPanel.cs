using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Колоната вдясно: информация за избраното в дървото или форма за избрания ред.</summary>
internal sealed class InfoPanel : UserControl
{
    private readonly ContentControl place = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Decorator formPlace = new();
    private readonly TabControl sections;
    private readonly TabItem formTab;
    private InfoTarget? target;
    private InfoView? view;
    private bool switching;

    /// <param name="choose">Човекът е избрал раздел: true е формата.</param>
    public InfoPanel(Action close, Action<bool> choose)
    {
        var hide = Ui.IconButton(Ui.Icons.Close, Tr("Скрий колоната"));
        hide.Margin = new Thickness(0, 0, 4, 0);
        hide.Click += (_, _) => close();
        sections = Ui.Tabs(hide);
        formTab = Ui.Tab(Tr("Форма"), formPlace, result: true);
        ToolTip.SetTip(formTab, Tr("Избраният ред от таблицата, с всички полета едно под друго · F6"));
        sections.Items.Add(Ui.Tab(Tr("Информация"), place, result: true));
        sections.Items.Add(formTab);
        sections.SelectionChanged += (_, e) =>
        {
            if (!switching && ReferenceEquals(e.Source, sections))
                choose(sections.SelectedItem == formTab);
        };
        Content = new DockPanel { Children = { sections } }.Use(Panel.BackgroundProperty, Ui.Side);
        Clear();
    }

    /// <summary>Сменя раздела.</summary>
    /// <param name="form">Null показва информацията.</param>
    /// <param name="possible">В активния таб има таблица, чийто ред може да се покаже.</param>
    public void ShowForm(Control? form, bool possible)
    {
        formTab.IsEnabled = possible;
        formTab.Opacity = possible ? 1 : 0.5;
        if (formPlace.Child != form)
            formPlace.Child = form;
        switching = true;
        sections.SelectedIndex = form is null ? 0 : 1;
        switching = false;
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
        place.Content = new DockPanel { Margin = new Thickness(12, 12, 6, 12), Children = { top, view.Status, view } };
        _ = view.LoadAsync();
    }

    public void Stop() => view?.Stop();

    private void Clear()
    {
        (target, view) = (null, null);
        var hint = Ui.MutedText(Tr("Избери връзка, база или таблица в дървото."));
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(12, 12);
        hint.VerticalAlignment = VerticalAlignment.Top;
        place.Content = hint;
    }
}
