// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using NUnit.Framework;

namespace JIM.Models.Tests.Staging;

/// <summary>
/// Guards the completeness of capability mirroring.
/// <para>
/// A Connector declares its capabilities on <see cref="IConnectorCapabilities"/>; those flags are persisted on a
/// <see cref="ConnectorDefinition"/> and drive what the portal offers an administrator. Before these tests existed
/// the copy was hand-written in two places, so adding a flag and forgetting one of them left the capability
/// permanently false in the database with nothing failing: the Connector would advertise a feature the rest of JIM
/// could not see. These tests reflect over the interface so a new flag is covered the moment it is declared,
/// rather than when somebody remembers to extend a list.
/// </para>
/// </summary>
[TestFixture]
public class ConnectorCapabilityMirrorTests
{
    private static IReadOnlyList<PropertyInfo> CapabilityProperties =>
        typeof(IConnectorCapabilities).GetProperties(BindingFlags.Public | BindingFlags.Instance);

    /// <summary>
    /// Every declaration is one the tests below can exercise: a bool or an enum, for which two distinct values
    /// can be produced. A declaration of some other shape would be silently skipped by the round-trip tests
    /// rather than failing them, so it is rejected here instead.
    /// </summary>
    [Test]
    public void IConnectorCapabilities_EveryDeclaration_CanBeExercised()
    {
        Assert.That(CapabilityProperties, Is.Not.Empty);

        foreach (var property in CapabilityProperties)
            Assert.That(property.PropertyType == typeof(bool) || property.PropertyType.IsEnum, Is.True,
                $"Declaration '{property.Name}' is neither a bool nor an enum, so these tests cannot produce two distinct values for it and would skip it silently.");
    }

    /// <summary>
    /// ConnectorDefinition implements IConnectorCapabilities, so this cannot fail to compile, but it can fail to
    /// expose a setter, which would make the capability unwritable and therefore unmirrorable.
    /// </summary>
    [Test]
    public void ConnectorDefinition_EveryCapability_IsSettable()
    {
        foreach (var property in CapabilityProperties)
        {
            var definitionProperty = typeof(ConnectorDefinition).GetProperty(property.Name);

            Assert.That(definitionProperty, Is.Not.Null, $"ConnectorDefinition is missing capability '{property.Name}'.");
            Assert.That(definitionProperty!.CanWrite, Is.True, $"ConnectorDefinition capability '{property.Name}' has no setter, so it can never be mirrored from the Connector.");
        }
    }

    [Test]
    public void CopyTo_EveryCapabilityEnabled_CopiesEveryCapability()
    {
        var source = CapabilityStub.WithAll(true);
        var target = new ConnectorDefinition { Name = "Test Connector" };

        ConnectorCapabilityMirror.CopyTo(source, target);

        foreach (var property in CapabilityProperties)
            Assert.That(ReadCapability(target, property.Name), Is.EqualTo(DistinctValue(property.PropertyType, 1)),
                $"Declaration '{property.Name}' was not copied onto the Connector Definition. Everything on IConnectorCapabilities must be mirrored.");
    }

    /// <summary>
    /// The reverse direction matters just as much: a capability that a Connector has dropped must be cleared on
    /// the Connector Definition, otherwise the portal keeps offering a feature the Connector no longer supports.
    /// </summary>
    [Test]
    public void CopyTo_EveryCapabilityDisabled_ClearsEveryCapability()
    {
        var target = new ConnectorDefinition { Name = "Test Connector" };
        ConnectorCapabilityMirror.CopyTo(CapabilityStub.WithAll(true), target);

        ConnectorCapabilityMirror.CopyTo(CapabilityStub.WithAll(false), target);

        foreach (var property in CapabilityProperties)
            Assert.That(ReadCapability(target, property.Name), Is.EqualTo(DistinctValue(property.PropertyType, 0)),
                $"Declaration '{property.Name}' was not reverted on the Connector Definition when the Connector stopped declaring it.");
    }

    /// <summary>
    /// The strong one. Differs() gates whether the mirrored flags are written back at all, so a capability missing
    /// from that comparison is never persisted no matter how correct CopyTo is. Flipping one capability at a time
    /// proves every single one is compared.
    /// </summary>
    [Test]
    public void Differs_WithASingleCapabilityChanged_DetectsEveryCapabilityIndividually()
    {
        foreach (var property in CapabilityProperties)
        {
            var target = new ConnectorDefinition { Name = "Test Connector" };
            ConnectorCapabilityMirror.CopyTo(CapabilityStub.WithAll(false), target);

            var source = CapabilityStub.WithAll(false);
            source.Set(property.Name, true);

            Assert.That(ConnectorCapabilityMirror.Differs(source, target), Is.True,
                $"Capability '{property.Name}' changing was not detected as a difference, so it would never be persisted to the Connector Definition.");
        }
    }

