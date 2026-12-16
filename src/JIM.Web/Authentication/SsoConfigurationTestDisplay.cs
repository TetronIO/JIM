// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Localisation;
using JIM.Models.Security;
using JIM.Web.Resources;
using MudBlazor;

namespace JIM.Web.Authentication;

/// <summary>
/// What the Test sign-in settings dialog shows for a result (#3151), in the reader's language.
/// </summary>
public static class SsoConfigurationTestDisplay
{
    /// <summary>The summary's severity: the worst outcome of any check.</summary>
    public static Severity SummarySeverity(SsoConfigurationTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.FailedCount > 0 ? Severity.Error : result.WarningCount > 0 ? Severity.Warning : Severity.Success;
    }

    /// <summary>The summary: how many checks failed or need attention, and what to do next.</summary>
    public static string Summary(SsoConfigurationTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.FailedCount == 0 && result.WarningCount == 0)
            return SignInText.SsoTestSummaryPassed;

        var parts = new List<string>();
        if (result.FailedCount > 0)
            parts.Add(Counted(result.FailedCount, SignInText.SsoTestSummaryFailedOne, SignInText.SsoTestSummaryFailedOther));
        if (result.WarningCount > 0)
            parts.Add(Counted(result.WarningCount, SignInText.SsoTestSummaryWarningsOne, SignInText.SsoTestSummaryWarningsOther));
        parts.Add(result.FailedCount > 0 ? SignInText.SsoTestSummaryFailedAdvice : SignInText.SsoTestSummaryWarningsAdvice);
        return string.Join(" ", parts);
    }

    /// <summary>Whether a check opens to show its settings, values and fix: only a problem does.</summary>
    public static bool ShowsDetail(SsoConfigurationCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check.Outcome is SsoConfigurationCheckOutcome.Failed or SsoConfigurationCheckOutcome.Warning;
    }

    /// <summary>The check's name.</summary>
    public static string CheckName(SsoConfigurationCheckKind kind) => kind switch
    {
        SsoConfigurationCheckKind.RequiredValues => SignInText.SsoTestCheckRequiredValues,
        SsoConfigurationCheckKind.Discovery => SignInText.SsoTestCheckDiscovery,
        SsoConfigurationCheckKind.SigningKeys => SignInText.SsoTestCheckSigningKeys,
        SsoConfigurationCheckKind.ClientSecret => SignInText.SsoTestCheckClientSecret,
        SsoConfigurationCheckKind.ApiAudience => SignInText.SsoTestCheckApiAudience,
        SsoConfigurationCheckKind.IdentityClaim => SignInText.SsoTestCheckIdentityClaim,
        SsoConfigurationCheckKind.MetaverseAttribute => SignInText.SsoTestCheckMetaverseAttribute,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    /// <summary>The outcome, in words, for the icon that shows it.</summary>
    public static string OutcomeLabel(SsoConfigurationCheckOutcome outcome) => outcome switch
    {
        SsoConfigurationCheckOutcome.Passed => SignInText.SsoTestOutcomePassed,
        SsoConfigurationCheckOutcome.Failed => SignInText.SsoTestOutcomeFailed,
        SsoConfigurationCheckOutcome.Warning => SignInText.SsoTestOutcomeWarning,
        SsoConfigurationCheckOutcome.NotChecked => SignInText.SsoTestOutcomeNotChecked,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
    };

    /// <summary>The icon that shows an outcome.</summary>
    public static string OutcomeIcon(SsoConfigurationCheckOutcome outcome) => outcome switch
    {
        SsoConfigurationCheckOutcome.Passed => Icons.Material.Outlined.CheckCircle,
        SsoConfigurationCheckOutcome.Failed => Icons.Material.Outlined.Cancel,
        SsoConfigurationCheckOutcome.Warning => Icons.Material.Outlined.WarningAmber,
        _ => Icons.Material.Outlined.RemoveCircleOutline
    };

    /// <summary>The colour of an outcome's icon.</summary>
    public static Color OutcomeColour(SsoConfigurationCheckOutcome outcome) => outcome switch
    {
        SsoConfigurationCheckOutcome.Passed => Color.Success,
        SsoConfigurationCheckOutcome.Failed => Color.Error,
        SsoConfigurationCheckOutcome.Warning => Color.Warning,
        _ => Color.Default
    };

    private static string Counted(int count, string one, string other) =>
        string.Format(CultureInfo.CurrentCulture, PluralRules.Choose(count, one, other), count);
}
