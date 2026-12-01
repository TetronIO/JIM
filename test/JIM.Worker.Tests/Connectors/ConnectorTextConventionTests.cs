// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// Keeps a Connector's words to an administrator in its message catalogue (#3103): the text of an export failure, a
/// progress narration, and an import error or warning are messages (<c>JimMessage</c>), so they read in the
/// administrator's language and keep their English beside them for the REST API and logs.
/// </summary>
/// <remarks>
/// <para>
/// The sweep covers <c>src/JIM.Connectors</c>, except the Mock Connectors, which are test support. A string literal in
/// one of those places fails it unless a <c>// connector-text: &lt;reason&gt;</c> comment on its line or one of the three
/// above it says why it stays plain English (another system's own words passed through, for instance, belong in a
/// message's argument instead, so the reason should be rare).
/// </para>
/// <para>
/// Every built-in Connector was converted Connector by Connector (SCIM, LDAP, SQL, Microsoft Entra ID, File), under a list
/// of known offences that could only shrink; with the last one converted the list was deleted, so any finding now fails.
/// </para>
/// </remarks>
[TestFixture]
public class ConnectorTextConventionTests
{
    [Test]
    public void Connectors_WriteTheirTextAsMessages()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "JIM.sln")))
            root = root.Parent;
        Assert.That(root, Is.Not.Null, "Could not locate the repository's sources.");

        var connectors = Path.Combine(root!.FullName, "src", "JIM.Connectors");
        var counts = Directory.EnumerateFiles(connectors, "*.cs", SearchOption.AllDirectories)
            .Where(file => !IsExcluded(file))
            .Select(file => (Path: Path.GetRelativePath(root.FullName, file).Replace('\\', '/'), Findings: ConnectorTextScanner.Scan(File.ReadAllText(file))))
            .Where(file => file.Findings.Count > 0)
            .ToDictionary(file => file.Path, file => file.Findings);

        var problems = new List<string>();
        foreach (var (path, findings) in counts)
        {
            problems.Add($"{path}: plain English where a message belongs (write it in the Connector's catalogue, or say why it " +
                         $"stays English with a '// {ConnectorTextScanner.Marker} <reason>' comment):" + Environment.NewLine +
                         string.Join(Environment.NewLine, findings.Select(f => $"  line {f.Line}: {f.Where}")));
        }

        Assert.That(problems, Is.Empty, string.Join(Environment.NewLine, problems));
    }

    [TestCase("return ConnectedSystemExportResult.Failed(\"The service provider said no.\");", 1)]
    [TestCase("return ConnectedSystemExportResult.Failed($\"No type named '{name}'.\", ConnectedSystemExportErrorType.ConfigurationError);", 1)]
    [TestCase("return ConnectedSystemExportResult.Failed(\n    \"First line \" +\n    \"second line.\");", 1)]
    [TestCase("return ConnectedSystemExportResult.Failed(message, Classify(code, \"invalidValue\"));", 0)]
    [TestCase("return ConnectedSystemExportResult.Failed(ScimMessage.Create(nameof(ScimConnectorMessages.NoId)));", 0)]
    [TestCase("await progress.ReportAsync(\"Reading the file...\");", 1)]
    [TestCase("await progress.EnterPhaseAsync(Phases.Fetch, \"Fetching...\");", 1)]
    [TestCase("await progress.EnterPhaseAsync(\"fetch\");", 0)]
    [TestCase("result.WarningMessage = overflow == 1 ? \"One slot\" : $\"{overflow} slots\";", 1)]
    [TestCase("importObject.ErrorMessage = read.Error;", 0)]
    [TestCase("new ConnectedSystemImportObject { ErrorMessage = \"Bad row\", ObjectType = \"user\" }", 1)]
    [TestCase("if (result.ErrorMessage == \"x\") return;", 0)]
    [TestCase("// ConnectedSystemExportResult.Failed(\"commented out\");", 0)]
    [TestCase("var text = \"ConnectedSystemExportResult.Failed(\\\"in a string\\\")\";", 0)]
    [TestCase("// connector-text: the service provider's own words\nreturn ConnectedSystemExportResult.Failed(\"x\");", 0)]
    public void Scan_FindsPlainEnglishOnlyWhereAMessageBelongs(string source, int expected)
    {
        Assert.That(ConnectorTextScanner.Scan(source), Has.Count.EqualTo(expected));
    }

    private static bool IsExcluded(string file)
    {
        var separator = Path.DirectorySeparatorChar;
        return file.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
               || file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
               || file.Contains($"{separator}Mock{separator}", StringComparison.Ordinal);
    }
}
