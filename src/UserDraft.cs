namespace HandyDb;

/// <summary>Sql се изпълнява, а Shown се показва: в него паролата е скрита.</summary>
/// <param name="OwnPassword">Новата парола на собствения вход, за да продължи връзката с нея веднага след заявката.</param>
internal sealed record UserStatement(string Sql, string Shown, string? OwnPassword = null)
{
    public UserStatement(string sql) : this(sql, sql) { }

    /// <summary>Базата, в която се изпълнява, когато има значение. Само при PostgreSQL.</summary>
    public string? Database { get; init; }
}

/// <summary>Какво ще се изпълни за един потребител.</summary>
/// <param name="Before">SHOW GRANTS от прегледа. Null при нов потребител.</param>
internal sealed record UserPlan(SqlUser User, IReadOnlyList<UserStatement> Statements, IReadOnlyList<string> Warnings, IReadOnlyList<string>? Before);

/// <summary>Сървърът е отказал заявка по средата. Done е броят на вече изпълнените.</summary>
internal sealed class UserChangeException(string message, int done) : InvalidOperationException(message)
{
    public int Done { get; } = done;
}

/// <summary>Denied е само при SQL Server: забрана, която е по-силна от даденото другаде. Some е при ред за много таблици, когато правото е само за част от тях.</summary>
internal enum RightState { None, Inherited, Given, WillGive, WillTake, Some, Denied }

