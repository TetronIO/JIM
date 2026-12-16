// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Web.Models;

/// <summary>
/// Comparing where a navigation goes with where the page already is, for a page that asks before it is left.
/// </summary>
public static class PageLocation
{
    // Only used to resolve a relative current location so it can be compared; never navigated to.
    private static readonly Uri ResolutionBase = new("http://jim.invalid/");

    /// <summary>
    /// Whether navigating to <paramref name="targetLocation"/> stays on the page at <paramref name="currentLocation"/>:
    /// the same host and path, whatever the query string or fragment. A page's tabs select by navigating to its own path
    /// with a different <c>?t=</c>, which is not leaving it. Trailing slashes and letter case in the path are ignored, as
    /// routing ignores them. A location that cannot be read counts as leaving, so the page asks rather than guesses.
    /// </summary>
    public static bool IsSamePage(string currentLocation, string targetLocation)
    {
        // A relative target is read against where the page is, as the browser would.
        if (!TryResolve(ResolutionBase, currentLocation, out var current) || !TryResolve(current, targetLocation, out var target))
            return false;

        return string.Equals(current.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(current.Authority, target.Authority, StringComparison.OrdinalIgnoreCase)
            && string.Equals(current.AbsolutePath.TrimEnd('/'), target.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryResolve(Uri baseUri, string location, out Uri uri)
    {
        if (!Uri.TryCreate(baseUri, location, out var resolved))
        {
            uri = baseUri;
            return false;
        }

        uri = resolved;
        return true;
    }
}
