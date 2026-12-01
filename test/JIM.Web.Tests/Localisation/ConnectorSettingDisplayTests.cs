// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Connectors;
using JIM.Connectors.File;
using JIM.Connectors.Graph;
using JIM.Connectors.LDAP;
using JIM.Connectors.SCIM;
using JIM.Connectors.Sql;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Web.Localisation;
using NUnit.Framework;

namespace JIM.Web.Tests.Localisation;

/// <summary>
/// Guards the display-time translation of the built-in Connectors' settings (#3030, #3103): every setting a built-in
/// Connector declares has its label, description and choices in the Connector's own catalogue
/// (<c>connector:&lt;identifier&gt;/Messages</c>), and the neutral English equals what the Connector declares, so the portal
/// reads the same in English whichever route the text takes.
/// </summary>
[TestFixture]
public class ConnectorSettingDisplayTests
{
    /// <summary>
    /// Every Connector JIM ships, found rather than listed, so a new one cannot be missed (the SCIM 2.0 Service Provider
    /// Connector was, while this was a list). The test doubles under JIM.Connectors.Mock are not shipped.
    /// </summary>
    private static IEnumerable<IConnector> BuiltInConnectors() =>
        typeof(LdapConnector).Assembly.GetTypes()
            .Where(type => typeof(IConnector).IsAssignableFrom(type) && type is { IsClass: true, IsAbstract: false }
                           && type.Namespace?.StartsWith("JIM.Connectors.Mock", StringComparison.Ordinal) != true
                           && type.GetConstructor(Type.EmptyTypes) != null)
            .Select(type => (IConnector)Activator.CreateInstance(type)!)
            .ToList();

    [Test]
    public void BuiltInConnectors_FindsEveryShippedConnector() =>
        Assert.That(BuiltInConnectors().Select(connector => connector.GetType()),
            Is.SupersetOf(new[] { typeof(LdapConnector), typeof(FileConnector), typeof(ScimConnector), typeof(SqlConnector), typeof(GraphConnector) }));

    private static string? Neutral(string identifier, string key)
    {
        BuiltInConnectorCatalogues.EnsureRegistered();
        return MessageCatalogueSources.Template(ConnectorCatalogueNames.For(identifier), key, CultureInfo.InvariantCulture);
    }

    private static IEnumerable<(IConnector Connector, ConnectorSetting Setting)> AllSettings() =>
        BuiltInConnectors().OfType<IConnectorSettings>().SelectMany(settings => settings.GetSettings().Select(setting => ((IConnector)settings, setting)));

    [Test]
    public void EveryBuiltInConnectorSetting_HasALabel_AMatchingDescription_AndEveryChoice()
    {
        var problems = new List<string>();
        foreach (var (connector, setting) in AllSettings())
        {
            var label = Neutral(connector.Identifier, ConnectorSettingDisplay.KeyFor(setting.Name!, "Label"));
            if (label != setting.Name)
                problems.Add($"{connector.Name} / {setting.Name}: label is \"{label}\"");

            if (!string.IsNullOrEmpty(setting.Description))
            {
                var description = Neutral(connector.Identifier, ConnectorSettingDisplay.KeyFor(setting.Name!, "Description"));
                if (description != setting.Description)
                    problems.Add($"{connector.Name} / {setting.Name}: description in the Connector's catalogue differs from the Connector's");
            }

            foreach (var option in setting.DropDownValues ?? [])
            {
                var text = Neutral(connector.Identifier, ConnectorSettingDisplay.KeyFor(setting.Name!, "Option_" + ConnectorSettingDisplay.Slug(option)));
                if (text != option)
                    problems.Add($"{connector.Name} / {setting.Name}: choice \"{option}\" is \"{text}\" in the Connector's catalogue");
            }
        }

        Assert.That(problems, Is.Empty, "Add the setting to the Connector's catalogue (engineering/LOCALISATION.md):" + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    [Test]
    public void EveryBuiltInConnector_HasADescriptionMatchingWhatItDeclares()
    {
        foreach (var connector in BuiltInConnectors())
            Assert.That(Neutral(connector.Identifier, ConnectorSettingDisplay.ConnectorDescriptionKey), Is.EqualTo(connector.Description), connector.Name);
    }

    [Test]
    public void ResourceKeys_AreUniquePerSetting()
    {
        foreach (var settings in BuiltInConnectors().OfType<IConnectorSettings>())
        {
            var keys = settings.GetSettings().Select(setting => ConnectorSettingDisplay.KeyFor(setting.Name!, "Label")).ToList();
            Assert.That(keys, Is.Unique, ((IConnector)settings).Name);
        }
    }

    [Test]
    [SetUICulture("fr")]
    public void Label_InFrench_TranslatesABuiltInSetting_AndKeepsTheStoredNameForAnUnknownOne()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ConnectorSettingDisplay.Label(ConnectorConstants.LdapConnectorIdentifier, "Port"), Is.EqualTo("Port"));
            Assert.That(ConnectorSettingDisplay.Label(ConnectorConstants.LdapConnectorIdentifier, "Connection Timeout"), Is.EqualTo("Délai de connexion"));
            Assert.That(ConnectorSettingDisplay.Label("acme.payroll", "Connection Timeout"), Is.EqualTo("Connection Timeout"));
            Assert.That(ConnectorSettingDisplay.Label(null, "Connection Timeout"), Is.EqualTo("Connection Timeout"),
                "a definition no Connector has declared an identifier for shows its stored English");
            Assert.That(ConnectorSettingDisplay.Description("acme.payroll", "Anything", "Stored text"), Is.EqualTo("Stored text"));
            Assert.That(ConnectorSettingDisplay.Option(ConnectorConstants.FileConnectorIdentifier, "Mode", "Bidirectional"), Is.EqualTo("Bidirectionnel"));
        }
    }

    [Test]
    [SetUICulture("fr")]
    public void AttributeDescription_InFrench_TranslatesACuratedAttribute_AndKeepsTheStoredTextOtherwise()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ConnectorSettingDisplay.AttributeDescription(ConnectorConstants.GraphConnectorIdentifier, "user", "displayName", "stored"),
                Is.EqualTo("Le nom affiché dans les listes d’adresses. Requis pour créer un utilisateur."));
            Assert.That(ConnectorSettingDisplay.AttributeDescription(ConnectorConstants.GraphConnectorIdentifier, "user", "extension_abc_costCentre", "The directory's own text"),
                Is.EqualTo("The directory's own text"), "a directory extension carries the directory's own description");
            Assert.That(ConnectorSettingDisplay.AttributeDescription(ConnectorConstants.LdapConnectorIdentifier, "user", "displayName", "From the schema"),
                Is.EqualTo("From the schema"));
        }
    }

    [Test]
    [SetUICulture("en-GB")]
    public void Label_InEnglish_IsTheStoredName()
    {
        Assert.That(ConnectorSettingDisplay.Label(ConnectorConstants.LdapConnectorIdentifier, "Connection Timeout"), Is.EqualTo("Connection Timeout"));
    }
}
