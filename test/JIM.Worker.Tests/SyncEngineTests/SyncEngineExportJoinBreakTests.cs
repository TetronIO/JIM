// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// Whether an export Synchronisation Rule's deprovisioning may break a join an import rule made (#3170). An import rule that
/// still has the account in scope holds the join, so an export rule leaving scope cannot break it; only an export-made join,
/// or one no enabled import rule for the account's Connected System and Object Type still holds, is broken. A scope that could
/// not be decided keeps the join and is retried, since breaking it on a guess could not be undone.
/// </summary>
[TestFixture]
public class SyncEngineExportJoinBreakTests
{
    private const int SystemId = 1;
    private const int UserTypeId = 5;
    private const int OtherTypeId = 6;

    [Test]
    public void DecideExportJoinBreak_JoinMadeByAnExportRule_BreaksTheJoinWhateverImportRulesSay()
    {
        var exportRule = ExportRule(10);
        var account = new ConnectedSystemObject { Id = Guid.NewGuid(), ConnectedSystemId = SystemId, TypeId = UserTypeId, MetaverseObjectId = Guid.NewGuid() };
        account.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, exportRule, DateTime.UtcNow);

        var decision = SyncEngine.DecideExportJoinBreak(account, [(ImportRule(20), true)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin));
            Assert.That(decision.HoldingImportRule, Is.Null);
        }
    }

    [Test]
    public void DecideExportJoinBreak_NoImportRules_BreaksTheJoin()
    {
        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), []);

        Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin));
    }

    [Test]
    public void DecideExportJoinBreak_ImportRuleInScopeButDisabled_IsIgnored()
    {
        var disabled = ImportRule(20, enabled: false);

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(disabled, true)]);

        Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin));
    }

    [Test]
    public void DecideExportJoinBreak_ImportRuleForAnotherObjectType_IsIgnored()
    {
        var otherType = ImportRule(20, csoTypeId: OtherTypeId);

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(otherType, true)]);

        Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin));
    }

    [Test]
    public void DecideExportJoinBreak_ImportRuleForAnotherConnectedSystem_IsIgnored()
    {
        var otherSystem = ImportRule(20);
        otherSystem.ConnectedSystemId = SystemId + 1;

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(otherSystem, true)]);

        Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin));
    }

    [Test]
    public void DecideExportJoinBreak_ExportRuleInTheListWithTheSameTypeAndSystem_IsIgnored()
    {
        var export = ExportRule(30);

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(export, true)]);

        Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin));
    }

    [Test]
    public void DecideExportJoinBreak_ImportRuleStillHasTheAccountInScope_KeepsTheJoin()
    {
        var holding = ImportRule(20);

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(holding, true)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.KeptByImportRule));
            Assert.That(decision.HoldingImportRule, Is.SameAs(holding));
        }
    }

    [Test]
    public void DecideExportJoinBreak_ImportRuleHasTheAccountOutOfScope_BreaksTheJoin()
    {
        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(ImportRule(20), false)]);

        Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin));
    }

    [Test]
    public void DecideExportJoinBreak_TwoImportRulesOneInScope_KeepsTheJoinForTheOneInScope()
    {
        var outOfScope = ImportRule(20);
        var inScope = ImportRule(21);

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(outOfScope, false), (inScope, true)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.KeptByImportRule));
            Assert.That(decision.HoldingImportRule, Is.SameAs(inScope));
        }
    }

    [Test]
    public void DecideExportJoinBreak_TwoImportRulesInScope_NamesTheLowestId()
    {
        var higher = ImportRule(22);
        var lower = ImportRule(21);

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(higher, true), (lower, true)]);

        Assert.That(decision.HoldingImportRule, Is.SameAs(lower));
    }

    [Test]
    public void DecideExportJoinBreak_OneImportRuleUndecidedNoneInScope_KeepsTheJoinUndecided()
    {
        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(ImportRule(20), null), (ImportRule(21), false)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.KeptScopeUndecided));
            Assert.That(decision.HoldingImportRule, Is.Null);
        }
    }

    [Test]
    public void DecideExportJoinBreak_OneImportRuleUndecidedAnotherInScope_KeptByImportRuleWins()
    {
        var holding = ImportRule(21);

        var decision = SyncEngine.DecideExportJoinBreak(AccountJoinedByImport(), [(ImportRule(20), null), (holding, true)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Outcome, Is.EqualTo(ExportJoinBreakOutcome.KeptByImportRule));
            Assert.That(decision.HoldingImportRule, Is.SameAs(holding));
        }
    }

    private static SyncRule ImportRule(int id, bool enabled = true, int csoTypeId = UserTypeId) => new()
    {
        Id = id,
        Name = $"Import {id}",
        ConnectedSystemId = SystemId,
        ConnectedSystemObjectTypeId = csoTypeId,
        MetaverseObjectTypeId = 100,
        Direction = SyncRuleDirection.Import,
        Enabled = enabled
    };

    private static SyncRule ExportRule(int id) => new()
    {
        Id = id,
        Name = $"Export {id}",
        ConnectedSystemId = SystemId,
        ConnectedSystemObjectTypeId = UserTypeId,
        MetaverseObjectTypeId = 100,
        Direction = SyncRuleDirection.Export,
        Enabled = true
    };

    private static ConnectedSystemObject AccountJoinedByImport()
    {
        var account = new ConnectedSystemObject { Id = Guid.NewGuid(), ConnectedSystemId = SystemId, TypeId = UserTypeId, MetaverseObjectId = Guid.NewGuid() };
        account.RecordJoin(ConnectedSystemObjectJoinMethod.InboundMatching, ImportRule(1), DateTime.UtcNow);
        return account;
    }
}
