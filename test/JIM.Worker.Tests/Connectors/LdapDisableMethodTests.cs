// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Connectors.LDAP;
using JIM.Models.Staging;
using Serilog;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The LDAP Connector's optional Disable Attribute override (#3355): how a Connected System disables an account when an
/// export Synchronisation Rule deprovisions it with Disable, what saving the settings refuses, and what the portal is
/// told to say where Disable is chosen. The export itself is covered in <see cref="LdapConnectorExportAccountEnabledStateTests"/>.
/// </summary>
[TestFixture]
public class LdapDisableMethodTests
{
    #region Resolve

    [TestCase(nameof(LdapDirectoryType.ActiveDirectory), "userAccountControl", null)]
    [TestCase(nameof(LdapDirectoryType.SambaAD), "userAccountControl", null)]
    [TestCase(nameof(LdapDirectoryType.DirectoryServer389), "nsAccountLock", "TRUE")]
    [TestCase(nameof(LdapDirectoryType.OpenLDAP), "pwdAccountLockedTime", "000001010000Z")]
    public void Resolve_WithNoOverride_UsesTheDirectoryTypesBuiltInMethod(string directoryType, string attribute, string? value)
    {
        var mechanism = LdapDisableMethod.Resolve(Enum.Parse<LdapDirectoryType>(directoryType), Settings(null, null));

        Assert.That(mechanism, Is.EqualTo(new LdapDisableMethod.Mechanism(attribute, value, false)));
    }

    [Test]
    public void Resolve_GenericDirectoryWithNoOverride_HasNoMethod()
    {
        Assert.That(LdapDisableMethod.Resolve(LdapDirectoryType.Generic, Settings(null, null)), Is.Null);
    }

    [TestCase(nameof(LdapDirectoryType.Generic))]
    [TestCase(nameof(LdapDirectoryType.ActiveDirectory))]
    [TestCase(nameof(LdapDirectoryType.DirectoryServer389))]
    public void Resolve_WithBothFieldsSet_UsesTheOverrideOnAnyDirectory(string directoryType)
    {
        var mechanism = LdapDisableMethod.Resolve(Enum.Parse<LdapDirectoryType>(directoryType), Settings(" loginDisabled ", "TRUE"));

        Assert.That(mechanism, Is.EqualTo(new LdapDisableMethod.Mechanism("loginDisabled", "TRUE", true)));
    }

    [TestCase("loginDisabled", null)]
    [TestCase(null, "TRUE")]
    [TestCase("   ", "TRUE")]
    public void Resolve_WithHalfAnOverride_IgnoresIt(string? attribute, string? value)
    {
        Assert.That(LdapDisableMethod.Resolve(LdapDirectoryType.DirectoryServer389, Settings(attribute, value))?.Attribute, Is.EqualTo("nsAccountLock"));
    }

    #endregion

    #region Validation

    [TestCase(null, null)]
    [TestCase("loginDisabled", "TRUE")]
    public void ValidatePairing_NeitherOrBoth_IsAccepted(string? attribute, string? value)
    {
        Assert.That(LdapDisableMethod.ValidatePairing(Settings(attribute, value)), Is.Empty);
    }

