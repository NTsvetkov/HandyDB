using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HandyDb;

/// <summary>Прозорецът, който показва формата за един ред в колоната си вдясно.</summary>
internal interface IRowFormHost
{
    /// <summary>Таблицата вече се вижда.</summary>
    void EditorShown(TableEditor editor);
    void EditorHidden(TableEditor editor);
    void ShowForm(TableEditor editor, bool show);
}

internal sealed partial class TableEditor
{
    private const double SplitterWidth = 5, OwnFormWidth = 380;

    private readonly Grid body = new() { ColumnDefinitions = new ColumnDefinitions("*,0,0") };
    private readonly ToggleButton formToggle = new()
    {
        MinHeight = 28, Padding = new Thickness(10, 0), VerticalContentAlignment = VerticalAlignment.Center
    };
    private GridSplitter? splitter;
    private RowForm? form;

    /// <summary>Стойностите са прочетени само за преглед и дългите са съкратени до <see cref="CopyAs.ShownLength"/> знака.</summary>
    public bool Shortened { get; init; }

    /// <summary>Бутонът за формата е над таблиците, а в резултатите от SQL тя се отваря с F6.</summary>
    private bool HasFormButton => !readOnly && !fixedRows || sortLive is not null;

    private bool FormShown => form is { Active: true };

    private bool InForm => FormShown && form!.IsKeyboardFocusWithin;

    /// <summary>Клавишите са за тази таблица, независимо дали са в клетка или във формата.</summary>
    public bool HasFocus => IsKeyboardFocusWithin || InForm;

    private IRowFormHost? formHost;

    private void ReturnFocus(bool toForm)
    {
        if (!toForm || !FormShown)
            FocusGrid();
        else if (!InForm)
            form!.FocusField(current.Column);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        formHost = TopLevel.GetTopLevel(this) as IRowFormHost;
        formHost?.EditorShown(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        formHost?.EditorHidden(this);
        formHost = null;
    }

    /// <summary>Формата се създава при първото отваряне. Дотогава таблицата не плаща за нея.</summary>
    private RowForm CreateForm()
    {
        if (form is not null)
            return form;
        form = new RowForm(this) { IsEnabled = IsEffectivelyEnabled };
        // Формата е извън таблицата, но спира заедно с нея, докато се зарежда или се променя структурата.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsEffectivelyEnabledProperty)
                form.IsEnabled = IsEffectivelyEnabled;
        };
        return form;
    }

    /// <summary>Дава формата на колоната вдясно.</summary>
    public Control TakeForm() => CreateForm();

    /// <summary>Колоната е сложила или е махнала формата.</summary>
    public void FormPlaced(bool shown)
    {
        formToggle.IsChecked = shown;
        if (shown)
            form!.Sync();
    }

    private void ShowForm(bool show)
    {
        if (formHost is { } host)
            host.ShowForm(this, show);
        else if (show != FormShown)
        {
            // В прозорец без такава колона, например при пускане на процедура, формата е до самата таблица.
            var inside = InForm;
            if (splitter is null)
            {
                splitter = new GridSplitter
                {
                    ResizeDirection = GridResizeDirection.Columns, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 4
                }.Use(BackgroundProperty, Ui.Line);
                Grid.SetColumn(splitter, 1);
                Grid.SetColumn(CreateForm(), 2);
                body.Children.Add(splitter);
                body.Children.Add(form!);
                body.SizeChanged += (_, _) => LimitForm();
            }
            form!.IsVisible = splitter.IsVisible = show;
            body.ColumnDefinitions[1].Width = new GridLength(show ? SplitterWidth : 0);
            body.ColumnDefinitions[2].MinWidth = 0;
            body.ColumnDefinitions[2].Width = new GridLength(show ? OwnFormWidth : 0);
            LimitForm();
            if (show)
                form.Sync();
            else if (inside)
                FocusGrid();
        }
        // Бутонът се е обърнал сам от щракването.
        formToggle.IsChecked = FormShown;
    }

