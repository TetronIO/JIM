// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Services;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;

namespace JIM.Application.Interfaces;

/// <summary>
/// Pure domain engine for synchronisation decisions.
/// All methods are synchronous — no I/O, no async, no database access.
/// Takes plain objects in, returns decision records out.
/// The orchestrator (processor) is responsible for loading data, calling the engine,
/// and persisting the decisions.
///
/// Note: Two pure methods intentionally remain on ISyncServer rather than here:
/// - IsCsoInScopeForImportRule — delegates to ScopingEvaluationServer (has its own state/dependencies)
/// - EvaluateDrift — delegates to DriftDetectionService (has its own state/dependencies)
/// Both are synchronous and pure, but moving them here would require SyncEngine to take
/// constructor dependencies, breaking the stateless/zero-dependency design. The orchestrator
/// calls them via ISyncServer directly.
/// </summary>
public interface ISyncEngine
{
    /// <summary>
    /// Evaluates whether a new MVO should be projected for a CSO.
    /// Called when the CSO did not join an existing MVO. Every projecting rule takes part (#2823): one Metaverse Object
    /// Type projects once, attributed to the first rule by name; different types are a conflict and project nothing.
    /// </summary>
    /// <param name="cso">The CSO to evaluate for projection.</param>
    /// <param name="activeSyncRules">Active Synchronisation Rules for the Connected System.</param>
    /// <returns>A decision indicating whether to project and the MVO type to use.</returns>
    ProjectionDecision EvaluateProjection(
        ConnectedSystemObject cso,
        IReadOnlyList<SyncRule> activeSyncRules);

    /// <summary>
    /// Flows inbound attribute values from a CSO to its joined MVO using a Synchronisation Rule's Attribute Flow mappings.
    /// Mutates the MVO's PendingAttributeValueAdditions and PendingAttributeValueRemovals collections.
    /// Returns any warnings generated during Attribute Flow (e.g. multi-valued to single-valued truncation).
    /// </summary>
    /// <param name="cso">The source CSO (must have MetaverseObject set).</param>
    /// <param name="syncRule">The Synchronisation Rule defining Attribute Flow mappings.</param>
    /// <param name="objectTypes">CSO object types for attribute lookup.</param>
    /// <param name="expressionEvaluator">Expression evaluator for expression-based mappings.</param>
    /// <param name="skipReferenceAttributes">If true, skip reference attributes (deferred to second pass).</param>
    /// <param name="onlyReferenceAttributes">If true, process only reference attributes.</param>
    /// <param name="isFinalReferencePass">If true, this is the final cross-page resolution pass.</param>
    /// <param name="priorityContext">
    /// Optional per-run attribute priority cache (#91). When supplied, multi-contributor attributes are resolved by
    /// the inline incumbent-comparison gate so a lower-priority contribution does not overwrite a higher-priority
    /// one; when null (the default), every mapping flows as before (last-writer-wins).
    /// </param>
    /// <param name="cannotResolveThisRun">Optional: whether an unresolved reference value is final for this run, because
    /// the object it points at will not be joined before the run ends. A final reference does not hold back the
    /// attribute's removals. Every unresolved reference is final when <paramref name="isFinalReferencePass"/> is true.</param>
    /// <returns>A list of errors raised during Attribute Flow (for example, a multi-valued source flowing
    /// to a single-valued target), empty if none.</returns>
    List<AttributeFlowError> FlowInboundAttributes(
        ConnectedSystemObject cso,
        SyncRule syncRule,
        IReadOnlyList<ConnectedSystemObjectType> objectTypes,
        IExpressionEvaluator? expressionEvaluator = null,
        bool skipReferenceAttributes = false,
        bool onlyReferenceAttributes = false,
        bool isFinalReferencePass = false,
        AttributePriorityContext? priorityContext = null,
        Func<ConnectedSystemObjectAttributeValue, bool>? cannotResolveThisRun = null);

    /// <summary>
    /// The derived pass of Metaverse-Derived Attribute Flows (#1750) for one level: evaluates every derived mapping
    /// the run's graph (<see cref="AttributePriorityContext.DerivedFlowGraph"/>) places at <paramref name="level"/>
    /// on <paramref name="syncRules"/>, in the graph's canonical order, against the joined Metaverse Object's
    /// effective values as they stand when the level starts (persisted values, minus pending removals, plus pending
    /// additions, so values contributed earlier in this pass are visible). Each mapping goes through the ordinary
    /// inbound path: the Attribute Priority gate, "Null is a value", Missing Input Behaviour on both
    /// <c>cs</c> and <c>mv</c> inputs, provenance, and a pending generation request for a generated mapping.
    /// Pure: no I/O. Call once per level per object, after the ordinary inbound pass, levels ascending from 1 to
    /// <see cref="DerivedFlowGraph.MaxLevel"/>; a caller may resolve pending generation requests between levels so
    /// the next level reads the generated values.
    /// </summary>
    /// <param name="cso">The Connected System Object being synchronised (must have MetaverseObject set).</param>
    /// <param name="level">The level to evaluate (1 or more; level 0 holds no derived mappings).</param>
    /// <param name="syncRules">The import Synchronisation Rules in scope for <paramref name="cso"/>; only derived
    /// mappings hosted on these rules are evaluated, since a derived flow runs only in its hosting system's own
    /// synchronisation.</param>
    /// <param name="objectTypes">CSO object types for attribute lookup.</param>
    /// <param name="expressionEvaluator">Expression evaluator for the derived expressions.</param>
    /// <param name="priorityContext">The run's attribute priority context, carrying the derived flow graph.</param>
    /// <returns>The errors raised, empty if none; each names its hosting rule in <see cref="AttributeFlowError.SyncRuleName"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="priorityContext"/> carries no derived flow graph.</exception>
    /// <exception cref="SyncExpressionEvaluationException">A derived expression threw; fails the object as for an
    /// ordinary flow, with <see cref="SyncExpressionEvaluationException.SyncRuleName"/> naming the hosting rule.</exception>
    /// <exception cref="SyncExpressionMissingInputException">A derived mapping's Missing Input Behaviour is to fail the
    /// object; <see cref="SyncExpressionMissingInputException.SyncRuleName"/> names the hosting rule.</exception>
    List<AttributeFlowError> EvaluateDerivedLevel(
        ConnectedSystemObject cso,
        int level,
        IReadOnlyList<SyncRule> syncRules,
        IReadOnlyList<ConnectedSystemObjectType> objectTypes,
        IExpressionEvaluator? expressionEvaluator,
        AttributePriorityContext priorityContext);

