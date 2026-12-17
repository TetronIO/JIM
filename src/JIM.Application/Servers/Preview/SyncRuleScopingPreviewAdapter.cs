// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Expressions;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using System.Runtime.CompilerServices;

namespace JIM.Application.Servers.Preview;

/// <summary>
/// What changing a Synchronisation Rule's Scoping Criteria would do (#1436, gap G1): the edit that silently
/// decides which objects a rule manages at all.
///
/// Scope is the change whose consequences are decided somewhere else, which is what makes it worth previewing.
/// Narrowing a criterion takes objects out of scope, and what that costs is read from a different setting: an
/// import rule's Out-of-Scope Action can disconnect every object that leaves, and an export rule's Deprovisioning
/// Action can delete them from the target system. Widening pulls objects in, and what that creates is decided by
/// projection and provisioning. So the preview answers per object, in three parts:
///
/// - **Leaving scope**, split by what it actually costs: a joined object whose join breaks and whose contributed
///   values are recalled, a joined object that keeps its join and merely stops receiving flow, and an unjoined
///   object that loses JIM nothing.
/// - **Entering scope**, put to the synchronisation preview engine (#288) with the proposal substituted for the
///   stored rule, so a projection, a join or a provisioning is the engine's own answer rather than this adapter's
///   reading of the configuration.
/// - **Downstream**, through the shared deletion-eligibility evaluator: which identities the departures would
///   leave eligible for deletion.
///
/// The honesty that matters most here is negative. An import rule's scope exit only disconnects when the object is
/// out of scope of EVERY import rule carrying criteria, because a criteria-less rule is in scope for everything.
/// Beside such a sibling, narrowing this rule disconnects nobody at all, and a preview that counted disconnections
/// would be a confident number about a change that does nothing. What does happen there (#2821) is reported as a
/// plain scope exit: under Disconnect the rule's contributed values are handed to the rules that still cover the
/// object, and the join stays.
/// </summary>
public class SyncRuleScopingPreviewAdapter : IConfigurationChangePreviewAdapter
{
    private readonly JimApplication _application;
    private readonly ISyncEngine _syncEngine;

    /// <summary>
    /// How a scope transition is written into a delta row's value columns, so the drill-down reads as the change
    /// the administrator just made rather than as an internal transition name.
    /// </summary>
    private const string ScopeAttributeName = PreviewScopeAnswer.AttributeName;
    private const string InScopeValue = PreviewScopeAnswer.InScopeValue;
    private const string OutOfScopeValue = PreviewScopeAnswer.OutOfScopeValue;

    /// <summary>
    /// How many objects entering scope are put to the preview engine per batch. Batched because the engine builds
    /// a shared evaluation context per call, and that context is the expensive half of a single-object preview.
    /// </summary>
    private const int EngineBatchSize = 200;

