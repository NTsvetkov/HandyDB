using FirebirdSql.Data.FirebirdClient;
using FirebirdSql.Data.Services;

namespace HandyDb;

internal sealed partial class FirebirdBrowser
{
    public Task<FbAccess> AccessAsync(CancellationToken cancellationToken) => UseAsync(ReadAccessAsync, cancellationToken, 60);

    private async Task<FbAccess> ReadAccessAsync(FbConnection connection, FbTransaction transaction, CancellationToken token)
    {
        var version = facts!.Version;
        Task<List<T>> Read<T>(string sql, Func<System.Data.Common.DbDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token);
        var current = (await Read("SELECT CURRENT_USER FROM RDB$DATABASE", reader => Word(reader, 0))).Single();
        List<FbAccount> users = [];
        var sees = current == "SYSDBA";
        if (version >= 3)
        {
            foreach (var user in (await Read("SELECT SEC$USER_NAME, COALESCE(SEC$ACTIVE, TRUE), COALESCE(SEC$ADMIN, FALSE) FROM SEC$USERS", reader => new FbAccount(Word(reader, 0), FbAccountKind.User, true, reader.GetBoolean(1), reader.GetBoolean(2))))
                .GroupBy(user => user.Name))
                // Един потребител може да е записан за няколко начина на влизане.
                users.Add(new(user.Key, FbAccountKind.User, true, user.Any(item => item.Active), user.Any(item => item.Admin)));
            sees |= users.Any(user => user.Name == current && user.Admin);
        }
        else
            try
            {
                users.AddRange((await new FbSecurity(connectionString).DisplayUsersAsync(token)).Select(user => new FbAccount(user.UserName.Trim(), FbAccountKind.User)));
                // Обикновеният потребител получава само себе си.
                sees |= users.Any(user => user.Name != current);
            }
            // Сървърът може и да откаже.
            catch (FbException) when (!token.IsCancellationRequested)
            {
            }
        if (users.All(user => user.Name != current))
            users.Add(new(current, FbAccountKind.User));
        var roles = await Read("SELECT RDB$ROLE_NAME FROM RDB$ROLES WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0", reader => new FbAccount(Word(reader, 0), FbAccountKind.Role));

        static string Owner(System.Data.Common.DbDataReader reader) => reader.IsDBNull(1) ? "" : Word(reader, 1);
        Dictionary<FbPlace, string> places = [];
        async Task AddPlaces(string kind, string sql)
        {
            foreach (var (name, owner) in await Read(sql, reader => (Word(reader, 0), Owner(reader))))
                places[new(kind, name)] = owner;
        }
        await AddPlaces("TABLE", "SELECT RDB$RELATION_NAME, RDB$OWNER_NAME FROM RDB$RELATIONS WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0");
        await AddPlaces("PROCEDURE", $"SELECT RDB$PROCEDURE_NAME, RDB$OWNER_NAME FROM RDB$PROCEDURES WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0{(version >= 3 ? " AND RDB$PACKAGE_NAME IS NULL" : "")}");
        if (version >= 3)
        {
            await AddPlaces("FUNCTION", "SELECT RDB$FUNCTION_NAME, RDB$OWNER_NAME FROM RDB$FUNCTIONS WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0 AND RDB$PACKAGE_NAME IS NULL AND COALESCE(RDB$LEGACY_FLAG, 0) = 0");
            await AddPlaces("PACKAGE", "SELECT RDB$PACKAGE_NAME, RDB$OWNER_NAME FROM RDB$PACKAGES WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0");
        }

        List<FbRight> rights = [];
        List<FbMember> members = [];
        List<(string, string)> others = [];
        // Правата на изгледи, тригери и процедури върху други обекти не са на потребители.
        foreach (var right in await Read("""
            SELECT RDB$USER, RDB$USER_TYPE, RDB$PRIVILEGE, COALESCE(RDB$GRANT_OPTION, 0), RDB$RELATION_NAME, RDB$FIELD_NAME, RDB$OBJECT_TYPE, RDB$GRANTOR FROM RDB$USER_PRIVILEGES WHERE RDB$USER_TYPE IN (8, 13)
            """, reader => (User: (reader.GetInt32(1) == 13 ? "R:" : "U:") + Word(reader, 0), Letter: Word(reader, 2), Passes: reader.GetInt32(3) > 0, Name: Word(reader, 4), Column: reader.IsDBNull(5) ? "" : Word(reader, 5),
                Type: reader.GetInt32(6), Grantor: reader.IsDBNull(7) ? "" : Word(reader, 7))))
        {
            var kind = right.Type switch { TableType or ViewType => "TABLE", ProcedureType => "PROCEDURE", FunctionType => "FUNCTION", PackageType => "PACKAGE", _ => "" };
            var privilege = right.Letter switch { "S" => "SELECT", "I" => "INSERT", "U" => "UPDATE", "D" => "DELETE", "R" => "REFERENCES", "X" => "EXECUTE", _ => "" };
            if (right.Letter == "M")
                members.Add(new(right.Name, right.User, right.Passes, right.Grantor, right.Column == "D"));
            else if (kind.Length > 0 && privilege.Length > 0)
            {
                // Собственикът се вижда като такъв и без тези редове.
                if (places.TryGetValue(new(kind, right.Name), out var owner) && right.User != "U:" + owner)
                    rights.Add(new(new(kind, right.Name), right.User, privilege, right.Passes, right.Grantor, right.Column));
            }
            else if (right.Type is SequenceType or ExceptionType && right.Letter == "G" && !right.Passes)
                others.Add((right.User, $"GRANT USAGE ON {(right.Type == SequenceType ? "SEQUENCE" : "EXCEPTION")} {Quote(right.Name)} TO {right.User[2..]}"));
        }
        foreach (var name in rights.Select(right => right.User).Concat(members.Select(member => member.User)).Where(name => name.StartsWith("U:", StringComparison.Ordinal)).Select(name => name[2..]).Distinct())
            if (name != FbAccount.Everyone.Name && users.All(user => user.Name != name))
                users.Add(new(name, FbAccountKind.User, Known: false));
        return new FbAccess(database, version, current, sees, [FbAccount.Everyone, .. users.OrderBy(user => user.Name, StringComparer.CurrentCultureIgnoreCase), .. roles.OrderBy(role => role.Name, StringComparer.CurrentCultureIgnoreCase)],
            places, rights, members, others);
    }

