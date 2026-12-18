// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Text.Json;
using JIM.Models.Activities;
using JIM.Models.Preview;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Which deletion preview a Synchronisation Rule deletion may state and cite (#3282). The deletion's two options (keep or
/// recall the values) do different things, so a preview of one is no evidence about the other: showing it as the answer, or
/// recording it on the other option's Activity, would make the audit trail say something untrue.
/// </summary>
[TestFixture]
public class SyncRuleDeletionPreviewStateTests
{
    private static readonly DateTime Started = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public void From_NoPreview_IsNotPreviewedForEitherOptionAndCitesNone()
    {
        var state = SyncRuleDeletionPreviewState.From(null, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.ForOption(false).Status, Is.EqualTo(ConnectedSystemPreviewStatus.NotPreviewed));
            Assert.That(state.IsOfAnotherOption(false), Is.False, "no preview exists, so none is of another option");
            Assert.That(state.InformingPreviewActivityIdFor(false), Is.Null);
            Assert.That(state.InformingPreviewActivityIdFor(true), Is.Null);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InformingPreviewActivityIdFor_FinishedPreviewOfTheChosenOption_CitesIt(bool option)
    {
        var preview = Preview(keep: option);

        var state = SyncRuleDeletionPreviewState.From(preview, new ConfigurationChangePreviewStaleness(null, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.ForOption(option).Status, Is.EqualTo(ConnectedSystemPreviewStatus.Current));
            Assert.That(state.InformingPreviewActivityIdFor(option), Is.EqualTo(preview.ActivityId));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InformingPreviewActivityIdFor_FinishedPreviewOfTheOtherOption_IsNotPreviewedAndCitesNone(bool chosen)
    {
        var preview = Preview(keep: !chosen);

        var state = SyncRuleDeletionPreviewState.From(preview, new ConfigurationChangePreviewStaleness(null, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.IsOfAnotherOption(chosen), Is.True);
            Assert.That(state.ForOption(chosen).Status, Is.EqualTo(ConnectedSystemPreviewStatus.NotPreviewed));
            Assert.That(state.InformingPreviewActivityIdFor(chosen), Is.Null, "a preview of the other option must not be recorded");
        }
    }

    [Test]
    public void ForOption_RunningPreviewOfTheOtherOption_IsNotShownAsRunning()
    {
        var preview = Preview(keep: true, ActivityStatus.InProgress, ConfigurationChangePreviewStageStatus.InProgress);

        var state = SyncRuleDeletionPreviewState.From(preview, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.ForOption(true).Status, Is.EqualTo(ConnectedSystemPreviewStatus.Running));
            Assert.That(state.ForOption(false).Status, Is.EqualTo(ConnectedSystemPreviewStatus.NotPreviewed));
        }
    }

    [Test]
    public void InformingPreviewActivityIdFor_RunningPreviewOfTheChosenOption_CitesNone()
    {
        var preview = Preview(keep: false, ActivityStatus.InProgress, ConfigurationChangePreviewStageStatus.InProgress);

        var state = SyncRuleDeletionPreviewState.From(preview, null);

        Assert.That(state.InformingPreviewActivityIdFor(false), Is.Null, "an unfinished preview has told the administrator nothing yet");
    }

    [Test]
    public void InformingPreviewActivityIdFor_OvertakenPreviewOfTheChosenOption_StillCitesItSoTheServerRecordsItWasOutOfDate()
    {
        var preview = Preview(keep: false);
        var staleness = new ConfigurationChangePreviewStaleness(null,
            new PreviewOvertakingActivity(Guid.NewGuid(), Started.AddMinutes(1), ActivityTargetType.SynchronisationRule, ActivityTargetOperationType.Update, "HR Users", null));

        var state = SyncRuleDeletionPreviewState.From(preview, staleness);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.ForOption(false).Status, Is.EqualTo(ConnectedSystemPreviewStatus.Stale));
            Assert.That(state.InformingPreviewActivityIdFor(false), Is.EqualTo(preview.ActivityId));
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    public void InformingPreviewActivityIdFor_PreviewWhoseOptionCannotBeRead_IsNeverCited(string? snapshot)
    {
        var preview = Preview(keep: false);
        preview.ProposedConfigurationSnapshot = snapshot;

        var state = SyncRuleDeletionPreviewState.From(preview, new ConfigurationChangePreviewStaleness(null, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.PreviewedKeepContributedValues, Is.Null);
            Assert.That(state.InformingPreviewActivityIdFor(false), Is.Null, "a preview that cannot be shown to match is not cited");
            Assert.That(state.InformingPreviewActivityIdFor(true), Is.Null);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RunAgainKeepContributedValues_PreviewOnShow_AsksTheSameQuestionAgain(bool option)
    {
        var state = SyncRuleDeletionPreviewState.From(Preview(keep: option), null);

        Assert.That(state.RunAgainKeepContributedValues, Is.EqualTo(option));
    }

    [Test]
    public void RunAgainKeepContributedValues_NoPreview_IsTheDefaultRecall()
    {
        Assert.That(SyncRuleDeletionPreviewState.None.RunAgainKeepContributedValues, Is.False);
    }

    private static ConfigurationChangePreview Preview(bool keep,
        ActivityStatus activityStatus = ActivityStatus.Complete,
        ConfigurationChangePreviewStageStatus stageStatus = ConfigurationChangePreviewStageStatus.Complete)
    {
        var activityId = Guid.CreateVersion7();
        return new ConfigurationChangePreview
        {
            ActivityId = activityId,
            Activity = new Activity { Id = activityId, Created = Started, Status = activityStatus, TargetType = ActivityTargetType.SynchronisationRule },
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ProposedConfigurationSnapshot = JsonSerializer.Serialize(new SyncRuleDeletionProposal(keep)),
            ValidationStatus = stageStatus == ConfigurationChangePreviewStageStatus.InProgress ? ConfigurationChangePreviewStageStatus.Complete : stageStatus,
            ImpactCountsStatus = stageStatus,
            SummaryStatus = stageStatus,
            DeltasStatus = stageStatus,
            ImpactCounts = JsonSerializer.Serialize(new System.Collections.Generic.List<PreviewImpactCount>())
        };
    }
}
