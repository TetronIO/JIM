// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Resources;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Staging;

namespace JIM.Connectors.LDAP;

/// <summary>
/// How an LDAP directory disables an account when an export Synchronisation Rule deprovisions it with Disable (#2085):
/// the Connected System's Disable Attribute and Disable Value where both are set (#3355), otherwise the directory type's
/// built-in method. Shared by the export, the settings validation and what the portal says where Disable is chosen, so
/// all three always agree.
/// </summary>
internal static class LdapDisableMethod
{
    /// <summary>
    /// The attribute, and the value written to it; no value where the attribute is a flag word whose disable bit is set
    /// and the rest kept (Active Directory's userAccountControl). <paramref name="FromSettings"/> says the administrator
    /// chose it rather than the directory type.
    /// </summary>
    internal readonly record struct Mechanism(string Attribute, string? Value, bool FromSettings);

    /// <summary>
    /// The method this directory disables an account by, or null for a directory JIM knows no way to disable one in.
    /// </summary>
    /// <remarks>
    /// OpenLDAP's lock is the password policy overlay's administrative lock: a pwdAccountLockedTime of 000001010000Z
    /// locks the account until an administrator removes it, and a directory without the overlay refuses the write.
    /// </remarks>
    internal static Mechanism? Resolve(LdapDirectoryType directoryType, IEnumerable<ConnectedSystemSettingValue> settingValues)
    {
        var (attribute, value) = Override(settingValues);
        if (attribute != null && value != null)
            return new Mechanism(attribute, value, FromSettings: true);

        return directoryType switch
        {
            LdapDirectoryType.ActiveDirectory or LdapDirectoryType.SambaAD => new Mechanism(LdapConnectorConstants.UserAccountControlAttributeName, null, false),
            LdapDirectoryType.DirectoryServer389 => new Mechanism("nsAccountLock", "TRUE", false),
            LdapDirectoryType.OpenLDAP => new Mechanism("pwdAccountLockedTime", "000001010000Z", false),
            _ => null
        };
    }

    /// <summary>The Disable Attribute and Disable Value as set, each null when empty. The attribute is trimmed; the value is kept as typed.</summary>
    internal static (string? Attribute, string? Value) Override(IEnumerable<ConnectedSystemSettingValue> settingValues)
    {
        var values = settingValues.ToList();
        var attribute = values.FirstOrDefault(sv => sv.Setting?.Name == LdapConnectorConstants.SETTING_DISABLE_ATTRIBUTE)?.StringValue;
        var value = values.FirstOrDefault(sv => sv.Setting?.Name == LdapConnectorConstants.SETTING_DISABLE_VALUE)?.StringValue;
        return (string.IsNullOrWhiteSpace(attribute) ? null : attribute.Trim(), string.IsNullOrEmpty(value) ? null : value);
    }

    /// <summary>
    /// The value that re-enables an account disabled through the override (#3356), or null when the attribute is removed
    /// instead: Enable Value is empty, or the directory's built-in method applies, whose lock is removed.
    /// </summary>
    internal static string? EnableValue(IEnumerable<ConnectedSystemSettingValue> settingValues)
    {
        var values = settingValues.ToList();
        if (Override(values) is not { Attribute: not null, Value: not null })
            return null;

        var value = values.FirstOrDefault(sv => sv.Setting?.Name == LdapConnectorConstants.SETTING_ENABLE_VALUE)?.StringValue;
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>
    /// Refuses a Disable Attribute without a Disable Value, or the reverse, an Enable Value without a Disable Attribute, and userAccountControl, a flag word one
    /// value written over would change the account's other flags. Needs nothing but the values.
    /// </summary>
    internal static List<ConnectorSettingValueValidationResult> ValidatePairing(List<ConnectedSystemSettingValue> settingValues)
    {
        var results = new List<ConnectorSettingValueValidationResult>();
        var attributeSetting = settingValues.FirstOrDefault(sv => sv.Setting?.Name == LdapConnectorConstants.SETTING_DISABLE_ATTRIBUTE);
        var valueSetting = settingValues.FirstOrDefault(sv => sv.Setting?.Name == LdapConnectorConstants.SETTING_DISABLE_VALUE);
        var (attribute, value) = Override(settingValues);

        if (attribute != null && value == null)
            results.Add(ConnectorSettingValueValidationResult.Failure(valueSetting, Message(nameof(ConnectorMessages.LdapDisableValueMissing))));
        else if (attribute == null && value != null)
            results.Add(ConnectorSettingValueValidationResult.Failure(attributeSetting, Message(nameof(ConnectorMessages.LdapDisableAttributeMissing))));

        var enableSetting = settingValues.FirstOrDefault(sv => sv.Setting?.Name == LdapConnectorConstants.SETTING_ENABLE_VALUE);
        if (attribute == null && !string.IsNullOrEmpty(enableSetting?.StringValue))
            results.Add(ConnectorSettingValueValidationResult.Failure(attributeSetting,
                JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.LdapDisableAttributeMissing),
                    LdapConnectorConstants.SETTING_DISABLE_ATTRIBUTE, LdapConnectorConstants.SETTING_ENABLE_VALUE)));
        else if (attribute != null && value != null && string.Equals(enableSetting?.StringValue, value, StringComparison.OrdinalIgnoreCase))
            results.Add(ConnectorSettingValueValidationResult.Failure(enableSetting,
                JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.LdapEnableValueSameAsDisableValue),
                    LdapConnectorConstants.SETTING_ENABLE_VALUE, LdapConnectorConstants.SETTING_DISABLE_VALUE)));

        if (attribute != null && attribute.Equals(LdapConnectorConstants.UserAccountControlAttributeName, StringComparison.OrdinalIgnoreCase))
            results.Add(ConnectorSettingValueValidationResult.Failure(attributeSetting, Message(nameof(ConnectorMessages.LdapDisableAttributeUserAccountControl))));

        return results;
    }

    /// <summary>
    /// Refuses a Disable Attribute no Object Type in the schema JIM last read has, looking first at the Object Types
    /// selected for synchronisation and, with none selected, at them all. No schema yet is nothing to check against.
    /// </summary>
    internal static List<ConnectorSettingValueValidationResult> ValidateAgainstSchema(List<ConnectedSystemSettingValue> settingValues, IReadOnlyCollection<ConnectedSystemObjectType> objectTypes)
    {
        var (attribute, _) = Override(settingValues);
        if (attribute == null || objectTypes.Count == 0)
            return [];

        var selected = objectTypes.Where(ot => ot.Selected).ToList();
        var candidates = selected.Count > 0 ? selected : objectTypes.ToList();
        if (candidates.Any(ot => ot.Attributes.Any(a => a.Name.Equals(attribute, StringComparison.OrdinalIgnoreCase))))
            return [];

        var attributeSetting = settingValues.FirstOrDefault(sv => sv.Setting?.Name == LdapConnectorConstants.SETTING_DISABLE_ATTRIBUTE);
        return [ConnectorSettingValueValidationResult.Failure(attributeSetting,
            JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.LdapDisableAttributeNotInSchema),
                LdapConnectorConstants.SETTING_DISABLE_ATTRIBUTE, attribute))];
    }

    private static JimMessage Message(string key) =>
        JimMessage.Create(ConnectorMessageCatalogues.Connectors, key, LdapConnectorConstants.SETTING_DISABLE_ATTRIBUTE, LdapConnectorConstants.SETTING_DISABLE_VALUE);
}
