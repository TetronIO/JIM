// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

[TestFixture]
public class ActivityOutcomeChipsTests
{
    private static readonly List<(ActivityRunProfileExecutionItemSyncOutcomeType Type, int Count)> NoChips = [];

    [Test]
    public void WithRecordedOutcomes_AddsTypesTheExistingChipsLack()
    {
        var counts = new Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int>
        {
            [ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled] = 4,
        };

        var result = ActivityOutcomeChips.WithRecordedOutcomes(NoChips, counts);

        Assert.That(result, Is.EqualTo(new[] { (ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled, 4) }));
    }

    [Test]
    public void WithRecordedOutcomes_DoesNotDuplicateAnExistingChip()
    {
        var existing = new List<(ActivityRunProfileExecutionItemSyncOutcomeType, int)>
        {
            (ActivityRunProfileExecutionItemSyncOutcomeType.Projected, 2),
        };
        var counts = new Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int>
        {
            [ActivityRunProfileExecutionItemSyncOutcomeType.Projected] = 9,
            [ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept] = 1,
        };

        var result = ActivityOutcomeChips.WithRecordedOutcomes(existing, counts);

        Assert.That(result, Is.EqualTo(new[]
        {
            (ActivityRunProfileExecutionItemSyncOutcomeType.Projected, 2),
            (ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept, 1),
        }));
    }

    [Test]
    public void WithRecordedOutcomes_SkipsZeroCounts()
    {
        var counts = new Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int>
        {
            [ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule] = 0,
        };

        Assert.That(ActivityOutcomeChips.WithRecordedOutcomes(NoChips, counts), Is.Empty);
    }

    [Test]
    public void WithRecordedOutcomes_AppendsInStableEnumOrder()
    {
        var counts = new Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int>
        {
            [ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept] = 1,
            [ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule] = 2,
            [ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled] = 3,
        };

        var result = ActivityOutcomeChips.WithRecordedOutcomes(NoChips, counts).Select(chip => chip.Type).ToList();

        Assert.That(result, Is.EqualTo(result.OrderBy(type => (int)type).ToList()));
    }
}