    /// <summary>
    /// Runs <see cref="EvaluateDerivedLevel"/> for every level of the joined Metaverse Object's type, 1 to
    /// <see cref="DerivedFlowGraph.MaxLevel"/>, with nothing in between: for callers that do not interleave
    /// generation resolution between levels. A no-op when the context carries no derived flow graph (the feature is
    /// off), so it reproduces the engine as it was before Metaverse-Derived Attribute Flows.
    /// </summary>
    /// <returns>The errors raised across every level, empty if none.</returns>
    List<AttributeFlowError> EvaluateDerivedLevels(
        ConnectedSystemObject cso,
        IReadOnlyList<SyncRule> syncRules,
        IReadOnlyList<ConnectedSystemObjectType> objectTypes,
        IExpressionEvaluator? expressionEvaluator,
        AttributePriorityContext priorityContext);

    /// <summary>
    /// Stages for removal the values the departed import Synchronisation Rules still hold on the Connected System
    /// Object's Metaverse Object (#2821): rules the object has left while another rule still covers it, found by
    /// <c>SyncEngine.GetDepartedImportRules</c>. Call after the covering rules have flowed and before the withdrawal
    /// re-election. Only values stamped with both this Connected System and a departed rule are touched.
    /// </summary>
    /// <returns>The values staged for removal, empty if none.</returns>
    List<MetaverseObjectAttributeValue> WithdrawDepartedRuleContributions(ConnectedSystemObject cso, IReadOnlyCollection<int> departedSyncRuleIds);

    /// <summary>
    /// Recalls Metaverse Object attribute values whose contributing Attribute Flow mapping has been DELETED
    /// (#1533): the value's provenance names this Connected System and a Synchronisation Rule, but the priority
    /// contributor cache holds neither a live import mapping from that rule targeting the attribute nor a dormant
    /// one, so the mapping row is gone. A disabled mapping (or a mapping on a disabled rule) is dormant, not gone,
    /// and its values are retained (#1537). Recalled values are staged on the MVO's PendingAttributeValueRemovals,
    /// so the caller's withdrawal re-election pass can re-elect the next surviving contributor or genuinely clear
    /// the attribute. Call AFTER the CSO's in-scope import rules have flowed, so a live mapping that re-flowed or
    /// took over the attribute this pass is seen as the owner. Values stamped by another system, values without
    /// Synchronisation Rule provenance, and values already staged for removal are never touched.
    /// </summary>
    /// <param name="cso">The joined CSO being re-evaluated (must have MetaverseObject with its Type loaded).</param>
    /// <param name="priorityContext">The per-run attribute priority contributor cache (#91).</param>
    /// <returns>The values staged for removal, empty if none.</returns>
    List<MetaverseObjectAttributeValue> RecallOrphanedContributions(
        ConnectedSystemObject cso,
        AttributePriorityContext priorityContext);

    /// <summary>
    /// Stages a resolved generated value (Unique Value Generation, #242, Phase 2 work package G) onto the
    /// Metaverse Object exactly as <c>ProcessExpressionMapping</c>'s scalar path stages an ordinary expression
    /// result: diffs <paramref name="textValue"/> / <paramref name="numericValue"/> against the object's
    /// effective current value for <paramref name="pending"/>'s attribute; when different, stages removal of
    /// the existing value(s) and a pending addition carrying <paramref name="pending"/>'s
    /// <c>ContributedBySystemId</c> / <c>ContributedBySyncRuleId</c>; always finishes by taking over provenance
    /// and by removing any other rule's pending addition for the same attribute (winner takes the attribute).
    /// The unique value service (a worker-only concern) has already resolved the value and performed every I/O
    /// this needs; this method itself performs none.
    /// </summary>
    /// <param name="mvo">The Metaverse Object the value belongs to.</param>
    /// <param name="pending">The pending generation request this value resolves, carrying the target attribute
    /// and the provenance (system, Synchronisation Rule) to stamp.</param>
    /// <param name="textValue">The value for a <see cref="Models.Core.AttributeDataType.Text"/> target.</param>
    /// <param name="numericValue">The value for a <see cref="Models.Core.AttributeDataType.Number"/> or
    /// <see cref="Models.Core.AttributeDataType.LongNumber"/> target. For a Number target, an out-of-range
    /// value throws <see cref="InvalidOperationException"/> rather than silently truncating.</param>
    void ApplyGeneratedValue(MetaverseObject mvo, PendingGeneratedValue pending, string? textValue, long? numericValue);