    // В тесен прозорец поне една трета остава за таблицата.
    private void LimitForm()
    {
        if (splitter is not { IsVisible: true } || body.Bounds.Width <= 0)
            return;
        var column = body.ColumnDefinitions[2];
        column.MaxWidth = Math.Max(120, body.Bounds.Width * 2 / 3);
        column.MinWidth = Math.Min(240, column.MaxWidth);
    }

    /// <summary>F6 показва формата и влиза в нея, а второто натискане я скрива.</summary>
    private void ToggleForm()
    {
        if (FormShown)
            ShowForm(false);
        else
            EnterForm();
    }

    private void EnterForm()
    {
        AcceptCell();
        ShowForm(true);
        form!.UpdateLayout();
        form.FocusField(current.Column);
    }

    /// <summary>Полето във формата и клетката в таблицата са едно и също място, затова и бутоните отгоре важат за него.</summary>
    private void SelectFromForm(int column)
    {
        AcceptCell();
        if (pageRows.Count > 0 && (current.Column != column || anchor != current || wholeRows || wholeColumns))
            Select(current with { Column = column });
    }

    private void ChangedInForm()
    {
        Refresh();
        ReportPending(pageRows[current.Row].IsDirty ? Tr("Незаписана промяна · Ctrl+S записва реда, Ctrl+↑ и Ctrl+↓ го записват и минават на друг") : "");
    }

    private async Task MoveRowAsync(int step)
    {
        if (saving || picking || pageRows.Count == 0)
            return;
        var inside = InForm;
        AcceptCell();
        var target = Math.Clamp(current.Row + step, 0, pageRows.Count - 1);
        if (target == current.Row)
            return;
        if (await LeaveRowAsync())
        {
            Select(current with { Row = target });
            form?.Sync();
        }
        // Полето е същото, а стойността му се избира, за да се попълва една колона ред след ред.
        if (inside && FormShown)
            form!.FocusField(current.Column);
    }

    /// <summary>Всички полета на избрания ред едно под друго. Пише направо в реда, както и клетките, затова записът е общ.</summary>
    private sealed class RowForm : UserControl
    {
        private sealed class Field
        {
            public required int Column { get; init; }
            public required Border Root { get; init; }
            public required TextBlock Label { get; init; }
            public required TextBox Box { get; init; }
            public required TextBlock Note { get; init; }
            public Button? Arrow { get; init; }
            public bool Editable { get; set; }
            /// <summary>Написаното в момента. Докато фокусът е тук, видът му не се пипа.</summary>
            public (bool Typed, string? Value) Written { get; set; }
        }

        // Полето подрежда целия си текст, затова много дългият се отваря само при поискване.
        private const int LongText = 10_000;
        // При повече колони е по-бързо да се търси, отколкото да се превърта.
        private const int FewColumns = 12;

        private readonly TableEditor owner;
        private readonly Field[] fields;
        private readonly TextBlock title = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock mark = Ui.MutedText("");
        private readonly Button previousRow = Ui.IconButton(Ui.Icons.Previous, Tr("Предишен ред · Ctrl+↑"));
        private readonly Button nextRow = Ui.IconButton(Ui.Icons.Next, Tr("Следващ ред · Ctrl+↓"));
        private readonly TextBox search = new() { PlaceholderText = Tr("Търси колона"), Margin = new Thickness(8, 0, 8, 6) };
        private DemoRow? row;
        private int marked = -1;
        private bool filling;
        private bool waiting;
        private Field? menuField;

        public RowForm(TableEditor owner)
        {
            this.owner = owner;
            this.Use(BackgroundProperty, Ui.Side);
            var labels = LabelWidth();
            fields = [.. owner.table.Columns.Select((_, column) => Create(column, labels))];

            // Без фокус, за да остане писането в същото поле.
            previousRow.Focusable = nextRow.Focusable = false;
            previousRow.Click += async (_, _) => await owner.MoveRowAsync(-1);
            nextRow.Click += async (_, _) => await owner.MoveRowAsync(1);
            var head = new DockPanel { Margin = new Thickness(10, 3, 4, 3) };
            var buttons = Ui.Row(previousRow, nextRow);
            buttons.Spacing = 0;
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);
            head.Children.Add(Ui.Row(title, mark));

