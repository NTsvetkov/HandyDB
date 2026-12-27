namespace HandyDb.Tests;

public sealed class CellPickerTests
{
    [Theory]
    [InlineData("CHECK (status IN ('нов', 'пла''тен'))", "нов|пла'тен")]
    [InlineData("CONSTRAINT ok CHECK (\"status\" IS NULL OR status in (N'а', N'б'))", "а|б")]
    [InlineData("([status]=N'б' OR [status]=N'а')", "б|а")]
    [InlineData("([status]=(2) OR [status]=(-1))", "2|-1")]
    [InlineData("CHECK (((status)::text = ANY ((ARRAY['а'::character varying, 'б'::character varying(20)])::text[])))", "а|б")]
    [InlineData("CHECK ((status = 'а'::text))", "а")]
    [InlineData("CHECK (status NOT IN ('а'))", null)]
    [InlineData("CHECK (status IN ('а') AND id > 1)", null)]
    [InlineData("CHECK (other IN ('а', 'б'))", null)]
    [InlineData("CHECK (status = 'а' OR id = 1)", null)]
    [InlineData("CHECK (status >= 0)", null)]
    public void Lists_only_plain_checks(string check, string? expected) =>
        Assert.Equal(expected, AllowedValues.FromChecks([check], "status", brackets: check.Contains("[status]")) is { } values ? string.Join('|', values) : null);

    [Fact]
    public void Enum_values_keep_quotes_and_commas() => Assert.Equal(["а,б", "it's", @"в\г", ""], AllowedValues.FromType(@"enum('а,б','it''s','в\\г','')")!);

    [Theory]
    [InlineData((int)DateKind.Date, "2026-01-02", "2026-07-15")]
    [InlineData((int)DateKind.Date, null, "2026-07-15")]
    [InlineData((int)DateKind.Moment, "2026-01-02 09:05:03.25", "2026-07-15 09:05:03.25")]
    [InlineData((int)DateKind.Moment, "2026-01-02T09:05Z", "2026-07-15T09:05Z")]
    [InlineData((int)DateKind.Moment, "0000-00-00 00:00:00", "2026-07-15 00:00:00")]
    [InlineData((int)DateKind.LocalMoment, "2026-01-02 09:05:03+02", "2026-07-15 09:05:03")]
    [InlineData((int)DateKind.OffsetMoment, "2026-01-02 09:05:03 -05:00", "2026-07-15 09:05:03 -05:00")]
    [InlineData((int)DateKind.OffsetMoment, "2026-01-02 09:05:03.0000 Europe/Sofia", "2026-07-15 09:05:03.0000 Europe/Sofia")]
    public void New_day_keeps_the_hour(int kind, string? old, string expected) =>
        Assert.Equal(expected, DateText.Write((DateKind)kind, old, new DateTime(2026, 7, 15), DateText.Read(old).Time));

    [Theory]
    [InlineData("9:05", "09:05:00")]
    [InlineData("09:05:03.25", "09:05:03.25")]
    [InlineData("25:00", null)]
    [InlineData("обед", null)]
    public void Time_is_checked(string text, string? expected) => Assert.Equal(expected, DateText.Time(text));
}
