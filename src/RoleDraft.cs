using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HandyDb;

/// <summary>Роля в PostgreSQL. Потребител е роля, която може да влиза. Ролите са общи за целия сървър.</summary>
/// <param name="Flags">SUPERUSER, CREATEDB, CREATEROLE, REPLICATION и BYPASSRLS.</param>
/// <param name="Until">Докога важи паролата. Празно е без край.</param>
/// <param name="Settings">Настройки като search_path. Само се показват.</param>
internal sealed record PgRole(string Name, bool Login, IReadOnlySet<string> Flags, bool Inherit, int Limit, string Until, IReadOnlyList<string> Settings)
{
    /// <summary>Всички потребители заедно. Не е истинска роля, но ѝ се дават права.</summary>
    public const string Everyone = "PUBLIC";
    public static readonly string[] AllFlags = ["SUPERUSER", "CREATEDB", "CREATEROLE", "REPLICATION", "BYPASSRLS"];

    public bool IsEveryone => Name == Everyone;
    public bool System => Name.StartsWith("pg_", StringComparison.Ordinal);
    public bool Super => Flags.Contains("SUPERUSER");
    public string Label => IsEveryone ? Tr("всички (PUBLIC)") : Name;
    public string Sql => IsEveryone ? Everyone : SqlDialect.Postgres.Quote(Name);

    public static PgRole New(string name, bool login) => new(name, login, new HashSet<string>(), true, -1, "", []);
}

/// <param name="Inherits">Без наследяване правата важат едва след SET ROLE.</param>
internal sealed record PgMember(string Role, string Member, bool Inherits, bool Admin);

internal enum PgKind { Database, Schema, Table, Sequence, FutureTables, FutureSequences }

/// <summary>Нещо, върху което се дават права.</summary>
/// <param name="Name">При бъдещите обекти е ролята, която ще ги създаде: в PostgreSQL правата по подразбиране са отделни за всеки създател.</param>
internal sealed record PgObject(PgKind Kind, string Schema, string Name);

/// <param name="Owner">За бъдещите обекти е техният създател.</param>
/// <param name="Rights">Права по роля, без собственика. Той има всички и без да са му дадени.</param>
/// <param name="Passing">Роли, които могат да дават поне едно от правата си нататък.</param>
internal sealed record PgAcl(string Owner, IReadOnlyDictionary<string, HashSet<string>> Rights, IReadOnlySet<string> Passing);

internal sealed record PgColumnRight(PgObject Table, string Role, string Privilege, string Columns);

/// <summary>Ред в таблицата с правата. Един ред може да обхваща всички таблици в схемата.</summary>
/// <param name="Name">Празно е за всички.</param>
internal sealed record PgPlace(PgKind Kind, string Schema = "", string Name = "")
{
    public bool Covers(PgObject item) => item.Kind == Kind && (Kind == PgKind.Database || item.Schema == Schema) &&
        (Kind != PgKind.Table && Kind != PgKind.Sequence || Name.Length == 0 || item.Name == Name);

    public string FullName => Kind switch
    {
        PgKind.Database => Tr("базата"),
        PgKind.Schema => Tr($"схемата {Schema}"),
        PgKind.Table when Name.Length > 0 => $"{Schema}.{Name}",
        PgKind.Table => Tr($"всички сегашни таблици в {Schema}"),
        PgKind.Sequence => Tr($"последователностите в {Schema}"),
        PgKind.FutureTables => Tr($"бъдещите таблици в {Schema}"),
        _ => Tr($"бъдещите последователности в {Schema}")
    };
}

