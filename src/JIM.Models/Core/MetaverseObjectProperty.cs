// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core;

/// <summary>
/// A date the Metaverse Object itself carries, as opposed to a Metaverse Attribute.
/// </summary>
public enum MetaverseObjectProperty
{
    /// <summary>When the Metaverse Object was created.</summary>
    Created = 1,

    /// <summary>When one of the Metaverse Object's values last changed. Empty until the object first changes.</summary>
    LastUpdated = 2
}
