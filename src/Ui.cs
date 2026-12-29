using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace HandyDb;

internal sealed record AppSettings(bool LightTheme = false, bool CompactRows = false,
    DecimalSign DecimalSign = DecimalSign.System, bool PreviewSql = false, string? Language = null, int FontPercent = Zoom.Normal, bool KeepHistory = true, bool CheckUpdates = true, bool MonoData = false, bool CollectChanges = false,
    bool RowForm = false, bool ClickStructure = true, bool InfoPanel = false, double SideWidth = 320, bool QueryPanel = false, double QueryPanelHeight = 220, bool HideServiceQueries = false)
{
    private static readonly string PathToSettings = AppFolder.File("settings.json");

    public static AppSettings Current { get; private set; } = new();

    /// <summary>Подава предишния десетичен знак, за да се довърши започната редакция.</summary>
    public static event Action<string>? DecimalSignChanged;

    public static void Load()
    {
        var saved = File.Exists(PathToSettings);
        try
        {
            if (saved)
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(PathToSettings)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Current = new();
        }
        // Наличните потребители са от версия, която беше само на български.
        if (Current.Language is null)
            Current = Current with { Language = saved || File.Exists(AppFolder.File("connections.json")) ? Lang.Bulgarian : Lang.OfSystem };
        Lang.Load(Current.Language);
    }

    /// <summary>Прилага настройките веднага. Връща текст на грешка, ако не могат да се запишат.</summary>
    public static string? Change(AppSettings settings)
    {
        var separator = NumberText.Separator;
        Current = settings;
        Ui.Apply(settings);
        if (NumberText.Separator != separator)
            DecimalSignChanged?.Invoke(separator);
        try
        {
            AppFolder.Create();
            File.WriteAllText(PathToSettings, JsonSerializer.Serialize(settings));
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Tr("Настройките не бяха записани: ") + error.Message;
        }
    }
}

/// <summary>Общи размери, цветове и контроли за целия интерфейс.</summary>
internal static class Ui
{
    public const double TextSize = 13;
    public const double SmallSize = 12;
    public const string RowHeight = "HandyRowHeight", DataFont = "HandyDataFont";
    public const string Window = "HandyWindow", Side = "HandySide", Main = "HandyMain", Line = "HandyLine",
        Muted = "HandyMuted", Accent = "HandyAccent", Selection = "HandySelection", ButtonFill = "HandyButton",
        Primary = "HandyPrimary", Ok = "HandyOk", Warning = "HandyWarning";
    public static readonly FontFamily Mono = FontFamily.Parse("Consolas, Cascadia Mono, DejaVu Sans Mono, monospace");

