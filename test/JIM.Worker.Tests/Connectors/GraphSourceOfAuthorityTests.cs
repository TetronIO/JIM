// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Connectors.Graph;
using NUnit.Framework;

namespace JIM.Worker.Tests.Connectors;

[TestFixture]
public class GraphSourceOfAuthorityTests
{
    [TestCase("""{"onPremisesSyncEnabled":null,"userType":"Member"}""", true, GraphSourceOfAuthority.Cloud)]
    [TestCase("""{"onPremisesSyncEnabled":false,"userType":"Member"}""", true, GraphSourceOfAuthority.Cloud)]
    [TestCase("""{"userType":"Member"}""", true, GraphSourceOfAuthority.Cloud)]
    [TestCase("""{"onPremisesSyncEnabled":true,"userType":"Member"}""", true, GraphSourceOfAuthority.OnPremisesDirectory)]
    [TestCase("""{"onPremisesSyncEnabled":null,"userType":"Guest"}""", true, GraphSourceOfAuthority.ExternalEntraDirectory)]
    [TestCase("""{"onPremisesSyncEnabled":null,"userType":"Member","creationType":"Invitation"}""", true, GraphSourceOfAuthority.ExternalEntraDirectory)]
    [TestCase("""{"onPremisesSyncEnabled":null,"userType":"Member","externalUserState":"Accepted"}""", true, GraphSourceOfAuthority.ExternalEntraDirectory)]
    [TestCase("""{"onPremisesSyncEnabled":true,"userType":"Guest"}""", true, GraphSourceOfAuthority.ExternalEntraDirectory)]
    [TestCase("""{"onPremisesSyncEnabled":true}""", false, GraphSourceOfAuthority.OnPremisesDirectory)]
    [TestCase("""{"onPremisesSyncEnabled":null}""", false, GraphSourceOfAuthority.Cloud)]
    [TestCase("""{"userType":"Guest"}""", false, GraphSourceOfAuthority.Cloud)]
    public void Derive_AppliesTheRulesInOrder(string json, bool isUser, string expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.That(GraphSourceOfAuthority.Derive(document.RootElement, isUser), Is.EqualTo(expected));
    }
}
