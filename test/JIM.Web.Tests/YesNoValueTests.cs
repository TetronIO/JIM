// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.RegularExpressions;
using Bunit;
using JIM.Web.Resources;
using JIM.Web.Shared;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Covers YesNoValue, the single rendering of a yes-or-no fact in a table, and holds every table to it: written as plain
/// text, Yes and No carry the same weight and colour, and a column of them has to be read cell by cell.
/// </summary>
[TestFixture]
public class YesNoValueTests : JimComponentTestContext
{
    // A table cell in either kind of table. Neither element nests within itself in the portal's markup.
    private static readonly Regex Cell = new(
        @"<CellTemplate\b[^>]*>.*?</CellTemplate>|<(?:td|MudTd)\b(?:[^>""']|""[^""]*""|'[^']*')*>.*?</(?:td|MudTd)>",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex PlainYesNo = new(@"\b\w+Text\.(?:Yes|No)\b", RegexOptions.Compiled);

    [TestCase(true)]
    [TestCase(false)]
    public void YesNoValue_EitherValue_RendersOnlyItsOwnWord(bool value)
    {
        var cut = Render<YesNoValue>(p => p.Add(c => c.Value, value));

        Assert.That(cut.Find("span").TextContent, Is.EqualTo(value ? CommonText.Yes : CommonText.No));
    }

    [Test]
    public void EveryYesOrNoInATableCell_IsAYesNoValue()
    {
        var webRoot = Path.Join(FindRepositoryRoot(), "src", "JIM.Web");
        Assert.That(Directory.Exists(webRoot), Is.True, $"Expected to find JIM.Web sources at '{webRoot}'.");

        var offenders = Directory
            .EnumerateFiles(webRoot, "*.razor", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(path => FindOffences(File.ReadAllText(path), Path.GetRelativePath(webRoot, path).Replace('\\', '/')))
            .ToList();

        Assert.That(offenders, Is.Empty,
            "A yes-or-no fact in a table cell must be <YesNoValue Value=\"...\" /> (see src/JIM.Web/CLAUDE.md > Yes and No in tables):" +
            Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [TestCase("<CellTemplate>\n  @(context.Item.BuiltIn ? CommonText.Yes : CommonText.No)\n</CellTemplate>")]
    [TestCase("<td class=\"a\">\n  @(row.BuiltIn ? SearchText.Yes : SearchText.No)\n</td>")]
    public void FindOffences_PlainYesNoInACell_IsReportedOnce(string source)
    {
        Assert.That(FindOffences(source, "Page.razor"), Is.EqualTo(new[] { "Page.razor:2" }));
    }

    [Test]
    public void FindOffences_YesNoOutsideACell_IsIgnored()
    {
        const string source = "<MudField>@(_item.BuiltIn ? CommonText.Yes : CommonText.No)</MudField>";

        Assert.That(FindOffences(source, "Page.razor"), Is.Empty);
    }

    private static List<string> FindOffences(string source, string relativePath) =>
        Cell.Matches(source)
            .SelectMany(cell => PlainYesNo.Matches(cell.Value).Select(match => cell.Index + match.Index))
            .Select(index => $"{relativePath}:{source[..index].Count(c => c == '\n') + 1}")
            .Distinct()
            .ToList();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Join(directory.FullName, "JIM.sln")))
            directory = directory.Parent;

        Assert.That(directory, Is.Not.Null, "Could not locate JIM.sln by walking up from the test output directory.");
        return directory!.FullName;
    }
}
