// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// A source Connected System deletes a user who is a member of a group, and its Delta Import reports the user's deletion
/// alone: the source drops the user from the group without reporting the group as changed (Microsoft Entra ID's delta
/// query does not detect members removed from a group through deletion of the member object). The group's Connected
/// System Object is therefore not imported again,
/// and still holds its reference to the deleted user. The Delta Synchronisation that follows must still take the user
/// out of the group in the Metaverse, whether or not the user's own Metaverse Object is deleted with it (#3205): deleting
/// the user's Connected System Object clears the group's link to it and marks the group pending synchronisation, so the
/// run that deleted the user goes on to process the group.
/// </summary>
[TestFixture]
public class SourceDeletedGroupMemberWorkflowTests : WorkflowTestBase
{
    /// <summary>Why the deleted user's Metaverse Object outlives its Connected System Object.</summary>
    public enum Survival
    {
        /// <summary>It is still joined to an object in another Connected System.</summary>
        JoinedInAnotherConnectedSystem,

        /// <summary>Its Object Type's Deletion Rule has a grace period, so it is only scheduled for deletion.</summary>
        DeletionGracePeriod
    }

    /// <summary>How a group's member value names the user: what the Connector hands JIM as the reference.</summary>
    public enum ReferencedBy
    {
        /// <summary>By the user's External ID, as Microsoft Entra ID names a member by its object id.</summary>
        ExternalId,

        /// <summary>By the user's Secondary External ID, as an LDAP directory names a member by its Distinguished Name.</summary>
        SecondaryExternalId
    }

