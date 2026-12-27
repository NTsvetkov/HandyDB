namespace HandyDb;

internal enum DefaultKind { None, Null, Value, Expression, AutoIncrement }

internal enum IndexKind { Primary, Unique, Index, FullText, Spatial, Gin, Gist }

/// <summary>Редактируемата част от една колона. Типът е цял, например varchar(80). Празна Collation значи като на таблицата.</summary>
internal sealed record ColumnDraft(string Name, string Type, bool Nullable, DefaultKind DefaultKind, string Default, string Comment,
    string Collation = "");

/// <summary>Колона, каквато е на сървъра. Kept са свойствата, които прозорецът показва, но не променя.</summary>
internal sealed record ExistingColumn(ColumnDraft Values, string Definition, bool Locked, string Kept)
{
    /// <summary>Последователността, която е само на тази колона, както при serial в PostgreSQL.</summary>
    public string Sequence { get; init; } = "";
    /// <summary>В SQL Server стойността по подразбиране е отделно ограничение със свое име.</summary>
    public string DefaultName { get; init; } = "";
    /// <summary>Номерът на мястото във Firebird. Между номерата може да има празнини.</summary>
    public int Position { get; init; }
}

/// <summary>Length е с двете скоби, например (20), или е празно.</summary>
internal sealed record IndexPart(string Column, string Length = "", bool Descending = false);

internal sealed record IndexDraft(string Name, IndexKind Kind, IReadOnlyList<IndexPart> Parts);

/// <summary>Options са допълненията след колоните, например COMMENT, а в PostgreSQL името на ограничението, на което е индексът. Locked е индекс, който може само да се махне.</summary>
internal sealed record TableIndex(IndexDraft Values, string Definition, string Options, bool Locked);

internal sealed record ForeignKeyDraft(string Name, IReadOnlyList<IndexPart> Columns, string Table, IReadOnlyList<IndexPart> References,
    string OnDelete, string OnUpdate);

internal sealed record ExistingForeignKey(string Name, string Definition);

/// <summary>Definition служи за проверка дали друг е променил структурата междувременно.</summary>
internal sealed record TableStructure(string Definition, string Engine, string Comment, string NextNumber, string Collation,
    IReadOnlyList<ExistingColumn> Columns, IReadOnlyList<TableIndex> Indexes, IReadOnlyList<ExistingForeignKey> ForeignKeys,
    IReadOnlyList<string> Checks)
{
    /// <summary>Какво ползва всяка колона, когато сървърът пази тези връзки.</summary>
    public IReadOnlyList<ColumnUse> Uses { get; init; } = [];
    /// <summary>Защо сървърът ще откаже промяна, макар записът да е разрешен.</summary>
    public string Notice { get; init; } = "";
    /// <summary>Частите на дефиницията в SQLite, от които таблицата се създава наново.</summary>
    public SqliteTable? Source { get; init; }
}

/// <param name="Blocks">Сървърът отказва да махне колоната или да смени типа ѝ. Иначе маха и зависимото.</param>
/// <param name="Generated">Изчислимата колона, която я ползва.</param>
internal sealed record ColumnUse(string Column, string What, bool Blocks, string? Generated = null);

/// <summary>Нова колона е без Original, а махната е без Draft. Редът на колоните е желаният.</summary>
internal sealed record ColumnEdit(ExistingColumn? Original, ColumnDraft? Draft);

/// <summary>Частите на индекса са с новите имена на колоните.</summary>
internal sealed record IndexEdit(TableIndex? Original, IndexDraft? Draft);

/// <summary>Желаната структура, независимо от SQL диалекта.</summary>
internal sealed record StructureEdit(TableStructure From, IReadOnlyList<ColumnEdit> Columns, string Engine, string Comment, string NextNumber)
{
    /// <summary>Само новите, променените и махнатите. Липсващ индекс остава какъвто е.</summary>
    public IReadOnlyList<IndexEdit> Indexes { get; init; } = [];
    public IReadOnlyList<ExistingForeignKey> DroppedForeignKeys { get; init; } = [];
    public IReadOnlyList<ForeignKeyDraft> NewForeignKeys { get; init; } = [];
    public string Collation { get; init; } = From.Collation;
    /// <summary>Преобразува и наличните текстове, а не само кодировката за бъдещи колони.</summary>
    public bool ConvertColumns { get; init; } = true;
}

/// <summary>Converted са колоните, чийто текст минава в друга кодировка.</summary>
internal sealed record StructurePlan(string Sql, int Count, IReadOnlyList<string> Warnings, IReadOnlyList<string> Converted)
{
    /// <summary>Отделните заявки, когато промяната не се побира в една.</summary>
    public IReadOnlyList<string> Statements { get; init; } = [Sql];
}
