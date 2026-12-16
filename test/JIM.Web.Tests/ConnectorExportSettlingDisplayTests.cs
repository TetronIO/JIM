// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;
using JIM.Models.Staging.DTOs;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// How a Connector's export settling window (#3210) reads with its other capabilities on the Connector's page (#3217):
/// ticked with the window for a Connector that declares one, unticked without it for one that does not, in the viewer's
/// language, and for whichever duration a Connector declares. Also when the statement on a Run Profile Execution Item
/// that an export is awaiting confirmation links to that page.
/// </summary>
[TestFixture]
public class ConnectorExportSettlingDisplayTests
{
    [Test]
    [SetUICulture("en-GB")]
    [SetCulture("en-GB")]
    public void Label_English_WholeMinutes_NamesTheWindow()
    {
        Assert.That(ConnectorExportSettlingDisplay.Label(TimeSpan.FromMinutes(10)),
            Is.EqualTo("Eventually consistent: exports settle within 10 minutes"));
    }

    [Test]
    [SetUICulture("fr")]
    [SetCulture("fr")]
    public void Label_French_WholeMinutes_NamesTheWindow()
    {
        Assert.That(ConnectorExportSettlingDisplay.Label(TimeSpan.FromMinutes(10)),
            Is.EqualTo("Cohérence à terme : les exportations apparaissent dans un délai de 10 minutes"));
    }

    [Test]
    [SetUICulture("de")]
    [SetCulture("de")]
    public void Label_German_WholeMinutes_NamesTheWindow()
    {
        Assert.That(ConnectorExportSettlingDisplay.Label(TimeSpan.FromMinutes(10)),
            Is.EqualTo("Letztendlich konsistent: Exporte brauchen bis zu 10 Minuten"));
    }

    [Test]
    [SetUICulture("en-GB")]
    [SetCulture("en-GB")]
    public void Label_English_NoWindow_SaysOnlyWhatTheCapabilityIs()
    {
        Assert.That(ConnectorExportSettlingDisplay.Label(null), Is.EqualTo("Eventually consistent"));
    }

    [Test]
    [SetUICulture("fr")]
    [SetCulture("fr")]
    public void Label_French_NoWindow_SaysOnlyWhatTheCapabilityIs()
    {
        Assert.That(ConnectorExportSettlingDisplay.Label(null), Is.EqualTo("Cohérence à terme"));
    }

    [Test]
    [SetUICulture("de")]
    [SetCulture("de")]
    public void Label_German_NoWindow_SaysOnlyWhatTheCapabilityIs()
    {
        Assert.That(ConnectorExportSettlingDisplay.Label(null), Is.EqualTo("Letztendlich konsistent"));
    }

    /// <summary>
    /// Ten minutes is what the one Connector that declares a window declares. Another Connector may declare seconds or
    /// hours, or a duration that is not a whole number of one unit, and each has to read as a duration and not as a clock.
    /// </summary>
    [TestCase(1, "1 second")]
    [TestCase(45, "45 seconds")]
    [TestCase(60, "1 minute")]
    [TestCase(90, "1 minute, 30 seconds")]
    [TestCase(600, "10 minutes")]
    [TestCase(3600, "1 hour")]
    [TestCase(2 * 3600, "2 hours")]
    [TestCase(90 * 60, "1 hour, 30 minutes")]
    [TestCase(24 * 3600, "1 day")]
    [SetUICulture("en-GB")]
    [SetCulture("en-GB")]
    public void Duration_English_ReadsAsADuration(int seconds, string expected)
    {
        Assert.That(ConnectorExportSettlingDisplay.Duration(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));
    }

    [TestCase(45, "45 secondes")]
    [TestCase(60, "1 minute")]
    [TestCase(90, "1 minute, 30 secondes")]
    [TestCase(600, "10 minutes")]
    [TestCase(3600, "1 heure")]
    [TestCase(2 * 3600, "2 heures")]
    [SetUICulture("fr")]
    [SetCulture("fr")]
    public void Duration_French_ReadsAsADuration(int seconds, string expected)
    {
        Assert.That(ConnectorExportSettlingDisplay.Duration(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));
    }

    [TestCase(45, "45 Sekunden")]
    [TestCase(60, "1 Minute")]
    [TestCase(90, "1 Minute, 30 Sekunden")]
    [TestCase(600, "10 Minuten")]
    [TestCase(3600, "1 Stunde")]
    [TestCase(2 * 3600, "2 Stunden")]
    [TestCase(2 * 24 * 3600, "2 Tage")]
    [SetUICulture("de")]
    [SetCulture("de")]
    public void Duration_German_ReadsAsADuration(int seconds, string expected)
    {
        Assert.That(ConnectorExportSettlingDisplay.Duration(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));
    }

