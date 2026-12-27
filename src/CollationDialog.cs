using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

internal sealed record DatabaseChoice(string Name, string Collation);

/// <summary>Нова база, нова схема или кодировка за новите таблици в налична. Връща null при отказ.</summary>
internal sealed class CollationDialog : Window
{
    /// <param name="database">Null значи нова база, чието име се въвежда тук.</param>
    /// <param name="collations">Празно, когато кодировката не се избира, както в PostgreSQL.</param>
    /// <param name="taken">Имената на наличните бази или схеми.</param>
    public CollationDialog(string? database, string current, IReadOnlyList<string> collations, IReadOnlyList<string>? taken = null, bool schema = false, string? hint = null, StringComparer? names = null)
    {
        Title = database is null ? schema ? Tr("Нова схема") : Tr("Нова база") : Tr("Кодировка на базата");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var text = Ui.Text(hint ?? (database is null ? Tr("Кодировката важи за таблиците, които ще създаваш в базата. За всяка от тях може да избереш и друга.")
            : Tr($"Кодировка за новите таблици в {database}. Наличните таблици не се променят: тяхната се сменя от структурата им.")));
        text.TextWrapping = TextWrapping.Wrap;
        var name = new TextBox { PlaceholderText = schema ? Tr("Име на схемата") : Tr("Име на базата"), MaxLength = 64 };
        Avalonia.Automation.AutomationProperties.SetName(name, schema ? Tr("Име на схемата") : Tr("Име на базата"));
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }.Use(TextBlock.ForegroundProperty, Ui.Warning);
        var choice = PickBox.Create(Tr("Кодировка"), current, collations);
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close(null);
        var next = Ui.Button(Tr("Напред…"), primary: true);
        next.IsDefault = true;
        next.Click += (_, _) => Close(new DatabaseChoice(database ?? name.Text!.Trim(), choice.Text!.Trim()));
        void Check()
        {
            var typed = name.Text?.Trim() ?? "";
            var exists = database is null && taken?.Contains(typed, names ?? StringComparer.OrdinalIgnoreCase) == true;
            problem.Text = exists ? schema ? Tr($"Вече има схема {typed}.") : Tr($"Вече има база {typed}.") : "";
            problem.IsVisible = exists;
            next.IsEnabled = !exists && (database is not null || typed.Length > 0) && (collations.Count == 0 || collations.Contains(choice.Text?.Trim()));
        }
        name.TextChanged += (_, _) => Check();
        choice.TextChanged += (_, _) => Check();
        Check();
        var buttons = Ui.Row(cancel, next);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var content = new StackPanel { Margin = new Thickness(16), Spacing = 14 };
        if (database is null)
            content.Children.AddRange([name, problem]);
        content.Children.AddRange(collations.Count == 0 ? [text, buttons] : [text, choice, buttons]);
        Content = content;
        Opened += (_, _) => (database is null ? name : (Control)choice).Focus();
    }
}
