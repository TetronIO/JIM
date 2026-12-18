// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Utility;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests.Models;

/// <summary>
/// The portal flags a Connected System, Synchronisation Rule or Schedule name another one already has as it is typed
/// (#3271, #3272), by the rule the server applies, and keeps a refusal the server gave on the field until the name changes.
/// </summary>
[TestFixture]
public class NameClashCheckTests
{
    private const string Taken = "'{0}' is already in use.";

    private static NameClashCheck<int> NewCheck(int? excludeId = null) =>
        new([new NamedItem<int>(1, "Nightly Sync"), new NamedItem<int>(2, "Hourly Delta")], Taken, excludeId);

    [TestCase("Nightly Sync")]
    [TestCase("nightly sync")]
    [TestCase("  NIGHTLY SYNC ")]
    public void Validate_TakenNameIgnoringCaseOrSpaces_NamesTheItemThatHasIt(string name)
    {
        Assert.That(NewCheck().Validate(name), Is.EqualTo("'Nightly Sync' is already in use."));
    }

    [TestCase("Nightly Sync (Weekends)")]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public void Validate_FreeOrEmptyName_ReportsNothing(string? name)
    {
        // An empty name is the field's Required check's to report.
        var check = NewCheck();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Validate(name), Is.Null);
            Assert.That(check.IsFree(name), Is.True);
        }
    }

    [TestCase("Nightly Sync")]
    [TestCase("NIGHTLY SYNC")]
    public void Validate_ItemKeepingItsOwnNameOrChangingOnlyItsCase_IsFree(string name)
    {
        Assert.That(NewCheck(excludeId: 1).IsFree(name), Is.True);
    }

    [Test]
    public void Validate_ItemTakingAnotherItemsName_IsFlagged()
    {
        Assert.That(NewCheck(excludeId: 1).Validate("hourly delta"), Is.EqualTo("'Hourly Delta' is already in use."));
    }

    [Test]
    public void ExcludeId_SetAfterTheFormOpens_IsHonoured()
    {
        // The Synchronisation Rule editor learns which rule it is editing after the names are read.
        var check = NewCheck();
        check.ExcludeId = 2;

        Assert.That(check.IsFree("Hourly Delta"), Is.True);
    }

    [Test]
    public void RefusedByServer_NameSavedBySomeoneElseSinceTheFormOpened_ShowsTheRefusalUntilTheNameChanges()
    {
        var check = NewCheck();
        check.RefusedByServer("Weekly Full", "There is already a Schedule named 'WEEKLY FULL'.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Validate("weekly full "), Is.EqualTo("There is already a Schedule named 'WEEKLY FULL'."));
            Assert.That(check.IsFree("Weekly Full"), Is.False);
            Assert.That(check.Validate("Weekly Full (2)"), Is.Null, "a different name clears the refusal");
        }
    }
}
