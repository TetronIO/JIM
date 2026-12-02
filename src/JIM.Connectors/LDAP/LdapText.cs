// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;

namespace JIM.Connectors.LDAP;

/// <summary>
/// A message in the LDAP Connector's catalogue (#3103). Call sites name the key with
/// <c>nameof(LdapConnectorMessages.X)</c>, so a mistyped key fails the build.
/// </summary>
internal static class LdapText
{
    /// <summary>The message <paramref name="key"/> in the LDAP Connector's catalogue.</summary>
    internal static JimMessage Of(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(BuiltInConnectorCatalogues.Ldap, key, arguments);

    /// <summary>Two messages one after the other, as one warning.</summary>
    internal static JimMessage Joined(JimMessage first, JimMessage second) =>
        Of(nameof(Resources.LdapConnectorMessages.Joined), first, second);

    /// <summary>The directory's own words, shown as they are in every language.</summary>
    internal static JimMessage Verbatim(string text) => Of(nameof(Resources.LdapConnectorMessages.Verbatim), text);
}
