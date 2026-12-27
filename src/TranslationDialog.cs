using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace HandyDb;

/// <summary>Създава или допълва файла, в който всеки може да преведе програмата на своя език.</summary>
internal sealed class TranslationDialog : Window
{
    public TranslationDialog()
    {
        Title = Tr("Нов превод");
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var text = Ui.Text(Tr("Избери език. Handy DB ще създаде текстов файл с всички английски текстове и празно място за превода до всеки от тях. " +
            "Ако файлът вече го има, в него се добавят само новите текстове."));
        text.TextWrapping = TextWrapping.Wrap;
        var languages = CultureInfo.GetCultures(CultureTypes.NeutralCultures | CultureTypes.SpecificCultures)
            .Where(culture => culture.Name.Length > 0 && (culture.IsNeutralCulture || culture.Name == "pt-BR") && culture.Name is not (Lang.Bulgarian or Lang.English))
            .Select(culture => $"{culture.NativeName} ({culture.Name})").Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var choice = PickBox.Create(Tr("Език"), "", languages);
        choice.PlaceholderText = Tr("например de или Deutsch");
        var result = Ui.Text("");
        result.TextWrapping = TextWrapping.Wrap;
        result.IsVisible = false;
        var close = Ui.Button(Tr("Затвори"));
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        var create = Ui.Button(Tr("Създай файла"));
        create.IsDefault = true;

        string? Code()
        {
            var typed = choice.Text?.Trim() ?? "";
            if (typed.EndsWith(')') && typed.LastIndexOf('(') is >= 0 and var open)
                typed = typed[(open + 1)..^1];
            return Lang.IsCode(typed) && !typed.Equals(Lang.Bulgarian, StringComparison.OrdinalIgnoreCase) && !typed.Equals(Lang.English, StringComparison.OrdinalIgnoreCase)
                ? CultureInfo.GetCultureInfo(typed).Name : null;
        }
        void Check() => create.IsEnabled = Code() is not null;
        choice.TextChanged += (_, _) => Check();
        Check();
        create.Click += async (_, _) =>
        {
            if (Code() is not { } code)
                return;
            result.IsVisible = true;
            try
            {
                var path = Lang.Prepare(code);
                result.Text = Tr($"Файлът е {path}.\n\nНа всеки ред напиши превода в кавичките след двоеточието и запази файла. Частите като {"{0}"} се заместват със стойности и трябва да останат. " +
                    $"Непреведеното се показва на английски. После избери езика от настройките и пусни програмата отново.");
                await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(Lang.Folder));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                result.Text = Tr($"Файлът не беше създаден: {error.Message}");
            }
        };
        var buttons = Ui.Row(close, create);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 14, Children = { text, choice, result, buttons } };
        Opened += (_, _) => choice.Focus();
    }
}
