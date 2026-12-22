// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Utility;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Web.Pages.Admin.Components;
using MudBlazor;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The Synchronisation Rule editor's Details tab. Its provisioning switch names what the rule would create, and
/// that name is derived rather than fixed, so it is the one thing here worth pinning.
/// </summary>
[TestFixture]
public class SyncRuleDetailsTabTests : JimComponentTestContext
{
    private JimApplication _jim = null!;
    private Mock<IConnectedSystemRepository> _connectedSystems = null!;

    protected override void ConfigureAdditionalServices()
    {
        // The tab reads every Synchronisation Rule's name when it opens, to flag a taken name as it is typed (#3271);
        // otherwise it reaches for the application layer only when a Connected System is chosen on a new rule, which
        // these tests do not do.
        var repository = new Mock<IRepository>();
        _connectedSystems = new Mock<IConnectedSystemRepository>();
        repository.Setup(r => r.ConnectedSystems).Returns(_connectedSystems.Object);
        _jim = new JimApplication(repository.Object);
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(_jim));
    }

    [TearDown]
    public void TearDown()
    {
        _jim?.Dispose();
    }

    /// <summary>
    /// Before an Object Type is chosen there is no name to use, and the placeholder standing in for one is
    /// already plural: pluralising it again produced "Provision objectses to the Connected System?" on every new
    /// Export rule.
    /// </summary>
    [Test]
    public void SyncRuleDetailsTab_WithNoConnectedSystemObjectTypeChosen_DoesNotPluraliseThePlaceholderTwice()
    {
        var syncRule = ProvisioningRule();
        // Declared non-nullable and initialised to null!, which is exactly the state a rule is in before an
        // Object Type has been chosen; the markup reads it through a null-conditional for that reason.
        syncRule.ConnectedSystemObjectType = null!;

        var cut = Render<SyncRuleDetailsTab>(p => p.Add(c => c.SyncRule, syncRule));

        Assert.That(cut.Markup, Does.Contain("Provision objects to the Connected System?"));
    }

    /// <summary>
    /// And where there is a name, it is still pluralised: the fix must not turn the label into a singular.
    /// </summary>
    [Test]
    public void SyncRuleDetailsTab_WithAConnectedSystemObjectTypeChosen_PluralisesItsName()
    {
        var cut = Render<SyncRuleDetailsTab>(p => p.Add(c => c.SyncRule, ProvisioningRule()));

        Assert.That(cut.Markup, Does.Contain("Provision users to the Connected System?"));
    }

    /// <summary>
    /// A new rule picks its Connected System from the names lookup, ordered by name. The picker used to be filled from
    /// the Connected System headers, whose counts read every Connected System Object only to show a name.
    /// </summary>
    [Test]
    public void SyncRuleDetailsTab_NewRule_OffersEveryConnectedSystemByName()
    {
        var cut = Render<SyncRuleDetailsTab>(p => p
            .Add(c => c.SyncRule, new SyncRule())
            .Add(c => c.ConnectedSystemNames, new Dictionary<int, string> { [1] = "HR", [2] = "Directory" }));

        var options = cut.FindComponents<MudBlazor.MudSelectItem<string>>().Select(i => i.Instance.Value);
        Assert.That(options, Is.EqualTo(new[] { "2", "1" }));
    }

    [TestCase("Finance Export")]
    [TestCase(" finance EXPORT ")]
    public void SyncRuleDetailsTab_AnotherRulesNameIgnoringCaseOrSpaces_IsFlaggedAsTyped(string name)
    {
        // Synchronisation Rule names are unique across JIM, ignoring case and surrounding spaces (#3271).
        _connectedSystems.Setup(r => r.GetSyncRuleIdsAndNamesAsync())
            .ReturnsAsync(new List<NamedItem<int>> { new(3, "Provision Users"), new(56, "Finance Export") });
        var cut = Render<SyncRuleDetailsTab>(p => p.Add(c => c.SyncRule, ProvisioningRule()));

        NameField(cut).Find("input").Input(name);

        cut.WaitForAssertion(() => Assert.That(NameField(cut).Instance.ValidationErrors,
            Has.Some.StartsWith("There is already a Synchronisation Rule named 'Finance Export'.")));
    }

    [Test]
    public void SyncRuleDetailsTab_ItsOwnNameInAnotherCase_IsNotFlagged()
    {
        _connectedSystems.Setup(r => r.GetSyncRuleIdsAndNamesAsync())
            .ReturnsAsync(new List<NamedItem<int>> { new(3, "Provision Users"), new(56, "Finance Export") });
        var cut = Render<SyncRuleDetailsTab>(p => p.Add(c => c.SyncRule, ProvisioningRule()));

        NameField(cut).Find("input").Input("PROVISION USERS");

        cut.WaitForAssertion(() => Assert.That(NameField(cut).Instance.ValidationErrors, Is.Empty));
    }

    /// <summary>
    /// Under Disable, the editor says how the rule's Connected System disables an account (#3355): here through the LDAP
    /// Connector's Disable Attribute override, with a link to the deprovisioning docs, and offers to re-enable a returning
    /// person's account (#3356).
    /// </summary>
    [Test]
    public void SyncRuleDetailsTab_LdapSystemWithTheDisableAttributeOverride_SaysHowItDisables()
    {
        var connectedSystem = LdapSystem();
        connectedSystem.SettingValues.Add(new ConnectedSystemSettingValue { Setting = new ConnectorDefinitionSetting { Name = "Disable Attribute" }, StringValue = "loginDisabled" });
        connectedSystem.SettingValues.Add(new ConnectedSystemSettingValue { Setting = new ConnectorDefinitionSetting { Name = "Disable Value" }, StringValue = "TRUE" });
        _connectedSystems.Setup(r => r.GetConnectedSystemCoreAsync(7, It.IsAny<bool>())).ReturnsAsync(connectedSystem);

        var cut = Render<SyncRuleDetailsTab>(p => p.Add(c => c.SyncRule, DisablingRule(connectedSystem)));

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Campus Directory disables an account by setting loginDisabled to TRUE.")));
        Assert.That(cut.Markup, Does.Contain("Re-enable when the person returns"));
        Assert.That(cut.Find("[data-testid=jim-deprovision-disable-docs]").GetAttribute("href"),
            Is.EqualTo("https://docs.junctional.io/configuration/deprovisioning/"));
    }

    /// <summary>The choice to re-enable a returning person's account (#3356) is on for a new rule, and shown only under Disable.</summary>
    [Test]
    public async Task SyncRuleDetailsTab_ReEnableOnReturn_ShownOnlyUnderDisableAndBoundToTheRuleAsync()
    {
        var connectedSystem = LdapSystem();
        _connectedSystems.Setup(r => r.GetConnectedSystemCoreAsync(7, It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        var rule = DisablingRule(connectedSystem);
        var cut = Render<SyncRuleDetailsTab>(p => p.Add(c => c.SyncRule, rule));

        var checkBox = cut.FindComponents<MudCheckBox<bool>>().Single(c => c.Instance.Label == "Re-enable when the person returns");
        Assert.That(checkBox.Find("input").HasAttribute("checked"), Is.True);
        await checkBox.Find("input").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = false });
        Assert.That(rule.ReEnableOnReturn, Is.False);

        rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        cut.Render();
        Assert.That(cut.Markup, Does.Not.Contain("Re-enable when the person returns"));
    }

    /// <summary>A generic LDAP directory with no override has no way to disable, and the editor warns before a disable fails.</summary>
    [Test]
    public void SyncRuleDetailsTab_GenericLdapSystemWithNoOverride_SaysItsDisablesWouldFail()
    {
        var connectedSystem = LdapSystem();
        connectedSystem.PersistedConnectorData = "{}"; // a rootDSE that named no directory JIM recognises: Generic
        _connectedSystems.Setup(r => r.GetConnectedSystemCoreAsync(7, It.IsAny<bool>())).ReturnsAsync(connectedSystem);

        var cut = Render<SyncRuleDetailsTab>(p => p.Add(c => c.SyncRule, DisablingRule(connectedSystem)));

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Campus Directory has no way to disable an account yet, so these disables would fail")));
    }

    private static ConnectedSystem LdapSystem() => new()
    {
        Id = 7,
        Name = "Campus Directory",
        ConnectorDefinition = new ConnectorDefinition { Name = JIM.Connectors.ConnectorConstants.LdapConnectorName, SupportsDisable = true, SupportsExport = true }
    };

    private static SyncRule DisablingRule(ConnectedSystem connectedSystem) => new()
    {
        Id = 3,
        Name = "Campus Directory: staff accounts",
        Direction = SyncRuleDirection.Export,
        ProvisionToConnectedSystem = true,
        ConnectedSystemId = connectedSystem.Id,
        ConnectedSystem = connectedSystem,
        ConnectedSystemObjectType = new ConnectedSystemObjectType { Id = 1, Name = "user" },
        OutboundDeprovisionAction = OutboundDeprovisionAction.Disable
    };

    private static IRenderedComponent<MudBlazor.MudTextField<string>> NameField(IRenderedComponent<SyncRuleDetailsTab> cut) =>
        cut.FindComponents<MudBlazor.MudTextField<string>>().Single(c =>
            c.Instance.UserAttributes.TryGetValue("data-testid", out var marker) && Equals(marker, "jim-sync-rule-name"));

    private static SyncRule ProvisioningRule() => new()
    {
        Id = 3,
        Name = "Provision Users",
        Direction = SyncRuleDirection.Export,
        ProvisionToConnectedSystem = true,
        ConnectedSystemId = 7,
        ConnectedSystem = new ConnectedSystem { Id = 7, Name = "Test File System" },
        ConnectedSystemObjectType = new ConnectedSystemObjectType { Id = 1, Name = "user" }
    };

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
