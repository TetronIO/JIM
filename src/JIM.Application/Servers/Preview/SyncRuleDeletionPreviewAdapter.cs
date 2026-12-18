// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Activities;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Preview;
using System.Runtime.CompilerServices;

namespace JIM.Application.Servers.Preview;

/// <summary>
/// What deleting a Synchronisation Rule would do, with the values it contributed or wrote kept or recalled: which Metaverse
/// values would be cleared or handed to another contributor, which values an export rule would clear from the Connected System Objects it
/// covers, which queued Pending Export changes would be withdrawn, and what every other Connected System would be sent as a
/// result.
///
/// The evaluation is the deletion's own recall, run read-only
/// (<see cref="ConnectedSystemServer.PreviewSyncRuleDeletionAsync"/>), so the preview and the deletion cannot disagree. This
/// adapter adds what the framework asks of every surface around that: what is refused or caveated before anything is
/// evaluated, an estimate of the work, and counts an administrator can consent to.
/// </summary>
public class SyncRuleDeletionPreviewAdapter : IConfigurationChangePreviewAdapter
{
    /// <summary>
    /// The transitions whose subject is a Connected System Object in a Connected System rather than the Metaverse Object it is joined to.
    /// Mirrors the Connected System deletion preview's set.
    /// </summary>
    private static readonly HashSet<ActivityRunProfileExecutionItemSyncOutcomeType> TargetObjectTransitions =
    [
        ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport,
        ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport,
        ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDisableExport,
        ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject,
        ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
        ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn,
        ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept,
        ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
        ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule
    ];

    private readonly JimApplication _application;

    public SyncRuleDeletionPreviewAdapter(JimApplication application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
    }

    public ConfigurationChangePreviewSurface Surface => ConfigurationChangePreviewSurface.SynchronisationRuleDeletion;

    public bool ProducesDeltas => true;

    public Type ProposalType => typeof(SyncRuleDeletionProposal);

    /// <inheritdoc />
    /// <remarks>Deleting a rule recalls by provenance, whatever the Connector Space holds, and is not refused by a stopped import.</remarks>
    public Task<IReadOnlyCollection<int>> GetEvaluatedConnectorSpacesAsync(PreviewContext context) => PreviewConnectorSpaces.None;

    public async Task<List<PreviewValidationFinding>> ValidateAsync(PreviewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var syncRuleId = SyncRuleId(context);
        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
        {
            return
            [
                PreviewValidationFinding.Of(PreviewValidationSeverity.Blocking,
                    JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncRuleDeletionRuleGone)))
            ];
        }

        if (await _application.ConnectedSystems.IsSyncRuleBeingDeletedAsync(syncRuleId))
        {
            return
            [
                PreviewValidationFinding.Of(PreviewValidationSeverity.Blocking,
                    JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncRuleDeletionAlreadyDeleting)))
            ];
        }

        var findings = new List<PreviewValidationFinding>();

        // Only an import rule hosts a derived flow's inputs; for an export rule this is empty.
        foreach (var flow in await _application.ConnectedSystems.GetDependentDerivedFlowsOfRuleDeletionAsync(syncRule))
        {
            findings.Add(PreviewValidationFinding.Of(PreviewValidationSeverity.Warning,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncRuleDeletionDerivedFlow),
                    flow.SyncRuleName, flow.ConnectedSystemName, flow.TargetMetaverseAttributeName),
                metaverseAttributeName: flow.TargetMetaverseAttributeName));
        }

        if (syncRule.Direction == SyncRuleDirection.Export)
        {
            // Managed objects another provisioning export rule covers are handed to it by the deletion (#3293); the rest stay joined, managed by none.
            var unmanaged = await _application.ConnectedSystems.GetExportRuleManagedObjectCountAsync(syncRuleId) -
                            await _application.ConnectedSystems.GetExportRuleHandOverCountAsync(syncRuleId);
            if (unmanaged > 0)
            {
                findings.Add(PreviewValidationFinding.Of(PreviewValidationSeverity.Information,
                    JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncRuleDeletionUnmanagedObjects), unmanaged)));
            }
        }

        return findings;
    }

    public Task<PreviewCostEstimate> EstimateCostAsync(PreviewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return _application.ConnectedSystems.EstimateSyncRuleDeletionPreviewAsync(SyncRuleId(context));
    }

    /// <remarks>
    /// Counted by streaming <see cref="EvaluateDeltasAsync"/>, as every engine-driven adapter counts: which values a
    /// deletion clears and which it hands to another contributor is decided by Attribute Priority re-election per object,
    /// which no count query can answer without re-implementing it. One count per transition, of distinct objects.
    /// </remarks>
    public async Task<List<PreviewImpactCount>> CountImpactAsync(PreviewContext context) =>
        await PreviewImpactCounter.CountAsync((await CreateImpactCounterAsync(context))!, EvaluateDeltasAsync(context, CancellationToken.None));

    public Task<IPreviewImpactCounter?> CreateImpactCounterAsync(PreviewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return Task.FromResult<IPreviewImpactCounter?>(PreviewImpactCounter.PerSubject(SubjectOf));
    }

    public async IAsyncEnumerable<PreviewDelta> EvaluateDeltasAsync(PreviewContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var proposal = context.ProposedAs<SyncRuleDeletionProposal>();
        await foreach (var delta in _application.ConnectedSystems.PreviewSyncRuleDeletionAsync(SyncRuleId(context), proposal.KeepContributedValues, cancellationToken))
            yield return delta;
    }

    /// <summary>
    /// The object a delta counts against: the Connected System Object for a transition that happens to one, else the Metaverse Object.
    /// </summary>
    private static Guid? SubjectOf(PreviewDelta delta) =>
        TargetObjectTransitions.Contains(delta.TransitionType)
            ? delta.ConnectedSystemObjectId ?? delta.MetaverseObjectId
            : delta.MetaverseObjectId ?? delta.ConnectedSystemObjectId;

    private static int SyncRuleId(PreviewContext context) =>
        context.TargetId ?? throw new ArgumentException("A Synchronisation Rule deletion preview needs the rule as its target.", nameof(context));
}
