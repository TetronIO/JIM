// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;

namespace JIM.Web.Pages.Admin.Components;

/// <summary>
/// The certificates the Operations page's Certificates panel shows in demo mode (<c>?d=true</c>, Development only): one
/// due for renewal, one valid and one issued by the organisation, so the panel can be judged with every column filled.
/// </summary>
public static class OperationsCertificateDemoData
{
    public static List<CertificateExpiry> Build(DateTime now) =>
    [
        new()
        {
            Certificate = JimCertificate.WebServer,
            Status = CertificateExpiryStatus.Within30Days,
            Location = "/opt/jim/certs/jim.crt", // i18n: exempt - Development-only demo fixture: a file path
            Subject = "CN=jim.panoply.local, O=JIM", // i18n: exempt - Development-only demo fixture: a certificate subject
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
            Subject = "CN=jim.database, O=JIM", // i18n: exempt - Development-only demo fixture: a certificate subject
            NotAfter = now.Date.AddDays(812),
            DaysRemaining = 812,
            FingerprintSha256 = "DEMO0002", // i18n: exempt - Development-only demo fixture: a fingerprint
            IssuedByInstaller = true,
            RenewalCommand = "sudo /opt/jim/setup.sh --renew-database-certificate" // i18n: exempt - a shell command, not portal text
        },
        new()
        {
            Certificate = JimCertificate.DatabaseCertificateAuthority,
            Status = CertificateExpiryStatus.Valid,
            Location = "/opt/jim/certs/database-ca.crt", // i18n: exempt - Development-only demo fixture: a file path
            Subject = "CN=Panoply Issuing CA", // i18n: exempt - Development-only demo fixture: a certificate subject
            NotAfter = now.Date.AddDays(3410),
            DaysRemaining = 3410,
            FingerprintSha256 = "DEMO0003", // i18n: exempt - Development-only demo fixture: a fingerprint
            IssuedByInstaller = false
        }
    ];
}
