// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Connectors;
using JIM.Data;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using Moq;
using NUnit.Framework;
using SyncRepository = JIM.InMemoryData.SyncRepository;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// How a synchronisation learns the export settling window of each Connected System it exports to (#3210). The window is
/// a property of the Connector, so it is asked of the Connector: the application builds one from each target's Connector
/// Definition, reads what it declares, and never connects it. The export evaluation cache turns each window into the
/// instant the whole run judges settling from, so every page, the Drift Detection of the system being synchronised and
/// the synchronisation preview all hold the same changes.
/// </summary>
[TestFixture]
public class ExportSettlingWindowResolutionTests
{
    private const int EntraId = 3;
    private const int Directory = 4;
    private const int SecondTenant = 5;
    private const string EventuallyConsistentDefinition = "Eventually Consistent Connector";
    private const string ConsistentDefinition = "Consistent Connector";

    [Test]
    public void GetExportSettlingWindows_BuiltInConnectors_OnlyTheEntraIdConnectorDeclaresOne()
    {
        var jim = new JimApplication(Mock.Of<IRepository>(), syncRepository: new SyncRepository());

        var windows = jim.ConnectedSystems.GetExportSettlingWindows(new Dictionary<int, string>
        {
            [EntraId] = ConnectorConstants.GraphConnectorName,
            [Directory] = ConnectorConstants.LdapConnectorName,
            [SecondTenant] = ConnectorConstants.GraphConnectorName,
            [6] = ConnectorConstants.FileConnectorName,
            [7] = ConnectorConstants.SqlConnectorName,
            [8] = ConnectorConstants.ScimClientConnectorName
        });

        Assert.That(windows, Is.EquivalentTo(new Dictionary<int, TimeSpan>
        {
            [EntraId] = TimeSpan.FromMinutes(10),
            [SecondTenant] = TimeSpan.FromMinutes(10)
        }));
    }

    [Test]
    public void GetExportSettlingWindows_ConnectorDefinitionWithNoConnector_DeclaresNothing()
    {
        var jim = new JimApplication(Mock.Of<IRepository>(), syncRepository: new SyncRepository());

        var windows = jim.ConnectedSystems.GetExportSettlingWindows(new Dictionary<int, string> { [EntraId] = "A Connector This JIM Does Not Have" });

        Assert.That(windows, Is.Empty);
    }

