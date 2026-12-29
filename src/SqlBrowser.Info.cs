using System.Data.Common;
using System.Globalization;

namespace HandyDb;

internal sealed record InfoLine(string Label, string Value);

/// <summary>Редовете за прозореца с информация. Това, което базата не дава, се пропуска.</summary>
internal sealed class InfoLines : List<InfoLine>
{
    public void Add(string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            Add(new InfoLine(label, value.Trim()));
    }

    public void Add(string label, long? value) => Add(label, value?.ToString("N0"));
    public void Add(string label, DateTime? value) => Add(label, value?.ToString("g", CultureInfo.CurrentCulture));
    public void AddSize(string label, long? bytes) => Add(label, bytes is > 0 and var size ? SqlBrowser.Size(size) : null);

    /// <summary>Само когато има такива, за да не е пълен прозорецът с нули.</summary>
    public void AddSome(string label, long count) => Add(label, count > 0 ? count : (long?)null);
}

/// <param name="Rows">Null, когато сървърът не го знае, без да брои.</param>
internal sealed record TableInfo(string Kind, bool View, long? Rows, bool Approximate, InfoLines Lines);

internal abstract partial class SqlBrowser
{
    /// <summary>Информация за базата или схемата. Чете само каталога на сървъра, а не редовете.</summary>
    /// <param name="schema">Null е цялата база, когато в нея има схеми.</param>
    public abstract Task<InfoLines> InfoAsync(string? schema, CancellationToken cancellationToken);

    /// <summary>Информация за самата връзка. Когато тя е към една база, това е информацията за базата.</summary>
    public virtual Task<InfoLines> ServerInfoAsync(CancellationToken cancellationToken) => InfoAsync((string?)null, cancellationToken);

    /// <summary>Това, което е различно при всеки вид база.</summary>
    protected abstract Task<TableInfo> ReadInfoAsync(SqlTable table, CancellationToken cancellationToken);

    public async Task<TableInfo> InfoAsync(SqlTable table, CancellationToken cancellationToken)
    {
        var info = await ReadInfoAsync(table, cancellationToken);
        TableStructure? structure = null;
        if (!info.View)
            try
            {
                structure = await StructureAsync(table);
            }
            catch (Exception error) when (error is DbException or InvalidOperationException)
            {
                // Външна или виртуална таблица, или няма право за структурата. Остават колоните.
            }
        cancellationToken.ThrowIfCancellationRequested();
        if (structure is not null)
        {
            info.Lines.Add(Tr("Колони"), structure.Columns.Count);
            info.Lines.Add(Tr("Първичен ключ"), structure.Indexes.FirstOrDefault(index => index.Values.Kind == IndexKind.Primary) is { } key
                ? string.Join(", ", key.Values.Parts.Select(part => part.Column)) : Tr("няма"));
            info.Lines.AddSome(Tr("Други индекси"), structure.Indexes.Count(index => index.Values.Kind != IndexKind.Primary));
            info.Lines.AddSome(Tr("Външни ключове"), structure.ForeignKeys.Count);
            info.Lines.Add(Tr("Коментар"), structure.Comment);
        }
        else
            info.Lines.Add(Tr("Колони"), (await ColumnsAsync(table)).Length);
        cancellationToken.ThrowIfCancellationRequested();
        return info;
    }

    protected static string? InfoText(DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture);
    protected static long? InfoNumber(DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : Convert.ToInt64(reader.GetValue(index), CultureInfo.InvariantCulture);
    protected static DateTime? InfoMoment(DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetDateTime(index) is { Kind: DateTimeKind.Utc } utc ? utc.ToLocalTime() : reader.GetDateTime(index);
}
