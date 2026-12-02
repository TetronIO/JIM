// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using JIM.Connectors.Graph;
using JIM.Models.Staging;
using JIM.TestGraphService;
using Serilog;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The Microsoft Entra ID Connector hands JIM the waits Microsoft Graph asked for, after each call, and leaves JIM to
/// decide whether they are worth a warning on the Activity (#1468), as the SCIM Connector does.
/// </summary>
[TestFixture]
public class GraphConnectorThrottleReportingTests
{
    private ILogger _logger = null!;

    [SetUp]
    public void SetUp() => _logger = new LoggerConfiguration().CreateLogger();

    [TearDown]
    public void TearDown() => (_logger as IDisposable)?.Dispose();

    [Test]
    public async Task ImportAsync_GraphMadeJimWait_ReportsTheWaitAsync()
    {
        var tenant = new MockGraphTenant();
        tenant.AddUser("ada-id", "Ada Lovelace");
        var progress = new RecordingConnectorProgress();

        await ImportAsync(ThrottledOnce(tenant, retryAfterSeconds: 30), progress);

        Assert.That(progress.Throttling, Is.EqualTo(new[] { (1, TimeSpan.FromSeconds(30)) }));
    }

    [Test]
    public async Task ImportAsync_GraphNeverThrottled_ReportsNothingAsync()
    {
        var tenant = new MockGraphTenant();
        tenant.AddUser("ada-id", "Ada Lovelace");
        var progress = new RecordingConnectorProgress();

        await ImportAsync(new StubHttpMessageHandler(tenant.Respond), progress);

        Assert.That(progress.Throttling, Is.Empty);
    }

    #region Helpers

    /// <summary>The tenant's own answers, except that the first request to Graph itself is refused with 429.</summary>
    private static StubHttpMessageHandler ThrottledOnce(MockGraphTenant tenant, int retryAfterSeconds)
    {
        var throttled = 0;
        return new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.Host != "graph.microsoft.com" || Interlocked.Exchange(ref throttled, 1) == 1)
                return tenant.Respond(request);

            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        });
    }

    private async Task ImportAsync(StubHttpMessageHandler handler, RecordingConnectorProgress progress)
    {
        var connectedSystem = new ConnectedSystem
        {
            Name = "Entra ID",
            ObjectTypes = [new ConnectedSystemObjectType { Id = 1, Name = "user", Selected = true }],
            SettingValues =
            [
                new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingTenantId }, StringValue = "7a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a5b" },
                new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingClientId }, StringValue = "1c2d3e4f-5a6b-4c7d-8e9f-a0b1c2d3e4f5" },
                new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingAuthenticationMethod }, StringValue = GraphConnectorConstants.AuthMethodClientSecret },
                new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingClientSecret }, StringEncryptedValue = "client-secret-value" }
            ]
        };
        var runProfile = new ConnectedSystemRunProfile { Name = "Full Import", RunType = ConnectedSystemRunType.FullImport, PageSize = 100 };
        var connector = new StubbedTransportGraphConnector(handler, maxRetries: 3);
        connector.OpenImportConnection(connectedSystem.SettingValues, null, _logger);
        try
        {
            var tokens = new List<ConnectedSystemPaginationToken>();
            for (var page = 0; page < 20; page++)
            {
                var result = await connector.ImportAsync(connectedSystem, runProfile, tokens, null, _logger, CancellationToken.None, progress);
                if (result.PaginationTokens.Count == 0)
                    return;
                tokens = result.PaginationTokens;
            }

            Assert.Fail("The import did not finish within 20 pages.");
        }
        finally
        {
            connector.CloseImportConnection();
        }
    }

    #endregion
}
