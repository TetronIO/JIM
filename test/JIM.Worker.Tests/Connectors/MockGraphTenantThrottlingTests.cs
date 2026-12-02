// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using JIM.TestGraphService;
using NUnit.Framework;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The stand-in Microsoft Graph service can be told to throttle its next few Graph requests, as Graph does, so Scenario
/// 040 can prove a throttled Entra ID run says so on its Activity (#1468). Token requests are never throttled: Graph's
/// throttling is Graph's, and refusing the sign-in would fail the run rather than slow it.
/// </summary>
[TestFixture]
public class MockGraphTenantThrottlingTests
{
    [Test]
    public void Respond_ThrottlingTheNextTwoRequests_RefusesThemWithRetryAfterThenAnswers()
    {
        var tenant = new MockGraphTenant();
        tenant.ThrottleNextRequests(2, TimeSpan.FromSeconds(6));

        using var first = tenant.Respond(GraphGet("users"));
        using var second = tenant.Respond(GraphGet("users"));
        using var third = tenant.Respond(GraphGet("users"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(first.Headers.RetryAfter?.Delta, Is.EqualTo(TimeSpan.FromSeconds(6)));
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(third.StatusCode, Is.EqualTo(HttpStatusCode.OK), "only the requests asked for are throttled");
        }
    }

    [Test]
    public void Respond_TokenRequestWhileThrottling_IsAnsweredAndDoesNotUseUpTheThrottle()
    {
        var tenant = new MockGraphTenant();
        tenant.ThrottleNextRequests(1, TimeSpan.FromSeconds(6));

        using var token = tenant.Respond(new HttpRequestMessage(HttpMethod.Post,
            "https://login.microsoftonline.com/7a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a5b/oauth2/v2.0/token"));
        using var graph = tenant.Respond(GraphGet("users"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(token.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(graph.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        }
    }

    [Test]
    public void ThrottleNextRequests_Zero_StopsThrottling()
    {
        var tenant = new MockGraphTenant();
        tenant.ThrottleNextRequests(5, TimeSpan.FromSeconds(1));

        tenant.ThrottleNextRequests(0, TimeSpan.Zero);
        using var response = tenant.Respond(GraphGet("users"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    private static HttpRequestMessage GraphGet(string path) =>
        new(HttpMethod.Get, $"https://graph.microsoft.com/v1.0/{path}");
}
