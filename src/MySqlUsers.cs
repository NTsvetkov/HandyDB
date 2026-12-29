using System.Globalization;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace HandyDb;

/// <param name="Limited">Защо се вижда само собственият потребител. Null, когато се виждат всички.</param>
internal sealed record UserList(UserServer Server, SqlUser Current, IReadOnlyList<SqlUser> Users, string? Limited)
{
    public int Admins => Users.Count(user => user is { Admin: true, Locked: false, Role: false, System: false });
}

internal sealed partial class MySqlBrowser
{
    private static readonly string[] SystemUsers = ["mysql.session", "mysql.sys", "mysql.infoschema", "mariadb.sys", "PUBLIC"];
    // Методите с парола, които програмата може да зададе.
    private static readonly string[] PasswordPlugins = ["caching_sha2_password", "mysql_native_password", "sha256_password", "ed25519"];

    public async Task<UserList> UsersAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenStrictAsync();
        return await ReadUsersAsync(connection, linked.Token);
    }

    private static async Task<UserList> ReadUsersAsync(MySqlConnection connection, CancellationToken token)
    {
        var variables = (await ReadAsync(connection,
            "SHOW VARIABLES WHERE Variable_name IN ('version', 'partial_revokes', 'lower_case_table_names')", token)).ToDictionary(row => row[0]!, row => row[1] ?? "");
        var text = variables["version"];
        var maria = text.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        var version = Regex.Match(text.StartsWith("5.5.5-", StringComparison.Ordinal) && maria ? text[6..] : text, @"\d+\.\d+(\.\d+)?");
        var privileges = (await ReadAsync(connection, "SHOW PRIVILEGES", token))
            .Select(row => (Name: row[0]!.ToUpperInvariant(), Comment: row[2] ?? "")).Where(item => item.Name is not ("USAGE" or "PROXY")).ToArray();
        var plugins = (await ReadAsync(connection,
            "SELECT PLUGIN_NAME FROM information_schema.PLUGINS WHERE PLUGIN_TYPE = 'AUTHENTICATION' AND PLUGIN_STATUS = 'ACTIVE'", token))
            .Select(row => row[0]!).ToHashSet();
        var server = new UserServer(maria, Version.Parse(version.Value), variables.GetValueOrDefault("partial_revokes") == "ON",
            variables.GetValueOrDefault("lower_case_table_names") is "1" or "2", privileges,
            // При MariaDB обичайният метод е първи. В MySQL 8.4 mysql_native_password е изключен и не се предлага.
            PasswordPlugins.Where(plugins.Contains).OrderByDescending(name => name == (maria || Version.Parse(version.Value).Major < 8 ? "mysql_native_password" : "caching_sha2_password")).ToArray());

        var own = (await ReadAsync(connection, "SELECT CURRENT_USER()", token))[0][0]!;
        var at = own.LastIndexOf('@');
        var current = new SqlUser(own[..at], own[(at + 1)..]);

        try
        {
            // Колоните са различни във всяка версия. Хешът на паролата не се чете.
            var columns = (await ReadAsync(connection, "SHOW COLUMNS FROM mysql.user", token)).Select(row => row[0]!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string Column(string name, string missing = "''") => columns.Contains(name) ? name : missing;
            var admin = string.Join(" AND ", new[] { "Select_priv", "Update_priv", "Drop_priv", "Create_user_priv", "Grant_priv", "Super_priv" }
                .Where(columns.Contains).Select(name => $"{name} = 'Y'"));
            var rows = await ReadAsync(connection, $"SELECT User, Host, {Column("is_role")}, {Column("account_locked")}, {admin} FROM mysql.user ORDER BY User, Host", token);
            HashSet<string> locked = [], roles = [];
            // Тези таблици ги има само в част от версиите.
            if (maria)
                locked = await Try("SELECT CONCAT(User, '@', Host) FROM mysql.global_priv WHERE JSON_VALUE(Priv, '$.account_locked') = 1");
            else
                roles = await Try("SELECT DISTINCT CONCAT(FROM_USER, '@', FROM_HOST) FROM mysql.role_edges");
            var users = rows.Select(row => new SqlUser(row[0]!, row[1]!, row[2] == "Y" || roles.Contains($"{row[0]}@{row[1]}"),
                SystemUsers.Contains(row[0]!), row[3] == "Y" || locked.Contains($"{row[0]}@{row[1]}"), row[4] == "1")).ToArray();
            return new UserList(server, users.FirstOrDefault(user => user.Is(current)) ?? current, users, null);

            async Task<HashSet<string>> Try(string sql)
            {
                try
                {
                    return (await ReadAsync(connection, sql, token)).Select(row => row[0]!).ToHashSet();
                }
                catch (MySqlException)
                {
                    return [];
                }
            }
        }
        catch (MySqlException error) when (error.ErrorCode is MySqlErrorCode.TableAccessDenied or MySqlErrorCode.DatabaseAccessDenied or MySqlErrorCode.ColumnAccessDenied)
        {
            return new UserList(server, current, [current],
                Tr($"{current.Label} няма право да вижда другите потребители, затова тук са само неговите права. За останалите сървърът иска SELECT върху базата mysql."));
        }
    }

    public async Task<UserDetails> UserAsync(UserList list, SqlUser user, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenStrictAsync();
        var grants = UserGrants.Parse(await GrantLinesAsync(connection, user, user.Is(list.Current), linked.Token), list.Server);
        string? create = null;
        try
        {
            if (!user.Role)
                create = (await ReadAsync(connection, $"SHOW CREATE USER {(user.Is(list.Current) ? "CURRENT_USER()" : user.Account)}", linked.Token))[0][0];
        }
        catch (MySqlException)
        {
            // Няма го преди MySQL 5.7 и MariaDB 10.2.
        }
        var plugin = Regex.Match(create ?? "", @"\bIDENTIFIED (?:WITH|VIA) '?(\w+)").Groups[1].Value;
        if (plugin.Length == 0 && create is not null && list.Server.MariaDb)
            plugin = "mysql_native_password";

        // Правата остават на сървъра и след изтриване на базата или таблицата.
        var tables = grants.Rights.Keys.Where(scope => scope.IsTable).ToArray();
        var names = (await ReadAsync(connection, "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA", linked.Token)).Select(row => row[0]!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        foreach (var schema in tables.Select(scope => scope.Database).Distinct().Where(names.Contains))
            found.UnionWith((await ReadAsync(connection, "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema", linked.Token, ("@schema", schema)))
                .Select(row => $"{schema}.{row[0]}"));
        var missing = list.Limited is not null ? [] : grants.Rights.Keys.Where(scope => scope.IsTable ? !found.Contains($"{scope.Database}.{scope.Table}")
            : !scope.IsServer && !list.Server.IsWide(scope) && !names.Contains(scope.Schema)).Select(scope => scope.Sql).ToHashSet();
        return new UserDetails(user, grants, create, plugin, missing);
    }

    /// <summary>Правата на всички, за прегледа кой има достъп.</summary>
    public async Task<IReadOnlyList<UserDetails>> AllGrantsAsync(UserList list, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenStrictAsync();
        List<UserDetails> all = [];
        foreach (var user in list.Users.Where(user => !user.System))
            all.Add(new UserDetails(user, UserGrants.Parse(await GrantLinesAsync(connection, user, user.Is(list.Current), linked.Token), list.Server), null, "", new HashSet<string>()));
        return all;
    }

    private static async Task<IReadOnlyList<string>> GrantLinesAsync(MySqlConnection connection, SqlUser user, bool own, CancellationToken token) =>
        // Собствените права се виждат и без достъп до базата mysql.
        (await ReadAsync(connection, own ? "SHOW GRANTS" : $"SHOW GRANTS FOR {user.Account}", token)).Select(row => row[0]!).ToArray();

    /// <summary>Какво ползва потребителя в момента и какво ще спре без него.</summary>
    public async Task<UserPlan> PlanDropUserAsync(UserList list, UserDetails details, CancellationToken cancellationToken)
    {
        RequireWrites();
        var user = details.User;
        if (user.Is(list.Current))
            throw new InvalidOperationException(Tr("Това е потребителят, с който си свързан. Не може да се изтрие оттук."));
        if (user.System || user.Role)
            throw new InvalidOperationException(Tr($"{user.Label} е {(user.Role ? Tr("роля") : Tr("служебен потребител на сървъра"))} и не може да се трие оттук."));
        List<string> warnings = [Tr($"Сайтовете и програмите, които влизат с {user.Label}, ще спрат. Паролата не може да се върне.")];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await OpenStrictAsync();
        if (user.Admin && !user.Locked && list.Admins <= 1)
            warnings.Insert(0, Tr("Това е последният потребител с всички права, който може да влиза."));
        if (await CountAsync("SELECT COUNT(*) FROM information_schema.PROCESSLIST WHERE USER = @name", ("@name", user.Name)) is > 0 and var active)
            warnings.Add(Tr($"В момента има отворени връзки с името {user.Name}: {active:N0}. Те остават, докато не се затворят."));
        var definer = ("@definer", (string?)$"{user.Name}@{user.Host}");
        if (await CountAsync("""
            SELECT (SELECT COUNT(*) FROM information_schema.VIEWS WHERE DEFINER = @definer) + (SELECT COUNT(*) FROM information_schema.ROUTINES WHERE DEFINER = @definer) +
                (SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE DEFINER = @definer) + (SELECT COUNT(*) FROM information_schema.EVENTS WHERE DEFINER = @definer)
            """, definer) is > 0 and var objects)
            warnings.Add(Tr($"Изгледи, процедури, тригери и събития, създадени от него: {objects:N0}. Без него те може да спрат да работят."));
        return new UserPlan(user, [new($"DROP USER {user.Account}")], warnings, details.Grants.Lines);

        async Task<long> CountAsync(string sql, params (string, string?)[] parameters)
        {
            try
            {
                return long.Parse((await ReadAsync(connection, sql, linked.Token, parameters))[0][0]!, CultureInfo.InvariantCulture);
            }
            catch (MySqlException)
            {
                return 0;
            }
        }
    }

    /// <summary>Изпълнява прегледаните заявки. Сървърът не може да ги отмени, затова при грешка казва докъде е стигнал.</summary>
    /// <param name="ownPassword">Получава новата парола, ако е сменена на потребителя, с който програмата е свързана.</param>
    public async Task ChangeUsersAsync(IReadOnlyList<UserPlan> plans, Action<string>? ownPassword = null)
    {
        RequireWrites();
        await using var connection = await OpenStrictAsync();
        var list = await ReadUsersAsync(connection, lifetime.Token);
        foreach (var plan in plans)
        {
            var exists = list.Users.Any(user => user.Is(plan.User));
            if (plan.Before is null && exists)
                throw new InvalidOperationException(Tr($"Вече има потребител {plan.User.Label}. Нищо не е изпълнено."));
            if (plan.Before is not null && (!exists || !(await GrantLinesAsync(connection, plan.User, plan.User.Is(list.Current), lifetime.Token)).SequenceEqual(plan.Before)))
                throw new InvalidOperationException(Tr($"{plan.User.Label} е променен след прегледа. Нищо не е изпълнено. Обнови и прегледай отново."));
        }

        var statements = plans.SelectMany(plan => plan.Statements).ToArray();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET SESSION lock_wait_timeout = 10";
        await command.LoggedAsync(run => run.ExecuteNonQueryAsync(lifetime.Token));
        for (var done = 0; done < statements.Length; done++)
            try
            {
                command.CommandText = statements[done].Sql;
                await command.LoggedAsync(run => run.ExecuteNonQueryAsync(lifetime.Token));
                if (statements[done].OwnPassword is { } changed)
                {
                    UsePassword(changed);
                    ownPassword?.Invoke(changed);
                }
            }
            catch (MySqlException error)
            {
                // Съобщението не бива да показва паролата, ако сървърът цитира заявката.
                var reason = UserGrants.Hide(error.Message).TrimEnd('.', ' ') + ".";
                throw new UserChangeException(reason + (done == 0 ? Tr(" Нищо не е променено.")
                    : Tr($" Изпълнени са {done} от {statements.Length} заявки. Спря на: {statements[done].Shown}")), done);
            }
    }

    /// <summary>Следващите връзки влизат с новата парола.</summary>
    private void UsePassword(string password)
    {
        using (var old = Connect())
            MySqlConnection.ClearPool(old);
        connectionString = new MySqlConnectionStringBuilder(connectionString) { Password = password }.ConnectionString;
    }
}
