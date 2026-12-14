// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Application.Expressions;
using JIM.Application.Services;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using JIM.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

[TestFixture]
public class CsoDetailAndPaginationTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepo = null!;
    private Mock<IMetaverseRepository> _mockMetaverseRepo = null!;
    private Mock<IActivityRepository> _mockActivityRepo = null!;
    private Mock<IApiKeyRepository> _mockApiKeyRepo = null!;
    private Mock<ILogger<SynchronisationController>> _mockLogger = null!;
    private Mock<ICredentialProtectionService> _mockCredentialProtection = null!;
    private IExpressionEvaluator _expressionEvaluator = null!;
    private JimApplication _application = null!;
    private SynchronisationController _controller = null!;
    private InMemoryServiceSettingsRepository _serviceSettings = null!;
    private JIM.InMemoryData.SyncRepository _syncRepository = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepo = new Mock<IConnectedSystemRepository>();
        _mockMetaverseRepo = new Mock<IMetaverseRepository>();
        _mockActivityRepo = new Mock<IActivityRepository>();
        _mockApiKeyRepo = new Mock<IApiKeyRepository>();
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepo.Object);
        _mockRepository.Setup(r => r.Metaverse).Returns(_mockMetaverseRepo.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepo.Object);
        _mockRepository.Setup(r => r.ApiKeys).Returns(_mockApiKeyRepo.Object);
        _mockLogger = new Mock<ILogger<SynchronisationController>>();
        _mockCredentialProtection = new Mock<ICredentialProtectionService>();
        _expressionEvaluator = new DynamicExpressoEvaluator();
        // Feature flags off unless a test switches one on; the Exchange queue in memory.
        _serviceSettings = new InMemoryServiceSettingsRepository();
        _mockRepository.Setup(r => r.ServiceSettings).Returns(() => _serviceSettings);
        _mockActivityRepo.Setup(r => r.GetExchangeChangeEventsAsync(It.IsAny<IReadOnlyCollection<Guid>>())).ReturnsAsync([]);
        _syncRepository = new JIM.InMemoryData.SyncRepository();
        _application = new JimApplication(_mockRepository.Object, _syncRepository);
        _controller = new SynchronisationController(_mockLogger.Object, _application, _expressionEvaluator, _mockCredentialProtection.Object);

        var apiKeyId = Guid.NewGuid();
        var testApiKey = new JIM.Models.Security.ApiKey
        {
            Id = apiKeyId,
            Name = "TestApiKey",
            KeyHash = "test-hash",
            KeyPrefix = "test",
            IsEnabled = true,
            Created = DateTime.UtcNow
        };

        _mockApiKeyRepo.Setup(r => r.GetByIdAsync(apiKeyId)).ReturnsAsync(testApiKey);

        var claims = new List<Claim>
        {
            new Claim("auth_method", "api_key"),
            new Claim(ClaimTypes.NameIdentifier, apiKeyId.ToString()),
            new Claim(ClaimTypes.Name, "TestApiKey")
        };
        var identity = new ClaimsIdentity(claims, "ApiKey");
        var principal = new ClaimsPrincipal(identity);

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    #region GetConnectedSystemObjectAsync: export rule relationships

    [Test]
    public async Task GetConnectedSystemObjectAsync_ObjectHasExportRuleRelationships_ReturnsThemOnTheDtoAsync()
    {
        const int csId = 1;
        var cso = CreateTestCso(Guid.NewGuid(), csId);
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectDetailAsync(csId, cso.Id, CsoAttributeLoadStrategy.CappedMva))
            .ReturnsAsync(new CsoDetailResult { ConnectedSystemObject = cso, AttributeValueTotalCounts = new Dictionary<string, int>() });
        var recorded = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectExportRuleSourceAsync(cso.Id))
            .ReturnsAsync(new ConnectedSystemObjectExportRuleSource
            {
                ConnectedSystemId = csId, ConnectedSystemObjectTypeId = 5, MetaverseObjectTypeId = 2,
                Coverage = [new ExportRuleCoverageEntry(9, recorded)], QueuedChangeType = PendingExportChangeType.Delete
            });
        _mockConnectedSystemRepo
            .Setup(r => r.GetSyncRuleHeadersAsync(2, JIM.Models.Logic.SyncRuleDirection.Export))
            .ReturnsAsync(new List<JIM.Models.Logic.DTOs.SyncRuleHeader>
            {
                new()
                {
                    Id = 9, Name = "Add attributes", Direction = JIM.Models.Logic.SyncRuleDirection.Export, Enabled = true,
                    ConnectedSystemId = csId, ConnectedSystemObjectTypeId = 5, MetaverseObjectTypeId = 2,
                    OutboundDeprovisionAction = OutboundDeprovisionAction.Delete
                }
            });

        var result = await _controller.GetConnectedSystemObjectAsync(csId, cso.Id) as OkObjectResult;

        var relationships = (result?.Value as ConnectedSystemObjectDetailDto)?.ExportRuleRelationships;
        Assert.That(relationships, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(relationships![0].SyncRuleId, Is.EqualTo(9));
            Assert.That(relationships[0].SyncRuleName, Is.EqualTo("Add attributes"));
            Assert.That(relationships[0].Relationship, Is.EqualTo(ExportRuleRelationship.Covers));
            Assert.That(relationships[0].Since, Is.EqualTo(recorded));
            Assert.That(relationships[0].DeprovisioningAction, Is.EqualTo(OutboundDeprovisionAction.Delete));
            Assert.That(relationships[0].QueuedDeprovisioning, Is.EqualTo(PendingExportChangeType.Delete));
        }
    }

    [Test]
    public async Task GetConnectedSystemObjectAsync_ObjectNotJoined_ReturnsEmptyExportRuleRelationshipsAsync()
    {
        const int csId = 1;
        var cso = CreateTestCso(Guid.NewGuid(), csId);
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectDetailAsync(csId, cso.Id, CsoAttributeLoadStrategy.CappedMva))
            .ReturnsAsync(new CsoDetailResult { ConnectedSystemObject = cso, AttributeValueTotalCounts = new Dictionary<string, int>() });
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectExportRuleSourceAsync(cso.Id))
            .ReturnsAsync(new ConnectedSystemObjectExportRuleSource { ConnectedSystemId = csId, ConnectedSystemObjectTypeId = 5 });

        var result = await _controller.GetConnectedSystemObjectAsync(csId, cso.Id) as OkObjectResult;

        Assert.That((result?.Value as ConnectedSystemObjectDetailDto)?.ExportRuleRelationships, Is.Empty);
    }

    #endregion

    #region GetConnectedSystemObjectAsync: the Exchange recipient (#2021, Phase 6)

    [Test]
    public async Task GetConnectedSystemObjectAsync_ExchangeRecipientsOn_ReturnsTheAccountsDeclaredAndImportedStateAsync()
    {
        _serviceSettings = InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled();
        var (csId, cso) = ArrangeObjectWithAQueuedMailbox();

        var result = await _controller.GetConnectedSystemObjectAsync(csId, cso.Id) as OkObjectResult;

        var recipient = (result?.Value as ConnectedSystemObjectDetailDto)?.ExchangeRecipient;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recipient, Is.Not.Null);
            Assert.That(recipient!.Declared.RecipientType, Is.EqualTo("Mailbox"));
            Assert.That(recipient.Imported.RecipientType, Is.Null, "not a recipient until an import shows one");
            Assert.That(recipient.QueuedChange?.State, Is.EqualTo(ExchangeChangeState.Queued));
            Assert.That(recipient.IsInStep, Is.False);
        }
    }

    private (int ConnectedSystemId, ConnectedSystemObject Cso) ArrangeObjectWithAQueuedMailbox()
    {
        const int csId = 1;
        var cso = CreateTestCso(Guid.NewGuid(), csId);
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectDetailAsync(csId, cso.Id, CsoAttributeLoadStrategy.CappedMva))
            .ReturnsAsync(new CsoDetailResult { ConnectedSystemObject = cso, AttributeValueTotalCounts = new Dictionary<string, int>() });
        _syncRepository.SeedConnectedSystemObject(cso);

        var recipientType = new ConnectedSystemObjectTypeAttribute
        {
            Id = 3, Name = JIM.Models.Exchange.ExchangeRecipientAttributes.RecipientType, Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued, IsConnectorDefined = true
        };
        _syncRepository.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(), ConnectedSystemId = csId, ConnectedSystemObjectId = cso.Id, ConnectedSystemObject = cso,
            ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Exported,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.NewGuid(), Attribute = recipientType, AttributeId = 3, StringValue = "Mailbox",
                    ChangeType = PendingExportAttributeChangeType.Add, Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
                    ExportAttemptCount = 1, AwaitsExchange = true
                }
            ]
        });

        var changeActivity = new JIM.Models.Activities.Activity
        {
            Id = Guid.NewGuid(), TargetType = JIM.Models.Activities.ActivityTargetType.ExchangeRecipient,
            TargetOperationType = JIM.Models.Activities.ActivityTargetOperationType.SetExchangeRecipient, TargetContext = "Mailbox",
            Status = JIM.Models.Activities.ActivityStatus.Complete, Created = DateTime.UtcNow
        };
        _mockActivityRepo.Setup(r => r.GetActivityAsync(changeActivity.Id)).ReturnsAsync(changeActivity);
        _syncRepository.StageExchangeChangesAsync([new PendingExchangeChange
        {
            ConnectedSystemId = csId, ConnectedSystemObjectId = cso.Id, RecipientType = "Mailbox", CreatedAt = DateTime.UtcNow, ActivityId = changeActivity.Id
        }]).GetAwaiter().GetResult();

        return (csId, cso);
    }

    #endregion

    #region GetConnectedSystemObjectAsync (detail endpoint with CappedMva)

    [Test]
    public async Task GetConnectedSystemObjectAsync_WithValidId_ReturnsOkWithDetailResultAsync()
    {
        var csId = 1;
        var csoId = Guid.NewGuid();
        var cso = CreateTestCso(csoId, csId);
        var detailResult = new CsoDetailResult
        {
            ConnectedSystemObject = cso,
            AttributeValueTotalCounts = new Dictionary<string, int>
            {
                { "member", 10247 },
                { "displayName", 1 }
            }
        };

        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectDetailAsync(csId, csoId, CsoAttributeLoadStrategy.CappedMva))
            .ReturnsAsync(detailResult);

        var result = await _controller.GetConnectedSystemObjectAsync(csId, csoId);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var okResult = (OkObjectResult)result;
        var dto = okResult.Value as ConnectedSystemObjectDetailDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Id, Is.EqualTo(csoId));
        Assert.That(dto.AttributeValueSummaries, Is.Not.Null);
        Assert.That(dto.AttributeValueSummaries!.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task GetConnectedSystemObjectAsync_WithInvalidId_ReturnsNotFoundAsync()
    {
        var csId = 1;
        var csoId = Guid.NewGuid();

        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectDetailAsync(csId, csoId, CsoAttributeLoadStrategy.CappedMva))
            .ReturnsAsync((CsoDetailResult?)null);

        var result = await _controller.GetConnectedSystemObjectAsync(csId, csoId);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task GetConnectedSystemObjectAsync_UsesCappedMvaStrategyAsync()
    {
        var csId = 1;
        var csoId = Guid.NewGuid();

        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemObjectDetailAsync(csId, csoId, CsoAttributeLoadStrategy.CappedMva))
            .ReturnsAsync((CsoDetailResult?)null);

        await _controller.GetConnectedSystemObjectAsync(csId, csoId);

        _mockConnectedSystemRepo.Verify(
            r => r.GetConnectedSystemObjectDetailAsync(csId, csoId, CsoAttributeLoadStrategy.CappedMva),
            Times.Once);
    }

    #endregion

    #region GetAttributeValuesPagedAsync (paginated endpoint)

    [Test]
    public async Task GetAttributeValuesPagedAsync_WithValidRequest_ReturnsOkWithPaginatedResponseAsync()
    {
        var csId = 1;
        var csoId = Guid.NewGuid();
        var attributeName = "member";
        var memberAttr = new ConnectedSystemObjectTypeAttribute { Id = 1, Name = "member", AttributePlurality = AttributePlurality.MultiValued };

        var values = Enumerable.Range(0, 3).Select(i => new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            Attribute = memberAttr,
            StringValue = $"CN=User{i}"
        }).ToList();

        _mockConnectedSystemRepo
            .Setup(r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 1, 50, null))
            .ReturnsAsync(new PagedResultSet<ConnectedSystemObjectAttributeValue>
            {
                Results = values,
                TotalResults = 10247,
                CurrentPage = 1,
                PageSize = 50
            });

        var result = await _controller.GetAttributeValuesPagedAsync(csId, csoId, attributeName);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var okResult = (OkObjectResult)result;
        var response = okResult.Value as PaginatedResponse<ConnectedSystemObjectAttributeValueDto>;
        Assert.That(response, Is.Not.Null);
        Assert.That(response!.TotalCount, Is.EqualTo(10247));
        Assert.That(response.Page, Is.EqualTo(1));
        Assert.That(response.PageSize, Is.EqualTo(50));
        Assert.That(response.Items.Count(), Is.EqualTo(3));
    }

    [Test]
    public async Task GetAttributeValuesPagedAsync_WithSearchText_PassesSearchToRepositoryAsync()
    {
        var csoId = Guid.NewGuid();
        var attributeName = "member";

        _mockConnectedSystemRepo
            .Setup(r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 1, 50, "smith"))
            .ReturnsAsync(new PagedResultSet<ConnectedSystemObjectAttributeValue>
            {
                Results = new List<ConnectedSystemObjectAttributeValue>(),
                TotalResults = 0,
                CurrentPage = 1,
                PageSize = 50
            });

        await _controller.GetAttributeValuesPagedAsync(1, csoId, attributeName, search: "smith");

        _mockConnectedSystemRepo.Verify(
            r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 1, 50, "smith"),
            Times.Once);
    }

    [Test]
    public async Task GetAttributeValuesPagedAsync_WithCustomPagination_PassesCorrectParametersAsync()
    {
        var csoId = Guid.NewGuid();
        var attributeName = "member";

        _mockConnectedSystemRepo
            .Setup(r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 3, 25, null))
            .ReturnsAsync(new PagedResultSet<ConnectedSystemObjectAttributeValue>
            {
                Results = new List<ConnectedSystemObjectAttributeValue>(),
                TotalResults = 0,
                CurrentPage = 3,
                PageSize = 25
            });

        await _controller.GetAttributeValuesPagedAsync(1, csoId, attributeName, page: 3, pageSize: 25);

        _mockConnectedSystemRepo.Verify(
            r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 3, 25, null),
            Times.Once);
    }

    [Test]
    public async Task GetAttributeValuesPagedAsync_WithPageSizeOver100_ClampsTo100Async()
    {
        var csoId = Guid.NewGuid();
        var attributeName = "member";

        _mockConnectedSystemRepo
            .Setup(r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 1, 100, null))
            .ReturnsAsync(new PagedResultSet<ConnectedSystemObjectAttributeValue>
            {
                Results = new List<ConnectedSystemObjectAttributeValue>(),
                TotalResults = 0,
                CurrentPage = 1,
                PageSize = 100
            });

        await _controller.GetAttributeValuesPagedAsync(1, csoId, attributeName, pageSize: 500);

        _mockConnectedSystemRepo.Verify(
            r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 1, 100, null),
            Times.Once);
    }

    [Test]
    public async Task GetAttributeValuesPagedAsync_WithNegativePage_DefaultsTo1Async()
    {
        var csoId = Guid.NewGuid();
        var attributeName = "member";

        _mockConnectedSystemRepo
            .Setup(r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 1, 50, null))
            .ReturnsAsync(new PagedResultSet<ConnectedSystemObjectAttributeValue>
            {
                Results = new List<ConnectedSystemObjectAttributeValue>(),
                TotalResults = 0,
                CurrentPage = 1,
                PageSize = 50
            });

        await _controller.GetAttributeValuesPagedAsync(1, csoId, attributeName, page: -1);

        _mockConnectedSystemRepo.Verify(
            r => r.GetAttributeValuesPagedAsync(csoId, attributeName, 1, 50, null),
            Times.Once);
    }

    #endregion

    #region ConnectedSystemObjectDetailDto.FromDetailResult

    [Test]
    public void FromDetailResult_WithCappedMva_PopulatesAttributeValueSummaries()
    {
        var csoId = Guid.NewGuid();
        var cso = CreateTestCso(csoId, 1);
        var memberAttr = new ConnectedSystemObjectTypeAttribute { Id = 2, Name = "member", AttributePlurality = AttributePlurality.MultiValued };

        // Add 5 member values (simulating capped from 10247)
        for (var i = 0; i < 5; i++)
        {
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                Attribute = memberAttr,
                StringValue = $"CN=User{i}"
            });
        }

        var detailResult = new CsoDetailResult
        {
            ConnectedSystemObject = cso,
            AttributeValueTotalCounts = new Dictionary<string, int>
            {
                { "displayName", 1 },
                { "member", 10247 }
            }
        };

        var dto = ConnectedSystemObjectDetailDto.FromDetailResult(detailResult);

        Assert.That(dto.AttributeValueSummaries, Is.Not.Null);
        Assert.That(dto.AttributeValueSummaries!.Count, Is.EqualTo(2));

        var memberSummary = dto.AttributeValueSummaries.Single(s => s.AttributeName == "member");
        Assert.That(memberSummary.TotalCount, Is.EqualTo(10247));
        Assert.That(memberSummary.ReturnedCount, Is.EqualTo(5));
        Assert.That(memberSummary.HasMore, Is.True);

        var displayNameSummary = dto.AttributeValueSummaries.Single(s => s.AttributeName == "displayName");
        Assert.That(displayNameSummary.TotalCount, Is.EqualTo(1));
        Assert.That(displayNameSummary.ReturnedCount, Is.EqualTo(1));
        Assert.That(displayNameSummary.HasMore, Is.False);
    }

    [Test]
    public void FromDetailResult_WithEmptyTotalCounts_DoesNotPopulateSummaries()
    {
        var cso = CreateTestCso(Guid.NewGuid(), 1);
        var detailResult = new CsoDetailResult
        {
            ConnectedSystemObject = cso,
            AttributeValueTotalCounts = new Dictionary<string, int>()
        };

        var dto = ConnectedSystemObjectDetailDto.FromDetailResult(detailResult);

        Assert.That(dto.AttributeValueSummaries, Is.Null);
    }

    [Test]
    public void FromDetailResult_MapsEntityPropertiesCorrectly()
    {
        var csoId = Guid.NewGuid();
        var cso = CreateTestCso(csoId, 1);
        var detailResult = new CsoDetailResult
        {
            ConnectedSystemObject = cso,
            AttributeValueTotalCounts = new Dictionary<string, int>()
        };

        var dto = ConnectedSystemObjectDetailDto.FromDetailResult(detailResult);

        Assert.That(dto.Id, Is.EqualTo(csoId));
        Assert.That(dto.ConnectedSystemId, Is.EqualTo(1));
        Assert.That(dto.TypeName, Is.EqualTo("User"));
        Assert.That(dto.Status, Is.EqualTo(ConnectedSystemObjectStatus.Normal));
    }

    [Test]
    public void FromDetailResult_SummariesAreSortedByAttributeName()
    {
        var cso = CreateTestCso(Guid.NewGuid(), 1);
        var detailResult = new CsoDetailResult
        {
            ConnectedSystemObject = cso,
            AttributeValueTotalCounts = new Dictionary<string, int>
            {
                { "zebra", 5 },
                { "alpha", 3 },
                { "member", 100 }
            }
        };

        var dto = ConnectedSystemObjectDetailDto.FromDetailResult(detailResult);

        Assert.That(dto.AttributeValueSummaries, Is.Not.Null);
        var names = dto.AttributeValueSummaries!.Select(s => s.AttributeName).ToList();
        Assert.That(names, Is.EqualTo(new List<string> { "alpha", "member", "zebra" }));
    }

    #endregion

    #region CsoAttributeLoadStrategy enum

    [Test]
    public void CsoAttributeLoadStrategy_HasExpectedValues()
    {
        Assert.That(Enum.IsDefined(typeof(CsoAttributeLoadStrategy), CsoAttributeLoadStrategy.All));
        Assert.That(Enum.IsDefined(typeof(CsoAttributeLoadStrategy), CsoAttributeLoadStrategy.CappedMva));
        Assert.That((int)CsoAttributeLoadStrategy.All, Is.EqualTo(0));
        Assert.That((int)CsoAttributeLoadStrategy.CappedMva, Is.EqualTo(1));
    }

    #endregion

    #region GetConnectorSpaceCountAsync tests

    [Test]
    public async Task GetConnectorSpaceCountAsync_ReturnsOkWithIntAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectCountAsync(1, It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(500);

        var result = await _controller.GetConnectorSpaceCountAsync(1);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var okResult = (OkObjectResult)result;
        Assert.That(okResult.Value, Is.EqualTo(500));
    }

    [Test]
    public async Task GetConnectorSpaceCountAsync_WithObjectTypeFilter_PassesToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectCountAsync(1, 3, It.IsAny<int?>()))
            .ReturnsAsync(150);

        await _controller.GetConnectorSpaceCountAsync(1, objectTypeId: 3);

        _mockConnectedSystemRepo.Verify(r => r.GetConnectedSystemObjectCountAsync(1, 3, It.IsAny<int?>()), Times.Once);
    }

    [Test]
    public async Task GetConnectorSpaceCountAsync_WithPartitionFilter_PassesToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectCountAsync(1, It.IsAny<int?>(), 7))
            .ReturnsAsync(80);

        await _controller.GetConnectorSpaceCountAsync(1, partitionId: 7);

        _mockConnectedSystemRepo.Verify(r => r.GetConnectedSystemObjectCountAsync(1, It.IsAny<int?>(), 7), Times.Once);
    }

    [Test]
    public async Task GetConnectorSpaceCountAsync_WithAllFilters_PassesAllToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectCountAsync(1, 3, 7))
            .ReturnsAsync(25);

        var result = await _controller.GetConnectorSpaceCountAsync(1, objectTypeId: 3, partitionId: 7) as OkObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Value, Is.EqualTo(25));
    }

    #endregion

    #region GetPendingExportsCountAsync tests

    [Test]
    public async Task GetPendingExportsCountAsync_ReturnsOkWithIntAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportsFilteredCountAsync(1, null, null, false))
            .ReturnsAsync(100);

        var result = await _controller.GetPendingExportsCountAsync(1);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var okResult = (OkObjectResult)result;
        Assert.That(okResult.Value, Is.EqualTo(100));
    }

    [Test]
    public async Task GetPendingExportsCountAsync_WithChangeTypeFilter_PassesToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportsFilteredCountAsync(
                1, PendingExportChangeType.Create, It.IsAny<PendingExportStatus?>(), It.IsAny<bool>()))
            .ReturnsAsync(30);

        await _controller.GetPendingExportsCountAsync(1, changeType: PendingExportChangeType.Create);

        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportsFilteredCountAsync(
            1, PendingExportChangeType.Create, It.IsAny<PendingExportStatus?>(), It.IsAny<bool>()), Times.Once);
    }

    [Test]
    public async Task GetPendingExportsCountAsync_WithStatusFilter_PassesToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportsFilteredCountAsync(
                1, It.IsAny<PendingExportChangeType?>(), PendingExportStatus.Parked, It.IsAny<bool>()))
            .ReturnsAsync(5);

        await _controller.GetPendingExportsCountAsync(1, status: PendingExportStatus.Parked);

        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportsFilteredCountAsync(
            1, It.IsAny<PendingExportChangeType?>(), PendingExportStatus.Parked, It.IsAny<bool>()), Times.Once);
    }

    /// <summary>
    /// A failing Pending Export (#2119) stays Pending, so the failing filter is its own flag rather than a status.
    /// </summary>
    [Test]
    public async Task GetPendingExportsCountAsync_WithFailingFilter_PassesToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportsFilteredCountAsync(1, null, null, true))
            .ReturnsAsync(7);

        var result = await _controller.GetPendingExportsCountAsync(1, failing: true) as OkObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Value, Is.EqualTo(7));
        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportsFilteredCountAsync(1, null, null, true), Times.Once);
    }

    [Test]
    public async Task GetPendingExportsAsync_WithFailingFilter_PassesToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportHeadersAsync(
                1, 1, 50, null, null, null, true, true, null))
            .ReturnsAsync(new PagedResultSet<PendingExportHeader> { Results = [], TotalResults = 0, CurrentPage = 1, PageSize = 50 });

        await _controller.GetPendingExportsAsync(1, failing: true);

        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportHeadersAsync(
            1, 1, 50, null, null, null, true, true, null), Times.Once);
    }

    [Test]
    public async Task GetPendingExportsAsync_WithChangeTypeAndStatusFilters_PassesBothToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportHeadersAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IEnumerable<PendingExportStatus>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<IEnumerable<PendingExportChangeType>?>()))
            .ReturnsAsync(new PagedResultSet<PendingExportHeader> { Results = [], TotalResults = 0, CurrentPage = 1, PageSize = 50 });

        await _controller.GetPendingExportsAsync(1, changeType: PendingExportChangeType.Delete, status: PendingExportStatus.Pending);

        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportHeadersAsync(
            1, 1, 50,
            It.Is<IEnumerable<PendingExportStatus>?>(s => s != null && s.SequenceEqual(new[] { PendingExportStatus.Pending })),
            null, null, true, false,
            It.Is<IEnumerable<PendingExportChangeType>?>(c => c != null && c.SequenceEqual(new[] { PendingExportChangeType.Delete }))),
            Times.Once);
    }

    [Test]
    public async Task GetPendingExportsAsync_WithNoFilters_PassesNoChangeTypeOrStatusAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportHeadersAsync(
                1, 1, 50, null, null, null, true, false, null))
            .ReturnsAsync(new PagedResultSet<PendingExportHeader> { Results = [], TotalResults = 0, CurrentPage = 1, PageSize = 50 });

        await _controller.GetPendingExportsAsync(1);

        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportHeadersAsync(
            1, 1, 50, null, null, null, true, false, null), Times.Once);
    }

    [Test]
    public async Task GetPendingExportsCountAsync_WithAllFilters_PassesAllToRepositoryAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetPendingExportsFilteredCountAsync(
                1, PendingExportChangeType.Update, PendingExportStatus.Pending, false))
            .ReturnsAsync(12);

        var result = await _controller.GetPendingExportsCountAsync(
            1, changeType: PendingExportChangeType.Update, status: PendingExportStatus.Pending) as OkObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Value, Is.EqualTo(12));
    }

    /// <summary>
    /// Incomplete is the status of a Pending Export still being written (#2919), which no list or count returns, so
    /// asking for it could only ever answer nothing: the request is refused rather than answered with an empty result
    /// that reads as "none queued".
    /// </summary>
    [Test]
    public async Task GetPendingExportsCountAsync_WithIncompleteStatus_ReturnsBadRequestAsync()
    {
        var result = await _controller.GetPendingExportsCountAsync(1, status: PendingExportStatus.Incomplete);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportsFilteredCountAsync(
            It.IsAny<int>(), It.IsAny<PendingExportChangeType?>(), It.IsAny<PendingExportStatus?>(), It.IsAny<bool>()), Times.Never);
    }

    /// <inheritdoc cref="GetPendingExportsCountAsync_WithIncompleteStatus_ReturnsBadRequestAsync"/>
    [Test]
    public async Task GetPendingExportsAsync_WithIncompleteStatus_ReturnsBadRequestAsync()
    {
        var result = await _controller.GetPendingExportsAsync(1, status: PendingExportStatus.Incomplete);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.GetPendingExportHeadersAsync(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IEnumerable<PendingExportStatus>?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IEnumerable<PendingExportChangeType>?>()), Times.Never);
    }

    #endregion

    private ConnectedSystemObject CreateTestCso(Guid id, int connectedSystemId)
    {
        var displayNameAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 1,
            Name = "displayName",
            AttributePlurality = AttributePlurality.SingleValued
        };

        var cso = new ConnectedSystemObject
        {
            Id = id,
            ConnectedSystemId = connectedSystemId,
            ConnectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "TestCS" },
            Type = new ConnectedSystemObjectType { Id = 1, Name = "User" },
            TypeId = 1,
            Status = ConnectedSystemObjectStatus.Normal,
            JoinType = ConnectedSystemObjectJoinType.NotJoined,
            Created = DateTime.UtcNow,
            AttributeValues = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    Attribute = displayNameAttr,
                    StringValue = "Test User"
                }
            }
        };

        return cso;
    }

    #region GetConnectedSystemObjectChangeHistoryAsync tests

    [Test]
    public async Task GetConnectedSystemObjectChangeHistoryAsync_UnknownId_ReturnsNotFoundAsync()
    {
        var connectedSystemId = 1;
        var csoId = Guid.NewGuid();
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectAsync(connectedSystemId, csoId))
            .ReturnsAsync((ConnectedSystemObject?)null);

        var result = await _controller.GetConnectedSystemObjectChangeHistoryAsync(
            connectedSystemId, csoId, new PaginationRequest { Page = 1, PageSize = 50 });

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.GetCsoChangeHistoryAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Test]
    public async Task GetConnectedSystemObjectChangeHistoryAsync_KnownId_ReturnsPaginatedResponseAsync()
    {
        var connectedSystemId = 1;
        var csoId = Guid.NewGuid();
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectAsync(connectedSystemId, csoId))
            .ReturnsAsync(CreateTestCso(csoId, connectedSystemId));

        var dtoRows = new List<CsoChangeHistoryDto>
        {
            new CsoChangeHistoryDto { Id = Guid.NewGuid(), ChangeTime = DateTime.UtcNow, InitiatedByName = "Sync" },
            new CsoChangeHistoryDto { Id = Guid.NewGuid(), ChangeTime = DateTime.UtcNow.AddMinutes(-1), InitiatedByName = "Sync" }
        };
        _mockConnectedSystemRepo.Setup(r => r.GetCsoChangeHistoryAsync(csoId, 1, 50))
            .ReturnsAsync((dtoRows, 2));

        var result = await _controller.GetConnectedSystemObjectChangeHistoryAsync(
            connectedSystemId, csoId, new PaginationRequest { Page = 1, PageSize = 50 }) as OkObjectResult;
        var response = result?.Value as PaginatedResponse<CsoChangeHistoryDto>;

        Assert.That(response, Is.Not.Null);
        Assert.That(response!.Items.Count(), Is.EqualTo(2));
        Assert.That(response!.TotalCount, Is.EqualTo(2));
        Assert.That(response!.Page, Is.EqualTo(1));
        Assert.That(response!.PageSize, Is.EqualTo(50));
    }

    [Test]
    public async Task GetConnectedSystemObjectChangeHistoryAsync_PassesPaginationToRepositoryAsync()
    {
        var connectedSystemId = 1;
        var csoId = Guid.NewGuid();
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectAsync(connectedSystemId, csoId))
            .ReturnsAsync(CreateTestCso(csoId, connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetCsoChangeHistoryAsync(csoId, It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((new List<CsoChangeHistoryDto>(), 0));

        await _controller.GetConnectedSystemObjectChangeHistoryAsync(
            connectedSystemId, csoId, new PaginationRequest { Page = 3, PageSize = 25 });

        _mockConnectedSystemRepo.Verify(r => r.GetCsoChangeHistoryAsync(csoId, 3, 25), Times.Once);
    }

    [Test]
    public async Task GetConnectedSystemObjectChangeHistoryAsync_EmptyHistory_ReturnsZeroTotalCountAsync()
    {
        var connectedSystemId = 1;
        var csoId = Guid.NewGuid();
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectAsync(connectedSystemId, csoId))
            .ReturnsAsync(CreateTestCso(csoId, connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetCsoChangeHistoryAsync(csoId, 1, 50))
            .ReturnsAsync((new List<CsoChangeHistoryDto>(), 0));

        var result = await _controller.GetConnectedSystemObjectChangeHistoryAsync(
            connectedSystemId, csoId, new PaginationRequest { Page = 1, PageSize = 50 }) as OkObjectResult;
        var response = result?.Value as PaginatedResponse<CsoChangeHistoryDto>;

        Assert.That(response, Is.Not.Null);
        Assert.That(response!.TotalCount, Is.EqualTo(0));
        Assert.That(response!.Items.Count(), Is.EqualTo(0));
    }

    #endregion
}
