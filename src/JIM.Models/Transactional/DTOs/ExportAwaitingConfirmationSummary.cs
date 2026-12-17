// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Core;

namespace JIM.Models.Transactional.DTOs;

/// <summary>
/// Summary-tier projection of a Connected System Object with an exported change an import has still to judge: one an
/// import found not confirmed (<see cref="PendingExportAttributeChangeStatus.ExportedNotConfirmed"/>), which every import
/// judges and reports again until one shows it or the next export sends it again (#3247), or, for an import of a
/// Connected System whose Connector declares an export settling window (#3224), one no import has judged since it was
/// last sent (<see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>). The import judges every such
/// change whether or not it returns the object. Carries just enough to name the object to the import and to the Connector:
/// its Object Type, and its own primary External ID value as typed nullable columns, picked exactly as
/// <see cref="Staging.ConnectedSystemObject.ExternalIdAttributeValue"/> picks it (all five are null when the object
/// has no such value yet).
/// </summary>
public class ExportAwaitingConfirmationSummary
{
    /// <summary>
    /// The Connected System Object the Pending Export writes to.
    /// </summary>
    public Guid ConnectedSystemObjectId { get; set; }

    /// <summary>
    /// The object's Connected System Object Type.
    /// </summary>
    public int ObjectTypeId { get; set; }

    /// <summary>
    /// Whether the object has a change no import has judged since it was last sent
    /// (<see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>), which only an import of a Connected
    /// System whose Connector declares an export settling window asks about, and which it has the Connector read again on
    /// a Delta Import (#3224). False for an object whose only outstanding changes an import has already found not
    /// confirmed.
    /// </summary>
    public bool AwaitsFirstJudgement { get; set; }

    public string? ExternalIdStringValue { get; set; }

    public int? ExternalIdIntValue { get; set; }

    public long? ExternalIdLongValue { get; set; }

    public decimal? ExternalIdDecimalValue { get; set; }

    public Guid? ExternalIdGuidValue { get; set; }

    /// <summary>
    /// The External ID as the text a Connector is handed to read the object by, rendered as
    /// <see cref="Staging.ConnectedSystemObjectAttributeValue.ToReferenceValueString"/> renders it; null when the object
    /// has no External ID yet.
    /// </summary>
    public string? ExternalIdAsText() =>
        ExternalIdStringValue
        ?? ExternalIdGuidValue?.ToString()
        ?? ExternalIdIntValue?.ToString(CultureInfo.InvariantCulture)
        ?? ExternalIdLongValue?.ToString(CultureInfo.InvariantCulture)
        ?? (ExternalIdDecimalValue.HasValue ? ExternalIdValue.ToCanonicalString(ExternalIdDecimalValue.Value) : null);
}
