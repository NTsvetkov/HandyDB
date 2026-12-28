using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Какво е новото в по-новите издания и връзка към страницата за сваляне.</summary>
internal sealed class UpdateWindow : Window
{
    /// <param name="releases">Поне едно издание, първо най-новото.</param>
    public UpdateWindow(Release[] releases)
    {
        Title = Tr("Нова версия");
        Width = 620;
        Height = 460;
        MinWidth = 420;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var title = Ui.Text($"Handy DB {releases[0].Version}");
        title.FontSize = 18;
        title.FontWeight = FontWeight.SemiBold;
        var current = Ui.MutedText(Tr($"Сега ползваш {UpdateCheck.Current}."));
        var top = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 10), Children = { title, current } };
        DockPanel.SetDock(top, Dock.Top);

        var bulgarian = AppSettings.Current.Language == Lang.Bulgarian;
        // При пропуснати версии се виждат новостите от всички.
        var notes = new TextBox
        {
            Text = string.Join("\n\n\n", releases.Select(release => $"{release.Version}" +
                (release.Published is { } date ? $" · {date.LocalDateTime:d}" : "") + "\n\n" + UpdateCheck.Notes(release.Body, bulgarian))),
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top
        };
        Avalonia.Automation.AutomationProperties.SetName(notes, Tr("Какво е новото"));

        var hint = Ui.MutedText(Tr("Програмата не се обновява сама. Свали новата версия от страницата в GitHub. Връзките и настройките ти остават."));
        hint.TextWrapping = TextWrapping.Wrap;
        var close = Ui.Button(Tr("Затвори"));
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        var open = Ui.Button(Tr("Страница за сваляне"), primary: true, tip: UpdateCheck.Page.AbsoluteUri);
        open.Click += async (_, _) =>
        {
            if (!await Launcher.LaunchUriAsync(UpdateCheck.Page))
                hint.Text = Tr($"Браузърът не се отвори. Адресът е {UpdateCheck.Page.AbsoluteUri}");
        };
        var buttons = Ui.Row(close, open);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var bottom = new StackPanel { Spacing = 10, Margin = new Thickness(0, 10, 0, 0), Children = { hint, buttons } };
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(16), Children = { top, bottom, notes } };
        Opened += (_, _) => open.Focus();
    }
}
