using Avalonia;

namespace HandyDb.Tests;

public sealed class QuerySourceTests
{
    [Theory]
    [InlineData("select * from orders", "orders:*")]
    [InlineData("SELECT o.id, o.Total AS sum, name n FROM shop.orders AS o WHERE id IN (SELECT id FROM x JOIN y ON 1 = 1) ORDER BY 1 LIMIT 5;", "orders:id,Total,name")]
    [InlineData("SELECT id, price * 2, UPPER(name) AS name, x.id, NOW(), current_date FROM orders", "orders:id,?,?,?,?,?")]
    [InlineData("SELECT id, *, `group` FROM `my orders`", "my orders:id,*,group")]
    public void ReadsOneTable(string sql, string expected) => Assert.Equal(expected, Describe(sql, SqlDialect.MySql));

    [Fact]
    public void ReadsWhatEachDatabaseAdds()
    {
        Assert.Equal("orders:id,?", Describe("SELECT id, a IS DISTINCT FROM b FROM ONLY public.orders o", SqlDialect.Postgres));
        Assert.Equal("orders:?,?", Describe("SELECT id::text, name ISNULL FROM orders", SqlDialect.Postgres));
        Assert.Equal("orders:id,?", Describe("SELECT TOP (10) PERCENT id, n = name FROM dbo.orders o WITH (NOLOCK) WHERE id > 1", SqlDialect.SqlServer));
        Assert.Equal("ORDERS:id", Describe("SELECT FIRST 5 SKIP (2) id FROM ORDERS ROWS 3", SqlDialect.Firebird));
    }

    [Theory]
    [InlineData("SELECT DISTINCT id FROM orders")]
    [InlineData("SELECT id FROM orders, items")]
    [InlineData("SELECT id FROM orders o LEFT JOIN items i ON i.id = o.id")]
    [InlineData("SELECT id FROM (SELECT id FROM orders) o")]
    [InlineData("SELECT id FROM orders GROUP BY id")]
    [InlineData("SELECT id FROM orders WHERE id = 1 UNION SELECT id FROM items")]
    [InlineData("SELECT id FROM orders FOR SYSTEM_TIME AS OF '2024-01-01'")]
    [InlineData("WITH orders AS (SELECT 1 id) SELECT id FROM orders")]
    [InlineData("SHOW TABLES")]
    [InlineData("SELECT 1")]
    public void RefusesEverythingElse(string sql) => Assert.Null(QuerySource.Read(sql, SqlDialect.MySql));

    [Fact]
    public void The_monitor_with_most_of_the_title_bar_determines_the_restored_size()
    {
        (PixelRect, double)[] screens = [(new(0, 0, 3840, 2080), 2), (new(3840, 0, 2560, 1400), 1.25)];
        var saved = new WindowPlace(3720, 50, 1500, 1100, false);
        var expected = (3720, 50, 1500d, 1100d);
        Assert.Equal(expected, WindowPlace.Fit(saved, screens));
        Assert.Equal(expected, WindowPlace.Fit(saved, [screens[1], screens[0]]));
        Assert.Equal((3720, 50, 1500d, 1040d), WindowPlace.Fit(saved, screens[..1]));
    }

    [Fact]
    public void WindowReturnsOnlyToAScreenThatIsThere()
    {
        (PixelRect, double)[] screens = [(new(0, 0, 1920, 1040), 1), (new(1920, 0, 2560, 1400), 1.25)];
        Assert.Equal((2000, 50, 1200d, 700d), WindowPlace.Fit(new(2000, 50, 1200, 700, false), screens));
        Assert.Null(WindowPlace.Fit(new(2000, 50, 1200, 700, false), screens[..1]));
        Assert.Equal((-8, -8, 1920d, 1040d), WindowPlace.Fit(new(-8, -8, 3000, 2000, true), screens[..1]));
    }

    private static string? Describe(string sql, SqlDialect dialect) => QuerySource.Read(sql, dialect) is { } source
        ? source.Table.Text + ":" + string.Join(",", source.Columns.Select(column => column.Star ? "*" : column.Name?.Text ?? "?")) : null;
}
