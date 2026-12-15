// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JIM.Connectors.Graph;

/// <summary>
/// What a delta round reported of one changed object: for each selected property the round carried, what it held.
/// </summary>
/// <remarks>
/// <para>
/// Graph reports a change once, with the object's properties as they stand after it, and the read of the object that
/// follows can be answered by a replica the change has not reached. A read that holds a reported property differently
/// is therefore not yet the object the round reported (or the object has changed again since), and is read again
/// rather than staged as the object's current state.
/// </para>
/// <para>
/// Only a fingerprint of each value is kept, not the value: a round can report every object in the tenant, and each
/// would otherwise be held twice. A round leaves out a property that has never been set and need not carry one that did
/// not change, so a property it did not carry is not compared.
/// </para>
/// </remarks>
internal sealed partial class GraphReportedChange
{
    private const byte NotReported = 0;
    private const byte ReportedWithAValue = 1;
    private const byte ReportedWithNoValue = 2;
    private const byte ReportedDifferently = 3;

    private readonly int[] _fingerprints;
    private readonly byte[] _reported;

    /// <param name="propertyCount">How many properties are compared: the length of the list every call is given.</param>
    public GraphReportedChange(int propertyCount)
    {
        _fingerprints = new int[propertyCount];
        _reported = new byte[propertyCount];
    }

    /// <summary>
    /// Adds one of the object's entries in the round. Graph may report an object more than once in a round and does not
    /// say in which order, so a property two entries hold differently is not compared.
    /// </summary>
    public void Add(JsonElement entry, IReadOnlyList<string> properties)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return;

        for (var i = 0; i < properties.Count; i++)
        {
            if (_reported[i] == ReportedDifferently || !entry.TryGetProperty(properties[i], out var value))
                continue;

            var fingerprint = Fingerprint(value);
            var reported = fingerprint == null ? ReportedWithNoValue : ReportedWithAValue;
            if (_reported[i] == NotReported)
            {
                _reported[i] = reported;
                _fingerprints[i] = fingerprint ?? 0;
            }
            else if (_reported[i] != reported || _fingerprints[i] != (fingerprint ?? 0))
            {
                _reported[i] = ReportedDifferently;
            }
        }
    }

    /// <summary>The properties the object as read holds differently from how the round reported them; none when it agrees.</summary>
    public List<string> Disagreements(JsonElement read, IReadOnlyList<string> properties)
    {
        var disagreements = new List<string>();
        for (var i = 0; i < properties.Count; i++)
        {
            if (_reported[i] is NotReported or ReportedDifferently)
                continue;

            var fingerprint = read.ValueKind == JsonValueKind.Object && read.TryGetProperty(properties[i], out var value) ? Fingerprint(value) : null;
            var agrees = _reported[i] == ReportedWithNoValue ? fingerprint == null : fingerprint == _fingerprints[i];
            if (!agrees)
                disagreements.Add(properties[i]);
        }

        return disagreements;
    }

    private static int? Fingerprint(JsonElement value) => Canonical(value)?.GetHashCode(StringComparison.Ordinal);

    /// <summary>
    /// A value written one way however Graph wrote it, or null where it holds nothing: null, an empty list and an object
    /// whose members all hold nothing are the same absence, a list's order carries no meaning, and a moment is the same
    /// moment whatever precision or offset it is written with.
    /// </summary>
    private static string? Canonical(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString()!;
                return Moment().IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment)
                    ? "d" + moment.UtcTicks.ToString(CultureInfo.InvariantCulture)
                    : "s" + text;
            case JsonValueKind.Number:
                return "n" + value.GetRawText();
            case JsonValueKind.True:
                return "t";
            case JsonValueKind.False:
                return "f";
            case JsonValueKind.Array:
                var items = value.EnumerateArray().Select(Canonical).Where(item => item != null).Order(StringComparer.Ordinal).ToList();
                return items.Count == 0 ? null : "[" + string.Join('\u001f', items) + "]";
            case JsonValueKind.Object:
                // An annotation (@odata.type) describes the value rather than being part of it.
                var members = value.EnumerateObject()
                    .Where(member => !member.Name.Contains('@'))
                    .Select(member => (member.Name, Value: Canonical(member.Value)))
                    .Where(member => member.Value != null)
                    .OrderBy(member => member.Name, StringComparer.Ordinal)
                    .Select(member => member.Name + "=" + member.Value)
                    .ToList();
                return members.Count == 0 ? null : "{" + string.Join('\u001e', members) + "}";
            default:
                return null;
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex Moment();
}
