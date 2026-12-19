// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Utilities.Tests;

public class OpenSslFipsProbeTests
{
    [Test]
    public void Read_OpenSslInItsDefaultConfiguration_ReadsTheDefaultProviderAndNoFips()
    {
        // The test host's OpenSSL runs in its ordinary configuration. FIPS mode itself is proved against JIM's images by
        // the FIPS-mode check (test/ci/fips), which reads the same probe through each service's heartbeat.
        Assume.That(OperatingSystem.IsLinux(), "The probe reads OpenSSL 3, which .NET uses on Linux only.");
        Assume.That(Environment.GetEnvironmentVariable("OPENSSL_CONF"), Is.Null.Or.Empty, "OPENSSL_CONF changes the configuration this test expects.");

        var reading = OpenSslFipsProbe.Read();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.DefaultProviderActive, Is.True);
            Assert.That(reading.FipsProviderActive, Is.False);
            Assert.That(reading.FipsPropertyDefault, Is.False);
            Assert.That(reading.FipsProviderVersion, Is.Null);
        }
    }

    [Test]
    public void Read_CalledTwice_ReadsTheSame()
    {
        Assume.That(OperatingSystem.IsLinux(), "The probe reads OpenSSL 3, which .NET uses on Linux only.");

        Assert.That(OpenSslFipsProbe.Read(), Is.EqualTo(OpenSslFipsProbe.Read()));
    }
}
