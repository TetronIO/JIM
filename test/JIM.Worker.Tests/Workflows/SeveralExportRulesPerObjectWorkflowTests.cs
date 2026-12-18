// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Several export Synchronisation Rules covering one account, each writing its own attributes (#2826). "AD Base Accounts"
/// provisions Jane's AD <c>user</c> and writes DisplayName; "AD Manager Attributes" does not provision and writes EmployeeId.
/// Their changes reach the account as one Pending Export; an attribute both write is staged by neither and reported.
/// </summary>
[TestFixture]
public class SeveralExportRulesPerObjectWorkflowTests : WorkflowTestBase
{
    [Test]
    public async Task FullSync_NewStarterBothRulesCover_ProvisionsOneCreateCarryingBothRulesAttributesAsync()
    {
        var arrangement = await ArrangeAsync();

        var activity = await RunHrFullSyncAsync(arrangement, "Joiner");

        var exports = AdPendingExports(arrangement);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports.Select(pe => pe.ChangeType), Is.EqualTo(new[] { PendingExportChangeType.Create }), "one Create, never a second export");
            Assert.That(ChangedAttributeNames(exports.Single()), Is.SupersetOf(new[] { "DisplayName", "EmployeeId" }),
                "the add-on rule's attribute joins the base rule's Create, so the account is complete from its first export");
            Assert.That(exports.Single().AttributeValueChanges.Single(c => c.Attribute?.Name == "EmployeeId").SyncRuleId,
                Is.EqualTo(arrangement.AddOnRule.Id), "each change records the rule that wrote it");
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.BaseRule.Id), "the provisioning rule manages the account");
            Assert.That(OverlapItemsIn(activity), Is.Empty);
        }
    }

    [Test]
    public async Task FullSync_AChangeToBothRulesSources_StagesOneUpdateCarryingBothAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        SetHrValue(arrangement, "EmployeeId", "EMP002");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        var activity = await RunHrFullSyncAsync(arrangement, "Rename");

        var exports = AdPendingExports(arrangement);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports.Select(pe => pe.ChangeType), Is.EqualTo(new[] { PendingExportChangeType.Update }));
            Assert.That(ChangedAttributeNames(exports.Single()), Is.EquivalentTo(new[] { "DisplayName", "EmployeeId" }));
            Assert.That(OverlapItemsIn(activity), Is.Empty);
        }
    }

    [Test]
    public async Task FullSync_AChangeToOneRulesSource_StagesOnlyThatRulesAttributeAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");

        Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "DisplayName" }));
    }

    [Test]
    public async Task FullSync_BothRulesWriteDisplayName_StagesEverythingElseAndReportsTheClashAsync()
    {
        var arrangement = await ArrangeAsync(addOnAlsoWritesDisplayName: true);
        await ProvisionAndConfirmAsync(arrangement);

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        SetHrValue(arrangement, "EmployeeId", "EMP002");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        var activity = await RunHrFullSyncAsync(arrangement, "Rename");

        var overlap = OverlapItemsIn(activity).SingleOrDefault();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "EmployeeId" }),
                "the contested attribute is staged by neither rule; the rest still goes");
            Assert.That(overlap, Is.Not.Null, "the clash is reported");
            Assert.That(overlap?.ErrorMessage, Does.Contain("'DisplayName'").And.Contain("AD Base Accounts").And.Contain("AD Manager Attributes"));
        }
    }

    [Test]
    public async Task FullSync_TwoProvisioningRulesWritingDifferentAttributes_ProvisionOnceAsync()
    {
        var arrangement = await ArrangeAsync(addOnProvisions: true);

        await RunHrFullSyncAsync(arrangement, "Joiner");

        var exports = AdPendingExports(arrangement);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports.Select(pe => pe.ChangeType), Is.EqualTo(new[] { PendingExportChangeType.Create }));
            Assert.That(ChangedAttributeNames(exports.Single()), Is.SupersetOf(new[] { "DisplayName", "EmployeeId" }));
            Assert.That(AdAccounts(arrangement), Has.Count.EqualTo(1));
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.BaseRule.Id), "the lower-numbered provisioning rule leads");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_OfANewStarterBothRulesCover_ProposesOneCreateCarryingBothRulesAttributesAsync()
    {
        var arrangement = await ArrangeAsync();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(arrangement.Hr.Id, arrangement.JaneHrObject.Id);

        var proposed = preview.Outbound.ProposedExports.Where(pe => pe.ConnectedSystemId == arrangement.Ad.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(proposed.Select(pe => pe.ChangeType), Is.EqualTo(new[] { PendingExportChangeType.Create }),
                "the preview proposes the one Create the run stages");
            Assert.That(ChangedAttributeNames(proposed.Single()), Is.SupersetOf(new[] { "DisplayName", "EmployeeId" }));
            Assert.That(preview.Errors.Where(e => e.Code == SyncPreviewMessageCode.ExportRuleOverlap), Is.Empty);
        }
    }

    [Test]
    public async Task FullSync_NewStarterBothRulesCover_RecordsTheAddOnRulesCoverageButNotTheManagingRulesAsync()
    {
        var arrangement = await ArrangeAsync();

        await RunHrFullSyncAsync(arrangement, "Joiner");

        Assert.That(CoverageOf(AdAccount(arrangement)), Is.EquivalentTo(new[] { arrangement.AddOnRule.Id }),
            "the account's join names the managing rule; the coverage record lists the rules it does not");
    }

    [Test]
    public async Task FullSync_AnAddOnRuleStartsCoveringAnAccount_SendsEveryAttributeItWritesAsync()
    {
        // The add-on rule is switched on once Jane's account exists. Its EmployeeId has not changed, yet it has never been
        // written to the account, so the rule's first evaluation sends it along with the DisplayName change that triggered it.
        var arrangement = await ArrangeAsync(addOnEnabled: false);
        await ProvisionAndConfirmAsync(arrangement);
        arrangement.AddOnRule.Enabled = true; // the run reads the rule the in-memory repository holds

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "DisplayName", "EmployeeId" }));
            Assert.That(CoverageOf(AdAccount(arrangement)), Is.EquivalentTo(new[] { arrangement.AddOnRule.Id }));
        }
    }

    [Test]
    public async Task FullSync_AnAddOnRuleStartsCoveringAnAccountThatHoldsItsValue_SendsNothingForItAsync()
    {
        var arrangement = await ArrangeAsync(addOnEnabled: false);
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        arrangement.AddOnRule.Enabled = true;

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");

        Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "DisplayName" }),
            "the full send still drops a value the account already holds");
    }

    [Test]
    public async Task FullSync_ACoverageAlreadyRecorded_SendsOnlyWhatChangedAsync()
    {
        var arrangement = await ArrangeAsync(addOnEnabled: false);
        await ProvisionAndConfirmAsync(arrangement);
        arrangement.AddOnRule.Enabled = true;
        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");
        await SyncRepo.DeletePendingExportsAsync(AdPendingExports(arrangement));

        SetHrValue(arrangement, "DisplayName", "Jane Q Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Second rename");

        Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "DisplayName" }),
            "a rule sends everything once, when it starts covering the account");
    }

    [Test]
    public async Task FullSync_ARuleFromBeforeTheCoverageRecord_RecordsItsCoverageWithoutSendingAsync()
    {
        // A rule that existed before the upgrade cannot tell an account it has always covered from one it has just started
        // covering, so it records the coverage and sends only what changed, as it always has.
        var arrangement = await ArrangeAsync(addOnEnabled: false, addOnCoverageRecorded: false);
        await ProvisionAndConfirmAsync(arrangement);
        arrangement.AddOnRule.Enabled = true;

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "DisplayName" }));
            Assert.That(CoverageOf(AdAccount(arrangement)), Is.EquivalentTo(new[] { arrangement.AddOnRule.Id }));
        }
    }

    [Test]
    public async Task FullSync_AnAccountHandedToARuleThatDidNotCoverIt_SendsEveryAttributeThatRuleWritesAsync()
    {
        // Jane's rename moves her from the base rule's scope to the second provisioning rule's, which takes her account
        // over (#2822). It had never written to the account, so its EmployeeId goes though it did not change.
        var arrangement = await ArrangeAsync(addOnProvisions: true, baseDisplayNameScope: "Jane Smith", addOnDisplayNameScope: "Jane Doe");
        await ProvisionAndConfirmAsync(arrangement);

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.AddOnRule.Id), "precondition: the account was handed over");
            Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "EmployeeId" }));
            Assert.That(CoverageOf(AdAccount(arrangement)), Is.Empty, "the rule now manages the account, so it is not recorded as covering it");
        }
    }

    [Test]
    public async Task FullSync_AnAddOnRuleStopsCoveringAnAccount_RemovesItsCoverageAsync()
    {
        var arrangement = await ArrangeAsync(addOnScope: "EMP001");
        await ProvisionAndConfirmAsync(arrangement);
        Assert.That(CoverageOf(AdAccount(arrangement)), Is.EquivalentTo(new[] { arrangement.AddOnRule.Id }), "precondition: the coverage was recorded");

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoverageOf(AdAccount(arrangement)), Is.Empty);
            Assert.That(AdAccount(arrangement).MetaverseObjectId, Is.EqualTo(JaneMvoId()), "the managing rule still covers Jane");
        }
    }

    [Test]
    public async Task FullSync_ADisabledAddOnRule_KeepsItsCoverageAsync()
    {
        // Switching a rule off is a pause: what it covered is still recorded when it is switched back on.
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        arrangement.AddOnRule.Enabled = false;

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");

        Assert.That(CoverageOf(AdAccount(arrangement)), Is.EquivalentTo(new[] { arrangement.AddOnRule.Id }));
    }

    // -- Recall on coverage end (#2826, PRD Scenarios 4 and 8) ---------------------------------------------------------

    [Test]
    public async Task FullSync_AnAddOnRuleSetToRecallStopsCoveringAnAccount_ClearsWhatItWroteAsync()
    {
        var arrangement = await ArrangeAsync(addOnScope: "EMP001");
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        var activity = await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        var export = AdPendingExports(arrangement).Single();
        var clear = export.AttributeValueChanges.Single(c => c.Attribute?.Name == "EmployeeId");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(export.ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(ChangedAttributeNames(export), Is.EquivalentTo(new[] { "EmployeeId" }));
            Assert.That(clear.StringValue, Is.Null, "the value is cleared");
            Assert.That(clear.SyncRuleId, Is.EqualTo(arrangement.AddOnRule.Id), "the clear is the departing rule's");
            Assert.That(RecallOutcomesIn(activity).Select(o => o.SyncRuleId), Is.EqualTo(new int?[] { arrangement.AddOnRule.Id }),
                "the recall is reported on the object's item, naming the rule");
        }
    }

    [Test]
    public async Task FullSync_AnAddOnRuleSetToLeaveStopsCoveringAnAccount_StagesNothingAsync()
    {
        var arrangement = await ArrangeAsync(addOnScope: "EMP001", addOnOutOfScopeAction: OutboundOutOfScopeAction.LeaveValues);
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        var activity = await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdPendingExports(arrangement), Is.Empty);
            Assert.That(RecallOutcomesIn(activity), Is.Empty);
        }
    }

    [Test]
    public async Task FullSync_AnAccountTheRuleNeverCovered_IsNeverTouchedAsync()
    {
        // Bob: the add-on rule is not recorded as covering his account, so whatever it holds is not the rule's to recall.
        var arrangement = await ArrangeAsync(addOnScope: "EMP001");
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        await ForgetCoverageAsync();

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        Assert.That(AdPendingExports(arrangement), Is.Empty);
    }

    [Test]
    public async Task FullSync_ARuleWhoseCoverageWasNeverBaselined_RecallsNothingAsync()
    {
        // Coverage recorded silently before the rule's baseline finished may include accounts it never wrote to.
        var arrangement = await ArrangeAsync(addOnScope: "EMP001", addOnCoverageRecorded: false);
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        Assert.That(CoverageOf(AdAccount(arrangement)), Is.EquivalentTo(new[] { arrangement.AddOnRule.Id }), "precondition: the coverage was recorded");

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        Assert.That(AdPendingExports(arrangement), Is.Empty);
    }

    [Test]
    public async Task FullSync_AnAttributeTheManagingRuleStillWrites_IsNotRecalledAsync()
    {
        var arrangement = await ArrangeAsync(addOnScope: "EMP001", addOnAlsoWritesDisplayName: true);
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        HoldAdValue(arrangement, "DisplayName", "Jane Smith");

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        var export = AdPendingExports(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChangedAttributeNames(export), Is.EquivalentTo(new[] { "EmployeeId" }), "the base rule's DisplayName stands");
            Assert.That(export.AttributeValueChanges.Single(c => c.Attribute?.Name == "EmployeeId").StringValue, Is.Null);
        }
    }

    [Test]
    public async Task FullSync_AnInitialExportOnlyMapping_IsNotRecalledAsync()
    {
        var arrangement = await ArrangeAsync(addOnScope: "EMP001", addOnInitialExportOnly: true);
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        Assert.That(AdPendingExports(arrangement), Is.Empty, "a value written only on create is never cleared by an Update");
    }

    [Test]
    public async Task FullSync_ADisabledAddOnRule_RecallsNothingAsync()
    {
        // Switching a rule off is a pause, not a departure: its values stay ready for it to be switched back on.
        var arrangement = await ArrangeAsync(addOnScope: "EMP001");
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        arrangement.AddOnRule.Enabled = false;

        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Out of the add-on's scope");

        Assert.That(AdPendingExports(arrangement), Is.Empty);
    }

    [Test]
    public async Task FullSync_AnAccountHandedOverFromARuleSetToRecall_ClearsWhatOnlyThatRuleWroteAsync()
    {
        // Scenario 8: Contractor to Staff. The base rule managed the account and wrote DisplayName; the rule taking it over
        // does not write DisplayName, so the departing rule's value is recalled, beside the new rule's own first send.
        var arrangement = await ArrangeAsync(addOnProvisions: true, baseDisplayNameScope: "Jane Smith", addOnDisplayNameScope: "Jane Doe");
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "DisplayName", "Jane Smith");

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        var activity = await RunHrFullSyncAsync(arrangement, "Rename");

        var export = AdPendingExports(arrangement).Single();
        var clear = export.AttributeValueChanges.SingleOrDefault(c => c.Attribute?.Name == "DisplayName");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.AddOnRule.Id), "precondition: the account was handed over");
            Assert.That(ChangedAttributeNames(export), Is.EquivalentTo(new[] { "DisplayName", "EmployeeId" }));
            Assert.That(clear?.StringValue, Is.Null);
            Assert.That(clear?.SyncRuleId, Is.EqualTo(arrangement.BaseRule.Id));
            Assert.That(RecallOutcomesIn(activity).Select(o => o.SyncRuleId), Is.EqualTo(new int?[] { arrangement.BaseRule.Id }));
        }
    }

    [Test]
    public async Task FullSync_AnAccountHandedOverFromARuleSetToLeave_SendsOnlyTheNewRulesAttributesAsync()
    {
        var arrangement = await ArrangeAsync(addOnProvisions: true, baseDisplayNameScope: "Jane Smith", addOnDisplayNameScope: "Jane Doe",
            baseOutOfScopeAction: OutboundOutOfScopeAction.LeaveValues);
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "DisplayName", "Jane Smith");

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Rename");

        Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "EmployeeId" }));
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_OfAnObjectLeavingAnAddOnRuleSetToRecall_ProposesTheClearTheRunWouldStageAsync()
    {
        var arrangement = await ArrangeAsync(addOnScope: "EMP001");
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        SetHrValue(arrangement, "EmployeeId", "EMP009");
        await ModifyCsoAsync(arrangement.JaneHrObject);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(arrangement.Hr.Id, arrangement.JaneHrObject.Id);

        var proposed = preview.Outbound.ProposedExports.Where(pe => pe.ConnectedSystemId == arrangement.Ad.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(proposed.Select(pe => pe.ChangeType), Is.EqualTo(new[] { PendingExportChangeType.Update }));
            Assert.That(proposed.Single().AttributeValueChanges.Single(c => c.Attribute?.Name == "EmployeeId").StringValue, Is.Null);
            Assert.That(preview.OutboundDecisions?.Recalls.Select(r => r.SyncRuleId), Is.EqualTo(new[] { arrangement.AddOnRule.Id }));
            Assert.That(Flatten(preview.OutcomeTree).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled)
                .Select(n => n.SyncRuleId), Is.EqualTo(new int?[] { arrangement.AddOnRule.Id }), "the preview reports the recall as the run does");
        }
    }

    [Test]
    public async Task CreateOrUpdateSyncRuleAsync_AnAddOnRuleSetToRecallWithAnInitialExportOnlyMapping_WarnsNamingTheAttributeAsync()
    {
        var arrangement = await ArrangeAsync(addOnInitialExportOnly: true);

        var rule = await SavedRuleAsync(arrangement.AddOnRule.Id);

        Assert.That(RecallWarningsOf(rule), Has.One.Contains("'EmployeeId'"), "Recall leaves a value written only on create behind");
    }

    [Test]
    public async Task CreateOrUpdateSyncRuleAsync_AnAddOnRuleSetToLeaveWithAnInitialExportOnlyMapping_DoesNotWarnAsync()
    {
        var arrangement = await ArrangeAsync(addOnInitialExportOnly: true, addOnOutOfScopeAction: OutboundOutOfScopeAction.LeaveValues);

        var rule = await SavedRuleAsync(arrangement.AddOnRule.Id);

        Assert.That(RecallWarningsOf(rule), Is.Empty);
    }

    [Test]
    public async Task CreateOrUpdateSyncRuleAsync_AProvisioningRuleWithAnInitialExportOnlyMapping_DoesNotWarnAsync()
    {
        // A provisioning rule writes such values to the accounts it creates, by design; it recalls only on a hand-over.
        var arrangement = await ArrangeAsync(addOnProvisions: true, addOnInitialExportOnly: true);

        var rule = await SavedRuleAsync(arrangement.AddOnRule.Id);

        Assert.That(RecallWarningsOf(rule), Is.Empty);
    }

    [Test]
    public async Task CreateSyncRuleMappingAsync_AnInitialExportOnlyMappingOnAnAddOnRuleSetToRecall_WarnsNamingTheAttributeAsync()
    {
        // The REST API and PowerShell add a mapping on its own, not through the whole-rule save.
        var arrangement = await ArrangeAsync();
        var addOn = DbContext.SyncRules.Single(r => r.Id == arrangement.AddOnRule.Id);
        var displayName = addOn.ConnectedSystemObjectType!.Attributes.Single(a => a.Name == "DisplayName");
        var source = DbContext.MetaverseObjectTypes.Single(t => t.Name == "Person").Attributes.First(a => a.Name == "DisplayName");
        var mapping = new SyncRuleMapping
        {
            SyncRule = addOn,
            SyncRuleId = addOn.Id,
            TargetConnectedSystemAttribute = displayName,
            TargetConnectedSystemAttributeId = displayName.Id,
            InitialExportOnly = true,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = source, MetaverseAttributeId = source.Id } }
        };

        await Jim.ConnectedSystems.CreateSyncRuleMappingAsync(mapping, await AdministratorAsync());

        Assert.That(mapping.SaveWarnings.Where(w => w.Contains("recall", StringComparison.OrdinalIgnoreCase)), Has.One.Contains("'DisplayName'"));
    }

    // -- Recall/Keep on deleting an export rule or one of its mappings (#2826, PRD Scenario 10) --------------------------

    [Test]
    public async Task GetSyncRuleContributedValuesSummaryAsync_OfAnAddOnRule_CountsTheValuesOnTheAccountsItCoversAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");

        var summary = await Jim.ConnectedSystems.GetSyncRuleContributedValuesSummaryAsync(arrangement.AddOnRule.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.Holder, Is.EqualTo(ContributedValuesHolder.ConnectedSystemObjects));
            Assert.That(summary.Attributes.Select(a => (a.AttributeName, a.ObjectCount)), Is.EqualTo(new[] { ("EmployeeId", 1) }));
            Assert.That(summary.TotalObjects, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_AnAddOnRuleWithRecall_ClearsWhatItWroteThenDeletesTheRuleAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.AddOnRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");

        var result = await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync());
        var task = DbContext.DeleteSyncRuleWorkerTasks.Single();
        var recall = await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(task);
        await Jim.ExportExecution.WithdrawQueuedChangesWithoutAuthorityAsync(arrangement.Ad.Id); // as every export does first

        var clear = AdPendingExports(arrangement).Single().AttributeValueChanges.Single(c => c.Attribute?.Name == "EmployeeId");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RecallQueued, Is.True, "Recall is the default, and the account holds the rule's value");
            Assert.That(result.AffectedObjectCount, Is.EqualTo(1));
            Assert.That(clear.StringValue, Is.Null);
            Assert.That(clear.SyncRuleId, Is.Null, "the rule is gone, so the clear answers the deletion, and nothing withdraws it");
            Assert.That(clear.SyncRuleName, Is.EqualTo("AD Manager Attributes"));
            Assert.That(recall.MetaverseObjectsProcessed, Is.EqualTo(1));
            Assert.That(await DbContext.SyncRules.FindAsync(arrangement.AddOnRule.Id), Is.Null, "the rule is deleted as the task's last step");
            Assert.That(DbContext.ActivityRunProfileExecutionItems.Where(i => i.ActivityId == task.Activity.Id)
                .SelectMany(i => i.SyncOutcomes).Select(o => o.OutcomeType),
                Is.EqualTo(new[] { ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled }), "each account is recorded");
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_AnAddOnRuleWithKeep_DeletesAtOnceAndLeavesTheValuesAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.AddOnRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");

        var result = await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync(), recallContributedValues: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RecallQueued, Is.False);
            Assert.That(DbContext.DeleteSyncRuleWorkerTasks.Any(), Is.False);
            Assert.That(AdPendingExports(arrangement), Is.Empty);
            Assert.That(await DbContext.SyncRules.FindAsync(arrangement.AddOnRule.Id), Is.Null);
        }
    }

    [Test]
    public async Task DeleteSyncRuleMappingAsync_AnAddOnRulesMappingWithRecall_ClearsItsAttributeFromTheAccountsTheRuleCoversAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var mapping = await Jim.ConnectedSystems.GetSyncRuleMappingAsync(arrangement.AddOnRule.AttributeFlowRules.Single().Id)
            ?? throw new InvalidOperationException("arrange: the mapping loads");

        var result = await Jim.ConnectedSystems.DeleteSyncRuleMappingAsync(mapping, await AdministratorAsync());
        var task = DbContext.RecallExportMappingValuesWorkerTasks.Single();
        await Jim.ConnectedSystems.ExecuteExportMappingRecallAsync(task);
        await Jim.ExportExecution.WithdrawQueuedChangesWithoutAuthorityAsync(arrangement.Ad.Id); // as every export does first

        var clear = AdPendingExports(arrangement).Single().AttributeValueChanges.Single(c => c.Attribute?.Name == "EmployeeId");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RecallActivityId, Is.EqualTo(task.Activity.Id));
            Assert.That(task.Activity.ParentActivityId, Is.Not.Null, "the recall is part of the removal that queued it");
            Assert.That(DbContext.Activities.Single(a => a.Id == task.Activity.ParentActivityId).TargetOperationType,
                Is.EqualTo(ActivityTargetOperationType.Delete), "its parent is the Activity that removed the Attribute Flow");
            Assert.That(result.AffectedObjectCount, Is.EqualTo(1));
            Assert.That(clear.StringValue, Is.Null);
            Assert.That(clear.SyncRuleId, Is.Null, "the rule no longer writes the attribute, so the clear answers the removal");
            Assert.That(clear.SyncRuleName, Is.EqualTo("AD Manager Attributes"));
        }
    }

    [Test]
    public async Task DeleteSyncRuleMappingAsync_AnAddOnRulesMappingWithKeep_QueuesNothingAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var mapping = await Jim.ConnectedSystems.GetSyncRuleMappingAsync(arrangement.AddOnRule.AttributeFlowRules.Single().Id)
            ?? throw new InvalidOperationException("arrange: the mapping loads");

        var result = await Jim.ConnectedSystems.DeleteSyncRuleMappingAsync(mapping, await AdministratorAsync(), keepContributedValues: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RecallActivityId, Is.Null);
            Assert.That(DbContext.RecallExportMappingValuesWorkerTasks.Any(), Is.False);
            Assert.That(AdPendingExports(arrangement), Is.Empty);
        }
    }

    /// <summary>
    /// The full synchronisations above leave tracked entities in states the in-memory store no longer recognises; the
    /// deletion paths save through the same context, so they are detached first, as the deletion recall tests do.
    /// </summary>
    private void DetachEntitiesTheSynchronisationModified()
    {
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Modified).ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
    }

    private async Task<SyncRule> SavedRuleAsync(int ruleId)
    {
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(ruleId) ?? throw new InvalidOperationException("arrange: the rule loads");
        Assert.That(await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(rule, await AdministratorAsync()), Is.True, "a warning, not a refusal");
        return rule;
    }

    private static List<string> RecallWarningsOf(SyncRule rule) =>
        rule.SaveWarnings.Where(warning => warning.Contains("recall", StringComparison.OrdinalIgnoreCase)).ToList();

    [Test]
    public async Task CreateOrUpdateSyncRuleAsync_ANewExportRule_RecordsWhenItsCoverageRecordBeganAsync()
    {
        var arrangement = await ArrangeAsync();
        var rule = new SyncRule
        {
            Name = "AD Location Attributes",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ConnectedSystemId = arrangement.Ad.Id,
            ConnectedSystem = arrangement.Ad,
            ConnectedSystemObjectTypeId = arrangement.BaseRule.ConnectedSystemObjectTypeId,
            ConnectedSystemObjectType = arrangement.BaseRule.ConnectedSystemObjectType,
            MetaverseObjectTypeId = arrangement.BaseRule.MetaverseObjectTypeId,
            MetaverseObjectType = arrangement.BaseRule.MetaverseObjectType
        };

        Assert.That(await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(rule, await AdministratorAsync()), Is.True);

        Assert.That(rule.CoverageRecordedAt, Is.Not.Null, "a rule created now sends everything when it starts covering an account");
    }

    [Test]
    public async Task CreateOrUpdateSyncRuleAsync_AnExportRuleFromBeforeTheCoverageRecord_IsLeftUnrecordedAsync()
    {
        var arrangement = await ArrangeAsync(addOnCoverageRecorded: false);
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.AddOnRule.Id)
            ?? throw new InvalidOperationException("arrange: the add-on rule loads");

        Assert.That(await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(rule, await AdministratorAsync()), Is.True);

        Assert.That(rule.CoverageRecordedAt, Is.Null, "editing a rule does not tell JIM which accounts it already covers");
    }

    [Test]
    public async Task AdvanceExportRuleCoverageBaselineAsync_ARuleFromBeforeTheRecord_RecordsWhatItCoversThenSendsAsANewRuleAsync()
    {
        var arrangement = await ArrangeAsync(addOnCoverageRecorded: false);
        await ProvisionAndConfirmAsync(arrangement);
        await ForgetCoverageAsync(); // as the upgrade finds it: the record starts empty

        await RunCoverageBaselineAsync(pageSize: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoverageOf(AdAccount(arrangement)), Is.EquivalentTo(new[] { arrangement.AddOnRule.Id }),
                "the add-on rule covers the account; the managing rule is never recorded");
            Assert.That(arrangement.AddOnRule.CoverageRecordedAt, Is.Not.Null, "from now on the rule behaves as a new one");
        }
    }

    [Test]
    public async Task AdvanceExportRuleCoverageBaselineAsync_AnAccountOutsideTheRulesScope_RecordsNothingForItAsync()
    {
        var arrangement = await ArrangeAsync(addOnCoverageRecorded: false, addOnScope: "EMP999");
        await ProvisionAndConfirmAsync(arrangement);

        await RunCoverageBaselineAsync(pageSize: 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoverageOf(AdAccount(arrangement)), Is.Empty);
            Assert.That(arrangement.AddOnRule.CoverageRecordedAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task AdvanceExportRuleCoverageBaselineAsync_EveryRuleRecorded_HasNoWorkAsync()
    {
        await ArrangeAsync();

        var workRemains = await Jim.ExportEvaluation.AdvanceExportRuleCoverageBaselineAsync(new ExportRuleCoverageBaselineCursor(), pageSize: 10);

        Assert.That(workRemains, Is.False);
    }

    [Test]
    public async Task AdvanceExportRuleCoverageBaselineAsync_ThenTheRuleStartsCoveringAnAccount_SendsEveryAttributeItWritesAsync()
    {
        // The baseline over, the rule is told apart from one it has always covered: Jane joins its scope afterwards, by a
        // rename, and its EmployeeId goes with the base rule's DisplayName though it did not change.
        var arrangement = await ArrangeAsync(addOnCoverageRecorded: false, addOnDisplayNameScope: "Jane Doe");
        await ProvisionAndConfirmAsync(arrangement);
        await RunCoverageBaselineAsync(pageSize: 10);

        SetHrValue(arrangement, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunHrFullSyncAsync(arrangement, "Into the add-on's scope");

        Assert.That(ChangedAttributeNames(AdPendingExports(arrangement).Single()), Is.EquivalentTo(new[] { "DisplayName", "EmployeeId" }));
    }

    private async Task RunCoverageBaselineAsync(int pageSize)
    {
        var cursor = new ExportRuleCoverageBaselineCursor();
        for (var advances = 0; await Jim.ExportEvaluation.AdvanceExportRuleCoverageBaselineAsync(cursor, pageSize); advances++)
            Assert.That(advances, Is.LessThan(100), "the baseline finishes");
    }

    private Task ForgetCoverageAsync() =>
        SyncRepo.DeleteExportRuleCoveragesAsync(SyncRepo.ExportRuleCoverages.Select(c => (c.ConnectedSystemObjectId, c.SyncRuleId)).ToList());

    private async Task<MetaverseObject> AdministratorAsync()
    {
        var administrator = new MetaverseObject
        {
            Id = Guid.NewGuid(), Type = DbContext.MetaverseObjectTypes.First(), Created = DateTime.UtcNow, CachedDisplayName = "Test Administrator"
        };
        DbContext.MetaverseObjects.Add(administrator);
        await DbContext.SaveChangesAsync();
        return administrator;
    }

    private sealed record Arrangement(ConnectedSystem Hr, ConnectedSystemObject JaneHrObject, ConnectedSystem Ad, SyncRule BaseRule, SyncRule AddOnRule);

    /// <summary>
    /// HR projects Jane. Both AD rules cover everyone. "AD Base Accounts" provisions and writes DisplayName; "AD Manager
    /// Attributes" writes EmployeeId (and DisplayName too, from EmployeeId, when <paramref name="addOnAlsoWritesDisplayName"/>).
    /// </summary>
    private async Task<Arrangement> ArrangeAsync(bool addOnAlsoWritesDisplayName = false, bool addOnProvisions = false,
        bool addOnEnabled = true, bool addOnCoverageRecorded = true, string? addOnScope = null, string? addOnDisplayNameScope = null,
        string? baseDisplayNameScope = null, OutboundOutOfScopeAction addOnOutOfScopeAction = OutboundOutOfScopeAction.RecallValues,
        OutboundOutOfScopeAction baseOutOfScopeAction = OutboundOutOfScopeAction.RecallValues, bool addOnInitialExportOnly = false)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvDisplayName = mvType.Attributes.First(a => a.Name == "DisplayName");
        var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");

        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "User",
        [
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true }
        ]);
        var hrImport = await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import");
        AddImportFlow(hrImport, hrType, "DisplayName", mvDisplayName);
        AddImportFlow(hrImport, hrType, "EmployeeId", mvEmployeeId);
        var jane = await CreateCsoAsync(hr.Id, hrType, "Jane Smith", "EMP001");

        var ad = await CreateConnectedSystemAsync("AD");
        var adType = await CreateCsoTypeAsync(ad.Id, "user");
        var baseRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Base Accounts");
        AddExportFlow(baseRule, adType, "DisplayName", mvDisplayName);
        var addOnRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Manager Attributes", enableProvisioning: addOnProvisions);
        AddExportFlow(addOnRule, adType, "EmployeeId", mvEmployeeId);
        addOnRule.AttributeFlowRules[^1].InitialExportOnly = addOnInitialExportOnly;
        addOnRule.OutboundOutOfScopeAction = addOnOutOfScopeAction;
        baseRule.OutboundOutOfScopeAction = baseOutOfScopeAction;
        if (addOnAlsoWritesDisplayName)
            AddExportFlow(addOnRule, adType, "DisplayName", mvEmployeeId);
        if (addOnScope != null)
            ScopeTo(addOnRule, mvEmployeeId, addOnScope);
        if (addOnDisplayNameScope != null)
            ScopeTo(addOnRule, mvDisplayName, addOnDisplayNameScope);
        if (baseDisplayNameScope != null)
            ScopeTo(baseRule, mvDisplayName, baseDisplayNameScope);
        // A rule created since the coverage record began sends everything when it starts covering an account (#2826).
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOnRule.CoverageRecordedAt = addOnCoverageRecorded ? DateTime.UtcNow : null;
        addOnRule.Enabled = addOnEnabled;
        await DbContext.SaveChangesAsync();

        return new Arrangement(hr, jane, ad, baseRule, addOnRule);
    }

    private async Task ProvisionAndConfirmAsync(Arrangement arrangement)
    {
        await RunHrFullSyncAsync(arrangement, "Joiner");
        var account = AdAccount(arrangement);
        account.Status = ConnectedSystemObjectStatus.Normal;
        await SyncRepo.DeletePendingExportsAsync(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id).ToList());
    }

    private HashSet<int> CoverageOf(ConnectedSystemObject account) =>
        SyncRepo.ExportRuleCoverages.Where(c => c.ConnectedSystemObjectId == account.Id).Select(c => c.SyncRuleId).ToHashSet();

    private void HoldAdValue(Arrangement arrangement, string attributeName, string value)
    {
        var account = AdAccount(arrangement);
        var attribute = arrangement.BaseRule.ConnectedSystemObjectType!.Attributes.Single(a => a.Name == attributeName);
        account.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            ConnectedSystemObject = account,
            Attribute = attribute,
            AttributeId = attribute.Id,
            StringValue = value
        });
    }

    private static void ScopeTo(SyncRule rule, MetaverseAttribute attribute, string value) =>
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    MetaverseAttribute = attribute,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = value,
                    CaseSensitive = true
                }
            ]
        });

    private static void SetHrValue(Arrangement arrangement, string attributeName, string value) =>
        arrangement.JaneHrObject.AttributeValues.Single(v => v.Attribute?.Name == attributeName).StringValue = value;

    private Guid JaneMvoId() =>
        SyncRepo.MetaverseObjects.Values.Single(m => m.Type?.Name == "Person").Id;

    private List<ConnectedSystemObject> AdAccounts(Arrangement arrangement) =>
        SyncRepo.ConnectedSystemObjects.Values.Where(c => c.ConnectedSystemId == arrangement.Ad.Id && c.MetaverseObjectId == JaneMvoId()).ToList();

    private ConnectedSystemObject AdAccount(Arrangement arrangement) => AdAccounts(arrangement).Single();

    private List<PendingExport> AdPendingExports(Arrangement arrangement) =>
        SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == arrangement.Ad.Id).ToList();

    private static List<string?> ChangedAttributeNames(PendingExport pendingExport) =>
        pendingExport.AttributeValueChanges.Select(c => c.Attribute?.Name).Where(name => name is "DisplayName" or "EmployeeId").Distinct().ToList();

    private static IEnumerable<SyncOutcomeNode> Flatten(IEnumerable<SyncOutcomeNode> nodes) =>
        nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));

    private static List<ActivityRunProfileExecutionItemSyncOutcome> RecallOutcomesIn(Activity activity) =>
        activity.RunProfileExecutionItems
            .SelectMany(item => item.SyncOutcomes)
            .Where(outcome => outcome.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled)
            .ToList();

    private static List<ActivityRunProfileExecutionItem> OverlapItemsIn(Activity activity) =>
        activity.RunProfileExecutionItems.Where(item => item.ErrorType == ActivityRunProfileExecutionItemErrorType.ExportRuleOverlap).ToList();

    private static void AddImportFlow(SyncRule rule, ConnectedSystemObjectType csoType, string csAttributeName, MetaverseAttribute target)
    {
        var source = csoType.Attributes.Single(a => a.Name == csAttributeName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetMetaverseAttribute = target,
            TargetMetaverseAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = source, ConnectedSystemAttributeId = source.Id } }
        });
    }

    private static void AddExportFlow(SyncRule rule, ConnectedSystemObjectType csoType, string csAttributeName, MetaverseAttribute source)
    {
        var target = csoType.Attributes.Single(a => a.Name == csAttributeName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetConnectedSystemAttribute = target,
            TargetConnectedSystemAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = source, MetaverseAttributeId = source.Id } }
        });
    }

    private async Task<Activity> RunHrFullSyncAsync(Arrangement arrangement, string profileName)
    {
        var profile = await CreateRunProfileAsync(arrangement.Hr.Id, profileName, ConnectedSystemRunType.FullSynchronisation);
        var hr = await ReloadEntityAsync(arrangement.Hr);
        var activity = await CreateActivityAsync(hr.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, hr, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();
        return activity;
    }
}
