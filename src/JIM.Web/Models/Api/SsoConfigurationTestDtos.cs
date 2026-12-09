// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations;
using JIM.Models.Localisation;
using JIM.Models.Security;

namespace JIM.Web.Models.Api;

/// <summary>
/// Sign-in settings to test before they are applied. Leave a value out to test the one JIM is running with.
/// </summary>
public class SsoConfigurationTestRequest
{
    /// <summary>
    /// The identity provider's address, as for <c>JIM_SSO_AUTHORITY</c>.
    /// </summary>
    [StringLength(2048)]
    public string? Authority { get; set; }

    /// <summary>
    /// The portal's client ID, as for <c>JIM_SSO_CLIENT_ID</c>.
    /// </summary>
    [StringLength(512)]
    public string? ClientId { get; set; }

    /// <summary>
    /// The portal's client secret, as for <c>JIM_SSO_SECRET</c>. Leave it out or empty to test the running secret,
    /// which JIM sends only to the identity provider it is running with: to test a different authority, give its secret.
    /// The secret is used for the test alone, and never returned.
    /// </summary>
    [StringLength(2048)]
    public string? Secret { get; set; }

    /// <summary>
    /// The scope access tokens for the REST API are granted under, as for <c>JIM_SSO_API_SCOPE</c>.
    /// </summary>
    [StringLength(2048)]
    public string? ApiScope { get; set; }

    /// <summary>
    /// The claim that identifies a person, as for <c>JIM_SSO_CLAIM_TYPE</c>.
    /// </summary>
    [StringLength(256)]
    public string? ClaimType { get; set; }

    /// <summary>
    /// The Metaverse Attribute that holds the claim's value, as for <c>JIM_SSO_MV_ATTRIBUTE</c>.
    /// </summary>
    [StringLength(256)]
    public string? MetaverseAttribute { get; set; }

    /// <summary>
    /// The initial administrator's claim value, as for <c>JIM_SSO_INITIAL_ADMIN</c>.
    /// </summary>
    [StringLength(512)]
    public string? InitialAdmin { get; set; }

    /// <summary>
    /// The proposal the checks read.
    /// </summary>
    public SsoConfigurationProposal ToProposal() => new()
    {
        Authority = Authority,
        ClientId = ClientId,
        Secret = Secret,
        ApiScope = ApiScope,
        ClaimType = ClaimType,
        MetaverseAttribute = MetaverseAttribute,
        InitialAdmin = InitialAdmin
    };
}

/// <summary>
/// What testing sign-in settings found. Nothing was changed.
/// </summary>
public class SsoConfigurationTestDto
{
    /// <summary>
    /// Whether no check failed. A warning does not stop sign-in settings passing.
    /// </summary>
    public bool Passed { get; set; }

    /// <summary>
    /// How many checks failed.
    /// </summary>
    public int FailedCount { get; set; }

    /// <summary>
    /// How many checks passed with a warning.
    /// </summary>
    public int WarningCount { get; set; }

    /// <summary>
    /// Every check, in the order they run.
    /// </summary>
    public List<SsoConfigurationCheckDto> Checks { get; set; } = [];

    /// <summary>
    /// Builds the response from a test's result, its text in English.
    /// </summary>
    public static SsoConfigurationTestDto FromResult(SsoConfigurationTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new SsoConfigurationTestDto
        {
            Passed = result.Passed,
            FailedCount = result.FailedCount,
            WarningCount = result.WarningCount,
            Checks = result.Checks.Select(SsoConfigurationCheckDto.FromCheck).ToList()
        };
    }
}

/// <summary>
/// One check of sign-in settings. It never holds a secret or a token.
/// </summary>
public class SsoConfigurationCheckDto
{
    /// <summary>
    /// Which check: <c>RequiredValues</c>, <c>Discovery</c>, <c>SigningKeys</c>, <c>ClientSecret</c>, <c>ApiAudience</c>,
    /// <c>IdentityClaim</c> or <c>MetaverseAttribute</c>.
    /// </summary>
    public SsoConfigurationCheckKind Check { get; set; }

    /// <summary>
    /// What it found: <c>Passed</c>, <c>Failed</c>, <c>Warning</c>, or <c>NotChecked</c> when a value it needs is missing
    /// or an earlier check failed.
    /// </summary>
    public SsoConfigurationCheckOutcome Outcome { get; set; }

    /// <summary>
    /// The settings the check is about, such as <c>JIM_SSO_AUTHORITY</c>: for a problem, the ones to change.
    /// </summary>
    public List<string> Settings { get; set; } = [];

    /// <summary>
    /// What the check found, in a sentence.
    /// </summary>
    public required string Summary { get; set; }

    /// <summary>
    /// The value the check expected. Null when it expected nothing in particular.
    /// </summary>
    public string? Expected { get; set; }

    /// <summary>
    /// The value the check found, such as the identity provider's issuer or the error it answered with. Null when there
    /// is nothing to show.
    /// </summary>
    public string? Received { get; set; }

    /// <summary>
    /// Where to fix the problem. Null when the check passed or was not made.
    /// </summary>
    public string? Fix { get; set; }

    /// <summary>
    /// Builds one check, its text in English.
    /// </summary>
    public static SsoConfigurationCheckDto FromCheck(SsoConfigurationCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);

        return new SsoConfigurationCheckDto
        {
            Check = check.Kind,
            Outcome = check.Outcome,
            Settings = check.Settings.ToList(),
            Summary = check.Summary.ToEnglish(),
            Expected = check.Expected?.ToEnglish(),
            Received = check.Received?.ToEnglish(),
            Fix = check.Fix?.ToEnglish()
        };
    }
}
