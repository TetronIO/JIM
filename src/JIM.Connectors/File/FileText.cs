// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Resources;
using JIM.Models.Localisation;

namespace JIM.Connectors.File;

/// <summary>
/// Builds the File Connector's messages from its catalogue (#3103), so what it tells an administrator reads in their own
/// language while its English stays exactly as it was.
/// </summary>
internal static class FileText
{
    internal static JimMessage Of(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(BuiltInConnectorCatalogues.File, key, arguments);

    /// <summary>The Multi-Value Delimiter setting's name, as the Settings tab shows it.</summary>
    internal static JimMessage MultiValueDelimiterSetting() => Of(nameof(FileConnectorMessages.Setting_Multi_Value_Delimiter_Label));
}
