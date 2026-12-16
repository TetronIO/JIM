// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors;
using JIM.Models.Interfaces;

namespace JIM.Workflow.Tests.Harness;

/// <summary>
/// The Connector factory the harness gives its application: it resolves a Connector Definition's name to the Connector
/// a test supplied for one of its Connected Systems, as the product's factory resolves a built-in definition's name, so
/// what the application asks of a Connector by its definition (the settling window it declares, say) is answered by the
/// test's own Connector. A name no test registered is not a Connector this factory knows, as with the product's.
/// </summary>
internal sealed class HarnessConnectorFactory : IConnectorFactory
{
    private readonly Dictionary<string, IConnector> _connectors = new(StringComparer.Ordinal);

    /// <summary>Makes <paramref name="connector"/> the Connector of the named Connector Definition.</summary>
    public void Register(string connectorDefinitionName, IConnector connector) => _connectors[connectorDefinitionName] = connector;

    public IConnector Create(string connectorName, ICredentialProtection? credentialProtection = null, ICertificateProvider? certificateProvider = null) =>
        _connectors.TryGetValue(connectorName, out var connector)
            ? connector
            : throw new NotSupportedException($"Connector definition '{connectorName}' is not supported. No test registered a connector with that name.");
}
