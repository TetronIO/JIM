// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Threading.Tasks;
using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.ExampleData.DTOs;
using JIM.Models.Utility;
using JIM.Web.Pages.Admin.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Extensions;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Data Generation Template names are unique, ignoring case and leading or trailing spaces (#3298). The New and Rename
/// dialogs flag a taken name as it is typed and keep their button disabled, and a template never clashes with itself,
/// so renaming one to change only the case of its name is allowed.
/// </summary>
[TestFixture]
public class ExampleDataTemplateNameDialogTests : JimComponentTestContext
{
    private const int UsersAndGroupsId = 1;
    private const int HrDemoId = 2;

    protected override void ConfigureAdditionalServices()
    {
        var repository = new Mock<IRepository>();
        var exampleData = new Mock<IExampleDataRepository>();
        var metaverse = new Mock<IMetaverseRepository>();
        repository.Setup(r => r.ExampleData).Returns(exampleData.Object);
        repository.Setup(r => r.Metaverse).Returns(metaverse.Object);

        exampleData.Setup(r => r.GetTemplateIdsAndNamesAsync()).ReturnsAsync(
            new List<NamedItem<int>> { new(UsersAndGroupsId, "Users & Groups"), new(HrDemoId, "HR Demo Data") });
        exampleData.Setup(r => r.GetTemplateHeadersAsync()).ReturnsAsync(new List<ExampleDataTemplateHeader>
        {
            new() { Id = UsersAndGroupsId, Name = "Users & Groups" },
            new() { Id = HrDemoId, Name = "HR Demo Data" }
        });
        metaverse.Setup(r => r.GetMetaverseObjectTypesAsync(It.IsAny<bool>())).ReturnsAsync(new List<MetaverseObjectType>());

        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(new JimApplication(repository.Object)));
    }

    private IRenderedComponent<MudDialogProvider> OpenNewDialog()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => NewExampleDataTemplateDialog.ShowAsync(dialogService));
        provider.WaitForState(() => FindField(provider, "jim-template-name") != null);
        return provider;
    }

    private IRenderedComponent<MudDialogProvider> OpenRenameDialog(int templateId, string currentName)
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => RenameExampleDataTemplateDialog.ShowAsync(dialogService, templateId, currentName));
        provider.WaitForState(() => FindField(provider, "jim-template-rename") != null);
        return provider;
    }

    private static IRenderedComponent<MudTextField<string>>? FindField(IRenderedComponent<MudDialogProvider> provider, string marker) =>
        provider.FindComponents<MudTextField<string>>().SingleOrDefault(c =>
            c.Instance.UserAttributes.TryGetValue("data-testid", out var value) && Equals(value, marker));

    private static bool ButtonIsDisabled(IRenderedComponent<MudDialogProvider> provider, string text) =>
        provider.FindAll("button").Single(b => b.TextContent.Trim() == text).HasAttribute("disabled");

    [TestCase("HR Demo Data")]
    [TestCase(" hr demo DATA ")]
    public void NewTemplate_ATakenNameIgnoringCaseOrSpaces_IsFlaggedAsTypedAndBlocksCreate(string name)
    {
        var provider = OpenNewDialog();

        FindField(provider, "jim-template-name")!.Find("input").Input(name);

        provider.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(FindField(provider, "jim-template-name")!.Instance.GetState(x => x.ErrorText),
                    Does.StartWith("There is already a Data Generation Template named 'HR Demo Data'."));
                Assert.That(ButtonIsDisabled(provider, "Create Template"), Is.True);
            }
        });
    }

    [Test]
    public void NewTemplate_AFreeName_IsNotFlagged()
    {
        var provider = OpenNewDialog();

        FindField(provider, "jim-template-name")!.Find("input").Input("Sales Demo Data");

        provider.WaitForAssertion(() =>
            Assert.That(FindField(provider, "jim-template-name")!.Instance.GetState(x => x.ErrorText), Is.Null));
    }

    [Test]
    public void RenameTemplate_AnotherTemplatesNameInAnotherCase_IsFlaggedAndBlocksRename()
    {
        var provider = OpenRenameDialog(HrDemoId, "HR Demo Data");

        FindField(provider, "jim-template-rename")!.Find("input").Input("USERS & GROUPS");

        provider.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(FindField(provider, "jim-template-rename")!.Instance.GetState(x => x.ErrorText),
                    Does.StartWith("There is already a Data Generation Template named 'Users & Groups'."));
                Assert.That(ButtonIsDisabled(provider, "Rename"), Is.True);
            }
        });
    }

    [Test]
    public void RenameTemplate_ChangingOnlyTheCaseOfItsOwnName_IsAllowed()
    {
        var provider = OpenRenameDialog(HrDemoId, "HR Demo Data");

        FindField(provider, "jim-template-rename")!.Find("input").Input("HR DEMO DATA");

        provider.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(FindField(provider, "jim-template-rename")!.Instance.GetState(x => x.ErrorText), Is.Null);
                Assert.That(ButtonIsDisabled(provider, "Rename"), Is.False);
            }
        });
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
