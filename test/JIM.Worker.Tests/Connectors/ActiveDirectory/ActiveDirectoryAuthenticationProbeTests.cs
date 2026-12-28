// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using NUnit.Framework;
using Serilog;
using System.DirectoryServices.Protocols;

namespace JIM.Worker.Tests.Connectors.ActiveDirectory;

/// <summary>
/// The deprecated NTLM Authentication Type against a real domain controller, which supports NTLM (#3299). It fails in
/// .NET's LDAP client on Linux before anything reaches the directory; a failure of this probe means .NET now implements
/// it, and the reason JIM gives for refusing NTLM no longer holds.
/// </summary>
[TestFixture]
[Category(ActiveDirectoryLab.Category)]
public class ActiveDirectoryAuthenticationProbeTests
{
    private Serilog.Core.Logger _logger = null!;

    [SetUp]
    public void SetUp() => _logger = new LoggerConfiguration().CreateLogger();

    [TearDown]
    public void TearDown() => _logger.Dispose();

    [TestCase(true)]
    [TestCase(false)]
    public void OpenImportConnection_Ntlm_IsNotAttemptedByTheLdapClient(bool useSecureConnection)
    {
        var lab = ActiveDirectoryLab.Require();
        if (!useSecureConnection && lab.PlainPort == null)
            Assert.Ignore("JIM_TEST_AD_PLAIN_PORT not set; skipping the plain LDAP probe.");

        using var connector = ActiveDirectoryLab.NewConnector(lab);
        var settings = ActiveDirectoryLab.ConnectorSettings(lab, useSecureConnection, useSecureConnection ? lab.Port : lab.PlainPort);
        settings.Single(sv => sv.Setting.Name == "Authentication Type").StringValue = "NTLM";

        var exception = Assert.Throws<LdapException>(() => connector.OpenImportConnection(settings, null, _logger))!;

        TestContext.Out.WriteLine($"{(useSecureConnection ? "LDAPS" : "LDAP")}: {exception.ErrorCode}: {exception.InnerException?.Message}");
        Assert.That(exception.ErrorCode, Is.EqualTo(86), "the LDAP client library's own code (LDAP_AUTH_UNKNOWN), not the directory's answer");
    }
}
