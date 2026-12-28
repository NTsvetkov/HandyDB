using System.Runtime.ExceptionServices;

namespace HandyDb;

/// <summary>Връзката е прекъснала точно при потвърждаването.</summary>
internal sealed class UnknownOutcomeException(Exception inner) : InvalidOperationException(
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
        var rows = Rows;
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
        done.Clear();
        foreach (var row in deleted)
        {
            Failed = row;
            if (!await commands.Finds(Search(row)))
                throw commands.Refused(0);
        }
        for (var left = rows.ToList(); left.Count > 0;)
        {
            List<DemoRow> waiting = [];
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
                if (commands.Release.Length > 0)
                    await commands.Run(commands.Release + One);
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
                // Редът беше тук в началото. Щом вече го няма, базата го е изтрила заедно с друг (ON DELETE CASCADE).
                if (count == 0 && mayBeGone && !await commands.Finds(Search(row)))
                    return;
                throw refused(count);
            }
            done.Add(row);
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

    private SqlStatement Search(DemoRow row) => statements[row] with { Text = "SELECT 1" + statements[row].Text["DELETE".Length..] };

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
}
