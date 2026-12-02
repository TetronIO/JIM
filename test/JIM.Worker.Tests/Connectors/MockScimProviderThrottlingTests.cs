// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using JIM.TestScimServiceProvider;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The test service provider can be told to throttle its next few requests, as a rate-limited provider does, so
/// Scenario 015 can prove a throttled run says so on its Activity (#1468).
/// </summary>
[TestFixture]
public class MockScimProviderThrottlingTests
{
    [Test]
    public void Respond_ThrottlingTheNextTwoRequests_RefusesThemWithRetryAfterThenAnswers()
    {
        var provider = new MockScimProvider();
        provider.ThrottleNextRequests(2, TimeSpan.FromSeconds(6));

        using var first = provider.Respond(Get("Users"));
        using var second = provider.Respond(Get("Users"));
        using var third = provider.Respond(Get("Users"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(first.Headers.RetryAfter?.Delta, Is.EqualTo(TimeSpan.FromSeconds(6)));
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(third.StatusCode, Is.EqualTo(HttpStatusCode.OK), "only the requests asked for are throttled");
        }
    }

    [Test]
    public void Respond_NothingThrottled_Answers()
    {
        using var response = new MockScimProvider().Respond(Get("Users"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public void ThrottleNextRequests_Zero_StopsThrottling()
    {
        var provider = new MockScimProvider();
        provider.ThrottleNextRequests(5, TimeSpan.FromSeconds(1));

        provider.ThrottleNextRequests(0, TimeSpan.Zero);
        using var response = provider.Respond(Get("Users"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    private static HttpRequestMessage Get(string path) =>
        new(HttpMethod.Get, new Uri($"https://provider.example.com/scim/v2/{path}"));
}
