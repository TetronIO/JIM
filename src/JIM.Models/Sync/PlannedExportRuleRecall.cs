// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;

namespace JIM.Models.Sync;

/// <summary>
/// The clearing changes an export Synchronisation Rule set to Recall its values would stage on an account it stops covering
/// while the account stays (#2826), worked out once for the run to stage and the preview to propose.
/// </summary>
/// <param name="Account">The Connected System Object the values are cleared from.</param>
/// <param name="Rule">The export rule whose values are recalled.</param>
/// <param name="Changes">One clearing change per attribute, attributed to <paramref name="Rule"/>.</param>
public sealed record PlannedExportRuleRecall(ConnectedSystemObject Account, SyncRule Rule, List<PendingExportAttributeValueChange> Changes)
{
    /// <summary>
    /// The recall as the run and the preview report it.
    /// </summary>
    public ExportRuleRecall Describe(Guid metaverseObjectId) => new()
    {
        ConnectedSystemObjectId = Account.Id,
        MetaverseObjectId = metaverseObjectId,
        ConnectedSystemId = Account.ConnectedSystemId,
        SyncRuleId = Rule.Id,
        SyncRuleName = Rule.Name,
        AttributeNames = Changes.Select(change => change.Attribute?.Name ?? change.AttributeId.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList()
    };
}
