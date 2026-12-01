// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Connectors.Resources;
using JIM.Connectors.Sql;
using JIM.Models.Localisation;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The SQL Connector's words to an administrator moved into its catalogue (#3103). Each message's English must be
/// exactly the text the Connector wrote before, built here from the same values, so the REST API, logs and integration
/// scenarios read as they did; and it must read in French and German.
/// </summary>
[TestFixture]
public class SqlConnectorMessageTests
{
    private const string Said = "permission denied for table person";

    private static JimMessage Sql(string key, params MessageArgument[] arguments) => SqlText.Of(key, arguments);

    private static JimMessage DeltaImportModeLabel() => Sql(nameof(SqlConnectorMessages.Setting_Delta_Import_Mode_Label));

    private static IEnumerable<TestCaseData> EnglishAsBefore()
    {
        const int page = 1234;

        // Narration. The page number was written without grouping, so it travels as invariant text.
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_FetchingObjects), "Person", page.ToString(CultureInfo.InvariantCulture)),
            $"Fetching Person objects (page {page})...");
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_FetchingChangedObjects), "Person", page.ToString(CultureInfo.InvariantCulture)),
            $"Fetching changed Person objects (page {page})...");
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_QueryingChanges)), "Querying changes...");
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_CountingRows)), "Counting rows...");
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_GatheringMultiValuedAttributes), "Person"), "Gathering multi-valued attributes for Person...");

        // The Delta Import that falls back to a Full Import, with each of its reasons.
        const string fallbackTail =
            ". Every object was read instead, as a Full Import does, and an object JIM holds that the " +
            "Connected System no longer has is marked as deleted, within this Run Profile's deletion limits. Once a run like this has finished " +
            "that check, it records a watermark and the next Delta Import reads only the changes after it.";
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_DeltaFallsBackToFull), Sql(nameof(SqlConnectorMessages.Fallback_NoWatermark))),
            "A Delta Import was requested, but JIM holds no watermark for this Connected System, and a Delta Import reads its changes from one" + fallbackTail);
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_DeltaFallsBackToFull), Sql(nameof(SqlConnectorMessages.Fallback_UnreadableWatermark))),
            "A Delta Import was requested, but the watermark JIM holds for this Connected System cannot be read" + fallbackTail);
        yield return Case(Sql(nameof(SqlConnectorMessages.Import_DeltaFallsBackToFull), Sql(nameof(SqlConnectorMessages.Fallback_ModeChanged), DeltaImportModeLabel())),
            $"A Delta Import was requested, but the {SqlConnectorConstants.SettingDeltaImportMode} has changed since the watermark JIM holds was written, " +
            "and a watermark taken from one mechanism says nothing about another" + fallbackTail);

        yield return Case(Sql(nameof(SqlConnectorMessages.Import_UnmappedChangeType), "CHANGE_TYPE", "X", "Person"),
            "Column 'CHANGE_TYPE' holds 'X', which the change-log configuration for Object Type 'Person' does not account for. " +
            "Add it to 'createValues', 'updateValues' or 'deleteValues'.");

        // Export failures.
        yield return Case(Sql(nameof(SqlConnectorMessages.Export_Abandoned), 30),
            $"The export run was cancelled, and this change was still being written {TimeSpan.FromSeconds(30).TotalSeconds:0} seconds later, so it was abandoned. The next run sends it again.");

        var sqlServer = Sql(nameof(SqlConnectorMessages.Code_SqlServer), "50229");
        var oracle = Sql(nameof(SqlConnectorMessages.Code_Oracle), 1031.ToString("00000", CultureInfo.InvariantCulture));
        var sqlState = Sql(nameof(SqlConnectorMessages.Code_SqlState), "42501");
        yield return Case(sqlServer, "SQL Server error 50229");
        yield return Case(oracle, $"ORA-{1031:00000}");
        yield return Case(sqlState, "SQLSTATE 42501");
        yield return Case(Sql(nameof(SqlConnectorMessages.Export_AccessDenied), sqlState, Said),
            "The database refused the change because the account JIM connects as does not have permission to make it (SQLSTATE 42501). " +
            "Grant the Connected System's account the rights to insert, update or delete rows in the tables this object type " +
            $"writes, or narrow the Attribute Flows to what it may write. The database said: {Said}");
        yield return Case(Sql(nameof(SqlConnectorMessages.Export_Refused), oracle, Said), $"The database refused the change (ORA-01031): {Said}");
    }

    private static TestCaseData Case(JimMessage message, string english) => new TestCaseData(message, english).SetArgDisplayNames(message.Key);

    [TestCaseSource(nameof(EnglishAsBefore))]
    public void Message_English_IsWhatTheConnectorWroteBefore(JimMessage message, string english)
    {
        Assert.That(message.ToEnglish(), Is.EqualTo(english));
    }

    [Test]
    public void Messages_InFrenchAndGerman_ReadInThoseLanguages()
    {
        var french = CultureInfo.GetCultureInfo("fr");
        var german = CultureInfo.GetCultureInfo("de");
        var modeChanged = Sql(nameof(SqlConnectorMessages.Import_DeltaFallsBackToFull), Sql(nameof(SqlConnectorMessages.Fallback_ModeChanged), DeltaImportModeLabel()));
        var refused = Sql(nameof(SqlConnectorMessages.Export_Refused), Sql(nameof(SqlConnectorMessages.Code_SqlServer), "547"), Said);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MessageRenderer.Render(modeChanged, french, french),
                Does.StartWith("Une importation delta a été demandée, mais le paramètre « Mode d’importation delta » a changé"));
            Assert.That(MessageRenderer.Render(modeChanged, german, german),
                Does.StartWith("Es wurde ein Deltaimport angefordert, aber die Einstellung „Deltaimport-Modus“ hat sich geändert"));
            Assert.That(MessageRenderer.Render(refused, french, french),
                Is.EqualTo($"La base de données a refusé le changement (erreur SQL Server 547) : {Said}"));
            Assert.That(MessageRenderer.Render(Sql(nameof(SqlConnectorMessages.Import_CountingRows)), german, german), Is.EqualTo("Zeilen werden gezählt…"));
        }
    }
}
