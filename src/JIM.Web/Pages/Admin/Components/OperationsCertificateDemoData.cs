// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;

namespace JIM.Web.Pages.Admin.Components;

/// <summary>
/// The certificates the Operations page's Certificates tab shows in demo mode (<c>?d=true</c>, Development only), so the
/// tab and its badge can be judged with every column filled: JIM's HTTPS certificate from the installer and due for
/// renewal, and the database's certificate and authority from an organisation's own certificate authority, as a
/// deployment that brings its own database certificates has them. The lifetimes are what such an authority issues; the
/// installer's own are 365 days (HTTPS), 3,649 (database certificate) and 3,650 (its authority).
/// </summary>
public static class OperationsCertificateDemoData
{
    // i18n: exempt - Development-only demo fixture: certificate names, not portal text
    private const string IssuingAuthority = "CN=Panoply Issuing CA, O=Panoply Ltd, C=GB";

    public static List<CertificateExpiry> Build(DateTime now) =>
    [
        new()
        {
            Certificate = JimCertificate.WebServer,
            Status = CertificateExpiryStatus.Within30Days,
            Location = "/opt/jim/certs/jim.crt", // i18n: exempt - Development-only demo fixture: a file path
            Subject = "CN=jim.panoply.local", // i18n: exempt - Development-only demo fixture: a certificate subject
            Issuer = "CN=JIM certificate authority for jim.panoply.local, O=JIM", // i18n: exempt - Development-only demo fixture: a certificate issuer
            NotAfter = now.Date.AddDays(23),
            DaysRemaining = 23,
            FingerprintSha256 = "DEMO0001", // i18n: exempt - Development-only demo fixture: a fingerprint
            IssuedByInstaller = true,
            RenewalCommand = "sudo /opt/jim/setup.sh --renew-certificate", // i18n: exempt - a shell command, not portal text
            RenewalCommandAssumesDefaultLocation = true
        },
        new()
        {
            Certificate = JimCertificate.DatabaseServer,
            Status = CertificateExpiryStatus.Valid,
            Location = "jim.database:5432", // i18n: exempt - Development-only demo fixture: a host and port
            Subject = "CN=jim-db.panoply.local, O=Panoply Ltd", // i18n: exempt - Development-only demo fixture: a certificate subject
            Issuer = IssuingAuthority,
            NotAfter = now.Date.AddDays(287),
            DaysRemaining = 287,
            FingerprintSha256 = "DEMO0002", // i18n: exempt - Development-only demo fixture: a fingerprint
            IssuedByInstaller = false
        },
        new()
        {
            Certificate = JimCertificate.DatabaseCertificateAuthority,
            Status = CertificateExpiryStatus.Valid,
            Location = "/opt/jim/certs/database-ca.crt", // i18n: exempt - Development-only demo fixture: a file path
            Subject = IssuingAuthority,
            Issuer = "CN=Panoply Root CA, O=Panoply Ltd, C=GB", // i18n: exempt - Development-only demo fixture: a certificate issuer
            NotAfter = now.Date.AddDays(1640),
            DaysRemaining = 1640,
            FingerprintSha256 = "DEMO0003", // i18n: exempt - Development-only demo fixture: a fingerprint
            IssuedByInstaller = false
        }
    ];
}
