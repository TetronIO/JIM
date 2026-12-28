// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Sockets;
using JIM.Connectors.LDAP;
using JIM.Connectors.Resources;
using JIM.Models.Staging;
using Serilog;
using Serilog.Core;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// NTLM, the LDAP Connector's deprecated Authentication Type (#3299). .NET's LDAP client on Linux, which every JIM image
/// runs on, does not implement it: the bind fails inside the client and nothing is sent to the directory, whatever the
/// directory supports. A save with it could therefore never pass, so what JIM owes the administrator is the reason and
/// the remedy, on the setting at fault, rather than "An unknown authentication error occurred".
/// </summary>
[TestFixture]
public class LdapNtlmAuthenticationTests
{
    private const string AuthenticationTypeSetting = "Authentication Type";

    /// <summary>The LDAP client library's code for an authentication method it does not know (LDAP_AUTH_UNKNOWN).</summary>
    private const int AuthenticationMethodUnknownErrorCode = 86;

    private Logger _logger = null!;

    [SetUp]
    public void SetUp() => _logger = new LoggerConfiguration().CreateLogger();

    [TearDown]
    public void TearDown() => _logger.Dispose();

    [Test]
    public void ValidateSettingValues_NtlmSelected_RefusesTheAuthenticationTypeWithTheRemedy()
    {
        using var listener = Listen(out var port);
        using var connector = new LdapConnector();

        var results = connector.ValidateSettingValues(SettingValues(port, "NTLM"), _logger);

        var refusal = results.Single(result => !result.IsValid);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.ErrorDetail?.Key, Is.EqualTo(nameof(LdapConnectorMessages.Setting_Authentication_Type_NTLM_Deprecated)));
            Assert.That(refusal.SettingValue?.Setting.Name, Is.EqualTo(AuthenticationTypeSetting));
        }
    }

    [Test]
    public void ValidateSettingValues_NtlmSelectedAndTheDirectoryUnreachable_StillNamesTheAuthenticationType()
    {
        using var connector = new LdapConnector();

        var results = connector.ValidateSettingValues(SettingValues(UnusedLoopbackPort(), "NTLM"), _logger);

        Assert.That(results.Where(result => !result.IsValid).Select(result => result.ErrorDetail?.Key),
            Is.EqualTo(new[] { nameof(LdapConnectorMessages.Setting_Authentication_Type_NTLM_Deprecated) }),
            "no directory can make the choice work, so the connection is not worth testing until it is changed");
    }

    [Test]
    public void ValidateSettingValues_SimpleSelected_SaysNothingAboutNtlm()
    {
        using var connector = new LdapConnector();

        var results = connector.ValidateSettingValues(SettingValues(UnusedLoopbackPort(), "Simple"), _logger);

        Assert.That(results.Any(result => result.ErrorDetail?.Key == nameof(LdapConnectorMessages.Setting_Authentication_Type_NTLM_Deprecated)), Is.False);
    }

    /// <summary>
    /// A Connected System already holding NTLM meets it at its next run, not at a save, so the bind itself says so too.
    /// The type and code stay those the LDAP client raised, which is what retries and failure handling read.
    /// </summary>
    [Test]
    [Platform(Exclude = "Win", Reason = "Windows' LDAP client implements NTLM; JIM ships on Linux only.")]
    public void OpenImportConnection_NtlmSelected_FailsWithTheRemedyAndSendsTheDirectoryNothing()
    {
        using var listener = Listen(out var port);
        using var connector = new LdapConnector();

        var thrown = Assert.Throws<LdapException>(() => connector.OpenImportConnection(SettingValues(port, "NTLM"), null, _logger))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown.ErrorCode, Is.EqualTo(AuthenticationMethodUnknownErrorCode));
            Assert.That(thrown.Message, Does.Contain("NTLM"));
            Assert.That(thrown.Message, Does.Contain("Simple"));
            Assert.That(thrown.InnerException, Is.InstanceOf<LdapException>());
            Assert.That(BytesReceived(listener), Is.Zero,
                "if this fails, .NET's LDAP client has started sending an NTLM bind on Linux: revisit the refusal and the docs");
        }
    }

    [Test]
    public void GetSettings_AuthenticationType_SaysNtlmIsDeprecated()
    {
        using var connector = new LdapConnector();

        var setting = connector.GetSettings().Single(s => s.Name == AuthenticationTypeSetting);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Description, Does.Contain("deprecated"), "the REST API and PowerShell serve this description");
            Assert.That(setting.DropDownValues, Does.Contain("NTLM"), "the choice stays until JIM 2.0");
        }
    }

    private static List<ConnectedSystemSettingValue> SettingValues(int port, string authenticationType)
    {
        var settingValues = LdapsTestConnections.BuildSettingValues("127.0.0.1", port, useSecureConnection: false, @"CORP\svc-jim", "password");
        settingValues.Single(sv => sv.Setting.Name == AuthenticationTypeSetting).StringValue = authenticationType;
        return settingValues;
    }

    private static TcpListener Listen(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    /// <summary>A loopback port with nothing listening on it: bound, read, and released.</summary>
    private static int UnusedLoopbackPort()
    {
        using var listener = Listen(out var port);
        return port;
    }

    /// <summary>
    /// Everything sent over the connections the listener accepted. The connector has given up by the time this is called,
    /// so each connection is closed at the other end and reads to its end.
    /// </summary>
    private static int BytesReceived(TcpListener listener)
    {
        var total = 0;
        while (listener.Pending())
        {
            using var client = listener.AcceptTcpClient();
            client.ReceiveTimeout = 5000;
            var stream = client.GetStream();
            var buffer = new byte[1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                total += read;
        }

        return total;
    }
}
