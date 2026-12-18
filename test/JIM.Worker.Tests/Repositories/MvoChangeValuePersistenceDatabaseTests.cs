// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.PostgresData;
using JIM.PostgresData.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL verification that the bulk COPY path for Metaverse Object change history
/// (PersistPendingMvoChangesAsync) persists every typed value carrier. The COPY column list is
/// hand-maintained and invisible to the in-memory suite, so a carrier missing from it silently
/// writes NULL into the audit record: exactly how DecimalValue was lost when the Decimal type
/// landed, and why LongNumber history (#871) needs pinning at this layer.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class MvoChangeValuePersistenceDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL MVO change value persistence tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [Test]
    public async Task PersistPendingMvoChangesAsync_LongNumberAndDecimalValues_PersistAtFullFidelityAsync()
    {
        // Arrange: a persisted MVO and attributes so the change graph's FKs resolve
        const long longValue = 9999999999L;
        const decimal decimalValue = 0.75m;

        await using var seedContext = NewContext();
        var mvoType = new MetaverseObjectType { Name = $"TestType-{Guid.NewGuid():N}", PluralName = $"TestTypes {Guid.NewGuid():N}" };
        var longAttr = new MetaverseAttribute { Name = $"accountExpires-{Guid.NewGuid():N}", Type = AttributeDataType.LongNumber };
        var decimalAttr = new MetaverseAttribute { Name = $"fte-{Guid.NewGuid():N}", Type = AttributeDataType.Decimal };
        var mvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvoType, Created = DateTime.UtcNow };
        seedContext.MetaverseAttributes.AddRange(longAttr, decimalAttr);
        seedContext.MetaverseObjects.Add(mvo);
        await seedContext.SaveChangesAsync();

        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = mvo.Id,
            ChangeTime = DateTime.UtcNow,
            ChangeType = ObjectChangeType.Updated,
            InitiatedByType = ActivityInitiatorType.System
        };
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = longAttr, AttributeId = longAttr.Id, LongValue = longValue },
            ValueChangeType.Add);
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = decimalAttr, AttributeId = decimalAttr.Id, DecimalValue = decimalValue },
            ValueChangeType.Add);

        // Act: persist through the bulk COPY path the sync engine uses
        await using (var writeContext = NewContext())
        {
            var syncRepository = new SyncRepository(new PostgresDataRepository(writeContext));
            await syncRepository.PersistPendingMvoChangesAsync(
                new List<MetaverseObjectChange> { change },
                new List<MetaverseObjectChange>());
        }

        // Assert: read back with a fresh context; the audit record must carry the exact values
        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChangeAttributeValues
            .Include(vc => vc.MetaverseObjectChangeAttribute)
            .Where(vc => vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.Id == change.Id)
            .ToListAsync();

        Assert.That(persisted, Has.Count.EqualTo(2));
        var longChange = persisted.Single(vc => vc.MetaverseObjectChangeAttribute.AttributeName == longAttr.Name);
        var decimalChange = persisted.Single(vc => vc.MetaverseObjectChangeAttribute.AttributeName == decimalAttr.Name);
        Assert.That(longChange.LongValue, Is.EqualTo(longValue),
            "The Long Number change value must survive the bulk COPY path at full 64-bit fidelity.");
        Assert.That(decimalChange.DecimalValue, Is.EqualTo(decimalValue),
            "The Decimal change value must survive the bulk COPY path; a missing COPY column writes NULL.");
    }

    /// <summary>
    /// Real-PostgreSQL verification for #2472: the kind of source that set a value, and the sign-in claim type beside
    /// it, must survive both raw change-history write paths (the sync engine's bulk COPY and the direct insert).
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ChangeHistoryWritePaths_ContributorKindAndClaimType_PersistAsync(bool bulkPath)
    {
        await using var seedContext = NewContext();
        var mvoType = new MetaverseObjectType { Name = $"TestType-{Guid.NewGuid():N}", PluralName = $"TestTypes {Guid.NewGuid():N}" };
        var givenNameAttr = new MetaverseAttribute { Name = $"givenName-{Guid.NewGuid():N}", Type = AttributeDataType.Text };
        var typeAttr = new MetaverseAttribute { Name = $"type-{Guid.NewGuid():N}", Type = AttributeDataType.Text };
        var mvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvoType, Created = DateTime.UtcNow };
        seedContext.MetaverseAttributes.AddRange(givenNameAttr, typeAttr);
        seedContext.MetaverseObjects.Add(mvo);
        await seedContext.SaveChangesAsync();

        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = mvo.Id,
            ChangeTime = DateTime.UtcNow,
            ChangeType = bulkPath ? ObjectChangeType.Created : ObjectChangeType.Deleted,
            InitiatedByType = ActivityInitiatorType.System
        };
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = givenNameAttr, AttributeId = givenNameAttr.Id, StringValue = "Jo", ContributedByKind = ValueContributorKind.SignInClaim, ContributedByClaimType = "given_name" },
            ValueChangeType.Add);
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = typeAttr, AttributeId = typeAttr.Id, StringValue = "PersonEntity", ContributedByKind = ValueContributorKind.System },
            ValueChangeType.Add);

        await using (var writeContext = NewContext())
        {
            var repository = new PostgresDataRepository(writeContext);
            if (bulkPath)
                await new SyncRepository(repository).PersistPendingMvoChangesAsync(new List<MetaverseObjectChange> { change }, new List<MetaverseObjectChange>());
            else
                await repository.Metaverse.CreateMetaverseObjectChangeDirectAsync(change);
        }

        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChangeAttributeValues
            .Include(vc => vc.MetaverseObjectChangeAttribute)
            .Where(vc => vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.Id == change.Id)
            .ToListAsync();

        var givenName = persisted.Single(vc => vc.MetaverseObjectChangeAttribute.AttributeName == givenNameAttr.Name);
        var type = persisted.Single(vc => vc.MetaverseObjectChangeAttribute.AttributeName == typeAttr.Name);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(givenName.ContributedByKind, Is.EqualTo(ValueContributorKind.SignInClaim));
            Assert.That(givenName.ContributedByClaimType, Is.EqualTo("given_name"));
            Assert.That(type.ContributedByKind, Is.EqualTo(ValueContributorKind.System));
            Assert.That(type.ContributedByClaimType, Is.Null);
        }
    }

    /// <summary>
    /// The attribute's plurality, copied onto the change record's attribute row (#2936), must survive both raw
    /// change-history write paths (the sync engine's bulk COPY and the direct insert).
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ChangeHistoryWritePaths_AttributePlurality_PersistsAsync(bool bulkPath)
    {
        await using var seedContext = NewContext();
        var mvoType = new MetaverseObjectType { Name = $"TestType-{Guid.NewGuid():N}", PluralName = $"TestTypes {Guid.NewGuid():N}" };
        var singleValued = new MetaverseAttribute { Name = $"jobTitle-{Guid.NewGuid():N}", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued };
        var multiValued = new MetaverseAttribute { Name = $"proxyAddresses-{Guid.NewGuid():N}", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued };
        var mvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvoType, Created = DateTime.UtcNow };
        seedContext.MetaverseAttributes.AddRange(singleValued, multiValued);
        seedContext.MetaverseObjects.Add(mvo);
        await seedContext.SaveChangesAsync();

        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = mvo.Id,
            ChangeTime = DateTime.UtcNow,
            ChangeType = bulkPath ? ObjectChangeType.Created : ObjectChangeType.Updated,
            InitiatedByType = ActivityInitiatorType.System
        };
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = singleValued, AttributeId = singleValued.Id, StringValue = "Engineer" },
            ValueChangeType.Add);
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = multiValued, AttributeId = multiValued.Id, StringValue = "smtp:tina@panoply.local" },
            ValueChangeType.Add);

        await using (var writeContext = NewContext())
        {
            var repository = new PostgresDataRepository(writeContext);
            if (bulkPath)
                await new SyncRepository(repository).PersistPendingMvoChangesAsync(new List<MetaverseObjectChange> { change }, new List<MetaverseObjectChange>());
            else
                await repository.Metaverse.CreateMetaverseObjectChangeDirectAsync(change);
        }

        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChangeAttributes
            .Where(ac => ac.MetaverseObjectChange.Id == change.Id)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.Single(ac => ac.AttributeName == singleValued.Name).AttributePlurality, Is.EqualTo(AttributePlurality.SingleValued));
            Assert.That(persisted.Single(ac => ac.AttributeName == multiValued.Name).AttributePlurality, Is.EqualTo(AttributePlurality.MultiValued));
        }
    }

    /// <summary>
    /// Real-PostgreSQL verification for #399: the projecting Synchronisation Rule's scalar id and name
    /// snapshot, set on <see cref="MetaverseObjectChange.SyncRuleId"/>/<see cref="MetaverseObjectChange.SyncRuleName"/>
    /// (never the <see cref="MetaverseObjectChange.SyncRule"/> navigation), must survive the bulk COPY path
    /// via <see cref="SyncRepository.PersistPendingMvoChangesAsync"/>. The COPY column list is hand-maintained
    /// and invisible to the in-memory suite, so a column missing from it would silently write NULL.
    /// </summary>
    [Test]
    public async Task PersistPendingMvoChangesAsync_SyncRuleIdAndName_PersistAtFullFidelityAsync()
    {
        // Arrange: a persisted MVO and Synchronisation Rule so the change graph's FKs resolve
        await using var seedContext = NewContext();
        var mvoType = new MetaverseObjectType { Name = $"TestType-{Guid.NewGuid():N}", PluralName = $"TestTypes {Guid.NewGuid():N}" };
        var mvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvoType, Created = DateTime.UtcNow };
        var connectorDefinition = new ConnectorDefinition { Name = $"Connector-{Guid.NewGuid():N}", BuiltIn = true };
        var connectedSystem = new ConnectedSystem { Name = $"System-{Guid.NewGuid():N}", ConnectorDefinition = connectorDefinition };
        var csoType = new ConnectedSystemObjectType { Name = $"CsoType-{Guid.NewGuid():N}", ConnectedSystem = connectedSystem };
        seedContext.ConnectorDefinitions.Add(connectorDefinition);
        seedContext.ConnectedSystems.Add(connectedSystem);
        seedContext.ConnectedSystemObjectTypes.Add(csoType);
        seedContext.MetaverseObjects.Add(mvo);
        await seedContext.SaveChangesAsync();

        var syncRule = new SyncRule
        {
            Name = "Projecting Rule",
            Direction = SyncRuleDirection.Import,
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystemObjectTypeId = csoType.Id,
            MetaverseObjectTypeId = mvoType.Id
        };
        seedContext.SyncRules.Add(syncRule);
        await seedContext.SaveChangesAsync();

        // Set only the scalar id/name, exactly as the worker does: never the SyncRule navigation, so this
        // write path must not depend on it being loaded.
        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = mvo.Id,
            ChangeTime = DateTime.UtcNow,
            ChangeType = ObjectChangeType.Projected,
            InitiatedByType = ActivityInitiatorType.System,
            SyncRuleId = syncRule.Id,
            SyncRuleName = syncRule.Name
        };

        // Act: persist through the bulk COPY path the sync engine uses
        await using (var writeContext = NewContext())
        {
            var syncRepository = new SyncRepository(new PostgresDataRepository(writeContext));
            await syncRepository.PersistPendingMvoChangesAsync(
                new List<MetaverseObjectChange> { change },
                new List<MetaverseObjectChange>());
        }

        // Assert: read back with a fresh context; the audit record must carry the exact rule id and name
        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChanges
            .SingleAsync(c => c.Id == change.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.SyncRuleId, Is.EqualTo(syncRule.Id),
                "The projecting Synchronisation Rule's id must survive the bulk COPY path.");
            Assert.That(persisted.SyncRuleName, Is.EqualTo("Projecting Rule"),
                "The projecting Synchronisation Rule's name snapshot must survive the bulk COPY path; a missing COPY column writes NULL.");
        }
    }

    [Test]
    public async Task CreateMetaverseObjectChangeDirectAsync_TypedValues_PersistAtFullFidelityAsync()
    {
        // Arrange: the direct (change-tracker-bypassing) insert path used for deletion audit records
        const long longValue = 9999999999L;
        const decimal decimalValue = 0.25m;

        await using var seedContext = NewContext();
        var mvoType = new MetaverseObjectType { Name = $"TestType-{Guid.NewGuid():N}", PluralName = $"TestTypes {Guid.NewGuid():N}" };
        var longAttr = new MetaverseAttribute { Name = $"pwdLastSet-{Guid.NewGuid():N}", Type = AttributeDataType.LongNumber };
        var decimalAttr = new MetaverseAttribute { Name = $"fte-{Guid.NewGuid():N}", Type = AttributeDataType.Decimal };
        var refAttr = new MetaverseAttribute { Name = $"manager-{Guid.NewGuid():N}", Type = AttributeDataType.Reference };
        var referencedMvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvoType, Created = DateTime.UtcNow };
        seedContext.MetaverseAttributes.AddRange(longAttr, decimalAttr, refAttr);
        seedContext.MetaverseObjects.Add(referencedMvo);
        await seedContext.SaveChangesAsync();

        var change = new MetaverseObjectChange
        {
            ChangeTime = DateTime.UtcNow,
            ChangeType = ObjectChangeType.Deleted,
            InitiatedByType = ActivityInitiatorType.System,
            DeletedObjectDisplayName = "Jo Bloggs"
        };
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = longAttr, AttributeId = longAttr.Id, LongValue = longValue },
            ValueChangeType.Remove);
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = decimalAttr, AttributeId = decimalAttr.Id, DecimalValue = decimalValue },
            ValueChangeType.Remove);
        // FK-only reference shape: during MVO deletion the referenced MVOs are not in the change
        // tracker, so change records carry only ReferenceValueId, not the navigation
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = refAttr, AttributeId = refAttr.Id, ReferenceValueId = referencedMvo.Id },
            ValueChangeType.Remove);

        // Act
        await using (var writeContext = NewContext())
        {
            var repository = new PostgresDataRepository(writeContext);
            await repository.Metaverse.CreateMetaverseObjectChangeDirectAsync(change);
        }

        // Assert
        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChangeAttributeValues
            .Include(vc => vc.MetaverseObjectChangeAttribute)
            .Where(vc => vc.MetaverseObjectChangeAttribute.MetaverseObjectChange.Id == change.Id)
            .ToListAsync();

        Assert.That(persisted, Has.Count.EqualTo(3));
        var longChange = persisted.Single(vc => vc.MetaverseObjectChangeAttribute.AttributeName == longAttr.Name);
        var decimalChange = persisted.Single(vc => vc.MetaverseObjectChangeAttribute.AttributeName == decimalAttr.Name);
        var refChange = persisted.Single(vc => vc.MetaverseObjectChangeAttribute.AttributeName == refAttr.Name);
        Assert.That(longChange.LongValue, Is.EqualTo(longValue),
            "The Long Number value must survive the direct insert path at full 64-bit fidelity.");
        Assert.That(decimalChange.DecimalValue, Is.EqualTo(decimalValue),
            "The Decimal value must survive the direct insert path; a missing INSERT column writes NULL.");
        Assert.That(refChange.ReferenceValueId, Is.EqualTo(referencedMvo.Id),
            "An FK-only reference value must survive the direct insert path; reading only the navigation drops it.");
    }

    /// <summary>
    /// Real-PostgreSQL verification for #2460: the Activity a change was made in, and the item that deleted the object,
    /// must survive both raw write paths,
    /// the sync engine's bulk COPY and the direct insert deletions use. A column missing from either writes NULL.
    /// </summary>
    [Test]
    public async Task PersistPendingMvoChangesAsync_ActivityId_PersistsAsync()
    {
        var (mvo, activityId) = await SeedObjectAndActivityAsync();
        var deletingItemId = Guid.NewGuid();
        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = mvo.Id,
            ChangeTime = DateTime.UtcNow,
            ChangeType = ObjectChangeType.AttributeFlow,
            InitiatedByType = ActivityInitiatorType.System,
            ActivityId = activityId,
            DeletedByRunProfileExecutionItemId = deletingItemId
        };

        await using (var writeContext = NewContext())
        {
            var syncRepository = new SyncRepository(new PostgresDataRepository(writeContext));
            await syncRepository.PersistPendingMvoChangesAsync([change], []);
        }

        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChanges.SingleAsync(c => c.Id == change.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.ActivityId, Is.EqualTo(activityId));
            Assert.That(persisted.DeletedByRunProfileExecutionItemId, Is.EqualTo(deletingItemId));
        }
    }

    /// <summary>
    /// A change record's attribute row names its attribute by a plain id with no foreign key (#2931), so nothing in the
    /// database refuses a row that names none. Both raw writers refuse it instead, as the Connected System Object writers
    /// do, rather than write a row no reader could place.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ChangeHistoryWritePaths_AttributeRowNamingNoAttribute_ThrowsAndWritesNothingAsync(bool bulkPath)
    {
        var (mvo, _) = await SeedObjectAndActivityAsync();
        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = mvo.Id,
            ChangeTime = DateTime.UtcNow,
            ChangeType = ObjectChangeType.AttributeFlow,
            InitiatedByType = ActivityInitiatorType.System
        };
        change.AttributeChanges.Add(new MetaverseObjectChangeAttribute
        {
            MetaverseObjectChange = change, AttributeName = "title", AttributeType = AttributeDataType.Text
        });

        await using (var writeContext = NewContext())
        {
            var repository = new PostgresDataRepository(writeContext);
            Func<Task> write = bulkPath
                ? () => new SyncRepository(repository).PersistPendingMvoChangesAsync([change], [])
                : () => repository.Metaverse.CreateMetaverseObjectChangeDirectAsync(change);
            Assert.That(write, Throws.InvalidOperationException.With.Message.Contains("title"));
        }

        await using var readContext = NewContext();
        Assert.That(await readContext.MetaverseObjectChangeAttributes
            .CountAsync(ac => ac.MetaverseObjectChange.MetaverseObjectId == mvo.Id), Is.Zero);
    }

    [Test]
    public async Task CreateMetaverseObjectChangeDirectAsync_ActivityId_PersistsAsync()
    {
        var (_, activityId) = await SeedObjectAndActivityAsync();
        var deletingItemId = Guid.NewGuid();
        var change = new MetaverseObjectChange
        {
            ChangeTime = DateTime.UtcNow,
            ChangeType = ObjectChangeType.Deleted,
            InitiatedByType = ActivityInitiatorType.System,
            DeletedObjectDisplayName = "Jo Bloggs",
            ActivityId = activityId,
            DeletedByRunProfileExecutionItemId = deletingItemId
        };

        await using (var writeContext = NewContext())
            await new PostgresDataRepository(writeContext).Metaverse.CreateMetaverseObjectChangeDirectAsync(change);

        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChanges.SingleAsync(c => c.Id == change.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.ActivityId, Is.EqualTo(activityId));
            Assert.That(persisted.DeletedByRunProfileExecutionItemId, Is.EqualTo(deletingItemId));
        }
    }

    /// <summary>
    /// History names objects by plain id (#2669): a deletion record keeps its object's id as its subject, and a reference
    /// value keeps the id of an object that has gone, on both raw write paths. Neither object exists when the record is
    /// written, which the foreign keys once refused.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ChangeHistoryWritePaths_DeletionRecordOfAnObjectThatHasGone_PersistsItsSubjectAndReferenceIdsAsync(bool bulkPath)
    {
        await using var seedContext = NewContext();
        var managerAttr = new MetaverseAttribute { Name = $"manager-{Guid.NewGuid():N}", Type = AttributeDataType.Reference };
        seedContext.MetaverseAttributes.Add(managerAttr);
        await seedContext.SaveChangesAsync();

        var deletedId = Guid.NewGuid();
        var deletedManagerId = Guid.NewGuid();
        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = deletedId,
            DeletedMetaverseObjectId = deletedId,
            ChangeTime = DateTime.UtcNow,
            ChangeType = ObjectChangeType.Deleted,
            InitiatedByType = ActivityInitiatorType.System,
            DeletedObjectDisplayName = "Jo Bloggs"
        };
        change.AddAttributeValueChange(
            new MetaverseObjectAttributeValue { Attribute = managerAttr, AttributeId = managerAttr.Id, ReferenceValueId = deletedManagerId },
            ValueChangeType.Remove);

        await using (var writeContext = NewContext())
        {
            var repository = new PostgresDataRepository(writeContext);
            if (bulkPath)
                await new SyncRepository(repository).PersistPendingMvoChangesAsync([change], []);
            else
                await repository.Metaverse.CreateMetaverseObjectChangeDirectAsync(change);
        }

        await using var readContext = NewContext();
        var persisted = await readContext.MetaverseObjectChanges.AsNoTracking().SingleAsync(c => c.Id == change.Id);
        var value = await readContext.MetaverseObjectChangeAttributeValues.AsNoTracking()
            .SingleAsync(v => v.MetaverseObjectChangeAttribute.MetaverseObjectChange.Id == change.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.MetaverseObjectId, Is.EqualTo(deletedId), "the deletion record names its object by its subject id");
            Assert.That(persisted.DeletedMetaverseObjectId, Is.EqualTo(deletedId));
            Assert.That(value.ReferenceValueId, Is.EqualTo(deletedManagerId), "the reference value keeps the id of an object that has gone");
        }
    }

    /// <summary>
    /// The portal carries a change record on <see cref="MetaverseObject.Changes"/> until it is saved; the carrier is not a
    /// relationship (#2669), so the repository adds the record itself, naming the object by the id it has by then. A new
    /// object has no id when its record is made. On a context that does not track, as the portal's.
    /// </summary>
    [Test]
    public async Task CreateMetaverseObjectAsync_CarriedChangeRecord_IsSavedNamingTheNewObjectAsync()
    {
        int typeId;
        int nameAttrId;
        await using (var seedContext = NewContext())
        {
            var mvoType = new MetaverseObjectType { Name = $"TestType-{Guid.NewGuid():N}", PluralName = $"TestTypes {Guid.NewGuid():N}" };
            var seededAttr = new MetaverseAttribute { Name = $"displayName-{Guid.NewGuid():N}", Type = AttributeDataType.Text };
            seedContext.AddRange(mvoType, seededAttr);
            await seedContext.SaveChangesAsync();
            (typeId, nameAttrId) = (mvoType.Id, seededAttr.Id);
        }

        await using var writeContext = NewNoTrackingContext();
        var type = await writeContext.MetaverseObjectTypes.SingleAsync(t => t.Id == typeId);
        var nameAttr = await writeContext.MetaverseAttributes.SingleAsync(a => a.Id == nameAttrId);
        var mvo = new MetaverseObject { Type = type, Created = DateTime.UtcNow };
        var value = new MetaverseObjectAttributeValue { MetaverseObject = mvo, Attribute = nameAttr, AttributeId = nameAttr.Id, StringValue = "Jo Bloggs" };
        mvo.AttributeValues.Add(value);
        var change = new MetaverseObjectChange
        {
            MetaverseObjectId = mvo.Id, ChangeTime = DateTime.UtcNow, ChangeType = ObjectChangeType.Created, InitiatedByType = ActivityInitiatorType.User
        };
        change.AddAttributeValueChange(value, ValueChangeType.Add);
        mvo.Changes.Add(change);

        await new PostgresDataRepository(writeContext).Metaverse.CreateMetaverseObjectAsync(mvo);

        await using var readContext = NewContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mvo.Id, Is.Not.EqualTo(Guid.Empty), "the object was given an id");
            Assert.That(await readContext.MetaverseObjectChanges.CountAsync(c => c.MetaverseObjectId == mvo.Id), Is.EqualTo(1),
                "the carried record is saved, naming the object");
            Assert.That(await readContext.MetaverseObjectChangeAttributeValues
                    .CountAsync(v => v.MetaverseObjectChangeAttribute.MetaverseObjectChange.MetaverseObjectId == mvo.Id),
                Is.EqualTo(1), "with its value");
        }
    }

    /// <summary>
    /// The update path adds the records the portal carries that are not saved yet, and only those: an object updated
    /// twice through the same instance does not insert its first record again.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectAsync_CarriedChangeRecords_SavesEachOnceAsync()
    {
        var (mvo, _) = await SeedObjectAndActivityAsync();
        MetaverseObjectChange NewChange() => new()
        {
            MetaverseObjectId = mvo.Id, ChangeTime = DateTime.UtcNow, ChangeType = ObjectChangeType.Updated, InitiatedByType = ActivityInitiatorType.User
        };

        await using var loadContext = NewNoTrackingContext();
        var detached = await loadContext.MetaverseObjects.SingleAsync(m => m.Id == mvo.Id);
        detached.Changes.Add(NewChange());
        await using (var writeContext = NewNoTrackingContext())
            await new PostgresDataRepository(writeContext).Metaverse.UpdateMetaverseObjectAsync(detached);

        detached.Changes.Add(NewChange());
        await using (var writeContext = NewNoTrackingContext())
            await new PostgresDataRepository(writeContext).Metaverse.UpdateMetaverseObjectAsync(detached);

        await using var readContext = NewContext();
        Assert.That(await readContext.MetaverseObjectChanges.CountAsync(c => c.MetaverseObjectId == mvo.Id), Is.EqualTo(2),
            "each carried record is saved once");
    }

    private JimDbContext NewNoTrackingContext() => new(new DbContextOptionsBuilder<JimDbContext>()
        .UseNpgsql(_connectionString)
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
        .Options);

    private async Task<(MetaverseObject Mvo, Guid ActivityId)> SeedObjectAndActivityAsync()
    {
        await using var seedContext = NewContext();
        var mvoType = new MetaverseObjectType { Name = $"TestType-{Guid.NewGuid():N}", PluralName = $"TestTypes {Guid.NewGuid():N}" };
        var mvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvoType, Created = DateTime.UtcNow };
        var activity = new Activity
        {
            Id = Guid.NewGuid(),
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Execute,
            InitiatedByType = ActivityInitiatorType.System
        };
        seedContext.AddRange(mvo, activity);
        await seedContext.SaveChangesAsync();
        return (mvo, activity.Id);
    }
}
