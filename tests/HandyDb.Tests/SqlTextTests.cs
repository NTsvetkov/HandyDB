namespace HandyDb.Tests;

public sealed class SqlTextTests
{
    [Fact]
    public void FormatChangesOnlyLayoutAndKeywordCase()
    {
        const string sql = "select s.name, count(*) as n, 'a  from b' x from `my table` s left join m on m.id = s.id and m.v between 1 and 5 " +
            "where s.t > -3.5 and s.id in (select id from z where y = 1) group by s.name order by n desc limit 10; select 1";
        const string expected = """
            SELECT
                s.name,
                count(*) AS n,
                'a  from b' x
            FROM `my table` s
            LEFT JOIN m ON m.id = s.id
                AND m.v BETWEEN 1 AND 5
            WHERE s.t > -3.5
                AND s.id IN (
                    SELECT id
                    FROM z
                    WHERE y = 1
                )
            GROUP BY s.name
            ORDER BY n DESC
            LIMIT 10;

            SELECT 1
            """;
        var formatted = SqlText.Format(sql);
        Assert.Equal(expected.ReplaceLineEndings("\n"), formatted);
        Assert.Equal(formatted, SqlText.Format(formatted!));
    }

    [Theory]
    [InlineData("select 'незатворен")]
    [InlineData("select (1")]
    [InlineData("select 1)")]
    public void FormatLeavesBrokenSqlAlone(string sql) => Assert.Null(SqlText.Format(sql));

    [Theory]
    [InlineData("select case when a=1 and b=2 then 'x' end from t -- край\nwhere a<=-1 and b->>'$.k'='v'",
        "SELECT CASE WHEN a = 1 AND b = 2 THEN 'x' END\nFROM t -- край\nWHERE a <= -1\n    AND b ->> '$.k' = 'v'")]
    [InlineData("select x'41', t.`order`, 1.5e3 from t", "SELECT\n    x'41',\n    t.`order`,\n    1.5e3\nFROM t")]
    public void FormatKeepsTokens(string sql, string expected) => Assert.Equal(expected, SqlText.Format(sql));
}