    /// <summary>
    /// Evaluates the MVO deletion rule after a CSO is disconnected.
    /// Pure decision only — the orchestrator is responsible for persisting
    /// (queuing immediate deletion or setting LastConnectorDisconnectedDate).
    /// </summary>
    /// <param name="mvo">The MVO to evaluate.</param>
    /// <param name="disconnectingSystemId">The ID of the Connected System whose CSO was disconnected.</param>
    /// <param name="remainingConnectedSystemIds">The Connected System ID of each CSO still joined to the
    /// MVO after disconnection: one entry per CSO, so a system with multiple joined CSOs appears once per
    /// CSO. The remaining CSO count is derived from this collection's size.</param>
    /// <param name="disconnectingSystemName">
    /// The name of the disconnecting Connected System, used to make the human-readable deletion
    /// reason name the system rather than a bare id. When null, the reason falls back to the id.
    /// </param>
    /// <returns>A decision indicating whether/how to delete the MVO.</returns>
    MvoDeletionDecision EvaluateMvoDeletionRule(
        MetaverseObject mvo,
        int disconnectingSystemId,
        IReadOnlyCollection<int> remainingConnectedSystemIds,
        string? disconnectingSystemName = null);

    /// <summary>
    /// Determines whether a system rejoining an MVO during its deletion grace period should cancel the
    /// scheduled deletion. Pure decision only; the orchestrator clears the deletion markers.
    /// The answer is mode-aware (#119): under WhenLastConnectorDisconnected any rejoin cancels; under
    /// WhenAuthoritativeSourceDisconnected in Specific sources mode only the recorded triggering system's
    /// rejoin cancels, while in All sources mode any listed source's rejoin cancels. MVOs marked before
    /// the triggering system was recorded (null <see cref="MetaverseObject.DeletionTriggeredBySystemId"/>)
    /// fall back to cancel-on-any-rejoin.
    /// </summary>
    /// <param name="mvo">The MVO with a scheduled deletion. Its Type must be loaded.</param>
    /// <param name="rejoiningSystemId">The ID of the Connected System whose CSO has rejoined.</param>
    /// <returns>True when the scheduled deletion should be cancelled.</returns>
    bool ShouldCancelScheduledDeletion(MetaverseObject mvo, int rejoiningSystemId);

    /// <summary>
    /// Applies pending attribute value changes to a Metaverse Object.
    /// Moves values from PendingAttributeValueAdditions to AttributeValues
    /// and removes values listed in PendingAttributeValueRemovals.
    /// </summary>
    /// <param name="mvo">The MVO to apply pending changes to.</param>
    void ApplyPendingAttributeChanges(MetaverseObject mvo);

    /// <summary>
    /// Determines the InboundOutOfScopeAction for a CSO deleted from its Connected System, which has left every enabled
    /// import Synchronisation Rule for its type at once: <see cref="DecideLastScopeExit"/> over those rules (#2823).
    /// </summary>
    /// <param name="cso">The CSO to evaluate.</param>
    /// <param name="activeSyncRules">Active Synchronisation Rules for the Connected System.</param>
    /// <returns>Remain Joined when a rule that held the object says so; otherwise Disconnect, also when no import rule applies.</returns>
    InboundOutOfScopeAction DetermineOutOfScopeAction(
        ConnectedSystemObject cso,
        IReadOnlyList<SyncRule> activeSyncRules);

    /// <summary>
    /// Decides what happens to a joined Connected System Object's join when it leaves every import Synchronisation Rule
    /// in <paramref name="lostImportRules"/> (#2823): the rules that lost it decide, and Remain Joined wins.
    /// </summary>
    /// <param name="cso">The Connected System Object, with its Metaverse Object loaded where it is joined.</param>
    /// <param name="lostImportRules">The import rules for its Object Type that no longer cover it.</param>
    LastScopeExitDecision DecideLastScopeExit(
        ConnectedSystemObject cso,
        IReadOnlyList<SyncRule> lostImportRules);

