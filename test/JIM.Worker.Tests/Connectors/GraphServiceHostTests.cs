// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using JIM.TestGraphService;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using NUnit.Framework;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The stand-in Microsoft Graph service's host relays the simulated tenant's answers over a real socket, as Scenario 040's
/// container does. What the tenant answers is only half of it: a header the host fails to relay never reaches JIM. It
/// dropped every header once, so a throttled request's <c>Retry-After</c> was lost and JIM backed off on its own clock
/// instead of waiting as asked (#1468).
/// </summary>
[TestFixture]
public class GraphServiceHostTests
{
    [Test]
    public async Task Throttled_GraphRequest_ReachesTheCallerWithItsRetryAfterAsync()
    {
        var tenant = new MockGraphTenant();
        tenant.ThrottleNextRequests(1, TimeSpan.FromSeconds(6));

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        // Port 0 has the operating system choose, so fixtures running at the same time never collide.
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapGraphService(tenant);
        await app.StartAsync();

        try
        {
            using var client = new HttpClient();
            using var response = await client.GetAsync(new Uri(new Uri(app.Urls.Single()), "/v1.0/users"));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
                Assert.That(response.Headers.RetryAfter?.Delta, Is.EqualTo(TimeSpan.FromSeconds(6)),
                    "the wait the tenant asked for must reach the caller, or JIM backs off on its own clock instead");
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
