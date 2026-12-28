using System.Text;

namespace HandyDb;

/// <summary>SQL текст, отворен от файл. Помни кодировката и вида му на диска при последното четене или запис.</summary>
internal sealed class SqlTextFile
{
    // По-големите файлове са копия на бази и се изпълняват от „Върни от .sql файл…“, без да се показват.
    private const long MaxLength = 5L << 20;

    private readonly Encoding encoding;
    private readonly (long Length, DateTime Written) stamp;

    static SqlTextFile() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private SqlTextFile(string path, string text, Encoding encoding) =>
        (Path, Text, this.encoding, stamp) = (path, text, encoding, Stamp(path));

    public string Path { get; }
    public string Text { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string EncodingName => encoding.CodePage switch { 65001 => "UTF-8", 1251 => "Windows-1251", _ => "UTF-16" };

    /// <summary>Друга програма е променила или изтрила файла.</summary>
    public bool ChangedOnDisk => Stamp(Path) != stamp;

    public bool Is(string path) => string.Equals(Path, System.IO.Path.GetFullPath(path),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static (long, DateTime) Stamp(string path) => new FileInfo(path) is { Exists: true } file ? (file.Length, file.LastWriteTimeUtc) : default;

    public static SqlTextFile Read(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (new FileInfo(path).Length > MaxLength)
            throw new InvalidOperationException(Tr("Файлът е над 5 MB. Такъв се изпълнява от менюто на базата с „Върни от .sql файл…“."));
        var (text, encoding) = Decode(File.ReadAllBytes(path));
        return new(path, text, encoding);
    }

    /// <summary>Познава кодировката по началото на файла, а без означение приема UTF-8 и после Windows-1251.</summary>
    public static (string Text, Encoding Encoding) Decode(byte[] bytes)
    {
        foreach (var marked in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
            if (bytes.AsSpan().StartsWith(marked.Preamble))
                return Checked(marked.GetString(bytes, marked.Preamble.Length, bytes.Length - marked.Preamble.Length), marked);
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
    }

    /// <summary>Записва първо във временен файл, за да не остане половин текст на мястото на стария.</summary>
    /// <param name="previous">Отвореният досега файл. От него идва кодировката.</param>
    public static SqlTextFile Write(string path, string text, SqlTextFile? previous)
    {
        path = System.IO.Path.GetFullPath(path);
        var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        var (bytes, encoding) = Encode(text, previous?.encoding ?? new UTF8Encoding(false));
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (!OperatingSystem.IsWindows() && File.Exists(target))
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(target));
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return new(path, text, encoding);
    }
}
