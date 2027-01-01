// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Exceptions;

/// <summary>
/// A lookup for the one Metaverse Object holding an attribute value found more than one (#3447): two Users with the
/// identifier sign-in matches people on, say, so JIM cannot tell which of them is signing in. It names the objects and
/// the attribute, never the value, which may be personal data.
/// </summary>
public class MetaverseObjectNotUniqueException : OperationalException
{
    public MetaverseObjectNotUniqueException(string attributeName, IReadOnlyList<Guid> metaverseObjectIds, Exception? innerException = null)
        : base($"More than one Metaverse Object has the same '{attributeName}': {string.Join(", ", metaverseObjectIds)}.", innerException)
    {
        AttributeName = attributeName;
        MetaverseObjectIds = metaverseObjectIds;
    }

    /// <summary>The Metaverse Attribute whose value they share.</summary>
    public string AttributeName { get; }

    /// <summary>The Metaverse Objects holding it.</summary>
    public IReadOnlyList<Guid> MetaverseObjectIds { get; }
}
