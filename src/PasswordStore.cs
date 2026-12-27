using System.ComponentModel;

namespace HandyDb;

/// <summary>Запомнените пароли в хранилището на системата. Грешките са <see cref="InvalidOperationException"/> или <see cref="Win32Exception"/>.</summary>
internal static class PasswordStore
{
    /// <summary>Как се казва хранилището в съобщенията.</summary>
    public static string Name => OperatingSystem.IsWindows() ? "Windows" : Tr("Ключодържателят на системата");

    // Под Linux системата може да поиска парола за ключодържателя и чакането не бива да спира прозореца.
    public static Task<string?> ReadAsync(Guid id) =>
        OperatingSystem.IsWindows() ? Task.FromResult(WindowsPasswordStore.Read(id)) : Task.Run(() => LinuxPasswordStore.Read(id));

    public static Task WriteAsync(Guid id, string password)
    {
        if (!OperatingSystem.IsWindows())
            return Task.Run(() => LinuxPasswordStore.Write(id, password));
        WindowsPasswordStore.Write(id, password);
        return Task.CompletedTask;
    }

    public static Task DeleteAsync(Guid id)
    {
        if (!OperatingSystem.IsWindows())
            return Task.Run(() => LinuxPasswordStore.Delete(id));
        WindowsPasswordStore.Delete(id);
        return Task.CompletedTask;
    }
}
