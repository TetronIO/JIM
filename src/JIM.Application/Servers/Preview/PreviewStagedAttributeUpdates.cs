// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Sync;

namespace JIM.Application.Servers.Preview;

/// <summary>
/// The attribute-by-attribute reading of an outbound preview entry that stages an update: which attribute, what the target
/// object holds now, and what it would be given. One reading for every preview that states an export's values, so an
/// update reads the same whichever adapter reported it.
/// </summary>
internal static class PreviewStagedAttributeUpdates
{
    /// <summary>
    /// One row per attribute the entry stages: the attribute's name (or "attribute N" where the change carries no attribute),
    /// the value the target object holds now, and the value it would hold. Empty for an entry that stages nothing.
    /// </summary>
    internal static IEnumerable<(string AttributeName, string? OldValue, string? NewValue)> Describe(OutboundPreviewEntry entry) =>
        entry.AttributeChanges
            .GroupBy(change => change.AttributeId)
            .Select(changes => (
                AttributeName: changes.Select(change => change.Attribute?.Name).FirstOrDefault(name => name != null)
                               ?? $"attribute {changes.Key}",
                OldValue: PreviewValueRenderer.Join(entry.CurrentTargetValues
                    .Where(value => value.AttributeId == changes.Key)
                    .Select(value => value.ToStringNoName())),
                NewValue: PreviewValueRenderer.Join(changes.Select(PreviewValueRenderer.Render))));
}
