// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;

namespace JIM.Models.Logic;

/// <summary>
/// An import join that another object also claims (#3327): the Metaverse Object a Connected System Object's Object
/// Matching Rule found is matched, by the same rule, by other unjoined objects of the same Connected System that its
/// import rules would join. Export matching stops on such a pair as ambiguous, so the import join does too: neither
/// object is joined, and each is reported naming the others.
/// </summary>
/// <param name="Match">What the joining object found: the Metaverse Object, the rule and the value.</param>
/// <param name="Candidates">The other objects, as an ambiguous match lists them: at most
/// <see cref="ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded"/>, by name, each with the values it matched on.</param>
/// <param name="Total">How many other objects match, counting those not listed.</param>
public sealed record SharedImportMatch(ImportMatch Match, IReadOnlyList<ActivityRunProfileExecutionItemMatchCandidate> Candidates, int Total);