    /// <summary>Изпълнява всички промени в една транзакция и проверява дали правата са станали точно каквито са поискани.</summary>
    public async Task ChangeUsersAsync(IReadOnlyList<(FbDraft Draft, UserPlan Plan)> changes, Action<string>? ownPassword = null)
    {
        await RunPlansAsync(changes.Select(change => (change.Draft.Account, change.Plan)).ToArray(), now =>
        {
            foreach (var (draft, _) in changes)
                if (draft.Changed.Where(item => now.Rights.Any(right => right.User == draft.Account.Key && right.Place == item.Place && right.Privilege == item.Privilege && right.Column.Length == 0) != item.Wanted).ToArray()
                    is [var wrong, ..])
                    throw new InvalidOperationException(Tr($"Сървърът не прие промяната на {wrong.Privilege} за {wrong.Place.FullName}. Правото може да е дадено от друг потребител и само той или администратор може да го отнеме."));
        });
        if (changes.SelectMany(change => change.Plan.Statements).Select(statement => statement.OwnPassword).LastOrDefault(password => password is not null) is not { } changed)
            return;
        connectionString = new FbConnectionStringBuilder(connectionString) { Password = changed }.ConnectionString;
        ownPassword?.Invoke(changed);
    }

    public Task DropUserAsync(FbDraft draft, UserPlan plan)
    {
        if (draft.Own || draft.Account.IsOwner || draft.Account.IsEveryone)
            throw new InvalidOperationException(Tr($"{draft.Account.Label} не може да се изтрие оттук."));
        return RunPlansAsync([(draft.Account, plan)], _ => { });
    }

    private Task RunPlansAsync(IReadOnlyList<(FbAccount Account, UserPlan Plan)> plans, Action<FbAccess> check)
    {
        RequireWrites();
        return UseAsync(async (connection, transaction, token) =>
        {
            var now = await ReadAccessAsync(connection, transaction, token);
            foreach (var (account, plan) in plans)
                if (plan.Before is not null && !now.Lines(account.Key).SequenceEqual(plan.Before))
                    throw new InvalidOperationException(Tr($"{account.Label} е променен след прегледа. Нищо не е изпълнено. Обнови и прегледай отново."));
            foreach (var statement in plans.SelectMany(plan => plan.Plan.Statements))
                try
                {
                    await using var command = Command(connection, transaction, statement.Sql);
                    await command.LoggedAsync(run => run.ExecuteNonQueryAsync(token));
                }
                catch (FbException error) when (!token.IsCancellationRequested)
                {
                    throw new InvalidOperationException(Tr($"{Explain(error).TrimEnd('.')}. Нищо не е променено. Спря на: {statement.Shown}"), error);
                }
            check(await ReadAccessAsync(connection, transaction, token));
            await transaction.CommitAsync(token);
            return true;
        }, default, 120, Tr("Нищо не е променено."));
    }
}
