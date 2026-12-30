using System.Text;
using System.Text.Json;

namespace HandyDb.Tests;

public sealed class HistoryAndEncodingTests
{
    [Theory]
    [InlineData("[{")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    public void Damaged_history_is_not_an_empty_history(string json)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, json);
            Assert.Throws<JsonException>(() => QueryHistory.Load(path));
            Assert.Equal(json, File.ReadAllText(path));
            File.WriteAllText(path, "[]");
            Assert.Empty(QueryHistory.Load(path));
            File.Delete(path);
            Assert.Empty(QueryHistory.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Tabs_can_detect_eviction_and_clear_after_a_successful_write()
    {
        var path = Path.GetTempFileName();
        try
        {
            var entries = Enumerable.Range(0, 501).Select(i => new HistoryEntry(DateTime.UtcNow, "test", "main", $"SELECT {i}", 1, false)).ToArray();
            QueryHistory.Save(path, [entries[^1]]);
            Assert.True(QueryHistory.Contains("SELECT 500"));
            QueryHistory.Save(path, QueryHistory.Newest(entries).ToArray());
            Assert.False(QueryHistory.Contains("SELECT 500"));
            Assert.True(QueryHistory.Contains("SELECT 0"));
            Assert.Equal(500, QueryHistory.Load(path).Count);
            QueryHistory.Save(path, []);
            Assert.False(QueryHistory.Contains("SELECT 0"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Credential_statements_are_kept_out_of_history()
    {
        Assert.True(SqlScript.HasPassword("CREATE LOGIN demo WITH PASSWORD = 0x1234 HASHED", SqlDialect.SqlServer));
        Assert.True(SqlScript.HasPassword("EXEC sp_addapprole 'reader', 'example'", SqlDialect.SqlServer));
        Assert.True(SqlScript.HasPassword("DO $$ BEGIN ALTER ROLE demo PASSWORD 'example'; END $$", SqlDialect.Postgres));
        Assert.True(SqlScript.HasPassword("SELECT 1 -- pwd=example", SqlDialect.Postgres));
        Assert.False(SqlScript.HasPassword("SELECT 0x1234 AS code", SqlDialect.SqlServer));
        Assert.False(SqlScript.HasPassword("SELECT 'password policy' AS label", SqlDialect.Postgres));
    }

    [Fact]
    public void Invalid_marked_text_is_not_silently_replaced()
    {
        Assert.Throws<InvalidOperationException>(() => SqlTextFile.Decode([0xef, 0xbb, 0xbf, 0xc3]));
        Assert.Throws<InvalidOperationException>(() => SqlTextFile.Decode([0xff, 0xfe, 0x41]));
        Assert.Throws<InvalidOperationException>(() => SqlTextFile.Decode([0xfe, 0xff, 0xd8, 0x00]));
        Assert.Throws<InvalidOperationException>(() => SqlTextFile.Encode("\ud800", new UTF8Encoding(false)));
        Assert.Throws<InvalidOperationException>(() => SqlTextFile.Encode("SELECT '\0'", Encoding.Unicode));
        Assert.Equal("�", SqlTextFile.Decode([0xef, 0xbb, 0xbf, 0xef, 0xbf, 0xbd]).Text);
    }
}
