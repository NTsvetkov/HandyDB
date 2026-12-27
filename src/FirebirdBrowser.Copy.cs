using System.Data.Common;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using FirebirdSql.Data.FirebirdClient;
using FirebirdSql.Data.Services;

namespace HandyDb;

// Копиране в друга база на Firebird. Командите са същите като в .sql файла, а редовете минават направо.
internal sealed partial class FirebirdBrowser
{
    private const int MaxUtf8 = 32765 / 4;

    private static FirebirdBrowser Same(SqlBrowser from) => from as FirebirdBrowser ?? throw new InvalidOperationException(Tr("Между различни видове бази още не може да се копира."));

    /// <summary>Кодировките, от които се избира, когато базата няма записана.</summary>
    public static readonly (string Code, string Label)[] Charsets = [(Cyrillic, Tr("Windows-1251 (кирилица)")), ("WIN1252", Tr("Windows-1252 (западноевропейски)")), ("WIN1250", Tr("Windows-1250 (централноевропейски)")), ("UTF8", "UTF-8")];

    /// <summary>С каква кодировка се четат текстовете тук, ако при копиране в другата база трябва да се избере. Null, ако няма какво да се избира.</summary>
    public async Task<string?> UnknownCharsetAsync(FirebirdBrowser to) => await FactsAsync() is { Default: "NONE" } here && (await to.FactsAsync()).Default != "NONE" ? here.Charset : null;

    /// <summary>Същата база, но текстовете се четат с друга кодировка.</summary>
    public FirebirdBrowser Reading(string charset) => new(Name, "", 0, "", "", database, charset) { connectionString = connectionString, checkEncryption = checkEncryption };

    public override async Task<CopyPlan> PlanCopyAsync(SqlBrowser from, string schema, IReadOnlyList<string>? names, string target, CancellationToken cancellationToken)
    {
        RequireWrites();
        var source = Same(from);
        if (NameProblem(target) is { } wrong)
            throw new InvalidOperationException(wrong);
        return await source.UseAsync(async (connection, transaction, token) =>
        {
            var dump = await source.DumpAsync(connection, transaction, names, token);
            var here = await source.PlaceAsync(connection, transaction, token);
            return await UseAsync(async (own, reading, inner) => (await PlanCopyAsync(own, reading, dump, dump.Plan(schema, names, source.facts!), here, source, inner)).Plan, token, 0);
        }, cancellationToken, 0, snapshot: true);
    }

    /// <summary>Коя е базата и коя е тази връзка към нея, за да се познае, когато е отворена и от друго място.</summary>
    private sealed record Place(string Server, string Database, DateTime Created, long Attachment, DateTime Since);

    private async Task<Place> PlaceAsync(FbConnection connection, FbTransaction transaction, CancellationToken token)
    {
        var address = new FbConnectionStringBuilder(connectionString);
        return (await ReadAsync(connection, transaction, """
            SELECT TRIM(d.MON$DATABASE_NAME), CAST(d.MON$CREATION_DATE AS TIMESTAMP), CURRENT_CONNECTION, CAST(a.MON$TIMESTAMP AS TIMESTAMP)
            FROM MON$DATABASE d JOIN MON$ATTACHMENTS a ON a.MON$ATTACHMENT_ID = CURRENT_CONNECTION
            """, reader => new Place($"{address.DataSource}:{address.Port}".ToLowerInvariant(), Word(reader, 0), reader.GetDateTime(1), reader.GetInt64(2), reader.GetDateTime(3)), token)).Single();
    }

    private async Task<bool> IsSameAsync(FbConnection connection, FbTransaction transaction, Place other, CancellationToken token)
    {
        var here = await PlaceAsync(connection, transaction, token);
        return here.Database == other.Database && here.Created == other.Created && (here.Server == other.Server ||
            // Друг адрес към същия сървър: връзката на източника се вижда и оттук.
            (await ReadAsync(connection, transaction, "SELECT MON$ATTACHMENT_ID, CAST(MON$TIMESTAMP AS TIMESTAMP) FROM MON$ATTACHMENTS", reader => (reader.GetInt64(0), reader.GetDateTime(1)), token))
                .Contains((other.Attachment, other.Since)));
    }

