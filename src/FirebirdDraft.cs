using System.Text.RegularExpressions;

namespace HandyDb;

internal enum FbAccountKind { User, Role, Everyone }

/// <summary>Един ред в списъка. Потребителите са общи за сървъра, а ролите и правата са в самата база.</summary>
/// <param name="Known">Има го на сървъра. Правата остават в базата и след като потребителят е изтрит или файлът е пренесен другаде.</param>
/// <param name="Admin">Може да управлява потребителите. Във Firebird 2.5 не се вижда.</param>
internal sealed record FbAccount(string Name, FbAccountKind Kind, bool Known = true, bool Active = true, bool Admin = false)
{
    public static readonly FbAccount Everyone = new("PUBLIC", FbAccountKind.Everyone);

    public string Key => (Kind == FbAccountKind.Role ? "R:" : "U:") + Name;
    public bool IsRole => Kind == FbAccountKind.Role;
    public bool IsEveryone => Kind == FbAccountKind.Everyone;
    /// <summary>За него сървърът не проверява права.</summary>
    public bool IsOwner => Kind == FbAccountKind.User && Name == "SYSDBA";
    public string Label => IsEveryone ? Tr("всички (PUBLIC)") : Name;
}

/// <summary>Нещо, върху което се дават права. Без име са всички от вида: сървърът няма такова право и то се дава на всеки поотделно.</summary>
/// <param name="Kind">TABLE е и за изгледите. Другите са PROCEDURE, FUNCTION и PACKAGE.</param>
internal sealed record FbPlace(string Kind, string Name = "")
{
    public static readonly FbPlace Tables = new("TABLE");

    public string FullName => Name.Length > 0 ? Name : Kind switch { "TABLE" => Tr("всички таблици и изгледи"), "PROCEDURE" => Tr("всички процедури"), "FUNCTION" => Tr("всички функции"), _ => Tr("всички пакети") };
    public string Sql => (Kind == "TABLE" ? "" : Kind + " ") + SqlDialect.Firebird.Quote(Name);
}

/// <param name="Passes">Дадено е с право да се дава нататък.</param>
/// <param name="Grantor">Който го е дал. Само от негово име може да се отнеме.</param>
/// <param name="Column">Празно е за цялата таблица.</param>
internal sealed record FbRight(FbPlace Place, string User, string Privilege, bool Passes, string Grantor, string Column = "");

/// <param name="Default">Важи и без да се посочи при свързването. Има го от Firebird 4.</param>
internal sealed record FbMember(string Role, string User, bool Passes, string Grantor, bool Default);

/// <summary>Потребителите на сървъра и правата в базата.</summary>
/// <param name="SeesAll">Без права на администратор се вижда само собственият потребител.</param>
/// <param name="Places">Таблиците и процедурите със собствениците им.</param>
/// <param name="Others">Права, които само се показват, по ключ на потребителя.</param>
internal sealed record FbAccess(string Database, int Version, string Current, bool SeesAll, IReadOnlyList<FbAccount> Accounts, IReadOnlyDictionary<FbPlace, string> Places,
    IReadOnlyList<FbRight> Rights, IReadOnlyList<FbMember> Members, IReadOnlyList<(string User, string Text)> Others)
{
    public static readonly string[] Read = ["SELECT"];
    public static readonly string[] Write = ["SELECT", "INSERT", "UPDATE", "DELETE"];

    public static IReadOnlyList<string> For(FbPlace place) => place.Kind == "TABLE" ? [.. Write, "REFERENCES"] : ["EXECUTE"];

    /// <summary>Видовете, от които има поне един обект.</summary>
    public IReadOnlyList<FbPlace> Kinds { get; } = new[] { "TABLE", "PROCEDURE", "FUNCTION", "PACKAGE" }.Where(kind => Places.Keys.Any(place => place.Kind == kind)).Select(kind => new FbPlace(kind)).ToArray();

    private readonly ILookup<string, FbPlace> inside = Places.Keys.ToLookup(place => place.Kind);

    public IEnumerable<FbPlace> Inside(FbPlace place) => place.Name.Length > 0 ? [place] : inside[place.Kind];
    public FbAccount? Find(string key) => Accounts.FirstOrDefault(account => account.Key == key);

    /// <summary>Прочетеното за един ред като текст. По него се разбира дали някой го е променил след прегледа.</summary>
    public IReadOnlyList<string> Lines(string key) => Find(key) is not { } account ? []
        : [account.ToString(), .. Members.Where(member => member.User == key).Select(member => member.ToString()).Order(), .. Rights.Where(right => right.User == key).Select(right => right.ToString()).Order()];
}

