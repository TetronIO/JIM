// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Resources;
using JIM.Models.Localisation;

namespace JIM.Application.Localisation;

/// <summary>
/// The errors an import, an export and export matching record on a Run Profile Execution Item that were English only after
/// the first conversion (#3084): Object Type changes the import refused, references an export could not write, and the
/// match errors that stop provisioning.
/// </summary>
public static partial class ActivityMessage
{
    /// <summary>A Full Import that allows Object Type changes could not retire the old object, so the new one was not created.</summary>
    public static JimMessage ImportObjectTypeChangeWithdrawn(string heldTypeName, string arrivingTypeName) =>
        Create(nameof(ActivityMessages.ImportObjectTypeChangeWithdrawn), heldTypeName, arrivingTypeName);

    /// <summary>An import saw an object arrive as a different Object Type from the one JIM holds, and refused the change.</summary>
    /// <param name="heldIsObsolete">Whether the object JIM holds was already marked obsolete by an earlier import.</param>
    public static JimMessage ImportObjectTypeChangeRefused(string heldTypeName, string arrivingTypeName, string? externalId, bool heldIsObsolete)
    {
        var kept = heldIsObsolete
            ? Create(nameof(ActivityMessages.ImportKeptHeldObsolete), heldTypeName)
            : Create(nameof(ActivityMessages.ImportKeptHeldNothingDeprovisioned), heldTypeName);
        return Create(nameof(ActivityMessages.ImportObjectTypeChangeRefused), heldTypeName, arrivingTypeName, externalId, kept);
    }

    /// <summary>An import item's error where the Connector's Object Type is not one JIM has a usable schema for.</summary>
    public static JimMessage ImportObjectTypeNotFound(int connectedSystemId, string? objectType) =>
        Create(nameof(ActivityMessages.ImportObjectTypeNotFound), Plain(connectedSystemId), objectType);

    /// <summary>The note on an export that refers to objects the target does not hold.</summary>
    /// <param name="references">The references, each already written as "attribute -> name".</param>
    /// <param name="shown">How many references to list before saying "and N more".</param>
    public static JimMessage UnresolvedReferences(IReadOnlyList<string> references, int shown)
    {
        MessageArgument summary = string.Join("; ", references.Take(shown));
        if (references.Count > shown)
            summary = Create(nameof(ActivityMessages.UnresolvedReferencesAndMore), summary, Plain(references.Count - shown));

        return Create(nameof(ActivityMessages.UnresolvedReferencesNote), Plain(references.Count), summary);
    }

    /// <summary>Export matching could not be worked out for a Metaverse Object before provisioning to a Connected System.</summary>
    public static JimMessage ProvisioningMatchFailed(string connectedSystemName, MessageArgument cause) =>
        Create(nameof(ActivityMessages.ProvisioningMatchFailed), connectedSystemName, cause);

    /// <summary>Export matching found several objects where it needed one.</summary>
    /// <param name="matches">How many Connected System Objects matched.</param>
    /// <param name="comparison">What the matching rule compares, as a message, or null where the rule is not known.</param>
    /// <param name="values">The values matched on, already quoted, and how many more there were beyond them.</param>
    /// <param name="previewing">Whether a preview describes what a synchronisation would do.</param>
    public static JimMessage ProvisioningAmbiguity(int matches, string connectedSystemName, MessageArgument? comparison,
        IReadOnlyList<string> values, int moreValues, bool previewing)
    {
        var outcome = Create(previewing ? nameof(ActivityMessages.ProvisioningOutcomeWouldNot) : nameof(ActivityMessages.ProvisioningOutcomeWasNot));
        if (comparison == null)
            return Create(nameof(ActivityMessages.ProvisioningAmbiguity), Plain(matches), connectedSystemName, outcome);

        return Create(nameof(ActivityMessages.ProvisioningAmbiguityOnRule), Plain(matches), connectedSystemName, comparison,
            MatchedValues(values, moreValues), outcome);
    }

    /// <summary>An import's matching found several Metaverse Objects where it needed one (#3094).</summary>
    /// <param name="matches">How many Metaverse Objects matched.</param>
    /// <param name="comparison">What the matching rule compares, as a message, or null where the rule is not known.</param>
    /// <param name="values">The values matched on, already quoted, and how many more there were beyond them.</param>
    /// <param name="previewing">Whether a preview describes what a synchronisation would do.</param>
    public static JimMessage ImportAmbiguity(int matches, MessageArgument? comparison, IReadOnlyList<string> values, int moreValues, bool previewing)
    {
        var outcome = ImportOutcome(previewing);
        if (comparison == null)
            return Create(nameof(ActivityMessages.ImportAmbiguity), (long)matches, outcome);

        return Create(nameof(ActivityMessages.ImportAmbiguityOnRule), (long)matches, comparison, MatchedValues(values, moreValues), outcome);
    }

