using System.Text;
using Microsoft.Data.SqlClient;

namespace HandyDb.Tests;

public sealed class SqlServerFileTests
{
    [Fact]
    public void Splits_statements_without_semicolons()
    {
        string[] Split(string sql) => SqlServerFile.Split(sql, 1).Select(part => part.Text).ToArray();
        Assert.Equal(["SET IDENTITY_INSERT [a] ON", "INSERT [a] ([Update]) VALUES (N'SET x; DROP')", "INSERT [a] VALUES (2)"],
            Split("SET IDENTITY_INSERT [a] ON \nINSERT [a] ([Update]) VALUES (N'SET x; DROP') INSERT [a] VALUES (2)"));
        Assert.Equal(["ALTER TABLE a WITH CHECK ADD CONSTRAINT k FOREIGN KEY(b)\nREFERENCES c (d)\nON UPDATE CASCADE\nON DELETE SET NULL", "ALTER TABLE a DROP CONSTRAINT z", "DROP TABLE q"],
            Split("ALTER TABLE a WITH CHECK ADD CONSTRAINT k FOREIGN KEY(b)\nREFERENCES c (d)\nON UPDATE CASCADE\nON DELETE SET NULL\nALTER TABLE a DROP CONSTRAINT z DROP TABLE q"));
        Assert.Equal(["IF EXISTS (SELECT 1 FROM t) DBCC CHECKIDENT (N't', RESEED, 1) ELSE DBCC CHECKIDENT (N't', RESEED, 2)", "GRANT SELECT, UPDATE ON t TO x", "PRINT 'a'"],
            Split("IF EXISTS (SELECT 1 FROM t) DBCC CHECKIDENT (N't', RESEED, 1) ELSE DBCC CHECKIDENT (N't', RESEED, 2)\nGRANT SELECT, UPDATE ON t TO x\nPRINT 'a'"));
        Assert.Single(Split("/* описание */ -- още\nCREATE PROC p AS BEGIN UPDATE t SET a = 1; DELETE t END"));
    }

    [Theory]
    [InlineData("DROP DATABASE x")]
    [InlineData("EXEC xp_cmdshell 'dir'")]
    [InlineData("INSERT INTO t EXEC p")]
    [InlineData("INSERT INTO [other].[dbo].[t] VALUES (1)")]
    [InlineData("DELETE FROM t")]
    [InlineData("DROP TABLE a, b")]
    [InlineData("IF OBJECT_ID(N'x') IS NULL EXEC(N'CREATE TABLE x (a int) DROP DATABASE y')")]
    [InlineData("IF OBJECT_ID(N'x') IS NULL DROP DATABASE y")]
    [InlineData("ALTER TABLE a SWITCH TO b")]
    public void Refuses_what_is_not_part_of_a_copy(string sql) => Assert.Throws<FormatException>(() => SqlServerFile.Read(new SqlFileStatement(sql, 1, true)));

    [Fact]
    public void Renames_the_module_and_keeps_its_text() => Assert.Equal("/* CREATE VIEW x */ CREATE  /*a*/ TRIGGER [n].[t] ON [n].[b] AFTER INSERT AS SELECT 'dbo.old'",
        SqlServerDump.Renamed("/* CREATE VIEW x */ CREATE OR ALTER /*a*/ TRIGGER dbo . [old] ON \"dbo\".b AFTER INSERT AS SELECT 'dbo.old'".Replace("OR ALTER /*a*/", " /*a*/"), "[n].[t]", "[n].[b]"));
}

[Trait("Category", "Database")]
// Един след друг: сменят структурата в една и съща база на SQL Server и иначе се заключват взаимно.
[Collection("SQL Server")]
public sealed class SqlServerTransferTests
{
    private const string Address = "Server=127.0.0.1,33323;User ID=sa;Password=Handy-Test-Admin1;TrustServerCertificate=true;Pooling=false;Database=";

    private static async Task<string?> Execute(string database, params string[] batches)
    {
        await using var connection = new SqlConnection(Address + database);
        await connection.OpenAsync();
        object? last = null;
        foreach (var sql in batches)
        {
            await using var command = new SqlCommand(sql, connection);
            last = await command.ExecuteScalarAsync();
        }
        return last?.ToString();
    }

    private static SqlServerBrowser Connect() => new("Тест", "127.0.0.1", 33323, "sa", "Handy-Test-Admin1", "", allowWrites: true);

    private static Task Drop(params string[] names) => Execute("master", names.Select(name =>
        $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}] END").ToArray());

