using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HandyDb.Tests;

public sealed class LangTests
{
    [Fact]
    public void EveryTextHasEnglish()
    {
        var root = Path.GetFullPath(Path.Combine(Here(), "..", "..", "src"));
        var english = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(root, "languages", "en.json")))!;
        List<string> problems = [];
        HashSet<string> used = [];
        foreach (var file in Directory.GetFiles(root, "*.cs").Where(file => Path.GetFileName(file) != "DemoData.cs"))
            foreach (var (key, line, translated) in SourceTexts.Read(File.ReadAllText(file)))
                if (!translated)
                    problems.Add($"{Path.GetFileName(file)}:{line} не е в Tr: {key}");
                else if (used.Add(key) && !english.ContainsKey(key))
                    problems.Add($"{Path.GetFileName(file)}:{line} няма английски: {key.ReplaceLineEndings("\\n")}");
        problems.AddRange(english.Keys.Except(used).Select(key => "Вече не се ползва: " + key));
        problems.AddRange(english.Where(item => Holes(item.Key) != Holes(item.Value)).Select(item => "Различни стойности в скобите: " + item.Key));
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    private static string Holes(string text) => string.Join(' ', Regex.Matches(text, @"(?<!\{)\{\d+[^{}]*\}").Select(match => match.Value).Order().Distinct());

    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}

/// <summary>Намира текстовете на кирилица в кода. Ключът е същият, който програмата съставя по време на работа.</summary>
internal static class SourceTexts
{
    // Тези редове ги чете и връщането от .sql копие, затова са еднакви на всички езици.
    private static readonly string[] Kept = ["-- Handy DB: ", "-- Подредба на базата: ", "-- База: ", "-- Дата: ", ", само ", "Български",
        // Проверка за объркана кодировка и коментар вътре в SQL заявка.
        "[\\u00C0-\\u00FF]", "FROM sys.columns c"];

    public static IEnumerable<(string Key, int Line, bool Translated)> Read(string code)
    {
        var root = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        HashSet<SyntaxNode> inside = [];
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            if (call.Expression is IdentifierNameSyntax { Identifier.Text: "Tr" or "TrSql" } && call.ArgumentList.Arguments is [var argument] && Parts(argument.Expression) is { } parts)
            {
                inside.UnionWith(parts);
                yield return (Key(parts), Line(call), true);
            }
        foreach (var node in root.DescendantNodes().OfType<ExpressionSyntax>())
            if (!inside.Contains(node) && Text(node) is { } text && text.Any(c => c is >= '\u0400' and <= '\u04ff') && !Kept.Any(text.Contains))
                yield return (text.Trim(), Line(node), false);
    }

    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static ExpressionSyntax[]? Parts(ExpressionSyntax node) => node switch
    {
        BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression) => Parts(sum.Left) is { } left && Parts(sum.Right) is { } right ? [.. left, .. right] : null,
        _ => Text(node) is null ? null : [node]
    };

    private static string? Text(ExpressionSyntax node) => node switch
    {
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
        InterpolatedStringExpressionSyntax text => string.Concat(text.Contents.OfType<InterpolatedStringTextSyntax>().Select(part => part.TextToken.ValueText)),
        _ => null
    };

    private static string Key(ExpressionSyntax[] parts)
    {
        var holes = 0;
        var whole = parts.Any(part => part is InterpolatedStringExpressionSyntax { Contents: var contents } && contents.Any(item => item is InterpolationSyntax));
        string Escape(string text) => whole ? text.Replace("{", "{{").Replace("}", "}}") : text;
        return string.Concat(parts.SelectMany(part => part is InterpolatedStringExpressionSyntax text
            ? text.Contents.Select(item => item is InterpolationSyntax hole
                ? $"{{{holes++}{(hole.AlignmentClause is { } align ? "," + align.Value : "")}{(hole.FormatClause is { } format ? ":" + format.FormatStringToken.ValueText : "")}}}"
                : Escape(((InterpolatedStringTextSyntax)item).TextToken.ValueText))
            : [Escape(Text(part)!)])).Trim();
    }
}