    /// <summary>
    /// Reconciles a Connected System Object against a pre-loaded Pending Export.
    /// Compares imported CSO attribute values against Pending Export assertions to confirm,
    /// mark for retry, or mark as failed. This method does NOT perform any database operations —
    /// the caller is responsible for persistence.
    /// </summary>
    /// <param name="connectedSystemObject">The CSO that was just imported/updated.</param>
    /// <param name="pendingExport">The pre-loaded Pending Export for this CSO (or null if none).</param>
    /// <param name="result">The result object to populate with reconciliation outcomes.</param>
    /// <param name="metaverseObjectIdsOwedPassword">The Metaverse Objects still owed a password on this Connected
    /// System (<c>ISyncRepository.GetMetaverseObjectIdsOwedPasswordAsync</c>), deciding whether a change written with
    /// an interim value until an Initial Password is delivered is held or released (#2039). Null when the caller did
    /// not look, in which case such a change is held: the safe answer, since releasing re-sends a value the target
    /// refuses. Read only for a flagged change, so callers whose objects carry none need not supply it.</param>
    /// <param name="connectedSystemObjectIdsWithExchangeChange">The Connected System Objects with a change on the
    /// Exchange queue in any status (<c>ISyncRepository.GetConnectedSystemObjectIdsWithExchangeChangeAsync</c>), deciding
    /// whether a connector-defined change Exchange still owes (#2021) is held or judged as any other. Null when the
    /// caller did not look, in which case such a change is held: the safe answer, since judging it would report and
    /// re-send a change Exchange may simply not have made yet. Read only for a flagged change.</param>
    /// <param name="deletedObjectIds">The Connected System Objects the import learned the target deleted, or null: an
    /// exported removal of a reference to one is confirmed by the deletion, whatever the object still holds (#3053).</param>
    /// <param name="exportSettlingCutoff">The instant after which an export is still inside the settling window the
    /// Connected System's Connector declares (<c>SyncEngine.GetExportSettlingCutoff</c>), deciding whether a change the
    /// import does not show is held because an eventually consistent system has not caught up with it (#3210). Null when
    /// the Connector declares no window, in which case nothing is held on that account. A held change keeps its status,
    /// is listed in <see cref="PendingExportReconciliationResult.HeldForSettlingChanges"/>, and is the caller's to state
    /// on the object's execution item.</param>
    /// <param name="unreadableAttributeIds">The attributes of this object the import could not read, and so left as JIM
    /// already held them, or null when it read them all. A change to one is never confirmed by what the object holds,
    /// which for a change just exported is the value the export itself wrote there (#3224): it is held or retried as
    /// any change the import does not show.</param>
    void ReconcileCsoAgainstPendingExport(
        ConnectedSystemObject connectedSystemObject,
        PendingExport? pendingExport,
        PendingExportReconciliationResult result,
        IReadOnlySet<Guid>? metaverseObjectIdsOwedPassword = null,
        IReadOnlySet<Guid>? connectedSystemObjectIdsWithExchangeChange = null,
        IReadOnlyDictionary<int, ProbedAttributeValues>? probedValuesByAttributeId = null,
        IReadOnlySet<Guid>? deletedObjectIds = null,
        DateTime? exportSettlingCutoff = null,
        IReadOnlySet<int>? unreadableAttributeIds = null);

    /// <summary>
    /// Judges the changes a Pending Export has awaiting confirmation when the import that has just run did not return its
    /// Connected System Object. A change an earlier import found not confirmed is judged for every Connector, and reported
    /// again (#3247); a change not judged since it was last sent is judged only where the Connector declares an export
    /// settling window (#3224), held while it was last exported inside the window and otherwise marked not confirmed, to
    /// be reported and sent again. Never confirmed, since the import did not read the object. A Create no import has
    /// confirmed is judged whole; a Parked or Executing export, and a change held for an Initial Password or for
    /// Exchange, are left as they are.
    /// This method does NOT perform any database operations; the caller persists <c>result.PendingExportToUpdate</c>.
    /// </summary>
    /// <param name="pendingExport">The object's Pending Export.</param>
    /// <param name="result">Receives the held changes, the changes not confirmed, and the Pending Export to persist when
    /// any was not confirmed.</param>
    /// <param name="exportSettlingCutoff">The instant after which an export is still inside the Connector's settling
    /// window (<c>SyncEngine.GetExportSettlingCutoff</c>), or null when the Connector declares none.</param>
    void JudgeChangesAwaitingConfirmationNotReconciled(PendingExport pendingExport, PendingExportReconciliationResult result, DateTime? exportSettlingCutoff);

    /// <summary>
    /// Judges the connector-defined changes a Pending Export holds while Exchange may still owe them (#2021) when the
    /// import that has just run did not return its Connected System Object, and the object has no change left on the
    /// Exchange queue: each is confirmed if the object's last imported value shows it, and otherwise released to be sent
    /// again. No other change is touched, since the import did not read the object; a Create no import has confirmed,
    /// and a Parked or Executing export, are left as they are.
    /// This method does NOT perform any database operations; the caller persists the result.
    /// </summary>
    void JudgeChangesAwaitingExchangeNotReconciled(ConnectedSystemObject connectedSystemObject, PendingExport pendingExport, PendingExportReconciliationResult result);

    /// <summary>
    /// Judges the changes a Pending Export holds until an Initial Password is delivered when the import that has just run
    /// did not return its Connected System Object (#2039): each is held while a password is owed to the object's
    /// Metaverse Object and released otherwise, exactly as <see cref="ReconcileCsoAgainstPendingExport"/> would; no other
    /// change is touched, since the import did not read the object.
    /// This method does NOT perform any database operations; the caller persists <c>result.PendingExportToUpdate</c>.
    /// </summary>
    /// <param name="connectedSystemObjectId">The Connected System Object the Pending Export writes to.</param>
    /// <param name="metaverseObjectId">The Metaverse Object it is joined to, or null when it is joined to none.</param>
    /// <param name="pendingExport">The object's Pending Export.</param>
    /// <param name="result">The result object to populate with the held and released changes.</param>
    /// <param name="metaverseObjectIdsOwedPassword">The Metaverse Objects still owed a password on this Connected System
    /// (<c>ISyncRepository.GetMetaverseObjectIdsOwedPasswordAsync</c>).</param>
    void JudgeChangesAwaitingInitialPasswordNotReconciled(
        Guid connectedSystemObjectId,
        Guid? metaverseObjectId,
        PendingExport pendingExport,
        PendingExportReconciliationResult result,
        IReadOnlySet<Guid> metaverseObjectIdsOwedPassword);