    public SyncRuleScopingPreviewAdapter(JimApplication application, ISyncEngine syncEngine)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
    }

    public ConfigurationChangePreviewSurface Surface => ConfigurationChangePreviewSurface.SynchronisationRuleScope;

    public bool ProducesDeltas => true;

    public Type ProposalType => typeof(SyncRuleScopingProposal);

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<int>> GetEvaluatedConnectorSpacesAsync(PreviewContext context) =>
        PreviewConnectorSpaces.ForSyncRule(await GetRuleAsync(context));

    public async Task<List<PreviewValidationFinding>> ValidateAsync(PreviewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var proposal = context.ProposedAs<SyncRuleScopingProposal>();
        var rule = await GetRuleAsync(context);
        var findings = new List<PreviewValidationFinding>();

        var storedScope = SyncRuleScopingProposal.FromCurrentScope(rule);
        if (storedScope.DescribesSameScopeAs(proposal))
        {
            findings.Add(PreviewValidationFinding.Of(
                PreviewValidationSeverity.Information,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalSameAsStored)),
                nameof(SyncRule.ObjectScopingCriteriaGroups)));
            return findings;
        }

        // A criterion the evaluator cannot read is worse than a wrong one: it contributes nothing, so the proposal
        // silently evaluates wider than it looks. Caught here rather than at evaluation, where it would surface as
        // a failed preview with a stack trace instead of a sentence.
        foreach (var message in DescribeUnreadableCriteria(rule, proposal))
            findings.Add(PreviewValidationFinding.Of(PreviewValidationSeverity.Blocking, message, nameof(SyncRule.ObjectScopingCriteriaGroups)));

        if (proposal.IsUnscoped && !storedScope.IsUnscoped)
        {
            MessageArgument typeName = rule.ConnectedSystemObjectType?.Name ?? (MessageArgument)JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingConfiguredType));
            findings.Add(PreviewValidationFinding.Of(
                PreviewValidationSeverity.Warning,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalRemovesEveryCriterion), typeName),
                nameof(SyncRule.ObjectScopingCriteriaGroups)));
        }

        if (!rule.Enabled)
        {
            findings.Add(PreviewValidationFinding.Of(
                PreviewValidationSeverity.Information,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalRuleDisabled)),
                nameof(SyncRule.Enabled)));
        }

        if (rule.Direction == SyncRuleDirection.Import)
        {
            var unscopedSibling = (await GetImportRulesForTypeAsync(rule))
                .FirstOrDefault(sibling => sibling.Id != rule.Id && sibling.ObjectScopingCriteriaGroups.Count == 0);

            if (unscopedSibling != null)
            {
                findings.Add(PreviewValidationFinding.Of(
                    PreviewValidationSeverity.Warning,
                    rule.InboundOutOfScopeAction == InboundOutOfScopeAction.Disconnect
                        ? JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalUnscopedSiblingDisconnect), unscopedSibling.Name)
                        : JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalUnscopedSiblingRemainJoined), unscopedSibling.Name),
                    nameof(SyncRule.ObjectScopingCriteriaGroups)));
            }
        }

        return findings;
    }

    public async Task<PreviewCostEstimate> EstimateCostAsync(PreviewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var proposal = context.ProposedAs<SyncRuleScopingProposal>();
        var rule = await GetRuleAsync(context);

        if (SyncRuleScopingProposal.FromCurrentScope(rule).DescribesSameScopeAs(proposal))
            return new PreviewCostEstimate(0);

        // The whole population of the rule's type, joined or not: a scope change can move any of them, and the
        // unjoined ones are exactly what a widening would newly project.
        int affected;
        if (rule.Direction == SyncRuleDirection.Export)
        {
            var metaverseObjectType = rule.MetaverseObjectType
                ?? await _application.Metaverse.GetMetaverseObjectTypeAsync(rule.MetaverseObjectTypeId, false);
            affected = metaverseObjectType == null
                ? 0
                : await _application.Metaverse.GetMetaverseObjectOfTypeCountAsync(metaverseObjectType);
        }
        else
        {
            affected = await _application.ConnectedSystems.GetConnectedSystemObjectCountOfTypeAsync(
                rule.ConnectedSystemId, rule.ConnectedSystemObjectTypeId);
        }

        return new PreviewCostEstimate(affected);
    }

    /// <summary>
    /// Counts by streaming the same evaluation the drill-down performs, rather than from set-based SQL.
    /// </summary>
    /// <remarks>
    /// A documented departure from the framework's "counts come from SQL alone" rule, for the same reason as the
    /// destructive-toggle adapter: scope membership is a criteria tree over attribute values, with relative dates
    /// resolved against the moment of evaluation, and it has no SQL form. Counting any other way would mean a
    /// second implementation of scope evaluation that could disagree with the engine's, which is precisely the
    /// failure this framework exists to prevent.
    /// </remarks>
    public async Task<List<PreviewImpactCount>> CountImpactAsync(PreviewContext context) =>
        await PreviewImpactCounter.CountAsync((await CreateImpactCounterAsync(context))!, EvaluateDeltasAsync(context, CancellationToken.None));

    /// <summary>
    /// Stage 2 counted in the framework's one evaluation pass (#1530): one per delta, per transition, exactly as
    /// <see cref="CountImpactAsync"/> counts.
    /// </summary>
    public async Task<IPreviewImpactCounter?> CreateImpactCounterAsync(PreviewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var rule = await GetRuleAsync(context);
        return PreviewImpactCounter.PerDelta(connectedSystemId: rule.ConnectedSystemId);
    }

    public async IAsyncEnumerable<PreviewDelta> EvaluateDeltasAsync(PreviewContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var proposal = context.ProposedAs<SyncRuleScopingProposal>();
        var rule = await GetRuleAsync(context);

        // No scope change means no object can move, so the population is not read at all.
        if (SyncRuleScopingProposal.FromCurrentScope(rule).DescribesSameScopeAs(proposal))
            yield break;

        var standIn = await MaterialiseAsync(rule, proposal);

        if (rule.Direction == SyncRuleDirection.Export)
        {
            await foreach (var delta in EvaluateOutboundAsync(rule, standIn, cancellationToken))
                yield return delta;
        }
        else
        {
            await foreach (var delta in EvaluateInboundAsync(rule, standIn, cancellationToken))
                yield return delta;
        }
    }

    /// <summary>
    /// The inbound walk: every object of the import rule's type, classified by which side of the rule's scope it
    /// sits on now and would sit on under the proposal, then by what that costs.
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> EvaluateInboundAsync(SyncRule rule, SyncRule standIn,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var siblings = await GetImportRulesForTypeAsync(rule);
        var proposedSiblings = siblings.Select(sibling => sibling.Id == rule.Id ? standIn : sibling).ToList();

        // A criteria-less import rule is in scope for everything, so while one stands over this type no object can
        // reach the out-of-scope path at all, whatever this rule's criteria say.
        var anySiblingCoversEverything = proposedSiblings.Any(sibling => sibling.ObjectScopingCriteriaGroups.Count == 0);

        // One clock for the whole evaluation, so a long stream cannot classify two identical objects differently
        // depending on when each is reached (relative date criteria resolve against it).
        var asAt = DateTime.UtcNow;

        var disconnectionsByMetaverseObject = new Dictionary<Guid, int>();
        var enteringUnjoined = new List<ConnectedSystemObject>(EngineBatchSize);

        await foreach (var cso in _application.ConnectedSystems
            .StreamConnectedSystemObjectsOfType(rule.ConnectedSystemId, rule.ConnectedSystemObjectTypeId)
            .WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var now = Decide(() => _application.ScopingEvaluation.IsCsoInScopeForImportRule(cso, rule, asAt));
            var proposed = Decide(() => _application.ScopingEvaluation.IsCsoInScopeForImportRule(cso, standIn, asAt));
            if (proposed.Failure != null)
            {
                if (now.Failure == null)
                    yield return ScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail, rule, cso,
                        now.Describe(), proposed.Describe());
                continue;
            }

            // An object whose scope cannot be decided today is left untouched by the run, joins and all, so a joined
            // one stands as in scope and an unjoined one as out of it.
            var inScopeNow = now.Failure == null ? now.InScope : cso.MetaverseObjectId.HasValue;
            var inScopeProposed = proposed.InScope;
            if (inScopeNow == inScopeProposed)
                continue;

            if (inScopeNow)
            {
                var delta = await ClassifyInboundDepartureAsync(rule, cso, proposedSiblings, anySiblingCoversEverything, asAt,
                    disconnectionsByMetaverseObject);
                if (delta != null)
                    yield return delta;
                continue;
            }

            if (cso.MetaverseObjectId.HasValue)
            {
                // Already joined, so nothing is created; the rule simply starts contributing to it again.
                yield return ScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallInScope, rule, cso,
                    OutOfScopeValue, InScopeValue);
                continue;
            }

            enteringUnjoined.Add(cso);
            if (enteringUnjoined.Count < EngineBatchSize)
                continue;

            foreach (var delta in await ClassifyInboundArrivalsAsync(rule, standIn, enteringUnjoined, cancellationToken))
                yield return delta;
            enteringUnjoined.Clear();
        }

        foreach (var delta in await ClassifyInboundArrivalsAsync(rule, standIn, enteringUnjoined, cancellationToken))
            yield return delta;

        await foreach (var delta in PreviewDeletionEligibilityEvaluator.EvaluateAsync(
            _application, _syncEngine, rule.ConnectedSystemId, disconnectionsByMetaverseObject, cancellationToken))
        {
            yield return delta;
        }
    }

    /// <summary>
    /// What one object leaving an import rule's scope actually costs, which is not decided by this rule alone.
    /// </summary>
    private async Task<PreviewDelta?> ClassifyInboundDepartureAsync(SyncRule rule, ConnectedSystemObject cso,
        List<SyncRule> proposedSiblings, bool anySiblingCoversEverything, DateTime asAt,
        Dictionary<Guid, int> disconnectionsByMetaverseObject)
    {
        // Out of this rule's scope is not out of scope: the engine acts only when every import rule with criteria
        // has let the object go.
        // A sibling that cannot decide the object leaves it untouched, which keeps it as covered as being in scope.
        var stillCoveredElsewhere = anySiblingCoversEverything || proposedSiblings.Any(sibling =>
            sibling.Id != rule.Id
            && sibling.ObjectScopingCriteriaGroups.Count > 0
            && Decide(() => _application.ScopingEvaluation.IsCsoInScopeForImportRule(cso, sibling, asAt)) is var answer
            && (answer.Failure != null || answer.InScope));

        if (stillCoveredElsewhere)
        {
            // Each rule's Out-of-Scope Action applies when the object leaves that rule (#2821). Under Disconnect, with
            // the Object Type recalling contributed values, what this rule contributed is handed to the rules that still
            // cover the object and the join stays: a scope exit, never a disconnection. Remain Joined keeps the values,
            // and a rule that flows nothing into the Metaverse has none to hand over, so for those nothing changes.
            var valuesHandedOver = cso.MetaverseObjectId.HasValue
                && rule.InboundOutOfScopeAction == InboundOutOfScopeAction.Disconnect
                && cso.Type is { RemoveContributedAttributesOnObsoletion: true }
                && rule.AttributeFlowRules.Any(mapping => mapping.TargetMetaverseAttributeId.HasValue || mapping.TargetMetaverseAttribute != null);
            return valuesHandedOver
                ? ScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope, rule, cso, InScopeValue, OutOfScopeValue)
                : null;
        }

        if (!cso.MetaverseObjectId.HasValue)
        {
            // Nothing is lost: an unjoined object was only ever a projection candidate.
            return ScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope, rule, cso,
                InScopeValue, OutOfScopeValue);
        }

        // The action is the engine's: the rules that held the object decide, and Remain Joined wins (#2823). With several
        // import rules over one type that need not be this rule's own action.
        var action = (await PreviewLastScopeExit.DecideAsync(_application, _syncEngine, cso, proposedSiblings))[0];
        // A join an export rule made is kept whatever the action (#2021): only the import rule's values can go.
        if (action != InboundOutOfScopeAction.Disconnect || SyncEngine.IsJoinMadeByExportRule(cso))
        {
            // The join survives and Attribute Flow stops, which is a real consequence and a materially different
            // one: nothing is recalled from the Metaverse and no identity becomes deletable.
            return ScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope, rule, cso,
                InScopeValue, OutOfScopeValue);
        }

        var metaverseObjectId = cso.MetaverseObjectId.Value;
        disconnectionsByMetaverseObject[metaverseObjectId] =
            disconnectionsByMetaverseObject.GetValueOrDefault(metaverseObjectId) + 1;

        return ScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject, rule, cso,
            InScopeValue, OutOfScopeValue, metaverseObjectId);
    }

    /// <summary>
    /// What the unjoined objects entering scope would become, answered by the preview engine with the proposal
    /// substituted for the stored rule, so a projection or a join is its verdict and not this adapter's guess.
    /// </summary>
    private async Task<List<PreviewDelta>> ClassifyInboundArrivalsAsync(SyncRule rule, SyncRule standIn,
        List<ConnectedSystemObject> arrivals, CancellationToken cancellationToken)
    {
        var deltas = new List<PreviewDelta>();
        if (arrivals.Count == 0)
            return deltas;

        var previews = await _application.SyncPreview.PreviewSyncForCsosAsync(
            rule.ConnectedSystemId, [.. arrivals.Select(cso => cso.Id)], standIn, cancellationToken);

        // The engine's verdict where it reached one, and plain scope entry where it did not: an object it could not
        // speak for has still entered scope, and reporting nothing for it would lose it from the count entirely.
        deltas.AddRange(arrivals.Select(cso => ScopeDelta(
            DescribeArrival(previews.GetValueOrDefault(cso.Id)), rule, cso, OutOfScopeValue, InScopeValue)));

        return deltas;
    }

    /// <summary>
    /// The outbound walk: every Metaverse Object of the export rule's type, classified by which side of the rule's
    /// scope it sits on and whether it already has an object in the target system.
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> EvaluateOutboundAsync(SyncRule rule, SyncRule standIn,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var asAt = DateTime.UtcNow;
        var disconnectionsByMetaverseObject = new Dictionary<Guid, int>();

        // The stream carries each value's attribute id, which an attribute criterion reads; an expression reads the
        // object by attribute name, so the names are supplied from the type's schema when either scope needs them.
        var metaverseAttributesById = PreviewMetaverseObjectAttributes.WhenReadByName(standIn, rule);

        // The other enabled export rules on the same system and Object Type: an identity one of them still covers keeps its
        // account when it leaves this rule's scope, because that rule takes it over (#2822).
        var siblingExportRules = (await _application.ConnectedSystems.GetSyncRulesAsync(rule.ConnectedSystemId, includeDisabledSyncRules: false))
            .Where(sibling => sibling.Id != rule.Id && sibling.Direction == SyncRuleDirection.Export &&
                              sibling.ConnectedSystemObjectTypeId == rule.ConnectedSystemObjectTypeId &&
                              sibling.MetaverseObjectTypeId == rule.MetaverseObjectTypeId)
            // By id, the order the run plans an export group in (SyncEngine.PlanExportGroups): with the departing rule gone, the
            // group's lead is its first provisioning rule by id, and that lead is the one rule the run hands the account to (#3251).
            .OrderBy(sibling => sibling.Id)
            .ToList();

        var joinBreakEvaluator = new ExportJoinBreakEvaluator(_application.SyncRepository, _application.ScopingEvaluation);

        // The stream is read in batches so the export rules recorded as covering each batch's accounts (#3170) are read in one
        // statement, not one per object.
        await foreach (var batch in InBatchesAsync(
            _application.Metaverse.StreamMetaverseObjectsOfType(rule.MetaverseObjectTypeId), OutboundBatchSize, cancellationToken))
        {
            // A rule whose coverage JIM has not finished recording is not known to cover anything, so it has no say over an
            // account no export rule manages, as in the run.
            var coverageByCsoId = rule.CoverageRecordedAt == null
                ? new Dictionary<Guid, HashSet<int>>()
                : await _application.SyncRepository.GetExportRuleCoveragesAsync(batch
                    .SelectMany(batched => batched.ConnectedSystemObjects)
                    .Where(cso => cso.ConnectedSystemId == rule.ConnectedSystemId)
                    .Select(cso => cso.Id)
                    .Distinct()
                    .ToList());

            // A Disconnect ends a join only where no import rule still holds it (#3170), as in the run. The answer for the
            // batch's accounts is read together, so the walk costs a statement per batch and not one per object.
            var joinBreakByCsoId = rule.OutboundDeprovisionAction == OutboundDeprovisionAction.Disconnect
                ? await joinBreakEvaluator.DecideAsync([.. batch
                    .SelectMany(batched => batched.ConnectedSystemObjects)
                    .Where(cso => cso.ConnectedSystemId == rule.ConnectedSystemId)])
                : [];

            // What the export rule has queued for the accounts it may have to withdraw it from, in one statement for the batch (#3191,
            // #3192): the accounts whose joins an import rule holds, since a kept join exports nothing, and the accounts the rule
            // covers or manages, since the run withdraws what a rule queued once another rule keeps the account.
            var withdrawalCandidateIds = joinBreakByCsoId
                .Where(pair => pair.Value.Outcome != ExportJoinBreakOutcome.BreakJoin)
                .Select(pair => pair.Key)
                .Concat(batch
                    .SelectMany(batched => batched.ConnectedSystemObjects)
                    .Where(cso => cso.ConnectedSystemId == rule.ConnectedSystemId &&
                                  (RuleHasASayOver(rule, cso, coverageByCsoId.TryGetValue(cso.Id, out var covering) && covering.Contains(rule.Id)) ||
                                   RuleManagesAnAccountNotCreatedYet(rule, cso)))
                    .Select(cso => cso.Id))
                .Distinct()
                .ToList();
            var queuedByCsoId = withdrawalCandidateIds.Count == 0
                ? []
                : await _application.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(withdrawalCandidateIds) ?? [];

            // Under Recall the run's own clears replace some of what is queued, and it clears only what the account holds, so the
            // values the accounts hold are read, in one statement for the batch and only for an account the rule has queued
            // something on.
            var heldAttributeIdsByCsoId = standIn.OutboundOutOfScopeAction != OutboundOutOfScopeAction.RecallValues
                ? []
                : await ReadHeldAttributeIdsAsync([.. queuedByCsoId
                    .Where(pair => _syncEngine.SelectQueuedChangesOfDepartingRule(pair.Value, rule.Id).Count > 0)
                    .Select(pair => pair.Key)]);

            // The identities entering scope that already have an account, put to the preview engine together once the batch's scope
            // answers are given, so what the rule would send each of them is one engine call per chunk and not one per identity (#3228).
            var enteringWithAccount = new List<(MetaverseObject Mvo, ConnectedSystemObject Account)>();

            foreach (var mvo in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                PreviewMetaverseObjectAttributes.Attach(mvo, metaverseAttributesById);

                var targetObject = mvo.ConnectedSystemObjects
                    .FirstOrDefault(cso => cso.ConnectedSystemId == rule.ConnectedSystemId);

                // The stream carries every join, so connection criteria (#2021) need no further read.
                var connections = MetaverseObjectConnections.From(mvo);
                var now = Decide(() => _application.ScopingEvaluation.IsMvoInScopeForExportRule(mvo, rule, asAt, connections));
                var proposed = Decide(() => _application.ScopingEvaluation.IsMvoInScopeForExportRule(mvo, standIn, asAt, connections));
                if (proposed.Failure != null)
                {
                    if (now.Failure == null)
                        yield return MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail, rule, mvo,
                            targetObject, now.Describe(), proposed.Describe());
                    continue;
                }

                // As inbound: an identity whose scope cannot be decided today is left as it is, so one with a target
                // object stands as in scope.
                var inScopeNow = now.Failure == null ? now.InScope : targetObject != null;
                var inScopeProposed = proposed.InScope;
                if (inScopeNow == inScopeProposed)
                    continue;

                if (inScopeNow)
                {
                    if (targetObject == null)
                    {
                        // Nothing to deprovision: the rule never got as far as creating anything for this identity. What
                        // the exit costs is the Connected System Object a provisioning rule would have created and now
                        // will not; under a rule that does not provision it costs nothing at all. Either way this is a Metaverse Object
                        // leaving an EXPORT rule's scope, so the import-side transition, which the panel labels "Leaves
                        // import scope", would name a direction the rule does not have.
                        var exit = rule.ProvisionToConnectedSystem == true
                            ? ActivityRunProfileExecutionItemSyncOutcomeType.WouldStopProvisioning
                            : ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope;
                        yield return MetaverseScopeDelta(exit, rule, mvo, null, InScopeValue, OutOfScopeValue);
                        continue;
                    }

                    // Another rule manages the account, or keeps it by taking it over (#2822, #2826): a scope exit and nothing
                    // more, as in the run. A sibling whose scope cannot be decided leaves the account untouched too.
                    var coveringSiblings = siblingExportRules
                        .Where(sibling => Decide(() =>
                            _application.ScopingEvaluation.IsMvoInScopeForExportRule(mvo, sibling, asAt, connections)) is var answer &&
                            (answer.Failure != null || answer.InScope))
                        .ToList();
                    var coveredByRule = coverageByCsoId.TryGetValue(targetObject.Id, out var coveringRuleIds) && coveringRuleIds.Contains(rule.Id);
                    if (SyncEngine.DecideExportScopeExit(rule, targetObject, coveringSiblings, coveredByRule).Outcome != ExportScopeExitOutcome.Deprovision)
                    {
                        // A covering rule that provisions takes the account over (a hand-over) or, for an account not created yet whose Create
                        // was never sent, provisions afresh (#3197); the engine's own hand-over and verdict decide which, as in the run.
                        var handOverFound = FindExportRuleHandOver(rule, mvo, targetObject, coveringSiblings, queuedByCsoId.GetValueOrDefault(targetObject.Id));
                        if (handOverFound is { Verdict: ExportRuleHandOverVerdict.ProvisionAfresh } provisioningAfresh)
                        {
                            yield return MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
                                rule, mvo, targetObject, InScopeValue, OutOfScopeValue);

                            // The run records the account the covering rule creates in its place beside the cancellation, so the
                            // preview does too: the same delta as for an identity entering a provisioning rule's scope with no
                            // account, naming the covering rule that provisions it.
                            yield return MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned,
                                provisioningAfresh.CoveringRule, mvo, null, OutOfScopeValue, InScopeValue,
                                provisioningAfresh.CoveringRule.Id, provisioningAfresh.CoveringRule.Name);
                            continue;
                        }

                        // The account stays; a rule set to Recall its values clears what it wrote there (#2826).
                        var wouldRecall = WouldRecall(rule, standIn, targetObject, coveringSiblings, coveredByRule, queuedByCsoId.GetValueOrDefault(targetObject.Id));
                        if (wouldRecall)
                            yield return MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                                rule, mvo, targetObject, InScopeValue, OutOfScopeValue);

                        // A covering rule that takes the account over is a hand-over, not a scope exit that reads as a deprovisioning: it
                        // names the rule that takes the account over, as the run's HandedToAnotherExportRule outcome does. The run records
                        // it after what it stages for the object, so it follows the recall here. A scope exit stands alone only where
                        // another rule keeps the account without a hand-over (it already manages it, or the rule never managed it).
                        if (handOverFound is { } takenOver)
                            yield return new PreviewDelta(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                                ObjectDisplayName: mvo.NameOrId,
                                ObjectTypeName: mvo.Type?.Name,
                                MetaverseObjectTypeId: rule.MetaverseObjectTypeId,
                                MetaverseObjectId: mvo.Id,
                                ConnectedSystemObjectId: targetObject.Id,
                                ConnectedSystemId: rule.ConnectedSystemId,
                                OldValue: takenOver.HandOver.DepartedSyncRuleName,
                                NewValue: takenOver.HandOver.CoveringSyncRuleName,
                                SyncRuleId: takenOver.HandOver.CoveringSyncRuleId,
                                SyncRuleName: takenOver.HandOver.CoveringSyncRuleName);
                        else if (!wouldRecall)
                            yield return MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope,
                                rule, mvo, targetObject, InScopeValue, OutOfScopeValue);

                        // A rule that covered the account stops having a say over it: what it queued and had not exported is
                        // withdrawn under either Out-of-Scope Action, less what its own clears replace (#3192).
                        foreach (var withdrawal in DescribeWithdrawalsOnAccountThatStays(rule, standIn, mvo, targetObject, coveringSiblings,
                                     coveredByRule, queuedByCsoId, heldAttributeIdsByCsoId))
                            yield return withdrawal;
                        continue;
                    }

                    if (rule.OutboundDeprovisionAction is OutboundDeprovisionAction.Delete or OutboundDeprovisionAction.Disable)
                    {
                        yield return MetaverseScopeDelta(rule.OutboundDeprovisionAction == OutboundDeprovisionAction.Disable
                                ? ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDisableExport
                                : ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport,
                            rule, mvo, targetObject, InScopeValue, OutOfScopeValue);
                        continue;
                    }

                    // An import rule holds the join: nothing disconnects, so the identity does not edge towards deletion either.
                    if (joinBreakByCsoId.TryGetValue(targetObject.Id, out var joinBreak) && joinBreak.Outcome != ExportJoinBreakOutcome.BreakJoin)
                    {
                        yield return MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept,
                            rule, mvo, targetObject, InScopeValue, OutOfScopeValue);

                        // A kept join exports nothing, so the run also withdraws what the rule had queued for the account (#3191).
                        foreach (var withdrawal in PreviewQueuedChangeWithdrawals.Describe(_syncEngine, rule, targetObject,
                                     queuedByCsoId.GetValueOrDefault(targetObject.Id),
                                     (attributeName, withdrawn, kept) => MetaverseWithdrawalDelta(rule, mvo, targetObject, attributeName, withdrawn, kept)))
                            yield return withdrawal;
                        continue;
                    }

                    disconnectionsByMetaverseObject[mvo.Id] = disconnectionsByMetaverseObject.GetValueOrDefault(mvo.Id) + 1;
                    yield return MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject,
                        rule, mvo, targetObject, InScopeValue, OutOfScopeValue);
                    continue;
                }

                // Entering scope. A rule that provisions creates the target object; one that does not simply begins
                // flowing attributes to an object that must already exist, so reporting a provisioning would overstate
                // what the change does. The export-side entry rather than the import-side one, for the reason above.
                var transition = targetObject == null && rule.ProvisionToConnectedSystem == true
                    ? ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned
                    : ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope;

                yield return MetaverseScopeDelta(transition, rule, mvo, targetObject, OutOfScopeValue, InScopeValue);

                if (targetObject != null)
                    enteringWithAccount.Add((mvo, targetObject));
            }

            // The batch's scope deltas come first, then the values the rule would send the accounts it newly covers.
            await foreach (var sent in DescribeValuesSentToExistingAccountsAsync(rule, standIn, enteringWithAccount, cancellationToken))
                yield return sent;
        }

        await foreach (var delta in PreviewDeletionEligibilityEvaluator.EvaluateAsync(
            _application, _syncEngine, rule.ConnectedSystemId, disconnectionsByMetaverseObject, cancellationToken))
        {
            yield return delta;
        }
    }

    /// <summary>
    /// What the proposed rule would send the accounts it newly covers (#3228): a rule that starts covering an account that already
    /// exists sends everything it writes that the account does not hold (#2826, #3214), and the preview engine answers which
    /// values those are, with the proposal substituted for the stored rule. One delta per attribute the proposed rule itself would
    /// stage on the account: the engine's answer also carries what other rules have outstanding, which this proposal does not
    /// cause, so only the entry for this rule and this account is read. An identity the engine returns nothing for gets nothing
    /// here, and keeps the scope delta already reported for it.
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> DescribeValuesSentToExistingAccountsAsync(SyncRule rule, SyncRule standIn,
        List<(MetaverseObject Mvo, ConnectedSystemObject Account)> entering, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chunk in entering.Chunk(EngineBatchSize))
        {
            var previews = await _application.SyncPreview.PreviewSyncForMvosAsync(
                [.. chunk.Select(pair => pair.Mvo.Id)], standIn, cancellationToken);

            foreach (var (mvo, account) in chunk)
            {
                var updates = previews.GetValueOrDefault(mvo.Id)?.OutboundDecisions.Entries
                    .Where(entry => entry.Kind == OutboundPreviewEntryKind.Staging &&
                                    entry.EffectiveChangeType == PendingExportChangeType.Update &&
                                    entry.SyncRuleId == rule.Id &&
                                    entry.ConnectedSystemId == rule.ConnectedSystemId &&
                                    entry.ExistingTargetCsoId == account.Id)
                    .SelectMany(PreviewStagedAttributeUpdates.Describe) ?? [];

                foreach (var (attributeName, oldValue, newValue) in updates)
                    yield return MetaverseStagedUpdateDelta(rule, mvo, account, attributeName, oldValue, newValue);
            }
        }
    }

    /// <summary>
    /// Whether the rule leaving an account that stays would clear what it wrote there (#2826), as the run decides it: the rule,
    /// as proposed, is set to Recall its values; it writes an attribute Recall can clear that no covering sibling writes; and
    /// it owns the account, by managing it (a hand-over) or by the coverage record listing it, once that record is complete.
    /// The account's own values are not read, so an attribute it holds no value for still counts. An account not created yet
    /// is recalled from only when its Create may have been sent (<see cref="SyncEngine.MayHoldExportedValues"/>, #3209), and
    /// then for the attributes its Create carries or that the engine reads as held (<see cref="SyncEngine.MayHoldValue"/>), the
    /// same answer the run's recall plan gives.
    /// </summary>
    private static bool WouldRecall(SyncRule rule, SyncRule standIn, ConnectedSystemObject account, IReadOnlyList<SyncRule> coveringSiblings,
        bool coveredByRule, PendingExport? persistedPendingExport) =>
        standIn.OutboundOutOfScopeAction == OutboundOutOfScopeAction.RecallValues &&
        SyncEngine.MayHoldExportedValues(account, persistedPendingExport) &&
        SyncEngine.PlanExportRuleRecall(rule, coveringSiblings, attributeId =>
            SyncEngine.MayHoldValue(account, persistedPendingExport, attributeId, accountHoldsValue: account.Status == ConnectedSystemObjectStatus.Normal)).Count > 0 &&
        (SyncEngine.ManagingExportRuleId(account) == rule.Id || coveredByRule);

    /// <summary>Whether the rule manages an account that does not exist yet, which only its queued Create stands for.</summary>
    private static bool RuleManagesAnAccountNotCreatedYet(SyncRule rule, ConnectedSystemObject account) =>
        account.Status == ConnectedSystemObjectStatus.PendingProvisioning &&
        account.TypeId == rule.ConnectedSystemObjectTypeId &&
        SyncEngine.ManagingExportRuleId(account) == rule.Id;

    /// <summary>
    /// The hand-over the run would make of the account as the rule leaves it: the first covering rule (in the run's own sibling
    /// order) that takes it over, with the engine's verdict on it (#2822, #3197), or null when no covering rule does. A verdict of
    /// <see cref="ExportRuleHandOverVerdict.ProvisionAfresh"/> applies only to an account the rule has not created yet; the
    /// engine's own hand-over and verdict decide it all, so the preview cannot drift from the run.
    /// </summary>
    private sealed record ExportRuleHandOverDecision(SyncRule CoveringRule, ExportRuleHandOver HandOver, ExportRuleHandOverVerdict Verdict);

    private static ExportRuleHandOverDecision? FindExportRuleHandOver(
        SyncRule rule, MetaverseObject mvo, ConnectedSystemObject account, IReadOnlyList<SyncRule> coveringSiblings, PendingExport? persistedPendingExport)
    {
        foreach (var sibling in coveringSiblings)
        {
            var handOver = SyncEngine.FindExportRuleHandOver(mvo, sibling, account, [rule, .. coveringSiblings], coveringSiblings);
            if (handOver == null)
                continue;

            var verdict = SyncEngine.DecideExportRuleHandOver(handOver, account, persistedPendingExport);
            return verdict == ExportRuleHandOverVerdict.ProvisionAfresh && !RuleManagesAnAccountNotCreatedYet(rule, account)
                ? null
                : new ExportRuleHandOverDecision(sibling, handOver, verdict);
        }

        return null;
    }

    /// <summary>
    /// Whether the rule is one the run withdraws queued changes for on an account that stays (#3192): it manages the account, so a
    /// covering rule takes it over, or its complete coverage record lists the account. Never a rule that never covered it. An
    /// account not created yet (#3195) has no managing rule to hand over from, so only its coverage record counts.
    /// </summary>
    private static bool RuleHasASayOver(SyncRule rule, ConnectedSystemObject account, bool coveredByRule) =>
        account.TypeId == rule.ConnectedSystemObjectTypeId &&
        ((account.Status == ConnectedSystemObjectStatus.Normal && SyncEngine.ManagingExportRuleId(account) == rule.Id) ||
         (account.Status is ConnectedSystemObjectStatus.Normal or ConnectedSystemObjectStatus.PendingProvisioning && coveredByRule));

    /// <summary>
    /// One Pending Export Changes Withdrawn delta per attribute for what the rule queued on an account that stays (#3192), selected
    /// exactly as the run selects it: the changes the rule queued and had not exported, less those its own recall clears replace.
    /// </summary>
    private IEnumerable<PreviewDelta> DescribeWithdrawalsOnAccountThatStays(SyncRule rule, SyncRule standIn, MetaverseObject mvo,
        ConnectedSystemObject account, IReadOnlyList<SyncRule> coveringSiblings, bool coveredByRule,
        IReadOnlyDictionary<Guid, PendingExport> queuedByCsoId, IReadOnlyDictionary<Guid, HashSet<int>> heldAttributeIdsByCsoId)
    {
        if (!RuleHasASayOver(rule, account, coveredByRule) || !queuedByCsoId.TryGetValue(account.Id, out var queued))
            return [];

        var held = heldAttributeIdsByCsoId.GetValueOrDefault(account.Id) ?? [];
        var ownClears = standIn.OutboundOutOfScopeAction == OutboundOutOfScopeAction.RecallValues && SyncEngine.MayHoldExportedValues(account, queued)
            ? SyncEngine.PlanExportRuleRecall(rule, coveringSiblings, attributeId => SyncEngine.MayHoldValue(account, queued, attributeId, held.Contains(attributeId)))
            : [];

        return PreviewQueuedChangeWithdrawals.Describe(
            SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(queued, rule.Id, ownClears), account,
            (attributeName, withdrawn, kept) => MetaverseWithdrawalDelta(rule, mvo, account, attributeName, withdrawn, kept));
    }

    /// <summary>The attribute ids each account holds a value for, read for the accounts together.</summary>
    private async Task<Dictionary<Guid, HashSet<int>>> ReadHeldAttributeIdsAsync(List<Guid> accountIds)
    {
        if (accountIds.Count == 0)
            return [];

        var values = await _application.SyncRepository.GetCsoAttributeValuesByCsoIdsAsync(accountIds) ?? [];
        return values
            .GroupBy(value => value.ConnectedSystemObject.Id)
            .ToDictionary(group => group.Key, group => group.Select(value => value.AttributeId).ToHashSet());
    }

    #region helpers

    /// <summary>The Metaverse Objects the outbound walk reads together, so per-object lookups become one read per batch.</summary>
    private const int OutboundBatchSize = 500;

    private static async IAsyncEnumerable<List<T>> InBatchesAsync<T>(IAsyncEnumerable<T> source, int size,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var batch = new List<T>(size);
        await foreach (var item in source.WithCancellation(cancellationToken))
        {
            batch.Add(item);
            if (batch.Count < size)
                continue;

            yield return batch;
            batch = new List<T>(size);
        }

        if (batch.Count > 0)
            yield return batch;
    }

    private static PreviewScopeAnswer Decide(Func<bool> isInScope) => PreviewScopeAnswer.Decide(isInScope);

    /// <summary>
    /// What the preview engine said an object entering scope would become.
    /// </summary>
    private static ActivityRunProfileExecutionItemSyncOutcomeType DescribeArrival(SyncPreviewResult? preview) =>
        preview?.Inbound switch
        {
            { WouldProject: true } => ActivityRunProfileExecutionItemSyncOutcomeType.Projected,
            { WouldJoinMetaverseObjectId: not null } => ActivityRunProfileExecutionItemSyncOutcomeType.Joined,
            _ => ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallInScope
        };

    private static PreviewDelta ScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType transition, SyncRule rule,
        ConnectedSystemObject cso, string oldValue, string newValue, Guid? metaverseObjectId = null) =>
        new(transition,
            ObjectDisplayName: cso.NameOrId,
            ObjectTypeName: cso.Type?.Name,
            MetaverseObjectTypeId: rule.MetaverseObjectTypeId,
            MetaverseObjectId: metaverseObjectId ?? cso.MetaverseObjectId,
            ConnectedSystemObjectId: cso.Id,
            ConnectedSystemId: rule.ConnectedSystemId,
            AttributeName: ScopeAttributeName,
            OldValue: oldValue,
            NewValue: newValue);

    private static PreviewDelta MetaverseScopeDelta(ActivityRunProfileExecutionItemSyncOutcomeType transition,
        SyncRule rule, MetaverseObject mvo, ConnectedSystemObject? targetObject, string oldValue, string newValue,
        int? syncRuleId = null, string? syncRuleName = null) =>
        new(transition,
            ObjectDisplayName: mvo.NameOrId,
            ObjectTypeName: mvo.Type?.Name,
            MetaverseObjectTypeId: rule.MetaverseObjectTypeId,
            MetaverseObjectId: mvo.Id,
            ConnectedSystemObjectId: targetObject?.Id,
            ConnectedSystemId: rule.ConnectedSystemId,
            AttributeName: ScopeAttributeName,
            OldValue: oldValue,
            NewValue: newValue,
            SyncRuleId: syncRuleId,
            SyncRuleName: syncRuleName);

    private static PreviewDelta MetaverseStagedUpdateDelta(SyncRule rule, MetaverseObject mvo, ConnectedSystemObject targetObject,
        string attributeName, string? oldValue, string? newValue) =>
        new(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport,
            ObjectDisplayName: mvo.NameOrId,
            ObjectTypeName: mvo.Type?.Name,
            MetaverseObjectTypeId: rule.MetaverseObjectTypeId,
            MetaverseObjectId: mvo.Id,
            ConnectedSystemObjectId: targetObject.Id,
            ConnectedSystemId: rule.ConnectedSystemId,
            AttributeName: attributeName,
            OldValue: oldValue,
            NewValue: newValue);

    private static PreviewDelta MetaverseWithdrawalDelta(SyncRule rule, MetaverseObject mvo, ConnectedSystemObject targetObject,
        string attributeName, string? withdrawn, string? kept) =>
        new(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn,
            ObjectDisplayName: mvo.NameOrId,
            ObjectTypeName: mvo.Type?.Name,
            MetaverseObjectTypeId: rule.MetaverseObjectTypeId,
            MetaverseObjectId: mvo.Id,
            ConnectedSystemObjectId: targetObject.Id,
            ConnectedSystemId: rule.ConnectedSystemId,
            AttributeName: attributeName,
            OldValue: withdrawn,
            NewValue: kept);

    /// <summary>
    /// The proposal as a rule the evaluator can be asked about, with every criterion's attribute entity attached.
    /// </summary>
    private async Task<SyncRule> MaterialiseAsync(SyncRule rule, SyncRuleScopingProposal proposal)
    {
        var connectedSystemAttributes = rule.ConnectedSystemObjectType?.Attributes
            ?? (await _application.ConnectedSystems.GetObjectTypeAsync(rule.ConnectedSystemObjectTypeId))?.Attributes
            ?? [];
        var metaverseAttributes = rule.MetaverseObjectType?.Attributes
            ?? (await _application.Metaverse.GetMetaverseObjectTypeAsync(rule.MetaverseObjectTypeId, true))?.Attributes
            ?? [];

        return SyncRuleScopingProposalMaterialiser.Materialise(rule, proposal, connectedSystemAttributes, metaverseAttributes);
    }

    /// <summary>
    /// Criteria the evaluator could not read, described one per message. A criterion naming an attribute of the
    /// wrong side (a Metaverse Attribute on an import rule, or the reverse) can never be evaluated, so it silently
    /// contributes nothing and the proposal evaluates wider than it reads.
    /// </summary>
    private static IEnumerable<JimMessage> DescribeUnreadableCriteria(SyncRule rule, SyncRuleScopingProposal proposal)
    {
        var wantsConnectedSystemAttribute = rule.Direction == SyncRuleDirection.Import;

        return EnumerateCriteria(proposal.CriteriaGroups)
            .Select(criterion => DescribeIfUnreadable(criterion, wantsConnectedSystemAttribute))
            .Where(message => message != null)
            .Select(message => message!);
    }

    /// <summary>
    /// Why one criterion could not be evaluated, or null where it can be.
    /// </summary>
    private static JimMessage? DescribeIfUnreadable(SyncRuleScopingCriterionProposal criterion, bool wantsConnectedSystemAttribute)
    {
        // An expression reads one side only: the object the rule scopes (#2054).
        if (criterion.IsExpression)
        {
            var otherSide = wantsConnectedSystemAttribute ? ExpressionInputSource.Metaverse : ExpressionInputSource.ConnectedSystem;
            var otherSideInput = ExpressionInputResolver.Resolve(criterion.Expression).FirstOrDefault(input => input.Source == otherSide);
            return otherSideInput == null
                ? null
                : wantsConnectedSystemAttribute
                    ? JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalExpressionReadsMetaverseOnImport), otherSideInput.Accessor)
                    : JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalExpressionReadsConnectedSystemOnExport), otherSideInput.Accessor);
        }

        if (criterion.MetaverseAttributeId == null && criterion.ConnectedSystemAttributeId == null)
        {
            return JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalNamesNoAttribute));
        }

        if (wantsConnectedSystemAttribute && criterion.MetaverseAttributeId != null)
        {
            return JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalReadsMetaverseOnImport));
        }

        if (!wantsConnectedSystemAttribute && criterion.ConnectedSystemAttributeId != null)
        {
            return JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ScopingProposalReadsConnectedSystemOnExport));
        }

        return null;
    }

    private static IEnumerable<SyncRuleScopingCriterionProposal> EnumerateCriteria(
        IEnumerable<SyncRuleScopingCriteriaGroupProposal> groups)
    {
        foreach (var group in groups)
        {
            foreach (var criterion in group.Criteria)
                yield return criterion;

            foreach (var criterion in EnumerateCriteria(group.ChildGroups))
                yield return criterion;
        }
    }

    /// <summary>
    /// The enabled import rules covering the same Connected System Object Type, which together decide whether an
    /// object leaving this rule's scope leaves scope at all.
    /// </summary>
    private async Task<List<SyncRule>> GetImportRulesForTypeAsync(SyncRule rule)
    {
        var rules = await _application.ConnectedSystems.GetSyncRulesAsync(rule.ConnectedSystemId, includeDisabledSyncRules: false);
        return [.. rules.Where(sibling => sibling.Direction == SyncRuleDirection.Import
            && sibling.ConnectedSystemObjectTypeId == rule.ConnectedSystemObjectTypeId)];
    }

    private async Task<SyncRule> GetRuleAsync(PreviewContext context)
    {
        if (context.TargetId is not { } ruleId)
        {
            throw new InvalidOperationException(
                "A Synchronisation Rule scope preview needs the rule's id in the context's TargetId.");
        }

        return await _application.ConnectedSystems.GetSyncRuleAsync(ruleId)
            ?? throw new InvalidOperationException($"Synchronisation Rule {ruleId} does not exist.");
    }

    #endregion
}
