// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Localisation;
using JIM.Models.Security;
using JIM.Web.Resources;
using Serilog;

namespace JIM.Web.Authentication;

/// <summary>
/// Tests sign-in settings before they are applied (#3151): each value left out of a proposal is tested as JIM is running
/// with it, and the rest as proposed. Reads the identity provider's configuration and signing keys, asks it for a token
/// with the client ID and secret, and looks up the Metaverse Attribute, so a mistake shows here rather than as a JIM
/// that will not start or a sign-in that fails. Changes nothing, and keeps no token it is given.
/// </summary>
/// <remarks>
/// JIM's running secret is only ever sent to the identity provider JIM is running with: a proposal naming another
/// authority must carry its own secret for the secret to be tested. No check carries a secret or a token, and nothing
/// the identity provider answers is reported beyond an OAuth error code or an HTTP status.
/// </remarks>
public sealed class SsoConfigurationTester
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] RequiredSettings =
    [
        Constants.Config.SsoAuthority,
        Constants.Config.SsoClientId,
        Constants.Config.SsoSecret,
        Constants.Config.SsoClaimType,
        Constants.Config.SsoMvAttribute,
        Constants.Config.SsoInitialAdmin
    ];

    private readonly Func<HttpMessageHandler> _createHandler;
    private readonly Func<string, Task<MetaverseAttribute?>> _findAttribute;
    private readonly Func<string, string?> _runningValue;

    /// <param name="createHandler">A new handler for the requests to the identity provider: JIM's sign-in back-channel,
    /// so the test trusts exactly the certificates sign-in does.</param>
    /// <param name="findAttribute">Finds a Metaverse Attribute by name.</param>
    /// <param name="runningValue">The value JIM is running with, by environment variable name.</param>
    public SsoConfigurationTester(Func<HttpMessageHandler> createHandler, Func<string, Task<MetaverseAttribute?>> findAttribute,
        Func<string, string?> runningValue)
    {
        _createHandler = createHandler;
        _findAttribute = findAttribute;
        _runningValue = runningValue;
    }

    /// <summary>
    /// The settings JIM is running with, to start a proposal from. Never the secret.
    /// </summary>
    public SsoConfigurationProposal RunningValues() => new()
    {
        Authority = _runningValue(Constants.Config.SsoAuthority),
        ClientId = _runningValue(Constants.Config.SsoClientId),
        ApiScope = _runningValue(Constants.Config.SsoApiScope),
        ClaimType = _runningValue(Constants.Config.SsoClaimType),
        MetaverseAttribute = _runningValue(Constants.Config.SsoMvAttribute),
        InitialAdmin = _runningValue(Constants.Config.SsoInitialAdmin)
    };

    /// <summary>
    /// Runs every check, in the order of <see cref="SsoConfigurationCheckKind"/>.
    /// </summary>
    public async Task<SsoConfigurationTestResult> TestAsync(SsoConfigurationProposal proposal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        var settings = Resolve(proposal);
        using var client = new HttpClient(_createHandler()) { Timeout = RequestTimeout };

        var discovery = await DiscoverAsync(client, settings.Authority, cancellationToken);
        var checks = new List<SsoConfigurationCheck>
        {
            CheckRequiredValues(settings),
            discovery.Check,
            await CheckSigningKeysAsync(client, discovery.Document, cancellationToken),
            await CheckClientSecretAsync(client, settings, discovery.Document, cancellationToken),
            CheckApiAudience(settings),
            CheckIdentityClaim(settings.ClaimType, discovery.Document),
            await CheckMetaverseAttributeAsync(settings)
        };

        var result = new SsoConfigurationTestResult(checks);
        Log.Information("Tested sign-in settings: {Failed} failed, {Warnings} warnings, of {Checks} checks",
            result.FailedCount, result.WarningCount, checks.Count);
        return result;
    }

    private ResolvedSettings Resolve(SsoConfigurationProposal proposal)
    {
        var runningAuthority = _runningValue(Constants.Config.SsoAuthority);
        var authority = proposal.Authority ?? runningAuthority;

        // An empty proposed secret means "test the one JIM is running with", but only against the identity provider JIM
        // is running with: the running secret is never sent anywhere else.
        var proposedSecret = string.IsNullOrEmpty(proposal.Secret) ? null : proposal.Secret;
        var secretWithheld = proposedSecret == null && !SameAuthority(authority, runningAuthority);

        return new ResolvedSettings(
            authority,
            proposal.ClientId ?? _runningValue(Constants.Config.SsoClientId),
            proposedSecret ?? (secretWithheld ? null : _runningValue(Constants.Config.SsoSecret)),
            secretWithheld,
            HasValue(proposedSecret ?? _runningValue(Constants.Config.SsoSecret)),
            proposal.ApiScope ?? _runningValue(Constants.Config.SsoApiScope),
            proposal.ClaimType ?? _runningValue(Constants.Config.SsoClaimType),
            proposal.MetaverseAttribute ?? _runningValue(Constants.Config.SsoMvAttribute),
            proposal.InitialAdmin ?? _runningValue(Constants.Config.SsoInitialAdmin));
    }

    private static SsoConfigurationCheck CheckRequiredValues(ResolvedSettings settings)
    {
        var values = new Dictionary<string, bool>
        {
            [Constants.Config.SsoAuthority] = HasValue(settings.Authority),
            [Constants.Config.SsoClientId] = HasValue(settings.ClientId),
            [Constants.Config.SsoSecret] = settings.SecretGiven,
            [Constants.Config.SsoClaimType] = HasValue(settings.ClaimType),
            [Constants.Config.SsoMvAttribute] = HasValue(settings.MetaverseAttribute),
            [Constants.Config.SsoInitialAdmin] = HasValue(settings.InitialAdmin)
        };
        var missing = RequiredSettings.Where(s => !values[s]).ToList();

        return missing.Count == 0
            ? Passed(SsoConfigurationCheckKind.RequiredValues, RequiredSettings, Message(nameof(SignInText.SsoTestRequiredPassed)))
            : new SsoConfigurationCheck
            {
                Kind = SsoConfigurationCheckKind.RequiredValues,
                Outcome = SsoConfigurationCheckOutcome.Failed,
                Settings = missing,
                Summary = JimMessage.Counted(SignInProblemDiagnosis.Catalogue, nameof(SignInText.SsoTestRequiredMissingOne), missing.Count, missing.Count),
                Received = SignInProblemDiagnosis.Value(string.Join(", ", missing)),
                Fix = Message(nameof(SignInText.SsoTestRequiredMissingFix))
            };
    }

    private static async Task<Discovery> DiscoverAsync(HttpClient client, string? authority, CancellationToken cancellationToken)
    {
        string[] settings = [Constants.Config.SsoAuthority];
        if (!HasValue(authority))
            return new Discovery(NotChecked(SsoConfigurationCheckKind.Discovery, settings, Message(nameof(SignInText.SsoTestNotCheckedMissingValue))), null);

        if (!IsHttpAddress(authority))
        {
            return new Discovery(Failed(SsoConfigurationCheckKind.Discovery, settings, Message(nameof(SignInText.SsoTestDiscoveryInvalidAuthority)),
                received: SignInProblemDiagnosis.Value(authority!),
                fix: Message(nameof(SignInText.SsoTestDiscoveryInvalidAuthorityFix), Constants.Config.SsoAuthority)), null);
        }

        var address = IdentityProviderTrustServer.MetadataAddressFor(authority!);
        var answer = await GetAsync(client, address, cancellationToken);
        if (answer.Failure != null)
            return new Discovery(answer.Failure(SsoConfigurationCheckKind.Discovery, settings, address), null);

        var document = DiscoveryDocument.Parse(answer.Body!);
        if (document == null)
        {
            return new Discovery(Failed(SsoConfigurationCheckKind.Discovery, settings, Message(nameof(SignInText.SsoTestDiscoveryInvalidDocument), address),
                fix: Message(nameof(SignInText.SsoTestDiscoveryInvalidAuthorityFix), Constants.Config.SsoAuthority)), null);
        }

        return new Discovery(Passed(SsoConfigurationCheckKind.Discovery, settings, Message(nameof(SignInText.SsoTestDiscoveryPassed), address),
            received: SignInProblemDiagnosis.Value(document.Issuer)), document);
    }

    private static async Task<SsoConfigurationCheck> CheckSigningKeysAsync(HttpClient client, DiscoveryDocument? document, CancellationToken cancellationToken)
    {
        string[] settings = [Constants.Config.SsoAuthority];
        if (document == null)
            return NotChecked(SsoConfigurationCheckKind.SigningKeys, settings, Message(nameof(SignInText.SsoTestNotCheckedDiscovery)));

        var answer = await GetAsync(client, document.KeySetAddress, cancellationToken);
        if (answer.Failure != null)
            return answer.Failure(SsoConfigurationCheckKind.SigningKeys, settings, document.KeySetAddress);

        var count = CountSigningKeys(answer.Body!);
        return count > 0
            ? Passed(SsoConfigurationCheckKind.SigningKeys, settings, JimMessage.Counted(SignInProblemDiagnosis.Catalogue, nameof(SignInText.SsoTestSigningKeysPassedOne), count, count))
            : Failed(SsoConfigurationCheckKind.SigningKeys, settings, Message(nameof(SignInText.SsoTestSigningKeysNone), document.KeySetAddress),
                fix: Message(nameof(SignInText.SsoTestSigningKeysNoneFix)));
    }

    private static async Task<SsoConfigurationCheck> CheckClientSecretAsync(HttpClient client, ResolvedSettings settings, DiscoveryDocument? document,
        CancellationToken cancellationToken)
    {
        string[] names = [Constants.Config.SsoClientId, Constants.Config.SsoSecret];
        if (settings.SecretWithheld)
            return NotChecked(SsoConfigurationCheckKind.ClientSecret, names, Message(nameof(SignInText.SsoTestSecretWithheld), Constants.Config.SsoAuthority));
        if (!HasValue(settings.ClientId) || !HasValue(settings.Secret))
            return NotChecked(SsoConfigurationCheckKind.ClientSecret, names, Message(nameof(SignInText.SsoTestNotCheckedMissingValue)));
        if (document == null)
            return NotChecked(SsoConfigurationCheckKind.ClientSecret, names, Message(nameof(SignInText.SsoTestNotCheckedDiscovery)));
        if (document.TokenEndpoint == null)
            return Warning(SsoConfigurationCheckKind.ClientSecret, names, Message(nameof(SignInText.SsoTestSecretNoTokenEndpoint)));

        var clientId = SignInProblemDiagnosis.Value(settings.ClientId!);
        var refused = Message(nameof(SignInText.SsoTestSecretRefused), clientId);
        var refusedFix = Message(nameof(SignInText.ProblemInvalidClientFix), Constants.Config.SsoClientId, Constants.Config.SsoSecret);

        // First, a token for the client itself: the answer is plain where the identity provider allows the grant, as Entra
        // ID does for every confidential client.
        var clientCredentials = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        // Entra ID issues no token without a scope; its .default scope asks for whatever the application was granted.
        if (EntraIdAuthority.IsEntraId(settings.Authority))
            clientCredentials["scope"] = $"{settings.ClientId}/.default";

        var first = await RequestTokenAsync(client, document.TokenEndpoint, settings, clientCredentials, cancellationToken);
        if (first.Failure != null)
            return first.Failure(SsoConfigurationCheckKind.ClientSecret, names, document.TokenEndpoint);
        if (first.Succeeded)
            return Passed(SsoConfigurationCheckKind.ClientSecret, names, Message(nameof(SignInText.SsoTestSecretPassed), clientId));
        if (first.Error == "invalid_client")
            return Failed(SsoConfigurationCheckKind.ClientSecret, names, refused, received: first.Received, fix: refusedFix);

        // The identity provider would not issue that token, and its answer does not always say why: Keycloak answers
        // unauthorized_client both to a wrong secret and to a client that may not use the grant, which JIM's client
        // normally may not. So redeem a made-up authorisation code, the grant sign-in itself uses. An identity provider
        // judges the code only once it has accepted the client and its secret, so invalid_grant confirms them; and a
        // client refused here cannot sign anyone in, whichever the reason.
        var authorisationCode = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = "jim-sso-configuration-test"
        };
        var second = await RequestTokenAsync(client, document.TokenEndpoint, settings, authorisationCode, cancellationToken);
        if (second.Failure == null)
        {
            if (second.Error == "invalid_grant")
                return Passed(SsoConfigurationCheckKind.ClientSecret, names, Message(nameof(SignInText.SsoTestSecretPassed), clientId));
            if (second.Error is "invalid_client" or "unauthorized_client")
                return Failed(SsoConfigurationCheckKind.ClientSecret, names, refused, received: second.Received, fix: refusedFix);
        }

        return Warning(SsoConfigurationCheckKind.ClientSecret, names, Message(nameof(SignInText.SsoTestSecretNotConfirmed)),
            received: first.Received, fix: Message(nameof(SignInText.SsoTestSecretNotConfirmedFix)));
    }

    /// <summary>
    /// Asks the token endpoint for a token with the client ID and secret. Any token issued is discarded unread.
    /// </summary>
    private static async Task<TokenAnswer> RequestTokenAsync(HttpClient client, string tokenEndpoint, ResolvedSettings settings,
        Dictionary<string, string> grant, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>(grant)
        {
            ["client_id"] = settings.ClientId!,
            ["client_secret"] = settings.Secret!
        };

        try
        {
            using var content = new FormUrlEncodedContent(form);
            using var response = await client.PostAsync(tokenEndpoint, content, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new TokenAnswer(true, null, null, null);

            // Only the OAuth error code is reported: the rest of the answer is the identity provider's to word, and is
            // not read.
            var error = ReadOAuthError(await response.Content.ReadAsStringAsync(cancellationToken));
            return new TokenAnswer(false, error, SignInProblemDiagnosis.Value(error ?? StatusText(response.StatusCode)), null);
        }
        catch (Exception ex) when (IsRequestFailure(ex, cancellationToken))
        {
            return new TokenAnswer(false, null, null, RequestFailure(ex));
        }
    }

    private static SsoConfigurationCheck CheckApiAudience(ResolvedSettings settings)
    {
        string[] names = [Constants.Config.SsoApiScope];
        var scope = settings.ApiScope;
        if (scope != null && HasValue(scope) && (scope.Any(char.IsWhiteSpace) || !NamesAnApplication(scope)))
        {
            return Failed(SsoConfigurationCheckKind.ApiAudience, names, Message(nameof(SignInText.SsoTestApiScopeInvalid)),
                expected: Message(nameof(SignInText.SsoTestApiScopeInvalidExpected)),
                received: SignInProblemDiagnosis.Value(scope),
                fix: Message(nameof(SignInText.SsoTestApiScopeInvalidFix), Constants.Config.SsoApiScope));
        }

        var audience = ApiAudienceResolver.Resolve(settings.Authority, scope, settings.ClientId);
        return HasValue(audience)
            ? Passed(SsoConfigurationCheckKind.ApiAudience, names, Message(nameof(SignInText.SsoTestApiAudiencePassed)),
                expected: SignInProblemDiagnosis.Value(audience!))
            : NotChecked(SsoConfigurationCheckKind.ApiAudience, names, Message(nameof(SignInText.SsoTestNotCheckedMissingValue)));
    }

    private static SsoConfigurationCheck CheckIdentityClaim(string? claimType, DiscoveryDocument? document)
    {
        string[] names = [Constants.Config.SsoClaimType];
        if (!HasValue(claimType))
            return NotChecked(SsoConfigurationCheckKind.IdentityClaim, names, Message(nameof(SignInText.SsoTestNotCheckedMissingValue)));
        if (document == null)
            return NotChecked(SsoConfigurationCheckKind.IdentityClaim, names, Message(nameof(SignInText.SsoTestNotCheckedDiscovery)));
        if (document.ClaimsSupported.Count == 0)
            return NotChecked(SsoConfigurationCheckKind.IdentityClaim, names, Message(nameof(SignInText.SsoTestClaimNoList)));

        var claim = SignInProblemDiagnosis.Value(claimType!);
        return document.ClaimsSupported.Contains(claimType!, StringComparer.Ordinal)
            ? Passed(SsoConfigurationCheckKind.IdentityClaim, names, Message(nameof(SignInText.SsoTestClaimPassed), claim))
            : Warning(SsoConfigurationCheckKind.IdentityClaim, names, Message(nameof(SignInText.SsoTestClaimNotListed), claim),
                expected: claim,
                received: SignInProblemDiagnosis.Value(string.Join(", ", document.ClaimsSupported)),
                fix: Message(nameof(SignInText.SsoTestClaimNotListedFix), Constants.Config.SsoClaimType));
    }

    private async Task<SsoConfigurationCheck> CheckMetaverseAttributeAsync(ResolvedSettings settings)
    {
        string[] names = [Constants.Config.SsoMvAttribute];
        if (!HasValue(settings.MetaverseAttribute))
            return NotChecked(SsoConfigurationCheckKind.MetaverseAttribute, names, Message(nameof(SignInText.SsoTestNotCheckedMissingValue)));

        var name = SignInProblemDiagnosis.Value(settings.MetaverseAttribute!);
        var attribute = await _findAttribute(settings.MetaverseAttribute!);
        if (attribute == null)
        {
            return Failed(SsoConfigurationCheckKind.MetaverseAttribute, names, Message(nameof(SignInText.SsoTestAttributeNotFound), name),
                fix: Message(nameof(SignInText.SsoTestAttributeNotFoundFix), Constants.Config.SsoMvAttribute));
        }

        return AuthServer.ClassifySsoIdentifier(attribute, settings.InitialAdmin) switch
        {
            SsoIdentifierProblem.InitialAdminNotGuid => Failed(SsoConfigurationCheckKind.MetaverseAttribute,
                [Constants.Config.SsoMvAttribute, Constants.Config.SsoInitialAdmin],
                Message(nameof(SignInText.SsoTestAttributeInitialAdminNotGuid), name),
                fix: Message(nameof(SignInText.SsoTestAttributeInitialAdminNotGuidFix), Constants.Config.SsoInitialAdmin)),
            SsoIdentifierProblem.UnsupportedAttributeType => Failed(SsoConfigurationCheckKind.MetaverseAttribute, names,
                Message(nameof(SignInText.SsoTestAttributeUnsupportedType), name),
                received: SignInProblemDiagnosis.Value(attribute.Type.ToString()),
                fix: Message(nameof(SignInText.SsoTestAttributeUnsupportedTypeFix), Constants.Config.SsoMvAttribute)),
            _ => Passed(SsoConfigurationCheckKind.MetaverseAttribute, names, Message(nameof(SignInText.SsoTestAttributePassed), name))
        };
    }

    /// <summary>
    /// Reads an address, turning every way it can fail into the check that reports it.
    /// </summary>
    private static async Task<Answer> GetAsync(HttpClient client, string address, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(address, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var status = StatusText(response.StatusCode);
                return new Answer(null, (kind, settings, at) => Failed(kind, settings, Message(nameof(SignInText.SsoTestRequestRefused), at),
                    received: SignInProblemDiagnosis.Value(status),
                    fix: Message(nameof(SignInText.SsoTestDiscoveryInvalidAuthorityFix), Constants.Config.SsoAuthority)));
            }

            return new Answer(await response.Content.ReadAsStringAsync(cancellationToken), null);
        }
        catch (Exception ex) when (IsRequestFailure(ex, cancellationToken))
        {
            return new Answer(null, RequestFailure(ex));
        }
    }

    private static Func<SsoConfigurationCheckKind, IReadOnlyList<string>, string, SsoConfigurationCheck> RequestFailure(Exception ex)
    {
        if (IsUntrusted(ex))
        {
            return (kind, settings, at) => Failed(kind, settings, Message(KeyFor(kind, nameof(SignInText.SsoTestDiscoveryUntrusted)), at),
                fix: Message(nameof(SignInText.SsoTestUntrustedFix)));
        }

        var reason = ex is TaskCanceledException ? Message(nameof(SignInText.SsoTestTimedOut)) : SignInProblemDiagnosis.Value(ex.Message);
        return (kind, settings, at) => Failed(kind, settings, Message(KeyFor(kind, nameof(SignInText.SsoTestDiscoveryUnreachable)), at),
            received: reason,
            fix: Message(nameof(SignInText.SsoTestUnreachableFix), Constants.Config.SsoAuthority));
    }

    /// <summary>The discovery check's wording names the authority; every later request names only its address.</summary>
    private static string KeyFor(SsoConfigurationCheckKind kind, string discoveryKey) =>
        kind == SsoConfigurationCheckKind.Discovery
            ? discoveryKey
            : discoveryKey == nameof(SignInText.SsoTestDiscoveryUntrusted) ? nameof(SignInText.SsoTestRequestUntrusted) : nameof(SignInText.SsoTestRequestUnreachable);

    private static bool IsRequestFailure(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or InvalidOperationException;

    private static bool IsUntrusted(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is AuthenticationException)
                return true;
        }

        return false;
    }

    private static int CountSigningKeys(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("keys", out var keys)
                || keys.ValueKind != JsonValueKind.Array)
                return 0;

            return keys.EnumerateArray().Count(k => k.ValueKind == JsonValueKind.Object
                && (!k.TryGetProperty("use", out var use) || use.ValueKind != JsonValueKind.String || use.GetString() == "sig"));
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static string? ReadOAuthError(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                && IsOAuthErrorCode(error.GetString())
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// An OAuth error code is a short run of printable ASCII (RFC 6749, 5.2); anything else is not echoed.
    /// </summary>
    private static bool IsOAuthErrorCode(string? code) =>
        !string.IsNullOrEmpty(code) && code.Length <= 64 && code.All(c => c is >= '!' and <= '~' && c != '"' && c != '\\');

    private static string StatusText(HttpStatusCode status) => $"HTTP {(int)status} {status}";

    /// <summary>
    /// Whether an <c>api://</c> scope names an application: the part after the scheme, before any permission, is not
    /// empty. Any other scope names no audience and is left to the client ID.
    /// </summary>
    private static bool NamesAnApplication(string scope)
    {
        const string apiScheme = "api://";
        if (!scope.StartsWith(apiScheme, StringComparison.Ordinal))
            return true;

        var rest = scope[apiScheme.Length..];
        var separator = rest.IndexOf('/');
        return (separator < 0 ? rest : rest[..separator]).Length > 0;
    }

    private static bool IsHttpAddress(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>
    /// Whether two authorities are the same identity provider: the scheme and host compared as addresses, the path as
    /// written, and a trailing slash ignored.
    /// </summary>
    private static bool SameAuthority(string? a, string? b)
    {
        if (!Uri.TryCreate(a?.TrimEnd('/'), UriKind.Absolute, out var first) || !Uri.TryCreate(b?.TrimEnd('/'), UriKind.Absolute, out var second))
            return false;

        return Uri.Compare(first, second, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.Ordinal) == 0;
    }

    private static bool HasValue(string? value) => !string.IsNullOrWhiteSpace(value);

    private static JimMessage Message(string key, params MessageArgument[] arguments) => JimMessage.Create(SignInProblemDiagnosis.Catalogue, key, arguments);

    private static SsoConfigurationCheck Passed(SsoConfigurationCheckKind kind, IReadOnlyList<string> settings, JimMessage summary,
        JimMessage? expected = null, JimMessage? received = null) =>
        Check(kind, SsoConfigurationCheckOutcome.Passed, settings, summary, expected, received, null);

    private static SsoConfigurationCheck Failed(SsoConfigurationCheckKind kind, IReadOnlyList<string> settings, JimMessage summary,
        JimMessage? expected = null, JimMessage? received = null, JimMessage? fix = null) =>
        Check(kind, SsoConfigurationCheckOutcome.Failed, settings, summary, expected, received, fix);

    private static SsoConfigurationCheck Warning(SsoConfigurationCheckKind kind, IReadOnlyList<string> settings, JimMessage summary,
        JimMessage? expected = null, JimMessage? received = null, JimMessage? fix = null) =>
        Check(kind, SsoConfigurationCheckOutcome.Warning, settings, summary, expected, received, fix);

    private static SsoConfigurationCheck NotChecked(SsoConfigurationCheckKind kind, IReadOnlyList<string> settings, JimMessage summary) =>
        Check(kind, SsoConfigurationCheckOutcome.NotChecked, settings, summary, null, null, null);

    private static SsoConfigurationCheck Check(SsoConfigurationCheckKind kind, SsoConfigurationCheckOutcome outcome, IReadOnlyList<string> settings,
        JimMessage summary, JimMessage? expected, JimMessage? received, JimMessage? fix) =>
        new() { Kind = kind, Outcome = outcome, Settings = settings, Summary = summary, Expected = expected, Received = received, Fix = fix };

    private sealed record ResolvedSettings(string? Authority, string? ClientId, string? Secret, bool SecretWithheld, bool SecretGiven,
        string? ApiScope, string? ClaimType, string? MetaverseAttribute, string? InitialAdmin);

    private sealed record Discovery(SsoConfigurationCheck Check, DiscoveryDocument? Document);

    /// <summary>What the token endpoint answered: a token, an OAuth error, or no answer at all.</summary>
    private sealed record TokenAnswer(bool Succeeded, string? Error, JimMessage? Received,
        Func<SsoConfigurationCheckKind, IReadOnlyList<string>, string, SsoConfigurationCheck>? Failure);

    private sealed record Answer(string? Body, Func<SsoConfigurationCheckKind, IReadOnlyList<string>, string, SsoConfigurationCheck>? Failure);

    /// <summary>The parts of the identity provider's configuration the checks read.</summary>
    private sealed record DiscoveryDocument(string Issuer, string KeySetAddress, string? TokenEndpoint, IReadOnlyList<string> ClaimsSupported)
    {
        /// <summary>The document, or null when the body is not an OpenID Connect configuration.</summary>
        public static DiscoveryDocument? Parse(string body)
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return null;

                var issuer = Text(root, "issuer");
                var keySet = Text(root, "jwks_uri");
                if (issuer == null || !IsHttpAddress(keySet))
                    return null;

                var tokenEndpoint = Text(root, "token_endpoint");
                var claims = root.TryGetProperty("claims_supported", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!).ToList()
                    : [];

                return new DiscoveryDocument(issuer, keySet!, IsHttpAddress(tokenEndpoint) ? tokenEndpoint : null, claims);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
