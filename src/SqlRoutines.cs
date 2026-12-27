using System.Data.Common;

namespace HandyDb;

internal enum RoutineKind { View, Trigger, Procedure, Function }

/// <summary>Изглед, тригер, процедура или функция в базата.</summary>
/// <param name="Table">Таблицата на тригера.</param>
/// <param name="Signature">Параметрите във вида (a integer), когато няколко функции може да са с едно име.</param>
internal sealed record SqlRoutine(SqlBrowser Browser, string Schema, RoutineKind Kind, string Name, string Table = "", string Signature = "")
{
    public string Title => $"{Word(Kind)} {Name}";

    public static string Word(RoutineKind kind) => kind switch
    {
        RoutineKind.View => Tr("изгледът"), RoutineKind.Trigger => Tr("тригерът"), RoutineKind.Procedure => Tr("процедурата"), _ => Tr("функцията")
    };

    public static string Group(RoutineKind kind) => kind switch
    {
        RoutineKind.View => Tr("Изгледи"), RoutineKind.Trigger => Tr("Тригери"), RoutineKind.Procedure => Tr("Процедури"), _ => Tr("Функции")
    };

    public static string Icon(RoutineKind kind) => kind switch
    {
        RoutineKind.View => Ui.Icons.View, RoutineKind.Trigger => Ui.Icons.Trigger, _ => Ui.Icons.Code
    };
}

/// <summary>Група в дървото, например „Процедури“.</summary>
internal sealed record RoutineGroup(SqlSchema Schema, RoutineKind Kind);

/// <summary>Кодът, както го пази сървърът, готов за промяна.</summary>
/// <param name="Blocked">Защо не може да се промени оттук.</param>
internal sealed record RoutineCode(string Sql, string? Blocked = null)
{
    /// <summary>Настройките, с които е създаден. Изпълняват се преди него.</summary>
    public IReadOnlyList<string> Before { get; init; } = [];
    /// <summary>Това, което замяната иначе би изгубила, например че тригерът е изключен.</summary>
    public IReadOnlyList<string> After { get; init; } = [];
    /// <summary>Какво друго се губи при промяна.</summary>
    public string? Warning { get; init; }

    public bool Same(RoutineCode other) => Sql == other.Sql && Before.SequenceEqual(other.Before) && After.SequenceEqual(other.After);
}

/// <summary>Прегледаната промяна. Изпълнява се точно това, което е показано.</summary>
/// <param name="Routine">Null, когато се създава нещо ново.</param>
internal sealed record RoutinePlan(string Schema, RoutineKind Kind, string Name, SqlRoutine? Routine, RoutineCode? From, IReadOnlyList<string> Statements)
{
    public string? Warning { get; init; }
    public bool Drops { get; init; }
    public string Unchanged => Routine is null ? Tr("Нищо не е създадено.") : Drops ? Tr("Нищо не е изтрито.") : Tr("Нищо не е променено.");
}

