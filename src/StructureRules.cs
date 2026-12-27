namespace HandyDb;

/// <summary>Какво предлага прозорецът за структурата при един вид база и как се чете въведеното в него.</summary>
internal sealed class StructureRules
{
    public required string[] Types { get; init; }
    public required (DefaultKind Kind, string Label)[] Defaults { get; init; }
    public required (IndexKind Kind, string Label)[] Kinds { get; init; }
    public required string[] ForeignActions { get; init; }
    /// <summary>Типът на първата колона в нова таблица.</summary>
    public required string KeyType { get; init; }
    public string KeyName { get; init; } = "id";
    public required DefaultKind NewDefault { get; init; }
    public required string PartsHint { get; init; }
    public required string CollationLabel { get; init; }
    /// <summary>Наличните колони могат да се разместват. Без това новата колона е винаги последна.</summary>
    public required bool CanMove { get; init; }
    /// <summary>Таблицата има тип, следващ номер и собствена кодировка.</summary>
    public required bool HasTableOptions { get; init; }
    /// <summary>Таблиците и колоните имат коментари.</summary>
    public bool HasComments { get; init; } = true;
    /// <summary>Типът на добавена колона.</summary>
    public string NewType { get; init; } = "varchar(255)";
    /// <summary>Какво важи за колона без собствена подредба.</summary>
    public string DefaultCollation { get; init; } = Tr("като на базата");
    /// <summary>Как сървърът изпълнява промяната. Стои във въпроса преди нея.</summary>
    public required string Risk { get; init; }
    public required StringComparer Names { get; init; }
    public required Func<string, IReadOnlyList<IndexPart>> ReadParts { get; init; }
    public required Func<IEnumerable<IndexPart>, string> WriteParts { get; init; }
    public required Func<string, bool> IsText { get; init; }
    public required Func<IndexEdit, IReadOnlyList<ColumnEdit>, bool> IsSame { get; init; }
    public required Func<SqlTable, StructureEdit, StructurePlan?> Plan { get; init; }
    public required Func<SqlTable, StructureEdit, StructurePlan> Create { get; init; }

    public static readonly StructureRules MySql = new()
    {
        Types = ["int", "int unsigned", "bigint", "bigint unsigned", "mediumint", "smallint", "smallint unsigned",
            "tinyint", "tinyint(1)", "tinyint unsigned", "decimal(10,2)", "float", "double", "bit(1)", "varchar(255)", "char(10)", "tinytext", "text",
            "mediumtext", "longtext", "enum('a','b')", "set('a','b')", "date", "datetime", "timestamp", "time", "year", "json",
            "binary(16)", "varbinary(255)", "tinyblob", "blob", "mediumblob", "longblob"],
        Defaults = [(DefaultKind.None, Tr("няма")), (DefaultKind.Null, "NULL"), (DefaultKind.Value, Tr("стойност")), (DefaultKind.Expression, Tr("SQL израз")),
            (DefaultKind.AutoIncrement, "AUTO_INCREMENT")],
        Kinds = [(IndexKind.Primary, Tr("Първичен ключ")), (IndexKind.Unique, Tr("Уникален")), (IndexKind.Index, Tr("Индекс")),
            (IndexKind.FullText, Tr("Пълнотекстов")), (IndexKind.Spatial, Tr("Пространствен"))],
        ForeignActions = ["RESTRICT", "CASCADE", "SET NULL", "NO ACTION"],
        KeyType = "int", NewDefault = DefaultKind.Null, PartsHint = Tr("Колони, например: station_id, note(20)"), CollationLabel = Tr("Кодировка"),
        CanMove = true, HasTableOptions = true,
        Risk = Tr("Промяната не може да се отмени с един бутон, а при голяма таблица трае дълго и записите в нея чакат. При жива база първо направи копие."),
        Names = StringComparer.OrdinalIgnoreCase,
        ReadParts = MySqlStructure.ReadParts, WriteParts = MySqlStructure.WriteParts, IsText = MySqlStructure.IsText,
        IsSame = MySqlStructure.IsSame, Plan = MySqlStructure.Plan, Create = MySqlStructure.Create
    };

