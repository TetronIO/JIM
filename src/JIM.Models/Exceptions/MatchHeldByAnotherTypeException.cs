// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;

namespace JIM.Models.Exceptions;

/// <summary>
/// Export matching found no unjoined Connected System Object for a Metaverse Object, but one that is joined to a
/// Metaverse Object of another type (#3391). Provisioning would create a second account for whatever the first stands
/// for, so the Metaverse Object is stopped with an error instead.
/// </summary>
public class MatchHeldByAnotherTypeException : OperationalException
{
    /// <param name="rule">The rule whose values found the object.</param>
    /// <param name="connectedSystemObject">The object found.</param>
    /// <param name="holder">The Metaverse Object it is joined to.</param>
    /// <param name="matchValues">The values found on it.</param>
    /// <param name="candidate">The object found, as the Activity item lists it.</param>
    public MatchHeldByAnotherTypeException(ObjectMatchingRule rule, ConnectedSystemObject connectedSystemObject, MetaverseObject holder,
        IReadOnlyList<object> matchValues, ActivityRunProfileExecutionItemMatchCandidate candidate)
        : base("The Connected System Object that matches the Metaverse Object is joined to a Metaverse Object of another type.")
    {
        Rule = rule;
        ConnectedSystemObject = connectedSystemObject;
        Holder = holder;
        MatchValues = matchValues;
        Candidate = candidate;
    }

    /// <summary>The rule whose values found the object.</summary>
    public ObjectMatchingRule Rule { get; }

    /// <summary>The object found.</summary>
    public ConnectedSystemObject ConnectedSystemObject { get; }

    /// <summary>The Metaverse Object it is joined to.</summary>
    public MetaverseObject Holder { get; }

    /// <summary>The values found on it.</summary>
    public IReadOnlyList<object> MatchValues { get; }

    /// <summary>The object found, as the Activity item lists it.</summary>
    public ActivityRunProfileExecutionItemMatchCandidate Candidate { get; }
}
