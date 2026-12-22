// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Utilities;

namespace JIM.Web.Models.Api;

// ValueOriginDto and its FromModel are defined in MetaverseObjectProvenanceDtos.cs and reused here so a value's
// origin serialises identically wherever it appears over the API.

/// <summary>
/// API representation of a Pending Export with capped multi-valued attribute changes.
/// </summary>
public class PendingExportDetailDto
{
    /// <summary>
    /// The ID of the Pending Export.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The ID of the Connected System the change is for.
    /// </summary>
    public int ConnectedSystemId { get; set; }

    /// <summary>
    /// The name of that Connected System.
    /// </summary>
    public string ConnectedSystemName { get; set; } = null!;

    /// <summary>
    /// Whether the Pending Export creates, updates, deletes or disables the object.
    /// </summary>
    public PendingExportChangeType ChangeType { get; set; }

    /// <summary>
    /// Where the Pending Export has got to: Pending, Executing, Exported (awaiting a confirming import),
    /// ExportNotConfirmed (to be retried), or Parked (waiting on a decision about a generated value). A Pending
    /// Export whose last attempt failed is Pending, with FailingSince set.
    /// </summary>
    public PendingExportStatus Status { get; set; }

    /// <summary>
    /// When the Pending Export was created (UTC).
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// How many export attempts in a row have failed; zero once an attempt succeeds. A failing Pending Export is
    /// attempted again at every export run, however many attempts have failed.
    /// </summary>
    public int ErrorCount { get; set; }

    /// <summary>
    /// When the first of the current run of failed attempts was made (UTC); null when the last attempt did not fail.
    /// </summary>
    public DateTime? FailingSince { get; set; }

    /// <summary>
    /// When the last export attempt was made (UTC); null before the first.
    /// </summary>
    public DateTime? LastAttemptedAt { get; set; }

    /// <summary>
    /// The error from the last failed attempt; null when none has failed.
    /// </summary>
    public string? LastErrorMessage { get; set; }

    /// <summary>
    /// How many imports in a row have found an exported change of this Pending Export not confirmed; zero when none has,
    /// or once an import confirms the change or a new value replaces it. The change stays queued and is sent again at the
    /// next export run, however many imports have not confirmed it.
    /// </summary>
    public int NotConfirmedCount { get; set; }

    /// <summary>
    /// When the first import of the current run of imports that did not confirm the exported change began (UTC); null
    /// when <see cref="NotConfirmedCount"/> is zero.
    /// </summary>
    public DateTime? NotConfirmedSince { get; set; }

    /// <summary>
    /// When the latest import that did not confirm the exported change began (UTC); null when
    /// <see cref="NotConfirmedCount"/> is zero.
    /// </summary>
    public DateTime? LastNotConfirmedAt { get; set; }

    /// <summary>
    /// Whether any reference change cannot be written yet, because its target has no object in the Connected
    /// System.
    /// </summary>
    public bool HasUnresolvedReferences { get; set; }

    /// <summary>
    /// Whether this export also re-enables the account, which JIM disabled when its person left, now they have returned.
    /// It may carry no attribute changes of its own.
    /// </summary>
    public bool ReEnablesAccount { get; set; }

    /// <summary>
    /// The target Connected System Object, if one exists.
    /// </summary>
    public Guid? ConnectedSystemObjectId { get; set; }

    /// <summary>
    /// The target Connected System Object's display name; null when there is no target yet, or it has none.
    /// </summary>
    public string? ConnectedSystemObjectDisplayName { get; set; }

    /// <summary>
    /// The name of the target Connected System Object's Object Type.
    /// </summary>
    public string? ConnectedSystemObjectTypeName { get; set; }

    /// <summary>
    /// The source Metaverse Object that triggered this export.
    /// </summary>
    public Guid? SourceMetaverseObjectId { get; set; }

    /// <summary>
    /// The source Metaverse Object's display name; null when there is none.
    /// </summary>
    public string? SourceMetaverseObjectDisplayName { get; set; }

