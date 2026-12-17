// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Operations;

/// <summary>
/// A certificate JIM depends on and can see for itself, so it can warn before the certificate expires.
/// </summary>
public enum JimCertificate
{
    /// <summary>
    /// The certificate the web container (<c>jim.web</c>) presents to browsers and API callers over HTTPS.
    /// </summary>
    WebServer,

    /// <summary>
    /// The certificate the database server presents when JIM's services connect to it over TLS.
    /// </summary>
    DatabaseServer,

    /// <summary>
    /// The certificate authority JIM checks the database's certificate against (JIM_DB_SSL_ROOT_CERT).
    /// </summary>
    DatabaseCertificateAuthority
}

/// <summary>
/// How close a certificate is to expiring. The values from <see cref="Valid"/> to <see cref="Expired"/> are in order of
/// urgency, so the most urgent of a set is the largest; <see cref="Unavailable"/> sits outside that order.
/// </summary>
public enum CertificateExpiryStatus
{
    /// <summary>
    /// More than 60 days left. Nothing to do.
    /// </summary>
    Valid = 0,

    /// <summary>
    /// 60 days or fewer left. Plan the renewal.
    /// </summary>
    Within60Days = 1,

    /// <summary>
    /// 30 days or fewer left. Renew it.
    /// </summary>
    Within30Days = 2,

    /// <summary>
    /// 7 days or fewer left. Renew it now.
    /// </summary>
    Within7Days = 3,

    /// <summary>
    /// Past its expiry date.
    /// </summary>
    Expired = 4,

    /// <summary>
    /// JIM could not read the certificate, so it cannot say when it expires. The reason says why.
    /// </summary>
    Unavailable = 5
}