    /// <summary>
    /// Determines if an attribute change has been confirmed by comparing the exported value
    /// against the imported CSO attribute value. Handles all attribute data types comprehensively.
    /// </summary>
    /// <param name="cso">The CSO whose current attributes to check.</param>
    /// <param name="attrChange">The Pending Export attribute change to verify.</param>
    /// <returns>True if the attribute change has been confirmed by the CSO's current state.</returns>
    bool IsAttributeChangeConfirmed(
        ConnectedSystemObject cso,
        PendingExportAttributeValueChange attrChange);

    /// <summary>
    /// Decides whether deleting a Metaverse Object stages a Delete export for one of its joined CSOs (#655:
    /// the matching export Synchronisation Rules' OutboundDeprovisionAction drives the verdict, Delete wins a
    /// conflict, and the one-Pending-Export-per-CSO collision policy chooses reuse, replace or create). The
    /// disconnect itself is unconditional and is the orchestrator's to apply.
    /// </summary>
    /// <param name="cso">The joined CSO, with attribute values loaded so the secondary external identifier can be captured.</param>
    /// <param name="metaverseObjectTypeId">The deleted Metaverse Object's type id, or null when it carries none.</param>
    /// <param name="exportRulesByMetaverseObjectTypeId">Enabled export Synchronisation Rules grouped by Metaverse Object Type id.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to the CSO, if any, from the caller's pre-read or working set.</param>
    /// <param name="coveringRuleIds">The ids of the export rules that have covered the CSO (hold a coverage record for it). Where no
    /// export rule manages the account only these rules have a say; with none, the deletion only disconnects it.</param>
    MvoDeletionExportDecision DecideMvoDeletionExport(
        ConnectedSystemObject cso,
        int? metaverseObjectTypeId,
        IReadOnlyDictionary<int, List<SyncRule>> exportRulesByMetaverseObjectTypeId,
        PendingExport? existingPendingExport,
        IReadOnlyCollection<int> coveringRuleIds);

    /// <summary>
    /// Decides what an export Synchronisation Rule's OutboundDeprovisionAction means for a CSO that has fallen
    /// out of the rule's scope: disconnect (withdrawing a Delete queued under an earlier Delete action, or doing
    /// nothing when that Delete has already been sent), stage a Delete export (with the one-Pending-Export-per-CSO
    /// collision policy choosing reuse, replace or create), or nothing at all for an unrecognised action, which is
    /// deliberately never defaulted to disconnect.
    /// </summary>
    /// <param name="exportRule">The export Synchronisation Rule the CSO fell out of scope for.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to the CSO, if any, from the run's working set or the database.</param>
    OutOfScopeDeprovisioningDecision DecideOutOfScopeDeprovisioning(
        SyncRule exportRule,
        PendingExport? existingPendingExport);

    /// <summary>
    /// Decides whether a returning person's account is re-enabled (#3356): JIM disabled it, an export rule covering the
    /// person again deprovisions with Disable and re-enables on return, and no enabled Attribute Flow of a covering rule
    /// writes the attribute the Connected System disables an account through, since such a flow decides the enabled state.
    /// </summary>
    /// <param name="cso">The person's account.</param>
    /// <param name="coveringRules">Every enabled export rule of the Connected System whose scope the person is in, for the account's Object Type.</param>
    /// <param name="disableAttributeName">The attribute the Connected System disables an account through; null when it cannot be told.</param>
    bool ShouldReEnableReturningAccount(
        ConnectedSystemObject cso,
        IReadOnlyCollection<SyncRule> coveringRules,
        string? disableAttributeName);

    /// <summary>
    /// Decides whether a CSO's provisioning was provably never exported: it is Pending Provisioning, and it still
    /// carries its Create Pending Export, unsent (no Pending Export at all means the Create WAS exported and
    /// auto-confirmed, so the object exists in the target system). Such an object does not
    /// exist in the target system, so deprovisioning it means cancelling the provisioning (removing the Create
    /// and the CSO), never staging a Delete or leaving the CSO behind disconnected. Asked ahead of both
    /// deprovisioning decisions above, and independent of any rule's OutboundDeprovisionAction: there is
    /// nothing in the target system for a Delete or a Disconnect to mean anything about.
    /// </summary>
    /// <param name="cso">The CSO being deprovisioned.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to the CSO, if any, from the caller's pre-read.</param>
    bool IsProvisioningNeverExported(ConnectedSystemObject cso, PendingExport? existingPendingExport);

