// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using JIM.TestSupport;
using JIM.Web.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Tokens an identity provider signs with ML-DSA (FIPS 204), publishing the key in its key set as an <c>AKP</c> JSON Web
/// Key (#3288). The bearer tests run the real <see cref="JwtBearerHandler"/>, configured by <see cref="JimJwtBearerOptions"/>
/// as Program.cs configures it, against a fake identity provider over HTTPS. The portal tests run a whole sign-in through
/// the real <see cref="OpenIdConnectHandler"/>: the challenge, then the callback, where the handler redeems the code at the
/// token endpoint and validates the ID token it gets back against the key set.
/// <para>
/// ML-DSA needs OpenSSL 3.5 or later, so these tests are inconclusive on an older platform. The CI runners and JIM's
/// images have it.
/// </para>
/// </summary>
[TestFixture]
public class MlDsaTokenSigningTests
{
    private const string Audience = "api://jim";
    private const string ClientId = "jim-web";
    private const string JimHost = "jim.example.test";
    private const string AccessToken = "an-opaque-access-token";

    private X509Certificate2 _root = null!;
    private X509Certificate2 _server = null!;
    private TlsTestServer _tlsServer = null!;
    private FakeIdentityProvider _identityProvider = null!;
    private ServiceProvider? _services;
    private SigningKey _key = null!;
    private Exception? _portalFailure;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _root = TestPki.CreateRoot("Contoso Root CA");
        _server = TestPki.CreateServer("localhost", _root);
        _identityProvider = new FakeIdentityProvider();
        _tlsServer = TlsTestServer.Start(_server, _identityProvider.Respond);
        _identityProvider.Port = _tlsServer.Port;
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDownAsync()
    {
        await _tlsServer.DisposeAsync();
        _server.Dispose();
        _root.Dispose();
    }

    [SetUp]
    public void SetUp()
    {
        Assume.That(MLDsa.IsSupported, Is.True, "ML-DSA needs OpenSSL 3.5 or later on this platform.");
        _identityProvider.Reset();
        _key = SigningKey.CreateMlDsa("pq");
        _identityProvider.Publish(_key);
        _portalFailure = null;
    }

    [TearDown]
    public void TearDown()
    {
        _services?.Dispose();
        _services = null;
        _key?.Dispose();
    }

    // ─── API bearer tokens ───

    [Test]
    public async Task AuthenticateAsync_AccessTokenSignedWithMlDsa_AcceptedAsync()
    {
        BuildBearerScheme(validAlgorithms: null);

        var result = await AuthenticateAsync(_key.IssueToken(_identityProvider.Issuer, Audience));

        Assert.That(result.Succeeded, Is.True, result.Failure?.Message);
    }

    [Test]
    public async Task AuthenticateAsync_MlDsaAccessTokenAltered_RefusedAsync()
    {
        BuildBearerScheme(validAlgorithms: null);

        var result = await AuthenticateAsync(Alter(_key.IssueToken(_identityProvider.Issuer, Audience)));

        Assert.That(result.Succeeded, Is.False);
    }

    [Test]
    public async Task AuthenticateAsync_MlDsaAccessTokenAndMlDsaInTheList_AcceptedAsync()
    {
        BuildBearerScheme(TokenSigningAlgorithms.FromSetting("ML-DSA-65"));

        var result = await AuthenticateAsync(_key.IssueToken(_identityProvider.Issuer, Audience));

        Assert.That(result.Succeeded, Is.True, result.Failure?.Message);
    }

    [Test]
    public async Task AuthenticateAsync_MlDsaAccessTokenAndOnlyRsaInTheList_RefusedAsync()
    {
        BuildBearerScheme(["RS256"]);

        var result = await AuthenticateAsync(_key.IssueToken(_identityProvider.Issuer, Audience));

        Assert.That(result.Succeeded, Is.False);
    }

    // ─── Portal sign-in ───

    [Test]
    public async Task SignIn_IdTokenSignedWithMlDsa_SignsInAsync()
    {
        BuildPortalScheme(validAlgorithms: null);

        var signedIn = await SignInAsync(nonce => _key.IssueToken(_identityProvider.Issuer, ClientId, claims: new Dictionary<string, object> { ["nonce"] = nonce }));

        Assert.That(signedIn, Is.True, _portalFailure?.Message);
    }

