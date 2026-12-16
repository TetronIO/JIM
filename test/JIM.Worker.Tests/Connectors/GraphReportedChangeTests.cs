// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Connectors.Graph;
using NUnit.Framework;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// What a delta round reported of a changed object, compared with the object as it was then read: a read that holds a
/// reported property differently is one Graph answered from before the change, or after a later one.
/// </summary>
[TestFixture]
public class GraphReportedChangeTests
{
    private static readonly string[] Properties = ["displayName", "department", "proxyAddresses", "onPremisesSyncEnabled", "onPremisesExtensionAttributes", "createdDateTime"];

    [Test]
    public void Disagreements_ReadHoldsWhatWasReported_AreNone()
    {
        var reported = Reported("""{"id":"u1","displayName":"Ada","department":"Finance","onPremisesSyncEnabled":true}""");

        Assert.That(Disagreements(reported, """{"id":"u1","displayName":"Ada","department":"Finance","onPremisesSyncEnabled":true,"proxyAddresses":[]}"""), Is.Empty);
    }

    [Test]
    public void Disagreements_ReadHoldsReportedPropertiesDifferently_NamesThem()
    {
        var reported = Reported("""{"id":"u1","displayName":"Ada","department":"Finance","onPremisesSyncEnabled":true}""");

        Assert.That(Disagreements(reported, """{"id":"u1","displayName":"Ada","department":"Sales","onPremisesSyncEnabled":null}"""),
            Is.EquivalentTo(new[] { "department", "onPremisesSyncEnabled" }));
    }

    [Test]
    public void Disagreements_PropertyTheRoundDidNotCarry_IsNotCompared()
    {
        // A round carries at least what changed, and leaves out a property that has never been set. What it did not
        // say, the read cannot disagree with.
        var reported = Reported("""{"id":"u1","displayName":"Ada"}""");

        Assert.That(Disagreements(reported, """{"id":"u1","displayName":"Ada","department":"Sales","onPremisesSyncEnabled":true}"""), Is.Empty);
    }

    [TestCase("""{"department":null}""", """{}""")]
    [TestCase("""{"department":null}""", """{"department":null}""")]
    [TestCase("""{"proxyAddresses":[]}""", """{"proxyAddresses":null}""")]
    [TestCase("""{"proxyAddresses":null}""", """{"proxyAddresses":[]}""")]
    [TestCase("""{"onPremisesExtensionAttributes":null}""", """{"onPremisesExtensionAttributes":{"extensionAttribute1":null,"extensionAttribute2":null}}""")]
    public void Disagreements_NoValueHoweverItIsWritten_Agrees(string entry, string read)
    {
        Assert.That(Disagreements(Reported(entry), read), Is.Empty);
    }

    [Test]
    public void Disagreements_ClearedValueTheReadStillHolds_NamesIt()
    {
        var reported = Reported("""{"id":"u1","department":null,"proxyAddresses":[]}""");

        Assert.That(Disagreements(reported, """{"id":"u1","department":"Finance","proxyAddresses":["SMTP:ada@contoso.com"]}"""),
            Is.EquivalentTo(new[] { "department", "proxyAddresses" }));
    }

    [Test]
    public void Disagreements_SameValuesInAnotherOrder_Agrees()
    {
        var reported = Reported("""{"proxyAddresses":["SMTP:ada@contoso.com","smtp:a.lovelace@contoso.com"]}""");

        Assert.That(Disagreements(reported, """{"proxyAddresses":["smtp:a.lovelace@contoso.com","SMTP:ada@contoso.com"]}"""), Is.Empty);
    }

    [Test]
    public void Disagreements_DifferentValuesOfAMultiValuedProperty_NamesIt()
    {
        var reported = Reported("""{"proxyAddresses":["SMTP:ada@contoso.com","smtp:a.lovelace@contoso.com"]}""");

        Assert.That(Disagreements(reported, """{"proxyAddresses":["SMTP:ada@contoso.com"]}"""), Is.EqualTo(new[] { "proxyAddresses" }));
    }

    [Test]
    public void Disagreements_ObjectWrittenWithItsEmptyMembersOrWithout_Agrees()
    {
        var reported = Reported("""{"onPremisesExtensionAttributes":{"extensionAttribute3":"Blue"}}""");

        Assert.That(Disagreements(reported, """{"onPremisesExtensionAttributes":{"extensionAttribute1":null,"extensionAttribute3":"Blue","extensionAttribute2":null}}"""), Is.Empty);
    }

