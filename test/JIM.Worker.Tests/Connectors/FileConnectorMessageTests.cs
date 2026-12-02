// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Connectors.File;
using JIM.Connectors.Resources;
using JIM.Models.Localisation;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The File Connector's words to an administrator moved into its catalogue (#3103). Each message's English must be
/// exactly the text the Connector wrote before, built here from the same values, so the REST API, logs and integration
/// scenarios read as they did; and it must read in French and German.
/// </summary>
[TestFixture]
public class FileConnectorMessageTests
{
    private const string File = "people.csv";

    private static JimMessage Message(string key, params MessageArgument[] arguments) => FileText.Of(key, arguments);

    private static IEnumerable<TestCaseData> EnglishAsBefore()
    {
        const int changes = 1234;
        const int rows = 56789;

        yield return Case(Message(nameof(FileConnectorMessages.Export_Merging), changes), $"Merging {changes:N0} changes into file...");
        yield return Case(Message(nameof(FileConnectorMessages.Export_Writing), rows), $"Writing {rows:N0} rows to output file...");
        yield return Case(Message(nameof(FileConnectorMessages.Export_NoExternalIdAttribute)), "No External ID attribute configured for this Connected System.");
        yield return Case(Message(nameof(FileConnectorMessages.Export_NoAttributes)), "No attributes found in Pending Exports.");
        yield return Case(Message(nameof(FileConnectorMessages.Export_ProcessingError), "Boom."), "Error processing export: Boom.");
        yield return Case(Message(nameof(FileConnectorMessages.Export_CreateWithoutExternalIdValue), "employeeId"),
            "Create export has no value for External ID attribute 'employeeId'.");
        yield return Case(Message(nameof(FileConnectorMessages.Export_UpdateWithoutExternalId)), "Update export has no External ID value.");
        yield return Case(Message(nameof(FileConnectorMessages.Export_DeleteWithoutExternalId)), "Delete export has no External ID value.");
        yield return Case(Message(nameof(FileConnectorMessages.Export_UnsupportedChangeType), "Disable"), "Unsupported change type: Disable");

        yield return Case(Message(nameof(FileConnectorMessages.File_NoExternalIdColumn), File, "employeeId"),
            $"The file '{File}' has rows but no 'employeeId' column, so JIM cannot tell which row " +
            "belongs to which object, and rewriting it would lose them. Add the column, or move the file aside so JIM " +
            "starts a new one, then run the export again.");
        yield return Case(Message(nameof(FileConnectorMessages.File_DuplicateExternalId), File, "E1", 12, 3456),
            $"The file '{File}' has more than one row for External ID 'E1' (rows {12:N0} and " +
            $"{3456:N0}), so JIM cannot tell which one to update. Remove the duplicate row, then run the export again.");
        yield return Case(Message(nameof(FileConnectorMessages.File_Unreadable), File, "The file is locked"),
            $"The file '{File}' could not be read (The file is locked), so JIM cannot rewrite it without losing " +
            "the rows it holds. Correct or move the file, then run the export again.");
        yield return Case(Message(nameof(FileConnectorMessages.Value_ContainsDelimiter), "proxyAddresses", FileText.MultiValueDelimiterSetting(), "|"),
            "A value of the multi-valued attribute 'proxyAddresses' contains the Multi-Value Delimiter (|), " +
            "so the file would read it back as more than one value. Choose a Multi-Value Delimiter that no value contains.");
        yield return Case(Message(nameof(FileConnectorMessages.Header_RepeatedColumn), File, "'mail', 'phone'", FileText.MultiValueDelimiterSetting(), "|"),
            $"The file '{File}' repeats the column 'mail', 'phone'. Each attribute has one column: hold " +
            "several values in it, separated by the Multi-Value Delimiter (|), and mark the attribute " +
            "multi-valued on the Connected System's Schema tab.");
        yield return Case(Message(nameof(FileConnectorMessages.Header_CaseOnlyColumns), File, "'Mail', 'mail'"),
            $"The file '{File}' has columns whose names differ only in case ('Mail', 'mail'). " +
            "Columns are matched to attributes ignoring case, so JIM cannot tell which to read. Rename or remove one of each.");
        yield return Case(Message(nameof(FileConnectorMessages.Import_ObjectTypeNotMatched), "Device"),
            "GetFullImportObjects: Couldn't match object type 'Device' to the one(s) selected in the schema.");
    }

    private static TestCaseData Case(JimMessage message, string english) => new TestCaseData(message, english).SetArgDisplayNames(message.Key);

    [TestCaseSource(nameof(EnglishAsBefore))]
    public void Message_English_IsWhatTheConnectorWroteBefore(JimMessage message, string english)
    {
        Assert.That(message.ToEnglish(), Is.EqualTo(english));
    }

    [Test]
    public void FindProblem_RepeatedColumn_ReadsAsItDidBefore()
    {
        // Schema discovery and import still throw with the English, so the string form must not have moved either.
        var problem = FileConnectorHeader.FindProblem(["mail", "mail"], File, "|");

        Assert.That(problem, Is.EqualTo(
            $"The file '{File}' repeats the column 'mail'. Each attribute has one column: hold several values in it, separated by the " +
            "Multi-Value Delimiter (|), and mark the attribute multi-valued on the Connected System's Schema tab."));
    }

    [Test]
    public void Messages_InFrenchAndGerman_ReadInThoseLanguages()
    {
        var french = CultureInfo.GetCultureInfo("fr");
        var german = CultureInfo.GetCultureInfo("de");
        var delimiter = Message(nameof(FileConnectorMessages.Value_ContainsDelimiter), "proxyAddresses", FileText.MultiValueDelimiterSetting(), "|");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MessageRenderer.Render(delimiter, french, french), Does.Contain("contient le « Délimiteur de valeurs multiples » (|)"));
            Assert.That(MessageRenderer.Render(delimiter, german, german), Does.Contain("enthält das „Trennzeichen für mehrere Werte“ (|)"));
            Assert.That(MessageRenderer.Render(Message(nameof(FileConnectorMessages.Export_UpdateWithoutExternalId)), french, french),
                Is.EqualTo("L’exportation de mise à jour n’a aucune valeur d’ID externe."));
        }
    }
}