    /// <summary>
    /// The name of the source Metaverse Object's Metaverse Object Type.
    /// </summary>
    public string? SourceMetaverseObjectTypeName { get; set; }

    /// <summary>
    /// Attribute value changes (capped for multi-valued attributes).
    /// </summary>
    public List<PendingExportAttributeValueChangeDto> AttributeChanges { get; set; } = new();

    /// <summary>
    /// Per-attribute metadata showing total change counts. Present when values have been
    /// capped so consumers know when changes have been truncated.
    /// </summary>
    public List<AttributeChangeSummaryDto>? AttributeChangeSummaries { get; set; }

    /// <summary>
    /// The reference changes not written yet, each with the reason, worked out against the Connected System as it
    /// stands when the Pending Export is read. Empty when there are none.
    /// </summary>
    public List<PendingExportUnresolvedReferenceDto> UnresolvedReferences { get; set; } = new();

    /// <summary>
    /// Where the value queued for each Connected System attribute came from, one entry per attribute whose export
    /// mapping can be resolved. Empty for a delete, which has no source Metaverse Object.
    /// </summary>
    /// <remarks>
    /// #399's "Value from" column.
    /// </remarks>
    public List<PendingExportValueSourceDto> ValueSources { get; set; } = new();

    public static PendingExportDetailDto FromDetailResult(PendingExportDetailResult result)
    {
        var pe = result.PendingExport;

        var dto = new PendingExportDetailDto
        {
            Id = pe.Id,
            ConnectedSystemId = pe.ConnectedSystemId,
            ConnectedSystemName = pe.ConnectedSystem?.Name ?? string.Empty,
            ChangeType = pe.ChangeType,
            Status = pe.Status,
            CreatedAt = pe.CreatedAt,
            ErrorCount = pe.ErrorCount,
            FailingSince = pe.FailingSince,
            LastAttemptedAt = pe.LastAttemptedAt,
            LastErrorMessage = pe.LastErrorMessage,
            NotConfirmedCount = pe.NotConfirmedCount,
            NotConfirmedSince = pe.NotConfirmedSince,
            LastNotConfirmedAt = pe.LastNotConfirmedAt,
            HasUnresolvedReferences = pe.HasUnresolvedReferences,
            ReEnablesAccount = pe.ReEnablesAccount,
            ConnectedSystemObjectId = pe.ConnectedSystemObjectId,
            ConnectedSystemObjectDisplayName = pe.ConnectedSystemObject?.NameOrId,
            ConnectedSystemObjectTypeName = pe.ConnectedSystemObject?.Type?.Name,
            SourceMetaverseObjectId = pe.SourceMetaverseObjectId,
            SourceMetaverseObjectDisplayName = pe.SourceMetaverseObject?.Name
                ?? pe.SourceMetaverseObjectId?.ToString(),
            SourceMetaverseObjectTypeName = pe.SourceMetaverseObject?.Type?.Name,
            AttributeChanges = pe.AttributeValueChanges
                .Select(PendingExportAttributeValueChangeDto.FromEntity)
                .ToList(),
            UnresolvedReferences = result.UnresolvedReferences
                .Select(PendingExportUnresolvedReferenceDto.FromModel)
                .ToList(),
            ValueSources = result.ValueSources
                .Select(PendingExportValueSourceDto.FromModel)
                .ToList()
        };

        if (result.AttributeChangeTotalCounts.Count > 0)
        {
            var returnedCounts = pe.AttributeValueChanges
                .GroupBy(avc => avc.Attribute?.Name ?? string.Empty)
                .ToDictionary(g => g.Key, g => g.Count());

            dto.AttributeChangeSummaries = result.AttributeChangeTotalCounts
                .Select(kvp => new AttributeChangeSummaryDto
                {
                    AttributeName = kvp.Key,
                    TotalCount = kvp.Value,
                    ReturnedCount = returnedCounts.GetValueOrDefault(kvp.Key, 0),
                    HasMore = kvp.Value > returnedCounts.GetValueOrDefault(kvp.Key, 0)
                })
                .OrderBy(s => s.AttributeName)
                .ToList();
        }

        return dto;
    }
}

