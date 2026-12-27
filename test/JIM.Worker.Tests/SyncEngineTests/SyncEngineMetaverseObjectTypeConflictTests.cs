// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Logic;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// Which import Synchronisation Rules are at odds with a Metaverse Object of another type, and which Object Matching Rules
/// a join tries in Connected System mode (#3391).
/// </summary>
[TestFixture]
public class SyncEngineMetaverseObjectTypeConflictTests
{
    private static readonly MetaverseObjectType User = new() { Id = 1, Name = "User" };
    private static readonly MetaverseObjectType Workload = new() { Id = 2, Name = "Workload" };

    [Test]
    public void GetMetaverseObjectTypeConflicts_OnlyRulesForTheObjectsType_ReturnsNone()
    {
        var rules = new[] { Rule("A", User, projects: true), Rule("B", User, flows: true) };

        Assert.That(SyncEngine.GetMetaverseObjectTypeConflicts(rules, rules, User), Is.Empty);
    }

    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    [TestCase(false, false, false)]
    public void GetMetaverseObjectTypeConflicts_BesideARuleForTheObjectsType_ReturnsARuleThatWrites(bool projects, bool flows, bool conflicts)
    {
        var other = Rule("Other", Workload, projects, flows);
        var rules = new[] { Rule("Own", User, projects: true), other };

        Assert.That(SyncEngine.GetMetaverseObjectTypeConflicts(rules, rules, User), Is.EqualTo(conflicts ? new[] { other } : []));
    }

    [Test]
    public void GetMetaverseObjectTypeConflicts_DisabledAttributeFlow_DoesNotWrite()
    {
        var other = Rule("Other", Workload, flows: true);
        other.AttributeFlowRules.ForEach(mapping => mapping.Enabled = false);
        var rules = new[] { Rule("Own", User, projects: true), other };

        Assert.That(SyncEngine.GetMetaverseObjectTypeConflicts(rules, rules, User), Is.Empty);
    }

    [Test]
    public void GetMetaverseObjectTypeConflicts_JoinOnlyRuleCoversInPlaceOfTheObjectsOwn_ReturnsIt()
    {
        // The object's own rule no longer covers it, so its values would be withdrawn on the other rule's account.
        var other = Rule("Other", Workload);

        Assert.That(SyncEngine.GetMetaverseObjectTypeConflicts([other], [Rule("Own", User, projects: true), other], User), Is.EqualTo(new[] { other }));
    }

    [Test]
    public void GetMetaverseObjectTypeConflicts_JoinOnlyRuleAndNoneForTheObjectsType_ReturnsNone()
    {
        var other = Rule("Other", Workload);

        Assert.That(SyncEngine.GetMetaverseObjectTypeConflicts([other], [other], User), Is.Empty);
    }

    [Test]
    public void SelectConnectedSystemModeMatchingRules_ReturnsThoseForTheInScopeRulesTypes()
    {
        var (forUsers, forWorkloads, forNone) = (Matching(User), Matching(Workload), Matching(null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncEngine.SelectConnectedSystemModeMatchingRules([forUsers, forWorkloads, forNone], [Rule("Own", User)]),
                Is.EqualTo(new[] { forUsers, forNone }));
            Assert.That(SyncEngine.SelectConnectedSystemModeMatchingRules([forUsers, forWorkloads], []),
                Is.EqualTo(new[] { forUsers, forWorkloads }), "with no import rule, every Object Type is searched");
        }
    }

    private static SyncRule Rule(string name, MetaverseObjectType type, bool projects = false, bool flows = false)
    {
        var rule = new SyncRule
        {
            Name = name,
            Direction = SyncRuleDirection.Import,
            MetaverseObjectType = type,
            MetaverseObjectTypeId = type.Id,
            ProjectToMetaverse = projects
        };
        if (flows)
            rule.AttributeFlowRules.Add(new SyncRuleMapping { SyncRule = rule, Enabled = true });
        return rule;
    }

    private static ObjectMatchingRule Matching(MetaverseObjectType? type) => new() { MetaverseObjectType = type, MetaverseObjectTypeId = type?.Id };
}
