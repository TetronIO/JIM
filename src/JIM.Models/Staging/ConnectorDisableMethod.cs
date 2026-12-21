// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Staging;

/// <summary>
/// How a Connected System disables an account when an export Synchronisation Rule deprovisions it with Disable (#3355).
/// </summary>
/// <param name="Attribute">The attribute written; null when the Connected System has no way to disable an account.</param>
/// <param name="Value">The value written to it; null where the attribute is a flag word whose disable bit is set and the rest kept.</param>
/// <param name="FromSettings">Whether the Connected System's settings chose it, rather than the Connector or the directory type.</param>
public sealed record ConnectorDisableMethod(string? Attribute, string? Value, bool FromSettings);