    [Test]
    public async Task SignIn_MlDsaIdTokenAltered_RefusedAsync()
    {
        BuildPortalScheme(validAlgorithms: null);

        var signedIn = await SignInAsync(nonce => Alter(_key.IssueToken(_identityProvider.Issuer, ClientId, claims: new Dictionary<string, object> { ["nonce"] = nonce })));

        Assert.That(signedIn, Is.False);
    }

    [Test]
    public async Task SignIn_MlDsaIdTokenAndMlDsaInTheList_SignsInAsync()
    {
        BuildPortalScheme(TokenSigningAlgorithms.FromSetting("ML-DSA-65"));

        var signedIn = await SignInAsync(nonce => _key.IssueToken(_identityProvider.Issuer, ClientId, claims: new Dictionary<string, object> { ["nonce"] = nonce }));

        Assert.That(signedIn, Is.True, _portalFailure?.Message);
    }

    [Test]
    public async Task SignIn_MlDsaIdTokenCarryingAtHash_SignsInAsync()
    {
        // at_hash is the left half of a hash of the access token, made with the hash the ID token's algorithm names (OpenID
        // Connect Core 3.1.3.6). ML-DSA names none, so IdentityModel cannot check the claim and refuses the ID token
        // (AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet#3725). In the code flow checking it is optional
        // (3.1.3.8), so JIM leaves it unchecked for ML-DSA. Here it is made with SHA-256, the likeliest guess; any value is
        // left alone.
        BuildPortalScheme(validAlgorithms: null);

        var signedIn = await SignInAsync(nonce => _key.IssueToken(_identityProvider.Issuer, ClientId,
            claims: new Dictionary<string, object> { ["nonce"] = nonce, ["at_hash"] = AtHash(AccessToken) }));

        Assert.That(signedIn, Is.True, _portalFailure?.Message);
    }

    [Test]
    public async Task SignIn_RsaIdTokenCarryingTheAccessTokensAtHash_SignsInAsync()
    {
        using var rsa = SigningKey.Create("rsa");
        _identityProvider.Publish(_key, rsa);
        BuildPortalScheme(validAlgorithms: null);

        var signedIn = await SignInAsync(nonce => rsa.IssueToken(_identityProvider.Issuer, ClientId,
            claims: new Dictionary<string, object> { ["nonce"] = nonce, ["at_hash"] = AtHash(AccessToken) }));

        Assert.That(signedIn, Is.True, _portalFailure?.Message);
    }

    [Test]
    public async Task SignIn_RsaIdTokenCarryingAnotherTokensAtHash_RefusedAsync()
    {
        // An algorithm that names its hash keeps the check: only ML-DSA is exempt.
        using var rsa = SigningKey.Create("rsa");
        _identityProvider.Publish(_key, rsa);
        BuildPortalScheme(validAlgorithms: null);

        var signedIn = await SignInAsync(nonce => rsa.IssueToken(_identityProvider.Issuer, ClientId,
            claims: new Dictionary<string, object> { ["nonce"] = nonce, ["at_hash"] = AtHash("some-other-access-token") }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.False);
            Assert.That(_portalFailure, Is.Not.Null);
        }
    }

    [Test]
    public async Task SignIn_MlDsaIdTokenWithoutANonce_RefusedAsync()
    {
        // The rest of the ID token checks still apply to ML-DSA: here, the nonce that ties it to this sign-in.
        BuildPortalScheme(validAlgorithms: null);

        var signedIn = await SignInAsync(_ => _key.IssueToken(_identityProvider.Issuer, ClientId,
            claims: new Dictionary<string, object> { ["at_hash"] = AtHash(AccessToken) }));

        Assert.That(signedIn, Is.False);
    }

    // ─── Helpers ───

