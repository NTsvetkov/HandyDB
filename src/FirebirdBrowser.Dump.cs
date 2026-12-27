using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;

namespace HandyDb;

// Описание на базата или на избрани таблици като поредица от команди. Всяка намира това, от което зависи.
internal sealed partial class FirebirdBrowser
{
    /// <summary>Как се четат редовете на една таблица. Raw са колоните, чиито байтове се взимат направо, защото сървърът не знае кодировката им.</summary>
    private sealed record RowSource(string Name, (string Name, string Type, bool Raw)[] Columns, bool Always)
    {
        public string Select => $"SELECT {string.Join(", ", Columns.Select(column => Read(column.Name, column.Type, column.Raw)).Concat(Blobs.Select(Inline)))} FROM {Quote(Name)}";

        /// <summary>Местата на колоните BLOB. Всяка стойност в тях е отделно питане до сървъра, затова късите идват и заедно с реда, накрая.</summary>
        public int[] Blobs { get; } = [.. Columns.Index().Where(item => IsBlob(item.Item.Type)).Select(item => item.Index)];
        private int Short => Math.Min(1000, 6000 / Math.Max(1, Blobs.Length));

        private static bool IsBlob(string type) => type.StartsWith("BLOB", StringComparison.Ordinal);

        private string Inline(int index)
        {
            var (name, type, raw) = Columns[index];
            var charset = raw || !IsLongText(type) ? " CHARACTER SET OCTETS" : type["BLOB SUB_TYPE TEXT".Length..];
            var value = raw ? $"CAST({Quote(name)} AS BLOB SUB_TYPE 0)" : Quote(name);
            return $"CASE WHEN OCTET_LENGTH({Quote(name)}) <= {Short} THEN CAST(SUBSTRING({value} FROM 1 FOR {Short}) AS VARCHAR({Short}){charset}) END";
        }

        /// <summary>Началото на командата, с която редовете се записват.</summary>
        public string Insert => $"INSERT INTO {Quote(Name)} ({string.Join(", ", Columns.Select(column => Quote(column.Name)))}){(Always ? " OVERRIDING SYSTEM VALUE" : "")} VALUES (";

        private string Read(string name, string type, bool raw) => IsBlob(type) ? $"CASE WHEN OCTET_LENGTH({Quote(name)}) > {Short} THEN {(raw ? $"CAST({Quote(name)} AS BLOB SUB_TYPE 0)" : Quote(name))} END" : raw ? $"CAST({Quote(name)} AS VARCHAR({Length(type)}) CHARACTER SET OCTETS)"
            : IsWide(type) || type.EndsWith("TIME ZONE", StringComparison.Ordinal) ? $"CAST({Quote(name)} AS VARCHAR(80))" : Quote(name);
    }

    private sealed class Dump
    {
        public List<DumpStep> Steps { get; } = [];
        /// <summary>Процедурите и функциите без кода им, само с параметрите.</summary>
        public Dictionary<Item, string> Empty { get; } = [];
        public Dictionary<string, RowSource> Rows { get; } = [];
        public List<string> Tables { get; } = [];
        public List<string> Views { get; } = [];
        public List<string> Functions { get; } = [];
        public List<string> Procedures { get; } = [];
        public List<string> Triggers { get; } = [];
        public List<string> Notes { get; } = [];

        public void Add(DumpPart part, string kind, string name, string sql, string item = "") => Steps.Add(new DumpStep(part, kind, "", name, sql) { Object = item });
        public BackupPlan Plan(string schema, IReadOnlyList<string>? names, Facts known) => new(schema, names is null ? null : [.. Tables, .. Views], known.Default, $"Firebird {known.Version}",
            Tables.Select(name => new BackupTable(name, "Firebird", 0, 0)).ToArray(), Views, Functions, Procedures, Triggers, Notes);
    }

    private sealed record Depends(string From, int FromType, string To, int ToType);

    // Видовете в RDB$DEPENDENCIES.
    private const int TableType = 0, ViewType = 1, TriggerType = 2, ComputedType = 3, CheckType = 4, ProcedureType = 5, IndexType = 6, ExceptionType = 7, DomainType = 9, SequenceType = 14,
        FunctionType = 15, PackageType = 18, PackageBodyType = 19;

    private static string Text(DbDataReader reader, int index, bool _) => reader.IsDBNull(index) ? "" : reader.GetValue(index) switch
    {
        // Старите програми са записвали кода направо в Windows-1251, а сървърът го смята за UTF-8.
        byte[] bytes => Decode(bytes) ?? Encoding.GetEncoding(1251).GetString(bytes),
        var other => other.ToString()!
    };

    private static readonly UTF8Encoding Strict = new(false, true);

