// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// A SHA-256 fingerprint is 32 pairs, too long to read on one line, so the portal breaks it into two fixed lines of
/// 16 pairs wherever it shows one: the same place on every screen, so two values can be compared line by line.
/// </summary>
[TestFixture]
public class CertificateDisplayTests
{
    private const string Sha256 = "A3F19C0E5B7D2468E1C93A0F7B25D8146CE90B3A7F12D4E85B60C9A31E7F2D48";

    [Test]
    public void FingerprintLines_Sha256_IsTwoLinesOfSixteenPairsHoldingTheWholeValue()
    {
        var lines = CertificateDisplay.FingerprintLines(Sha256);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines, Has.Count.EqualTo(2));
            Assert.That(lines.Select(PairsIn), Is.All.EqualTo(16));
            Assert.That(string.Concat(lines.Select(Hex)), Is.EqualTo(Sha256));
        }
    }

    [Test]
    public void FingerprintLines_Sha1Thumbprint_IsOneLine()
    {
        var lines = CertificateDisplay.FingerprintLines("7B44E1902CF6A83D5518BE7719A0C4D62F8E3B01");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines, Has.Count.EqualTo(1));
            Assert.That(PairsIn(lines[0]), Is.EqualTo(20));
        }
    }

    [Test]
    public void FingerprintLines_NotKnown_IsOneLineSayingSo()
    {
        Assert.That(CertificateDisplay.FingerprintLines(null), Is.EqualTo(new[] { CertificateDisplay.FormatThumbprint(null) }));
    }

    private static string Hex(string line) => new(line.Where(char.IsAsciiHexDigit).ToArray());

    private static int PairsIn(string line) => Hex(line).Length / 2;
}
