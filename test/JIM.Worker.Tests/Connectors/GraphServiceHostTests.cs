// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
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

        await using var app = await StartAsync(tenant);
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

    /// <summary>
    /// The harness's lag controls (#3220), as a scenario would use them: set a lag, write through Graph, read the earlier
    /// value, catch the tenant up, read the change, and have it fall behind again.
    /// </summary>
    [Test]
    public async Task LagControls_SetCatchUpAndFallBehind_DecideWhatAGraphReadAnswersAsync()
    {
        var tenant = new MockGraphTenant { RecordsWrites = true };
        tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");

        await using var app = await StartAsync(tenant);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            using var set = await client.PostAsJsonAsync($"{GraphServiceHost.ControlPath}/lag", new { properties = true });
            var setStatus = await ReadAsync(set);
            using var patch = await client.PatchAsJsonAsync("/v1.0/users/u1", new { jobTitle = "Senior Analyst" });
            var behind = await JobTitleAsync(client);
            var status = JsonNode.Parse(await client.GetStringAsync($"{GraphServiceHost.ControlPath}/lag"))!;

            using var catchUp = await client.PostAsync($"{GraphServiceHost.ControlPath}/lag/catch-up", null);
            var caughtUp = await ReadAsync(catchUp);
            var current = await JobTitleAsync(client);

            using var fallBehind = await client.PostAsJsonAsync($"{GraphServiceHost.ControlPath}/lag/fall-behind", new { reads = 1 });
            var fellBehind = await ReadAsync(fallBehind);
            var behindAgain = await JobTitleAsync(client);
            var currentAgain = await JobTitleAsync(client);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(patch.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "arrange: Graph accepted the write");
                Assert.That((bool?)setStatus["lag"]?["properties"], Is.True, "the control answers with the lag it set");
                Assert.That(behind, Is.EqualTo("Analyst"), "a read answers from before the write");
                Assert.That((int?)status["objectsBehind"], Is.EqualTo(1), "the harness can see what is held back");
                Assert.That((int?)caughtUp["objectsBehind"], Is.EqualTo(1), "catching up says what had been held back");
                Assert.That(current, Is.EqualTo("Senior Analyst"), "once caught up, a read answers the write");
                Assert.That((int?)fellBehind["objectsBehind"], Is.EqualTo(1));
                Assert.That(behindAgain, Is.EqualTo("Analyst"), "having fallen behind again, the next read answers from before the write");
                Assert.That(currentAgain, Is.EqualTo("Senior Analyst"), "for the one read asked");
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task<string?> JobTitleAsync(HttpClient client) =>
        (string?)JsonNode.Parse(await client.GetStringAsync("/v1.0/users/u1?$select=jobTitle"))!["jobTitle"];

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.RequestMessage?.RequestUri?.AbsolutePath);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private static async Task<WebApplication> StartAsync(MockGraphTenant tenant)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        // Port 0 has the operating system choose, so fixtures running at the same time never collide.
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGraphService(tenant);
        await app.StartAsync();
        return app;
    }
}
