using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace HandyDb;

// Ctrl+Z връща самите промени, а SQL текстът винаги се съставя от тях. Затова двете не могат да се разминат.
internal sealed partial class StructureView
{
    private sealed record ColumnState(ExistingColumn? Original, ColumnDraft Draft, bool Dropped);

    /// <summary>Parts е мястото на колоната в списъка, дължината и посоката. Typed е текст, който още не е валиден.</summary>
    private sealed record KeyState(object? Original, string Name, string Details, bool Dropped, string? Typed, string? Problem,
        (int Column, IndexPart Part)[] Parts)
    {
        // Масивът се сравнява по съдържание.
        public bool Equals(KeyState? other) => other is not null && ReferenceEquals(Original, other.Original) && Name == other.Name &&
            Details == other.Details && Dropped == other.Dropped && Typed == other.Typed && Problem == other.Problem && Parts.SequenceEqual(other.Parts);
        public override int GetHashCode() => HashCode.Combine(Name, Details, Dropped, Parts.Length);
    }

    /// <param name="NextNumber">Null, ако не е променян, защото в жива таблица расте сам.</param>
    private sealed record State(ColumnState[] Columns, KeyState[] Indexes, KeyState[] ForeignKeys, string Engine, string Comment,
        string? NextNumber, string Collation, bool Convert, string Name)
    {
        public bool Same(State other) => Columns.SequenceEqual(other.Columns) && Indexes.SequenceEqual(other.Indexes) &&
            ForeignKeys.SequenceEqual(other.ForeignKeys) && (Engine, Comment, NextNumber, Collation, Convert, Name) ==
            (other.Engine, other.Comment, other.NextNumber, other.Collation, other.Convert, other.Name);
    }

    private readonly Stack<State> undo = new();
    private readonly Stack<State> redo = new();
    private State? current;
    // Писането в едно поле е една стъпка назад.
    private TextBox? typingIn;
    private (TextBox Box, string Text)? entered;

    private static State Initial(TableStructure loaded, StructureRules rules) => new(
        loaded.Columns.Select(column => new ColumnState(column, column.Values, false)).ToArray(),
        loaded.Indexes.Select(index => new KeyState(index, index.Values.Name, index.Values.Kind.ToString(), false, null, null,
            index.Values.Parts.Select(part => (loaded.Columns.ToList().FindIndex(column =>
                rules.Names.Equals(column.Values.Name, part.Column)), part with { Column = "" }))
                .Where(part => part.Item1 >= 0).ToArray())).ToArray(),
        loaded.ForeignKeys.Select(key => new KeyState(key, key.Name, "", false, null, null, [])).ToArray(),
        loaded.Engine, loaded.Comment, null, loaded.Collation, true, "");

    /// <summary>Новата таблица започва с обичайния ключ, който може да се смени или махне.</summary>
    private static State FirstColumn(TableStructure empty, StructureRules rules) => Initial(empty, rules) with
    {
        Columns = [new ColumnState(null, new ColumnDraft(rules.KeyName, rules.KeyType, false, DefaultKind.AutoIncrement, "", ""), false)],
        Indexes = [new KeyState(null, "PRIMARY", nameof(IndexKind.Primary), false, null, null, [(0, new IndexPart(""))])]
    };

    private State Capture()
    {
        KeyState Key(KeyRow row, object? original, string name, string details) => new(original, name, details, row.Dropped,
            row.Problem is null ? null : row.PartsBox?.Text, row.Problem,
            row.Parts.Select(part => (rows.IndexOf(part.Column), part.Part with { Column = "" })).ToArray());
        return new State(rows.Select(row => new ColumnState(row.Original, row.Draft, row.Dropped)).ToArray(),
            indexes.Select(row => Key(row, row.Original, row.Name, row.Kind.ToString())).ToArray(),
            foreignKeys.Select(row => Key(row, row.Original, row.Name,
                string.Join('\n', row.Target, row.References, row.OnDelete, row.OnUpdate))).ToArray(),
            engine.SelectedItem as string ?? structure!.Engine, comment.Text ?? "",
            nextNumber.Text == structure!.NextNumber ? null : nextNumber.Text ?? "", collation.Text ?? "", convert.IsChecked == true, tableName.Text ?? "");
    }