    /// <summary>
    /// The words follow the language the portal is shown in, not the viewer's number and date formats, as every other
    /// piece of portal text does.
    /// </summary>
    [Test]
    [SetUICulture("de")]
    [SetCulture("en-GB")]
    public void Duration_FollowsThePortalLanguage_NotTheFormattingCulture()
    {
        Assert.That(ConnectorExportSettlingDisplay.Duration(TimeSpan.FromMinutes(10)), Is.EqualTo("10 Minuten"));
    }

    [TestCase(600, true)]
    [TestCase(1, true)]
    [TestCase(0, false)]
    [TestCase(-600, false)]
    public void IsDeclared_OnlyAPositiveWindowCounts(int seconds, bool expected)
    {
        Assert.That(ConnectorExportSettlingDisplay.IsDeclared(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));
    }

    [Test]
    public void IsDeclared_NoWindow_IsFalse()
    {
        Assert.That(ConnectorExportSettlingDisplay.IsDeclared(null), Is.False);
    }

    [Test]
    [SetUICulture("en-GB")]
    [SetCulture("en-GB")]
    public void Label_ZeroWindow_ReadsAsNone()
    {
        Assert.That(ConnectorExportSettlingDisplay.Label(TimeSpan.Zero), Is.EqualTo("Eventually consistent"));
    }

    // -- From the statement on a Run Profile Execution Item to the Connector's page ----------------------------------

    private static readonly ConnectedSystemHeader EntraId = new() { Id = 4, Name = "Entra ID", ConnectorId = 6, ConnectorName = "JIM Microsoft Entra ID Connector" };

    private static JimMessage HeldChange() =>
        ActivityMessage.Create(nameof(ActivityMessages.ExportAwaitingConfirmation), ActivityMessage.Plain(1), "displayName");

    private static JimMessage HeldCreate() =>
        ActivityMessage.Create(nameof(ActivityMessages.ExportedCreateAwaitingConfirmation));

    private static JimMessage HeldCreateNotReturned() =>
        ActivityMessage.Create(nameof(ActivityMessages.ExportedCreateNotReturnedAwaitingConfirmation));

    [Test]
    public void ConnectorPageFor_AHeldChange_ForAnAdministrator_IsTheConnectorsPage()
    {
        Assert.That(ConnectorExportSettlingDisplay.ConnectorPageFor(HeldChange(), EntraId, isAdministrator: true),
            Is.EqualTo("/admin/connected-systems/connectors/6"));
    }

    [Test]
    public void ConnectorPageFor_AHeldCreate_ForAnAdministrator_IsTheConnectorsPage()
    {
        Assert.That(ConnectorExportSettlingDisplay.ConnectorPageFor(HeldCreate(), EntraId, isAdministrator: true),
            Is.EqualTo("/admin/connected-systems/connectors/6"));
    }

    [Test]
    public void ConnectorPageFor_AHeldCreateTheImportDidNotReturn_ForAnAdministrator_IsTheConnectorsPage()
    {
        Assert.That(ConnectorExportSettlingDisplay.ConnectorPageFor(HeldCreateNotReturned(), EntraId, isAdministrator: true),
            Is.EqualTo("/admin/connected-systems/connectors/6"));
    }

    [Test]
    public void ConnectorPageFor_SomeoneWhoCannotOpenTheConnectorsPage_IsNoLink()
    {
        // The Connector's page is for administrators; a link there for anyone else would lead to a refusal.
        Assert.That(ConnectorExportSettlingDisplay.ConnectorPageFor(HeldChange(), EntraId, isAdministrator: false), Is.Null);
    }

    [Test]
    public void ConnectorPageFor_AStatementAboutSomethingElse_IsNoLink()
    {
        var other = ActivityMessage.Create(nameof(ActivityMessages.AllItemsFailed));

        Assert.That(ConnectorExportSettlingDisplay.ConnectorPageFor(other, EntraId, isAdministrator: true), Is.Null);
    }

    [Test]
    public void ConnectorPageFor_NoStatement_IsNoLink()
    {
        Assert.That(ConnectorExportSettlingDisplay.ConnectorPageFor(null, EntraId, isAdministrator: true), Is.Null);
    }

    [Test]
    public void ConnectorPageFor_AConnectedSystemThatIsGone_IsNoLink()
    {
        Assert.That(ConnectorExportSettlingDisplay.ConnectorPageFor(HeldChange(), null, isAdministrator: true), Is.Null);
    }
}
