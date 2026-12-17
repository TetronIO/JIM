// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers.Preview;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;
using Transition = JIM.Models.Activities.ActivityRunProfileExecutionItemSyncOutcomeType;

namespace JIM.Worker.Tests.SyncPreview;

/// <summary>
/// Real-PostgreSQL verification that the whole-system preview merges the Metaverse Object a joining account lands on into
/// the page's outbound cache in the middle of its walk (<c>EnsureMetaverseObjectInCacheAsync</c>). The hosts share one
/// connection between the application and sync repositories, PostgreSQL allows one open result set on a connection, and the
/// merge reads the object's accounts, values, queued exports, coverage and connections while the walk's page is open, so
/// only a real database can show that nothing is issued while a repository stream is still being read ("A command is
/// already in progress"). The in-memory twin of this arrangement is <c>SyncPreviewFidelityTests.JoinTriggeredRecallWholeSystem</c>.
/// </summary>
/// <remarks>
/// The topology: five people in an HR source, each holding a Badge account (managed by a base rule, with a connection-scoped,
/// non-provisioning add-on rule that recalls what it wrote while the person has no directory account). The directory holds an
/// unjoined account per person, matched by the type's Object Matching Rule on EmployeeId, and one that matches nobody. Each
/// join gives the person a directory connection, which takes them out of the add-on rule's scope, so the walk must propose
/// updating the existing Badge account (recalling the add-on's value), never provisioning another. A page of two spans the
/// accounts over three pages. Opt-in via the <c>JIM_TEST_RESET_*</c> environment variables; ignored when
/// <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class FullSyncPreviewJoinTriggeredRecallDatabaseTests
{
    private const int PeopleCount = 5;

    private string _connectionString = null!;

    private JimDbContext NewContext(bool tracking = true)
    {
        var builder = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        if (!tracking)
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        return new JimDbContext(builder.Options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL whole-system preview join tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUp()
    {
        await PostgresTestDatabase.ResetAsync(_connectionString);
    }

    [TestCase(true, 2, TestName = "StreamFullSyncPreviewAsync_AccountsJoinIdentitiesThatAlreadyHoldAnAccountElsewhereOnTrackingContext_UpdatesTheExistingAccountsAcrossPagesAsync")]
    [TestCase(false, 2, TestName = "StreamFullSyncPreviewAsync_AccountsJoinIdentitiesThatAlreadyHoldAnAccountElsewhereOnNoTrackingContext_UpdatesTheExistingAccountsAcrossPagesAsync")]
    [TestCase(true, 500, TestName = "StreamFullSyncPreviewAsync_AccountsJoinIdentitiesThatAlreadyHoldAnAccountElsewhereInOnePage_UpdatesTheExistingAccountsAsync")]
    public async Task StreamFullSyncPreviewAsync_AccountsJoinIdentitiesThatAlreadyHoldAnAccountElsewhere_UpdatesTheExistingAccountsAsync(bool tracking, int pageSize)
    {
        var topology = await SeedAsync();
        var before = await DatabaseIsolationSnapshot.CaptureAsync(_connectionString);

        var deltas = new List<PreviewDelta>();
        await using (var ctx = NewContext(tracking))
        {
            var repo = new PostgresDataRepository(ctx);
            using var jim = new JimApplication(repo, syncRepository: new JIM.PostgresData.Repositories.SyncRepository(repo));

            var evaluated = 0;
            await foreach (var item in jim.SyncPreview.StreamFullSyncPreviewAsync(topology.DirectoryId,
                               new FullSyncPreviewStreamOptions { PageSize = pageSize }))
            {
                Assert.That(item.Kind, Is.Not.EqualTo(FullSyncPreviewItemKind.Refused), "the walk is not refused");
                if (item.Kind != FullSyncPreviewItemKind.Evaluated)
                    continue;
                evaluated++;
                Assert.That(item.Preview!.Errors, Is.Empty, "no object is evaluated with errors");
                deltas.AddRange(FullSynchronisationPreviewDeltas.ForObject(item, topology.DirectoryId, _ => null));
            }

            Assert.That(evaluated, Is.EqualTo(PeopleCount + 1), "every account in the directory is walked");
        }

        var joined = deltas.Where(d => d.TransitionType == Transition.Joined).Select(d => d.ConnectedSystemObjectId!.Value).ToList();
        var badgeUpdates = deltas.Where(d => d.TransitionType == Transition.WouldStageUpdateExport && d.ConnectedSystemId == topology.BadgeId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(joined, Is.EquivalentTo(topology.JoiningAccountIds), "each account that matches a person joins, and the stranger does not");
            Assert.That(badgeUpdates.Select(d => d.ConnectedSystemObjectId!.Value), Is.EquivalentTo(topology.BadgeAccountIds),
                "each person's existing Badge account is updated");
            Assert.That(badgeUpdates.Select(d => (d.AttributeName, d.NewValue)), Is.All.EqualTo(("EmployeeId", (string?)null)),
                "the update recalls the value the add-on rule wrote");
            Assert.That(deltas.Where(d => d.ConnectedSystemId == topology.BadgeId && d.TransitionType == Transition.Provisioned),
                Is.Empty, "no second Badge account is proposed");
        }

        var after = await DatabaseIsolationSnapshot.CaptureAsync(_connectionString);
        Assert.That(() => after.AssertUnchangedSince(before), Throws.Nothing, "the walk leaves the integrity tables byte-identical");
    }

    private sealed record Topology(int DirectoryId, int BadgeId, List<Guid> JoiningAccountIds, List<Guid> BadgeAccountIds);

    private async Task<Topology> SeedAsync()
    {
        await using var seed = NewContext();

        var connector = new ConnectorDefinition { Name = "Whole-System Preview Join Test Connector", BuiltIn = false };
        var hr = new ConnectedSystem { Name = "HR Source", ConnectorDefinition = connector, ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule };
        var directory = new ConnectedSystem { Name = "Directory", ConnectorDefinition = connector, ObjectMatchingRuleMode = ObjectMatchingRuleMode.ConnectedSystem };
        var badge = new ConnectedSystem { Name = "Badge", ConnectorDefinition = connector, ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule };
        seed.ConnectorDefinitions.Add(connector);
        seed.ConnectedSystems.AddRange(hr, directory, badge);
        await seed.SaveChangesAsync();

        ConnectedSystemObjectType NewType(ConnectedSystem system, string name) => new()
        {
            ConnectedSystemId = system.Id, Name = name, Selected = true,
            Attributes =
            [
                new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
                new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
                new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true }
            ]
        };
        var hrType = NewType(hr, "HrUser");
        var directoryType = NewType(directory, "user");
        var badgeType = NewType(badge, "Holder");
        seed.ConnectedSystemObjectTypes.AddRange(hrType, directoryType, badgeType);

        var mvType = new MetaverseObjectType { Name = "Person", PluralName = "People", BuiltIn = false };
        var mvDisplayName = new MetaverseAttribute
        {
            Name = Constants.BuiltInAttributes.DisplayName, Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, MetaverseObjectTypes = [mvType]
        };
        var mvEmployeeId = new MetaverseAttribute
        {
            Name = "EmployeeId", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, MetaverseObjectTypes = [mvType]
        };
        seed.MetaverseObjectTypes.Add(mvType);
        seed.MetaverseAttributes.AddRange(mvDisplayName, mvEmployeeId);
        await seed.SaveChangesAsync();

        ConnectedSystemObjectTypeAttribute Attr(ConnectedSystemObjectType type, string name) => type.Attributes.Single(a => a.Name == name);

        var hrImport = new SyncRule
        {
            ConnectedSystemId = hr.Id, Name = "HR Import", Direction = SyncRuleDirection.Import, Enabled = true,
            ConnectedSystemObjectTypeId = hrType.Id, MetaverseObjectTypeId = mvType.Id, ProjectToMetaverse = true
        };
        foreach (var (mv, name) in new[] { (mvDisplayName, "DisplayName"), (mvEmployeeId, "EmployeeId") })
            hrImport.AttributeFlowRules.Add(new SyncRuleMapping
            {
                TargetMetaverseAttribute = mv,
                Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = Attr(hrType, name) } }
            });

        SyncRule NewBadgeRule(string name, bool provisions, ConnectedSystemObjectTypeAttribute target, MetaverseAttribute source) => new()
        {
            ConnectedSystemId = badge.Id, Name = name, Direction = SyncRuleDirection.Export, Enabled = true,
            ConnectedSystemObjectTypeId = badgeType.Id, MetaverseObjectTypeId = mvType.Id, ProvisionToConnectedSystem = provisions,
            OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect, CoverageRecordedAt = DateTime.UtcNow,
            AttributeFlowRules =
            {
                new SyncRuleMapping { TargetConnectedSystemAttribute = target, Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = source } } }
            }
        };
        var badgeBase = NewBadgeRule("Badge Base", true, Attr(badgeType, "DisplayName"), mvDisplayName);
        var badgeAddOn = NewBadgeRule("Badge Add-on", false, Attr(badgeType, "EmployeeId"), mvEmployeeId);
        badgeAddOn.OutboundOutOfScopeAction = OutboundOutOfScopeAction.RecallValues;
        badgeAddOn.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria { ConnectedObjectType = directoryType, ConnectedObjectTypeId = directoryType.Id, ComparisonType = SearchComparisonType.HasNoValue }]
        });

        directoryType.ObjectMatchingRules.Add(new ObjectMatchingRule
        {
            Order = 0, CaseSensitive = true, MetaverseObjectType = mvType, MetaverseObjectTypeId = mvType.Id,
            TargetMetaverseAttribute = mvEmployeeId, TargetMetaverseAttributeId = mvEmployeeId.Id,
            Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = Attr(directoryType, "EmployeeId") }]
        });
        seed.SyncRules.AddRange(hrImport, badgeBase, badgeAddOn);
        await seed.SaveChangesAsync();

        ConnectedSystemObject NewCso(ConnectedSystem system, ConnectedSystemObjectType type, string name, string employeeId, MetaverseObject? person,
            ConnectedSystemObjectJoinType? joinType = null, SyncRule? joinRule = null)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(), ConnectedSystemId = system.Id, TypeId = type.Id, Status = ConnectedSystemObjectStatus.Normal,
                ExternalIdAttributeId = Attr(type, "ExternalId").Id,
                MetaverseObject = person, JoinType = joinType ?? ConnectedSystemObjectJoinType.NotJoined, DateJoined = person != null ? DateTime.UtcNow : null,
                JoinSyncRuleId = joinRule?.Id, JoinSyncRuleName = joinRule?.Name
            };
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), Attribute = Attr(type, "ExternalId"), GuidValue = Guid.NewGuid() });
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), Attribute = Attr(type, "DisplayName"), StringValue = name });
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), Attribute = Attr(type, "EmployeeId"), StringValue = employeeId });
            return cso;
        }

        var joining = new List<Guid>();
        var badgeAccounts = new List<Guid>();
        var csos = new List<ConnectedSystemObject>();
        var coverages = new List<ExportRuleCoverage>();
        for (var n = 1; n <= PeopleCount; n++)
        {
            var employeeId = $"EMP{n:000}";
            var name = $"Person {n}";
            var person = new MetaverseObject { Id = Guid.NewGuid(), Type = mvType, Origin = MetaverseObjectOrigin.Projected };
            person.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(), Attribute = mvDisplayName, StringValue = name, ContributedBySystemId = hr.Id, ContributedBySyncRuleId = hrImport.Id
            });
            person.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(), Attribute = mvEmployeeId, StringValue = employeeId, ContributedBySystemId = hr.Id, ContributedBySyncRuleId = hrImport.Id
            });
            seed.MetaverseObjects.Add(person);

            csos.Add(NewCso(hr, hrType, name, employeeId, person, ConnectedSystemObjectJoinType.Projected, hrImport));

            // The Badge account exists, joined, holding the value the add-on rule wrote, and both rules cover it.
            var holder = NewCso(badge, badgeType, name, employeeId, person, ConnectedSystemObjectJoinType.Provisioned, badgeBase);
            csos.Add(holder);
            badgeAccounts.Add(holder.Id);
            coverages.Add(new ExportRuleCoverage { ConnectedSystemObjectId = holder.Id, SyncRuleId = badgeBase.Id, Recorded = DateTime.UtcNow });
            coverages.Add(new ExportRuleCoverage { ConnectedSystemObjectId = holder.Id, SyncRuleId = badgeAddOn.Id, Recorded = DateTime.UtcNow });

            // The directory account that joins them in the walk.
            var account = NewCso(directory, directoryType, $"Edited {n}", employeeId, null);
            csos.Add(account);
            joining.Add(account.Id);
        }
        csos.Add(NewCso(directory, directoryType, "Edited stranger", "EMP999", null));

        seed.ConnectedSystemObjects.AddRange(csos);
        await seed.SaveChangesAsync();
        seed.ExportRuleCoverages.AddRange(coverages);
        await seed.SaveChangesAsync();

        return new Topology(directory.Id, badge.Id, joining, badgeAccounts);
    }
}
