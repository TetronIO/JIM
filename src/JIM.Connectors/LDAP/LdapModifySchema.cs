// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Transactional;

namespace JIM.Connectors.LDAP;

/// <summary>
/// What the Connected System's schema says about the attributes one export changes, as far as applying a refused
/// modify in parts needs it (see <see cref="LdapModifyBisection"/>).
/// </summary>
/// <param name="SingleValuedAttributes">The attributes that hold one value at most, compared without regard to case.</param>
/// <param name="ClassOfAttribute">For each attribute whose class the schema names, that object class, and whether the
/// class requires the attribute to hold a value (an RFC 4512 MUST). Keyed without regard to case.</param>
internal sealed record LdapModifySchema(
    IReadOnlySet<string> SingleValuedAttributes,
    IReadOnlyDictionary<string, LdapModifySchema.AttributeClass> ClassOfAttribute)
{
    /// <summary>
    /// The object class an attribute belongs to, and whether that class requires it.
    /// </summary>
    internal readonly record struct AttributeClass(string ClassName, bool Required);

    /// <summary>
    /// A schema that names no single-valued attribute and no attribute's class.
    /// </summary>
    internal static LdapModifySchema Empty { get; } = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, AttributeClass>(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The schema facts for the attributes a Pending Export changes. An attribute merged in from an auxiliary class
    /// carries that class's name and its MUST, as schema discovery stamped them (see AuxiliaryClassAttributeMerger);
    /// objectClass itself belongs to no class here.
    /// </summary>
    internal static LdapModifySchema For(PendingExport pendingExport)
    {
        var classOfAttribute = new Dictionary<string, AttributeClass>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in pendingExport.AttributeValueChanges.Select(change => change.Attribute))
        {
            if (attribute?.ClassName is not { Length: > 0 } className ||
                attribute.Name.Equals(LdapConnectorConstants.ObjectClassAttributeName, StringComparison.OrdinalIgnoreCase))
                continue;

            classOfAttribute.TryAdd(attribute.Name, new AttributeClass(className, attribute.Required));
        }

        return new LdapModifySchema(LdapConnectorExport.GetSingleValuedAttributeNames(pendingExport), classOfAttribute);
    }
}
