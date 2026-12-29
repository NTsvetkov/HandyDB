using System.Data.Common;
using System.Text.RegularExpressions;

namespace HandyDb;

internal enum ArgumentWay { In, Out, InOut }
internal enum ArgumentKind { Text, Number, Binary, Other }

/// <param name="Type">Типът, както го пише сървърът.</param>
/// <param name="Optional">Може да не се подаде. Тогава важи стойността по подразбиране.</param>
/// <param name="Default">Стойността по подразбиране, когато сървърът я казва.</param>
internal sealed record RoutineParameter(string Name, string Type, ArgumentWay Way, ArgumentKind Kind, bool Optional = false, string? Default = null);

/// <param name="Rows">Връща редове и се чете със SELECT * FROM.</param>
/// <param name="Blocked">Защо не може да се пусне оттук.</param>
internal sealed record RoutineCallInfo(IReadOnlyList<RoutineParameter> Parameters, bool Rows = false, string? Blocked = null);

/// <param name="Value">Null е NULL.</param>
internal sealed record RoutineArgument(RoutineParameter Parameter, string? Value, bool Omitted = false);

internal sealed record RoutineResult(IReadOnlyList<SqlQueryResult> Results, IReadOnlyList<string> Messages);

internal abstract partial class SqlBrowser
{
    public virtual Task<RoutineCallInfo> CallInfoAsync(SqlRoutine routine) => throw new NotSupportedException(Tr("В тази база няма процедури."));

    /// <summary>Заявките за пускане. Стойностите са вписани в тях, затова се изпълнява точно показаното.</summary>
    public virtual IReadOnlyList<string> CallStatements(SqlRoutine routine, RoutineCallInfo info, IReadOnlyList<RoutineArgument> arguments) => throw new NotSupportedException();

    /// <summary>Пуска прегледаните заявки и записва промените, които процедурата е направила.</summary>
    public virtual Task<RoutineResult> CallAsync(SqlRoutine routine, IReadOnlyList<string> statements, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Стойността, както се пише в заявката.</summary>
    protected static string ValueSql(RoutineArgument argument, string prefix = "")
    {
        var (parameter, value) = (argument.Parameter, argument.Value);
        if (value is null)
            return "NULL";
        if (parameter.Kind != ArgumentKind.Text && value.Trim().Length == 0)
            throw new FormatException(Tr($"Попълни {parameter.Name} или отбележи NULL."));
        if (parameter.Kind == ArgumentKind.Number)
        {
            var number = NumberText.Normalize(value).Trim();
            return NumberPart().IsMatch(number) ? number : throw new FormatException(Tr($"{parameter.Name} иска число. Десетичният знак е „{NumberText.Separator}“."));
        }
        if (parameter.Kind == ArgumentKind.Binary)
            return HexPart().IsMatch(value.Trim()) ? value.Trim() : throw new FormatException(Tr($"{parameter.Name} иска двоична стойност, например 0x00FF."));
        return $"{prefix}'{value.Replace("'", "''")}'";
    }

    /// <summary>Без име на параметъра може да се пропуснат само последните.</summary>
    protected static RoutineArgument[] WithoutTail(IEnumerable<RoutineArgument> arguments)
    {
        var given = arguments.ToArray();
        var last = Array.FindLastIndex(given, argument => !argument.Omitted);
        return given[..(last + 1)].FirstOrDefault(argument => argument.Omitted) is { } missing
            ? throw new FormatException(Tr($"Попълни {missing.Parameter.Name}: по подразбиране може да останат само последните параметри.")) : given[..(last + 1)];
    }

    /// <summary>Чете всички резултати докрай, защото процедурата работи, докато се четат. Показват се първите редове от всеки.</summary>
    protected async Task<int> ReadResultsAsync(DbCommand command, List<SqlQueryResult> results, CancellationToken token)
    {
        await using var reader = await command.LoggedAsync(run => run.ExecuteReaderAsync(token));
        do
        {
            if (reader.FieldCount == 0)
                continue;
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            var numeric = Enumerable.Range(0, reader.FieldCount).Select(index => IsNumeric(reader, index)).ToArray();
            List<string?[]> rows = [];
            var truncated = false;
            while (await reader.ReadAsync(token))
                if (rows.Count == QueryRowLimit)
                    truncated = true;
                else
                    rows.Add(await ReadValuesAsync(reader, columns.Length, _ => { }, token));
            results.Add(new SqlQueryResult(columns, [.. rows], truncated, numeric));
        } while (await reader.NextResultAsync(token));
        return reader.RecordsAffected;
    }

    [GeneratedRegex(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$")]
    private static partial Regex NumberPart();
    [GeneratedRegex("^0[xX]([0-9a-fA-F]{2})*$")]
    private static partial Regex HexPart();
}
