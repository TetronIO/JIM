// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Text;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Application.Services;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.ExampleData;
using JIM.Models.Logic;
using JIM.Models.Scheduling;
using JIM.Models.Search;
using JIM.Models.Security;
using JIM.Models.Staging;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Tests for <see cref="ConfigurationSnapshotService"/>: snapshot scope (what is and is not captured), secret redaction
/// (no secret material is ever serialised), and keyed-hash determinism and change detection.
/// </summary>
[TestFixture]
public class ConfigurationSnapshotServiceTests
{
    private Mock<IRepository> _repository = null!;
    private JimApplication _jim = null!;
    private ConfigurationSnapshotService _service = null!;
    private RoundTripCredentialProtection _protection = null!;
    private static readonly byte[] HashKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _protection = new RoundTripCredentialProtection();
        _repository = new Mock<IRepository>();
        _repository.Setup(r => r.ConfigurationTests).Returns(TestUtilities.CreateEmptyConfigurationTestRepository());
        _jim = new JimApplication(_repository.Object) { CredentialProtection = _protection };
        _service = _jim.ConfigurationSnapshots;
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    // -- Predefined Search scope ---------------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_PredefinedSearchWithoutADefaultSort_RecordsNothingAboutOne()
    {
        // A snapshot taken before searches had a default sort must not read as changed.
        var search = new PredefinedSearch { Id = 1, Name = "All Users", Uri = "users", DefaultSortDescending = true };

        var snapshot = _service.CreateSnapshot(search, HashKey);

        Assert.That(snapshot.Root.Children!.Select(c => c.Key), Has.None.StartsWith("defaultSort"));
    }