            var list = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            list.Children.AddRange(fields.Select(field => field.Root));
            var hint = Ui.MutedText(owner.readOnly ? Tr("Ctrl+↑ и Ctrl+↓ друг ред · Esc към таблицата · F6 скрива формата")
                : Tr("Enter следващо поле · Ctrl+↑ и Ctrl+↓ друг ред · Esc връща полето, после към таблицата · F6 скрива формата"));
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(10, 5);

            var layout = new DockPanel();
            DockPanel.SetDock(head, Dock.Top);
            DockPanel.SetDock(search, Dock.Top);
            DockPanel.SetDock(hint, Dock.Bottom);
            layout.Children.Add(head);
            if (fields.Length > FewColumns)
                layout.Children.Add(search);
            layout.Children.Add(hint);
            layout.Children.Add(new ScrollViewer { Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            Content = layout;

            search.PropertyChanged += (_, change) =>
            {
                if (change.Property != TextBox.TextProperty)
                    return;
                var text = search.Text?.Trim() ?? "";
                foreach (var field in fields)
                    field.Root.IsVisible = owner.table.Columns[field.Column].Name.Contains(text, StringComparison.CurrentCultureIgnoreCase);
            };
            AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);

            var menu = ContextMenu = new ContextMenu();
            AddHandler(ContextRequestedEvent, (_, e) => menuField = FieldOf(e.Source), RoutingStrategies.Tunnel);
            menu.Opening += (_, e) =>
            {
                menu.Items.Clear();
                e.Cancel = owner.saving || owner.picking || row is null || menuField is null;
                if (!e.Cancel)
                    foreach (var item in MenuItems(menuField!))
                        menu.Items.Add(item);
            };
        }

        private double LabelWidth()
        {
            // Името е удебелено, когато стойността е променена.
            var widest = owner.table.Columns.Select(column =>
            {
                using var layout = new TextLayout(column.Name, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), Ui.TextSize, null);
                return layout.Width;
            }).DefaultIfEmpty().Max();
            return Math.Clamp(Math.Ceiling(widest) + 2, 60, 150);
        }

        private Field Create(int index, double labels)
        {
            var column = owner.table.Columns[index];
            var label = new TextBlock
            {
                Text = column.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 8, 0)
            };
            ToolTip.SetTip(label, column.Name + (owner.primary[index] ? Tr(" · първичен ключ") : "") +
                (owner.readOnly || column.Nullable ? "" : Tr(" · не допуска NULL")));
            var box = new TextBox
            {
                TextWrapping = TextWrapping.Wrap, MaxHeight = column.Multiline ? 220 : 110, AcceptsReturn = column.Multiline && !column.Short,
                VerticalContentAlignment = VerticalAlignment.Top, ContextFlyout = null
            }.Use(FontFamilyProperty, Ui.DataFont).Use(TextBox.PlaceholderForegroundProperty, Ui.Muted);
            AutomationProperties.SetName(box, column.Name);
            var note = Ui.MutedText("");
            note.TextWrapping = TextWrapping.Wrap;
            note.IsVisible = false;
            Button? arrow = null;
            if (!owner.readOnly && CellPicker.Supports(column))
            {
                var text = column.Date != DateKind.None ? Tr("Избери от календара") : Tr("Избери от списъка");
                arrow = Ui.IconButton(Ui.Icons.Down, text, 10);
                ToolTip.SetTip(arrow, text + " · F4");
                arrow.MinHeight = 22;
                arrow.Focusable = false;
                box.InnerRightContent = arrow;
            }
            var value = new StackPanel { Children = { box, note } };
            Grid.SetColumn(value, 1);
            var root = new Border
            {
                Padding = new Thickness(10, 2), Background = Brushes.Transparent,
                Child = new Grid
                {
                    ColumnDefinitions = { new ColumnDefinition(new GridLength(labels + 8)), new ColumnDefinition(GridLength.Star) },
                    Children = { label, value }
                }
            };
            var field = new Field { Column = index, Root = root, Label = label, Box = box, Note = note, Arrow = arrow };
            root.Tag = field;

