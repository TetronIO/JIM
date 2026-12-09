// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Security;

/// <summary>
/// What is wrong with the setting JIM matches people on at sign-in (<c>JIM_SSO_MV_ATTRIBUTE</c>) and the initial
/// administrator it names (<c>JIM_SSO_INITIAL_ADMIN</c>), if anything. JIM refuses to start with either problem.
/// </summary>
public enum SsoIdentifierProblem
{
    /// <summary>Sign-in can match people on the attribute.</summary>
    None = 0,

    /// <summary>The attribute holds GUIDs, and the initial administrator is not named by one.</summary>
    InitialAdminNotGuid = 1,

    /// <summary>The attribute holds neither text nor GUIDs, so sign-in can never match anyone on it.</summary>
    UnsupportedAttributeType = 2
}
