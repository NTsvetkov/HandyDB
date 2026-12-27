using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HandyDb;

/// <summary>
/// Езикът на интерфейса. Текстовете в кода са на български и служат за ключ към английските в languages/en.json.
/// Преводите на другите езици са от английски, за да не иска никой да знае български.
/// </summary>
internal static class Lang
{
    public const string Bulgarian = "bg", English = "en";
    private const string Extension = ".json", Resource = "HandyDb.languages.", NameKey = "@name";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    private static IReadOnlyDictionary<string, string>? english, translated;

    /// <summary>Папката, в която всеки може да сложи свой превод.</summary>
    public static string Folder => AppFolder.File("languages");

    public static void Load(string code)
    {
        english = translated = null;
        if (code == Bulgarian)
            return;
        english = Read(code: English);
        if (code != English)
            translated = Read(code);
    }

    /// <summary>Езикът при първо пускане.</summary>
    public static string OfSystem => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == Bulgarian ? Bulgarian : English;

    /// <summary>Български, английски и всички преводи, вградени или в папката.</summary>
    public static IReadOnlyList<(string Code, string Name)> All()
    {
        var codes = Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(name => name.StartsWith(Resource, StringComparison.Ordinal))
            .Select(name => name[Resource.Length..^Extension.Length]).ToList();
        try
        {
            if (Directory.Exists(Folder))
                codes.AddRange(Directory.GetFiles(Folder, "*" + Extension).Select(path => Path.GetFileNameWithoutExtension(path)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return [(Bulgarian, "Български"), (English, "English"), .. codes.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(code => !code.Equals(Bulgarian, StringComparison.OrdinalIgnoreCase) && !code.Equals(English, StringComparison.OrdinalIgnoreCase))
            .Select(code => (code, NameOf(code))).OrderBy(item => item.Item2, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>Създава файла за превод или добавя в него новите текстове, като пази вече преведените.</summary>
    public static string Prepare(string code)
    {
        var path = Path.Combine(Folder, code + Extension);
        var known = Embedded(code) ?? [];
        // Повреден файл не се презаписва, а грешката стига до човека.
        if (File.Exists(path))
            foreach (var (key, value) in Parse(File.ReadAllText(path)))
                if (value.Length > 0)
                    known[key] = value;
        var name = known.GetValueOrDefault(NameKey);
        var texts = new Dictionary<string, string> { [NameKey] = string.IsNullOrEmpty(name) ? NativeName(code) : name };
        foreach (var text in Embedded(English)!.Values)
            texts[text] = known.GetValueOrDefault(text, "");
        AppFolder.Create();
        Directory.CreateDirectory(Folder);
        File.WriteAllText(path, JsonSerializer.Serialize(texts, Json));
        return path;
    }

    /// <summary>Дали кодът е на истински език, например de или pt-BR.</summary>
    public static bool IsCode(string code) => CultureInfo.GetCultures(CultureTypes.AllCultures)
        .Any(culture => culture.Name.Length > 0 && culture.Name.Equals(code, StringComparison.OrdinalIgnoreCase));

    private static string NativeName(string code)
    {
        try
        {
            var name = CultureInfo.GetCultureInfo(code).NativeName;
            return name.Length > 0 ? char.ToUpper(name[0], CultureInfo.InvariantCulture) + name[1..] : code;
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }

    private static string NameOf(string code) => Read(code).GetValueOrDefault(NameKey) is { Length: > 0 } name ? name : NativeName(code);

    private static Dictionary<string, string> Read(string code)
    {
        var texts = Embedded(code) ?? [];
        if (code == English)
            return texts;
        try
        {
            var path = Path.Combine(Folder, code + Extension);
            if (File.Exists(path))
                foreach (var (key, value) in Parse(File.ReadAllText(path)))
                    if (!string.IsNullOrWhiteSpace(value))
                        texts[key] = value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return texts;
    }

    private static Dictionary<string, string>? Embedded(string code)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource + code + Extension);
        return stream is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(stream, Json);
    }

    private static Dictionary<string, string> Parse(string json) => JsonSerializer.Deserialize<Dictionary<string, string>>(json, Json) ?? [];

    public static string Text(string text) => english is null ? text : Find(text, null) ?? text;

    public static string Text(ref LangText text)
    {
        var (format, values) = text.Take();
        return (english is null ? null : Find(format, values)) ?? string.Format(CultureInfo.CurrentCulture, format, values);
    }


    /// <summary>Интервалите и новите редове в краищата не са част от превода, за да не се губят в него.</summary>
    private static string? Find(string text, object?[]? values)
    {
        var key = text.Trim();
        if (key.Length == 0 || !english!.TryGetValue(key, out var found))
            return null;
        var start = text.IndexOf(key, StringComparison.Ordinal);
        string Whole(string middle) => text[..start] + middle + text[(start + key.Length)..];
        if (translated?.GetValueOrDefault(found) is { } own)
            try
            {
                return values is null ? Whole(own) : string.Format(CultureInfo.CurrentCulture, Whole(own), values);
            }
            catch (FormatException)
            {
                // Сгрешени скоби в превода. Остава английският текст.
            }
        return values is null ? Whole(found) : string.Format(CultureInfo.CurrentCulture, Whole(found), values);
    }
}

/// <summary>Пази отделно текста и стойностите от $"…", за да могат да се разменят в превода.</summary>
[InterpolatedStringHandler]
internal ref struct LangText(int literalLength, int formattedCount)
{
    private readonly StringBuilder format = new(literalLength + formattedCount * 3);
    private readonly List<object?> values = new(formattedCount);

    public readonly void AppendLiteral(string text) => format.Append(text.Replace("{", "{{").Replace("}", "}}"));

    public readonly void AppendFormatted<T>(T value, int alignment = 0, string? format = null)
    {
        this.format.Append('{').Append(values.Count);
        if (alignment != 0)
            this.format.Append(',').Append(alignment);
        if (format is not null)
            this.format.Append(':').Append(format);
        this.format.Append('}');
        values.Add(value);
    }

    public readonly void AppendFormatted<T>(T value, string? format) => AppendFormatted(value, 0, format);

    public readonly void AppendFormatted(ReadOnlySpan<char> value) => AppendFormatted(value.ToString());

    public readonly (string Format, object?[] Values) Take() => (format.ToString(), values.ToArray());
}

/// <summary>Достъпни са навсякъде без името на класа.</summary>
internal static class Translation
{
    public static string Tr(string text) => Lang.Text(text);

    public static string Tr(ref LangText text) => Lang.Text(ref text);

    /// <summary>Преведен текст като низ в SQL заявка за PostgreSQL или SQL Server.</summary>
    public static string TrSql(string text) => "'" + Tr(text).Replace("'", "''") + "'";
}
