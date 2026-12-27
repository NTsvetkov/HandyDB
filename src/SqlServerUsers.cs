using System.Globalization;
using Microsoft.Data.SqlClient;

namespace HandyDb;

internal sealed partial class SqlServerBrowser
{
    /// <summary>Името на базата, към която е тази връзка.</summary>
    public string DatabaseName => database;

    /// <summary>Входовете са общи за сървъра, но потребителите и правата са отделни във всяка база.</summary>
    public Task<MsAccess> AccessAsync(string name, CancellationToken cancellationToken) =>
        (server ?? this).Inside(name).UseAsync((connection, token) => ReadAccessAsync(connection, null, token), cancellationToken);

    private static async Task<MsAccess> ReadAccessAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken token)
    {
        Task<List<T>> Read<T>(string sql, Func<SqlDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token, 60);
        var (current, name, sees) = (await Read("SELECT SUSER_SNAME(), DB_NAME(), COALESCE(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION'), 0)",
            reader => (reader.GetString(0), reader.GetString(1), reader.GetInt32(2) == 1))).Single();
        var logins = await Read("""
            SELECT name, RTRIM(type), is_disabled, CONVERT(varchar(200), sid, 1) FROM sys.server_principals WHERE type IN ('S', 'U', 'G', 'E', 'X') ORDER BY name
            """, reader => (Name: reader.GetString(0), Type: reader.GetString(1)[0], Disabled: reader.GetBoolean(2), Sid: reader.GetString(3)));
        var serverRoles = await Read("SELECT name FROM sys.server_principals WHERE type = 'R' AND name <> 'public' ORDER BY principal_id", reader => reader.GetString(0));
        var serverMembers = await Read("""
            SELECT r.name, m.name FROM sys.server_role_members x JOIN sys.server_principals r ON r.principal_id = x.role_principal_id JOIN sys.server_principals m ON m.principal_id = x.member_principal_id
            """, reader => (reader.GetString(0), reader.GetString(1)));
        var serverRights = await Read("""
            SELECT g.name, p.state_desc, p.permission_name FROM sys.server_permissions p JOIN sys.server_principals g ON g.principal_id = p.grantee_principal_id
            WHERE p.class = 100 AND p.type <> 'COSQ' AND g.type <> 'R' ORDER BY g.name, p.permission_name
            """, reader => (reader.GetString(0), $"{reader.GetString(1).Replace("_WITH_GRANT_OPTION", "")} {reader.GetString(2)}"));
        var users = await Read("""
            SELECT name, RTRIM(type), COALESCE(CONVERT(varchar(200), sid, 1), ''), is_fixed_role, CAST(CASE WHEN authentication_type = 2 THEN 1 ELSE 0 END AS bit)
            FROM sys.database_principals WHERE type IN ('S', 'U', 'G', 'E', 'X', 'R') AND name NOT IN ('sys', 'INFORMATION_SCHEMA') ORDER BY name
            """, reader => (Name: reader.GetString(0), Type: reader.GetString(1)[0], Sid: reader.GetString(2), Fixed: reader.GetBoolean(3), Contained: reader.GetBoolean(4)));
        var members = await Read("""
            SELECT r.name, m.name FROM sys.database_role_members x JOIN sys.database_principals r ON r.principal_id = x.role_principal_id JOIN sys.database_principals m ON m.principal_id = x.member_principal_id
            """, reader => (reader.GetString(0), reader.GetString(1)));

        List<MsAccount> accounts = [];
        foreach (var login in logins)
            accounts.Add(new(login.Name, users.FirstOrDefault(user => user.Type != 'R' && user.Sid == login.Sid).Name, login.Type, Disabled: login.Disabled));
        foreach (var user in users.Where(user => user.Type == 'R' || logins.All(login => login.Sid != user.Sid)))
            accounts.Add(new(null, user.Name, user.Type, user.Fixed, Contained: user.Contained));

        Dictionary<MsPlace, string> places = new() { [MsPlace.Whole] = "" }, owners = [];
        foreach (var (schema, owner) in await Read("""
            SELECT name, USER_NAME(principal_id) FROM sys.schemas WHERE schema_id < 16384 AND name NOT IN ('sys', 'INFORMATION_SCHEMA', 'guest')
            """, reader => (reader.GetString(0), reader.IsDBNull(1) ? "" : reader.GetString(1))))
        {
            var place = new MsPlace(MsKind.Schema, schema);
            (places[place], owners[place]) = ("", owner);
        }
        foreach (var (schema, item, type, owner) in await Read("""
            SELECT s.name, o.name, RTRIM(o.type), USER_NAME(o.principal_id) FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF')
            """, reader => (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3))))
        {
            var place = new MsPlace(MsKind.Object, schema, item);
            places[place] = type;
            if (owner is not null)
                owners[place] = owner;
        }

        var rights = await Read("""
            SELECT CAST(p.class AS int), COALESCE(s.name, t.name, N''), COALESCE(o.name, N''), USER_NAME(p.grantee_principal_id), p.permission_name, p.state, c.name
            FROM sys.database_permissions p
                LEFT JOIN sys.schemas s ON p.class = 3 AND s.schema_id = p.major_id
                LEFT JOIN sys.objects o ON p.class = 1 AND o.object_id = p.major_id AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF') AND o.is_ms_shipped = 0
                LEFT JOIN sys.schemas t ON t.schema_id = o.schema_id
                LEFT JOIN sys.columns c ON p.class = 1 AND c.object_id = p.major_id AND c.column_id = p.minor_id AND p.minor_id > 0
            WHERE p.class = 0 OR p.class = 3 AND s.schema_id IS NOT NULL OR p.class = 1 AND o.object_id IS NOT NULL
            ORDER BY p.class, p.major_id, p.minor_id, p.permission_name
            """, reader => (Place: new MsPlace(reader.GetInt32(0) switch { 0 => MsKind.Database, 3 => MsKind.Schema, _ => MsKind.Object }, reader.GetString(1), reader.GetString(2)),
                User: reader.GetString(3), Privilege: reader.GetString(4), State: reader.GetString(5)[0], Column: reader.IsDBNull(6) ? "" : Quote(reader.GetString(6))));
        return new MsAccess(name, connection.ServerVersion, current, sees, accounts, serverRoles, serverMembers, serverRights, members, places, owners,
            rights.GroupBy(right => (right.Place, right.User, right.Privilege, right.State, Whole: right.Column.Length == 0))
                .Select(group => new MsRight(group.Key.Place, group.Key.User, group.Key.Privilege, group.Key.State, string.Join(", ", group.Select(right => right.Column).Where(column => column.Length > 0)))).ToArray());
    }

    /// <summary>Изпълнява всички промени в една транзакция и проверява дали правата са станали точно каквито са поискани.</summary>
    public async Task ChangeUsersAsync(MsAccess reviewed, IReadOnlyList<(MsDraft Draft, UserPlan Plan)> changes, Action<string>? ownPassword = null)
    {
        var main = server ?? this;
        var old = new SqlConnectionStringBuilder(main.connectionString).Password;
        var statements = changes.SelectMany(change => change.Plan.Statements).ToArray();
        await main.Inside(reviewed.Database).InOneAsync(async (connection, transaction, token) =>
        {
            var now = await ReadAccessAsync(connection, transaction, token);
            foreach (var (draft, plan) in changes)
                if (plan.Before is not null && !now.Lines(draft.Account.Key).SequenceEqual(plan.Before))
                    throw new InvalidOperationException(Tr($"{draft.Account.Label} е променен след прегледа. Нищо не е изпълнено. Обнови и прегледай отново."));
            foreach (var statement in statements)
                await RunShownAsync(connection, transaction, statement, statement.OwnPassword is null ? "" : $" OLD_PASSWORD = N'{old.Replace("'", "''")}'", token);
            // Правото може да е дадено от друг. Сървърът не го отнема и не казва.
            now = await ReadAccessAsync(connection, transaction, token);
            foreach (var (draft, _) in changes)
                foreach (var place in draft.Changed.Where(now.Places.ContainsKey))
                {
                    var user = draft.Account is { IsRole: true, IsEveryone: false } ? draft.Name.Trim() : draft.User;
                    var real = now.Rights.Where(right => right.User == user && right.Place == place && right.Columns.Length == 0).Select(right => (right.Privilege, right.State)).ToHashSet();
                    var wanted = draft.Now(place).Select(right => (right.Key, right.Value)).ToHashSet();
                    if (!wanted.SetEquals(real))
                        throw new InvalidOperationException(Tr($"Сървърът не прие промяната на {string.Join(", ", wanted.Except(real).Concat(real.Except(wanted)).Select(right => right.Item1).Distinct())} за " +
                            $"{place.FullName}. Правото може да е дадено от друг потребител и само той може да го отнеме. Нищо не е променено."));
                }
        });
        if (statements.Select(statement => statement.OwnPassword).LastOrDefault(password => password is not null) is { } changed)
        {
            main.UsePassword(changed);
            ownPassword?.Invoke(changed);
        }
    }

    private Task InOneAsync(Func<SqlConnection, SqlTransaction, CancellationToken, Task> work) => ExecuteAsync([], work, Tr("Нищо не е променено."), default);

    private static async Task RunShownAsync(SqlConnection connection, SqlTransaction transaction, UserStatement statement, string end, CancellationToken token)
    {
        try
        {
            await RunAsync(connection, transaction, statement.Sql + end, token);
        }
        catch (SqlException error) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException(Tr($"{Refusal(error)}{error.Errors[0].Message} Нищо не е променено. Спря на: {statement.Shown}"), error);
        }
    }

    private void UsePassword(string password)
    {
        foreach (var browser in opened.Values.Append(this))
        {
            using (var connection = new SqlConnection(browser.connectionString))
                SqlConnection.ClearPool(connection);
            browser.connectionString = new SqlConnectionStringBuilder(browser.connectionString) { Password = password }.ConnectionString;
        }
    }

    /// <summary>
    /// Изтриването на вход не маха потребителите му в базите и те остават без вход. Затова първо се махат те, а схемите им стават на dbo.
    /// </summary>
    public Task<UserPlan> PlanDropUserAsync(MsAccess access, MsAccount account, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (account.Login is not null && account.Login == access.Current)
            throw new InvalidOperationException(Tr("Това е входът, с който си свързан. Не може да се изтрие оттук."));
        if (account.System || account.IsEveryone || account.Login == "sa" || account is { Login: null, IsOwner: true })
            throw new InvalidOperationException(Tr($"{account.Label} е част от сървъра и не може да се изтрие."));
        return (server ?? this).Inside(access.Database).UseAsync(async (connection, token) =>
        {
            Task<List<T>> Read<T>(string sql, Func<SqlDataReader, T> read, params (string, object)[] parameters) => ReadAsync(connection, null, sql, read, token, 60, parameters);
            List<string> warnings = [];
            List<UserStatement> statements = [];
            async Task Remove(string name, string user, string word)
            {
                var place = Quote(name);
                List<string> lines = [$"USE {place}"];
                foreach (var schema in await Read($"SELECT s.name FROM {place}.sys.schemas s JOIN {place}.sys.database_principals p ON p.principal_id = s.principal_id WHERE p.name = @name", reader => reader.GetString(0), ("@name", user)))
                    lines.Add($"ALTER AUTHORIZATION ON SCHEMA::{Quote(schema)} TO [dbo]");
                foreach (var role in await Read($"SELECT r.name FROM {place}.sys.database_principals r JOIN {place}.sys.database_principals p ON p.principal_id = r.owning_principal_id WHERE r.type = 'R' AND p.name = @name AND r.name <> @name",
                    reader => reader.GetString(0), ("@name", user)))
                    lines.Add($"ALTER AUTHORIZATION ON ROLE::{Quote(role)} TO [dbo]");
                if (lines.Count > 1)
                    warnings.Add(Tr($"Схемите и ролите на {user} в {name} остават и стават на dbo."));
                lines.Add($"DROP {word} {Quote(user)}");
                statements.Add(new(string.Join(";\n", lines)));
            }

            if (account.IsRole)
            {
                var members = access.Members.Where(item => item.Role == account.User).Select(item => item.Member).ToArray();
                statements.AddRange(members.Select(member => new UserStatement($"ALTER ROLE {Quote(account.User!)} DROP MEMBER {Quote(member)}")));
                if (members.Length > 0)
                    warnings.Add(Tr($"Правата, които идват от нея, губят и членовете ѝ: {MySqlBrowser.Some(members)}."));
                await Remove(access.Database, account.User!, "ROLE");
            }
            else if (account.Login is not { } login)
            {
                warnings.Add(Tr($"{account.User} се изтрива само от базата {access.Database}."));
                await Remove(access.Database, account.User!, "USER");
            }
            else
            {
                var sid = (await Read("SELECT CONVERT(varchar(200), SUSER_SID(@name), 1)", reader => reader.GetString(0), ("@name", login))).Single();
                var bases = await Read($"SELECT name, CAST(CASE WHEN state = 0 AND HAS_DBACCESS(name) = 1 THEN 1 ELSE 0 END AS bit), CAST(CASE WHEN owner_sid = {sid} THEN 1 ELSE 0 END AS bit) FROM sys.databases ORDER BY name",
                    reader => (Name: reader.GetString(0), Open: reader.GetBoolean(1), Owned: reader.GetBoolean(2)));
                foreach (var item in bases.Where(item => item.Open))
                    foreach (var user in await Read($"SELECT name FROM {Quote(item.Name)}.sys.database_principals WHERE sid = {sid} AND name <> 'dbo'", reader => reader.GetString(0)))
                        await Remove(item.Name, user, "USER");
                if (bases.Where(item => item.Owned).Select(item => item.Name).ToArray() is { Length: > 0 } owned)
                {
                    var main = (await Read("SELECT SUSER_SNAME(0x01)", reader => reader.GetString(0))).Single();
                    statements.AddRange(owned.Select(name => new UserStatement($"ALTER AUTHORIZATION ON DATABASE::{Quote(name)} TO {Quote(main)}")));
                    warnings.Add(Tr($"Базите, на които е собственик, остават с данните си и стават на {main}: {MySqlBrowser.Some(owned)}."));
                }
                if (bases.Where(item => !item.Open).Select(item => item.Name).ToArray() is { Length: > 0 } closed)
                    warnings.Add(Tr($"Нямаш достъп до {MySqlBrowser.Some(closed)}. Ако там има негов потребител, той остава без вход."));
                warnings.Insert(0, Tr($"Сайтовете и програмите, които влизат с {login}, ще спрат.") + (account.Type == 'S' ? Tr(" Паролата не може да се върне.") : ""));
                if (access.IsAdmin(account) && !account.Disabled && access.Admins <= 1)
                    warnings.Insert(0, Tr("Това е последният вход с пълна власт, който може да влиза."));
                var active = (await Read($"SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE security_id = {sid}", reader => reader.GetInt32(0))).Single();
                if (active > 0)
                    warnings.Add(Tr($"В момента с {login} има отворени връзки: {active.ToString("N0", CultureInfo.CurrentCulture)}. Сървърът ще откаже, докато не се затворят."));
                statements.Add(new($"DROP LOGIN {Quote(login)}"));
            }
            return new UserPlan(new SqlUser(account.Label, "", Role: true), statements, warnings, access.Lines(account.Key));
        }, cancellationToken);
    }

    public Task DropUserAsync(MsAccess reviewed, MsAccount account, UserPlan plan) => (server ?? this).Inside(reviewed.Database).InOneAsync(async (connection, transaction, token) =>
    {
        if (!(await ReadAccessAsync(connection, transaction, token)).Lines(account.Key).SequenceEqual(plan.Before!))
            throw new InvalidOperationException(Tr($"{account.Label} е променен след прегледа. Нищо не е изпълнено. Обнови и прегледай отново."));
        foreach (var statement in plan.Statements)
            await RunShownAsync(connection, transaction, statement, "", token);
    });
}
