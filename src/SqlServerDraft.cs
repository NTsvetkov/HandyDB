namespace HandyDb;

/// <summary>
/// Един ред в списъка на потребителите. В SQL Server входът е за целия сървър, а във всяка база към него има отделен потребител, на когото се дават правата.
/// Тук двете са заедно, свързани по SID. Името им може да е различно.
/// </summary>
/// <param name="Login">Null е при роля в базата и при потребител без вход.</param>
/// <param name="User">Null е, когато входът още няма достъп до базата.</param>
/// <param name="Type">S е с парола, U и G са потребител и група от Windows, E и X от Microsoft Entra, R е роля в базата.</param>
/// <param name="Fixed">Вградена роля като db_owner.</param>
internal sealed record MsAccount(string? Login, string? User, char Type, bool Fixed = false, bool Disabled = false, bool Contained = false)
{
    public const string Everyone = "public";

    public string Key => Login is null ? "U:" + User : "L:" + Login;
    public string Name => Login ?? User!;
    public bool IsRole => Type == 'R';
    public bool IsEveryone => IsRole && User == Everyone;
    public bool IsWindows => Type is 'U' or 'G';
    public bool IsOwner => User == "dbo";
    /// <summary>Служебните само се показват.</summary>
    public bool System => Fixed || User == "guest" || Name.StartsWith("##", StringComparison.Ordinal) ||
        Name.StartsWith(@"NT SERVICE\", StringComparison.OrdinalIgnoreCase) || Name.StartsWith(@"NT AUTHORITY\", StringComparison.OrdinalIgnoreCase);
    public string Label => IsEveryone ? Tr("всички (public)") : Name;
}

internal enum MsKind { Database, Schema, Object }

/// <summary>Нещо, върху което се дават права. Даденото за база или схема важи за всичко в нея, и за бъдещото.</summary>
internal sealed record MsPlace(MsKind Kind, string Schema = "", string Name = "")
{
    public static readonly MsPlace Whole = new(MsKind.Database);

    /// <summary>Самото място и всичко над него.</summary>
    public IEnumerable<MsPlace> Up => Kind switch
    {
        MsKind.Database => [this],
        MsKind.Schema => [this, Whole],
        _ => [this, new MsPlace(MsKind.Schema, Schema), Whole]
    };

    public string FullName => Kind switch { MsKind.Database => Tr("базата"), MsKind.Schema => Tr($"схемата {Schema}"), _ => $"{Schema}.{Name}" };

