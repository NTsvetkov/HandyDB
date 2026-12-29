namespace HandyDb.Tests;

public sealed class QueryLogTests
{
    [Theory]
    [InlineData("SELECT * FROM t WHERE a = 'x'", "SELECT * FROM t WHERE a = 'x'")]
    [InlineData("CREATE ROLE a PASSWORD 'тайна'", "CREATE ROLE a PASSWORD '•••'")]
    [InlineData("ALTER USER a WITH PASSWORD $$тайна$$; -- тайна", "ALTER USER a WITH PASSWORD '•••'; •••")]
    [InlineData("ALTER USER a PASSWORD 'тай''на", "ALTER USER a PASSWORD '•••'")]
    [InlineData("SELECT 'postgres://me:тайна@host/db'", "SELECT '•••'")]
    [InlineData("SELECT 'https://example.com/a'", "SELECT 'https://example.com/a'")]
    public void HidesPasswords(string sql, string shown) => Assert.Equal(shown, QueryLog.Safe(sql, SqlDialect.Postgres));

    [Fact]
    public void HidesPasswordsInOtherDialects()
    {
        Assert.DoesNotContain("тайна", QueryLog.Safe("CREATE USER 'a'@'%' IDENTIFIED BY \"тайна\"", SqlDialect.MySql));
        Assert.DoesNotContain("0x1234", QueryLog.Safe("CREATE LOGIN a WITH PASSWORD = 0x1234 HASHED", SqlDialect.SqlServer));
        Assert.Equal("EXEC sys. sp_setapprole •••", QueryLog.Safe("EXEC sys.sp_setapprole 'роля', 'тайна'", SqlDialect.SqlServer));
        Assert.DoesNotContain("тайна", QueryLog.Safe("SELECT * FROM OPENROWSET('MSOLEDBSQL', 'сървър';'аз';'тайна', 'SELECT 1')", SqlDialect.SqlServer));
        Assert.True(SqlScript.HasPassword("EXEC [sp_setapprole] роля, тайна", SqlDialect.SqlServer));
        Assert.False(SqlScript.HasPassword("SELECT * FROM OPENROWSET(BULK 'a.csv', SINGLE_CLOB) t", SqlDialect.SqlServer));
        // Низът е по-дълъг от записваното и остава незатворен.
        Assert.DoesNotContain("aaa", QueryLog.Safe($"CREATE ROLE a PASSWORD '{new string('a', 30_000)}'", SqlDialect.Postgres));
    }

    [Theory]
    [InlineData("CONSTRAINT \"fk\" FOREIGN KEY (a, \"b c\") REFERENCES \"public\".orders(id, \"x,y\") ON UPDATE CASCADE ON DELETE SET NULL (a) DEFERRABLE INITIALLY DEFERRED",
        "a, b c|public.orders|id, x,y|SET NULL (a)|CASCADE|DEFERRABLE INITIALLY DEFERRED")]
    [InlineData("CONSTRAINT `f` FOREIGN KEY (`a`) REFERENCES `t` (`id`) ON DELETE NO ACTION", "a|t|id|NO ACTION|NO ACTION|")]
    [InlineData("CONSTRAINT [f] FOREIGN KEY ([a]) REFERENCES [dbo].[t] ([id]) ON DELETE CASCADE", "a|dbo.t|id|CASCADE|NO ACTION|")]
    [InlineData("parent REFERENCES t", "parent|t||NO ACTION|NO ACTION|")]
    [InlineData("parent CONSTRAINT x REFERENCES t(id) ON DELETE SET DEFAULT", "parent|t|id|SET DEFAULT|NO ACTION|")]
    public void SplitsForeignKeys(string definition, string expected)
    {
        var key = ConstraintText.Foreign(definition)!;
        Assert.Equal(expected, string.Join('|', key.Columns, key.Table, key.References, key.OnDelete, key.OnUpdate, key.Rest));
    }

    [Fact]
    public void SplitsChecks()
    {
        Assert.Equal(("c sum", "CHECK ((c = (a + b)))"), ConstraintText.Name("CONSTRAINT \"c sum\" CHECK ((c = (a + b)))"));
        Assert.Equal(("", "CHECK (a > 0)"), ConstraintText.Name("CHECK (a > 0)"));
    }
}