    /// <summary>Подрежда екрана точно според състоянието.</summary>
    private void Restore(State state)
    {
        filling = true;
        var place = selected is null ? 0 : Math.Max(0, rows.IndexOf(selected));
        rows.Clear();
        rows.AddRange(state.Columns.Select(column => new ColumnRow(column.Original, column.Draft) { Dropped = column.Dropped }));
        engine.SelectedItem = state.Engine;
        comment.Text = state.Comment;
        nextNumber.Text = state.NextNumber ?? structure!.NextNumber;
        collation.Text = state.Collation;
        convert.IsChecked = state.Convert;
        tableName.Text = state.Name;

        T Fill<T>(T row, KeyState key) where T : KeyRow
        {
            row.Dropped = key.Dropped;
            row.Typed = key.Typed;
            row.Problem = key.Problem;
            row.Parts = key.Parts.Select(part => (rows[part.Column], part.Part)).ToList();
            return row;
        }
        indexes.Clear();
        indexes.AddRange(state.Indexes.Select(key => Fill(new IndexRow((TableIndex?)key.Original, key.Name, Enum.Parse<IndexKind>(key.Details)), key)));
        foreignKeys.Clear();
        foreignKeys.AddRange(state.ForeignKeys.Select(key =>
        {
            var row = Fill(new ForeignRow((ExistingForeignKey?)key.Original) { Name = key.Name }, key);
            if (key.Details.Split('\n') is [var target, var references, var onDelete, var onUpdate])
                (row.Target, row.References, row.OnDelete, row.OnUpdate) = (target, references, onDelete, onUpdate);
            return row;
        }));
        filling = false;

        BuildRows();
        BuildKeys();
        Select(rows.Count == 0 ? null : rows[Math.Min(place, rows.Count - 1)]);
        SelectIndex(indexes.LastOrDefault());
        SelectForeign(foreignKeys.LastOrDefault());
        current = state;
        typingIn = null;
        entered = null;
        Recalculate();
    }

    /// <summary>Запомня предишното състояние след всяка промяна.</summary>
    private void Remember()
    {
        var state = Capture();
        if (current is null || state.Same(current))
            return;
        var field = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as TextBox;
        if (field is null || field != typingIn)
            undo.Push(current);
        else if (undo.TryPeek(out var before) && before.Same(state))
        {
            // Полето е върнато, както беше, и няма какво да се отменя.
            undo.Pop();
            field = null;
        }
        typingIn = field;
        redo.Clear();
        current = state;
    }

    private void Step(Stack<State> from, Stack<State> to)
    {
        if (running is not null || loading || current is null || !Table.Browser.AllowWrites || !from.TryPop(out var state))
            return;
        to.Push(current);
        Restore(state);
        Focus();
    }

    /// <summary>Esc връща полето, както е било при влизането. Ако не е променяно, излиза от него.</summary>
    private bool CancelField()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox box || box == sqlText)
            return false;
        var picker = box.FindAncestorOfType<AutoCompleteBox>();
        var open = picker?.IsDropDownOpen == true;
        var changed = entered is { } start && start.Box == box && box.Text != start.Text;
        if (changed)
        {
            start = entered!.Value;
            if (picker is not null)
                picker.Text = start.Text;
            else
                box.Text = start.Text;
        }
        if (picker is not null)
            picker.IsDropDownOpen = false;
        // Новата стойност се обработва след това събитие, затова фокусът излиза накрая.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (changed || open)
                box.SelectAll();
            else
                Focus();
        });
        return true;
    }

    private void OnFieldFocused(object? source)
    {
        typingIn = null;
        entered = source is TextBox box ? (box, box.Text ?? "") : null;
    }

    /// <summary>Чете структурата наново. При неизпълнени промени първо пита.</summary>
    public async Task ReloadAsync()
    {
        if (!reload.IsEnabled)
            return;
        if (HasChanges && TopLevel.GetTopLevel(this) is Window owner && !await Ui.ConfirmAsync(owner, Tr("Отмяна на промените"),
            (IsNew ? Tr("Да изчистя ли въведеното за новата таблица?") : Tr($"Да отменя ли всички неизпълнени промени в структурата на {Table.Name}?")) + Tr(" С Ctrl+Z можеш да ги върнеш, докато табът е отворен."), Tr("Отмени промените")))
            return;
        await LoadAsync();
    }
}