    public string Sql => Kind switch
    {
        MsKind.Database => "",
        MsKind.Schema => $" ON SCHEMA::{SqlDialect.SqlServer.Quote(Schema)}",
        _ => $" ON {SqlDialect.SqlServer.Quote(Schema)}.{SqlDialect.SqlServer.Quote(Name)}"
    };
}

/// <param name="State">G е дадено, W е дадено с право да се дава нататък, а D е забранено.</param>
/// <param name="Columns">Празно е за цялото място.</param>
internal sealed record MsRight(MsPlace Place, string User, string Privilege, char State, string Columns = "");

/// <summary>Входовете на сървъра и потребителите и правата в една база.</summary>
/// <param name="Current">Входът, с който е отворена връзката.</param>
/// <param name="SeesAll">Без право VIEW ANY DEFINITION сървърът показва само собствения вход.</param>
/// <param name="ServerMembers">Роля на сървъра и вход в нея.</param>
/// <param name="ServerRights">Вход и право за целия сървър. Само се показват.</param>
/// <param name="Places">Базата, схемите и обектите с вида им от sys.objects.</param>
/// <param name="Owners">Собствениците на схемите и обектите.</param>
internal sealed record MsAccess(string Database, string Version, string Current, bool SeesAll, IReadOnlyList<MsAccount> Accounts, IReadOnlyList<string> ServerRoles,
    IReadOnlyList<(string Role, string Member)> ServerMembers, IReadOnlyList<(string Login, string Text)> ServerRights, IReadOnlyList<(string Role, string Member)> Members,
    IReadOnlyDictionary<MsPlace, string> Places, IReadOnlyDictionary<MsPlace, string> Owners, IReadOnlyList<MsRight> Rights)
{
    public static readonly string[] Read = ["SELECT"];
    public static readonly string[] Write = ["SELECT", "INSERT", "UPDATE", "DELETE"];

    public IReadOnlyList<string> Schemas { get; } = Places.Keys.Where(place => place.Kind == MsKind.Schema).Select(place => place.Schema).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

    public IReadOnlyList<string> For(MsPlace place) => place.Kind switch
    {
        MsKind.Database => ["CONNECT", .. Write, "EXECUTE", "CONTROL", "ALTER", "CREATE TABLE", "CREATE VIEW", "CREATE PROCEDURE", "CREATE FUNCTION", "CREATE SCHEMA", "REFERENCES", "VIEW DEFINITION", "BACKUP DATABASE"],
        MsKind.Schema => [.. Write, "EXECUTE", "CONTROL", "ALTER", "REFERENCES", "VIEW DEFINITION"],
        _ when Places.GetValueOrDefault(place) is "P" or "FN" => ["EXECUTE", "CONTROL", "ALTER", "VIEW DEFINITION"],
        _ when Places.GetValueOrDefault(place) is "IF" or "TF" => ["SELECT", "CONTROL", "ALTER", "VIEW DEFINITION"],
        _ => [.. Write, "CONTROL", "ALTER", "REFERENCES", "VIEW DEFINITION"]
    };

    public MsAccount? Find(string key) => Accounts.FirstOrDefault(account => account.Key == key);
    public IEnumerable<string> ServerRolesOf(MsAccount account) => ServerMembers.Where(item => item.Member == account.Login).Select(item => item.Role);
    public IEnumerable<string> RolesOf(string? user) => Members.Where(item => item.Member == user).Select(item => item.Role);
    public bool IsAdmin(MsAccount account) => account.Login == "sa" || ServerRolesOf(account).Contains("sysadmin");
    public int Admins => Accounts.Count(account => account is { Disabled: false, System: false } && IsAdmin(account));

    /// <summary>Прочетеното за един ред като текст. По него се разбира дали някой го е променил след прегледа.</summary>
    public IReadOnlyList<string> Lines(string key)
    {
        if (Find(key) is not { } account)
            return [];
        return [account.ToString(), .. ServerRolesOf(account).Order().Select(role => "SERVER " + role), .. RolesOf(account.User).Order().Select(role => "ROLE " + role),
            .. Rights.Where(right => right.User == account.User).Select(right => right.ToString()).Order()];
    }
}

/// <summary>Желаното състояние на един вход с потребителя му в базата. Заявките се съставят от разликата с прочетеното.</summary>
internal sealed class MsDraft
{
    private static readonly Dictionary<string, char> Nothing = [];
    private readonly MsAccess access;
    private readonly Dictionary<MsPlace, Dictionary<string, char>> before = [], changed = [];

    public MsAccount Account { get; }
    public bool IsNew { get; }
    public bool Own { get; }
    public string Name { get; set; }
    public string Password { get; set; } = "";
    public bool Disabled { get; set; }
    /// <summary>Свързва потребител, останал без вход, с входа със същото име.</summary>
    public bool Link { get; set; }
    public HashSet<string> ServerRoles { get; }
    public HashSet<string> Roles { get; }

    public MsDraft(MsAccess access, MsAccount account, bool isNew = false)
    {
        this.access = access;
        (Account, IsNew, Name, Disabled) = (account, isNew, account.Name, account.Disabled);
        Own = !isNew && account.Login is not null && account.Login == access.Current;
        ServerRoles = isNew ? [] : access.ServerRolesOf(account).ToHashSet();
        Roles = isNew ? [] : access.RolesOf(account.User).ToHashSet();
        if (!isNew && account.User is not null)
            foreach (var right in access.Rights.Where(right => right.User == account.User && right.Columns.Length == 0))
            {
                if (!before.TryGetValue(right.Place, out var rights))
                    before[right.Place] = rights = [];
                // Едно право може да е дадено от двама. Забраната е по-силна.
                if (rights.GetValueOrDefault(right.Privilege) != 'D')
                    rights[right.Privilege] = right.State;
            }
    }

    public bool ReadOnly => Account.System;
    /// <summary>За собственика на базата и за sysadmin сървърът не проверява права, а на собственика и не допуска да се дават.</summary>
    public bool Full => ServerRoles.Contains("sysadmin") || Account.Login == "sa" || Account.IsOwner;
    /// <summary>Името, на което се дават правата в базата.</summary>
    public string User => Account.User ?? Account.Login!;
    /// <summary>Входът със същото име, към който може да се върне потребител, останал без вход след пренасяне на базата.</summary>
    public bool CanLink => Account is { Login: null, Type: 'S', Contained: false, System: false, IsOwner: false } &&
        access.Accounts.Any(other => other.Login == Account.User && other is { Type: 'S', User: null });

