// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;

namespace JIM.Web.Models.Api;

/// <summary>
/// How many outcomes of one type an Activity's execution items record, such as 12 values recalled from a Connected
/// System Object by a Synchronisation Rule that was deleted.
/// </summary>
public class OutcomeTypeCountDto
{
    /// <summary>
    /// The kind of outcome, such as ExportRuleValuesRecalled or HandedToAnotherExportRule.
    /// </summary>
    public ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType { get; set; }

    /// <summary>
    /// How many outcomes of that type the Activity records.
    /// </summary>
    public int Count { get; set; }
}
