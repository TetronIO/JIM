// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Web.Resources;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.RegularExpressions;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Serilog;

namespace JIM.Web.Authentication;

/// <summary>
/// Turns a sign-in failure into the setting involved, the value JIM expected and the value it received (#2443), so an
/// administrator need not read the log's exceptions, or JIM's source, to find which value is wrong. Only failures a
/// setting explains are diagnosed: a person the identity provider refused, or a sign-in a retry recovers
/// (<see cref="OidcSignInRecovery"/>), is not a problem with JIM's configuration. A diagnosis never carries a token, a
/// secret or a claim's value.
/// </summary>
public static partial class SignInProblemDiagnosis
{
    /// <summary>The page that explains a portal sign-in a setting stopped.</summary>
    public const string ProblemPagePath = "/sign-in-problem";

    internal const string Catalogue = "JIM.Web:SignInText";

    private static JimMessage None => Message(nameof(SignInText.ProblemNone));

    /// <summary>
    /// Diagnoses a failed portal sign-in: an ID token for another audience, from another issuer or signed with an
    /// algorithm JIM does not accept, or an error the identity provider returned that names JIM's client or the scopes it
    /// asked for.
    /// </summary>
    /// <param name="failure">What stopped the sign-in.</param>
    /// <param name="options">The portal's sign-in options.</param>
    /// <param name="idTokenAlgorithm">The algorithm that signed the ID token the identity provider returned, as
    /// <see cref="RememberIdTokenAlgorithm"/> recorded it; null when there was none.</param>
    /// <returns>The diagnosis, or null when no setting explains the failure.</returns>
    public static SignInProblemReport? DiagnosePortalFailure(Exception? failure, OpenIdConnectOptions options, string? idTokenAlgorithm = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        return failure switch
        {
            null => null,
            AggregateException aggregate => aggregate.InnerExceptions.Select(e => DiagnosePortalFailure(e, options, idTokenAlgorithm)).FirstOrDefault(r => r != null),
            SecurityTokenInvalidAudienceException audience => Report(
                SignInProblemSource.Portal,
                Constants.Config.SsoClientId,
                Message(nameof(SignInText.ProblemWrongAudienceDescription)),
                ValueOrNone(options.ClientId),
                ValueOrNone(audience.InvalidAudience),
                Message(nameof(SignInText.ProblemWrongAudienceFix), Constants.Config.SsoClientId)),
            SecurityTokenInvalidIssuerException issuer => Report(
                SignInProblemSource.Portal,
                Constants.Config.SsoValidIssuers,
                Message(nameof(SignInText.ProblemWrongIssuerDescription)),
                JoinOrNone(PortalIssuers(options)),
                ValueOrNone(issuer.InvalidIssuer),
                IssuerFix),
            SecurityTokenInvalidAlgorithmException algorithm => PortalAlgorithmReport(options, algorithm.InvalidAlgorithm),
            // IdentityModel reports an algorithm outside the list as a failed signature (IDX10511). A key JIM has not
            // fetched is not that, and a retry recovers it (OidcSignInRecovery).
            SecurityTokenInvalidSignatureException and not SecurityTokenSignatureKeyNotFoundException
                when IsOutsideTheList(options.TokenValidationParameters.ValidAlgorithms, idTokenAlgorithm) =>
                PortalAlgorithmReport(options, idTokenAlgorithm),
            OpenIdConnectProtocolException protocol => DiagnoseProtocolError(ReadErrorCode(protocol), options),
            _ => null
        };
    }

    /// <summary>
    /// The page explaining a problem, by its identifier alone: the values stay in JIM.
    /// </summary>
    public static string PagePathFor(SignInProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        return $"{ProblemPagePath}?id={problem.Id}";
    }

    /// <summary>
    /// Handles a failed portal sign-in, for the OpenID Connect handler's <c>OnRemoteFailure</c> event, when a setting
    /// explains it: records the problem, and shows the page naming it instead of the error page.
    /// </summary>
    /// <returns>Whether the failure was handled. One no setting explains is left alone.</returns>
    public static bool TryHandleRemoteFailure(RemoteFailureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Options is not OpenIdConnectOptions options
            || DiagnosePortalFailure(context.Failure, options, RememberedIdTokenAlgorithm(context.HttpContext)) is not { } report)
            return false;