    [Test]
    public void ValidatePairing_AttributeWithoutValue_IsRefusedOnTheValue()
    {
        var settings = Settings("loginDisabled", null);

        var result = LdapDisableMethod.ValidatePairing(settings).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.SettingValue, Is.SameAs(settings[1]));
            Assert.That(result.ErrorMessage, Is.EqualTo("Disable Attribute is set, so Disable Value is needed too: the value JIM writes to it to disable an account."));
        }
    }

    [Test]
    public void ValidatePairing_ValueWithoutAttribute_IsRefusedOnTheAttribute()
    {
        var settings = Settings(null, "TRUE");

        var result = LdapDisableMethod.ValidatePairing(settings).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.SettingValue, Is.SameAs(settings[0]));
            Assert.That(result.ErrorMessage, Does.StartWith("Disable Value is set, but Disable Attribute is empty."));
        }
    }

    [TestCase("userAccountControl")]
    [TestCase("UserAccountControl")]
    public void ValidatePairing_UserAccountControl_IsRefused(string attribute)
    {
        // A flag word: one value written over it would change the account's other flags.
        var result = LdapDisableMethod.ValidatePairing(Settings(attribute, "514")).Single();

        Assert.That(result.ErrorMessage, Does.StartWith("Disable Attribute cannot be userAccountControl"));
    }

    [TestCase("loginDisabled", "TRUE", "FALSE", 0)]
    [TestCase("loginDisabled", "TRUE", null, 0)]
    [TestCase("loginDisabled", "TRUE", "true", 1)]
    [TestCase(null, null, "FALSE", 1)]
    public void ValidatePairing_EnableValue_NeedsADisableAttributeAndADifferentValue(string? attribute, string? value, string? enableValue, int refusals)
    {
        List<ConnectedSystemSettingValue> settings = [.. Settings(attribute, value),
            new() { Setting = new ConnectorDefinitionSetting { Name = "Enable Value" }, StringValue = enableValue }];

        Assert.That(LdapDisableMethod.ValidatePairing(settings), Has.Count.EqualTo(refusals));
    }

    [TestCase(514, true)]
    [TestCase(66050, true)]
    [TestCase(512, false)]
    public void MarksAccountDisabled_UserAccountControl_ReadsTheDisableBit(int flags, bool disabled)
    {
        using var connector = new LdapConnector();

        Assert.That(connector.MarksAccountDisabled(new ConnectorDisableMethod("userAccountControl", null, false),
            new ConnectedSystemObjectAttributeValue { IntValue = flags }), Is.EqualTo(disabled));
    }

    [Test]
    public void ValidateAgainstSchema_AttributeOnASelectedObjectType_IsAccepted()
    {
        Assert.That(LdapDisableMethod.ValidateAgainstSchema(Settings("LoginDisabled", "TRUE"), Schema(("user", true, "loginDisabled"), ("group", false))), Is.Empty);
    }

    [Test]
    public void ValidateAgainstSchema_AttributeOnlyOnAnUnselectedObjectType_IsRefused()
    {
        var result = LdapDisableMethod.ValidateAgainstSchema(Settings("loginDisabled", "TRUE"), Schema(("user", true, "cn"), ("printer", false, "loginDisabled"))).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.ErrorMessage, Does.StartWith("Disable Attribute names loginDisabled, which no Object Type in the schema JIM last read"));
        }
    }

    [Test]
    public void ValidateAgainstSchema_NothingSelected_LooksAtEveryObjectType()
    {
        Assert.That(LdapDisableMethod.ValidateAgainstSchema(Settings("loginDisabled", "TRUE"), Schema(("user", false, "loginDisabled"))), Is.Empty);
    }

    [Test]
    public void ValidateAgainstSchema_NoSchemaYetOrNoOverride_HasNothingToCheck()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LdapDisableMethod.ValidateAgainstSchema(Settings("loginDisabled", "TRUE"), []), Is.Empty);
            Assert.That(LdapDisableMethod.ValidateAgainstSchema(Settings(null, null), Schema(("user", true, "cn"))), Is.Empty);
        }
    }

    #endregion

    #region DescribeDisableMethod

    [Test]
    public void DescribeDisableMethod_WithTheOverride_SaysSoEvenBeforeAnyConnection()
    {
        using var connector = new LdapConnector();

        Assert.That(connector.DescribeDisableMethod(Settings("loginDisabled", "TRUE"), null),
            Is.EqualTo(new ConnectorDisableMethod("loginDisabled", "TRUE", true)));
    }

    [Test]
    public void DescribeDisableMethod_BeforeAnyConnection_CannotTell()
    {
        using var connector = new LdapConnector();

        Assert.That(connector.DescribeDisableMethod(Settings(null, null), null), Is.Null);
    }

    [TestCase(nameof(LdapDirectoryType.DirectoryServer389), "nsAccountLock", "TRUE")]
    [TestCase(nameof(LdapDirectoryType.ActiveDirectory), "userAccountControl", null)]
    [TestCase(nameof(LdapDirectoryType.Generic), null, null)]
    public void DescribeDisableMethod_FromTheDirectoryTypeLearnt_GivesItsBuiltInMethod(string directoryType, string? attribute, string? value)
    {
        using var connector = new LdapConnector();
        var persisted = JsonSerializer.Serialize(new LdapConnectorRootDse { DirectoryType = Enum.Parse<LdapDirectoryType>(directoryType) });

        Assert.That(connector.DescribeDisableMethod(Settings(null, null), persisted), Is.EqualTo(new ConnectorDisableMethod(attribute, value, false)));
    }

    [Test]
    public void ValidateObjectTypeSelection_RefusesADisableAttributeTheSchemaLacks()
    {
        using var connector = new LdapConnector();

        var results = connector.ValidateObjectTypeSelection(Settings("loginDisabeld", "TRUE"), Schema(("user", true, "loginDisabled")), Log.Logger);

        Assert.That(results.Single().IsValid, Is.False);
    }

    #endregion

    private static List<ConnectedSystemSettingValue> Settings(string? attribute, string? value) =>
    [
        new() { Setting = new ConnectorDefinitionSetting { Name = "Disable Attribute" }, StringValue = attribute },
        new() { Setting = new ConnectorDefinitionSetting { Name = "Disable Value" }, StringValue = value }
    ];

    private static List<ConnectedSystemObjectType> Schema(params (string Name, bool Selected, string[] Attributes)[] types) =>
        types.Select(t => new ConnectedSystemObjectType
        {
            Name = t.Name,
            Selected = t.Selected,
            Attributes = t.Attributes.Select(a => new ConnectedSystemObjectTypeAttribute { Name = a }).ToList()
        }).ToList();

    private static List<ConnectedSystemObjectType> Schema(params (string Name, bool Selected, string Attribute)[] types) =>
        Schema(types.Select(t => (t.Name, t.Selected, new[] { t.Attribute })).ToArray());

    private static List<ConnectedSystemObjectType> Schema((string Name, bool Selected, string Attribute) first, (string Name, bool Selected) second) =>
        [.. Schema(first), new ConnectedSystemObjectType { Name = second.Name, Selected = second.Selected }];
}
