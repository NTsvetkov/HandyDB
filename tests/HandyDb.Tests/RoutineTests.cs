namespace HandyDb.Tests;

public sealed class RoutineHeaderTests
{
    [Theory]
    [InlineData("CREATE DEFINER=`view`@`%` PROCEDURE `a``b`(IN x INT) BEGIN END", "Procedure", null, "a`b")]
    [InlineData("CREATE ALGORITHM=UNDEFINED DEFINER=current_user() SQL SECURITY DEFINER VIEW v AS SELECT 1", "View", null, "v")]
    [InlineData("-- бележка\nCREATE OR REPLACE FUNCTION Shop.\"F x\"() RETURNS int", "Function", "shop", "F x", "pg")]
    [InlineData("create or alter proc [dbo] . [Име]] 1] as select 1", "Procedure", "dbo", "Име] 1", "ms")]
    [InlineData("CREATE OR ALTER TRIGGER notes_number FOR notes", "Trigger", null, "NOTES_NUMBER", "fb")]
    [InlineData("CREATE TRIGGER IF NOT EXISTS t AFTER INSERT ON x BEGIN END", "Trigger", null, "t", "lite")]
    public void Finds_the_name(string sql, string kind, string? schema, string name, string dialect = "my")
    {
        var found = RoutineHeader.Parse(sql, Dialect(dialect))!;
        Assert.Equal((kind, schema, name), (found.Kind.ToString(), found.Schema, found.Name));
    }

    [Theory]
    [InlineData("DROP VIEW v")]
    [InlineData("CREATE TABLE view (id int)")]
    [InlineData("DELIMITER //")]
    [InlineData("CREATE PROCEDURE")]
    public void Refuses_other_statements(string sql) => Assert.Null(RoutineHeader.Parse(sql, SqlDialect.MySql));

    [Fact]
    public void Rewrites_only_the_start()
    {
        const string sql = "/* CREATE */ CREATE  PROC old AS EXEC old";
        Assert.Equal("/* CREATE */ ALTER  PROC [a].[new] AS EXEC old", RoutineHeader.Parse(sql, SqlDialect.SqlServer)!.Rewrite(sql, "ALTER", "[a].[new]"));
    }

    private static SqlDialect Dialect(string name) => name switch
    {
        "pg" => SqlDialect.Postgres, "ms" => SqlDialect.SqlServer, "fb" => SqlDialect.Firebird, "lite" => SqlDialect.Sqlite, _ => SqlDialect.MySql
    };
}

// Работи само с временните бази от compose.test.yaml.
[Trait("Category", "Database")]
// Един след друг: сменят структурата в една и съща база на SQL Server и иначе се заключват взаимно.
[Collection("SQL Server")]
public sealed class RoutineTests
{
    internal static async Task<(SqlBrowser Browser, string Schema)> OpenAsync(string kind)
    {
        switch (kind)
        {
            case "mariadb" or "mysql":
                return (new MySqlBrowser("Тест", "127.0.0.1", kind == "mysql" ? 33319u : 33318u, "root", "handy-test-root", true), "handy_edit_demo");
            case "firebird":
                return (new FirebirdBrowser("Тест", "127.0.0.1", 33325, "handy_editor", "handy-edit-demo", "/var/lib/firebird/data/handy_demo.fdb", allowWrites: true), "handy_demo.fdb");
            case "firebird25":
                var file = $"/firebird/data/routines_{Guid.NewGuid():N}.fdb";
                await FirebirdSql.Data.FirebirdClient.FbConnection.CreateDatabaseAsync(new FirebirdSql.Data.FirebirdClient.FbConnectionStringBuilder
                    { DataSource = "127.0.0.1", Port = 33326, Database = file, UserID = "SYSDBA", Password = "masterkey", Charset = "NONE" }.ConnectionString);
                return (new FirebirdBrowser("Тест", "127.0.0.1", 33326, "SYSDBA", "masterkey", file, allowWrites: true), Path.GetFileName(file));
            case "sqlite":
                var path = Path.Combine(Path.GetTempPath(), $"handy-{Guid.NewGuid():N}.db");
                await File.WriteAllBytesAsync(path, []);
                return (new SqliteBrowser("Тест", path, true), "main");
            default:
                SqlBrowser server = kind == "postgres" ? new PostgresBrowser("Тест", "127.0.0.1", 33321, "postgres", "handy-test-root", "handy_demo", true)
                    : new SqlServerBrowser("Тест", "127.0.0.1", 33323, "sa", "Handy-Test-Admin1", "handy_demo", allowWrites: true);
                var inside = (await server.DiscoverAsync()).Children!.Single(node => node.Label == "handy_demo").Database!;
                await inside.SchemaNodesAsync();
                return (inside, kind == "postgres" ? "public" : "dbo");
        }
    }

