// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests.Models;

/// <summary>
/// The Matching tab stages every edit until Save Changes (#3145). These pin what the staging model reports as unsaved,
/// which is decided by comparing the working rules with the stored ones by content, so an edit undone by hand reads as
/// no change at all, and that it never writes into the entities the page loaded, which Reset must be able to restore.
/// </summary>
[TestFixture]
public class ObjectMatchingRuleStagingTests
{
    private static readonly ConnectedSystemObjectTypeAttribute Mail = new() { Id = 1, Name = "mail", Type = AttributeDataType.Text };
    private static readonly ConnectedSystemObjectTypeAttribute EmployeeId = new() { Id = 2, Name = "employeeId", Type = AttributeDataType.Text };
    private static readonly MetaverseAttribute MetaverseEmail = new() { Id = 10, Name = "Email", Type = AttributeDataType.Text };
    private static readonly MetaverseAttribute MetaverseEmployeeId = new() { Id = 11, Name = "Employee Id", Type = AttributeDataType.Text };
    private static readonly MetaverseObjectType Person = new() { Id = 5, Name = "Person" };

    private static ObjectMatchingRule StoredRule(int id, int order, ConnectedSystemObjectTypeAttribute source, MetaverseAttribute target, int objectTypeId = 1, bool caseSensitive = false) => new()
    {
        Id = id,
        Order = order,
        ConnectedSystemObjectTypeId = objectTypeId,
        MetaverseObjectTypeId = Person.Id,
        MetaverseObjectType = Person,
        TargetMetaverseAttributeId = target.Id,
        TargetMetaverseAttribute = target,
        CaseSensitive = caseSensitive,
        Created = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        CreatedByName = "Original Author",
        LastUpdatedByName = "Later Editor",
        Sources = [new ObjectMatchingRuleSource { Id = id * 100, Order = 0, ObjectMatchingRuleId = id, ConnectedSystemAttributeId = source.Id, ConnectedSystemAttribute = source }]
    };

