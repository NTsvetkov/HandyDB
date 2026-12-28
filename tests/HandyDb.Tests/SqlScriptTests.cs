namespace HandyDb.Tests;

public sealed class SqlScriptTests
{
    private static SqlDialect Dialect(string name) => name switch
    {
        "pg" => SqlDialect.Postgres, "ms" => SqlDialect.SqlServer, "fb" => SqlDialect.Firebird, "lite" => SqlDialect.Sqlite, _ => SqlDialect.MySql
    };

    // „¦“ показва къде се очаква разделяне.
    [Theory]
    [InlineData("my", "INSERT INTO a VALUES (';') -- x; y\n;¦ /* z */ UPDATE a SET b = 1")]
    [InlineData("my", "CREATE DEFINER=`a`@`%` PROCEDURE p(a INT) BEGIN DECLARE x INT; IF a > 1 THEN SET x = CASE WHEN a = 2 THEN IF(a, 1, 2) ELSE REPEAT('a', 2) END; END IF; CASE a WHEN 1 THEN SELECT 1; ELSE BEGIN END; END CASE; l: LOOP LEAVE l; END LOOP; WHILE a DO SET a = 0; END WHILE; END;¦ SELECT 2")]
    [InlineData("my", "CREATE TRIGGER t BEFORE INSERT ON a FOR EACH ROW IF NEW.n THEN SET NEW.n = 1; END IF;¦ DROP TABLE a")]
    [InlineData("my", "CREATE TRIGGER t BEFORE INSERT ON a FOR EACH ROW SET NEW.n = 1;¦ DROP TABLE a")]
    [InlineData("my", "CREATE DEFINER=CURRENT_USER() TRIGGER t BEFORE INSERT ON a FOR EACH ROW BEGIN SET NEW.n = 7; END;¦ DROP TABLE a")]
    [InlineData("pg", "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; SELECT CASE WHEN true THEN 1 END; END;¦ DO $$ BEGIN PERFORM 1; END $$;¦ CREATE RULE r AS ON INSERT TO t DO ALSO (SELECT 1; SELECT 2);¦ SELECT 1")]
    [InlineData("lite", "CREATE TEMP TRIGGER t AFTER INSERT ON a WHEN CASE WHEN 1 THEN 1 END BEGIN UPDATE a SET n = 1; DELETE FROM b; END;¦ SELECT 1")]
    [InlineData("fb", "CREATE OR ALTER PROCEDURE p (a INT) RETURNS (b INT) AS DECLARE x INT; DECLARE PROCEDURE q AS BEGIN END BEGIN IF (a = 1) THEN BEGIN b = 1; SUSPEND; END END;¦ ALTER TRIGGER t INACTIVE;¦ EXECUTE BLOCK AS DECLARE y INT = 1; BEGIN DELETE FROM a; END;¦ COMMENT ON TABLE a IS 'x'")]
    [InlineData("ms", "DECLARE @a int = 1; SELECT @a\nGO¦\n-- нова\nCREATE PROC p AS SELECT 1; SELECT 2\ngo\n")]
    public void Splits(string dialect, string marked)
    {
        var expected = marked.Split('¦').Select(part => Clean(part)).ToArray();
        Assert.Equal(expected, SqlScript.Split(marked.Replace("¦", ""), Dialect(dialect)).Select(Clean));

        string Clean(string sql)
        {
            sql = sql.Trim();
            if (dialect == "ms")
                return sql.EndsWith("GO", StringComparison.OrdinalIgnoreCase) ? sql[..^2].Trim() : sql;
            return ReadOnlySql.WithoutComments(sql, Dialect(dialect)).Trim().TrimEnd(';').Trim();
        }
    }

    [Fact]
    public void Splits_on_go_with_a_comment()
    {
        const string sql = "SELECT 1\nGO -- край\nSELECT 2\n go /* x */\nSELECT 3";
        Assert.Equal(3, SqlScript.Split(sql, SqlDialect.SqlServer).Count);
        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT 3"], SqlDialect.SqlServer.SplitBatch(sql));
        Assert.Throws<InvalidOperationException>(() => SqlDialect.SqlServer.SplitBatch("SELECT 1\nGO 2"));
    }

