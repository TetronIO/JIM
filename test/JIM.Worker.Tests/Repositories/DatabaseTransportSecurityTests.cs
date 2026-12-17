// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.PostgresData;
using Npgsql;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// The TLS settings for JIM's own database connection (#3240): JIM_DB_SSL_MODE and JIM_DB_SSL_ROOT_CERT.
/// </summary>
[TestFixture]
public class DatabaseTransportSecurityTests
{
    private const string RootCertificatePath = "/etc/jim/database-tls/ca.crt";

    private static bool AnyFileExists(string _) => true;

    [Test]
    public void Parse_ModeNotSet_DefaultsToPrefer()
    {
        var settings = DatabaseTransportSecurity.Parse(null, null, AnyFileExists);

        Assert.That(settings.Mode, Is.EqualTo(SslMode.Prefer));
        Assert.That(settings.RootCertificate, Is.Null);
        Assert.That(settings.IsVerified, Is.False);
    }

    [Test]
    public void Parse_ModeBlank_DefaultsToPrefer()
    {
        var settings = DatabaseTransportSecurity.Parse("  ", null, AnyFileExists);

        Assert.That(settings.Mode, Is.EqualTo(SslMode.Prefer));
    }

    [TestCase("Disable", SslMode.Disable)]
    [TestCase("allow", SslMode.Allow)]
    [TestCase("PREFER", SslMode.Prefer)]
    [TestCase("Require", SslMode.Require)]
    [TestCase("verifyca", SslMode.VerifyCA)]
    [TestCase(" VerifyFull ", SslMode.VerifyFull)]
    public void Parse_KnownMode_IsAcceptedWhateverItsCase(string value, SslMode expected)
    {
        var settings = DatabaseTransportSecurity.Parse(value, null, AnyFileExists);

        Assert.That(settings.Mode, Is.EqualTo(expected));
    }

    [TestCase("verify-full")]
    [TestCase("3")]
    [TestCase("true")]
    public void Parse_UnknownMode_ThrowsNamingTheSettingAndTheAllowedValues(string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => DatabaseTransportSecurity.Parse(value, null, AnyFileExists));