    private bool NeedsUser => Account.User is null && (Roles.Count > 0 || changed.Values.Any(rights => rights.Values.Any(state => state != 'D')));

    private Dictionary<string, char> Before(MsPlace place) => before.GetValueOrDefault(place) ?? Nothing;
    public IReadOnlyDictionary<string, char> Now(MsPlace place) => changed.GetValueOrDefault(place) ?? Before(place);
    public IEnumerable<MsPlace> Changed => changed.Keys;
    /// <summary>Местата с поне едно право, дадено или забранено точно там.</summary>
    public IEnumerable<MsPlace> Used => before.Keys.Union(changed.Keys);

    private void Put(MsPlace place, string privilege, char? state)
    {
        var rights = new Dictionary<string, char>(Now(place));
        if (state is { } wanted)
            rights[privilege] = wanted;
        else
            rights.Remove(privilege);
        if (rights.Count == Before(place).Count && !rights.Except(Before(place)).Any())
            changed.Remove(place);
        else
            changed[place] = rights;
    }

    /// <summary>С потребителя в базата идва и CONNECT, затова се вижда като негова промяна.</summary>
    private void Settle()
    {
        if (NeedsUser)
            Put(MsPlace.Whole, "CONNECT", 'G');
    }

    public void SetRole(string role, bool member)
    {
        if (member)
            Roles.Add(role);
        else
            Roles.Remove(role);
        Settle();
    }

    private HashSet<string> AllRoles()
    {
        HashSet<string> found = [];
        var queue = new Queue<string>(Roles);
        while (queue.TryDequeue(out var role))
            if (found.Add(role))
                foreach (var next in access.RolesOf(role))
                    queue.Enqueue(next);
        return found;
    }

    /// <summary>Другите, чиито права важат и за този: ролите му и public.</summary>
    private IEnumerable<string> Through(HashSet<string> roles) => Account.IsEveryone ? roles : roles.Append(MsAccount.Everyone);

    private static string Through(string role) => role == MsAccount.Everyone ? Tr("public: важи за всички") : Tr($"ролята {role}");

    private static bool Allows(string privilege, string given, bool above) => given == privilege && above || given == "CONTROL" && (above || privilege != "CONTROL") ||
        given == "ALTER" && privilege.StartsWith("CREATE ", StringComparison.Ordinal);

    /// <summary>Откъде идва правото, когато не е дадено точно тук. Null, ако не идва отникъде.</summary>
    public string? Source(MsPlace place, string privilege)
    {
        if (ServerRoles.Contains("sysadmin") || Account.Login == "sa")
            return Tr("sysadmin: пълна власт над сървъра");
        if (Account.IsOwner)
            return Tr("собствеността: това е собственикът на базата");
        if (Account.Login is { } login && access.ServerRights.Any(right => right.Login == login && right.Text == "GRANT CONTROL SERVER"))
            return Tr("CONTROL SERVER: власт над сървъра");
        // Без потребител в базата не важи и даденото на всички.
        if (Account.User is null && !NeedsUser && !IsNew)
            return null;
        var roles = AllRoles();
        if (roles.Contains("db_owner"))
            return Tr("ролята db_owner");
        foreach (var above in place.Up)
            if (access.Owners.GetValueOrDefault(above) is { } owner && (owner == Account.User || roles.Contains(owner)))
                return Tr($"собствеността върху {above.FullName}");
        if (roles.Contains("db_datareader") && privilege == "SELECT")
            return Tr("ролята db_datareader");
        if (roles.Contains("db_datawriter") && privilege is "INSERT" or "UPDATE" or "DELETE")
            return Tr("ролята db_datawriter");
        if (roles.Contains("db_ddladmin") && (privilege is "ALTER" or "REFERENCES" && place.Kind != MsKind.Database || privilege.StartsWith("CREATE ", StringComparison.Ordinal)))
            return Tr("ролята db_ddladmin");
        if (roles.Contains("db_backupoperator") && privilege == "BACKUP DATABASE")
            return Tr("ролята db_backupoperator");
        foreach (var above in place.Up)
        {
            if (Now(above).FirstOrDefault(right => right.Value != 'D' && Allows(privilege, right.Key, above != place)).Key is { } own)
                return Tr($"{own} за {above.FullName}");
            foreach (var role in Through(roles))
                if (access.Rights.Any(right => right.User == role && right.Place == above && right.State != 'D' && right.Columns.Length == 0 &&
                    (right.Privilege == privilege || Allows(privilege, right.Privilege, above != place))))
                    return Through(role);
        }
        return null;
    }

