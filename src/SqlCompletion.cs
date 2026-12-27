using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;

namespace HandyDb;

internal sealed record SqlTableInfo(string Name, (string Name, string Type)[] Columns);

/// <param name="Text">Текстът, по който се търси.</param>
/// <param name="Insert">Текстът, който влиза в заявката.</param>
internal sealed record SqlSuggestion(string Text, string Insert, string Detail, bool Function = false);

/// <summary>Предложения за дописване според мястото на курсора в заявката.</summary>
internal static class SqlCompletion
{
    private sealed record Source(string Schema, string Table, string? Alias)
    {
        public string Reference => Alias ?? Table;
    }

    /// <param name="tablesOf">Таблиците на база или null, докато още се зареждат.</param>
    /// <param name="start">Началото на думата, която ще бъде заменена.</param>
    public static List<SqlSuggestion> Suggest(string sql, int caret, string schema, IReadOnlyList<string> databases,
        Func<string, IReadOnlyList<SqlTableInfo>?> tablesOf, out int start, SqlDialect? dialect = null)
    {
        dialect ??= SqlDialect.MySql;
        start = caret;
        // Без тази буква думата след „r. “ би се прочела като име на колона, а не като команда.
        if (caret > 0 && sql[caret - 1] == '.')
            sql = sql.Insert(caret, "x");
        var tokens = SqlText.Tokenize(sql, out _, dialect);
        var next = tokens.FindIndex(token => token.End >= caret);
        if (next < 0)
            next = tokens.Count;
        else if (tokens[next].Start < caret)
        {
            // Курсорът е в дума или веднага след нея. В низ, число или коментар няма какво да се дописва.
            var current = tokens[next];
            if (current.Kind is SqlTokenKind.Word or SqlTokenKind.Keyword && sql[current.Start] != '@')
                start = current.Start;
            else if (current.Kind == SqlTokenKind.Symbol)
                next++;
            else
                return [];
        }

        var from = next;
        while (from > 0 && Text(from - 1) != ";")
            from--;
        var to = next;
        while (to < tokens.Count && Text(to) != ";")
            to++;
        var word = start < caret ? next : -1;
        var sources = Sources();
        List<SqlSuggestion> result = [];

        if (next > from && Text(next - 1) == ".")
        {
            if (next - 2 < from || Identifier(next - 2) is not { } qualifier)
                return result;
            var source = Find(sources, item => item.Reference, qualifier);
            if (source is not null)
                AddColumns(source);
            else if (Find(databases, item => item, qualifier) is { } database)
                AddTables(database);
            else if (Find(tablesOf(schema) ?? [], item => item.Name, qualifier) is { } table)
                AddColumns(new Source(schema, table.Name, null));
            return result;
        }

        var previous = next > from ? Text(next - 1).ToUpperInvariant() : "";
        var kind = next > from ? tokens[next - 1].Kind : SqlTokenKind.Symbol;
        // След AS следва нов псевдоним, а след :: име на тип.
        if (kind == SqlTokenKind.Keyword && previous == "AS" || previous == "::")
            return result;
        // След име, число или низ може да следва само команда или нов псевдоним.
        if (kind is SqlTokenKind.Word or SqlTokenKind.Name or SqlTokenKind.Number or SqlTokenKind.Quoted)
        {
            AddKeywords();
            return result;
        }
        if (kind == SqlTokenKind.Keyword && previous is "FROM" or "JOIN" or "STRAIGHT_JOIN" || previous == "," && InTableList(next - 1))
        {
            AddTables(schema);
            foreach (var database in databases.Where(item => item != schema))
                result.Add(new SqlSuggestion(database, Name(database), dialect.SchemaWord));
            return result;
        }

        foreach (var source in sources)
            AddColumns(source);
        if (sources.Count == 0 && previous.Length > 0)
        {
            // Таблицата още не е написана: предлагат се колоните от цялата база.
            foreach (var column in (tablesOf(schema) ?? []).SelectMany(table => table.Columns.Select(column => (column.Name, Table: table.Name)))
                         .GroupBy(item => item.Name).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
                result.Add(new SqlSuggestion(column.Key, Name(column.Key),
                    column.Count() == 1 ? column.First().Table : Tr($"{column.Count()} таблици")));
        }
        foreach (var source in sources.DistinctBy(item => item.Reference))
            result.Add(new SqlSuggestion(source.Reference, Name(source.Reference), source.Alias is null ? Tr("таблица") : source.Table));
        AddKeywords();
        if (previous.Length > 0)
            result.AddRange(dialect.Functions.Select(item => new SqlSuggestion(item, item, Tr("функция"), Function: true)));
        return result;

        string Name(string name) => QuoteIfNeeded(name, dialect);

        string Text(int index) => sql.Substring(tokens[index].Start, tokens[index].Length);

        string? Identifier(int index) => index < 0 || index >= tokens.Count ? null : tokens[index].Kind switch
        {
            SqlTokenKind.Word => Text(index),
            SqlTokenKind.Name when tokens[index].Length > 2 => dialect.Unquote(Text(index)),
            _ => null
        };

        void AddKeywords() => result.AddRange(dialect.Keywords.Select(item => new SqlSuggestion(item, item, "")));

        void AddTables(string database) => result.AddRange((tablesOf(database) ?? [])
            .Select(table => new SqlSuggestion(table.Name, Name(table.Name), Tr("таблица"))));

        void AddColumns(Source source)
        {
            foreach (var (column, type) in Columns(source))
            {
                // Име, което го има в няколко от таблиците, се пише заедно с таблицата си.
                var shared = Text(Math.Max(next - 1, 0)) != "." &&
                    sources.Count(item => Columns(item).Any(other => other.Name.Equals(column, StringComparison.OrdinalIgnoreCase))) > 1;
                result.Add(new SqlSuggestion(column, (shared ? Name(source.Reference) + "." : "") + Name(column),
                    sources.Count > 1 ? $"{type} · {source.Reference}" : type));
            }
        }

        (string Name, string Type)[] Columns(Source source) =>
            Find(tablesOf(source.Schema) ?? [], item => item.Name, source.Table)?.Columns ?? [];

        List<Source> Sources()
        {
            List<Source> found = [];
            for (var i = from; i < to; i++)
            {
                var starts = tokens[i].Kind == SqlTokenKind.Keyword && Text(i).ToUpperInvariant() is "FROM" or "JOIN" or "STRAIGHT_JOIN" ||
                    Text(i) == "," && InTableList(i);
                if (!starts || i + 1 == word || i + 1 >= to || Identifier(i + 1) is not { } name)
                    continue;
                var at = i + 1;
                var database = schema;
                if (at + 2 < to && Text(at + 1) == "." && at + 2 != word && Identifier(at + 2) is { } table)
                {
                    database = Find(databases, item => item, name) ?? name;
                    name = table;
                    at += 2;
                }
                if (at + 1 < to && Text(at + 1).Equals("AS", StringComparison.OrdinalIgnoreCase))
                    at++;
                found.Add(new Source(database, name, at + 1 < to && at + 1 != word ? Identifier(at + 1) : null));
            }
            return found;
        }

        // Запетаята разделя таблици, ако най-близката команда преди нея на същото ниво е FROM.
        bool InTableList(int comma)
        {
            var depth = 0;
            for (var i = comma - 1; i >= from; i--)
            {
                var text = Text(i).ToUpperInvariant();
                if (text == ")")
                    depth++;
                else if (text == "(" && --depth < 0)
                    return false;
                else if (depth == 0 && tokens[i].Kind == SqlTokenKind.Keyword && text is "FROM" or "SELECT" or "WHERE" or "BY" or "HAVING" or "LIMIT" or "USING")
                    return depth == 0 && text == "FROM";
            }
            return false;
        }
    }

    private static T? Find<T>(IEnumerable<T> items, Func<T, string> name, string wanted) where T : class
    {
        T? similar = null;
        foreach (var item in items)
        {
            if (name(item) == wanted)
                return item;
            if (similar is null && name(item).Equals(wanted, StringComparison.OrdinalIgnoreCase))
                similar = item;
        }
        return similar;
    }

    private static string QuoteIfNeeded(string name, SqlDialect dialect)
    {
        var tokens = SqlText.Tokenize(name, out _, dialect);
        return tokens.Count == 1 && tokens[0].Kind == SqlTokenKind.Word && tokens[0].Length == name.Length &&
            name[0] != '@' && !char.IsAsciiDigit(name[0]) && !dialect.NeedsQuotes.Contains(name) &&
            // PostgreSQL чете имената без кавички с малки букви.
            (!dialect.IsPostgres || name == name.ToLowerInvariant()) &&
            // Firebird ги чете с главни и само на латиница.
            (!dialect.IsFirebird || char.IsAsciiLetterUpper(name[0]) && name.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c is '_' or '$')) ? name : dialect.Quote(name);
    }
}

/// <summary>Ред в списъка с предложения.</summary>
internal sealed class SqlCompletionItem(SqlSuggestion suggestion) : ICompletionData
{
    public SqlSuggestion Suggestion { get; } = suggestion;
    public IImage? Image => null;
    public string Text => Suggestion.Text;
    public object? Description => null;
    public double Priority => 0;

    public object Content
    {
        get
        {
            var line = new DockPanel { MinWidth = 300, Height = 22 };
            var detail = Ui.MutedText(Suggestion.Detail);
            detail.Margin = new Avalonia.Thickness(16, 0, 4, 0);
            DockPanel.SetDock(detail, Dock.Right);
            line.Children.Add(detail);
            line.Children.Add(Ui.Text(Suggestion.Insert));
            return line;
        }
    }

    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
    {
        var document = textArea.Document;
        var offset = completionSegment.Offset;
        var bracket = Suggestion.Function &&
            (completionSegment.EndOffset >= document.TextLength || document.GetCharAt(completionSegment.EndOffset) != '(');
        document.Replace(completionSegment, Suggestion.Insert + (bracket ? "()" : ""));
        textArea.Caret.Offset = offset + Suggestion.Insert.Length + (bracket ? 1 : 0);
    }
}
