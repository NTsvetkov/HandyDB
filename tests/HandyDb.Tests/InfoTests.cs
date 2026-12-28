using Xunit.Abstractions;

namespace HandyDb.Tests;

/// <summary>Информацията за база, схема, таблица и изглед при всеки вид база.</summary>
// Един след друг: сменят структурата в една и съща база на SQL Server и иначе се заключват взаимно.
[Collection("SQL Server")]
public sealed class InfoTests(ITestOutputHelper output)
{
    [Theory]
    [Trait("Category", "Database")]
    [InlineData("mariadb", "Колация")]
    [InlineData("mysql", "Колация")]
    [InlineData("postgres", "Собственик")]
    [InlineData("sqlserver", "Колация")]
    [InlineData("sqlite", "Особености")]
    [InlineData("firebird", "Собственик")]
    [InlineData("firebird25", "Собственик")]
    public async Task Describes_databases_and_tables(string kind, string own)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var (browser, schema) = await RoutineTests.OpenAsync(kind);
        async Task Run(string sql) => Assert.False((await browser.ExecuteAsync(schema, SqlScript.Plan(sql, browser.Dialect), new Progress<SqlStepResult>(), default)).Failed);
        string Name(string name) => kind.StartsWith("firebird", StringComparison.Ordinal) ? name.ToUpperInvariant() : name;
        void Show(string title, IEnumerable<InfoLine> lines) => output.WriteLine($"== {title}\n" + string.Join('\n', lines.Select(line => $"{line.Label}: {line.Value}")));

        await Run("CREATE TABLE info_rows (id INT NOT NULL PRIMARY KEY, code VARCHAR(10) UNIQUE)" + (kind == "sqlite" ? " WITHOUT ROWID" : ""));
        try
        {
            await Run("CREATE VIEW info_view AS SELECT id FROM info_rows");
            await Run("INSERT INTO info_rows VALUES (1, 'a')");
            var table = await browser.InfoAsync(new SqlTable(browser, schema, Name("info_rows")), default);
            Show($"{table.Kind} {table.Rows} {table.Approximate}", table.Lines);
            Assert.False(table.View);
            Assert.Contains(table.Lines, line => line.Label == own);
            Assert.Contains(table.Lines, line => line.Label == "Първичен ключ" && line.Value == Name("id"));
            Assert.Contains(table.Lines, line => line.Label == "Други индекси" && line.Value == "1");

            var view = await browser.InfoAsync(new SqlTable(browser, schema, Name("info_view")), default);
            Show(view.Kind, view.Lines);
            Assert.True(view.View);
            Assert.Contains(view.Lines, line => line.Label == "Колони" && line.Value == "1");

            foreach (var place in kind is "postgres" or "sqlserver" ? new[] { schema, null } : [schema])
            {
                var lines = await browser.InfoAsync(place, default);
                Show(place ?? "(база)", lines);
                Assert.Contains(lines, line => line.Label == "Кодировка");
                Assert.Contains(lines, line => line.Label == "Таблици");
            }
        }
        finally
        {
            await Run("DROP VIEW info_view");
            await Run("DROP TABLE info_rows");
            browser.Connection.Disconnect();
        }
    }
}
