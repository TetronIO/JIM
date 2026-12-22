// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Staging;

namespace JIM.Models.Interfaces;

/// <summary>
/// A Connector that can disable an account (<see cref="IConnectorCapabilities.SupportsDisable"/>) and can say how a
/// given Connected System of it does so, for the portal to show where an export Synchronisation Rule's Deprovisioning
/// Action is chosen (#3355).
/// </summary>
/// <remarks>Asked of the stored values alone: it must never reach out to the target system.</remarks>
public interface IConnectorDisableMethod
{
    /// <summary>
    /// How this Connected System disables an account, from its setting values and what the Connector persisted on its
    /// last connection; null when that cannot be told yet, such as before the first connection.
    /// </summary>
    public ConnectorDisableMethod? DescribeDisableMethod(IReadOnlyCollection<ConnectedSystemSettingValue> settingValues, string? persistedConnectorData);

    /// <summary>
    /// Whether a value held for the method's attribute marks the account disabled (#3356), so an import can tell that an
    /// account JIM disabled has been enabled since. By default, whether it is the value the method writes, ignoring case.
    /// </summary>
    public bool MarksAccountDisabled(ConnectorDisableMethod method, ConnectedSystemObjectAttributeValue value) =>
        method.Value != null && string.Equals(value.BoolValue?.ToString() ?? value.StringValue, method.Value, StringComparison.OrdinalIgnoreCase);
}