    public static readonly StructureRules Postgres = new()
    {
        Types = ["integer", "bigint", "smallint", "numeric(10,2)", "real", "double precision", "boolean", "varchar(255)", "text", "char(10)",
            "date", "timestamptz", "timestamp", "time", "interval", "uuid", "jsonb", "json", "bytea", "inet", "text[]", "integer[]"],
        Defaults = [(DefaultKind.None, Tr("няма")), (DefaultKind.Value, Tr("стойност")), (DefaultKind.Expression, Tr("SQL израз")),
            (DefaultKind.AutoIncrement, Tr("номер (IDENTITY)"))],
        Kinds = [(IndexKind.Primary, Tr("Първичен ключ")), (IndexKind.Unique, Tr("Уникален")), (IndexKind.Index, Tr("Индекс")),
            (IndexKind.Gin, Tr("GIN (jsonb, масив)")), (IndexKind.Gist, "GiST")],
        ForeignActions = ["RESTRICT", "CASCADE", "SET NULL", "SET DEFAULT", "NO ACTION"],
        KeyType = "integer", NewDefault = DefaultKind.None, PartsHint = Tr("Колони, например: station_id, written_at DESC"), CollationLabel = Tr("Подредба"),
        CanMove = false, HasTableOptions = false,
        Risk = Tr("Всичко се изпълнява в една транзакция: при грешка или прекъсване нищо не се променя. Докато трае, останалите чакат, " +
            "за да четат и пишат в таблицата. След края промяната не може да се отмени с един бутон, затова при жива база първо направи копие."),
        Names = StringComparer.Ordinal,
        ReadParts = PostgresStructure.ReadParts, WriteParts = PostgresStructure.WriteParts, IsText = PostgresStructure.IsText,
        IsSame = PostgresStructure.IsSame, Plan = PostgresStructure.Plan, Create = PostgresStructure.Create
    };

    public static readonly StructureRules SqlServer = new()
    {
        Types = ["int", "bigint", "smallint", "tinyint", "bit", "decimal(10,2)", "money", "float", "real", "nvarchar(255)", "nvarchar(max)", "varchar(255)",
            "varchar(max)", "nchar(10)", "char(10)", "date", "datetime2(0)", "datetime", "datetimeoffset(0)", "time(0)", "uniqueidentifier", "varbinary(max)", "binary(16)",
            "xml", "rowversion"],
        Defaults = [(DefaultKind.None, Tr("няма")), (DefaultKind.Value, Tr("стойност")), (DefaultKind.Expression, Tr("SQL израз")),
            (DefaultKind.AutoIncrement, Tr("номер (IDENTITY)"))],
        Kinds = [(IndexKind.Primary, Tr("Първичен ключ")), (IndexKind.Unique, Tr("Уникален")), (IndexKind.Index, Tr("Индекс"))],
        ForeignActions = ["NO ACTION", "CASCADE", "SET NULL", "SET DEFAULT"],
        KeyType = "int", NewDefault = DefaultKind.None, PartsHint = Tr("Колони, например: station_id, written_at DESC"), CollationLabel = Tr("Подредба"),
        CanMove = false, HasTableOptions = false, NewType = "nvarchar(255)",
        Risk = Postgres.Risk, Names = StringComparer.OrdinalIgnoreCase,
        ReadParts = SqlServerStructure.ReadParts, WriteParts = SqlServerStructure.WriteParts, IsText = SqlServerStructure.IsText,
        IsSame = SqlServerStructure.IsSame, Plan = SqlServerStructure.Plan, Create = SqlServerStructure.Create
    };

