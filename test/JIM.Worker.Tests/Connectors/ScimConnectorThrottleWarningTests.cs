// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using JIM.Connectors.SCIM;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.TestScimServiceProvider;
using Serilog;
using static JIM.Worker.Tests.Connectors.ScimExportTestObjects;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The SCIM Connector hands JIM the waits a service provider asked for, after each call, and leaves JIM to decide whether
/// they are worth a warning (#1468); and it warns when it gives up on a Bulk endpoint the provider advertises.
/// </summary>
[TestFixture]
public class ScimConnectorThrottleWarningTests
{
    private ILogger _logger = null!;

    [SetUp]
    public void SetUp() => _logger = new LoggerConfiguration().CreateLogger();

    [TearDown]
    public void TearDown() => (_logger as IDisposable)?.Dispose();

    [Test]
    public async Task ImportAsync_ProviderMadeJimWait_ReportsEachWaitOnceAsync()
    {
        var progress = new RecordingConnectorProgress();

        await ScimImportRunner.RunAsync(
            new StubbedTransportScimConnector(ThrottledOnce(ScimPhaseTestData.Respond, retryAfterSeconds: 60), maximumRetries: 3),
            ScimPhaseTestData.ConnectedSystem(), FullImport(), _logger, progress: progress);

        Assert.That(progress.Throttling, Is.EqualTo(new[] { (1, TimeSpan.FromSeconds(60)) }),
            "the raw figures, once: JIM adds them up and decides whether they are worth a warning");
    }

    [Test]
    public async Task ImportAsync_ProviderNeverThrottled_ReportsNothingAsync()
    {
        var progress = new RecordingConnectorProgress();

        await ScimImportRunner.RunAsync(
            new StubbedTransportScimConnector(ScimPhaseTestData.Provider(), maximumRetries: 3),
            ScimPhaseTestData.ConnectedSystem(), FullImport(), _logger, progress: progress);

        Assert.That(progress.Throttling, Is.Empty);
    }

    [Test]
    public async Task ExportAsync_ProviderMadeJimWait_ReportsTheWaitAsync()
    {
        var provider = new MockScimProvider();
        var progress = new RecordingConnectorProgress();

        await ExportAsync(ThrottledOnce(provider.Respond, retryAfterSeconds: 45), progress, settings: []);

        Assert.That(progress.Throttling, Is.EqualTo(new[] { (1, TimeSpan.FromSeconds(45)) }));
    }

    [Test]
    public async Task ExportAsync_ProviderAdvertisesBulkButHasNoEndpoint_WarnsThatBulkWasGivenUpAsync()
    {
        var provider = new MockScimProvider();
        provider.Options.SupportsBulk = true;
        provider.Options.BulkEndpointStatus = HttpStatusCode.NotImplemented;
        var progress = new RecordingConnectorProgress();

        await ExportAsync(provider.CreateHandler(), progress, BulkEnabled());

        var warning = progress.Warnings.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning.Key, Is.EqualTo("ScimBulkUnavailable"));
            Assert.That(warning.English, Does.Contain("Use Bulk Operations"), "the warning names the setting that stops it happening");
        }
    }

    [Test]
    public async Task ExportAsync_BulkWorks_DoesNotWarnAsync()
    {
        var provider = new MockScimProvider();
        provider.Options.SupportsBulk = true;
        var progress = new RecordingConnectorProgress();

        await ExportAsync(provider.CreateHandler(), progress, BulkEnabled());

        Assert.That(progress.Warnings, Is.Empty);
    }

    #region Helpers

    private static ConnectedSystemRunProfile FullImport() =>
        new() { Name = "Full Import", RunType = ConnectedSystemRunType.FullImport, PageSize = 2 };

    /// <summary>The provider's own answers, except that the first request is refused with 429 and a <c>Retry-After</c>.</summary>
    private static StubHttpMessageHandler ThrottledOnce(Func<HttpRequestMessage, HttpResponseMessage> respond, int retryAfterSeconds) =>
        new((request, call) =>
        {
            if (call != 1)
                return Task.FromResult(respond(request));

            var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            throttled.Headers.TryAddWithoutValidation("Retry-After", retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Task.FromResult(throttled);
        });

    private static List<ConnectedSystemSettingValue> BulkEnabled() =>
    [
        new ConnectedSystemSettingValue
        {
            Setting = new ConnectorDefinitionSetting { Name = ScimConnectorConstants.SettingUseBulkOperations },
            CheckboxValue = true
        }
    ];

    private static async Task ExportAsync(StubHttpMessageHandler handler, RecordingConnectorProgress progress, List<ConnectedSystemSettingValue> settings)
    {
        var connector = new StubbedTransportScimConnector(handler, maximumRetries: 3);
        connector.OpenExportConnection(settings, persistedConnectorData: null);
        try
        {
            var user = ObjectType("User");
            await connector.ExportAsync(
                [Create(user, Change("userName", user, "ada", PendingExportAttributeChangeType.Add)),
                 Create(user, Change("userName", user, "grace", PendingExportAttributeChangeType.Add))],
                CancellationToken.None, progress);
        }
        finally
        {
            connector.CloseExportConnection();
        }
    }

    #endregion
}
