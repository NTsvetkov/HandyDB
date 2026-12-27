using System.Text;
using System.Text.RegularExpressions;

namespace HandyDb;

/// <summary>Потребител или роля на сървъра. Един човек с два хоста е два отделни потребителя.</summary>
internal sealed record SqlUser(string Name, string Host, bool Role = false, bool System = false, bool Locked = false, bool Admin = false)
{
    // В MariaDB ролите нямат хост.
    public string Label => (Name.Length == 0 ? Tr("(без име)") : Name) + (Role && Host.Length == 0 ? "" : "@" + Host);
    public string Account => Role && Host.Length == 0 ? SqlDialect.MySql.Quote(Name) : $"{UserGrants.Literal(Name)}@{UserGrants.Literal(Host)}";
    public bool Is(SqlUser other) => Name == other.Name && Host.Equals(other.Host, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Къде важи едно право. При база името е така, както го пази сървърът: _ и % в него са заместващи знаци.</summary>
internal sealed record GrantScope(string Database, string Table)
{
    public static readonly GrantScope Server = new("", "");
    public bool IsServer => Database.Length == 0;
    public bool IsTable => Table.Length > 0;
    public string Sql => IsServer ? "*.*" : SqlDialect.MySql.Quote(Database) + "." + (IsTable ? SqlDialect.MySql.Quote(Table) : "*");
    public string Name => IsServer ? Tr("Целият сървър") : IsTable ? Table : Plain(Database);
    public string FullName => IsServer ? Tr("целия сървър") : IsTable ? $"{Database}.{Table}" : Tr("базата ") + Plain(Database);

    /// <summary>Базата, за която е редът, без знаците за точно съвпадение.</summary>
    public string Schema => IsTable ? Database : Plain(Database);

    private static string Plain(string pattern) => Regex.Replace(pattern, @"\\([_%\\])", "$1");
}

/// <summary>Права, които се показват и пазят, но не се редактират: върху колони, процедури и функции.</summary>
/// <param name="Columns">Право и колоните му, например SELECT и (`a`, `b`). Празно при процедура.</param>
internal sealed record GrantExtra(GrantScope? Scope, string Privileges, string Target, bool GrantOption, IReadOnlyList<(string Privilege, string Columns)> Columns)
{
    public string Sql(string account) => $"GRANT {Privileges} ON {Target} TO {account}{(GrantOption ? " WITH GRANT OPTION" : "")}";
}

/// <param name="LiteralNames">При partial_revokes в MySQL _ и % в името на база не са заместващи знаци.</param>
/// <param name="Privileges">Всички права на този сървър и обяснението му за тях.</param>
internal sealed record UserServer(bool MariaDb, Version Version, bool LiteralNames, bool IgnoreCase,
    IReadOnlyList<(string Name, string Comment)> Privileges, IReadOnlyList<string> Plugins)
{
    public const string GrantOption = "GRANT OPTION";
    private static readonly HashSet<string> Tables = Names("SELECT,INSERT,UPDATE,DELETE,CREATE,DROP,GRANT OPTION,REFERENCES,INDEX,ALTER,CREATE VIEW,SHOW VIEW,TRIGGER,DELETE HISTORY");
    private static readonly HashSet<string> Databases = [.. Tables, .. Names("CREATE TEMPORARY TABLES,LOCK TABLES,EXECUTE,CREATE ROUTINE,ALTER ROUTINE,EVENT,SHOW CREATE ROUTINE")];

    public bool CanLock => Version >= (MariaDb ? new Version(10, 4, 2) : new Version(5, 7, 6));

    public string Text => $"{(MariaDb ? "MariaDB" : "MySQL")} {Version.ToString(2)}";

    public IEnumerable<(string Name, string Comment)> For(GrantScope scope) => scope.IsServer ? Privileges
        : Privileges.Where(item => (scope.IsTable ? Tables : Databases).Contains(item.Name));

    /// <summary>ALL PRIVILEGES не включва правото да се дават права.</summary>
    public HashSet<string> All(GrantScope scope) => For(scope).Select(item => item.Name).Where(name => name != GrantOption).ToHashSet();

    /// <summary>Името за GRANT, с което важи само за тази база.</summary>
    public string Exact(string schema) => LiteralNames ? schema : Regex.Replace(schema, @"[_%\\]", @"\$0");

    /// <summary>Дали редът важи и за други бази освен тази, която се вижда в името му.</summary>
    public bool IsWide(GrantScope scope) => !LiteralNames && !scope.IsServer && !scope.IsTable && Regex.IsMatch(scope.Database, @"(?<!\\)(\\\\)*[_%]");

    public bool Matches(GrantScope scope, string schema)
    {
        if (scope.IsServer || scope.IsTable)
            return false;
        if (LiteralNames)
            return scope.Database.Equals(schema, Comparison);
        var pattern = Regex.Replace(scope.Database, @"\\(.)|(.)", found =>
            found.Groups[1].Success ? Regex.Escape(found.Groups[1].Value) : found.Value switch { "_" => ".", "%" => ".*", var other => Regex.Escape(other) },
            RegexOptions.Singleline);
        return Regex.IsMatch(schema, $@"\A{pattern}\z", RegexOptions.Singleline | (IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
    }

    /// <summary>Сървърът прилага само най-точния ред за базата и не го събира с по-широките.</summary>
    public GrantScope? Applied(IEnumerable<GrantScope> scopes, string schema) =>
        scopes.Where(scope => Matches(scope, schema)).OrderByDescending(scope =>
            !IsWide(scope) ? int.MaxValue : Regex.Match(scope.Database, @"(?<!\\)[_%]").Index).FirstOrDefault();

    public StringComparison Comparison => IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static HashSet<string> Names(string text) => text.Split(',').ToHashSet();
}

/// <summary>Правата на един потребител, прочетени от SHOW GRANTS.</summary>
internal sealed partial class UserGrants
{
    public Dictionary<GrantScope, HashSet<string>> Rights { get; } = new() { [GrantScope.Server] = [] };
    public List<GrantExtra> Extras { get; } = [];
    public List<string> Roles { get; } = [];
    /// <summary>Бази, за които MySQL е отнел част от правата за целия сървър.</summary>
    public Dictionary<string, HashSet<string>> Restrictions { get; } = [];
    /// <summary>Редове, които програмата не разбира. Показват се и не се пипат.</summary>
    public List<string> Other { get; } = [];
    public IReadOnlyList<string> Lines { get; private init; } = [];

    public static UserGrants Parse(IReadOnlyList<string> lines, UserServer server)
    {
        var result = new UserGrants { Lines = lines };
        foreach (var line in lines)
            result.Add(line, server);
        return result;
    }

    private void Add(string line, UserServer server)
    {
        // В копието съдържанието на кавичките е скрито, затова ON и TO в име не объркват четенето.
        var shape = Shape(line);
        var revoke = shape.StartsWith("REVOKE ", StringComparison.Ordinal);
        var end = shape.IndexOf(revoke ? " FROM " : " TO ", StringComparison.Ordinal);
        if (end < 0 || !revoke && !shape.StartsWith("GRANT ", StringComparison.Ordinal))
        {
            Other.Add(line);
            return;
        }
        var start = shape.IndexOf(' ') + 1;
        var on = shape.IndexOf(" ON ", 0, end, StringComparison.Ordinal);
        if (on < 0)
        {
            (revoke ? Other : Roles).Add(revoke ? line : line[start..end]);
            return;
        }
        var target = line[(on + 4)..end];
        var targetShape = shape[(on + 4)..end];
        var option = shape.IndexOf("GRANT OPTION", end, StringComparison.Ordinal) >= 0;
        var items = Items(line[start..on], shape[start..on]);
        if (items.Contains("PROXY"))
        {
            Other.Add(line);
            return;
        }
        if (Scope(target, targetShape) is not { } scope)
        {
            Extras.Add(new GrantExtra(null, line[start..on], target, option, []));
            return;
        }
        if (revoke)
        {
            Restrictions[scope.Database] = Restrictions.GetValueOrDefault(scope.Database, []).Concat(Expand(items)).ToHashSet();
            return;
        }
        if (!Rights.TryGetValue(scope, out var rights))
            Rights[scope] = rights = [];
        rights.UnionWith(Expand(items.Where(item => !item.Contains('('))));
        if (option)
            rights.Add(UserServer.GrantOption);
        var columns = items.Where(item => item.Contains('(')).ToArray();
        if (columns.Length > 0)
            Extras.Add(new GrantExtra(scope, string.Join(", ", columns), target, false,
                columns.Select(item => (item[..item.IndexOf('(')].Trim().ToUpperInvariant(), item[item.IndexOf('(')..])).ToArray()));

        IEnumerable<string> Expand(IEnumerable<string> names) => names.Select(name => name.ToUpperInvariant()).Where(name => name != "USAGE")
            .SelectMany(name => name is "ALL PRIVILEGES" or "ALL" ? server.All(scope) : (IEnumerable<string>)[Known(name)]);

        // Старото име на правото остава валидно, но SHOW PRIVILEGES дава новото.
        string Known(string name) => (name, server.MariaDb) switch
        {
            _ when server.Privileges.Any(item => item.Name == name) => name,
            ("REPLICATION CLIENT", true) => "BINLOG MONITOR",
            ("DELETE VERSIONING ROWS", _) => "DELETE HISTORY",
            ("REPLICA MONITOR", _) => "SLAVE MONITOR",
            _ => name
        };
    }

    private static GrantScope? Scope(string target, string shape)
    {
        if (target == "*.*")
            return GrantScope.Server;
        var dot = shape.IndexOf('.');
        if (dot < 0 || !target.StartsWith('`'))
            return null;
        var table = target[(dot + 1)..];
        return new GrantScope(SqlDialect.MySql.Unquote(target[..dot]), table == "*" ? "" : SqlDialect.MySql.Unquote(table));
    }

    private static List<string> Items(string text, string shape)
    {
        List<string> items = [];
        var (depth, start) = (0, 0);
        for (var index = 0; index <= shape.Length; index++)
        {
            if (index < shape.Length && shape[index] is '(' or ')')
                depth += shape[index] == '(' ? 1 : -1;
            if (index < shape.Length && (shape[index] != ',' || depth > 0))
                continue;
            items.Add(text[start..index].Trim());
            start = index + 1;
        }
        return items;
    }

    private static string Shape(string text) => Quoted().Replace(text, found => new string('\u0001', found.Length));

    /// <summary>Низ за заявка. Сесията за запис е без NO_BACKSLASH_ESCAPES, затова и наклонената черта се удвоява.</summary>
    public static string Literal(string text) => "'" + text.Replace(@"\", @"\\").Replace("'", "''") + "'";

    /// <summary>Скрива паролите и хешовете им, както ги връщат SHOW GRANTS и SHOW CREATE USER.</summary>
    public static string Hide(string sql) => Secret().Replace(sql, "${before}'••••••'");

    [GeneratedRegex(@"`(?:[^`]|``)*`|'(?:[^'\\]|\\.|'')*'", RegexOptions.Singleline)]
    private static partial Regex Quoted();

    [GeneratedRegex(@"(?<before>\b(?:AS|BY|PASSWORD|USING)\s+\(?)(?:'(?:[^'\\]|\\.|'')*'|0x[0-9A-Fa-f]+)", RegexOptions.Singleline)]
    private static partial Regex Secret();
}
