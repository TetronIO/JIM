// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Linq;
using JIM.Models.Core;
using NUnit.Framework;

namespace JIM.Models.Tests.Core;

[TestFixture]
public class BuiltInMetaverseSchemaTests
{
    [Test]
    public void Attributes_ContainsEveryConstantsBuiltInAttribute_ExactlyOnce()
    {
        var constantNames = typeof(Constants.BuiltInAttributes)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Select(p => (string)p.GetValue(null)!)
            .ToList();
        var catalogueNames = BuiltInMetaverseSchema.Attributes.Select(a => a.Name).ToList();

        Assert.That(catalogueNames, Is.Unique);
        Assert.That(catalogueNames, Is.EquivalentTo(constantNames));
    }

    [Test]
    public void Attributes_AllDefinitions_HaveValidShapes()
    {
        Assert.That(BuiltInMetaverseSchema.Attributes, Is.Not.Empty);
        foreach (var definition in BuiltInMetaverseSchema.Attributes)
        {
            Assert.That(definition.Name, Is.Not.Null.And.Not.Empty);
            Assert.That(definition.Type, Is.Not.EqualTo(AttributeDataType.NotSet), $"{definition.Name} has no data type");
            Assert.That(definition.ObjectTypeNames, Is.Not.Empty, $"{definition.Name} is not bound to any Metaverse Object Type");
            Assert.That(definition.ObjectTypeNames, Is.Unique, $"{definition.Name} has duplicate Metaverse Object Type bindings");
            foreach (var objectTypeName in definition.ObjectTypeNames)
            {
                Assert.That(objectTypeName, Is.EqualTo(Constants.BuiltInObjectTypes.User).Or.EqualTo(Constants.BuiltInObjectTypes.Group).Or.EqualTo(Constants.BuiltInObjectTypes.Workload),
                    $"{definition.Name} is bound to unknown Metaverse Object Type '{objectTypeName}'");
            }
        }
    }

    [Test]
    public void Attributes_StandardMappings_AreValidAndUnique()
    {
        foreach (var definition in BuiltInMetaverseSchema.Attributes)
        {
            foreach (var mapping in definition.StandardMappings)
            {
                Assert.That(mapping.Standard, Is.Not.EqualTo(AttributeStandard.NotSet), $"{definition.Name} has a Standard Mapping without a standard");
                Assert.That(mapping.CounterpartName, Is.Not.Null.And.Not.Empty, $"{definition.Name} has a Standard Mapping without a counterpart name");
            }

            var keys = definition.StandardMappings.Select(m => (m.Standard, m.CounterpartName)).ToList();
            Assert.That(keys, Is.Unique, $"{definition.Name} has duplicate Standard Mappings");
        }
    }

    [Test]
    public void Attributes_SomeDefinitions_CarryStandardMappings()
    {
        // the catalogue must actually deliver the advisory metadata, not just permit it
        Assert.That(BuiltInMetaverseSchema.Attributes.Count(a => a.StandardMappings.Count > 0), Is.GreaterThan(20));
        Assert.That(BuiltInMetaverseSchema.Attributes.Count(a => a.StandardMappings.Any(m => m.Standard == AttributeStandard.Scim)), Is.GreaterThan(10));
        Assert.That(BuiltInMetaverseSchema.Attributes.Count(a => a.StandardMappings.Any(m => m.Standard == AttributeStandard.Ldap)), Is.GreaterThan(20));
    }

    [TestCase("Account Enabled", AttributeDataType.Boolean, AttributePlurality.SingleValued)]
    [TestCase("Nickname", AttributeDataType.Text, AttributePlurality.SingleValued)]
    [TestCase("Preferred Language", AttributeDataType.Text, AttributePlurality.SingleValued)]
    [TestCase("Locale", AttributeDataType.Text, AttributePlurality.SingleValued)]
    [TestCase("Time Zone", AttributeDataType.Text, AttributePlurality.SingleValued)]
    [TestCase("Middle Name", AttributeDataType.Text, AttributePlurality.SingleValued)]
    [TestCase("Honorific Prefix", AttributeDataType.Text, AttributePlurality.SingleValued)]
    [TestCase("Honorific Suffix", AttributeDataType.Text, AttributePlurality.SingleValued)]
    public void Attributes_ScimParityGapAttribute_IsDefinedWithExpectedShape(string name, AttributeDataType expectedType, AttributePlurality expectedPlurality)
    {
        var definition = BuiltInMetaverseSchema.Attributes.SingleOrDefault(a => a.Name == name);
        Assert.That(definition, Is.Not.Null, $"SCIM-parity gap attribute '{name}' is missing from the catalogue");
        var foundDefinition = definition!;
        Assert.That(foundDefinition.Type, Is.EqualTo(expectedType));
        Assert.That(foundDefinition.Plurality, Is.EqualTo(expectedPlurality));
        Assert.That(foundDefinition.ObjectTypeNames, Does.Contain(Constants.BuiltInObjectTypes.User));
        Assert.That(foundDefinition.StandardMappings.Any(m => m.Standard == AttributeStandard.Scim), Is.True,
            $"SCIM-parity gap attribute '{name}' has no SCIM Standard Mapping");
    }

