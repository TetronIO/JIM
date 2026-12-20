// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Preview fidelity for the import join's one-to-one check (#3325): a Metaverse Object that already has an object from the
/// Connected System refuses a second join with CouldNotJoinDueToExistingJoin, unless that object is still waiting for a
/// Create the system never accepted (#3318), when the join takes its place. The preview must predict the refusal where the
/// run makes it, in the run's order of checks, and the join where the run makes it, in both matching modes.
/// </summary>
public partial class SyncPreviewFidelityTests
{
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task PreviewSyncForCsoAsync_IdentityAlreadyJoinedFromTheSystem_PredictsTheRefusalTheRunRecordsAsync(bool simpleMode, bool anotherUnjoinedObjectShares)
    {
        // The person's HR object is joined; an administrator object carrying the same Employee ID arrives. With a third
        // unjoined object sharing the match too, the existing join is still what refuses it: the run checks it first.
        var (hr, hrType, person) = await ArrangeHrMatchedOnEmployeeIdAsync(simpleMode);
        var hrMain = await CreateCsoAsync(hr.Id, hrType, "Jane Smith (HR)", "EMP001");
        await RunFullSyncAsync(await ReloadEntityAsync(hr));
        Assert.That((await ReloadEntityAsync(hrMain)).MetaverseObjectId, Is.EqualTo(person.Id), "arrange: the person's HR object is joined");
        var hrAdmin = await CreateCsoAsync(hr.Id, hrType, "Jane Smith (Admin)", "EMP001");
        if (anotherUnjoinedObjectShares)
            await CreateCsoAsync(hr.Id, hrType, "Jane Smith (Test)", "EMP001");

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(hr.Id, hrAdmin.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(hr));

        var realItem = activity.RunProfileExecutionItems.Single(r => r.ConnectedSystemObject?.Id == hrAdmin.Id || r.ConnectedSystemObjectId == hrAdmin.Id);
        var previewError = preview.Errors.SingleOrDefault();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(realItem.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin), "precondition: the run refuses the join");
            Assert.That((await ReloadEntityAsync(hrAdmin)).MetaverseObjectId, Is.Null, "precondition: and makes none");
            Assert.That(previewError?.Code, Is.EqualTo(SyncPreviewMessageCode.CouldNotJoinDueToExistingJoin), "the preview predicts the refusal, with no other error");
            Assert.That(previewError?.Detail, Does.Contain(person.Name ?? person.Id.ToString()).And.Contain("EMP001").And.Contain("already joined"),
                "naming the identity and the value, as the Object Matching tester does");
            Assert.That(preview.OutcomeTree, Is.Empty, "the preview predicts no join, no attribute flow and no exports");
            Assert.That(preview.Inbound?.WouldJoinMetaverseObjectId, Is.Null);
            Assert.That(preview.Inbound?.WouldProject ?? false, Is.False, "and no projection");
            Assert.That(realItem.SyncOutcomes, Is.Empty, "precondition: the run records no outcome either");
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PreviewSyncForCsoAsync_IdentityJoinedOnlyToAnObsoleteObject_PredictsTheJoinTheRunMakesAsync(bool simpleMode)
    {
        // The person's HR object was deleted in HR and created again: the old one is obsolete and still joined. The run tears
        // it down before it joins the objects of its page, so the new one joins the person, and the preview must not refuse it.
        var (hr, hrType, person) = await ArrangeHrMatchedOnEmployeeIdAsync(simpleMode);
        var hrOld = await CreateCsoAsync(hr.Id, hrType, "Jane Smith (HR)", "EMP001");
        await RunFullSyncAsync(await ReloadEntityAsync(hr));
        hrOld = await ReloadEntityAsync(hrOld);
        Assert.That(hrOld.MetaverseObjectId, Is.EqualTo(person.Id), "arrange: the old HR object is joined");
        hrOld.Status = ConnectedSystemObjectStatus.Obsolete;
        hrOld.LastUpdated = DateTime.UtcNow;
        var hrNew = await CreateCsoAsync(hr.Id, hrType, "Jane Smith (HR, again)", "EMP001");

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(hr.Id, hrNew.Id);
        await RunFullSyncAsync(await ReloadEntityAsync(hr));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await ReloadEntityAsync(hrNew)).MetaverseObjectId, Is.EqualTo(person.Id), "precondition: the run joins the new object");
            Assert.That(preview.Errors, Is.Empty, "the preview predicts no refusal");
            Assert.That(preview.Inbound!.WouldJoinMetaverseObjectId, Is.EqualTo(person.Id), "the preview predicts the join");
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PreviewSyncForCsoAsync_IdentityWaitingForACreateNeverAccepted_PredictsTheJoinInItsPlaceAsTheRunMakesItAsync(bool simpleMode)
    {
        // #3318 is the one exception to the refusal: the person's object waits for a Create the system refused.
        var (hr, hrType, person) = await ArrangeHrMatchedOnEmployeeIdAsync(simpleMode);
        var waiting = await CreateCsoAsync(hr.Id, hrType, "Jane Smith");
        waiting.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        waiting.JoinType = ConnectedSystemObjectJoinType.Provisioned;
        waiting.MetaverseObject = person;
        waiting.MetaverseObjectId = person.Id;
        person.ConnectedSystemObjects.Add(waiting);
        SyncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(), ConnectedSystemId = hr.Id, ConnectedSystemObject = waiting, ConnectedSystemObjectId = waiting.Id,
            ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Pending, ErrorCount = 1, LastAttemptedAt = DateTime.UtcNow
        });
        var hrCso = await CreateCsoAsync(hr.Id, hrType, "Jane Smith (HR)", "EMP001");

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(hr.Id, hrCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(hr));

        var realTree = activity.RunProfileExecutionItems
            .Where(rpei => rpei.ConnectedSystemObjectId == hrCso.Id || rpei.ConnectedSystemObject?.Id == hrCso.Id)
            .SelectMany(rpei => rpei.SyncOutcomes)
            .Where(o => o.ParentSyncOutcome == null && !o.ParentSyncOutcomeId.HasValue)
            .OrderBy(o => o.Ordinal)
            .Select(SyncOutcomeNode.FromSyncOutcome)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await ReloadEntityAsync(hrCso)).MetaverseObjectId, Is.EqualTo(person.Id), "precondition: the run joins the object");
            Assert.That(DescribeTree(realTree), Does.Contain(nameof(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled)),
                "precondition: in place of the waiting object");
            Assert.That(preview.Errors, Is.Empty, "the preview predicts no refusal");
            Assert.That(preview.Inbound!.WouldJoinMetaverseObjectId, Is.EqualTo(person.Id));
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
        }
    }

    /// <summary>
    /// A Directory projects Jane Smith carrying Employee ID EMP001. HR's objects match on Employee ID, by the type's rule in
    /// simple mode or by HR's import rule in advanced mode; HR's import rule projects nothing and flows the display name.
    /// Returns HR, its Object Type and the person.
    /// </summary>
    private async Task<(ConnectedSystem Hr, ConnectedSystemObjectType HrType, MetaverseObject Person)> ArrangeHrMatchedOnEmployeeIdAsync(bool simpleMode)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvEmployeeIdAttr = mvType.Attributes.First(a => a.Name == "EmployeeId");

        var directory = await CreateConnectedSystemAsync("Directory");
        var directoryType = await CreateCsoTypeAsync(directory.Id, "User");
        var directoryImportRule = await CreateImportSyncRuleAsync(directory.Id, directoryType, mvType, "Directory Import");
        var directoryEmployeeIdAttr = directoryType.Attributes.First(a => a.Name == "EmployeeId");
        directoryImportRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = directoryImportRule, TargetMetaverseAttribute = mvEmployeeIdAttr, TargetMetaverseAttributeId = mvEmployeeIdAttr.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = directoryEmployeeIdAttr, ConnectedSystemAttributeId = directoryEmployeeIdAttr.Id } }
        });

        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "Person");
        var hrEmployeeIdAttr = hrType.Attributes.First(a => a.Name == "EmployeeId");
        var matchingRule = new ObjectMatchingRule
        {
            Order = 0, CaseSensitive = true,
            MetaverseObjectType = mvType, MetaverseObjectTypeId = mvType.Id,
            TargetMetaverseAttribute = mvEmployeeIdAttr, TargetMetaverseAttributeId = mvEmployeeIdAttr.Id,
            Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = hrEmployeeIdAttr, ConnectedSystemAttributeId = hrEmployeeIdAttr.Id }]
        };
        var hrImportRule = await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import", enableProjection: false);
        if (simpleMode)
        {
            hr.ObjectMatchingRuleMode = ObjectMatchingRuleMode.ConnectedSystem;
            matchingRule.ConnectedSystemObjectType = hrType;
            matchingRule.ConnectedSystemObjectTypeId = hrType.Id;
            hrType.ObjectMatchingRules.Add(matchingRule);
        }
        else
        {
            hr.ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule;
            matchingRule.SyncRule = hrImportRule;
            hrImportRule.ObjectMatchingRules.Add(matchingRule);
        }
        await DbContext.SaveChangesAsync();

        await CreateCsoAsync(directory.Id, directoryType, "Jane Smith", "EMP001");
        await RunFullSyncAsync(directory);
        SyncRepo.ClearAllPendingExports();
        return (hr, hrType, SyncRepo.MetaverseObjects.Values.Single());
    }
}
