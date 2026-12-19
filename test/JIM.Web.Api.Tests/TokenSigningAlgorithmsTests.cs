// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using JIM.TestSupport;
using JIM.Web.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// The optional list of token signing algorithms JIM accepts (<c>JIM_SSO_VALID_ALGORITHMS</c>, #3244). Unset, JIM accepts
/// whatever the identity provider's keys support, as it always has; set, a token signed with any other algorithm is
/// refused, and the refusal names the setting. The bearer tests run the real <see cref="JwtBearerHandler"/>, configured
/// by <see cref="JimJwtBearerOptions"/> as Program.cs configures it, against a fake identity provider over HTTPS.
/// </summary>
[TestFixture]
public class TokenSigningAlgorithmsTests
{
    private const string Audience = "api://jim";

    private X509Certificate2 _root = null!;
    private X509Certificate2 _server = null!;
    private TlsTestServer _tlsServer = null!;
    private FakeIdentityProvider _identityProvider = null!;
    private ServiceProvider? _services;
    private SignInProblemLog _problems = null!;
    private SigningKey _key = null!;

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
        _identityProvider.Reset();
        _key = SigningKey.Create("current");
        _identityProvider.Publish(_key);
        _problems = new SignInProblemLog(TimeProvider.System);
    }

    [TearDown]
    public void TearDown()
    {
        _services?.Dispose();
        _key?.Dispose();
    }

    // ─── Reading the setting ───

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void FromSetting_Unset_ReturnsNullSoEveryAlgorithmTheKeysSupportIsAccepted(string? value)
    {
        Assert.That(TokenSigningAlgorithms.FromSetting(value), Is.Null);
    }

    [Test]
    public void FromSetting_CommaSeparatedList_ReturnsEachAlgorithmInItsStandardSpelling()
    {
        var algorithms = TokenSigningAlgorithms.FromSetting(" rs256, PS256 ,es384 ");

        Assert.That(algorithms, Is.EqualTo(new[] { "RS256", "PS256", "ES384" }));
    }

    [Test]
    public void FromSetting_MlDsaAlgorithms_ReturnsEachInItsStandardSpelling()
    {
        // ML-DSA (FIPS 204), as an identity provider names it in a token's header and its key set (#3288).
        var algorithms = TokenSigningAlgorithms.FromSetting("ml-dsa-44, ML-DSA-65,ML-DSA-87");

        Assert.That(algorithms, Is.EqualTo(new[] { "ML-DSA-44", "ML-DSA-65", "ML-DSA-87" }));
    }

    [Test]
    public void FromSetting_RepeatedAlgorithm_ListedOnce()
    {
        Assert.That(TokenSigningAlgorithms.FromSetting("RS256,rs256"), Is.EqualTo(new[] { "RS256" }));
    }

    [TestCase("none")]
    [TestCase("HS256")]
    [TestCase("RS999")]
    [TestCase("RS256,banana")]
    public void FromSetting_AlgorithmJimCannotAccept_ThrowsNamingTheSettingAndTheValue(string value)
    {
        var refused = value.Split(',').Last();

        var exception = Assert.Throws<InvalidOperationException>(() => TokenSigningAlgorithms.FromSetting(value));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Message, Does.Contain("JIM_SSO_VALID_ALGORITHMS"));
            Assert.That(exception.Message, Does.Contain(refused));
        }
    }

    [Test]
    public void FromSetting_OnlySeparators_ThrowsRatherThanAcceptingNothing()
    {
        // A value that names no algorithm is a mistake, and treating it as unset would quietly accept every algorithm.
        Assert.Throws<InvalidOperationException>(() => TokenSigningAlgorithms.FromSetting(" , ,"));
    }

    // ─── API bearer tokens ───

    [Test]
    public async Task AuthenticateAsync_NoListSet_AcceptsTheIdentityProvidersAlgorithmAsync()
    {
        BuildBearerScheme(validAlgorithms: null);

        var result = await AuthenticateAsync(_key.IssueToken(_identityProvider.Issuer, Audience));

        Assert.That(result.Succeeded, Is.True);
    }

    [Test]
    public async Task AuthenticateAsync_TokenAlgorithmInTheList_AcceptedAsync()
    {
        BuildBearerScheme(["PS256", "RS256"]);

        var result = await AuthenticateAsync(_key.IssueToken(_identityProvider.Issuer, Audience));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(_problems.GetRecent(), Is.Empty);
        }
    }

    [Test]
    public async Task AuthenticateAsync_TokenAlgorithmNotInTheList_RefusedAndRecordedNamingTheSettingAsync()
    {
        BuildBearerScheme(["ES256"]);

        var result = await AuthenticateAsync(_key.IssueToken(_identityProvider.Issuer, Audience));

        var problem = _problems.GetRecent().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(problem.Source, Is.EqualTo(SignInProblemSource.Api));
            Assert.That(problem.Setting, Is.EqualTo("JIM_SSO_VALID_ALGORITHMS"));
            Assert.That(problem.Expected, Is.EqualTo("ES256"));
            Assert.That(problem.Received, Is.EqualTo("RS256"));
        }
    }

    [Test]
    public async Task AuthenticateAsync_TokenNotSignedByTheIdentityProvider_RefusedWithoutDiagnosingItsAlgorithmAsync()
    {
        BuildBearerScheme(["ES256"]);
        using var stranger = SigningKey.Create("stranger");

        var result = await AuthenticateAsync(stranger.IssueToken(_identityProvider.Issuer, Audience));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(_problems.GetRecent(), Is.Empty, "only a token the identity provider signed is diagnosed");
        }
    }

    // ─── Portal sign-in ───

    [Test]
    public void Apply_List_SetsTheAlgorithmsTokenValidationAccepts()
    {
        var parameters = new TokenValidationParameters();

        TokenSigningAlgorithms.Apply(parameters, ["RS256", "PS256"]);

        Assert.That(parameters.ValidAlgorithms, Is.EqualTo(new[] { "RS256", "PS256" }));
    }

    [Test]
    public void Apply_NoList_LeavesTokenValidationAcceptingEveryAlgorithm()
    {
        var parameters = new TokenValidationParameters();

        TokenSigningAlgorithms.Apply(parameters, null);

        Assert.That(parameters.ValidAlgorithms, Is.Null);
    }

    [Test]
    public void DiagnosePortalFailure_SignatureRefusedAndIdTokenAlgorithmNotInTheList_NamesTheSetting()
    {
        // IdentityModel reports an algorithm outside the list as a failed signature (IDX10511), not as its own failure,
        // so the algorithm comes from the token endpoint's response, which JIM records on its way in.
        var options = PortalOptions(["ES256", "ES384"]);

        var report = SignInProblemDiagnosis.DiagnosePortalFailure(new SecurityTokenInvalidSignatureException("IDX10511"), options, idTokenAlgorithm: "RS256");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report, Is.Not.Null);
            Assert.That(report!.Source, Is.EqualTo(SignInProblemSource.Portal));
            Assert.That(report.Setting, Is.EqualTo("JIM_SSO_VALID_ALGORITHMS"));
            Assert.That(report.Expected, Is.EqualTo("ES256, ES384"));
            Assert.That(report.Received, Is.EqualTo("RS256"));
            Assert.That(report.Fix, Does.Contain("JIM_SSO_VALID_ALGORITHMS"));
        }
    }

    [Test]
    public void DiagnosePortalFailure_SignatureRefusedButIdTokenAlgorithmListed_NotBlamedOnTheList()
    {
        var report = SignInProblemDiagnosis.DiagnosePortalFailure(new SecurityTokenInvalidSignatureException("IDX10511"), PortalOptions(["RS256"]),
            idTokenAlgorithm: "RS256");

        Assert.That(report, Is.Null, "a signature that failed with an allowed algorithm is not a setting's fault");
    }

    [Test]
    public void DiagnosePortalFailure_SignatureRefusedWithNoListSet_NotBlamedOnTheList()
    {
        var report = SignInProblemDiagnosis.DiagnosePortalFailure(new SecurityTokenInvalidSignatureException("IDX10511"), PortalOptions(null),
            idTokenAlgorithm: "RS256");

        Assert.That(report, Is.Null);
    }

    [Test]
    public void DiagnosePortalFailure_SigningKeyNotFound_NotBlamedOnTheList()
    {
        // A key JIM has not fetched yet is recovered by a retry (OidcSignInRecovery), whatever the list says.
        var report = SignInProblemDiagnosis.DiagnosePortalFailure(new SecurityTokenSignatureKeyNotFoundException("IDX10503"), PortalOptions(["ES256"]),
            idTokenAlgorithm: "RS256");

        Assert.That(report, Is.Null);
    }

    [Test]
    public void RememberIdTokenAlgorithm_TokenEndpointResponse_RecordsOnlyTheAlgorithmForThisRequest()
    {
        var context = TokenResponseReceived(_key.IssueToken("https://sso.example.com/realms/jim", "jim-web"));

        SignInProblemDiagnosis.RememberIdTokenAlgorithm(context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SignInProblemDiagnosis.RememberedIdTokenAlgorithm(context.HttpContext), Is.EqualTo("RS256"));
            Assert.That(context.HttpContext.Items.Values.OfType<string>().Any(v => v.Contains('.')), Is.False, "the token itself is never held");
        }
    }

    [Test]
    public void RememberIdTokenAlgorithm_ResponseWithoutAReadableIdToken_RecordsNothing()
    {
        var context = TokenResponseReceived("not-a-token");

        SignInProblemDiagnosis.RememberIdTokenAlgorithm(context);

        Assert.That(SignInProblemDiagnosis.RememberedIdTokenAlgorithm(context.HttpContext), Is.Null);
    }

    [Test]
    public void TryHandleRemoteFailure_SignatureRefusedAfterAnIdTokenWithAnAlgorithmNotInTheList_ShowsThePageNamingTheSetting()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_problems);
        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var scheme = new AuthenticationScheme(OpenIdConnectDefaults.AuthenticationScheme, null, typeof(OpenIdConnectHandler));
        var options = PortalOptions(["ES256"]);
        SignInProblemDiagnosis.RememberIdTokenAlgorithm(new TokenResponseReceivedContext(httpContext, scheme, options, new ClaimsPrincipal(), new AuthenticationProperties())
        {
            TokenEndpointResponse = new OpenIdConnectMessage { IdToken = _key.IssueToken("https://sso.example.com/realms/jim", "jim-web") }
        });
        var context = new RemoteFailureContext(httpContext, scheme, options, new SecurityTokenInvalidSignatureException("IDX10511"));

        var handled = SignInProblemDiagnosis.TryHandleRemoteFailure(context);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handled, Is.True);
            Assert.That(_problems.GetRecent().Single().Setting, Is.EqualTo("JIM_SSO_VALID_ALGORITHMS"));
        }
    }

    private static OpenIdConnectOptions PortalOptions(IReadOnlyCollection<string>? validAlgorithms)
    {
        var options = new OpenIdConnectOptions { ClientId = "jim-web", Authority = "https://sso.example.com/realms/jim" };
        TokenSigningAlgorithms.Apply(options.TokenValidationParameters, validAlgorithms);
        return options;
    }

    private static TokenResponseReceivedContext TokenResponseReceived(string idToken)
    {
        var httpContext = new DefaultHttpContext();
        var scheme = new AuthenticationScheme(OpenIdConnectDefaults.AuthenticationScheme, null, typeof(OpenIdConnectHandler));
        return new TokenResponseReceivedContext(httpContext, scheme, new OpenIdConnectOptions(), new ClaimsPrincipal(), new AuthenticationProperties())
        {
            TokenEndpointResponse = new OpenIdConnectMessage { IdToken = idToken }
        };
    }

    private void BuildBearerScheme(IReadOnlyCollection<string>? validAlgorithms)
    {
        var snapshot = new SignInCertificateSnapshot(_ => Task.FromResult<IReadOnlyCollection<X509Certificate2>>([TestPki.PublicOnly(_root)]),
            TimeProvider.System, freshFor: TimeSpan.Zero);
        var backchannel = new IdentityProviderBackchannel(snapshot);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFailedAuthenticationRecorder>(new RecordingFailedAuthenticationRecorder());
        services.AddSingleton(_problems);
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
}
