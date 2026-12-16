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
/// <para>
/// The group keeps the identifier it was given for the user. When the source restores the user under the same
/// identifiers (Microsoft Entra ID restores a deleted user with its object id and memberships), an import creates a new
/// Connected System Object for the user and saves nothing of the group, whether the group is not reported or is read
/// as unchanged. The import's system-wide reference pass must link the group's kept identifier to the new object and
/// mark the group pending synchronisation, so the next synchronisation, Delta or Full, gives the member back to the
/// group in the Metaverse, and the one after that has nothing left to process (#3205).
/// </para>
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

    /// <summary>
    /// The source restores the deleted user under the identifiers it had, and its Delta Import reports the user alone. The
    /// group still holds the identifier it was imported with, so the import that creates the user's new Connected System
    /// Object links the group's value to it.
    /// </summary>
    [Test]
    public async Task DeltaImport_DeletedMemberReappearsUnderTheSameIdentifiers_ResolvesTheGroupsReferenceToTheNewObjectAsync([Values] ReferencedBy referencedBy)
    {
        var ctx = await SetUpAsync(referencedBy: referencedBy);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        // The source restores the user under the identifiers it had, and reports the user alone.
        await RunDeltaImportAsync(ctx.Source, [[Restore(ctx.UserType, ctx.Leaver)]]);

        var restored = RestoredLeaver(ctx);
        var memberValue = LeaverMemberValue(ctx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored, Is.Not.Null, "precondition: the restored user is a new Connected System Object");
            Assert.That(memberValue, Is.Not.Null, "the group still holds the member value it was imported with");
            Assert.That(memberValue?.ReferenceValueId, Is.EqualTo(restored?.Id),
                "the group's reference names the restored user by the identifier it kept, so it resolves to the new object");
            Assert.That(SyncRepo.ConnectedSystemObjects[ctx.Group.Id].SynchronisationPending, Is.True,
                "the group flows a member it did not before, so it is marked for the next synchronisation");
        }
    }

    [Test]
    public async Task DeltaSync_DeletedMemberReappearsUnderTheSameIdentifiers_RestoresTheMemberOnTheGroupAsync([Values] ReferencedBy referencedBy)
    {
        var ctx = await SetUpAsync(referencedBy: referencedBy);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        await RunDeltaImportAsync(ctx.Source, [[Restore(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        var restored = RestoredLeaver(ctx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored?.MetaverseObjectId, Is.Not.Null, "precondition: the restored user is in the Metaverse again");
            Assert.That(MemberIds(ctx), Is.EquivalentTo(new Guid?[] { ctx.Stayer.MetaverseObjectId!.Value, restored?.MetaverseObjectId }),
                "the source holds the restored user in the group, so the Metaverse must too");
        }
    }

    /// <summary>
    /// The group is processed because the import that restored its member marked it, and once is enough: the run that
    /// processed it clears the mark, so a Delta Synchronisation with nothing new to read finds nothing to do.
    /// </summary>
    [Test]
    public async Task DeltaSync_DeletedMemberReappearsUnderTheSameIdentifiers_ProcessesTheGroupOnceAsync([Values] ReferencedBy referencedBy)
    {
        var ctx = await SetUpAsync(referencedBy: referencedBy);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        await RunDeltaImportAsync(ctx.Source, [[Restore(ctx.UserType, ctx.Leaver)]]);
        var first = await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);
        var second = await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);

        var restored = RestoredLeaver(ctx);
        var group = SyncRepo.ConnectedSystemObjects[ctx.Group.Id];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.ObjectsProcessed, Is.EqualTo(2), "the restored user, and the group that names it");
            Assert.That(group.SynchronisationPending, Is.False, "the run that processed the group cleared its mark");
            Assert.That(second.ObjectsProcessed, Is.Zero, "nothing is left for the next Delta Synchronisation");
            Assert.That(MemberIds(ctx), Is.EquivalentTo(new Guid?[] { ctx.Stayer.MetaverseObjectId!.Value, restored?.MetaverseObjectId }));
        }
    }

    /// <summary>
    /// The source restores the deleted user and, with it, the membership (as Microsoft Entra ID does from deleted items).
    /// A Full Import then reads everything: the user again, and the group with both members, exactly as it stood before
    /// the deletion. The group's value for the user is the same identifier JIM kept, so nothing about the group differs.
    /// </summary>
    [Test]
    public async Task FullImportAndFullSync_DeletedMemberRestoredInSource_RestoresTheMemberOnTheGroupAsync([Values] ReferencedBy referencedBy)
    {
        var ctx = await SetUpAsync(referencedBy: referencedBy);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);
        await RunDeltaImportAsync(ctx.Source, [[Delete(ctx.UserType, ctx.Leaver)]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.DeltaSynchronisation);
        Assert.That(MemberIds(ctx), Is.EquivalentTo(new Guid?[] { ctx.Stayer.MetaverseObjectId!.Value }), "precondition: the group lost the deleted member");

        await RunImportAsync(ctx.Source, ConnectedSystemRunType.FullImport,
            [[Restore(ctx.UserType, ctx.Leaver), Listed(ctx.UserType, ctx.Stayer), Listed(ctx.Group.Type!, ctx.Group, members: [ctx.Leaver, ctx.Stayer])]]);
        await RunSyncAsync(ctx.Source, ConnectedSystemRunType.FullSynchronisation);

        var restored = RestoredLeaver(ctx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored?.MetaverseObjectId, Is.Not.Null, "precondition: the restored user is in the Metaverse again");
            Assert.That(LeaverMemberValue(ctx)?.ReferenceValueId, Is.EqualTo(restored?.Id),
                "the Full Import read the group naming the restored user, so the group's reference resolves to it");
            Assert.That(MemberIds(ctx), Is.EquivalentTo(new Guid?[] { ctx.Stayer.MetaverseObjectId!.Value, restored?.MetaverseObjectId }),
                "the source holds the restored user in the group, so after a Full Import and a Full Synchronisation the Metaverse must too");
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

    /// <summary>The group's value naming the deleted user, found by the identifier it was imported with.</summary>
    private ConnectedSystemObjectAttributeValue? LeaverMemberValue(Context ctx) =>
        SyncRepo.ConnectedSystemObjects[ctx.Group.Id].AttributeValues
            .SingleOrDefault(value => value.UnresolvedReferenceValue == ReferenceIdentifierOf(ctx.Leaver));

    /// <summary>The Connected System Object the restored user was imported as: the one holding the leaver's External ID now.</summary>
    private ConnectedSystemObject? RestoredLeaver(Context ctx) =>
        SyncRepo.ConnectedSystemObjects.Values.SingleOrDefault(cso =>
            cso.ConnectedSystemId == ctx.Source.Id && cso.Id != ctx.Leaver.Id &&
            cso.AttributeValues.Any(value => value.GuidValue == ExternalIdOf(ctx.Leaver)));

    private Task<Activity> RunDeltaImportAsync(ConnectedSystem connectedSystem, List<List<ConnectedSystemImportObject>> pages) =>
        RunImportAsync(connectedSystem, ConnectedSystemRunType.DeltaImport, pages);

    private async Task<Activity> RunImportAsync(ConnectedSystem connectedSystem, ConnectedSystemRunType runType, List<List<ConnectedSystemImportObject>> pages)
    {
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

    /// <summary>An object as a Full Import reads it, unchanged: its identifiers, its name, and its members by their identifiers.</summary>
    private static ConnectedSystemImportObject Listed(ConnectedSystemObjectType type, ConnectedSystemObject cso, ConnectedSystemObject[]? members = null)
    {
        var listed = new ConnectedSystemImportObject
        {
            ObjectType = type.Name,
            Attributes =
            [
                new ConnectedSystemImportObjectAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, GuidValues = [ExternalIdOf(cso)] },
                new ConnectedSystemImportObjectAttribute { Name = "DisplayName", Type = AttributeDataType.Text, StringValues = [cso.AttributeValues.Single(v => v.Attribute?.Name == "DisplayName").StringValue!] }
            ]
        };
        if (cso.AttributeValues.SingleOrDefault(v => v.Attribute?.IsSecondaryExternalId == true)?.StringValue is { } distinguishedName)
            listed.Attributes.Add(new ConnectedSystemImportObjectAttribute { Name = DistinguishedName, Type = AttributeDataType.Text, StringValues = [distinguishedName] });
        if (members != null)
            listed.Attributes.Add(new ConnectedSystemImportObjectAttribute { Name = "member", Type = AttributeDataType.Reference, ReferenceValues = [.. members.Select(ReferenceIdentifierOf)] });
        return listed;
    }

    /// <summary>The deleted user as the source reports it once restored: a new object under the identifiers it had.</summary>
    private static ConnectedSystemImportObject Restore(ConnectedSystemObjectType type, ConnectedSystemObject cso)
    {
        var restored = new ConnectedSystemImportObject
        {
            ObjectType = type.Name,
            Attributes =
            [
                new ConnectedSystemImportObjectAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, GuidValues = [ExternalIdOf(cso)] },
                new ConnectedSystemImportObjectAttribute { Name = "DisplayName", Type = AttributeDataType.Text, StringValues = ["Leaver"] }
            ]
        };
        if (type.Attributes.Any(a => a.IsSecondaryExternalId))
            restored.Attributes.Add(new ConnectedSystemImportObjectAttribute { Name = DistinguishedName, Type = AttributeDataType.Text, StringValues = [DistinguishedNameFor("Leaver")] });
        return restored;
    }

    #endregion
}
