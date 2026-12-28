namespace HandyDb.Tests;

public sealed class UpdateCheckTests
{
    [Fact]
    public void OnlyNewerPublishedReleasesAreShown()
    {
        Release[] releases = [Of("v1.0.0"), Of("v1.2"), Of("v1.10.0"), Of("v2.0.0", prerelease: true), Of("v3.0.0-beta"), Of("нещо друго")];

        Assert.Equal(["v1.10.0", "v1.2"], UpdateCheck.Newer(releases, UpdateCheck.Parse("1.0.0+286269a")!).Select(release => release.Tag));
        Assert.Empty(UpdateCheck.Newer(releases, new Version(1, 10, 0)));

        static Release Of(string tag, bool prerelease = false) => new(tag, "", null, Prerelease: prerelease);
    }

    [Fact]
    public void NotesAreInTheLanguageOfTheInterface()
    {
        const string body = "Увод\r\n\r\n**Български**\r\n\r\n- Едно **важно** и `.sql`\r\n\r\n**English**\r\n\r\n- One\r\n\r\n**SHA-256**\r\n\r\nabc";

        Assert.Equal("• Едно важно и .sql", UpdateCheck.Notes(body, bulgarian: true));
        Assert.Equal("• One", UpdateCheck.Notes(body, bulgarian: false));
        Assert.Equal("Само текст", UpdateCheck.Notes("Само текст", bulgarian: true));
    }
}
