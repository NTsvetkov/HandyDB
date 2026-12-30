using System.Globalization;

namespace HandyDb.Tests;

// Настройката по подразбиране следва системата, затова тестовете сменят културата.
public sealed class NumberTextTests : IDisposable
{
    private readonly CultureInfo previous = CultureInfo.CurrentCulture;

    public void Dispose() => CultureInfo.CurrentCulture = previous;

    [Theory]
    [InlineData("bg-BG", "21.25", "21,25")]
    [InlineData("bg-BG", "-1.5E+20", "-1,5E+20")]
    [InlineData("bg-BG", "42", "42")]
    [InlineData("bg-BG", null, null)]
    [InlineData("bg-BG", "10.0.0.1", "10.0.0.1")]
    [InlineData("en-US", "21.25", "21.25")]
    public void Display_uses_the_system_sign(string culture, string? value, string? expected)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        Assert.Equal(expected, NumberText.Display(value));
    }

    [Theory]
    [InlineData("bg-BG", "21,25", "21.25")]
    [InlineData("bg-BG", "21.25", "21.25")]
    [InlineData("bg-BG", " -3,5 ", "-3.5")]
    [InlineData("en-US", "21.25", "21.25")]
    public void Input_accepts_the_chosen_sign_and_a_point(string culture, string text, string expected)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        Assert.True(NumberText.TryParse(text, out var number));
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), number);
    }

    // „1,234“ при избрана точка може да значи хиляда, затова се отхвърля, вместо да се запише 1.234.
    [Theory]
    [InlineData("en-US", "1,234")]
    [InlineData("en-US", "1,234.5")]
    [InlineData("bg-BG", "1.234,5")]
    [InlineData("bg-BG", "1,2,3")]
    [InlineData("bg-BG", "топло")]
    public void Ambiguous_input_is_rejected(string culture, string text)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        Assert.False(NumberText.TryParse(text, out _));
    }

    [Fact]
    public void An_inexact_decimal_is_not_rounded_or_converted_to_zero()
    {
        const string tiny = "0.00000000000000000000000000001";
        Assert.False(NumberText.TryParse(tiny, out _));
        Assert.False(NumberText.TryParse("1234567890123456789012345678.91", out _));
        Assert.Throws<FormatException>(() => RowWriter.Value(new SqlColumn("amount", "decimal", false), tiny));
        Assert.True(NumberText.TryParse(" 1.230000000000000000000000000000 ", out var exact));
        Assert.Equal(1.23m, exact);
    }

    [Fact]
    public void Explicit_choice_overrides_the_system()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("bg-BG");
        Assert.Equal([",", ".", ","], new[] { DecimalSign.System, DecimalSign.Point, DecimalSign.Comma }.Select(NumberText.For));
    }
}
