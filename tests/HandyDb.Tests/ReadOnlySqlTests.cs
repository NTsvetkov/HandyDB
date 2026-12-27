namespace HandyDb.Tests;

public sealed class ReadOnlySqlTests
{
    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("  \r\n\tselect 1 ;  ")]
    [InlineData("SELECT * FROM t WHERE note = 'DELETE; -- INTO'")]
    [InlineData("SELECT `for`, \"into\" FROM t")]
    [InlineData("SELECT 'it''s; INTO'")]
    [InlineData("SELECT information, format_id FROM t")]
    [InlineData("SELECT 5 - -3")]
    [InlineData("SELECT име FROM станции")]
    [InlineData(@"SELECT '\'")]
    [InlineData("SHOW CREATE PROCEDURE p")]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x")]
    public void Accepts_a_single_select(string sql) => ReadOnlySql.Validate(sql);

    [Theory]
    [InlineData("")]
    [InlineData("DELETE FROM t")]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("INSERT INTO t VALUES (1)")]
    [InlineData("DROP TABLE t")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM t")]
    [InlineData("SELECTED")]
    [InlineData("SELECT 1; DELETE FROM t")]
    [InlineData("SELECT 1;;")]
    [InlineData("SELECT * INTO OUTFILE '/tmp/x' FROM t")]
    [InlineData("SELECT * FROM t FOR UPDATE")]
    [InlineData("SELECT * FROM t LOCK IN SHARE MODE")]
    [InlineData("SELECT * FROM t PROCEDURE ANALYSE()")]
    [InlineData("SELECT @a := 1")]
    [InlineData("SELECT 1 -- коментар")]
    [InlineData("SELECT 1 # коментар")]
    [InlineData("SELECT /*! 1 INTO */ 1")]
    [InlineData("/* x */ SELECT 1")]
    [InlineData("SELECT 'незатворен")]
    [InlineData(@"SELECT '\' INTO OUTFILE '/tmp/x'")]
    public void Rejects_everything_else(string sql) =>
        Assert.Throws<InvalidOperationException>(() => ReadOnlySql.Validate(sql));

    [Fact]
    public void Splits_only_on_semicolons_outside_quotes() =>
        Assert.Equal(["SELECT ';'", "SELECT `a;b`", "SELECT 3"],
            ReadOnlySql.SplitBatch("SELECT ';';\n SELECT `a;b`;; SELECT 3;"));

    [Fact]
    public void Empty_batch_has_no_statements() => Assert.Empty(ReadOnlySql.SplitBatch(" ;\n; "));

    [Fact]
    public void Batch_is_limited()
    {
        var atLimit = string.Concat(Enumerable.Repeat("SELECT 1;", ReadOnlySql.BatchLimit));
        Assert.Equal(ReadOnlySql.BatchLimit, ReadOnlySql.SplitBatch(atLimit).Count);
        Assert.Throws<InvalidOperationException>(() => ReadOnlySql.SplitBatch(atLimit + "SELECT 1"));
    }

    [Fact]
    public void Comments_are_removed_but_not_the_running_ones()
    {
        Assert.Equal(["SELECT 1", "SELECT 2"], ReadOnlySql.SplitBatch("# едно; две\nSELECT 1; -- край\nSELECT 2"));
        Assert.Equal("SELECT 1         ", ReadOnlySql.ForMySql("SELECT 1 /* a; */"));
        Assert.Equal("SELECT '-- a'", ReadOnlySql.ForMySql("SELECT '-- a'"));
        foreach (var sql in new[] { "SELECT 1 /*!50000 INTO OUTFILE '/tmp/x' */", "SELECT 1 /*M! + 1 */", "/* x */ DELETE FROM t", "SELECT 1 --\u0001 x" })
            Assert.Throws<InvalidOperationException>(() => ReadOnlySql.ForMySql(sql));
    }
}
