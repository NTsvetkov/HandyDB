using System.Runtime.ExceptionServices;

namespace HandyDb;

/// <summary>Съобщението само казва какво е останало в базата, затова пред него не се пише, че нищо не е записано.</summary>
internal abstract class OutcomeException(string message, Exception inner) : InvalidOperationException(message, inner);

/// <summary>Редовете са отменени, но тригер е писал в таблица, която сървърът не може да връща.</summary>
internal sealed class LeftoverException(Exception inner) : OutcomeException(
    Tr($"Редовете не са записани, но тригер е променил друга таблица, в която сървърът не може да отменя (например MyISAM). Промените там остават. Провери я, преди да опиташ пак. Причина: {inner.Message}"), inner);

/// <summary>Преди потвърждаването сървърът сам отменя редовете, но не се вижда дали е могъл да отмени и записаното от тригер.</summary>
internal sealed class UnconfirmedRollbackException(Exception inner) : OutcomeException(
    Tr($"Редовете не са записани, но не е потвърдено, че всичко е отменено. Ако таблицата има тригер, който пише в MyISAM или друга таблица без отмяна, провери я, преди да опиташ пак. Причина: {inner.Message}"), inner);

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
/// Ред се брои за изтрит само ако собствената му заявка го е намерила непроменен. Ако базата вече го е изтрила или променила
/// заради друг от изтритите, всичко започва отначало с него напред, а ако и това не помогне, се отказва.
/// </summary>
internal sealed class RowBatch(IEnumerable<DemoRow> deleted, IEnumerable<DemoRow> saved)
{
    private const string Start = "handy_start", One = "handy_row";
    // Родители преди децата си се оправят от един опит. Повече трябват само при дълги вериги в разбъркан ред.
    private const int MaxOrders = 50;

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

    /// <summary>Изпълнява всичко в отворената транзакция. Връща редовете в реда, в който са минали.</summary>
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
        foreach (var row in deleted)
        {
            Failed = row;
            if (!await commands.Finds(Search(row)))
                throw commands.Refused(0);
        }
        var (order, left) = (deleted.ToList(), rows.ToList());
        var places = order.Index().ToDictionary(item => item.Item, item => item.Index);
        // Редове, които друг изтрит вече е променял, и тези от тях, които чакат, затова никой друг не бива да ги променя.
        HashSet<DemoRow> fragile = [], guarded = [];
        HashSet<string> tried = [Order()];
        done.Clear();
        while (left.Count > 0)
        {
            List<DemoRow> waiting = [];
            List<DemoRow> touched = [];
            foreach (var row in left)
            {
                // Това минаване така или иначе ще се отмени. Търсят се само останалите засегнати.
                if (touched.Count > 0 && !Deletes(row))
                    continue;
                await commands.Run(commands.Mark + One);
                try
                {
                    await OneAsync(row, count => count == 0 && deleted.Count > 1 ? new RowGoneException() : commands.Refused(count));
                }
                catch (Exception error) when (commands.DependsOnOthers(error))
                {
                    if (waiting.Count == 0)
                        problem = ExceptionDispatchInfo.Capture(error);
                    if (!await ReturnAsync(One))
                        problem.Throw();
                    waiting.Add(row);
                    if (fragile.Contains(row))
                        guarded.Add(row);
                }
                catch (RowGoneException)
                {
                    touched.Add(row);
                }
                guarded.ExceptWith(done);
                if (touched.Count == 0 && !waiting.Contains(row) && await HarmsGuardedAsync())
                {
                    // Пазеният трябва да мине преди този ред, затова той се връща и също изчаква.
                    if (!await ReturnAsync(One))
                        throw commands.Refused(0);
                    done.Remove(row);
                    waiting.Add(row);
                    if (fragile.Contains(row))
                        guarded.Add(row);
                }
                if (commands.Release.Length > 0)
                    await commands.Run(commands.Release + One);
            }
            if (touched.Count > 0)
            {
                // Обикновено родителите са преди децата си, затова засегнатите минават напред в обратен ред.
                order = [.. touched.AsEnumerable().Reverse(), .. order.Except(touched)];
                Failed = touched[0];
                fragile.UnionWith(touched);
                if (!tried.Add(Order()) || tried.Count > MaxOrders || !await ReturnAsync(Start))
                    throw commands.Refused(0);
                guarded.Clear();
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

        // При повече познати засегнати редове и същият ред на изтриване може да мине.
        string Order() => $"{fragile.Count}: {string.Join(' ', order.Select(row => places[row]))}";

        async Task<bool> HarmsGuardedAsync()
        {
            foreach (var row in guarded)
                if (!await commands.Finds(Search(row)))
                    return true;
            return false;
        }

        async Task OneAsync(DemoRow row, Func<int, Exception> refused)
        {
            Failed = row;
            if (!Deletes(row))
                await commands.Save(row, statements[row]);
            else if (await commands.Delete(row, statements[row]) is var count && count != 1)
                throw refused(count);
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