        Assert.That(exception!.Message, Does.Contain(Constants.Config.DatabaseSslMode));
        Assert.That(exception.Message, Does.Contain("VerifyFull"));
    }

    [TestCase("VerifyCA")]
    [TestCase("VerifyFull")]
    public void Parse_VerifyingMode_IsVerified(string value)
    {
        var settings = DatabaseTransportSecurity.Parse(value, RootCertificatePath, AnyFileExists);

        Assert.That(settings.IsVerified, Is.True);
        Assert.That(settings.RootCertificate, Is.EqualTo(RootCertificatePath));
    }

    [Test]
    public void Parse_VerifyFullWithoutRootCertificate_IsAllowedAndUsesTheSystemTrustStore()
    {
        var settings = DatabaseTransportSecurity.Parse("VerifyFull", null, AnyFileExists);

        Assert.That(settings.IsVerified, Is.True);
        Assert.That(settings.RootCertificate, Is.Null);
    }

    [TestCase("Disable")]
    [TestCase("Prefer")]
    [TestCase("Require")]
    [TestCase(null)]
    public void Parse_RootCertificateWithANonVerifyingMode_Throws(string? mode)
    {
        // Npgsql ignores a root certificate unless it verifies, so a root certificate with any other mode means the
        // administrator believes the connection is verified when it is not.
        var exception = Assert.Throws<InvalidOperationException>(() => DatabaseTransportSecurity.Parse(mode, RootCertificatePath, AnyFileExists));

        Assert.That(exception!.Message, Does.Contain(Constants.Config.DatabaseSslRootCertificate));
        Assert.That(exception.Message, Does.Contain(Constants.Config.DatabaseSslMode));
    }

    [Test]
    public void Parse_RootCertificateFileMissing_ThrowsNamingThePath()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => DatabaseTransportSecurity.Parse("VerifyFull", RootCertificatePath, _ => false));

        Assert.That(exception!.Message, Does.Contain(RootCertificatePath));
        Assert.That(exception.Message, Does.Contain(Constants.Config.DatabaseSslRootCertificate));
    }

    [Test]
    public void AppendTo_VerifyFullWithRootCertificate_AddsBothToTheConnectionString()
    {
        var settings = DatabaseTransportSecurity.Parse("VerifyFull", RootCertificatePath, AnyFileExists);

        var connectionString = DatabaseTransportSecurity.AppendTo("Host=jim.database;Database=jim", settings);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.That(builder.Host, Is.EqualTo("jim.database"));
        Assert.That(builder.SslMode, Is.EqualTo(SslMode.VerifyFull));
        Assert.That(builder.RootCertificate, Is.EqualTo(RootCertificatePath));
    }

    [Test]
    public void AppendTo_RootCertificatePathWithASemicolon_IsQuotedRatherThanSplittingTheConnectionString()
    {
        var settings = DatabaseTransportSecurity.Parse("VerifyFull", "/etc/jim/odd;name/ca.crt", AnyFileExists);

        var connectionString = DatabaseTransportSecurity.AppendTo("Host=jim.database;Database=jim", settings);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.That(builder.RootCertificate, Is.EqualTo("/etc/jim/odd;name/ca.crt"));
        Assert.That(builder.Database, Is.EqualTo("jim"));
    }

    [Test]
    public void AppendTo_ModeNotSet_AddsPreferSoTheBehaviourIsExplicit()
    {
        var settings = DatabaseTransportSecurity.Parse(null, null, AnyFileExists);

        var connectionString = DatabaseTransportSecurity.AppendTo("Host=jim.database;Database=jim", settings);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.That(builder.SslMode, Is.EqualTo(SslMode.Prefer));
        Assert.That(builder.RootCertificate, Is.Null);
    }

    [TestCase(null)]
    [TestCase("Disable")]
    [TestCase("Prefer")]
    [TestCase("Require")]
    public void DescribeForLog_NotVerified_IsAWarningNamingTheSetting(string? mode)
    {
        var settings = DatabaseTransportSecurity.Parse(mode, null, AnyFileExists);

        var (isWarning, message) = DatabaseTransportSecurity.DescribeForLog(settings);

        Assert.That(isWarning, Is.True);
        Assert.That(message, Does.Contain(Constants.Config.DatabaseSslMode));
    }

    [TestCase("VerifyCA")]
    [TestCase("VerifyFull")]
    public void DescribeForLog_Verified_IsNotAWarning(string mode)
    {
        var settings = DatabaseTransportSecurity.Parse(mode, RootCertificatePath, AnyFileExists);

        var (isWarning, _) = DatabaseTransportSecurity.DescribeForLog(settings);

        Assert.That(isWarning, Is.False);
    }

    [Test]
    [NonParallelizable]
    public void BuildConnectionString_SslSettingsInTheEnvironment_AreApplied()
    {
        TestUtilities.SetEnvironmentVariables();
        var rootCertificate = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable(Constants.Config.DatabaseSslMode, "VerifyFull");
            Environment.SetEnvironmentVariable(Constants.Config.DatabaseSslRootCertificate, rootCertificate);

            var builder = new NpgsqlConnectionStringBuilder(JimDbContext.BuildConnectionString());
            var listenerBuilder = new NpgsqlConnectionStringBuilder(JimDbContext.BuildListenerConnectionString());

            Assert.That(builder.SslMode, Is.EqualTo(SslMode.VerifyFull));
            Assert.That(builder.RootCertificate, Is.EqualTo(rootCertificate));
            Assert.That(listenerBuilder.SslMode, Is.EqualTo(SslMode.VerifyFull));
            Assert.That(listenerBuilder.RootCertificate, Is.EqualTo(rootCertificate));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Constants.Config.DatabaseSslMode, null);
            Environment.SetEnvironmentVariable(Constants.Config.DatabaseSslRootCertificate, null);
            File.Delete(rootCertificate);
        }
    }
}