/// <summary>Всички роли на сървъра и правата им в една база, прочетени в един и същ момент.</summary>
/// <param name="CanActAs">Роли, чиито обекти свързаният потребител управлява като свои: неговата и тези, на които е член.</param>
/// <param name="Everywhere">Права по подразбиране за цялата база, без схема: създател, вид, роля и право. Само се показват.</param>
internal sealed record PgAccess(string Database, Version Version, string Current, bool Scram, IReadOnlyList<PgRole> Roles, IReadOnlyList<PgMember> Members,
    IReadOnlyDictionary<PgObject, PgAcl> Objects, IReadOnlyList<PgColumnRight> Columns, IReadOnlySet<string> CanActAs,
    IReadOnlyList<(string Creator, PgKind Kind, string Role, string Privilege)> Everywhere)
{
    public static readonly string[] Read = ["SELECT"];
    public static readonly string[] Write = ["SELECT", "INSERT", "UPDATE", "DELETE"];

    public IReadOnlyList<string> Schemas { get; } = Objects.Keys.Where(item => item.Kind == PgKind.Schema).Select(item => item.Schema).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

    public IReadOnlyList<string> For(PgKind kind) => kind switch
    {
        PgKind.Database => ["CONNECT", "CREATE", "TEMPORARY"],
        PgKind.Schema => ["USAGE", "CREATE"],
        PgKind.Sequence or PgKind.FutureSequences => ["USAGE", "SELECT", "UPDATE"],
        _ => ["SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER", .. Version.Major >= 17 ? new[] { "MAINTAIN" } : []]
    };

    /// <summary>Дали свързаният потребител може да дава права там. Собственикът може, а останалите само с WITH GRANT OPTION.</summary>
    public bool CanGive(PgObject item) => Objects[item] is var acl && (CanActAs.Contains(acl.Owner) || acl.Passing.Overlaps(CanActAs));

    public PgRole? Role(string name) => Roles.FirstOrDefault(role => role.Name == name);
    public int Admins => Roles.Count(role => role is { Super: true, Login: true });

    /// <summary>Прочетеното за една роля като текст. По него се разбира дали някой я е променил след прегледа.</summary>
    public IReadOnlyList<string> Lines(string name)
    {
        if (Role(name) is not { } role)
            return [];
        List<string> lines = role.IsEveryone ? [] : [$"{(role.Login ? "LOGIN" : "NOLOGIN")} {string.Join(" ", role.Flags.Order())} {role.Inherit} {role.Limit} {role.Until}"];
        lines.AddRange(Members.Where(item => item.Member == name).Select(item => $"MEMBER {item.Role} {item.Inherits}").Order());
        lines.AddRange(Objects.Where(item => item.Value.Rights.ContainsKey(name)).Select(item => $"{item.Key} {string.Join(",", item.Value.Rights[name].Order())}").Order());
        lines.AddRange(Columns.Where(item => item.Role == name).Select(item => item.ToString()).Order());
        return lines;
    }
}

/// <summary>Желаното състояние на една роля. Заявките се съставят от разликата с прочетеното.</summary>
internal sealed class RoleDraft
{
    private readonly PgAccess access;
    private static readonly HashSet<string> Nothing = [];

    public PgRole Role { get; }
    public bool IsNew { get; }
    public bool Own { get; }
    /// <summary>Само дадените направо права, които са различни от прочетените.</summary>
    private readonly Dictionary<PgObject, HashSet<string>> changed = [];
    public string Name { get; set; }
    public string Password { get; set; } = "";
    public bool Login { get; set; }
    public string Limit { get; set; }
    public string Until { get; set; }
    public HashSet<string> Flags { get; }
    public HashSet<string> MemberOf { get; }

    public RoleDraft(PgAccess access, PgRole role, bool isNew = false)
    {
        this.access = access;
        (Role, IsNew, Own) = (role, isNew, role.Name == access.Current);
        (Name, Login, Until, Flags) = (role.Name, role.Login, role.Until, role.Flags.ToHashSet());
        Limit = role.Limit < 0 ? "" : role.Limit.ToString(CultureInfo.InvariantCulture);
        MemberOf = WasMemberOf.ToHashSet();
    }

    private IEnumerable<string> WasMemberOf => access.Members.Where(item => item.Member == Role.Name).Select(item => item.Role).Distinct();
    /// <summary>Служебните роли само се показват. Правата на PUBLIC може да се сменят.</summary>
    public bool ReadOnly => Role.System;

