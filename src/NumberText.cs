using System.Globalization;

namespace HandyDb;

internal enum DecimalSign { System, Point, Comma }

// В паметта и към базата числата винаги са с точка. Избраният знак важи за показване, копиране и въвеждане.
internal static class NumberText
{
    private const NumberStyles InputStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint |
        NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    public static string Separator => For(AppSettings.Current.DecimalSign);

    public static string For(DecimalSign sign) => sign switch
    {
        DecimalSign.Point => ".",
        DecimalSign.Comma => ",",
        _ => CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator
    };

    public static string? Display(string? value) =>
        value is not null && Separator != "." && IsNumber(value) ? value.Replace(".", Separator) : value;

    // Точката се приема винаги. Текст с двата знака остава непроменен и се отхвърля при запис.
    public static string Normalize(string text, string? separator = null)
    {
        separator ??= Separator;
        if (separator == "." || text.Contains('.'))
            return text;
        var normalized = text.Replace(separator, ".");
        return IsNumber(normalized) ? normalized : text;
    }

    public static bool TryParse(string text, out decimal number)
    {
        var normalized = Normalize(text).Trim();
        if (!decimal.TryParse(normalized, InputStyle, CultureInfo.InvariantCulture, out number))
            return false;
        // TryParse закръгля излишните цифри и пак връща true. В ключ, условие или стойност не бива да се губи дори една.
        var point = normalized.IndexOf('.');
        return point < 0 || normalized.AsSpan(point + 1).TrimEnd('0').Length <= number.Scale;
    }

    private static bool IsNumber(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
}
