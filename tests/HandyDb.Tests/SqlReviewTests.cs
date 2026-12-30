namespace HandyDb.Tests;

public sealed class SqlReviewTests
{
    [Fact]
    public void Statistics_is_also_a_table_name()
    {
        foreach (var dialect in new[] { SqlDialect.Postgres, SqlDialect.Sqlite, SqlDialect.MySql })
        {
            Assert.Equal([1], SqlScript.Plan("UPDATE statistics SET total = 0", dialect).WithoutWhere);
            Assert.Empty(SqlScript.Plan("UPDATE statistics SET total = 0 WHERE id = 1", dialect).WithoutWhere);
        }
        Assert.Empty(SqlScript.Plan("UPDATE STATISTICS dbo.t", SqlDialect.SqlServer).WithoutWhere);
    }

    [Theory]
    [InlineData("GRANT UPDATE, DELETE ON dbo.a TO analyst; DELETE FROM dbo.b")]
    [InlineData("DENY UPDATE ON dbo.a TO analyst; UPDATE dbo.b SET amount = 0")]
    [InlineData("REVOKE DELETE ON dbo.a FROM analyst\nDELETE FROM dbo.b")]
    public void Sql_server_permissions_do_not_hide_a_second_statement(string sql)
    {
        Assert.Equal([1], SqlScript.Plan(sql, SqlDialect.SqlServer).WithoutWhere);
        Assert.Empty(SqlScript.Plan(sql + " WHERE id = 7", SqlDialect.SqlServer).WithoutWhere);
    }

    [Fact]
    public void Go_only_splits_a_line_of_its_own()
    {
        const string sql = "SELECT 1\r GO -- first\rSELECT 2\rgo\rSELECT 3";
        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT 3"], ReadOnlySql.SplitSqlServer(sql));
        Assert.Equal(3, SqlScript.Split(sql, SqlDialect.SqlServer).Count);
        Assert.Single(SqlScript.Split("go_label: SELECT 1 AS go", SqlDialect.SqlServer));
    }

    private sealed class StopAfterFirst(CancellationTokenSource source) : List<SqlStepResult>, IProgress<SqlStepResult>
    {
        public void Report(SqlStepResult value)
        {
            Add(value);
            source.Cancel();
        }
    }

    [Fact]
    public async Task Cancelling_between_statements_does_not_assign_results_to_the_next_one()
    {
        var path = Path.GetTempFileName();
        var db = new SqliteBrowser("test", path, true);
        try
        {
            using var stop = new CancellationTokenSource();
            var progress = new StopAfterFirst(stop);
            var plan = SqlScript.Plan("SELECT 1; SELECT 2", db.Dialect);
            var run = await db.ExecuteAsync("main", plan, progress, stop.Token);
            Assert.True(run.Cancelled);
            Assert.Equal([1, 2], progress.Select(step => step.Number));
            Assert.Single(progress[0].Results);
            Assert.Empty(progress[1].Results);
            Assert.NotNull(progress[1].Error);
            Assert.False(run.Touched);
        }
        finally
        {
            db.Disconnect();
            File.Delete(path);
        }
    }
}
