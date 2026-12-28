using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HandyDb;

/// <summary>Издание от GitHub. Черновите и пробните издания не се показват.</summary>
internal sealed record Release(
    [property: JsonPropertyName("tag_name")] string? Tag,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("published_at")] DateTimeOffset? Published,
    [property: JsonPropertyName("draft")] bool Draft = false,
    [property: JsonPropertyName("prerelease")] bool Prerelease = false)
{
    public Version? Version => Draft || Prerelease ? null : UpdateCheck.Parse(Tag);
}

/// <summary>
/// Пита GitHub кои са последните издания. Заявката е една и съща за всички и в нея няма нищо за човека, компютъра или връзките му.
/// Нищо не се сваля и не се инсталира.
/// </summary>
internal static class UpdateCheck
{
    /// <summary>Страницата за сваляне. Адресът е постоянен и не се взима от отговора.</summary>
    public static readonly Uri Page = new("https://github.com/NTsvetkov/HandyDB/releases/latest");

    private const string Source = "https://api.github.com/repos/NTsvetkov/HandyDB/releases?per_page=20";
    private static readonly string PathToSaved = AppFolder.File("updates.json");

    private sealed record Saved(DateTimeOffset Checked, Release[] Releases);

    public static Version Current { get; } = Parse(LicensesWindow.Version.Split(' ')[0]) ?? new Version(0, 0, 0);

    /// <summary>Проверката при пускане: най-много веднъж на ден, а през останалото време важи запомненият отговор. Не съобщава за грешки.</summary>
    public static async Task<Release[]> AtStartAsync()
    {
        try
        {
            var saved = Read();
            // Часовникът може да е бил върнат назад.
            if (saved is not null && DateTimeOffset.UtcNow - saved.Checked is { Ticks: >= 0, TotalDays: < 1 })
                return Newer(saved.Releases, Current);
            try
            {
                return await NowAsync();
            }
            catch (HttpRequestException error) when (error.StatusCode is not null)
            {
                // GitHub отговори с отказ. Следващият опит е утре, а дотогава важи старият отговор.
                Save(saved?.Releases ?? []);
                return Newer(saved?.Releases ?? [], Current);
            }
        }
        catch (Exception error) when (IsExpected(error))
        {
            return [];
        }
    }

    /// <summary>Пита веднага и връща по-новите издания, първо най-новото.</summary>
    public static async Task<Release[]> NowAsync()
    {
        using var handler = new HttpClientHandler { UseCookies = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        // GitHub отказва заявки без име на програма.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HandyDb");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        var releases = await client.GetFromJsonAsync<Release[]>(Source) ?? [];
        Save(releases);
        return Newer(releases, Current);
    }

    public static bool IsExpected(Exception error) =>
        error is HttpRequestException or OperationCanceledException or JsonException or IOException or UnauthorizedAccessException;

    public static Release[] Newer(IEnumerable<Release> releases, Version current) =>
        [.. releases.Where(release => release.Version > current).OrderByDescending(release => release.Version)];

    /// <summary>Номер като „v1.2“, „1.2.3“ или „1.2.3+комит“. За друг текст връща null.</summary>
    public static Version? Parse(string? text) =>
        Version.TryParse((text ?? "").TrimStart('v', 'V').Split('+')[0], out var version) ? new Version(version.Major, version.Minor, Math.Max(version.Build, 0)) : null;

    /// <summary>Частта на езика на интерфейса. В изданията тя започва с ред **Български** или **English** и стига до следващия такъв ред.</summary>
    public static string Notes(string? body, bool bulgarian)
    {
        var lines = (body ?? "").ReplaceLineEndings("\n").Split('\n');
        static bool IsTitle(string line) => line.Trim() is ['*', '*', .., '*', '*'] title && title.Length > 4 && !title[2..^2].Contains("**");
        var start = Array.FindIndex(lines, line => line.Trim() == (bulgarian ? "**Български**" : "**English**"));
        if (start >= 0)
            lines = [.. lines.Skip(start + 1).TakeWhile(line => !IsTitle(line))];
        return string.Join('\n', lines.Select(line => (line.StartsWith("- ") ? "• " + line[2..] : line).Replace("**", "").Replace("`", ""))).Trim();
    }

    private static Saved? Read()
    {
        try
        {
            return File.Exists(PathToSaved) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(PathToSaved)) is { Releases: not null } saved ? saved : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Save(Release[] releases)
    {
        try
        {
            AppFolder.Create();
            File.WriteAllText(PathToSaved, JsonSerializer.Serialize(new Saved(DateTimeOffset.UtcNow, releases)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Без запомнен отговор проверката просто ще се повтори при следващото пускане.
        }
    }
}
