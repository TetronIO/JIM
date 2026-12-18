// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Activities;

/// <summary>
/// The kind of a <see cref="ConfigurationSnapshotNode"/>.
/// </summary>
public enum ConfigurationSnapshotNodeType
{
    /// <summary>A single value: string, number, bool, enum, date, or a redacted secret hash.</summary>
    Scalar,

    /// <summary>A nested object with child nodes.</summary>
    Object,

    /// <summary>A collection of object nodes, each typically carrying a stable <see cref="ConfigurationSnapshotNode.ItemId"/>.</summary>
    Collection
}

/// <summary>
/// The keyed-hash algorithm that stands in for a secret value in a configuration snapshot.
/// </summary>
public enum ConfigurationSecretHashAlgorithm
{
    /// <summary>HMAC-SHA-256, stored unmarked: every secret recorded so far is in this form.</summary>
    HmacSha256 = 0,

    /// <summary>HMAC-SHA-384, stored marked <c>hmac-sha384$</c>.</summary>
    HmacSha384 = 1
}
