using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace HandyDb;

/// <summary>
/// Размерът на шрифта. Заедно с текста се увеличават редовете, колоните и бутоните, затова нищо не се отрязва.
/// Важи за всички прозорци, без те да се грижат за него.
/// </summary>
internal static class Zoom
{
    public const int Normal = 100;
    public static readonly int[] Choices = [Normal, 110, 125, 150];
    private const string Transform = "HandyZoom";

    // Мястото за заглавната лента. Преди показването на прозореца системата още не казва колко е тя.
    private const double TitleBar = 40;

    /// <summary>Стойност, която не е от списъка, може да дойде само от ръчно променен файл с настройки.</summary>
    private static int Percent => Choices.Contains(AppSettings.Current.FontPercent) ? AppSettings.Current.FontPercent : Normal;

    public static int Index => Array.IndexOf(Choices, Percent);

    public static void Install()
    {
        // Менютата, списъците и подсказките са отделни прозорчета и взимат мащаба на контролата, от която са отворени.
        Popup.PlacementTargetProperty.Changed.AddClassHandler<Popup>((popup, _) => popup.InheritsTransform = true);
        // Събитието идва преди първото подреждане на прозореца.
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => Prepare(window));
    }

    public static void Apply(Application app) => app.Resources[Transform] = new ScaleTransform(Percent / 100d, Percent / 100d);

    /// <summary>Редакторът задава мястото на подсказките без мащаба и те биха се появили встрани от думата.</summary>
    public static void ScaleOffset(Popup popup)
    {
        var scaling = false;
        void Scale(AvaloniaProperty property)
        {
            scaling = true;
            popup.SetValue(property, (double)popup.GetValue(property)! * Percent / 100);
            scaling = false;
        }
        // Редакторът вече е задал мястото, а при превъртане го сменя.
        Scale(Popup.HorizontalOffsetProperty);
        Scale(Popup.VerticalOffsetProperty);
        popup.PropertyChanged += (_, e) =>
        {
            if (!scaling && (e.Property == Popup.HorizontalOffsetProperty || e.Property == Popup.VerticalOffsetProperty))
                Scale(e.Property);
        };
    }

    private static void Prepare(Window window)
    {
        if (window.Content is not Control content || content is LayoutTransformControl)
            return;
        window.Content = null;
        // Диалог с височина според съдържанието се превърта, ако не се побира на екрана.
        if (window.SizeToContent == SizeToContent.Height)
            content = new ScrollViewer { Content = content };
        window.Content = new LayoutTransformControl { Child = content }.Use(LayoutTransformControl.LayoutTransformProperty, Transform);

        var main = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var screen = (main is null || main == window ? null : window.Screens.ScreenFromWindow(main)) ?? window.Screens.Primary;
        var width = screen is null ? double.PositiveInfinity : screen.WorkingArea.Width / screen.Scaling;
        var height = screen is null ? double.PositiveInfinity : screen.WorkingArea.Height / screen.Scaling - TitleBar;
        var scale = Percent / 100d;
        window.MinWidth = Math.Min(window.MinWidth * scale, width);
        window.MinHeight = Math.Min(window.MinHeight * scale, height);
        window.Width = Math.Min(window.Width * scale, width);
        if (window.SizeToContent == SizeToContent.Height)
            window.MaxHeight = height;
        else
            window.Height = Math.Min(window.Height * scale, height);
    }
}
