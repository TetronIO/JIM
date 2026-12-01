// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;

namespace JIM.Connectors.Sql;

/// <summary>
/// Builds the SQL Connector's messages from its catalogue (#3103), so what it tells an administrator reads in their own
/// language while its English stays exactly as it was.
/// </summary>
internal static class SqlText
{
    internal static JimMessage Of(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(BuiltInConnectorCatalogues.Sql, key, arguments);
}
