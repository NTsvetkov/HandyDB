using System.Text.Json;
using System.Text.Json.Serialization;

namespace HandyDb;

[JsonConverter(typeof(JsonStringEnumConverter<DatabaseKind>))]
internal enum DatabaseKind { MySql, PostgreSql, Sqlite, SqlServer, Firebird, Access }

/// <param name="Database">Базата, през която се влиза в PostgreSQL, или пътят до файла в SQLite, Access и Firebird. В SQL Server е по избор, а в MySQL не е нужна.</param>
/// <param name="TrustCertificate">SQL Server, MySQL и PostgreSQL: сертификатът на сървъра се приема без проверка.</param>
/// <param name="Charset">Firebird: кодировката на връзката. Празно е според базата.</param>
/// <param name="AllowUnencrypted">Firebird: към друг компютър се допуска и връзка без шифроване.</param>
/// <param name="AnyCertificateName">MySQL и PostgreSQL: името в сертификата не се проверява.</param>
/// <param name="CaFile">MySQL и PostgreSQL: файл с издателя на сертификата. Празно е според системата.</param>
/// <param name="WithoutSsl">MySQL и PostgreSQL: връзката изобщо не се шифрова.</param>
internal sealed record ConnectionProfile(Guid Id, string Name, string Host, uint Port, string User,
    bool AllowWrites = false, DatabaseKind Kind = DatabaseKind.MySql, string Database = "", bool TrustCertificate = false, string Charset = "", bool AllowUnencrypted = false,
    bool AnyCertificateName = false, string CaFile = "", bool WithoutSsl = false)
{
    /// <summary>Файлът няма парола, а без потребител в SQL Server се влиза с профила в Windows.</summary>
    [JsonIgnore]
    public bool HasPassword => Kind != DatabaseKind.Sqlite && !(Kind == DatabaseKind.SqlServer && User.Length == 0);
}

internal static class ProfileStore
{
    private static readonly string PathToProfiles = AppFolder.File("connections.json");

    public static ConnectionProfile[] Read()
    {
        if (!File.Exists(PathToProfiles))
            return [];

        using var stream = File.OpenRead(PathToProfiles);
        return JsonSerializer.Deserialize<ConnectionProfile[]>(stream) ?? [];
    }

    /// <summary>При заето име добавя (1), (2) и така нататък.</summary>
    public static string UniqueName(string name, IEnumerable<string> taken)
    {
        var names = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unique = name;
        for (var number = 1; names.Contains(unique); number++)
            unique = $"{name} ({number})";
        return unique;
    }

    public static void Save(ConnectionProfile[] profiles)
    {
        AppFolder.Create();
        var temporary = PathToProfiles + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, PathToProfiles, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