    [Fact]
    public void Understands_delimiters()
    {
        Assert.Equal(["SELECT 1", "CREATE PROCEDURE p() BEGIN SELECT '$$'; END", "UPDATE a SET b = 1", "DELETE FROM a", "SELECT 2"],
            SqlScript.Split("SELECT 1;\nDELIMITER $$\nCREATE PROCEDURE p() BEGIN SELECT '$$'; END$$\nUPDATE a SET b = 1; DELETE FROM a; $$\nDELIMITER ;\nSELECT 2;", SqlDialect.MySql));
        Assert.Equal(["CREATE TRIGGER t FOR a AS BEGIN NEW.b = 1; END", "SELECT 1 FROM b"],
            SqlScript.Split("SET TERM ^ ;\nCREATE TRIGGER t FOR a AS BEGIN NEW.b = 1; END^\nSET TERM ; ^\nSELECT 1 FROM b;", SqlDialect.Firebird));
    }

    [Theory]
    [InlineData("my", "SELECT 1", true)]
    [InlineData("my", "SELECT * FROM a FOR UPDATE", false)]
    [InlineData("my", "WITH x AS (SELECT 1) DELETE FROM a", false)]
    [InlineData("pg", "WITH x AS (DELETE FROM a RETURNING *) SELECT * FROM x", false)]
    [InlineData("pg", "EXPLAIN ANALYZE INSERT INTO a VALUES (1)", false)]
    [InlineData("pg", "SELECT 'DELETE', \"update\" FROM a -- INSERT", true)]
    [InlineData("lite", "PRAGMA table_info(a)", true)]
    [InlineData("lite", "PRAGMA user_version = 5", false)]
    [InlineData("lite", "WITH x AS (SELECT 1) UPDATE a SET b = 1", false)]
    [InlineData("ms", "WITH x AS (SELECT 1 AS n) DELETE FROM x", false)]
    [InlineData("ms", "SELECT * INTO b FROM a", false)]
    [InlineData("fb", "SELECT NEXT VALUE FOR g FROM RDB$DATABASE", false)]
    public void Tells_reads_from_writes(string dialect, string sql, bool reads) => Assert.Equal(reads, SqlScript.IsRead(sql, Dialect(dialect)));

    [Theory]
    [InlineData("my", "UPDATE a SET b = 1", true)]
    [InlineData("my", "DELETE FROM a WHERE id = 1", false)]
    [InlineData("my", "UPDATE a SET b = (SELECT c FROM d WHERE d.id = 1)", true)]
    [InlineData("my", "INSERT INTO a VALUES (1) ON DUPLICATE KEY UPDATE b = 1", false)]
    [InlineData("my", "CREATE TABLE a (b INT REFERENCES c (d) ON DELETE CASCADE)", false)]
    [InlineData("pg", "WITH x AS (DELETE FROM a RETURNING *) SELECT * FROM x WHERE id = 1", true)]
    [InlineData("pg", "WITH x AS (SELECT 1 WHERE true) UPDATE a SET b = 1", true)]
    [InlineData("pg", "INSERT INTO a VALUES (1) ON CONFLICT (id) DO UPDATE SET b = 1", false)]
    [InlineData("pg", "MERGE INTO a USING b ON a.id = b.id WHEN MATCHED THEN DELETE", false)]
    [InlineData("pg", "CREATE TABLE t AS WITH x AS (UPDATE a SET b = 1 RETURNING id) SELECT * FROM x", true)]
    [InlineData("pg", "CREATE TEMP TABLE t AS WITH x AS (UPDATE a SET b = 1 WHERE id = 1 RETURNING id) SELECT * FROM x", false)]
    [InlineData("pg", "CREATE TABLE t (a int REFERENCES c ON UPDATE CASCADE, update int)", false)]
    [InlineData("lite", "UPDATE OR IGNORE a SET b = 1", true)]
    [InlineData("fb", "UPDATE OR INSERT INTO a (id) VALUES (1)", false)]
    [InlineData("ms", "DELETE FROM a DELETE FROM b WHERE id = 1", true)]
    [InlineData("ms", "UPDATE a SET b = 1 WHERE id = 1 UPDATE STATISTICS a", false)]
    public void Warns_without_where(string dialect, string sql, bool warns) => Assert.Equal(warns, SqlScript.Plan(sql, Dialect(dialect)).WithoutWhere.Count > 0);

