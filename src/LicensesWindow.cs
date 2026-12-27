using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;

namespace HandyDb;

/// <summary>Номерът на версията и лицензите на програмата и на вградените в нея библиотеки.</summary>
internal sealed class LicensesWindow : Window
{
    /// <summary>Версията и началото на номера на комита, например „1.0.0 (6852784)“.</summary>
    public static string Version
    {
        get
        {
            var full = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            return full.Split('+', 2) is [var number, { Length: >= 7 } commit] ? $"{number} ({commit[..7]})" : full;
        }
    }

    public LicensesWindow()
    {
        Title = Tr("Лицензи");
        Width = 820;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var text = new TextEditor
        {
            Text = Read("LICENSE") + "\n\n" + Read("THIRD-PARTY-NOTICES.txt"), IsReadOnly = true, WordWrap = true,
            FontFamily = Ui.Mono, FontSize = 13, Padding = new Thickness(8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Options = { EnableHyperlinks = false, EnableEmailHyperlinks = false }
        };
        text.Use(ForegroundProperty, "TextControlForeground").Use(BackgroundProperty, Ui.Main);
        var close = Ui.Button(Tr("Затвори"));
        close.IsCancel = true;
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Bottom);
        close.Margin = new Thickness(0, 12, 0, 0);
        // Само пакетът за Windows съдържа този компонент.
        var microsoft = Ui.Text(Tr("В Handy DB за Windows има компонент на Microsoft за SQL Server (Microsoft.Data.SqlClient.SNI), който не е под лиценза MIT. " +
            "С използването на програмата приемаш и неговите условия. Те са в точка 12 по-долу."));
        microsoft.TextWrapping = TextWrapping.Wrap;
        microsoft.Margin = new Thickness(0, 0, 0, 12);
        microsoft.IsVisible = OperatingSystem.IsWindows();
        DockPanel.SetDock(microsoft, Dock.Top);
        Content = new DockPanel { Margin = new Thickness(16), Children = { close, microsoft, text } };
        Opened += (_, _) => close.Focus();
    }

    private static string Read(string name)
    {
        using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("HandyDb." + name)!);
        return reader.ReadToEnd();
    }
}