    /// <summary>
    /// Decides whether a Metaverse Object's Connected System Object waiting to be provisioned gives way to an object an
    /// import brought in, which the Object Matching Rules join to the same Metaverse Object (#3318). A Metaverse Object holds
    /// one object per Connected System, so the import join is otherwise refused (CouldNotJoinDueToExistingJoin). The waiting
    /// object holds no external ID and the target holds nothing JIM knows of for it: its Create was never accepted. It is
    /// still Pending, unsent or sent and refused (an account restored in the target holds the name the Create asks for), or
    /// Parked. The imported object is what the target holds for the person, so the join is made to it, and the waiting object
    /// and its Create are removed in its place: what still differs then travels as an Update.
    /// <para>
    /// Broader than <see cref="IsProvisioningNeverExported"/>, which must prove nothing reached the target before it removes
    /// the only record of an object: here the object the target holds is the one being joined. Should a refused attempt in
    /// fact have created something, it comes in through an import too, and is either the object joined or a second match,
    /// which the join refuses as it does today. A Create sent and awaiting confirmation (Exported, Export Not Confirmed) or
    /// being sent (Executing) never gives way: the imported object may be the very one it created. No Pending Export at all
    /// means the Create was exported and auto-confirmed. An object of another Object Type never gives way either: it is
    /// another rule's account, and its rule would only provision it again.
    /// </para>
    /// </summary>
    /// <param name="waitingCso">The Metaverse Object's Connected System Object in the joining object's Connected System.</param>
    /// <param name="existingPendingExport">The Pending Export attached to <paramref name="waitingCso"/>, if any.</param>
    /// <param name="joiningObjectTypeId">The Object Type of the object the import join would make.</param>
    bool CanJoinReplacePendingProvisioning(ConnectedSystemObject waitingCso, PendingExport? existingPendingExport, int joiningObjectTypeId);

    /// <summary>
    /// Decides whether an exported Create Pending Export, for a Pending Provisioning CSO absent from an
    /// import that read every object in its scope, must be marked for retry: a CSO genuinely absent from every subsequent
    /// import never reaches <see cref="ReconcileCsoAgainstPendingExport"/> (which only ever runs for a
    /// CSO an import actually returned and matched), so without this decision its exported Create sits
    /// Status Exported forever and the CSO never leaves Pending Provisioning. Only a run that read every object
    /// can prove absence (a Full Import, or a Delta Import whose Connector read everything instead of its changes,
    /// #2720), and only when it genuinely read something (mirrors deletion detection's own
    /// "no objects imported means do nothing" guard).
    /// </summary>
    /// <param name="readEveryObjectInScope">Whether the run read every object in its scope.</param>
    /// <param name="totalObjectsImported">How many objects the run read from the Connected System in total.</param>
    /// <param name="wasSeen">Whether this Connected System Object's External Id appeared in the run's payload.</param>
    bool IsExportedCreateUnseenByCompleteRead(bool readEveryObjectInScope, int totalObjectsImported, bool wasSeen);

    /// <summary>
    /// Decides whether a disconnect that removed a Metaverse Object's last connector should stamp
    /// LastConnectorDisconnectedDate, starting the deletion grace period. Only a Projected object whose Type's
    /// Deletion Rule is WhenLastConnectorDisconnected qualifies.
    /// </summary>
    /// <param name="mvo">The Metaverse Object the CSO was just disconnected from.</param>
    /// <param name="remainingConnectorCount">How many Connected System Objects are still joined to it once the
    /// disconnect is written, counted from the store rather than the object's in-memory collection.</param>
    bool ShouldMarkLastConnectorDisconnected(MetaverseObject mvo, int remainingConnectorCount);

    /// <summary>
    /// Decides what kind of export, if any, a Metaverse Object change stages against one export
    /// Synchronisation Rule's target: nothing (a reported Object Type conflict, provisioning declined, a
    /// reference recall against no exportable presence, or changes irrelevant to a pending provisioning), a
    /// Create (provision new, or restage a still-unsent pending provisioning CSO's Create), or an Update (the
    /// object already exists in the target, or its Create has already been sent and is awaiting confirmation -
    /// never a second Create). The orchestrator interposes export matching before acting on a ProvisionNewCso
    /// verdict.
    /// </summary>
    /// <param name="mvo">The Metaverse Object whose change is being evaluated.</param>
    /// <param name="exportRule">The export Synchronisation Rule under evaluation.</param>
    /// <param name="existingCso">The Metaverse Object's CSO in the rule's Connected System, if any.</param>
    /// <param name="changedAttributes">The changed attributes, for the pending provisioning relevance check.</param>
    /// <param name="recallSemantics">True when evaluating a reference recall (#1003), which must never provision.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to <paramref name="existingCso"/>,
    /// if any, resolved by the caller only for a PendingProvisioning CSO (from the run's in-memory batch first,
    /// the database second). Tells a never-sent Create apart from one already sent and awaiting confirmation.</param>
    /// <param name="groupCreateStagedThisEvaluation">True when another rule covering the same account staged its Create in
    /// this evaluation (#2826), so this rule contributes every attribute it writes, whichever changed.</param>
    /// <param name="stagesRegardlessOfWhatChanged">True for a rule sending everything it writes (it has started covering the
    /// account) and for a recall's clears (#3209), neither of which depends on which Metaverse attribute changed, so the
    /// relevance check against <paramref name="changedAttributes"/> is skipped.</param>
    OutboundStagingDecision DecideOutboundStaging(
        MetaverseObject mvo,
        SyncRule exportRule,
        ConnectedSystemObject? existingCso,
        List<MetaverseObjectAttributeValue> changedAttributes,
        bool recallSemantics,
        PendingExport? existingPendingExport,
        bool groupCreateStagedThisEvaluation = false,
        bool stagesRegardlessOfWhatChanged = false);

