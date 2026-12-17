// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;
using MudBlazor;

namespace JIM.Web.Models;

/// <summary>
/// One notice administrators see above every page about a certificate JIM depends on.
/// </summary>
/// <param name="Certificate">The certificate the notice is about.</param>
/// <param name="Severity">Info at 60 days, Warning at 30, Error at 7 and once expired.</param>
/// <param name="Dismissible">Whether the administrator can hide it until the next stage; never once it has expired.</param>
/// <param name="Headline">When it expires, already complete.</param>
/// <param name="Instruction">What to do about it, already complete.</param>
/// <param name="Command">The command that renews or installs it, or null when JIM has none to offer.</param>
/// <param name="AssumesDefaultLocation">Whether the command assumes JIM is installed in the default folder, so the notice says so.</param>
public sealed record CertificateExpiryNotice(
    CertificateExpiry Certificate,
    Severity Severity,
    bool Dismissible,
    string Headline,
    string Instruction,
    string? Command,
    bool AssumesDefaultLocation);