        var problem = context.HttpContext.RequestServices.GetRequiredService<SignInProblemLog>().Record(report);
        context.Response.Redirect(PagePathFor(problem));
        context.HandleResponse();
        return true;
    }

    /// <summary>
    /// Records, for the OpenID Connect handler's <c>OnTokenResponseReceived</c> event, which algorithm signed the ID token
    /// the identity provider's token endpoint returned, so a sign-in refused for that algorithm can say so: IdentityModel
    /// reports it only as a failed signature. Only the algorithm is held, for this request alone, never the token. The
    /// response came straight from the identity provider over JIM's back-channel, so its header can be read before the
    /// token is validated.
    /// </summary>
    public static void RememberIdTokenAlgorithm(TokenResponseReceivedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var idToken = context.TokenEndpointResponse?.IdToken;
        if (string.IsNullOrEmpty(idToken))
            return;

        try
        {
            var algorithm = new JsonWebToken(idToken).Alg;
            if (!string.IsNullOrEmpty(algorithm))
                context.HttpContext.Items[IdTokenAlgorithmItem] = algorithm;
        }
        catch (ArgumentException ex)
        {
            // Not a token JIM can read; its validation will say why.
            Log.Debug(ex, "Could not read the algorithm of the ID token the identity provider returned");
        }
    }

    /// <summary>The algorithm <see cref="RememberIdTokenAlgorithm"/> recorded for this request, or null.</summary>
    public static string? RememberedIdTokenAlgorithm(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return httpContext.Items.TryGetValue(IdTokenAlgorithmItem, out var value) ? value as string : null;
    }

    private static readonly object IdTokenAlgorithmItem = new();

    /// <summary>
    /// Diagnoses an access token refused for its audience, issuer or signing algorithm, once its signature and lifetime
    /// have been checked,
    /// so only a token the identity provider really issued is diagnosed. Anyone can send a token naming any audience,
    /// and diagnosing those would let them fill the diagnostics with misleading values.
    /// </summary>
    /// <returns>The diagnoses, or none when the token is not one the identity provider issued, or nothing is wrong
    /// with its audience, issuer or signing algorithm.</returns>
    public static async Task<IReadOnlyList<SignInProblemReport>> DiagnoseRefusedAccessTokenAsync(string token, JwtBearerOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        try
        {
            var configuration = options.ConfigurationManager != null
                ? await options.ConfigurationManager.GetConfigurationAsync(cancellationToken)
                : options.Configuration;

            // As JwtBearerHandler builds its parameters, with the three checks being diagnosed turned off. The signature
            // is still checked, against the identity provider's keys, whatever algorithm signed it.
            var parameters = options.TokenValidationParameters.Clone();
            parameters.ConfigurationManager = null;
            parameters.ValidateAudience = false;
            parameters.ValidateIssuer = false;
            parameters.ValidAlgorithms = null;
            if (configuration != null)
                parameters.IssuerSigningKeys = (parameters.IssuerSigningKeys ?? []).Concat(configuration.SigningKeys).ToList();

            foreach (var handler in options.TokenHandlers)
            {
                var result = await handler.ValidateTokenAsync(token, parameters);
                if (!result.IsValid)
                    continue;

                var audiences = new[] { options.Audience, options.TokenValidationParameters.ValidAudience }
                    .Concat(options.TokenValidationParameters.ValidAudiences ?? []);
                var issuers = new[] { options.TokenValidationParameters.ValidIssuer }
                    .Concat(options.TokenValidationParameters.ValidIssuers ?? [])
                    .Concat(DiscoveredIssuers.From(configuration));
                return DiagnoseAccessToken(result.SecurityToken, NonEmpty(audiences), NonEmpty(issuers), options.Authority,
                    options.TokenValidationParameters.ValidAlgorithms?.ToList());
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Diagnosing never changes the outcome: the token is refused either way.
            Log.Debug(ex, "Could not diagnose a refused access token");
        }

        return [];
    }

    /// <summary>
    /// Diagnoses an access token the identity provider issued: whether it carries an audience JIM expects, comes from an
    /// issuer JIM accepts, and is signed with an algorithm JIM accepts. A version 1 token from Microsoft Entra ID fails
    /// the first two, and both are fixed by asking for version 2 tokens (#2367), so that is the fix each names.
    /// </summary>
    /// <param name="token">The token, already validated against the identity provider's keys.</param>
    /// <param name="expectedAudiences">The audiences JIM expects.</param>
    /// <param name="acceptedIssuers">The issuers JIM accepts.</param>
    /// <param name="authority">The identity provider's authority, to recognise Microsoft Entra ID.</param>
    /// <param name="acceptedAlgorithms">The signing algorithms JIM accepts; null or empty for any.</param>
    public static IReadOnlyList<SignInProblemReport> DiagnoseAccessToken(SecurityToken token, IReadOnlyCollection<string> expectedAudiences,
        IReadOnlyCollection<string> acceptedIssuers, string? authority = null, IReadOnlyCollection<string>? acceptedAlgorithms = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(expectedAudiences);
        ArgumentNullException.ThrowIfNull(acceptedIssuers);

        var tokenAudiences = token switch
        {
            JsonWebToken jwt => jwt.Audiences.ToList(),
            JwtSecurityToken jwt => jwt.Audiences.ToList(),
            _ => []
        };

        var entraIdVersion1 = EntraIdAuthority.IsEntraId(authority)
            && token.Issuer.StartsWith(EntraIdVersion1IssuerPrefix, StringComparison.OrdinalIgnoreCase);

        var reports = new List<SignInProblemReport>();
        if (expectedAudiences.Count > 0 && !tokenAudiences.Intersect(expectedAudiences, StringComparer.Ordinal).Any())
        {
            reports.Add(Report(
                SignInProblemSource.Api,
                Constants.Config.SsoApiScope,
                Message(nameof(SignInText.ProblemApiWrongAudienceDescription)),
                JoinOrNone(expectedAudiences),
                JoinOrNone(tokenAudiences),
                entraIdVersion1
                    ? EntraIdVersion1Fix
                    : Message(nameof(SignInText.ProblemApiWrongAudienceFix), Constants.Config.SsoApiScope, Constants.Config.SsoClientId)));
        }

        if (acceptedIssuers.Count > 0 && !acceptedIssuers.Contains(token.Issuer, StringComparer.Ordinal))
        {
            reports.Add(Report(
                SignInProblemSource.Api,
                Constants.Config.SsoValidIssuers,
                Message(nameof(SignInText.ProblemApiWrongIssuerDescription)),
                JoinOrNone(acceptedIssuers),
                ValueOrNone(token.Issuer),
                entraIdVersion1 ? EntraIdVersion1Fix : IssuerFix));
        }

        var algorithm = token switch
        {
            JsonWebToken jwt => jwt.Alg,
            JwtSecurityToken jwt => jwt.Header.Alg,
            _ => null
        };
        if (IsOutsideTheList(acceptedAlgorithms, algorithm))
        {
            reports.Add(Report(
                SignInProblemSource.Api,
                Constants.Config.SsoValidAlgorithms,
                Message(nameof(SignInText.ProblemApiWrongAlgorithmDescription)),
                JoinOrNone(acceptedAlgorithms!),
                ValueOrNone(algorithm),
                AlgorithmFix));
        }

        return reports;
    }

    /// <summary>
    /// Diagnoses a sign-in that carried no claim of the type JIM identifies people by. It names the claim types the
    /// sign-in did carry, never their values.
    /// </summary>
    public static SignInProblemReport MissingClaim(SignInProblemSource source, string claimType, IEnumerable<Claim> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);

        return Report(
            source,
            Constants.Config.SsoClaimType,
            Message(nameof(SignInText.ProblemMissingClaimDescription), claimType),
            Value(claimType),
            JoinOrNone(claims.Select(c => c.Type).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()),
            Message(nameof(SignInText.ProblemMissingClaimFix), Constants.Config.SsoClaimType, claimType));
    }

    /// <summary>
    /// Diagnoses a sign-in whose identifier more than one User has, so JIM cannot tell which of them is signing in
    /// (#3447). It says how many, never which: the page showing it is anonymous. The log names them.
    /// </summary>
    public static SignInProblemReport UserNotUnique(SignInProblemSource source, MetaverseObjectNotUniqueException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        return Report(
            source,
            Constants.Config.SsoMvAttribute,
            Message(nameof(SignInText.ProblemUserNotUniqueDescription), failure.AttributeName),
            Value("1"),
            Value(failure.MetaverseObjectIds.Count.ToString(CultureInfo.InvariantCulture)),
            Message(nameof(SignInText.ProblemUserNotUniqueFix), failure.AttributeName));
    }

    private const string EntraIdVersion1IssuerPrefix = "https://sts.windows.net/";

    private static JimMessage EntraIdVersion1Fix => Message(nameof(SignInText.ProblemEntraVersion1Fix));

    private static SignInProblemReport PortalAlgorithmReport(OpenIdConnectOptions options, string? algorithm) => Report(
        SignInProblemSource.Portal,
        Constants.Config.SsoValidAlgorithms,
        Message(nameof(SignInText.ProblemWrongAlgorithmDescription)),
        JoinOrNone(options.TokenValidationParameters.ValidAlgorithms ?? []),
        ValueOrNone(algorithm),
        AlgorithmFix);

    /// <summary>Whether a list of accepted algorithms is set and leaves out the one given.</summary>
    internal static bool IsOutsideTheList(IEnumerable<string>? acceptedAlgorithms, string? algorithm) =>
        !string.IsNullOrEmpty(algorithm) && acceptedAlgorithms?.ToList() is { Count: > 0 } accepted
        && !accepted.Contains(algorithm, StringComparer.Ordinal);

    private static JimMessage AlgorithmFix => Message(nameof(SignInText.ProblemAlgorithmFix), Constants.Config.SsoValidAlgorithms);

    private static JimMessage IssuerFix =>
        Message(nameof(SignInText.ProblemIssuerFix), Constants.Config.SsoValidIssuers, Constants.Config.SsoAuthority);

    private static SignInProblemReport? DiagnoseProtocolError(string? error, OpenIdConnectOptions options) => error switch
    {
        "invalid_client" => Report(
            SignInProblemSource.Portal,
            Constants.Config.SsoSecret,
            Message(nameof(SignInText.ProblemInvalidClientDescription)),
            Message(nameof(SignInText.ProblemInvalidClientExpected), options.ClientId),
            Value(error),
            Message(nameof(SignInText.ProblemInvalidClientFix), Constants.Config.SsoClientId, Constants.Config.SsoSecret)),
        "unauthorized_client" => Report(
            SignInProblemSource.Portal,
            Constants.Config.SsoClientId,
            Message(nameof(SignInText.ProblemUnauthorizedClientDescription)),
            Message(nameof(SignInText.ProblemUnauthorizedClientExpected), options.ClientId),
            Value(error),
            Message(nameof(SignInText.ProblemUnauthorizedClientFix), Constants.Config.SsoClientId)),
        "invalid_scope" or "invalid_resource" => Report(
            SignInProblemSource.Portal,
            Constants.Config.SsoApiScope,
            Message(nameof(SignInText.ProblemInvalidScopeDescription)),
            Value(string.Join(' ', options.Scope)),
            Value(error),
            Message(nameof(SignInText.ProblemInvalidScopeFix), Constants.Config.SsoApiScope)),
        _ => null
    };

    /// <summary>
    /// The error code the identity provider returned: the OpenID Connect handler puts it in the exception's data, and in
    /// its message. Only the code is read; the description the identity provider may add is never held.
    /// </summary>
    private static string? ReadErrorCode(OpenIdConnectProtocolException exception)
    {
        if (exception.Data["error"] is string error && !string.IsNullOrEmpty(error))
            return error;

        var match = ErrorCodePattern().Match(exception.Message);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex("^Message contains error: '([a-z_]+)'", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCodePattern();

    private static IEnumerable<string> PortalIssuers(OpenIdConnectOptions options) =>
        NonEmpty(new[] { options.TokenValidationParameters.ValidIssuer, options.Configuration?.Issuer }
            .Concat(options.TokenValidationParameters.ValidIssuers ?? []));

    private static List<string> NonEmpty(IEnumerable<string?> values) =>
        values.Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct(StringComparer.Ordinal).ToList();

    private static JimMessage ValueOrNone(string? value) => string.IsNullOrEmpty(value) ? None : Value(value);

    private static JimMessage JoinOrNone(IEnumerable<string> values) => ValueOrNone(string.Join(", ", values));

    private static JimMessage Message(string key, params MessageArgument[] arguments) => JimMessage.Create(Catalogue, key, arguments);

    internal static JimMessage Value(string value) => Message(nameof(SignInText.ProblemValue), value);

    /// <summary>
    /// A report holding its texts in English, rendered now, for the REST API and the log, and as messages for the portal,
    /// which renders them in its reader's language. Never in the language of the request that met the failure (#3030).
    /// </summary>
    private static SignInProblemReport Report(SignInProblemSource source, string setting, JimMessage description, JimMessage expected,
        JimMessage received, JimMessage fix) =>
        new(source, setting, description.ToEnglish(), expected.ToEnglish(), received.ToEnglish(), fix.ToEnglish())
        {
            Text = new SignInProblemText(description, expected, received, fix)
        };
}
