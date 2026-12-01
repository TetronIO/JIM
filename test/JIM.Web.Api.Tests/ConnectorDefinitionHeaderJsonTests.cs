// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Models.Staging.DTOs;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// The portal reads a Connector's identifier from its header to show the Connector's text in the viewer's language
/// (#3103), but the REST API's Connector Definitions response is unchanged: exposing the identifier is left to the Connector
/// plugin work.
/// </summary>
[TestFixture]
public class ConnectorDefinitionHeaderJsonTests
{
    [Test]
    public void Serialise_AsTheApiDoes_LeavesTheIdentifierOut()
    {
        var options = new JsonSerializerOptions();
        JIM.Web.ApiJsonConfiguration.Configure(options);

        var json = JsonSerializer.Serialize(new ConnectorDefinitionHeader { Id = 1, Name = "JIM LDAP Connector", Identifier = "jim.ldap" }, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Contain("JIM LDAP Connector"));
            Assert.That(json, Does.Not.Contain("jim.ldap"));
        }
    }
}
