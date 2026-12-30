namespace HandyDb.Tests;

public sealed class EditorValueTests
{
    [Fact]
    public void Saving_an_older_draft_cannot_close_a_tab_with_newer_edits()
    {
        var document = new AvaloniaEdit.Document.TextDocument("SELECT 1");
        document.UndoStack.MarkAsOriginalFile();
        document.Insert(document.TextLength, "0");
        var writing = document.Text;
        // Докато дискът пише, Ctrl+Z връща текста от предишния запис.
        document.UndoStack.Undo();
        Assert.True(document.UndoStack.IsOriginalFile);
        Assert.False(SqlQueryView.FinishFileSave(document, writing));
        Assert.False(document.UndoStack.IsOriginalFile);
        Assert.Equal("SELECT 1", document.Text);
        Assert.True(SqlQueryView.FinishFileSave(document, document.Text));
        Assert.True(document.UndoStack.IsOriginalFile);
    }

    [Fact]
    public void Leaving_an_untouched_field_preserves_null_empty_and_default()
    {
        var column = new Column("note", Default: "draft");
        var stored = new DemoRow([null, ""]);
        TableEditor.ApplyText(stored, 0, column, "");
        TableEditor.ApplyText(stored, 1, column, "");
        Assert.False(stored.IsDirty);

        var added = new DemoRow([null, null, null], isNew: true);
        added.Set(1, null);
        added.Set(2, "");
        for (var index = 0; index < 3; index++)
            TableEditor.ApplyText(added, index, column, "");
        Assert.False(added.Changes.ContainsKey(0));
        Assert.Null(added.Changes[1]);
        Assert.Equal("", added.Changes[2]);

        // SQLite допуска и текст в колона с числова склонност.
        var literal = new DemoRow(["12,5"]);
        TableEditor.ApplyText(literal, 0, new Column("amount", Numeric: true), "12,5", separator: ",");
        Assert.False(literal.IsDirty);
    }

    [Fact]
    public void Erasing_typed_text_restores_default_or_original_null()
    {
        var column = new Column("note", Default: "draft");
        var added = new DemoRow([null], isNew: true);
        var stored = new DemoRow([null]);
        foreach (var row in new[] { added, stored })
        {
            TableEditor.ApplyText(row, 0, column, "new");
            Assert.Equal("new", row.Changes[0]);
            TableEditor.ApplyText(row, 0, column, "");
            Assert.Empty(row.Changes);
        }
    }

    [Fact]
    public void Clearing_existing_text_differs_from_clearing_a_number_or_date()
    {
        var row = new DemoRow(["before", "12.5", "2026-01-02"]);
        var amount = new Column("amount", Numeric: true);
        TableEditor.ApplyText(row, 1, amount, "12,5", separator: ",");
        Assert.False(row.IsDirty);

        TableEditor.ApplyText(row, 0, new Column("note"), "");
        TableEditor.ApplyText(row, 1, amount, "");
        TableEditor.ApplyText(row, 2, new Column("day") { Date = DateKind.Date }, "");
        Assert.Equal("", row.Changes[0]);
        Assert.Null(row.Changes[1]);
        Assert.Null(row.Changes[2]);
    }
}