    /// <summary>Откъде идва забрана. Тя е по-силна от всяко дадено право, освен за собственика на базата и sysadmin.</summary>
    public string? Denied(MsPlace place, string privilege)
    {
        if (Full)
            return null;
        var roles = AllRoles();
        if (roles.Contains("db_denydatareader") && privilege == "SELECT")
            return Tr("ролята db_denydatareader");
        if (roles.Contains("db_denydatawriter") && privilege is "INSERT" or "UPDATE" or "DELETE")
            return Tr("ролята db_denydatawriter");
        foreach (var above in place.Up)
        {
            if (Now(above).Any(right => right.Value == 'D' && (right.Key == privilege || right.Key == "CONTROL")))
                return above == place && Now(place).GetValueOrDefault(privilege) == 'D' ? Tr("DENY точно тук") : Tr($"DENY за {above.FullName}");
            foreach (var role in Through(roles))
                if (access.Rights.Any(right => right.User == role && right.Place == above && right.State == 'D' && right.Columns.Length == 0 && (right.Privilege == privilege || right.Privilege == "CONTROL")))
                    return Tr($"DENY за {above.FullName} през {Through(role)}");
        }
        return null;
    }

    private bool Lifted(MsPlace place, string privilege) => Before(place).GetValueOrDefault(privilege) == 'D' && !Now(place).ContainsKey(privilege);

    public RightState State(MsPlace place, string privilege)
    {
        var now = Now(place).GetValueOrDefault(privilege);
        var was = Before(place).GetValueOrDefault(privilege);
        if (now is 'G' or 'W')
            return was is 'G' or 'W' ? RightState.Given : RightState.WillGive;
        if (was is 'G' or 'W' || Lifted(place, privilege))
            return RightState.WillTake;
        return Denied(place, privilege) is not null ? RightState.Denied : Source(place, privilege) is not null ? RightState.Inherited : RightState.None;
    }

    public string Describe(MsPlace place, string privilege, RightState state) => state switch
    {
        RightState.Denied => Tr($"забранено: {Denied(place, privilege)}"),
        RightState.WillTake when Lifted(place, privilege) => Tr("забраната ще се махне при запис"),
        RightState.Inherited => Tr($"идва от {Source(place, privilege)}"),
        _ => RightCell.Text(state) + (Now(place).ContainsKey(privilege) && Denied(place, privilege) is { } denied ? Tr($", но не действа: {denied}") : "")
    };

    public bool Has(MsPlace place, string privilege) => Denied(place, privilege) is null && (Now(place).ContainsKey(privilege) || Source(place, privilege) is not null);

    /// <summary>Първото щракване върху забрана я маха, а не дава правото.</summary>
    public void Toggle(MsPlace place, string privilege)
    {
        if (Full || !access.Places.ContainsKey(place))
            return;
        var was = Before(place).GetValueOrDefault(privilege);
        if (Now(place).ContainsKey(privilege))
            Put(place, privilege, null);
        else if (was != default)
            Put(place, privilege, was);
        else if (State(place, privilege) != RightState.Denied)
            Put(place, privilege, 'G');
        Settle();
    }

    /// <summary>Готов набор за мястото и всичко в него. Забраните остават.</summary>
    /// <param name="rights">Null е пълна власт над мястото, а празно отнема даденото.</param>
    public void Set(MsPlace place, string[]? rights)
    {
        if (Full)
            return;
        foreach (var inside in Used.Where(item => item.Up.Contains(place)).ToArray())
            foreach (var (privilege, state) in Now(inside).ToArray())
                if (state != 'D')
                    Put(inside, privilege, null);
        foreach (var privilege in rights ?? ["CONTROL"])
            if (Now(place).GetValueOrDefault(privilege) != 'D')
                Put(place, privilege, Before(place).GetValueOrDefault(privilege) is var was && was != default && was != 'D' ? was : 'G');
        if (rights is not { Length: 0 })
            Reach();
    }

