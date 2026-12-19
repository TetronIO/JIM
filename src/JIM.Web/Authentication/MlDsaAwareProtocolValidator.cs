// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace JIM.Web.Authentication;

/// <summary>
/// The portal's OpenID Connect protocol validator: IdentityModel's own, except that an ID token signed with ML-DSA keeps
/// its <c>at_hash</c> claim unchecked (#3288).
/// </summary>
/// <remarks>
/// <c>at_hash</c> is the left half of a hash of the access token, made with the hash the ID token's signing algorithm
/// names (OpenID Connect Core 3.1.3.6). ML-DSA names none, so IdentityModel cannot make it and refuses the ID token
/// (AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet#3725), and an identity provider that adds the claim
/// by default, as Keycloak does, could not sign anyone in. In the authorisation code flow, the only flow the portal
/// uses, checking the claim is optional (3.1.3.8): JIM receives the access token straight from the identity provider's
/// token endpoint over TLS, in the same response as the ID token, so the claim adds nothing to what that connection
/// already guarantees. The check is skipped only for the three ML-DSA strengths, and only once the ID token's signature
/// has been verified, which is what fixes its algorithm; every other check, and at_hash for every other algorithm,
/// stays as IdentityModel does it.
/// </remarks>
public class MlDsaAwareProtocolValidator : OpenIdConnectProtocolValidator
{
    private static readonly HashSet<string> MlDsaAlgorithms = new(StringComparer.Ordinal)
    {
        SecurityAlgorithms.MlDsa44, SecurityAlgorithms.MlDsa65, SecurityAlgorithms.MlDsa87
    };

    /// <summary>
    /// A validator with every setting of <paramref name="existing"/>, which is the one ASP.NET Core gives
    /// <c>OpenIdConnectOptions</c>, so that replacing it changes nothing but the at_hash check.
    /// </summary>
    public static MlDsaAwareProtocolValidator From(OpenIdConnectProtocolValidator existing)
    {
        ArgumentNullException.ThrowIfNull(existing);

        var validator = new MlDsaAwareProtocolValidator
        {
            IdTokenValidator = existing.IdTokenValidator,
            NonceLifetime = existing.NonceLifetime,
            RequireAcr = existing.RequireAcr,
            RequireAmr = existing.RequireAmr,
            RequireAuthTime = existing.RequireAuthTime,
            RequireAzp = existing.RequireAzp,
            RequireNonce = existing.RequireNonce,
            RequireState = existing.RequireState,
            RequireStateValidation = existing.RequireStateValidation,
            RequireSub = existing.RequireSub,
            RequireTimeStampInNonce = existing.RequireTimeStampInNonce
        };
        if (existing.CryptoProviderFactory is { } cryptoProviderFactory)
            validator.CryptoProviderFactory = cryptoProviderFactory;
        return validator;
    }

    /// <inheritdoc />
    protected override void ValidateAtHash(OpenIdConnectProtocolValidationContext validationContext)
    {
        if (validationContext?.ValidatedIdToken?.Header.Alg is { } algorithm && MlDsaAlgorithms.Contains(algorithm))
            return;

        base.ValidateAtHash(validationContext);
    }
}
