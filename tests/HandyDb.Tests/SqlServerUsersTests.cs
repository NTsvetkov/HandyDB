using Microsoft.Data.SqlClient;

namespace HandyDb.Tests;

[Trait("Category", "Database")]
// Един след друг: сменят структурата в една и съща база на SQL Server и иначе се заключват взаимно.
[Collection("SQL Server")]
public sealed class SqlServerUsersTests
{
    private const string Base = "права";
    private const string Password = "Проба-Handy'1";

    private static async Task<string?> Execute(string database, string sql, string user = "sa", string password = "Handy-Test-Admin1")
    {
        var address = new SqlConnectionStringBuilder { DataSource = "127.0.0.1,33323", UserID = user, Password = password, TrustServerCertificate = true, Pooling = false, InitialCatalog = database };
        await using var connection = new SqlConnection(address.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static async Task Clean()
    {
        await Execute("master", $"IF DB_ID(N'{Base}') IS NOT NULL BEGIN ALTER DATABASE [{Base}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Base}] END");
        foreach (var login in new[] { "u_reader", "u_copy", "u_moved", "u_new", "u_self" })
            await Execute("master", $"IF SUSER_ID('{login}') IS NOT NULL DROP LOGIN [{login}]");
    }

    [Fact]
    public async Task Manages_logins_users_roles_and_rights()
    {
        await Clean();
        await Execute("master", $"CREATE DATABASE [{Base}]");
        foreach (var sql in new[] { "CREATE SCHEMA other", "CREATE TABLE dbo.t (id int PRIMARY KEY, secret int)", "CREATE TABLE other.t (id int)", "INSERT dbo.t VALUES (1, 2)", "CREATE PROCEDURE dbo.p AS SELECT 5" })
            await Execute(Base, sql);
        var server = new SqlServerBrowser("Тест", "127.0.0.1", 33323, "sa", "Handy-Test-Admin1", "", allowWrites: true);
        var whole = MsPlace.Whole;
        var table = new MsPlace(MsKind.Object, "dbo", "t");
        async Task<UserPlan> Change(string key, Action<MsDraft> edit, MsAccount? added = null)
        {
            var access = await server.AccessAsync(Base, default);
            var draft = new MsDraft(access, added ?? access.Find(key)!, added is not null);
            edit(draft);
            var plan = draft.Plan();
            await server.ChangeUsersAsync(access, [(draft, plan)]);
            // Записаното се чете обратно без разлика, а прегледът показва заявки, които сървърът приема.
            Assert.Equal(0, new MsDraft(await server.AccessAsync(Base, default), added ?? access.Find(key)!).Changes);
            return plan;
        }
        try
        {
            // Нов вход с четене в базата.
            var plan = await Change("", draft => { draft.Password = Password; draft.Set(whole, MsAccess.Read); }, new MsAccount("u_reader", null, 'S'));
            Assert.Equal(["CREATE LOGIN [u_reader] WITH PASSWORD = '••••••'", "CREATE USER [u_reader] FOR LOGIN [u_reader]", "GRANT SELECT TO [u_reader]"], plan.Statements.Select(item => item.Shown));
            Assert.Equal("2", await Execute(Base, "SELECT secret FROM dbo.t", "u_reader", Password));
            await Assert.ThrowsAsync<SqlException>(() => Execute(Base, "DELETE dbo.t", "u_reader", Password));

            // Забраната е по-силна и първото щракване я маха.
            await Execute(Base, "DENY SELECT ON dbo.t TO u_reader; GRANT SELECT ON dbo.t (id) TO u_reader");
            var now = await server.AccessAsync(Base, default);
            var reader = new MsDraft(now, now.Find("L:u_reader")!);
            Assert.Equal(RightState.Denied, reader.State(table, "SELECT"));
            Assert.Equal(RightState.Given, reader.State(whole, "SELECT"));
            Assert.Equal(RightState.Inherited, reader.State(new(MsKind.Object, "other", "t"), "SELECT"));
            plan = await Change("L:u_reader", draft => draft.Toggle(table, "SELECT"));
            Assert.Equal("REVOKE SELECT ON [dbo].[t] FROM [u_reader]", plan.Statements[0].Shown);
            Assert.Equal("1", await Execute(Base, "SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = USER_ID('u_reader') AND minor_id > 0"));

            // Роля, член и дублиране.
            await Change("", draft => draft.Set(new(MsKind.Schema, "dbo"), MsAccess.Write), new MsAccount(null, "writers", 'R'));
            await Change("L:u_reader", draft => { draft.SetRole("writers", true); draft.Set(whole, []); draft.Toggle(whole, "CONNECT"); });
            await Execute(Base, "INSERT dbo.t VALUES (2, 3)", "u_reader", Password);
            await Assert.ThrowsAsync<SqlException>(() => Execute(Base, "SELECT * FROM other.t", "u_reader", Password));
            now = await server.AccessAsync(Base, default);
            Assert.Equal("ролята writers", new MsDraft(now, now.Find("L:u_reader")!).Source(table, "INSERT"));
            await Change("", draft => { draft.Password = Password; draft.CopyFrom(now.Find("L:u_reader")!); }, new MsAccount("u_copy", null, 'S'));
            await Execute(Base, "INSERT dbo.t VALUES (3, 3)", "u_copy", Password);

            // Преименуване, нова парола, роля на сървъра, спиране и процедура.
            await Change("L:u_copy", draft => { draft.Name = "u_moved"; draft.Password = Password + "2"; draft.ServerRoles.Add("dbcreator"); draft.Toggle(new(MsKind.Object, "dbo", "p"), "EXECUTE"); });
            Assert.Equal("5", await Execute(Base, "EXEC dbo.p", "u_moved", Password + "2"));
            await Change("L:u_moved", draft => draft.Disabled = true);
            await Assert.ThrowsAsync<SqlException>(() => Execute(Base, "SELECT 1", "u_moved", Password + "2"));

            // Право с GRANT OPTION, дадено нататък.
            await Execute(Base, "GRANT SELECT ON dbo.t TO u_reader WITH GRANT OPTION; EXECUTE AS USER = 'u_reader'; GRANT SELECT ON dbo.t TO writers; REVERT");
            plan = await Change("L:u_reader", draft => draft.Toggle(table, "SELECT"));
            Assert.EndsWith(" CASCADE", plan.Statements[0].Shown);

            // Слаба парола: нищо не остава.
            var weak = await Assert.ThrowsAsync<InvalidOperationException>(() => Change("", draft => { draft.Password = "a"; draft.Set(whole, null); }, new MsAccount("u_new", null, 'S')));
            Assert.StartsWith("Паролата е твърде слаба", weak.Message);
            Assert.DoesNotContain("N'a'", weak.Message);
            Assert.Equal("", await Execute("master", "SELECT SUSER_ID('u_new')"));

            // Обикновен потребител сменя своята парола и продължава с нея.
            await Change("", draft => { draft.Password = Password; draft.Set(whole, null); }, new MsAccount("u_self", null, 'S'));
            var self = new SqlServerBrowser("Аз", "127.0.0.1", 33323, "u_self", Password, Base, allowWrites: true);
            var mine = await self.AccessAsync(Base, default);
            Assert.False(mine.SeesAll);
            var own = new MsDraft(mine, mine.Find("L:u_self")!) { Password = Password + "3" };
            string? remembered = null;
            await self.ChangeUsersAsync(mine, [(own, own.Plan())], password => remembered = password);
            Assert.Equal(Password + "3", remembered);
            await self.AccessAsync(Base, default);
            self.Disconnect();

            // Потребител, останал без вход след пренасяне на базата, се свързва наново.
            await Execute("master", "DROP LOGIN u_self");
            now = await server.AccessAsync(Base, default);
            Assert.False(new MsDraft(now, now.Find("U:u_self")!).CanLink);
            await Execute("master", $"CREATE LOGIN u_self WITH PASSWORD = N'{Password.Replace("'", "''")}'");
            now = await server.AccessAsync(Base, default);
            Assert.True(new MsDraft(now, now.Find("U:u_self")!).CanLink);
            Assert.Contains("вече има потребител", Assert.Throws<InvalidOperationException>(() => { var draft = new MsDraft(now, now.Find("L:u_self")!); draft.Set(whole, MsAccess.Read); draft.Plan(); }).Message);
            var link = new MsDraft(now, now.Find("U:u_self")!) { Link = true };
            await server.ChangeUsersAsync(now, [(link, link.Plan())]);
            Assert.Equal("1", await Execute(Base, "SELECT 1", "u_self", Password));

            // Изтриването маха и потребителя във всяка база, а схемата и базата му остават.
            await Execute(Base, "ALTER AUTHORIZATION ON SCHEMA::other TO u_reader");
            
            now = await server.AccessAsync(Base, default);
            foreach (var key in new[] { "U:writers", "L:u_reader", "L:u_moved", "L:u_self" })
            {
                now = await server.AccessAsync(Base, default);
                var account = now.Find(key)!;
                await server.DropUserAsync(now, account, await server.PlanDropUserAsync(now, account, default));
                Assert.Null((await server.AccessAsync(Base, default)).Find(key));
            }
            Assert.Equal("0", await Execute(Base, "SELECT COUNT(*) FROM sys.database_principals WHERE name LIKE 'u[_]%' OR name = 'writers'"));
            Assert.Equal("dbo", await Execute(Base, "SELECT USER_NAME(principal_id) FROM sys.schemas WHERE name = 'other'"));

            // Собственик на база: тя става на sa.
            await Execute("master", $"CREATE LOGIN u_new WITH PASSWORD = N'{Password.Replace("'", "''")}'; ALTER AUTHORIZATION ON DATABASE::[{Base}] TO u_new");
            now = await server.AccessAsync(Base, default);
            Assert.Equal("dbo", now.Find("L:u_new")!.User);
            await server.DropUserAsync(now, now.Find("L:u_new")!, await server.PlanDropUserAsync(now, now.Find("L:u_new")!, default));
            Assert.Equal("sa", await Execute("master", $"SELECT SUSER_SNAME(owner_sid) FROM sys.databases WHERE name = N'{Base}'"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => server.PlanDropUserAsync(now, now.Find("L:sa")!, default));
        }
        finally
        {
            server.Disconnect();
        }
        await Clean();
    }
}