/// <summary>
/// One reference change on a Pending Export that has not been written yet, and why.
/// </summary>
public class PendingExportUnresolvedReferenceDto
{
    /// <summary>
    /// The attribute value change (see <see cref="PendingExportDetailDto.AttributeChanges"/>) carrying the reference.
    /// </summary>
    public Guid AttributeChangeId { get; set; }

    /// <summary>
    /// The reference attribute's name in the Connected System.
    /// </summary>
    public string AttributeName { get; set; } = null!;

    /// <summary>
    /// The Metaverse Object the change refers to.
    /// </summary>
    public Guid ReferencedMetaverseObjectId { get; set; }

    /// <summary>
    /// The referenced Metaverse Object's display name, when it has one.
    /// </summary>
    public string? ReferencedMetaverseObjectDisplayName { get; set; }

    /// <summary>
    /// Why the reference has not been written yet: <c>Resolvable</c> (the referenced object has an anchor in this
    /// Connected System and the reference is written on the next export run), <c>AwaitingAnchor</c> (the referenced
    /// object exists in this Connected System but has no anchor yet), or <c>NotInTargetSystem</c> (the referenced
    /// object has no Connected System Object in this Connected System at all).
    /// </summary>
    public UnresolvedReferenceReason Reason { get; set; }

    public static PendingExportUnresolvedReferenceDto FromModel(PendingExportUnresolvedReference model) => new()
    {
        AttributeChangeId = model.AttributeChangeId,
        AttributeName = model.AttributeName,
        ReferencedMetaverseObjectId = model.ReferencedMetaverseObjectId,
        ReferencedMetaverseObjectDisplayName = model.ReferencedMetaverseObjectDisplayName,
        Reason = model.Reason
    };
}

/// <summary>
/// Per-attribute metadata showing total vs. returned change counts for a Pending Export.
/// </summary>
public class AttributeChangeSummaryDto
{
    public string AttributeName { get; set; } = null!;
    public int TotalCount { get; set; }
    public int ReturnedCount { get; set; }
    public bool HasMore { get; set; }
}

/// <summary>
/// API representation of a single attribute value change within a Pending Export.
/// </summary>
public class PendingExportAttributeValueChangeDto
{
    /// <summary>
    /// The ID of the change.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The ID of the Connected System attribute the change writes.
    /// </summary>
    public int AttributeId { get; set; }

    /// <summary>
    /// The name of that attribute.
    /// </summary>
    public string AttributeName { get; set; } = null!;

    /// <summary>
    /// What the change does to the attribute: Add a value, Update it, Remove a value, or RemoveAll values.
    /// </summary>
    public PendingExportAttributeChangeType ChangeType { get; set; }

    /// <summary>
    /// Where the change has got to: Pending, ExportedPendingConfirmation (exported, awaiting a confirming import) or
    /// ExportedNotConfirmed (to be sent again at the next export run).
    /// </summary>
    public PendingExportAttributeChangeStatus Status { get; set; }

    /// <summary>
    /// The value of a Text attribute; null otherwise.
    /// </summary>
    public string? StringValue { get; set; }

    /// <summary>
    /// The value of a DateTime attribute (UTC); null otherwise.
    /// </summary>
    public DateTime? DateTimeValue { get; set; }

    /// <summary>
    /// The value of a Number attribute; null otherwise.
    /// </summary>
    public int? IntValue { get; set; }

    /// <summary>
    /// The value of a LongNumber attribute; null otherwise.
    /// </summary>
    public long? LongValue { get; set; }

    /// <summary>
    /// The value of a Decimal attribute; null otherwise.
    /// </summary>
    public decimal? DecimalValue { get; set; }

    /// <summary>
    /// The value for Binary attributes. Serialised to JSON as a base64-encoded string
    /// (System.Text.Json's representation for byte arrays).
    /// </summary>
    public byte[]? ByteValue { get; set; }

    /// <summary>
    /// The value of a Guid attribute; null otherwise.
    /// </summary>
    public Guid? GuidValue { get; set; }

