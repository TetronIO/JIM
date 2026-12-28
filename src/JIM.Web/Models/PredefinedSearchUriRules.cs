// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using JIM.Models.Search;
using JIM.Web.Resources;

namespace JIM.Web.Models;

/// <summary>Why the portal refuses a Predefined Search URI.</summary>
public enum PredefinedSearchUriProblem
{
    Required,
    TooLong,
    Format,
    Reserved
}

/// <summary>
/// The URI a Predefined Search's list opens at (#3401): the one offered from its name, and the rules the portal applies as
/// it is typed, which are the server's.
/// </summary>
public static class PredefinedSearchUriRules
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The URI offered for a name: lower case, accents stripped, every other run of characters one hyphen, no longer than
    /// <see cref="PredefinedSearch.MaxUriLength"/>. Empty where the name holds no usable character.
    /// </summary>
    public static string Slug(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return string.Empty;

        var slug = new StringBuilder(name.Length);
        foreach (var character in name.Normalize(NormalizationForm.FormD))
        {
            // Decomposing puts an accent after its letter, where it is dropped.
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;

            var lower = char.ToLowerInvariant(character);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
                slug.Append(lower);
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }

        var result = slug.ToString();
        if (result.Length > PredefinedSearch.MaxUriLength)
            result = result[..PredefinedSearch.MaxUriLength];
        return result.TrimEnd('-');
    }

    /// <summary>What is wrong with a URI on its own, or null. Whether another search has it is a separate check.</summary>
    public static PredefinedSearchUriProblem? Check(string? uri)
    {
        if (string.IsNullOrEmpty(uri))
            return PredefinedSearchUriProblem.Required;
        if (uri.Length > PredefinedSearch.MaxUriLength)
            return PredefinedSearchUriProblem.TooLong;
        if (!Regex.IsMatch(uri, PredefinedSearch.UriPattern, RegexOptions.None, MatchTimeout))
            return PredefinedSearchUriProblem.Format;
        return PredefinedSearch.ReservedUris.Contains(uri) ? PredefinedSearchUriProblem.Reserved : null;
    }

    /// <summary>A problem as the URI field says it, in the reader's language.</summary>
    public static string Describe(PredefinedSearchUriProblem problem) => problem switch
    {
        PredefinedSearchUriProblem.Required => SearchText.UriRequired,
        PredefinedSearchUriProblem.TooLong => string.Format(CultureInfo.CurrentCulture, SearchText.UriTooLong, PredefinedSearch.MaxUriLength),
        PredefinedSearchUriProblem.Format => SearchText.UriFormat,
        _ => SearchText.UriReserved
    };

    /// <summary>The path the portal lists a search at.</summary>
    public static string ListPath(string pluralName, string uri) => $"/t/{Helpers.ConvertToUrlParam(pluralName)}/s/{uri}";
}
