// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Search;

using JIM.Models.Localisation;

namespace JIM.Models.Logic.Scoping;

/// <summary>
/// How one scoping criterion evaluated (#348): what it compares, against what, and what the object held. Values are
/// rendered culture-invariantly so every surface shows the same text, and are withheld for credential attributes.
/// </summary>
public sealed class ScopingCriterionExplanation
{
    public int CriterionId { get; set; }

    /// <summary>Where the criterion sits; see <see cref="ScopingGroupExplanation.Path"/>.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The Metaverse Attribute (export rules) or Connected System attribute (import rules) compared.</summary>
    public int? AttributeId { get; set; }

    public string? AttributeName { get; set; }

    public AttributeDataType? AttributeType { get; set; }

    public SearchComparisonType ComparisonType { get; set; }

    /// <summary>Whether a text comparison is case-sensitive; meaningless for other types.</summary>
    public bool CaseSensitive { get; set; }

    /// <summary>
    /// The value the criterion compares against, rendered; null when the criterion's expected value is empty. For a
    /// relative date criterion this is the boundary it resolved to.
    /// </summary>
    public string? ExpectedDisplay { get; set; }

    public DateCriteriaValueMode ValueMode { get; set; }

    /// <summary>A relative date criterion's offset in words, for example "30 days ago"; null when absolute.</summary>
    public string? RelativeDisplay { get; set; }

    /// <summary><see cref="RelativeDisplay"/> as a <see cref="JimMessage"/> (#3030); null when absolute.</summary>
    public JimMessage? RelativeDisplayDetail { get; set; }

    /// <summary>The boundary a relative date criterion resolved to at evaluation, in UTC; null when absolute.</summary>
    public DateTime? ResolvedDate { get; set; }

    /// <summary>
    /// The value the outcome turned on, rendered: for a multi-valued attribute the value that decided it (the one that
    /// met a positive operator, or matched what a negated operator excludes), otherwise the object's only value. Null when
    /// the object held none, or when it held several and every one went the same way, so that no single value decided.
    /// </summary>
    public string? ActualDisplay { get; set; }

    /// <summary>True when the expected and actual values are withheld because the attribute may hold a credential.</summary>
    public bool Masked { get; set; }

    /// <summary>
    /// How many values the object holds for the attribute; asserted-null markers are not values. Every one is compared
    /// (#1923).
    /// </summary>
    public int ValueCount { get; set; }

    public ScopingCriterionOutcome Outcome { get; set; }

    /// <summary>
    /// The expression the criterion compares in place of an attribute (#2054); null for an attribute criterion. Its
    /// computed value is <see cref="ActualDisplay"/>, compared as <see cref="AttributeType"/>.
    /// </summary>
    public string? Expression { get; set; }

    /// <summary>
    /// The Connected System Object Type a connection criterion tests the object for; null for an attribute or expression
    /// criterion. <see cref="AttributeName"/> then names the type and its Connected System.
    /// </summary>
    public int? ConnectedObjectTypeId { get; set; }

    /// <summary>The attributes an expression criterion read, with the values the object held for each; empty otherwise.</summary>
    public List<ScopingExpressionInputExplanation> ExpressionInputs { get; set; } = [];

    /// <summary>
    /// Why an expression criterion could not be evaluated for the object, or why an attribute criterion could not because
    /// the object holds the attribute only under another data type (<see cref="ScopingCriterionOutcome.Invalid"/>); null
    /// otherwise. Quotes no value read from an attribute that may hold a credential.
    /// </summary>
    public string? FailureReason { get; set; }

    /// <summary>
    /// The data type the object holds the compared attribute, or an expression input, as when it holds it only under
    /// another type than its current one (#2329), which no import has read since a schema refresh changed it; null
    /// otherwise. The criterion is then <see cref="ScopingCriterionOutcome.Invalid"/>, and <see cref="FailureReason"/>
    /// says what resolves it.
    /// </summary>
    public AttributeDataType? HeldAsDataType { get; set; }

    /// <summary>The criterion as a condition, for example "Department equals Finance"; a masked value reads as hidden.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>What the object held, for example "is Engineering" or "has no value".</summary>
    public string ActualDescription { get; set; } = string.Empty;

    /// <summary><see cref="Description"/> as a <see cref="JimMessage"/> (#3030); null when not yet described.</summary>
    public JimMessage? DescriptionDetail { get; set; }

    /// <summary>
    /// <see cref="Description"/> in pieces, so a surface can set the attribute's name and the expected value apart from
    /// the words around them; joined, they read as it does. Empty when not yet described.
    /// </summary>
    public List<ExplanationSegment> DescriptionSegments { get; set; } = [];

    /// <summary><see cref="ActualDescription"/> as a <see cref="JimMessage"/> (#3030); null when not yet described.</summary>
    public JimMessage? ActualDescriptionDetail { get; set; }

    /// <summary><see cref="FailureReason"/> as a <see cref="JimMessage"/> (#3030); null when it has none or is English only.</summary>
    public JimMessage? FailureReasonDetail { get; set; }
}
