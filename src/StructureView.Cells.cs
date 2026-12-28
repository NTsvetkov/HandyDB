using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace HandyDb;

// Работа с клавиатурата като в електронна таблица: стрелките избират клетка, а F2, Enter, щракване или писане я отварят за редакция.
internal sealed partial class StructureView
{
    private const string Browsing = "browsing";
    private readonly record struct CellPlace(Control[][] Cells, int Row, int Column)
    {
        public Control Cell => Cells[Row][Column];
    }

    // Полето, което се редактира. Остава същото и докато фокусът е в списъка му.
    private TextBox? editing;
    // Колоната, в която се влиза пак, след като фокусът е бил другаде.
    private int lastColumn;

    private Control[][] Cells => editorArea.SelectedIndex switch
    {
        0 => [.. rows.Select(row => row.Inputs)],
        1 => [.. indexes.Select(row => row.Inputs)],
        2 => [.. foreignKeys.Select(row => row.Inputs)],
        _ => []
    };

    private Visual? FocusedVisual => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;

    private void InstallCells()
    {
        // Избраната клетка е оцветена, а при редакция полето изглежда както навсякъде.
        foreach (var panel in new[] { rowPanel, indexPanel, foreignPanel })
            panel.Styles.Add(new Style(s => s.OfType<TextBox>().Class(Browsing).Class(":focus").Template().OfType<Border>().Name("PART_BorderElement"))
            {
                Setters = { new Setter(Border.BackgroundProperty, Brushes.Transparent) }
            });
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (Find(e.Source as Visual) is { } place && BoxOf(place.Cell) is { } box && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                StartEdit(box);
        }, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Text) && !e.Text.Any(char.IsControl) && Selected(e.Source) is { } box)
                Overwrite(box);
        }, RoutingStrategies.Tunnel);
    }

    private static TextBox? BoxOf(Control cell) =>
        cell as TextBox ?? (cell as AutoCompleteBox)?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();

    private CellPlace? Find(Visual? source)
    {
        if (source is null)
            return null;
        var cells = Cells;
        for (var row = 0; row < cells.Length; row++)
            if (Array.FindIndex(cells[row], cell => cell == source || cell.IsVisualAncestorOf(source)) is var column and >= 0)
                return new CellPlace(cells, row, column);
        return null;
    }

    /// <summary>Полето на избраната клетка, ако още не се редактира.</summary>
    private TextBox? Selected(object? source) =>
        source is TextBox box && box != editing && Find(box) is not null ? box : null;

    private void OnCellFocused(Visual visual)
    {
        editing = null;
        if (Find(visual) is not { } place)
            return;
        lastColumn = place.Column;
        if (visual is TextBox box)
            Browse(box);
    }

    private static void Browse(TextBox box)
    {
        box.IsReadOnly = true;
        box.CaretBrush = Brushes.Transparent;
        box.Classes.Set(Browsing, true);
        box.ClearSelection();
    }

    private void StartEdit(TextBox box)
    {
        if (editing == box)
            return;
        editing = box;
        typingIn = null;
        entered = (box, box.Text ?? "");
        box.IsReadOnly = false;
        box.ClearValue(TextBox.CaretBrushProperty);
        box.Classes.Set(Browsing, false);
        box.CaretIndex = box.Text?.Length ?? 0;
    }

    private void Overwrite(TextBox box)
    {
        StartEdit(box);
        box.SelectAll();
    }

    private void StopEdit()
    {
        if (editing is { } box)
            Browse(box);
        editing = null;
        typingIn = null;
    }

    /// <summary>Връща true, ако клавишът е за клетките и не бива да стига до полето.</summary>
    private bool OnCellKey(Key key, KeyModifiers modifiers)
    {
        var focused = FocusedVisual;
        if (Find(focused) is not { } place)
            return modifiers == KeyModifiers.None && EnterCells(focused, key);
        var box = focused as TextBox;
        if (key == Key.Escape && modifiers == KeyModifiers.None && box is not null)
        {
            // Избраната клетка няма какво да отказва.
            if (box == editing)
            {
                CancelField(stay: true);
                StopEdit();
            }
            return true;
        }
        // В отворен списък клавишите избират от него.
        if (place.Cell is AutoCompleteBox { IsDropDownOpen: true } or ComboBox { IsDropDownOpen: true })
            return false;
        if (modifiers == KeyModifiers.Control && box is not null && box != editing)
        {
            if (key == Key.C)
            {
                box.SelectAll();
                box.Copy();
                box.ClearSelection();
                return true;
            }
            if (key == Key.V)
                Overwrite(box);
            return false;
        }
        if (modifiers != KeyModifiers.None)
            return false;

        switch (key)
        {
            case Key.Up or Key.Down:
                StopEdit();
                MoveRow(place, key == Key.Up ? -1 : 1);
                return true;
            case Key.Enter when box is not null && box == editing:
                StopEdit();
                MoveRow(place, 1);
                return true;
            case Key.Left or Key.Right when box is null || box != editing:
                MoveColumn(place, key == Key.Left ? -1 : 1);
                return true;
            case Key.Enter or Key.F2 when place.Cell is CheckBox check:
                check.IsChecked = check.IsChecked != true;
                return true;
            case Key.Enter or Key.F2 when place.Cell is ComboBox list:
                list.IsDropDownOpen = true;
                return true;
            case Key.Enter or Key.F2 when box is not null:
                StartEdit(box);
                return true;
            case Key.F4 when box is not null && place.Cell is AutoCompleteBox:
                // След избора дължината в скобите се пише направо.
                StartEdit(box);
                return false;
            default:
                return false;
        }
    }

    /// <summary>От самия таб или от името на нова таблица към избрания ред.</summary>
    private bool EnterCells(Visual? focused, Key key)
    {
        if (focused != this && !(focused == tableName && key is Key.Enter or Key.Down) || key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter))
            return false;
        var cells = Cells;
        var row = editorArea.SelectedIndex switch
        {
            0 when selected is not null => rows.IndexOf(selected),
            1 when selectedIndex is not null => indexes.IndexOf(selectedIndex),
            2 when selectedForeign is not null => foreignKeys.IndexOf(selectedForeign),
            _ => -1
        };
        if (row < 0 || focused == tableName && editorArea.SelectedIndex != 0)
            return false;
        return lastColumn < cells[row].Length && Enter(cells[row][lastColumn]) || cells[row].Any(Enter);
    }

    private static void MoveRow(CellPlace place, int step)
    {
        for (var row = place.Row + step; row >= 0 && row < place.Cells.Length; row += step)
            if (place.Column < place.Cells[row].Length && Enter(place.Cells[row][place.Column]))
                return;
    }

    private static void MoveColumn(CellPlace place, int step)
    {
        for (var column = place.Column + step; column >= 0 && column < place.Cells[place.Row].Length; column += step)
            if (Enter(place.Cells[place.Row][column]))
                return;
    }

    /// <summary>Избира клетката, ако може да се променя.</summary>
    private static bool Enter(Control cell) => cell.IsEffectivelyEnabled && cell.IsVisible && (BoxOf(cell) ?? cell).Focus(NavigationMethod.Tab);
}
