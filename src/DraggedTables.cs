using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HandyDb;

/// <summary>Таблици, цяла база или цяла схема, които се влачат към дървото. Names е null за цялата.</summary>
internal sealed record DraggedTables(SqlBrowser Browser, string Schema, string[]? Names)
{
    public static readonly DataFormat<DraggedTables> Format = DataFormat.CreateInProcessFormat<DraggedTables>("handy-db-tables");

    /// <summary>Започва влачене от контролата. Content получава натиснатия елемент и връща null, когато той не се влачи.</summary>
    public static void StartFrom(InputElement source, Func<object?, DraggedTables?> content)
    {
        PointerPressedEventArgs? pressed = null;
        var at = default(Point);
        source.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressed = e.GetCurrentPoint(source).Properties.IsLeftButtonPressed ? e : null;
            at = e.GetPosition(source);
        }, RoutingStrategies.Tunnel, true);
        source.AddHandler(InputElement.PointerReleasedEvent, (_, _) => pressed = null, RoutingStrategies.Tunnel, true);
        source.AddHandler(InputElement.PointerMovedEvent, async (_, e) =>
        {
            if (pressed is not { } start || !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed)
                return;
            var moved = e.GetPosition(source) - at;
            if (Math.Abs(moved.X) < 6 && Math.Abs(moved.Y) < 6)
                return;
            pressed = null;
            if (content(start.Source) is not { } dragged)
                return;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(Format, dragged));
            await DragDrop.DoDragDropAsync(start, data, DragDropEffects.Copy);
        }, RoutingStrategies.Tunnel, true);
    }
}