    [Theory]
    [InlineData("my", "START TRANSACTION; DELETE FROM a WHERE id = 1")]
    [InlineData("my", "SET autocommit = 0")]
    [InlineData("pg", "BEGIN; SELECT 1")]
    [InlineData("ms", "DELETE FROM a WHERE id = 1; COMMIT")]
    [InlineData("fb", "INSERT INTO a VALUES (1); COMMIT;")]
    [InlineData("lite", "SAVEPOINT x")]
    [InlineData("my", @"SET @@SESSION.sql_mode = ''; INSERT INTO a VALUES ('\')")]
    [InlineData("pg", @"SET standard_conforming_strings = off; INSERT INTO a VALUES ('\')")]
    [InlineData("ms", "DELETE FROM a WHERE id = 1\nGO 2")]
    [InlineData("my", "/*!40000 DROP TABLE a */; SELECT 1")]
    [InlineData("my", "INSERT INTO a VALUES ('x)")]
    public void Refuses(string dialect, string sql) => Assert.Throws<InvalidOperationException>(() => SqlScript.Plan(sql, Dialect(dialect)));

    [Fact]
    public void Knows_what_commits_at_once()
    {
        bool[] Alone(string dialect, string sql) => SqlScript.Plan(sql, Dialect(dialect)).Steps.Select(step => step.Alone).ToArray();
        Assert.Equal([false, true, false, true], Alone("my", "INSERT INTO a VALUES (1); ALTER TABLE a ADD b INT; SET @x = 1; TRUNCATE a"));
        Assert.Equal([false, false, true, true], Alone("pg", "CREATE TABLE a (b int); DO 'x'; VACUUM a; CREATE INDEX CONCURRENTLY i ON a (b)"));
        Assert.Equal([false, true, false], Alone("ms", "CREATE TABLE a (b int)\nGO\nCREATE DATABASE b\nGO\nCREATE PROC p AS BACKUP DATABASE a TO DISK = 'x'"));
        Assert.Equal([true, false], Alone("fb", "CREATE TABLE a (b INT); INSERT INTO a VALUES (1)"));
        Assert.True(SqlScript.HasPassword("SELECT 1; CREATE USER a IDENTIFIED BY 'x'", SqlDialect.MySql));
        Assert.True(SqlScript.HasPassword("CHANGE MASTER TO MASTER_HOST='h', MASTER_PASSWORD='x'", SqlDialect.MySql));
        Assert.True(SqlScript.HasPassword("CREATE SUBSCRIPTION s CONNECTION 'host=h password=x' PUBLICATION p", SqlDialect.Postgres));
        Assert.True(SqlScript.HasPassword("CREATE CREDENTIAL c WITH IDENTITY = 'i', SECRET = 'x'", SqlDialect.SqlServer));
        Assert.True(SqlScript.HasPassword("EXEC sp_addlinkedsrvlogin @rmtsrvname = 's', @rmtpassword = 'x'", SqlDialect.SqlServer));
        Assert.False(SqlScript.HasPassword("UPDATE a SET b = 'x' WHERE id = 1", SqlDialect.MySql));
    }
}

// Работи само с временните бази от compose.test.yaml и с временен файл на SQLite.
[Trait("Category", "Database")]
// Един след друг: сменят структурата в една и съща база на SQL Server и иначе се заключват взаимно.
[Collection("SQL Server")]
public sealed class SqlWriteTests
{
    private sealed class Steps : List<SqlStepResult>, IProgress<SqlStepResult>
    {
        public void Report(SqlStepResult value) => Add(value);
    }

    private static async Task<(SqlRun Run, Steps Steps)> RunAsync(SqlBrowser browser, string schema, string sql, CancellationToken token = default)
    {
        Steps steps = [];
        return (await browser.ExecuteAsync(schema, SqlScript.Plan(sql, browser.Dialect), steps, token), steps);
    }

