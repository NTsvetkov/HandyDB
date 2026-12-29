using System.Data.Common;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HandyDb;

/// <summary>
/// Как се проверява сертификатът на сървъра при MySQL, MariaDB и PostgreSQL. По подразбиране към друг компютър се минава само с шифрована връзка
/// и напълно проверен сертификат, а на този компютър се шифрова, ако сървърът може.
/// </summary>
/// <param name="Trust">Сертификатът се приема без проверка. Другите две настройки тогава не важат.</param>
/// <param name="AnyName">Проверява се издателят, но не и името на сървъра.</param>
/// <param name="CaFile">PEM файл с издателите, на които се вярва вместо на познатите на системата. С него се проверява и сървър на този компютър, например през тунел.</param>
/// <param name="Off">Връзка без SSL. Останалите настройки тогава не важат.</param>
internal sealed record ServerCertificate(bool Trust = false, bool AnyName = false, string CaFile = "", bool Off = false)
{
    public static readonly ServerCertificate Default = new();

    public static ServerCertificate Of(ConnectionProfile profile) => new(profile.TrustCertificate, profile.AnyCertificateName, profile.CaFile, profile.WithoutSsl);

    public bool HasCa => !Off && !Trust && CaFile.Length > 0;

    /// <summary>Без изричен избор сървърът на този компютър не се проверява.</summary>
    public bool Unchecked(string host) => !HasCa && IsLocal(host);

    public static bool IsLocal(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);

    /// <summary>Чете издателите още преди свързването, за да е ясна грешката.</summary>
    public X509Certificate2Collection ReadCa()
    {
        var found = new X509Certificate2Collection();
        try
        {
            found.ImportFromPemFile(CaFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException(Tr($"CA файлът не може да се прочете: {error.Message}"), error);
        }
        return found.Count > 0 ? found : throw new InvalidOperationException(
            Tr("В CA файла няма сертификат в текстов вид (PEM). Такъв файл съдържа ред „-----BEGIN CERTIFICATE-----“."));
    }

    /// <summary>
    /// Проверява цялата верига до издателите във файла. Самият MySqlConnector с SslCa сравнява само края на веригата
    /// и приема и сертификат, който издателят не е подписал.
    /// </summary>
    public RemoteCertificateValidationCallback CheckAgainst(X509Certificate2Collection issuers) => (_, certificate, chain, errors) =>
    {
        if (certificate is null || chain is null || !AnyName && errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            return false;
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(issuers);
        chain.ChainPolicy.ExtraStore.AddRange(issuers);
        using var own = certificate as X509Certificate2 is null ? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()) : null;
        return chain.Build(own ?? (X509Certificate2)certificate);
    };

    /// <summary>Какво показва успешният тест. За сървър на този компютър няма какво да се добави.</summary>
    public static string Tested(ConnectionProfile profile)
    {
        var certificate = Of(profile);
        if (profile.Kind == DatabaseKind.SqlServer ? SqlServerBrowser.IsLocal(profile.Host)
            : profile.Kind is not (DatabaseKind.MySql or DatabaseKind.PostgreSql) || certificate.Unchecked(profile.Host))
            return Tr("Връзката работи.");
        if (certificate.Off)
            return Tr("Връзката работи, но без SSL. Паролата и данните минават по мрежата открито.");
        return certificate.Trust ? Tr("Връзката работи. Шифрована е, но сертификатът на сървъра не е проверен.")
            : certificate.AnyName ? Tr("Връзката работи. Шифрована е и издателят на сертификата е проверен, но не и името.")
            : Tr("Връзката работи. Шифрована е и сървърът е проверен.");
    }

    /// <summary>Защо връзката не е отворена. Драйверите за MySQL и PostgreSQL казват само, че шифроването не е успяло.</summary>
    public static string Reason(Exception error, string host) =>
        error is MySqlConnector.MySqlException or Npgsql.NpgsqlException && error.InnerException is AuthenticationException
            ? Tr($"Сертификатът на сървъра не е приет. Издателят му не е познат, изтекъл е или е за друго име, а не за „{host}“. " +
                $"В настройките на връзката избери CA файла на сървъра. Ако само името е друго, отметни „Не проверявай името в сертификата“. ({error.InnerException.Message})")
            : WithoutSupport(error) ? Tr("Сървърът не поддържа SSL, а към друг компютър се минава само с него. Паролата не е изпратена. Ако мрежата е позната, отметни „Връзка без SSL“ в настройките на връзката.")
            : error.Message;

    // Драйверите нямат свой код за този отговор на сървъра.
    private static bool WithoutSupport(Exception error) => error switch
    {
        Npgsql.NpgsqlException => error.Message.Contains("No SSL enabled connection", StringComparison.OrdinalIgnoreCase),
        MySqlConnector.MySqlException => error.Message.Contains("does not support SSL", StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}
