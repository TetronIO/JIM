// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using JIM.Models.Activities;
using NUnit.Framework;

namespace JIM.Models.Tests.Activities;

/// <summary>
/// <see cref="ActivityRunProfileExecutionItemErrorType"/> is persisted by ordinal on Run Profile Execution Items,
/// and those rows are the audit record of why an object failed. Inserting a value in the middle, or reordering two,
/// silently re-labels every historical error already in a customer's database. The enum is therefore append-only,
/// and this pins every existing ordinal so a reorder fails here rather than in production.
///
/// Adding a value is expected; add it to the end, and add its ordinal to the map below in the same change.
/// </summary>
[TestFixture]
public class ErrorTypeOrdinalTests
{
    /// <summary>
    /// Every value and the ordinal it is stored as. Do not edit an existing entry; append.
    /// </summary>
    private static readonly Dictionary<ActivityRunProfileExecutionItemErrorType, int> ExpectedOrdinals = new()
    {
        [ActivityRunProfileExecutionItemErrorType.NotSet] = 0,
        [ActivityRunProfileExecutionItemErrorType.AmbiguousMatch] = 1,
        [ActivityRunProfileExecutionItemErrorType.CouldNotMatchObjectType] = 2,
        [ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin] = 3,
        [ActivityRunProfileExecutionItemErrorType.DuplicateImportedAttributes] = 4,
        [ActivityRunProfileExecutionItemErrorType.MissingExternalIdAttributeValue] = 5,
        [ActivityRunProfileExecutionItemErrorType.UnexpectedAttribute] = 6,
        [ActivityRunProfileExecutionItemErrorType.UnresolvedReference] = 7,
        [ActivityRunProfileExecutionItemErrorType.UnsupportedExternalIdAttributeType] = 8,
        [ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed] = 9,
        [ActivityRunProfileExecutionItemErrorType.ExportConfirmationFailed] = 10,
        [ActivityRunProfileExecutionItemErrorType.CsoCreationFailed] = 11,
        [ActivityRunProfileExecutionItemErrorType.DuplicateObject] = 12,
        [ActivityRunProfileExecutionItemErrorType.InvalidGeneratedExternalId] = 13,
        [ActivityRunProfileExecutionItemErrorType.UnhandledError] = 14,
        [ActivityRunProfileExecutionItemErrorType.ExpressionEvaluationError] = 15,
        [ActivityRunProfileExecutionItemErrorType.ExpressionMissingInput] = 16,
        [ActivityRunProfileExecutionItemErrorType.MultiValuedToSingleValued] = 17,
        [ActivityRunProfileExecutionItemErrorType.DeltaImportFallbackToFullImport] = 18,
        [ActivityRunProfileExecutionItemErrorType.ImportHashVerificationFailed] = 19,
        [ActivityRunProfileExecutionItemErrorType.ImportAttributeValueError] = 20,
        [ActivityRunProfileExecutionItemErrorType.ConnectorConfigurationError] = 21,
        [ActivityRunProfileExecutionItemErrorType.CouldNotExportDueToExistingConnectedSystemObject] = 22,
        [ActivityRunProfileExecutionItemErrorType.ClassMembershipRequirementsNotMet] = 23,

        // Unique Value Generation (#242): generation, width and Collision Remediation failures.
        [ActivityRunProfileExecutionItemErrorType.GeneratedValueExhausted] = 24,
        [ActivityRunProfileExecutionItemErrorType.GeneratedValueWidthExceeded] = 25,
        [ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved] = 26,

        // A Connected System rejected an export because a value is already in use there (#242, release 4).
        [ActivityRunProfileExecutionItemErrorType.UniqueValueAlreadyInUse] = 27,

        // An Object Matching Rule could not be worked out for an object (#2052).
        [ActivityRunProfileExecutionItemErrorType.ObjectMatchingRuleFailed] = 28,

        // An imported External ID already belongs to a Connected System Object of another Object Type (#2049).
        [ActivityRunProfileExecutionItemErrorType.ObjectTypeChanged] = 29,

        // Active Directory refused to enable an account that has no password (#2039).
        [ActivityRunProfileExecutionItemErrorType.PasswordRequiredToEnableAccount] = 30,

        // Before provisioning, matching found several existing accounts (#2052).
        [ActivityRunProfileExecutionItemErrorType.AmbiguousProvisioningMatch] = 31,
        [ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed] = 32,

        // Dates an export sends to a multi-valued attribute are one date at the Connected System's resolution (#2153).
        [ActivityRunProfileExecutionItemErrorType.DatesCollapseAtTargetResolution] = 33,

        // An export the Connected System refused, or JIM refused to send, for a reason an administrator can act on (#2118).
        [ActivityRunProfileExecutionItemErrorType.OutsideManagedScope] = 34,
        [ActivityRunProfileExecutionItemErrorType.AccessDenied] = 35,
        [ActivityRunProfileExecutionItemErrorType.RejectedByConnectedSystem] = 36,
        [ActivityRunProfileExecutionItemErrorType.PlaceholderMemberConstraintViolation] = 37,
        [ActivityRunProfileExecutionItemErrorType.MissingDependency] = 38,
        [ActivityRunProfileExecutionItemErrorType.ConcurrencyConflict] = 39,

        // An export Attribute Flow targets a credential attribute such as password, which is never exported (#2091).
        [ActivityRunProfileExecutionItemErrorType.CredentialAttributeNotExported] = 40,
        // Two export Synchronisation Rules cover one object in one Connected System and Object Type (#2820).
        [ActivityRunProfileExecutionItemErrorType.ExportRuleOverlap] = 41,
        // In-scope import Synchronisation Rules would project one object into different Metaverse Object Types (#2823).
        [ActivityRunProfileExecutionItemErrorType.ProjectionTypeConflict] = 42,
        // An in-scope import Synchronisation Rule is for another type than the joined Metaverse Object's (#3391).
        [ActivityRunProfileExecutionItemErrorType.MetaverseObjectTypeConflict] = 43
    };

    [Test]
    public void ErrorType_EveryValue_KeepsItsPersistedOrdinal()
    {
        var drifted = ExpectedOrdinals
            .Where(pair => (int)pair.Key != pair.Value)
            .Select(pair => $"{pair.Key} is {(int)pair.Key}, expected {pair.Value}")
            .ToList();

        Assert.That(drifted, Is.Empty,
            "an error type's ordinal changed, which silently re-labels every error row already persisted: " +
            string.Join("; ", drifted));
    }

    [Test]
    public void ErrorType_EveryDeclaredValue_IsPinned()
    {
        var unpinned = Enum.GetValues<ActivityRunProfileExecutionItemErrorType>()
            .Where(value => !ExpectedOrdinals.ContainsKey(value))
            .ToList();

        Assert.That(unpinned, Is.Empty,
            "new error type(s) not pinned in this test: " + string.Join(", ", unpinned) +
            ". Append them here with the ordinal they were assigned, so a later reorder is caught.");
    }
}