    [Theory]
    [InlineData("mariadb")]
    [InlineData("mysql")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("sqlite")]
    [InlineData("firebird")]
    [InlineData("firebird25")]
    public async Task Writes_and_rolls_back(string kind)
    {
        var (browser, schema) = await RoutineTests.OpenAsync(kind);
        var next = kind == "sqlserver" ? "\nGO\n" : ";\n";
        var engine = kind is "mysql" or "mariadb" ? " ENGINE = InnoDB" : "";
        async Task<string?> Count(string where = "1 = 1") => (await browser.QueryAsync(schema, $"SELECT COUNT(*) FROM sw_items WHERE {where}", default)).Rows[0][0];
        try
        {
            var (run, steps) = await RunAsync(browser, schema, string.Join(next, $"CREATE TABLE sw_items (id INT NOT NULL PRIMARY KEY, note VARCHAR(40)){engine}",
                "INSERT INTO sw_items (id, note) VALUES (1, 'едно; две') /* бележка; */", "INSERT INTO sw_items (id, note) VALUES (2, 'две')", "SELECT id, note FROM sw_items ORDER BY id",
                "UPDATE sw_items SET note = 'x'", "DELETE FROM sw_items WHERE id = 2"));
            Assert.False(run.Failed, string.Join('\n', steps.Select(step => step.Error)) + run.Summary);
            Assert.Equal([null, 1, 1, null, 2, 1], steps.Select(step => step.Number == 1 || step.Number == 4 ? null : step.Rows));
            if (kind != "sqlserver")
                Assert.Null(steps[0].Rows);
            Assert.Equal([["1", "едно; две"], ["2", "две"]], steps[3].Results.Single().Rows);
            Assert.Equal("1", await Count());

            // Грешка по средата отменя всичко.
            (run, steps) = await RunAsync(browser, schema, string.Join(next, "INSERT INTO sw_items (id) VALUES (5)", "INSERT INTO sw_items (id) VALUES (5)", "INSERT INTO sw_items (id) VALUES (6)"));
            Assert.True(run.Failed);
            Assert.False(run.Touched);
            Assert.Equal("Промените са отменени.", run.Summary);
            Assert.Equal([1, 2], steps.Select(step => step.Number));
            Assert.NotNull(steps[1].Error);
            Assert.Equal("1", await Count());

            // Промяна на структурата преди грешката.
            (run, _) = await RunAsync(browser, schema, string.Join(next, "INSERT INTO sw_items (id) VALUES (7)", "CREATE TABLE sw_other (id INT)", "INSERT INTO sw_items (id) VALUES (8)", "INSERT INTO sw_missing VALUES (1)"));
            Assert.True(run.Failed);
            var keeps = kind is "mysql" or "mariadb" or "firebird" or "firebird25";
            Assert.Equal(keeps ? "Заявки 1–2 са записани и остават. Промените след това са отменени." : "Промените са отменени.", run.Summary);
            Assert.Equal(keeps ? "1" : "0", await Count("id = 7"));
            Assert.Equal("0", await Count("id = 8"));

            using var stopped = new CancellationTokenSource();
            var plan = SqlScript.Plan(string.Join(next, "INSERT INTO sw_items (id) VALUES (9)", "INSERT INTO sw_items (id) VALUES (10)"), browser.Dialect);
            run = await browser.ExecuteAsync(schema, plan, new Stopper(stopped), stopped.Token);
            Assert.True(run.Cancelled);
            Assert.Equal("Промените са отменени.", run.Summary);
            Assert.Equal("0", await Count("id > 8"));

            await OwnAsync(kind, browser, schema);
        }
        finally
        {
            await RunAsync(browser, schema, "DROP TABLE sw_items");
            await RunAsync(browser, schema, "DROP TABLE sw_other");
            Assert.DoesNotContain(await browser.SummariesAsync(schema, false, default), table => table.Table.Name.StartsWith("sw_", StringComparison.OrdinalIgnoreCase));
            browser.Disconnect();
            if (browser is SqliteBrowser file)
                File.Delete(file.FilePath);
        }
    }

    private sealed class Stopper(CancellationTokenSource source) : IProgress<SqlStepResult>
    {
        public void Report(SqlStepResult value) => source.Cancel();
    }

    /// <summary>Къса връзката, след като втората заявка е върнала номера ѝ.</summary>
    private sealed class Killer(SqlBrowser browser, string schema) : IProgress<SqlStepResult>
    {
        public void Report(SqlStepResult value)
        {
            if (value.Number == 2 && value.Error is null)
                Task.Run(() => RunAsync(browser, schema, $"KILL {value.Results[0].Rows[0][0]}")).GetAwaiter().GetResult();
        }
    }

