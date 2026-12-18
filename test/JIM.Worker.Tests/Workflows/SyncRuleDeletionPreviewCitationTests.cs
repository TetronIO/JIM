// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Tasking;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// A Synchronisation Rule deletion that cites the preview the administrator read: the citation is checked at the boundary
/// (<c>IsSyncRulePreviewAsync</c>: this rule, this surface, this option) and recorded on whichever Activity records the
/// deletion, the delete Activity for a deletion that runs at once (Keep, or nothing to recall) and the recall's Activity for
/// one that is queued, with whether the preview was out of date.
/// </summary>
[TestFixture]
public class SyncRuleDeletionPreviewCitationTests : WorkflowTestBase
{
    // -----------------------------------------------------------------------------------------------------------------
    // IsSyncRulePreviewAsync
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task IsSyncRulePreviewAsync_PreviewOfThisRuleAndOption_IsTrueAsync()
    {
        var ctx = await SetUpAsync();
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: false);

        Assert.That(await Jim.ConfigurationChangePreviews.IsSyncRulePreviewAsync(preview, ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ctx.Rule.Id, keepContributedValues: false), Is.True);
    }

    [Test]
    public async Task IsSyncRulePreviewAsync_PreviewOfTheOtherOption_IsFalseAsync()
    {
        // A Recall preview recorded against a Keep deletion would make the audit trail say something untrue.
        var ctx = await SetUpAsync();
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: false);

        Assert.That(await Jim.ConfigurationChangePreviews.IsSyncRulePreviewAsync(preview, ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ctx.Rule.Id, keepContributedValues: true), Is.False);
    }

    [Test]
    public async Task IsSyncRulePreviewAsync_PreviewOfAnotherRule_IsFalseAsync()
    {
        var ctx = await SetUpAsync();
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: false);

        Assert.That(await Jim.ConfigurationChangePreviews.IsSyncRulePreviewAsync(preview, ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ctx.Rule.Id + 1, keepContributedValues: false), Is.False);
    }

    [Test]
    public async Task IsSyncRulePreviewAsync_PreviewOfAnotherSurface_IsFalseAsync()
    {
        var ctx = await SetUpAsync();
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: false, ConfigurationChangePreviewSurface.SynchronisationRuleScope);

        Assert.That(await Jim.ConfigurationChangePreviews.IsSyncRulePreviewAsync(preview, ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ctx.Rule.Id, keepContributedValues: false), Is.False);
    }

    [Test]
    public async Task IsSyncRulePreviewAsync_NotAPreviewAtAll_IsFalseAsync()
    {
        var ctx = await SetUpAsync();
        var notAPreview = new Activity { TargetType = ActivityTargetType.SynchronisationRule, TargetOperationType = ActivityTargetOperationType.Update, SyncRuleId = ctx.Rule.Id };
        DbContext.Activities.Add(notAPreview);
        await DbContext.SaveChangesAsync();

        Assert.That(await Jim.ConfigurationChangePreviews.IsSyncRulePreviewAsync(notAPreview.Id, ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ctx.Rule.Id, keepContributedValues: false), Is.False);
        Assert.That(await Jim.ConfigurationChangePreviews.IsSyncRulePreviewAsync(Guid.NewGuid(), ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ctx.Rule.Id, keepContributedValues: false), Is.False);
    }

    [Test]
    public async Task IsSyncRulePreviewAsync_PreviewStoringNoProposal_IsFalseAsync()
    {
        var ctx = await SetUpAsync();
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: false, snapshot: null);

        Assert.That(await Jim.ConfigurationChangePreviews.IsSyncRulePreviewAsync(preview, ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ctx.Rule.Id, keepContributedValues: false), Is.False, "a preview that stored no option cannot be shown to match");
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Recorded on the deletion's Activity
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task DeleteSyncRuleAsync_KeepCitingAPreview_RecordsItOnTheDeleteActivityAsync()
    {
        var ctx = await SetUpAsync();
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: true);

        var result = await Jim.ConnectedSystems.DeleteSyncRuleAsync(ctx.Rule, ctx.User, recallContributedValues: false, previewActivityId: preview);

        var deleteActivity = DbContext.Activities.Single(a => a.TargetType == ActivityTargetType.SynchronisationRule &&
                                                              a.TargetOperationType == ActivityTargetOperationType.Delete);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleteActivity.PreviewActivityId, Is.EqualTo(preview), "the audit trail says what the administrator was told");
            Assert.That(deleteActivity.PreviewOvertakenBy, Is.Null);
            Assert.That(result.Warnings, Is.Empty);
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_RecallCitingAPreview_QueuesTheRecallCarryingItAsync()
    {
        var ctx = await SetUpAsync(seedContributedValues: true);
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: false);

        var result = await Jim.ConnectedSystems.DeleteSyncRuleAsync(ctx.Rule, ctx.User, previewActivityId: preview);

        var recallActivity = DbContext.Activities.Single(a => a.Id == result.DeletionActivityId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RecallQueued, Is.True);
            Assert.That(recallActivity.PreviewActivityId, Is.EqualTo(preview), "the recall's Activity records the preview that informed it");
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_WithoutAPreview_RecordsThatNoneInformedItAsync()
    {
        var ctx = await SetUpAsync();

        await Jim.ConnectedSystems.DeleteSyncRuleAsync(ctx.Rule, ctx.User, recallContributedValues: false);

        Assert.That(DbContext.Activities.Single(a => a.TargetOperationType == ActivityTargetOperationType.Delete).PreviewActivityId, Is.Null);
    }

    [Test]
    public async Task DeleteSyncRuleAsync_KeepCitingAnOutOfDatePreview_RecordsWhatOvertookItAndWarnsAsync()
    {
        var ctx = await SetUpAsync();
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: true);
        await RecordConfigurationChangeAfterAsync(preview);

        var result = await Jim.ConnectedSystems.DeleteSyncRuleAsync(ctx.Rule, ctx.User, recallContributedValues: false, previewActivityId: preview);

        var deleteActivity = DbContext.Activities.Single(a => a.TargetOperationType == ActivityTargetOperationType.Delete &&
                                                              a.TargetType == ActivityTargetType.SynchronisationRule);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleteActivity.PreviewActivityId, Is.EqualTo(preview));
            Assert.That(deleteActivity.PreviewOvertakenBy, Is.Not.Null.And.Not.Empty);
            Assert.That(deleteActivity.PreviewOvertakenAt, Is.Not.Null);
            Assert.That(result.Warnings, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_RecallCitingAnOutOfDatePreview_RecordsWhatOvertookItOnTheRecallAndWarnsAsync()
    {
        var ctx = await SetUpAsync(seedContributedValues: true);
        var preview = await SeedPreviewAsync(ctx.Rule.Id, keep: false);
        await RecordConfigurationChangeAfterAsync(preview);

        var result = await Jim.ConnectedSystems.DeleteSyncRuleAsync(ctx.Rule, ctx.User, previewActivityId: preview);

        var recallActivity = DbContext.Activities.Single(a => a.Id == result.DeletionActivityId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recallActivity.PreviewActivityId, Is.EqualTo(preview));
            Assert.That(recallActivity.PreviewOvertakenBy, Is.Not.Null.And.Not.Empty);
            Assert.That(result.Warnings, Has.Count.EqualTo(1), "the warning reaches the caller of the deletion");
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------------------------------------------------

    private sealed record Setup(SyncRule Rule, MetaverseObject User);

    private async Task<Setup> SetUpAsync(bool seedContributedValues = false)
    {
        var system = await CreateConnectedSystemAsync("HR Source");
        var csoType = await CreateCsoTypeAsync(system.Id, "HrUser");
        var mvType = await CreateMvObjectTypeAsync("Person");
        var rule = await CreateImportSyncRuleAsync(system.Id, csoType, mvType, "HR Import");
        var displayNameAttr = mvType.Attributes.First(a => a.Name == "DisplayName");

        var user = new MetaverseObject { Id = Guid.NewGuid(), Type = mvType, Created = DateTime.UtcNow, CachedDisplayName = "Test Administrator" };
        var mvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvType, Created = DateTime.UtcNow };
        DbContext.MetaverseObjects.AddRange(user, mvo);
        await DbContext.SaveChangesAsync();

        if (seedContributedValues)
        {
            DbContext.MetaverseObjectAttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = displayNameAttr, AttributeId = displayNameAttr.Id,
                StringValue = "Alice", ContributedBySyncRuleId = rule.Id, ContributedBySystemId = system.Id
            });
            await DbContext.SaveChangesAsync();
        }

        return new Setup(rule, user);
    }

    /// <summary>A preview Activity for the rule with its stored preview row, as the framework records one.</summary>
    private async Task<Guid> SeedPreviewAsync(int syncRuleId, bool keep,
        ConfigurationChangePreviewSurface surface = ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
        string? snapshot = "")
    {
        var activity = new Activity
        {
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Preview,
            SyncRuleId = syncRuleId,
            Created = DateTime.UtcNow.AddMinutes(-30)
        };
        DbContext.Activities.Add(activity);
        await DbContext.SaveChangesAsync();

        DbContext.ConfigurationChangePreviews.Add(new ConfigurationChangePreview
        {
            ActivityId = activity.Id,
            Surface = surface,
            ProposedConfigurationSnapshot = snapshot == "" ? JsonSerializer.Serialize(new SyncRuleDeletionProposal(keep)) : snapshot
        });
        await DbContext.SaveChangesAsync();
        return activity.Id;
    }

    /// <summary>A configuration change recorded after the preview started: what makes a preview out of date.</summary>
    private async Task RecordConfigurationChangeAfterAsync(Guid previewActivityId)
    {
        var started = DbContext.Activities.Single(a => a.Id == previewActivityId).Created;
        DbContext.Activities.Add(new Activity
        {
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Execute,
            TargetName = "Delta Import",
            TargetContext = "HR Import",
            Created = started.AddMinutes(10)
        });
        await DbContext.SaveChangesAsync();
    }
}
