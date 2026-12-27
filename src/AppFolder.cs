namespace HandyDb;

/// <summary>Папката с връзките, настройките и историята: %LOCALAPPDATA%\HandyDb или ~/.local/share/HandyDb.</summary>
internal static class AppFolder
{
    // Под Linux папката може още да я няма, а без DoNotVerify пътят ѝ тогава е празен.
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "HandyDb");

    public static string File(string name) => Path.Combine(Folder, name);

    public static void Create()
    {
        // Историята може да съдържа данни от заявките, затова другите потребители на компютъра нямат достъп.
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(Folder);
        else
            Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
