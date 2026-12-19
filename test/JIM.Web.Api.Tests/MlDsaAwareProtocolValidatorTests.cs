// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.IdentityModel.Tokens.Jwt;
using JIM.Web.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// The portal's OpenID Connect protocol validator (#3288): ASP.NET Core's settings kept, and the at_hash check skipped
/// only for an ID token signed with ML-DSA, whose algorithm names no hash to make it with. These run on any platform;
/// <see cref="MlDsaTokenSigningTests"/> runs whole sign-ins where OpenSSL offers ML-DSA.
/// </summary>
[TestFixture]
public class MlDsaAwareProtocolValidatorTests
{
    private const string AccessToken = "an-opaque-access-token";

    [Test]
    public void From_AspNetCoreDefaults_KeepsEverySetting()
    {
        var defaults = new OpenIdConnectOptions().ProtocolValidator;

        var validator = MlDsaAwareProtocolValidator.From(defaults);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator.RequireStateValidation, Is.EqualTo(defaults.RequireStateValidation));
            Assert.That(validator.NonceLifetime, Is.EqualTo(defaults.NonceLifetime));
            Assert.That(validator.RequireNonce, Is.EqualTo(defaults.RequireNonce));
            Assert.That(validator.RequireState, Is.EqualTo(defaults.RequireState));
            Assert.That(validator.RequireSub, Is.EqualTo(defaults.RequireSub));
            Assert.That(validator.RequireAcr, Is.EqualTo(defaults.RequireAcr));
            Assert.That(validator.RequireAmr, Is.EqualTo(defaults.RequireAmr));
            Assert.That(validator.RequireAuthTime, Is.EqualTo(defaults.RequireAuthTime));
            Assert.That(validator.RequireAzp, Is.EqualTo(defaults.RequireAzp));
            Assert.That(validator.RequireTimeStampInNonce, Is.EqualTo(defaults.RequireTimeStampInNonce));
            Assert.That(validator.IdTokenValidator, Is.SameAs(defaults.IdTokenValidator));
        }
    }

    [TestCase("ML-DSA-44")]
    [TestCase("ML-DSA-65")]
    [TestCase("ML-DSA-87")]
    public void ValidateAtHash_MlDsaIdToken_LeftUnchecked(string algorithm)
    {
        var validator = new ExposedValidator();

        Assert.That(() => validator.CheckAtHash(Context(algorithm, atHash: "not-a-hash-of-anything")), Throws.Nothing);
    }

    [Test]
    public void ValidateAtHash_RsaIdTokenWithAnotherTokensHash_Refused()
    {
        var validator = new ExposedValidator();

        Assert.That(() => validator.CheckAtHash(Context("RS256", atHash: "not-a-hash-of-anything")),
            Throws.InstanceOf<OpenIdConnectProtocolInvalidAtHashException>());
    }

    [Test]
    public void ValidateAtHash_CompositeMlDsaIdToken_StillChecked()
    {
        // Only the three ML-DSA strengths JIM recognises are exempt; anything else keeps IdentityModel's own handling.
        var validator = new ExposedValidator();

        Assert.That(() => validator.CheckAtHash(Context("ML-DSA-65-ES256", atHash: "not-a-hash-of-anything")), Throws.Exception);
    }

    private static OpenIdConnectProtocolValidationContext Context(string algorithm, string atHash)
    {
        var header = new JwtHeader { ["alg"] = algorithm };
        var payload = new JwtPayload { ["at_hash"] = atHash };
        return new OpenIdConnectProtocolValidationContext
        {
            ValidatedIdToken = new JwtSecurityToken(header, payload),
            ProtocolMessage = new OpenIdConnectMessage { AccessToken = AccessToken }
        };
    }

    private sealed class ExposedValidator : MlDsaAwareProtocolValidator
    {
        public void CheckAtHash(OpenIdConnectProtocolValidationContext context) => ValidateAtHash(context);
    }
}