/// <summary>Желаното състояние на един потребител или роля. Заявките се съставят от разликата с прочетеното.</summary>
internal sealed partial class FbDraft
{
    private readonly FbAccess access;
    private readonly ILookup<(FbPlace, string), FbRight> before;
    private readonly HashSet<(FbPlace Place, string Privilege)> given = [], taken = [];
    private readonly HashSet<(FbPlace, string)> everyone;

    public FbAccount Account { get; }
    public bool IsNew { get; }
    public bool Own { get; }
    public string Password { get; set; } = "";
    public bool Active { get; set; }
    public bool Admin { get; set; }
    public HashSet<string> Roles { get; }

    public FbDraft(FbAccess access, FbAccount account, bool isNew = false)
    {
        (this.access, Account, IsNew, Active, Admin) = (access, account, isNew, account.Active, account.Admin);
        Own = !isNew && account.Kind == FbAccountKind.User && account.Name == access.Current;
        Roles = RolesBefore();
        before = access.Rights.Where(right => !isNew && right.User == account.Key && right.Column.Length == 0).ToLookup(right => (right.Place, right.Privilege));
        everyone = account.IsEveryone ? [] : access.Rights.Where(right => right.User == FbAccount.Everyone.Key && right.Column.Length == 0).Select(right => (right.Place, right.Privilege)).ToHashSet();
    }

    private HashSet<string> RolesBefore() => IsNew ? [] : access.Members.Where(member => member.User == Account.Key).Select(member => member.Role).ToHashSet();

    public bool Full => Account.IsOwner;
    public bool Has(FbPlace place, string privilege) => given.Contains((place, privilege)) || before.Contains((place, privilege)) && !taken.Contains((place, privilege));

    /// <summary>Откъде идва правото, когато не е дадено точно тук.</summary>
    public string? Source(FbPlace place, string privilege) => Full ? Tr("пълната власт на SYSDBA")
        : Account.Kind == FbAccountKind.User && access.Places.GetValueOrDefault(place) == Account.Name ? Tr("собствеността: той го е създал")
        : everyone.Contains((place, privilege)) ? Tr("PUBLIC: важи за всички") : null;

    public RightState State(FbPlace place, string privilege)
    {
        if (place.Name.Length > 0)
            return given.Contains((place, privilege)) ? RightState.WillGive : taken.Contains((place, privilege)) ? RightState.WillTake
                : before.Contains((place, privilege)) && !Full ? RightState.Given : Source(place, privilege) is not null ? RightState.Inherited : RightState.None;
        var states = access.Inside(place).Select(item => State(item, privilege)).ToHashSet();
        if (states.Count == 1)
            return states.Single();
        // Собствените и общите не пречат останалите да се считат за дадени.
        states.Remove(RightState.Inherited);
        return states.Count == 1 && !states.Contains(RightState.None) ? states.Single()
            : states.Contains(RightState.WillGive) && !states.Contains(RightState.None) && !states.Contains(RightState.WillTake) ? RightState.WillGive
            : states.Contains(RightState.WillTake) && !states.Contains(RightState.Given) && !states.Contains(RightState.WillGive) ? RightState.WillTake : RightState.Some;
    }

    public string Describe(FbPlace place, string privilege, RightState state) => state switch
    {
        RightState.Inherited when place.Name.Length > 0 || Full => Tr($"идва от {Source(place, privilege)}"),
        RightState.Given when place.Name.Length == 0 => Tr("дадено за всички сегашни"),
        _ => RightCell.Text(state)
    };