    /// <summary>
    /// The value of a Boolean attribute; null otherwise.
    /// </summary>
    public bool? BoolValue { get; set; }

    /// <summary>
    /// For a reference, the Connected System's identifier for the object it refers to, as text; null otherwise.
    /// </summary>
    public string? UnresolvedReferenceValue { get; set; }

    /// <summary>
    /// How many times the change has been exported.
    /// </summary>
    public int ExportAttemptCount { get; set; }

    /// <summary>
    /// The ID of the export Synchronisation Rule whose mapping produced the change; null when that rule has since
    /// been deleted. SyncRuleName survives it.
    /// </summary>
    public int? SyncRuleId { get; set; }

    /// <summary>
    /// Snapshot of the contributing Synchronisation Rule's name at staging time.
    /// </summary>
    public string? SyncRuleName { get; set; }

    public static PendingExportAttributeValueChangeDto FromEntity(PendingExportAttributeValueChange entity)
    {
        return new PendingExportAttributeValueChangeDto
        {
            Id = entity.Id,
            AttributeId = entity.AttributeId,
            AttributeName = entity.Attribute?.Name ?? string.Empty,
            ChangeType = entity.ChangeType,
            Status = entity.Status,
            StringValue = entity.StringValue,
            DateTimeValue = entity.DateTimeValue.HasValue ? DateTimeAttributeValue.ToCanonical(entity.DateTimeValue.Value) : null,
            IntValue = entity.IntValue,
            LongValue = entity.LongValue,
            DecimalValue = entity.DecimalValue,
            ByteValue = entity.ByteValue,
            GuidValue = entity.GuidValue,
            BoolValue = entity.BoolValue,
            UnresolvedReferenceValue = entity.UnresolvedReferenceValue,
            ExportAttemptCount = entity.ExportAttemptCount,
            SyncRuleId = entity.SyncRuleId,
            SyncRuleName = entity.SyncRuleName
        };
    }
}

/// <summary>
/// Where the value queued for one Connected System attribute on a Pending Export came from.
/// </summary>
public class PendingExportValueSourceDto
{
    public int ConnectedSystemAttributeId { get; set; }

    /// <summary>
    /// True when the mapping computes the value (an expression, an advanced/chained mapping, or generation).
    /// <see cref="Expression"/> describes it; the source-attribute and origin fields are null/absent.
    /// </summary>
    public bool IsComputed { get; set; }

    /// <summary>True when the value comes from a Generated Value Attribute Flow; <c>Expression</c> is then null.</summary>
    public bool IsGeneratedValue { get; set; }

    /// <summary>The text describing a computed source, when <see cref="IsComputed"/> is true.</summary>
    public string? Expression { get; set; }

    /// <summary>The single Metaverse attribute the value came from, when <see cref="IsComputed"/> is false.</summary>
    public int? SourceMetaverseAttributeId { get; set; }

    public string? SourceMetaverseAttributeName { get; set; }

    /// <summary>The origin of the source Metaverse Object's current value, when not computed.</summary>
    public ValueOriginDto? Origin { get; set; }

    /// <summary>
    /// True when the source Metaverse attribute's current values came from more than one distinct origin, in
    /// which case <see cref="Origin"/> is only the first.
    /// </summary>
    public bool HasSeveralOrigins { get; set; }

    public static PendingExportValueSourceDto FromModel(PendingExportValueSource model)
    {
        return new PendingExportValueSourceDto
        {
            ConnectedSystemAttributeId = model.ConnectedSystemAttributeId,
            IsComputed = model.IsComputed,
            IsGeneratedValue = model.IsGeneratedValue,
            Expression = model.Expression,
            SourceMetaverseAttributeId = model.SourceMetaverseAttributeId,
            SourceMetaverseAttributeName = model.SourceMetaverseAttributeName,
            Origin = model.IsComputed ? null : ValueOriginDto.FromModel(model.Origin),
            HasSeveralOrigins = model.HasSeveralOrigins
        };
    }
}