/// <summary>Потребителят, както е на сървъра.</summary>
/// <param name="Create">SHOW CREATE USER. Null при стар сървър, който го няма.</param>
internal sealed record UserDetails(SqlUser User, UserGrants Grants, string? Create, string Plugin, IReadOnlySet<string> Missing)
{
    /// <summary>Вход без парола, само от самия сървър.</summary>
    public bool Socket => Create?.Contains("unix_socket", StringComparison.OrdinalIgnoreCase) == true ||
        Create?.Contains("auth_socket", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>Желаното състояние на един потребител. Заявките се съставят от разликата с прочетеното.</summary>
internal sealed class UserDraft
{
    private readonly UserServer server;

    public UserDetails Original { get; }
    public SqlUser User => Original.User;
    public bool Own { get; }
    public Dictionary<GrantScope, HashSet<string>> Rights { get; }
    public string Name { get; set; }
    public string Host { get; set; }
    public string Password { get; set; } = "";
    public string Plugin { get; set; }
    public bool Locked { get; set; }

    public UserDraft(UserDetails original, UserServer server, bool own)
    {
        this.server = server;
        Original = original;
        Own = own;
        Rights = original.Grants.Rights.ToDictionary(item => item.Key, item => item.Value.ToHashSet());
        // Методи без парола, например unix_socket, не приемат нова парола. Тогава се предлага обичайният за сървъра.
        (Name, Host, Locked) = (User.Name, User.Host, User.Locked);
        Plugin = server.Plugins.Contains(original.Plugin) ? original.Plugin : server.Plugins.FirstOrDefault() ?? "";
    }

    /// <summary>Същите желания върху прясно прочетеното, след като част от заявките вече са изпълнени.</summary>
    public UserDraft Rebase(UserDetails now)
    {
        var draft = new UserDraft(now, server, Own) { Name = Name, Host = Host, Password = Password, Plugin = Plugin, Locked = Locked };
        foreach (var scope in draft.Rights.Keys.Except(Rights.Keys).ToArray())
            draft.Rights[scope] = [];
        foreach (var (scope, rights) in Rights)
            draft.Rights[scope] = rights.ToHashSet();
        return draft;
    }

    /// <summary>Ролите и служебните потребители само се показват.</summary>
    public bool ReadOnly => User.Role || User.System;

    private HashSet<string> Before(GrantScope scope) => Original.Grants.Rights.GetValueOrDefault(scope) ?? [];

    private bool Renamed => Name != User.Name || !Host.Equals(User.Host, StringComparison.OrdinalIgnoreCase);

    public int RightsChanged => Rights.Sum(item => item.Value.Count(name => !Before(item.Key).Contains(name)) +
        Before(item.Key).Count(name => !item.Value.Contains(name)));

    public int Changes => RightsChanged + (Renamed ? 1 : 0) + (Password.Length > 0 ? 1 : 0) + (Locked != User.Locked ? 1 : 0);

    /// <summary>По-горното ниво, от което идва правото. Null, ако не идва отникъде.</summary>
    public GrantScope? Source(GrantScope scope, string privilege)
    {
        if (scope.IsServer)
            return null;
        if (scope.IsTable && server.Applied(Rights.Where(item => item.Value.Count > 0).Select(item => item.Key), scope.Database) is { } database && Rights[database].Contains(privilege))
            return database;
        return Rights[GrantScope.Server].Contains(privilege) &&
            Original.Grants.Restrictions.GetValueOrDefault(scope.IsTable ? server.Exact(scope.Database) : scope.Database)?.Contains(privilege) != true ? GrantScope.Server : null;
    }

    public RightState State(GrantScope scope, string privilege)
    {
        var (now, was) = (Rights.GetValueOrDefault(scope)?.Contains(privilege) == true, Before(scope).Contains(privilege));
        return now ? was ? RightState.Given : RightState.WillGive : was ? RightState.WillTake
            : Source(scope, privilege) is not null ? RightState.Inherited : RightState.None;
    }

    /// <summary>Без тях собственият вход вече не може да поправи грешка.</summary>
    public bool IsProtected(GrantScope scope, string privilege) => Own && Before(scope).Contains(privilege) &&
        (scope.IsServer && privilege is "CREATE USER" or "SELECT" or UserServer.GrantOption && scope.IsServer || scope.Schema == "mysql");

    /// <summary>За изтрита таблица сървърът приема само отнемане.</summary>
    private bool CanHave(GrantScope scope, string privilege) => !scope.IsTable || !Original.Missing.Contains(scope.Sql) || Before(scope).Contains(privilege);

    public void Toggle(GrantScope scope, string privilege)
    {
        if (!Rights.TryGetValue(scope, out var rights))
            Rights[scope] = rights = [];
        if (!rights.Remove(privilege))
        {
            if (CanHave(scope, privilege))
                rights.Add(privilege);
        }
        else if (IsProtected(scope, privilege))
            rights.Add(privilege);
    }

    /// <summary>Готов набор: правата на реда стават точно тези.</summary>
    public void Set(GrantScope scope, IEnumerable<string> privileges)
    {
        var available = server.For(scope).Select(item => item.Name).ToHashSet();
        Rights[scope] = [.. privileges.Where(name => available.Contains(name) && CanHave(scope, name)), .. Before(scope).Where(name => IsProtected(scope, name))];
    }

    /// <summary>Редът за базата. Ако вече има по-широк, връща него, защото нов ред би го изместил и би отнел права.</summary>
    public GrantScope AddDatabase(string schema)
    {
        var scope = server.Applied(Rights.Keys, schema) ?? new GrantScope(server.Exact(schema), "");
        Rights.TryAdd(scope, []);
        return scope;
    }

    public GrantScope AddTable(string schema, string table)
    {
        var scope = Rights.Keys.FirstOrDefault(item => item.IsTable && item.Database.Equals(schema, server.Comparison) && item.Table.Equals(table, server.Comparison)) ??
            new GrantScope(schema, table);
        Rights.TryAdd(scope, []);
        return scope;
    }

    /// <param name="admins">Колко незаключени потребители могат да управляват останалите.</param>
    public UserPlan Plan(int admins)
    {
        if (ReadOnly)
            throw new InvalidOperationException(Tr($"{User.Label} е {(User.Role ? Tr("роля") : Tr("служебен потребител на сървъра"))} и засега само се показва."));
        if (Own && (Renamed || Locked && !User.Locked))
            throw new InvalidOperationException(Tr("Това е потребителят, с който си свързан. Оттук не може да се преименува или заключи."));
        if (Rights.Keys.Any(scope => Before(scope).Any(name => IsProtected(scope, name) && !Rights[scope].Contains(name))))
            throw new InvalidOperationException(Tr("Така потребителят, с който си свързан, вече няма да може да управлява правата."));

        List<UserStatement> give = [], take = [], login = [];
        List<string> warnings = [];
        foreach (var (scope, wanted) in Rights)
        {
            var before = Before(scope);
            var added = wanted.Except(before).ToArray();
            var removed = before.Except(wanted).ToArray();
            if (added.Length > 0)
            {
                // Кратката форма е за цял ред. При MySQL пълният списък на сървъра е над 60 права.
                var rest = added.Where(name => name != UserServer.GrantOption).ToHashSet();
                var all = rest.Count > 1 && server.All(scope).IsSubsetOf(wanted);
                give.Add(new($"GRANT {(all ? "ALL PRIVILEGES" : string.Join(", ", rest.DefaultIfEmpty("USAGE")))} ON {scope.Sql} TO {User.Account}" +
                    (added.Contains(UserServer.GrantOption) ? " WITH GRANT OPTION" : "")));
            }
            if (removed.Length == 0)
                continue;
            take.Add(new($"REVOKE {string.Join(", ", removed)} ON {scope.Sql} FROM {User.Account}"));
            // Сървърът маха и правото върху отделни колони, когато се отнема същото право за таблицата.
            foreach (var extra in Original.Grants.Extras.Where(item => item.Scope == scope))
            {
                var kept = extra.Columns.Where(item => removed.Contains(item.Privilege)).Select(item => $"{item.Privilege} {item.Columns}").ToArray();
                if (kept.Length > 0)
                    take.Add(new($"GRANT {string.Join(", ", kept)} ON {scope.Sql} TO {User.Account}"));
            }
        }
        foreach (var scope in Rights.Keys.Where(scope => server.IsWide(scope) && !Rights[scope].SetEquals(Before(scope))))
            warnings.Add(Tr($"Редът {scope.Database} съдържа _ или %, които за сървъра са заместващи знаци. Промяната важи за всички бази с подходящо име."));
        if (take.Count > 0)
            warnings.Add(Tr($"Програмите, които влизат с {User.Label}, губят отнетите права. Вече отворените им връзки може да ги пазят до ново свързване."));

        if (Password.Length > 0)
        {
            login.Add(server.PasswordStatement(User.Account, Plugin, Password) with { OwnPassword = Own ? Password : null });
            warnings.Add(Own ? Tr("Това е потребителят, с който си свързан. След смяната Handy DB влиза с новата парола и обновява запомнената. Всичко друго, което влиза с него, ще спре, докато не я смениш и там.")
                : Tr($"Сайтовете и програмите, които влизат с {User.Label}, ще спрат, докато не смениш паролата и в техните настройки."));
            if (Original.Socket)
                warnings.Add(Tr("Този потребител сега може да влиза и без парола от самия сървър. Новата парола заменя този начин, а служебни задачи на сървъра може да го ползват."));
        }
        if (Locked != User.Locked)
        {
            login.Add(new($"ALTER USER {User.Account} ACCOUNT {(Locked ? "LOCK" : "UNLOCK")}"));
            if (Locked)
                warnings.Add(Tr($"Никой няма да може да влиза с {User.Label}, докато не го отключиш. Вече отворените връзки остават."));
        }
        if (Renamed)
        {
            if (Name.Trim().Length == 0 || Host.Trim().Length == 0)
                throw new InvalidOperationException(Tr("Въведи име и хост."));
            login.Add(new($"RENAME USER {User.Account} TO {new SqlUser(Name.Trim(), Host.Trim()).Account}"));
            warnings.Add(Tr($"Програмите, които влизат с {User.Label}, ще спрат, ако новото име или хост не съвпада с техните. Изгледите и процедурите, създадени от него, също може да спрат."));
        }
        if (Own && take.Count > 0)
            warnings.Insert(0, Tr("Отнемаш права на потребителя, с който си свързан."));
        if (User.Admin && admins <= 1 && (Locked && !User.Locked || take.Count > 0))
            warnings.Insert(0, Tr("Това е последният потребител с всички права, който може да влиза."));
        return new UserPlan(User, [.. give, .. take, .. login], warnings, Original.Grants.Lines);
    }
}

/// <summary>Въведеното за нов потребител. From е потребителят, чиито права се копират.</summary>
internal sealed record NewUser(string Name, string Host, string Password, string Plugin, GrantScope? Scope, IReadOnlyList<string> Privileges, UserDetails? From);

internal static class UserSql
{
    public static readonly string[] Read = ["SELECT", "SHOW VIEW"];
    public static readonly string[] Write = [.. Read, "INSERT", "UPDATE", "DELETE"];

    private static UserStatement Secret(string start, string password, string end = "") =>
        new(start + UserGrants.Literal(password) + end, start + "'••••••'" + end);

    /// <summary>Запазва метода за вход: само IDENTIFIED BY го сменя с подразбиращия се за сървъра.</summary>
    private static UserStatement Identified(this UserServer server, string start, string plugin, string password) =>
        plugin.Length == 0 || server.MariaDb && (plugin == "mysql_native_password" || server.Version < new Version(10, 4)) ? Secret($"{start} IDENTIFIED BY ", password)
        : server.MariaDb ? Secret($"{start} IDENTIFIED VIA {plugin} USING PASSWORD(", password, ")")
        : server.Version < new Version(5, 7) ? Secret($"{start} IDENTIFIED BY ", password)
        : Secret($"{start} IDENTIFIED WITH {plugin} BY ", password);

    public static UserStatement PasswordStatement(this UserServer server, string account, string plugin, string password) =>
        server.Version < (server.MariaDb ? new Version(10, 2) : new Version(5, 7)) ? Secret($"SET PASSWORD FOR {account} = PASSWORD(", password, ")")
            : server.Identified($"ALTER USER {account}", plugin, password);

    public static UserPlan Create(this UserServer server, NewUser added)
    {
        var user = new SqlUser(added.Name, added.Host);
        List<UserStatement> statements = [server.Identified($"CREATE USER {user.Account}", added.Plugin, added.Password)];
        List<string> warnings = [];
        void Grant(GrantScope scope, IEnumerable<string> privileges)
        {
            var names = privileges.ToHashSet();
            var option = names.Remove(UserServer.GrantOption);
            if (names.Count == 0 && !option)
                return;
            var list = names.Count > 1 && server.All(scope).IsSubsetOf(names) ? "ALL PRIVILEGES" : string.Join(", ", names.DefaultIfEmpty("USAGE"));
            statements.Add(new($"GRANT {list} ON {scope.Sql} TO {user.Account}{(option ? " WITH GRANT OPTION" : "")}"));
        }
        if (added.From is { } from)
        {
            foreach (var (scope, rights) in from.Grants.Rights)
                Grant(scope, rights);
            statements.AddRange(from.Grants.Extras.Select(extra => new UserStatement(extra.Sql(user.Account))));
            if (from.Grants.Roles.Count + from.Grants.Restrictions.Count + from.Grants.Other.Count > 0)
                warnings.Add(Tr($"Ролите и особените права на {from.User.Label} не се копират. Виж ги в раздел SQL."));
        }
        else if (added.Scope is { } scope)
            Grant(scope, added.Privileges);
        if (added.Host == "%")
            warnings.Add(Tr("С % може да се влиза от всеки адрес, който стига до сървъра. Ако програмата е на самия сървър, избери localhost."));
        if (added.From?.User.Admin == true || added.Scope is { IsServer: true } && added.Privileges.Count > Write.Length)
            warnings.Add(Tr("Новият потребител ще има пълни права върху целия сървър."));
        return new UserPlan(user, statements, warnings, null);
    }
}