    [Test]
    public async Task DeltaSync_MemberDeletedInSourceAndItsMetaverseObjectDeleted_RemovesTheMemberFromTheGroupAsync()
    {
        var ctx = await SetUpAsync();
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        var leaverMvoId = ctx.Leaver.MetaverseObjectId!.Value;
        Assert.That(MemberIds(ctx), Is.EquivalentTo(new[] { leaverMvoId, ctx.Stayer.MetaverseObjectId!.Value }), "precondition: both members flowed");

        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.MetaverseObjects.ContainsKey(leaverMvoId), Is.False, "precondition: the Deletion Rule deleted the user's Metaverse Object");
            Assert.That(MemberIds(ctx), Is.EquivalentTo(new[] { ctx.Stayer.MetaverseObjectId!.Value }));
        }
    }

    [Test]
    public async Task DeltaSync_MemberDeletedInSourceAndItsMetaverseObjectSurvives_RemovesTheMemberFromTheGroupAsync(
        [Values] Survival survival, [Values] ReferencedBy referencedBy)
    {
        var ctx = await SetUpAsync(survival, referencedBy);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        var leaverMvoId = ctx.Leaver.MetaverseObjectId!.Value;
        Assert.That(MemberIds(ctx), Is.EquivalentTo(new[] { leaverMvoId, ctx.Stayer.MetaverseObjectId!.Value }), "precondition: both members flowed");
        JoinElsewhere(ctx, leaverMvoId);

        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(ctx.Leaver.Id), Is.False, "precondition: the user's Connected System Object is gone");
            Assert.That(SyncRepo.MetaverseObjects.ContainsKey(leaverMvoId), Is.True, "precondition: the user's Metaverse Object survives");
            Assert.That(MemberIds(ctx), Is.EquivalentTo(new[] { ctx.Stayer.MetaverseObjectId!.Value }),
                "the source no longer holds the user in the group, so the Metaverse must not either");
        }
    }

    /// <summary>
    /// The group is processed because the deletion marked it, and once is enough: the run that processed it clears the
    /// mark, so a Delta Synchronisation with nothing new to read finds nothing to do.
    /// </summary>
    [Test]
    public async Task DeltaSync_MemberDeletedInSourceAndItsMetaverseObjectSurvives_ProcessesTheGroupOnceAsync()
    {
        var ctx = await SetUpAsync(Survival.JoinedInAnotherConnectedSystem);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        JoinElsewhere(ctx, ctx.Leaver.MetaverseObjectId!.Value);

        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        var first = await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);
        var second = await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        var group = SyncRepo.ConnectedSystemObjects[ctx.Group.Id];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.ObjectsProcessed, Is.EqualTo(2), "the deleted user, and the group that held it");
            Assert.That(group.SynchronisationPending, Is.False, "the run that processed the group cleared its mark");
            Assert.That(second.ObjectsProcessed, Is.Zero, "nothing is left for the next Delta Synchronisation");
            Assert.That(MemberIds(ctx), Is.EquivalentTo(new[] { ctx.Stayer.MetaverseObjectId!.Value }));
        }
    }

    /// <summary>
    /// The value keeps the identifier it was imported as, without its link: what a later import compares the source's
    /// members against, so a source that still lists the member (or lists it again) is not read as a change.
    /// </summary>
    [Test]
    public async Task DeltaSync_MemberDeletedInSource_GroupKeepsTheMembersIdentifierWithoutItsLinkAsync([Values] ReferencedBy referencedBy)
    {
        var ctx = await SetUpAsync(referencedBy: referencedBy);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        var leaverIdentifier = ReferenceIdentifierOf(ctx.Leaver);

        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        var kept = SyncRepo.ConnectedSystemObjects[ctx.Group.Id].AttributeValues.SingleOrDefault(value => value.UnresolvedReferenceValue == leaverIdentifier);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(kept, Is.Not.Null, "the group still holds the value");
            Assert.That(kept?.ReferenceValueId, Is.Null, "without its link to the deleted object");
            Assert.That(MemberIds(ctx), Is.EquivalentTo(new[] { ctx.Stayer.MetaverseObjectId!.Value }));
        }
    }

    #region Helpers

    private sealed record Context(ConnectedSystem Source, ConnectedSystemObjectType UserType,
        ConnectedSystemObject Leaver, ConnectedSystemObject Stayer, ConnectedSystemObject Group, ConnectedSystemObject? LeaverInHr,
        int StaticMembersAttributeId);

    /// <summary>
    /// A source directory of two users and one group holding both, as an earlier Full Import left them: each member value
    /// resolved to its user, and keeping the identifier it was imported as. Users and groups project, and the group's
    /// members flow to the Metaverse.
    /// </summary>
    private async Task<Context> SetUpAsync(Survival? survival = null, ReferencedBy referencedBy = ReferencedBy.ExternalId)
    {
        var withDistinguishedName = referencedBy == ReferencedBy.SecondaryExternalId;
        var source = await CreateConnectedSystemAsync("Source Directory");
        var userType = await CreateCsoTypeAsync(source.Id, "user", NamedAttributes(withDistinguishedName));
        var groupAttributes = NamedAttributes(withDistinguishedName);
        groupAttributes.Add(new ConnectedSystemObjectTypeAttribute { Name = "member", Type = AttributeDataType.Reference, AttributePlurality = AttributePlurality.MultiValued, Selected = true });
        var groupType = await CreateCsoTypeAsync(source.Id, "group", groupAttributes);

        var personType = await CreateMvObjectTypeAsync("Person");
        if (survival == Survival.DeletionGracePeriod)
            personType.DeletionGracePeriod = TimeSpan.FromDays(30);
        var mvGroupType = await CreateMvObjectTypeAsync("Group");
        var staticMembers = new MetaverseAttribute
        {
            Name = "Static Members",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued,
            MetaverseObjectTypes = new List<MetaverseObjectType> { mvGroupType },
            PredefinedSearchAttributes = new List<JIM.Models.Search.PredefinedSearchAttribute>()
        };
        DbContext.MetaverseAttributes.Add(staticMembers);
        await DbContext.SaveChangesAsync();
        mvGroupType.Attributes.Add(staticMembers);

        var userRule = await CreateImportSyncRuleAsync(source.Id, userType, personType, "User Import");
        userRule.AttributeFlowRules.Add(Mapping(userRule, personType.Attributes.First(a => a.Name == "DisplayName"), Attribute(userType, "DisplayName")));
        var groupRule = await CreateImportSyncRuleAsync(source.Id, groupType, mvGroupType, "Group Import");
        groupRule.AttributeFlowRules.Add(Mapping(groupRule, mvGroupType.Attributes.First(a => a.Name == "DisplayName"), Attribute(groupType, "DisplayName")));
        groupRule.AttributeFlowRules.Add(Mapping(groupRule, staticMembers, Attribute(groupType, "member")));
        await DbContext.SaveChangesAsync();

        var leaver = Seed(source, userType, "Leaver");
        var stayer = Seed(source, userType, "Stayer");
        var group = Seed(source, groupType, "Engineering", members: [leaver, stayer]);

        // A second source holding the leaver, whose object is joined to the leaver's Metaverse Object once that exists.
        ConnectedSystemObject? leaverInHr = null;
        if (survival == Survival.JoinedInAnotherConnectedSystem)
        {
            var hr = await CreateConnectedSystemAsync("HR");
            var hrType = await CreateCsoTypeAsync(hr.Id, "person", NamedAttributes());
            await CreateImportSyncRuleAsync(hr.Id, hrType, personType, "HR Import");
            leaverInHr = Seed(hr, hrType, "Leaver");
        }

        return new Context(source, userType, leaver, stayer, group, leaverInHr, staticMembers.Id);
    }

    private static List<ConnectedSystemObjectTypeAttribute> NamedAttributes(bool withDistinguishedName = false)
    {
        List<ConnectedSystemObjectTypeAttribute> attributes =
        [
            new() { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new() { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true }
        ];
        if (withDistinguishedName)
            attributes.Add(new() { Name = DistinguishedName, Type = AttributeDataType.Text, IsSecondaryExternalId = true, Selected = true });
        return attributes;
    }

    private const string DistinguishedName = "distinguishedName";

    private static string DistinguishedNameFor(string displayName) => $"CN={displayName},OU=Corp,DC=example,DC=local";

    private ConnectedSystemObject Seed(ConnectedSystem connectedSystem, ConnectedSystemObjectType type, string displayName,
        ConnectedSystemObject[]? members = null)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            TypeId = type.Id,
            Type = type,
            ExternalIdAttributeId = Attribute(type, "ExternalId").Id,
            Status = ConnectedSystemObjectStatus.Normal,
            // Created well before the run, as every object of an established system is.
            Created = DateTime.UtcNow.AddHours(-1)
        };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = Attribute(type, "ExternalId").Id, Attribute = Attribute(type, "ExternalId"), GuidValue = Guid.NewGuid(), ConnectedSystemObject = cso
        });
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = Attribute(type, "DisplayName").Id, Attribute = Attribute(type, "DisplayName"), StringValue = displayName, ConnectedSystemObject = cso
        });
        if (type.Attributes.SingleOrDefault(a => a.IsSecondaryExternalId) is { } distinguishedName)
        {
            cso.SecondaryExternalIdAttributeId = distinguishedName.Id;
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(), AttributeId = distinguishedName.Id, Attribute = distinguishedName, StringValue = DistinguishedNameFor(displayName), ConnectedSystemObject = cso
            });
        }

        foreach (var member in members ?? [])
        {
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(), AttributeId = Attribute(type, "member").Id, Attribute = Attribute(type, "member"),
                ReferenceValueId = member.Id, UnresolvedReferenceValue = ReferenceIdentifierOf(member), ConnectedSystemObject = cso
            });
        }

        SyncRepo.SeedConnectedSystemObject(cso);
        return cso;
    }

    /// <summary>
    /// For <see cref="Survival.JoinedInAnotherConnectedSystem"/>, joins the second source's object to the user's Metaverse
    /// Object, so the Deletion Rule (when the last connector is disconnected) leaves it in place. A grace period needs
    /// nothing more than the Object Type's setting.
    /// </summary>
    private void JoinElsewhere(Context ctx, Guid metaverseObjectId)
    {
        if (ctx.LeaverInHr is not { } hrCso)
            return;

        hrCso.MetaverseObjectId = metaverseObjectId;
        hrCso.JoinType = ConnectedSystemObjectJoinType.Joined;
        hrCso.DateJoined = DateTime.UtcNow;
        SyncRepo.RefreshCsoMvoIndex(hrCso);
    }

    private List<Guid?> MemberIds(Context ctx)
    {
        var groupMvo = SyncRepo.MetaverseObjects[ctx.Group.MetaverseObjectId!.Value];
        return groupMvo.AttributeValues
            .Where(av => av.AttributeId == ctx.StaticMembersAttributeId)
            .Select(av => av.ReferenceValueId ?? av.ReferenceValue?.Id)
            .ToList();
    }

    private async Task<Activity> RunDeltaImportAsync(ConnectedSystem connectedSystem, List<List<ConnectedSystemImportObject>> pages)
    {
        const ConnectedSystemRunType runType = ConnectedSystemRunType.DeltaImport;
        var reloaded = await ReloadEntityAsync(connectedSystem);
        var runProfile = await CreateRunProfileAsync(reloaded.Id, $"{runType} {Guid.NewGuid():N}", runType);
        var activity = await CreateActivityAsync(reloaded.Id, runProfile, runType);
        var workerTask = new SynchronisationWorkerTask(reloaded.Id, runProfile.Id)
        {
            Id = Guid.NewGuid(),
            Status = WorkerTaskStatus.Processing,
            Activity = activity
        };

        var processor = new SyncImportTaskProcessor(
            Jim, SyncRepo, new SyncServer(Jim), new SyncEngine(),
            new PagedImportConnector(pages), reloaded, runProfile, workerTask, new CancellationTokenSource());
        await processor.PerformImportAsync();
        return activity;
    }

    private async Task<Activity> RunSyncAsync(ConnectedSystem connectedSystem, ConnectedSystemRunType runType)
    {
        var reloaded = await ReloadEntityAsync(connectedSystem);
        var profile = await CreateRunProfileAsync(reloaded.Id, $"{runType} {Guid.NewGuid():N}", runType);
        var activity = await CreateActivityAsync(reloaded.Id, profile, runType);
        var cts = new CancellationTokenSource();
        if (runType == ConnectedSystemRunType.FullSynchronisation)
            await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, cts).PerformFullSyncAsync();
        else
            await new SyncDeltaSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, cts).PerformDeltaSyncAsync();
        return activity;
    }

    private static SyncRuleMapping Mapping(SyncRule rule, MetaverseAttribute target, ConnectedSystemObjectTypeAttribute source) => new()
    {
        SyncRule = rule,
        SyncRuleId = rule.Id,
        TargetMetaverseAttribute = target,
        TargetMetaverseAttributeId = target.Id,
        Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = source, ConnectedSystemAttributeId = source.Id } }
    };

    private static ConnectedSystemObjectTypeAttribute Attribute(ConnectedSystemObjectType type, string name) => type.Attributes.Single(a => a.Name == name);

    private static Guid ExternalIdOf(ConnectedSystemObject cso) => cso.AttributeValues.Single(v => v.GuidValue.HasValue).GuidValue!.Value;

    private static ConnectedSystemImportObject Delete(ConnectedSystemObjectType type, ConnectedSystemObject cso) => new()
    {
        ObjectType = type.Name,
        ChangeType = ObjectChangeType.Deleted,
        Attributes = [new ConnectedSystemImportObjectAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, GuidValues = [ExternalIdOf(cso)] }]
    };

    /// <summary>
    /// What a group's member value names the object by: its Secondary External ID where the Object Type has one (an LDAP
    /// Distinguished Name), otherwise its External ID (a Microsoft Entra ID object id).
    /// </summary>
    private static string ReferenceIdentifierOf(ConnectedSystemObject cso) =>
        cso.AttributeValues.SingleOrDefault(v => v.Attribute?.IsSecondaryExternalId == true)?.StringValue ?? ExternalIdOf(cso).ToString();

    #endregion
}