    public void GiveReading(MsPlace place)
    {
        if (Full)
            return;
        if (!Has(place, "SELECT") && State(place, "SELECT") != RightState.Denied && access.For(place).Contains("SELECT"))
            Put(place, "SELECT", 'G');
        Reach();
    }

    private void Reach()
    {
        // Без CONNECT в базата не се влиза. Ролите сами не влизат.
        if (!Account.IsRole && !Has(MsPlace.Whole, "CONNECT") && Denied(MsPlace.Whole, "CONNECT") is null)
            Put(MsPlace.Whole, "CONNECT", 'G');
        Settle();
    }

    /// <summary>Правата на друг, за дублиране.</summary>
    public void CopyFrom(MsAccount other)
    {
        var source = new MsDraft(access, other);
        foreach (var (place, rights) in source.before)
            foreach (var (privilege, state) in rights)
                Put(place, privilege, state);
        Roles.UnionWith(source.Roles);
        if (!Account.IsRole)
            ServerRoles.UnionWith(source.ServerRoles);
        Settle();
    }

    private static string Quote(string name) => SqlDialect.SqlServer.Quote(name);

    private static string Grant(char state, string privileges, MsPlace place, string user) =>
        $"{(state == 'D' ? "DENY" : "GRANT")} {privileges}{place.Sql} TO {Quote(user)}{(state == 'W' ? " WITH GRANT OPTION" : "")}";

    /// <summary>Прочетеното от сървъра като заявки. Служи само за преглед.</summary>
    public IEnumerable<string> Describe()
    {
        if (Account.IsRole)
        {
            if (!Account.IsEveryone && !Account.Fixed)
                yield return $"CREATE ROLE {Quote(User)}";
        }
        else
        {
            if (Account.Login is { } login)
            {
                yield return $"CREATE LOGIN {Quote(login)} {(Account.Type == 'S' ? "WITH PASSWORD = '••••••'" : Account.IsWindows ? "FROM WINDOWS" : "FROM EXTERNAL PROVIDER")}";
                if (Account.Disabled)
                    yield return $"ALTER LOGIN {Quote(login)} DISABLE";
                foreach (var role in access.ServerRolesOf(Account))
                    yield return $"ALTER SERVER ROLE {Quote(role)} ADD MEMBER {Quote(login)}";
                foreach (var right in access.ServerRights.Where(right => right.Login == login))
                    yield return $"{right.Text} TO {Quote(login)}";
            }
            if (Account.IsOwner)
                yield return Tr($"-- В базата е dbo, нейният собственик");
            else if (Account.User is { } user)
                yield return $"CREATE USER {Quote(user)}{(Account.Login is { } to ? $" FOR LOGIN {Quote(to)}" : Account.Contained ? " WITH PASSWORD = '••••••'" : " WITHOUT LOGIN")}";
        }
        foreach (var role in access.RolesOf(Account.User))
            yield return $"ALTER ROLE {Quote(role)} ADD MEMBER {Quote(User)}";
        foreach (var (place, rights) in before.OrderBy(item => item.Key.Kind).ThenBy(item => item.Key.Schema, StringComparer.Ordinal).ThenBy(item => item.Key.Name, StringComparer.Ordinal))
            foreach (var same in rights.GroupBy(right => right.Value))
                yield return Grant(same.Key, string.Join(", ", same.Select(right => right.Key)), place, User);
        foreach (var column in Columns)
            yield return Grant(column.State, $"{column.Privilege} ({column.Columns})", column.Place, User);
    }

    public IEnumerable<MsRight> Columns => IsNew ? [] : access.Rights.Where(right => right.User == Account.User && right.Columns.Length > 0);

    public int Changes => changed.Sum(item => item.Value.Count(right => Before(item.Key).GetValueOrDefault(right.Key) != right.Value) + Before(item.Key).Keys.Except(item.Value.Keys).Count()) +
        Differences(ServerRoles, access.ServerRolesOf(Account)) + Differences(Roles, access.RolesOf(Account.User)) + (Name != Account.Name ? 1 : 0) + (Password.Length > 0 ? 1 : 0) +
        (Disabled != Account.Disabled ? 1 : 0) + (Link ? 1 : 0);

    private static int Differences(HashSet<string> now, IEnumerable<string> was) => was.ToHashSet() is var old ? now.Except(old).Count() + old.Except(now).Count() : 0;

