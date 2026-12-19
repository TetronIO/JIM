// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace JIM.Web.Authentication;

/// <summary>
/// Configures the SSO JWT bearer scheme that guards <c>/api</c>, so the options Program.cs installs are the options
/// the tests drive (the signing key rollover tests, #2442, run the real handler with them).
/// <para>
/// The configuration manager is created by the framework: the identity provider's discovery document and key set are
/// fetched again every 12 hours, and early (at most every 30 seconds, <see cref="IdentityProviderSigningKeys"/>) when a
/// token names a key JIM has not seen. The back-channel those fetches use is set separately, by
/// <see cref="IdentityProviderTrustServiceCollectionExtensions.AddIdentityProviderTrust"/>, and the last known good
/// configuration is turned off by <see cref="IdentityProviderSigningKeys.AddIdentityProviderSigningKeyPolicy"/>.
/// </para>
/// </summary>
public static class JimJwtBearerOptions
{
    /// <summary>
    /// Applies JIM's settings to the JWT bearer scheme's options.
    /// </summary>
    /// <param name="options">The options to configure.</param>
    /// <param name="authority">The identity provider's authority (issuer) URL.</param>
    /// <param name="audience">The audience an access token must carry.</param>
    /// <param name="validIssuers">The issuers a token may name.</param>
    /// <param name="scopeRequirement">The scope a token must grant beyond its audience: JIM's API scope, when the
    /// audience is the portal's own client ID, which its ID token also carries.</param>
    /// <param name="onTokenValidated">Resolves and attaches the caller's JIM identity once the token has validated.</param>
    /// <param name="validAlgorithms">The signing algorithms a token may use (<see cref="TokenSigningAlgorithms"/>); null
    /// for every algorithm the identity provider's keys support.</param>
    public static void Configure(JwtBearerOptions options, string? authority, string? audience, string[] validIssuers,
        BearerScopeRequirement scopeRequirement, Func<TokenValidatedContext, Task> onTokenValidated,
        IReadOnlyCollection<string>? validAlgorithms = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validIssuers);
        ArgumentNullException.ThrowIfNull(scopeRequirement);
        ArgumentNullException.ThrowIfNull(onTokenValidated);

        options.Authority = authority;
        options.Audience = audience;

        if (authority != null && authority.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            options.RequireHttpsMetadata = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = validIssuers,
            // The issuers discovery names, access_token_issuer among them, are accepted too (#2440).
            IssuerValidatorUsingConfiguration = DiscoveredIssuers.ValidateIssuer,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true
        };
        TokenSigningAlgorithms.Apply(options.TokenValidationParameters, validAlgorithms);

        // Preserve standard OIDC claim names for API requests
        options.MapInboundClaims = false;

        options.TokenValidationParameters.RoleClaimType = Constants.BuiltInRoles.RoleClaimType;

        // A token signed by a key JIM has not seen makes it fetch the key set early; see IdentityProviderSigningKeys.
        options.RefreshInterval = IdentityProviderSigningKeys.RefreshInterval;

        // A token signed by a key the identity provider introduced without notice is accepted once JIM has fetched it
        // (#2442), and a token that still fails validation is recorded in the security audit log (#2108); see
        // JimJwtBearerEvents.
        options.Events = JimJwtBearerEvents.Create(RequireScope(scopeRequirement, onTokenValidated), new BearerSigningKeyRecovery(TimeProvider.System));
    }

    /// <summary>
    /// Refuses a validated token that does not grant the scope the requirement names, recording why, before JIM
    /// resolves who it is for. Applies to a token validated first time and to one recovered after a signing key
    /// rollover alike, since both pass through OnTokenValidated.
    /// </summary>
    private static Func<TokenValidatedContext, Task> RequireScope(BearerScopeRequirement requirement,
        Func<TokenValidatedContext, Task> onTokenValidated) => async context =>
    {
        if (!requirement.IsMetBy(context.Principal))
        {
            // Required, not optional: a missing registration must fail at once.
            context.HttpContext.RequestServices.GetRequiredService<SignInProblemLog>().Record(requirement.DescribeRefusal(context.Principal));
            context.Fail("The access token does not grant JIM's API scope.");
            return;
        }

        await onTokenValidated(context);
    };
}