    private static ObjectMatchingRule NewRule(ConnectedSystemObjectTypeAttribute source, MetaverseAttribute target) => new()
    {
        MetaverseObjectTypeId = Person.Id,
        MetaverseObjectType = Person,
        TargetMetaverseAttributeId = target.Id,
        TargetMetaverseAttribute = target,
        Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttributeId = source.Id, ConnectedSystemAttribute = source }]
    };

    private static ConnectedSystemObjectType ObjectTypeWithTwoRules(int id = 1)
    {
        // Held in the reverse of the order they are evaluated in, as the page's own list may be.
        return new ConnectedSystemObjectType
        {
            Id = id,
            Name = "User",
            ObjectMatchingRules = [StoredRule(2, 1, Mail, MetaverseEmail, id), StoredRule(1, 0, EmployeeId, MetaverseEmployeeId, id)]
        };
    }

    private static ObjectMatchingRuleStaging StagingFor(params ConnectedSystemObjectType[] objectTypes)
    {
        var staging = new ObjectMatchingRuleStaging();
        staging.Rebaseline(objectTypes);
        return staging;
    }

    [Test]
    public void HasChanges_JustLoaded_IsFalse()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.HasChanges, Is.False);
            Assert.That(staging.HasChangesFor(1), Is.False);
            Assert.That(staging.Summarise().HasChanges, Is.False);
            Assert.That(staging.ToRuleSets(), Is.Empty);
        }
    }

    [Test]
    public void WorkingRules_StoredInReverse_AreListedInEvaluationOrder()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());

        Assert.That(staging.WorkingRules(1).Select(rule => rule.Id), Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public void WorkingRules_ForAnObjectTypeItDoesNotKnow_AreEmpty()
    {
        Assert.That(StagingFor(ObjectTypeWithTwoRules()).WorkingRules(99), Is.Empty);
    }

    [Test]
    public void Add_NewRule_AppendsItAndCountsItAsAdded()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var added = NewRule(Mail, MetaverseEmail);

        staging.Add(1, added);

        var summary = staging.Summarise();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.HasChanges, Is.True);
            Assert.That(staging.HasChangesFor(1), Is.True);
            Assert.That(staging.WorkingRules(1).Last(), Is.SameAs(added));
            Assert.That(added.Order, Is.EqualTo(2));
            Assert.That(added.ConnectedSystemObjectTypeId, Is.EqualTo(1));
            Assert.That(summary.RulesAdded, Is.EqualTo(1));
            Assert.That(summary.RulesRemoved, Is.Zero);
            Assert.That(summary.RulesChanged, Is.Zero);
            Assert.That(summary.OrderChanged, Is.False);
        }
    }

    [Test]
    public void Add_ThenRemoveIt_ReadsAsNoChanges()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var added = NewRule(Mail, MetaverseEmail);
        staging.Add(1, added);

        staging.Remove(1, added);

        Assert.That(staging.HasChanges, Is.False);
    }

    [Test]
    public void Remove_StoredRule_CountsItAsRemovedAndNotAsAReorder()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var first = staging.WorkingRules(1)[0];

        staging.Remove(1, first);

        var summary = staging.Summarise();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.WorkingRules(1).Select(rule => rule.Id), Is.EqualTo(new[] { 2 }));
            Assert.That(summary.RulesRemoved, Is.EqualTo(1));
            Assert.That(summary.OrderChanged, Is.False, "taking a rule away does not move the ones that stay relative to each other");
            Assert.That(staging.WorkingRules(1)[0].Order, Is.Zero, "the rule that stays now sits first");
        }
    }

    [Test]
    public void MoveDown_ThenMoveBackUp_ReadsAsNoChanges()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var first = staging.WorkingRules(1)[0];

        staging.MoveDown(1, first);
        Assert.That(staging.Summarise().OrderChanged, Is.True);
        staging.MoveUp(1, first);

        Assert.That(staging.HasChanges, Is.False);
    }

    [Test]
    public void MoveUp_FirstRule_DoesNothing()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());

        var moved = staging.MoveUp(1, staging.WorkingRules(1)[0]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved, Is.False);
            Assert.That(staging.HasChanges, Is.False);
        }
    }

    [Test]
    public void MoveDown_LastRule_DoesNothing()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());

        Assert.That(staging.MoveDown(1, staging.WorkingRules(1)[1]), Is.False);
    }

    [Test]
    public void MoveUp_SecondRule_SwapsThemAndRenumbersTheirOrder()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var second = staging.WorkingRules(1)[1];

        Assert.That(staging.MoveUp(1, second), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.WorkingRules(1).Select(rule => rule.Id), Is.EqualTo(new[] { 2, 1 }));
            Assert.That(staging.WorkingRules(1).Select(rule => rule.Order), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(staging.Summarise().OrderChanged, Is.True);
        }
    }

    [Test]
    public void SetCaseSensitive_OnAStoredRule_CountsItAsChanged()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());

        staging.SetCaseSensitive(staging.WorkingRules(1)[0], true);

        var summary = staging.Summarise();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.RulesChanged, Is.EqualTo(1));
            Assert.That(summary.RulesAdded, Is.Zero);
            Assert.That(summary.OrderChanged, Is.False);
        }
    }

    [Test]
    public void SetCaseSensitive_ToggledTwice_ReadsAsNoChanges()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var rule = staging.WorkingRules(1)[0];

        staging.SetCaseSensitive(rule, true);
        staging.SetCaseSensitive(rule, false);

        Assert.That(staging.HasChanges, Is.False);
    }

    [Test]
    public void SetCaseSensitive_OnAnAddedRule_IsStillJustAnAddedRule()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var added = NewRule(Mail, MetaverseEmail);
        staging.Add(1, added);

        staging.SetCaseSensitive(added, true);

        var summary = staging.Summarise();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.RulesAdded, Is.EqualTo(1));
            Assert.That(summary.RulesChanged, Is.Zero);
        }
    }

    [Test]
    public void Summarise_SeveralKindsOfEditAcrossTypes_CountsEachOnce()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules(1), ObjectTypeWithTwoRules(2));
        staging.Add(1, NewRule(Mail, MetaverseEmail));
        staging.Remove(2, staging.WorkingRules(2)[0]);
        staging.SetCaseSensitive(staging.WorkingRules(2)[0], true);
        staging.MoveDown(1, staging.WorkingRules(1)[0]);

        var summary = staging.Summarise();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.RulesAdded, Is.EqualTo(1));
            Assert.That(summary.RulesRemoved, Is.EqualTo(1));
            Assert.That(summary.RulesChanged, Is.EqualTo(1));
            Assert.That(summary.OrderChanged, Is.True);
        }
    }

    [Test]
    public void HasChangesFor_OnlyTheTypeThatWasEdited_IsTrue()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules(1), ObjectTypeWithTwoRules(2));

        staging.Add(2, NewRule(Mail, MetaverseEmail));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.HasChangesFor(1), Is.False);
            Assert.That(staging.HasChangesFor(2), Is.True);
        }
    }

    [Test]
    public void Reset_PutsEveryTypeBackToWhatIsStored()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules(1), ObjectTypeWithTwoRules(2));
        staging.Add(1, NewRule(Mail, MetaverseEmail));
        staging.Remove(2, staging.WorkingRules(2)[0]);
        staging.SetCaseSensitive(staging.WorkingRules(1)[0], true);

        staging.Reset();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.HasChanges, Is.False);
            Assert.That(staging.WorkingRules(1).Select(rule => rule.Id), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(staging.WorkingRules(2).Select(rule => rule.Id), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(staging.WorkingRules(1).Select(rule => rule.CaseSensitive), Is.All.False);
        }
    }

    [Test]
    public void Edits_NeverWriteIntoTheLoadedObjectTypes()
    {
        var loaded = ObjectTypeWithTwoRules();
        var loadedRules = loaded.ObjectMatchingRules.ToList();
        var staging = StagingFor(loaded);

        staging.SetCaseSensitive(staging.WorkingRules(1)[0], true);
        staging.MoveUp(1, staging.WorkingRules(1)[1]);
        staging.Remove(1, staging.WorkingRules(1)[0]);
        staging.Add(1, NewRule(Mail, MetaverseEmail));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.ObjectMatchingRules, Is.EqualTo(loadedRules), "the page's own list is untouched");
            Assert.That(loaded.ObjectMatchingRules.Select(rule => rule.CaseSensitive), Is.All.False);
            Assert.That(loaded.ObjectMatchingRules.Select(rule => rule.Order), Is.EquivalentTo(new[] { 0, 1 }));
        }
    }

    [Test]
    public void WorkingRules_AreCopiesCarryingEveryFieldASaveWrites()
    {
        var loaded = ObjectTypeWithTwoRules();
        var staging = StagingFor(loaded);
        var original = loaded.ObjectMatchingRules.Single(rule => rule.Id == 1);

        var copy = staging.WorkingRules(1).Single(rule => rule.Id == 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(copy, Is.Not.SameAs(original));
            Assert.That(copy.ConnectedSystemObjectTypeId, Is.EqualTo(1));
            Assert.That(copy.MetaverseObjectTypeId, Is.EqualTo(Person.Id));
            Assert.That(copy.TargetMetaverseAttributeId, Is.EqualTo(MetaverseEmployeeId.Id));
            Assert.That(copy.TargetMetaverseAttribute, Is.SameAs(MetaverseEmployeeId), "attribute entities are shared, never copied");
            Assert.That(copy.Created, Is.EqualTo(original.Created));
            Assert.That(copy.CreatedByName, Is.EqualTo("Original Author"));
            Assert.That(copy.LastUpdatedByName, Is.EqualTo("Later Editor"));
            Assert.That(copy.Sources, Has.Count.EqualTo(1));
            Assert.That(copy.Sources[0], Is.Not.SameAs(original.Sources[0]));
            Assert.That(copy.Sources[0].Id, Is.EqualTo(100));
            Assert.That(copy.Sources[0].ObjectMatchingRuleId, Is.EqualTo(1));
            Assert.That(copy.Sources[0].ConnectedSystemAttributeId, Is.EqualTo(EmployeeId.Id));
        }
    }

    [Test]
    public void ToRuleSets_OnlyTheTypesThatDiffer_EachWithItsCompleteOrderedList()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules(1), ObjectTypeWithTwoRules(2));
        var added = NewRule(Mail, MetaverseEmail);
        staging.Add(2, added);
        staging.MoveUp(2, staging.WorkingRules(2)[1]);

        var ruleSets = staging.ToRuleSets();

        var set = ruleSets.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(set.ConnectedSystemObjectTypeId, Is.EqualTo(2));
            Assert.That(set.Rules.Select(rule => rule.Id), Is.EqualTo(new[] { 2, 1, 0 }));
            Assert.That(set.Rules.Select(rule => rule.Order), Is.EqualTo(new[] { 0, 1, 2 }));
        }
    }

    [Test]
    public void ToRuleSets_AreCopies_SoASaveMayStampThemWithoutTouchingTheStagedRules()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        staging.Add(1, NewRule(Mail, MetaverseEmail));

        var set = staging.ToRuleSets().Single();
        set.Rules[0].CaseSensitive = true;

        Assert.That(staging.WorkingRules(1)[0].CaseSensitive, Is.False);
    }

    [Test]
    public void Rebaseline_AfterASave_TakesTheFreshRulesAsTheNewStoredState()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        staging.Remove(1, staging.WorkingRules(1)[0]);
        Assert.That(staging.HasChanges, Is.True);

        var reloaded = new ConnectedSystemObjectType { Id = 1, Name = "User", ObjectMatchingRules = [StoredRule(2, 0, Mail, MetaverseEmail)] };
        staging.Rebaseline([reloaded]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.HasChanges, Is.False);
            Assert.That(staging.WorkingRules(1).Select(rule => rule.Id), Is.EqualTo(new[] { 2 }));
        }
    }

    [Test]
    public void HasChanges_StoredOrdersWithGaps_AreNotACountedChange()
    {
        // Rules deleted one at a time used to leave gaps (0, 2, 5); untouched, they are still what is stored.
        var objectType = new ConnectedSystemObjectType
        {
            Id = 1,
            Name = "User",
            ObjectMatchingRules = [StoredRule(1, 0, EmployeeId, MetaverseEmployeeId), StoredRule(2, 5, Mail, MetaverseEmail)]
        };

        Assert.That(StagingFor(objectType).HasChanges, Is.False);
    }

    [Test]
    public void ApplyTo_ChangedType_ReplacesItsRulesInTheStoredProposalAndLeavesTheRestAlone()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules(1), ObjectTypeWithTwoRules(2));
        staging.Add(1, NewRule(Mail, MetaverseEmail));
        staging.MoveUp(1, staging.WorkingRules(1)[1]);

        var stored = ObjectMatchingProposal.FromCurrentConfiguration(
            new ConnectedSystem { Id = 9, ObjectMatchingRuleMode = ObjectMatchingRuleMode.ConnectedSystem },
            [ObjectTypeWithTwoRules(1), ObjectTypeWithTwoRules(2)],
            []);

        var proposed = staging.ApplyTo(stored);

        var typeOne = proposed.Rules.Where(rule => rule.ConnectedSystemObjectTypeId == 1).OrderBy(rule => rule.Order).ToList();
        var typeTwo = proposed.Rules.Where(rule => rule.ConnectedSystemObjectTypeId == 2).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(typeOne, Has.Count.EqualTo(3));
            Assert.That(typeOne.Select(rule => rule.TargetMetaverseAttributeId), Is.EqualTo(new int?[] { 10, 11, 10 }));
            Assert.That(typeTwo, Has.Count.EqualTo(2));
            Assert.That(proposed.Mode, Is.EqualTo(ObjectMatchingRuleMode.ConnectedSystem));
            Assert.That(proposed.DescribesSameMatchingAs(stored), Is.False);
        }
    }

    [Test]
    public void ApplyTo_NothingStaged_DescribesTheSameMatchingAsStored()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        var stored = ObjectMatchingProposal.FromCurrentConfiguration(
            new ConnectedSystem { Id = 9, ObjectMatchingRuleMode = ObjectMatchingRuleMode.ConnectedSystem }, [ObjectTypeWithTwoRules()], []);

        Assert.That(staging.ApplyTo(stored).DescribesSameMatchingAs(stored), Is.True);
    }

    [Test]
    public void ApplyTo_KeepsRulesOfSynchronisationRules()
    {
        var staging = StagingFor(ObjectTypeWithTwoRules());
        staging.Remove(1, staging.WorkingRules(1)[0]);
        var advancedRule = new ObjectMatchingRuleProposal(0, null, 77, null, 10, false, [new ObjectMatchingRuleSourceProposal(0, 1)]);
        var stored = new ObjectMatchingProposal(ObjectMatchingRuleMode.ConnectedSystem, [advancedRule]);

        var proposed = staging.ApplyTo(stored);

        Assert.That(proposed.Rules, Does.Contain(advancedRule));
    }
}