    public UserPlan Plan()
    {
        if (ReadOnly)
            throw new InvalidOperationException(Tr($"{Account.Label} е служебен и само се показва."));
        List<UserStatement> login = [], give = [], take = [], rename = [];
        List<string> warnings = [];
        PlanName(login, rename, warnings);
        if (Account.Login is { } name)
        {
            var was = IsNew ? [] : access.ServerRolesOf(Account).ToHashSet();
            foreach (var role in ServerRoles.Except(was))
            {
                give.Add(new($"ALTER SERVER ROLE {Quote(role)} ADD MEMBER {Quote(name)}"));
                if (role is "sysadmin" or "securityadmin")
                    warnings.Add(role == "sysadmin" ? Tr("sysadmin дава пълна власт над сървъра. За него проверки за права няма.") : Tr("С securityadmin може да се даде всяко право, също и пълна власт."));
            }
            take.AddRange(was.Except(ServerRoles).Select(role => new UserStatement($"ALTER SERVER ROLE {Quote(role)} DROP MEMBER {Quote(name)}")));
            if (Own && was.Except(ServerRoles).Any(role => role is "sysadmin" or "securityadmin"))
                throw new InvalidOperationException(Tr("Това е входът, с който си свързан. Оттук не може да загуби управлението на потребителите."));
            if (access.IsAdmin(Account) && !Account.Disabled && access.Admins <= 1 && (Disabled || !Full))
                warnings.Insert(0, Tr("Това е последният вход с пълна власт, който може да влиза."));
            if (NeedsUser)
            {
                if (access.Accounts.FirstOrDefault(other => other.User?.Equals(name, StringComparison.OrdinalIgnoreCase) == true) is { } taken)
                    throw new InvalidOperationException(Tr($"В базата {access.Database} вече има {(taken.IsRole ? Tr("роля") : Tr("потребител"))} {taken.User}, който не е на този вход.") +
                        (new MsDraft(access, taken).CanLink ? Tr($" Избери го в списъка и от „Вход и роли“ го свържи с входа {name}.") : ""));
                login.Add(new($"CREATE USER {Quote(name)} FOR LOGIN {Quote(name)}"));
            }
        }
        if (Link)
            login.Add(new($"ALTER USER {Quote(User)} WITH LOGIN = {Quote(User)}"));

        var roles = IsNew ? [] : access.RolesOf(Account.User).ToHashSet();
        give.AddRange(Roles.Except(roles).Select(role => new UserStatement($"ALTER ROLE {Quote(role)} ADD MEMBER {Quote(User)}")));
        take.AddRange(roles.Except(Roles).Select(role => new UserStatement($"ALTER ROLE {Quote(role)} DROP MEMBER {Quote(User)}")));

        foreach (var (place, rights) in changed.OrderBy(item => item.Key.Kind).ThenBy(item => item.Key.Schema, StringComparer.Ordinal).ThenBy(item => item.Key.Name, StringComparer.Ordinal))
        {
            var was = Before(place);
            string List(IEnumerable<string> names) => string.Join(", ", access.For(place).Intersect(names).Union(names));
            foreach (var same in rights.Where(right => was.GetValueOrDefault(right.Key) != right.Value && !(NeedsUser && place == MsPlace.Whole && right.Key == "CONNECT")).GroupBy(right => right.Value))
                give.Add(new(Grant(same.Key, List(same.Select(right => right.Key).ToArray()), place, User)));
            var gone = was.Keys.Except(rights.Keys).ToArray();
            if (gone.Length > 0)
            {
                var passed = gone.Any(privilege => was[privilege] == 'W');
                take.Add(new($"REVOKE {List(gone)}{place.Sql} FROM {Quote(User)}{(passed ? " CASCADE" : "")}"));
                if (passed)
                    warnings.Add(Tr($"{User} може да е дал част от правата върху {place.FullName} и на други. Отнемат се и от тях."));
            }
            // Правото за цялата таблица заличава записаното за отделни колони.
            foreach (var column in Columns.Where(column => column.Place == place && rights.GetValueOrDefault(column.Privilege) != was.GetValueOrDefault(column.Privilege)))
                take.Add(new(Grant(column.State, $"{column.Privilege} ({column.Columns})", place, User)));
            foreach (var privilege in rights.Keys.Where(privilege => rights[privilege] != 'D' && was.GetValueOrDefault(privilege) == default))
                if (Denied(place, privilege) is { } denied)
                    warnings.Add(Tr($"{privilege} за {place.FullName} няма да действа: {denied}."));
        }
        if (!Account.IsRole && !Full && changed.Values.Any(rights => rights.Values.Any(state => state != 'D')) && !Has(MsPlace.Whole, "CONNECT"))
            warnings.Add(Tr($"Без CONNECT потребителят не може да влезе в базата {access.Database}."));
        if (take.Count > 0 && !IsNew)
            warnings.Add(Account.IsEveryone ? Tr("Отнемаш права от всички наведнъж. Остават им само дадените поотделно.")
                : Account.IsRole ? Tr($"Членовете на {User} губят отнетото веднага.") : Tr($"Програмите, които влизат с {Account.Name}, губят отнетите права веднага, също и в отворените си връзки."));
        if (Own && take.Count > 0)
            warnings.Insert(0, Tr("Отнемаш права на потребителя, с който си свързан."));
        return new UserPlan(new SqlUser(Account.Label, "", Role: true), [.. login, .. give, .. take, .. rename], warnings, IsNew ? null : access.Lines(Account.Key));
    }