    [Test]
    public void CreateSnapshot_PredefinedSearchSortedByAttribute_RecordsTheReferenceAndDirection()
    {
        var search = new PredefinedSearch
        {
            Id = 1,
            Name = "Have Left",
            Uri = "have-left",
            DefaultSortAttributeId = 12,
            DefaultSortAttribute = new MetaverseAttribute { Id = 12, Name = "Employee End Date" },
            DefaultSortDescending = true
        };

        var snapshot = _service.CreateSnapshot(search, HashKey);

        var attribute = Child(snapshot.Root, "defaultSortAttributeId")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attribute.Value, Is.EqualTo("12"));
            Assert.That(attribute.DisplayValue, Is.EqualTo("Employee End Date"));
            Assert.That(Child(snapshot.Root, "defaultSortDescending")!.Value, Is.EqualTo("true"));
            Assert.That(Child(snapshot.Root, "defaultSortProperty"), Is.Null);
        }
    }

    [Test]
    public void CreateSnapshot_PredefinedSearchSortedByCreated_RecordsTheDateAndDirection()
    {
        var search = new PredefinedSearch { Id = 1, Name = "All Users", Uri = "users", DefaultSortProperty = MetaverseObjectProperty.Created };

        var snapshot = _service.CreateSnapshot(search, HashKey);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(snapshot.Root, "defaultSortProperty")!.Value, Is.EqualTo("Created"));
            Assert.That(Child(snapshot.Root, "defaultSortDescending")!.Value, Is.EqualTo("false"));
            Assert.That(Child(snapshot.Root, "defaultSortAttributeId"), Is.Null);
        }
    }

    // -- Predefined Search criteria ------------------------------------------------------------------------------------

    private static PredefinedSearch SearchWithCriterion(PredefinedSearchCriteria criterion)
    {
        var search = new PredefinedSearch { Id = 1, Name = "All Users", Uri = "users" };
        var group = new PredefinedSearchCriteriaGroup { Id = 2, Type = SearchGroupType.All };
        group.Criteria.Add(criterion);
        search.CriteriaGroups.Add(group);
        return search;
    }

    [Test]
    public void CreateSnapshot_PredefinedSearchAttributeCriterion_SerialisesAsItAlwaysHas()
    {
        // A snapshot that changed shape would make every stored version of a search read as changed.
        var search = SearchWithCriterion(new PredefinedSearchCriteria
        {
            Id = 3,
            MetaverseAttributeId = 12,
            MetaverseAttribute = new MetaverseAttribute { Id = 12, Name = "Employee End Date", Type = AttributeDataType.DateTime },
            ComparisonType = SearchComparisonType.LessThan,
            DateTimeValue = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        var json = ConfigurationSnapshotService.Serialise(_service.CreateSnapshot(search, HashKey));

        Assert.That(json, Is.EqualTo("""
            {"schemaVersion":1,"objectType":"PredefinedSearch","objectId":1,"objectName":"All Users","root":{"key":"predefinedSearch","label":"Predefined Search","nodeType":"Object","isSecret":false,"children":[{"key":"name","label":"Name","nodeType":"Scalar","value":"All Users","isSecret":false},{"key":"uri","label":"URI","nodeType":"Scalar","value":"users","isSecret":false},{"key":"builtIn","label":"Built-in","nodeType":"Scalar","value":"false","isSecret":false},{"key":"enabled","label":"Enabled","nodeType":"Scalar","value":"true","isSecret":false},{"key":"isDefaultForMetaverseObjectType","label":"Default for Metaverse Object Type","nodeType":"Scalar","value":"false","isSecret":false},{"key":"resultAttributes","label":"Result Attributes","nodeType":"Collection","isSecret":false,"children":[]},{"key":"criteriaGroups","label":"Criteria","nodeType":"Collection","isSecret":false,"children":[{"key":"group","label":"Group","nodeType":"Object","isSecret":false,"itemId":2,"children":[{"key":"type","label":"Match","nodeType":"Scalar","value":"All","displayValue":"All","isSecret":false},{"key":"position","label":"Position","nodeType":"Scalar","value":"0","isSecret":false},{"key":"criteria","label":"Criteria","nodeType":"Collection","isSecret":false,"children":[{"key":"criterion","label":"Criterion","nodeType":"Object","isSecret":false,"itemId":3,"children":[{"key":"metaverseAttributeId","label":"Metaverse Attribute","nodeType":"Scalar","value":"12","displayValue":"Employee End Date","isSecret":false},{"key":"comparisonType","label":"Comparison","nodeType":"Scalar","value":"LessThan","displayValue":"Less Than","isSecret":false},{"key":"dateTimeValue","label":"Value","nodeType":"Scalar","value":"2026-01-01T00:00:00.0000000Z","isSecret":false},{"key":"caseSensitive","label":"Case sensitive","nodeType":"Scalar","value":"true","isSecret":false}]}]},{"key":"criteriaGroups","label":"Criteria","nodeType":"Collection","isSecret":false,"children":[]}]}]}]}}
            """));
    }

    [Test]
    public void CreateSnapshot_PredefinedSearchObjectDateCriterion_NamesTheDateInPlaceOfTheAttribute()
    {
        var search = SearchWithCriterion(new PredefinedSearchCriteria
        {
            Id = 3,
            ObjectProperty = MetaverseObjectProperty.LastUpdated,
            ComparisonType = SearchComparisonType.HasNoValue
        });

        var snapshot = _service.CreateSnapshot(search, HashKey);

        var group = Child(snapshot.Root, "criteriaGroups")!.Children!.Single();
        var criterion = Child(group, "criteria")!.Children!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(criterion, "objectProperty")?.Value, Is.EqualTo("LastUpdated"));
            Assert.That(Child(criterion, "metaverseAttributeId"), Is.Null);
        }
    }

    // -- Synchronisation Rule scope ------------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_SyncRule_CapturesScalarsAndChildCollectionsWithStableItemIds()
    {
        var mapping = new SyncRuleMapping { Id = 100, TargetMetaverseAttributeId = 5 };
        mapping.Sources.Add(new SyncRuleMappingSource { Id = 200, Order = 0, ConnectedSystemAttributeId = 9 });

        var rule = new SyncRule
        {
            Id = 42,
            Name = "HR Inbound",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystemId = 3,
            ConnectedSystemObjectTypeId = 7,
            MetaverseObjectTypeId = 1
        };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        Assert.That(snapshot.ObjectType, Is.EqualTo(ConfigurationSnapshotService.SyncRuleObjectType));
        Assert.That(snapshot.ObjectId, Is.EqualTo(42));
        Assert.That(snapshot.ObjectName, Is.EqualTo("HR Inbound"));
        Assert.That(snapshot.Root.NodeType, Is.EqualTo(ConfigurationSnapshotNodeType.Object));

        Assert.That(Child(snapshot.Root, "name")!.Value, Is.EqualTo("HR Inbound"));
        Assert.That(Child(snapshot.Root, "direction")!.Value, Is.EqualTo("Import"));
        Assert.That(Child(snapshot.Root, "enabled")!.Value, Is.EqualTo("true"));
        Assert.That(Child(snapshot.Root, "connectedSystemId")!.Value, Is.EqualTo("3"));

        var flows = Child(snapshot.Root, "attributeFlowRules")!;
        Assert.That(flows.NodeType, Is.EqualTo(ConfigurationSnapshotNodeType.Collection));
        Assert.That(flows.Children, Has.Count.EqualTo(1));

        var flow = flows.Children![0];
        Assert.That(flow.ItemId, Is.EqualTo(100), "Collection items must carry the stable DB id for diff matching.");
        Assert.That(Child(flow, "targetMetaverseAttributeId")!.Value, Is.EqualTo("5"));

        var sources = Child(flow, "sources")!;
        Assert.That(sources.Children, Has.Count.EqualTo(1));
        Assert.That(sources.Children![0].ItemId, Is.EqualTo(200));
        Assert.That(Child(sources.Children[0], "connectedSystemAttributeId")!.Value, Is.EqualTo("9"));
    }

    [Test]
    public void CreateSnapshot_SyncRule_WithDescription_CapturesDescription()
    {
        // The description is administrator-facing configuration, so it must be snapshotted; without it a
        // description edit would diff as "no change".
        var rule = new SyncRule
        {
            Id = 42,
            Name = "HR Inbound",
            Description = "Flows joiner data from HR into the Metaverse.",
            Direction = SyncRuleDirection.Import
        };

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var description = Child(snapshot.Root, "description");
        Assert.That(description, Is.Not.Null, "the Synchronisation Rule description must be snapshotted");
        Assert.That(description!.Value, Is.EqualTo("Flows joiner data from HR into the Metaverse."));
        Assert.That(description.Label, Is.EqualTo("Description"));
    }

    [Test]
    public void CreateSnapshot_SyncRule_WithoutDescription_OmitsDescriptionNode()
    {
        // Matching Add()'s skip-empty behaviour: an unset description records nothing rather than an empty node.
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        Assert.That(Child(snapshot.Root, "description"), Is.Null);
    }

    [Test]
    public void CreateSnapshot_SyncRule_CapturesMappingPriorityAndNullIsValue()
    {
        // Priority and "Null is a value" determine which contributor wins a multi-source Metaverse attribute, so they
        // are configuration and must be snapshotted; without them a priority reorder diffs as "no change".
        var mapping = new SyncRuleMapping { Id = 100, TargetMetaverseAttributeId = 5, Priority = 2, NullIsValue = true };
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        Assert.That(Child(flow, "priority")!.Value, Is.EqualTo("2"));
        Assert.That(Child(flow, "nullIsValue")!.Value, Is.EqualTo("true"));
    }

    [Test]
    public void CreateSnapshot_SyncRule_CapturesMappingInitialExportOnly()
    {
        // Initial Export Only (#223) changes whether an attribute keeps being exported after provisioning, so it
        // is configuration and must be snapshotted; without it a toggle would diff as "no change".
        var mapping = new SyncRuleMapping { Id = 100, TargetConnectedSystemAttributeId = 7, InitialExportOnly = true };
        var rule = new SyncRule { Id = 42, Name = "Directory Outbound", Direction = SyncRuleDirection.Export };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        Assert.That(Child(flow, "initialExportOnly")!.Value, Is.EqualTo("true"));
        Assert.That(Child(flow, "initialExportOnly")!.Label, Is.EqualTo("Initial Export Only"));
    }

    [Test]
    public void CreateSnapshot_SyncRule_CapturesExpressionMappingKeepUnique()
    {
        // Keep unique (#2023) decides whether a value built from a generated value is corrected with it, so a toggle
        // must appear in the configuration change history.
        var mapping = new SyncRuleMapping { Id = 100, TargetMetaverseAttributeId = 5, KeepUnique = false };
        mapping.Sources.Add(new SyncRuleMappingSource { Order = 0, Expression = "mv[\"Account Name\"] + \"@panoply.local\"" });
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        Assert.That(Child(flow, "keepUnique")!.Value, Is.EqualTo("false"));
        Assert.That(Child(flow, "keepUnique")!.Label, Is.EqualTo("Keep unique"));
    }

    [Test]
    public void CreateSnapshot_SyncRule_OmitsKeepUniqueWhereItCannotApply()
    {
        // A direct flow can never build a value from a generated value, so the switch is not recorded for it.
        var mapping = new SyncRuleMapping { Id = 100, TargetMetaverseAttributeId = 5 };
        mapping.Sources.Add(new SyncRuleMappingSource { Order = 0, ConnectedSystemAttributeId = 9 });
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        Assert.That(Child(flow, "keepUnique"), Is.Null);
    }

    [Test]
    public void CreateSnapshot_SyncRule_CapturesOutboundOutOfScopeAction()
    {
        var rule = new SyncRule
        {
            Id = 43,
            Name = "AD Manager Attributes",
            Direction = SyncRuleDirection.Export,
            OutboundOutOfScopeAction = OutboundOutOfScopeAction.LeaveValues
        };

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        Assert.That(Child(snapshot.Root, "outboundOutOfScopeAction")!.Value, Is.EqualTo(nameof(OutboundOutOfScopeAction.LeaveValues)));
    }

    [Test]
    public void CreateSnapshot_SyncRule_CapturesRuleDisabledReason()
    {
        // A rule disabled by the schema refresh decision (#1485) records why; the reason is configuration and
        // must appear in the change history beside the Enabled toggle it explains.
        var rule = new SyncRule
        {
            Id = 42,
            Name = "Directory Computers Inbound",
            Direction = SyncRuleDirection.Import,
            Enabled = false,
            DisabledReason = "Object Type 'computer' is no longer reported by the Connected System."
        };

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        Assert.That(Child(snapshot.Root, "disabledReason")!.Value, Does.Contain("computer"));
    }

    [Test]
    public void CreateSnapshot_SyncRule_CapturesMappingEnabledAndDisabledReason()
    {
        // A disabled mapping (#1485) stops flowing entirely, so the toggle and the recorded reason are
        // configuration and must be snapshotted; without them a disable would diff as "no change".
        var mapping = new SyncRuleMapping
        {
            Id = 100,
            TargetMetaverseAttributeId = 5,
            Enabled = false,
            DisabledReason = "Attribute 'faxNumber' is no longer reported by the Connected System (schema refresh, 21 Aug 2026)."
        };
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(flow, "enabled")!.Value, Is.EqualTo("false"));
            Assert.That(Child(flow, "enabled")!.Label, Is.EqualTo("Enabled"));
            Assert.That(Child(flow, "disabledReason")!.Value, Does.Contain("faxNumber"));
        }
    }

    // -- Unique Value Generation (#242) --------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_SyncRule_WithGeneratedMapping_CapturesGenerationNodeWithEveryKeyAndLabel()
    {
        var connectedSystem = new ConnectedSystem { Id = 8, Name = "Payroll" };
        var mapping = new SyncRuleMapping
        {
            Id = 100,
            TargetMetaverseAttributeId = 5,
            Generation = new SyncRuleMappingGeneration
            {
                Id = 900,
                TokenKind = GeneratedValueTokenKind.Sequence,
                SuffixStyle = GeneratedValueSuffixStyle.Letter,
                SuffixStart = 2,
                SequenceStart = 1000,
                SequenceIncrement = 5,
                FixedWidth = 6,
                OnWidthExceeded = GeneratedValueWidthOverflowBehaviour.AllowLonger,
                RandomFormat = GeneratedValueRandomFormat.Hex,
                RandomLength = 12,
                Separator = "-",
                AttemptLimit = 50,
                NeverReuse = false,
                CollisionRemediation = false
            }
        };
        mapping.Generation.Exclusions.Add(new SyncRuleMappingGenerationExclusion
        {
            ConnectedSystemId = 8,
            ConnectedSystem = connectedSystem
        });

        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        var generation = Child(flow, "generation")!;
        Assert.That(generation.Label, Is.EqualTo("Generated value"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(generation, "tokenKind")!.Value, Is.EqualTo("Sequence"));
            Assert.That(Child(generation, "tokenKind")!.Label, Is.EqualTo("Uniqueness token"));
            Assert.That(Child(generation, "suffixStyle")!.Value, Is.EqualTo("Letter"));
            Assert.That(Child(generation, "suffixStyle")!.Label, Is.EqualTo("Suffix style"));
            Assert.That(Child(generation, "suffixStart")!.Value, Is.EqualTo("2"));
            Assert.That(Child(generation, "suffixStart")!.Label, Is.EqualTo("Suffix start"));
            Assert.That(Child(generation, "sequenceStart")!.Value, Is.EqualTo("1000"));
            Assert.That(Child(generation, "sequenceStart")!.Label, Is.EqualTo("Sequence start"));
            Assert.That(Child(generation, "sequenceIncrement")!.Value, Is.EqualTo("5"));
            Assert.That(Child(generation, "sequenceIncrement")!.Label, Is.EqualTo("Sequence increment"));
            Assert.That(Child(generation, "fixedWidth")!.Value, Is.EqualTo("6"));
            Assert.That(Child(generation, "fixedWidth")!.Label, Is.EqualTo("Fixed width"));
            Assert.That(Child(generation, "onWidthExceeded")!.Value, Is.EqualTo("AllowLonger"));
            Assert.That(Child(generation, "onWidthExceeded")!.Label, Is.EqualTo("When the width is exceeded"));
            Assert.That(Child(generation, "randomFormat")!.Value, Is.EqualTo("Hex"));
            Assert.That(Child(generation, "randomFormat")!.Label, Is.EqualTo("Random format"));
            Assert.That(Child(generation, "randomLength")!.Value, Is.EqualTo("12"));
            Assert.That(Child(generation, "randomLength")!.Label, Is.EqualTo("Random length"));
            Assert.That(Child(generation, "separator")!.Value, Is.EqualTo("-"));
            Assert.That(Child(generation, "separator")!.Label, Is.EqualTo("Separator"));
            Assert.That(Child(generation, "attemptLimit")!.Value, Is.EqualTo("50"));
            Assert.That(Child(generation, "attemptLimit")!.Label, Is.EqualTo("Attempt limit"));
            Assert.That(Child(generation, "neverReuse")!.Value, Is.EqualTo("false"));
            Assert.That(Child(generation, "neverReuse")!.Label, Is.EqualTo("Never reuse a value"));
            Assert.That(Child(generation, "collisionRemediation")!.Value, Is.EqualTo("false"));
            Assert.That(Child(generation, "collisionRemediation")!.Label, Is.EqualTo("Collision Remediation"));
        }

        var exclusions = Child(generation, "exclusions")!;
        Assert.That(exclusions.NodeType, Is.EqualTo(ConfigurationSnapshotNodeType.Collection));
        Assert.That(exclusions.Label, Is.EqualTo("Excluded Connected Systems"));
        Assert.That(exclusions.Children, Has.Count.EqualTo(1));

        var exclusion = exclusions.Children![0];
        Assert.That(exclusion.ItemId, Is.EqualTo(8), "exclusions are keyed by the Connected System id");
        var connectedSystemIdNode = Child(exclusion, "connectedSystemId")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(connectedSystemIdNode.Value, Is.EqualTo("8"));
            Assert.That(connectedSystemIdNode.DisplayValue, Is.EqualTo("Payroll"));
            Assert.That(connectedSystemIdNode.Label, Is.EqualTo("Connected System"));
        }
    }

    // An exclusion normally arrives carrying only its Connected System's id: neither the rule an edit surface saves nor
    // GetSyncRuleAsync loads the navigation, so the name has to be looked up for the change history to show it (#1947).
    [Test]
    public async Task CreateSnapshotAsync_SyncRule_ExclusionWithoutItsConnectedSystemLoaded_RecordsTheConnectedSystemNameAsync()
    {
        UseConnectedSystemNames(new Dictionary<int, string> { [8] = "Payroll", [9] = "Active Directory" });

        var snapshot = await _service.CreateSnapshotAsync(RuleWithGeneratedMapping(excludedConnectedSystemIds: 8), HashKey);

        var node = ExcludedConnectedSystemNode(snapshot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Value, Is.EqualTo("8"), "the id stays the value that is diffed");
            Assert.That(node.DisplayValue, Is.EqualTo("Payroll"));
        }
    }

    [Test]
    public async Task CreateSnapshotAsync_SyncRule_ExclusionOfAConnectedSystemThatNoLongerExists_RecordsItsIdAsync()
    {
        UseConnectedSystemNames(new Dictionary<int, string> { [9] = "Active Directory" });

        var snapshot = await _service.CreateSnapshotAsync(RuleWithGeneratedMapping(excludedConnectedSystemIds: 8), HashKey);

        var node = ExcludedConnectedSystemNode(snapshot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Value, Is.EqualTo("8"));
            Assert.That(node.DisplayValue, Is.Null, "with no name to show, the change history shows the id");
        }
    }

    [Test]
    public async Task CreateSnapshotAsync_SyncRule_WithNoExclusions_DoesNotLookUpConnectedSystemNamesAsync()
    {
        var connectedSystems = UseConnectedSystemNames(new Dictionary<int, string> { [8] = "Payroll" });

        await _service.CreateSnapshotAsync(RuleWithGeneratedMapping(), HashKey);

        connectedSystems.Verify(r => r.GetConnectedSystemNamesAsync(), Times.Never);
    }

    private Mock<IConnectedSystemRepository> UseConnectedSystemNames(Dictionary<int, string> names)
    {
        var connectedSystems = new Mock<IConnectedSystemRepository>();
        connectedSystems.Setup(r => r.GetConnectedSystemNamesAsync()).ReturnsAsync(names);
        _repository.Setup(r => r.ConnectedSystems).Returns(connectedSystems.Object);
        return connectedSystems;
    }

    [Test]
    public void CreateSnapshot_SyncRule_ExpressionCriterion_CapturesItsExpressionAndCompareAsType()
    {
        var rule = RuleWithCriterion(new SyncRuleScopingCriteria
        {
            Id = 7, Expression = "Lower(Trim(cs[\"department\"]))", CompareAs = AttributeDataType.Text,
            ComparisonType = JIM.Models.Search.SearchComparisonType.StartsWith, StringValue = "fin"
        });

        var criterion = SnapshotCriterion(_service.CreateSnapshot(rule, HashKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(criterion, "expression")?.Value, Is.EqualTo("Lower(Trim(cs[\"department\"]))"));
            Assert.That(Child(criterion, "compareAs")?.Value, Is.EqualTo(nameof(AttributeDataType.Text)));
        }
    }

    [Test]
    public void CreateSnapshot_SyncRule_RelativeDateCriterion_CapturesItsRelativeValue()
    {
        // A relative-date criterion's meaning is its relative value; a snapshot without it would show no change when
        // "within 30 days" becomes "within 90 days".
        var rule = RuleWithCriterion(new SyncRuleScopingCriteria
        {
            Id = 7, MetaverseAttributeId = 3, ComparisonType = JIM.Models.Search.SearchComparisonType.GreaterThan,
            ValueMode = DateCriteriaValueMode.Relative, RelativeCount = 30, RelativeUnit = RelativeDateUnit.Days,
            RelativeDirection = RelativeDateDirection.Ago
        });

        var criterion = SnapshotCriterion(_service.CreateSnapshot(rule, HashKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(criterion, "valueMode")?.Value, Is.EqualTo(nameof(DateCriteriaValueMode.Relative)));
            Assert.That(Child(criterion, "relativeCount")?.Value, Is.EqualTo("30"));
            Assert.That(Child(criterion, "relativeUnit")?.Value, Is.EqualTo(nameof(RelativeDateUnit.Days)));
            Assert.That(Child(criterion, "relativeDirection")?.Value, Is.EqualTo(nameof(RelativeDateDirection.Ago)));
        }
    }

    [Test]
    public void CreateSnapshot_SyncRule_AbsoluteCriterion_RecordsNoValueMode()
    {
        // Snapshots taken before the value mode was captured hold no such key; an absolute criterion must not differ.
        var rule = RuleWithCriterion(new SyncRuleScopingCriteria
        {
            Id = 7, MetaverseAttributeId = 3, ComparisonType = SearchComparisonType.Equals, StringValue = "x"
        });

        Assert.That(Child(SnapshotCriterion(_service.CreateSnapshot(rule, HashKey)), "valueMode"), Is.Null);
    }

    private static SyncRule RuleWithCriterion(SyncRuleScopingCriteria criterion)
    {
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup { Id = 5, Criteria = [criterion] });
        return rule;
    }

    private static ConfigurationSnapshotNode SnapshotCriterion(ConfigurationSnapshot snapshot) =>
        Child(Child(snapshot.Root, "objectScopingCriteriaGroups")!.Children![0], "criteria")!.Children!.Single();

    private static SyncRule RuleWithGeneratedMapping(params int[] excludedConnectedSystemIds)
    {
        var mapping = new SyncRuleMapping
        {
            Id = 100,
            TargetMetaverseAttributeId = 5,
            Generation = new SyncRuleMappingGeneration { Id = 900, TokenKind = GeneratedValueTokenKind.Random }
        };
        foreach (var id in excludedConnectedSystemIds)
            mapping.Generation.Exclusions.Add(new SyncRuleMappingGenerationExclusion { ConnectedSystemId = id });

        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);
        return rule;
    }

    private static ConfigurationSnapshotNode ExcludedConnectedSystemNode(ConfigurationSnapshot snapshot)
    {
        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        var exclusion = Child(Child(flow, "generation")!, "exclusions")!.Children!.Single();
        return Child(exclusion, "connectedSystemId")!;
    }

    [Test]
    public void CreateSnapshot_SyncRule_WithoutGeneration_OmitsGenerationNode()
    {
        var mapping = new SyncRuleMapping { Id = 100, TargetMetaverseAttributeId = 5 };
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        Assert.That(Child(flow, "generation"), Is.Null);
    }

    [Test]
    public void CreateSnapshot_SyncRule_WithGeneratedMapping_UnsetFixedWidthAndRandomLength_OmitsThem()
    {
        // FixedWidth and RandomLength are optional (only-if-taken and GUID-format random tokens leave them null);
        // Add()'s skip-on-null-or-empty behaviour must apply to them exactly as it does to every other optional field.
        var mapping = new SyncRuleMapping
        {
            Id = 100,
            TargetMetaverseAttributeId = 5,
            Generation = new SyncRuleMappingGeneration { Id = 900 }
        };
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var generation = Child(Child(snapshot.Root, "attributeFlowRules")!.Children![0], "generation")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(generation, "fixedWidth"), Is.Null);
            Assert.That(Child(generation, "randomLength"), Is.Null);
        }
    }

    /// <summary>
    /// A Synchronisation Rule now carries a secret: the one password an administrator chose for every account it
    /// provisions (#1273). Change history has to record that it changed, and only that; the ciphertext must not
    /// reach the snapshot, and neither must the password behind it.
    /// </summary>
    [Test]
    public void CreateSnapshot_SyncRule_HashesTheStaticInitialPasswordRatherThanRecordingIt()
    {
        const string password = "Brown-Chicken-Ladder-47";
        var rule = new SyncRule
        {
            Id = 42,
            Name = "Directory Outbound",
            Direction = SyncRuleDirection.Export,
            InitialPassword = new SyncRuleInitialPassword
            {
                Id = 9,
                Enabled = true,
                Source = InitialPasswordSource.Static,
                StaticPasswordEncryptedValue = _protection.Protect(password)
            }
        };

        var snapshot = _service.CreateSnapshot(rule, HashKey);
        var json = ConfigurationSnapshotService.Serialise(snapshot);

        var node = Child(Child(snapshot.Root, "initialPassword")!, "staticPassword")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.IsSecret, Is.True, "a password must be recorded as a secret, never as a value");
            Assert.That(node.Value, Is.Not.Empty);
            Assert.That(json, Does.Not.Contain(password), "the password itself must never reach a snapshot");
            Assert.That(json, Does.Not.Contain(rule.InitialPassword.StaticPasswordEncryptedValue!),
                "nor may the stored ciphertext, which is the password to anyone holding the encryption key");
        }
    }

    [Test]
    public void CreateSnapshot_SyncRule_WithADifferentStaticInitialPassword_ProducesADifferentHash()
    {
        // The whole point of hashing it: an auditor has to be able to see that the shared password changed, and
        // when, without the history carrying the password.
        static SyncRule RuleWith(string? encrypted) => new()
        {
            Id = 42,
            Name = "Directory Outbound",
            Direction = SyncRuleDirection.Export,
            InitialPassword = new SyncRuleInitialPassword { Id = 9, Enabled = true, Source = InitialPasswordSource.Static, StaticPasswordEncryptedValue = encrypted }
        };

        var first = _service.CreateSnapshot(RuleWith(_protection.Protect("Brown-Chicken-Ladder-47")), HashKey);
        var second = _service.CreateSnapshot(RuleWith(_protection.Protect("Green-Otter-Bicycle-12")), HashKey);
        var none = _service.CreateSnapshot(RuleWith(null), HashKey);

        var firstHash = Child(Child(first.Root, "initialPassword")!, "staticPassword")!.Value;
        var secondHash = Child(Child(second.Root, "initialPassword")!, "staticPassword")!.Value;
        var noneHash = Child(Child(none.Root, "initialPassword")!, "staticPassword")!.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondHash, Is.Not.EqualTo(firstHash));
            Assert.That(noneHash, Is.Empty, "no password set is its own state, and diffs against one that is");
        }
    }

    [Test]
    public void CreateSnapshot_SyncRule_OmitsSentinelPriority()
    {
        // int.MaxValue is the "sole contributor / no explicit priority" sentinel, not a real priority; rendering it
        // would show a meaningless 2147483647 in the field history.
        var mapping = new SyncRuleMapping { Id = 100, TargetMetaverseAttributeId = 5 };
        var rule = new SyncRule { Id = 42, Name = "HR Inbound", Direction = SyncRuleDirection.Import };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        Assert.That(Child(flow, "priority"), Is.Null, "the sentinel priority must not be snapshotted");
        Assert.That(Child(flow, "nullIsValue")!.Value, Is.EqualTo("false"));
    }

    [Test]
    public void CreateSnapshot_SyncRule_EnrichesForeignKeysAndEnumsWithDisplayValues()
    {
        var mapping = new SyncRuleMapping
        {
            Id = 100,
            TargetMetaverseAttributeId = 5,
            TargetMetaverseAttribute = new MetaverseAttribute { Id = 5, Name = "Display Name" },
            InboundValueProcessing = InboundValueProcessing.TreatWhitespaceAsNoValue
        };

        var rule = new SyncRule
        {
            Id = 42,
            Name = "HR Inbound",
            Direction = SyncRuleDirection.Import,
            ConnectedSystemId = 3,
            ConnectedSystem = new ConnectedSystem { Id = 3, Name = "AD" },
            ConnectedSystemObjectTypeId = 7,
            MetaverseObjectTypeId = 1
        };
        rule.AttributeFlowRules.Add(mapping);

        var snapshot = _service.CreateSnapshot(rule, HashKey);

        // Foreign keys keep the raw id for stable diffing, with the resolved name as the human-friendly display value.
        var connectedSystem = Child(snapshot.Root, "connectedSystemId")!;
        Assert.That(connectedSystem.Value, Is.EqualTo("3"), "the raw FK id is kept for diffing");
        Assert.That(connectedSystem.DisplayValue, Is.EqualTo("AD"));

        var flow = Child(snapshot.Root, "attributeFlowRules")!.Children![0];
        var targetAttribute = Child(flow, "targetMetaverseAttributeId")!;
        Assert.That(targetAttribute.Value, Is.EqualTo("5"));
        Assert.That(targetAttribute.DisplayValue, Is.EqualTo("Display Name"));

        // Enums keep the raw name for diffing, with the name spaced into words for display.
        var processing = Child(flow, "inboundValueProcessing")!;
        Assert.That(processing.Value, Is.EqualTo("TreatWhitespaceAsNoValue"));
        Assert.That(processing.DisplayValue, Is.EqualTo("Treat Whitespace As No Value"));

        // A reference with no loaded navigation falls back to id-only (no display value), never crashes.
        var objectType = Child(snapshot.Root, "connectedSystemObjectTypeId")!;
        Assert.That(objectType.Value, Is.EqualTo("7"));
        Assert.That(objectType.DisplayValue, Is.Null);
    }

    [Test]
    public void CreateSnapshot_SyncRule_DoesNotSerialiseBacklinksOrParentNavigation()
    {
        var rule = new SyncRule
        {
            Id = 1,
            Name = "Rule",
            Direction = SyncRuleDirection.Export,
            ConnectedSystemId = 2,
            // Activities backlink is left as the EF default (null!) on purpose; it must never be walked.
            ConnectedSystem = new ConnectedSystem { Id = 2, Name = "AD" }
        };

        var json = ConfigurationSnapshotService.Serialise(_service.CreateSnapshot(rule, HashKey));

        // The parent ConnectedSystem navigation and the Activities backlink are excluded by design; capture is by FK id.
        Assert.That(json, Does.Not.Contain("\"activities\""));
        Assert.That(json, Does.Not.Contain("\"connectedSystem\":{"));
        // The FK id is captured.
        Assert.That(json, Does.Contain("\"connectedSystemId\""));
    }

    // -- Connected System redaction ------------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_ConnectedSystem_CapturesObjectTypeMatchingRules()
    {
        // Simple Mode Object Matching Rules attach to a Connected System Object Type; they are the system's matching
        // configuration and must be snapshotted, or a rule change diffs as "no change".
        var connectedSystem = new ConnectedSystem
        {
            Id = 3,
            Name = "AD",
            ConnectorDefinitionId = 4,
            ObjectTypes =
            [
                new ConnectedSystemObjectType
                {
                    Id = 7, Name = "user", Selected = true,
                    ObjectMatchingRules = [new ObjectMatchingRule { Id = 9, Order = 1, TargetMetaverseAttributeId = 5 }]
                }
            ]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var objectType = Child(snapshot.Root, "objectTypes")!.Children![0];
        var matchingRules = Child(objectType, "objectMatchingRules");
        Assert.That(matchingRules, Is.Not.Null, "the object type's matching rules must be part of the system's configuration snapshot");
        Assert.That(matchingRules!.Children, Has.Count.EqualTo(1));
        Assert.That(matchingRules.Children![0].ItemId, Is.EqualTo(9), "collection items must carry the stable DB id for diff matching");
        Assert.That(Child(matchingRules.Children[0], "targetMetaverseAttributeId")!.Value, Is.EqualTo("5"));
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_CapturesUnresolvedReferenceHandling()
    {
        // Unresolved Reference Handling is a per-Connected System behavioural setting (Error/Warn/Ignore); a change to
        // it must be attributable via the configuration change history, so it must be part of the snapshot.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3, Name = "AD", ConnectorDefinitionId = 4,
            UnresolvedReferenceHandling = UnresolvedReferenceHandling.Warn
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        Assert.That(Child(snapshot.Root, "unresolvedReferenceHandling")!.Value, Is.EqualTo("Warn"));
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_CapturesFullImportRunProfileSettings()
    {
        // Allow Object Type Changes (#2049), Verification Mode and the deletion-detection limits (#1618) all change
        // what a Full Import does, so switching any of them has to be attributable in the change history.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3, Name = "AD", ConnectorDefinitionId = 4,
            RunProfiles =
            [
                new ConnectedSystemRunProfile
                {
                    Id = 50, Name = "Full Import (Object Type changes)", RunType = ConnectedSystemRunType.FullImport,
                    AllowObjectTypeChanges = true,
                    VerifyImportContentHashes = true,
                    MaxDetectedDeletions = 500,
                    MaxDetectedDeletionsPercent = 0
                }
            ]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var runProfile = Child(snapshot.Root, "runProfiles")!.Children!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(runProfile, "allowObjectTypeChanges")?.Value, Is.EqualTo("true"));
            Assert.That(Child(runProfile, "verifyImportContentHashes")?.Value, Is.EqualTo("true"));
            Assert.That(Child(runProfile, "maxDetectedDeletions")?.Value, Is.EqualTo("500"));
            Assert.That(Child(runProfile, "maxDetectedDeletionsPercent")?.Value, Is.EqualTo("0"),
                "a limit of zero is a real limit and must be recorded, not skipped as empty");
        }
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_CapturesExportRunProfileLimits()
    {
        var connectedSystem = new ConnectedSystem
        {
            Id = 3, Name = "AD", ConnectorDefinitionId = 4,
            RunProfiles =
            [
                new ConnectedSystemRunProfile
                {
                    Id = 51, Name = "Export", RunType = ConnectedSystemRunType.Export,
                    MaxCreates = 5,
                    MaxUpdates = 0,
                    MaxDeletes = 100
                }
            ]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var runProfile = Child(snapshot.Root, "runProfiles")!.Children!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(runProfile, "maxCreates")?.Value, Is.EqualTo("5"));
            Assert.That(Child(runProfile, "maxUpdates")?.Value, Is.EqualTo("0"));
            Assert.That(Child(runProfile, "maxDeletes")?.Value, Is.EqualTo("100"));
        }
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_RunProfileAtItsDefaults_RecordsNoLineForTheseSettings()
    {
        // A Run Profile that has never enabled a Full Import setting or set a limit records nothing for them. That keeps
        // every creation history free of "Allow Object Type Changes: false" lines, and means a snapshot captured
        // before these settings were recorded agrees with one captured after for every Run Profile still at its
        // defaults, so the first save after an upgrade does not report a change nobody made.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3, Name = "AD", ConnectorDefinitionId = 4,
            RunProfiles = [new ConnectedSystemRunProfile { Id = 50, Name = "Full Import", RunType = ConnectedSystemRunType.FullImport }]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var runProfile = Child(snapshot.Root, "runProfiles")!.Children!.Single();
        string[] unsetKeys =
        [
            "allowObjectTypeChanges", "verifyImportContentHashes", "maxCreates", "maxUpdates", "maxDeletes",
            "maxDetectedDeletions", "maxDetectedDeletionsPercent", "enabled", "disabledReason", "disabledPartitionName"
        ];
        Assert.That(runProfile.Children!.Select(c => c.Key).Intersect(unsetKeys), Is.Empty);
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_DisabledRunProfile_RecordsTheStateAndWhy()
    {
        // Disabling a Run Profile stops it running, whoever did it (#2740): an administrator, or a hierarchy refresh that
        // removed the Partition it targeted. Either has to show in the change history, with the reason. An enabled Run
        // Profile records nothing, as the test above asserts, so the first save after an upgrade reports no change.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3, Name = "AD", ConnectorDefinitionId = 4,
            RunProfiles =
            [
                new ConnectedSystemRunProfile
                {
                    Id = 52, Name = "Full Import (Glitterband)", RunType = ConnectedSystemRunType.FullImport,
                    Enabled = false,
                    DisabledReason = ConnectedSystemRunProfileDisabledReason.PartitionRemoved,
                    DisabledPartitionName = "dc=glitterband,dc=local"
                }
            ]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var runProfile = Child(snapshot.Root, "runProfiles")!.Children!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(runProfile, "enabled")?.Value, Is.EqualTo("false"));
            Assert.That(Child(runProfile, "disabledReason")?.Value, Is.EqualTo("PartitionRemoved"));
            Assert.That(Child(runProfile, "disabledPartitionName")?.Value, Is.EqualTo("dc=glitterband,dc=local"));
        }
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_CapturesWritableOnCreateAttributeWritability()
    {
        // A schema refresh that changes an attribute's writability changes what JIM may export to it, so the
        // third state has to reach the snapshot with its own value rather than collapsing onto another.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3,
            Name = "HR Database",
            ConnectorDefinitionId = 4,
            ObjectTypes =
            [
                new ConnectedSystemObjectType
                {
                    Id = 7, Name = "employees", Selected = true,
                    Attributes =
                    [
                        new ConnectedSystemObjectTypeAttribute
                        {
                            Id = 11, Name = "employee_number", Type = AttributeDataType.Text, Selected = true,
                            Writability = AttributeWritability.WritableOnCreate
                        }
                    ]
                }
            ]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var attribute = Child(Child(snapshot.Root, "objectTypes")!.Children![0], "attributes")!.Children![0];
        var writability = Child(attribute, "writability")!;
        Assert.That(writability.Value, Is.EqualTo("WritableOnCreate"));
        Assert.That(writability.DisplayValue, Is.EqualTo("Writable On Create"),
            "the diff shows administrators the display value, so it must read as words rather than an enum name");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void CreateSnapshot_ConnectedSystem_RecordsACaseExactAttributeOnly(bool caseExact)
    {
        // #2051: the declaration decides how identity comparisons treat the attribute, so a change to it is a change
        // to configuration. Recorded only when true, so a snapshot captured before the declaration existed agrees
        // with one captured after for every attribute that ignores case, and an upgrade reports no change nobody made.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3,
            Name = "HR",
            ConnectorDefinitionId = 4,
            ObjectTypes =
            [
                new ConnectedSystemObjectType
                {
                    Id = 7, Name = "person", Selected = true,
                    Attributes =
                    [
                        new ConnectedSystemObjectTypeAttribute
                        {
                            Id = 11, Name = "login", Type = AttributeDataType.Text, Selected = true, CaseExact = caseExact
                        }
                    ]
                }
            ]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var attribute = Child(Child(snapshot.Root, "objectTypes")!.Children![0], "attributes")!.Children![0];
        var node = Child(attribute, "caseExact");
        if (caseExact)
        {
            Assert.That(node, Is.Not.Null);
            Assert.That(node!.Value, Is.EqualTo("true"));
            Assert.That(node.Label, Is.EqualTo("Case-exact"));
        }
        else
        {
            Assert.That(node, Is.Null);
        }
    }

    [TestCase(DateTimeResolution.Second)]
    [TestCase(null)]
    public void CreateSnapshot_ConnectedSystem_RecordsADateTimeResolutionOnlyWhenOneIsHeld(DateTimeResolution? resolution)
    {
        // #2153, D2: the resolution decides what export sends and compares, so a change to it is a change to
        // configuration. Recorded only when held, so a snapshot captured before resolutions existed agrees with one
        // captured after for every attribute that holds none, and an upgrade reports no change nobody made.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3,
            Name = "AD",
            ConnectorDefinitionId = 4,
            ObjectTypes =
            [
                new ConnectedSystemObjectType
                {
                    Id = 7, Name = "user", Selected = true,
                    Attributes =
                    [
                        new ConnectedSystemObjectTypeAttribute
                        {
                            Id = 11, Name = "accountExpires", Type = AttributeDataType.DateTime, Selected = true, DateTimeResolution = resolution
                        }
                    ]
                }
            ]
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        var attribute = Child(Child(snapshot.Root, "objectTypes")!.Children![0], "attributes")!.Children![0];
        var node = Child(attribute, "dateTimeResolution");
        if (resolution.HasValue)
        {
            Assert.That(node, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(node!.Value, Is.EqualTo("Second"));
                Assert.That(node.Label, Is.EqualTo("Date and time resolution"));
                Assert.That(ConfigurationChangeClassifier.ClassifyKey(ConfigurationSnapshotService.ConnectedSystemObjectType, "dateTimeResolution"),
                    Is.EqualTo(ConfigurationChangeClass.SyncAffecting));
            }
        }
        else
        {
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_ExcludesRuntimeStatus()
    {
        // Status (Active/Deleting) is runtime state, not configuration; snapshotting it would record phantom
        // configuration changes around deletion attempts.
        var connectedSystem = new ConnectedSystem { Id = 3, Name = "AD", ConnectorDefinitionId = 4, Status = ConnectedSystemStatus.Deleting };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        Assert.That(Child(snapshot.Root, "status"), Is.Null, "runtime status must not be part of the configuration snapshot");
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_RedactsEncryptedSettingAndKeepsPlainSetting()
    {
        const string secret = "super-secret-pw";
        var cs = BuildConnectedSystemWithSecret(secret, out var ciphertext);

        var snapshot = _service.CreateSnapshot(cs, HashKey);
        var json = ConfigurationSnapshotService.Serialise(snapshot);

        // Hard requirement: neither the plaintext nor the ciphertext may ever appear in the snapshot.
        Assert.That(json, Does.Not.Contain(secret), "Plaintext secret must never be serialised.");
        Assert.That(json, Does.Not.Contain(ciphertext), "Encrypted secret value must never be serialised.");

        var settings = Child(snapshot.Root, "settingValues")!;
        var bindPassword = settings.Children!.Single(c => c.Label == "Bind password");
        Assert.That(bindPassword.IsSecret, Is.True);
        Assert.That(bindPassword.Value, Is.EqualTo(ExpectedHash(secret)), "Secret is represented by a keyed hash of the plaintext.");

        var server = settings.Children!.Single(c => c.Label == "Server");
        Assert.That(server.IsSecret, Is.False);
        Assert.That(server.Value, Is.EqualTo("ldaps://dc1"));
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_RedactsWhenSettingNavigationIsNotLoaded()
    {
        // Robust detection: a populated StringEncryptedValue is redacted even if the Setting navigation is null,
        // because StringEncryptedValue is only ever populated for encrypted settings.
        var cs = new ConnectedSystem { Id = 9, Name = "AD", ConnectorDefinitionId = 4 };
        cs.SettingValues.Add(new ConnectedSystemSettingValue { Id = 11, StringEncryptedValue = _protection.Protect("pw") });

        var snapshot = _service.CreateSnapshot(cs, HashKey);
        var json = ConfigurationSnapshotService.Serialise(snapshot);

        Assert.That(json, Does.Not.Contain("pw\""));
        var node = Child(snapshot.Root, "settingValues")!.Children!.Single();
        Assert.That(node.IsSecret, Is.True);
        Assert.That(node.Value, Is.EqualTo(ExpectedHash("pw")));
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_SecretEncryptedWithLostKeys_RecordsEmptyMarkerInsteadOfThrowing()
    {
        // After the encryption keys are lost (#2124), every secret not yet re-entered is still the old ciphertext, and
        // decrypting it throws. Snapshotting the Connected System must not fail the save that re-enters a credential.
        var cs = new ConnectedSystem { Id = 9, Name = "AD", ConnectorDefinitionId = 4 };
        cs.SettingValues.Add(new ConnectedSystemSettingValue
        {
            Id = 11,
            Setting = new ConnectorDefinitionSetting { Id = 1, Name = "Password", Type = ConnectedSystemSettingType.StringEncrypted },
            StringEncryptedValue = RoundTripCredentialProtection.UndecryptableValue
        });

        var snapshot = _service.CreateSnapshot(cs, HashKey);

        var node = Child(snapshot.Root, "settingValues")!.Children!.Single();
        Assert.That(node.IsSecret, Is.True);
        Assert.That(node.Value, Is.Empty, "an undecryptable secret is recorded with the same empty marker as an unavailable protection service");
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_UnsavedCredentialStillInClear_HashesThePlaintext()
    {
        // The save confirmation's preflight snapshots the Connected System as it stands on screen, before saving, so a
        // credential the administrator has just typed is still in clear (#2680). It must hash to exactly what the same
        // credential hashes to once saved and encrypted, so the preflight compares like with like.
        var cs = new ConnectedSystem { Id = 9, Name = "AD", ConnectorDefinitionId = 4 };
        cs.SettingValues.Add(new ConnectedSystemSettingValue
        {
            Id = 11,
            Setting = new ConnectorDefinitionSetting { Id = 1, Name = "Password", Type = ConnectedSystemSettingType.StringEncrypted },
            StringEncryptedValue = "typed-not-yet-saved"
        });

        var snapshot = _service.CreateSnapshot(cs, HashKey);
        var json = ConfigurationSnapshotService.Serialise(snapshot);

        var node = Child(snapshot.Root, "settingValues")!.Children!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Not.Contain("typed-not-yet-saved"), "Plaintext secret must never be serialised.");
            Assert.That(node.IsSecret, Is.True);
            Assert.That(node.Value, Is.EqualTo(HashOfSecretInSnapshot("typed-not-yet-saved")));
        }
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_SecretHashIsDeterministicAndDetectsChange()
    {
        var unchangedA = HashOfSecretInSnapshot("same-value");
        var unchangedB = HashOfSecretInSnapshot("same-value");
        var changed = HashOfSecretInSnapshot("different-value");

        Assert.That(unchangedA, Is.EqualTo(unchangedB), "Same secret and key must hash identically (so 'unchanged' is detectable).");
        Assert.That(changed, Is.Not.EqualTo(unchangedA), "A changed secret must hash differently (so 'changed' is detectable).");
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_ExcludesOperationalCollections()
    {
        var cs = new ConnectedSystem { Id = 9, Name = "AD", ConnectorDefinitionId = 4, PersistedConnectorData = "watermark-12345" };
        cs.SettingValues.Add(new ConnectedSystemSettingValue { Id = 1, StringValue = "value" });

        var json = ConfigurationSnapshotService.Serialise(_service.CreateSnapshot(cs, HashKey));

        Assert.That(json, Does.Not.Contain("watermark-12345"), "PersistedConnectorData is opaque operational data and must be excluded.");
        Assert.That(json, Does.Not.Contain("\"objects\""));
        Assert.That(json, Does.Not.Contain("\"pendingExports\""));
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_ExcludesInternalSettingValuesValidFlag()
    {
        // SettingValuesValid is internal UI-flow state (whether the connector has validated the settings), not
        // configuration, so it must never appear in a configuration change history.
        var cs = new ConnectedSystem { Id = 9, Name = "AD", ConnectorDefinitionId = 4, SettingValuesValid = true };

        var snapshot = _service.CreateSnapshot(cs, HashKey);

        Assert.That(Child(snapshot.Root, "settingValuesValid"), Is.Null, "internal validation state is not configuration");
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_SkipsUnconfiguredSettingValues()
    {
        // An unset setting (no value) is not configuration; capturing it produces empty "+ File Path:" noise at creation
        // and misleading empty-to-value modifications later. Only populated settings are captured, matching how the
        // top-level scalars skip empties.
        var cs = new ConnectedSystem { Id = 9, Name = "AD", ConnectorDefinitionId = 4 };
        cs.SettingValues.Add(new ConnectedSystemSettingValue { Id = 1, Setting = new ConnectorDefinitionSetting { Id = 1, Name = "File Path", Type = ConnectedSystemSettingType.String } });
        cs.SettingValues.Add(new ConnectedSystemSettingValue { Id = 2, Setting = new ConnectorDefinitionSetting { Id = 2, Name = "Delimiter", Type = ConnectedSystemSettingType.String }, StringValue = "," });

        var settings = Child(_service.CreateSnapshot(cs, HashKey).Root, "settingValues")!;

        Assert.That(settings.Children, Has.Count.EqualTo(1), "the empty File Path setting must be skipped");
        Assert.That(settings.Children!.Single().Label, Is.EqualTo("Delimiter"));
    }

    // -- Schedule (Guid-keyed configuration object) --------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_Schedule_CapturesConfigFieldsAndStepsWithGuidItemIds()
    {
        var stepAId = Guid.NewGuid();
        var stepBId = Guid.NewGuid();
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(),
            Name = "Nightly Sync",
            Description = "runs overnight",
            IsEnabled = true,
            TriggerType = ScheduleTriggerType.Cron,
            PatternType = SchedulePatternType.Interval,
            IntervalValue = 2,
            IntervalUnit = ScheduleIntervalUnit.Hours,
            IntervalWindowStart = "06:00",
            IntervalWindowEnd = "18:00",
            DaysOfWeek = "1,2,3,4,5",
            RunTimes = "09:00,12:00",
            CronExpression = "0 6 * * 1-5",
            OnStepFailure = ScheduleFailureBehaviour.Continue
        };
        // Added out of StepIndex order to prove the snapshot orders by StepIndex.
        schedule.Steps.Add(new ScheduleStep { Id = stepBId, StepIndex = 1, StepType = ScheduleStepType.PowerShell, ScriptPath = "/x.ps1", ExecutionMode = StepExecutionMode.ParallelWithPrevious });
        schedule.Steps.Add(new ScheduleStep { Id = stepAId, StepIndex = 0, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 3, RunProfileId = 7, OnFailure = ScheduleStepFailureBehaviour.Stop });

        var snapshot = _service.CreateSnapshot(schedule, HashKey);

        Assert.That(snapshot.ObjectType, Is.EqualTo(ConfigurationSnapshotService.ScheduleObjectType));
        Assert.That(snapshot.ObjectGuidId, Is.EqualTo(schedule.Id), "a Guid-keyed object carries its id in ObjectGuidId");
        Assert.That(snapshot.ObjectId, Is.EqualTo(0), "a Guid-keyed object does not use the integer ObjectId");
        Assert.That(snapshot.ObjectName, Is.EqualTo("Nightly Sync"));

        Assert.That(Child(snapshot.Root, "name")!.Value, Is.EqualTo("Nightly Sync"));
        Assert.That(Child(snapshot.Root, "enabled")!.Value, Is.EqualTo("true"));
        Assert.That(Child(snapshot.Root, "triggerType")!.Value, Is.EqualTo("Cron"));
        Assert.That(Child(snapshot.Root, "intervalUnit")!.Value, Is.EqualTo("Hours"), "a nullable enum is captured when set");
        Assert.That(Child(snapshot.Root, "cronExpression")!.Value, Is.EqualTo("0 6 * * 1-5"));

        var steps = Child(snapshot.Root, "steps")!;
        Assert.That(steps.NodeType, Is.EqualTo(ConfigurationSnapshotNodeType.Collection));
        Assert.That(steps.Children, Has.Count.EqualTo(2));

        var firstStep = steps.Children![0];
        Assert.That(firstStep.ItemGuidId, Is.EqualTo(stepAId), "steps are ordered by StepIndex and carry their Guid id for diff matching");
        Assert.That(firstStep.ItemId, Is.Null, "a Guid-keyed item does not use the integer ItemId");
        Assert.That(Child(firstStep, "connectedSystemId")!.Value, Is.EqualTo("3"));
        Assert.That(steps.Children![1].ItemGuidId, Is.EqualTo(stepBId));
    }

    [Test]
    public void CreateSnapshot_Schedule_CapturesTheScheduleAndStepFailureBehaviour()
    {
        // #1787: the Schedule's "When a step fails" and each step's "When this step fails" appear in change history,
        // replacing the step's former "Continue on failure" entry.
        var followingStepId = Guid.NewGuid();
        var stoppingStepId = Guid.NewGuid();
        var schedule = new Schedule { Id = Guid.NewGuid(), Name = "Nightly HR sync", OnStepFailure = ScheduleFailureBehaviour.Continue };
        schedule.Steps.Add(new ScheduleStep { Id = followingStepId, StepIndex = 0, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 3, RunProfileId = 7 });
        schedule.Steps.Add(new ScheduleStep { Id = stoppingStepId, StepIndex = 1, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 3, RunProfileId = 8, OnFailure = ScheduleStepFailureBehaviour.Stop });

        var snapshot = _service.CreateSnapshot(schedule, HashKey);

        var onStepFailure = Child(snapshot.Root, "onStepFailure")!;
        var steps = Child(snapshot.Root, "steps")!.Children!;
        var followingStep = steps.Single(s => s.ItemGuidId == followingStepId);
        var stoppingStep = steps.Single(s => s.ItemGuidId == stoppingStepId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(onStepFailure.Value, Is.EqualTo("Continue"));
            Assert.That(onStepFailure.Label, Is.EqualTo("When a step fails"));
            Assert.That(Child(followingStep, "onFailure")!.Value, Is.EqualTo("FollowSchedule"),
                "the default is recorded too, so a change to or from it diffs");
            Assert.That(Child(followingStep, "onFailure")!.DisplayValue, Is.EqualTo("Follow Schedule"));
            Assert.That(Child(stoppingStep, "onFailure")!.Value, Is.EqualTo("Stop"));
            Assert.That(Child(stoppingStep, "onFailure")!.Label, Is.EqualTo("When this step fails"));
            Assert.That(Child(stoppingStep, "continueOnFailure"), Is.Null, "the former boolean entry is gone");
        }
    }

    [Test]
    public void CreateSnapshot_Schedule_RedactsSqlConnectionStringSecret()
    {
        const string connectionString = "Server=db;Database=jim;User Id=sa;Password=super-secret-pw;";
        var schedule = new Schedule { Id = Guid.NewGuid(), Name = "SQL Job" };
        schedule.Steps.Add(new ScheduleStep { Id = Guid.NewGuid(), StepIndex = 0, StepType = ScheduleStepType.SqlScript, SqlScriptPath = "/job.sql", SqlConnectionString = connectionString });

        var snapshot = _service.CreateSnapshot(schedule, HashKey);
        var json = ConfigurationSnapshotService.Serialise(snapshot);

        // Hard requirement: the connection string (which can contain a credential) must never be serialised.
        Assert.That(json, Does.Not.Contain("super-secret-pw"), "the connection string secret must never be serialised");
        Assert.That(json, Does.Not.Contain(connectionString));

        var step = Child(snapshot.Root, "steps")!.Children!.Single();
        var connection = Child(step, "sqlConnectionString")!;
        Assert.That(connection.IsSecret, Is.True);
        // SqlConnectionString is stored in plaintext, so the keyed hash is taken over the plaintext directly.
        Assert.That(connection.Value, Is.EqualTo(ExpectedHash(connectionString)), "the connection string is represented by a keyed hash of its plaintext");

        // A non-sensitive step field is captured in the clear.
        Assert.That(Child(step, "sqlScriptPath")!.Value, Is.EqualTo("/job.sql"));
    }

    [Test]
    public void CreateSnapshot_Schedule_ExcludesRuntimeAndAuditState()
    {
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(),
            Name = "Sched",
            LastRunTime = DateTime.UtcNow,
            NextRunTime = DateTime.UtcNow.AddHours(1),
            CreatedByType = ActivityInitiatorType.User,
            CreatedByName = "admin-user",
            LastUpdatedByName = "editor-user"
        };

        var json = ConfigurationSnapshotService.Serialise(_service.CreateSnapshot(schedule, HashKey));

        // Runtime and audit state is not configuration and must never appear in a configuration change history.
        Assert.That(json, Does.Not.Contain("nextRunTime"));
        Assert.That(json, Does.Not.Contain("lastRunTime"));
        Assert.That(json, Does.Not.Contain("admin-user"));
        Assert.That(json, Does.Not.Contain("editor-user"));
        Assert.That(json, Does.Not.Contain("createdBy"));
    }

    // -- Connector Definition scope ------------------------------------------------------------------------------------

    [TestCase(true, "true")]
    [TestCase(false, "false")]
    public void CreateSnapshot_ConnectorDefinition_CapturesExternalIdsUniqueAcrossObjectTypes(bool unique, string expected)
    {
        // Whether an External ID names one object across every Object Type (#2049) decides whether an import refuses
        // an Object Type change, so a Connector upgrade that changes it belongs in the definition's history.
        var definition = new ConnectorDefinition { Id = 7, Name = "LDAP", ExternalIdsUniqueAcrossObjectTypes = unique };

        var snapshot = _service.CreateSnapshot(definition, HashKey);

        var capabilities = Child(snapshot.Root, "capabilities")!;
        Assert.That(Child(capabilities, "externalIdsUniqueAcrossObjectTypes")?.Value, Is.EqualTo(expected));
    }

    [Test]
    public void CreateSnapshot_ConnectorDefinition_CapturesTheExportSettlingWindowWithTheCapabilities()
    {
        // How long the Connector holds an export its Connected System does not show yet (#3210) decides when a
        // mismatch is reported, so a Connector upgrade that changes it belongs in the definition's history (#3217).
        var definition = new ConnectorDefinition { Id = 7, Name = "Entra ID", ExportSettlingWindow = TimeSpan.FromMinutes(10) };

        var snapshot = _service.CreateSnapshot(definition, HashKey);

        var capabilities = Child(snapshot.Root, "capabilities")!;
        var window = Child(capabilities, "exportSettlingWindow");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window?.Value, Is.EqualTo("00:10:00"));
            Assert.That(window?.Label, Is.EqualTo("Export settling window"));
        }
    }

    [Test]
    public void CreateSnapshot_ConnectorDefinition_CapturesEveryValueThatMakesASettingRequired()
    {
        var definition = new ConnectorDefinition { Id = 7, Name = "SQL" };
        definition.Settings.Add(new ConnectorDefinitionSetting
        {
            Id = 1, Name = "Database Name", RequiredWhenSetting = "Database Type", RequiredWhenValue = "A", RequiredWhenValues = ["A", "B"]
        });

        var snapshot = _service.CreateSnapshot(definition, HashKey);

        var setting = Child(snapshot.Root, "settings")!.Children!.Single();
        Assert.That(Child(setting, "requiredWhenValues")?.Value, Is.EqualTo("A, B"));
    }

    [Test]
    public void CreateSnapshot_ConnectorDefinition_WithNoExportSettlingWindow_RecordsNone()
    {
        var definition = new ConnectorDefinition { Id = 7, Name = "LDAP" };

        var snapshot = _service.CreateSnapshot(definition, HashKey);

        Assert.That(Child(Child(snapshot.Root, "capabilities")!, "exportSettlingWindow"), Is.Null);
    }

    [Test]
    public void CreateSnapshot_ConnectorDefinition_CapturesMetadataCapabilitiesSettingsAndFiles()
    {
        var definition = new ConnectorDefinition
        {
            Id = 7,
            Name = "LDAP",
            Description = "Directory connector",
            Url = "https://example.test/ldap",
            BuiltIn = true,
            SupportsFullImport = true,
            SupportsExport = true,
            SupportsPaging = true,
            Settings =
            {
                new ConnectorDefinitionSetting
                {
                    Id = 3,
                    Name = "Server",
                    Category = ConnectedSystemSettingCategory.Connectivity,
                    Type = ConnectedSystemSettingType.String,
                    Required = true,
                    DefaultStringValue = "ldaps://dc1"
                }
            }
        };
        definition.Files.Add(new ConnectorDefinitionFile { Id = 5, Filename = "Ldap.dll", FileSizeBytes = 2048, Version = "1.2.3", File = [1, 2, 3, 4] });

        var snapshot = _service.CreateSnapshot(definition, HashKey);

        Assert.That(snapshot.ObjectType, Is.EqualTo("ConnectorDefinition"));
        Assert.That(snapshot.ObjectId, Is.EqualTo(7));
        Assert.That(snapshot.ObjectName, Is.EqualTo("LDAP"));

        Assert.That(Child(snapshot.Root, "name")!.Value, Is.EqualTo("LDAP"));
        Assert.That(Child(snapshot.Root, "description")!.Value, Is.EqualTo("Directory connector"));
        Assert.That(Child(snapshot.Root, "builtIn")!.Value, Is.EqualTo("true"));

        var capabilities = Child(snapshot.Root, "capabilities")!;
        Assert.That(Child(capabilities, "supportsFullImport")!.Value, Is.EqualTo("true"));
        Assert.That(Child(capabilities, "supportsDeltaImport")!.Value, Is.EqualTo("false"));
        Assert.That(Child(capabilities, "supportsPaging")!.Value, Is.EqualTo("true"));

        var settings = Child(snapshot.Root, "settings")!;
        var setting = settings.Children!.Single();
        Assert.That(setting.ItemId, Is.EqualTo(3));
        Assert.That(Child(setting, "name")!.Value, Is.EqualTo("Server"));
        Assert.That(Child(setting, "required")!.Value, Is.EqualTo("true"));
        Assert.That(Child(setting, "defaultStringValue")!.Value, Is.EqualTo("ldaps://dc1"));

        var files = Child(snapshot.Root, "files")!;
        var file = files.Children!.Single();
        Assert.That(file.ItemId, Is.EqualTo(5));
        Assert.That(Child(file, "filename")!.Value, Is.EqualTo("Ldap.dll"));
        Assert.That(Child(file, "fileSizeBytes")!.Value, Is.EqualTo("2048"));
        Assert.That(Child(file, "version")!.Value, Is.EqualTo("1.2.3"));
        Assert.That(Child(file, "sha256")!.Value, Is.EqualTo(Convert.ToHexString(SHA256.HashData([1, 2, 3, 4])).ToLowerInvariant()));
    }

    [Test]
    public void CreateSnapshot_ConnectorDefinition_NeverSerialisesFileBinaryContent()
    {
        var definition = new ConnectorDefinition { Id = 7, Name = "File" };
        // A recognisable byte sequence whose Base64 would appear in the JSON if the binary were serialised.
        definition.Files.Add(new ConnectorDefinitionFile { Id = 5, Filename = "File.dll", FileSizeBytes = 4, Version = "1.0.0", File = Encoding.UTF8.GetBytes("SECRETBINARY") });

        var json = ConfigurationSnapshotService.Serialise(_service.CreateSnapshot(definition, HashKey));

        Assert.That(json, Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("SECRETBINARY"))));
        Assert.That(json, Does.Not.Contain("SECRETBINARY"));
        // The file's metadata and content hash are captured; only the raw bytes are excluded.
        Assert.That(json, Does.Contain("sha256"));
    }

    [Test]
    public void CreateSnapshot_ConnectorDefinition_FileHashChangesWhenBytesChange()
    {
        string HashFor(byte[] bytes)
        {
            var definition = new ConnectorDefinition { Id = 7, Name = "File" };
            definition.Files.Add(new ConnectorDefinitionFile { Id = 5, Filename = "File.dll", FileSizeBytes = bytes.Length, Version = "1.0.0", File = bytes });
            return Child(Child(_service.CreateSnapshot(definition, HashKey).Root, "files")!.Children!.Single(), "sha256")!.Value!;
        }

        Assert.That(HashFor([1, 2, 3]), Is.Not.EqualTo(HashFor([1, 2, 4])));
    }

    // -- Example Data Set scope ----------------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_ExampleDataSet_CapturesMetadataAndValueCountNotIndividualValues()
    {
        var dataSet = new ExampleDataSet
        {
            Id = 12,
            Name = "Job Titles",
            Culture = "en",
            BuiltIn = true,
            Values =
            {
                new ExampleDataSetValue { Id = 1, StringValue = "UNIQUEJOBTITLEONE" },
                new ExampleDataSetValue { Id = 2, StringValue = "UNIQUEJOBTITLETWO" }
            }
        };

        var snapshot = _service.CreateSnapshot(dataSet, HashKey);
        var json = ConfigurationSnapshotService.Serialise(snapshot);

        Assert.That(snapshot.ObjectType, Is.EqualTo("ExampleDataSet"));
        Assert.That(snapshot.ObjectId, Is.EqualTo(12));
        Assert.That(Child(snapshot.Root, "name")!.Value, Is.EqualTo("Job Titles"));
        Assert.That(Child(snapshot.Root, "culture")!.Value, Is.EqualTo("en"));
        Assert.That(Child(snapshot.Root, "builtIn")!.Value, Is.EqualTo("true"));
        Assert.That(Child(snapshot.Root, "valueCount")!.Value, Is.EqualTo("2"));
        // The value collection can hold thousands of strings; only its size is captured, never the values themselves.
        Assert.That(json, Does.Not.Contain("UNIQUEJOBTITLEONE"));
        Assert.That(json, Does.Not.Contain("UNIQUEJOBTITLETWO"));
    }

    // -- Example Data Template scope -----------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_ExampleDataTemplate_CapturesObjectTypesAttributesAndReferencedSets()
    {
        var userType = new MetaverseObjectType { Id = 1, Name = "User", PluralName = "Users" };
        var emailAttribute = new MetaverseAttribute { Id = 5, Name = "Email" };
        var firstnamesSet = new ExampleDataSet { Id = 7, Name = "Firstnames" };

        var template = new ExampleDataTemplate { Id = 3, Name = "Users and Groups", BuiltIn = true };
        var objectType = new ExampleDataObjectType { Id = 9, MetaverseObjectType = userType, ObjectsToCreate = 10000 };
        objectType.TemplateAttributes.Add(new ExampleDataTemplateAttribute
        {
            Id = 20,
            MetaverseAttribute = emailAttribute,
            PopulatedValuesPercentage = 100,
            Pattern = "{First Name}@example.io",
            ExampleDataSetInstances = { new ExampleDataSetInstance { Id = 30, ExampleDataSet = firstnamesSet, Order = 0 } }
        });
        template.ObjectTypes.Add(objectType);

        var snapshot = _service.CreateSnapshot(template, HashKey);

        Assert.That(snapshot.ObjectType, Is.EqualTo("ExampleDataTemplate"));
        Assert.That(snapshot.ObjectId, Is.EqualTo(3));
        Assert.That(Child(snapshot.Root, "name")!.Value, Is.EqualTo("Users and Groups"));

        var objectTypes = Child(snapshot.Root, "objectTypes")!;
        var objectTypeNode = objectTypes.Children!.Single();
        Assert.That(objectTypeNode.ItemId, Is.EqualTo(9));
        Assert.That(Child(objectTypeNode, "metaverseObjectTypeId")!.Value, Is.EqualTo("1"));
        Assert.That(Child(objectTypeNode, "objectsToCreate")!.Value, Is.EqualTo("10000"));

        var attributeNode = Child(objectTypeNode, "attributes")!.Children!.Single();
        Assert.That(attributeNode.ItemId, Is.EqualTo(20));
        Assert.That(Child(attributeNode, "metaverseAttributeId")!.Value, Is.EqualTo("5"));
        Assert.That(Child(attributeNode, "pattern")!.Value, Is.EqualTo("{First Name}@example.io"));
        Assert.That(Child(attributeNode, "populatedValuesPercentage")!.Value, Is.EqualTo("100"));

        var referencedSet = Child(attributeNode, "referencedDataSets")!.Children!.Single();
        Assert.That(referencedSet.ItemId, Is.EqualTo(30));
        Assert.That(referencedSet.Value, Is.EqualTo("7"), "a referenced data set is captured by its stable id");
    }

    // -- Metaverse Object Type scope -----------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_MetaverseObjectType_CapturesDeletionTriggerMode()
    {
        // The trigger mode (#119) decides whether any one selected source disconnecting deletes the object or
        // whether every selected source must disconnect first; it must be snapshotted so configuration change
        // history diffs a mode change rather than reporting "no change".
        var objectType = new MetaverseObjectType
        {
            Id = 1,
            Name = "User",
            PluralName = "Users",
            DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected,
            DeletionTriggerMode = AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            DeletionTriggerConnectedSystemIds = [3]
        };

        var snapshot = _service.CreateSnapshot(objectType, HashKey);

        var mode = Child(snapshot.Root, "deletionTriggerMode");
        Assert.That(mode, Is.Not.Null, "the deletion trigger mode must be snapshotted");
        Assert.That(mode!.Value, Is.EqualTo("SpecificSourcesDisconnect"));
        Assert.That(mode!.Label, Is.EqualTo("Deletion trigger mode"));
    }

    [Test]
    public void CreateSnapshot_MetaverseObjectType_CapturesAllSourcesDisconnectMode()
    {
        // Both mode values must round-trip through the snapshot so a Specific -> All change diffs in
        // configuration change history.
        var objectType = new MetaverseObjectType
        {
            Id = 1,
            Name = "User",
            PluralName = "Users",
            DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected,
            DeletionTriggerMode = AuthoritativeSourceTriggerMode.AllSourcesDisconnect,
            DeletionTriggerConnectedSystemIds = [3, 4]
        };

        var snapshot = _service.CreateSnapshot(objectType, HashKey);

        Assert.That(Child(snapshot.Root, "deletionTriggerMode")!.Value, Is.EqualTo("AllSourcesDisconnect"));
    }

    // -- helpers -------------------------------------------------------------------------------------------------------

    [Test]
    public void CreateSnapshot_ConnectedSystem_CapturesPasswordSynchronisationConfiguration()
    {
        // Password Synchronisation decides whether a person's password reaches this system at all, so switching it
        // on or off, or changing how hard JIM tries, is exactly the kind of change a security officer will later
        // need attributed to whoever made it.
        var connectedSystem = new ConnectedSystem
        {
            Id = 3,
            Name = "Corporate AD",
            ConnectorDefinitionId = 4,
            ObjectTypes = [new ConnectedSystemObjectType { Id = 7, Name = "user", Selected = true }],
            PasswordSynchronisation = new ConnectedSystemPasswordSynchronisation
            {
                Id = 9,
                ConnectedSystemId = 3,
                Enabled = true,
                TargetObjectTypeId = 7,
                MaxRetries = 8,
                RetryBackoffBase = TimeSpan.FromMinutes(15)
            }
        };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);
        var node = Child(snapshot.Root, "passwordSynchronisation");

        Assert.That(node, Is.Not.Null, "Password Synchronisation settings must reach the configuration history.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(node!, "enabled")!.Value, Is.EqualTo("true"));
            Assert.That(Child(node!, "targetObjectTypeId")!.Value, Is.EqualTo("7"));
            Assert.That(Child(node!, "targetObjectTypeId")!.DisplayValue, Is.EqualTo("user"),
                "The history reads for a person, so the Object Type is named as well as identified.");
            Assert.That(Child(node!, "maxRetries")!.Value, Is.EqualTo("8"));
            Assert.That(Child(node!, "retryBackoffBase")!.Value, Is.EqualTo("00:15:00"));
            Assert.That(Child(node!, "requireSecureTransport"), Is.Null,
                "Require Secure Transport is a Connected System setting; it is recorded on the system's own node.");
        }
    }

    [Test]
    public void CreateSnapshot_ConnectedSystem_WithoutPasswordSynchronisation_RecordsNothingForIt()
    {
        // Unconfigured is the state every system starts in; recording an empty node for it would put a line in
        // every Connected System's creation history about a feature nobody has touched.
        var connectedSystem = new ConnectedSystem { Id = 3, Name = "AD", ConnectorDefinitionId = 4 };

        var snapshot = _service.CreateSnapshot(connectedSystem, HashKey);

        Assert.That(Child(snapshot.Root, "passwordSynchronisation"), Is.Null);
    }

    [Test]
    public void CreateSnapshot_ScopedApiKey_CapturesItsScopeAndConnectedSystem()
    {
        var snapshot = _service.CreateSnapshot(new ApiKey
        {
            Id = Guid.NewGuid(),
            Name = "Entra provisioning",
            KeyPrefix = "jim_ak_test",
            Scope = ApiKeyScope.ScimServiceProvider,
            ScopeConnectedSystemId = 7
        }, HashKey);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(snapshot.Root, "scope")?.Value, Is.EqualTo(nameof(ApiKeyScope.ScimServiceProvider)));
            Assert.That(Child(snapshot.Root, "scopeConnectedSystemId")?.Value, Is.EqualTo("7"));
        }
    }

    [Test]
    public void CreateSnapshot_UnscopedApiKey_RecordsNoScope()
    {
        var snapshot = _service.CreateSnapshot(new ApiKey { Id = Guid.NewGuid(), Name = "Pipeline", KeyPrefix = "jim_ak_test" }, HashKey);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Child(snapshot.Root, "scope"), Is.Null);
            Assert.That(Child(snapshot.Root, "scopeConnectedSystemId"), Is.Null);
        }
    }

    private static ConfigurationSnapshotNode? Child(ConfigurationSnapshotNode node, string key) =>
        node.Children?.FirstOrDefault(c => c.Key == key);

    private static string ExpectedHash(string plaintext)
    {
        using var hmac = new HMACSHA256(HashKey);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(plaintext)));
    }

    private ConnectedSystem BuildConnectedSystemWithSecret(string secret, out string ciphertext)
    {
        var secretSetting = new ConnectorDefinitionSetting { Id = 1, Name = "Bind password", Type = ConnectedSystemSettingType.StringEncrypted };
        var serverSetting = new ConnectorDefinitionSetting { Id = 2, Name = "Server", Type = ConnectedSystemSettingType.String };
        ciphertext = _protection.Protect(secret)!;

        var cs = new ConnectedSystem { Id = 9, Name = "Active Directory", ConnectorDefinitionId = 4 };
        cs.SettingValues.Add(new ConnectedSystemSettingValue { Id = 11, Setting = secretSetting, StringEncryptedValue = ciphertext });
        cs.SettingValues.Add(new ConnectedSystemSettingValue { Id = 12, Setting = serverSetting, StringValue = "ldaps://dc1" });
        return cs;
    }

    private string? HashOfSecretInSnapshot(string secret)
    {
        var cs = new ConnectedSystem { Id = 9, Name = "AD", ConnectorDefinitionId = 4 };
        cs.SettingValues.Add(new ConnectedSystemSettingValue
        {
            Id = 11,
            Setting = new ConnectorDefinitionSetting { Id = 1, Name = "Password", Type = ConnectedSystemSettingType.StringEncrypted },
            StringEncryptedValue = _protection.Protect(secret)
        });
        var snapshot = _service.CreateSnapshot(cs, HashKey);
        return Child(snapshot.Root, "settingValues")!.Children!.Single().Value;
    }

    /// <summary>
    /// A test double for credential protection that round-trips via a recognisable prefix and base64 so that the
    /// ciphertext does not literally contain the plaintext (letting tests assert both are absent from a snapshot).
    /// </summary>
    private sealed class RoundTripCredentialProtection : ICredentialProtectionService
    {
        private const string Prefix = "$JIM$v1$";

        /// <summary>A protected value whose key has been lost: decrypting it throws, as the real service does.</summary>
        public const string UndecryptableValue = Prefix + "encrypted-with-lost-keys";

        public string? Protect(string? plainText) =>
            string.IsNullOrEmpty(plainText) ? plainText : Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText));

        public string? Unprotect(string? protectedData)
        {
            if (protectedData == UndecryptableValue)
                throw new CryptographicException("The key {00000000-0000-0000-0000-000000000000} was not found in the key ring.");

            if (string.IsNullOrEmpty(protectedData))
                return protectedData;

            // as the real service does since #2680: an unencrypted value is refused, never handed back as plain text
            if (!IsProtected(protectedData))
                throw new CryptographicException("The stored value is not a JIM-protected credential.");

            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedData[Prefix.Length..]));
        }

        public bool IsProtected(string? value) =>
            !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);
    }
}
