// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;

namespace JIM.Models.Transactional;

/// <summary>
/// What an import join's check for a shared match looks up (#3327): the unjoined Connected System Objects of one Object
/// Type that hold a value in one attribute, compared as one data type and, for Text, with or without case. Two joins with
/// the same key look a value up identically, so a page's batch looks every value of one key up in one query.
/// </summary>
public readonly record struct SharedMatchLookupKey(
    int ConnectedSystemObjectTypeId,
    string ConnectedSystemAttributeName,
    AttributeDataType ValueType,
    bool CaseSensitive);