    /// <summary>
    /// Merges newly evaluated attribute changes into a Pending Export this run has already staged for the
    /// same CSO, mutating the staged export in place. Export evaluation wins a merge-key collision; an
    /// incoming whole-attribute replace supersedes every staged change for that attribute first (#1199).
    /// Pure in-memory mutation: nothing is persisted.
    /// </summary>
    /// <param name="stagedPendingExport">The Pending Export already staged for the CSO, mutated in place.</param>
    /// <param name="newChanges">The newly evaluated attribute changes to merge in.</param>
    PendingExportMergeResult MergeAttributeChangesIntoPendingExport(
        PendingExport stagedPendingExport,
        List<PendingExportAttributeValueChange> newChanges);

    /// <summary>
    /// Withdraws the changes staged on a Pending Export that an export evaluation has just found unnecessary,
    /// because the target already holds what the evaluation's skipped (no-net-change) changes would set: the same
    /// supersede rule as <see cref="MergeAttributeChangesIntoPendingExport"/>, applied when the answer for an
    /// attribute is "no change". A change already sent and awaiting confirmation is kept, and a class add the withdrawal
    /// leaves nothing to oblige is withdrawn with it. Pure in-memory mutation.
    /// </summary>
    /// <param name="stagedPendingExport">The Pending Export already staged for the CSO, mutated in place.</param>
    /// <param name="alreadyCurrentChanges">The changes the evaluation skipped as already current on the target.</param>
    /// <param name="objectType">The Object Type the Pending Export writes, for its class membership; null leaves class
    /// adds as they are.</param>
    /// <returns>The staged changes withdrawn, which the run records on the object's execution item (#2001).</returns>
    List<PendingExportAttributeValueChange> WithdrawChangesAlreadyCurrent(
        PendingExport stagedPendingExport,
        IReadOnlyCollection<PendingExportAttributeValueChange> alreadyCurrentChanges,
        ConnectedSystemObjectType? objectType);

    /// <summary>
    /// Creates the Pending Export attribute value changes an export Synchronisation Rule's Attribute Flow
    /// mappings produce for a Metaverse Object change (the outbound delta computation, #288 extraction):
    /// Create operations carry all mapped attributes, Update operations only what changed, with optional
    /// no-net-change detection against the target CSO's cached attribute values.
    /// </summary>
    /// <param name="mvo">The Metaverse Object to create changes for.</param>
    /// <param name="exportRule">The export rule containing attribute mappings.</param>
    /// <param name="changedAttributes">The MVO attributes that changed.</param>
    /// <param name="changeType">Whether this is a Create or Update operation.</param>
    /// <param name="existingCso">The existing CSO (for Update operations only) to compare values against.</param>
    /// <param name="csoAttributeCache">Optional cache of target CSO attribute values for no-net-change detection.</param>
    /// <param name="csoAlreadyCurrentCount">Output: count of attributes skipped because the CSO already has the value.</param>
    /// <param name="expressionEvaluator">The evaluator for expression-based mappings; a caller that passes
    /// none gets a per-call default.</param>
    /// <param name="removedAttributes">Optional set of attribute values removed from the MVO. The change shape follows
    /// the target attribute's plurality (#2182): where both source and target are multi-valued, a removed value becomes a
    /// Remove change; everywhere else the target gets one Update carrying the value that survives, or a null-clearing
    /// Update when none does.</param>
    /// <param name="mvAttributeDictionary">Optional pre-built MVO attribute dictionary for expression evaluation.</param>
    /// <param name="preResolvedReferenceValues">Optional pre-resolved reference values (reference recall, #908).</param>
    /// <param name="flowErrors">Optional collector for Attribute Flow errors (multi-valued to single-valued truncation).</param>
    /// <param name="stageEveryMapping">True for a rule that has just started covering an account it did not create
    /// (#2826): an Update stages every mapping, as a Create would, still dropping what the account already holds.</param>
    List<PendingExportAttributeValueChange> ComputeAttributeValueChanges(
        MetaverseObject mvo,
        SyncRule exportRule,
        List<MetaverseObjectAttributeValue> changedAttributes,
        PendingExportChangeType changeType,
        ConnectedSystemObject? existingCso,
        ILookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue>? csoAttributeCache,
        out int csoAlreadyCurrentCount,
        IExpressionEvaluator? expressionEvaluator = null,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null,
        Dictionary<string, object?>? mvAttributeDictionary = null,
        IReadOnlyDictionary<Guid, ResolvedRecallReference>? preResolvedReferenceValues = null,
        List<AttributeFlowError>? flowErrors = null,
        List<PendingExportAttributeValueChange>? noNetChangeSkipped = null,
        bool stageEveryMapping = false);

    /// <summary>
    /// Decides the removal change a reference recall stages for one matched target row (#908/#1003). The shape
    /// follows the target attribute's plurality (#2182): where both source and target are multi-valued, a Remove
    /// carrying the resolved value and naming the departing member's Connected System Object (#2809), or null when that
    /// value cannot be resolved (nothing can be staged; the orchestrator counts it as dropped); everywhere else a
    /// null-clearing Update.
    /// </summary>
    /// <param name="flow">The direct reference flow whose target attribute still holds the deleted value.</param>
    /// <param name="removal">The deleted object's resolved reference in the flow's target system, or null.</param>
    PendingExportAttributeValueChange? DecideRecallRemovalChange(
        ReferenceRecallDirectFlow flow,
        ResolvedRecallReference? removal);