    private void Put(FbPlace place, string privilege, bool wanted)
    {
        given.Remove((place, privilege));
        taken.Remove((place, privilege));
        if (wanted == before.Contains((place, privilege)))
            return;
        (wanted ? given : taken).Add((place, privilege));
    }

    public void Toggle(FbPlace place, string privilege)
    {
        if (Full)
            return;
        var all = access.Inside(place).Where(item => place.Name.Length > 0 || Has(item, privilege) || Source(item, privilege) is null).ToArray();
        var wanted = !all.All(item => Has(item, privilege));
        foreach (var item in all)
            Put(item, privilege, wanted);
    }

    /// <summary>Готов набор. Празният отнема всичко.</summary>
    public void Set(FbPlace place, string[] rights)
    {
        if (Full)
            return;
        foreach (var item in access.Inside(place))
            foreach (var privilege in FbAccess.For(item))
                Put(item, privilege, rights.Contains(privilege));
    }

    public void GiveReading(FbPlace place)
    {
        if (!Full && !Has(place, "SELECT") && Source(place, "SELECT") is null)
            Put(place, "SELECT", true);
    }

    /// <summary>Правата и ролите на друг, за дублиране.</summary>
    public void CopyFrom(FbAccount other)
    {
        var source = new FbDraft(access, other);
        foreach (var right in source.before)
            if (access.Places.ContainsKey(right.Key.Item1))
                Put(right.Key.Item1, right.Key.Item2, true);
        Roles.UnionWith(source.Roles);
    }

    /// <summary>Таблиците и процедурите с поне едно право, дадено поотделно.</summary>
    public IEnumerable<FbPlace> Used => before.Select(right => right.Key.Item1).Concat(given.Select(item => item.Place)).Concat(Columns.Select(right => right.Place)).Distinct();
    public IEnumerable<FbRight> Columns => IsNew ? [] : access.Rights.Where(right => right.User == Account.Key && right.Column.Length > 0);
    public IEnumerable<(FbPlace Place, string Privilege, bool Wanted)> Changed => given.Select(item => (item.Place, item.Privilege, true)).Concat(taken.Select(item => (item.Place, item.Privilege, false)));

    public int Changes => given.Count + taken.Count + Roles.Except(RolesBefore()).Count() + RolesBefore().Except(Roles).Count() + (Password.Length > 0 ? 1 : 0) + (Active != Account.Active ? 1 : 0) +
        (Admin != Account.Admin ? 1 : 0);