    /// <summary>Особеностите на всеки вид база.</summary>
    private static async Task OwnAsync(string kind, SqlBrowser browser, string schema)
    {
        async Task<Steps> Good(string sql)
        {
            var (run, steps) = await RunAsync(browser, schema, sql);
            Assert.False(run.Failed, string.Join('\n', steps.Select(step => step.Error)) + run.Summary);
            return steps;
        }
        async Task Slow(string sql)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (run, _) = await RunAsync(browser, schema, sql, stop.Token);
            Assert.True(run.Cancelled, run.Summary);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), clock.Elapsed.ToString());
            Assert.StartsWith("Промените са отменени.", run.Summary);
        }
        switch (kind)
        {
            case "mysql" or "mariadb":
                await Good("CREATE TABLE sw_isam (id INT PRIMARY KEY) ENGINE = MyISAM");
                var (run, _) = await RunAsync(browser, schema, "INSERT INTO sw_items (id) VALUES (20); INSERT INTO sw_isam VALUES (1); INSERT INTO sw_isam VALUES (1)");
                Assert.Equal("Промените са отменени. Промените в таблици MyISAM, Aria и други без транзакции обаче са останали.", run.Summary);
                Assert.True(run.Touched);
                // Скъсана връзка: записаното в MyISAM остава, а програмата няма как да го провери.
                run = await browser.ExecuteAsync(schema, SqlScript.Plan("INSERT INTO sw_isam VALUES (2); SELECT CONNECTION_ID(); INSERT INTO sw_items (id) VALUES (25)", browser.Dialect), new Killer(browser, schema), default);
                Assert.True(run is { Failed: true, Touched: true });
                Assert.Equal("Връзката прекъсна и не се знае какво е останало. Провери в таблиците какво са направили заявки 1–3.", run.Summary);
                Assert.Equal([["1"], ["2"]], (await browser.QueryAsync(schema, "SELECT id FROM sw_isam ORDER BY id", default)).Rows);
                var steps = await Good("DROP TABLE sw_isam; DELIMITER //\nCREATE PROCEDURE sw_p(IN a INT) BEGIN IF a > 1 THEN INSERT INTO sw_items (id) VALUES (a); END IF; SELECT a AS n; END//\nDELIMITER ;\nSET @x = 30; CALL sw_p(@x); DROP PROCEDURE sw_p");
                Assert.Equal([["30"]], steps.Single(step => step.Results.Count > 0).Results[0].Rows);
                await Good(@"UPDATE sw_items SET note = 'C:\dir' WHERE id = 30");
                Assert.Equal(@"C:\dir", (await browser.QueryAsync(schema, "SELECT note FROM sw_items WHERE id = 30 -- край", default)).Rows[0][0]);
                await Slow("INSERT INTO sw_items (id) VALUES (40); UPDATE sw_items SET note = SLEEP(20) WHERE id = 30");
                break;
            case "postgres":
                Assert.Equal([["1"]], (await Good("WITH gone AS (DELETE FROM sw_items WHERE id = 1 RETURNING id) SELECT * FROM gone")).Single().Results[0].Rows);
                await Good("CREATE FUNCTION sw_f() RETURNS int LANGUAGE sql BEGIN ATOMIC INSERT INTO sw_items (id) VALUES (21) RETURNING id; END; CREATE INDEX CONCURRENTLY sw_i ON sw_items (note); VACUUM sw_items");
                var refused = await Assert.ThrowsAnyAsync<Exception>(() => browser.QueryAsync(schema, "SELECT sw_f()", default));
                Assert.True(browser.NeedsWrite(refused));
                Assert.Equal([["21"]], (await Good("SELECT sw_f(); DROP FUNCTION sw_f()"))[0].Results[0].Rows);
                Assert.Equal("ало", (await Good("DO $$ BEGIN RAISE NOTICE 'ало'; END $$")).Single().Messages.Single());
                // Отложеният ключ спира чак потвърждаването. То няма свои резултати.
                await Good("CREATE TABLE sw_child (id int REFERENCES sw_items DEFERRABLE INITIALLY DEFERRED)");
                var (late, reports) = await RunAsync(browser, schema, "INSERT INTO sw_child VALUES (999) RETURNING id");
                Assert.Equal((true, "Промените са отменени."), (late.Failed, late.Summary));
                Assert.Equal([1, 0], reports.Select(step => step.Number));
                Assert.Equal([1, 0], reports.Select(step => step.Results.Count));
                Assert.NotNull(reports[1].Error);
                await Good("DROP TABLE sw_child");
                await Slow("INSERT INTO sw_items (id) VALUES (40); SELECT pg_sleep(20)");
                break;
            case "sqlserver":
                var both = (await Good("DECLARE @a int = 21; INSERT INTO sw_items (id) VALUES (@a), (@a + 1); PRINT 'ало'; SELECT @a AS a; SELECT @a + 1 AS b\nGO\nCREATE PROC sw_p AS SELECT 1; SELECT 2\nGO\nEXEC sw_p\nGO\nDROP PROC sw_p"));
                Assert.Equal((2L, 2, "ало", 2), (both[0].Rows!.Value, both[0].Results.Count, both[0].Messages.Single(), both[2].Results.Count));
                await Good("CREATE DATABASE sw_base\nGO\nDROP DATABASE sw_base");
                await Slow("INSERT INTO sw_items (id) VALUES (40)\nGO\nWAITFOR DELAY '00:00:20'");
                break;
            case "sqlite":
                await Good("CREATE TRIGGER sw_t AFTER INSERT ON sw_items BEGIN UPDATE sw_items SET note = 'т' WHERE id = NEW.id; END; INSERT INTO sw_items (id) VALUES (21); PRAGMA user_version = 5; VACUUM");
                Assert.Equal([["5"]], (await browser.QueryAsync(schema, "PRAGMA user_version", default)).Rows);
                Assert.True(browser.NeedsWrite(await Assert.ThrowsAnyAsync<Exception>(() => browser.QueryAsync(schema, "PRAGMA user_version(6)", default))));
                await Slow("INSERT INTO sw_items (id) VALUES (40); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT count(*) FROM n");
                break;
            default:
                Assert.Equal([["21"]], (await Good("INSERT INTO sw_items (id) VALUES (21) RETURNING id")).Single().Results[0].Rows);
                await Good("SET TERM ^ ;\nCREATE PROCEDURE sw_p RETURNS (n INT) AS DECLARE x INT; BEGIN x = 22; INSERT INTO sw_items (id) VALUES (:x); n = x; SUSPEND; END^\nSET TERM ; ^\nEXECUTE BLOCK AS BEGIN DELETE FROM sw_items WHERE id = 21; END;");
                Assert.True(browser.NeedsWrite(await Assert.ThrowsAnyAsync<Exception>(() => browser.QueryAsync(schema, "SELECT * FROM sw_p", default))));
                Assert.Equal([["22"]], (await Good("SELECT * FROM sw_p; DROP PROCEDURE sw_p"))[0].Results[0].Rows);
                await Slow("INSERT INTO sw_items (id) VALUES (40); EXECUTE BLOCK AS DECLARE i BIGINT = 0; BEGIN WHILE (i < 100000000000) DO i = i + 1; END");
                break;
        }
    }

    [Fact]
    public async Task Refuses_without_permission()
    {
        var plan = SqlScript.Plan("DELETE FROM measurements", SqlDialect.MySql);
        SqlBrowser[] browsers = [new MySqlBrowser("Тест", "127.0.0.1", 33318, "root", "handy-test-root", false), new PostgresBrowser("Тест", "127.0.0.1", 33321, "postgres", "handy-test-root", "handy_demo", false),
            new SqlServerBrowser("Тест", "127.0.0.1", 33323, "sa", "Handy-Test-Admin1", "handy_demo", allowWrites: false), new FirebirdBrowser("Тест", "127.0.0.1", 33325, "a", "b", "c", allowWrites: false),
            new SqliteBrowser("Тест", "няма.db", false), new AccessBrowser("Тест", "няма.mdb", "", true)];
        foreach (var browser in browsers)
            await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ExecuteAsync("handy_demo", plan, new Steps(), default));
    }
}