    [Test]
    public void Differs_WithIdenticalCapabilities_ReportsNoDifference()
    {
        var target = new ConnectorDefinition { Name = "Test Connector" };
        var source = CapabilityStub.WithAll(true);
        ConnectorCapabilityMirror.CopyTo(source, target);

        Assert.That(ConnectorCapabilityMirror.Differs(source, target), Is.False);
    }

    // -- The export settling window (#3217) --------------------------------------------------------------------------
    // Declared on its own interface, IConnectorExportSettling, and not as a flag on IConnectorCapabilities, so the
    // reflection above does not reach it. It is stored with the capabilities all the same, and a Connector Definition
    // that never gained it, or kept one its Connector had dropped, would tell an administrator something untrue.

    [Test]
    public void CopyTo_ConnectorDeclaringAnExportSettlingWindow_CopiesIt()
    {
        var target = new ConnectorDefinition { Name = "Test Connector" };

        ConnectorCapabilityMirror.CopyTo(SettlingCapabilityStub.Declaring(TimeSpan.FromMinutes(10)), target);

        Assert.That(target.ExportSettlingWindow, Is.EqualTo(TimeSpan.FromMinutes(10)));
    }

    [Test]
    public void CopyTo_ConnectorThatStoppedDeclaringAWindow_ClearsTheStoredOne()
    {
        var target = new ConnectorDefinition { Name = "Test Connector", ExportSettlingWindow = TimeSpan.FromMinutes(10) };

        ConnectorCapabilityMirror.CopyTo(SettlingCapabilityStub.Declaring(null), target);

        Assert.That(target.ExportSettlingWindow, Is.Null);
    }

    [Test]
    public void CopyTo_ConnectorWithoutTheExportSettlingInterface_ClearsTheStoredOne()
    {
        var target = new ConnectorDefinition { Name = "Test Connector", ExportSettlingWindow = TimeSpan.FromMinutes(10) };

        ConnectorCapabilityMirror.CopyTo(CapabilityStub.WithAll(false), target);

        Assert.That(target.ExportSettlingWindow, Is.Null);
    }

    /// <summary>
    /// IConnectorExportSettling treats a zero or negative duration as no window, and the synchronisation does too. What
    /// is stored is what takes effect, so neither is stored as a window.
    /// </summary>
    [TestCase(0)]
    [TestCase(-300)]
    public void CopyTo_ZeroOrNegativeWindow_StoresNone(int seconds)
    {
        var target = new ConnectorDefinition { Name = "Test Connector", ExportSettlingWindow = TimeSpan.FromMinutes(10) };

        ConnectorCapabilityMirror.CopyTo(SettlingCapabilityStub.Declaring(TimeSpan.FromSeconds(seconds)), target);

        Assert.That(target.ExportSettlingWindow, Is.Null);
    }

