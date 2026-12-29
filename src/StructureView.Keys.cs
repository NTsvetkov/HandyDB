using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace HandyDb;

// Индексите и външните ключове. Частите сочат към самите редове на колоните, затова следват преименуването.
internal sealed partial class StructureView
{
    private const string IndexWidths = "28,220,150,*";
    private const string ForeignWidths = "28,150,150,170,150,110,110,*", ExistingWidths = "150,150,170,150,110,110,*", CheckWidths = "28,220,*";

    private abstract class KeyRow
    {
        public List<(ColumnRow Column, IndexPart Part)> Parts { get; set; } = [];
        public string? Problem { get; set; }
        public string? Typed { get; set; }
        public bool Dropped { get; set; }
        public abstract bool Existing { get; }
        public TextBlock Mark { get; } = NewMark();
        public Border? View { get; set; }
        public TextBox? PartsBox { get; set; }
        public Control[] Inputs { get; set; } = [];

        public IReadOnlyList<IndexPart> Current => Parts.Where(part => !part.Column.Dropped)
            .Select(part => part.Part with { Column = part.Column.Draft.Name.Trim() }).ToArray();
    }

    private sealed class IndexRow(TableIndex? original, string name, IndexKind kind) : KeyRow
    {
        public TableIndex? Original { get; } = original;
        public string Name { get; set; } = name;
        public IndexKind Kind { get; set; } = kind;
        public override bool Existing => Original is not null;
        public IndexEdit Edit() => new(Original, Dropped ? null : new IndexDraft(Name, Kind, Current));
    }

    private sealed class ForeignRow(ExistingForeignKey? original) : KeyRow
    {
        public ExistingForeignKey? Original { get; } = original;
        public string Name { get; set; } = "";
        public string Target { get; set; } = "";
        public string References { get; set; } = "";
        public string OnDelete { get; set; } = "RESTRICT";
        public string OnUpdate { get; set; } = "RESTRICT";
        public override bool Existing => Original is not null;
    }

    private readonly List<IndexRow> indexes = [];
    private readonly List<ForeignRow> foreignKeys = [];
    private readonly StackPanel indexPanel = new();
    private readonly StackPanel foreignPanel = new();
    private readonly StackPanel checkPanel = new();
    private readonly TextBlock checkHeader = Ui.Text("CHECK");
    private IndexRow? selectedIndex;
    private ForeignRow? selectedForeign;
    private IDisposable? indexHighlight;
    private IDisposable? foreignHighlight;
    private IReadOnlyList<SqlTableInfo> tableNames = [];

