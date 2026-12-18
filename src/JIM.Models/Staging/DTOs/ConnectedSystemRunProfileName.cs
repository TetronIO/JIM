// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Staging.DTOs;

/// <summary>
/// A Run Profile's Id and name, read on their own so a new or renamed Run Profile's name can be checked against the
/// others on its Connected System (#3269) without loading them whole.
/// </summary>
/// <param name="Id">The Run Profile's Id.</param>
/// <param name="Name">The Run Profile's name, as stored.</param>
public sealed record ConnectedSystemRunProfileName(int Id, string Name);