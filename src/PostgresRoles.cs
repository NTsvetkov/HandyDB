using Npgsql;

namespace HandyDb;

internal sealed partial class PostgresBrowser
{
    /// <summary>Името на базата, към която е тази връзка.</summary>
    public string DatabaseName => database;

    /// <summary>Ролите са общи за сървъра, но правата върху схеми и таблици се виждат само от самата база.</summary>
    public async Task<PgAccess> AccessAsync(string name, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await (server ?? this).Inside(name).OpenAsync(null, linked.Token);
        await RunAsync(connection, "BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY", linked.Token);
        var access = await ReadAccessAsync(connection, linked.Token);
        await RunAsync(connection, "COMMIT", linked.Token);
        return access;
    }

    private static async Task<PgAccess> ReadAccessAsync(NpgsqlConnection connection, CancellationToken token)
    {
        var modern = connection.PostgreSqlVersion.Major >= 16;
        var (current, super, scram, name) = (await ReadAsync(connection,
            "SELECT current_user::text, (SELECT rolsuper FROM pg_roles WHERE rolname = current_user), current_setting('password_encryption') = 'scram-sha-256', current_database()::text",
            reader => (reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetString(3)), token)).Single();
        // pg_roles е четим за всички и не показва паролите.
        var roles = await ReadAsync(connection, """
            SELECT rolname::text, rolcanlogin, rolinherit, rolconnlimit, CASE WHEN rolvaliduntil = 'infinity' THEN '' ELSE COALESCE(rolvaliduntil::text, '') END,
                rolsuper, rolcreatedb, rolcreaterole, rolreplication, rolbypassrls, COALESCE(rolconfig, '{}')
            FROM pg_roles ORDER BY rolname
            """, reader => new PgRole(reader.GetString(0), reader.GetBoolean(1), PgRole.AllFlags.Where((_, index) => reader.GetBoolean(5 + index)).ToHashSet(),
                reader.GetBoolean(2), reader.GetInt32(3), reader.GetString(4), reader.GetFieldValue<string[]>(10)), token);
        var members = await ReadAsync(connection, $"""
            SELECT r.rolname::text, m.rolname::text, {(modern ? "bool_or(a.inherit_option)" : "m.rolinherit")}, bool_or(a.admin_option)
            FROM pg_auth_members a JOIN pg_roles r ON r.oid = a.roleid JOIN pg_roles m ON m.oid = a.member GROUP BY r.rolname, m.rolname, m.rolinherit
            """, reader => new PgMember(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3)), token);
        var actable = (await ReadAsync(connection, "SELECT rolname::text FROM pg_roles WHERE pg_has_role(oid, 'USAGE')", reader => reader.GetString(0), token)).ToHashSet();

        const string user = "n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'";
        Dictionary<PgObject, (string Owner, Dictionary<string, HashSet<string>> Rights, HashSet<string> Passing)> objects = [];
        void Add(PgObject item, string owner, string? grantee = null, string privilege = "", bool passing = false)
        {
            if (!objects.TryGetValue(item, out var acl))
                objects[item] = acl = (owner, [], []);
            if (grantee is null || grantee == owner)
                return;
            if (!acl.Rights.TryGetValue(grantee, out var rights))
                acl.Rights[grantee] = rights = [];
            rights.Add(privilege);
            if (passing)
                acl.Passing.Add(grantee);
        }
        // Обект без записани права има тези по подразбиране. Нулевата роля е PUBLIC.
        foreach (var (kind, schema, item, owner, grantee, privilege, passing) in await ReadAsync(connection, $"""
            WITH o AS (
                SELECT 0 AS kind, '' AS schema, datname::text AS name, datdba AS owner, COALESCE(datacl, acldefault('d', datdba)) AS acl FROM pg_database WHERE datname = current_database()
                UNION ALL SELECT 1, n.nspname, n.nspname, n.nspowner, COALESCE(n.nspacl, acldefault('n', n.nspowner)) FROM pg_namespace n WHERE {user}
                UNION ALL SELECT CASE WHEN c.relkind = 'S' THEN 3 ELSE 2 END, n.nspname, c.relname, c.relowner,
                    COALESCE(c.relacl, acldefault(CASE WHEN c.relkind = 'S' THEN 's' ELSE 'r' END::"char", c.relowner))
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE {user} AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')
                    AND NOT (c.relkind = 'S' AND EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'i'))
            )
            SELECT o.kind, o.schema, o.name, pg_get_userbyid(o.owner)::text, CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee)::text END, a.privilege_type, a.is_grantable
            FROM o LEFT JOIN LATERAL aclexplode(o.acl) a ON true
            """, reader => ((PgKind)reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(5) ? null : reader.GetString(4), reader.IsDBNull(5) ? "" : reader.GetString(5), !reader.IsDBNull(6) && reader.GetBoolean(6)), token, timeout: 60))
            Add(new PgObject(kind, schema, item), owner, grantee, privilege, passing);