    private static TextBlock NewMark() => new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Bold
    };

    private Control IndexSection()
    {
        var header = Line(IndexWidths, "", Tr("Име"), Tr("Вид"), Rules.PartsHint);
        DockPanel.SetDock(header, Dock.Top);
        return new DockPanel { Children = { header, new ScrollViewer { Content = indexPanel } } };
    }

    private Control CheckSection()
    {
        var header = Line(CheckWidths, "", Tr("Име"), Tr("Правило"));
        DockPanel.SetDock(header, Dock.Top);
        return new DockPanel { Children = { header, new ScrollViewer { Content = checkPanel } } };
    }

    /// <summary>Правилата, на които трябва да отговаря всеки ред, например c = a + b. Само се виждат.</summary>
    private void ShowChecks(IReadOnlyList<string> checks)
    {
        checkPanel.Children.Clear();
        checkHeader.Text = checks.Count == 0 ? "CHECK" : $"CHECK ({checks.Count})";
        foreach (var check in checks)
        {
            var (name, rule) = ConstraintText.Name(check);
            checkPanel.Children.Add(KeyLine(CheckWidths, () => { }, new TextBlock(), Cell(name), new SelectableTextBlock
            {
                Text = rule, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 6)
            }));
        }
        if (checks.Count > 0)
            return;
        var none = Ui.MutedText(Tr("Таблицата няма CHECK ограничения."));
        none.Margin = new Thickness(14, 10);
        checkPanel.Children.Add(none);
    }

    private static TextBlock Cell(string text)
    {
        var cell = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0) };
        ToolTip.SetTip(cell, text.Length > 0 ? text : null);
        return cell;
    }

    private Control ForeignSection()
    {
        var header = Line(ForeignWidths, "", Tr("Име"), Tr("Колони"), Tr("Таблица"), Tr("Колони в нея"), Tr("При изтриване"), Tr("При промяна"));
        var hint = Ui.MutedText(Tr("Наличен ключ може само да се махне. За да го смениш, махни го, запиши и добави нов."));
        hint.Margin = new Thickness(14, 8);
        hint.IsVisible = !IsNew;
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(hint, Dock.Bottom);
        return new DockPanel { Children = { header, hint, new ScrollViewer { Content = foreignPanel } } };
    }

    private void BuildKeys()
    {
        indexPanel.Children.Clear();
        foreach (var index in indexes)
            indexPanel.Children.Add(index.View ??= BuildIndex(index));
        foreignPanel.Children.Clear();
        foreach (var key in foreignKeys)
            foreignPanel.Children.Add(key.View ??= BuildForeign(key));
    }

    private Border BuildIndex(IndexRow row)
    {
        var name = CellBox(Tr("Име на индекс"), row.Kind == IndexKind.Primary ? row.Original?.Values.Name ?? "PRIMARY" : row.Name, text => row.Name = text);
        name.PlaceholderText = Tr("автоматично");
        var kind = new ComboBox { ItemsSource = Rules.Kinds.Select(item => item.Label).ToArray(), SelectedIndex = Array.FindIndex(Rules.Kinds, item => item.Kind == row.Kind), MinWidth = 140 };
        Avalonia.Automation.AutomationProperties.SetName(kind, Tr("Вид индекс"));
        kind.SelectionChanged += (_, _) =>
        {
            if (kind.SelectedIndex < 0 || Rules.Kinds[kind.SelectedIndex].Kind == row.Kind)
                return;
            row.Kind = Rules.Kinds[kind.SelectedIndex].Kind;
            Recalculate();
        };
        var parts = PartsBox(row, row.Original is { Locked: true } locked ? locked.Definition : null);
        row.Inputs = [name, kind, parts];
        return KeyLine(IndexWidths, () => SelectIndex(row), row.Mark, name, kind, parts);
    }

    private Border BuildForeign(ForeignRow row)
    {
        if (row.Original is { } original)
        {
            if (ConstraintText.Foreign(original.Definition) is { } key)
            {
                var cells = new Grid { ColumnDefinitions = new ColumnDefinitions(ExistingWidths), Background = Brushes.Transparent };
                foreach (var (column, value) in new[] { original.Name, key.Columns, key.Table, key.References, key.OnDelete, key.OnUpdate, key.Rest }.Index())
                {
                    var cell = Cell(value);
                    ToolTip.SetTip(cell, null);
                    Grid.SetColumn(cell, column);
                    cells.Children.Add(cell);
                }
                ToolTip.SetTip(cells, original.Definition);
                row.Inputs = [cells];
                return KeyLine("28,*", () => SelectForeign(row), row.Mark, cells);
            }
            var text = new TextBlock
            {
                Text = original.Definition, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 6)
            };
            row.Inputs = [text];
            return KeyLine("28,*", () => SelectForeign(row), row.Mark, text);
        }
        var name = CellBox(Tr("Име на външен ключ"), row.Name, value => row.Name = value);
        name.PlaceholderText = Tr("автоматично");
        var parts = PartsBox(row, null);
        var target = PickBox.Create(Tr("Свързана таблица"), row.Target, tableNames.Select(table => table.Name));
        target.TextChanged += (_, _) =>
        {
            row.Target = target.Text ?? "";
            Recalculate();
        };
        var references = CellBox(Tr("Колони в свързаната таблица"), row.References, value => row.References = value);
        references.PlaceholderText = "id";
        var onDelete = ActionBox(Tr("При изтриване"), row.OnDelete, value => row.OnDelete = value);
        var onUpdate = ActionBox(Tr("При промяна"), row.OnUpdate, value => row.OnUpdate = value);
        row.Inputs = [name, parts, target, references, onDelete, onUpdate];
        return KeyLine(ForeignWidths, () => SelectForeign(row), [row.Mark, .. row.Inputs]);
    }

    private ComboBox ActionBox(string label, string value, Action<string> change)
    {
        var box = new ComboBox { ItemsSource = Rules.ForeignActions, SelectedItem = value, MinWidth = 104 };
        Avalonia.Automation.AutomationProperties.SetName(box, label);
        box.SelectionChanged += (_, _) =>
        {
            change(box.SelectedItem as string ?? Rules.ForeignActions[0]);
            Recalculate();
        };
        return box;
    }

    private TextBox CellBox(string label, string text, Action<string> change)
    {
        var box = new TextBox
        {
            Text = text, IsUndoEnabled = false, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(box, label);
        box.TextChanged += (_, _) =>
        {
            change(box.Text ?? "");
            Recalculate();
        };
        return box;
    }

    private TextBox PartsBox(KeyRow row, string? fixedText)
    {
        var box = row.PartsBox = new TextBox
        {
            Text = fixedText ?? row.Typed ?? Rules.WriteParts(row.Current), IsUndoEnabled = false, BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(box, Tr("Колони"));
        if (fixedText is null)
            box.TextChanged += (_, _) => ReadParts(row);
        return box;
    }

    private void ReadParts(KeyRow row)
    {
        var text = row.PartsBox!.Text ?? "";
        if (row.Problem is null && text == Rules.WriteParts(row.Current))
            return;
        row.Problem = null;
        try
        {
            row.Parts = Rules.ReadParts(text).Select(part => (rows.FirstOrDefault(column => !column.Dropped &&
                Rules.Names.Equals(column.Draft.Name.Trim(), part.Column)) ??
                throw new FormatException(Tr($"Няма колона {part.Column}.")), part)).ToList();
        }
        catch (FormatException error)
        {
            row.Problem = error.Message;
        }
        Recalculate();
    }

    /// <summary>Показва новите имена след преименуване или махане на колона.</summary>
    private void RefreshParts()
    {
        foreach (var row in indexes.Where(index => index.Original?.Locked != true).Cast<KeyRow>().Concat(foreignKeys))
            if (row is { Problem: null, PartsBox: { } box } && Rules.WriteParts(row.Current) is var text && box.Text != text && !box.IsFocused)
                box.Text = text;
    }

    private static Border KeyLine(string widths, Action select, params Control[] cells)
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), Background = Brushes.Transparent, MinHeight = 32 };
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            line.Children.Add(cells[i]);
        }
        var view = new Border { Child = line, BorderThickness = new Thickness(0, 0, 0, 1) }.Use(Border.BorderBrushProperty, Ui.Line);
        view.AddHandler(PointerPressedEvent, (_, _) => select(), RoutingStrategies.Tunnel);
        view.AddHandler(GotFocusEvent, (_, _) => select(), RoutingStrategies.Bubble);
        return view;
    }

    private void SelectIndex(IndexRow? row)
    {
        indexHighlight?.Dispose();
        selectedIndex = row;
        indexHighlight = row?.View!.Bind(Border.BackgroundProperty, this.GetResourceObservable(Ui.Selection));
        UpdateControls();
    }

    private void SelectForeign(ForeignRow? row)
    {
        foreignHighlight?.Dispose();
        selectedForeign = row;
        foreignHighlight = row?.View!.Bind(Border.BackgroundProperty, this.GetResourceObservable(Ui.Selection));
        UpdateControls();
    }

    private void AddIndex()
    {
        var row = new IndexRow(null, "", IndexKind.Index);
        indexes.Add(row);
        BuildKeys();
        SelectIndex(row);
        Recalculate();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => row.PartsBox?.Focus());
    }

    private void AddForeign()
    {
        var row = new ForeignRow(null) { OnDelete = Rules.ForeignActions[0], OnUpdate = Rules.ForeignActions[0] };
        foreignKeys.Add(row);
        BuildKeys();
        SelectForeign(row);
        Recalculate();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => row.PartsBox?.Focus());
    }

    private void ToggleKeyRemoved(KeyRow? row)
    {
        if (row is null)
            return;
        if (row.Existing)
            row.Dropped = !row.Dropped;
        else
        {
            if (row is IndexRow index)
                indexes.Remove(index);
            else
                foreignKeys.Remove((ForeignRow)row);
            BuildKeys();
            if (row is IndexRow)
                SelectIndex(indexes.LastOrDefault());
            else
                SelectForeign(foreignKeys.LastOrDefault());
        }
        Recalculate();
    }

    private IndexRow? PrimaryKey => indexes.FirstOrDefault(index => index.Kind == IndexKind.Primary && !index.Dropped);

    /// <summary>Мястото на колоната в първичния ключ, или 0.</summary>
    private int KeyPart(ColumnRow row) => (PrimaryKey?.Parts.FindIndex(part => part.Column == row) ?? -1) + 1;

    /// <summary>Добавя избраната колона към първичния ключ или я вади от него.</summary>
    private void TogglePrimary()
    {
        if (selected is null)
            return;
        var key = PrimaryKey;
        if (key is not null && KeyPart(selected) is var place and > 0)
        {
            key.Parts.RemoveAt(place - 1);
            if (key.Parts.Count == 0)
            {
                if (key.Existing)
                {
                    key.Dropped = true;
                    // При „Върни“ ключът се показва с първоначалните си колони.
                    key.Parts = key.Original!.Values.Parts.Select(part =>
                        (rows.First(row => row.Original?.Values.Name == part.Column), part)).ToList();
                }
                else
                    indexes.Remove(key);
            }
        }
        else
        {
            if (key is null && indexes.FirstOrDefault(index => index is { Dropped: true, Kind: IndexKind.Primary }) is { } old)
            {
                old.Dropped = false;
                old.Parts = [];
                key = old;
            }
            if (key is null)
                indexes.Insert(0, key = new IndexRow(null, "PRIMARY", IndexKind.Primary));
            key.Parts.Add((selected, new IndexPart("")));
            // Отметката NULL се сменя заедно с ключа, като една промяна.
            filling = true;
            selected.Draft = selected.Draft with
            {
                Nullable = false, DefaultKind = selected.Draft.DefaultKind == DefaultKind.Null ? DefaultKind.None : selected.Draft.DefaultKind
            };
            if (selected.NullBox is { } box)
                box.IsChecked = false;
            filling = false;
        }
        key.Problem = null;
        BuildKeys();
        RefreshParts();
        ShowDetails();
        Recalculate();
    }

    private StructureEdit WithKeys(StructureEdit edit)
    {
        if (indexes.Cast<KeyRow>().Concat(foreignKeys).FirstOrDefault(row => row is { Dropped: false, Problem: not null }) is { } wrong)
            throw new FormatException(wrong.Problem);
        return edit with
        {
            Indexes = indexes.Select(index => index.Edit()).ToArray(),
            DroppedForeignKeys = foreignKeys.Where(key => key.Dropped).Select(key => key.Original!).ToArray(),
            NewForeignKeys = foreignKeys.Where(key => key.Original is null).Select(key => new ForeignKeyDraft(key.Name, key.Current,
                key.Target, Rules.ReadParts(key.References), key.OnDelete, key.OnUpdate)).ToArray()
        };
    }

    private void UpdateKeys(bool editable)
    {
        foreach (var row in indexes.Cast<KeyRow>().Concat(foreignKeys).Where(row => row.View is not null))
        {
            var locked = row is IndexRow { Original.Locked: true } || row is ForeignRow { Original: not null };
            foreach (var input in row.Inputs)
            {
                input.IsEnabled = editable && !row.Dropped && !locked;
                input.Opacity = row.Dropped ? 0.5 : 1;
            }
            if (row is IndexRow { Kind: IndexKind.Primary })
                row.Inputs[0].IsEnabled = false;
            var changed = row is IndexRow { Original: not null, Dropped: false } index && plan is not null &&
                !Rules.IsSame(index.Edit(), CurrentColumns());
            SetMark(row.Mark, row.Dropped, !row.Existing && !IsNew, changed, Rules.HasTableOptions ? Tr("Ще се създаде наново") : Tr("Ще се промени"));
        }
    }

    private static void SetMark(TextBlock mark, bool dropped, bool added, bool changed, string? before)
    {
        var (text, color, tip) = dropped ? ("−", "#D9534F", Tr("Ще се махне")) : added ? ("+", "#3FA37A", Tr("Ново"))
            : changed ? ("●", "#D08A2E", before) : ("", "#000000", null);
        mark.Text = text;
        mark.Foreground = Brush.Parse(color);
        ToolTip.SetTip(mark, tip);
    }
}
