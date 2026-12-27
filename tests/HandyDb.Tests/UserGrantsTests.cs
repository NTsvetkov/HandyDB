namespace HandyDb.Tests;

public sealed class UserGrantsTests
{
    private static readonly UserServer Server = new(true, new Version(11, 4, 14), false, false,
        new[] { "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE", "DROP", "PROCESS", "CREATE USER", UserServer.GrantOption }.Select(name => (name, "")).ToArray(), ["mysql_native_password"]);

    private static UserDraft Draft(bool own, params string[] lines) =>
        new(new UserDetails(new SqlUser("web", "%"), UserGrants.Parse(lines, Server), null, "", new HashSet<string>()), Server, own);

    [Fact]
    public void Only_the_difference_becomes_statements_and_column_rights_survive()
    {
        var draft = Draft(false, "GRANT USAGE ON *.* TO `web`@`%` IDENTIFIED BY PASSWORD '*AB'", @"GRANT SELECT, DROP ON `my\_shop`.* TO `web`@`%`",
            "GRANT SELECT, SELECT (`a, ON b`), INSERT (`c`) ON `my_shop`.`x TO y` TO `web`@`%`");
        var (database, table) = (draft.AddDatabase("my_shop"), draft.AddTable("my_shop", "x TO y"));
        draft.Toggle(database, "DROP");
        draft.Toggle(database, "INSERT");
        draft.Toggle(table, "SELECT");
        draft.Password = "тайна";
        var plan = draft.Plan(2);

        Assert.Equal(
        [
            @"GRANT INSERT ON `my\_shop`.* TO 'web'@'%'",
            @"REVOKE DROP ON `my\_shop`.* FROM 'web'@'%'",
            "REVOKE SELECT ON `my_shop`.`x TO y` FROM 'web'@'%'",
            "GRANT SELECT (`a, ON b`) ON `my_shop`.`x TO y` TO 'web'@'%'",
            "ALTER USER 'web'@'%' IDENTIFIED BY '••••••'"
        ], plan.Statements.Select(statement => statement.Shown));
        Assert.EndsWith("BY 'тайна'", plan.Statements[^1].Sql);
        Assert.DoesNotContain("AB", UserGrants.Hide(draft.Original.Grants.Lines[0]));
    }

    [Fact]
    public void Underscore_in_an_old_grant_covers_similar_databases()
    {
        var draft = Draft(false, "GRANT SELECT ON `my_shop`.* TO `web`@`%`");
        Assert.Equal("my_shop", draft.AddDatabase("myxshop").Database);
        Assert.Equal(RightState.Inherited, draft.State(draft.AddTable("myxshop", "t"), "SELECT"));
        Assert.Equal(@"other\_one", draft.AddDatabase("other_one").Database);
    }

    [Fact]
    public void Connected_user_keeps_the_right_to_manage_users()
    {
        var draft = Draft(true, "GRANT ALL PRIVILEGES ON *.* TO `web`@`%` WITH GRANT OPTION");
        draft.Set(GrantScope.Server, []);
        Assert.Equal(["CREATE USER", UserServer.GrantOption, "SELECT"], draft.Rights[GrantScope.Server].Order(StringComparer.Ordinal));
        draft.Locked = true;
        Assert.Throws<InvalidOperationException>(() => draft.Plan(2));
    }
}