    private async Task<(CopyPlan Plan, HashSet<Item> There)> PlanCopyAsync(FbConnection connection, FbTransaction transaction, Dump dump, BackupPlan source, Place from, FirebirdBrowser browser, CancellationToken token)
    {
        if (await IsSameAsync(connection, transaction, from, token))
            throw new InvalidOperationException(Tr("Това е същата база, от която копираш."));
        var there = await ExistingAsync(connection, transaction, token);
        Dictionary<string, string> existing = [];
        List<string> blocked = [], notes = [.. dump.Notes];
        foreach (var item in Relations(dump))
            if (there.Contains(item))
                existing[item.Name] = Label(item.Kind, item.Name);
            else if (there.Contains(new(item.Kind == "TABLE" ? "VIEW" : "TABLE", item.Name)))
                blocked.Add(item.Name);
        var (dropped, outside, triggers) = await ReplaceAsync(connection, transaction, Relations(dump).Where(there.Contains), Coming(dump), there, token);
        if (outside.Count > 0)
            notes.Add(Tr($"Наличните не могат да се презапишат всички, защото се ползват от други обекти: {MySqlBrowser.Some(outside)}."));
        if (dropped.Where(item => item.Kind is not ("TABLE" or "VIEW")).Select(item => Label(item.Kind, item.Name)).ToArray() is { Length: > 0 } code)
            notes.Add(Tr($"Ако наличните се презапишат, с тях се презаписва и кодът, който ги ползва: {MySqlBrowser.Some(code)}."));
        if (Coming(dump).Where(item => item.Kind is not ("TABLE" or "VIEW") && there.Contains(item) && !dropped.Contains(item)).Select(item => Label(item.Kind, item.Name)).ToArray() is { Length: > 0 } kept)
            notes.Add(Tr($"Вече ги има там и остават както са: {MySqlBrowser.Some(kept)}."));
        if (OwnCharset(browser.facts!.Default, browser.facts.Charset) is { } charset)
            notes.Add(OtherCharset(browser.facts.Default, charset));
        if (browser.facts.Version > facts!.Version)
            notes.Add(Tr($"Сървърът там е по-стар (Firebird {facts.Version}, а тук е {browser.facts.Version}). Някои типове може да ги няма в него."));
        var own = dump.Triggers.ToHashSet();
        // Прочетеното като UTF-8 остава в UTF-8, а там дългата колона няма как да се създаде.
        var large = browser.facts is { Default: "NONE", Charset: "UTF8" } && facts.Default != "NONE" ? dump.Steps.Where(step => step.Kind == "TABLE" && step.Part == DumpPart.Create && FirebirdFile.LongestText(step.Sql) > MaxUtf8)
            .Select(step => step.Name).Distinct().ToArray() : [];
        return (new CopyPlan(database, false, "", source, existing, blocked, triggers.Where(name => !own.Contains(name)).ToArray(), notes, large.Length == 0 ? null : Tr($"С UTF-8 има твърде дълги текстови колони: {MySqlBrowser.Some(large)}. Firebird допуска до {MaxUtf8:N0} знака в колона. Избери кодировка с един байт на знак."),
            new Encodings(new HashSet<string>(), new Dictionary<string, string>()), 0), there);
    }

    private static IEnumerable<Item> Relations(Dump dump) => dump.Tables.Select(name => new Item("TABLE", name)).Concat(dump.Views.Select(name => new Item("VIEW", name)));

    private static HashSet<Item> Coming(Dump dump) => dump.Steps.Where(step => step.Part == DumpPart.Create && step.Kind != "PACKAGE BODY").Select(step => new Item(step.Kind, step.Name)).ToHashSet();

