using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Информация за една таблица, схема или база в отделен прозорец, за да може да се сравнява с друга.</summary>
internal sealed class InfoWindow : Window
{
    public InfoWindow(InfoTarget target)
    {
        Title = Tr($"Информация · {target.Name}");
        Width = 560;
        Height = 520;
        MinWidth = 380;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var info = new InfoView(target);
        var title = new SelectableTextBlock { Text = target.Name, FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var top = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 14), Children = { title, Ui.MutedText(target.Place) } };
        DockPanel.SetDock(top, Dock.Top);
        var close = Ui.Button(Tr("Затвори"));
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        var buttons = Ui.Row(info.Copy, close);
        info.Status.Margin = new Thickness(0, 0, 12, 0);
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.AddRange([buttons, info.Status]);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(16), Children = { top, bottom, info } };
        Opened += async (_, _) =>
        {
            close.Focus();
            await info.LoadAsync();
        };
        Closed += (_, _) => info.Stop();
    }
}
