// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.RegularExpressions;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Holds the design system's tooltip rule: a tooltip says something its element does not. A <c>MudTooltip</c> whose text
/// is the very expression its body renders only repeats what the reader is already reading. Text that can be clipped or
/// hidden is made its element's <c>title</c> instead, which jimRedundantTitles (interop.js) lets the browser show only
/// while it is. A tooltip switched off by <c>Disabled</c> while it would repeat the text is fine.
/// </summary>
[TestFixture]
public class RedundantTooltipConventionTests
{
    // A MudTooltip and its body, tolerant of '>' inside quoted attribute values such as lambdas.
    private static readonly Regex Tooltip = new(@"<MudTooltip\b(?<tag>(?:[^>""]|""[^""]*"")*)>(?<body>.*?)</MudTooltip>",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex TextExpression = new(@"\sText=""@(?<expression>[^""]+(?:\(""[^""]*""\))?[^""]*)""", RegexOptions.Compiled);

    [TestCase("<MudTooltip Text=\"@trigger\" Arrow=\"true\"><span class=\"x\">@trigger</span></MudTooltip>", true)]
    [TestCase("<MudTooltip Text=\"@at.ToFriendlyDate()\">\n    @at.ToFriendlyDate()\n</MudTooltip>", true)]
    [TestCase("<MudTooltip Text=\"@at.ToFriendlyDate()\"><span>@at.ToRelativeTime()</span></MudTooltip>", false)]
    [TestCase("<MudTooltip Text=\"@label\"><MudIcon aria-label=\"@label\" /></MudTooltip>", false)]
    [TestCase("<MudTooltip Text=\"@subject\" Disabled=\"@(subject == name)\">@subject</MudTooltip>", false)]
    public void IsRedundant_ForATooltip_SaysWhetherItsBodyAlreadyShowsItsText(string markup, bool expected)
    {
        Assert.That(IsRedundant(Tooltip.Match(markup)), Is.EqualTo(expected));
    }

    [Test]
    public void EveryMudTooltip_SaysMoreThanTheTextItIsOn()
    {
        var webRoot = Path.Join(FindRepositoryRoot(), "src", "JIM.Web");
        Assert.That(Directory.Exists(webRoot), Is.True, $"Expected to find JIM.Web sources at '{webRoot}'.");

        var offenders = Directory
            .EnumerateFiles(webRoot, "*.razor", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(path =>
            {
                var source = File.ReadAllText(path);
                return Tooltip.Matches(source)
                    .Where(IsRedundant)
                    .Select(match => $"{Path.GetRelativePath(webRoot, path)}:{source[..match.Index].Count(c => c == '\n') + 1}");
            })
            .ToList();

        Assert.That(offenders, Is.Empty,
            "A MudTooltip repeats the text it is on. Remove it, or make the text its element's title if it can be clipped " +
            "(see src/JIM.Web/CLAUDE.md > Tooltips):" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>Whether the body renders the tooltip's own expression as text (not as an attribute of an element).</summary>
    private static bool IsRedundant(Match tooltip)
    {
        var tag = tooltip.Groups["tag"].Value;
        var text = TextExpression.Match(tag);
        if (!text.Success || tag.Contains("Disabled="))
            return false;

        return Regex.IsMatch(tooltip.Groups["body"].Value, @"(?:^|>|\s)@" + Regex.Escape(text.Groups["expression"].Value) + @"\s*(?:<|$)");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Join(directory.FullName, "JIM.sln")))
            directory = directory.Parent;

        Assert.That(directory, Is.Not.Null, "Could not locate JIM.sln by walking up from the test output directory.");
        return directory!.FullName;
    }
}
