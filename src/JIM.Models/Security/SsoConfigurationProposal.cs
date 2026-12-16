// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Security;

/// <summary>
/// Sign-in settings to test before they are applied (#3151). A value left null is tested as JIM is running it, so a
/// proposal with no values tests the running settings.
/// </summary>
public sealed record SsoConfigurationProposal
{
    /// <summary>A proposed <c>JIM_SSO_AUTHORITY</c>.</summary>
    public string? Authority { get; init; }

    /// <summary>A proposed <c>JIM_SSO_CLIENT_ID</c>.</summary>
    public string? ClientId { get; init; }

    /// <summary>A proposed <c>JIM_SSO_SECRET</c>.</summary>
    public string? Secret { get; init; }

    /// <summary>A proposed <c>JIM_SSO_API_SCOPE</c>.</summary>
    public string? ApiScope { get; init; }

    /// <summary>A proposed <c>JIM_SSO_CLAIM_TYPE</c>.</summary>
    public string? ClaimType { get; init; }

    /// <summary>A proposed <c>JIM_SSO_MV_ATTRIBUTE</c>.</summary>
    public string? MetaverseAttribute { get; init; }

    /// <summary>A proposed <c>JIM_SSO_INITIAL_ADMIN</c>.</summary>
    public string? InitialAdmin { get; init; }
}
