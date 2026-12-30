using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace HandyDb;

/// <summary>Мястото и размерът на главния прозорец. Файлът е отделен, за да не презапише настройките, сменени в друго копие на програмата.</summary>
/// <param name="X">Мястото е в точки на екрана, а размерът е без мащаба на Windows.</param>
internal sealed record WindowPlace(int X, int Y, double Width, double Height, bool Maximized)
{
    // Толкова от заглавната лента трябва да се вижда, за да може прозорецът да се хване.
    private const int Grip = 100;

    private static string PathToPlace => AppFolder.File("window.json");

    /// <summary>Връща прозореца където е бил и помни къде е оставен.</summary>
    public static void Keep(Window window)
    {
        WindowPlace? place = null;
        try
        {
            if (File.Exists(PathToPlace))
                place = JsonSerializer.Deserialize<WindowPlace>(File.ReadAllText(PathToPlace));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Без запомнено място прозорецът се отваря както първия път.
        }
        // Събитието идва преди показването, но след като Zoom е приложил мащаба на шрифта, който вече е в запомнения размер.
        window.AddHandler(Window.WindowOpenedEvent, (_, _) =>
        {
            place = place is { } saved ? Restore(window, saved) : Current(window);
            window.PositionChanged += (_, _) => Follow();
            window.SizeChanged += (_, _) => Follow();
            window.PropertyChanged += (_, e) =>
            {
                if (e.Property == Window.WindowStateProperty)
                    Follow();
            };
        });
        window.Closed += (_, _) =>
        {
            if (place is null)
                return;
            try
            {
                AppFolder.Create();
                File.WriteAllText(PathToPlace, JsonSerializer.Serialize(place));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Мястото не е толкова важно, че да спре затварянето.
            }
        };

        // Размерът при увеличаване идва преди самото състояние, затова се гледа малко по-късно.
        void Follow() => Dispatcher.UIThread.Post(() =>
        {
            if (!window.IsVisible || place is null)
                return;
            // Увеличеният прозорец помни къде да се върне, а скритият остава какъвто е бил.
            if (window.WindowState == WindowState.Normal)
                place = Current(window);
            else if (window.WindowState is WindowState.Maximized)
                place = place with { Maximized = true };
        });
    }

    private static WindowPlace Current(Window window) =>
        new(window.Position.X, window.Position.Y, window.ClientSize.Width, window.ClientSize.Height, false);

    private static WindowPlace Restore(Window window, WindowPlace saved)
    {
        var areas = window.Screens.All.Select(screen => (screen.WorkingArea, screen.Scaling)).ToArray();
        if (Fit(saved, areas) is { } place)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = new PixelPoint(place.X, place.Y);
            window.Width = Math.Max(place.Width, window.MinWidth);
            window.Height = Math.Max(place.Height, window.MinHeight);
        }
        if (saved.Maximized)
            window.WindowState = WindowState.Maximized;
        return new(window.Position.X, window.Position.Y, window.Width, window.Height, saved.Maximized);
    }

    /// <summary>Мястото върху някой от сегашните екрани. Null, когато екранът вече го няма.</summary>
    public static (int X, int Y, double Width, double Height)? Fit(WindowPlace saved, IReadOnlyList<(PixelRect Area, double Scaling)> screens)
    {
        if (!double.IsFinite(saved.Width) || !double.IsFinite(saved.Height) || saved.Width <= 0 || saved.Height <= 0)
            return null;
        (int X, int Y, double Width, double Height)? best = null;
        double longest = 0;
        foreach (var (area, scaling) in screens)
        {
            if (!double.IsFinite(scaling) || scaling <= 0)
                continue;
            var width = Math.Min(saved.Width, area.Width / scaling);
            var visible = Math.Min(saved.X + width * scaling, area.Right) - Math.Max(saved.X, area.X);
            // Невидимата рамка в Windows е няколко точки извън екрана.
            if (visible < Grip || saved.Y < area.Y - 10 || saved.Y > area.Bottom - 40)
                continue;
            // При два екрана сравняваме видимата част от заглавието в логически единици.
            if (visible / scaling > longest)
            {
                longest = visible / scaling;
                best = (saved.X, saved.Y, width, Math.Min(saved.Height, area.Height / scaling));
            }
        }
        return best;
    }
}