    [Fact]
    public async Task Shows_groups_and_code_in_the_tree()
    {
        var (browser, schema) = await OpenAsync("firebird");
        var nodes = (await browser.ContentsAsync(schema))(schema);
        Assert.Equal(["Изгледи", "Тригери", "Процедури"], nodes.Where(node => node.Group is not null).Select(node => node.Label));
        Assert.DoesNotContain(nodes, node => node.Label == "WARM");
        var routines = await browser.RoutinesAsync(schema);
        async Task<string> Code(string name) => (await browser.RoutineCodeAsync(routines.Single(routine => routine.Name == name))).Sql;
        Assert.StartsWith("CREATE OR ALTER PROCEDURE \"READINGS_OF\" (", await Code("READINGS_OF"));
        Assert.StartsWith("CREATE OR ALTER TRIGGER \"NOTES_NUMBER\" FOR \"NOTES\"\nACTIVE BEFORE INSERT POSITION 0\n", await Code("NOTES_NUMBER"));
        Assert.EndsWith("SELECT * FROM measurements WHERE temperature > 25", await Code("WARM"));
        foreach (var kind in new[] { "postgres", "sqlserver" })
        {
            (browser, schema) = await OpenAsync(kind);
            var view = (await browser.RoutinesAsync(schema)).Single(routine => routine.Name == "warm");
            Assert.Contains("temperature", (await browser.RoutineCodeAsync(view)).Sql);
        }
    }

    private sealed record Sample(string View, string Trigger, string Procedure, string Function);

    // Навсякъде в кода има 111, което промяната сменя с 222.
    private static Sample CodeFor(string kind) => kind switch
    {
        "mariadb" or "mysql" => new("CREATE VIEW rt_view AS SELECT id, 111 AS n FROM rt_items", "CREATE TRIGGER rt_trigger BEFORE INSERT ON rt_items FOR EACH ROW BEGIN SET NEW.n = 111; SET @a = 'x;y'; END;",
            "CREATE PROCEDURE rt_procedure(IN a INT, IN name VARCHAR(20), OUT total INT, INOUT twice DECIMAL(6,2)) BEGIN INSERT INTO rt_items (id, note) VALUES (a, name); SELECT id, note, 111 AS n FROM rt_items; SELECT 'две' AS second; SET total = a + 1, twice = twice * 2; END",
            "CREATE FUNCTION rt_function(a INT) RETURNS INT DETERMINISTIC RETURN a + 111"),
        "postgres" => new("CREATE VIEW rt_view AS SELECT id, 111 AS n FROM rt_items", "CREATE TRIGGER rt_trigger BEFORE INSERT ON rt_items FOR EACH ROW EXECUTE FUNCTION rt_fire('111')",
            "CREATE PROCEDURE rt_procedure(a int, name text, INOUT total int DEFAULT 5) LANGUAGE plpgsql AS $$ BEGIN INSERT INTO rt_items (id, note) VALUES (a, name); COMMIT; total := total + 111; END; $$",
            "CREATE FUNCTION rt_function(a int, b int DEFAULT 1) RETURNS TABLE (x int, y text) LANGUAGE sql AS $$ SELECT a + b + 111, 'ред' $$"),
        "sqlserver" => new("CREATE VIEW rt_view AS SELECT id, 111 AS n FROM rt_items", "CREATE TRIGGER rt_trigger ON rt_items AFTER INSERT AS UPDATE rt_items SET n = 111 WHERE id IN (SELECT id FROM inserted)",
            "-- бележка\nCREATE PROC rt_procedure @a int, @name nvarchar(20) = N'няма', @total int OUTPUT AS BEGIN INSERT INTO rt_items (id, note) VALUES (@a, @name); SELECT id, note, 111 AS n FROM rt_items; SELECT N'две' AS second; SET @total = @a + 1; RETURN 7; END",
            "CREATE FUNCTION rt_function(@a int) RETURNS int AS BEGIN RETURN @a + 111 END"),
        "sqlite" => new("CREATE VIEW rt_view AS SELECT id, 111 AS n FROM rt_items", "CREATE TRIGGER rt_trigger INSTEAD OF INSERT ON rt_view BEGIN INSERT INTO rt_items (id, n) VALUES (NEW.id, 111); END;", "", ""),
        _ => new("CREATE VIEW rt_view (id, n) AS SELECT id, 111 FROM rt_items", "CREATE TRIGGER rt_trigger FOR rt_items ACTIVE BEFORE INSERT POSITION 3 AS BEGIN NEW.n = 111; END",
            "CREATE PROCEDURE rt_procedure (a INTEGER, name VARCHAR(20) = 'няма') RETURNS (total INTEGER, said VARCHAR(20)) AS BEGIN INSERT INTO rt_items (id, note) VALUES (:a, :name); total = a + 111; said = name; END",
            kind == "firebird25" ? "" : "CREATE FUNCTION rt_function (a INTEGER) RETURNS INTEGER AS BEGIN RETURN a + 111; END")
    };

