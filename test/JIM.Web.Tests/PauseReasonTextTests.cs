// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// A pause's reason is the administrator's own text, shown mid-paragraph on the status bar and in the notes about
/// starting work while paused (#1619). It may or may not end its own sentence; the portal must end it exactly once.
/// </summary>
[TestFixture]
public class PauseReasonTextTests
{
    [TestCase("Reworking attribute precedence", "Reworking attribute precedence.")]
    [TestCase("Reworking attribute precedence.", "Reworking attribute precedence.")]
    [TestCase("Is the HR feed safe to change?", "Is the HR feed safe to change?")]
    [TestCase("Do not resume!", "Do not resume!")]
    [TestCase("Waiting on the directory team…", "Waiting on the directory team…")]
    [TestCase("Reworking attribute precedence.  ", "Reworking attribute precedence.")]
    [TestCase("  Reworking attribute precedence ", "Reworking attribute precedence.")]
    public void AsSentence_ClosesTheReasonExactlyOnce(string reason, string expected)
    {
        Assert.That(PauseReasonText.AsSentence(reason), Is.EqualTo(expected));
    }
}
