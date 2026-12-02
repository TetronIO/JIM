// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using JIM.TestScimServiceProvider;
using Microsoft.Extensions.Logging.Abstractions;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// Scenario 015 changes how the running test service provider behaves by copying a small file into its container
/// (#1468): it holds its data in memory, so restarting it with new settings would lose every object the scenario built,
/// and the container has no tool to call an HTTP control endpoint with.
/// </summary>
[TestFixture]
public class ScimTestProviderBehaviourFileTests
{
    private string _directory = null!;
    private string _path = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "scim-behaviour-" + Guid.NewGuid().ToString("N")); // random-id: a temporary folder name
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "scim-behaviour.json");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void ApplyIfChanged_FileAsksForMisbehaviour_AppliesIt()
    {
        var provider = new MockScimProvider();
        File.WriteAllText(_path, """{ "bulkEndpointStatus": 501, "throttleRequests": 2, "throttleRetryAfterSeconds": 6 }""");

        new ScimTestProviderBehaviourFile(_path, NullLogger.Instance).ApplyIfChanged(provider);

        using var throttled = provider.Respond(new HttpRequestMessage(HttpMethod.Get, new Uri("https://provider.example.com/Users")));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Options.BulkEndpointStatus, Is.EqualTo(HttpStatusCode.NotImplemented));
            Assert.That(throttled.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(throttled.Headers.RetryAfter?.Delta, Is.EqualTo(TimeSpan.FromSeconds(6)));
        }
    }

    [Test]
    public void ApplyIfChanged_FileUnchangedSinceLastApplied_LeavesTheProviderAlone()
    {
        // read on every request: re-applying an unchanged file would throttle forever
        var provider = new MockScimProvider();
        File.WriteAllText(_path, """{ "throttleRequests": 1, "throttleRetryAfterSeconds": 1 }""");
        var behaviour = new ScimTestProviderBehaviourFile(_path, NullLogger.Instance);

        behaviour.ApplyIfChanged(provider);
        using var throttled = provider.Respond(new HttpRequestMessage(HttpMethod.Get, new Uri("https://provider.example.com/Users")));
        behaviour.ApplyIfChanged(provider);
        using var answered = provider.Respond(new HttpRequestMessage(HttpMethod.Get, new Uri("https://provider.example.com/Users")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(throttled.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(answered.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
    }

    [Test]
    public void ApplyIfChanged_FileRewrittenEmpty_RestoresNormalBehaviour()
    {
        var provider = new MockScimProvider();
        var behaviour = new ScimTestProviderBehaviourFile(_path, NullLogger.Instance);
        File.WriteAllText(_path, """{ "bulkEndpointStatus": 501, "throttleRequests": 5, "throttleRetryAfterSeconds": 6 }""");
        behaviour.ApplyIfChanged(provider);

        File.WriteAllText(_path, "{}");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddSeconds(5));
        behaviour.ApplyIfChanged(provider);
        using var response = provider.Respond(new HttpRequestMessage(HttpMethod.Get, new Uri("https://provider.example.com/Users")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Options.BulkEndpointStatus, Is.Null);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
    }

    [Test]
    public void ApplyIfChanged_NoFile_LeavesTheProviderAlone()
    {
        var provider = new MockScimProvider();

        new ScimTestProviderBehaviourFile(_path, NullLogger.Instance).ApplyIfChanged(provider);

        Assert.That(provider.Options.BulkEndpointStatus, Is.Null);
    }

    [Test]
    public void ApplyIfChanged_UnreadableFile_LeavesTheProviderAlone()
    {
        var provider = new MockScimProvider();
        File.WriteAllText(_path, "not json");

        Assert.That(() => new ScimTestProviderBehaviourFile(_path, NullLogger.Instance).ApplyIfChanged(provider), Throws.Nothing,
            "a half-written file must not take the provider down mid-scenario");
    }
}
