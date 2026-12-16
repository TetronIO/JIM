// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Graph;
using JIM.Connectors.Http;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.TestGraphService;
using Serilog;

namespace JIM.Workflow.Tests.Harness;

/// <summary>
/// The Microsoft Entra ID Connector as it ships, with one thing replaced: its requests are answered in process by the
/// simulated tenant the integration stack serves as a stand-in for Microsoft Graph (<see cref="MockGraphTenant"/>),
/// rather than sent over a socket. Authentication, paging, batching, the import and the export are the product's own.
/// <para>
/// Every wait the Connector takes (before reading an object again, before sending a write again, for a token) returns
/// at once, so a workflow test takes the paths that wait for Graph to catch up without waiting itself.
/// </para>
/// </summary>
internal sealed class InProcessGraphConnector : GraphConnector
{
    private readonly TenantHandler _handler;

    public InProcessGraphConnector(MockGraphTenant tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        _handler = new TenantHandler(tenant);
    }

    /// <summary>The setting values of a Connected System that signs in to the simulated tenant with a client secret.</summary>
    public static List<ConnectedSystemSettingValue> SettingValues() =>
    [
        new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingTenantId }, StringValue = "7a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a5b" },
        new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingClientId }, StringValue = "1c2d3e4f-5a6b-4c7d-8e9f-a0b1c2d3e4f5" },
        new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingAuthenticationMethod }, StringValue = GraphConnectorConstants.AuthMethodClientSecret },
        new() { Setting = new ConnectorDefinitionSetting { Name = GraphConnectorConstants.SettingClientSecret }, StringEncryptedValue = "client-secret-value" }
    ];

    internal override Task<GraphHttpClient> CreateClientAsync(List<ConnectedSystemSettingValue> settingValues, ILogger logger,
        GraphClientPurpose purpose = GraphClientPurpose.Run)
    {
        var httpClient = new HttpClient(_handler, disposeHandler: false);
        var authentication = GraphHttpClientFactory.CreateAuthentication(settingValues, new StoredInTheClear(), httpClient, out var owned, purpose: purpose,
            logger: logger, delay: (_, _) => Task.CompletedTask);
        GraphCloud.TryResolve(settingValues.SingleOrDefault(s => s.Setting.Name == GraphConnectorConstants.SettingCloud)?.StringValue, out var cloud);

        var client = new GraphHttpClient(
            httpClient,
            cloud,
            authentication,
            new HttpRetryPolicy(0, TimeSpan.Zero, TimeSpan.FromMinutes(5)),
            new GraphRequestPacer(GraphRequestPacer.WriteQuotaPerSecond, delay: (_, _) => Task.CompletedTask),
            logger,
            owned,
            delay: (_, _) => Task.CompletedTask,
            describeCertificateFailure: failure => DescribeCertificateRejection(settingValues, failure, logger));

        return Task.FromResult(client);
    }

    /// <summary>The test's client secret is not a secret and is stored as it is, so it is read as it is.</summary>
    private sealed class StoredInTheClear : ICredentialProtection
    {
        public string? Unprotect(string? protectedData) => protectedData;
    }

    /// <summary>Hands each request to the tenant, which answers it as Microsoft Entra ID's token service or Microsoft Graph would.</summary>
    private sealed class TenantHandler(MockGraphTenant tenant) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(tenant.Respond(request));
    }
}