    [Test]
    public void GetExportSettlingWindows_SeveralConnectedSystemsOfOneDefinition_BuildsItsConnectorOnceAndDisposesIt()
    {
        var connector = new Mock<IConnector>();
        connector.As<IConnectorExportSettling>().SetupGet(c => c.ExportSettlingWindow).Returns(TimeSpan.FromMinutes(4));
        var disposable = connector.As<IDisposable>();
        var factory = new Mock<IConnectorFactory>();
        factory.Setup(f => f.Create(EventuallyConsistentDefinition, null, null)).Returns(connector.Object);
        var jim = new JimApplication(Mock.Of<IRepository>(), syncRepository: new SyncRepository(), connectorFactory: factory.Object);

        var windows = jim.ConnectedSystems.GetExportSettlingWindows(new Dictionary<int, string>
        {
            [EntraId] = EventuallyConsistentDefinition,
            [SecondTenant] = EventuallyConsistentDefinition
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(windows, Is.EquivalentTo(new Dictionary<int, TimeSpan>
            {
                [EntraId] = TimeSpan.FromMinutes(4),
                [SecondTenant] = TimeSpan.FromMinutes(4)
            }));
            factory.Verify(f => f.Create(EventuallyConsistentDefinition, null, null), Times.Once);
            disposable.Verify(d => d.Dispose(), Times.Once, "a Connector built only to be asked is released");
        }
    }

    [TestCase(null)]
    [TestCase(0)]
    [TestCase(-5)]
    public void GetExportSettlingWindows_ConnectorDeclaringNoUsableWindow_DeclaresNothing(int? minutes)
    {
        var jim = new JimApplication(Mock.Of<IRepository>(), syncRepository: new SyncRepository(),
            connectorFactory: FactoryOf((EventuallyConsistentDefinition, minutes.HasValue ? TimeSpan.FromMinutes(minutes.Value) : null)).Object);

        var windows = jim.ConnectedSystems.GetExportSettlingWindows(new Dictionary<int, string> { [EntraId] = EventuallyConsistentDefinition });

        Assert.That(windows, Is.Empty);
    }

    [Test]
    public async Task BuildExportEvaluationCacheAsync_TargetsWithAndWithoutAWindow_RecordsACutoffOnlyForTheOneThatDeclaresItAsync()
    {
        var syncRepo = new SyncRepository();
        syncRepo.SeedConnectedSystem(ConnectedSystemOf(EntraId, EventuallyConsistentDefinition));
        syncRepo.SeedConnectedSystem(ConnectedSystemOf(Directory, ConsistentDefinition));
        var jim = new JimApplication(Mock.Of<IRepository>(), syncRepository: syncRepo,
            connectorFactory: FactoryOf((EventuallyConsistentDefinition, TimeSpan.FromMinutes(10)), (ConsistentDefinition, null)).Object);
        var before = DateTime.UtcNow;

        var cache = await jim.ExportEvaluation.BuildExportEvaluationCacheAsync([ExportRuleTo(EntraId), ExportRuleTo(Directory)]);

        var after = DateTime.UtcNow;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.ExportSettlingCutoffs.Keys, Is.EquivalentTo(new[] { EntraId }));
            Assert.That(cache.GetExportSettlingCutoff(EntraId), Is.InRange(before.AddMinutes(-10), after.AddMinutes(-10)),
                "the run judges settling from when it began, less the window");
            Assert.That(cache.GetExportSettlingCutoff(Directory), Is.Null, "a Connector that declares no window holds nothing");
            Assert.That(cache.GetExportSettlingCutoff(99), Is.Null);
        }
    }

    [Test]
    public async Task BuildExportEvaluationCacheAsync_NoEnabledExportRule_AsksNothingAsync()
    {
        var syncRepo = new SyncRepository();
        syncRepo.SeedConnectedSystem(ConnectedSystemOf(EntraId, EventuallyConsistentDefinition));
        var factory = FactoryOf((EventuallyConsistentDefinition, TimeSpan.FromMinutes(10)));
        var jim = new JimApplication(Mock.Of<IRepository>(), syncRepository: syncRepo, connectorFactory: factory.Object);
        var disabled = ExportRuleTo(EntraId);
        disabled.Enabled = false;

        var cache = await jim.ExportEvaluation.BuildExportEvaluationCacheAsync([disabled]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.ExportSettlingCutoffs, Is.Empty);
            factory.Verify(f => f.Create(It.IsAny<string>(), It.IsAny<ICredentialProtection?>(), It.IsAny<ICertificateProvider?>()), Times.Never);
        }
    }

    private static Mock<IConnectorFactory> FactoryOf(params (string DefinitionName, TimeSpan? Window)[] connectors)
    {
        var factory = new Mock<IConnectorFactory>();
        foreach (var (definitionName, window) in connectors)
        {
            var connector = new Mock<IConnector>();
            connector.As<IConnectorExportSettling>().SetupGet(c => c.ExportSettlingWindow).Returns(window);
            factory.Setup(f => f.Create(definitionName, null, null)).Returns(connector.Object);
        }

        return factory;
    }

    private static ConnectedSystem ConnectedSystemOf(int id, string connectorDefinitionName) => new()
    {
        Id = id,
        Name = $"Connected System {id}",
        ConnectorDefinition = new ConnectorDefinition { Id = id, Name = connectorDefinitionName }
    };

    private static SyncRule ExportRuleTo(int connectedSystemId) => new()
    {
        Id = connectedSystemId * 10,
        Name = $"Export to {connectedSystemId}",
        Enabled = true,
        Direction = SyncRuleDirection.Export,
        ConnectedSystemId = connectedSystemId,
        MetaverseObjectTypeId = 1,
        ConnectedSystemObjectTypeId = connectedSystemId * 100
    };
}
