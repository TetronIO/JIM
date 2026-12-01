// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Connectors;
using JIM.Connectors.LDAP;
using JIM.Models.Activities;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Web.Localisation;
using JIM.Web.Resources;
using NUnit.Framework;

namespace JIM.Web.Tests.Localisation;

/// <summary>
/// Run Profile phase names shown in the portal come from <c>RunPhaseText.resx</c>, looked up by the phase's key (#3030).
/// Every key JIM declares must have a name, and the English must match the stored English so en-GB pages read as before.
/// </summary>
[TestFixture]
public class RunPhaseDisplayTests
{
    [Test]
    public void EveryRunPhaseKey_HasAResourceName()
    {
        var missing = typeof(RunPhaseKeys)
            .GetFields()
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(key => RunPhaseText.ResourceManager.GetString(RunPhaseDisplay.ResourceKeyFor(key), CultureInfo.InvariantCulture) == null)
            .ToList();

        Assert.That(missing, Is.Empty, "RunPhaseText.resx has no name for these phase keys");
    }

    [Test]
    [SetUICulture("en-GB")]
    public void Name_EveryDeclaredPhase_EnglishMatchesTheStoredName()
    {
        var mismatches = Enum.GetValues<ConnectedSystemRunType>()
            .SelectMany(RunProfilePhaseCatalogue.GetPhases)
            .Where(phase => RunPhaseDisplay.Name(phase.Key, "unused") != phase.Name)
            .Select(phase => $"{phase.Key}: '{RunPhaseDisplay.Name(phase.Key, "unused")}' != '{phase.Name}'")
            .ToList();

        Assert.That(mismatches, Is.Empty);
    }

    [Test]
    [SetUICulture("fr")]
    public void Name_FrenchViewer_ReturnsTheFrenchName()
    {
        Assert.That(RunPhaseDisplay.Name(RunPhaseKeys.ImportFetch, "Importing objects"), Is.EqualTo("Importation des objets"));
    }

    [Test]
    [SetUICulture("fr")]
    public void Name_PhaseWithoutAResource_FallsBackToTheStoredEnglish()
    {
        Assert.That(RunPhaseDisplay.Name("connector:custom.step", "Reading the file"), Is.EqualTo("Reading the file"));
    }

    [Test]
    public void EveryStepABuiltInConnectorDeclares_HasANameInItsCatalogueMatchingWhatItDeclares()
    {
        // #3103: a Connector's steps read in the viewer's language from its own catalogue, so each one it can declare, for
        // any kind of run, needs a name there, and the English must be the name the Connector declares.
        BuiltInConnectorCatalogues.EnsureRegistered();
        var problems = new List<string>();
        foreach (var connector in BuiltInConnectors().OfType<IConnectorPhases>())
        {
            var identifier = ((IConnector)connector).Identifier;
            foreach (var phase in Enum.GetValues<ConnectedSystemRunType>()
                         .SelectMany(runType => connector.GetPhases(new ConnectedSystem(), new ConnectedSystemRunProfile { RunType = runType }))
                         .DistinctBy(phase => phase.Key))
            {
                var english = MessageCatalogueSources.Template(ConnectorCatalogueNames.For(identifier), RunPhaseDisplay.ConnectorPhaseKey(phase.Key), CultureInfo.InvariantCulture);
                if (english != phase.Name)
                    problems.Add($"{((IConnector)connector).Name} / {phase.Key}: \"{english}\" in its catalogue, \"{phase.Name}\" declared");
            }
        }

        Assert.That(problems, Is.Empty, "Add the step to the Connector's catalogue as Phase_<key> (engineering/LOCALISATION.md):"
            + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    [Test]
    [SetUICulture("fr")]
    public void Name_ConnectorsStep_ReadsFromThatConnectorsCatalogue()
    {
        var key = ActivityPhase.QualifyConnectorKey("root-dse");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RunPhaseDisplay.Name(key, "Querying the directory", ConnectorConstants.LdapConnectorIdentifier), Is.EqualTo("Interrogation de l’annuaire"));
            Assert.That(RunPhaseDisplay.Name(key, "Querying the directory"), Is.EqualTo("Querying the directory"),
                "without knowing the Connector there is no catalogue to read, so the stored English stands");
            Assert.That(RunPhaseDisplay.Name(key, "Querying the directory", "acme.payroll"), Is.EqualTo("Querying the directory"));
            Assert.That(RunPhaseDisplay.Name(RunPhaseKeys.ImportFetch, "Importing objects", ConnectorConstants.LdapConnectorIdentifier), Is.EqualTo("Importation des objets"),
                "JIM's own steps still read from JIM's names whichever Connector ran");
        }
    }

    private static IEnumerable<IConnector> BuiltInConnectors() =>
        typeof(LdapConnector).Assembly.GetTypes()
            .Where(type => typeof(IConnector).IsAssignableFrom(type) && type is { IsClass: true, IsAbstract: false }
                           && type.Namespace?.StartsWith("JIM.Connectors.Mock", StringComparison.Ordinal) != true
                           && type.GetConstructor(Type.EmptyTypes) != null)
            .Select(type => (IConnector)Activator.CreateInstance(type)!);

    [Test]
    public void ResourceKeyFor_DottedPhaseKey_BecomesUnderscoredSlug()
    {
        Assert.That(RunPhaseDisplay.ResourceKeyFor("import.fetch"), Is.EqualTo("Import_Fetch"));
    }
}
