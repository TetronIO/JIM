// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Interfaces;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Transactional;

namespace JIM.Application.Servers.Preview;

/// <summary>
/// The queued changes a run withdraws from an account's Pending Export when an export rule stops having a say over it: because
/// an import rule keeps the join and a kept join exports nothing (#3191), or because another export rule keeps the account (#3192).
/// The run records those withdrawals beside the outcome that caused them. A preview that lists that outcome states them too, per
/// attribute, in the form every other preview uses: what was queued against what the target keeps.
/// </summary>
internal static class PreviewQueuedChangeWithdrawals
{
    /// <summary>
    /// One Pending Export Changes Withdrawn delta per attribute the departing rule had queued for the account, for a kept join:
    /// everything the rule queued and had not exported.
    /// </summary>
    /// <param name="syncEngine">The engine that decides which queued changes belong to the departing rule, as the run does.</param>
    /// <param name="departingRule">The export rule whose scope the object leaves.</param>
    /// <param name="account">The account whose join is kept.</param>
    /// <param name="queued">The account's queued Pending Export, or null when it has none.</param>
    /// <param name="buildDelta">Builds the delta in the calling preview's shape from the attribute name and the
    /// withdrawn and kept values.</param>
    internal static IEnumerable<PreviewDelta> Describe(ISyncEngine syncEngine, SyncRule departingRule, ConnectedSystemObject account,
        PendingExport? queued, Func<string, string?, string?, PreviewDelta> buildDelta) =>
        queued == null
            ? []
            : Describe(syncEngine.SelectQueuedChangesOfDepartingRule(queued, departingRule.Id), account, buildDelta);

    /// <summary>
    /// One Pending Export Changes Withdrawn delta per attribute among <paramref name="withdrawnChanges"/>, which the caller has
    /// selected exactly as the run does for its cause.
    /// </summary>
    /// <param name="withdrawnChanges">The queued changes the run withdraws.</param>
    /// <param name="account">The account whose Pending Export they are queued on.</param>
    /// <param name="buildDelta">As above.</param>
    internal static IEnumerable<PreviewDelta> Describe(IEnumerable<PendingExportAttributeValueChange> withdrawnChanges,
        ConnectedSystemObject account, Func<string, string?, string?, PreviewDelta> buildDelta)
    {
        foreach (var withdrawnForAttribute in withdrawnChanges.GroupBy(change => change.AttributeId))
        {
            var attributeName = withdrawnForAttribute.Select(change => change.Attribute?.Name).FirstOrDefault(name => name != null)
                ?? $"attribute {withdrawnForAttribute.Key}";
            var kept = account.AttributeValues
                .Where(value => value.AttributeId == withdrawnForAttribute.Key)
                .Select(value => value.ToStringNoName());

            yield return buildDelta(attributeName, PreviewValueRenderer.Join(withdrawnForAttribute.Select(PreviewValueRenderer.Render)),
                PreviewValueRenderer.Join(kept));
        }
    }
}