/// <summary>Началото на CREATE: видът и мястото на името в текста.</summary>
internal sealed record RoutineHeader(RoutineKind Kind, string? Schema, string Name, Range Create, Range Path, bool Replaces, bool Temporary, bool Materialized)
{
    // Срещат се преди вида само в други заявки, например CREATE TABLE.
    private static readonly HashSet<string> Others = new("TABLE INDEX DATABASE SCHEMA USER ROLE EVENT SEQUENCE TYPE DOMAIN PACKAGE AS SELECT".Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Връща null, ако текстът не започва със CREATE VIEW, TRIGGER, PROCEDURE или FUNCTION.</summary>
    public static RoutineHeader? Parse(string sql, SqlDialect dialect)
    {
        var tokens = SqlText.Tokenize(sql, out _, dialect).Where(token => token.Kind != SqlTokenKind.Comment).ToArray();
        string Text(int index) => index < tokens.Length ? sql.Substring(tokens[index].Start, tokens[index].Length) : "";
        bool Is(int index, string word) => Text(index).Equals(word, StringComparison.OrdinalIgnoreCase);
        if (!Is(0, "CREATE") && !Is(0, "ALTER"))
            return null;
        var at = 1;
        var replaces = Is(0, "ALTER");
        if (Is(0, "CREATE") && Is(1, "OR") && (Is(2, "REPLACE") || Is(2, "ALTER")))
            (at, replaces) = (3, true);
        var create = tokens[0].Start..tokens[at - 1].End;
        var (temporary, materialized) = (false, false);
        for (; at < tokens.Length; at++)
        {
            if (tokens[at].Kind is not (SqlTokenKind.Word or SqlTokenKind.Keyword))
                continue;
            RoutineKind? kind = Text(at).ToUpperInvariant() switch
            {
                "VIEW" => RoutineKind.View, "TRIGGER" => RoutineKind.Trigger, "PROCEDURE" or "PROC" => RoutineKind.Procedure, "FUNCTION" => RoutineKind.Function, _ => null
            };
            temporary |= Is(at, "TEMP") || Is(at, "TEMPORARY");
            materialized |= Is(at, "MATERIALIZED");
            if (Others.Contains(Text(at)))
                return null;
            if (kind is null)
                continue;
            at++;
            if (Is(at, "IF") && Is(at + 1, "NOT") && Is(at + 2, "EXISTS"))
                at += 3;
            var first = at;
            while (Is(at + 1, "."))
                at += 2;
            if (at >= tokens.Length || tokens[at].Kind is SqlTokenKind.Symbol or SqlTokenKind.Number)
                return null;
            return new RoutineHeader(kind.Value, at > first ? Name(Text(at - 2)) : null, Name(Text(at)), create, tokens[first].Start..tokens[at].End, replaces, temporary, materialized);
        }
        return null;

        string Name(string text) => text[0] is '"' or '`' or '[' ? dialect.Unquote(text)
            : dialect.IsPostgres ? text.ToLowerInvariant() : dialect.IsFirebird ? text.ToUpperInvariant() : text;
    }

    /// <summary>Сменя началото и името, без да пипа останалия текст.</summary>
    public string Rewrite(string sql, string create, string path) => sql[..Create.Start] + create + sql[Create.End..Path.Start] + path + sql[Path.End..];
}

internal abstract partial class SqlBrowser
{
    /// <summary>Кои от видовете ги има в тази база.</summary>
    public virtual IReadOnlyList<RoutineKind> RoutineKinds => [RoutineKind.View, RoutineKind.Trigger, RoutineKind.Procedure, RoutineKind.Function];

    /// <summary>Изгледите, тригерите, процедурите и функциите на една база или схема, или на всички.</summary>
    public abstract Task<IReadOnlyList<SqlRoutine>> RoutinesAsync(string? schema = null);

    public abstract Task<RoutineCode> RoutineCodeAsync(SqlRoutine routine);

    /// <summary>Заявките, които заменят наличния код с новия.</summary>
    protected abstract Task<(IReadOnlyList<string> Statements, string? Warning)> ReplaceAsync(SqlRoutine routine, RoutineCode from, RoutineHeader header, string sql);

    /// <summary>Изпълнява плана, ако кодът още е същият, от който е съставен.</summary>
    public abstract Task RunRoutineAsync(RoutinePlan plan, CancellationToken cancellationToken);

    protected virtual string DropSql(SqlRoutine routine) => $"DROP {routine.Kind.ToString().ToUpperInvariant()} {Dialect.Quote(routine.Name)}";

    /// <summary>Проверява текста и съставя заявките за запис, без да изпълнява нищо.</summary>
    /// <param name="routine">Null създава нов обект.</param>
    public async Task<RoutinePlan> PlanRoutineAsync(string schema, RoutineKind kind, SqlRoutine? routine, RoutineCode? from, string text)
    {
        var sql = text.Trim();
        // В SQL Server текстът се пази дума по дума, а при другите „;“ накрая само разделя заявки.
        if (!Dialect.IsSqlServer)
            sql = sql.TrimEnd(';', ' ', '\t', '\r', '\n');
        var word = SqlRoutine.Word(kind);
        if (RoutineHeader.Parse(sql, Dialect) is not { } header || header.Kind != kind || header.Temporary || header.Materialized)
            throw new InvalidOperationException(Tr($"Текстът трябва да започва с CREATE {kind.ToString().ToUpperInvariant()} и името. Редове като DELIMITER и DROP не са нужни."));
        if (header.Schema is { } written && !Structure.Names.Equals(written, schema))
            throw new InvalidOperationException(Tr($"В текста пише „{written}“, а {word} е в „{schema}“. Поправи името."));
        if (routine is null)
        {
            if (header.Replaces)
                throw new InvalidOperationException(Tr("Това е нов обект. Напиши само CREATE, за да не се презапише друг със същото име."));
            // Без схема името би отишло в схемата по подразбиране, а не в избраната.
            if (header.Schema is null && Dialect.HasSchemas && !(Dialect.IsPostgres && kind == RoutineKind.Trigger))
                sql = header.Rewrite(sql, "CREATE", $"{Dialect.Quote(schema)}.{Dialect.Quote(header.Name)}");
            return new RoutinePlan(schema, kind, header.Name, null, null, [sql]);
        }
        if (!Structure.Names.Equals(header.Name, routine.Name))
            throw new InvalidOperationException(Tr($"Името в текста е „{header.Name}“, а {word} е „{routine.Name}“. За друго име създай нов обект и изтрий стария."));
        var (statements, warning) = await ReplaceAsync(routine, from!, header, sql);
        return new RoutinePlan(schema, kind, routine.Name, routine, from, statements) { Warning = string.Join(" ", new[] { from!.Warning, warning }.OfType<string>()) };
    }