    [Test]
    public void Disagreements_ObjectWithAMemberHeldDifferently_NamesTheProperty()
    {
        var reported = Reported("""{"onPremisesExtensionAttributes":{"extensionAttribute3":"Blue"}}""");

        Assert.That(Disagreements(reported, """{"onPremisesExtensionAttributes":{"extensionAttribute3":"Green"}}"""), Is.EqualTo(new[] { "onPremisesExtensionAttributes" }));
    }

    [TestCase("2026-12-15T19:07:57Z", "2026-12-15T19:07:57.0000000Z")]
    [TestCase("2026-12-15T19:07:57Z", "2026-12-15T19:07:57+00:00")]
    public void Disagreements_SameMomentWrittenDifferently_Agrees(string reportedAs, string readAs)
    {
        var reported = Reported($$"""{"createdDateTime":"{{reportedAs}}"}""");

        Assert.That(Disagreements(reported, $$"""{"createdDateTime":"{{readAs}}"}"""), Is.Empty);
    }

    [Test]
    public void Disagreements_DifferentMoments_NamesTheProperty()
    {
        var reported = Reported("""{"createdDateTime":"2026-12-15T19:07:57Z"}""");

        Assert.That(Disagreements(reported, """{"createdDateTime":"2026-12-15T19:07:58Z"}"""), Is.EqualTo(new[] { "createdDateTime" }));
    }

    [Test]
    public void Disagreements_RoundReportedTheObjectTwiceWithTheSameValue_ComparesIt()
    {
        var reported = Reported("""{"department":"Finance"}""", """{"department":"Finance"}""");

        Assert.That(Disagreements(reported, """{"department":"Sales"}"""), Is.EqualTo(new[] { "department" }));
    }

    [Test]
    public void Disagreements_RoundReportedTheObjectTwiceWithDifferentValues_DoesNotCompareThatProperty()
    {
        // Graph does not say in which order a round's entries were made, so which value is the later is not known.
        var reported = Reported("""{"department":"Finance","displayName":"Ada"}""", """{"department":"Sales","displayName":"Ada"}""");

        Assert.That(Disagreements(reported, """{"department":"Marketing","displayName":"Grace"}"""), Is.EqualTo(new[] { "displayName" }));
    }

    [Test]
    public void DisagreesOn_ReadHoldsThoseAddedAndNotThoseRemoved_Agrees()
    {
        var reported = new GraphReportedChange(0);
        reported.AddRelated("members", "u3", added: true);
        reported.AddRelated("members", "u1", added: false);

        Assert.That(reported.DisagreesOn("members", ["u2", "U3"]), Is.False);
    }

    [TestCase("u1,u2", Description = "The one added is missing")]
    [TestCase("u1,u2,u3", Description = "The one removed is still there")]
    public void DisagreesOn_ReadLacksOneAddedOrHoldsOneRemoved_Disagrees(string read)
    {
        var reported = new GraphReportedChange(0);
        reported.AddRelated("members", "u3", added: true);
        reported.AddRelated("members", "u1", added: false);

        Assert.That(reported.DisagreesOn("members", read.Split(',')), Is.True);
    }

    [Test]
    public void DisagreesOn_RelationshipTheRoundSaidNothingOf_Agrees()
    {
        var reported = new GraphReportedChange(0);
        reported.AddRelated("members", "u3", added: true);

        Assert.That(reported.DisagreesOn("owners", []), Is.False);
    }

    [Test]
    public void DisagreesOn_RoundReportedOneBothAddedAndRemoved_DoesNotCompareIt()
    {
        // Graph does not say which came last.
        var reported = new GraphReportedChange(0);
        reported.AddRelated("members", "u3", added: true);
        reported.AddRelated("members", "u3", added: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reported.DisagreesOn("members", ["u3"]), Is.False);
            Assert.That(reported.DisagreesOn("members", []), Is.False);
        }
    }

    private static GraphReportedChange Reported(params string[] entries)
    {
        var reported = new GraphReportedChange(Properties.Length);
        foreach (var entry in entries)
        {
            using var document = JsonDocument.Parse(entry);
            reported.Add(document.RootElement, Properties);
        }

        return reported;
    }

    private static List<string> Disagreements(GraphReportedChange reported, string read)
    {
        using var document = JsonDocument.Parse(read);
        return reported.Disagreements(document.RootElement, Properties);
    }
}