        // Бъдещите обекти: редът важи само за създаденото от една роля. Показват се тези, които вече създават в схемата, и свързаният потребител.
        List<(string, PgKind, string, string)> everywhere = [];
        var defaults = await ReadAsync(connection, """
            SELECT pg_get_userbyid(d.defaclrole)::text, COALESCE(n.nspname::text, ''), CASE d.defaclobjtype WHEN 'r' THEN 4 ELSE 5 END,
                CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee)::text END, a.privilege_type, a.is_grantable
            FROM pg_default_acl d LEFT JOIN pg_namespace n ON n.oid = d.defaclnamespace CROSS JOIN LATERAL aclexplode(d.defaclacl) a WHERE d.defaclobjtype IN ('r', 'S')
            """, reader => (Creator: reader.GetString(0), Schema: reader.GetString(1), Kind: (PgKind)reader.GetInt32(2), Grantee: reader.GetString(3), Privilege: reader.GetString(4),
                Passing: reader.GetBoolean(5)), token);
        foreach (var schema in objects.Keys.Where(item => item.Kind == PgKind.Schema).Select(item => item.Schema).ToArray())
            foreach (var creator in objects.Where(item => item.Key.Schema == schema && item.Key.Kind is PgKind.Table or PgKind.Sequence && item.Key.Schema == schema).Select(item => item.Value.Owner)
                .Append(current).Concat(defaults.Where(item => item.Schema == schema).Select(item => item.Creator)).Where(creator => super || actable.Contains(creator)).Distinct().ToArray())
            {
                Add(new PgObject(PgKind.FutureTables, schema, creator), creator);
                Add(new PgObject(PgKind.FutureSequences, schema, creator), creator);
            }
        foreach (var item in defaults)
            if (item.Schema.Length == 0)
                everywhere.Add((item.Creator, item.Kind, item.Grantee, item.Privilege));
            else if (objects.ContainsKey(new PgObject(item.Kind, item.Schema, item.Creator)))
                Add(new PgObject(item.Kind, item.Schema, item.Creator), item.Creator, item.Grantee, item.Privilege, item.Passing);

