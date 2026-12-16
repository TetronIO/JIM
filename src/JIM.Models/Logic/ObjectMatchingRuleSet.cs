// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Logic;

/// <summary>
/// The complete list of Simple mode Object Matching Rules of one Connected System Object Type, in the order they are to
/// be evaluated. Saving a set makes the Object Type's stored rules exactly this list: rules the list no longer holds are
/// removed, rules it holds are updated, and rules with no id are added.
/// </summary>
public class ObjectMatchingRuleSet
{
    /// <summary>
    /// The Connected System Object Type the rules belong to.
    /// </summary>
    public int ConnectedSystemObjectTypeId { get; set; }

    /// <summary>
    /// Every rule the Object Type is to have, first to be evaluated first. A rule's own <see cref="ObjectMatchingRule.Order"/>
    /// is ignored on save and set from its position here.
    /// </summary>
    public List<ObjectMatchingRule> Rules { get; set; } = [];
}
