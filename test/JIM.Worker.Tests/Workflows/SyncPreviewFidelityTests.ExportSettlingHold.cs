// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors;
using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Preview fidelity for a change held while an eventually consistent Connected System settles (#3210). The import that
/// held it wrote the value from before the export onto the Connected System Object, so the object reads as drifted, and
/// an export evaluation of the person states the change again. Inside the window the Connector declares the run stages
/// neither, so the value is not sent a second time; the preview must say the same, or an administrator reads an export
/// the run will not make. Once the window has passed the run stages them as it always did, and the preview proposes them.
/// </summary>
public partial class SyncPreviewFidelityTests
{
    private static readonly TimeSpan SettlingWindow = TimeSpan.FromMinutes(10);

    [Test]
    public async Task PreviewSyncForCsoAsync_OfATargetObjectHoldingTheValueFromBeforeAChangeHeldForSettling_ProposesNoCorrectionTheRunDoesNotMakeAsync()
    {
        DeclareAnExportSettlingWindow();
        var ctx = await SetUpDriftAsync(enforceState: true);
        var targetCso = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        var displayNameAttribute = targetCso.AttributeValues.Single(v => v.Attribute.Name == "DisplayName").Attribute;
        var awaited = SeedChangeAwaitingConfirmation(ctx, targetCso, displayNameAttribute, "John Smith", exportedAgo: TimeSpan.FromMinutes(2));
        var change = awaited.AttributeValueChanges.Single();
        var lastExportedAt = change.LastExportedAt;

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Target));

        var queued = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(activity.RunProfileExecutionItems.Concat(SyncRepo.Rpeis.Values)
                    .Any(i => i.ConnectedSystemObjectId == targetCso.Id && i.ObjectChangeType == ObjectChangeType.DriftCorrection),
                Is.False, "the run makes no correction restating the held change");
            Assert.That(queued.Select(pe => (pe.Id, pe.Status)), Is.EqualTo(new[] { (awaited.Id, PendingExportStatus.Exported) }),
                "the run leaves the Pending Export holding the change as the export left it");
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => (c.Status, c.LastExportedAt, c.ExportAttemptCount)),
                Is.EqualTo(new[] { (PendingExportAttributeChangeStatus.ExportedPendingConfirmation, lastExportedAt, 1) }),
                "the held change still awaits confirmation, with the time it was sent");
            Assert.That(preview.DriftCorrections, Is.Empty, "the preview proposes no correction the run does not make");
            Assert.That(preview.Outbound.ProposedExports, Is.Empty);
            Assert.That(preview.OutcomeTree.Select(n => n.OutcomeType),
                Has.No.Member(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_OfATargetObjectWhoseAwaitedChangeIsPastTheSettlingWindow_ProposesTheCorrectionTheRunMakesAsync()
    {
        DeclareAnExportSettlingWindow();
        var ctx = await SetUpDriftAsync(enforceState: true);
        var targetCso = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        var displayNameAttribute = targetCso.AttributeValues.Single(v => v.Attribute.Name == "DisplayName").Attribute;
        SeedChangeAwaitingConfirmation(ctx, targetCso, displayNameAttribute, "John Smith", exportedAgo: TimeSpan.FromMinutes(11));

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Target));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activity.RunProfileExecutionItems.Concat(SyncRepo.Rpeis.Values)
                    .Any(i => i.ConnectedSystemObjectId == targetCso.Id && i.ObjectChangeType == ObjectChangeType.DriftCorrection),
                Is.True, "arrange: once the window has passed the run corrects the drift as it always did");
            Assert.That(preview.DriftCorrections.Select(c => c.AttributeName), Is.EqualTo(new[] { "DisplayName" }));
            Assert.That(preview.OutcomeTree.Select(n => n.OutcomeType),
                Has.Member(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_OfATargetObjectWhoseConnectorDeclaresNoSettlingWindow_ProposesTheCorrectionTheRunMakesAsync()
    {
        var ctx = await SetUpDriftAsync(enforceState: true);
        var targetCso = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        var displayNameAttribute = targetCso.AttributeValues.Single(v => v.Attribute.Name == "DisplayName").Attribute;
        SeedChangeAwaitingConfirmation(ctx, targetCso, displayNameAttribute, "John Smith", exportedAgo: TimeSpan.FromMinutes(2));

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Target));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activity.RunProfileExecutionItems.Concat(SyncRepo.Rpeis.Values)
                    .Any(i => i.ConnectedSystemObjectId == targetCso.Id && i.ObjectChangeType == ObjectChangeType.DriftCorrection),
                Is.True, "arrange: with no window nothing is held, and the run corrects the drift");
            Assert.That(preview.DriftCorrections.Select(c => c.AttributeName), Is.EqualTo(new[] { "DisplayName" }));
            Assert.That(SyncRepo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceCallCount, Is.Zero,
                "neither the run nor the preview asks what is held for a Connector that declares no window");
        }
    }

    /// <summary>
    /// The export evaluation side: an expression mapping is evaluated again on any change to the person, and the target
    /// object holds the value from before the export, so the evaluation states exactly what the held change asserts.
    /// </summary>
    [Test]
    public async Task PreviewSyncForCsoAsync_ChangeOnlyRestatingAChangeHeldForSettling_ProposesNoExportTheRunDoesNotStageAsync()
    {
        DeclareAnExportSettlingWindow();
        var ctx = await SetUpHeldChangeAsync(onAnUnconfirmedCreate: false);
        var held = SyncRepo.PendingExports[ctx.HeldPendingExportId].AttributeValueChanges.Single();
        held.AwaitsInitialPassword = false;
        held.LastExportedAt = DateTime.UtcNow.AddMinutes(-2);
        SetWithdrawalValue(ctx.HrCso, "Title", "Director");
        await ModifyCsoAsync(ctx.HrCso);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Hr.Id, ctx.HrCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Hr));

        AssertNoExportProposedAndNoneStaged(ctx, preview, activity);
        var after = SyncRepo.PendingExports[ctx.HeldPendingExportId].AttributeValueChanges.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(after.LastExportedAt, Is.EqualTo(held.LastExportedAt));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ChangeRestatingAnAwaitedChangePastTheSettlingWindow_ProposesTheExportTheRunStagesAsync()
    {
        DeclareAnExportSettlingWindow();
        var ctx = await SetUpHeldChangeAsync(onAnUnconfirmedCreate: false);
        var awaited = SyncRepo.PendingExports[ctx.HeldPendingExportId].AttributeValueChanges.Single();
        awaited.AwaitsInitialPassword = false;
        awaited.LastExportedAt = DateTime.UtcNow.AddMinutes(-11);
        SetWithdrawalValue(ctx.HrCso, "Title", "Director");
        await ModifyCsoAsync(ctx.HrCso);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Hr.Id, ctx.HrCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Hr));

        var queued = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == ctx.DirectoryCso.Id)
            .SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.Select(c => c.Status), Is.EqualTo(new[] { PendingExportAttributeChangeStatus.Pending }),
                "arrange: once the window has passed the run stages the change again, as it always did");
            Assert.That(preview.Outbound.ProposedExports, Is.Not.Empty, "the preview proposes the export the run stages");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))));
        }
    }

    /// <summary>
    /// Gives every Connected System of this fixture a Connector that declares a ten minute settling window: the fixture's
    /// Connected Systems share one Connector Definition, which the application's Connector factory resolves.
    /// </summary>
    private void DeclareAnExportSettlingWindow()
    {
        var connector = new Mock<IConnector>();
        connector.As<IConnectorExportSettling>().SetupGet(c => c.ExportSettlingWindow).Returns(SettlingWindow);
        var factory = new Mock<IConnectorFactory>();
        factory.Setup(f => f.Create("JIM Test Connector", null, null)).Returns(connector.Object);
        Jim.ConnectedSystems.ConnectorFactory = factory.Object;
    }

    /// <summary>
    /// The object's Pending Export as an export and a confirming import inside the window leave it: sent
    /// <paramref name="exportedAgo"/> ago, still awaiting confirmation, and carrying no flag, because a settling hold
    /// writes nothing.
    /// </summary>
    private PendingExport SeedChangeAwaitingConfirmation(DriftContext ctx, ConnectedSystemObject cso, ConnectedSystemObjectTypeAttribute attribute,
        string value, TimeSpan exportedAgo)
    {
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ctx.Target.Id,
            ConnectedSystemObjectId = cso.Id,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Exported,
            CreatedAt = DateTime.UtcNow - exportedAgo,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.NewGuid(),
                    AttributeId = attribute.Id,
                    Attribute = attribute,
                    ChangeType = PendingExportAttributeChangeType.Update,
                    StringValue = value,
                    Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
                    ExportAttemptCount = 1,
                    LastExportedAt = DateTime.UtcNow - exportedAgo
                }
            ]
        };
        SyncRepo.SeedPendingExport(pendingExport);
        return pendingExport;
    }
}