    [Test]
    public void Attributes_LegacyExchangeDn_IsATextValueOfUsersAndGroupsMappedToLegacyExchangeDN()
    {
        // GAL synchronisation (#2021) builds a contact's X500 proxy address from the source recipient's Legacy Exchange DN,
        // which Exchange sets and the LDAP Connector reads as read-only, so the mapping is import only in practice.
        var definition = BuiltInMetaverseSchema.Attributes.SingleOrDefault(a => a.Name == Constants.BuiltInAttributes.LegacyExchangeDn);
        Assert.That(definition, Is.Not.Null);
        var found = definition!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Name, Is.EqualTo("Legacy Exchange DN"));
            Assert.That(found.Type, Is.EqualTo(AttributeDataType.Text));
            Assert.That(found.Plurality, Is.EqualTo(AttributePlurality.SingleValued));
            Assert.That(found.ObjectTypeNames, Is.EquivalentTo(new[] { Constants.BuiltInObjectTypes.User, Constants.BuiltInObjectTypes.Group }));
            Assert.That(found.StandardMappings.Any(m => m.Standard == AttributeStandard.Ldap && m.CounterpartName == "legacyExchangeDN"), Is.True);
        }
    }

    [Test]
    public void Attributes_BoundToWorkload_AreTheAccountAttributesAndNoneThatDescribeAPerson()
    {
        // #3350: a built-in binding can only be added within a major version, never removed, so the set is asserted
        // exactly. Extension Attributes are the customer's own, so all fifteen are bound.
        var expected = new[]
        {
            Constants.BuiltInAttributes.AccountEnabled, Constants.BuiltInAttributes.AccountExpires, Constants.BuiltInAttributes.AccountName,
            Constants.BuiltInAttributes.CommonName, Constants.BuiltInAttributes.Description, Constants.BuiltInAttributes.DisplayName,
            Constants.BuiltInAttributes.DistinguishedName, Constants.BuiltInAttributes.Email, Constants.BuiltInAttributes.Info,
            Constants.BuiltInAttributes.ObjectGuid, Constants.BuiltInAttributes.ObjectIdentifier, Constants.BuiltInAttributes.ObjectSid,
            Constants.BuiltInAttributes.Status, Constants.BuiltInAttributes.Type, Constants.BuiltInAttributes.UserAccountControl,
            Constants.BuiltInAttributes.UserPrincipalName
        }.Concat(Enumerable.Range(1, 15).Select(i => $"Extension Attribute {i}"));

        var bound = BuiltInMetaverseSchema.Attributes
            .Where(a => a.ObjectTypeNames.Contains(Constants.BuiltInObjectTypes.Workload))
            .Select(a => a.Name);

        Assert.That(bound, Is.EquivalentTo(expected));
    }

    [Test]
    public void Attributes_ScimActive_MapsToAccountEnabled()
    {
        var definition = BuiltInMetaverseSchema.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.AccountEnabled);
        Assert.That(definition.StandardMappings.Any(m => m.Standard == AttributeStandard.Scim && m.CounterpartName == "active"), Is.True);
    }

    [Test]
    public void Attributes_ScimEmailSlots_MapToEmail()
    {
        // #2095: JIM.Scim flattens emails into one single-valued slot per type, so the single-valued Email is
        // their counterpart; the work slot and the primary slot are the two a deployment typically flows.
        var definition = BuiltInMetaverseSchema.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.Email);
        Assert.That(definition.StandardMappings.Where(m => m.Standard == AttributeStandard.Scim).Select(m => m.CounterpartName),
            Is.EquivalentTo(new[] { "emails.work", "emails.primary" }));
    }

    [Test]
    public void Attributes_Emails_HasNoScimCounterpart()
    {
        // No flattened SCIM attribute carries the whole emails collection, so a counterpart here could never match.
        var definition = BuiltInMetaverseSchema.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.Emails);
        Assert.That(definition.Plurality, Is.EqualTo(AttributePlurality.MultiValued));
        Assert.That(definition.StandardMappings.Any(m => m.Standard == AttributeStandard.Scim), Is.False);
    }
}