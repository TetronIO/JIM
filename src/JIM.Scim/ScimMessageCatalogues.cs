// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Scim;

/// <summary>
/// The message catalogues in JIM.Scim (#3103): text the shared SCIM code words for an administrator, whichever SCIM
/// Connector is reading, declared once here so no call site writes the string.
/// </summary>
public static class ScimMessageCatalogues
{
    /// <summary>What reading a SCIM resource reports about it (<c>ScimMessages.resx</c>).</summary>
    public const string Scim = "JIM.Scim:ScimMessages";
}
