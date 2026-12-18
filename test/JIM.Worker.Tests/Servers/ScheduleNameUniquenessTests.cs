// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Application.Servers;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Exceptions;
using JIM.Models.Scheduling;
using JIM.Models.Utility;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Schedule names are unique (#3272), compared ignoring case and leading or trailing spaces. The database refused only
/// an exact duplicate, and as an unhandled error; <c>SchedulerServer</c> now refuses every clash before anything is
/// written or recorded, a Schedule never clashes with itself, a clash the database catches after the check is refused
/// the same way, and a built-in Schedule JIM adds takes its name from an administrator's Schedule that holds it.
/// </summary>
[TestFixture]
public class ScheduleNameUniquenessTests
{
    private static readonly Guid NightlyId = Guid.NewGuid();
    private static readonly Guid HourlyId = Guid.NewGuid();

    private Mock<ISchedulingRepository> _scheduling = null!;
    private Mock<IActivityRepository> _activities = null!;
    private JimApplication _jim = null!;
    private List<Schedule> _schedules = null!;
    private List<Activity> _createdActivities = null!;
    private List<Activity> _updatedActivities = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _scheduling = new Mock<ISchedulingRepository>();
        _activities = new Mock<IActivityRepository>();
        _createdActivities = [];
        _updatedActivities = [];
        _schedules =
        [
            new Schedule { Id = NightlyId, Name = "Nightly Sync", Created = DateTime.UtcNow.AddDays(-2) },
            new Schedule { Id = HourlyId, Name = "Hourly Delta", Created = DateTime.UtcNow.AddDays(-1) }
        ];

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.Scheduling).Returns(_scheduling.Object);
        repository.Setup(r => r.Activity).Returns(_activities.Object);
        repository.Setup(r => r.ServiceSettings).Returns(new Mock<IServiceSettingsRepository>().Object);

        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);
        _activities.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _updatedActivities.Add(a))
            .Returns(Task.CompletedTask);

        // The repository reads the live list, so a rename or a create is seen by the next check.
        _scheduling.Setup(r => r.GetScheduleIdsAndNamesAsync())
            .ReturnsAsync(() => _schedules.Select(s => new NamedItem<Guid>(s.Id, s.Name)).ToList());
        _scheduling.Setup(r => r.GetAllSchedulesAsync()).ReturnsAsync(() => _schedules.ToList());
        _scheduling.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => _schedules.FirstOrDefault(s => s.Id == id));
        _scheduling.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s =>
            {
                if (s.Id == Guid.Empty)
                    s.Id = Guid.NewGuid();
                _schedules.Add(s);
            })
            .Returns(Task.CompletedTask);
        _scheduling.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);

        _jim = new JimApplication(repository.Object);
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    private Task CreateAsync(string name) =>
        _jim.Scheduler.CreateScheduleAsync(new Schedule { Name = name }, ActivityInitiatorType.User, Guid.NewGuid(), "Ada Lovelace");

    private Task RenameAsync(Guid id, string name) =>
        _jim.Scheduler.UpdateScheduleAsync(new Schedule { Id = id, Name = name }, ActivityInitiatorType.ApiKey, Guid.NewGuid(), "Provisioning Pipeline");

    [TestCase("Nightly Sync")]
    [TestCase("nightly sync")]
    [TestCase("NIGHTLY SYNC")]
    [TestCase("  Nightly Sync ")]
    public void CreateScheduleAsync_NameTakenIgnoringCaseOrSurroundingSpaces_RefusesAndRecordsNothingAsync(string name)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateAsync(name));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("There is already a Schedule named 'Nightly Sync'."));
            Assert.That(ex.Detail.Key, Is.EqualTo("SchedNameNotUnique"));
            Assert.That(ex.ExistingName, Is.EqualTo("Nightly Sync"), "names the Schedule it clashes with, as that one is stored");
            _scheduling.Verify(r => r.CreateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused Schedule leaves no Activity behind");
        }
    }

    [Test]
    public async Task CreateScheduleAsync_FreeName_CreatesAsync()
    {
        await CreateAsync("Nightly Sync (Weekends)");

        _scheduling.Verify(r => r.CreateScheduleAsync(It.Is<Schedule>(s => s.Name == "Nightly Sync (Weekends)")), Times.Once);
    }

    [Test]
    public void CreateScheduleAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        _scheduling.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback(() => _schedules.Add(new Schedule { Id = Guid.NewGuid(), Name = "WEEKLY FULL" }))
            .ThrowsAsync(new NameNotUniqueException("There is already a Schedule named 'Weekly Full'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateAsync("Weekly Full"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("WEEKLY FULL"), "names the Schedule that won the race");
            Assert.That(ex.InnerException, Is.TypeOf<NameNotUniqueException>());
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
            Assert.That(_createdActivities[0].ErrorMessage, Is.EqualTo(ex.Message));
        }
    }

    [Test]
    public void UpdateScheduleAsync_RenamedToAnotherSchedulesName_IsRefusedAndSavesNothingAsync()
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => RenameAsync(HourlyId, "nightly SYNC"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("Nightly Sync"));
            _scheduling.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused rename leaves no Activity behind");
        }
    }

    [TestCase("Nightly Sync")]
    [TestCase("NIGHTLY SYNC")]
    [TestCase(" nightly sync ")]
    public async Task UpdateScheduleAsync_KeepingItsOwnNameOrChangingOnlyItsCase_SavesAsync(string name)
    {
        await RenameAsync(NightlyId, name);

        _scheduling.Verify(r => r.UpdateScheduleAsync(It.Is<Schedule>(s => s.Id == NightlyId)), Times.Once);
    }

    [Test]
    public void UpdateScheduleAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        _scheduling.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .ThrowsAsync(new NameNotUniqueException("There is already a Schedule named 'Weekly Full'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => RenameAsync(HourlyId, "Weekly Full"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("Weekly Full"), "with the winner gone again, the requested name is the best there is");
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    [Test]
    public void UpdateScheduleAsync_ClashRefusedBySaveThatRecordsTheActivity_RefusesWithoutAnActivityToFailAsync()
    {
        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .ThrowsAsync(new NameNotUniqueException("There is already a Schedule named 'Weekly Full'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => RenameAsync(HourlyId, "Weekly Full"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.RequestedName, Is.EqualTo("Weekly Full"));
            Assert.That(_updatedActivities, Is.Empty, "no recorded Activity is failed");
            _scheduling.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
        }
    }

    [Test]
    public async Task FindScheduleNameClashAsync_ReportsTheClashAsStoredAndNothingForAFreeNameAsync()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _jim.Scheduler.FindScheduleNameClashAsync("hourly delta ", null), Is.EqualTo("Hourly Delta"));
            Assert.That(await _jim.Scheduler.FindScheduleNameClashAsync("Hourly Delta", HourlyId), Is.Null, "a Schedule never clashes with itself");
            Assert.That(await _jim.Scheduler.FindScheduleNameClashAsync("Hourly Full", null), Is.Null);
        }
    }

    #region Built-in Schedules

    [Test]
    public async Task SeedBuiltInSchedulesAsync_AdministratorsScheduleHoldsABuiltInName_RenamesItAndCreatesTheBuiltInScheduleAsync()
    {
        // A later JIM adds a built-in Schedule whose name an administrator already gave one of theirs, in another case,
        // and "(2)" is taken too: theirs becomes "(3)", through the audited update, and the built-in Schedule is created.
        var builtIns = SeedingServer.BuiltInSchedules().ToList();
        var missing = builtIns[1];
        var theirsId = Guid.NewGuid();
        _schedules.Clear();
        _schedules.Add(new Schedule { Id = Guid.NewGuid(), Name = builtIns[0].Name, BuiltIn = true });
        _schedules.Add(new Schedule { Id = theirsId, Name = $" {missing.Name.ToUpperInvariant()}" });
        _schedules.Add(new Schedule { Id = Guid.NewGuid(), Name = $"{missing.Name} (2)" });

        await _jim.Seeding.SeedBuiltInSchedulesAsync();

        var theirs = _schedules.Single(s => s.Id == theirsId);
        var rename = _updatedActivities.Single(a => a.TargetOperationType == ActivityTargetOperationType.Update);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(theirs.Name, Is.EqualTo($"{missing.Name.ToUpperInvariant()} (3)"), "keeps its own spelling, numbered past the names already taken");
            Assert.That(_schedules.Count(s => s.BuiltIn && s.Name == missing.Name), Is.EqualTo(1), "the built-in Schedule is created with its name");
            Assert.That(rename.InitiatedByType, Is.EqualTo(ActivityInitiatorType.System));
            Assert.That(rename.ChangeReason, Is.EqualTo(
                $"Renamed from ' {missing.Name.ToUpperInvariant()}' to '{missing.Name.ToUpperInvariant()} (3)' by JIM, because JIM's built-in schedule '{missing.Name}' needs the name."),
                "the Schedule's change history says who renamed it and why");
        }
    }

    [Test]
    public async Task SeedBuiltInSchedulesAsync_NoScheduleHoldsTheName_RenamesNothingAsync()
    {
        _schedules.Clear();

        await _jim.Seeding.SeedBuiltInSchedulesAsync();

        using (Assert.EnterMultipleScope())
        {
            _scheduling.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
            Assert.That(_schedules.Select(s => s.Name), Is.EquivalentTo(SeedingServer.BuiltInSchedules().Select(s => s.Name)));
        }
    }

    #endregion
}
