// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Resources;
using JIM.Models.Localisation;

namespace JIM.Connectors.Graph;

/// <summary>
/// Builds the Microsoft Entra ID Connector's messages from its catalogue (#3103), so what it tells an administrator reads
/// in their own language while its English stays exactly as it was.
/// </summary>
internal static class GraphText
{
    internal static JimMessage Of(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(BuiltInConnectorCatalogues.Graph, key, arguments);

    internal static JimMessage Joined(JimMessage first, JimMessage second) => Of(nameof(GraphConnectorMessages.Joined), first, second);

    internal static JimMessage Verbatim(string text) => Of(nameof(GraphConnectorMessages.Verbatim), text);

    /// <summary>The users or the groups, as a plural noun to fill a slot in a sentence.</summary>
    internal static JimMessage Collection(bool isUser) =>
        Of(isUser ? nameof(GraphConnectorMessages.Collection_Users) : nameof(GraphConnectorMessages.Collection_Groups));
}