    public override async Task<CopyResult> CopyAsync(SqlBrowser from, IReadOnlyList<string> names, CopyPlan reviewed, bool withRows, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        RequireWrites();
        var source = Same(from);
        var whole = reviewed.Source.Names is null;
        ExceptionDispatchInfo? failed = null;
        try
        {
            return await source.UseAsync(async (connection, transaction, token) =>
            {
                try
                {
                    var dump = await source.DumpAsync(connection, transaction, whole ? null : names, token, whole ? reviewed.Names.Except(names).ToHashSet() : null);
                    var here = await source.PlaceAsync(connection, transaction, token);
                    List<string> warnings = [];
                    long rows = 0;
                    Filler? done = null;
                    await FillAsync(Tr("Копирането"), async (own, writing, inner) =>
                    {
                        var (plan, there) = await PlanCopyAsync(own, writing, dump, dump.Plan(reviewed.Source.Schema, names, source.facts!), here, source, inner);
                        if (plan.Blocked.Count > 0 || !plan.Names.Order().SequenceEqual(names.Order()) || !plan.Existing.Keys.Order().SequenceEqual(reviewed.Existing.Keys.Where(names.Contains).Order()) ||
                            plan.Lost.Except(reviewed.Lost).Any())
                            throw new InvalidOperationException(Tr("Нещо е променено след прегледа. Натисни „Провери“ и опитай отново."));
                        var (dropped, outside, _) = await ReplaceAsync(own, writing, Relations(dump).Where(there.Contains), Coming(dump), there, inner);
                        if (outside.Count > 0)
                            throw new InvalidOperationException(Tr($"Наличните не могат да се презапишат, защото се ползват от други обекти: {MySqlBrowser.Some(outside)}."));
                        // Наличният код, който не ползва презаписаните таблици, остава.
                        dump.Steps.RemoveAll(step => step.Kind is "PROCEDURE" or "FUNCTION" or "PACKAGE" or "PACKAGE BODY" &&
                            new Item(step.Kind == "PACKAGE BODY" ? "PACKAGE" : step.Kind, step.Name) is var item && there.Contains(item) && !dropped.Contains(item));
                        if (!withRows)
                            dump.Steps.RemoveAll(step => step.Part == DumpPart.Rows || step.Kind == "NUMBER");
                        return done = new Filler(this, own, writing, there, dropped, dropped.Count > 0, warnings, OwnCharset(source.facts!.Default, source.facts.Charset), inner);
                    }, async (filler, inner) => rows = await PlayAsync(dump, step =>
                    {
                        filler.Place = Tr($"Грешка при {step.Name}");
                        return filler.RunAsync(FirebirdFile.Read(new SqlFileStatement(step.Sql, 0, true)), step.Sql);
                    }, async (table, report) =>
                    {
                        long count = 0;
                        await ReadRowsAsync(connection, transaction, table, async values =>
                        {
                            List<object> large = [];
                            var text = values.Index().Select(item =>
                            {
                                if (!table.Blobs.Contains(item.Index) || item.Item.Large is not { } value)
                                    return item.Item.Literal;
                                large.Add(value);
                                return $"@p{large.Count - 1}";
                            }).ToArray();
                            // Байтовете не са текст в избраната кодировка и копието би било повредено.
                            if (source.facts!.Default == "NONE" && (text.Any(value => value.Contains('\uFFFD')) || large.OfType<string>().Any(value => value.Contains('\uFFFD'))))
                                throw new InvalidOperationException(Tr($"Грешка в {table.Name}, ред {count + 1:N0}: текстът не е в избраната кодировка ({source.facts.Charset}). Избери друга"));
                            await filler.InsertAsync(table.Insert + string.Join(", ", text) + ")", large, Tr($"Грешка в {table.Name}, ред {count + 1:N0}"));
                            report(++count);
                        }, inner);
                        return count;
                    }, progress, inner), token);
                    return new CopyResult(dump.Tables.Count, rows, done!.Views, done.Triggers, done.Routines, warnings);
                }
                catch (Exception error)
                {
                    failed = ExceptionDispatchInfo.Capture(error);
                    throw;
                }
            }, cancellationToken, 0, snapshot: true);
        }
        // Какво е станало с получателя се знае само от първата грешка.
        catch (Exception) when (failed?.SourceException is InvalidOperationException or OperationCanceledException)
        {
            failed.Throw();
            throw;
        }
    }

