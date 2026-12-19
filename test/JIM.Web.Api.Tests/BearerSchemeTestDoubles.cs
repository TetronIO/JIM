// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JIM.Web.Authentication;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace JIM.Web.Api.Tests;

// The identity provider's side of the tests that run JIM's real /api bearer scheme: SigningKeyRolloverTests and
// AccessTokenSignInProblemTests.

/// <summary>
/// The identity provider's side: discovery, and a key set the test replaces at will.
/// </summary>
internal sealed class FakeIdentityProvider
{
    private volatile string _keySet = """{"keys":[]}""";
    private int _keySetFetches;

    public int Port { get; set; }

    public string Issuer => $"https://localhost:{Port}/realms/jim";

    /// <summary>An access token issuer in the form AD FS publishes: its federation service identifier.</summary>
    public string AdfsAccessTokenIssuer => $"http://localhost:{Port}/adfs/services/trust";

    /// <summary>The <c>access_token_issuer</c> discovery publishes, if any.</summary>
    public string? AccessTokenIssuer { get; set; }

    /// <summary>What the token endpoint answers a code redemption with, if anything.</summary>
    public string? TokenResponse { get; set; }

    public int KeySetFetches => Volatile.Read(ref _keySetFetches);

    public void Reset()
    {
        _keySet = """{"keys":[]}""";
        AccessTokenIssuer = null;
        TokenResponse = null;
        Interlocked.Exchange(ref _keySetFetches, 0);
    }

    public void Publish(params SigningKey[] keys) =>
        _keySet = JsonSerializer.Serialize(new { keys = keys.Select(k => k.ToJwk()).ToArray() });

    public string? Respond(string path)
    {
        if (path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
        {
            var discovery = new Dictionary<string, string>
            {
                ["issuer"] = Issuer,
                ["jwks_uri"] = $"{Issuer}/protocol/openid-connect/certs",
                ["authorization_endpoint"] = $"{Issuer}/protocol/openid-connect/auth",
                ["token_endpoint"] = $"{Issuer}/protocol/openid-connect/token"
            };
            if (AccessTokenIssuer is { } accessTokenIssuer)
                discovery["access_token_issuer"] = accessTokenIssuer;
            return JsonSerializer.Serialize(discovery);
        }

        if (path.EndsWith("/protocol/openid-connect/certs", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _keySetFetches);
            return _keySet;
        }

        if (path.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal))
            return TokenResponse;

        return null;
    }
}

/// <summary>
/// A token-signing key with a key id, as an identity provider holds one: RSA (RS256) unless made with
/// <see cref="CreateMlDsa"/>, which makes an ML-DSA-65 key published as an <c>AKP</c> JSON Web Key.
/// </summary>
internal sealed class SigningKey : IDisposable
{
    private readonly RSA? _rsa;
    private readonly MLDsa? _mlDsa;
    private readonly SecurityKey _securityKey;

    private SigningKey(string keyId, RSA? rsa, MLDsa? mlDsa, SecurityKey securityKey, string algorithm)
    {
        KeyId = keyId;
        _rsa = rsa;
        _mlDsa = mlDsa;
        _securityKey = securityKey;
        Algorithm = algorithm;
    }

    public string KeyId { get; }

    /// <summary>The JOSE <c>alg</c> the key signs with.</summary>
    public string Algorithm { get; }

    public static SigningKey Create(string name)
    {
        var keyId = $"{name}-{Guid.NewGuid():N}";
        var rsa = RSA.Create(2048);
        return new SigningKey(keyId, rsa, null, new RsaSecurityKey(rsa) { KeyId = keyId }, SecurityAlgorithms.RsaSha256);
    }

    /// <summary>An ML-DSA-65 key. Needs a platform where <see cref="MLDsa.IsSupported"/> (OpenSSL 3.5 or later).</summary>
    public static SigningKey CreateMlDsa(string name)
    {
        var keyId = $"{name}-{Guid.NewGuid():N}";
        var mlDsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        return new SigningKey(keyId, null, mlDsa, new MlDsaSecurityKey(mlDsa) { KeyId = keyId }, SecurityAlgorithms.MlDsa65);
    }

    public string IssueToken(string issuer, string audience, DateTime? expires = null, IDictionary<string, object>? claims = null)
    {
        var expiry = expires ?? DateTime.UtcNow.AddMinutes(5);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            Subject = new ClaimsIdentity([new Claim("sub", "rollover-test")]),
            IssuedAt = expiry.AddMinutes(-10),
            NotBefore = expiry.AddMinutes(-10),
            Expires = expiry,
            SigningCredentials = new SigningCredentials(_securityKey, Algorithm)
        });
    }

    public object ToJwk()
    {
        if (_mlDsa is { } mlDsa)
        {
            // As draft-ietf-cose-dilithium publishes an ML-DSA public key: key type AKP, the public key in "pub".
            return new Dictionary<string, string>
            {
                ["kty"] = "AKP",
                ["use"] = "sig",
                ["alg"] = Algorithm,
                ["kid"] = KeyId,
                ["pub"] = Base64UrlEncoder.Encode(mlDsa.ExportMLDsaPublicKey())
            };
        }

        var parameters = _rsa!.ExportParameters(includePrivateParameters: false);
        return new Dictionary<string, string>
        {
            ["kty"] = "RSA",
            ["use"] = "sig",
            ["alg"] = Algorithm,
            ["kid"] = KeyId,
            ["n"] = Base64UrlEncoder.Encode(parameters.Modulus),
            ["e"] = Base64UrlEncoder.Encode(parameters.Exponent)
        };
    }

    public void Dispose()
    {
        _rsa?.Dispose();
        _mlDsa?.Dispose();
    }
}

/// <summary>
/// Answers JIM's backchannel requests from a <see cref="FakeIdentityProvider"/> in memory, for tests that need the token
/// endpoint: <see cref="JIM.TestSupport.TlsTestServer"/> answers before reading a request's body, so it cannot take a POST.
/// </summary>
internal sealed class InMemoryIdentityProviderHandler(FakeIdentityProvider identityProvider) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Answer(identityProvider.Respond(request.RequestUri!.AbsolutePath)));

    private static HttpResponseMessage Answer(string? body) => body == null
        ? new HttpResponseMessage(HttpStatusCode.NotFound)
        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

internal sealed class RecordingFailedAuthenticationRecorder : IFailedAuthenticationRecorder
{
    private readonly List<string> _reasons = [];

    public IReadOnlyList<string> Reasons
    {
        get { lock (_reasons) return _reasons.ToArray(); }
    }

    public Task RecordAsync(string eventName, string reason, string? apiKeyPrefix, string? clientIp)
    {
        lock (_reasons) _reasons.Add(reason);
        return Task.CompletedTask;
    }
}
