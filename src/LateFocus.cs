using Avalonia.Controls;
using Avalonia.Input;

namespace HandyDb;

/// <summary>Фокус, поискан преди данните да са заредени. Отпада, ако междувременно е избрано друго поле или друг таб.</summary>
internal sealed class LateFocus(Control owner)
{
    private bool wanted;
    private IInputElement? from;

    private IInputElement? Focused => TopLevel.GetTopLevel(owner)?.FocusManager?.GetFocusedElement();

    public void Request() => (wanted, from) = (true, Focused);

    public bool Take()
    {
        var take = wanted && TopLevel.GetTopLevel(owner) is not null && (Focused is not { } now || now == from);
        wanted = false;
        return take;
    }
}
