// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JIM.Application;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Search;
using JIM.Models.Search.DTOs;
using JIM.Web.Controllers.Api;
using JIM.Web.Models;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Tests for the admin Predefined Searches management API.
/// </summary>
[TestFixture]
public class PredefinedSearchesControllerTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<ISearchRepository> _mockSearchRepo = null!;
    private Mock<IMetaverseRepository> _mockMetaverseRepo = null!;
    private Mock<IActivityRepository> _mockActivityRepo = null!;
    private Mock<ILogger<PredefinedSearchesController>> _mockLogger = null!;
    private JimApplication _application = null!;
    private PredefinedSearchesController _controller = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockSearchRepo = new Mock<ISearchRepository>();
        _mockMetaverseRepo = new Mock<IMetaverseRepository>();
        _mockActivityRepo = new Mock<IActivityRepository>();
        _mockRepository.Setup(r => r.Search).Returns(_mockSearchRepo.Object);
        _mockRepository.Setup(r => r.Metaverse).Returns(_mockMetaverseRepo.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepo.Object);
        // Every write path now records a configuration-change Activity (see SearchServer); stub the two calls it
        // always makes so the pre-existing CRUD tests (which predate that behaviour) keep exercising just the
        // repository mutation they assert on, without asserting on Activity attribution themselves. The dedicated
        // ChangeReason-attribution tests live in PredefinedSearchChangeHistoryApiTests.
        _mockActivityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockActivityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockLogger = new Mock<ILogger<PredefinedSearchesController>>();
        _application = new JimApplication(_mockRepository.Object);
        _controller = new PredefinedSearchesController(_mockLogger.Object, _application)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static PredefinedSearch BuildSearch(int id, bool isEnabled) => new()
    {
        Id = id,
        Name = "People",
        Uri = "people",
        IsEnabled = isEnabled,
        MetaverseObjectType = new MetaverseObjectType { Id = 1, Name = "Person", PluralName = "People" }
    };

    [Test]
    public async Task GetByIdAsync_WithExistingId_ReturnsOkWithDtoAsync()
    {
        var existing = BuildSearch(7, isEnabled: true);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(7)).ReturnsAsync(existing);

        var result = await _controller.GetByIdAsync(7);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = (PredefinedSearchDetailDto)((OkObjectResult)result).Value!;
        Assert.That(dto.Id, Is.EqualTo(7));
        Assert.That(dto.MetaverseObjectTypeName, Is.EqualTo("Person"));
    }

    [Test]
    public async Task GetByIdAsync_WithUnknownId_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(999)).ReturnsAsync((PredefinedSearch?)null);

        var result = await _controller.GetByIdAsync(999);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task GetByUriAsync_WithExistingUri_ReturnsOkWithDtoAsync()
    {
        var existing = BuildSearch(7, isEnabled: true);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync("people")).ReturnsAsync(existing);

        var result = await _controller.GetByUriAsync("people");

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = (PredefinedSearchDetailDto)((OkObjectResult)result).Value!;
        Assert.That(dto.Uri, Is.EqualTo("people"));
        Assert.That(dto.MetaverseObjectTypeId, Is.EqualTo(1));
    }

    [Test]
    public async Task GetByUriAsync_WithUnknownUri_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync("nope")).ReturnsAsync((PredefinedSearch?)null);

        var result = await _controller.GetByUriAsync("nope");

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task GetByUriAsync_WithEmptyUri_ReturnsBadRequestAsync()
    {
        var result = await _controller.GetByUriAsync(string.Empty);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSearchRepo.Verify(r => r.GetPredefinedSearchAsync(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task GetAllAsync_ReturnsAllHeadersIncludingDisabledAsync()
    {
        var headers = new List<PredefinedSearchHeader>
        {
            new() { Id = 1, Name = "People", Uri = "people", IsEnabled = true, MetaverseObjectTypeName = "Person" },
            new() { Id = 2, Name = "Security Groups", Uri = "security-groups", IsEnabled = false, MetaverseObjectTypeName = "Group" }
        };
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchHeadersAsync()).ReturnsAsync(headers);

        var result = await _controller.GetAllAsync();

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var okResult = (OkObjectResult)result;
        Assert.That(okResult.Value, Is.InstanceOf<IList<PredefinedSearchHeader>>());
        var value = (IList<PredefinedSearchHeader>)okResult.Value!;
        Assert.That(value.Count, Is.EqualTo(2));
        Assert.That(value.Any(h => !h.IsEnabled), Is.True, "Disabled searches must be included for admin discovery.");
    }

    [Test]
    public async Task UpdateAsync_WithIsEnabledTrue_MutatesAndPersistsEntityAsync()
    {
        var existing = BuildSearch(42, isEnabled: false);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(42)).ReturnsAsync(existing);

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest { IsEnabled = true });

        Assert.That(result, Is.InstanceOf<NoContentResult>());
        Assert.That(existing.IsEnabled, Is.True);
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(existing), Times.Once);
    }

    [Test]
    public async Task UpdateAsync_WithIsEnabledFalse_MutatesAndPersistsEntityAsync()
    {
        var existing = BuildSearch(42, isEnabled: true);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(42)).ReturnsAsync(existing);

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest { IsEnabled = false });

        Assert.That(result, Is.InstanceOf<NoContentResult>());
        Assert.That(existing.IsEnabled, Is.False);
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(existing), Times.Once);
    }

    [Test]
    public async Task UpdateAsync_WithNullFields_LeavesEntityUntouchedAsync()
    {
        var existing = BuildSearch(42, isEnabled: true);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(42)).ReturnsAsync(existing);

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest());

        Assert.That(result, Is.InstanceOf<NoContentResult>());
        Assert.That(existing.IsEnabled, Is.True, "IsEnabled was not provided in the request and must not be mutated.");
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(existing), Times.Once);
    }

    [Test]
    public async Task UpdateAsync_WithUnknownId_ReturnsNotFoundAndDoesNotSaveAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(999)).ReturnsAsync((PredefinedSearch?)null);

        var result = await _controller.UpdateAsync(999, new UpdatePredefinedSearchRequest { IsEnabled = true });

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(It.IsAny<PredefinedSearch>()), Times.Never);
    }

    // ─── Default sort ───

    private PredefinedSearch SetUpSearchWithColumns(int id, params MetaverseAttribute[] columns)
    {
        var existing = BuildSearch(id, isEnabled: true);
        var stored = BuildSearch(id, isEnabled: true);
        stored.Attributes.AddRange(columns.Select((c, i) => new PredefinedSearchAttribute { MetaverseAttribute = c, Position = i }));
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(id)).ReturnsAsync(existing);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchWithColumnsAsync(id)).ReturnsAsync(stored);
        return existing;
    }

    [Test]
    public async Task UpdateAsync_DefaultSortByAColumn_SavesItAsync()
    {
        var existing = SetUpSearchWithColumns(42, new MetaverseAttribute { Id = 8, Name = "Employee End Date", Type = AttributeDataType.DateTime });

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest
        {
            DefaultSort = new UpdatePredefinedSearchDefaultSortRequest { MetaverseAttributeId = 8, Descending = true }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<NoContentResult>());
            Assert.That((existing.DefaultSortAttributeId, existing.DefaultSortProperty, existing.DefaultSortDescending),
                Is.EqualTo(((int?)8, (MetaverseObjectProperty?)null, true)));
        }
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(existing), Times.Once);
    }

    [Test]
    public async Task UpdateAsync_DefaultSortByCreated_ReplacesAnAttributeSortAsync()
    {
        var existing = SetUpSearchWithColumns(42);
        existing.DefaultSortAttributeId = 8;

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest
        {
            DefaultSort = new UpdatePredefinedSearchDefaultSortRequest { ObjectProperty = "created" }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<NoContentResult>());
            Assert.That((existing.DefaultSortAttributeId, existing.DefaultSortProperty, existing.DefaultSortDescending),
                Is.EqualTo(((int?)null, (MetaverseObjectProperty?)MetaverseObjectProperty.Created, false)));
        }
    }

    [Test]
    public async Task UpdateAsync_ClearDefaultSort_RemovesItAsync()
    {
        var existing = SetUpSearchWithColumns(42);
        existing.DefaultSortAttributeId = 8;
        existing.DefaultSortDescending = true;

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest { ClearDefaultSort = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<NoContentResult>());
            Assert.That((existing.DefaultSortAttributeId, existing.DefaultSortProperty, existing.DefaultSortDescending),
                Is.EqualTo(((int?)null, (MetaverseObjectProperty?)null, false)));
        }
    }

    private static IEnumerable<TestCaseData> RefusedDefaultSorts()
    {
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { ClearDefaultSort = true, DefaultSort = new() { ObjectProperty = "Created" } }, "not both")
            .SetArgDisplayNames("set and clear");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { DefaultSort = new() }, "exactly one")
            .SetArgDisplayNames("neither kind");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { DefaultSort = new() { MetaverseAttributeId = 8, ObjectProperty = "Created" } }, "exactly one")
            .SetArgDisplayNames("both kinds");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { DefaultSort = new() { ObjectProperty = "Deleted" } }, "Deleted")
            .SetArgDisplayNames("unknown property");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { DefaultSort = new() { ObjectProperty = "1" } }, "'1'")
            .SetArgDisplayNames("numeric property");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { DefaultSort = new() { MetaverseAttributeId = 99 } }, "not one of its columns")
            .SetArgDisplayNames("not a column");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { DefaultSort = new() { MetaverseAttributeId = 9 } }, "single-valued")
            .SetArgDisplayNames("not sortable");
    }

    [TestCaseSource(nameof(RefusedDefaultSorts))]
    public async Task UpdateAsync_RefusedDefaultSort_ReturnsBadRequestAndWritesNothingAsync(UpdatePredefinedSearchRequest request, string expectedInMessage)
    {
        SetUpSearchWithColumns(42, new MetaverseAttribute { Id = 9, Name = "Manager", Type = AttributeDataType.Reference });
        request.IsEnabled = false;

        var result = await _controller.UpdateAsync(42, request);

        var error = (result as BadRequestObjectResult)?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain(expectedInMessage));
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(It.IsAny<PredefinedSearch>()), Times.Never);
        _mockActivityRepo.Verify(r => r.CreateActivityAsync(It.IsAny<Activity>()), Times.Never);
    }

    // ─── Create, edit and delete (#3401) ───

    private const int PersonTypeId = 1;

    private void SetUpAuthoring(bool builtInType = false)
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchHeadersAsync()).ReturnsAsync(new List<PredefinedSearchHeader>
        {
            new() { Id = 3, Name = "Leavers", Uri = "leavers" }
        });
        _mockMetaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(PersonTypeId, true)).ReturnsAsync(new MetaverseObjectType
        {
            Id = PersonTypeId,
            Name = "Person",
            PluralName = "People",
            BuiltIn = builtInType,
            Attributes =
            [
                new MetaverseAttribute { Id = 8, Name = "Display Name", Type = AttributeDataType.Text },
                new MetaverseAttribute { Id = 9, Name = "Department", Type = AttributeDataType.Text }
            ]
        });

        // Read without its attributes, to check the attributes a new search's criteria name.
        _mockMetaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(PersonTypeId, false))
            .ReturnsAsync(new MetaverseObjectType { Id = PersonTypeId, Name = "Person", PluralName = "People", BuiltIn = builtInType });
    }

    private static CreatePredefinedSearchRequest CreateRequest(string name = "Starters", string uri = "starters",
        int typeId = PersonTypeId, params int[] columns) => new()
    {
        Name = name,
        Uri = uri,
        MetaverseObjectTypeId = typeId,
        ColumnAttributeIds = columns.Length == 0 ? [8, 9] : [.. columns]
    };

    [Test]
    public async Task CreateAsync_ValidRequest_Returns201WithTheSearchAndWhereToFindItAsync()
    {
        SetUpAuthoring();
        PredefinedSearch? created = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchAsync(It.IsAny<PredefinedSearch>(), PersonTypeId, It.IsAny<IReadOnlyList<int>>()))
            .Callback<PredefinedSearch, int, IReadOnlyList<int>>((search, _, _) =>
            {
                search.Id = 42;
                created = search;
            })
            .Returns(Task.CompletedTask);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(42)).ReturnsAsync(BuildSearch(42, isEnabled: false));
        var request = CreateRequest(columns: [9, 8]);
        request.IsEnabled = false;
        request.DefaultSort = new UpdatePredefinedSearchDefaultSortRequest { MetaverseAttributeId = 9, Descending = true };

        var result = await _controller.CreateAsync(request) as CreatedAtRouteResult;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.RouteName, Is.EqualTo("GetPredefinedSearchById"));
            Assert.That(result?.RouteValues?["id"], Is.EqualTo(42));
            Assert.That((result?.Value as PredefinedSearchDetailDto)?.Id, Is.EqualTo(42));
            Assert.That((created?.Name, created?.Uri, created?.IsEnabled), Is.EqualTo(((string?)"Starters", (string?)"starters", (bool?)false)));
            Assert.That((created?.DefaultSortAttributeId, created?.DefaultSortDescending), Is.EqualTo(((int?)9, (bool?)true)));
        }
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchAsync(It.IsAny<PredefinedSearch>(), PersonTypeId,
            It.Is<IReadOnlyList<int>>(c => c.SequenceEqual(new[] { 9, 8 }))), Times.Once);
    }

    private static IEnumerable<TestCaseData> RefusedCreates()
    {
        yield return new TestCaseData(CreateRequest(name: " "), StatusCodes.Status400BadRequest, "needs a name").SetArgDisplayNames("no name");
        yield return new TestCaseData(CreateRequest(uri: "Not A Uri"), StatusCodes.Status400BadRequest, "Not A Uri").SetArgDisplayNames("bad URI");
        yield return new TestCaseData(CreateRequest(typeId: 77), StatusCodes.Status400BadRequest, "77").SetArgDisplayNames("unknown type");
        yield return new TestCaseData(CreateRequest(columns: [99]), StatusCodes.Status400BadRequest, "99").SetArgDisplayNames("unknown column");
        yield return new TestCaseData(CreateRequest(name: "leavers"), StatusCodes.Status409Conflict, "Leavers").SetArgDisplayNames("name taken");
        yield return new TestCaseData(CreateRequest(uri: "leavers"), StatusCodes.Status409Conflict, "leavers").SetArgDisplayNames("URI taken");
        yield return new TestCaseData(CreateRequest(uri: "new"), StatusCodes.Status400BadRequest, "reserved").SetArgDisplayNames("reserved URI");
        yield return new TestCaseData(WithGroup("Maybe"), StatusCodes.Status400BadRequest, "Invalid group type 'Maybe'").SetArgDisplayNames("bad group type");
        yield return new TestCaseData(WithGroup("All", new PredefinedSearchCriterionRequest { MetaverseAttributeId = 9, ComparisonType = "Sounds", StringValue = "x" }),
            StatusCodes.Status400BadRequest, "Invalid comparison type 'Sounds'").SetArgDisplayNames("bad operator");
        yield return new TestCaseData(WithGroup("All", new PredefinedSearchCriterionRequest { MetaverseAttributeId = 9, ComparisonType = "Equals" }),
            StatusCodes.Status400BadRequest, "StringValue is required").SetArgDisplayNames("no value");
        yield return new TestCaseData(WithGroup("All", new PredefinedSearchCriterionRequest { MetaverseAttributeId = 9, ComparisonType = "Equals", ValueMode = "Relative" }),
            StatusCodes.Status400BadRequest, "only valid for DateTime").SetArgDisplayNames("relative text");
        yield return new TestCaseData(WithGroup("All", new PredefinedSearchCriterionRequest { MetaverseAttributeId = 500, ComparisonType = "Equals", StringValue = "x" }),
            StatusCodes.Status400BadRequest, "500 not found").SetArgDisplayNames("unknown attribute");
    }

    private static CreatePredefinedSearchRequest WithGroup(string type, params PredefinedSearchCriterionRequest[] criteria)
    {
        var request = CreateRequest();
        request.CriteriaGroups =
        [
            new() { Type = "All", ChildGroups = [new() { Type = type, Criteria = [.. criteria] }] }
        ];
        return request;
    }

    private MetaverseAttribute SetUpPersonAttribute(int id, string name, AttributeDataType type)
    {
        var attribute = new MetaverseAttribute
        {
            Id = id,
            Name = name,
            Type = type,
            MetaverseObjectTypes = [new MetaverseObjectType { Id = PersonTypeId, Name = "Person" }]
        };
        _mockMetaverseRepo.Setup(r => r.GetMetaverseAttributeWithObjectTypesAsync(id, It.IsAny<bool>())).ReturnsAsync(attribute);
        return attribute;
    }

    [Test]
    public async Task CreateAsync_WithCriteria_PassesTheWholeTreeToBeSavedWithTheSearchAsync()
    {
        SetUpAuthoring();
        SetUpPersonAttribute(8, "Display Name", AttributeDataType.Text);
        SetUpPersonAttribute(9, "Department", AttributeDataType.Text);
        PredefinedSearch? created = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchAsync(It.IsAny<PredefinedSearch>(), PersonTypeId, It.IsAny<IReadOnlyList<int>>()))
            .Callback<PredefinedSearch, int, IReadOnlyList<int>>((search, _, _) =>
            {
                search.Id = 42;
                created = search;
            })
            .Returns(Task.CompletedTask);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(42)).ReturnsAsync(() => created);
        var request = CreateRequest();
        request.CriteriaGroups =
        [
            new()
            {
                Type = "any",
                Criteria = [new() { MetaverseAttributeId = 9, ComparisonType = "Equals", StringValue = "Finance", CaseSensitive = false }],
                ChildGroups = [new() { Criteria = [new() { MetaverseAttributeId = 8, ComparisonType = "HasValue" }] }]
            },
            new()
        ];
        created = new PredefinedSearch { MetaverseObjectType = new MetaverseObjectType { Id = PersonTypeId, Name = "Person", PluralName = "People" } };
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(42)).ReturnsAsync(() =>
        {
            created!.MetaverseObjectType = new MetaverseObjectType { Id = PersonTypeId, Name = "Person", PluralName = "People" };
            foreach (var criterion in created.CriteriaGroups.SelectMany(g => g.Criteria.Concat(g.ChildGroups.SelectMany(c => c.Criteria))))
                criterion.MetaverseAttribute = new MetaverseAttribute { Id = criterion.MetaverseAttributeId!.Value, Name = "A", Type = AttributeDataType.Text };
            return created;
        });

        var result = await _controller.CreateAsync(request) as CreatedAtRouteResult;

        var body = result?.Value as PredefinedSearchDetailDto;
        Assert.That(body, Is.Not.Null);
        Assert.That(body!.CriteriaGroups, Has.Count.EqualTo(2));
        var first = body.CriteriaGroups[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((first.Type, first.Position, body.CriteriaGroups[1].Position), Is.EqualTo(("Any", 0, 1)));
            Assert.That(first.Criteria.Single().StringValue, Is.EqualTo("Finance"));
            Assert.That(first.Criteria.Single().CaseSensitive, Is.False);
            Assert.That(first.ChildGroups.Single().Criteria, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task CreateAsync_DefaultForABuiltInType_Returns409NamingTheTypeAsync()
    {
        SetUpAuthoring(builtInType: true);
        var request = CreateRequest();
        request.IsDefaultForMetaverseObjectType = true;

        var result = await _controller.CreateAsync(request) as ConflictObjectResult;

        Assert.That((result?.Value as ApiErrorResponse)?.Message, Does.Contain("'Person' is built in"));
        _mockActivityRepo.Verify(r => r.CreateActivityAsync(It.IsAny<Activity>()), Times.Never);
    }

    [Test]
    public async Task CreateAsync_AsDefaultForACustomType_SavesItAsTheDefaultAsync()
    {
        SetUpAuthoring();
        PredefinedSearch? created = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchAsync(It.IsAny<PredefinedSearch>(), PersonTypeId, It.IsAny<IReadOnlyList<int>>()))
            .Callback<PredefinedSearch, int, IReadOnlyList<int>>((search, _, _) => created = search)
            .Returns(Task.CompletedTask);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(It.IsAny<int>())).ReturnsAsync(BuildSearch(42, isEnabled: true));
        var request = CreateRequest();
        request.IsDefaultForMetaverseObjectType = true;

        await _controller.CreateAsync(request);

        Assert.That(created?.IsDefaultForMetaverseObjectType, Is.True);
    }

    [Test]
    public async Task UpdateAsync_DefaultTakenAtTheSameMoment_Returns409NamingTheTypeAsync()
    {
        SetUpAuthoring();
        var existing = SetUpSearchWithColumns(42);
        var stored = BuildSearch(42, isEnabled: true);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchWithColumnsAsync(42)).ReturnsAsync(stored);
        _mockSearchRepo.Setup(r => r.UpdatePredefinedSearchAsync(existing))
            .ThrowsAsync(new PredefinedSearchDefaultNotUniqueException("taken", null));

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest { IsDefaultForMetaverseObjectType = true }) as ConflictObjectResult;

        Assert.That((result?.Value as ApiErrorResponse)?.Message,
            Does.Contain($"Metaverse Object Type '{stored.MetaverseObjectType.Name}'"));
    }

    [TestCase(false, StatusCodes.Status204NoContent)]
    [TestCase(true, StatusCodes.Status409Conflict)]
    public async Task UpdateAsync_MakeDefault_IsAllowedOnlyForACustomTypeAsync(bool builtInType, int status)
    {
        SetUpAuthoring();
        var existing = SetUpSearchWithColumns(42);
        var stored = BuildSearch(42, isEnabled: true);
        stored.MetaverseObjectType.BuiltIn = builtInType;
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchWithColumnsAsync(42)).ReturnsAsync(stored);

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest { IsDefaultForMetaverseObjectType = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result as IStatusCodeActionResult)?.StatusCode, Is.EqualTo(status));
            Assert.That(existing.IsDefaultForMetaverseObjectType, Is.True);
        }
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(existing), builtInType ? Times.Never() : Times.Once());
    }

    [TestCaseSource(nameof(RefusedCreates))]
    public async Task CreateAsync_Refused_SaysWhyAndWritesNothingAsync(CreatePredefinedSearchRequest request, int status, string expectedInMessage)
    {
        SetUpAuthoring();
        SetUpPersonAttribute(9, "Department", AttributeDataType.Text);

        var result = await _controller.CreateAsync(request) as ObjectResult;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.StatusCode, Is.EqualTo(status));
            Assert.That((result?.Value as ApiErrorResponse)?.Message, Does.Contain(expectedInMessage));
        }
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchAsync(It.IsAny<PredefinedSearch>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<int>>()), Times.Never);
        _mockActivityRepo.Verify(r => r.CreateActivityAsync(It.IsAny<Activity>()), Times.Never);
    }

    [Test]
    public async Task UpdateAsync_NameUriAndColumns_AreSavedTogetherAsOneActivityAsync()
    {
        SetUpAuthoring();
        var existing = SetUpSearchWithColumns(42);

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest
        {
            Name = "Starters",
            Uri = "starters",
            ColumnAttributeIds = [9, 8]
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<NoContentResult>());
            Assert.That((existing.Name, existing.Uri), Is.EqualTo(("Starters", "starters")));
        }
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(existing,
            It.Is<IReadOnlyList<int>>(c => c.SequenceEqual(new[] { 9, 8 }))), Times.Once);
        _mockActivityRepo.Verify(r => r.CreateActivityAsync(It.IsAny<Activity>()), Times.Once);
    }

    private static IEnumerable<TestCaseData> RefusedEdits()
    {
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { Name = "" }, false, StatusCodes.Status400BadRequest, "needs a name")
            .SetArgDisplayNames("empty name");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { ColumnAttributeIds = [] }, false, StatusCodes.Status400BadRequest, "at least one column")
            .SetArgDisplayNames("no columns");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { Uri = "leavers" }, false, StatusCodes.Status409Conflict, "leavers")
            .SetArgDisplayNames("URI taken");
        yield return new TestCaseData(new UpdatePredefinedSearchRequest { Name = "Staff" }, true, StatusCodes.Status409Conflict, "built in")
            .SetArgDisplayNames("built-in rename");
    }

    [TestCaseSource(nameof(RefusedEdits))]
    public async Task UpdateAsync_RefusedEdit_SaysWhyAndWritesNothingAsync(UpdatePredefinedSearchRequest request, bool builtIn, int status,
        string expectedInMessage)
    {
        SetUpAuthoring();
        SetUpSearchWithColumns(42);
        var stored = BuildSearch(42, isEnabled: true);
        stored.BuiltIn = builtIn;
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchWithColumnsAsync(42)).ReturnsAsync(stored);

        var result = await _controller.UpdateAsync(42, request) as ObjectResult;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.StatusCode, Is.EqualTo(status));
            Assert.That((result?.Value as ApiErrorResponse)?.Message, Does.Contain(expectedInMessage));
        }
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(It.IsAny<PredefinedSearch>()), Times.Never);
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchAsync(It.IsAny<PredefinedSearch>(), It.IsAny<IReadOnlyList<int>>()), Times.Never);
    }

    [Test]
    public async Task DeleteAsync_CustomSearch_Returns204AndRecordsTheReasonAsync()
    {
        Activity? recorded = null;
        _mockActivityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Callback<Activity>(a => recorded = a).Returns(Task.CompletedTask);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(42)).ReturnsAsync(BuildSearch(42, isEnabled: true));
        _mockSearchRepo.Setup(r => r.DeletePredefinedSearchAsync(42)).ReturnsAsync(true);
        _mockRepository.Setup(r => r.ServiceSettings).Returns(new Mock<IServiceSettingsRepository>().Object);

        var result = await _controller.DeleteAsync(42, "not needed");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<NoContentResult>());
            Assert.That(recorded?.TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Delete));
            Assert.That(recorded?.ChangeReason, Is.EqualTo("not needed"));
        }
        _mockSearchRepo.Verify(r => r.DeletePredefinedSearchAsync(42), Times.Once);
    }

    [Test]
    public async Task DeleteAsync_UnknownSearch_Returns404Async()
    {
        var result = await _controller.DeleteAsync(42);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
        _mockSearchRepo.Verify(r => r.DeletePredefinedSearchAsync(It.IsAny<int>()), Times.Never);
    }

    [Test]
    public async Task DeleteAsync_BuiltInSearch_Returns409Async()
    {
        var builtIn = BuildSearch(42, isEnabled: true);
        builtIn.BuiltIn = true;
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(42)).ReturnsAsync(builtIn);

        var result = await _controller.DeleteAsync(42) as ConflictObjectResult;

        Assert.That((result?.Value as ApiErrorResponse)?.Message, Does.Contain("built in"));
        _mockSearchRepo.Verify(r => r.DeletePredefinedSearchAsync(It.IsAny<int>()), Times.Never);
    }

    // ─── Criteria groups and criteria ───

    private const int SearchId = 7;
    private const int GroupId = 11;
    private const int ObjectTypeId = 1;

    private static PredefinedSearch BuildSearchWithGroup(params PredefinedSearchCriteria[] criteria)
    {
        var search = BuildSearch(SearchId, isEnabled: true);
        var group = new PredefinedSearchCriteriaGroup { Id = GroupId, Type = SearchGroupType.All, Position = 0 };
        group.Criteria.AddRange(criteria);
        search.CriteriaGroups.Add(group);
        return search;
    }

    private MetaverseAttribute SetUpAttribute(int id, string name, AttributeDataType type, bool onObjectType = true)
    {
        var attribute = new MetaverseAttribute
        {
            Id = id,
            Name = name,
            Type = type,
            MetaverseObjectTypes = onObjectType
                ? new List<MetaverseObjectType> { new() { Id = ObjectTypeId, Name = "Person" } }
                : new List<MetaverseObjectType>()
        };
        _mockMetaverseRepo.Setup(r => r.GetMetaverseAttributeWithObjectTypesAsync(id, It.IsAny<bool>())).ReturnsAsync(attribute);
        return attribute;
    }

    [Test]
    public async Task GetCriteriaGroupsAsync_WithExistingSearch_ReturnsGroupsAsync()
    {
        var search = BuildSearchWithGroup(new PredefinedSearchCriteria { Id = 1, ComparisonType = SearchComparisonType.Equals, StringValue = "x" });
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(search);

        var result = await _controller.GetCriteriaGroupsAsync(SearchId);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var groups = (List<PredefinedSearchCriteriaGroupDto>)((OkObjectResult)result).Value!;
        Assert.That(groups, Has.Count.EqualTo(1));
        Assert.That(groups[0].Id, Is.EqualTo(GroupId));
        Assert.That(groups[0].Criteria, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task GetCriteriaGroupsAsync_WithUnknownSearch_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync((PredefinedSearch?)null);

        var result = await _controller.GetCriteriaGroupsAsync(SearchId);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task CreateCriteriaGroupAsync_WithValidType_ReturnsCreatedAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(SearchId)).ReturnsAsync(BuildSearch(SearchId, true));
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriteriaGroupAsync(SearchId, null, SearchGroupType.Any, 2))
            .ReturnsAsync(new PredefinedSearchCriteriaGroup { Id = 99, Type = SearchGroupType.Any, Position = 2 });

        var result = await _controller.CreateCriteriaGroupAsync(SearchId, new CreatePredefinedSearchCriteriaGroupRequest { Type = "Any", Position = 2 });

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = (PredefinedSearchCriteriaGroupDto)((CreatedAtRouteResult)result).Value!;
        Assert.That(dto.Type, Is.EqualTo("Any"));
    }

    [Test]
    public async Task CreateCriteriaGroupAsync_WithInvalidType_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchCoreAsync(SearchId)).ReturnsAsync(BuildSearch(SearchId, true));

        var result = await _controller.CreateCriteriaGroupAsync(SearchId, new CreatePredefinedSearchCriteriaGroupRequest { Type = "Maybe" });

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateChildCriteriaGroupAsync_WithValidParent_ReturnsCreatedAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriteriaGroupAsync(SearchId, GroupId, SearchGroupType.Any, 0))
            .ReturnsAsync(new PredefinedSearchCriteriaGroup { Id = 50, Type = SearchGroupType.Any });

        var result = await _controller.CreateChildCriteriaGroupAsync(SearchId, GroupId, new CreatePredefinedSearchCriteriaGroupRequest { Type = "Any" });

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = (PredefinedSearchCriteriaGroupDto)((CreatedAtRouteResult)result).Value!;
        Assert.That(dto.Type, Is.EqualTo("Any"));
    }

    [Test]
    public async Task CreateChildCriteriaGroupAsync_WithUnknownParent_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());

        var result = await _controller.CreateChildCriteriaGroupAsync(SearchId, groupId: 999, new CreatePredefinedSearchCriteriaGroupRequest { Type = "Any" });

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriteriaGroupAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<SearchGroupType>(), It.IsAny<int>()), Times.Never);
    }

    [Test]
    public async Task DeleteCriteriaGroupAsync_WithUnknownGroup_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());

        var result = await _controller.DeleteCriteriaGroupAsync(SearchId, groupId: 999);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
        _mockSearchRepo.Verify(r => r.DeletePredefinedSearchCriteriaGroupAsync(It.IsAny<int>()), Times.Never);
    }

    [Test]
    public async Task CreateCriterionAsync_WithTextEquals_ReturnsCreatedAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(20, "Department", AttributeDataType.Text);
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(GroupId, It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((int _, PredefinedSearchCriteria c) => { c.Id = 5; return c; });

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ComparisonType = "Equals", StringValue = "Finance" };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = (PredefinedSearchCriteriaDto)((CreatedAtRouteResult)result).Value!;
        Assert.That(dto.StringValue, Is.EqualTo("Finance"));
        Assert.That(dto.AttributeDataType, Is.EqualTo("Text"));
        Assert.That(dto.CaseSensitive, Is.True, "a condition is exact unless the request says otherwise");
    }

    [Test]
    public async Task CreateCriterionAsync_WithNumberGreaterThan_ReturnsCreatedAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(21, "MemberCount", AttributeDataType.Number);
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(GroupId, It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((int _, PredefinedSearchCriteria c) => { c.Id = 6; return c; });

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 21, ComparisonType = "GreaterThan", IntValue = 0 };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = (PredefinedSearchCriteriaDto)((CreatedAtRouteResult)result).Value!;
        Assert.That(dto.IntValue, Is.EqualTo(0));
    }

    [Test]
    public async Task CreateCriterionAsync_WithDecimalGreaterThan_ReturnsCreatedAndPersistsExactValueAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(24, "AnnualSalary", AttributeDataType.Decimal);
        PredefinedSearchCriteria? captured = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(GroupId, It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((int _, PredefinedSearchCriteria c) => { c.Id = 9; captured = c; return c; });

        // A high-precision value that a double cannot represent exactly, proving the value
        // is never routed through double/float on the way to persistence.
        const decimal highPrecisionValue = 12345678901234567.89m;
        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 24, ComparisonType = "GreaterThan", DecimalValue = highPrecisionValue };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        Assert.That(captured, Is.Not.Null);
        Assert.That(captured!.DecimalValue, Is.EqualTo(highPrecisionValue));
        var dto = (PredefinedSearchCriteriaDto)((CreatedAtRouteResult)result).Value!;
        Assert.That(dto.DecimalValue, Is.EqualTo(highPrecisionValue));
        Assert.That(dto.AttributeDataType, Is.EqualTo("Decimal"));
    }

    [Test]
    public async Task CreateCriterionAsync_WithDecimalMissingValueCarrier_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(24, "AnnualSalary", AttributeDataType.Decimal);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 24, ComparisonType = "GreaterThan" };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var error = (ApiErrorResponse)((BadRequestObjectResult)result).Value!;
        Assert.That(error.Message, Does.StartWith("DecimalValue is required for a Decimal criterion."));
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    [Test]
    public async Task CreateCriterionAsync_HasNoValueWithAStaleValue_StoresTheCriterionWithoutItAsync()
    {
        // #2053: "has no value" compares against nothing, so any value sent with it is dropped rather than stored.
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(24, "AnnualSalary", AttributeDataType.Decimal);
        PredefinedSearchCriteria? stored = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()))
            .Callback<int, PredefinedSearchCriteria>((_, c) => stored = c)
            .ReturnsAsync((int _, PredefinedSearchCriteria c) => c);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 24, ComparisonType = "HasNoValue", DecimalValue = 1.5m };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.Not.InstanceOf<BadRequestObjectResult>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored!.ComparisonType, Is.EqualTo(SearchComparisonType.HasNoValue));
            Assert.That(stored!.DecimalValue, Is.Null);
        }
    }

    [Test]
    public async Task CreateCriterionAsync_WithAPatternOperator_IsRefusedBecauseSearchesRunInTheDatabaseAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(25, "Account Name", AttributeDataType.Text);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 25, ComparisonType = "MatchesPattern", StringValue = "^svc_" };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var error = (ApiErrorResponse)((BadRequestObjectResult)result).Value!;
        Assert.That(error.Message, Does.Contain("not available in Predefined Searches"));
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    [Test]
    public async Task CreateCriterionAsync_WithTextOperatorOnDecimalAttribute_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(24, "AnnualSalary", AttributeDataType.Decimal);

        // Contains is a text-only operator; invalid for a Decimal attribute.
        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 24, ComparisonType = "Contains", DecimalValue = 1.5m };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    [Test]
    public async Task CreateCriterionAsync_WithDateTimeLessThan_NormalisesToUtcAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(22, "AccountExpiry", AttributeDataType.DateTime);
        PredefinedSearchCriteria? captured = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(GroupId, It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((int _, PredefinedSearchCriteria c) => { c.Id = 7; captured = c; return c; });

        var request = new PredefinedSearchCriterionRequest
        {
            MetaverseAttributeId = 22,
            ComparisonType = "LessThan",
            DateTimeValue = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)
        };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        Assert.That(captured, Is.Not.Null);
        Assert.That(captured!.DateTimeValue!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
    }

    [Test]
    public async Task CreateCriterionAsync_WithBooleanEquals_ReturnsCreatedAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(23, "IsActive", AttributeDataType.Boolean);
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(GroupId, It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((int _, PredefinedSearchCriteria c) => { c.Id = 8; return c; });

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 23, ComparisonType = "Equals", BoolValue = true };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
    }

    [Test]
    public async Task CreateCriterionAsync_WithOperatorNotApplicableToType_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(21, "MemberCount", AttributeDataType.Number);

        // StartsWith is a text-only operator; invalid for a Number attribute.
        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 21, ComparisonType = "StartsWith", IntValue = 1 };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    [Test]
    public async Task CreateCriterionAsync_WithMissingValueCarrier_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(21, "MemberCount", AttributeDataType.Number);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 21, ComparisonType = "GreaterThan" };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateCriterionAsync_WithInvalidComparisonType_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(20, "Department", AttributeDataType.Text);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ComparisonType = "Sideways", StringValue = "x" };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateCriterionAsync_WithAttributeNotOnObjectType_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(30, "Foreign", AttributeDataType.Text, onObjectType: false);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 30, ComparisonType = "Equals", StringValue = "x" };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateCriterionAsync_WithUnknownAttribute_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        _mockMetaverseRepo.Setup(r => r.GetMetaverseAttributeWithObjectTypesAsync(404, It.IsAny<bool>())).ReturnsAsync((MetaverseAttribute?)null);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 404, ComparisonType = "Equals", StringValue = "x" };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateCriterionAsync_WithRelativeDate_ReturnsCreatedAndPersistsRelativeFieldsAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(22, "AccountExpiry", AttributeDataType.DateTime);
        PredefinedSearchCriteria? captured = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(GroupId, It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((int _, PredefinedSearchCriteria c) => { c.Id = 9; captured = c; return c; });

        var request = new PredefinedSearchCriterionRequest
        {
            MetaverseAttributeId = 22,
            ComparisonType = "LessThanOrEquals",
            ValueMode = "Relative",
            RelativeCount = 7,
            RelativeUnit = "Days",
            RelativeDirection = "FromNow"
        };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        Assert.That(captured, Is.Not.Null);
        Assert.That(captured!.ValueMode, Is.EqualTo(DateCriteriaValueMode.Relative));
        Assert.That(captured.RelativeCount, Is.EqualTo(7));
        Assert.That(captured.RelativeUnit, Is.EqualTo(RelativeDateUnit.Days));
        Assert.That(captured.RelativeDirection, Is.EqualTo(RelativeDateDirection.FromNow));
        Assert.That(captured.DateTimeValue, Is.Null);
    }

    [Test]
    public async Task CreateCriterionAsync_WithRelativeOnNonDateAttribute_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(20, "Department", AttributeDataType.Text);

        var request = new PredefinedSearchCriterionRequest
        {
            MetaverseAttributeId = 20,
            ComparisonType = "Equals",
            ValueMode = "Relative",
            RelativeCount = 7,
            RelativeUnit = "Days",
            RelativeDirection = "FromNow"
        };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    [Test]
    public async Task CreateCriterionAsync_WithRelativeMissingUnit_ReturnsBadRequestAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(22, "AccountExpiry", AttributeDataType.DateTime);

        var request = new PredefinedSearchCriterionRequest
        {
            MetaverseAttributeId = 22,
            ComparisonType = "LessThanOrEquals",
            ValueMode = "Relative",
            RelativeCount = 7,
            RelativeDirection = "FromNow"
        };
        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateCriterionAsync_WithUnknownGroup_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ComparisonType = "Equals", StringValue = "x" };
        var result = await _controller.CreateCriterionAsync(SearchId, groupId: 999, request);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task UpdateCriterionAsync_WithValidRequest_ReturnsOkAsync()
    {
        var existing = new PredefinedSearchCriteria { Id = 5, ComparisonType = SearchComparisonType.Equals, StringValue = "old" };
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup(existing));
        SetUpAttribute(20, "Department", AttributeDataType.Text);
        _mockSearchRepo.Setup(r => r.UpdatePredefinedSearchCriterionAsync(It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((PredefinedSearchCriteria c) => c);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ComparisonType = "Contains", StringValue = "new" };
        var result = await _controller.UpdateCriterionAsync(SearchId, GroupId, criterionId: 5, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = (PredefinedSearchCriteriaDto)((OkObjectResult)result).Value!;
        Assert.That(dto.ComparisonType, Is.EqualTo("Contains"));
        Assert.That(dto.StringValue, Is.EqualTo("new"));
    }

    [Test]
    public async Task UpdateCriterionAsync_CaseSensitiveOmitted_KeepsTheStoredSettingAsync()
    {
        // Set-JIMPredefinedSearchCriterion without -CaseSensitive used to reset an ignore-case criterion (#2051).
        var existing = new PredefinedSearchCriteria { Id = 5, ComparisonType = SearchComparisonType.Equals, StringValue = "old", CaseSensitive = false };
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup(existing));
        SetUpAttribute(20, "Department", AttributeDataType.Text);
        _mockSearchRepo.Setup(r => r.UpdatePredefinedSearchCriterionAsync(It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((PredefinedSearchCriteria c) => c);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ComparisonType = "Equals", StringValue = "new" };
        var result = await _controller.UpdateCriterionAsync(SearchId, GroupId, criterionId: 5, request);

        var dto = (PredefinedSearchCriteriaDto)((OkObjectResult)result).Value!;
        Assert.That(dto.CaseSensitive, Is.False);
    }

    [Test]
    public async Task UpdateCriterionAsync_CaseSensitiveSupplied_AppliesItAsync()
    {
        var existing = new PredefinedSearchCriteria { Id = 5, ComparisonType = SearchComparisonType.Equals, StringValue = "old", CaseSensitive = false };
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup(existing));
        SetUpAttribute(20, "Department", AttributeDataType.Text);
        _mockSearchRepo.Setup(r => r.UpdatePredefinedSearchCriterionAsync(It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((PredefinedSearchCriteria c) => c);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ComparisonType = "Equals", StringValue = "new", CaseSensitive = true };
        var result = await _controller.UpdateCriterionAsync(SearchId, GroupId, criterionId: 5, request);

        var dto = (PredefinedSearchCriteriaDto)((OkObjectResult)result).Value!;
        Assert.That(dto.CaseSensitive, Is.True);
    }

    [Test]
    public async Task UpdateCriterionAsync_WithUnknownCriterion_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(20, "Department", AttributeDataType.Text);

        var request = new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ComparisonType = "Equals", StringValue = "x" };
        var result = await _controller.UpdateCriterionAsync(SearchId, GroupId, criterionId: 999, request);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchCriterionAsync(It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    // ─── #3400: criteria on a date of the Metaverse Object ───

    private PredefinedSearchCriteria? CaptureCreatedCriterion()
    {
        var captured = new PredefinedSearchCriteria();
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchCriterionAsync(GroupId, It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((int _, PredefinedSearchCriteria c) =>
            {
                c.Id = 9;
                PredefinedSearchCriteriaDraft.Replace(captured, c);
                return c;
            });
        return captured;
    }

    [Test]
    public async Task CreateCriterionAsync_WithObjectDate_ReturnsItWithNoAttributeAsync()
    {
        var captured = CaptureCreatedCriterion()!;

        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, new PredefinedSearchCriterionRequest
        {
            ObjectProperty = "lastupdated",
            ComparisonType = "LessThan",
            ValueMode = "Relative",
            RelativeCount = 90,
            RelativeUnit = "Days",
            RelativeDirection = "Ago",
            StringValue = "stale",
            CaseSensitive = false
        }) as CreatedAtRouteResult;

        var dto = result?.Value as PredefinedSearchCriteriaDto;
        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((dto!.ObjectProperty, dto.MetaverseAttributeId, dto.MetaverseAttributeName, dto.AttributeDataType),
                Is.EqualTo(((string?)"LastUpdated", (int?)null, (string?)null, "DateTime")));
            Assert.That((captured.ObjectProperty, captured.MetaverseAttributeId, captured.ValueMode, captured.RelativeCount),
                Is.EqualTo(((MetaverseObjectProperty?)MetaverseObjectProperty.LastUpdated, (int?)null, DateCriteriaValueMode.Relative, (int?)90)));
            Assert.That((captured.StringValue, captured.CaseSensitive), Is.EqualTo(((string?)null, true)));
        }
    }

    [Test]
    public async Task CreateCriterionAsync_WithObjectDateAndAbsoluteValue_NormalisesToUtcAsync()
    {
        var captured = CaptureCreatedCriterion()!;

        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, new PredefinedSearchCriterionRequest
        {
            ObjectProperty = "Created",
            ComparisonType = "GreaterThanOrEquals",
            DateTimeValue = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Unspecified)
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
            Assert.That(captured.DateTimeValue, Is.EqualTo(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(captured.DateTimeValue?.Kind, Is.EqualTo(DateTimeKind.Utc));
        }
    }

    private static IEnumerable<TestCaseData> RefusedObjectDateCriteria()
    {
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { ComparisonType = "HasValue" }, "exactly one")
            .SetArgDisplayNames("neither");
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { MetaverseAttributeId = 20, ObjectProperty = "Created", ComparisonType = "HasValue" }, "exactly one")
            .SetArgDisplayNames("both");
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { ObjectProperty = "Deleted", ComparisonType = "HasValue" }, "'Deleted'")
            .SetArgDisplayNames("unknown date");
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { ObjectProperty = "2", ComparisonType = "HasValue" }, "'2'")
            .SetArgDisplayNames("numeric date");
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { ObjectProperty = "Created", ComparisonType = "Equals", DateTimeValue = DateTime.UtcNow }, "GreaterThanOrEquals")
            .SetArgDisplayNames("equals");
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { ObjectProperty = "LastUpdated", ComparisonType = "NotEquals", DateTimeValue = DateTime.UtcNow }, "HasNoValue")
            .SetArgDisplayNames("not equals");
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { ObjectProperty = "Created", ComparisonType = "Contains", StringValue = "x" }, "Created")
            .SetArgDisplayNames("text operator");
        yield return new TestCaseData(new PredefinedSearchCriterionRequest { ObjectProperty = "Created", ComparisonType = "LessThan" }, "DateTimeValue is required")
            .SetArgDisplayNames("no value");
    }

    [TestCaseSource(nameof(RefusedObjectDateCriteria))]
    public async Task CreateCriterionAsync_RefusedObjectDate_ReturnsBadRequestAndWritesNothingAsync(PredefinedSearchCriterionRequest request, string expectedInMessage)
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());
        SetUpAttribute(20, "Department", AttributeDataType.Text);

        var result = await _controller.CreateCriterionAsync(SearchId, GroupId, request);

        Assert.That(((result as BadRequestObjectResult)?.Value as ApiErrorResponse)?.Message, Does.Contain(expectedInMessage));
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()), Times.Never);
        _mockActivityRepo.Verify(r => r.CreateActivityAsync(It.IsAny<Activity>()), Times.Never);
    }

    [Test]
    public async Task UpdateCriterionAsync_FromAttributeToObjectDate_ReturnsItWithNoAttributeAsync()
    {
        var existing = new PredefinedSearchCriteria { Id = 5, MetaverseAttributeId = 20, ComparisonType = SearchComparisonType.Equals, StringValue = "old", CaseSensitive = false };
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup(existing));
        PredefinedSearchCriteria? saved = null;
        _mockSearchRepo.Setup(r => r.UpdatePredefinedSearchCriterionAsync(It.IsAny<PredefinedSearchCriteria>()))
            .ReturnsAsync((PredefinedSearchCriteria c) => saved = c);

        var result = await _controller.UpdateCriterionAsync(SearchId, GroupId, criterionId: 5,
            new PredefinedSearchCriterionRequest { ObjectProperty = "LastUpdated", ComparisonType = "HasNoValue" });

        var dto = (result as OkObjectResult)?.Value as PredefinedSearchCriteriaDto;
        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((dto!.ObjectProperty, dto.MetaverseAttributeId), Is.EqualTo(((string?)"LastUpdated", (int?)null)));
            Assert.That((saved?.MetaverseAttributeId, saved?.StringValue, saved?.CaseSensitive), Is.EqualTo(((int?)null, (string?)null, (bool?)true)));
        }
    }

    [Test]
    public async Task CreateAsync_WithAnObjectDateCriterion_SavesItWithTheSearchAsync()
    {
        SetUpAuthoring();
        PredefinedSearch? created = null;
        _mockSearchRepo.Setup(r => r.CreatePredefinedSearchAsync(It.IsAny<PredefinedSearch>(), PersonTypeId, It.IsAny<IReadOnlyList<int>>()))
            .Callback<PredefinedSearch, int, IReadOnlyList<int>>((search, _, _) =>
            {
                search.Id = 42;
                created = search;
            })
            .Returns(Task.CompletedTask);
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(42)).ReturnsAsync(BuildSearch(42, isEnabled: true));

        var result = await _controller.CreateAsync(WithGroup("All",
            new PredefinedSearchCriterionRequest { ObjectProperty = "Created", ComparisonType = "HasValue" }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
            var criterion = created?.CriteriaGroups.Single().ChildGroups.Single().Criteria.Single();
            Assert.That((criterion?.ObjectProperty, criterion?.MetaverseAttributeId),
                Is.EqualTo(((MetaverseObjectProperty?)MetaverseObjectProperty.Created, (int?)null)));
        }
    }

    [Test]
    public async Task UpdateAsync_DefaultSortByLastUpdated_SavesItAsync()
    {
        var existing = SetUpSearchWithColumns(42);

        var result = await _controller.UpdateAsync(42, new UpdatePredefinedSearchRequest
        {
            DefaultSort = new UpdatePredefinedSearchDefaultSortRequest { ObjectProperty = "lastUpdated", Descending = true }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<NoContentResult>());
            Assert.That((existing.DefaultSortProperty, existing.DefaultSortDescending),
                Is.EqualTo(((MetaverseObjectProperty?)MetaverseObjectProperty.LastUpdated, true)));
        }
    }

    // The portal saves through the application layer, so it keeps the rule there too.
    [TestCase(false, false, SearchComparisonType.HasValue, "exactly one", TestName = "CreatePredefinedSearchCriterionAsync_NamingNeither_IsRefusedAsync")]
    [TestCase(true, true, SearchComparisonType.HasValue, "exactly one", TestName = "CreatePredefinedSearchCriterionAsync_NamingBoth_IsRefusedAsync")]
    [TestCase(false, true, SearchComparisonType.Equals, "Equals", TestName = "CreatePredefinedSearchCriterionAsync_EqualsOnAnObjectDate_IsRefusedAsync")]
    public void CreatePredefinedSearchCriterionAsync_Unusable_IsRefused(bool attribute, bool objectDate, SearchComparisonType op, string expectedInMessage)
    {
        var criterion = new PredefinedSearchCriteria
        {
            MetaverseAttributeId = attribute ? 20 : null,
            ObjectProperty = objectDate ? MetaverseObjectProperty.Created : null,
            ComparisonType = op,
            DateTimeValue = DateTime.UtcNow
        };

        var error = Assert.ThrowsAsync<ArgumentException>(() => _application.Search.CreatePredefinedSearchCriterionAsync(GroupId, criterion));

        Assert.That(error!.Message, Does.Contain(expectedInMessage));
        _mockSearchRepo.Verify(r => r.CreatePredefinedSearchCriterionAsync(It.IsAny<int>(), It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    [Test]
    public void UpdatePredefinedSearchCriterionAsync_NamingNeither_IsRefused()
    {
        var criterion = new PredefinedSearchCriteria { Id = 5, ComparisonType = SearchComparisonType.HasValue };

        Assert.ThrowsAsync<ArgumentException>(() => _application.Search.UpdatePredefinedSearchCriterionAsync(criterion));

        _mockSearchRepo.Verify(r => r.UpdatePredefinedSearchCriterionAsync(It.IsAny<PredefinedSearchCriteria>()), Times.Never);
    }

    [Test]
    public async Task DeleteCriterionAsync_WithExistingCriterion_ReturnsNoContentAsync()
    {
        var existing = new PredefinedSearchCriteria { Id = 5, ComparisonType = SearchComparisonType.Equals, StringValue = "x" };
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup(existing));
        _mockSearchRepo.Setup(r => r.DeletePredefinedSearchCriterionAsync(5)).ReturnsAsync(true);

        var result = await _controller.DeleteCriterionAsync(SearchId, GroupId, criterionId: 5);

        Assert.That(result, Is.InstanceOf<NoContentResult>());
        _mockSearchRepo.Verify(r => r.DeletePredefinedSearchCriterionAsync(5), Times.Once);
    }

    [Test]
    public async Task DeleteCriterionAsync_WithUnknownCriterion_ReturnsNotFoundAsync()
    {
        _mockSearchRepo.Setup(r => r.GetPredefinedSearchAsync(SearchId)).ReturnsAsync(BuildSearchWithGroup());

        var result = await _controller.DeleteCriterionAsync(SearchId, GroupId, criterionId: 999);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
        _mockSearchRepo.Verify(r => r.DeletePredefinedSearchCriterionAsync(It.IsAny<int>()), Times.Never);
    }
}
