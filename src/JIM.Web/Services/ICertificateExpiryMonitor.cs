// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;

namespace JIM.Web.Services;

/// <summary>
/// The latest reading of when the certificates JIM depends on expire, for the portal's notice, the Operations page and
/// the API (#3259). Reading it is a memory read: the monitor itself decides when the certificates are read.
/// </summary>
public interface ICertificateExpiryMonitor
{
    /// <summary>
    /// The certificates as last read, in the order the HTTPS certificate, the database server's, then its certificate
    /// authority's; empty until the first check finishes.
    /// </summary>
    IReadOnlyList<CertificateExpiry> Current { get; }

    /// <summary>
    /// When (UTC) the certificates were last read, or null before the first check finishes.
    /// </summary>
    DateTime? CheckedAt { get; }
}
