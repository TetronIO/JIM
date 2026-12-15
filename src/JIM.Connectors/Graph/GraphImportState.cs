// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace JIM.Connectors.Graph;

/// <summary>
/// What the Microsoft Graph Connector persists between runs: each Object Type's delta link, the watermark the next
/// Delta Import reads changes from, when the run that took them started, and what a Delta Import must find unchanged to
/// read changes from them rather than every object.
/// </summary>
/// <remarks>JIM records this on every import's Activity, so it is kept small.</remarks>
internal sealed class GraphImportState
{
    [JsonPropertyName("deltaLinks")]
    public Dictionary<string, string> DeltaLinks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("capturedAt")]
    public DateTimeOffset CapturedAt { get; set; }

    /// <summary>Each Object Type's <see cref="GraphImportTarget.Signature"/> when its link was taken.</summary>
    [JsonPropertyName("signatures")]
    public Dictionary<string, string> Signatures { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Each Object Type's ids the next Delta Import reads again whether or not Graph reports them again: objects whose
    /// read still disagreed with the change Graph reported when the run that took the links ended. Bounded by
    /// <see cref="GraphConnectorImport.MaximumReadAgain"/>.
    /// </summary>
    [JsonPropertyName("readAgain")]
    public Dictionary<string, List<string>> ReadAgain { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string Serialise() => JsonSerializer.Serialize(this);

    /// <summary>The state persisted, or null where there is none or it cannot be read, which means no watermark.</summary>
    public static GraphImportState? Read(string? persistedConnectorData, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(persistedConnectorData))
            return null;

        try
        {
            var state = JsonSerializer.Deserialize<GraphImportState>(persistedConnectorData);
            if (state != null)
            {
                state.DeltaLinks = new Dictionary<string, string>(state.DeltaLinks ?? [], StringComparer.OrdinalIgnoreCase);
                state.Signatures = new Dictionary<string, string>(state.Signatures ?? [], StringComparer.OrdinalIgnoreCase);
                state.ReadAgain = new Dictionary<string, List<string>>(state.ReadAgain ?? [], StringComparer.OrdinalIgnoreCase);
            }
            return state;
        }
        catch (JsonException ex)
        {
            logger.Warning(ex, "The Microsoft Graph Connector's persisted import state could not be read, so it is treated as having no delta watermark.");
            return null;
        }
    }
}