    /// <summary>An object's import Synchronisation Rules found different Metaverse Objects, and JIM chooses none of them (#3094).</summary>
    /// <param name="differentObjects">How many different Metaverse Objects the rules found.</param>
    /// <param name="found">What each rule found: the rule's name, the Metaverse Object's name, what the rule compares and the value it matched on.</param>
    /// <param name="previewing">Whether a preview describes what a synchronisation would do.</param>
    public static JimMessage ImportRuleDisagreement(int differentObjects,
        IEnumerable<(string SyncRuleName, string MetaverseObjectName, JimMessage Comparison, string MatchedValue)> found, bool previewing)
    {
        var items = found
            .Select(item => Create(nameof(ActivityMessages.ImportRuleDisagreementItem), item.SyncRuleName, item.MetaverseObjectName, item.Comparison, item.MatchedValue))
            .Aggregate((JimMessage?)null, (joined, next) => joined is null ? next : Create(nameof(ActivityMessages.JoinedBySemicolon), joined, next));

        return Create(nameof(ActivityMessages.ImportRuleDisagreement), (long)differentObjects,
            items ?? Create(nameof(ActivityMessages.Verbatim), string.Empty), ImportOutcome(previewing));
    }

    /// <summary>
    /// An import join another unjoined object of the same Connected System also claims (#3327): both match one Metaverse
    /// Object on the same Object Matching Rule, and JIM joins neither.
    /// </summary>
    /// <param name="metaverseObjectName">The Metaverse Object both match, by name or id.</param>
    /// <param name="comparison">What the matching rule compares.</param>
    /// <param name="matchedValue">The values this object matched on, already quoted.</param>
    /// <param name="others">How many other objects match.</param>
    /// <param name="connectedSystemName">The Connected System the objects are in.</param>
    /// <param name="names">The other objects' names, already quoted; fewer than <paramref name="others"/> where not all are listed.</param>
    /// <param name="previewing">Whether a preview describes what a synchronisation would do.</param>
    public static JimMessage ImportSharedMatch(string metaverseObjectName, MessageArgument comparison, string matchedValue, int others,
        string connectedSystemName, IReadOnlyList<string> names, bool previewing)
    {
        var listed = MatchedValues(names, others - names.Count);
        return others == 1
            ? Create(nameof(ActivityMessages.ImportSharedMatchOne), metaverseObjectName, comparison, matchedValue, connectedSystemName, listed,
                ImportOutcome(previewing))
            : Create(nameof(ActivityMessages.ImportSharedMatchOther), metaverseObjectName, comparison, matchedValue, Plain(others), connectedSystemName,
                listed, ImportOutcome(previewing));
    }

    /// <summary>
    /// In-scope import Synchronisation Rules are for another Metaverse Object Type than the Metaverse Object the object is
    /// joined to, or matches (#3391).
    /// </summary>
    /// <param name="metaverseObjectName">The Metaverse Object, by name or id.</param>
    /// <param name="metaverseObjectTypeName">The Metaverse Object's type.</param>
    /// <param name="rules">Each rule for another type: its name, and the type it is for.</param>
    /// <param name="joined">Whether the object is joined already, rather than matching the Metaverse Object.</param>
    /// <param name="previewing">Whether a preview describes what a synchronisation would do.</param>
    public static JimMessage MetaverseObjectTypeConflict(string metaverseObjectName, string metaverseObjectTypeName,
        IEnumerable<(string RuleName, string? MetaverseObjectTypeName)> rules, bool joined, bool previewing)
    {
        var items = rules
            .Select(rule => Create(nameof(ActivityMessages.MetaverseObjectTypeConflictItem), rule.RuleName, rule.MetaverseObjectTypeName))
            .Aggregate((all, next) => Create(nameof(ActivityMessages.JoinedBySemicolon), all, next));
        return joined
            ? Create(nameof(ActivityMessages.MetaverseObjectTypeConflictJoined), metaverseObjectName, metaverseObjectTypeName, items,
                Create(previewing ? nameof(ActivityMessages.MetaverseObjectTypeConflictWouldNot) : nameof(ActivityMessages.MetaverseObjectTypeConflictWasNot)))
            : Create(nameof(ActivityMessages.MetaverseObjectTypeConflictMatched), metaverseObjectName, metaverseObjectTypeName, items, ImportOutcome(previewing));
    }

