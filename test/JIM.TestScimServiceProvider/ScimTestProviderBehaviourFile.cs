// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace JIM.TestScimServiceProvider;

/// <summary>
/// Changes how the running provider behaves, from a small JSON file a scenario copies into the container (#1468):
/// <c>{ "bulkEndpointStatus": 501, "throttleRequests": 2, "throttleRetryAfterSeconds": 6 }</c>, and <c>{}</c> to put
/// everything back.
/// </summary>
/// <remarks>
/// A file rather than an HTTP control endpoint, and read while running rather than set at start: the provider holds
/// its data in memory, so restarting it with new settings would lose every object a scenario built, and its container
/// has no tool to call an endpoint with while publishing no port to the host. <c>docker cp</c> needs neither. The file
/// is read when it changes, which is checked on each request; an unchanged file is not applied twice, or a throttle
/// would never run out.
/// </remarks>
public sealed class ScimTestProviderBehaviourFile(string path, ILogger logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly object _sync = new();
    private (DateTime WrittenAt, long Length)? _applied;

    /// <summary>Applies the file to <paramref name="provider"/> if it has changed since it was last applied.</summary>
    public void ApplyIfChanged(MockScimProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var file = new FileInfo(path);
        if (!file.Exists)
            return;

        var version = (file.LastWriteTimeUtc, file.Length);
        lock (_sync)
        {
            if (_applied == version)
                return;

            Behaviour? behaviour;
            try
            {
                behaviour = JsonSerializer.Deserialize<Behaviour>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A file still being copied in is read again on the next request.
                logger.LogWarning("The behaviour file {Path} could not be read yet: {Message}", path, ex.Message);
                return;
            }

            behaviour ??= new Behaviour();
            provider.Options.BulkEndpointStatus = behaviour.BulkEndpointStatus is { } status ? (HttpStatusCode)status : null;
            provider.ThrottleNextRequests(behaviour.ThrottleRequests, TimeSpan.FromSeconds(behaviour.ThrottleRetryAfterSeconds));
            _applied = version;

            logger.LogInformation("Behaviour applied from {Path}: Bulk endpoint status {BulkEndpointStatus}, throttling the next {ThrottleRequests} request(s) for {RetryAfter}s each.",
                path, behaviour.BulkEndpointStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "normal",
                behaviour.ThrottleRequests, behaviour.ThrottleRetryAfterSeconds);
        }
    }

    private sealed class Behaviour
    {
        [JsonPropertyName("bulkEndpointStatus")]
        public int? BulkEndpointStatus { get; init; }

        [JsonPropertyName("throttleRequests")]
        public int ThrottleRequests { get; init; }

        [JsonPropertyName("throttleRetryAfterSeconds")]
        public int ThrottleRetryAfterSeconds { get; init; }
    }
}