    public HashSet<string> Before(PgObject item) => access.Objects[item].Rights.GetValueOrDefault(Role.Name) ?? Nothing;
    public HashSet<string> Now(PgObject item) => changed.GetValueOrDefault(item) ?? Before(item);
    public IEnumerable<PgObject> Changed => changed.Keys;

    public PgObject[] Objects(PgPlace place) => access.Objects.Keys.Where(place.Covers).ToArray();
    /// <summary>Собственикът има всичко върху своето, затова там няма какво да се дава.</summary>
    private PgObject[] Foreign(PgPlace place) => Objects(place).Where(item => access.Objects[item].Owner != Role.Name).ToArray();
    private PgObject[] Open(PgPlace place) => Foreign(place).Where(access.CanGive).ToArray();
    /// <summary>Избраното и всичко в него.</summary>
    private PgObject[] Inside(PgPlace place)
    {
        var all = access.Objects.Where(item => item.Value.Owner != Role.Name).Select(item => item.Key)
            .Where(item => place.Covers(item) || place.Kind == PgKind.Database || place.Kind == PgKind.Schema && item.Schema == place.Schema).ToArray();
        closed.UnionWith(all.Where(item => !access.CanGive(item)));
        return all.Where(access.CanGive).ToArray();
    }
    /// <summary>Пропуснатото от готовите набори, защото е на друг собственик.</summary>
    private readonly HashSet<PgObject> closed = [];

    private void Put(PgObject item, IEnumerable<string> rights)
    {
        var wanted = rights.ToHashSet();
        if (wanted.SetEquals(Before(item)))
            changed.Remove(item);
        else
            changed[item] = wanted;
    }

    /// <summary>Ролите, чиито права важат без SET ROLE.</summary>
    private HashSet<string> Inherited()
    {
        HashSet<string> found = [];
        var queue = new Queue<string>(MemberOf.Where(name => !access.Members.Any(item => item.Member == Role.Name && item.Role == name) ? Role.Inherit
            : access.Members.Any(item => item.Member == Role.Name && item.Role == name && item.Inherits)));
        while (queue.TryDequeue(out var name))
            if (found.Add(name))
                foreach (var next in access.Members.Where(item => item.Member == name && item.Inherits))
                    queue.Enqueue(next.Role);
        // Собственикът на базата се смята за член на тази роля. Нейна е схемата public.
        if (access.Objects.FirstOrDefault(item => item.Key.Kind == PgKind.Database).Value?.Owner is { } owner && (owner == Role.Name || found.Contains(owner)))
            found.Add("pg_database_owner");
        return found;
    }

    /// <summary>Откъде идва правото, когато не е дадено направо. Null, ако не идва отникъде.</summary>
    public string? Source(PgObject item, string privilege) => Source(item, privilege, Inherited());

    private string? Source(PgObject item, string privilege, HashSet<string> roles)
    {
        var acl = access.Objects[item];
        var future = item.Kind is PgKind.FutureTables or PgKind.FutureSequences;
        if (Flags.Contains("SUPERUSER"))
            return Tr("SUPERUSER: пълна власт над сървъра");
        if (acl.Owner == Role.Name)
            return future ? Tr("създателя им: ролята ги прави сама") : Tr("собствеността: ролята е собственик");
        if (roles.Contains(acl.Owner))
            return Tr($"собственика {acl.Owner}: ролята е негов член");
        var tables = item.Kind is PgKind.Table or PgKind.FutureTables;
        if (item.Kind != PgKind.Database)
        {
            if (roles.Contains("pg_read_all_data") && (item.Kind == PgKind.Schema ? privilege == "USAGE" : privilege == "SELECT"))
                return Tr("ролята pg_read_all_data");
            if (roles.Contains("pg_write_all_data") && (item.Kind == PgKind.Schema ? privilege == "USAGE" : tables ? privilege is "INSERT" or "UPDATE" or "DELETE" : privilege is "USAGE" or "UPDATE"))
                return Tr("ролята pg_write_all_data");
            if (roles.Contains("pg_maintain") && tables && privilege == "MAINTAIN")
                return Tr("ролята pg_maintain");
        }
        if (roles.FirstOrDefault(role => acl.Rights.GetValueOrDefault(role)?.Contains(privilege) == true) is { } through)
            return Tr($"ролята {through}");
        if (!Role.IsEveryone && acl.Rights.GetValueOrDefault(PgRole.Everyone)?.Contains(privilege) == true)
            return Tr("PUBLIC: дадено е на всички");
        return future && access.Everywhere.Any(right => right.Creator == item.Name && right.Kind == item.Kind && right.Privilege == privilege &&
            (right.Role == Role.Name || right.Role == PgRole.Everyone || roles.Contains(right.Role))) ? Tr("правата по подразбиране за цялата база") : null;
    }