    private static string? Decode(byte[] bytes)
    {
        try
        {
            return Strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string Raw(string field) => $"CAST({field} AS BLOB SUB_TYPE 0)";

    private static Task<List<Depends>> DependsAsync(FbConnection connection, FbTransaction transaction, CancellationToken token) => ReadAsync(connection, transaction,
        "SELECT DISTINCT RDB$DEPENDENT_NAME, RDB$DEPENDENT_TYPE, RDB$DEPENDED_ON_NAME, RDB$DEPENDED_ON_TYPE FROM RDB$DEPENDENCIES",
        reader => new Depends(Word(reader, 0), reader.GetInt32(1), Word(reader, 2), reader.GetInt32(3)), token);

    /// <param name="names">Null е цялата база.</param>
    /// <param name="skip">Таблиците и изгледите от цялата база, които не се взимат.</param>
    /// <param name="only">Само кодът на една процедура или функция.</param>
    private async Task<Dump> DumpAsync(FbConnection connection, FbTransaction transaction, IReadOnlyList<string>? names, CancellationToken token, IReadOnlySet<string>? skip = null,
        SqlRoutine? only = null)
    {
        var known = facts!;
        var dump = new Dump();
        var whole = names is null;
        const string user = "COALESCE(RDB$SYSTEM_FLAG, 0) = 0";
        Task<List<T>> Read<T>(string sql, Func<DbDataReader, T> read) => ReadAsync(connection, transaction, sql, read, token);
        static string Get(DbDataReader reader, int index) => reader.IsDBNull(index) ? "" : Word(reader, index);
        static string Code(DbDataReader reader, int index) => Text(reader, index, true);
        string Security(string prefix = "") => known.Version >= 4 ? prefix + "RDB$SQL_SECURITY" : "NULL";
        static string SecurityText(DbDataReader reader, int index) => reader.IsDBNull(index) ? "" : reader.GetBoolean(index) ? " SQL SECURITY DEFINER" : " SQL SECURITY INVOKER";
        const string collated = """
            (SELECT o.RDB$COLLATION_NAME FROM RDB$COLLATIONS o WHERE o.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID AND o.RDB$COLLATION_ID = {0} AND o.RDB$COLLATION_NAME <> c.RDB$DEFAULT_COLLATE_NAME)
            """;
        // Подредбата е на една кодировка, затова с нея се пише и тя.
        string Type(DbDataReader reader, int from, string collation) => TypeText(reader, from, collation.Length > 0 ? "" : known.Default);
        static string Collate(string collation) => collation.Length > 0 ? $" COLLATE {Quote(collation)}" : "";
        static bool Own(string source) => source.Length > 0 && !source.StartsWith("RDB$", StringComparison.Ordinal);
        string One(string column) => only is null ? "" : $" AND {column} = {Literal(only.Name)}";
        if (only is not null)
        {
            foreach (var (type, name, _, full, _, _) in await RoutinesAsync())
                if (type == (only.Kind == RoutineKind.Function ? FunctionType : ProcedureType))
                    dump.Add(DumpPart.Create, only.Kind.ToString().ToUpperInvariant(), name, full);
            return dump;
        }

        var relations = await Read($"SELECT r.RDB$RELATION_NAME, COALESCE(r.RDB$RELATION_TYPE, 0), CASE WHEN r.RDB$VIEW_BLR IS NULL THEN 0 ELSE 1 END, {Raw("r.RDB$VIEW_SOURCE")}, {Raw("r.RDB$DESCRIPTION")}, {Security("r.")} FROM {Listed} ORDER BY r.RDB$RELATION_ID",
            reader => (Name: Word(reader, 0), Kind: reader.GetInt32(1), View: reader.GetInt32(2) == 1, Source: Code(reader, 3), Comment: Code(reader, 4), Security: SecurityText(reader, 5)));
        if (names?.FirstOrDefault(name => !relations.Any(relation => relation.Name == name)) is { } missing)
            throw new InvalidOperationException(Tr($"„{missing}“ вече я няма в базата."));
        var chosen = relations.Where(relation => names?.Contains(relation.Name) != false && skip?.Contains(relation.Name) != true).ToList();
        foreach (var external in chosen.Where(relation => relation.Kind == 2).ToArray())
        {
            dump.Notes.Add(Tr($"{external.Name} не влиза: данните ѝ са в отделен файл на сървъра."));
            chosen.Remove(external);
        }
        foreach (var hidden in chosen.Where(relation => relation.View && relation.Source.Length == 0).ToArray())
        {
            dump.Notes.Add(Tr($"Изгледът {hidden.Name} не влиза, защото кодът му е скрит."));
            chosen.Remove(hidden);
        }
        var inside = chosen.Select(relation => relation.Name).ToHashSet();
        var depends = await DependsAsync(connection, transaction, token);

        // Само основните тригери. Служебните ги прави сървърът за проверките и външните ключове.
        var triggers = (await Read($"SELECT RDB$TRIGGER_NAME, RDB$RELATION_NAME, RDB$TRIGGER_TYPE, COALESCE(RDB$TRIGGER_SEQUENCE, 0), COALESCE(RDB$TRIGGER_INACTIVE, 0), {Raw("RDB$TRIGGER_SOURCE")}, {Raw("RDB$DESCRIPTION")}, {Security()} FROM RDB$TRIGGERS WHERE {user} ORDER BY RDB$RELATION_NAME, RDB$TRIGGER_TYPE, RDB$TRIGGER_SEQUENCE, RDB$TRIGGER_NAME",
            reader => (Name: Word(reader, 0), Table: Get(reader, 1), Type: reader.GetInt64(2), Place: reader.GetInt32(3), Inactive: reader.GetInt32(4) == 1, Source: Code(reader, 5), Comment: Code(reader, 6), Security: SecurityText(reader, 7))))
            .Where(trigger => trigger.Table.Length > 0 ? inside.Contains(trigger.Table) : whole).ToList();
        foreach (var hidden in triggers.Where(trigger => trigger.Source.Length == 0 || trigger.Type >= 8197).ToArray())
        {
            dump.Notes.Add(hidden.Source.Length == 0 ? Tr($"Тригерът {hidden.Name} не влиза, защото кодът му е скрит.") : Tr($"Тригерът {hidden.Name} не влиза, защото следи промените на структурата."));
            triggers.Remove(hidden);
        }

        var columns = (await Read($"""
            SELECT rf.RDB$RELATION_NAME, rf.RDB$FIELD_NAME, rf.RDB$FIELD_SOURCE, COALESCE(rf.RDB$NULL_FLAG, 0), {Raw("rf.RDB$DEFAULT_SOURCE")}, {Raw("f.RDB$COMPUTED_SOURCE")},
                CASE WHEN f.RDB$COMPUTED_BLR IS NULL THEN 0 ELSE 1 END, {Raw("rf.RDB$DESCRIPTION")}, {string.Format(collated, "COALESCE(rf.RDB$COLLATION_ID, f.RDB$COLLATION_ID)")},
                {(known.Identity ? "rf.RDB$IDENTITY_TYPE, rf.RDB$GENERATOR_NAME" : "NULL, NULL")}, c.RDB$CHARACTER_SET_NAME, {Fields}
            FROM {Columns} WHERE COALESCE(rf.RDB$SYSTEM_FLAG, 0) = 0 ORDER BY rf.RDB$RELATION_NAME, rf.RDB$FIELD_POSITION
            """, reader => (Table: Word(reader, 0), Name: Word(reader, 1), Source: Word(reader, 2), Required: reader.GetInt32(3) == 1, Default: Code(reader, 4), Computed: Code(reader, 5),
                IsComputed: reader.GetInt32(6) == 1, Comment: Code(reader, 7), Collation: Get(reader, 8), Identity: reader.IsDBNull(9) ? -1 : reader.GetInt32(9), Generator: Get(reader, 10),
                Charset: Get(reader, 11), Type: Type(reader, 12, Get(reader, 8))))).ToLookup(column => column.Table);
        var dimensions = (await Read("SELECT RDB$FIELD_NAME, RDB$LOWER_BOUND, RDB$UPPER_BOUND FROM RDB$FIELD_DIMENSIONS ORDER BY RDB$FIELD_NAME, RDB$DIMENSION",
            reader => (Field: Word(reader, 0), Range: $"{reader.GetInt32(1)}:{reader.GetInt32(2)}"))).ToLookup(item => item.Field, item => item.Range);
        string Shape(string source, string type) => IsArray(type) ? $"{type[..^3]} [{string.Join(", ", dimensions[source])}]" : type;

        // При отделни таблици влизат само домейните, генераторите и изключенията, които те и тригерите им ползват.
        var linked = depends.Where(item => item.FromType == TriggerType && triggers.Any(trigger => trigger.Name == item.From)).ToArray();
        bool Uses(string name, int type) => whole || linked.Any(item => item.ToType == type && item.To == name);

        foreach (var (name, message, comment) in await Read($"SELECT RDB$EXCEPTION_NAME, RDB$MESSAGE, {Raw("RDB$DESCRIPTION")} FROM RDB$EXCEPTIONS WHERE {user} ORDER BY 1", reader => (Word(reader, 0), Get(reader, 1), Code(reader, 2))))
            if (Uses(name, ExceptionType))
            {
                dump.Add(DumpPart.Create, "EXCEPTION", name, $"CREATE EXCEPTION {Quote(name)} {Literal(message)}");
                Comment("EXCEPTION", name, comment);
            }
        List<(string Name, string Comment)> sequences = [];
        foreach (var (name, step, comment) in await Read($"SELECT RDB$GENERATOR_NAME, {(known.Version >= 3 ? "RDB$GENERATOR_INCREMENT" : "1")}, {Raw("RDB$DESCRIPTION")} FROM RDB$GENERATORS WHERE {user} ORDER BY 1", reader => (Word(reader, 0), reader.GetInt32(1), Code(reader, 2))))
            if (Uses(name, SequenceType))
            {
                dump.Add(DumpPart.Create, "SEQUENCE", name, $"CREATE SEQUENCE {Quote(name)}{(step == 1 ? "" : $" INCREMENT BY {step}")}");
                sequences.Add((name, comment));
            }
        if (whole)
            await DeclareAsync();
        var domains = chosen.SelectMany(relation => columns[relation.Name]).Where(column => !column.IsComputed).Select(column => column.Source).ToHashSet();
        foreach (var domain in await Read($"""
            SELECT f.RDB$FIELD_NAME, {Raw("f.RDB$DEFAULT_SOURCE")}, COALESCE(f.RDB$NULL_FLAG, 0), {Raw("f.RDB$VALIDATION_SOURCE")}, {Raw("f.RDB$DESCRIPTION")}, {string.Format(collated, "f.RDB$COLLATION_ID")}, {Fields}
            FROM RDB$FIELDS f LEFT JOIN RDB$CHARACTER_SETS c ON c.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID WHERE COALESCE(f.RDB$SYSTEM_FLAG, 0) = 0 AND f.RDB$FIELD_NAME NOT STARTING WITH 'RDB$' ORDER BY 1
            """, reader => (Name: Word(reader, 0), Default: Code(reader, 1), Required: reader.GetInt32(2) == 1, Check: Code(reader, 3), Comment: Code(reader, 4), Collation: Get(reader, 5), Type: Type(reader, 6, Get(reader, 5)))))
            if (whole || domains.Contains(domain.Name))
            {
                dump.Add(DumpPart.Create, "DOMAIN", domain.Name, $"CREATE DOMAIN {Quote(domain.Name)} AS {Shape(domain.Name, domain.Type)}{Default(domain.Default)}{(domain.Required ? " NOT NULL" : "")}{Space(domain.Check)}{Collate(domain.Collation)}");
                Comment("DOMAIN", domain.Name, domain.Comment);
            }

        var routines = whole ? await RoutinesAsync() : [];
        foreach (var routine in routines)
            dump.Empty[new(routine.Type == FunctionType ? "FUNCTION" : "PROCEDURE", routine.Name)] = routine.Stub;
        // Обектите може да се ползват взаимно, затова първо се създават празни. Тези с тип от колона чакат таблиците.
        var needed = depends.Where(item => item.ToType is ProcedureType or FunctionType).Select(item => (item.To, item.ToType)).ToHashSet();
        var stubs = routines.Where(routine => routine.Stub.Length > 0 && needed.Contains((routine.Name, routine.Type))).ToArray();
        void AddStub((int Type, string Name, string Stub, string Full, string Comment, bool Early) routine) => dump.Add(DumpPart.Create, routine.Type == FunctionType ? "FUNCTION" : "PROCEDURE", routine.Name, routine.Stub);
        foreach (var routine in stubs.Where(routine => routine is { Type: FunctionType, Early: true }))
            AddStub(routine);

        var constraints = await Read($"""
            SELECT i.RDB$RELATION_NAME, i.RDB$INDEX_NAME, COALESCE(i.RDB$UNIQUE_FLAG, 0), COALESCE(i.RDB$INDEX_TYPE, 0), COALESCE(i.RDB$INDEX_INACTIVE, 0), k.RDB$CONSTRAINT_NAME, k.RDB$CONSTRAINT_TYPE,
                {Raw("i.RDB$EXPRESSION_SOURCE")}, {(known.Version >= 5 ? Raw("i.RDB$CONDITION_SOURCE") : "NULL")}, {Raw("i.RDB$DESCRIPTION")}
            FROM RDB$INDICES i LEFT JOIN RDB$RELATION_CONSTRAINTS k ON k.RDB$INDEX_NAME = i.RDB$INDEX_NAME WHERE COALESCE(i.RDB$SYSTEM_FLAG, 0) = 0
            ORDER BY CASE WHEN k.RDB$CONSTRAINT_TYPE = 'PRIMARY KEY' THEN 0 ELSE 1 END, i.RDB$INDEX_NAME
            """, reader => (Table: Word(reader, 0), Name: Word(reader, 1), Unique: reader.GetInt32(2) == 1, Descending: reader.GetInt32(3) == 1, Inactive: reader.GetInt32(4) == 1,
                Constraint: Get(reader, 5), Type: Get(reader, 6), Expression: Code(reader, 7), Condition: Code(reader, 8), Comment: Code(reader, 9)));
        var segments = (await Read("SELECT RDB$INDEX_NAME, RDB$FIELD_NAME FROM RDB$INDEX_SEGMENTS ORDER BY RDB$INDEX_NAME, RDB$FIELD_POSITION", reader => (Index: Word(reader, 0), Field: Word(reader, 1))))
            .ToLookup(item => item.Index, item => item.Field);
        string List(string index) => $"({string.Join(", ", segments[index].Select(Quote))})";
        // Името, което сървърът сам е измислил, би се ударило със същото в другата база.
        static string Named(string constraint) => AutomaticName().IsMatch(constraint) ? "" : $"CONSTRAINT {Quote(constraint)} ";
        static string Using(string constraint, string index, bool descending) =>
            index == constraint && !descending || index.StartsWith("RDB$", StringComparison.Ordinal) && !descending ? ""
                : $" USING {(descending ? "DESCENDING " : "")}INDEX {Quote(index.StartsWith("RDB$", StringComparison.Ordinal) ? "IX_" + index[4..] : index)}";

        foreach (var table in chosen.Where(relation => !relation.View))
        {
            var own = columns[table.Name].ToArray();
            var lines = own.OrderBy(column => column.IsComputed).Select(column => $"{Quote(column.Name)} " + (column.IsComputed ? $"COMPUTED BY {Parenthesized(column.Computed)}"
                : (Own(column.Source) ? Quote(column.Source) : Shape(column.Source, column.Type)) + Default(column.Default) +
                    (column.Identity >= 0 ? $" GENERATED {(column.Identity == 0 ? "ALWAYS" : "BY DEFAULT")} AS IDENTITY" : column.Required ? " NOT NULL" : "") +
                    (Own(column.Source) && column.Collation.Length == 0 ? "" : Own(column.Source) ? "" : Collate(column.Collation)))).ToList();
            lines.AddRange(constraints.Where(item => item.Table == table.Name && item.Type is "PRIMARY KEY" or "UNIQUE" && item.Table == table.Name)
                .Select(item => $"{Named(item.Constraint)}{item.Type} {List(item.Name)}{Using(item.Constraint, item.Name, item.Descending)}"));
            var temporary = table.Kind is 4 or 5;
            dump.Add(DumpPart.Create, "TABLE", table.Name, $"RECREATE {(temporary ? "GLOBAL TEMPORARY " : "")}TABLE {Quote(table.Name)} (\n  {string.Join(",\n  ", lines)}\n)" +
                (temporary ? $" ON COMMIT {(table.Kind == 4 ? "PRESERVE" : "DELETE")} ROWS" : "") + table.Security);
            // Изчислимата колона трябва да е след тези, от които се смята. Накрая се връща на мястото си.
            if (!own.SequenceEqual(own.OrderBy(column => column.IsComputed)))
                foreach (var (index, column) in own.Index().Where(item => item.Item.IsComputed))
                    dump.Add(DumpPart.Create, "TABLE", table.Name, $"ALTER TABLE {Quote(table.Name)} ALTER {Quote(column.Name)} POSITION {index + 1}");
            dump.Tables.Add(table.Name);
            var stored = own.Where(column => !column.IsComputed).ToArray();
            if (stored.Where(column => IsArray(column.Type)).Select(column => column.Name).ToArray() is { Length: > 0 } arrays)
            {
                dump.Notes.Add(Tr($"{table.Name}: стойностите в {string.Join(", ", arrays)} не влизат, защото са масиви."));
                stored = stored.Where(column => !IsArray(column.Type)).ToArray();
            }
            if (!temporary && stored.Length > 0)
                dump.Rows[table.Name] = new RowSource(table.Name, stored.Select(column => (column.Name, column.Type, known.Default != "NONE" && column.Charset == "NONE")).ToArray(), stored.Any(column => column.Identity == 0));
            Comment("TABLE", table.Name, table.Comment);
        }
        foreach (var routine in stubs.Where(routine => routine is not { Type: FunctionType, Early: true }))
            AddStub(routine);
        var packages = whole && known.Version >= 3 ? await Read($"SELECT RDB$PACKAGE_NAME, {Raw("RDB$PACKAGE_HEADER_SOURCE")}, {Raw("RDB$PACKAGE_BODY_SOURCE")}, {Raw("RDB$DESCRIPTION")}, {Security()} FROM RDB$PACKAGES WHERE {user} ORDER BY 1",
            reader => (Name: Word(reader, 0), Header: Code(reader, 1), Body: Code(reader, 2), Comment: Code(reader, 3), Security: SecurityText(reader, 4))) : [];
        foreach (var package in packages)
        {
            if (package.Header.Length == 0 || package.Body.Length == 0)
                dump.Notes.Add(Tr($"Пакетът {package.Name} не влиза целият, защото кодът му е скрит или липсва."));
            if (package.Header.Length > 0)
                dump.Add(DumpPart.Create, "PACKAGE", package.Name, $"CREATE OR ALTER PACKAGE {Quote(package.Name)}{package.Security}\nAS\n{package.Header}");
            Comment("PACKAGE", package.Name, package.Comment);
        }

        var waiting = chosen.Where(relation => relation.View).ToList();
        var between = depends.Where(item => item.FromType == ViewType && item.From != item.To).ToLookup(item => item.From, item => item.To);
        while (waiting.Count > 0)
        {
            var next = Math.Max(0, waiting.FindIndex(view => !between[view.Name].Any(used => waiting.Any(other => other.Name == used))));
            var view = waiting[next];
            waiting.RemoveAt(next);
            dump.Add(DumpPart.Create, "VIEW", view.Name, $"RECREATE VIEW {Quote(view.Name)} ({string.Join(", ", columns[view.Name].Select(column => Quote(column.Name)))})\nAS\n{view.Source.Trim()}");
            dump.Views.Add(view.Name);
            Comment("VIEW", view.Name, view.Comment);
        }
        foreach (var routine in routines)
        {
            dump.Add(DumpPart.Create, routine.Type == FunctionType ? "FUNCTION" : "PROCEDURE", routine.Name, routine.Full);
            (routine.Type == FunctionType ? dump.Functions : dump.Procedures).Add(routine.Name);
            Comment(routine.Type == FunctionType ? "FUNCTION" : "PROCEDURE", routine.Name, routine.Comment);
        }
        foreach (var package in packages.Where(package => package.Header.Length > 0 && package.Body.Length > 0))
            dump.Add(DumpPart.Create, "PACKAGE BODY", package.Name, $"RECREATE PACKAGE BODY {Quote(package.Name)}\nAS\n{package.Body}");

        foreach (var table in dump.Tables.Where(dump.Rows.ContainsKey))
            dump.Add(DumpPart.Rows, "TABLE", table, "");

        foreach (var index in constraints.Where(item => dump.Tables.Contains(item.Table) && item.Type.Length == 0))
        {
            dump.Add(DumpPart.Finish, "INDEX", index.Table, $"CREATE {(index.Unique ? "UNIQUE " : "")}{(index.Descending ? "DESCENDING " : "")}INDEX {Quote(index.Name)} ON {Quote(index.Table)} " +
                (index.Expression.Length > 0 ? $"COMPUTED BY {Parenthesized(index.Expression)}" : List(index.Name)) + Space(index.Condition), index.Name);
            if (index.Inactive)
                dump.Add(DumpPart.Finish, "INDEX", index.Table, $"ALTER INDEX {Quote(index.Name)} INACTIVE", index.Name);
            Comment("INDEX", index.Name, index.Comment);
        }
        foreach (var check in await Read($"""
            SELECT k.RDB$RELATION_NAME, k.RDB$CONSTRAINT_NAME, {Raw("g.RDB$TRIGGER_SOURCE")} FROM RDB$RELATION_CONSTRAINTS k JOIN RDB$TRIGGERS g
                ON g.RDB$TRIGGER_NAME = (SELECT MIN(c.RDB$TRIGGER_NAME) FROM RDB$CHECK_CONSTRAINTS c WHERE c.RDB$CONSTRAINT_NAME = k.RDB$CONSTRAINT_NAME)
            WHERE k.RDB$CONSTRAINT_TYPE = 'CHECK' ORDER BY 1, 2
            """, reader => (Table: Word(reader, 0), Name: Word(reader, 1), Source: Code(reader, 2))))
            if (dump.Tables.Contains(check.Table))
                dump.Add(DumpPart.Finish, "CONSTRAINT", check.Table, $"ALTER TABLE {Quote(check.Table)} ADD {Named(check.Name)}{check.Source}", check.Name);
        var outside = new HashSet<string>();
        foreach (var key in await Read("""
            SELECT k.RDB$RELATION_NAME, k.RDB$CONSTRAINT_NAME, k.RDB$INDEX_NAME, p.RDB$RELATION_NAME, p.RDB$INDEX_NAME, r.RDB$UPDATE_RULE, r.RDB$DELETE_RULE
            FROM RDB$REF_CONSTRAINTS r JOIN RDB$RELATION_CONSTRAINTS k ON k.RDB$CONSTRAINT_NAME = r.RDB$CONSTRAINT_NAME JOIN RDB$RELATION_CONSTRAINTS p ON p.RDB$CONSTRAINT_NAME = r.RDB$CONST_NAME_UQ ORDER BY 1, 2
            """, reader => (Table: Word(reader, 0), Name: Word(reader, 1), Index: Word(reader, 2), To: Word(reader, 3), Target: Word(reader, 4), Update: Get(reader, 5), Delete: Get(reader, 6))))
        {
            if (!dump.Tables.Contains(key.Table))
                continue;
            static string Action(string when, string rule) => rule is "" or "RESTRICT" or "NO ACTION" ? "" : $" ON {when} {rule}";
            dump.Add(DumpPart.Finish, "FOREIGN KEY", key.Table, $"ALTER TABLE {Quote(key.Table)} ADD {Named(key.Name)}FOREIGN KEY {List(key.Index)} REFERENCES {Quote(key.To)} {List(key.Target)}" +
                Action("UPDATE", key.Update) + Action("DELETE", key.Delete) + Using(key.Name, key.Index, constraints.First(item => item.Name == key.Index).Descending), key.Name);
            if (!inside.Contains(key.To))
                outside.Add(Tr($"{key.Table} към {key.To}"));
        }
        if (outside.Count > 0)
            dump.Notes.Add(Tr($"Външни ключове сочат към таблици, които не са избрани: {MySqlBrowser.Some(outside.ToArray())}. Ако там ги няма, ключовете се пропускат."));

        // GEN_ID с 0 само чете номера.
        foreach (var (name, comment) in sequences)
        {
            var value = (await Read($"SELECT GEN_ID({Quote(name)}, 0) FROM RDB$DATABASE", reader => reader.GetInt64(0))).Single();
            dump.Add(DumpPart.Finish, "NUMBER", name, $"SET GENERATOR {Quote(name)} TO {value}");
            Comment("SEQUENCE", name, comment);
        }
        foreach (var column in chosen.SelectMany(relation => columns[relation.Name]).Where(column => column.Identity >= 0))
        {
            var value = (await Read($"SELECT GEN_ID({Quote(column.Generator)}, 0) FROM RDB$DATABASE", reader => reader.GetInt64(0))).Single();
            // От версия 4 нататък следващият номер е точно посоченият. Версия 3 прескача един.
            dump.Add(DumpPart.Finish, "NUMBER", column.Table, $"ALTER TABLE {Quote(column.Table)} ALTER {Quote(column.Name)} RESTART WITH {value + 1}");
        }
        foreach (var trigger in triggers)
        {
            var on = trigger.Table.Length > 0 ? $" FOR {Quote(trigger.Table)}" : "";
            dump.Add(DumpPart.Finish, "TRIGGER", trigger.Table, $"CREATE OR ALTER TRIGGER {Quote(trigger.Name)}{on}\n{(trigger.Inactive ? "INACTIVE" : "ACTIVE")} {When(trigger.Type)} POSITION {trigger.Place}{trigger.Security}\n{trigger.Source.Trim()}", trigger.Name);
            dump.Triggers.Add(trigger.Name);
            Comment("TRIGGER", trigger.Name, trigger.Comment);
        }
        foreach (var column in chosen.SelectMany(relation => columns[relation.Name]).Where(column => column.Comment.Length > 0))
            dump.Add(DumpPart.Finish, "COMMENT", column.Table, $"COMMENT ON COLUMN {Quote(column.Table)}.{Quote(column.Name)} IS {Literal(column.Comment)}", column.Name);
        // Коментарите за обектите се събират по пътя, а се изпълняват накрая.
        var comments = dump.Steps.Where(step => step is { Kind: "COMMENT" }).ToArray();
        dump.Steps.RemoveAll(step => step.Kind == "COMMENT");
        dump.Steps.AddRange(comments);
        if (!whole)
        {
            var others = depends.Where(item => item.ToType is ProcedureType or FunctionType or PackageType && (item.FromType == ViewType && inside.Contains(item.From) || linked.Contains(item))).Select(item => item.To)
                .Concat(depends.Where(item => item.FromType == ViewType && inside.Contains(item.From) && item.ToType is TableType or ViewType && item.FromType == ViewType && inside.Contains(item.From) && !inside.Contains(item.To)).Select(item => item.To))
                .Concat(linked.Where(item => item.ToType is TableType or ViewType && !inside.Contains(item.To)).Select(item => item.To)).Distinct().ToArray();
            if (others.Length > 0)
                dump.Notes.Add(Tr($"Изгледи и тригери ползват и неща, които не са избрани: {MySqlBrowser.Some(others)}. Ако там ги няма, те се пропускат."));
        }
        return dump;

        void Comment(string kind, string name, string text)
        {
            if (text.Length > 0)
                dump.Add(DumpPart.Finish, "COMMENT", name, $"COMMENT ON {kind} {Quote(name)} IS {Literal(text)}", name);
        }

        // Външните функции (UDF) са в библиотека до сървъра. Пренася се само описанието им.
        async Task DeclareAsync()
        {
            var legacy = known.Version >= 3 ? "AND COALESCE(RDB$LEGACY_FLAG, 0) = 1" : "";
            var functions = await Read($"SELECT RDB$FUNCTION_NAME, RDB$MODULE_NAME, RDB$ENTRYPOINT, COALESCE(RDB$RETURN_ARGUMENT, 0) FROM RDB$FUNCTIONS WHERE {user} {legacy} AND RDB$MODULE_NAME IS NOT NULL ORDER BY 1",
                reader => (Name: Word(reader, 0), Module: Get(reader, 1), Entry: Get(reader, 2), Return: reader.GetInt32(3)));
            if (functions.Count == 0)
                return;
            var arguments = (await Read("""
                SELECT a.RDB$FUNCTION_NAME, a.RDB$ARGUMENT_POSITION, COALESCE(a.RDB$MECHANISM, 0), a.RDB$FIELD_TYPE, COALESCE(a.RDB$FIELD_SUB_TYPE, 0), COALESCE(a.RDB$CHARACTER_LENGTH, a.RDB$FIELD_LENGTH, 0),
                    COALESCE(a.RDB$FIELD_PRECISION, 0), COALESCE(a.RDB$FIELD_SCALE, 0), c.RDB$CHARACTER_SET_NAME
                FROM RDB$FUNCTION_ARGUMENTS a LEFT JOIN RDB$CHARACTER_SETS c ON c.RDB$CHARACTER_SET_ID = a.RDB$CHARACTER_SET_ID WHERE a.RDB$FIELD_TYPE IS NOT NULL ORDER BY 1, 2
                """, reader =>
                {
                    var charset = Get(reader, 8);
                    var type = reader.GetInt32(3) switch
                    {
                        40 => $"CSTRING({reader.GetInt32(5)}){(charset.Length == 0 || charset == known.Default ? "" : " CHARACTER SET " + charset)}",
                        261 => "BLOB",
                        var other => TypeText(other, reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7), charset, known.Default)
                    };
                    return (Function: Word(reader, 0), Place: reader.GetInt32(1), Way: reader.GetInt32(2), Type: type);
                })).ToLookup(item => item.Function);
            foreach (var function in functions)
            {
                static string By(int way, string type) => Math.Abs(way) switch { 0 => " BY VALUE", 2 => " BY DESCRIPTOR", 5 => " NULL", _ => "" };
                var given = arguments[function.Name].Where(item => function.Return != 0 || item.Place != 0).Select(item => item.Type + (item.Way == 0 ? "" : By(item.Way, item.Type)));
                var back = arguments[function.Name].FirstOrDefault(item => item.Place == function.Return);
                dump.Add(DumpPart.Create, "EXTERNAL FUNCTION", function.Name, $"DECLARE EXTERNAL FUNCTION {Quote(function.Name)}\n  {string.Join(", ", given)}\n  RETURNS " +
                    (function.Return != 0 ? $"PARAMETER {function.Return}" : back.Type + By(back.Way, back.Type)) + (back.Way < 0 ? " FREE_IT" : "") + $"\n  ENTRY_POINT {Literal(function.Entry)} MODULE_NAME {Literal(function.Module)}");
            }
            dump.Notes.Add(Tr($"Външните функции ({MySqlBrowser.Some(functions.Select(function => function.Name).ToArray())}) са в библиотеки до сървъра. От Firebird 4 нататък тези от ib_udf се заменят с вградени. Останалите трябва да ги има и там."));
        }

        async Task<List<(int Type, string Name, string Stub, string Full, string Comment, bool Early)>> RoutinesAsync()
        {
            List<(int, string, string, string, string, bool)> found = [];
            var parameters = (await Read($"""
                SELECT p.RDB$PROCEDURE_NAME, p.RDB$PARAMETER_TYPE, p.RDB$PARAMETER_NAME, p.RDB$FIELD_SOURCE, COALESCE(p.RDB$PARAMETER_MECHANISM, 0), p.RDB$RELATION_NAME, p.RDB$FIELD_NAME,
                    {Raw("COALESCE(p.RDB$DEFAULT_SOURCE, f.RDB$DEFAULT_SOURCE)")}, COALESCE(p.RDB$NULL_FLAG, 0), COALESCE(f.RDB$NULL_FLAG, 0), {string.Format(collated, "COALESCE(p.RDB$COLLATION_ID, f.RDB$COLLATION_ID)")},
                    CASE WHEN p.RDB$DEFAULT_SOURCE IS NULL THEN 0 ELSE 1 END, {Fields}
                FROM RDB$PROCEDURE_PARAMETERS p JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = p.RDB$FIELD_SOURCE LEFT JOIN RDB$CHARACTER_SETS c ON c.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
                WHERE COALESCE(p.RDB$SYSTEM_FLAG, 0) = 0 {(known.Version >= 3 ? "AND p.RDB$PACKAGE_NAME IS NULL" : "")}{One("p.RDB$PROCEDURE_NAME")} ORDER BY 1, 2, p.RDB$PARAMETER_NUMBER
                """, Parameter)).ToLookup(item => item.Routine);
            foreach (var procedure in await Read($"SELECT RDB$PROCEDURE_NAME, {Raw("RDB$PROCEDURE_SOURCE")}, {Raw("RDB$DESCRIPTION")}, {Security()}, {(known.Version >= 3 ? "RDB$ENGINE_NAME" : "NULL")} FROM RDB$PROCEDURES WHERE {user} {(known.Version >= 3 ? "AND RDB$PACKAGE_NAME IS NULL" : "")}{One("RDB$PROCEDURE_NAME")} ORDER BY 1",
                reader => (Name: Word(reader, 0), Source: Code(reader, 1), Comment: Code(reader, 2), Security: SecurityText(reader, 3), Engine: Get(reader, 4))))
            {
                if (procedure.Source.Length == 0 || procedure.Engine.Length > 0)
                {
                    dump.Notes.Add(Tr($"Процедурата {procedure.Name} не влиза, защото кодът ѝ {(procedure.Engine.Length > 0 ? Tr("е извън базата") : Tr("е скрит"))}."));
                    continue;
                }
                var own = parameters[procedure.Name].ToArray();
                string Part(int kind, string before) => own.Where(item => item.Kind == kind).Select(item => item.Text).ToArray() is { Length: > 0 } list ? $"{before}(\n  {string.Join(",\n  ", list)}\n)" : "";
                var head = $"CREATE OR ALTER PROCEDURE {Quote(procedure.Name)}{Part(0, " ")}{Part(1, "\nRETURNS ")}{procedure.Security}\nAS\n";
                found.Add((ProcedureType, procedure.Name, head + (own.Any(item => item.Kind == 1) ? "BEGIN\n  SUSPEND;\nEND" : "BEGIN\nEND"), head + procedure.Source.Trim(), procedure.Comment, own.All(item => !item.Late)));
            }
            if (known.Version < 3)
                return found;
            var arguments = (await Read($"""
                SELECT p.RDB$FUNCTION_NAME, p.RDB$ARGUMENT_POSITION, p.RDB$ARGUMENT_NAME, p.RDB$FIELD_SOURCE, COALESCE(p.RDB$ARGUMENT_MECHANISM, 0), p.RDB$RELATION_NAME, p.RDB$FIELD_NAME,
                    {Raw("COALESCE(p.RDB$DEFAULT_SOURCE, f.RDB$DEFAULT_SOURCE)")}, COALESCE(p.RDB$NULL_FLAG, 0), COALESCE(f.RDB$NULL_FLAG, 0), {string.Format(collated, "COALESCE(p.RDB$COLLATION_ID, f.RDB$COLLATION_ID)")},
                    CASE WHEN p.RDB$DEFAULT_SOURCE IS NULL THEN 0 ELSE 1 END, {Fields}
                FROM RDB$FUNCTION_ARGUMENTS p JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = p.RDB$FIELD_SOURCE LEFT JOIN RDB$CHARACTER_SETS c ON c.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
                WHERE COALESCE(p.RDB$SYSTEM_FLAG, 0) = 0 AND p.RDB$PACKAGE_NAME IS NULL{One("p.RDB$FUNCTION_NAME")} ORDER BY 1, 2
                """, Parameter)).ToLookup(item => item.Routine);
            foreach (var function in await Read($"SELECT RDB$FUNCTION_NAME, {Raw("RDB$FUNCTION_SOURCE")}, {Raw("RDB$DESCRIPTION")}, {Security()}, RDB$ENGINE_NAME, COALESCE(RDB$RETURN_ARGUMENT, 0), COALESCE(RDB$DETERMINISTIC_FLAG, 0) FROM RDB$FUNCTIONS WHERE {user} AND COALESCE(RDB$LEGACY_FLAG, 0) = 0 AND RDB$PACKAGE_NAME IS NULL{One("RDB$FUNCTION_NAME")} ORDER BY 1",
                reader => (Name: Word(reader, 0), Source: Code(reader, 1), Comment: Code(reader, 2), Security: SecurityText(reader, 3), Engine: Get(reader, 4), Return: reader.GetInt32(5), Fixed: reader.GetInt32(6) == 1)))
            {
                if (function.Source.Length == 0 || function.Engine.Length > 0)
                {
                    dump.Notes.Add(Tr($"Функцията {function.Name} не влиза, защото кодът ѝ {(function.Engine.Length > 0 ? Tr("е извън базата") : Tr("е скрит"))}."));
                    continue;
                }
                var own = arguments[function.Name].ToArray();
                var given = own.Where(item => item.Kind != function.Return).Select(item => item.Text).ToArray();
                var head = $"CREATE OR ALTER FUNCTION {Quote(function.Name)}{(given.Length > 0 ? $" (\n  {string.Join(",\n  ", given)}\n)" : "")}\nRETURNS {own.First(item => item.Kind == function.Return).Text.Trim()}{(function.Fixed ? " DETERMINISTIC" : "")}{function.Security}\nAS\n";
                found.Add((FunctionType, function.Name, head + "BEGIN\n  RETURN NULL;\nEND", head + function.Source.Trim(), function.Comment, own.All(item => !item.Late)));
            }
            return found;

            // Първите дванайсет колони са еднакви при процедурите и функциите.
            (string Routine, int Kind, string Text, bool Late) Parameter(DbDataReader reader)
            {
                var (name, source, table, column, collation) = (Get(reader, 2), Get(reader, 3), Get(reader, 5), Get(reader, 6), Get(reader, 10));
                var own = Own(source);
                var type = table.Length > 0 ? $"TYPE OF COLUMN {Quote(table)}.{Quote(column)}" : own ? (reader.GetInt32(4) == 1 ? "TYPE OF " : "") + Quote(source) : Type(reader, 12, collation);
                var required = reader.GetInt32(8) == 1 || !own && table.Length == 0 && reader.GetInt32(9) == 1;
                // Стойността по подразбиране на домейна или колоната си идва с тях.
                var value = reader.GetInt32(11) == 1 || !own && table.Length == 0 ? Default(Code(reader, 7)) : "";
                return (Word(reader, 0), reader.GetInt32(1), $"{(name.Length > 0 ? Quote(name) + " " : "")}{type}{(required ? " NOT NULL" : "")}{(own || table.Length > 0 ? "" : Collate(collation))}{value}", table.Length > 0);
            }
        }
    }

    private static string Space(string text) => text.Trim() is { Length: > 0 } part ? " " + part : "";
    private static string Parenthesized(string text) => text.Trim() is var part && part.StartsWith('(') ? part : $"({part})";
    // Записано е или като DEFAULT 5, или като = 5.
    private static string Default(string source) => source.Trim() is { Length: > 0 } text ? " " + (text.StartsWith('=') ? "DEFAULT " + text[1..].Trim() : text) : "";

    /// <summary>Кога се изпълнява тригерът. До три действия, всяко в по два бита.</summary>
    private static string When(long type)
    {
        if (type >= 8192)
            return "ON " + type switch { 8192 => "CONNECT", 8193 => "DISCONNECT", 8194 => "TRANSACTION START", 8195 => "TRANSACTION COMMIT", _ => "TRANSACTION ROLLBACK" };
        var actions = new[] { 1, 3, 5 }.Select(shift => (type + 1 >> shift & 3) switch { 1 => "INSERT", 2 => "UPDATE", 3 => "DELETE", _ => "" }).Where(action => action.Length > 0);
        return (type % 2 == 1 ? "BEFORE " : "AFTER ") + string.Join(" OR ", actions);
    }

    [GeneratedRegex(@"^INTEG_\d+$")]
    private static partial Regex AutomaticName();
}