    /// <summary>Файлът без името на базата, датата и началото на последователностите. ALTER SEQUENCE … RESTART сменя и него, а следващите номера се проверяват отделно.</summary>
    private static string Content(string path) => System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path),
        @"^-- (?:База|Дата):.*$|^ALTER SEQUENCE .*\nGO\n|(?<=^CREATE SEQUENCE .*) START WITH \d+", "", System.Text.RegularExpressions.RegexOptions.Multiline);

    private static readonly string[] Everything =
    [
        "CREATE SCHEMA [Склад]", "CREATE SCHEMA empty",
        "CREATE TYPE [Склад].phone FROM varchar(20) NOT NULL", "CREATE TYPE [Склад].list AS TABLE (id int NOT NULL PRIMARY KEY, tel [Склад].phone, n int DEFAULT 5, CHECK (n > 0), INDEX by_n (n))",
        "CREATE XML SCHEMA COLLECTION [Склад].form AS N'<xsd:schema xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"><xsd:element name=\"a\" type=\"xsd:string\"/></xsd:schema>'",
        "CREATE SEQUENCE [Склад].numbers AS bigint START WITH 100 INCREMENT BY 5 CACHE 10", "CREATE SEQUENCE unused AS int START WITH 7",
        "CREATE FUNCTION [Склад].twice(@x int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @x * 2 END",
        """
        CREATE TABLE [Склад].goods (id int IDENTITY(10,3) CONSTRAINT goods_key PRIMARY KEY, code bigint NOT NULL CONSTRAINT next_code DEFAULT NEXT VALUE FOR [Склад].numbers, tel [Склад].phone,
            doubled AS ([Склад].twice(id)), kept AS (code * 2) PERSISTED NOT NULL, form xml([Склад].form), secret nvarchar(50) COLLATE Latin1_General_BIN2 MASKED WITH (FUNCTION = 'default()') NULL,
            sparse_one int SPARSE NULL, note nvarchar(max), latin varchar(max) COLLATE Cyrillic_General_CI_AS, version rowversion, id_guid uniqueidentifier ROWGUIDCOL DEFAULT NEWID(),
            CONSTRAINT positive CHECK (code > 0), CONSTRAINT loose CHECK (id < 1000000))
        """,
        "CREATE TABLE [Склад].parts (id int NOT NULL, good_id int NOT NULL, parent_id int, amount decimal(38,10), CONSTRAINT parts_key PRIMARY KEY NONCLUSTERED (id), CONSTRAINT parts_pair UNIQUE CLUSTERED (good_id DESC, id))",
        "ALTER TABLE [Склад].parts ADD CONSTRAINT to_goods FOREIGN KEY (good_id) REFERENCES [Склад].goods (id) ON DELETE CASCADE, CONSTRAINT to_self FOREIGN KEY (parent_id) REFERENCES [Склад].parts (id)",
        "CREATE TABLE a (id int PRIMARY KEY, b int)", "CREATE TABLE b (id int PRIMARY KEY, a int CONSTRAINT to_a REFERENCES a)", "ALTER TABLE a ADD CONSTRAINT to_b FOREIGN KEY (b) REFERENCES b",
        "INSERT INTO a VALUES (1, NULL)", "INSERT INTO b VALUES (1, 1)", "UPDATE a SET b = 1",
        "CREATE TABLE emptied (id int IDENTITY, x int)", "INSERT INTO emptied VALUES (1), (2)", "DELETE emptied", "CREATE TABLE fresh (id int IDENTITY(5,1), x int)",
        "CREATE TABLE heap (x float, y real, z money, d date, t time(7), dt datetime, sd smalldatetime, zoned datetimeoffset(7), b varbinary(max), v sql_variant, g geography, h hierarchyid, x2 xml, c nchar(3), im image)",
        """
        INSERT INTO heap VALUES (0.1, 0.1, 922337203685477.5807, '0001-01-01', '23:59:59.9999999', '2026-12-26T09:05:03.997', '2026-12-26T09:05:00', '2026-12-26T09:05:03.1234567-03:30', 0x, CAST(CAST(1.50 AS decimal(5,2)) AS sql_variant),
            geography::STGeomFromText('POINT(23.3 42.7 5 6)', 4326), '/1/2/', CONVERT(xml, N'<a> <b/> </a>', 1), N'я', 0x00FF),
            (-1.7976931348623157E+308, 3.4028235E+38, -0.0001, '9999-12-31', '00:00', '1753-01-01', '1900-01-01', '2026-01-01', 0x0102, CAST(CAST(N'дума' AS nvarchar(10)) AS sql_variant), NULL, NULL, N'', NULL, NULL),
            (1E16, 1, 1, NULL, NULL, NULL, NULL, NULL, NULL, CAST(CAST('2026-01-02' AS date) AS sql_variant), NULL, NULL, NULL, NULL, NULL),
            (5, 5, 5, NULL, NULL, NULL, NULL, NULL, NULL, CAST(CAST(0x0A AS varbinary(4)) AS sql_variant), NULL, NULL, NULL, NULL, NULL)
        """,
        """
        INSERT INTO [Склад].goods (tel, form, secret, sparse_one, note, latin) VALUES ('088', N'<a>x</a>', N'тайна', 1, N'край\' + NCHAR(13) + NCHAR(10) + N'нов ред'' [x]' + NCHAR(10) + N'GO' + NCHAR(10) + N'$(HOME) \' + NCHAR(10), 'Кирилица'),
            ('', NULL, NULL, NULL, REPLICATE(CAST(N'дълго\' AS nvarchar(max)) + NCHAR(10), 3000) + NCHAR(0) + CAST(0x3DD8 AS nchar(1)) + N'!', NULL), ('1', NULL, NULL, NULL, N'😀', '')
        """,
        "DELETE [Склад].goods WHERE id = 16", "INSERT INTO [Склад].parts VALUES (1, 10, NULL, 1234567890123456789012345678.0123456789), (2, 13, 1, 0.1), (3, 10, 2, NULL)",
        "ALTER TABLE [Склад].goods NOCHECK CONSTRAINT loose", "ALTER TABLE [Склад].parts NOCHECK CONSTRAINT to_self",
        "CREATE UNIQUE INDEX partial ON [Склад].goods (code) INCLUDE (tel) WHERE code > 0 WITH (FILLFACTOR = 80)", "CREATE INDEX closed ON [Склад].goods (tel)", "ALTER INDEX closed ON [Склад].goods DISABLE",
        "CREATE NONCLUSTERED COLUMNSTORE INDEX fast ON b (id, a)", "CREATE TABLE wide (x int)", "CREATE CLUSTERED COLUMNSTORE INDEX whole ON wide",
        "/* Описание */\nCREATE VIEW z_first WITH SCHEMABINDING AS SELECT id, COUNT_BIG(*) AS n FROM [Склад].parts GROUP BY id", "CREATE UNIQUE CLUSTERED INDEX seen ON z_first (id)", "CREATE VIEW a_second AS SELECT * FROM z_first -- накрая",
        "CREATE FUNCTION rows_of(@id int) RETURNS TABLE AS RETURN SELECT * FROM a_second WHERE id = @id",
        "CREATE PROCEDURE [Склад].work @l [Склад].list READONLY AS\nBEGIN\n  SELECT * FROM dbo.a_second; SELECT * FROM липсваща;\nEND",
        "SET QUOTED_IDENTIFIER OFF", "CREATE PROCEDURE old_quotes AS SELECT \"текст\" AS x", "SET QUOTED_IDENTIFIER ON",
        "CREATE VIEW was_named AS SELECT 1 AS x", "EXEC sp_rename 'was_named', 'renamed'", "CREATE SYNONYM alias FOR [Склад].goods",
        "CREATE TRIGGER watch ON a AFTER INSERT AS RETURN", "CREATE TRIGGER quiet ON a_second INSTEAD OF INSERT AS RETURN", "DISABLE TRIGGER watch ON a",
        "EXEC sp_addextendedproperty 'MS_Description', N'Стоки\n''внос''', 'SCHEMA', N'Склад', 'TABLE', 'goods'", "EXEC sp_addextendedproperty 'MS_Description', N'Код', 'SCHEMA', N'Склад', 'TABLE', 'goods', 'COLUMN', 'code'"
    ];

    [Fact]
    public async Task Restores_exactly_what_was_copied()
    {
        await Drop("Извор", "Копие", "Пренос");
        await Execute("master", "CREATE DATABASE [Извор] COLLATE Cyrillic_General_100_CI_AS");
        await Execute("Извор", Everything);
        var server = Connect();
        var folder = Directory.CreateTempSubdirectory("handy").FullName;
        var progress = new Progress<TransferProgress>();
        try
        {
            foreach (var name in new[] { "Извор", "handy_demo" })
            {
                var (first, second) = (Path.Combine(folder, "a.sql"), Path.Combine(folder, "b.sql"));
                var plan = await server.PlanBackupAsync(name, null, default);
                Assert.Equal(["Докато"], plan.Notes.Select(note => note.Split(' ')[0]));
                var written = await server.BackupAsync(name, null, first, progress, default);
                Assert.Equal(plan.Tables.Count, written.Tables);
                var file = server.Scan(first, progress, default);
                var restore = await server.PlanRestoreAsync(file, "Копие", default);
                Assert.Null(restore.Problem);
                Assert.True(restore.NewDatabase);
                Assert.Empty((await server.RestoreAsync(file, restore, progress, default)).Warnings);
                await server.BackupAsync("Копие", null, second, progress, default);
                Assert.Equal(Content(first), Content(second));

                // Същият файл върху вече върнатата база я презаписва.
                await Execute("Копие", "CREATE USER [гост] WITHOUT LOGIN", $"GRANT SELECT ON {(name == "Извор" ? "a" : "stations")} TO [гост]");
                restore = await server.PlanRestoreAsync(file, "Копие", default);
                Assert.Null(restore.Problem);
                Assert.NotEmpty(restore.Replaced);
                Assert.Empty(restore.Created);
                Assert.Empty((await server.RestoreAsync(file, restore, progress, default)).Warnings);
                await server.BackupAsync("Копие", null, second, progress, default);
                Assert.Equal(Content(first), Content(second));
                Assert.Equal("1", await Execute("Копие", "SELECT COUNT(*) FROM sys.database_permissions WHERE class = 1 AND grantee_principal_id = USER_ID(N'гост')"));
                if (name == "Извор")
                    Assert.Equal("0", await Execute("Копие", "SELECT COUNT(*) FROM (SELECT * FROM (SELECT id, code, tel, secret, CAST(note AS varbinary(max)) n, latin FROM [Извор].[Склад].goods) x EXCEPT SELECT id, code, tel, secret, CAST(note AS varbinary(max)), latin FROM [Склад].goods) d"));
                await Drop("Копие");
            }
            // Следващите номера продължават оттам, докъдето са били.
            var path = Path.Combine(folder, "a.sql");
            await server.BackupAsync("Извор", null, path, progress, default);
            var again = server.Scan(path, progress, default);
            await server.RestoreAsync(again, await server.PlanRestoreAsync(again, "Копие", default), progress, default);
            foreach (var name in new[] { "Извор", "Копие" })
            {
                await Execute(name, "INSERT INTO emptied VALUES (1)", "INSERT INTO fresh VALUES (1)", "INSERT INTO [Склад].goods (tel) VALUES ('2')");
                Assert.Equal("3 5 19 115 7", await Execute(name, "SELECT CONCAT((SELECT MAX(id) FROM emptied), ' ', (SELECT id FROM fresh), ' ', (SELECT MAX(id) FROM [Склад].goods), ' ', (SELECT MAX(code) FROM [Склад].goods), ' ', NEXT VALUE FOR unused)"));
            }

            // При грешка по средата нищо не остава.
            var broken = Path.Combine(folder, "c.sql");
            await File.WriteAllTextAsync(broken, "CREATE TABLE x (id int PRIMARY KEY)\nGO\nINSERT x VALUES (1)\nINSERT x VALUES (1)\nGO\n", Encoding.Unicode);
            var bad = server.Scan(broken, progress, default);
            var failed = await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.RestoreAsync(bad, await server.PlanRestoreAsync(bad, "Пренос", default), progress, default));
            Assert.Contains("ред 4", failed.Message);
            Assert.False(await server.ExistsAsync("Пренос"));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.RestoreAsync(bad, await server.PlanRestoreAsync(bad, "Копие", default), progress, default));
            Assert.Equal("", await Execute("Копие", "SELECT OBJECT_ID('x')"));

            // Само една таблица: външният ключ към липсваща таблица се прескача, а нужното за нея идва с нея.
            var source = (SqlServerBrowser)(await server.DiscoverAsync()).Children!.Single(node => node.Label == "Извор").Database!;
            var one = Path.Combine(folder, "d.sql");
            await source.BackupAsync("Склад", ["parts"], one, progress, default);
            var single = server.Scan(one, progress, default);
            Assert.Contains("goods", Assert.Single((await server.RestoreAsync(single, await server.PlanRestoreAsync(single, "Пренос", default), progress, default)).Warnings));
            await source.BackupAsync("Склад", ["goods"], one, progress, default);
            single = server.Scan(one, progress, default);
            Assert.Empty((await server.RestoreAsync(single, await server.PlanRestoreAsync(single, "Пренос", default), progress, default)).Warnings);
            Assert.Contains("parts", (await server.PlanRestoreAsync(single, "Копие", default)).Problem);
        }
        finally
        {
            server.Disconnect();
            Directory.Delete(folder, true);
        }
        await Drop("Извор", "Копие", "Пренос");
    }

    [Fact]
    public async Task Copies_a_database_a_schema_and_tables()
    {
        await Drop("Откъде", "Накъде");
        await Execute("master", "CREATE DATABASE [Откъде] COLLATE Cyrillic_General_100_CI_AS");
        await Execute("Откъде", Everything);
        var server = Connect();
        var folder = Directory.CreateTempSubdirectory("handy").FullName;
        var progress = new Progress<TransferProgress>();
        SqlServerBrowser Database(NavigationNode root, string name) => (SqlServerBrowser)root.Children!.Single(node => node.Label == name).Database!;
        try
        {
            var plan = await server.PlanCopyAsync(server, "Откъде", null, "Накъде", default);
            Assert.True(plan.NewDatabase);
            var result = await server.CopyAsync(server, plan.Names, plan, true, progress, default);
            Assert.Empty(result.Warnings);
            var (first, second) = (Path.Combine(folder, "a.sql"), Path.Combine(folder, "b.sql"));
            await server.BackupAsync("Откъде", null, first, progress, default);
            await server.BackupAsync("Накъде", null, second, progress, default);
            Assert.Equal(Content(first), Content(second));
            await Assert.ThrowsAsync<InvalidOperationException>(() => server.PlanCopyAsync(server, "Откъде", null, "Откъде", default));

            var root = await server.DiscoverAsync();
            var (from, to) = (Database(root, "Откъде"), Database(root, "Накъде"));
            // Същата схема в друга база: наличното се презаписва, а чуждият тригер се губи и това се казва предварително.
            await Execute("Накъде", "CREATE TRIGGER [Склад].foreign_one ON [Склад].parts AFTER INSERT AS RETURN", "DELETE [Склад].parts", "CREATE TABLE dbo.holds (id int, good_id int CONSTRAINT holding REFERENCES [Склад].goods)");
            plan = await to.PlanCopyAsync(from, "Склад", null, "Склад", default);
            Assert.Equal(["goods", "parts"], plan.Existing.Keys.Order());
            Assert.Contains("foreign_one", Assert.Single(plan.Lost));
            Assert.Contains("z_first", (await Assert.ThrowsAsync<InvalidOperationException>(() => to.CopyAsync(from, plan.Names, plan, true, progress, default))).Message);
            await Execute("Накъде", "DROP VIEW a_second", "DROP VIEW z_first");
            Assert.Contains("holding", (await Assert.ThrowsAsync<InvalidOperationException>(() => to.CopyAsync(from, plan.Names, plan, true, progress, default))).Message);
            Assert.Equal("0", await Execute("Накъде", "SELECT COUNT(*) FROM [Склад].parts"));
            await Execute("Накъде", "DROP TABLE holds");
            await to.CopyAsync(from, plan.Names, plan, true, progress, default);
            Assert.Equal("3", await Execute("Накъде", "SELECT COUNT(*) FROM [Склад].parts"));

            // Схема под ново име в същата база. Външните ключове и функциите сочат към новата.
            plan = await from.PlanCopyAsync(from, "Склад", null, "Нов склад", default);
            // Процедурата ползва типа от старата схема и това се казва.
            Assert.StartsWith("work:", Assert.Single((await from.CopyAsync(from, plan.Names, plan, true, progress, default)).Warnings));
            Assert.Equal("Нов склад", await Execute("Откъде", "SELECT OBJECT_SCHEMA_NAME(referenced_object_id) FROM sys.foreign_keys WHERE schema_id = SCHEMA_ID(N'Нов склад') AND name = 'to_goods'"));

            // Само структурата на избрани таблици, без редовете и номерата им.
            plan = await to.PlanCopyAsync(from, "dbo", ["emptied", "heap"], "само", default);
            Assert.True(plan.NewDatabase);
            Assert.Equal(0, (await to.CopyAsync(from, plan.Names, plan, false, progress, default)).Rows);
            await Execute("Накъде", "INSERT INTO [само].emptied VALUES (1)");
            Assert.Equal("1", await Execute("Накъде", "SELECT id FROM [само].emptied"));
        }
        finally
        {
            server.Disconnect();
            Directory.Delete(folder, true);
        }
        await Drop("Откъде", "Накъде");
    }
}