    public static class Icons
    {
        public const string Database = "M 3,4.5 C 3,3.1 5.2,2 8,2 S 13,3.1 13,4.5 V 11.5 C 13,12.9 10.8,14 8,14 S 3,12.9 3,11.5 Z M 3,4.5 C 3,5.9 5.2,7 8,7 S 13,5.9 13,4.5";
        public const string Schema = "M 2.5,12.5 V 4 H 6.5 L 8,5.5 H 13.5 V 12.5 Z";
        public const string Table = "M 2.5,3 H 13.5 V 13 H 2.5 Z M 2.5,6.3 H 13.5 M 6.5,6.3 V 13";
        public const string Plug = "M 5.5,2 V 5 M 10.5,2 V 5 M 3.5,5 H 12.5 V 7.5 A 4.5,4.5 0 0 1 3.5,7.5 Z M 8,12 V 14.5";
        public const string Unplug = "M 5.5,2 V 5 M 10.5,2 V 5 M 3.5,5 H 12.5 V 7.5 A 4.5,4.5 0 0 1 3.5,7.5 Z M 8,12 V 14.5 M 2,2.5 L 14,13.5";
        public const string Plus = "M 8,3 V 13 M 3,8 H 13";
        public const string Close = "M 4.5,4.5 L 11.5,11.5 M 11.5,4.5 L 4.5,11.5";
        public const string Previous = "M 10,4 L 6,8 L 10,12";
        public const string Next = "M 6,4 L 10,8 L 6,12";
        public const string Down = "M 4,6 L 8,10 L 12,6";
        public const string View = "M 1.5,8 C 4,3.5 12,3.5 14.5,8 C 12,12.5 4,12.5 1.5,8 Z M 8,6 A 2,2 0 1 1 8,10 A 2,2 0 1 1 8,6";
        public const string Trigger = "M 9,2 L 4,9 H 8 L 7,14 L 12,7 H 8 Z";
        public const string Code = "M 5.5,4.5 L 2,8 L 5.5,11.5 M 10.5,4.5 L 14,8 L 10.5,11.5";
        public const string Save = "M 3,3 H 11 L 13,5 V 13 H 3 Z M 5.5,3 V 6.5 H 10.5 V 3 M 5.5,13 V 9.5 H 10.5 V 13";
        public const string Copy = "M 5.5,5.5 H 13.5 V 13.5 H 5.5 Z M 10.5,5.5 V 2.5 H 2.5 V 10.5 H 5.5";
        public const string Refresh = "M 13,8 A 5,5 0 1 1 11.5,4.5 M 13,2.5 V 5.5 H 10";
        public const string Filter = "M 2.5,3.5 H 13.5 L 9.5,8.5 V 13 L 6.5,11.5 V 8.5 Z";
        public const string Run = "M 5,3 L 13,8 L 5,13 Z";
        public const string Stop = "M 4,4 H 12 V 12 H 4 Z";
        public const string Delete = "M 3,4.5 H 13 M 6,4.5 V 2.5 H 10 V 4.5 M 4.5,4.5 L 5,13.5 H 11 L 11.5,4.5 M 7,7 V 11 M 9,7 V 11";
        public const string Format = "M 2.5,3.5 H 13.5 M 5.5,6.5 H 13.5 M 5.5,9.5 H 11 M 2.5,12.5 H 9";
        public const string Search = "M 7,2.5 A 4.5,4.5 0 1 1 7,11.5 A 4.5,4.5 0 1 1 7,2.5 M 10.5,10.5 L 14,14";
        public const string Export = "M 8,2.5 V 10 M 5,7 L 8,10 L 11,7 M 2.5,10.5 V 13.5 H 13.5 V 10.5";
        public const string History = "M 3,8 A 5,5 0 1 0 4.5,4.4 M 4.5,2 V 4.6 H 7 M 8,5.5 V 8.3 L 10,9.5";
        public const string Info = "M 8,2 A 6,6 0 1 1 8,14 A 6,6 0 1 1 8,2 M 8,7.3 V 11 M 8,4.8 V 5.3";
        public const string Lock = "M 4,7.5 H 12 V 13 H 4 Z M 5.5,7.5 V 5.5 A 2.5,2.5 0 0 1 10.5,5.5 V 7.5";
        public const string User = "M 8,2.5 A 2.75,2.75 0 1 1 8,8 A 2.75,2.75 0 1 1 8,2.5 M 2.75,14 C 2.75,11.3 5,10 8,10 S 13.25,11.3 13.25,14";
        public const string Server = "M 2.5,3 H 13.5 V 7 H 2.5 Z M 2.5,9 H 13.5 V 13 H 2.5 Z M 5,5 H 5.5 M 5,11 H 5.5";
        public const string Check = "M 3.5,8.5 L 6.5,11.5 L 12.5,4.5";
        public const string Minus = "M 3.5,8 H 12.5";
        public const string File = "M 4,2 H 9.5 L 12.5,5 V 14 H 4 Z M 9.5,2 V 5 H 12.5";
        public const string Edit = "M 3,13 L 3.5,10 L 10.5,3 L 13,5.5 L 6,12.5 Z";
        public const string Settings = "M 2.5,5 H 8 M 12,5 H 13.5 M 8,5 A 2,2 0 1 0 12,5 A 2,2 0 1 0 8,5 M 2.5,11 H 4 M 8,11 H 13.5 M 4,11 A 2,2 0 1 0 8,11 A 2,2 0 1 0 4,11";
    }

