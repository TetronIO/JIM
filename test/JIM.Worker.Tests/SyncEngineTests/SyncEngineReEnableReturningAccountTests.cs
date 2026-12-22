// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// Whether a returning person's account is re-enabled (#3356), and which Updates have nothing to send now that one can
/// carry a re-enable and no attribute change.
/// </summary>
[TestFixture]
public class SyncEngineReEnableReturningAccountTests
{
    private const string LockAttribute = "nsAccountLock";
    private SyncEngine _engine = null!;

    [SetUp]
    public void SetUp() => _engine = new SyncEngine();

    [Test]
    public void ShouldReEnable_JimDisabledTheAccountAndTheRuleReEnables_IsTrue() =>
        Assert.That(_engine.ShouldReEnableReturningAccount(DisabledByJim(), [Rule()], LockAttribute), Is.True);

    [Test]
    public void ShouldReEnable_JoinWasKeptWhileDisabled_IsTrue()
    {
        // An import rule holds the join (#3170), so the person returns to an account that never left them.
        var account = DisabledByJim();
        account.MetaverseObjectId = Guid.NewGuid();
        account.JoinType = ConnectedSystemObjectJoinType.Joined;

        Assert.That(_engine.ShouldReEnableReturningAccount(account, [Rule()], LockAttribute), Is.True);
    }

    [Test]
    public void ShouldReEnable_JimDidNotDisableTheAccount_IsFalse() =>
        Assert.That(_engine.ShouldReEnableReturningAccount(new ConnectedSystemObject { Id = Guid.NewGuid() }, [Rule()], LockAttribute), Is.False);

    [Test]
    public void ShouldReEnable_SettingIsOff_IsFalse() =>
        Assert.That(_engine.ShouldReEnableReturningAccount(DisabledByJim(), [Rule(reEnable: false)], LockAttribute), Is.False);

    [TestCase(OutboundDeprovisionAction.Disconnect)]
    [TestCase(OutboundDeprovisionAction.Delete)]
    public void ShouldReEnable_RuleDoesNotDisable_IsFalse(OutboundDeprovisionAction action) =>
        Assert.That(_engine.ShouldReEnableReturningAccount(DisabledByJim(), [Rule(action)], LockAttribute), Is.False);

    [Test]
    public void ShouldReEnable_NoRuleCoversThePerson_IsFalse() =>
        Assert.That(_engine.ShouldReEnableReturningAccount(DisabledByJim(), [], LockAttribute), Is.False);

    [Test]
    public void ShouldReEnable_AFlowOfAnyCoveringRuleSetsTheEnabledState_IsFalse()
    {
        var other = Rule(OutboundDeprovisionAction.Disconnect);
        other.AttributeFlowRules.Add(Flow("NSACCOUNTLOCK"));

        Assert.That(_engine.ShouldReEnableReturningAccount(DisabledByJim(), [Rule(), other], LockAttribute), Is.False);
    }

    [Test]
    public void ShouldReEnable_TheFlowIsDisabledOrWritesAnotherAttribute_IsTrue()
    {
        var rule = Rule();
        var disabledFlow = Flow(LockAttribute);
        disabledFlow.Enabled = false;
        rule.AttributeFlowRules.Add(disabledFlow);
        rule.AttributeFlowRules.Add(Flow("title"));

        Assert.That(_engine.ShouldReEnableReturningAccount(DisabledByJim(), [rule], LockAttribute), Is.True);
    }

    [TestCase(PendingExportChangeType.Update, false, ExpectedResult = true)]
    [TestCase(PendingExportChangeType.Update, true, ExpectedResult = false)]
    [TestCase(PendingExportChangeType.Create, false, ExpectedResult = false)]
    [TestCase(PendingExportChangeType.Disable, false, ExpectedResult = false)]
    public bool IsEmptyUpdate_WithNoAttributeChanges(PendingExportChangeType changeType, bool reEnables) =>
        new PendingExport { ChangeType = changeType, ReEnablesAccount = reEnables }.IsEmptyUpdate;

    private static ConnectedSystemObject DisabledByJim() => new() { Id = Guid.NewGuid(), DisabledByJimAt = DateTime.UtcNow };

    private static SyncRule Rule(OutboundDeprovisionAction action = OutboundDeprovisionAction.Disable, bool reEnable = true) => new()
    {
        Id = 1, Name = "Export users", Direction = SyncRuleDirection.Export, OutboundDeprovisionAction = action, ReEnableOnReturn = reEnable
    };

    private static SyncRuleMapping Flow(string target) => new()
    {
        TargetConnectedSystemAttribute = new ConnectedSystemObjectTypeAttribute { Id = 1, Name = target }
    };
}