    public RightState State(PgPlace place, string privilege)
    {
        var all = Objects(place);
        if (all.Length == 0)
            return RightState.None;
        var open = Foreign(place);
        var now = open.Count(item => Now(item).Contains(privilege));
        var was = open.Count(item => Before(item).Contains(privilege));
        if (open.Any(item => !Now(item).Contains(privilege) && Before(item).Contains(privilege)))
            return RightState.WillTake;
        if (open.Length > 0 && now == open.Length)
            return was == open.Length ? RightState.Given : RightState.WillGive;
        var roles = Inherited();
        if (all.All(item => Now(item).Contains(privilege) || Source(item, privilege, roles) is not null))
            return now > was ? RightState.WillGive : RightState.Inherited;
        return now > was ? RightState.WillGive : now > 0 || all.Any(item => Source(item, privilege, roles) is not null) ? RightState.Some : RightState.None;
    }

    public bool Has(PgPlace place, string privilege) => Objects(place) is { Length: > 0 } all && Inherited() is var roles &&
        all.All(item => Now(item).Contains(privilege) || Source(item, privilege, roles) is not null);

    public string[] Sources(PgPlace place, string privilege) => Inherited() is var roles
        ? Objects(place).Where(item => !Now(item).Contains(privilege)).Select(item => Source(item, privilege, roles)).OfType<string>().Distinct().ToArray() : [];

    public void Toggle(PgPlace place, string privilege)
    {
        var open = Open(place);
        var give = open.Any(item => !Now(item).Contains(privilege));
        foreach (var item in open)
            Put(item, give ? Now(item).Append(privilege) : Now(item).Where(name => name != privilege));
    }

    /// <summary>
    /// Готов набор. За таблица се отваря и пътят до нея: без CONNECT към базата и USAGE върху схемата правата ѝ не стигат.
    /// За схема и база се включват и бъдещите таблици, както и последователностите, от които идват номерата на новите редове.
    /// </summary>
    /// <param name="rights">Null са всички права, а празно отнема всички.</param>
    public void Set(PgPlace place, string[]? rights)
    {
        foreach (var item in Inside(place))
            Put(item, rights is null ? access.For(item.Kind) : rights.Length == 0 ? [] : item.Kind switch
            {
                PgKind.Database => ["CONNECT"],
                PgKind.Schema => ["USAGE"],
                PgKind.Sequence or PgKind.FutureSequences => rights.Contains("INSERT") ? ["USAGE", "SELECT"] : ["SELECT"],
                _ => rights
            });
        if (rights is { Length: 0 } || place.Kind == PgKind.Database)
            return;
        Reach(new PgPlace(PgKind.Database), "CONNECT");
        Reach(new PgPlace(PgKind.Schema, place.Schema), "USAGE");
    }

    /// <summary>Добавя четене, без да пипа вече даденото.</summary>
    public void GiveReading(PgPlace place)
    {
        foreach (var item in place.Kind == PgKind.Database ? Open(place) : Inside(place))
            Put(item, Now(item).Append(item.Kind switch { PgKind.Database => "CONNECT", PgKind.Schema => "USAGE", _ => "SELECT" }));
        Reach(new PgPlace(PgKind.Database), "CONNECT");
        if (place.Kind != PgKind.Database)
            Reach(new PgPlace(PgKind.Schema, place.Schema), "USAGE");
    }