    /// <summary>Пътят за дублиране, който се предлага: до самата база, както я знае сървърът.</summary>
    public async Task<string> DuplicatePathAsync(CancellationToken cancellationToken)
    {
        var path = (await ReadAsync("SELECT MON$DATABASE_NAME FROM MON$DATABASE", reader => Word(reader, 0), cancellationToken)).Single();
        return path.LastIndexOf('.') is var dot && dot > path.LastIndexOfAny(['/', '\\']) ? $"{path[..dot]}-copy{path[dot..]}" : path + "-copy.fdb";
    }

    /// <summary>Точно копие на цялата база в нов файл на същия сървър. Сървърът сам я чете и записва, а данните минават оттук.</summary>
    public Task DuplicateAsync(string target, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        RequireWrites();
        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            var token = linked.Token;
            var other = new FbConnectionStringBuilder(connectionString) { Database = target }.ConnectionString;
            if (await OpensAsync(other, token))
                throw new InvalidOperationException(Tr($"На сървъра вече има база {target}. Избери друго име."));
            // Малък запас, за да не се трупа цялата база в паметта, ако записът изостава.
            var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 4 << 20, resumeWriterThreshold: 2 << 20));
            using var ending = CancellationTokenSource.CreateLinkedTokenSource(token);
            Exception? first = null;
            async Task PartAsync(Func<Task> work, Action<Exception?> close)
            {
                try
                {
                    await work();
                    close(null);
                }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref first, error, null);
                    close(error);
                    await ending.CancelAsync();
                }
            }
            await using var output = new CountingStream(pipe.Writer.AsStream(leaveOpen: true), bytes => progress.Report(new(Tr($"Прехвърлени {Size(bytes)}…"), 0)));
            await Task.WhenAll(
                Task.Run(() => PartAsync(() => new FbStreamingBackup(connectionString) { OutputStream = output, Options = FbBackupFlags.NoGarbageCollect }.ExecuteAsync(ending.Token), error => pipe.Writer.Complete(error)), CancellationToken.None),
                Task.Run(() => PartAsync(() => new FbStreamingRestore(other) { InputStream = pipe.Reader.AsStream(leaveOpen: true), Options = FbRestoreFlags.Create }.ExecuteAsync(ending.Token), error => pipe.Reader.Complete(error)), CancellationToken.None));
            if (first is null)
            {
                // Грешките при връщането сървърът ги пише само в дневника си, затова се проверява дали базата се отваря.
                if (!await OpensAsync(other, token))
                    throw new InvalidOperationException(Tr($"Копието {target} не може да се отвори. Провери го на сървъра."));
                return;
            }
            var left = Tr($"Ако на сървъра е останал непълен файл {target}, изтрий го там.");
            if (token.IsCancellationRequested)
                throw new OperationCanceledException(Tr($"Прекъснато. {left}"), first, token);
            throw new InvalidOperationException(Tr($"Базата не е дублирана. {(first is FbException error ? Explain(error) : first.Message).TrimEnd('.')}. {left}"), first);
        }, CancellationToken.None);
    }

    private static async Task<bool> OpensAsync(string address, CancellationToken token)
    {
        try
        {
            await using var connection = new FbConnection(address);
            await connection.OpenAsync(token);
            return true;
        }
        catch (FbException) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Брои байтовете, които минават.</summary>
    private sealed class CountingStream(Stream inner, Action<long> report) : Stream
    {
        private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        private long total;

        private void Count(int bytes)
        {
            total += bytes;
            if (clock.ElapsedMilliseconds <= 200)
                return;
            report(total);
            clock.Restart();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Count(count);
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            Count(buffer.Length);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => total;
        public override long Position { get => total; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
