using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace HandyDb;

// Обикаляне на полетата с клавиатурата, като в таблицата с данните.
internal sealed partial class StructureView
{
    private Control[][] Cells => editorArea.SelectedIndex switch
    {
        0 => [.. rows.Select(row => row.Inputs)],
        1 => [.. indexes.Select(row => row.Inputs)],
        2 => [.. foreignKeys.Select(row => row.Inputs)],
        _ => []
    };

    /// <summary>Стрелките минават на същото поле в съседния ред, а Enter на следващото поле.</summary>
    private bool Navigate(Key key)
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused)
            return false;
        var cells = Cells;
        if (focused == tableName)
            return key is Key.Enter or Key.Down && cells.Length > 0 && EnterNext(cells, 0, -1);
        // След Esc фокусът е в самия таб и стрелката се връща в избрания ред.
        if (focused == this)
        {
            var place = editorArea.SelectedIndex switch
            {
                0 when selected is not null => rows.IndexOf(selected),
                1 when selectedIndex is not null => indexes.IndexOf(selectedIndex),
                2 when selectedForeign is not null => foreignKeys.IndexOf(selectedForeign),
                _ => -1
            };
            return key is Key.Up or Key.Down && place >= 0 && EnterNext(cells, place, -1);
        }

        for (var row = 0; row < cells.Length; row++)
        {
            var column = Array.FindIndex(cells[row], cell => cell == focused || cell.IsVisualAncestorOf(focused));
            if (column < 0)
                continue;
            // В отворен списък клавишите избират от него, а Enter върху затворен го отваря.
            if (cells[row][column] is AutoCompleteBox { IsDropDownOpen: true } or ComboBox { IsDropDownOpen: true } ||
                key == Key.Enter && cells[row][column] is ComboBox)
                return false;
            if (key == Key.Enter)
                EnterNext(cells, row, column);
            else
            {
                var step = key == Key.Up ? -1 : 1;
                for (var next = row + step; next >= 0 && next < cells.Length; next += step)
                    if (column < cells[next].Length && Enter(cells[next][column]))
                        break;
            }
            return true;
        }
        return false;
    }

    private static bool EnterNext(Control[][] cells, int row, int column)
    {
        for (; row < cells.Length; row++, column = -1)
            for (var next = column + 1; next < cells[row].Length; next++)
                if (Enter(cells[row][next]))
                    return true;
        return false;
    }

    /// <summary>Влиза в полето, ако може да се променя. Писането заменя стойността, както при Tab.</summary>
    private static bool Enter(Control cell)
    {
        if (!cell.IsEffectivelyEnabled || !cell.IsVisible || !cell.Focusable && cell is not AutoCompleteBox)
            return false;
        var box = cell as TextBox ?? (cell as AutoCompleteBox)?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        if (!(box ?? cell).Focus(NavigationMethod.Tab))
            return false;
        box?.SelectAll();
        return true;
    }
}