    /// <summary>at_hash as an RS256 or ML-DSA token would carry it if SHA-256 were its hash.</summary>
    private static string AtHash(string accessToken) =>
        Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken))[..16]);

    /// <summary>The token with a claim changed and its signature kept, as an attacker would present it.</summary>
    private static string Alter(string token)
    {
        var parts = token.Split('.');
        var payload = Base64UrlEncoder.Decode(parts[1]).Replace("\"rollover-test\"", "\"someone-else\"", StringComparison.Ordinal);
        parts[1] = Base64UrlEncoder.Encode(payload);
        return string.Join('.', parts);
    }

    private void BuildBearerScheme(IReadOnlyCollection<string>? validAlgorithms)
    {
        var snapshot = new SignInCertificateSnapshot(_ => Task.FromResult<IReadOnlyCollection<X509Certificate2>>([TestPki.PublicOnly(_root)]),
            TimeProvider.System, freshFor: TimeSpan.Zero);
        var backchannel = new IdentityProviderBackchannel(snapshot);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFailedAuthenticationRecorder>(new RecordingFailedAuthenticationRecorder());
        services.AddSingleton(new SignInProblemLog(TimeProvider.System));
        services.AddAuthentication().AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            JimJwtBearerOptions.Configure(options, _identityProvider.Issuer, Audience, [_identityProvider.Issuer], BearerScopeRequirement.None,
                _ => Task.CompletedTask, validAlgorithms));
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure(options => options.BackchannelHttpHandler = backchannel.CreateHandler());
        services.AddIdentityProviderSigningKeyPolicy();
        _services = services.BuildServiceProvider();
    }

    private async Task<AuthenticateResult> AuthenticateAsync(string token)
    {
        await using var scope = _services!.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers.Authorization = $"Bearer {token}";
        return await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// The portal's OpenID Connect scheme, with the settings Program.cs gives it that bear on validating the ID token.
    /// </summary>
    private void BuildPortalScheme(IReadOnlyCollection<string>? validAlgorithms)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie()
            .AddOpenIdConnect(options =>
            {
                options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.Authority = _identityProvider.Issuer;
                options.ClientId = ClientId;
                options.ClientSecret = "not-a-real-secret";
                options.ResponseType = "code";
                options.UsePkce = true;
                options.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable;
                options.MapInboundClaims = false;
                options.RefreshInterval = IdentityProviderSigningKeys.RefreshInterval;
                options.BackchannelHttpHandler = new InMemoryIdentityProviderHandler(_identityProvider);
                options.TokenValidationParameters.ValidIssuers = [_identityProvider.Issuer];
                options.TokenValidationParameters.ValidateIssuer = true;
                TokenSigningAlgorithms.Apply(options.TokenValidationParameters, validAlgorithms);
                options.ProtocolValidator = MlDsaAwareProtocolValidator.From(options.ProtocolValidator);
                options.Events.OnRemoteFailure = context =>
                {
                    _portalFailure = context.Failure;
                    context.HandleResponse();
                    return Task.CompletedTask;
                };
            });
        services.AddIdentityProviderSigningKeyPolicy();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        _services = services.BuildServiceProvider();
    }

    /// <summary>
    /// Runs one portal sign-in: the challenge, then the callback carrying an authorisation code, which the identity
    /// provider redeems for the ID token <paramref name="idToken"/> makes from the challenge's nonce.
    /// </summary>
    /// <returns>Whether JIM signed the user in.</returns>
    private async Task<bool> SignInAsync(Func<string, string> idToken)
    {
        var (challenge, cookies) = await SendAsync("/admin", QueryString.Empty, cookie: null,
            context => context.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties { RedirectUri = "/admin" }));
        var authorisation = QueryHelpers.ParseQuery(new Uri(challenge.Response.Headers.Location!).Query);

        _identityProvider.TokenResponse = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id_token"] = idToken(authorisation["nonce"].ToString()),
            ["access_token"] = AccessToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = 300
        });

        var query = QueryString.Create(new Dictionary<string, string?> { ["code"] = "authorisation-code", ["state"] = authorisation["state"].ToString() });
        var (callback, signInCookies) = await SendAsync("/signin-oidc", query, cookies, async context =>
        {
            var middleware = new AuthenticationMiddleware(_ => Task.CompletedTask, context.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>());
            await middleware.Invoke(context);
        });

        return _portalFailure == null
            && callback.Response.StatusCode == StatusCodes.Status302Found
            && signInCookies.Contains(".AspNetCore.Cookies=", StringComparison.Ordinal);
    }

    private async Task<(HttpContext Context, string Cookies)> SendAsync(string path, QueryString query, string? cookie, Func<HttpContext, Task> handle)
    {
        await using var scope = _services!.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString(JimHost);
        context.Request.Path = path;
        context.Request.QueryString = query;
        if (cookie != null)
            context.Request.Headers.Cookie = cookie;

        await handle(context);

        // Keep only each cookie's "name=value", as a browser sends them back.
        var cookies = string.Join("; ", context.Response.Headers.SetCookie.Select(c => c!.Split(';')[0]));
        return (context, cookies);
    }
}
