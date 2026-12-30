using System.Security.Cryptography;
using System.Text;

namespace HandyDb;

/// <summary>SQL текст, отворен от файл. Помни кодировката и вида му на диска при последното четене или запис.</summary>
internal sealed class SqlTextFile
{
    // По-големите файлове са копия на бази и се изпълняват от „Върни от .sql файл…“, без да се показват.
    private const long MaxLength = 5L << 20;

    private readonly Encoding encoding;

    static SqlTextFile() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private SqlTextFile(string path, string text, Encoding encoding, byte[] bytes) =>
        (Path, Text, this.encoding, Print) = (path, text, encoding, Hash(bytes));

    public string Path { get; }
    public string Text { get; }
    /// <summary>Отпечатък на прочетените или записаните байтове.</summary>
    public string Print { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string EncodingName => encoding.CodePage switch { 65001 => "UTF-8", 1251 => "Windows-1251", _ => "UTF-16" };

    /// <summary>Друга програма е променила или изтрила файла.</summary>
    public bool ChangedOnDisk => PrintOf(Path) != Print;

    public bool Is(string path) => string.Equals(Path, System.IO.Path.GetFullPath(path),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>Отпечатък на това, което е на диска в момента. Null, ако файла го няма.</summary>
    public static string? PrintOf(string path)
    {
        try
        {
            // Толкова голям файл не е отварян тук, затова е достатъчно да се различава от предишния.
            return new FileInfo(path) is { Exists: true, Length: > MaxLength } large ? $"{large.Length} {large.LastWriteTimeUtc.Ticks}" : Hash(File.ReadAllBytes(path));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public static SqlTextFile Read(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (new FileInfo(path).Length > MaxLength)
            throw new InvalidOperationException(Tr("Файлът е над 5 MB. Такъв се изпълнява от менюто на базата с „Върни от .sql файл…“."));
        var bytes = File.ReadAllBytes(path);
        var (text, encoding) = Decode(bytes);
        return new(path, text, encoding, bytes);
    }

    /// <summary>Познава кодировката по началото на файла, а без означение приема UTF-8 и после Windows-1251.</summary>
    public static (string Text, Encoding Encoding) Decode(byte[] bytes)
    {
        // При означена кодировка повредените байтове не бива да се заменят с U+FFFD и после да се запишат.
        foreach (var marked in new Encoding[] { new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true) })
            if (bytes.AsSpan().StartsWith(marked.Preamble))
            {
                try
                {
                    return Checked(marked.GetString(bytes, marked.Preamble.Length, bytes.Length - marked.Preamble.Length), marked);
                }
                catch (DecoderFallbackException error)
                {
                    throw new InvalidOperationException(Tr("Текстът не съответства на означената кодировка на файла."), error);
                }
            }
        try
        {
            return Checked(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes), new UTF8Encoding(false));
        }
        catch (DecoderFallbackException)
        {
            var cyrillic = Encoding.GetEncoding(1251);
            return Checked(cyrillic.GetString(bytes), cyrillic);
        }
    }

    private static (string, Encoding) Checked(string text, Encoding encoding) => text.Contains('\0')
        ? throw new InvalidOperationException(Tr("Файлът не е текстов.")) : (text, encoding);

    /// <summary>Байтовете за запис. Ако текстът има знаци извън старата кодировка, минава на UTF-8.</summary>
    public static (byte[] Bytes, Encoding Encoding) Encode(string text, Encoding encoding)
    {
        Checked(text, encoding);
        try
        {
            var strict = (Encoding)encoding.Clone();
            strict.EncoderFallback = EncoderFallback.ExceptionFallback;
            return ([.. encoding.Preamble, .. strict.GetBytes(text)], encoding);
        }
        catch (EncoderFallbackException) when (encoding.CodePage == 1251)
        {
            return Encode(text, new UTF8Encoding(false));
        }
        catch (EncoderFallbackException error)
        {
            throw new InvalidOperationException(Tr("Текстът съдържа невалиден знак и не може да бъде записан."), error);
        }
    }

    /// <summary>Записва първо във временен файл, за да не остане половин текст на мястото на стария.</summary>
    /// <param name="previous">Отвореният досега файл. От него идва кодировката.</param>
    /// <param name="checkVersion">Записва само ако на диска още е версията с отпечатък <paramref name="replaced"/>, приета от човека.</param>
    public static SqlTextFile Write(string path, string text, SqlTextFile? previous, bool checkVersion = false, string? replaced = null)
    {
        path = System.IO.Path.GetFullPath(path);
        // При „Запиши като“ файлът може още да не съществува.
        var target = new FileInfo(path).LinkTarget is null
            ? path : File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        var (bytes, encoding) = Encode(text, previous?.encoding ?? new UTF8Encoding(false));
        if (bytes.Length > MaxLength)
            throw new InvalidOperationException(Tr("Текстът е над 5 MB, а толкова е най-много за SQL таба. Раздели го на няколко файла."));
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (!OperatingSystem.IsWindows() && File.Exists(target))
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(target));
            if (checkVersion && PrintOf(target) != replaced)
                throw new InvalidOperationException(Tr("Друга програма току-що го промени. Запиши пак, за да избереш коя версия да остане."));
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return new(path, text, encoding, bytes);
    }
}