    public RoutinePlan PlanDropRoutine(SqlRoutine routine, RoutineCode from) =>
        new(routine.Schema, routine.Kind, routine.Name, routine, from, [DropSql(routine)]) { Drops = true };

    /// <summary>Показва заявките така, както биха се написали в скрипт.</summary>
    public string Script(IReadOnlyList<string> statements) => string.Join(Dialect.IsSqlServer ? "\nGO\n\n" : ";\n\n", statements) + (Dialect.IsSqlServer ? "" : ";");

    protected static void RequireSame(RoutineCode? from, RoutineCode now)
    {
        if (from?.Same(now) != true)
            throw new InvalidOperationException(Tr("Кодът е променен междувременно от друга програма. Нищо не е изпълнено. Копирай своя текст, обнови с F5 и направи промените отново."));
    }

    /// <summary>Намира обекта след запис, защото параметрите или таблицата му може да са вече други.</summary>
    public async Task<SqlRoutine?> FindRoutineAsync(RoutinePlan plan)
    {
        var same = (await RoutinesAsync(plan.Schema)).Where(item => item.Kind == plan.Kind && Structure.Names.Equals(item.Name, plan.Name)).ToArray();
        return same.FirstOrDefault(item => item == plan.Routine) ?? same.LastOrDefault();
    }

    /// <summary>Начален текст за нов обект.</summary>
    public string RoutineTemplate(string schema, RoutineKind kind)
    {
        string Path(string name) => Dialect.HasSchemas ? $"{Dialect.Quote(schema)}.{Dialect.Quote(name)}" : name;
        var name = kind switch { RoutineKind.View => "new_view", RoutineKind.Trigger => "new_trigger", RoutineKind.Procedure => "new_procedure", _ => "new_function" };
        if (Dialect.IsFirebird)
            return kind switch
            {
                RoutineKind.View => $"CREATE VIEW {name} (id, name)\nAS\nSELECT id, name\nFROM table_name",
                RoutineKind.Trigger => $"CREATE TRIGGER {name} FOR table_name\nACTIVE BEFORE INSERT POSITION 0\nAS\nBEGIN\n  NEW.name = TRIM(NEW.name);\nEND",
                RoutineKind.Procedure => $"CREATE PROCEDURE {name} (first_value INTEGER)\nRETURNS (result INTEGER)\nAS\nBEGIN\n  result = first_value * 2;\nEND",
                _ => $"CREATE FUNCTION {name} (first_value INTEGER)\nRETURNS INTEGER\nAS\nBEGIN\n  RETURN first_value * 2;\nEND"
            };
        if (Dialect.IsPostgres)
            return kind switch
            {
                RoutineKind.View => $"CREATE VIEW {Path(name)} AS\nSELECT id, name\nFROM {Path("table_name")}",
                RoutineKind.Trigger => "-- " + Tr("Кодът на тригера е отделна функция с RETURNS trigger.") + $"\nCREATE TRIGGER {name}\nBEFORE INSERT ON {Path("table_name")}\nFOR EACH ROW\nEXECUTE FUNCTION {Path("function_name")}()",
                RoutineKind.Procedure => $"CREATE PROCEDURE {Path(name)}(first_value integer)\nLANGUAGE plpgsql\nAS $$\nBEGIN\n    RAISE NOTICE '%', first_value;\nEND;\n$$",
                _ => $"CREATE FUNCTION {Path(name)}(first_value integer)\nRETURNS integer\nLANGUAGE plpgsql\nAS $$\nBEGIN\n    RETURN first_value * 2;\nEND;\n$$"
            };
        if (Dialect.IsSqlServer)
            return kind switch
            {
                RoutineKind.View => $"CREATE VIEW {Path(name)} AS\nSELECT id, name\nFROM {Path("table_name")}",
                RoutineKind.Trigger => $"CREATE TRIGGER {Path(name)} ON {Path("table_name")}\nAFTER INSERT\nAS\nBEGIN\n    SET NOCOUNT ON;\n    -- {Tr("Новите редове са в inserted, а изтритите в deleted.")}\nEND",
                RoutineKind.Procedure => $"CREATE PROCEDURE {Path(name)}\n    @first_value int\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT @first_value * 2 AS result;\nEND",
                _ => $"CREATE FUNCTION {Path(name)} (@first_value int)\nRETURNS int\nAS\nBEGIN\n    RETURN @first_value * 2;\nEND"
            };
        return kind switch
        {
            RoutineKind.View => $"CREATE VIEW {name} AS\nSELECT id, name\nFROM table_name",
            RoutineKind.Trigger when Dialect.IsSqlite => $"CREATE TRIGGER {name} AFTER INSERT ON table_name\nBEGIN\n    UPDATE table_name SET name = trim(NEW.name) WHERE id = NEW.id;\nEND",
            RoutineKind.Trigger => $"CREATE TRIGGER {name} BEFORE INSERT ON table_name\nFOR EACH ROW\nBEGIN\n    SET NEW.name = TRIM(NEW.name);\nEND",
            RoutineKind.Procedure => $"CREATE PROCEDURE {name}(IN first_value INT)\nBEGIN\n    SELECT first_value * 2 AS result;\nEND",
            _ => $"CREATE FUNCTION {name}(first_value INT) RETURNS INT\nDETERMINISTIC\nBEGIN\n    RETURN first_value * 2;\nEND"
        };
    }