    private void Reach(PgPlace place, string privilege)
    {
        if (!Has(place, privilege))
            foreach (var item in Open(place))
                Put(item, Now(item).Append(privilege));
    }

    /// <summary>Правата на друга роля, за дублиране. Собственото на другата роля не се брои за дадено.</summary>
    public void CopyFrom(PgRole other)
    {
        foreach (var (item, acl) in access.Objects)
            if (acl.Rights.GetValueOrDefault(other.Name) is { Count: > 0 } rights)
            {
                if (access.CanGive(item))
                    Put(item, rights);
                else
                    closed.Add(item);
            }
        Flags.UnionWith(other.Flags);
        MemberOf.UnionWith(access.Members.Where(member => member.Member == other.Name).Select(member => member.Role));
        Limit = other.Limit < 0 ? "" : other.Limit.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Прочетеното от сървъра като заявки. Служи само за преглед.</summary>
    public IEnumerable<string> Describe()
    {
        var quote = SqlDialect.Postgres.Quote;
        if (!Role.IsEveryone)
            yield return $"CREATE ROLE {Role.Sql} {(Role.Login ? "LOGIN" : "NOLOGIN")}{string.Concat(PgRole.AllFlags.Where(Role.Flags.Contains).Select(flag => " " + flag))}" +
                (Role.Inherit ? "" : " NOINHERIT") + (Role.Limit < 0 ? "" : $" CONNECTION LIMIT {Role.Limit}") + (Role.Until.Length == 0 ? "" : $" VALID UNTIL {PostgresDump.Literal(Role.Until)}");
        foreach (var role in WasMemberOf)
            yield return $"GRANT {quote(role)} TO {Role.Sql}";
        foreach (var (item, acl) in access.Objects.OrderBy(item => item.Key.Schema, StringComparer.Ordinal).ThenBy(item => item.Key.Kind).ThenBy(item => item.Key.Name, StringComparer.Ordinal))
            if (acl.Rights.GetValueOrDefault(Role.Name) is { Count: > 0 } rights)
            {
                var list = string.Join(", ", access.For(item.Kind).Where(rights.Contains));
                yield return item.Kind switch
                {
                    PgKind.Database => $"GRANT {list} ON DATABASE {quote(item.Name)} TO {Role.Sql}",
                    PgKind.Schema => $"GRANT {list} ON SCHEMA {quote(item.Schema)} TO {Role.Sql}",
                    PgKind.Table or PgKind.Sequence => $"GRANT {list} ON {(item.Kind == PgKind.Sequence ? "SEQUENCE " : "")}{quote(item.Schema)}.{quote(item.Name)} TO {Role.Sql}",
                    _ => $"ALTER DEFAULT PRIVILEGES FOR ROLE {quote(item.Name)} IN SCHEMA {quote(item.Schema)} GRANT {list} ON {(item.Kind == PgKind.FutureTables ? "TABLES" : "SEQUENCES")} TO {Role.Sql}"
                };
            }
        foreach (var column in access.Columns.Where(item => item.Role == Role.Name))
            yield return $"GRANT {column.Privilege} ({column.Columns}) ON {quote(column.Table.Schema)}.{quote(column.Table.Name)} TO {Role.Sql}";
    }

    private static int Differences(IReadOnlySet<string> now, IReadOnlySet<string> was) => now.Count(name => !was.Contains(name)) + was.Count(name => !now.Contains(name));

    /// <summary>Едно щракване върху ред за много таблици е една промяна.</summary>
    public int Changes => changed.GroupBy(item => (item.Key.Kind, item.Key.Schema)).Sum(group => group.SelectMany(item =>
            item.Value.Except(Before(item.Key)).Select(name => "+" + name).Concat(Before(item.Key).Except(item.Value).Select(name => "-" + name))).Distinct().Count()) +
        Differences(Flags, Role.Flags) + Differences(MemberOf, WasMemberOf.ToHashSet()) + (Name != Role.Name ? 1 : 0) + (Password.Length > 0 ? 1 : 0) +
        (Login != Role.Login ? 1 : 0) + (LimitText != Role.Limit.ToString(CultureInfo.InvariantCulture) ? 1 : 0) + (Until.Trim() != Role.Until ? 1 : 0);

    private string LimitText => Limit.Trim().Length == 0 ? "-1" : Limit.Trim();

    public UserPlan Plan()
    {
        if (ReadOnly)
            throw new InvalidOperationException(Tr($"{Role.Label} е служебна роля на сървъра и само се показва."));
        List<UserStatement> login = [], give = [], take = [];
        List<string> warnings = [];
        var quote = SqlDialect.Postgres.Quote;
        if (!Role.IsEveryone)
            PlanLogin(login, warnings);

        foreach (var member in MemberOf.Except(WasMemberOf))
        {
            give.Add(new($"GRANT {quote(member)} TO {Role.Sql}"));
            if (member is "pg_execute_server_program" or "pg_write_server_files" or "pg_read_server_files")
                warnings.Add(Tr($"{member} дава достъп до файловете или програмите на самия сървър. С него може да се стигне до пълна власт."));
            else if (access.Role(member)?.Super == true)
                warnings.Add(Tr($"{member} е с пълна власт над сървъра, а членовете ѝ може да я използват със SET ROLE."));
        }
        foreach (var member in WasMemberOf.Except(MemberOf))
            take.Add(new($"REVOKE {quote(member)} FROM {Role.Sql}"));

        foreach (var group in changed.GroupBy(item => (item.Key.Kind, item.Key.Schema)).OrderBy(group => group.Key.Schema, StringComparer.Ordinal).ThenBy(group => group.Key.Kind))
        {
            var place = new PgPlace(group.Key.Kind, group.Key.Schema);
            var everything = access.Objects.Where(item => place.Covers(item.Key)).ToArray();
            Add(give, true, item => item.Value.Except(Before(item.Key)));
            Add(take, false, item => Before(item.Key).Except(item.Value));

            void Add(List<UserStatement> to, bool grant, Func<KeyValuePair<PgObject, HashSet<string>>, IEnumerable<string>> difference)
            {
                foreach (var same in group.GroupBy(item => string.Join(", ", access.For(place.Kind).Intersect(difference(item))), item => item.Key).Where(same => same.Key.Length > 0))
                {
                    var rights = same.Key.Split(", ");
                    var list = rights.Length > 1 && rights.Length == access.For(place.Kind).Count ? "ALL PRIVILEGES" : same.Key;
                    // Кратката форма засяга и таблиците на самата роля. При отнемане тя би загубила права върху своето.
                    var all = place.Kind is PgKind.Table or PgKind.Sequence && everything.Length > 1 && (grant
                        ? everything.All(item => item.Value.Owner == Role.Name || rights.All(Now(item.Key).Contains))
                        : everything.All(item => item.Value.Owner != Role.Name && !rights.Any(Now(item.Key).Contains)));
                    var names = string.Join(", ", same.Select(item => item.Name).Order(StringComparer.Ordinal).Select(quote));
                    var kind = place.Kind is PgKind.Table or PgKind.FutureTables ? "TABLES" : "SEQUENCES";
                    var target = place.Kind switch
                    {
                        PgKind.Database => $"DATABASE {quote(access.Database)}",
                        PgKind.Schema => $"SCHEMA {quote(place.Schema)}",
                        PgKind.Table or PgKind.Sequence when all => $"ALL {kind} IN SCHEMA {quote(place.Schema)}",
                        PgKind.Table => string.Join(", ", same.Select(item => item.Name).Order(StringComparer.Ordinal).Select(name => $"{quote(place.Schema)}.{quote(name)}")),
                        PgKind.Sequence => "SEQUENCE " + string.Join(", ", same.Select(item => item.Name).Order(StringComparer.Ordinal).Select(name => $"{quote(place.Schema)}.{quote(name)}")),
                        _ => kind
                    };
                    var start = place.Kind is PgKind.FutureTables or PgKind.FutureSequences ? $"ALTER DEFAULT PRIVILEGES FOR ROLE {names} IN SCHEMA {quote(place.Schema)} " : "";
                    to.Add(new($"{start}{(grant ? "GRANT" : "REVOKE")} {list} ON {target} {(grant ? "TO" : "FROM")} {Role.Sql}"));
                    if (grant || place.Kind != PgKind.Table)
                        continue;
                    // Сървърът маха и правото върху отделни колони, когато се отнема същото право за таблицата.
                    foreach (var column in access.Columns.Where(item => item.Role == Role.Name && same.Contains(item.Table) && rights.Contains(item.Privilege)))
                        to.Add(new($"GRANT {column.Privilege} ({column.Columns}) ON {quote(column.Table.Schema)}.{quote(column.Table.Name)} TO {Role.Sql}"));
                }
            }
        }

        if (closed.Count > 0)
            warnings.Add(Tr($"Без промяна остават {MySqlBrowser.Some(closed.Select(item => item.Kind == PgKind.Database ? item.Name : item.Kind == PgKind.Schema ? item.Schema : $"{item.Schema}.{item.Name}").Distinct())}: " +
                $"собственик е {MySqlBrowser.Some(closed.Select(item => access.Objects[item].Owner).Distinct())}, а {access.Current} не може да дава права там."));
        // Права, които няма да стигнат до таблиците.
        foreach (var schema in changed.Where(item => item.Key.Kind is PgKind.Table && item.Value.Except(Before(item.Key)).Any()).Select(item => item.Key.Schema).Distinct())
            if (!Has(new PgPlace(PgKind.Schema, schema), "USAGE"))
                warnings.Add(Tr($"Без USAGE върху схемата {schema} правата за таблиците в нея няма да действат."));
        if (changed.Any(item => item.Value.Except(Before(item.Key)).Any()) && !Has(new PgPlace(PgKind.Database), "CONNECT"))
            warnings.Add(Tr($"Без CONNECT ролята не може да влезе в базата {access.Database}."));
        if (take.Count > 0 && !IsNew)
            warnings.Add(Role.IsEveryone ? Tr("Отнемаш права от всички потребители наведнъж. Остават им само дадените поотделно.")
                : Tr($"Програмите, които влизат с {Role.Name}, губят отнетите права веднага, също и в отворените си връзки."));
        if (Own && take.Count > 0)
            warnings.Insert(0, Tr("Отнемаш права на потребителя, с който си свързан."));
        // Създаването е първо, за да има на кого да се дават права, а преименуването последно.
        var rename = login.Where(item => item.Sql.Contains(" RENAME TO ", StringComparison.Ordinal) && item.Sql == item.Shown).ToArray();
        return new UserPlan(new SqlUser(Role.Label, "", Role: true), [.. login.Except(rename), .. give, .. take, .. rename], warnings, IsNew ? null : access.Lines(Role.Name));
    }

    private void PlanLogin(List<UserStatement> login, List<string> warnings)
    {
        var name = Name.Trim();
        if (name.Length == 0)
            throw new InvalidOperationException(Tr("Въведи име."));
        if (Encoding.UTF8.GetByteCount(name) > 63)
            throw new InvalidOperationException(Tr("Името може да е до 63 байта. Кирилските букви са по два."));
        if (name.StartsWith("pg_", StringComparison.Ordinal) || name.ToLowerInvariant() is "public" or "none")
            throw new InvalidOperationException(Tr($"Името {name} е запазено за сървъра."));
        if (Own && (name != Role.Name || !Login || Role.Flags.Except(Flags).Any(flag => flag is "SUPERUSER" or "CREATEROLE")))
            throw new InvalidOperationException(Tr("Това е потребителят, с който си свързан. Оттук не може да се преименува, да спре да влиза или да загуби управлението на ролите."));
        if (!int.TryParse(LimitText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var limit) || limit < -1)
            throw new InvalidOperationException(Tr("Броят на връзките трябва да е цяло число. Празно е без ограничение."));
        var until = Until.Trim();
        if (until.Length > 0 && until != Role.Until && !DateTimeOffset.TryParse(until, CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException(Tr("Въведи срока като 2027-12-31 или 2027-12-31 18:00. Празно е без край."));

        List<string> options = [];
        if (IsNew || Login != Role.Login)
            options.Add(Login ? "LOGIN" : "NOLOGIN");
        options.AddRange(PgRole.AllFlags.Where(flag => Flags.Contains(flag) != Role.Flags.Contains(flag)).Select(flag => Flags.Contains(flag) ? flag : "NO" + flag));
        if (limit != Role.Limit)
            options.Add($"CONNECTION LIMIT {limit}");
        if (until != Role.Until)
            options.Add($"VALID UNTIL {PostgresDump.Literal(until.Length == 0 ? "infinity" : until)}");
        var start = $"{(IsNew ? "CREATE" : "ALTER")} ROLE {SqlDialect.Postgres.Quote(Role.Name)}";
        if (options.Count > 0 || Password.Length > 0 || IsNew)
        {
            var text = start + string.Concat(options.Select(option => " " + option));
            login.Add(Password.Length == 0 ? new(text) : new($"{text} PASSWORD {PostgresDump.Literal(access.Scram ? Verifier(Password) : Password)}", $"{text} PASSWORD '••••••'", Own ? Password : null));
        }
        if (name != Role.Name)
        {
            login.Add(new($"ALTER ROLE {SqlDialect.Postgres.Quote(Role.Name)} RENAME TO {SqlDialect.Postgres.Quote(name)}"));
            warnings.Add(Tr($"Програмите, които влизат с {Role.Name}, ще спрат, докато не сложиш новото име и при тях. Правата и собствеността остават.") +
                (access.Scram ? "" : Tr(" Ако паролата е записана по стария начин md5, сървърът я изчиства и трябва да зададеш нова.")));
        }
        if (IsNew)
        {
            if (Flags.Contains("SUPERUSER"))
                warnings.Add(Tr("Новият потребител ще има пълна власт над сървъра."));
            return;
        }
        if (Password.Length > 0)
            warnings.Add(Own ? Tr("Това е потребителят, с който си свързан. След смяната Handy DB влиза с новата парола и обновява запомнената. Всичко друго, което влиза с него, ще спре, докато не я смениш и там.")
                : Tr($"Сайтовете и програмите, които влизат с {Role.Name}, ще спрат, докато не смениш паролата и в техните настройки."));
        if (Role.Login && !Login)
            warnings.Add(Tr($"Никой няма да може да влиза с {Role.Name}, докато не го разрешиш отново. Вече отворените връзки остават."));
        if (Flags.Contains("SUPERUSER") && !Role.Super)
            warnings.Add(Tr("SUPERUSER дава пълна власт над сървъра. За него проверки за права няма."));
        if (Flags.Contains("CREATEROLE") && !Role.Flags.Contains("CREATEROLE"))
            warnings.Add(Tr("С CREATEROLE потребителят създава роли и управлява паролите и правата им."));
        if (Role is { Super: true, Login: true } && access.Admins <= 1 && (!Login || !Flags.Contains("SUPERUSER")))
            warnings.Insert(0, Tr("Това е последният потребител с пълна власт, който може да влиза."));
    }

    /// <summary>Паролата се преработва тук, както прави psql. Така тя не стига до сървъра и до дневника му.</summary>
    private static string Verifier(string password)
    {
        const int rounds = 4096;
        var salt = RandomNumberGenerator.GetBytes(16);
        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC)), salt, rounds, HashAlgorithmName.SHA256, 32);
        var stored = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
        return $"SCRAM-SHA-256${rounds}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(stored)}:{Convert.ToBase64String(HMACSHA256.HashData(salted, "Server Key"u8))}";
    }
}
