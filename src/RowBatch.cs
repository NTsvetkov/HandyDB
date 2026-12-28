using System.Runtime.ExceptionServices;

namespace HandyDb;

/// <summary>Съобщението само казва какво е останало в базата, затова пред него не се пише, че нищо не е записано.</summary>
internal abstract class OutcomeException(string message, Exception inner) : InvalidOperationException(message, inner);

/// <summary>Редовете са отменени, но тригер е писал в таблица, която сървърът не може да връща.</summary>
internal sealed class LeftoverException(Exception inner) : OutcomeException(
    Tr($"Редовете не са записани, но тригер е променил друга таблица, в която сървърът не може да отменя (например MyISAM). Промените там остават. Провери я, преди да опиташ пак. Причина: {inner.Message}"), inner);

/// <summary>Връзката е прекъснала точно при потвърждаването.</summary>
internal sealed class UnknownOutcomeException(Exception inner) : OutcomeException(
    Tr("Връзката прекъсна при самото потвърждаване и не се знае дали промените са записани. Обнови таблицата и провери, преди да записваш пак."), inner);

/// <summary>Как един вид база изпълнява редовете от RowBatch в своята транзакция.</summary>
internal sealed class RowCommands
{
    /// <summary>Записва реда и хвърля грешка, ако не е засегнат точно един.</summary>
    public required Func<DemoRow, SqlStatement, Task> Save { get; init; }
    /// <summary>Връща колко реда са изтрити.</summary>
    public required Func<DemoRow, SqlStatement, Task<int>> Delete { get; init; }
    /// <summary>Дали заявката връща ред.</summary>
    public required Func<SqlStatement, Task<bool>> Finds { get; init; }
    /// <summary>Заявката за изтриване, ако таблицата имаше само тези колони.</summary>
    public required Func<SqlColumn[], DemoRow, SqlStatement> DeleteBy { get; init; }
    public required SqlColumn[] Columns { get; init; }
    public required Func<string, Task> Run { get; init; }
    /// <summary>Повтаряща се стойност или външен ключ. Такава грешка може да изчезне, след като минат другите редове.</summary>
    public required Func<Exception, bool> DependsOnOthers { get; init; }
    /// <summary>Защо редът не е изтрит, според броя на намерените.</summary>
    public required Func<int, Exception> Refused { get; init; }
    public string Mark { get; init; } = "SAVEPOINT ";
    public string Back { get; init; } = "ROLLBACK TO SAVEPOINT ";
    /// <summary>Празно, ако базата не освобождава отметките сама по заявка.</summary>
    public string Release { get; init; } = "RELEASE SAVEPOINT ";
}

/// <summary>
/// Редове, които се записват заедно или изобщо не се записват. Първо са изтритите, за да освободят ключовете и уникалните си стойности,
/// после променените и накрая новите. Ако някой ред зависи от друг по-назад, той изчаква реда си.
/// </summary>
internal sealed class RowBatch(IEnumerable<DemoRow> deleted, IEnumerable<DemoRow> saved)
{
    private const string Start = "handy_start", One = "handy_row";
    // Две таблици, които си сочат взаимно, биха се пренареждали безкрайно.
    private const int MaxReorders = 20;

    private readonly HashSet<DemoRow> deleted = [.. deleted];
    private readonly Dictionary<DemoRow, SqlStatement> statements = [];

    public IReadOnlyList<DemoRow> Saved { get; } = [.. saved.OrderBy(row => row.IsNew)];
    public IReadOnlyCollection<DemoRow> Deleted => deleted;
    public bool Deletes(DemoRow row) => deleted.Contains(row);
    private DemoRow[] Rows => [.. deleted, .. Saved];

    /// <summary>Редът, при който е станала грешката. Null, ако тя не е от определен ред.</summary>
    public DemoRow? Failed { get; set; }

    /// <summary>Съставя заявките, преди да е отворена връзка. Неправилна стойност спира всичко още тук.</summary>
    public SqlStatement[] Prepare(Func<DemoRow, SqlStatement> save, Func<DemoRow, SqlStatement> delete)
    {
        foreach (var row in Rows)
        {
            Failed = row;
            statements[row] = Deletes(row) ? delete(row) : save(row);
        }
        Failed = null;
        return [.. Rows.Select(row => statements[row])];
    }