    private static string Quote(string name) => SqlDialect.Firebird.Quote(name);
    // Firebird 2.5 не приема кавички около име на потребител.
    private string UserName(string name) => access.Version >= 3 ? $"\"{name.Replace("\"", "\"\"")}\"" : name;
    private string To => Account.Kind switch { FbAccountKind.Everyone => "PUBLIC", FbAccountKind.Role => "ROLE " + Quote(Account.Name), _ => "USER " + UserName(Account.Name) };
    private string Member => Account.IsRole ? Quote(Account.Name) : UserName(Account.Name);
    private string By(string grantor) => grantor == access.Current || grantor.Length == 0 ? "" : $" GRANTED BY {UserName(grantor)}";

    private static string List(IEnumerable<string> privileges) => string.Join(", ", FbAccess.For(FbPlace.Tables).Append("EXECUTE").Where(privileges.Contains));

    /// <summary>Прочетеното от сървъра като заявки. Служи само за преглед.</summary>
    public IEnumerable<string> Describe()
    {
        if (Account.IsRole)
            yield return $"CREATE ROLE {Quote(Account.Name)}";
        else if (Account is { IsEveryone: false, Known: true })
            yield return $"CREATE USER {UserName(Account.Name)} PASSWORD '••••••'{(Account.Active ? "" : " INACTIVE")}{(Account.Admin ? " GRANT ADMIN ROLE" : "")}";
        foreach (var member in access.Members.Where(member => member.User == Account.Key))
            yield return $"GRANT {(member.Default ? "DEFAULT " : "")}{Quote(member.Role)} TO {Member}{(member.Passes ? " WITH ADMIN OPTION" : "")}";
        foreach (var group in access.Rights.Where(right => right.User == Account.Key).GroupBy(right => (right.Place, right.Passes, right.Column, Grantor: right.Column.Length > 0 ? right.Privilege : "")).OrderBy(group => group.Key.Place.Kind != "TABLE").ThenBy(group => group.Key.Place.Name, StringComparer.Ordinal))
            yield return $"GRANT {List(group.Select(right => right.Privilege).ToHashSet())}{(group.Key.Column.Length > 0 ? $" ({Quote(group.Key.Column)})" : "")} ON {group.Key.Place.Sql} TO {To}{(group.Key.Passes ? " WITH GRANT OPTION" : "")}";
        foreach (var (_, text) in access.Others.Where(other => other.User == Account.Key))
            yield return text;
    }

    public UserPlan Plan()
    {
        List<UserStatement> login = [], give = [], take = [];
        List<string> warnings = [];
        PlanLogin(login, warnings);
        var roles = RolesBefore();
        give.AddRange(Roles.Except(roles).Select(role => new UserStatement($"GRANT {Quote(role)} TO {Member}")));
        foreach (var member in access.Members.Where(member => !IsNew && member.User == Account.Key && !Roles.Contains(member.Role)))
            take.Add(new($"REVOKE {Quote(member.Role)} FROM {Member}{By(member.Grantor)}"));
        if (Roles.Except(roles).Any())
            warnings.Add(access.Version >= 4 ? Tr("Правата на ролята важат, когато програмата я посочи при свързването.") : Tr("Правата на ролята важат само когато програмата я посочи при свързването."));
        foreach (var place in given.GroupBy(item => item.Place).OrderBy(group => group.Key.Kind != "TABLE").ThenBy(group => group.Key.Name, StringComparer.Ordinal))
            give.Add(new($"GRANT {List(place.Select(item => item.Privilege).ToHashSet())} ON {place.Key.Sql} TO {To}"));
        var passed = false;
        foreach (var place in taken.SelectMany(item => before[item]).GroupBy(right => (right.Place, right.Grantor)).OrderBy(group => group.Key.Place.Kind != "TABLE").ThenBy(group => group.Key.Place.Name, StringComparer.Ordinal))
        {
            passed |= place.Any(right => right.Passes);
            take.Add(new($"REVOKE {List(place.Select(right => right.Privilege).ToHashSet())} ON {place.Key.Place.Sql} FROM {To}{By(place.Key.Grantor)}"));
        }
        if (passed)
            warnings.Add(Tr($"{Account.Label} може да е дал част от правата и на други. Отнемат се и от тях."));
        if (take.Count > 0)
        {
            warnings.Add(Account.IsEveryone ? Tr("Отнемаш права от всички наведнъж. Остават им само дадените поотделно.") : Tr($"Програмите, които влизат с {Account.Name}, губят отнетите права."));
            if (Own)
                warnings.Insert(0, Tr("Отнемаш права на потребителя, с който си свързан."));
        }
        if (Columns.Any(column => taken.Contains((column.Place, column.Privilege))))
            warnings.Add(Tr("Дадените за отделни колони права остават. Те се виждат в раздела SQL."));
        return new UserPlan(new SqlUser(Account.Label, "", Role: true), [.. login, .. give, .. take], warnings, IsNew ? null : access.Lines(Account.Key));
    }

    private void PlanLogin(List<UserStatement> login, List<string> warnings)
    {
        if (Account.IsEveryone)
            return;
        if (IsNew && NameProblem(Account.Name, access.Version) is { } wrong)
            throw new InvalidOperationException(wrong);
        if (Account.IsRole)
        {
            if (IsNew)
                login.Add(new($"CREATE ROLE {Quote(Account.Name)}"));
            return;
        }
        var name = UserName(Account.Name);
        string state = Active == Account.Active ? "" : Active ? " ACTIVE" : " INACTIVE", admin = Admin == (Account.Admin && !IsNew) ? "" : Admin ? " GRANT ADMIN ROLE" : " REVOKE ADMIN ROLE";
        if (Password.Length > 0 && access.Version < 3 && System.Text.Encoding.UTF8.GetByteCount(Password) > 8)
            warnings.Add(Tr("Firebird 2.5 гледа само първите 8 знака от паролата."));
        if (IsNew)
        {
            login.Add(new($"CREATE USER {name} PASSWORD {Secret()}{state}{admin}", $"CREATE USER {name} PASSWORD '••••••'{state}{admin}"));
            warnings.Add(Tr("Потребителят е за целия сървър, а правата са само в тази база."));
        }
        else if (Password.Length > 0 || state.Length > 0 || admin.Length > 0)
        {
            if (Own && (!Active || !Admin && Account.Admin))
                throw new InvalidOperationException(Tr("Това е потребителят, с който си свързан. Оттук не може да се спре или да загуби управлението на потребителите."));
            login.Add(new($"ALTER USER {name}{(Password.Length > 0 ? " PASSWORD " + Secret() : "")}{state}{admin}", $"ALTER USER {name}{(Password.Length > 0 ? " PASSWORD '••••••'" : "")}{state}{admin}",
                Own && Password.Length > 0 ? Password : null));
            if (Password.Length > 0)
                warnings.Add(Own ? Tr("Това е потребителят, с който си свързан. След смяната Handy DB влиза с новата парола и обновява запомнената. Всичко друго, което влиза с него, ще спре, докато не я смениш и там.")
                    : Tr($"Програмите, които влизат с {Account.Name}, ще спрат, докато не смениш паролата и в техните настройки."));
            if (!Active)
                warnings.Add(Tr($"Никой няма да може да влиза с {Account.Name}, докато не го разрешиш отново. Вече отворените връзки остават."));
        }
        if (Admin && admin.Length > 0)
            warnings.Add(Tr("Администраторът може да създава, променя и изтрива потребители на целия сървър."));
        string Secret() => $"'{Password.Replace("'", "''")}'";
    }

    public UserPlan Drop()
    {
        List<string> warnings = [];
        List<UserStatement> statements = [];
        if (Account.IsRole)
        {
            if (access.Members.Where(member => member.Role == Account.Name).Select(member => member.User[2..]).ToArray() is { Length: > 0 } members)
                warnings.Add(Tr($"Правата, които идват от нея, губят и членовете ѝ: {MySqlBrowser.Some(members)}."));
            statements.Add(new($"DROP ROLE {Quote(Account.Name)}"));
        }
        else
        {
            // Правата остават в базата и след изтриването. Нов потребител със същото име би ги получил.
            if (access.Rights.Any(right => right.User == Account.Key) || access.Members.Any(member => member.User == Account.Key) || access.Others.Any(other => other.User == Account.Key))
                statements.Add(new($"REVOKE ALL ON ALL FROM {To}"));
            if (Account.Known)
            {
                statements.Add(new($"DROP USER {UserName(Account.Name)}"));
                warnings.Add(Tr($"{Account.Name} се изтрива от целия сървър и програмите, които влизат с него, ще спрат. Паролата не може да се върне. Правата му в другите бази остават записани там."));
            }
            if (access.Places.Count(place => place.Value == Account.Name) is > 0 and var owned)
                warnings.Add(Tr($"Обектите, които е създал ({owned:N0}), остават с данните си."));
        }
        return new UserPlan(new SqlUser(Account.Label, "", Role: true), statements, warnings, access.Lines(Account.Key));
    }

    public static string? NameProblem(string name, int version) => name.Length == 0 ? Tr("Въведи име.")
        : name.Length > (version >= 4 ? 63 : 31) ? Tr($"Името може да е до {(version >= 4 ? 63 : 31)} знака.")
        : !Simple().IsMatch(name) ? Tr("Името може да съдържа латински букви, цифри и _ и започва с буква.")
        : name is "PUBLIC" or "SYSDBA" or "NONE" or "RDB$ADMIN" ? Tr($"Името {name} е запазено за сървъра.") : null;

    [GeneratedRegex(@"^[A-Z][A-Z0-9_$]*$")]
    private static partial Regex Simple();
}