    /// <summary>The only object export matching found is joined to a Metaverse Object of another type (#3391).</summary>
    /// <param name="connectedSystemObjectName">The object found, by name or id.</param>
    /// <param name="connectedSystemName">The Connected System it is in.</param>
    /// <param name="comparison">What the matching rule compares.</param>
    /// <param name="values">The values matched on, already quoted.</param>
    /// <param name="holderName">The Metaverse Object it is joined to, by name or id.</param>
    /// <param name="holderTypeName">That Metaverse Object's type.</param>
    /// <param name="previewing">Whether a preview describes what a synchronisation would do.</param>
    public static JimMessage ProvisioningMatchHeld(string connectedSystemObjectName, string connectedSystemName, MessageArgument comparison,
        IReadOnlyList<string> values, string holderName, string holderTypeName, bool previewing) =>
        Create(nameof(ActivityMessages.ProvisioningMatchHeld), connectedSystemObjectName, connectedSystemName, comparison, MatchedValues(values, 0),
            holderName, holderTypeName,
            Create(previewing ? nameof(ActivityMessages.ProvisioningHeldWouldNot) : nameof(ActivityMessages.ProvisioningHeldWasNot)));

    private static JimMessage ImportOutcome(bool previewing) =>
        Create(previewing ? nameof(ActivityMessages.ImportOutcomeWouldNot) : nameof(ActivityMessages.ImportOutcomeWasNot));

    /// <summary>The values a match was made on, comma separated, with "and n more" last where some were left out.</summary>
    private static JimMessage MatchedValues(IReadOnlyList<string> values, int moreValues)
    {
        var parts = values.Select(value => Create(nameof(ActivityMessages.Verbatim), value)).ToList();
        if (moreValues > 0)
            parts.Add(Create(nameof(ActivityMessages.ProvisioningAmbiguityMoreValues), Plain(moreValues)));

        return Listed(parts) ?? Create(nameof(ActivityMessages.Verbatim), string.Empty);
    }

    /// <summary>How a password change last failed, named in the reader's language; its English is the failure's own name (#3094).</summary>
    public static JimMessage PasswordFailureReason(JIM.Models.Staging.PasswordSetFailureReason reason) => Create(reason switch
    {
        JIM.Models.Staging.PasswordSetFailureReason.None => nameof(ActivityMessages.PasswordFailureNone),
        JIM.Models.Staging.PasswordSetFailureReason.Transient => nameof(ActivityMessages.PasswordFailureTransient),
        JIM.Models.Staging.PasswordSetFailureReason.ConfigurationFault => nameof(ActivityMessages.PasswordFailureConfigurationFault),
        JIM.Models.Staging.PasswordSetFailureReason.PolicyRejection => nameof(ActivityMessages.PasswordFailurePolicyRejection),
        JIM.Models.Staging.PasswordSetFailureReason.TargetObjectNotFound => nameof(ActivityMessages.PasswordFailureTargetObjectNotFound),
        JIM.Models.Staging.PasswordSetFailureReason.UnsupportedOperation => nameof(ActivityMessages.PasswordFailureUnsupportedOperation),
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "A password failure reason with no message.")
    });

    /// <summary>A password change's queue status, named in the reader's language; its English is the status's own name (#3094).</summary>
    public static JimMessage PasswordChangeStatus(JIM.Models.Transactional.PendingPasswordChangeStatus status) => Create(status switch
    {
        JIM.Models.Transactional.PendingPasswordChangeStatus.Pending => nameof(ActivityMessages.PasswordStatusPending),
        JIM.Models.Transactional.PendingPasswordChangeStatus.Delivering => nameof(ActivityMessages.PasswordStatusDelivering),
        JIM.Models.Transactional.PendingPasswordChangeStatus.Parked => nameof(ActivityMessages.PasswordStatusParked),
        JIM.Models.Transactional.PendingPasswordChangeStatus.Expired => nameof(ActivityMessages.PasswordStatusExpired),
        JIM.Models.Transactional.PendingPasswordChangeStatus.Cancelled => nameof(ActivityMessages.PasswordStatusCancelled),
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A password change status with no message.")
    });
}