            box.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty && !filling)
                    Write(field);
            };
            box.GotFocus += (_, _) =>
            {
                Sync();
                owner.SelectFromForm(index);
            };
            box.LostFocus += (_, _) =>
            {
                field.Written = default;
                Fill(field, otherRow: false);
            };
            label.PointerPressed += (_, _) => box.Focus();
            if (arrow is not null)
                arrow.Click += (_, _) =>
                {
                    box.Focus();
                    owner.OpenPicker(owner.current, box);
                };
            return field;
        }

        private static Field? FieldOf(object? source) =>
            (source as Visual)?.GetSelfAndVisualAncestors().OfType<Border>().Select(border => border.Tag).OfType<Field>().FirstOrDefault();

        /// <summary>Показва избрания ред, щом програмата се освободи. При задържана стрелка междинните редове се прескачат.</summary>
        public void Invalidate()
        {
            if (waiting || !Active)
                return;
            waiting = true;
            Dispatcher.UIThread.Post(() =>
            {
                waiting = false;
                Sync();
            }, DispatcherPriority.Background);
        }

        /// <summary>Вижда се в момента. Колоната вдясно я маха, когато показва друго.</summary>
        public bool Active => IsVisible && Parent is not null;

        public void Sync()
        {
            if (!Active)
                return;
            var index = owner.current.Row;
            var now = index >= 0 && index < owner.pageRows.Count ? owner.pageRows[index] : null;
            var otherRow = now != row;
            row = now;
            title.Text = now is null ? Tr("Няма избран ред") : now.IsNew ? Tr("Нов ред")
                : Tr($"Ред {owner.liveOffset + owner.pageIndex * owner.pageSize + index + 1}");
            mark.Text = now is { Deleted: true } ? Tr("За изтриване") : now is { IsDirty: true } ? Tr("Незаписан") : "";
            previousRow.IsEnabled = now is not null && index > 0;
            nextRow.IsEnabled = now is not null && index < owner.pageRows.Count - 1;
            foreach (var field in fields)
                Fill(field, otherRow);

            var column = now is null ? -1 : owner.current.Column;
            if (column == marked)
                return;
            if (marked >= 0)
                fields[marked].Label.ClearValue(TextBlock.ForegroundProperty);
            marked = column;
            if (column < 0)
                return;
            fields[column].Label.Use(TextBlock.ForegroundProperty, Ui.Accent);
            if (!IsKeyboardFocusWithin)
                fields[column].Root.BringIntoView();
        }

        private void Fill(Field field, bool otherRow)
        {
            var column = owner.table.Columns[field.Column];
            var value = row?.Value(field.Column);
            var changed = row?.Changes.ContainsKey(field.Column) == true;
            var tooLong = value?.Length > LongText;
            field.Editable = row is not null && !tooLong && owner.CanEdit(owner.current with { Column = field.Column });

            filling = true;
            try
            {
                if (otherRow)
                {
                    field.Written = default;
                    // Ctrl+Z не бива да върне в този ред текст от предишния.
                    field.Box.IsUndoEnabled = false;
                }
                if (!(field.Written.Typed && field.Written.Value == value && field.Box.IsFocused))
                {
                    var text = row is null ? "" : tooLong ? value![..LongText] + "…" : owner.Shown(row, field.Column) ?? "";
                    field.Box.AcceptsReturn = column.Multiline && !column.Short || text.Contains('\n');
                    if (field.Box.Text != text)
                        field.Box.Text = text;
                }
                if (otherRow)
                    field.Box.IsUndoEnabled = true;
            }
            finally
            {
                filling = false;
            }

            var placeholder = row is null ? "" : row.IsNew && !changed ? "—" : value is null ? "NULL" : "\"\"";
            if (field.Box.PlaceholderText != placeholder)
                field.Box.PlaceholderText = placeholder;
            field.Box.IsReadOnly = !field.Editable;
            // Само за четене всяко поле може да се копира, а при запис Tab минава направо през тези за попълване.
            var reachable = field.Editable || tooLong || owner.readOnly;
            field.Box.IsTabStop = reachable;
            field.Box.Opacity = reachable ? 1 : 0.65;
            if (field.Arrow is { } arrow)
                arrow.IsVisible = field.Editable;
            field.Label.FontWeight = changed ? FontWeight.Bold : FontWeight.Normal;
            field.Root.Background = row is { Deleted: true } ? Removed : changed ? Changed : Brushes.Transparent;
            var note = tooLong ? owner.readOnly ? Tr($"Показани са първите {LongText:N0} знака от {value!.Length:N0}.")
                    : Tr($"Показани са първите {LongText:N0} знака от {value!.Length:N0}. F4 отваря целия текст.")
                : owner.Shortened && value?.Length >= CopyAs.ShownLength ? Tr("Текстът може да е съкратен. Целият се вижда при разрешен запис.") : "";
            if (field.Note.Text != note)
                field.Note.Text = note;
            field.Note.IsVisible = note.Length > 0;
        }

        private void Write(Field field)
        {
            if (row is null || !field.Editable || owner.saving)
            {
                field.Written = default;
                Fill(field, otherRow: false);
                return;
            }
            var column = owner.table.Columns[field.Column];
            var text = field.Box.Text ?? "";
            if (text.Length == 0 && row.IsNew)
                // Празното поле в нов ред остава на базата, която слага стойността си по подразбиране.
                row.Changes.Remove(field.Column);
            else
                // Изтритото число или дата е NULL. Текст, който е бил NULL, пак става NULL, а не празен.
                row.Set(field.Column, text.Length == 0 && column.Nullable &&
                    (column.Numeric || column.Date != DateKind.None || row.Values[field.Column] is null) ? null
                    : column.Numeric ? NumberText.Normalize(text) : text);
            field.Written = (true, row.Value(field.Column));
            owner.ChangedInForm();
        }

        /// <summary>Слага готова стойност, все едно е избрана от списък.</summary>
        private void Put(Field field, string? value)
        {
            if (row is null || !field.Editable || owner.saving)
                return;
            field.Written = default;
            row.Set(field.Column, value);
            owner.ChangedInForm();
            Sync();
            field.Box.CaretIndex = field.Box.Text?.Length ?? 0;
        }

        private void Restore(Field field)
        {
            if (row is null || owner.saving)
                return;
            field.Written = default;
            row.Changes.Remove(field.Column);
            owner.ChangedInForm();
            Sync();
            field.Box.SelectAll();
        }

        public void FocusField(int column)
        {
            Sync();
            var field = column < fields.Length && fields[column].Root.IsVisible ? fields[column] : fields.FirstOrDefault(field => field.Root.IsVisible);
            if (field is null)
                search.Focus();
            else
                Enter(field);
        }

        private static void Enter(Field field)
        {
            field.Box.Focus();
            field.Root.BringIntoView();
            // Писането заменя кратката стойност, както в клетка, но не и дълъг текст.
            if (field.Box.AcceptsReturn)
                field.Box.ClearSelection();
            else
                field.Box.SelectAll();
        }

        private bool EnterNext(int after)
        {
            var next = fields.Skip(after + 1).FirstOrDefault(field => field.Root.IsVisible && (field.Editable || owner.readOnly));
            if (next is null)
                return false;
            Enter(next);
            return true;
        }

        private async void OnKey(object? sender, KeyEventArgs e)
        {
            // Клавишите в календара, списъка и менюто са само за тях.
            if (owner.picking)
                return;
            if (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                if (!owner.saving)
                    owner.ShowForm(false);
                return;
            }
            if ((e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not { } box)
                return;
            if (owner.saving)
            {
                e.Handled = true;
                return;
            }
            var plain = e.KeyModifiers == KeyModifiers.None;
            var control = e.KeyModifiers == KeyModifiers.Control;
            if (control && e.Key is (Key.Up or Key.Down))
            {
                e.Handled = true;
                await owner.MoveRowAsync(e.Key == Key.Up ? -1 : 1);
                return;
            }
            if (box == search)
            {
                if (e.Key == Key.Enter && plain)
                    e.Handled = EnterNext(-1);
                else if (e.Key == Key.Escape && plain)
                {
                    e.Handled = true;
                    if (string.IsNullOrEmpty(search.Text))
                        owner.FocusGrid();
                    else
                        search.Text = "";
                }
                return;
            }
            if (FieldOf(box) is not { } field)
                return;
            switch (e.Key)
            {
                case Key.Enter when control || plain && !(field.Box.AcceptsReturn && field.Editable):
                    e.Handled = true;
                    if (EnterNext(field.Column) || owner.readOnly)
                        break;
                    if (owner.Collecting)
                        await owner.MoveRowAsync(1);
                    else
                        await owner.SaveCommand();
                    break;
                case Key.F4 when plain && field.Arrow is not null && field.Editable:
                    e.Handled = true;
                    owner.OpenPicker(owner.current, field.Box);
                    break;
                case Key.F4 when plain && field.Arrow is null && !owner.table.Columns[field.Column].Numeric && owner.CanEdit(owner.current):
                    e.Handled = true;
                    owner.OpenLongEditor();
                    break;
                case Key.Escape when plain:
                    e.Handled = true;
                    if (field.Editable && row?.Changes.ContainsKey(field.Column) == true)
                        Restore(field);
                    else
                        owner.FocusGrid();
                    break;
            }
        }

        private IEnumerable<Control> MenuItems(Field field)
        {
            var column = owner.table.Columns[field.Column];
            var box = field.Box;
            var selected = box.SelectionStart != box.SelectionEnd;
            yield return Item(Tr("Изрежи"), field.Editable && selected, box.Cut, new KeyGesture(Key.X, KeyModifiers.Control));
            yield return Item(Tr("Копирай"), selected, box.Copy, new KeyGesture(Key.C, KeyModifiers.Control));
            yield return Item(Tr("Постави"), field.Editable, box.Paste, new KeyGesture(Key.V, KeyModifiers.Control));
            if (owner.readOnly)
                yield break;
            var text = field.Editable && column is { Numeric: false, Date: DateKind.None, Choices: null };
            var dated = field.Editable && column.Date != DateKind.None && !owner.IsNumberDate(row!, field.Column);
            yield return new Separator();
            yield return Item(Tr("Задай NULL"), field.Editable && column.Nullable, () => Put(field, null));
            yield return Item(Tr("Празен текст"), text, () => Put(field, ""));
            yield return Item(Tr("Нов UUID"), text, () => Put(field, Guid.NewGuid().ToString()));
            yield return Item(column.Date == DateKind.Date ? Tr("Текуща дата") : Tr("Текуща дата и час"), text || dated,
                () => Put(field, DateText.Now(dated ? column.Date : DateKind.Moment, dated ? row!.Value(field.Column) : null)));
            yield return new Separator();
            yield return Item(Tr("Върни стойността"), row!.Changes.ContainsKey(field.Column) && !row.Deleted, () => Restore(field),
                new KeyGesture(Key.Escape));

            static MenuItem Item(string label, bool enabled, Action run, KeyGesture? keys = null)
            {
                var item = new MenuItem { Header = label, IsEnabled = enabled, InputGesture = keys };
                item.Click += (_, _) => run();
                return item;
            }
        }

        private static readonly IBrush Changed = new ImmutableSolidColorBrush(Color.FromArgb(56, 240, 180, 92));
        private static readonly IBrush Removed = new ImmutableSolidColorBrush(Color.FromArgb(64, 226, 84, 84));
    }
}
