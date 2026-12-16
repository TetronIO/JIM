// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Graph;
using JIM.Models.Interfaces;
using NUnit.Framework;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// Which built-in Connectors declare an export settling window (#3210). A window makes a confirming import hold an
/// exported change it does not show, so it belongs only to a Connector whose Connected System is eventually
/// consistent: the Microsoft Entra ID Connector. Every other Connector reads what it wrote, and an import that does not
/// show a change there is reported and the change sent again, as it always was.
/// </summary>
[TestFixture]
public class ConnectorExportSettlingTests
{
    [Test]
    public void OnlyTheEntraIdConnector_DeclaresAnExportSettlingWindow()
    {
        var connectorTypes = typeof(GraphConnector).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IConnector).IsAssignableFrom(type))
            .ToList();

        var declaring = connectorTypes
            .Where(type => typeof(IConnectorExportSettling).IsAssignableFrom(type))
            .Select(type => type.Name)
            .ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connectorTypes, Has.Count.GreaterThan(1), "the built-in Connectors were found");
            Assert.That(declaring, Is.EqualTo(new[] { nameof(GraphConnector) }));
        }
    }
}