    public static readonly StructureRules Sqlite = new()
    {
        Types = ["INTEGER", "TEXT", "REAL", "NUMERIC", "BLOB", "DECIMAL(10,2)", "BOOLEAN", "DATE", "DATETIME", "VARCHAR(255)", "JSON"],
        Defaults = [(DefaultKind.None, Tr("няма")), (DefaultKind.Value, Tr("стойност")), (DefaultKind.Expression, Tr("SQL израз")),
            (DefaultKind.AutoIncrement, Tr("номер (AUTOINCREMENT)"))],
        Kinds = [(IndexKind.Primary, Tr("Първичен ключ")), (IndexKind.Unique, Tr("Уникален")), (IndexKind.Index, Tr("Индекс"))],
        ForeignActions = ["RESTRICT", "CASCADE", "SET NULL", "SET DEFAULT", "NO ACTION"],
        KeyType = "INTEGER", NewDefault = DefaultKind.None, PartsHint = Tr("Колони, например: station_id, written_at DESC"), CollationLabel = Tr("Сравнение"),
        CanMove = true, HasTableOptions = false, HasComments = false, NewType = "TEXT", DefaultCollation = Tr("BINARY: точно съвпадение"),
        Risk = Tr("Всичко се изпълнява в една транзакция: при грешка или прекъсване нищо не се променя. Докато трае, другите програми не могат да пишат " +
            "във файла. След края промяната не може да се отмени с един бутон, затова първо направи копие на файла."),
        Names = StringComparer.OrdinalIgnoreCase,
        ReadParts = SqliteStructure.ReadParts, WriteParts = SqliteStructure.WriteParts, IsText = SqliteStructure.IsText,
        IsSame = SqliteStructure.IsSame, Plan = SqliteStructure.Plan, Create = SqliteStructure.Create
    };

    public static StructureRules Firebird(int version) => new()
    {
        Types = ["INTEGER", "BIGINT", "SMALLINT", "NUMERIC(10,2)", "DOUBLE PRECISION", "FLOAT", .. version >= 3 ? ["BOOLEAN"] : Array.Empty<string>(), "VARCHAR(255)", "CHAR(10)",
            "BLOB SUB_TYPE TEXT", "DATE", "TIMESTAMP", "TIME", "BLOB", .. version >= 4 ? ["DECFLOAT(34)", "INT128", "TIMESTAMP WITH TIME ZONE"] : Array.Empty<string>()],
        Defaults = [(DefaultKind.None, Tr("няма")), (DefaultKind.Value, Tr("стойност")), (DefaultKind.Expression, Tr("SQL израз")),
            (DefaultKind.AutoIncrement, version >= 3 ? Tr("номер (IDENTITY)") : Tr("номер (генератор и тригер)"))],
        Kinds = [(IndexKind.Primary, Tr("Първичен ключ")), (IndexKind.Unique, Tr("Уникален")), (IndexKind.Index, Tr("Индекс"))],
        ForeignActions = ["NO ACTION", "CASCADE", "SET NULL", "SET DEFAULT"],
        KeyType = "INTEGER", KeyName = "ID", NewDefault = DefaultKind.None, PartsHint = Tr("Колони, например: STATION_ID, NOTE"), CollationLabel = Tr("Подредба"),
        CanMove = true, HasTableOptions = false, NewType = "VARCHAR(255)", DefaultCollation = Tr("обичайната за кодировката"),
        Risk = Tr("Всичко се изпълнява в една транзакция: при грешка или прекъсване нищо не се променя. Ако друга програма ползва таблицата, сървърът може да откаже. " +
            "След края промяната не може да се отмени с един бутон, затова при жива база първо направи копие."),
        Names = StringComparer.OrdinalIgnoreCase,
        ReadParts = FirebirdStructure.ReadParts, WriteParts = FirebirdStructure.WriteParts, IsText = FirebirdStructure.IsText,
        IsSame = FirebirdStructure.IsSame, Plan = (table, edit) => FirebirdStructure.Plan(table, edit, version), Create = (table, edit) => FirebirdStructure.Create(table, edit, version)
    };
}