        var columns = await ReadAsync(connection, $"""
            SELECT n.nspname::text, c.relname::text, CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee)::text END, a.privilege_type,
                string_agg(quote_ident(t.attname), ', ' ORDER BY t.attnum)
            FROM pg_attribute t JOIN pg_class c ON c.oid = t.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace CROSS JOIN LATERAL aclexplode(t.attacl) a
            WHERE {user} AND t.attacl IS NOT NULL AND NOT t.attisdropped GROUP BY 1, 2, 3, 4 ORDER BY 1, 2, 3, 4
            """, reader => new PgColumnRight(new PgObject(PgKind.Table, reader.GetString(0), reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4)), token);
        return new PgAccess(name, connection.PostgreSqlVersion, current, scram, [.. roles, PgRole.New(PgRole.Everyone, false)], members,
            objects.ToDictionary(item => item.Key, item => new PgAcl(item.Value.Owner, item.Value.Rights, item.Value.Passing)), columns, actable, everywhere);
    }

    /// <summary>Изпълнява всички промени в една транзакция и проверява дали правата са станали точно каквито са поискани.</summary>
    public async Task ChangeRolesAsync(PgAccess reviewed, IReadOnlyList<(RoleDraft Draft, UserPlan Plan)> changes, Action<string>? ownPassword = null)
    {
        RequireWrites();
        var main = server ?? this;
        var token = lifetime.Token;
        try
        {
            await using var connection = await main.Inside(reviewed.Database).OpenAsync(null, token, write: true);
            await RunAsync(connection, "BEGIN", token);
            var now = await ReadAccessAsync(connection, token);
            foreach (var (draft, plan) in changes)
            {
                if (plan.Before is null && now.Role(draft.Role.Name) is not null)
                    throw new InvalidOperationException(Tr($"Вече има роля {draft.Role.Name}. Нищо не е изпълнено."));
                if (plan.Before is not null && !now.Lines(draft.Role.Name).SequenceEqual(plan.Before))
                    throw new InvalidOperationException(Tr($"{draft.Role.Label} е променен след прегледа. Нищо не е изпълнено. Обнови и прегледай отново."));
            }
            foreach (var statement in changes.SelectMany(change => change.Plan.Statements))
                try
                {
                    await RunAsync(connection, statement.Sql, token);
                }
                catch (PostgresException error)
                {
                    throw new InvalidOperationException(Tr($"{Explain(error, Tr("Нищо не е променено."))} Спря на: {statement.Shown}"), error);
                }
            // Сървърът само предупреждава, когато нямаш право да дадеш нещо, и не отнема дадено от друга роля.
            now = await ReadAccessAsync(connection, token);
            foreach (var (draft, _) in changes)
                foreach (var item in draft.Changed.Where(now.Objects.ContainsKey))
                {
                    var real = now.Objects[item].Rights.GetValueOrDefault(draft.Role.IsEveryone ? draft.Role.Name : draft.Name.Trim()) ?? [];
                    var wanted = draft.Now(item);
                    if (!wanted.SetEquals(real))
                        throw new InvalidOperationException(Tr($"Сървърът не прие промяната на {string.Join(", ", wanted.Except(real).Concat(real.Except(wanted)))} за " +
                            $"{(item.Kind == PgKind.Database ? item.Name : item.Kind == PgKind.Schema ? Tr("схемата ") + item.Schema : $"{item.Schema}.{item.Name}")}. " +
                            $"Собственик е {now.Objects[item].Owner}: само той, негов член или SUPERUSER може да сменя тези права, а даденото от друга роля се отнема от нея. Нищо не е променено."));
                }
            await RunAsync(connection, "COMMIT", token);
        }
        catch (NpgsqlException error) when (error is not PostgresException)
        {
            throw new InvalidOperationException(Tr($"Връзката прекъсна: {error.Message.TrimEnd('.')}. Обнови, за да видиш дали промените са записани."), error);
        }
        if (changes.SelectMany(change => change.Plan.Statements).Select(statement => statement.OwnPassword).LastOrDefault(password => password is not null) is { } changed)
        {
            main.UsePassword(changed);
            ownPassword?.Invoke(changed);
        }
    }

    private void UsePassword(string password)
    {
        foreach (var browser in opened.Values.Append(this))
        {
            browser.ClearPool();
            browser.connectionString = new NpgsqlConnectionStringBuilder(browser.connectionString) { Password = password }.ConnectionString;
        }
    }

    /// <summary>Сървърът не трие роля с обекти или права в която и да е база. Обектите се прехвърлят, а правата се чистят.</summary>
    public async Task<UserPlan> PlanDropRoleAsync(PgAccess access, PgRole role, CancellationToken cancellationToken)
    {
        RequireWrites();
        if (role.Name == access.Current)
            throw new InvalidOperationException(Tr("Това е потребителят, с който си свързан. Не може да се изтрие оттук."));
        if (role.System || role.IsEveryone)
            throw new InvalidOperationException(Tr($"{role.Label} е част от сървъра и не може да се изтрие."));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var connection = await (server ?? this).Inside(access.Database).OpenAsync(null, linked.Token);
        var places = await ReadAsync(connection, """
            SELECT COALESCE(d.datname::text, CASE WHEN s.classid = 'pg_database'::regclass THEN (SELECT datname::text FROM pg_database WHERE oid = s.objid) END, current_database()::text),
                count(*) FILTER (WHERE s.deptype = 'o'), COALESCE(bool_and(d.datallowconn), true)
            FROM pg_shdepend s LEFT JOIN pg_database d ON d.oid = s.dbid
            WHERE s.refclassid = 'pg_authid'::regclass AND s.refobjid = (SELECT oid FROM pg_roles WHERE rolname = @name) GROUP BY 1 ORDER BY 1
            """, reader => (Database: reader.GetString(0), Owned: reader.GetInt64(1), Open: reader.GetBoolean(2)), linked.Token, [("name", role.Name)]);
        if (places.FirstOrDefault(place => !place.Open) is { Database: { } closed })
            throw new InvalidOperationException(Tr($"{role.Name} има обекти или права в базата {closed}, а тя не приема връзки. Затова не може да се изтрие."));
        List<string> warnings = [];
        if (role.Login)
            warnings.Add(Tr($"Сайтовете и програмите, които влизат с {role.Name}, ще спрат. Паролата не може да се върне."));
        if (role is { Super: true, Login: true } && access.Admins <= 1)
            warnings.Insert(0, Tr("Това е последният потребител с пълна власт, който може да влиза."));
        var active = (await ReadAsync(connection, "SELECT count(*) FROM pg_stat_activity WHERE usename = @name", reader => reader.GetInt64(0), linked.Token, [("name", role.Name)])).Single();
        if (active > 0)
            warnings.Add(Tr($"В момента има отворени връзки с {role.Name}: {active:N0}. Те ще спрат да работят."));
        if (access.Members.Where(item => item.Role == role.Name && item.Inherits).Select(item => item.Member).ToArray() is { Length: > 0 } members)
            warnings.Add(Tr($"Правата, които идват от нея, губят и членовете ѝ: {MySqlBrowser.Some(members)}."));
        var owned = places.Where(place => place.Owned > 0).ToArray();
        if (owned.Length > 0)
            warnings.Add(Tr($"Таблиците и другите неща, на които е собственик, остават с данните си и стават на {access.Current}: " +
                $"{string.Join(", ", owned.Select(place => $"{place.Database} ({place.Owned:N0})"))}."));
        if (places.Any(place => place.Database != access.Database))
            warnings.Add(Tr("Правата са в повече от една база. Всяка се чисти отделно, а самата роля се трие последна."));

        // Избраната база е последна и там се трие и ролята. DROP OWNED вече чисти само правата, защото обектите са прехвърлени.
        List<UserStatement> statements = [];
        // Който не е SUPERUSER, първо трябва да получи правата на ролята. Членството изчезва заедно с нея.
        if (places.Count > 0 && !access.CanActAs.Contains(role.Name))
            statements.Add(new($"GRANT {role.Sql} TO {Quote(access.Current)}{(access.Version.Major >= 16 ? " WITH INHERIT TRUE" : "")}")
            {
                Database = places.OrderBy(place => place.Database == access.Database).First().Database
            });
        foreach (var place in places.OrderBy(place => place.Database == access.Database))
        {
            var clean = $"REASSIGN OWNED BY {role.Sql} TO {Quote(access.Current)};\nDROP OWNED BY {role.Sql}";
            statements.Add(new(clean, Tr($"-- в база {place.Database}\n{clean}")) { Database = place.Database });
        }
        statements.Add(new($"DROP ROLE {role.Sql}") { Database = access.Database });
        return new UserPlan(new SqlUser(role.Name, "", Role: true), statements, warnings, access.Lines(role.Name));
    }

    public async Task DropRoleAsync(PgAccess reviewed, PgRole role, UserPlan plan)
    {
        RequireWrites();
        var token = lifetime.Token;
        if (!(await AccessAsync(reviewed.Database, token)).Lines(role.Name).SequenceEqual(plan.Before!))
            throw new InvalidOperationException(Tr($"{role.Name} е променен след прегледа. Нищо не е изпълнено. Обнови и прегледай отново."));
        List<string> done = [];
        foreach (var group in plan.Statements.GroupBy(statement => statement.Database!).ToArray())
            try
            {
                await using var connection = await (server ?? this).Inside(group.Key).OpenAsync(null, token, write: true);
                await RunAsync(connection, "BEGIN", token);
                foreach (var statement in group)
                    await RunAsync(connection, statement.Sql, token);
                await RunAsync(connection, "COMMIT", token);
                done.Add(group.Key);
            }
            catch (NpgsqlException error)
            {
                var unchanged = done.Count == 0 ? Tr("Нищо не е променено.") : Tr($"Ролята остава, но правата ѝ вече са изчистени в {string.Join(", ", done)}.");
                throw new InvalidOperationException(error is PostgresException known ? Explain(known, unchanged) : $"{error.Message.TrimEnd('.')}. {unchanged}", error);
            }
    }
}
