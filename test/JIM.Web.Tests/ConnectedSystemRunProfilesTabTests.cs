// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Claims;
using System.Threading.Tasks;
using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Web.Pages.Admin.Components;
using JIM.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Extensions;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The Run Profiles tab: its Preview action (#1530), and the "Allow Object Type Changes" setting (#2049).
/// <para>
/// The Preview action is offered on Full Synchronisation Run Profiles only: the preview walks the whole population as
/// a Full Synchronisation does, so it says nothing true about an import, an export or a Delta Synchronisation, which
/// process other things.
/// </para>
/// <para>
/// "Allow Object Type Changes" is offered on a Full Import only, and only where the Connector vouches that an External
/// ID names one object across every Object Type: anywhere else the import cannot tell an Object Type change from two
/// objects sharing a value, so the setting would do nothing. A Run Profile that already allows the change is the one
/// exception, because a value that changes what a run does must never be hidden from the person editing it.
/// </para>
/// </summary>
[TestFixture]
public class ConnectedSystemRunProfilesTabTests : JimComponentTestContext
{
    private const string PreviewMarker = "jim-run-profile-preview";
    private const string CreateButtonMarker = "jim-run-profile-create";
    private const string CreateSubmitMarker = "jim-run-profile-create-submit";
    private const string EditButtonMarker = "jim-run-profile-edit";
    private const string EditSubmitMarker = "jim-run-profile-edit-submit";
    private const string AllowObjectTypeChangesMarker = "jim-allow-object-type-changes";
    private const string NoEffectNoteMarker = "jim-allow-object-type-changes-no-effect";
    private const string AllowObjectTypeChangesChipMarker = "jim-run-profile-allows-object-type-changes";

    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepo = null!;
    private ConnectedSystem? _serverConnectedSystem;

    protected override void ConfigureAdditionalServices()
    {
        var mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepo = new Mock<IConnectedSystemRepository>();
        var mockMetaverseRepo = new Mock<IMetaverseRepository>();
        mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepo.Object);
        mockRepository.Setup(r => r.Activity).Returns(new Mock<IActivityRepository>().Object);
        mockRepository.Setup(r => r.Metaverse).Returns(mockMetaverseRepo.Object);

        // The server re-reads the Connected System to check the Run Profile is valid for its Connector; it gets the
        // same system the tab was rendered with.
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemCoreAsync(It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync(() => _serverConnectedSystem);

        var administratorId = Guid.NewGuid();
        AddAuthorization().SetAuthorized("Ada Lovelace").SetClaims(new Claim(Constants.BuiltInClaims.MetaverseObjectId, administratorId.ToString()));
        mockMetaverseRepo.Setup(r => r.GetMetaverseObjectAsync(administratorId))
            .ReturnsAsync(new MetaverseObject { Id = administratorId, CachedDisplayName = "Ada Lovelace" });

        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(mockRepository.Object));
        Services.AddSingleton<IUserPreferenceService>(new Mock<IUserPreferenceService>().Object);
    }

    [TearDown]
    public void TearDown()
    {
        _serverConnectedSystem = null;
    }

    [Test]
    public async Task RunProfilesTab_PreviewAction_IsOfferedOnFullSynchronisationRunProfilesOnlyAsync()
    {
        ConnectedSystemRunProfile? requested = null;

        var cut = Render<ConnectedSystemRunProfilesTab>(p => p
            .Add(x => x.ConnectedSystem, System())
            .Add(x => x.OnPreviewRequested, profile => requested = profile));
        cut.WaitForState(() => cut.Markup.Contains("Delta Synchronisation"), TimeSpan.FromSeconds(2));

        var previews = cut.FindAll($"[data-testid='{PreviewMarker}']");
        Assert.That(previews, Has.Count.EqualTo(1), "one Full Synchronisation Run Profile among four");
        await previews[0].ClickAsync();
        Assert.That(requested?.RunType, Is.EqualTo(ConnectedSystemRunType.FullSynchronisation));
    }

    // ─── Allow Object Type Changes: when it is offered ───

    [Test]
    public async Task CreateDialog_FullImportWhereTheConnectorVouchesForExternalIds_OffersAllowObjectTypeChangesAsync()
    {
        var (provider, _) = await OpenCreateDialogAsync(DirectorySystem());

        ChooseRunType(provider, ConnectedSystemRunType.FullImport);

        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindAllowObjectTypeChanges(provider)!.Instance.GetState(x => x.Value), Is.False, "off unless the administrator turns it on");
            Assert.That(FindByMarker(provider, NoEffectNoteMarker), Is.Null, "the setting takes effect here");
        }
    }

    [Test]
    public async Task CreateDialog_FullImportWhereTheConnectorDoesNotVouchForExternalIds_DoesNotOfferAllowObjectTypeChangesAsync()
    {
        var (provider, _) = await OpenCreateDialogAsync(TableSystem());

        ChooseRunType(provider, ConnectedSystemRunType.FullImport);

        // The Full Import block is on screen (its Verification Mode checkbox has rendered), so the setting's
        // absence is a decision rather than a render that has not happened yet.
        provider.WaitForAssertion(() => Assert.That(provider.FindComponents<MudCheckBox<bool>>(), Is.Not.Empty));
        Assert.That(FindAllowObjectTypeChanges(provider), Is.Null);
    }

    [TestCase(ConnectedSystemRunType.DeltaImport)]
    [TestCase(ConnectedSystemRunType.Export)]
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    public async Task CreateDialog_RunTypeChangedAwayFromFullImport_WithdrawsAllowObjectTypeChangesAsync(ConnectedSystemRunType runType)
    {
        var (provider, _) = await OpenCreateDialogAsync(DirectorySystem());
        ChooseRunType(provider, ConnectedSystemRunType.FullImport);
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));

        ChooseRunType(provider, runType);

        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Null));
    }

    [Test]
    public async Task EditDialog_FullImportWhereTheConnectorVouchesForExternalIds_OffersAllowObjectTypeChangesAsync()
    {
        var provider = await OpenEditDialogAsync(DirectorySystem(FullImport(allowObjectTypeChanges: false)));

        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));
        Assert.That(FindAllowObjectTypeChanges(provider)!.Instance.GetState(x => x.Value), Is.False);
    }

    [Test]
    public async Task EditDialog_FullImportWhereTheConnectorDoesNotVouchForExternalIds_DoesNotOfferAllowObjectTypeChangesAsync()
    {
        var provider = await OpenEditDialogAsync(TableSystem(FullImport(allowObjectTypeChanges: false)));

        provider.WaitForAssertion(() => Assert.That(provider.FindComponents<MudCheckBox<bool>>(), Is.Not.Empty));
        Assert.That(FindAllowObjectTypeChanges(provider), Is.Null);
    }

    [Test]
    public async Task EditDialog_RunProfileAlreadyAllowingObjectTypeChanges_ShowsTheSettingWhereTheConnectorDoesNotVouchAsync()
    {
        // Set through the API on a Connector that cannot honour it: it has no effect, but hiding it would leave the
        // administrator unable to see, or clear, a value the Run Profile holds.
        var provider = await OpenEditDialogAsync(TableSystem(FullImport(allowObjectTypeChanges: true)));

        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindAllowObjectTypeChanges(provider)!.Instance.GetState(x => x.Value), Is.True);
            Assert.That(FindByMarker(provider, NoEffectNoteMarker), Is.Not.Null, "says the setting does nothing on this Connector");
        }
    }

    [Test]
    public async Task EditDialog_SettingClearedWhereTheConnectorDoesNotVouch_StaysOnScreenUntilSavedAsync()
    {
        var provider = await OpenEditDialogAsync(TableSystem(FullImport(allowObjectTypeChanges: true)));
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));

        SetAllowObjectTypeChanges(provider, false);

        // Visibility follows the saved value, not the box being edited, so unticking it does not make it vanish.
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider)!.Instance.GetState(x => x.Value), Is.False));
    }

    // ─── Allow Object Type Changes: what is saved ───

    [Test]
    public async Task CreateDialog_FullImportWithTheSettingTicked_SavesItOnAsync()
    {
        var system = DirectorySystem();
        var (provider, _) = await OpenCreateDialogAsync(system);
        ChooseRunType(provider, ConnectedSystemRunType.FullImport);
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));
        SetAllowObjectTypeChanges(provider, true);

        Submit(provider, CreateSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.RunType == ConnectedSystemRunType.FullImport && rp.AllowObjectTypeChanges)), Times.Once);
    }

    [Test]
    public async Task CreateDialog_SettingTickedThenRunTypeChangedAwayFromFullImport_SavesItOffAsync()
    {
        // The box disappears with the Full Import block, but the value it held must not travel with the Run Profile:
        // the setting means nothing outside a Full Import, and the server refuses it there.
        var system = DirectorySystem();
        var (provider, _) = await OpenCreateDialogAsync(system);
        ChooseRunType(provider, ConnectedSystemRunType.FullImport);
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));
        SetAllowObjectTypeChanges(provider, true);
        ChooseRunType(provider, ConnectedSystemRunType.DeltaImport);
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Null));

        Submit(provider, CreateSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.RunType == ConnectedSystemRunType.DeltaImport && !rp.AllowObjectTypeChanges)), Times.Once);
    }

    [Test]
    public async Task EditDialog_SettingTicked_SavesItOnAsync()
    {
        var runProfile = FullImport(allowObjectTypeChanges: false);
        var provider = await OpenEditDialogAsync(DirectorySystem(runProfile));
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));
        SetAllowObjectTypeChanges(provider, true);

        Submit(provider, EditSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.Id == runProfile.Id && rp.AllowObjectTypeChanges)), Times.Once);
    }

    [Test]
    public async Task EditDialog_SettingCleared_SavesItOffAsync()
    {
        var runProfile = FullImport(allowObjectTypeChanges: true);
        var provider = await OpenEditDialogAsync(DirectorySystem(runProfile));
        provider.WaitForAssertion(() => Assert.That(FindAllowObjectTypeChanges(provider), Is.Not.Null));
        SetAllowObjectTypeChanges(provider, false);

        Submit(provider, EditSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.Id == runProfile.Id && !rp.AllowObjectTypeChanges)), Times.Once);
    }

    [Test]
    public async Task EditDialog_NonFullImportRunProfileHoldingTheSetting_SavesItOffAsync()
    {
        // No valid path leaves a Delta Import holding the setting, but a save from the portal must never send it on
        // one: the server would refuse the whole update, leaving the Run Profile impossible to edit.
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = 11, Name = "Delta Import", RunType = ConnectedSystemRunType.DeltaImport, ConnectedSystemId = 9, AllowObjectTypeChanges = true
        };
        var provider = await OpenEditDialogAsync(DirectorySystem(runProfile));
        provider.WaitForAssertion(() => Assert.That(FindByMarker(provider, EditSubmitMarker), Is.Not.Null));

        Submit(provider, EditSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.Id == runProfile.Id && !rp.AllowObjectTypeChanges)), Times.Once);
    }

    // ─── Allow Object Type Changes: the grid ───

    [Test]
    public void Grid_RunProfileAllowingObjectTypeChanges_IsMarked()
    {
        var allowing = FullImport(allowObjectTypeChanges: true);
        var refusing = new ConnectedSystemRunProfile { Id = 12, Name = "Full Import (refuse)", RunType = ConnectedSystemRunType.FullImport, ConnectedSystemId = 9 };

        var cut = Render<ConnectedSystemRunProfilesTab>(p => p.Add(x => x.ConnectedSystem, DirectorySystem(allowing, refusing)));
        cut.WaitForAssertion(() => Assert.That(cut.FindAll($"[data-testid='{EditButtonMarker}']"), Has.Count.EqualTo(2)));

        var marked = cut.FindComponents<MudChip<string>>().Where(c => HasMarker(c.Instance.UserAttributes, AllowObjectTypeChangesChipMarker)).ToList();
        Assert.That(marked, Has.Count.EqualTo(1), "only the Run Profile that allows Object Type changes is marked");
    }

    // ─── Enabled state (#2740) ───

    private const string DisabledChipMarker = "jim-run-profile-disabled";
    private const string EnabledSwitchMarker = "jim-run-profile-enabled";
    private const string ScopeChoiceMarker = "jim-run-profile-scope-choice";

    [Test]
    public void Grid_DisabledRunProfile_IsMarkedDisabled()
    {
        var disabled = new ConnectedSystemRunProfile
        {
            Id = 13, Name = "Full Import (Glitterband)", RunType = ConnectedSystemRunType.FullImport, ConnectedSystemId = 9,
            Enabled = false, DisabledReason = ConnectedSystemRunProfileDisabledReason.Manual
        };

        var cut = Render<ConnectedSystemRunProfilesTab>(p => p.Add(x => x.ConnectedSystem, DirectorySystem(FullImport(allowObjectTypeChanges: false), disabled)));
        cut.WaitForAssertion(() => Assert.That(cut.FindAll($"[data-testid='{EditButtonMarker}']"), Has.Count.EqualTo(2)));

        var marked = cut.FindComponents<MudChip<string>>().Where(c => HasMarker(c.Instance.UserAttributes, DisabledChipMarker)).ToList();
        Assert.That(marked, Has.Count.EqualTo(1), "only the disabled Run Profile is marked");
    }

    [Test]
    public async Task EditDialog_EnabledSwitchedOff_SavesItDisabledAsync()
    {
        var runProfile = FullImport(allowObjectTypeChanges: false);
        var provider = await OpenEditDialogAsync(DirectorySystem(runProfile));

        SetEnabled(provider, false);
        Submit(provider, EditSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.Id == runProfile.Id && !rp.Enabled && rp.DisabledReason == ConnectedSystemRunProfileDisabledReason.Manual)), Times.Once);
    }

    [Test]
    public async Task EditDialog_EnablingOneARemovedPartitionDisabled_AsksWhatItReadsAsync()
    {
        var provider = await OpenEditDialogAsync(PartitionedSystem(RemovedPartitionsRunProfile()));
        Assert.That(FindByMarker(provider, ScopeChoiceMarker), Is.Null, "nothing to choose while it stays disabled");

        SetEnabled(provider, true);

        provider.WaitForAssertion(() => Assert.That(FindScopeChoice(provider), Is.Not.Null));
        Assert.That(FindScopeChoice(provider)!.Instance.Required, Is.True,
            "enabling it must say what it reads: an empty Partition would quietly read every selected partition");
    }

    [Test]
    public async Task EditDialog_EnablingOneARemovedPartitionDisabledForAllSelectedPartitions_SavesItEnabledAsync()
    {
        var runProfile = RemovedPartitionsRunProfile();
        StoreAsDisabledByARemovedPartition(runProfile.Id);
        var provider = await OpenEditDialogAsync(PartitionedSystem(runProfile));
        SetEnabled(provider, true);
        provider.WaitForAssertion(() => Assert.That(FindScopeChoice(provider), Is.Not.Null));

        ChooseScope(provider, "all");
        Submit(provider, EditSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.Id == runProfile.Id && rp.Enabled && rp.Partition == null && rp.DisabledReason == null)), Times.Once);
    }

    [Test]
    public async Task EditDialog_EnablingOneARemovedPartitionDisabledForAPartition_SavesItTargetingThatPartitionAsync()
    {
        var runProfile = RemovedPartitionsRunProfile();
        StoreAsDisabledByARemovedPartition(runProfile.Id);
        var provider = await OpenEditDialogAsync(PartitionedSystem(runProfile));
        SetEnabled(provider, true);
        provider.WaitForAssertion(() => Assert.That(FindScopeChoice(provider), Is.Not.Null));

        ChooseScope(provider, "21");
        Submit(provider, EditSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.Id == runProfile.Id && rp.Enabled && rp.Partition != null && rp.Partition.Id == 21)), Times.Once);
    }

    [Test]
    public async Task EditDialog_EnablingOneARemovedPartitionDisabledWithNoScope_SavesNothingAsync()
    {
        // The form gates the button on the choice; this proves the server refuses even if something gets past it.
        var runProfile = RemovedPartitionsRunProfile();
        StoreAsDisabledByARemovedPartition(runProfile.Id);
        var provider = await OpenEditDialogAsync(PartitionedSystem(runProfile));
        SetEnabled(provider, true);
        provider.WaitForAssertion(() => Assert.That(FindScopeChoice(provider), Is.Not.Null));

        Submit(provider, EditSubmitMarker);

        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    // ─── Unique names (#3269) ───

    private const string CreateNameMarker = "jim-run-profile-create-name";
    private const string EditNameMarker = "jim-run-profile-edit-name";

    [TestCase("Full Import")]
    [TestCase("full import")]
    [TestCase(" FULL IMPORT ")]
    public async Task CreateDialog_NameAnotherRunProfileHas_FlagsItAgainstTheNameFieldAsync(string name)
    {
        var (provider, _) = await OpenCreateDialogAsync(DirectorySystem(FullImport(allowObjectTypeChanges: false)));

        TypeName(provider, CreateNameMarker, name);

        provider.WaitForAssertion(() => Assert.That(NameErrors(provider, CreateNameMarker), Has.Some.Contains("'Full Import'")));
    }

    [Test]
    public async Task CreateDialog_FreeName_IsNotFlaggedAsync()
    {
        var (provider, _) = await OpenCreateDialogAsync(DirectorySystem(FullImport(allowObjectTypeChanges: false)));

        TypeName(provider, CreateNameMarker, "Full Import (Glitterband)");

        provider.WaitForAssertion(() => Assert.That(NameErrors(provider, CreateNameMarker), Is.Empty));
    }

    [Test]
    public async Task CreateDialog_NameTheServerRefuses_ShowsTheRefusalAgainstTheNameFieldAndStaysOpenAsync()
    {
        // Saved by someone else since the page loaded: the in-memory check cannot see it, the server can.
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfileNamesAsync(9))
            .ReturnsAsync(new List<JIM.Models.Staging.DTOs.ConnectedSystemRunProfileName> { new(30, "Schema Refresh") });
        var (provider, _) = await OpenCreateDialogAsync(DirectorySystem());
        TypeName(provider, CreateNameMarker, "schema refresh");
        ChooseRunType(provider, ConnectedSystemRunType.FullImport);

        Submit(provider, CreateSubmitMarker);

        provider.WaitForAssertion(() => Assert.That(NameErrors(provider, CreateNameMarker), Has.Some.Contains("'Schema Refresh'")));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindByMarker(provider, CreateSubmitMarker), Is.Not.Null, "the dialog stays open so another name can be chosen");
            _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
        }
    }

    [TestCase("Schema Refresh")]
    [TestCase("SCHEMA REFRESH")]
    public async Task EditDialog_RenamedToAnotherRunProfilesName_FlagsItAgainstTheNameFieldAsync(string name)
    {
        // The grid sorts by name, so the dialog opens on "Full Import", the first row.
        var schemaRefresh = new ConnectedSystemRunProfile { Id = 11, Name = "Schema Refresh", RunType = ConnectedSystemRunType.FullImport, ConnectedSystemId = 9 };
        var provider = await OpenEditDialogAsync(DirectorySystem(FullImport(allowObjectTypeChanges: false), schemaRefresh));

        TypeName(provider, EditNameMarker, name);

        provider.WaitForAssertion(() => Assert.That(NameErrors(provider, EditNameMarker), Has.Some.Contains("'Schema Refresh'")));
    }

    [TestCase("Full Import")]
    [TestCase("FULL IMPORT")]
    public async Task EditDialog_KeepingItsOwnNameOrChangingOnlyItsCase_IsNotFlaggedAsync(string name)
    {
        var provider = await OpenEditDialogAsync(DirectorySystem(FullImport(allowObjectTypeChanges: false)));

        TypeName(provider, EditNameMarker, name);

        provider.WaitForAssertion(() => Assert.That(NameErrors(provider, EditNameMarker), Is.Empty));
    }

    [Test]
    public async Task EditDialog_RenameTheServerRefuses_KeepsTheSavedNameInTheGridAndShowsTheRefusalAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfileNamesAsync(9))
            .ReturnsAsync(new List<JIM.Models.Staging.DTOs.ConnectedSystemRunProfileName> { new(10, "Full Import"), new(30, "Schema Refresh") });
        var runProfile = FullImport(allowObjectTypeChanges: false);
        var provider = await OpenEditDialogAsync(DirectorySystem(runProfile));
        TypeName(provider, EditNameMarker, "Schema Refresh");

        Submit(provider, EditSubmitMarker);

        provider.WaitForAssertion(() => Assert.That(NameErrors(provider, EditNameMarker), Has.Some.Contains("'Schema Refresh'")));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runProfile.Name, Is.EqualTo("Full Import"), "the grid must not show a name that was never saved");
            _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
        }
    }

    private static IRenderedComponent<MudTextField<string>> FindNameField(IRenderedComponent<MudDialogProvider> provider, string marker) =>
        provider.FindComponents<MudTextField<string>>().Single(c => HasMarker(c.Instance.UserAttributes, marker));

    private static void TypeName(IRenderedComponent<MudDialogProvider> provider, string marker, string name) =>
        FindNameField(provider, marker).Find("input").Input(name);

    private static IReadOnlyList<string> NameErrors(IRenderedComponent<MudDialogProvider> provider, string marker) =>
        FindNameField(provider, marker).Instance.ValidationErrors.ToList();

    private static ConnectedSystemRunProfile RemovedPartitionsRunProfile() => new()
    {
        Id = 14, Name = "Full Import (Glitterband)", RunType = ConnectedSystemRunType.FullImport, ConnectedSystemId = 9,
        Enabled = false, DisabledReason = ConnectedSystemRunProfileDisabledReason.PartitionRemoved, DisabledPartitionName = "dc=glitterband,dc=local"
    };

    private void StoreAsDisabledByARemovedPartition(int runProfileId) =>
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfileEnabledStateAsync(runProfileId))
            .ReturnsAsync(new JIM.Models.Staging.DTOs.ConnectedSystemRunProfileEnabledState(
                false, ConnectedSystemRunProfileDisabledReason.PartitionRemoved, "dc=glitterband,dc=local"));

    /// <summary>A directory with two selected partitions, one of which a Run Profile can be pointed at.</summary>
    private static ConnectedSystem PartitionedSystem(params ConnectedSystemRunProfile[] runProfiles)
    {
        var system = DirectorySystem(runProfiles);
        system.ConnectorDefinition.SupportsPartitions = true;
        system.Partitions =
        [
            new ConnectedSystemPartition { Id = 21, Name = "dc=yellowstone,dc=local", ExternalId = "dc=yellowstone,dc=local", Selected = true },
            new ConnectedSystemPartition { Id = 22, Name = "dc=panoply,dc=local", ExternalId = "dc=panoply,dc=local", Selected = true }
        ];
        return system;
    }

    private static void SetEnabled(IRenderedComponent<MudDialogProvider> provider, bool value)
    {
        var enabledSwitch = provider.FindComponents<MudSwitch<bool>>().Single(c => HasMarker(c.Instance.UserAttributes, EnabledSwitchMarker));
        provider.InvokeAsync(() => enabledSwitch.Instance.ValueChanged.InvokeAsync(value)).GetAwaiter().GetResult();
    }

    private static IRenderedComponent<MudSelect<string>>? FindScopeChoice(IRenderedComponent<MudDialogProvider> provider) =>
        provider.FindComponents<MudSelect<string>>().SingleOrDefault(c => HasMarker(c.Instance.UserAttributes, ScopeChoiceMarker));

    private static void ChooseScope(IRenderedComponent<MudDialogProvider> provider, string choice)
    {
        var select = FindScopeChoice(provider)!;
        provider.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(choice)).GetAwaiter().GetResult();
    }

    // ─── Helpers ───

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IRenderedComponent<ConnectedSystemRunProfilesTab> Tab)> OpenCreateDialogAsync(ConnectedSystem system)
    {
        _serverConnectedSystem = system;
        var provider = Render<MudDialogProvider>();
        var tab = Render<ConnectedSystemRunProfilesTab>(p => p.Add(x => x.ConnectedSystem, system));
        await tab.WaitForElement($"[data-testid='{CreateButtonMarker}']").ClickAsync();
        provider.WaitForAssertion(() => Assert.That(provider.HasComponent<MudSelect<ConnectedSystemRunType>>(), Is.True));
        return (provider, tab);
    }

    private async Task<IRenderedComponent<MudDialogProvider>> OpenEditDialogAsync(ConnectedSystem system)
    {
        _serverConnectedSystem = system;
        var provider = Render<MudDialogProvider>();
        var tab = Render<ConnectedSystemRunProfilesTab>(p => p.Add(x => x.ConnectedSystem, system));
        await tab.WaitForElement($"[data-testid='{EditButtonMarker}']").ClickAsync();
        provider.WaitForAssertion(() => Assert.That(FindByMarker(provider, EditSubmitMarker), Is.Not.Null));
        return provider;
    }

    /// <summary>
    /// Chooses a Run Type in the create dialog. The dialog is inline, so its content renders inside the provider; the
    /// select's callback re-renders the tab, which re-renders the dialog.
    /// </summary>
    private static void ChooseRunType(IRenderedComponent<MudDialogProvider> provider, ConnectedSystemRunType runType)
    {
        var select = provider.FindComponent<MudSelect<ConnectedSystemRunType>>();
        provider.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(runType)).GetAwaiter().GetResult();
    }

    private static void SetAllowObjectTypeChanges(IRenderedComponent<MudDialogProvider> provider, bool value)
    {
        var checkBox = FindAllowObjectTypeChanges(provider)!;
        provider.InvokeAsync(() => checkBox.Instance.ValueChanged.InvokeAsync(value)).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Invokes a dialog's save button directly. The button is gated on the form's validity, which MudForm settles
    /// only once each required field has been touched in a browser; what these tests pin is what the save sends,
    /// not the gating, so they go straight to the button's handler.
    /// </summary>
    private static void Submit(IRenderedComponent<MudDialogProvider> provider, string marker)
    {
        var button = provider.FindComponents<MudButton>().Single(b => HasMarker(b.Instance.UserAttributes, marker));
        provider.InvokeAsync(() => button.Instance.OnClick.InvokeAsync(new MouseEventArgs())).GetAwaiter().GetResult();
    }

    private static IRenderedComponent<MudCheckBox<bool>>? FindAllowObjectTypeChanges(IRenderedComponent<MudDialogProvider> provider) =>
        provider.FindComponents<MudCheckBox<bool>>().SingleOrDefault(c => HasMarker(c.Instance.UserAttributes, AllowObjectTypeChangesMarker));

    private static AngleSharp.Dom.IElement? FindByMarker(IRenderedComponent<MudDialogProvider> provider, string marker) =>
        provider.FindAll($"[data-testid='{marker}']").FirstOrDefault();

    private static bool HasMarker(IDictionary<string, object?>? attributes, string marker) =>
        attributes != null && attributes.TryGetValue("data-testid", out var value) && Equals(value, marker);

    private static ConnectedSystemRunProfile FullImport(bool allowObjectTypeChanges) => new()
    {
        Id = 10, Name = "Full Import", RunType = ConnectedSystemRunType.FullImport, ConnectedSystemId = 9, AllowObjectTypeChanges = allowObjectTypeChanges
    };

    /// <summary>A directory, whose Connector vouches that an External ID names one object across every Object Type.</summary>
    private static ConnectedSystem DirectorySystem(params ConnectedSystemRunProfile[] runProfiles) =>
        SystemOf(9, "Panoply Directory", externalIdsUniqueAcrossObjectTypes: true, runProfiles);

    /// <summary>A database, whose Connector cannot vouch for that: a view can share its table's keys.</summary>
    private static ConnectedSystem TableSystem(params ConnectedSystemRunProfile[] runProfiles) =>
        SystemOf(9, "Glitterband Finance", externalIdsUniqueAcrossObjectTypes: false, runProfiles);

    private static ConnectedSystem SystemOf(int id, string name, bool externalIdsUniqueAcrossObjectTypes, ConnectedSystemRunProfile[] runProfiles) => new()
    {
        Id = id,
        Name = name,
        ConnectorDefinition = new ConnectorDefinition
        {
            Name = name,
            SupportsFullImport = true,
            SupportsDeltaImport = true,
            SupportsExport = true,
            ExternalIdsUniqueAcrossObjectTypes = externalIdsUniqueAcrossObjectTypes
        },
        RunProfiles = runProfiles.ToList()
    };

    private static ConnectedSystem System() => new()
    {
        Id = 7,
        Name = "Yellowstone HR",
        ConnectorDefinition = new ConnectorDefinition { Name = "CSV" },
        RunProfiles =
        [
            new ConnectedSystemRunProfile { Id = 1, Name = "Full Import", RunType = ConnectedSystemRunType.FullImport, ConnectedSystemId = 7 },
            new ConnectedSystemRunProfile { Id = 2, Name = "Full Synchronisation", RunType = ConnectedSystemRunType.FullSynchronisation, ConnectedSystemId = 7 },
            new ConnectedSystemRunProfile { Id = 3, Name = "Delta Synchronisation", RunType = ConnectedSystemRunType.DeltaSynchronisation, ConnectedSystemId = 7 },
            new ConnectedSystemRunProfile { Id = 4, Name = "Export", RunType = ConnectedSystemRunType.Export, ConnectedSystemId = 7 }
        ]
    };

    private sealed class FakeJimApplicationFactory(IRepository repository) : IJimApplicationFactory
    {
        public JimApplication Create() => new(repository);
    }
}