    public static void Install(Application app)
    {
        var fluent = new FluentTheme();
        fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources
        {
            Accent = Color.Parse("#2472C4"), RegionColor = Color.Parse("#202328")
        };
        fluent.Palettes[ThemeVariant.Light] = new ColorPaletteResources
        {
            Accent = Color.Parse("#1862AB"), RegionColor = Colors.White
        };
        app.Styles.Add(fluent);
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://HandyDb/"))
        {
            Source = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml")
        });

        app.Resources.ThemeDictionaries[ThemeVariant.Dark] = Palette("#16181C", "#1B1E23", "#202328", "#32363D",
            "#A3AAB4", "#6CB0F5", "#28476A", "#2B2F36", "#2472C4", "#6FCFA8", "#F0B45C");
        app.Resources.ThemeDictionaries[ThemeVariant.Light] = Palette("#E9EBEE", "#F3F4F6", "#FFFFFF", "#D9DCE1",
            "#5B636E", "#1862AB", "#CFE3F8", "#ECEEF1", "#1862AB", "#16704C", "#8A5300");
        app.Resources["ControlContentThemeFontSize"] = TextSize;
        app.Resources["ToolTipContentThemeFontSize"] = SmallSize;

        var icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://HandyDb/HandyDb.ico")));
        app.Styles.Add(Rule(s => s.Is<Window>(), new Setter(TemplatedControl.FontSizeProperty, TextSize),
            new Setter(Avalonia.Controls.Window.IconProperty, icon)));
        app.Styles.Add(Rule(s => s.OfType<Button>(), new Setter(TemplatedControl.FontSizeProperty, TextSize),
            new Setter(Layoutable.MinHeightProperty, 28d), new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 0)),
            new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center),
            new Setter(Layoutable.VerticalAlignmentProperty, VerticalAlignment.Center)));
        app.Styles.Add(Rule(s => s.OfType<Button>().Class("flat"),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(7, 0))));
        app.Styles.Add(Rule(s => s.OfType<Button>().Class("flat").Class(":disabled").Template().OfType<ContentPresenter>(),
            new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent)));
        app.Styles.Add(Rule(s => s.OfType<Button>().Class("header"),
            new Setter(Layoutable.MinHeightProperty, 0d),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(0)),
            new Setter(Layoutable.VerticalAlignmentProperty, VerticalAlignment.Stretch)));
        app.Styles.Add(Rule(s => s.OfType<Button>().Class("link"),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(3, 0)),
            new Setter(Layoutable.MinHeightProperty, 22d),
            new Setter(TemplatedControl.FontSizeProperty, SmallSize)));
        app.Styles.Add(Rule(s => s.OfType<TextBox>(), new Setter(TemplatedControl.FontSizeProperty, TextSize),
            new Setter(Layoutable.MinHeightProperty, 28d), new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 4))));
        app.Styles.Add(Rule(s => s.OfType<ComboBox>(), new Setter(TemplatedControl.FontSizeProperty, TextSize),
            new Setter(Layoutable.MinHeightProperty, 28d), new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 0, 0, 0)),
            new Setter(Layoutable.VerticalAlignmentProperty, VerticalAlignment.Center)));
        app.Styles.Add(Rule(s => s.OfType<CheckBox>(), new Setter(TemplatedControl.FontSizeProperty, TextSize),
            new Setter(Layoutable.MinHeightProperty, 28d)));
        app.Styles.Add(Rule(s => s.OfType<MenuItem>(), new Setter(TemplatedControl.FontSizeProperty, TextSize)));
        app.Styles.Add(Rule(s => s.OfType<ListBoxItem>(), new Setter(TemplatedControl.FontSizeProperty, TextSize)));

        AddTabStyles(app);
        Zoom.Install();
        Apply(AppSettings.Current);
    }

    public static void Apply(AppSettings settings)
    {
        var app = Application.Current!;
        app.RequestedThemeVariant = settings.LightTheme ? ThemeVariant.Light : ThemeVariant.Dark;
        app.Resources[RowHeight] = settings.CompactRows ? 20d : 24d;
        app.Resources[DataFont] = settings.MonoData ? Mono : FontFamily.Default;
        Zoom.Apply(app);
    }

    private static ResourceDictionary Palette(params string[] colors)
    {
        string[] keys = [Window, Side, Main, Line, Muted, Accent, Selection, ButtonFill, Primary, Ok, Warning];
        var result = new ResourceDictionary();
        for (var index = 0; index < keys.Length; index++)
            result[keys[index]] = new SolidColorBrush(Color.Parse(colors[index]));
        // Бутоните на Fluent взимат цветовете си от тези ключове.
        result["ButtonBackground"] = result[ButtonFill];
        result["ButtonBackgroundDisabled"] = result[ButtonFill];
        result["ToggleButtonBackground"] = result[ButtonFill];
        result["ToggleButtonBackgroundDisabled"] = result[ButtonFill];
        return result;
    }

    private static Style Rule(Func<Selector?, Selector> selector, params Setter[] setters)
    {
        var style = new Style(selector);
        foreach (var setter in setters)
            style.Setters.Add(setter);
        return style;
    }

    /// <summary>Свързва свойство с цвят или размер, който се сменя заедно с темата и настройките.</summary>
    public static T Use<T>(this T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }

    public static Control Icon(string data, double size = 14)
    {
        var shape = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data), StrokeThickness = 1.4,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, Width = 16, Height = 16
        };
        shape.Bind(Shape.StrokeProperty, shape.GetObservable(TextElement.ForegroundProperty));
        return new Viewbox { Width = size, Height = size, Child = shape, VerticalAlignment = VerticalAlignment.Center };
    }

    private static StackPanel IconText(string icon, TextBlock text, double size = 14) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 6,
        Children = { Icon(icon, size), text }
    };

    public static TextBlock Text(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

    public static TextBlock MutedText(string text) =>
        new TextBlock { Text = text, FontSize = SmallSize, VerticalAlignment = VerticalAlignment.Center }
            .Use(TextBlock.ForegroundProperty, Muted);

    public static Button Button(string label, string? icon = null, bool primary = false, string? tip = null)
    {
        var button = new Button { Content = icon is null ? Text(label) : IconText(icon, Text(label)) };
        AutomationProperties.SetName(button, label);
        if (primary)
            button.Classes.Add("accent");
        if (tip is not null)
            ToolTip.SetTip(button, tip);
        return button;
    }

    public static Button IconButton(string icon, string label, double size = 14)
    {
        var button = new Button { Content = Icon(icon, size), Classes = { "flat" } };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        return button;
    }

    public static Border Chip(string label, string icon, string color)
    {
        var text = Text(label);
        text.FontSize = SmallSize;
        var chip = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11), Height = 22,
            Padding = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = IconText(icon, text, 11)
        };
        chip.Use(Border.BorderBrushProperty, color);
        chip.Use(TextElement.ForegroundProperty, color);
        return chip;
    }

    /// <summary>Лента с бутони вляво и контекст (връзка, база, право на запис) вдясно.</summary>
    public static Border Toolbar(Control left, Control? right)
    {
        var panel = new DockPanel { Margin = new Thickness(10, 5) };
        if (right is not null)
        {
            right.Margin = new Thickness(8, 0, 0, 0);
            right.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(right, Dock.Right);
            panel.Children.Add(right);
        }
        panel.Children.Add(left);
        return new Border { Name = "Toolbar", Child = panel, MinHeight = 40, BorderThickness = new Thickness(0, 0, 0, 1) }
            .Use(Border.BorderBrushProperty, Line);
    }

    public static Border StatusBar(Control left, Control? right)
    {
        var panel = new DockPanel { Margin = new Thickness(10, 0) };
        if (right is not null)
        {
            DockPanel.SetDock(right, Dock.Right);
            panel.Children.Add(right);
        }
        panel.Children.Add(left);
        return new Border { Child = panel, MinHeight = 28, BorderThickness = new Thickness(0, 1, 0, 0) }
            .Use(Border.BorderBrushProperty, Line).Use(Border.BackgroundProperty, Window);
    }

    /// <summary>Бутони за лента. При тесен прозорец минават на втори ред, вместо да се отрежат.</summary>
    public static WrapPanel Tools(params Control[] items)
    {
        var tools = new WrapPanel { ItemSpacing = 6, LineSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        tools.Children.AddRange(items);
        return tools;
    }

    public static StackPanel Context(string path, Control chip)
    {
        var text = MutedText(path);
        text.MaxWidth = 190;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(text, path);
        if (ToolTip.GetTip(chip) is null)
            ToolTip.SetTip(chip, path);
        return Context(text, chip);
    }

    /// <summary>Казва дали връзката приема запис. Щракването го сменя.</summary>
    public static Control WriteChip(SqlBrowser browser)
    {
        var chip = browser.AllowWrites ? Chip(Tr("Записът е разрешен"), Icons.Edit, Warning) : Chip(Tr("Само за четене"), Icons.Lock, Muted);
        // В Access се записват само редове, а това се сменя от таба с данните.
        if (browser is not AccessBrowser)
            return SwitchChip(chip, browser);
        ToolTip.SetTip(chip, browser.NoWrites);
        return chip;
    }

    /// <summary>Прави от надписа бутон, който разрешава или забранява записа във връзката.</summary>
    public static Button SwitchChip(Border chip, SqlBrowser browser, string? about = null) => ChipButton(chip,
        (about is null ? "" : about + "\n\n") + (browser.Writable ? Tr("Щракни, за да забраниш записа във връзката.") : Tr("Щракни, за да разрешиш записа във връзката.")),
        async button => await (TopLevel.GetTopLevel(button) is MainWindow window ? window.SwitchWritesAsync(browser.Connection) : Task.CompletedTask));

    public static Button ChipButton(Border chip, string tip, Func<Button, Task> click)
    {
        var button = new Button
        {
            Content = chip, Classes = { "flat" }, Padding = new Thickness(0), MinHeight = 0, CornerRadius = chip.CornerRadius,
            VerticalAlignment = VerticalAlignment.Center, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };
        AutomationProperties.SetName(button, tip);
        ToolTip.SetTip(button, tip);
        button.Click += async (_, _) => await click(button);
        return button;
    }

    /// <summary>В тесен прозорец мястото е за бутоните и текстът се скрива.</summary>
    public static StackPanel Context(TextBlock text, Control chip)
    {
        var row = Row(text, chip);
        Border? bar = null;
        void Fit(object? sender, SizeChangedEventArgs e) => text.IsVisible = bar!.Bounds.Width >= 780;
        row.AttachedToVisualTree += (_, _) =>
        {
            bar = row.GetVisualAncestors().OfType<Border>().FirstOrDefault(border => border.Name == "Toolbar");
            if (bar is null)
                return;
            bar.SizeChanged += Fit;
            if (bar.Bounds.Width > 0)
                text.IsVisible = bar.Bounds.Width >= 780;
        };
        row.DetachedFromVisualTree += (_, _) =>
        {
            if (bar is not null)
                bar.SizeChanged -= Fit;
        };
        return row;
    }

    /// <summary>Пита за незаписани промени: true записва, false ги отхвърля, null спира затварянето.</summary>
    public static Task<bool?> AskSaveAsync(Avalonia.Controls.Window owner, string question)
    {
        var dialog = new Avalonia.Controls.Window
        {
            Title = Tr("Незаписани промени"), Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = Button(Tr("Отказ"));
        cancel.IsCancel = true;
        var discard = Button(Tr("Не записвай"));
        var save = Button(Tr("Запиши"), primary: true);
        save.IsDefault = true;
        cancel.Click += (_, _) => dialog.Close(null);
        discard.Click += (_, _) => dialog.Close(false);
        save.Click += (_, _) => dialog.Close(true);
        var text = Text(question);
        text.TextWrapping = TextWrapping.Wrap;
        var buttons = Row(cancel, discard, save);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 14, Children = { text, buttons } };
        dialog.Opened += (_, _) => save.Focus();
        return dialog.ShowDialog<bool?>(owner);
    }

    /// <summary>Показва въпроса и заявките, ако има, и връща true само при потвърждение.</summary>
    /// <summary>Изключва действието и казва защо, ако записът за връзката не е разрешен.</summary>
    public static void RequireWrites(Control control, SqlBrowser browser)
    {
        control.IsEnabled = browser.AllowWrites;
        ToolTip.SetTip(control, browser.AllowWrites ? null : browser.NoWrites);
        ToolTip.SetShowOnDisabled(control, true);
    }

    public static Task<bool> ConfirmAsync(Avalonia.Controls.Window owner, string title, string question, string action, string? sql = null)
    {
        var dialog = new Avalonia.Controls.Window
        {
            Title = title, Width = sql is null ? 440 : 700, Height = sql is null ? double.NaN : 420,
            SizeToContent = sql is null ? SizeToContent.Height : SizeToContent.Manual,
            MinWidth = 420, MinHeight = sql is null ? 160 : 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = Button(Tr("Отказ"));
        cancel.IsCancel = true;
        var confirm = Button(action, primary: true);
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        var buttons = Row(cancel, confirm);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 10, 0, 0);
        var text = Text(question);
        text.TextWrapping = TextWrapping.Wrap;
        text.Margin = new Thickness(0, 0, 0, 10);
        var layout = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(text, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(text);
        layout.Children.Add(buttons);
        layout.Children.Add(sql is null ? new Panel() : new TextBox
        {
            Text = sql, IsReadOnly = true, AcceptsReturn = true, FontFamily = Mono, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top
        });
        dialog.Content = layout;
        dialog.Opened += (_, _) => cancel.Focus();
        return dialog.ShowDialog<bool>(owner);
    }

    public static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.AddRange(items);
        return row;
    }

    /// <summary>Табове на един ред с хоризонтално превъртане и място за бутони вдясно.</summary>
    public static TabControl Tabs(Control? extras, bool results = false)
    {
        var tabs = new TabControl
        {
            Padding = new Thickness(0),
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal })
        };
        tabs.Template = new FuncControlTemplate<TabControl>((owner, scope) =>
        {
            var items = new ItemsPresenter { Name = "PART_ItemsPresenter" };
            items.Bind(ItemsPresenter.ItemsPanelProperty, owner.GetObservable(ItemsControl.ItemsPanelProperty));
            scope.Register(items.Name, items);
            var scroll = new ScrollViewer
            {
                Content = items, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            scroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
            {
                scroll.Offset = new Vector(scroll.Offset.X - (e.Delta.Y + e.Delta.X) * 60, 0);
                e.Handled = true;
            }, RoutingStrategies.Tunnel);

            var strip = new DockPanel();
            if (extras is not null)
            {
                (extras.Parent as Panel)?.Children.Remove(extras);
                DockPanel.SetDock(extras, Dock.Right);
                strip.Children.Add(extras);
            }
            // Без тях с мишка не личи, че има още табове встрани.
            RepeatButton Arrow(string icon, string tip, int step)
            {
                var button = new RepeatButton
                {
                    Content = Icon(icon, 12), Focusable = false, IsVisible = false, Interval = 60, Padding = new Thickness(6, 0), MinWidth = 24, MinHeight = 24,
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center
                };
                ToolTip.SetTip(button, tip);
                Avalonia.Automation.AutomationProperties.SetName(button, tip);
                button.Click += (_, _) => scroll.Offset = new Vector(Math.Clamp(scroll.Offset.X + step * 60, 0, Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width)), 0);
                return button;
            }
            var left = Arrow(Icons.Previous, Tr("Табовете вляво"), -1);
            var right = Arrow(Icons.Next, Tr("Табовете вдясно"), 1);
            var arrows = new StackPanel { Orientation = Orientation.Horizontal, Children = { left, right } };
            DockPanel.SetDock(arrows, Dock.Right);
            strip.Children.Add(arrows);
            void ShowArrows()
            {
                // Сравнява се с мястото без стрелките, за да не се показват и скриват една след друга.
                left.IsVisible = right.IsVisible = scroll.Extent.Width > scroll.Viewport.Width + arrows.Bounds.Width + 0.5;
                left.IsEnabled = scroll.Offset.X > 0.5;
                right.IsEnabled = scroll.Offset.X + scroll.Viewport.Width < scroll.Extent.Width - 0.5;
            }
            scroll.ScrollChanged += (_, _) => ShowArrows();
            strip.Children.Add(scroll);
            var header = new Border { Child = strip, Height = 34 }.Use(Border.BackgroundProperty, results ? Main : Window);
            var content = new ContentPresenter { Name = "PART_SelectedContentHost" };
            content.Bind(ContentPresenter.ContentProperty, owner.GetObservable(TabControl.SelectedContentProperty));
            content.Bind(ContentPresenter.ContentTemplateProperty, owner.GetObservable(TabControl.SelectedContentTemplateProperty));
            scope.Register(content.Name, content);
            DockPanel.SetDock(header, Dock.Top);
            return new DockPanel { Children = { header, content } };
        });
        // При фокус в съдържанието или в бутоните вдясно TabControl ги запомня като активен таб и клавишът Tab засяда в тях.
        tabs.PropertyChanged += (_, e) =>
        {
            if (e.Property == KeyboardNavigation.TabOnceActiveElementProperty && e.NewValue is not TabItem && tabs.SelectedItem is TabItem item)
                KeyboardNavigation.SetTabOnceActiveElement(tabs, item);
        };
        tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, tabs) && tabs.SelectedItem is TabItem item)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => item.BringIntoView());
        };
        return tabs;
    }

    public static TabItem Tab(object header, Control? content, bool result = false)
    {
        var tab = new TabItem { Header = header, Content = content };
        tab.Classes.Add(result ? "result" : "document");
        return tab;
    }

    private static void AddTabStyles(Application app)
    {
        var template = new FuncControlTemplate<TabItem>((owner, scope) =>
        {
            var content = new ContentPresenter { Name = "PART_ContentPresenter", VerticalContentAlignment = VerticalAlignment.Center };
            content.Bind(ContentPresenter.ContentProperty, owner.GetObservable(HeaderedContentControl.HeaderProperty));
            content.Bind(ContentPresenter.PaddingProperty, owner.GetObservable(TemplatedControl.PaddingProperty));
            scope.Register(content.Name, content);
            var root = new Border { Name = "Root", Child = content };
            scope.Register(root.Name, root);
            return root;
        });
        app.Styles.Add(Rule(s => s.OfType<TabItem>(),
            new Setter(TemplatedControl.TemplateProperty, template),
            new Setter(TemplatedControl.FontSizeProperty, TextSize), new Setter(TemplatedControl.FontWeightProperty, FontWeight.Normal),
            new Setter(Layoutable.MinHeightProperty, 34d), new Setter(Layoutable.MarginProperty, new Thickness(0))));
        app.Styles.Add(Rule(s => s.OfType<TabItem>().Class("document"),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 0, 4, 0))));
        app.Styles.Add(Rule(s => s.OfType<TabItem>().Class("result"),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 0))));

        Style Root(Func<Selector?, Selector> owner, params (AvaloniaProperty Property, object Value)[] values)
        {
            var style = new Style(s => owner(s).Template().OfType<Border>().Name("Root"));
            foreach (var (property, value) in values)
                style.Setters.Add(new Setter(property, value is string key ? new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(key) : value));
            return style;
        }
        app.Styles.Add(Root(s => s.OfType<TabItem>(), (Border.BackgroundProperty, Brushes.Transparent),
            (Border.BorderBrushProperty, Brushes.Transparent), (TextElement.ForegroundProperty, Muted)));
        app.Styles.Add(Root(s => s.OfType<TabItem>().Class("document"), (Border.BorderThicknessProperty, new Thickness(0, 2, 0, 0))));
        app.Styles.Add(Root(s => s.OfType<TabItem>().Class("result"), (Border.BorderThicknessProperty, new Thickness(0, 0, 0, 2))));
        app.Styles.Add(Root(s => s.OfType<TabItem>().Class(":pointerover"), (TextElement.ForegroundProperty, "TextControlForeground")));
        app.Styles.Add(Root(s => s.OfType<TabItem>().Class(":selected"), (Border.BackgroundProperty, Main),
            (Border.BorderBrushProperty, Accent), (TextElement.ForegroundProperty, "TextControlForeground")));
        app.Styles.Add(Root(s => s.OfType<TabItem>().Class(":focus-visible"), (Border.BackgroundProperty, Selection)));
    }
}
