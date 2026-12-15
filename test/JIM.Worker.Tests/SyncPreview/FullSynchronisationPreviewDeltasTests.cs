// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers.Preview;
using JIM.Models.Activities;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncPreview;

/// <summary>
/// How a Full Synchronisation preview turns the errors a run would record into its rows.
/// </summary>
[TestFixture]
public class FullSynchronisationPreviewDeltasTests
{
    [TestCase(SyncPreviewMessageCode.AmbiguousMatch)]
    [TestCase(SyncPreviewMessageCode.AmbiguousProvisioningMatch)]
    public void ForObject_AmbiguousMatchError_IsAWouldMatchAmbiguouslyRow(SyncPreviewMessageCode code)
    {
        // #2052: an identity matching several existing accounts before provisioning is the same decision for the
        // administrator as an object matching several identities, so both read as an ambiguous match.
        var item = new FullSyncPreviewItem
        {
            ConnectedSystemObjectId = Guid.NewGuid(),
            DisplayName = "Jane Smith",
            Preview = new SyncPreviewResult { Errors = [new SyncPreviewMessage { Code = code, Detail = "matches 2" }] }
        };

        var deltas = FullSynchronisationPreviewDeltas.ForObject(item, connectedSystemId: 1, gracePeriodOf: _ => null);

        var failure = deltas.Single(d => d.NewValue == "matches 2");
        Assert.That(failure.TransitionType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldMatchAmbiguously));
    }

    [Test]
    public void ForObject_AmbiguousMatchError_CarriesItsCandidates()
    {
        var first = new ActivityRunProfileExecutionItemMatchCandidate
        {
            CandidateKind = MatchCandidateKind.ConnectedSystemObject, CandidateId = Guid.NewGuid(), DisplayNameSnapshot = "jsmith",
            ConnectedSystemId = 4, ConnectedSystemNameSnapshot = "Directory", MatchedValue = "E1", Ordinal = 0, CandidateTotal = 2
        };
        var second = new ActivityRunProfileExecutionItemMatchCandidate
        {
            CandidateKind = MatchCandidateKind.ConnectedSystemObject, CandidateId = Guid.NewGuid(), DisplayNameSnapshot = "jsmith2",
            ConnectedSystemId = 4, ConnectedSystemNameSnapshot = "Directory", MatchedValue = "E1", Ordinal = 1, CandidateTotal = 2
        };
        var item = new FullSyncPreviewItem
        {
            ConnectedSystemObjectId = Guid.NewGuid(),
            DisplayName = "Jane Smith",
            Preview = new SyncPreviewResult
            {
                Errors = [new SyncPreviewMessage { Code = SyncPreviewMessageCode.AmbiguousProvisioningMatch, Detail = "matches 2", MatchCandidates = [first, second] }]
            }
        };

        var deltas = FullSynchronisationPreviewDeltas.ForObject(item, connectedSystemId: 1, gracePeriodOf: _ => null);

        Assert.That(deltas.Single(d => d.NewValue == "matches 2").MatchCandidates, Is.EqualTo(new[] { first, second }));
    }

    [Test]
    public void ForObject_ErrorThatIsNotAnAmbiguity_CarriesNoCandidates()
    {
        var item = new FullSyncPreviewItem
        {
            ConnectedSystemObjectId = Guid.NewGuid(),
            DisplayName = "Jane Smith",
            Preview = new SyncPreviewResult { Errors = [new SyncPreviewMessage { Code = SyncPreviewMessageCode.ObjectMatchingRuleFailed, Detail = "failed" }] }
        };

        var deltas = FullSynchronisationPreviewDeltas.ForObject(item, connectedSystemId: 1, gracePeriodOf: _ => null);

        Assert.That(deltas.Single(d => d.NewValue == "failed").MatchCandidates, Is.Null.Or.Empty);
    }

    [Test]
    public void ForObject_DepartedRuleWithOnlyWithdrawnChanges_ListsTheWithdrawalForTheTargetAccount()
    {
        // #3192: a rule set to leave values in place that stops covering an account another rule keeps stages nothing, so its
        // outbound entry has no attribute changes and no change type, only what it had queued and the run withdraws.
        var account = Guid.NewGuid();
        var attribute = new ConnectedSystemObjectTypeAttribute { Id = 7, Name = "department" };
        var item = new FullSyncPreviewItem
        {
            ConnectedSystemObjectId = Guid.NewGuid(),
            DisplayName = "Jane Smith",
            Preview = new SyncPreviewResult
            {
                OutboundDecisions = new OutboundPreviewResult
                {
                    Entries =
                    [
                        new OutboundPreviewEntry
                        {
                            Kind = OutboundPreviewEntryKind.Staging,
                            ConnectedSystemId = 4,
                            ExistingTargetCsoId = account,
                            EffectiveChangeType = null,
                            AttributeChanges = [],
                            WithdrawnChanges =
                            [
                                new PendingExportAttributeValueChange
                                {
                                    Id = Guid.NewGuid(), AttributeId = attribute.Id, Attribute = attribute, StringValue = "Queued value",
                                    ChangeType = PendingExportAttributeChangeType.Update
                                }
                            ]
                        }
                    ]
                }
            }
        };

        var deltas = FullSynchronisationPreviewDeltas.ForObject(item, connectedSystemId: 1, gracePeriodOf: _ => null);

        var withdrawn = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(withdrawn.Select(d => (d.ConnectedSystemId, d.ConnectedSystemObjectId, d.OldValue)),
                Is.EqualTo(new[] { ((int?)4, (Guid?)account, (string?)"Queued value") }));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport));
        }
    }
}