    private static async Task RunAsync(SqlBrowser browser, string schema, params string[] statements) =>
        await browser.RunRoutineAsync(new RoutinePlan(schema, RoutineKind.Procedure, "", null, null, statements), default);

    private static async Task<SqlRoutine> SaveAsync(SqlBrowser browser, string schema, RoutineKind kind, string sql, SqlRoutine? routine = null, RoutineCode? code = null)
    {
        var plan = await browser.PlanRoutineAsync(schema, kind, routine, code, sql);
        await browser.RunRoutineAsync(plan, default);
        return (await browser.FindRoutineAsync(plan))!;
    }

    [Theory]
    [InlineData("mariadb")]
    [InlineData("mysql")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("sqlite")]
    [InlineData("firebird")]
    [InlineData("firebird25")]
    public async Task Creates_changes_and_drops(string kind)
    {
        var (browser, schema) = await OpenAsync(kind);
        List<SqlRoutine> made = [];
        var old = browser.Dialect.IsSqlServer ? "nvarchar(20)" : "VARCHAR(20)";
        await RunAsync(browser, schema, $"CREATE TABLE rt_items (id INT NOT NULL PRIMARY KEY, note {old}, n INT)");
        try
        {
            if (kind == "postgres")
                await RunAsync(browser, schema, "CREATE FUNCTION rt_fire() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN NEW.n := TG_ARGV[0]::int; RETURN NEW; END $$");
            var sample = CodeFor(kind);
            foreach (var (what, sql) in new[] { (RoutineKind.View, sample.View), (RoutineKind.Trigger, sample.Trigger), (RoutineKind.Procedure, sample.Procedure), (RoutineKind.Function, sample.Function) })
            {
                if (sql.Length == 0)
                    continue;
                var routine = await SaveAsync(browser, schema, what, sql);
                made.Add(routine);
                if (kind == "postgres" && what == RoutineKind.Trigger)
                    await RunAsync(browser, schema, "ALTER TABLE rt_items DISABLE TRIGGER rt_trigger", "COMMENT ON TRIGGER rt_trigger ON rt_items IS 'О''Нийл'");
                if (kind == "sqlserver" && what == RoutineKind.Trigger)
                    await RunAsync(browser, schema, "DISABLE TRIGGER rt_trigger ON rt_items");
                if (kind == "mysql" && what == RoutineKind.Trigger)
                    await RunAsync(browser, schema, "CREATE TRIGGER rt_second BEFORE INSERT ON rt_items FOR EACH ROW SET NEW.n = NEW.n + 1");
                var code = await browser.RoutineCodeAsync(routine);
                Assert.Contains("111", code.Sql);
                Assert.Null(code.Blocked);

                // Грешен код не пипа стария.
                await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(browser, schema, what, code.Sql.Replace("111", "111 +* (") + " грешка(", routine, code));
                Assert.True(code.Same(await browser.RoutineCodeAsync(routine)));
                await Assert.ThrowsAsync<InvalidOperationException>(() => browser.PlanRoutineAsync(schema, what, routine, code, code.Sql.Replace("rt_", "zz_").Replace("RT_", "ZZ_")));
                await Assert.ThrowsAnyAsync<Exception>(() => SaveAsync(browser, schema, what, sql));

                routine = await SaveAsync(browser, schema, what, code.Sql.Replace("111", "222"), routine, code);
                var changed = await browser.RoutineCodeAsync(routine);
                Assert.Equal(code.Sql.Replace("111", "222").Replace("`", ""), changed.Sql.Replace("`", ""));
                Assert.Equal(code.After, changed.After);
                Assert.Equal(code.Before, changed.Before);
                Assert.Equal(kind is "postgres" ? 2 : kind == "sqlserver" ? 1 : 0, what == RoutineKind.Trigger ? changed.After.Count : kind is "postgres" ? 2 : kind == "sqlserver" ? 1 : 0);
                if (kind == "mysql" && what == RoutineKind.Trigger)
                    Assert.Contains("PRECEDES `rt_second`", changed.Sql);
                // Прегледан стар код вече не може да се запише.
                await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(browser, schema, what, code.Sql, routine, code));
            }
            if (kind != "sqlite")
                await CallAsync(kind, browser, made);
            if (kind == "sqlite")
            {
                var view = made[0];
                var code = await browser.RoutineCodeAsync(view);
                Assert.Single(code.After);
                await SaveAsync(browser, schema, RoutineKind.View, code.Sql.Replace("222", "333"), view, code);
                Assert.Equal(2, (await browser.RoutinesAsync(schema)).Count);
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await SaveAsync(browser, schema, RoutineKind.View, "CREATE VIEW rt_view AS SELECT * FROM няма", view, await browser.RoutineCodeAsync(view)));
            }
            if (kind == "postgres")
            {
                var code = await browser.RoutineCodeAsync(made[3]);
                await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(browser, schema, RoutineKind.Function, code.Sql.Replace("a integer", "a bigint"), made[3], code));
            }
        }
        finally
        {
            made.Reverse();
            foreach (var routine in made)
                await browser.RunRoutineAsync(browser.PlanDropRoutine(routine, await browser.RoutineCodeAsync(routine)), default);
            Assert.DoesNotContain(await browser.RoutinesAsync(schema), routine => routine.Name.StartsWith("rt_view", StringComparison.OrdinalIgnoreCase) || routine.Name.StartsWith("handy_check", StringComparison.Ordinal));
            await RunAsync(browser, schema, "DROP TABLE rt_items");
            if (kind == "postgres")
                await RunAsync(browser, schema, "DROP FUNCTION rt_fire()");
        }
    }

    private static async Task CallAsync(string kind, SqlBrowser browser, List<SqlRoutine> made)
    {
        async Task<IReadOnlyList<SqlQueryResult>> Run(SqlRoutine routine, params string?[] values)
        {
            var info = await browser.CallInfoAsync(routine);
            Assert.Equal(info.Parameters.Count, values.Length);
            // „-“ е стойността по подразбиране.
            var statements = browser.CallStatements(routine, info, info.Parameters.Select((parameter, index) => new RoutineArgument(parameter, values[index], values[index] == "-")).ToArray());
            return (await browser.CallAsync(routine, statements, default)).Results;
        }
        var procedure = made.Single(routine => routine.Kind == RoutineKind.Procedure);
        const string name = "О'Нийл \\ @x";
        var found = kind switch
        {
            "mariadb" or "mysql" => await Run(procedure, "7", name, null, "1.25"),
            "postgres" => await Run(procedure, "7", name, "-"),
            "sqlserver" => await Run(procedure, "7", name, null),
            _ => await Run(procedure, "7", name)
        };
        switch (kind)
        {
            case "mariadb" or "mysql":
                Assert.Equal([["7", name, "222"]], found[0].Rows);
                Assert.Equal([["две"]], found[1].Rows);
                Assert.Equal([["8", "2.50"]], found[2].Rows);
                break;
            case "postgres":
                Assert.Equal([["227"]], found.Single().Rows);
                break;
            case "sqlserver":
                Assert.Equal([["7", name, "222"]], found[0].Rows);
                Assert.Equal([["8", "7"]], found[2].Rows);
                break;
            default:
                Assert.Equal([["229", name]], found.Single().Rows);
                Assert.Equal([["230", "няма"]], (await Run(procedure, "8", "-")).Single().Rows);
                break;
        }
        // Записаното остава, а грешката се казва.
        Assert.Equal(name, (await browser.QueryAsync(procedure.Schema, "SELECT note FROM rt_items WHERE id = 7", default)).Rows.Single()[0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => kind is "mariadb" or "mysql" ? Run(procedure, "7", name, null, "1") : kind is "postgres" or "sqlserver" ? Run(procedure, "7", name, "1") : Run(procedure, "7", name));
        await Assert.ThrowsAsync<FormatException>(() => kind is "mariadb" or "mysql" ? Run(procedure, "x", name, null, "1") : kind is "postgres" or "sqlserver" ? Run(procedure, "", name, "1") : Run(procedure, "1;", name));
        if (made.SingleOrDefault(routine => routine.Kind == RoutineKind.Function) is not { } function)
            return;
        var rows = (await (kind == "postgres" ? Run(function, "-5", "-") : Run(function, "-5"))).Single().Rows;
        Assert.Equal(kind == "postgres" ? ["218", "ред"] : (string[])["217"], rows.Single());
    }
}