    /// <summary>
    /// Decides how recall changes combine with the Pending Export already attached to the target CSO (#1003):
    /// an existing Delete wins, an existing Create is protected, and an existing Update merges into the recall
    /// changes (recall wins a merge-key collision; surviving changes cloned with fresh ids; changes whose
    /// unresolved reference is a deleted object purged). Pure in-memory mutation of the dictionary.
    /// </summary>
    /// <param name="recallChangesByMergeKey">The recall changes staged for the CSO, keyed by merge key; mutated in place.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to the CSO, if any.</param>
    /// <param name="deletedMvoIds">The Metaverse Objects deleted in this operation.</param>
    RecallPendingExportMergeResult MergeRecallChangesWithExistingPendingExport(
        Dictionary<string, PendingExportAttributeValueChange> recallChangesByMergeKey,
        PendingExport? existingPendingExport,
        HashSet<Guid> deletedMvoIds);

    /// <summary>
    /// Removes from a Pending Export every attribute value change whose unresolved reference is one of the
    /// deleted Metaverse Objects: the removal is a no-op in that target and could never resolve at export
    /// time. Pure in-memory mutation; returns how many changes were removed.
    /// </summary>
    /// <param name="pendingExport">The Pending Export to purge, mutated in place.</param>
    /// <param name="deletedMvoIds">The Metaverse Objects deleted in this operation.</param>
    int PurgeChangesReferencingDeletedObjects(PendingExport pendingExport, HashSet<Guid> deletedMvoIds);

    /// <summary>
    /// Selects the Object Matching Rules export matching should try for an export Synchronisation Rule, in
    /// the order to try them: the Connected System's matching mode chooses between the Connected System
    /// Object Type's shared rules and the Synchronisation Rule's own. Empty means matching is not attempted
    /// (including when the rule's Connected System or Connected System Object Type navigation is not loaded).
    /// The per-rule candidate query stays with the orchestrator.
    /// </summary>
    /// <param name="exportRule">The export Synchronisation Rule about to provision.</param>
    IReadOnlyList<ObjectMatchingRule> SelectExportMatchingRules(SyncRule exportRule);

    /// <summary>
    /// Flush-time reconciliation (#218): pairs each deferred Create or Update Pending Export with a Pending
    /// Delete already persisted for the same Connected System Object. Create + Delete cancel each other; an
    /// Update is dropped in favour of the Delete. Deferred exports that are not Pending, persisted exports that
    /// are not Pending Deletes, and objects with no persisted export are left alone. Pure; mutates nothing.
    /// </summary>
    /// <param name="deferredPendingExports">The page's deferred (not yet persisted) Pending Exports.</param>
    /// <param name="persistedPendingExportsByCsoId">Pending Exports already persisted, keyed by Connected System Object id.</param>
    IReadOnlyList<DeferredDeleteReconciliation> ReconcileDeferredExportsAgainstPersistedDeletes(
        IReadOnlyCollection<PendingExport> deferredPendingExports,
        IReadOnlyDictionary<Guid, PendingExport> persistedPendingExportsByCsoId);

    /// <summary>
    /// Selects the queued changes on an Update Pending Export that no longer have a reason to be sent: a change attributed to an export Synchronisation Rule is withdrawn when that rule no longer exists or is
    /// disabled, when it has no enabled Attribute Flow for the change's attribute, or when the account is no longer
    /// joined (it left the rule's scope with the Disconnect action). Class membership changes have no Attribute Flow of
    /// their own and are withdrawn with their rule, the join, or any of that rule's attribute changes on the export
    /// (the classes were planned for those attributes; the next evaluation replans them). Only changes awaiting a send
    /// (Pending or ExportedNotConfirmed) are considered; changes with no rule attribution, Create and Delete exports,
    /// and exports a connector is executing are never selected. Pure; mutates nothing.
    /// </summary>
    /// <param name="pendingExport">The Pending Export to examine, with its attribute changes loaded.</param>
    /// <param name="connectedSystemObjectIsJoined">Whether the account is still joined to a Metaverse Object.</param>
    /// <param name="syncRulesById">The Connected System's Synchronisation Rules (enabled and disabled), with their
    /// Attribute Flows loaded. A rule id missing from it means the rule was deleted.</param>
    /// <param name="classMembershipAttributeIds">The Connected System's class membership attribute ids.</param>
    IReadOnlyList<PendingExportAttributeValueChange> SelectQueuedChangesWithoutAuthority(
        PendingExport pendingExport,
        bool connectedSystemObjectIsJoined,
        IReadOnlyDictionary<int, SyncRule> syncRulesById,
        IReadOnlySet<int> classMembershipAttributeIds);

    /// <summary>
    /// Selects the queued changes an export Synchronisation Rule left on an Update Pending Export when its account left the
    /// rule's scope and the join was kept (#3170): the rule stops covering the account and a kept join exports nothing, so
    /// the changes it queued while the object was in scope are withdrawn. Only changes attributed to
    /// <paramref name="departingRuleId"/> and awaiting a send (Pending or ExportedNotConfirmed) are selected; another rule's
    /// changes, changes with no rule attribution, Create and Delete exports, and exports a connector is executing never are.
    /// Pure; mutates nothing.
    /// </summary>
    /// <param name="pendingExport">The account's Pending Export, with its attribute changes loaded.</param>
    /// <param name="departingRuleId">The id of the export Synchronisation Rule the object left the scope of.</param>
    IReadOnlyList<PendingExportAttributeValueChange> SelectQueuedChangesOfDepartingRule(PendingExport pendingExport, int departingRuleId);
}
