using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace HandyDb;

/// <summary>Едно право като квадратче с четири вида: дадено тук, идва от по-горе, ще се даде, ще се отнеме.</summary>
internal sealed class RightCell : Button
{
    private readonly Func<RightState> state;
    private readonly Func<RightState, string> describe;
    private readonly string privilege, place;

    protected override Type StyleKeyOverride => typeof(Button);

    /// <param name="changed">Извиква се и когато натискането само избира реда, без да променя правото.</param>
    public RightCell(UserDraft draft, GrantScope scope, string privilege, bool writable, Action changed)
        : this(privilege, scope.FullName, () => draft.State(scope, privilege), state => state switch
        {
            RightState.Given when draft.IsProtected(scope, privilege) => Tr("дадено тук. Нужно е на потребителя, с който си свързан, и не може да се махне оттук"),
            RightState.Inherited => Tr($"идва от правата за {draft.Source(scope, privilege)!.FullName}"),
            _ => Text(state)
        }, () => draft.Toggle(scope, privilege), writable, changed) { }

    public RightCell(string privilege, string place, Func<RightState> state, Func<RightState, string> describe, Action toggle, bool writable, Action changed)
    {
        (this.privilege, this.place, this.state, this.describe) = (privilege, place, state, describe);
        Classes.Add("flat");
        Padding = new Thickness(4, 0);
        MinHeight = 24;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        Focusable = writable;
        Click += (_, _) =>
        {
            // Правото, което идва от по-горе, не може да се махне само тук. Обяснението е под таблицата.
            if (writable && state() != RightState.Inherited)
                toggle();
            changed();
        };
        Refresh();
    }

    public void Refresh()
    {
        var now = state();
        Content = Mark(now);
        var text = describe(now);
        ToolTip.SetTip(this, $"{privilege}: {text}");
        AutomationProperties.SetName(this, Tr($"{privilege} за {place}: {text}"));
    }

    public static string Text(RightState state) => state switch
    {
        RightState.Given => Tr("дадено тук"),
        RightState.Inherited => Tr("идва от другаде"),
        RightState.WillGive => Tr("ще се даде при запис"),
        RightState.WillTake => Tr("ще се отнеме при запис"),
        RightState.Some => Tr("само за част от тях"),
        RightState.Denied => Tr("забранено"),
        _ => Tr("няма")
    };

    public static Control Mark(RightState state)
    {
        const double size = 17;
        var icon = state switch
        {
            RightState.Given or RightState.Inherited => Ui.Icon(Ui.Icons.Check, 13),
            RightState.WillGive => Ui.Icon(Ui.Icons.Plus, 13),
            RightState.WillTake or RightState.Some => Ui.Icon(Ui.Icons.Minus, 13),
            RightState.Denied => Ui.Icon(Ui.Icons.Lock, 11),
            _ => null
        };
        var color = state switch { RightState.WillGive => Ui.Ok, RightState.WillTake or RightState.Denied => Ui.Warning, _ => Ui.Muted };
        var box = new Rectangle { Width = size, Height = size, RadiusX = 3, RadiusY = 3, StrokeThickness = state == RightState.Inherited ? 0 : 1 }
            .Use(Shape.StrokeProperty, state == RightState.Given ? Ui.Primary : color);
        if (state == RightState.Given)
            box.Use(Shape.FillProperty, Ui.Primary);
        if (state == RightState.WillTake)
            box.StrokeDashArray = [3, 2];
        if (state == RightState.None)
            box.Opacity = 0.7;
        var mark = new Panel { Width = size, Height = size, Children = { box } };
        if (icon is not null)
        {
            if (state == RightState.Given)
                icon.SetValue(Avalonia.Controls.Documents.TextElement.ForegroundProperty, Brushes.White);
            else
                icon.Use(Avalonia.Controls.Documents.TextElement.ForegroundProperty, color);
            mark.Children.Add(icon);
        }
        return mark;
    }

    /// <summary>Изпълва ширината и се превърта настрани само в тесен прозорец. Така дългите текстове минават на нов ред.</summary>
    public static ScrollViewer Scroll(Control content, double width)
    {
        var scroll = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        content.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        scroll.SizeChanged += (_, e) => content.Width = Math.Max(width, e.NewSize.Width);
        return scroll;
    }

    /// <summary>Какво значат знаците.</summary>
    public static Control Legend(bool some = false, bool denied = false)
    {
        var legend = new WrapPanel { ItemSpacing = 18, LineSpacing = 4 };
        foreach (var (state, text) in new[] { (RightState.Given, Tr("дадено тук")), (RightState.Inherited, Tr("идва от по-горе")), (RightState.WillGive, Tr("ще се даде")), (RightState.WillTake, Tr("ще се отнеме")),
            (RightState.Some, Tr("за част от таблиците")), (RightState.Denied, Tr("забранено")) }.Where(item => (some || item.Item1 != RightState.Some) && (denied || item.Item1 != RightState.Denied)))
            legend.Children.Add(Ui.Row(Mark(state), Ui.MutedText(text)));
        return legend;
    }

    /// <summary>Правата, които имат собствена колона в таблиците.</summary>
    public static readonly string[] Main = ["SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "ALTER", "INDEX", "DROP"];

    public static string Count(int changes) => changes == 1 ? Tr("1 промяна") : Tr($"{changes:N0} промени");
}
