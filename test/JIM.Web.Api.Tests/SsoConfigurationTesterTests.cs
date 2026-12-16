// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JIM.Models.Core;
using JIM.Models.Localisation;
using JIM.Models.Security;
using JIM.Web.Authentication;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Testing sign-in settings before they are applied (#3151): each check, what a value left out is tested as, and that
/// JIM's running secret never reaches an identity provider it is not running with.
/// </summary>
[TestFixture]
public class SsoConfigurationTesterTests
{
    private const string Authority = "https://idp.example.com/realms/jim";
    private const string Discovery = Authority + "/.well-known/openid-configuration";
    private const string KeySet = Authority + "/protocol/openid-connect/certs";
    private const string TokenEndpoint = Authority + "/protocol/openid-connect/token";
    private const string RunningSecret = "running-secret-value-123";

    private Dictionary<string, string?> _environment = null!;
    private StubIdentityProvider _identityProvider = null!;
    private Dictionary<string, MetaverseAttribute> _attributes = null!;

    [SetUp]
    public void SetUp()
    {
        _environment = new Dictionary<string, string?>
        {
            [Constants.Config.SsoAuthority] = Authority,
            [Constants.Config.SsoClientId] = "jim-portal",
            [Constants.Config.SsoSecret] = RunningSecret,
            [Constants.Config.SsoApiScope] = "api://jim/access_as_user",
            [Constants.Config.SsoClaimType] = "sub",
            [Constants.Config.SsoMvAttribute] = "Subject Identifier",
            [Constants.Config.SsoInitialAdmin] = "admin-subject"
        };

        _identityProvider = new StubIdentityProvider();
        _identityProvider.Respond(Discovery, Json(new Dictionary<string, object>
        {
            ["issuer"] = Authority,
            ["jwks_uri"] = KeySet,
            ["token_endpoint"] = TokenEndpoint,
            ["claims_supported"] = new[] { "sub", "name", "email" }
        }));
        _identityProvider.Respond(KeySet, Json(new { keys = new[] { new { kty = "RSA", use = "sig", kid = "k1", n = "sXchDaQebHnPiGvyDOAT4saGEUetSyo9MKLOoWFsueri23bOdgWp4Dy1WlUzewbgBHod5pcM9H95GQRV3JDXboIRROSBigeC5yjU1hGzHHyXss8UDprecbAYxknTcQkhslANGRUZmdTOQ5qTRsLAt6BTYuyvVRdhS8exSZEy_c4gs_7svlJJQ4H9_NxsiIoLwAEk7-Q3UXERGYw_75IDrGA84-lA_-Ct4eTlXHBIY2EaV7t7LjJaynVJCpkv4LKjTTAumiGUIuQhrNhZLuF_RJLqHpM2kgWFLU7-VTdL1VbC2tejvcI2BlMkEpk1BzBZI0KQB0GaDWFLN-aEAw3vRw", e = "AQAB" } } }));
        _identityProvider.Respond(TokenEndpoint, Json(new { access_token = "a-token", token_type = "Bearer", expires_in = 300 }));

        _attributes = new Dictionary<string, MetaverseAttribute>
        {
            ["Subject Identifier"] = new() { Name = "Subject Identifier", Type = AttributeDataType.Text },
            ["Object GUID"] = new() { Name = "Object GUID", Type = AttributeDataType.Guid },
            ["Employee Number"] = new() { Name = "Employee Number", Type = AttributeDataType.Number }
        };
    }

    [Test]
    public async Task TestAsync_RunningSettingsAllGood_EveryCheckPassesAsync()
    {
        var result = await TestAsync(new SsoConfigurationProposal());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.True);
            Assert.That(result.Checks.Select(c => c.Kind), Is.EqualTo(Enum.GetValues<SsoConfigurationCheckKind>()));
            Assert.That(result.Checks.Select(c => c.Outcome), Is.All.EqualTo(SsoConfigurationCheckOutcome.Passed));
        }
    }

    [Test]
    public async Task TestAsync_ProposedValues_TestedInPlaceOfTheRunningOnesAsync()
    {
        const string proposedAuthority = "https://other-idp.example.com/adfs";
        _identityProvider.Unreachable($"{proposedAuthority}/.well-known/openid-configuration");

        var result = await TestAsync(new SsoConfigurationProposal { Authority = proposedAuthority, MetaverseAttribute = "Employee Number" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_identityProvider.RequestedUris, Does.Contain($"{proposedAuthority}/.well-known/openid-configuration"));
            Assert.That(_identityProvider.RequestedUris, Does.Not.Contain(Discovery));
            Assert.That(Check(result, SsoConfigurationCheckKind.MetaverseAttribute).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
        }
    }

    [Test]
    public async Task TestAsync_RequiredValueMissing_FailsNamingTheSettingAsync()
    {
        _environment[Constants.Config.SsoInitialAdmin] = null;

        var result = await TestAsync(new SsoConfigurationProposal());
        var check = Check(result, SsoConfigurationCheckKind.RequiredValues);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.False);
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(check.Settings, Is.EqualTo(new[] { Constants.Config.SsoInitialAdmin }));
        }
    }

    [Test]
    public async Task TestAsync_WhitespaceValue_CountsAsMissingAsync()
    {
        var result = await TestAsync(new SsoConfigurationProposal { ClientId = "   " });

        Assert.That(Check(result, SsoConfigurationCheckKind.RequiredValues).Settings, Is.EqualTo(new[] { Constants.Config.SsoClientId }));
    }

    [TestCase("not a url")]
    [TestCase("ftp://idp.example.com")]
    [TestCase("/relative/path")]
    public async Task TestAsync_AuthorityNotAnHttpAddress_DiscoveryFailsWithoutRequestingAnythingAsync(string authority)
    {
        var result = await TestAsync(new SsoConfigurationProposal { Authority = authority });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Check(result, SsoConfigurationCheckKind.Discovery).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(_identityProvider.RequestedUris, Is.Empty);
        }
    }

    [Test]
    public async Task TestAsync_TlsCertificateNotTrusted_DiscoveryFailsWithTheCertificateDiagnosisAsync()
    {
        _identityProvider.Throw(Discovery, new HttpRequestException("SSL failed", new AuthenticationException("The remote certificate is invalid.")));

        var check = Check(await TestAsync(new SsoConfigurationProposal()), SsoConfigurationCheckKind.Discovery);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(check.Summary.Key, Is.EqualTo("SsoTestDiscoveryUntrusted"));
            Assert.That(check.Fix, Is.Not.Null);
        }
    }

    [Test]
    public async Task TestAsync_DiscoveryUnreachable_FailsAndTheChecksThatNeedItAreNotMadeAsync()
    {
        _identityProvider.Unreachable(Discovery);

        var result = await TestAsync(new SsoConfigurationProposal());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Check(result, SsoConfigurationCheckKind.Discovery).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(Check(result, SsoConfigurationCheckKind.Discovery).Summary.Key, Is.EqualTo("SsoTestDiscoveryUnreachable"));
            Assert.That(Check(result, SsoConfigurationCheckKind.SigningKeys).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.NotChecked));
            Assert.That(Check(result, SsoConfigurationCheckKind.ClientSecret).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.NotChecked));
            Assert.That(Check(result, SsoConfigurationCheckKind.IdentityClaim).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.NotChecked));
            Assert.That(_identityProvider.RequestedUris, Does.Not.Contain(TokenEndpoint));
        }
    }

    [Test]
    public async Task TestAsync_DiscoveryAnswersWithAnError_FailsNamingTheStatusAsync()
    {
        _identityProvider.Respond(Discovery, new HttpResponseMessage(HttpStatusCode.NotFound));

        var check = Check(await TestAsync(new SsoConfigurationProposal()), SsoConfigurationCheckKind.Discovery);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(check.Received?.ToEnglish(), Does.Contain("404"));
        }
    }

    [Test]
    public async Task TestAsync_DiscoveryNotADiscoveryDocument_FailsAsync()
    {
        _identityProvider.Respond(Discovery, new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html") });

        var check = Check(await TestAsync(new SsoConfigurationProposal()), SsoConfigurationCheckKind.Discovery);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(check.Summary.Key, Is.EqualTo("SsoTestDiscoveryInvalidDocument"));
        }
    }

    [Test]
    public async Task TestAsync_NoSigningKeys_SigningKeysFailsAsync()
    {
        _identityProvider.Respond(KeySet, Json(new { keys = Array.Empty<object>() }));

        var check = Check(await TestAsync(new SsoConfigurationProposal()), SsoConfigurationCheckKind.SigningKeys);

        Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
    }

    [Test]
    public async Task TestAsync_ClientSecretTest_SendsTheClientCredentialsToTheTokenEndpointAsync()
    {
        await TestAsync(new SsoConfigurationProposal { Secret = "proposed-secret" });

        var body = _identityProvider.Bodies[TokenEndpoint];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body, Does.Contain("grant_type=client_credentials"));
            Assert.That(body, Does.Contain("client_id=jim-portal"));
            Assert.That(body, Does.Contain("client_secret=proposed-secret"));
        }
    }

    [Test]
    public async Task TestAsync_EntraIdAuthority_AsksForTheApplicationsDefaultScopeAsync()
    {
        const string entra = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/v2.0";
        _environment[Constants.Config.SsoAuthority] = entra;
        _identityProvider.Respond($"{entra}/.well-known/openid-configuration", Json(new Dictionary<string, object>
        {
            ["issuer"] = entra,
            ["jwks_uri"] = KeySet,
            ["token_endpoint"] = TokenEndpoint
        }));

        await TestAsync(new SsoConfigurationProposal());

        Assert.That(Uri.UnescapeDataString(_identityProvider.Bodies[TokenEndpoint]), Does.Contain("scope=jim-portal/.default"));
    }

    [Test]
    public async Task TestAsync_IdentityProviderRefusesTheClient_ClientSecretFailsAsync()
    {
        _identityProvider.Respond(TokenEndpoint, Json(new { error = "invalid_client", error_description = "Invalid client credentials" }, HttpStatusCode.Unauthorized));

        var result = await TestAsync(new SsoConfigurationProposal());
        var check = Check(result, SsoConfigurationCheckKind.ClientSecret);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.False);
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(check.Received?.ToEnglish(), Does.Contain("invalid_client"));
            Assert.That(check.Settings, Does.Contain(Constants.Config.SsoSecret).And.Contain(Constants.Config.SsoClientId));
        }
    }

    [TestCase("unauthorized_client")]
    [TestCase("unsupported_grant_type")]
    [TestCase("invalid_scope")]
    public async Task TestAsync_ClientCredentialsNotAllowed_TriesAnAuthorisationCodeTheIdentityProviderMustRefuseAsync(string error)
    {
        _identityProvider.RespondByGrant(TokenEndpoint,
            clientCredentials: Json(new { error }, HttpStatusCode.BadRequest),
            authorisationCode: Json(new { error = "invalid_grant" }, HttpStatusCode.BadRequest));

        var check = Check(await TestAsync(new SsoConfigurationProposal { Secret = "proposed-secret" }), SsoConfigurationCheckKind.ClientSecret);

        var probe = _identityProvider.Requests.Last(r => r.Uri == TokenEndpoint).Body;
        using (Assert.EnterMultipleScope())
        {
            // invalid_grant answers the made-up code, which the identity provider only judges once it has accepted
            // the client and its secret.
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Passed));
            Assert.That(probe, Does.Contain("grant_type=authorization_code"));
            Assert.That(probe, Does.Contain("client_id=jim-portal"));
            Assert.That(probe, Does.Contain("client_secret=proposed-secret"));
            Assert.That(probe, Does.Contain("code="));
        }
    }

    [TestCase("invalid_client")]
    [TestCase("unauthorized_client")]
    public async Task TestAsync_AuthorisationCodeRefusedForTheClient_ClientSecretFailsAsync(string error)
    {
        // Keycloak answers unauthorized_client both to a wrong secret and to a client that may not use the client
        // credentials grant, so only the second request can tell them apart. Refused there too, the client cannot
        // sign anyone in, whichever the reason.
        _identityProvider.RespondByGrant(TokenEndpoint,
            clientCredentials: Json(new { error = "unauthorized_client" }, HttpStatusCode.BadRequest),
            authorisationCode: Json(new { error }, HttpStatusCode.BadRequest));

        var result = await TestAsync(new SsoConfigurationProposal());
        var check = Check(result, SsoConfigurationCheckKind.ClientSecret);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.False);
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(check.Received?.ToEnglish(), Does.Contain(error));
        }
    }

    [Test]
    public async Task TestAsync_NeitherRequestConfirmsTheSecret_ClientSecretIsAWarningAsync()
    {
        _identityProvider.RespondByGrant(TokenEndpoint,
            clientCredentials: Json(new { error = "unsupported_grant_type" }, HttpStatusCode.BadRequest),
            authorisationCode: new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await TestAsync(new SsoConfigurationProposal());
        var check = Check(result, SsoConfigurationCheckKind.ClientSecret);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.True);
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Warning));
        }
    }

    [Test]
    public async Task TestAsync_TokenEndpointAnswersWithoutAnOAuthError_ClientSecretIsAWarningAsync()
    {
        _identityProvider.Respond(TokenEndpoint, new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var check = Check(await TestAsync(new SsoConfigurationProposal()), SsoConfigurationCheckKind.ClientSecret);

        Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Warning));
    }

    [Test]
    public async Task TestAsync_AnotherAuthorityWithoutASecret_NeverSendsTheRunningSecretAsync()
    {
        const string proposedAuthority = "https://attacker.example.net/realms/jim";
        _identityProvider.Respond($"{proposedAuthority}/.well-known/openid-configuration", Json(new Dictionary<string, object>
        {
            ["issuer"] = proposedAuthority,
            ["jwks_uri"] = KeySet,
            ["token_endpoint"] = TokenEndpoint
        }));

        var result = await TestAsync(new SsoConfigurationProposal { Authority = proposedAuthority });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Check(result, SsoConfigurationCheckKind.ClientSecret).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.NotChecked));
            Assert.That(_identityProvider.RequestedUris, Does.Not.Contain(TokenEndpoint));
            Assert.That(_identityProvider.Bodies.Values, Has.None.Contains(RunningSecret));
        }
    }

    // An authority that only looks like the running one is another identity provider: the running secret stays home.
    [TestCase("https://idp.example.com:8443/realms/jim", TestName = "TestAsync_LookalikeAuthority_AnotherPort_WithholdsTheRunningSecretAsync")]
    [TestCase("http://idp.example.com/realms/jim", TestName = "TestAsync_LookalikeAuthority_PlainHttp_WithholdsTheRunningSecretAsync")]
    [TestCase("https://idp.example.com@attacker.example.net/realms/jim", TestName = "TestAsync_LookalikeAuthority_UserInfoBeforeAnotherHost_WithholdsTheRunningSecretAsync")]
    [TestCase("https://idp.example.com.attacker.example.net/realms/jim", TestName = "TestAsync_LookalikeAuthority_HostAsSubdomain_WithholdsTheRunningSecretAsync")]
    [TestCase("https://idp.example.com/realms/jim2", TestName = "TestAsync_LookalikeAuthority_PathPrefix_WithholdsTheRunningSecretAsync")]
    [TestCase("https://idp.example.com/realms/jim/../other", TestName = "TestAsync_LookalikeAuthority_DotSegments_WithholdsTheRunningSecretAsync")]
    public async Task TestAsync_LookalikeAuthority_WithholdsTheRunningSecretAsync(string proposedAuthority)
    {
        // The lookalike answers discovery, pointing at the running identity provider's token endpoint, so the only
        // thing that can stop the secret going is the authority comparison itself.
        var discovery = new Uri(proposedAuthority + "/.well-known/openid-configuration").AbsoluteUri;
        _identityProvider.Respond(discovery, Json(new Dictionary<string, object>
        {
            ["issuer"] = proposedAuthority,
            ["jwks_uri"] = KeySet,
            ["token_endpoint"] = TokenEndpoint
        }));

        var result = await TestAsync(new SsoConfigurationProposal { Authority = proposedAuthority });

        var check = Check(result, SsoConfigurationCheckKind.ClientSecret);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_identityProvider.RequestedUris, Does.Contain(discovery));
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.NotChecked));
            Assert.That(check.Summary.Key, Is.EqualTo("SsoTestSecretWithheld"));
            Assert.That(_identityProvider.RequestedUris, Does.Not.Contain(TokenEndpoint));
            Assert.That(_identityProvider.Bodies.Values, Has.None.Contains(RunningSecret));
        }
    }

    [Test]
    public async Task TestAsync_SameAuthorityWrittenDifferently_StillTestsTheRunningSecretAsync()
    {
        var result = await TestAsync(new SsoConfigurationProposal { Authority = "HTTPS://IDP.Example.COM/realms/jim/" });

        Assert.That(Check(result, SsoConfigurationCheckKind.ClientSecret).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Passed));
    }

    [Test]
    public async Task TestAsync_NoCheckEverCarriesTheSecretAsync()
    {
        _identityProvider.Respond(TokenEndpoint, Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized));

        var result = await TestAsync(new SsoConfigurationProposal { Secret = "proposed-secret-xyz" });

        var everything = string.Join("\n", result.Checks.SelectMany(c => new[] { c.Summary, c.Expected, c.Received, c.Fix })
            .Where(m => m != null).Select(m => m!.ToEnglish()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(everything, Does.Not.Contain("proposed-secret-xyz"));
            Assert.That(everything, Does.Not.Contain(RunningSecret));
        }
    }

    [TestCase("api://jim/access_as_user", "api://jim")]
    [TestCase("api://jim", "api://jim")]
    [TestCase(null, "jim-portal")]
    public async Task TestAsync_ApiScope_PassesNamingTheAudienceTokensMustCarryAsync(string? scope, string audience)
    {
        _environment[Constants.Config.SsoApiScope] = scope;

        var check = Check(await TestAsync(new SsoConfigurationProposal()), SsoConfigurationCheckKind.ApiAudience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Passed));
            Assert.That(check.Expected?.ToEnglish(), Is.EqualTo(audience));
        }
    }

    [TestCase("api://")]
    [TestCase("api:///access_as_user")]
    [TestCase("api://jim/access_as_user openid")]
    public async Task TestAsync_ApiScopeGivesNoUsableAudience_FailsAsync(string scope)
    {
        var check = Check(await TestAsync(new SsoConfigurationProposal { ApiScope = scope }), SsoConfigurationCheckKind.ApiAudience);

        Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
    }

    [Test]
    public async Task TestAsync_ClaimNotListedByTheIdentityProvider_IsAWarningAsync()
    {
        var result = await TestAsync(new SsoConfigurationProposal { ClaimType = "employee_id" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.True);
            Assert.That(Check(result, SsoConfigurationCheckKind.IdentityClaim).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Warning));
        }
    }

    [Test]
    public async Task TestAsync_IdentityProviderListsNoClaims_IdentityClaimNotCheckedAsync()
    {
        _identityProvider.Respond(Discovery, Json(new Dictionary<string, object>
        {
            ["issuer"] = Authority,
            ["jwks_uri"] = KeySet,
            ["token_endpoint"] = TokenEndpoint
        }));

        var check = Check(await TestAsync(new SsoConfigurationProposal()), SsoConfigurationCheckKind.IdentityClaim);

        Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.NotChecked));
    }

    [TestCase("No Such Attribute", "admin", "SsoTestAttributeNotFound")]
    [TestCase("Employee Number", "admin", "SsoTestAttributeUnsupportedType")]
    [TestCase("Object GUID", "admin", "SsoTestAttributeInitialAdminNotGuid")]
    public async Task TestAsync_MetaverseAttributeJimWouldRefuseToStartWith_FailsAsync(string attribute, string initialAdmin, string diagnosis)
    {
        var result = await TestAsync(new SsoConfigurationProposal { MetaverseAttribute = attribute, InitialAdmin = initialAdmin });
        var check = Check(result, SsoConfigurationCheckKind.MetaverseAttribute);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.False);
            Assert.That(check.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(check.Summary.Key, Is.EqualTo(diagnosis));
        }
    }

    [Test]
    public async Task TestAsync_GuidAttributeAndGuidInitialAdmin_PassesAsync()
    {
        var result = await TestAsync(new SsoConfigurationProposal { MetaverseAttribute = "Object GUID", InitialAdmin = "550e8400-e29b-41d4-a716-446655440000" });

        Assert.That(Check(result, SsoConfigurationCheckKind.MetaverseAttribute).Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Passed));
    }

    [Test]
    public async Task TestAsync_EveryMessageRendersInEveryPortalLanguageAsync()
    {
        _identityProvider.Respond(TokenEndpoint, Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized));
        var results = new[]
        {
            await TestAsync(new SsoConfigurationProposal()),
            await TestAsync(new SsoConfigurationProposal { ClaimType = "employee_id", MetaverseAttribute = "Employee Number", ApiScope = "api://" }),
            await TestAsync(new SsoConfigurationProposal { Authority = "https://elsewhere.example.com" })
        };

        var messages = results.SelectMany(r => r.Checks).SelectMany(c => new[] { c.Summary, c.Expected, c.Received, c.Fix }).Where(m => m != null).Select(m => m!);
        foreach (var culture in new[] { "en-GB", "fr", "de" })
        {
            foreach (var message in messages)
            {
                Assert.That(MessageRenderer.TryRender(message, System.Globalization.CultureInfo.GetCultureInfo(culture), System.Globalization.CultureInfo.GetCultureInfo(culture), out _),
                    Is.True, $"{message.Key} in {culture}");
            }
        }
    }

    [Test]
    public void RunningValues_GivesEverySettingButTheSecret()
    {
        var running = CreateTester().RunningValues();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(running.Authority, Is.EqualTo(Authority));
            Assert.That(running.ClientId, Is.EqualTo("jim-portal"));
            Assert.That(running.ApiScope, Is.EqualTo("api://jim/access_as_user"));
            Assert.That(running.ClaimType, Is.EqualTo("sub"));
            Assert.That(running.MetaverseAttribute, Is.EqualTo("Subject Identifier"));
            Assert.That(running.InitialAdmin, Is.EqualTo("admin-subject"));
            Assert.That(running.Secret, Is.Null);
        }
    }

    private Task<SsoConfigurationTestResult> TestAsync(SsoConfigurationProposal proposal) =>
        CreateTester().TestAsync(proposal, CancellationToken.None);

    private SsoConfigurationTester CreateTester()
    {
        return new SsoConfigurationTester(
            () => _identityProvider,
            name => Task.FromResult(_attributes.GetValueOrDefault(name)),
            name => _environment.GetValueOrDefault(name));
    }

    private static SsoConfigurationCheck Check(SsoConfigurationTestResult result, SsoConfigurationCheckKind kind) =>
        result.Checks.Single(c => c.Kind == kind);

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    /// <summary>
    /// The identity provider's side: a response, or a failure, for each address, and a record of what JIM asked for.
    /// Never disposed by the HTTP client, so one instance serves every test.
    /// </summary>
    private sealed class StubIdentityProvider : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _responses = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Func<string?, HttpResponseMessage>> _byGrant = new(StringComparer.Ordinal);

        public List<string> RequestedUris { get; } = [];

        public Dictionary<string, string> Bodies { get; } = new(StringComparer.Ordinal);

        public List<(string Uri, string? Body)> Requests { get; } = [];

        public void Respond(string uri, HttpResponseMessage response)
        {
            var body = response.Content == null ? null : response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var mediaType = response.Content?.Headers.ContentType?.MediaType ?? "application/json";
            var status = response.StatusCode;
            _responses[uri] = () => new HttpResponseMessage(status) { Content = body == null ? null : new StringContent(body, Encoding.UTF8, mediaType) };
            response.Dispose();
            _byGrant.Remove(uri);
        }

        /// <summary>Answers the client credentials grant and the authorisation code grant differently.</summary>
        public void RespondByGrant(string uri, HttpResponseMessage clientCredentials, HttpResponseMessage authorisationCode)
        {
            Respond(uri, clientCredentials);
            var answerClientCredentials = _responses[uri];
            Respond(uri, authorisationCode);
            var answerAuthorisationCode = _responses[uri];
            _byGrant[uri] = body => body != null && body.Contains("grant_type=authorization_code", StringComparison.Ordinal)
                ? answerAuthorisationCode()
                : answerClientCredentials();
        }

        public void Throw(string uri, Exception exception) => _responses[uri] = () => throw exception;

        public void Unreachable(string uri) => Throw(uri, new HttpRequestException("No such host is known."));

        protected override void Dispose(bool disposing)
        {
            // Shared by every HTTP client a test creates.
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            RequestedUris.Add(uri);
            string? body = null;
            if (request.Content != null)
            {
                body = await request.Content.ReadAsStringAsync(cancellationToken);
                Bodies.TryAdd(uri, body);
            }

            Requests.Add((uri, body));
            if (_byGrant.TryGetValue(uri, out var byGrant))
                return byGrant(body);

            return _responses.TryGetValue(uri, out var respond)
                ? respond()
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