    private void PlanName(List<UserStatement> login, List<UserStatement> rename, List<string> warnings)
    {
        if (Account.IsEveryone)
            return;
        var name = Name.Trim();
        if (NameProblem(name, Account) is { } wrong)
            throw new InvalidOperationException(wrong);
        if (Account.IsRole)
        {
            if (IsNew)
                login.Add(new($"CREATE ROLE {Quote(name)}"));
            else if (name != Account.User)
                rename.Add(new($"ALTER ROLE {Quote(User)} WITH NAME = {Quote(name)}"));
            return;
        }
        if (Account.Login is not { } old)
            return;
        if (Own && (name != old || Disabled))
            throw new InvalidOperationException(Tr("Това е входът, с който си свързан. Оттук не може да се преименува или спре."));
        var secret = $"N'{Password.Replace("'", "''")}'";
        if (IsNew)
        {
            login.Add(Account.IsWindows ? new($"CREATE LOGIN {Quote(name)} FROM WINDOWS")
                : new($"CREATE LOGIN {Quote(name)} WITH PASSWORD = {secret}", $"CREATE LOGIN {Quote(name)} WITH PASSWORD = '••••••'"));
            return;
        }
        if (Password.Length > 0)
        {
            // Старата парола се добавя при изпълнението. С нея всеки може да смени своята.
            login.Add(new($"ALTER LOGIN {Quote(old)} WITH PASSWORD = {secret}", $"ALTER LOGIN {Quote(old)} WITH PASSWORD = '••••••'{(Own ? " OLD_PASSWORD = '••••••'" : "")}", Own ? Password : null));
            warnings.Add(Own ? Tr("Това е входът, с който си свързан. След смяната Handy DB влиза с новата парола и обновява запомнената. Всичко друго, което влиза с него, ще спре, докато не я смениш и там.")
                : Tr($"Сайтовете и програмите, които влизат с {old}, ще спрат, докато не смениш паролата и в техните настройки."));
        }
        if (Disabled != Account.Disabled)
        {
            login.Add(new($"ALTER LOGIN {Quote(old)} {(Disabled ? "DISABLE" : "ENABLE")}"));
            if (Disabled)
                warnings.Add(Tr($"Никой няма да може да влиза с {old}, докато не го разрешиш отново. Вече отворените връзки остават."));
        }
        if (name != old)
        {
            rename.Add(new($"ALTER LOGIN {Quote(old)} WITH NAME = {Quote(name)}"));
            warnings.Add(Tr($"Програмите, които влизат с {old}, ще спрат, докато не сложиш новото име и при тях. Паролата и правата остават, а потребителите в базите запазват старото си име."));
        }
    }

    public static string? NameProblem(string name, MsAccount account) => name.Length == 0 ? Tr("Въведи име.")
        : name.Length > 128 ? Tr("Името може да е до 128 знака.")
        : account.IsWindows ? name.Contains('\\') ? null : Tr(@"Името от Windows се пише с домейна или компютъра, например ФИРМА\ivan.")
        : account is { IsRole: false, Login: not null } && name.Contains('\\') ? Tr("Името не може да съдържа наклонена черта.")
        : account.IsRole && name.ToLowerInvariant() is "public" or "dbo" or "guest" or "sys" or "information_schema" ? Tr($"Името {name} е запазено за сървъра.") : null;
}
