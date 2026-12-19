// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using Microsoft.IdentityModel.Tokens;

namespace JIM.Web.Authentication;

/// <summary>
/// The token signing algorithms JIM accepts for portal sign-in and API access tokens, from <c>JIM_SSO_VALID_ALGORITHMS</c>
/// (#3244). Unset, token validation accepts whatever algorithm the identity provider's keys support, as it always has;
/// set, it accepts only those listed, so an administrator can hold sign-in to the algorithms their organisation allows.
/// </summary>
/// <remarks>
/// Only asymmetric JOSE algorithms are recognised. <c>none</c> and the HMAC algorithms are refused outright: JIM validates
/// tokens against the identity provider's published public keys, so a shared-secret algorithm can only be a mistake, or
/// the algorithm-confusion attack the list exists to rule out. A name JIM does not recognise stops JIM starting rather
/// than being ignored, because an ignored typo would leave the list narrower or wider than the administrator meant.
/// ML-DSA (FIPS 204) is recognised in its three strengths, as an identity provider names them in a token's header and its
/// key set (#3288). The composite ML-DSA algorithms are not: their specification is still a draft.
/// </remarks>
public static class TokenSigningAlgorithms
{
    /// <summary>The algorithms the setting may name, in their standard spelling.</summary>
    public static IReadOnlyList<string> Recognised { get; } =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
        SecurityAlgorithms.MlDsa44, SecurityAlgorithms.MlDsa65, SecurityAlgorithms.MlDsa87
    ];

    /// <summary>
    /// Reads the setting's value.
    /// </summary>
    /// <returns>The algorithms to accept, in their standard spelling and each once; or null when the setting is unset,
    /// meaning every algorithm the identity provider's keys support.</returns>
    /// <exception cref="InvalidOperationException">The value names an algorithm JIM cannot accept, or none at all.</exception>
    public static IReadOnlyList<string>? FromSetting(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var algorithms = new List<string>();
        foreach (var name in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var recognised = Recognised.FirstOrDefault(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    // i18n: exempt - a startup configuration error written to the service log, which is English; never shown in the portal
                    $"{Constants.Config.SsoValidAlgorithms} names '{name}', which JIM does not accept as a token signing algorithm. " +
                    $"List one or more of: {string.Join(", ", Recognised)}; or leave it unset to accept every algorithm the identity provider's keys support.");

            if (!algorithms.Contains(recognised, StringComparer.Ordinal))
                algorithms.Add(recognised);
        }

        if (algorithms.Count == 0)
            throw new InvalidOperationException(
                // i18n: exempt - a startup configuration error written to the service log, which is English; never shown in the portal
                $"{Constants.Config.SsoValidAlgorithms} is set but names no algorithm. List one or more of: {string.Join(", ", Recognised)}; " +
                "or leave it unset to accept every algorithm the identity provider's keys support.");

        return algorithms;
    }

    /// <summary>
    /// Holds token validation to the algorithms given; with none given, leaves it accepting every algorithm the identity
    /// provider's keys support.
    /// </summary>
    public static void Apply(TokenValidationParameters parameters, IReadOnlyCollection<string>? algorithms)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.ValidAlgorithms = algorithms is { Count: > 0 } ? algorithms.ToList() : null;
    }
}