    /// <summary>
    /// Differs() and GetDifferences() gate whether anything is written back, so a window they did not compare would
    /// never reach a Connector Definition that already exists: the upgrade case.
    /// </summary>
    [Test]
    public void Differs_WithOnlyTheExportSettlingWindowChanged_DetectsIt()
    {
        var target = new ConnectorDefinition { Name = "Test Connector" };
        var source = SettlingCapabilityStub.Declaring(TimeSpan.FromMinutes(10));
        var withoutTheWindow = SettlingCapabilityStub.Declaring(null);
        ConnectorCapabilityMirror.CopyTo(withoutTheWindow, target);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ConnectorCapabilityMirror.Differs(source, target), Is.True);
            Assert.That(ConnectorCapabilityMirror.GetDifferences(source, target), Is.EqualTo(new[] { nameof(IConnectorExportSettling.ExportSettlingWindow) }));
        }
    }

    [Test]
    public void Differs_WithTheSameExportSettlingWindow_ReportsNoDifference()
    {
        var target = new ConnectorDefinition { Name = "Test Connector" };
        var source = SettlingCapabilityStub.Declaring(TimeSpan.FromMinutes(10));
        ConnectorCapabilityMirror.CopyTo(source, target);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ConnectorCapabilityMirror.Differs(source, target), Is.False);
            Assert.That(ConnectorCapabilityMirror.GetDifferences(source, target), Is.Empty);
        }
    }

    [Test]
    public void Differs_ZeroWindowAgainstNoneStored_ReportsNoDifference()
    {
        // Otherwise a Connector declaring zero would be written back at every startup, changing nothing each time.
        var target = new ConnectorDefinition { Name = "Test Connector" };
        var source = SettlingCapabilityStub.Declaring(TimeSpan.Zero);
        ConnectorCapabilityMirror.CopyTo(source, target);

        Assert.That(ConnectorCapabilityMirror.Differs(source, target), Is.False);
    }

    private static object? ReadCapability(ConnectorDefinition definition, string name)
    {
        var property = typeof(ConnectorDefinition).GetProperty(name)
            ?? throw new InvalidOperationException($"ConnectorDefinition has no property '{name}'.");

        return property.GetValue(definition);
    }

    /// <summary>
    /// Two distinct values for a declaration, so that copying and difference detection can be proved for any
    /// declaration type rather than only for flags. Index 0 is the "off" value and index 1 the "on" one.
    /// </summary>
    private static object DistinctValue(Type type, int which)
    {
        if (type == typeof(bool))
            return which != 0;

        if (type.IsEnum)
        {
            var values = Enum.GetValues(type);
            if (values.Length < 2)
                throw new InvalidOperationException($"Enum '{type.Name}' has fewer than two values, so no change to it can be detected.");

            return values.GetValue(which == 0 ? 0 : values.Length - 1)!;
        }

        throw new InvalidOperationException($"No distinct values can be produced for declaration type '{type.Name}'.");
    }

    /// <summary>
    /// A capabilities source whose flags are set by name, so the tests never have to enumerate them by hand.
    /// </summary>
    private class CapabilityStub : IConnectorCapabilities
    {
        private readonly Dictionary<string, object> _values = new();

        public static CapabilityStub WithAll(bool on)
        {
            var stub = new CapabilityStub();
            stub.SetAll(on);
            return stub;
        }

        protected void SetAll(bool on)
        {
            foreach (var property in CapabilityProperties)
                _values[property.Name] = DistinctValue(property.PropertyType, on ? 1 : 0);
        }

        public void Set(string name, bool on)
        {
            var property = CapabilityProperties.Single(p => p.Name == name);
            _values[name] = DistinctValue(property.PropertyType, on ? 1 : 0);
        }

        private T Get<T>(string name) => (T)_values[name];

        public bool SupportsFullImport => Get<bool>(nameof(SupportsFullImport));

        public bool SupportsDeltaImport => Get<bool>(nameof(SupportsDeltaImport));

        public bool SupportsExport => Get<bool>(nameof(SupportsExport));

        public bool SupportsPartitions => Get<bool>(nameof(SupportsPartitions));

        public bool SupportsPartitionContainers => Get<bool>(nameof(SupportsPartitionContainers));

        public bool SupportsSecondaryExternalId => Get<bool>(nameof(SupportsSecondaryExternalId));

        public bool SupportsUserSelectedExternalId => Get<bool>(nameof(SupportsUserSelectedExternalId));

        public bool SupportsUserSelectedAttributeTypes => Get<bool>(nameof(SupportsUserSelectedAttributeTypes));
        public bool SupportsUserSelectedAttributePlurality => Get<bool>(nameof(SupportsUserSelectedAttributePlurality));

        public bool SupportsAutoConfirmExport => Get<bool>(nameof(SupportsAutoConfirmExport));

        public bool SupportsParallelExport => Get<bool>(nameof(SupportsParallelExport));

        public bool SupportsPaging => Get<bool>(nameof(SupportsPaging));

        public bool SupportsFilePaths => Get<bool>(nameof(SupportsFilePaths));

        public bool SupportsPasswordSet => Get<bool>(nameof(SupportsPasswordSet));

        public bool SupportsPasswordPolicyDiscovery => Get<bool>(nameof(SupportsPasswordPolicyDiscovery));

        public bool SupportsUniquenessProbe => Get<bool>(nameof(SupportsUniquenessProbe));

        public bool SupportsUniquenessRejectionClassification => Get<bool>(nameof(SupportsUniquenessRejectionClassification));

        public AttributeStandard SchemaStandard => Get<AttributeStandard>(nameof(SchemaStandard));

        public bool ExternalIdsUniqueAcrossObjectTypes => Get<bool>(nameof(ExternalIdsUniqueAcrossObjectTypes));

        public bool SupportsDisable => Get<bool>(nameof(SupportsDisable));
    }

    /// <summary>
    /// A Connector for an eventually consistent Connected System: every flag off, and an export settling window.
    /// </summary>
    private sealed class SettlingCapabilityStub : CapabilityStub, IConnectorExportSettling
    {
        public TimeSpan? ExportSettlingWindow { get; private init; }

        public static SettlingCapabilityStub Declaring(TimeSpan? window)
        {
            var stub = new SettlingCapabilityStub { ExportSettlingWindow = window };
            stub.SetAll(false);
            return stub;
        }
    }
}
