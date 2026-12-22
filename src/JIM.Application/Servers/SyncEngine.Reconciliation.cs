// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// Pending Export reconciliation logic — pure, stateless methods for comparing
/// imported CSO attribute values against Pending Export assertions.
/// Consolidated from PendingExportReconciliationService to ensure both
/// the sync path and import path use identical, comprehensive attribute matching.
/// </summary>
public partial class SyncEngine
{
    /// <summary>
    /// Reconciles a Connected System Object against a pre-loaded Pending Export.
    /// This method does NOT perform any database operations — the caller is responsible for persistence.
    /// </summary>
    /// <param name="connectedSystemObject">The CSO that was just imported/updated.</param>
    /// <param name="pendingExport">The pre-loaded Pending Export for this CSO (or null if none).</param>
    /// <param name="result">The result object to populate with reconciliation outcomes.</param>
    /// <param name="metaverseObjectIdsOwedPassword">The Metaverse Objects still owed a password on this Connected System,
    /// or null when the caller did not look; read only for a change written with an interim value until an Initial
    /// Password is delivered (see <see cref="HoldOrReleaseChangeAwaitingInitialPassword"/>).</param>
    /// <param name="connectedSystemObjectIdsWithExchangeChange">The Connected System Objects that have a change on the
    /// Exchange queue in any status, or null when the caller did not look; read only for a change awaiting Exchange
    /// (see <see cref="HoldOrReleaseChangeAwaitingExchange"/>).</param>
    /// <param name="deletedObjectIds">The Connected System Objects the import learned the target deleted, or null: an exported
    /// removal of a reference to one is confirmed, whatever the object still holds (see
    /// <see cref="IsRemovalOfReferenceToDeletedObject"/>).</param>
    /// <param name="exportSettlingCutoff">The instant after which an export is still inside the settling window the
    /// Connected System's Connector declares (<see cref="GetExportSettlingCutoff"/>), or null when it declares none: an
    /// unconfirmed change last exported after it is held (see <see cref="IsInsideExportSettlingWindow"/>).</param>
    /// <param name="unreadableAttributeIds">The attributes of this object the import could not read, and so left as JIM
    /// already held them, or null when it read them all: a change to one is not confirmed by what the object holds,
    /// which for a change just exported is the value the export itself wrote there (#3224).</param>
    public void ReconcileCsoAgainstPendingExport(
        ConnectedSystemObject connectedSystemObject,
        PendingExport? pendingExport,
        PendingExportReconciliationResult result,
        IReadOnlySet<Guid>? metaverseObjectIdsOwedPassword = null,
        IReadOnlySet<Guid>? connectedSystemObjectIdsWithExchangeChange = null,
        IReadOnlyDictionary<int, ProbedAttributeValues>? probedValuesByAttributeId = null,
        IReadOnlySet<Guid>? deletedObjectIds = null,
        DateTime? exportSettlingCutoff = null,
        IReadOnlySet<int>? unreadableAttributeIds = null)
    {
        if (pendingExport == null)
        {
            Log.Debug("ReconcileCsoAgainstPendingExport: No Pending Export for CSO {CsoId}", connectedSystemObject.Id);
            return;
        }

        // Parked and Executing Pending Exports must never be touched by reconciliation. Parked is held
        // for an administrator's Unique Value Generation decision (the target rejected a generated value
        // and another Connected System already holds it) and Executing is currently under a connector's
        // control; in both cases the export's own attribute changes may still carry
        // ExportedPendingConfirmation/ExportedNotConfirmed status left over from before the export
        // entered that state. Without this guard those statuses fall through the general check below
        // and get reconciled anyway: a Parked export would be retried with the very value the target
        // already rejected, and an Executing export would be raced against the in-flight write.
        // A Pending Export can only be genuinely stuck in Executing if the worker died mid-export; that
        // is recovered separately at Worker startup (Worker.ExecuteAsync ->
        // ExportExecutionServer.RecoverStrandedExecutingPendingExportsAsync ->
        // ISyncRepository.RecoverStrandedExecutingPendingExportsAsync), not by reconciliation.
        if (pendingExport.Status is PendingExportStatus.Parked or PendingExportStatus.Executing)
        {
            Log.Debug("ReconcileCsoAgainstPendingExport: PendingExport {ExportId} status is {Status}; excluded from reconciliation.",
                pendingExport.Id, pendingExport.Status);
            return;
        }

        // Only process exports that have been executed and are awaiting confirmation. An export
        // written in part (issue #1398: the row went, a reference is still owed) sits Pending while
        // it waits, but its written changes still need confirming, so a Pending export with changes
        // awaiting confirmation is reconciled too. A Pending export that has written nothing yet has
        // nothing to confirm and is left exactly as it is, status included.
        if (pendingExport.Status != PendingExportStatus.Exported &&
            pendingExport.Status != PendingExportStatus.ExportNotConfirmed &&
            !pendingExport.AttributeValueChanges.Any(ac =>
                ac.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation ||
                ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed))
        {
            Log.Debug("ReconcileCsoAgainstPendingExport: PendingExport {ExportId} status is {Status} with nothing awaiting confirmation. Skipping.",
                pendingExport.Id, pendingExport.Status);
            return;
        }

        Log.Debug("ReconcileCsoAgainstPendingExport: Found Pending Export {ExportId} with {Count} attribute changes for CSO {CsoId}",
            pendingExport.Id, pendingExport.AttributeValueChanges.Count, connectedSystemObject.Id);

        // Build a lookup of CSO attribute values by attribute ID once per CSO.
        // This avoids repeated O(n) LINQ scans of cso.AttributeValues for each pending attribute change.
        // At 100K CSOs × ~10 attribute changes each, this eliminates millions of collection scans.
        // A probed attribute's values are left out: it is judged from its probe alone (below), and an object whose values
        // the import still holds carries all of them, a large group's every member included (#2908).
        var attrValuesByAttrId = connectedSystemObject.AttributeValues
            .Where(av => probedValuesByAttributeId == null || !probedValuesByAttributeId.ContainsKey(av.AttributeId))
            .GroupBy(av => av.AttributeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Build a per-attribute value index once per CSO (#988): a HashSet (or, for typed numeric/
        // temporal/identifier data, a typed set) of comparison-ready values per attribute, built once
        // from attrValuesByAttrId above. This turns the per-change membership test that ValueExistsOnCso
        // used to do with List.Any() (O(n) per change - O(n²) for a large multi-valued attribute with
        // many pending changes, e.g. a 200,000-member group) into an O(1) average-case set lookup.
        var attrIndexByAttrId = BuildAttributeValueIndexByAttributeId(attrValuesByAttrId);

        // The same for each probed attribute (#2850): its candidate rows are looked up, never scanned once per change. The
        // confirming import of a 500,000-member group's initial export judges 500,000 Adds over 500,000 candidate rows.
        var probedLookupByAttrId = probedValuesByAttributeId?.ToDictionary(pair => pair.Key, pair => new ProbedValueLookup(pair.Value));

        // Process each attribute change that is awaiting confirmation
        var changesAwaitingConfirmation = pendingExport.AttributeValueChanges
            .Where(ac => ac.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation ||
                         ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed)
            .ToList();

        foreach (var attrChange in changesAwaitingConfirmation)
        {
            // A probed attribute (#2669) is judged only from what the probe was given for it, never from the values
            // loaded with the object, which leave it out.
            ProbedValueLookup? probed = null;
            var isProbed = probedLookupByAttrId != null && probedLookupByAttrId.TryGetValue(attrChange.AttributeId, out probed);
            // An attribute the import could not read was left as JIM held it, so what the object holds for it shows
            // nothing of the Connected System: the change is not shown, and is held or retried below like any other.
            var unreadable = unreadableAttributeIds != null && unreadableAttributeIds.Contains(attrChange.AttributeId);
            var confirmed = IsRemovalOfReferenceToDeletedObject(attrChange, deletedObjectIds) || (!unreadable && (isProbed
                ? IsAttributeChangeConfirmedOverProbe(probed!, attrChange)
                : IsAttributeChangeConfirmedFast(attrIndexByAttrId, attrChange)));

            if (Log.IsEnabled(Serilog.Events.LogEventLevel.Verbose))
            {
                Log.Verbose("ReconcileCsoAgainstPendingExport: Comparing attribute {AttrName} (ChangeType: {ChangeType}) for CSO {CsoId}. " +
                    "Expected: '{ExpectedValue}', Found: '{ActualValue}', Confirmed: {Confirmed}",
                    attrChange.Attribute?.Name ?? "unknown",
                    attrChange.ChangeType,
                    connectedSystemObject.Id,
                    LogSanitiser.Sanitise(GetExpectedValueAsString(attrChange)),
                    LogSanitiser.Sanitise(isProbed
                        ? GetProbedImportedValueAsString(probed!, attrChange)
                        : GetImportedValueAsString(attrValuesByAttrId, attrChange)),
                    confirmed);
            }

            if (confirmed)
            {
                result.ConfirmedChanges.Add(attrChange);
                Log.Debug("ReconcileCsoAgainstPendingExport: Attribute change {AttrChangeId} (Attr: {AttrName}) confirmed",
                    attrChange.Id, attrChange.Attribute?.Name ?? "unknown");
            }
            else if (IsAwaitingInitialPassword(attrChange))
            {
                HoldOrReleaseChangeAwaitingInitialPassword(connectedSystemObject.Id, connectedSystemObject.MetaverseObjectId, attrChange,
                    metaverseObjectIdsOwedPassword, result);
            }
            else if (HoldOrReleaseChangeAwaitingExchange(connectedSystemObject.Id, attrChange, connectedSystemObjectIdsWithExchangeChange, result))
            {
                // Held: Exchange still owes it, so the import not showing it is expected rather than a failed write.
            }
            else if (IsInsideExportSettlingWindow(attrChange, exportSettlingCutoff))
            {
                // Held (#3210): the Connected System is eventually consistent and was sent the change too recently for an
                // import not showing it to mean anything. Left exactly as it is, so nothing is sent again; the caller
                // states it on the object's execution item, and the next import judges it again.
                result.HeldForSettlingChanges.Add(attrChange);
                Log.Debug("ReconcileCsoAgainstPendingExport: Attribute change {AttrChangeId} (Attr: {AttrName}) on CSO {CsoId} is not shown by the " +
                    "import but was last exported at {LastExportedAt}, inside the Connector's settling window; held, not retried",
                    attrChange.Id, attrChange.Attribute?.Name ?? "unknown", connectedSystemObject.Id, attrChange.LastExportedAt);
            }
            else
            {
                // Never given up on (#2119): however many imports have not seen it, the change is sent again at the
                // next export run, and the caller reports it as not confirmed on every import that misses it.
                attrChange.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;
                attrChange.LastImportedValue = isProbed
                    ? GetProbedImportedValueAsString(probed!, attrChange)
                    : GetImportedValueAsString(attrValuesByAttrId, attrChange);
                result.RetryChanges.Add(attrChange);
                Log.Debug("ReconcileCsoAgainstPendingExport: Attribute change {AttrChangeId} (Attr: {AttrName}) not confirmed, will retry (attempt {Attempt}). " +
                    "Expected: '{ExpectedValue}', Actual: '{ImportedValue}'",
                    attrChange.Id, attrChange.Attribute?.Name ?? "unknown", attrChange.ExportAttemptCount,
                    LogSanitiser.Sanitise(GetExpectedValueAsString(attrChange)), LogSanitiser.Sanitise(attrChange.LastImportedValue));
            }
        }

        // Remove confirmed changes from the Pending Export. A single RemoveAll against a HashSet of
        // the confirmed changes (#988) replaces the previous per-change List.Remove loop, which was
        // O(n) per removal (List.Remove does a linear search-and-shift) - O(n²) for a Pending Export
        // with many confirmed changes, e.g. a large group's confirming import.
        if (result.ConfirmedChanges.Count > 0)
        {
            var confirmedChangeIds = new HashSet<PendingExportAttributeValueChange>(result.ConfirmedChanges);
            pendingExport.AttributeValueChanges.RemoveAll(ac => confirmedChangeIds.Contains(ac));
        }

        // Determine if the Pending Export should be deleted or updated
        var hasRemainingChanges = pendingExport.AttributeValueChanges.Any(ac =>
            ac.Status == PendingExportAttributeChangeStatus.Pending ||
            ac.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation ||
            ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed);

        // Reconciliation only ever runs for a Connected System Object an import actually returned and
        // matched, so a Create Pending Export reaching this point already proves the object exists on
        // the target. Any changes still outstanding once confirmation has been processed must therefore
        // travel as an Update, never (re-)sent shaped as a Create the connector would reject.
        TransitionCreateToUpdateOnceObjectConfirmed(pendingExport, hasRemainingChanges);

        if (!hasRemainingChanges && !pendingExport.ReEnablesAccount)
        {
            result.PendingExportDeleted = true;
            result.PendingExportToDelete = pendingExport;
        }
        else
        {
            UpdatePendingExportStatus(pendingExport);
            result.PendingExportToUpdate = pendingExport;
        }
    }

    /// <summary>
    /// Decides, for one page of Pending Export reconciliation, which attribute values are asked about rather than loaded
    /// (#2669). A large group's member attribute would otherwise bring every member's value into memory for a handful of
    /// changes: on a 500,000-user, 25,000-group run, two pages loaded 761,000 and 1.73 million values.
    /// <para>
    /// A Connected System Object's attribute is probed when it is a multi-valued reference attribute (not a naming
    /// attribute, an External ID or a Secondary External ID, which are read beyond the verdict), and every change awaiting
    /// confirmation on it can be put as a question the database answers exactly through an index:
    /// </para>
    /// <list type="bullet">
    /// <item>a change naming an object (<c>ResolvedReferenceCsoId</c>) is sought by that id among resolved rows, since a
    /// resolved row names its object by id alone (<see cref="ValueExistsOnCso"/>), and by its strings among unresolved
    /// rows: exactly on a case-exact attribute; ignoring case otherwise, and then only when ASCII and the database folds
    /// case as JIM does (<paramref name="databaseFoldsCaseLikeIdentifierKey"/>), so a non-ASCII string, whose folding the
    /// database need not share, loads its pair in full;</item>
    /// <item>a change naming no object matches resolved rows by the string they keep too, and the probe finds strings
    /// among unresolved rows only (no index holds a resolved row's string, #2871), so such a change loads its pair in
    /// full, on a case-exact attribute as on any other;</item>
    /// <item>a change whose verdict depends on the value count (empty, RemoveAll, a whole-set Update) asks for the count,
    /// capped at two.</item>
    /// </list>
    /// <para>
    /// Anything else loads in full, as before: one change that cannot be put as a question takes its whole pair with it.
    /// </para>
    /// </summary>
    /// <param name="pendingExports">The Pending Exports of the page's Connected System Objects.</param>
    /// <param name="databaseFoldsCaseLikeIdentifierKey">Whether the database's <c>lower()</c> folds case as
    /// <see cref="IdentifierKey"/> does (<c>ISyncRepository.DoesDatabaseFoldCaseLikeIdentifierKeyAsync</c>).</param>
    public static ReconciliationProbePlan PlanReconciliationProbes(IEnumerable<PendingExport> pendingExports, bool databaseFoldsCaseLikeIdentifierKey)
    {
        var questions = new List<ReconciliationProbeQuestion>();
        var fullLoadPairCount = 0;
        var fullLoadPairCountsByReason = new Dictionary<ReconciliationProbeFallbackReason, int>();

        foreach (var pendingExport in pendingExports)
        {
            if (pendingExport.ConnectedSystemObjectId is not { } connectedSystemObjectId)
                continue;

            var pairs = pendingExport.AttributeValueChanges
                .Where(IsAwaitingConfirmation)
                .GroupBy(c => c.AttributeId)
                .Where(pair => pair.Any(c => c.Attribute is { Type: AttributeDataType.Reference, AttributePlurality: AttributePlurality.MultiValued }));

            foreach (var pair in pairs)
            {
                var question = TryPutAsQuestion(connectedSystemObjectId, pair.Key, pair.ToList(), databaseFoldsCaseLikeIdentifierKey,
                    out var fallbackReason);
                if (question != null)
                {
                    questions.Add(question);
                }
                else
                {
                    fullLoadPairCount++;
                    fullLoadPairCountsByReason[fallbackReason] = fullLoadPairCountsByReason.GetValueOrDefault(fallbackReason) + 1;
                }
            }
        }

        return new ReconciliationProbePlan
        {
            Questions = questions,
            FullLoadPairCount = fullLoadPairCount,
            FullLoadPairCountsByReason = fullLoadPairCountsByReason
        };
    }

    /// <summary>
    /// Answers reconciliation's probe questions from values the import still holds as it saved them (#2908), rather than
    /// asking the database (<c>ISyncRepository.GetReconciliationProbeValuesAsync</c>). The answer is the one the database
    /// gives, so each change is judged, and its last imported value recorded, exactly as a probe would leave them: for each
    /// question, every held row of the attribute that names one of its objects by id, and every outstanding (unresolved) row
    /// when it seeks a string, as the database's two kinds of arm return them; and the value count capped at two when a
    /// change depends on it.
    /// </summary>
    /// <remarks>
    /// The rows are a superset of what could match, which the answer's contract allows (see
    /// <see cref="ProbedAttributeValues.CandidateValues"/>): an outstanding row is offered whatever its string, so no
    /// difference between the database's and .NET's folding of case can leave out a row the engine would match. Each row
    /// is copied with only the columns the database returns (id, attribute id, <c>ReferenceValueId</c> and
    /// <c>UnresolvedReferenceValue</c>), so the engine is given exactly what a probe gives it.
    /// </remarks>
    /// <param name="questions">The questions <see cref="PlanReconciliationProbes"/> put for the objects.</param>
    /// <param name="heldValuesByConnectedSystemObjectId">Every value each object holds, as saved. Every question's object
    /// must have an entry.</param>
    public static List<ProbedAttributeValues> AnswerReconciliationProbes(IEnumerable<ReconciliationProbeQuestion> questions,
        IReadOnlyDictionary<Guid, IReadOnlyList<ConnectedSystemObjectAttributeValue>> heldValuesByConnectedSystemObjectId)
    {
        var answers = new List<ProbedAttributeValues>();
        foreach (var question in questions)
        {
            if (!heldValuesByConnectedSystemObjectId.TryGetValue(question.ConnectedSystemObjectId, out var heldValues))
                throw new ReconciliationProbeIncompleteException(
                    $"No values are held for Connected System Object {question.ConnectedSystemObjectId}, so its probe question on attribute " +
                    $"{question.AttributeId} cannot be answered from them.");

            var referenceIds = question.ReferenceIds as IReadOnlySet<Guid> ?? question.ReferenceIds.ToHashSet();
            var seeksStrings = question.ExactValues.Count + question.CaseInsensitiveValues.Count > 0;
            var candidates = new List<ConnectedSystemObjectAttributeValue>();
            var count = 0;
            foreach (var row in heldValues.Where(row => row.AttributeId == question.AttributeId))
            {
                count++;
                var isCandidate = row.ReferenceValueId is { } referenceId
                    ? referenceIds.Contains(referenceId)
                    : seeksStrings && row.UnresolvedReferenceValue != null;
                if (isCandidate)
                    candidates.Add(new ConnectedSystemObjectAttributeValue
                    {
                        Id = row.Id,
                        AttributeId = row.AttributeId,
                        ReferenceValueId = row.ReferenceValueId,
                        UnresolvedReferenceValue = row.UnresolvedReferenceValue
                    });
            }

            answers.Add(new ProbedAttributeValues
            {
                ConnectedSystemObjectId = question.ConnectedSystemObjectId,
                AttributeId = question.AttributeId,
                ProbedChangeIds = question.ChangeIds,
                CandidateValues = candidates,
                CappedValueCount = question.NeedsCount ? Math.Min(count, 2) : null
            });
        }

        return answers;
    }

    private static bool IsAwaitingConfirmation(PendingExportAttributeValueChange change) =>
        change.Status is PendingExportAttributeChangeStatus.ExportedPendingConfirmation or PendingExportAttributeChangeStatus.ExportedNotConfirmed;

    /// <summary>
    /// Whether a change is an exported removal of a reference to an object the import learned the target deleted (#3053). A
    /// target that deletes an object drops it from everything that referred to it, and need report no change on those
    /// objects: Microsoft Entra ID reports none on a group whose member it deleted, and JIM's own removal, sent after the
    /// delete, finds the member already gone. Nothing can still refer to an object the target deleted, so the deletion
    /// confirms the removal, whatever JIM still holds for the referring object.
    /// </summary>
    public static bool IsRemovalOfReferenceToDeletedObject(PendingExportAttributeValueChange change, IReadOnlySet<Guid>? deletedObjectIds) =>
        deletedObjectIds is { Count: > 0 }
        && change.ChangeType == PendingExportAttributeChangeType.Remove
        && IsAwaitingConfirmation(change)
        && change.ResolvedReferenceCsoId is { } target
        && deletedObjectIds.Contains(target);

    /// <summary>
    /// Confirms only the exported removals of references to objects the target deleted (<see cref="IsRemovalOfReferenceToDeletedObject"/>),
    /// for a Connected System Object the import did not return, so has nothing else to judge it by: its other changes are
    /// left exactly as they are. The Pending Export is to be deleted when nothing else remains, as reconciliation deletes one.
    /// A Parked or Executing Pending Export, or one that is not an Update, is left alone.
    /// </summary>
    public static void ConfirmRemovalsOfReferencesToDeletedObjects(PendingExport pendingExport, IReadOnlySet<Guid> deletedObjectIds,
        PendingExportReconciliationResult result)
    {
        if (pendingExport.Status is PendingExportStatus.Parked or PendingExportStatus.Executing ||
            pendingExport.ChangeType != PendingExportChangeType.Update)
            return;

        var confirmed = pendingExport.AttributeValueChanges.Where(change => IsRemovalOfReferenceToDeletedObject(change, deletedObjectIds)).ToList();
        if (confirmed.Count == 0)
            return;

        result.ConfirmedChanges.AddRange(confirmed);
        var confirmedChanges = new HashSet<PendingExportAttributeValueChange>(confirmed);
        pendingExport.AttributeValueChanges.RemoveAll(confirmedChanges.Contains);

        var hasRemainingChanges = pendingExport.AttributeValueChanges.Any(change =>
            change.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedPendingConfirmation
                or PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        if (!hasRemainingChanges && !pendingExport.ReEnablesAccount)
        {
            result.PendingExportDeleted = true;
            result.PendingExportToDelete = pendingExport;
        }
        else
        {
            UpdatePendingExportStatus(pendingExport);
            result.PendingExportToUpdate = pendingExport;
        }
    }

    /// <summary>
    /// The question for one attribute of one object, or null when any of its changes cannot be put as one (see
    /// <see cref="PlanReconciliationProbes"/>), with <paramref name="fallbackReason"/> saying why the first such change
    /// could not.
    /// </summary>
    private static ReconciliationProbeQuestion? TryPutAsQuestion(Guid connectedSystemObjectId, int attributeId,
        List<PendingExportAttributeValueChange> changes, bool databaseFoldsCaseLikeIdentifierKey,
        out ReconciliationProbeFallbackReason fallbackReason)
    {
        fallbackReason = default;
        var referenceIds = new HashSet<Guid>();
        var exactValues = new HashSet<string>(StringComparer.Ordinal);
        var caseInsensitiveValues = new HashSet<string>(StringComparer.Ordinal);
        var needsCount = false;

        foreach (var change in changes)
        {
            var attribute = (ConnectedSystemObjectTypeAttribute?)change.Attribute;
            if (attribute is not { Type: AttributeDataType.Reference, AttributePlurality: AttributePlurality.MultiValued } ||
                attribute.IsExternalId || attribute.IsSecondaryExternalId || ObjectNaming.ConnectedSystemNameRank(attribute.Name) >= 0)
            {
                fallbackReason = ReconciliationProbeFallbackReason.IdentifierOrNamingAttribute;
                return null;
            }

            // Confirmed whatever the import shows (#2021): nothing to ask.
            if (IsConnectorDefinedClear(change))
                continue;

            var countOnly = change.ChangeType == PendingExportAttributeChangeType.RemoveAll ||
                            (change.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update &&
                             IsPendingChangeEmpty(change));
            needsCount |= countOnly || IsWholeSetUpdate(change);
            if (countOnly || change.ChangeType is not (PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update
                    or PendingExportAttributeChangeType.Remove))
                continue;

            if (change.ResolvedReferenceCsoId is { } referenceId)
                referenceIds.Add(referenceId);

            var strings = new[] { change.UnresolvedReferenceValue, change.StringValue }.Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();
            if (strings.Count == 0)
                continue;

            // A resolved row the change matches by its string (it names no object) is found by no question (#2871).
            if (!change.ResolvedReferenceCsoId.HasValue)
            {
                fallbackReason = ReconciliationProbeFallbackReason.NamesNoObject;
                return null;
            }

            if (attribute.CaseExact)
            {
                exactValues.UnionWith(strings);
                continue;
            }

            if (!databaseFoldsCaseLikeIdentifierKey || !strings.All(IsAscii))
            {
                fallbackReason = !databaseFoldsCaseLikeIdentifierKey ? ReconciliationProbeFallbackReason.DatabaseFoldsCaseDifferently
                    : ReconciliationProbeFallbackReason.NonAsciiValue;
                return null;
            }

            caseInsensitiveValues.UnionWith(strings);
        }

        return new ReconciliationProbeQuestion
        {
            ConnectedSystemObjectId = connectedSystemObjectId,
            AttributeId = attributeId,
            ChangeIds = changes.Select(c => c.Id).ToHashSet(),
            ReferenceIds = referenceIds,
            ExactValues = exactValues,
            CaseInsensitiveValues = caseInsensitiveValues,
            NeedsCount = needsCount
        };
    }

    private static bool IsAscii(string value) => value.All(character => character < 0x80);

    /// <summary>
    /// Set-free equivalent of <see cref="IsAttributeChangeConfirmed(Dictionary{int, List{ConnectedSystemObjectAttributeValue}}, PendingExportAttributeValueChange)"/>
    /// over probed values (#2669): the same verdict for every change type, with the candidate rows standing in for the
    /// attribute's values in the value comparison (they include every row it could match) and the capped count standing in
    /// for the value count. Fails rather than judge a change the probe was not asked about, or a count it was not given.
    /// The value comparison is <see cref="ValueExistsOnCso"/>'s, answered from the lookup's index (#2850).
    /// </summary>
    private static bool IsAttributeChangeConfirmedOverProbe(ProbedValueLookup lookup, PendingExportAttributeValueChange attrChange)
    {
        var probed = lookup.Probed;
        if (!probed.ProbedChangeIds.Contains(attrChange.Id))
            throw new ReconciliationProbeIncompleteException(
                $"Attribute change {attrChange.Id} on attribute {attrChange.AttributeId} of Connected System Object {probed.ConnectedSystemObjectId} " +
                "was not among the changes its values were probed for, so its verdict cannot be decided from them.");

        if (attrChange.Attribute == null)
            return false;

        // An empty connector-defined value lets Exchange decide, so whatever the import shows is what was asked for (#2021).
        if (IsConnectorDefinedClear(attrChange))
            return true;

        switch (attrChange.ChangeType)
        {
            case PendingExportAttributeChangeType.Add:
            case PendingExportAttributeChangeType.Update:
                if (IsPendingChangeEmpty(attrChange))
                    return ProbedCount(probed, attrChange) == 0;

                // An Update against a multi-valued attribute is confirmed only when it holds exactly that value (#2182).
                if (IsWholeSetUpdate(attrChange) && ProbedCount(probed, attrChange) != 1)
                    return false;

                return lookup.ValueExists(attrChange);

            case PendingExportAttributeChangeType.Remove:
                return !lookup.ValueExists(attrChange);

            case PendingExportAttributeChangeType.RemoveAll:
                return ProbedCount(probed, attrChange) == 0;

            default:
                return false;
        }
    }

    private static int ProbedCount(ProbedAttributeValues probed, PendingExportAttributeValueChange attrChange) =>
        probed.CappedValueCount ?? throw new ReconciliationProbeIncompleteException(
            $"Attribute change {attrChange.Id} ({attrChange.ChangeType}) on attribute {attrChange.AttributeId} of Connected System Object " +
            $"{probed.ConnectedSystemObjectId} depends on how many values the attribute holds, and its values were probed without the count.");

    /// <summary>
    /// What the import showed for one change judged over probed values (#2669), recorded as its last imported value: the
    /// stored values matching it (with a note when a whole-set Update found others beside it), that its value is absent,
    /// or, for a change judged by the count alone, how many values are held. Bounded by the change, never the attribute's
    /// whole value set, which for a group is its whole membership. The matching rows are looked up (#2850), in the order
    /// the probe returned them.
    /// </summary>
    internal static string GetProbedImportedValueAsString(ProbedValueLookup lookup, PendingExportAttributeValueChange attrChange)
    {
        var probed = lookup.Probed;
        var countOnly = attrChange.ChangeType == PendingExportAttributeChangeType.RemoveAll ||
                        (attrChange.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update &&
                         IsPendingChangeEmpty(attrChange));
        if (countOnly)
        {
            return ProbedCount(probed, attrChange) switch
            {
                0 => "(no values)",
                1 => "(1 value)",
                _ => "(2 or more values)"
            };
        }

        var matched = lookup.RowsMatching(attrChange)
            .Select(row => row.UnresolvedReferenceValue ?? row.ReferenceValueId?.ToString())
            .Where(value => value != null)
            .ToList();
        if (matched.Count == 0)
            return "(value not present)";

        var shown = string.Join(", ", matched);
        return IsWholeSetUpdate(attrChange) && probed.CappedValueCount > matched.Count ? shown + " (and other values)" : shown;
    }

    /// <summary>
    /// The probed values of one attribute of one Connected System Object (#2669), ready for judging each of its changes in
    /// time bounded by the change rather than by the attribute's candidate rows (#2850): the verdict from a
    /// <see cref="AttributeValueIndex"/> over the rows, and the rows a change matches from their positions by referenced
    /// object and by string. Both are built at most once, on first use, and only for what is asked. One is made per
    /// attribute for one call of <see cref="ReconcileCsoAgainstPendingExport"/> and never shared, so its lazy state needs
    /// no synchronisation.
    /// </summary>
    /// <remarks>
    /// The candidate rows carry no attribute definition (the probe reads only their ids and reference fields), so both
    /// structures take their data type and comparison from the attribute of the first change that asks. Every answer is
    /// still the linear comparison's for every change: a later change whose attribute types or compares differently is
    /// answered by that comparison itself, through <see cref="ValueExistsInIndex"/>'s fallback for the verdict and
    /// <see cref="RowsMatching"/>'s for the rows. The planner probes only multi-valued reference attributes, so in practice
    /// every change of a probed attribute shares one definition and the fallback never runs.
    /// </remarks>
    internal sealed class ProbedValueLookup(ProbedAttributeValues probed)
    {
        private AttributeValueIndex? _valueIndex;
        private ReferenceRowPositions? _referenceRowPositions;

        /// <summary>
        /// What the probe returned for the attribute.
        /// </summary>
        public ProbedAttributeValues Probed { get; } = probed;

        /// <summary>
        /// Whether a value of the change is among the candidate rows: <see cref="ValueExistsOnCso"/> over them.
        /// </summary>
        public bool ValueExists(PendingExportAttributeValueChange change)
        {
            _valueIndex ??= BuildAttributeValueIndex(change.Attribute?.Type ?? AttributeDataType.NotSet, Probed.CandidateValues, change.Attribute);
            return ValueExistsInIndex(_valueIndex, change);
        }

        /// <summary>
        /// The candidate rows holding the change's value, in the order the probe returned them: those for which
        /// <see cref="ValueExistsOnCso"/> over the row alone holds. A reference change compared as the positions were built
        /// is answered from them, by <see cref="ReferenceRowMatches"/>'s rule; any other change by the comparison itself.
        /// </summary>
        public IEnumerable<ConnectedSystemObjectAttributeValue> RowsMatching(PendingExportAttributeValueChange change)
        {
            if (change.Attribute?.Type != AttributeDataType.Reference)
                return Probed.CandidateValues.Where(row => ValueExistsOnCso([row], change));

            var comparer = AttributeValueComparison.ComparerFor(change.Attribute);
            _referenceRowPositions ??= new ReferenceRowPositions(Probed.CandidateValues, comparer);
            if (!ReferenceEquals(_referenceRowPositions.Comparer, comparer))
                return Probed.CandidateValues.Where(row => ValueExistsOnCso([row], change));

            return _referenceRowPositions.PositionsMatching(change).Select(position => Probed.CandidateValues[position]);
        }
    }

    /// <summary>
    /// The positions of a list of reference rows by what <see cref="ReferenceRowMatches"/> matches them on (#2850): resolved
    /// rows by the object they reference and by the string they retain, unresolved rows by their string, the strings under
    /// one comparer. A change's matching rows are then found by key, never by a scan of the rows.
    /// </summary>
    private sealed class ReferenceRowPositions
    {
        private readonly Dictionary<Guid, List<int>> _resolvedRowsByReferenceId = new();
        private readonly Dictionary<string, List<int>> _resolvedRowsByString;
        private readonly Dictionary<string, List<int>> _unresolvedRowsByString;

        public ReferenceRowPositions(IReadOnlyList<ConnectedSystemObjectAttributeValue> rows, StringComparer comparer)
        {
            Comparer = comparer;
            _resolvedRowsByString = new Dictionary<string, List<int>>(comparer);
            _unresolvedRowsByString = new Dictionary<string, List<int>>(comparer);

            for (var position = 0; position < rows.Count; position++)
            {
                var row = rows[position];
                if (row.ReferenceValueId is { } referenceId)
                    AddPosition(_resolvedRowsByReferenceId, referenceId, position);
                if (row.UnresolvedReferenceValue is { } value)
                    AddPosition(row.ReferenceValueId.HasValue ? _resolvedRowsByString : _unresolvedRowsByString, value, position);
            }
        }

        /// <summary>
        /// How the strings are keyed: a change compared any other way cannot be answered from these positions.
        /// </summary>
        public StringComparer Comparer { get; }

        /// <summary>
        /// The positions of the rows <see cref="ReferenceRowMatches"/> matches the change to, ascending and each once. A change
        /// naming an object matches resolved rows by that object alone and unresolved rows by either string it carries; a
        /// change naming none matches every row by its strings.
        /// </summary>
        public List<int> PositionsMatching(PendingExportAttributeValueChange change)
        {
            var positions = new List<int>();
            var namesAnObject = change.ResolvedReferenceCsoId.HasValue;
            if (change.ResolvedReferenceCsoId is { } referenceId && _resolvedRowsByReferenceId.TryGetValue(referenceId, out var byReferenceId))
                positions.AddRange(byReferenceId);

            AddPositionsOf(change.UnresolvedReferenceValue);
            AddPositionsOf(change.StringValue);

            // A row can match by both strings: sorted and taken once, as a filter over the rows yields it.
            positions.Sort();
            var distinctCount = 0;
            for (var i = 0; i < positions.Count; i++)
            {
                if (distinctCount == 0 || positions[i] != positions[distinctCount - 1])
                    positions[distinctCount++] = positions[i];
            }

            positions.RemoveRange(distinctCount, positions.Count - distinctCount);
            return positions;

            void AddPositionsOf(string? value)
            {
                if (string.IsNullOrEmpty(value))
                    return;
                if (_unresolvedRowsByString.TryGetValue(value, out var unresolved))
                    positions.AddRange(unresolved);
                if (!namesAnObject && _resolvedRowsByString.TryGetValue(value, out var resolved))
                    positions.AddRange(resolved);
            }
        }

        private static void AddPosition<TKey>(Dictionary<TKey, List<int>> positionsByKey, TKey key, int position) where TKey : notnull
        {
            if (!positionsByKey.TryGetValue(key, out var positions))
            {
                positions = [];
                positionsByKey[key] = positions;
            }

            positions.Add(position);
        }
    }

    /// <summary>
    /// A change sent with an interim value because an Initial Password follows the Create (#2039), still awaiting the
    /// confirming import that judges it: the only kind of change <see cref="HoldOrReleaseChangeAwaitingInitialPassword"/>
    /// applies to. Every other change, including one that carries the flag but has since left
    /// <see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>, is reconciled as it always was.
    /// </summary>
    public static bool IsAwaitingInitialPassword(PendingExportAttributeValueChange change) =>
        change.AwaitsInitialPassword && change.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation;

    /// <summary>
    /// A connector-defined change export staging handed to the Exchange queue (#2021), still awaiting the confirming
    /// import that judges it: the only kind of change <see cref="HoldOrReleaseChangeAwaitingExchange"/> applies to.
    /// Every other change, including one that carries the flag but has since left
    /// <see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>, is reconciled as it always was.
    /// </summary>
    public static bool IsAwaitingExchange(PendingExportAttributeValueChange change) =>
        change.AwaitsExchange && change.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation;

    /// <summary>
    /// The instant an import judges settling from (#3210): an export sent after it is still inside the window the Connected
    /// System's Connector declares (<see cref="JIM.Models.Interfaces.IConnectorExportSettling"/>). Null when the Connector
    /// declares no window, or one of no length, so nothing is held.
    /// </summary>
    /// <param name="exportSettlingWindow">The window the Connector declares, or null.</param>
    /// <param name="importStartedReadingAt">When the import began reading the Connected System (UTC). What an import
    /// returns can be as old as that, so the window is measured back from it and not from when a change is judged.</param>
    public static DateTime? GetExportSettlingCutoff(TimeSpan? exportSettlingWindow, DateTime importStartedReadingAt) =>
        exportSettlingWindow is { } window && window > TimeSpan.Zero ? importStartedReadingAt - window : null;

    /// <summary>
    /// Whether an unconfirmed change was exported too recently for an eventually consistent Connected System to be expected
    /// to show it (#3210): it is still awaiting its first verdict since it was last sent, and it was last sent after
    /// <paramref name="exportSettlingCutoff"/>. A change with no record of when it was sent cannot be shown to be inside
    /// the window, and a change an earlier import already reported as not confirmed keeps that report; both are judged as
    /// they always were. Always false when the Connector declares no window (a null cutoff).
    /// </summary>
    public static bool IsInsideExportSettlingWindow(PendingExportAttributeValueChange change, DateTime? exportSettlingCutoff) =>
        exportSettlingCutoff is { } cutoff
        && change.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation
        && change.LastExportedAt is { } lastExportedAt
        && lastExportedAt > cutoff;

    /// <summary>
    /// Whether an exported Create a complete read did not list was sent too recently for an eventually consistent Connected
    /// System to be expected to list the object (#3210): any of its changes is inside the window
    /// (<see cref="IsInsideExportSettlingWindow"/>), which is to say the Create was last sent after
    /// <paramref name="exportSettlingCutoff"/>. Judged from the changes' <see cref="PendingExportAttributeValueChange.LastExportedAt"/>,
    /// which every export path stamps on what it sent, and not from the Pending Export's
    /// <see cref="PendingExport.LastAttemptedAt"/>, which is when a batch was marked Executing and is stamped for a failed
    /// or deferred attempt too. A Create with no record of when it was sent cannot be shown to be inside the window, so it
    /// is judged as it always was. Always false, without reading a change, when the Connector declares no window (a null
    /// cutoff).
    /// </summary>
    public static bool IsExportedCreateInsideExportSettlingWindow(PendingExport pendingExport, DateTime? exportSettlingCutoff)
    {
        if (exportSettlingCutoff == null)
            return false;

        foreach (var change in pendingExport.AttributeValueChanges)
        {
            if (IsInsideExportSettlingWindow(change, exportSettlingCutoff))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Decides an unconfirmed connector-defined change Exchange may still owe (#2021, PRD requirement 12). The directory
    /// write did not make it: export staging queued the declared state for the Exchange delivery lane, and only Exchange
    /// acting on it, then an import reading what Exchange stamped, can confirm it.
    /// <list type="bullet">
    /// <item><b>Held</b> while the Connected System Object has a change on the Exchange queue in any status (Pending or
    /// Delivering on its way, Parked waiting for a person, Refused holding until the declared state changes): left exactly as it is, neither retried (re-sending would only re-stage the same declared state) nor
    /// reported as unconfirmed. Returns true.</item>
    /// <item><b>Released</b> once the object has none (the lane deletes a delivered change; a withdrawn or deleted one
    /// goes too): the flag is cleared and false is returned, so the caller judges it as any other unconfirmed change,
    /// against what the import now shows. A change that reaches here was not confirmed, so it is reported and sent
    /// again, which re-stages it on the queue.</item>
    /// </list>
    /// A caller that did not look up the queue (<paramref name="connectedSystemObjectIdsWithExchangeChange"/> null) gets
    /// a hold, the safe side of not knowing.
    /// </summary>
    /// <returns>True when the change is held; false when it is not awaiting Exchange, or has been released.</returns>
    private static bool HoldOrReleaseChangeAwaitingExchange(
        Guid connectedSystemObjectId,
        PendingExportAttributeValueChange attrChange,
        IReadOnlySet<Guid>? connectedSystemObjectIdsWithExchangeChange,
        PendingExportReconciliationResult result)
    {
        if (!IsAwaitingExchange(attrChange))
            return false;

        if (connectedSystemObjectIdsWithExchangeChange == null || connectedSystemObjectIdsWithExchangeChange.Contains(connectedSystemObjectId))
        {
            result.HeldForExchangeChanges.Add(attrChange);
            Log.Debug("HoldOrReleaseChangeAwaitingExchange: Attribute change {AttrChangeId} (Attr: {AttrName}) on CSO {CsoId} is still on the " +
                "Exchange queue; held, not retried", attrChange.Id, attrChange.Attribute?.Name ?? "unknown", connectedSystemObjectId);
            return true;
        }

        attrChange.AwaitsExchange = false;
        Log.Debug("HoldOrReleaseChangeAwaitingExchange: Attribute change {AttrChangeId} (Attr: {AttrName}) on CSO {CsoId} is no longer on the " +
            "Exchange queue; released to be judged against what the import shows", attrChange.Id, attrChange.Attribute?.Name ?? "unknown",
            connectedSystemObjectId);
        return false;
    }

    /// <summary>
    /// Decides an unconfirmed change the Connector wrote with an interim value until an Initial Password is delivered
    /// (#2039): Active Directory was given the account disabled, and the password's delivery is what enables it, so the
    /// import seeing the interim value is expected rather than a failed write.
    /// <list type="bullet">
    /// <item><b>Held</b> while a password is still owed to the account (Pending, Delivering or Parked): left exactly as
    /// it is, neither retried (Active Directory refuses to enable an account with no password) nor reported as
    /// unconfirmed. The Pending Export keeps its status, so nothing is sent; the next import judges it again.</item>
    /// <item><b>Released</b> once none is (the password expired, was withdrawn or never staged, or the object has no
    /// Metaverse Object to owe one to): back to <see cref="PendingExportAttributeChangeStatus.Pending"/> with the flag
    /// cleared, so the next export writes the asserted value as an ordinary Update. Silent: the interim value was
    /// written on purpose. Should the target still refuse it, that export fails with its own actionable error.</item>
    /// </list>
    /// A caller that did not look up owed passwords (<paramref name="metaverseObjectIdsOwedPassword"/> null) gets a
    /// hold: the account stays disabled, which harms nothing, where a release would re-send a value the target refuses.
    /// <para>
    /// Judged at every import of the Connected System, whether or not the import returned the account: through
    /// <see cref="ReconcileCsoAgainstPendingExport"/> when it did, and through
    /// <see cref="JudgeChangesAwaitingInitialPasswordNotReconciled"/> when it did not.
    /// </para>
    /// </summary>
    private static void HoldOrReleaseChangeAwaitingInitialPassword(
        Guid connectedSystemObjectId,
        Guid? connectedSystemObjectMetaverseObjectId,
        PendingExportAttributeValueChange attrChange,
        IReadOnlySet<Guid>? metaverseObjectIdsOwedPassword,
        PendingExportReconciliationResult result)
    {
        var passwordOwed = connectedSystemObjectMetaverseObjectId is { } metaverseObjectId &&
            (metaverseObjectIdsOwedPassword == null || metaverseObjectIdsOwedPassword.Contains(metaverseObjectId));

        if (passwordOwed)
        {
            result.HeldChanges.Add(attrChange);
            Log.Debug("HoldOrReleaseChangeAwaitingInitialPassword: Attribute change {AttrChangeId} (Attr: {AttrName}) on CSO {CsoId} holds an interim value " +
                "until its Initial Password is delivered; held, not retried",
                attrChange.Id, attrChange.Attribute?.Name ?? "unknown", connectedSystemObjectId);
            return;
        }

        attrChange.Status = PendingExportAttributeChangeStatus.Pending;
        attrChange.AwaitsInitialPassword = false;
        result.ReleasedChanges.Add(attrChange);
        Log.Debug("HoldOrReleaseChangeAwaitingInitialPassword: Attribute change {AttrChangeId} (Attr: {AttrName}) on CSO {CsoId} held an interim value, " +
            "and no Initial Password is owed any more; released to be written as an ordinary Update",
            attrChange.Id, attrChange.Attribute?.Name ?? "unknown", connectedSystemObjectId);
    }

    /// <summary>
    /// Judges the changes a Pending Export holds until an Initial Password is delivered when the import that has just run
    /// did not return its Connected System Object, and so did not reconcile it (#2039). A Full Import skips an unchanged
    /// account by its content hash, and a Delta Import never returns one, so a hold whose password then expires or is
    /// cancelled (a change to the password, not the account), or is delivered without enabling the account, would
    /// otherwise never be judged again: the account would stay disabled, nothing would be reported, and Drift Detection
    /// would skip the object for ever.
    /// <para>
    /// Each held change is held or released exactly as <see cref="ReconcileCsoAgainstPendingExport"/> would
    /// (<see cref="HoldOrReleaseChangeAwaitingInitialPassword"/>). Nothing else is touched: the import did not read the
    /// account, so the values JIM holds for it may predate the export, and confirming or retrying any other change
    /// against them would be a guess. The same Pending Exports are excluded as there: Parked and Executing are never
    /// touched, and a Failed one awaits an administrator.
    /// </para>
    /// <para>
    /// After a release the Pending Export's status follows its changes as it does there, so the released change goes
    /// out on the next export, except for a Create no import has confirmed yet: confirming a Create is what turns it
    /// into an Update, and without that proof a Pending Create would be sent again to an object that may already exist.
    /// It keeps its status, and the released change goes out once an import confirms the Create.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemObjectId">The Connected System Object the Pending Export writes to.</param>
    /// <param name="metaverseObjectId">The Metaverse Object it is joined to, or null when it is joined to none (and then
    /// nothing is owed).</param>
    /// <param name="pendingExport">The object's Pending Export, holding at least one such change.</param>
    /// <param name="result">Receives the held and released changes, and the Pending Export to persist when anything was
    /// released.</param>
    /// <param name="metaverseObjectIdsOwedPassword">The Metaverse Objects still owed a password on this Connected System.</param>
    public void JudgeChangesAwaitingInitialPasswordNotReconciled(
        Guid connectedSystemObjectId,
        Guid? metaverseObjectId,
        PendingExport pendingExport,
        PendingExportReconciliationResult result,
        IReadOnlySet<Guid> metaverseObjectIdsOwedPassword)
    {
        ArgumentNullException.ThrowIfNull(pendingExport);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(metaverseObjectIdsOwedPassword);

        if (pendingExport.Status is PendingExportStatus.Parked or PendingExportStatus.Executing)
        {
            Log.Debug("JudgeChangesAwaitingInitialPasswordNotReconciled: Pending Export {ExportId} status is {Status}; its held change(s) are left as they are",
                pendingExport.Id, pendingExport.Status);
            return;
        }

        foreach (var heldChange in pendingExport.AttributeValueChanges.Where(IsAwaitingInitialPassword).ToList())
            HoldOrReleaseChangeAwaitingInitialPassword(connectedSystemObjectId, metaverseObjectId, heldChange, metaverseObjectIdsOwedPassword, result);

        if (result.ReleasedChanges.Count == 0)
            return;

        if (pendingExport.ChangeType != PendingExportChangeType.Create)
            UpdatePendingExportStatus(pendingExport);

        result.PendingExportToUpdate = pendingExport;
    }

    /// <summary>
    /// Judges the connector-defined changes a Pending Export holds while Exchange may still owe them (#2021) when the
    /// import that has just run did not return the Connected System Object, and the caller has established that the
    /// object has no change left on the Exchange queue. A queued change withdrawn or deleted without Exchange touching
    /// the object changes nothing a Delta Import would report, and a Full Import skips the unchanged object by its hash,
    /// so without this the hold would wait for ever on a queued change that no longer exists.
    /// <para>
    /// Each such change is judged against the object's last imported value, which for a connector-defined attribute is
    /// exactly what an import last read: optimistic apply never records one. Shown, it is confirmed; otherwise it is
    /// released as reconciliation releases it (<see cref="HoldOrReleaseChangeAwaitingExchange"/>) and not confirmed, so
    /// the next export sends it again and re-stages it. Nothing else is touched: the import did not read the object, and
    /// confirming or retrying a directory attribute against values that may predate the export would be a guess.
    /// </para>
    /// <para>
    /// The Pending Exports reconciliation leaves alone are left alone here too (Parked and Executing), and so is a Create
    /// no import has confirmed: confirming a Create is what turns it into an Update, and sent again it would create the
    /// object a second time. Its held change is judged by the import that confirms the Create.
    /// </para>
    /// </summary>
    public void JudgeChangesAwaitingExchangeNotReconciled(ConnectedSystemObject connectedSystemObject, PendingExport pendingExport, PendingExportReconciliationResult result)
    {
        ArgumentNullException.ThrowIfNull(connectedSystemObject);
        ArgumentNullException.ThrowIfNull(pendingExport);
        ArgumentNullException.ThrowIfNull(result);

        if (pendingExport.Status is PendingExportStatus.Parked or PendingExportStatus.Executing || pendingExport.ChangeType == PendingExportChangeType.Create)
        {
            Log.Debug("JudgeChangesAwaitingExchangeNotReconciled: Pending Export {ExportId} ({ChangeType}, {Status}) is left for the import that " +
                "reconciles it; its change(s) awaiting Exchange are left as they are", pendingExport.Id, pendingExport.ChangeType, pendingExport.Status);
            return;
        }

        var held = pendingExport.AttributeValueChanges.Where(IsAwaitingExchange).ToList();
        if (held.Count == 0)
            return;

        var attrValuesByAttrId = connectedSystemObject.AttributeValues
            .GroupBy(av => av.AttributeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var change in held)
        {
            if (IsAttributeChangeConfirmed(attrValuesByAttrId, change))
            {
                result.ConfirmedChanges.Add(change);
                continue;
            }

            // Not on the queue any more (the caller established that), so the hold releases.
            change.AwaitsExchange = false;
            change.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;
            change.LastImportedValue = GetImportedValueAsString(attrValuesByAttrId, change);
            result.RetryChanges.Add(change);
        }

        if (result.ConfirmedChanges.Count > 0)
        {
            var confirmed = new HashSet<PendingExportAttributeValueChange>(result.ConfirmedChanges);
            pendingExport.AttributeValueChanges.RemoveAll(confirmed.Contains);
        }

        var hasRemainingChanges = pendingExport.AttributeValueChanges.Any(ac =>
            ac.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedPendingConfirmation
                or PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        if (!hasRemainingChanges && !pendingExport.ReEnablesAccount)
        {
            result.PendingExportDeleted = true;
            result.PendingExportToDelete = pendingExport;
            return;
        }

        UpdatePendingExportStatus(pendingExport);
        result.PendingExportToUpdate = pendingExport;
    }

    /// <summary>
    /// Whether a change is one an import of an eventually consistent Connected System judges for settling (#3224):
    /// exported and not judged since (<see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>), and
    /// held neither until an Initial Password is delivered (#2039) nor while Exchange may still owe it (#2021), each of
    /// which has a judge of its own.
    /// </summary>
    public static bool IsAwaitingConfirmationForSettling(PendingExportAttributeValueChange change) =>
        change.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation && !change.AwaitsInitialPassword && !change.AwaitsExchange;

    /// <summary>
    /// Whether a change is one an import found not confirmed and the next export has still to send again
    /// (<see cref="PendingExportAttributeChangeStatus.ExportedNotConfirmed"/>), held neither until an Initial Password is
    /// delivered (#2039) nor while Exchange may still owe it (#2021): every import of its Connected System judges it and,
    /// until one shows it, reports it again (#3247).
    /// </summary>
    public static bool IsFoundNotConfirmed(PendingExportAttributeValueChange change) =>
        change.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed && !change.AwaitsInitialPassword && !change.AwaitsExchange;

    /// <summary>
    /// Judges the changes a Pending Export has awaiting confirmation when the import that has just run did not return its
    /// Connected System Object. An import judges a change only on an object it returns, and an import need not return one:
    /// a Delta Import returns only what changed, and an eventually consistent Connected System reports a change once, while
    /// a read of an object it cannot find yet returns nothing. Without this, a change an import found not confirmed would
    /// go unreported until the next export (#3247), and a change an eventually consistent Connected System's import held
    /// would wait for ever, neither confirmed nor reported nor sent again (#3224).
    /// <list type="bullet">
    /// <item><b>Held</b> while the change was last exported inside the Connector's settling window
    /// (<see cref="IsInsideExportSettlingWindow"/>): left exactly as it is, for the caller to state on an execution item, as
    /// reconciliation holds it.</item>
    /// <item><b>Not confirmed</b> otherwise: marked <see cref="PendingExportAttributeChangeStatus.ExportedNotConfirmed"/>
    /// (a change an earlier import found not confirmed already is), so the caller reports it and the next export sends it
    /// again, exactly as for a change an import returned and did not show.</item>
    /// </list>
    /// Never confirmed: the import did not read the object, and what JIM holds for it includes the values the export
    /// itself wrote there. Its last imported value is left as it was for the same reason.
    /// <para>
    /// Every Connector's changes found not confirmed are judged (<see cref="IsFoundNotConfirmed"/>). Changes not judged
    /// since they were last sent (<see cref="IsAwaitingConfirmationForSettling"/>) are judged only where the Connector
    /// declares a settling window (a cutoff): for any other Connector, absence from its import says nothing of them, as it
    /// always has, and the next import that returns the object judges them.
    /// </para>
    /// <para>
    /// A Create no import has confirmed is judged whole, as a complete read that does not list its object judges it
    /// (<see cref="IsExportedCreateInsideExportSettlingWindow"/>): held while any of its changes is inside the window, and
    /// otherwise every one is marked to be sent again, still as a Create, since nothing shows the object exists.
    /// </para>
    /// <para>
    /// The Pending Exports reconciliation leaves alone are left alone here too (Parked and Executing), and so is every
    /// change with a judge of its own.
    /// </para>
    /// </summary>
    public void JudgeChangesAwaitingConfirmationNotReconciled(PendingExport pendingExport, PendingExportReconciliationResult result, DateTime? exportSettlingCutoff)
    {
        ArgumentNullException.ThrowIfNull(pendingExport);
        ArgumentNullException.ThrowIfNull(result);

        if (pendingExport.Status is PendingExportStatus.Parked or PendingExportStatus.Executing)
        {
            Log.Debug("JudgeChangesAwaitingConfirmationNotReconciled: Pending Export {ExportId} status is {Status}; its change(s) awaiting " +
                "confirmation are left as they are", pendingExport.Id, pendingExport.Status);
            return;
        }

        var awaiting = pendingExport.AttributeValueChanges
            .Where(change => IsFoundNotConfirmed(change) || (exportSettlingCutoff != null && IsAwaitingConfirmationForSettling(change)))
            .ToList();
        if (awaiting.Count == 0)
            return;

        var createIsInsideTheWindow = pendingExport.ChangeType == PendingExportChangeType.Create &&
            awaiting.Any(change => IsInsideExportSettlingWindow(change, exportSettlingCutoff));

        foreach (var change in awaiting)
        {
            if (createIsInsideTheWindow || IsInsideExportSettlingWindow(change, exportSettlingCutoff))
            {
                result.HeldForSettlingChanges.Add(change);
                continue;
            }

            change.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;
            result.RetryChanges.Add(change);
        }

        Log.Debug("JudgeChangesAwaitingConfirmationNotReconciled: Pending Export {ExportId} ({ChangeType}) on CSO {CsoId}, which the import did " +
            "not return: {Held} change(s) held inside the Connector's settling window, {Retry} not confirmed and to be sent again",
            pendingExport.Id, pendingExport.ChangeType, pendingExport.ConnectedSystemObjectId, result.HeldForSettlingChanges.Count, result.RetryChanges.Count);

        if (result.RetryChanges.Count == 0)
            return;

        UpdatePendingExportStatus(pendingExport);
        result.PendingExportToUpdate = pendingExport;
    }

    /// <summary>
    /// Keeps a Pending Export's run of imports that found an exported change not confirmed (#3247;
    /// <see cref="PendingExport.NotConfirmedCount"/>) in step with what one import has just decided about it, whether by
    /// reconciling an object the import returned, by judging one it did not, or by a complete read not listing an exported
    /// Create.
    /// <list type="bullet">
    /// <item>The import found a change not confirmed (any in <see cref="PendingExportReconciliationResult.RetryChanges"/>):
    /// one more import is counted, dated <paramref name="importStartedAt"/>, and the first of the run's date is kept.</item>
    /// <item>Nothing exported is left unconfirmed (everything the import judged was confirmed, or the Pending Export is
    /// gone): the run ends.</item>
    /// <item>Otherwise (every unconfirmed change was held, for settling, for an Initial Password or for Exchange): the run
    /// is left as it is, neither counted nor ended, since a hold is no verdict.</item>
    /// </list>
    /// The caller persists the Pending Export with the rest of the result: one the import found a change on not confirmed
    /// is always in <see cref="PendingExportReconciliationResult.PendingExportToUpdate"/>, and one whose run ends here is
    /// there or deleted whenever the import confirmed anything. Returns whether the run changed.
    /// </summary>
    public static bool TrackNotConfirmedRun(PendingExport pendingExport, PendingExportReconciliationResult result, DateTime importStartedAt)
    {
        ArgumentNullException.ThrowIfNull(pendingExport);
        ArgumentNullException.ThrowIfNull(result);

        if (result.RetryChanges.Count > 0)
        {
            pendingExport.RecordNotConfirmedImport(importStartedAt);
            return true;
        }

        if (pendingExport.NotConfirmedCount != 0 && (result.PendingExportDeleted || !pendingExport.HasExportedChangeNotConfirmed()))
        {
            pendingExport.ClearNotConfirmedRun();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Determines if an attribute change has been confirmed. Convenience overload that builds
    /// a per-attribute lookup from the CSO's attribute values. For batch reconciliation of
    /// multiple attributes on the same CSO, use the dictionary-based overload to avoid
    /// repeated collection scans.
    /// </summary>
    public bool IsAttributeChangeConfirmed(ConnectedSystemObject cso, PendingExportAttributeValueChange attrChange)
    {
        var lookup = cso.AttributeValues
            .GroupBy(av => av.AttributeId)
            .ToDictionary(g => g.Key, g => g.ToList());
        return IsAttributeChangeConfirmed(lookup, attrChange);
    }

    /// <summary>
    /// Determines if an attribute change has been confirmed by comparing the exported value
    /// against a pre-built lookup of CSO attribute values. This avoids O(n) scans per attribute
    /// change when reconciling multiple changes for the same CSO.
    /// </summary>
    public bool IsAttributeChangeConfirmed(Dictionary<int, List<ConnectedSystemObjectAttributeValue>> attrValuesByAttrId, PendingExportAttributeValueChange attrChange)
    {
        if (attrChange.Attribute == null)
            return false;

        // An empty connector-defined value lets Exchange decide, so whatever the import shows is what was asked for (#2021).
        if (IsConnectorDefinedClear(attrChange))
            return true;

        attrValuesByAttrId.TryGetValue(attrChange.AttributeId, out var csoAttrValues);
        csoAttrValues ??= new List<ConnectedSystemObjectAttributeValue>();

        switch (attrChange.ChangeType)
        {
            case PendingExportAttributeChangeType.Add:
            case PendingExportAttributeChangeType.Update:
                // For Add/Update with a null/empty value (clearing a single-valued attribute),
                // confirmation means the CSO should have no values for this attribute.
                if (IsPendingChangeEmpty(attrChange))
                    return csoAttrValues.Count == 0;

                // An Update against a multi-valued attribute sets its whole value set (#2182): it is confirmed only
                // when the attribute holds exactly that value, never when the value is merely among others.
                if (IsWholeSetUpdate(attrChange) && csoAttrValues.Count != 1)
                    return false;

                // For Add/Update with a real value, the value should exist on the CSO
                return ValueExistsOnCso(csoAttrValues, attrChange);

            case PendingExportAttributeChangeType.Remove:
                // For Remove, the value should NOT exist on the CSO
                return !ValueExistsOnCso(csoAttrValues, attrChange);

            case PendingExportAttributeChangeType.RemoveAll:
                // For RemoveAll, there should be no values for this attribute
                return csoAttrValues.Count == 0;

            default:
                return false;
        }
    }

    /// <summary>
    /// Checks if the Pending Export attribute change value exists in the CSO's attribute values.
    /// Uses type-aware comparison based on the attribute's data type.
    /// </summary>
    /// <remarks>
    /// Text compares through <see cref="AttributeValueComparison"/> (#2051): an identifier (an External ID, a
    /// Secondary External ID) ignores case unless declared case-exact, because a directory reports a name in the case
    /// it stored, which need not be the case JIM wrote (#2195); every other text attribute compares exactly, so a change
    /// of case is confirmed only when the new case arrives. A reference is matched row by row as
    /// <see cref="ReferenceRowMatches"/> describes: a resolved row by the id of the object it names, an unresolved one by
    /// its string, ignoring case unless the attribute is case-exact.
    /// </remarks>
    public static bool ValueExistsOnCso(IReadOnlyList<ConnectedSystemObjectAttributeValue> csoValues, PendingExportAttributeValueChange attrChange)
    {
        if (csoValues.Count == 0)
            return false;

        var attrType = attrChange.Attribute?.Type ?? AttributeDataType.NotSet;

        return attrType switch
        {
            AttributeDataType.Text =>
                !string.IsNullOrEmpty(attrChange.StringValue) &&
                csoValues.Any(v => AttributeValueComparison.AreSame(attrChange.Attribute, v.StringValue, attrChange.StringValue)),

            AttributeDataType.Number =>
                attrChange.IntValue.HasValue &&
                csoValues.Any(v => v.IntValue == attrChange.IntValue),

            AttributeDataType.LongNumber =>
                attrChange.LongValue.HasValue &&
                csoValues.Any(v => v.LongValue == attrChange.LongValue),

            AttributeDataType.Decimal =>
                attrChange.DecimalValue.HasValue &&
                csoValues.Any(v => v.DecimalValue == attrChange.DecimalValue),

            // At the target's resolution (#2153, D2): the value sent was floored to it, and the target reports what it holds.
            AttributeDataType.DateTime =>
                attrChange.DateTimeValue.HasValue &&
                csoValues.Any(v => DateTimeAttributeValue.AreEqual(v.DateTimeValue, attrChange.DateTimeValue, attrChange.Attribute?.DateTimeResolution)),

            AttributeDataType.Binary =>
                attrChange.ByteValue != null &&
                csoValues.Any(v => v.ByteValue != null && v.ByteValue.SequenceEqual(attrChange.ByteValue)),

            AttributeDataType.Boolean =>
                attrChange.BoolValue.HasValue &&
                csoValues.Any(v => v.BoolValue == attrChange.BoolValue),

            AttributeDataType.Guid =>
                attrChange.GuidValue.HasValue &&
                csoValues.Any(v => v.GuidValue == attrChange.GuidValue),

            AttributeDataType.Reference => csoValues.Any(v => ReferenceRowMatches(v, attrChange)),

            _ => false
        };
    }

    /// <summary>
    /// Whether one stored reference row holds the value a reference change names. A resolved reference names its object
    /// by id, and only an unresolved one by its string (#2669): the rule the reference recall existence query applies
    /// (<c>ExportEvaluationServer</c> over <c>SyncRepository.CsoReferenceValueMatchSql</c>). So when the change names an
    /// object too (<c>ResolvedReferenceCsoId</c>, stamped by export resolution, or by reference recall as it stages a
    /// removal), a resolved row matches by that id alone, and a resolved row whose retained DN equals the change's while
    /// its id points at a different object names some other object and is not a match. An unresolved row is matched by its string, ignoring case unless the attribute is
    /// case-exact, against either string the change carries: <c>UnresolvedReferenceValue</c>, or <c>StringValue</c>, where
    /// export resolution puts the DN it resolved to. A change naming no object has only its strings, and matches any row
    /// by them, resolved rows included, as it always has.
    /// </summary>
    /// <remarks>
    /// One rule for every path, so they cannot disagree: the full load (<see cref="ValueExistsOnCso"/>), the per-attribute
    /// index (<see cref="ValueExistsInIndex"/>) and probed values, whose questions are shaped by it
    /// (<see cref="PlanReconciliationProbes"/>). It also keeps the probe exact without a lowered index over resolved rows:
    /// only unresolved rows are ever matched by a string ignoring case for a change that names an object. Export staging's
    /// no-net-change check (<see cref="ReferenceValueMatches"/>) and optimistic export apply
    /// (<see cref="OptimisticExportApplyCalculator"/>) apply it too (#2803), so a reference staging finds already held is
    /// the one reconciliation would confirm.
    /// </remarks>
    internal static bool ReferenceRowMatches(ConnectedSystemObjectAttributeValue row, PendingExportAttributeValueChange change)
    {
        if (row.ReferenceValueId.HasValue && change.ResolvedReferenceCsoId.HasValue)
            return row.ReferenceValueId == change.ResolvedReferenceCsoId;

        return (!string.IsNullOrEmpty(change.UnresolvedReferenceValue) &&
                AttributeValueComparison.AreSame(change.Attribute, row.UnresolvedReferenceValue, change.UnresolvedReferenceValue)) ||
               (!string.IsNullOrEmpty(change.StringValue) &&
                AttributeValueComparison.AreSame(change.Attribute, row.UnresolvedReferenceValue, change.StringValue));
    }

    /// <summary>
    /// Per-attribute value index (#988): a comparison-ready structure built once per CSO attribute
    /// so <see cref="IsAttributeChangeConfirmedFast"/> does O(1) average-case set lookups instead of
    /// the O(n) linear scans (<c>List.Any(...)</c>) that <see cref="ValueExistsOnCso"/> does. Exactly
    /// one of the typed sets is populated, matching the attribute's data type.
    /// </summary>
    /// <remarks>
    /// Number/LongNumber/Guid/Boolean/DateTime use typed sets (not stringified keys) so that set
    /// membership is exactly the same comparison <see cref="ValueExistsOnCso"/> performs (DateTime by its
    /// canonical key, <see cref="DateTimeAttributeValue.Key"/>, #2153, so neither Kind nor a sub-microsecond
    /// part is significant; stringifying with a round-trip format would make Kind significant). Binary values are
    /// not indexed: byte arrays do not hash usefully, and Binary attributes are never large multi-valued
    /// sets in practice (they are typically a single profile picture, certificate, etc.), so the original
    /// linear <c>SequenceEqual</c> scan is kept for them.
    /// </remarks>
    private sealed class AttributeValueIndex
    {
        public required int Count { get; init; }

        /// <summary>
        /// The raw CSO values this index was built from (a reference copy of the caller's list,
        /// no allocation cost). Kept on EVERY index so <see cref="ValueExistsInIndex"/> can fall
        /// back to the original <see cref="ValueExistsOnCso"/> linear comparison whenever the
        /// typed set a probe needs is missing; see the mismatch guard there for the scenario.
        /// </summary>
        public required IReadOnlyList<ConnectedSystemObjectAttributeValue> RawValues { get; init; }

        public HashSet<string>? TextValues { get; init; }

        /// <summary>
        /// The strings of the unresolved reference rows, which every reference change matches by string.
        /// </summary>
        public HashSet<string>? UnresolvedRowReferenceValues { get; init; }

        /// <summary>
        /// The strings the resolved reference rows retain, which only a change naming no object matches by
        /// (see <see cref="ReferenceRowMatches"/>).
        /// </summary>
        public HashSet<string>? ResolvedRowReferenceValues { get; init; }

        /// <summary>
        /// The ids of the Connected System Objects the resolved rows reference, so a resolved reference is matched by the
        /// object it names (see <see cref="ReferenceRowMatches"/>).
        /// </summary>
        public HashSet<Guid>? ReferenceIds { get; init; }

        /// <summary>
        /// How <see cref="TextValues"/> or <see cref="ReferenceValues"/> compares: taken from the attribute on the
        /// Connected System Object's values. A probe whose own attribute compares differently falls back to the linear
        /// comparison, so the two paths can never disagree.
        /// </summary>
        public StringComparer StringComparer { get; init; } = StringComparer.Ordinal;
        public HashSet<int>? NumberValues { get; init; }
        public HashSet<long>? LongNumberValues { get; init; }
        public HashSet<decimal>? DecimalValues { get; init; }
        public HashSet<Guid>? GuidValues { get; init; }
        public HashSet<bool>? BooleanValues { get; init; }
        public HashSet<long>? DateTimeTicksValues { get; init; }

        /// <summary>
        /// The resolution <see cref="DateTimeTicksValues"/> is keyed at (#2153, D2): the attribute's, from the Connected System
        /// Object's values. A probe whose attribute states a different one falls back to the linear comparison.
        /// </summary>
        public DateTimeResolution? DateTimeResolution { get; init; }
        public IReadOnlyList<ConnectedSystemObjectAttributeValue>? BinaryValues { get; init; }
    }

    /// <summary>
    /// Builds a <see cref="AttributeValueIndex"/> for one attribute's worth of CSO values (#988).
    /// Key derivation mirrors <see cref="ValueExistsOnCso"/>'s switch exactly, per data type.
    /// </summary>
    /// <param name="attrType">The data type whose typed set is built.</param>
    /// <param name="values">The values indexed.</param>
    /// <param name="attribute">The attribute whose comparison and date and time resolution the sets are keyed by.</param>
    private static AttributeValueIndex BuildAttributeValueIndex(AttributeDataType attrType, IReadOnlyList<ConnectedSystemObjectAttributeValue> values,
        ConnectedSystemObjectTypeAttribute? attribute)
    {
        var stringComparer = AttributeValueComparison.ComparerFor(attribute);

        return attrType switch
        {
            AttributeDataType.Text => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                StringComparer = stringComparer,
                TextValues = values.Where(v => v.StringValue != null).Select(v => v.StringValue!).ToHashSet(stringComparer)
            },

            AttributeDataType.Reference => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                // Both attrChange.UnresolvedReferenceValue and attrChange.StringValue are matched against the CSO's
                // UnresolvedReferenceValue (see ReferenceRowMatches), so one set per kind of row covers both. Resolved and
                // unresolved rows are kept apart because a change naming an object matches a resolved row by id alone.
                StringComparer = stringComparer,
                UnresolvedRowReferenceValues = values.Where(v => !v.ReferenceValueId.HasValue && v.UnresolvedReferenceValue != null)
                    .Select(v => v.UnresolvedReferenceValue!).ToHashSet(stringComparer),
                ResolvedRowReferenceValues = values.Where(v => v.ReferenceValueId.HasValue && v.UnresolvedReferenceValue != null)
                    .Select(v => v.UnresolvedReferenceValue!).ToHashSet(stringComparer),
                ReferenceIds = values.Where(v => v.ReferenceValueId.HasValue).Select(v => v.ReferenceValueId!.Value).ToHashSet()
            },

            AttributeDataType.Number => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                NumberValues = values.Where(v => v.IntValue.HasValue).Select(v => v.IntValue!.Value).ToHashSet()
            },

            AttributeDataType.LongNumber => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                LongNumberValues = values.Where(v => v.LongValue.HasValue).Select(v => v.LongValue!.Value).ToHashSet()
            },

            // Decimal hashing and equality are scale-insensitive (5.0m and 5.00m are one set member),
            // so set membership is numerically correct.
            AttributeDataType.Decimal => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                DecimalValues = values.Where(v => v.DecimalValue.HasValue).Select(v => v.DecimalValue!.Value).ToHashSet()
            },

            AttributeDataType.Guid => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                GuidValues = values.Where(v => v.GuidValue.HasValue).Select(v => v.GuidValue!.Value).ToHashSet()
            },

            AttributeDataType.Boolean => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                BooleanValues = values.Where(v => v.BoolValue.HasValue).Select(v => v.BoolValue!.Value).ToHashSet()
            },

            AttributeDataType.DateTime => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                DateTimeResolution = attribute?.DateTimeResolution,
                DateTimeTicksValues = values.Where(v => v.DateTimeValue.HasValue)
                    .Select(v => DateTimeAttributeValue.Key(v.DateTimeValue!.Value, attribute?.DateTimeResolution)).ToHashSet()
            },

            // Binary: keep the existing linear SequenceEqual scan - byte arrays do not hash usefully,
            // and Binary attributes are never large multi-valued sets in practice, so this is fine.
            AttributeDataType.Binary => new AttributeValueIndex
            {
                Count = values.Count,
                RawValues = values,
                BinaryValues = values
            },

            _ => new AttributeValueIndex { Count = values.Count, RawValues = values }
        };
    }

    /// <summary>
    /// Set-based equivalent of <see cref="ValueExistsOnCso"/> (#988): checks whether the Pending Export
    /// attribute change's value exists in a pre-built <see cref="AttributeValueIndex"/>, mirroring
    /// <see cref="ValueExistsOnCso"/>'s switch exactly per data type but via O(1) set lookups.
    /// </summary>
    private static bool ValueExistsInIndex(AttributeValueIndex index, PendingExportAttributeValueChange attrChange)
    {
        if (index.Count == 0)
            return false;

        var attrType = attrChange.Attribute?.Type ?? AttributeDataType.NotSet;

        // Mismatch guard (belt and braces): the index's typed set is derived from the CSO values'
        // OWN Attribute navigation type, while this probe uses the CHANGE's attribute type. If the
        // value-side navigation was not loaded (Attribute null, so the index was built as NotSet
        // with no typed sets despite Count > 0), or the two types genuinely disagree, the set this
        // probe needs is null even though values exist. Silently probing a null set would report an
        // actually-confirmed change as unconfirmed (false retries, then false export confirmation
        // errors), so fall back to the original linear comparison, which switches on the change's
        // type and compares raw value fields regardless of the value-side navigation - guaranteeing
        // byte-identical behaviour with ValueExistsOnCso for every mismatch. The fast path below
        // stays hot for the normal case where the index and probe types agree.
        var typedSetAvailableForProbe = attrType switch
        {
            AttributeDataType.Text => index.TextValues != null,
            AttributeDataType.Number => index.NumberValues != null,
            AttributeDataType.LongNumber => index.LongNumberValues != null,
            AttributeDataType.Decimal => index.DecimalValues != null,
            AttributeDataType.DateTime => index.DateTimeTicksValues != null,
            AttributeDataType.Binary => index.BinaryValues != null,
            AttributeDataType.Boolean => index.BooleanValues != null,
            AttributeDataType.Guid => index.GuidValues != null,
            AttributeDataType.Reference => index.UnresolvedRowReferenceValues != null && index.ResolvedRowReferenceValues != null,
            // NotSet and any future types: ValueExistsOnCso's default arm returns false, matching
            // the fast switch's own default arm, so either route is equivalent; take the fallback
            // for uniformity.
            _ => false
        };
        // The same guard for the comparison itself: a set built to ignore case cannot answer an exact probe, nor the
        // reverse, so a probe whose attribute compares differently from the values' attribute takes the linear path.
        if (!typedSetAvailableForProbe ||
            (attrType is AttributeDataType.Text or AttributeDataType.Reference &&
             !ReferenceEquals(index.StringComparer, AttributeValueComparison.ComparerFor(attrChange.Attribute))) ||
            (attrType == AttributeDataType.DateTime && index.DateTimeResolution != attrChange.Attribute?.DateTimeResolution))
            return ValueExistsOnCso(index.RawValues, attrChange);

        return attrType switch
        {
            AttributeDataType.Text =>
                !string.IsNullOrEmpty(attrChange.StringValue) &&
                (index.TextValues?.Contains(attrChange.StringValue) ?? false),

            AttributeDataType.Number =>
                attrChange.IntValue.HasValue &&
                (index.NumberValues?.Contains(attrChange.IntValue.Value) ?? false),

            AttributeDataType.LongNumber =>
                attrChange.LongValue.HasValue &&
                (index.LongNumberValues?.Contains(attrChange.LongValue.Value) ?? false),

            AttributeDataType.Decimal =>
                attrChange.DecimalValue.HasValue &&
                (index.DecimalValues?.Contains(attrChange.DecimalValue.Value) ?? false),

            AttributeDataType.DateTime =>
                attrChange.DateTimeValue.HasValue &&
                (index.DateTimeTicksValues?.Contains(DateTimeAttributeValue.Key(attrChange.DateTimeValue.Value, index.DateTimeResolution)) ?? false),

            AttributeDataType.Binary =>
                attrChange.ByteValue != null &&
                (index.BinaryValues?.Any(v => v.ByteValue != null && v.ByteValue.SequenceEqual(attrChange.ByteValue)) ?? false),

            AttributeDataType.Boolean =>
                attrChange.BoolValue.HasValue &&
                (index.BooleanValues?.Contains(attrChange.BoolValue.Value) ?? false),

            AttributeDataType.Guid =>
                attrChange.GuidValue.HasValue &&
                (index.GuidValues?.Contains(attrChange.GuidValue.Value) ?? false),

            // ReferenceRowMatches over sets: a change naming an object matches resolved rows by that id and unresolved
            // rows by string; a change naming none matches every row by string.
            AttributeDataType.Reference =>
                (attrChange.ResolvedReferenceCsoId.HasValue &&
                 (index.ReferenceIds?.Contains(attrChange.ResolvedReferenceCsoId.Value) ?? false)) ||
                ReferenceStringInIndex(index, attrChange.UnresolvedReferenceValue, attrChange.ResolvedReferenceCsoId.HasValue) ||
                ReferenceStringInIndex(index, attrChange.StringValue, attrChange.ResolvedReferenceCsoId.HasValue),

            _ => false
        };
    }

    private static bool ReferenceStringInIndex(AttributeValueIndex index, string? value, bool changeNamesAnObject) =>
        !string.IsNullOrEmpty(value) &&
        ((index.UnresolvedRowReferenceValues?.Contains(value) ?? false) ||
         (!changeNamesAnObject && (index.ResolvedRowReferenceValues?.Contains(value) ?? false)));

    /// <summary>
    /// Builds the per-attribute value index <see cref="IsAttributeChangeConfirmedFast"/> reads, from a
    /// Connected System Object's attribute values grouped by attribute id.
    /// </summary>
    private static Dictionary<int, AttributeValueIndex> BuildAttributeValueIndexByAttributeId(
        Dictionary<int, List<ConnectedSystemObjectAttributeValue>> attrValuesByAttrId)
    {
        var attrIndexByAttrId = new Dictionary<int, AttributeValueIndex>(attrValuesByAttrId.Count);
        foreach (var (attributeId, values) in attrValuesByAttrId)
        {
            var attribute = values.Count > 0 ? values[0].Attribute : null;
            attrIndexByAttrId[attributeId] = BuildAttributeValueIndex(attribute?.Type ?? AttributeDataType.NotSet, values, attribute);
        }

        return attrIndexByAttrId;
    }

    /// <summary>
    /// Set-based equivalent of <see cref="IsAttributeChangeConfirmed(Dictionary{int, List{ConnectedSystemObjectAttributeValue}}, PendingExportAttributeValueChange)"/>
    /// (#988): determines if an attribute change has been confirmed using a pre-built per-attribute
    /// value index instead of per-attribute value lists, so that <see cref="ReconcileCsoAgainstPendingExport"/>
    /// does O(1) average-case lookups per change instead of O(n) scans. Semantics are identical to the
    /// List-based overload; only the underlying comparison mechanism differs.
    /// </summary>
    private static bool IsAttributeChangeConfirmedFast(Dictionary<int, AttributeValueIndex> attrIndexByAttrId, PendingExportAttributeValueChange attrChange)
    {
        if (attrChange.Attribute == null)
            return false;

        // An empty connector-defined value lets Exchange decide, so whatever the import shows is what was asked for (#2021).
        if (IsConnectorDefinedClear(attrChange))
            return true;

        attrIndexByAttrId.TryGetValue(attrChange.AttributeId, out var index);
        var count = index?.Count ?? 0;

        switch (attrChange.ChangeType)
        {
            case PendingExportAttributeChangeType.Add:
            case PendingExportAttributeChangeType.Update:
                // For Add/Update with a null/empty value (clearing a single-valued attribute),
                // confirmation means the CSO should have no values for this attribute.
                if (IsPendingChangeEmpty(attrChange))
                    return count == 0;

                // An Update against a multi-valued attribute is confirmed only when it holds exactly that value (#2182).
                if (IsWholeSetUpdate(attrChange) && count != 1)
                    return false;

                // For Add/Update with a real value, the value should exist on the CSO
                return index != null && ValueExistsInIndex(index, attrChange);

            case PendingExportAttributeChangeType.Remove:
                // For Remove, the value should NOT exist on the CSO
                return !(index != null && ValueExistsInIndex(index, attrChange));

            case PendingExportAttributeChangeType.RemoveAll:
                // For RemoveAll, there should be no values for this attribute
                return count == 0;

            default:
                return false;
        }
    }

    /// <summary>
    /// Whether a change sets a connector-defined attribute (an Exchange recipient's declared state, #2021) to nothing:
    /// a removal, or an Update or Add carrying no value or an empty text value. For these attributes an empty value
    /// means "let Exchange decide" (Exchange chooses the database, Email Address Policies the primary SMTP address,
    /// <c>mailNickname</c> gives the alias), never "clear it", so export staging never stages one, and reconciliation
    /// confirms one whatever the import shows.
    /// </summary>
    public static bool IsConnectorDefinedClear(PendingExportAttributeValueChange change) =>
        change.Attribute is { IsConnectorDefined: true } &&
        (change.ChangeType is PendingExportAttributeChangeType.Remove or PendingExportAttributeChangeType.RemoveAll ||
         IsPendingChangeEmpty(change) ||
         change is { StringValue.Length: 0, IntValue: null, LongValue: null, DecimalValue: null, DateTimeValue: null, BoolValue: null,
             GuidValue: null, ByteValue: null, UnresolvedReferenceValue: null });

    /// <summary>
    /// Checks if a Pending Export attribute value change represents an empty/null value
    /// (i.e., clearing a single-valued attribute).
    /// </summary>
    public static bool IsPendingChangeEmpty(PendingExportAttributeValueChange change)
    {
        return change.StringValue == null &&
               !change.IntValue.HasValue &&
               !change.LongValue.HasValue &&
               !change.DecimalValue.HasValue &&
               !change.DateTimeValue.HasValue &&
               !change.BoolValue.HasValue &&
               !change.GuidValue.HasValue &&
               change.ByteValue == null &&
               change.UnresolvedReferenceValue == null;
    }

    /// <summary>
    /// Whether a change is an Update against a multi-valued attribute, which sets the attribute's whole value set to
    /// the one value it carries, or to nothing for an all-null Update (#2182). Export staging stages one where a
    /// single-valued Metaverse Attribute flows to a multi-valued attribute. Every Connector applies it as a replacement
    /// of the set, so no-net-change detection, export confirmation and optimistic apply all judge it done only when the
    /// attribute holds exactly that value.
    /// </summary>
    internal static bool IsWholeSetUpdate(PendingExportAttributeValueChange change) =>
        change.ChangeType == PendingExportAttributeChangeType.Update &&
        change.Attribute?.AttributePlurality == AttributePlurality.MultiValued;

    /// <summary>
    /// Transitions a Create Pending Export to an Update once reconciliation proves the object it targets
    /// already exists on the target. <see cref="ReconcileCsoAgainstPendingExport"/> is only ever invoked
    /// for a Connected System Object an import actually returned and matched, so reaching this method
    /// with a Create Pending Export already proves the object is there, regardless of which attribute(s)
    /// confirmed: any changes still outstanding once confirmation has been processed must therefore
    /// travel as a single Update, never (re-)sent shaped as a Create the connector would reject as
    /// creating an object that already exists.
    /// <para>
    /// This generalises, and subsumes, the two narrower triggers this method used to require
    /// individually: a confirmed Secondary External ID (connectors require it among a Create's own
    /// attribute changes to know where to create the object, but not for a subsequent Update), and every
    /// originally-exported change confirmed together with further changes queued
    /// <see cref="PendingExportAttributeChangeStatus.Pending"/> (appended while the Create awaited
    /// confirmation - see <c>ExportEvaluationServer</c>'s append-not-replace staging, which never deletes
    /// and replaces a Create that has already been sent). Both are now just examples of "changes remain
    /// after the object was confirmed to exist"; a single still-unconfirmed attribute change no longer
    /// blocks the transition the way it used to, because leaving it Create-shaped would re-send a Create
    /// for an object reconciliation has already proven exists.
    /// </para>
    /// </summary>
    /// <param name="hasRemainingChanges">Whether the Pending Export still has attribute changes after
    /// confirmed ones were removed (computed identically to, and immediately before, the delete/keep
    /// decision in <see cref="ReconcileCsoAgainstPendingExport"/>). When false the Pending Export is
    /// about to be deleted outright, so no transition is needed.</param>
    public static void TransitionCreateToUpdateOnceObjectConfirmed(PendingExport pendingExport, bool hasRemainingChanges)
    {
        if (pendingExport.ChangeType != PendingExportChangeType.Create)
            return;

        if (!hasRemainingChanges)
            return;

        pendingExport.ChangeType = PendingExportChangeType.Update;
        Log.Debug("ReconcileCsoAgainstPendingExport: Transitioned Pending Export {ExportId} from Create to Update: " +
            "the object was confirmed to exist on the target and {RemainingCount} attribute change(s) remain outstanding.",
            pendingExport.Id, pendingExport.AttributeValueChanges.Count);
    }

    /// <summary>
    /// Updates the PendingExport status based on its attribute change statuses.
    /// </summary>
    public static void UpdatePendingExportStatus(PendingExport pendingExport)
    {
        var anyRetry = pendingExport.AttributeValueChanges.Any(ac => ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var anyPending = pendingExport.AttributeValueChanges.Any(ac => ac.Status == PendingExportAttributeChangeStatus.Pending);

        if (anyRetry)
        {
            pendingExport.Status = PendingExportStatus.ExportNotConfirmed;
        }
        else if (anyPending)
        {
            // Nothing sent and unconfirmed; what remains has simply not been sent yet (a reference
            // still owed after a partial write, issue #1398, or a change merged in since the last
            // export). ExportNotConfirmed would claim a write that did not stick.
            pendingExport.Status = PendingExportStatus.Pending;
        }
    }

    /// <summary>
    /// Gets the imported value as a string for debugging purposes.
    /// Internal for testing.
    /// </summary>
    internal static string? GetImportedValueAsString(Dictionary<int, List<ConnectedSystemObjectAttributeValue>> attrValuesByAttrId, PendingExportAttributeValueChange attrChange)
    {
        attrValuesByAttrId.TryGetValue(attrChange.AttributeId, out var csoAttrValues);
        csoAttrValues ??= new List<ConnectedSystemObjectAttributeValue>();

        if (csoAttrValues.Count == 0)
            return "(no values)";

        var attrType = attrChange.Attribute?.Type ?? AttributeDataType.NotSet;

        var values = attrType switch
        {
            AttributeDataType.Text => csoAttrValues.Select(v => v.StringValue).Where(v => v != null),
            AttributeDataType.Number => csoAttrValues.Select(v => v.IntValue?.ToString()).Where(v => v != null),
            AttributeDataType.LongNumber => csoAttrValues.Select(v => v.LongValue?.ToString()).Where(v => v != null),
            AttributeDataType.Decimal => csoAttrValues.Select(v => v.DecimalValue.HasValue ? DecimalAttributeValue.ToCanonicalString(v.DecimalValue.Value) : null).Where(v => v != null),
            AttributeDataType.DateTime => csoAttrValues.Select(v => v.DateTimeValue.HasValue ? DateTimeAttributeValue.ToRoundTripString(v.DateTimeValue.Value) : null).Where(v => v != null),
            AttributeDataType.Boolean => csoAttrValues.Select(v => v.BoolValue?.ToString()).Where(v => v != null),
            AttributeDataType.Guid => csoAttrValues.Select(v => v.GuidValue?.ToString()).Where(v => v != null),
            AttributeDataType.Reference => csoAttrValues.Select(v => v.UnresolvedReferenceValue).Where(v => v != null),
            AttributeDataType.Binary => csoAttrValues.Where(v => v.ByteValue != null).Select(v => $"(binary, {v.ByteValue!.Length} bytes)"),
            _ => Enumerable.Empty<string?>()
        };

        var valueList = values.ToList();
        return valueList.Count > 0 ? string.Join(", ", valueList) : "(no matching type values)";
    }

    /// <summary>
    /// Gets the expected (exported) value as a string for debugging purposes.
    /// Internal for testing.
    /// </summary>
    internal static string? GetExpectedValueAsString(PendingExportAttributeValueChange attrChange)
    {
        var attrType = attrChange.Attribute?.Type ?? AttributeDataType.NotSet;

        return attrType switch
        {
            AttributeDataType.Text => attrChange.StringValue ?? "(null)",
            AttributeDataType.Number => attrChange.IntValue?.ToString() ?? "(null)",
            AttributeDataType.LongNumber => attrChange.LongValue?.ToString() ?? "(null)",
            AttributeDataType.Decimal => attrChange.DecimalValue.HasValue ? DecimalAttributeValue.ToCanonicalString(attrChange.DecimalValue.Value) : "(null)",
            AttributeDataType.DateTime => attrChange.DateTimeValue.HasValue ? DateTimeAttributeValue.ToRoundTripString(attrChange.DateTimeValue.Value) : "(null)",
            AttributeDataType.Boolean => attrChange.BoolValue?.ToString() ?? "(null)",
            AttributeDataType.Guid => attrChange.GuidValue?.ToString() ?? "(null)",
            AttributeDataType.Reference => attrChange.UnresolvedReferenceValue ?? "(null)",
            AttributeDataType.Binary => attrChange.ByteValue != null ? $"(binary, {attrChange.ByteValue.Length} bytes)" : "(null)",
            _ => "(unknown type)"
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<DeferredDeleteReconciliation> ReconcileDeferredExportsAgainstPersistedDeletes(
        IReadOnlyCollection<PendingExport> deferredPendingExports,
        IReadOnlyDictionary<Guid, PendingExport> persistedPendingExportsByCsoId)
    {
        var pairs = new List<DeferredDeleteReconciliation>();

        foreach (var (csoId, persistedPe) in persistedPendingExportsByCsoId)
        {
            // Only a Delete that has not been attempted can be cancelled or relied on to supersede an Update.
            if (!persistedPe.ChangeType.IsDeprovisioning() || persistedPe.Status != PendingExportStatus.Pending)
                continue;

            var deferredPe = deferredPendingExports.FirstOrDefault(pe =>
                pe.ConnectedSystemObjectId == csoId &&
                pe.Status == PendingExportStatus.Pending);

            if (deferredPe == null)
                continue;

            if (deferredPe.ChangeType == PendingExportChangeType.Create)
                pairs.Add(new DeferredDeleteReconciliation(deferredPe, persistedPe, DeferredDeleteReconciliationOutcome.CancelBoth));
            else if (deferredPe.ChangeType == PendingExportChangeType.Update)
                pairs.Add(new DeferredDeleteReconciliation(deferredPe, persistedPe, DeferredDeleteReconciliationOutcome.DropDeferredUpdate));
        }

        return pairs;
    }

    /// <inheritdoc />
    public IReadOnlyList<PendingExportAttributeValueChange> SelectQueuedChangesWithoutAuthority(
        PendingExport pendingExport,
        bool connectedSystemObjectIsJoined,
        IReadOnlyDictionary<int, SyncRule> syncRulesById,
        IReadOnlySet<int> classMembershipAttributeIds)
    {
        if (pendingExport.ChangeType != PendingExportChangeType.Update || pendingExport.Status == PendingExportStatus.Executing)
            return [];

        var queued = pendingExport.AttributeValueChanges
            .Where(c => c.SyncRuleId.HasValue &&
                        c.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedNotConfirmed)
            .ToList();
        if (queued.Count == 0)
            return [];

        var withdrawn = new List<PendingExportAttributeValueChange>();
        var rulesLosingAttributeChanges = new HashSet<int>();

        foreach (var change in queued.Where(c => !classMembershipAttributeIds.Contains(c.AttributeId)))
        {
            var ruleId = change.SyncRuleId!.Value;
            if (!connectedSystemObjectIsJoined ||
                !syncRulesById.TryGetValue(ruleId, out var rule) ||
                !rule.Enabled ||
                !rule.AttributeFlowRules.Any(m => m.Enabled && MappingTargetAttributeId(m) == change.AttributeId))
            {
                withdrawn.Add(change);
                rulesLosingAttributeChanges.Add(ruleId);
            }
        }

        foreach (var change in queued.Where(c => classMembershipAttributeIds.Contains(c.AttributeId)))
        {
            var ruleId = change.SyncRuleId!.Value;
            if (!connectedSystemObjectIsJoined ||
                !syncRulesById.TryGetValue(ruleId, out var rule) ||
                !rule.Enabled ||
                rulesLosingAttributeChanges.Contains(ruleId))
            {
                withdrawn.Add(change);
            }
        }

        return withdrawn;
    }

    /// <inheritdoc />
    public IReadOnlyList<PendingExportAttributeValueChange> SelectQueuedChangesOfDepartingRule(PendingExport pendingExport, int departingRuleId) =>
        QueuedChangesOfRule(pendingExport, departingRuleId);

    private static IReadOnlyList<PendingExportAttributeValueChange> QueuedChangesOfRule(PendingExport pendingExport, int departingRuleId)
    {
        if (pendingExport.ChangeType != PendingExportChangeType.Update || pendingExport.Status == PendingExportStatus.Executing)
            return [];

        return pendingExport.AttributeValueChanges
            .Where(c => c.SyncRuleId == departingRuleId &&
                        c.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedNotConfirmed)
            .ToList();
    }

    /// <summary>
    /// The changes a rule that has stopped covering an account that stays leaves behind on the account's Pending Export, which
    /// the evaluation withdraws (#3192, #3195): everything <see cref="SelectQueuedChangesOfDepartingRule"/> selects, less the
    /// changes the same evaluation's <paramref name="incomingChanges"/> (the rule's own recall clears) replace, which are
    /// superseded by the merge rather than withdrawn. Under either Out-of-Scope Action: the rule no longer covers the object, so it
    /// has no say over what is exported for it, and a first-time value would otherwise be written after the rule left and, as
    /// Recall never clears what the account does not hold, never recalled.
    /// <para>
    /// An account that does not exist yet has a Create: from one still unsent (<see cref="IsUnsentCreate"/>) the rule's changes
    /// still waiting to be sent are withdrawn the same way, so the account is created without them. Never the changes of the rule
    /// creating the account (<see cref="PendingExport.ProvisioningSyncRuleId"/>), which the Create cannot do without; a Create that
    /// names no creating rule, or that the withdrawal would empty, is left whole. A Create a connector has sent, or has
    /// attempted, may already have written its values, so it is left alone. Pure; mutates nothing.
    /// </para>
    /// </summary>
    /// <param name="pendingExport">The account's Pending Export, with its attribute changes loaded.</param>
    /// <param name="departedRuleId">The id of the export Synchronisation Rule that has stopped covering the account.</param>
    /// <param name="incomingChanges">The changes the evaluation merges into the Pending Export in the same step (the rule's
    /// recall clears); empty when it stages none.</param>
    /// <returns>The changes to withdraw, in their queued order; empty for a Delete export, one a connector is executing, and a
    /// Create that has been attempted or sent or that the departed rule creates.</returns>
    internal static IReadOnlyList<PendingExportAttributeValueChange> SelectQueuedChangesWithdrawnForDepartedRule(
        PendingExport pendingExport, int departedRuleId, IReadOnlyCollection<PendingExportAttributeValueChange> incomingChanges)
    {
        ArgumentNullException.ThrowIfNull(pendingExport);
        ArgumentNullException.ThrowIfNull(incomingChanges);

        var queued = pendingExport.ChangeType == PendingExportChangeType.Create
            ? QueuedChangesOfRuleInUnsentCreate(pendingExport, departedRuleId)
            : QueuedChangesOfRule(pendingExport, departedRuleId);
        if (queued.Count == 0 || incomingChanges.Count == 0)
            return queued;

        var survivors = SelectSurvivingDriftChanges(incomingChanges, pendingExport.AttributeValueChanges).ToHashSet();
        return [.. queued.Where(survivors.Contains)];
    }

    private static IReadOnlyList<PendingExportAttributeValueChange> QueuedChangesOfRuleInUnsentCreate(PendingExport create, int departedRuleId)
    {
        if (!IsUnsentCreate(create) || create.ProvisioningSyncRuleId is not { } creatingRuleId || creatingRuleId == departedRuleId)
            return [];

        var selected = create.AttributeValueChanges
            .Where(c => c.SyncRuleId == departedRuleId && c.Status == PendingExportAttributeChangeStatus.Pending)
            .ToList();

        // A Create left with nothing would be removed, and an account still Pending Provisioning with no Pending Export reads as
        // one whose Create was already sent. The creating rule always contributes to a Create, so this only guards a malformed one.
        return selected.Count == create.AttributeValueChanges.Count ? [] : selected;
    }

    /// <summary>
    /// Whether a Pending Export is a Create no connector has ever attempted: still Pending, never attempted, no failed
    /// attempt. Only then has nothing in it reached the target system.
    /// </summary>
    internal static bool IsUnsentCreate(PendingExport pendingExport) =>
        pendingExport is
        {
            ChangeType: PendingExportChangeType.Create,
            Status: PendingExportStatus.Pending,
            LastAttemptedAt: null,
            ErrorCount: 0
        };

    private static int? MappingTargetAttributeId(SyncRuleMapping mapping) =>
        mapping.TargetConnectedSystemAttributeId ?? mapping.TargetConnectedSystemAttribute?.Id;
}
