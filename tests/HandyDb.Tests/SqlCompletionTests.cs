namespace HandyDb.Tests;

public sealed class SqlCompletionTests
{
    // „|“ отбелязва курсора.
    [Theory]
    [InlineData("select * from re|", "readings", "SELECT")]
    [InlineData("select r.| from readings r", "station", "FROM")]
    [InlineData("select st| from readings", "station", "stations")]
    [InlineData("select | from readings r join stations s on s.id = r.id", "r.id", "id")]
    [InlineData("select * from readings, s|", "stations", "station")]
    [InlineData("select * from readings r wh|", "WHERE", "station")]
    [InlineData("select 1; select * from stations where `rank`=1 or r|", "`rank`", "station")]
    [InlineData("select 'fr|'", null, "FROM")]
    [InlineData("select 1 -- fr|", null, "FROM")]
    public void SuggestsByPosition(string text, string? expected, string unexpected)
    {
        SqlTableInfo[] tables =
        [
            new("readings", [("id", "int"), ("station", "varchar")]),
            new("stations", [("id", "int"), ("rank", "int")])
        ];
        var caret = text.IndexOf('|');
        var inserts = SqlCompletion.Suggest(text.Remove(caret, 1), caret, "demo", ["demo"], _ => tables, out _)
            .Select(item => item.Insert).ToArray();
        if (expected is null)
            Assert.Empty(inserts);
        else
            Assert.Contains(expected, inserts);
        Assert.DoesNotContain(unexpected, inserts);
    }
}
