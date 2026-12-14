// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Data.Repositories;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;

namespace JIM.Worker.Tests.Support;

/// <summary>
/// Arranges the state an export rule's Deprovisioning Action needs before it applies to an account no export rule manages
/// (#3170): the rule has covered the account, and JIM has finished recording what the rule covers. Without both, the rule has
/// no say over the account and deprovisions nothing, which is the behaviour those tests are not about.
/// </summary>
public static class ExportRuleCoverageTestExtensions
{
    /// <summary>
    /// Records that <paramref name="rule"/> has covered each of <paramref name="accounts"/>, and marks the rule's coverage as
    /// recorded, as the run leaves them once it has evaluated the accounts' Metaverse Objects in the rule's scope.
    /// </summary>
    public static void RecordCoverage(this ISyncRepository repository, SyncRule rule, params ConnectedSystemObject[] accounts)
    {
        rule.CoverageRecordedAt ??= DateTime.UtcNow;
        repository.AddExportRuleCoveragesAsync([.. accounts.Select(account => new ExportRuleCoverage
        {
            ConnectedSystemObjectId = account.Id,
            SyncRuleId = rule.Id,
            Recorded = DateTime.UtcNow
        })]).GetAwaiter().GetResult();
    }
}