    protected static InvalidOperationException Gone(SqlRoutine routine) => new(Tr($"„{routine.Name}“ вече не съществува. Обнови дървото с F5."));

    /// <summary>Съдържанието на базите за дървото: таблиците и под тях групите с останалото.</summary>
    public async Task<Func<string, NavigationNode[]>> ContentsAsync(string? schema = null)
    {
        var tables = await TableNodesAsync(schema);
        IReadOnlyList<SqlRoutine> routines = [];
        string? problem = null;
        try
        {
            routines = await RoutinesAsync(schema);
        }
        catch (Exception error) when (error is DbException or InvalidOperationException)
        {
            // Таблиците са по-важни и се показват и без останалото.
            problem = error.Message;
        }
        var found = routines.ToLookup(routine => routine.Schema);
        return name => Arrange(name, tables[name], found[name], problem);
    }

    private NavigationNode[] Arrange(string schema, IEnumerable<NavigationNode> tables, IEnumerable<SqlRoutine> routines, string? problem)
    {
        var kinds = routines.ToLookup(routine => routine.Kind);
        var views = kinds[RoutineKind.View].ToDictionary(view => view.Name);
        var place = new SqlSchema(this, schema);
        List<NavigationNode> nodes = [], shown = [];
        foreach (var node in tables)
            if (views.TryGetValue(node.Label, out var view))
                shown.Add(new NavigationNode(node.Label, LiveTable: node.LiveTable, Routine: view));
            else
                nodes.Add(node);
        foreach (var kind in RoutineKinds)
        {
            var items = kind == RoutineKind.View ? [.. shown] : kinds[kind].GroupBy(routine => routine.Name).SelectMany(same => same.Select(routine =>
                new NavigationNode(kind == RoutineKind.Trigger && routine.Table.Length > 0 ? $"{routine.Name} · {routine.Table}"
                    : same.Count() > 1 ? routine.Name + routine.Signature : routine.Name, Routine: routine))).ToArray();
            if (items.Length > 0)
                nodes.Add(new NavigationNode(SqlRoutine.Group(kind), Children: items, Group: new RoutineGroup(place, kind)));
        }
        if (problem is not null)
            nodes.Add(new NavigationNode(Tr("Изгледите, тригерите и процедурите не се заредиха: ") + problem));
        return [.. nodes];
    }
}
