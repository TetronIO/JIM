// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JIM.Models.Operations;
using JIM.Web.Services;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// The latest reading of when JIM's certificates expire, shared by the portal's notice, the Operations page and the
/// API, so none of them reads a certificate file or opens a connection to the database on a page load.
/// </summary>
[TestFixture]
public class CertificateExpiryMonitorTests
{
    private List<CertificateExpiry> _next = [];
    private int _checks;

    [SetUp]
    public void SetUp()
    {
        _next = [];
        _checks = 0;
    }

    [Test]
    public void Current_BeforeAnyCheck_IsEmptyAndNeverChecked()
    {
        var monitor = NewMonitor();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(monitor.Current, Is.Empty);
            Assert.That(monitor.CheckedAt, Is.Null);
        }
    }

    [Test]
    public async Task CheckAsync_HoldsWhatItReadAsCurrentAsync()
    {
        var monitor = NewMonitor();
        _next = [Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days)];

        await monitor.CheckAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(monitor.Current.Select(c => c.Status), Is.EqualTo(new[] { CertificateExpiryStatus.Within30Days }));
            Assert.That(monitor.CheckedAt, Is.Not.Null);
            Assert.That(_checks, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task CheckAsync_CheckFails_KeepsWhatItLastReadAsync()
    {
        var fail = false;
        var monitor = new CertificateExpiryMonitor(_ =>
        {
            if (fail)
                throw new InvalidOperationException("The database is unavailable.");
            return Task.FromResult(new List<CertificateExpiry> { Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within7Days) });
        });
        await monitor.CheckAsync(CancellationToken.None);
        fail = true;

        await monitor.CheckAsync(CancellationToken.None);

        Assert.That(monitor.Current.Select(c => c.Status), Is.EqualTo(new[] { CertificateExpiryStatus.Within7Days }));
    }

    [Test]
    public void StageChanges_FirstReading_ReportsEveryCertificateNotValid()
    {
        var current = new List<CertificateExpiry>
        {
            Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Valid),
            Expiry(JimCertificate.DatabaseServer, CertificateExpiryStatus.Within60Days),
            Expiry(JimCertificate.DatabaseCertificateAuthority, CertificateExpiryStatus.Unavailable)
        };

        var changes = CertificateExpiryMonitor.StageChanges([], current);

        Assert.That(changes.Select(c => c.Certificate),
            Is.EqualTo(new[] { JimCertificate.DatabaseServer, JimCertificate.DatabaseCertificateAuthority }));
    }

    [Test]
    public void StageChanges_SameStageAsBefore_ReportsNothing()
    {
        var previous = new List<CertificateExpiry> { Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days) };
        var current = new List<CertificateExpiry> { Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days) };

        Assert.That(CertificateExpiryMonitor.StageChanges(previous, current), Is.Empty);
    }

    [Test]
    public void StageChanges_IntoAMoreUrgentStage_ReportsIt()
    {
        var previous = new List<CertificateExpiry> { Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days) };
        var current = new List<CertificateExpiry> { Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within7Days) };

        Assert.That(CertificateExpiryMonitor.StageChanges(previous, current).Select(c => c.Status),
            Is.EqualTo(new[] { CertificateExpiryStatus.Within7Days }));
    }

    [Test]
    public void StageChanges_RenewedBackToValid_ReportsIt()
    {
        var previous = new List<CertificateExpiry> { Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within7Days) };
        var current = new List<CertificateExpiry> { Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Valid) };

        Assert.That(CertificateExpiryMonitor.StageChanges(previous, current).Select(c => c.Status),
            Is.EqualTo(new[] { CertificateExpiryStatus.Valid }));
    }

    private CertificateExpiryMonitor NewMonitor() => new(_ =>
    {
        _checks++;
        return Task.FromResult(_next);
    });

    private static CertificateExpiry Expiry(JimCertificate certificate, CertificateExpiryStatus status) => new()
    {
        Certificate = certificate,
        Status = status,
        Location = "/run/jim-tls/tls.crt"
    };
}
