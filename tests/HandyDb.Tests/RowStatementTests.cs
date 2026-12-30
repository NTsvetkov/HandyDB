namespace HandyDb.Tests;

public sealed class RowStatementTests
{
    [Theory]
    [InlineData("`@new0`", false)]
    [InlineData("\"a\"\"@new0\"", false)]
    [InlineData("[a]]@new0]", true)]
    public void The_preview_only_substitutes_parameter_tokens(string name, bool unicode)
    {
        var statement = new SqlStatement($"UPDATE {name} SET {name} = @new0 WHERE {name} = 'a''@new0'",
            new Dictionary<string, object?> { ["@new0"] = "b'@new0" }) { UnicodePrefix = unicode };
        var literal = unicode ? "N'b''@new0'" : "'b''@new0'";
        Assert.Equal($"UPDATE {name} SET {name} = {literal} WHERE {name} = 'a''@new0';", statement.Render());
    }
}
