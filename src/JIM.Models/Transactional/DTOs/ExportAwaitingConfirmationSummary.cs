// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Core;

namespace JIM.Models.Transactional.DTOs;

/// <summary>
/// Summary-tier projection of a Connected System Object with an exported change no import has judged since it was
/// last sent (<see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>), used only by an import of
/// a Connected System whose Connector declares an export settling window (#3224), which judges every such change
/// whether or not it returns the object. Carries just enough to name the object to the import and to the Connector:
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
