// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Security;

/// <summary>
/// One of the checks a test of sign-in settings makes, in the order it makes them.
/// </summary>
public enum SsoConfigurationCheckKind
{
    /// <summary>Every setting JIM needs to start is set.</summary>
    RequiredValues = 0,

    /// <summary>The identity provider's discovery document can be read, over a connection JIM trusts.</summary>
    Discovery = 1,

    /// <summary>The identity provider publishes keys JIM can check token signatures with.</summary>
    SigningKeys = 2,

    /// <summary>The identity provider accepts JIM's client ID and secret.</summary>
    ClientSecret = 3,

    /// <summary>The API scope gives the audience access tokens must carry.</summary>
    ApiAudience = 4,

    /// <summary>The identity provider lists the claim JIM identifies people by.</summary>
    IdentityClaim = 5,

    /// <summary>The Metaverse Attribute JIM matches people on exists and can hold their identifier.</summary>
    MetaverseAttribute = 6
}

/// <summary>
/// What one check of sign-in settings found.
/// </summary>
public enum SsoConfigurationCheckOutcome
{
    /// <summary>The check passed.</summary>
    Passed = 0,

    /// <summary>The check failed: sign-in would not work, or JIM would not start, with these settings.</summary>
    Failed = 1,

    /// <summary>The check could not confirm the settings, without finding them wrong.</summary>
    Warning = 2,

    /// <summary>The check was not made, because a value it needs is missing or an earlier check failed.</summary>
    NotChecked = 3
}
