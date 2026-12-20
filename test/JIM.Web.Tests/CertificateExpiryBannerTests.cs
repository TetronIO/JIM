// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using Bunit;
using JIM.Models.Operations;
using JIM.Web.Models;
using JIM.Web.Services;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The certificate expiry notice above every page (#3259): it waits for the browser's dismissals before showing
/// anything, remembers a dismissal, and never offers to dismiss an expired certificate's notice.
/// </summary>
[TestFixture]
public class CertificateExpiryBannerTests : JimComponentTestContext
{
    private FakeUserPreferenceService _preferences = null!;
    private StubMonitor _monitor = null!;

    [SetUp]
    public void SetUpServices()
    {
        _preferences = new FakeUserPreferenceService();
        _monitor = new StubMonitor();
        Services.AddSingleton<IUserPreferenceService>(_preferences);
        Services.AddSingleton<ICertificateExpiryMonitor>(_monitor);
    }

    [Test]
    public void Render_CertificateDue_ShowsOneNotice()
    {
        _monitor.Current = [Expiry(CertificateExpiryStatus.Within30Days, 20)];

        var cut = Render<CertificateExpiryBanner>();

        cut.WaitForAssertion(() => Assert.That(cut.FindComponents<MudAlert>(), Has.Count.EqualTo(1)));
    }

    [Test]
    public void Render_NothingDue_ShowsNothing()
    {
        _monitor.Current = [Expiry(CertificateExpiryStatus.Valid, 200)];

        var cut = Render<CertificateExpiryBanner>();

        Assert.That(cut.FindComponents<MudAlert>(), Is.Empty);
    }

    [Test]
    public void Render_DismissedInThisBrowserAtThisStage_ShowsNothing()
    {
        var due = Expiry(CertificateExpiryStatus.Within30Days, 20);
        _monitor.Current = [due];
        _preferences.DismissedCertificateNotices = [CertificateExpiryDisplay.DismissKey(due)];

        var cut = Render<CertificateExpiryBanner>();

        Assert.That(cut.FindComponents<MudAlert>(), Is.Empty);
    }

    [Test]
    public async Task Dismiss_HidesTheNoticeAndRemembersItAsync()
    {
        var due = Expiry(CertificateExpiryStatus.Within30Days, 20);
        _monitor.Current = [due];
        var cut = Render<CertificateExpiryBanner>();
        cut.WaitForAssertion(() => Assert.That(cut.FindComponents<MudAlert>(), Has.Count.EqualTo(1)));

        var alert = cut.FindComponent<MudAlert>();
        await cut.InvokeAsync(() => alert.Instance.CloseIconClicked.InvokeAsync(alert.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindComponents<MudAlert>(), Is.Empty);
            Assert.That(_preferences.DismissedCertificateNotices, Is.EqualTo(new[] { CertificateExpiryDisplay.DismissKey(due) }));
        }
    }

    [Test]
    public void Render_Expired_OffersNoWayToDismiss()
    {
        _monitor.Current = [Expiry(CertificateExpiryStatus.Expired, -3)];

        var cut = Render<CertificateExpiryBanner>();

        cut.WaitForAssertion(() => Assert.That(cut.FindComponent<MudAlert>().Instance.ShowCloseIcon, Is.False));
    }

    [TestCase("en-GB", "/admin/operations?t=certificates")]
    [TestCase("fr", "/admin/operations?t=certificats")]
    public void Render_CertificatesLink_OpensTheCertificatesTabInTheViewersLanguage(string culture, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            _monitor.Current = [Expiry(CertificateExpiryStatus.Within30Days, 20)];

            var cut = Render<CertificateExpiryBanner>();

            cut.WaitForAssertion(() => Assert.That(
                cut.FindComponents<MudLink>().Select(l => l.Instance.Href),
                Does.Contain(expected)));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static CertificateExpiry Expiry(CertificateExpiryStatus status, int days) => new()
    {
        Certificate = JimCertificate.WebServer,
        Status = status,
        Location = "/run/jim-tls/tls.crt",
        NotAfter = DateTime.UtcNow.Date.AddDays(days),
        DaysRemaining = days,
        FingerprintSha256 = "AB12",
        IssuedByInstaller = true,
        RenewalCommand = "sudo /opt/jim/setup.sh --renew-certificate"
    };

    private sealed class StubMonitor : ICertificateExpiryMonitor
    {
        public IReadOnlyList<CertificateExpiry> Current { get; set; } = [];

        public DateTime? CheckedAt { get; set; } = DateTime.UtcNow;
    }
}