    /// <summary>Изпълнява всичко в отворената транзакция. Връща редовете в реда, в който са минали, без изтритите от самата база заради друг ред.</summary>
    public async Task<List<DemoRow>> RunAsync(RowCommands commands)
    {
        List<DemoRow> done = [];
        var (rows, reorders) = (Rows, 0);
        if (rows.Length > 1)
            await commands.Run(commands.Mark + Start);
        ExceptionDispatchInfo problem;
        try
        {
            foreach (var row in rows)
                await OneAsync(row, count => count == 0 && deleted.Count > 1 ? new RowGoneException() : commands.Refused(count));
            return done;
        }
        catch (Exception error) when (rows.Length > 1 && (error is RowGoneException || commands.DependsOnOthers(error)))
        {
            problem = ExceptionDispatchInfo.Capture(error is RowGoneException ? commands.Refused(0) : error);
        }
        if (!await ReturnAsync(Start))
            problem.Throw();

        // Някой ред пречи на друг. Всичко започва отначало, но вече ред по ред, с възможност всеки да се опита пак след останалите.
        foreach (var row in deleted)
        {
            Failed = row;
            if (!await commands.Finds(Search(row)))
                throw commands.Refused(0);
        }
        var (order, left) = (deleted.ToList(), rows.ToList());
        done.Clear();
        while (left.Count > 0)
        {
            List<DemoRow> waiting = [];
            DemoRow? touched = null;
            foreach (var row in left)
            {
                await commands.Run(commands.Mark + One);
                try
                {
                    await OneAsync(row, commands.Refused, mayBeGone: true);
                }
                catch (Exception error) when (commands.DependsOnOthers(error))
                {
                    if (waiting.Count == 0)
                        problem = ExceptionDispatchInfo.Capture(error);
                    if (!await ReturnAsync(One))
                        problem.Throw();
                    waiting.Add(row);
                }
                catch (RowTouchedException)
                {
                    touched = row;
                    break;
                }
                if (commands.Release.Length > 0)
                    await commands.Run(commands.Release + One);
            }
            if (touched is not null)
            {
                // Изтритият преди него ред го е променил (ON DELETE SET NULL). Всичко започва отначало, но с този ред преди другия.
                if (!await ReturnAsync(Start))
                    throw commands.Refused(0);
                // Обикновено родителите са преди децата си, затова първо се опитва обратният ред.
                if (reorders++ == 0)
                    order.Reverse();
                else
                {
                    order.Remove(touched);
                    order.Insert(0, touched);
                }
                left = [.. order, .. Saved];
                done.Clear();
                continue;
            }
            if (waiting.Count == left.Count)
            {
                Failed = waiting[0];
                problem.Throw();
            }
            // Поредица от зависими редове така минава най-много на два пъти, накъдето и да е подредена.
            waiting.Reverse();
            left = waiting;
        }
        return done;

        async Task OneAsync(DemoRow row, Func<int, Exception> refused, bool mayBeGone = false)
        {
            Failed = row;
            if (!Deletes(row))
                await commands.Save(row, statements[row]);
            else if (await commands.Delete(row, statements[row]) is var count && count != 1)
            {
                // Редът беше тук в началото, значи друг от изтритите го е повлякъл или променил.
                if (count == 0 && mayBeGone && !await commands.Finds(Search(row)))
                {
                    if (reorders < MaxReorders && deleted.Count > 1)
                        throw new RowTouchedException();
                    // Щом го няма и по ключа, базата го е изтрила заедно с друг (ON DELETE CASCADE).
                    if (!await commands.Finds(Search(ByKey(row))))
                        return;
                }
                throw refused(count);
            }
            done.Add(row);
        }

        SqlStatement ByKey(DemoRow row)
        {
            var key = Enumerable.Range(0, commands.Columns.Length).Where(i => commands.Columns[i].Primary).ToArray();
            return commands.DeleteBy([.. key.Select(i => commands.Columns[i])], new DemoRow([.. key.Select(i => row.Values[i])]));
        }

        // След някои грешки сървърът вече е отменил цялата транзакция и няма накъде да се върне.
        async Task<bool> ReturnAsync(string mark)
        {
            try
            {
                await commands.Run(commands.Back + mark);
                return true;
            }
            catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    private SqlStatement Search(DemoRow row) => Search(statements[row]);

    private static SqlStatement Search(SqlStatement delete) => delete with { Text = "SELECT 1" + delete.Text["DELETE".Length..] };

    /// <param name="refused">Сървърът е отговорил, че не приема промените. При всяка друга грешка краят е неизвестен.</param>
    public async Task CommitAsync(Func<Task> commit, Func<Exception, bool> refused)
    {
        Failed = null;
        try
        {
            await commit();
        }
        catch (Exception error) when (!refused(error))
        {
            throw new UnknownOutcomeException(error);
        }
    }

    private sealed class RowGoneException : Exception;
    private sealed class RowTouchedException : Exception;
}
