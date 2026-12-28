// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.History;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Search;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Application.Diagnostics;
using JIM.Application.Exceptions;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;
using JIM.Application.Services;
using JIM.Application.Utilities;
using JIM.Utilities;
using Serilog;
namespace JIM.Application.Servers;

public partial class MetaverseServer
{
    #region accessors
    private JimApplication Application { get; }
    #endregion

    #region constructors
    internal MetaverseServer(JimApplication application)
    {
        Application = application;
    }
    #endregion

    #region Metaverse Object Types
    public async Task<List<MetaverseObjectType>> GetMetaverseObjectTypesAsync(bool includeChildObjects)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectTypesAsync(includeChildObjects);
    }

    public async Task<List<MetaverseObjectTypeHeader>> GetMetaverseObjectTypeHeadersAsync()
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectTypeHeadersAsync();
    }

    public async Task<MetaverseObjectType?> GetMetaverseObjectTypeAsync(int id, bool includeChildObjects)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(id, includeChildObjects);
    }

    public async Task<MetaverseObjectType?> GetMetaverseObjectTypeAsync(string objectTypeName, bool includeChildObjects, bool withChangeTracking = false)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(objectTypeName, includeChildObjects, withChangeTracking);
    }

    public async Task<MetaverseObjectType?> GetMetaverseObjectTypeByPluralNameAsync(string pluralName, bool includeChildObjects)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Mvo.GetTypeByPluralName")
            .SetTag("pluralName", pluralName)
            .SetTag("includeChildObjects", includeChildObjects);
        return await Application.Repository.Metaverse.GetMetaverseObjectTypeByPluralNameAsync(pluralName, includeChildObjects);
    }

    /// <summary>
    /// Creates a new Metaverse Object Type, audited and tracked as an Activity.
    /// </summary>
    /// <param name="objectType">The object type to create. Name and PluralName must be unique.</param>
    /// <param name="initiatedBy">The Metaverse Object that initiated the creation (may be null for system-initiated).</param>
    /// <exception cref="NameConflictException">Another Metaverse Object Type already has the name or plural name (#3298),
    /// compared ignoring case and leading or trailing spaces. Nothing is saved or recorded.</exception>
    public async Task CreateMetaverseObjectTypeAsync(MetaverseObjectType objectType, MetaverseObject? initiatedBy, string? changeReason = null)
    {
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));

        Log.Debug("CreateMetaverseObjectTypeAsync() called for {ObjectType}", objectType.Name);
        await CreateMetaverseObjectTypeCoreAsync(objectType,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            () => AuditHelper.SetCreated(objectType, initiatedBy),
            changeReason);
    }

    /// <summary>
    /// Creates a new Metaverse Object Type, audited and tracked as an Activity. API-key initiator overload.
    /// </summary>
    /// <param name="objectType">The object type to create. Name and PluralName must be unique.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the creation.</param>
    /// <exception cref="NameConflictException">Another Metaverse Object Type already has the name or plural name (#3298).
    /// Nothing is saved or recorded.</exception>
    public async Task CreateMetaverseObjectTypeAsync(MetaverseObjectType objectType, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));

        Log.Debug("CreateMetaverseObjectTypeAsync() called for {ObjectType} (API key initiated)", objectType.Name);
        await CreateMetaverseObjectTypeCoreAsync(objectType,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            () => AuditHelper.SetCreated(objectType, initiatedByApiKey),
            changeReason);
    }

    private async Task CreateMetaverseObjectTypeCoreAsync(MetaverseObjectType objectType, Func<Activity, Task> recordActivityAsync,
        Action setCreated, string? changeReason)
    {
        await EnsureMetaverseObjectTypeNamesAreUniqueAsync(objectType.Name, objectType.PluralName, excludeObjectTypeId: null);

        var activity = new Activity
        {
            TargetName = objectType.Name,
            TargetType = ActivityTargetType.MetaverseObjectType,
            TargetOperationType = ActivityTargetOperationType.Create
        };
        await recordActivityAsync(activity);

        setCreated();
        try
        {
            await Application.Repository.Metaverse.CreateMetaverseObjectTypeAsync(objectType);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedObjectTypeNamesAsync(objectType, excludeObjectTypeId: null, activity, ex);
        }

        await CaptureObjectTypeConfigurationChangeAsync(activity, objectType.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates an existing Metaverse Object Type, audited and tracked as an Activity.
    /// </summary>
    /// <param name="objectType">The object type to update.</param>
    /// <param name="initiatedBy">The Metaverse Object that initiated the update (may be null for system-initiated).</param>
    /// <param name="changeReason">Optional reason for the change, recorded on the audit Activity.</param>
    /// <param name="previewActivityId">
    /// The Configuration Change Preview the administrator read before making this change, if any (#827). Recorded on
    /// the Activity so the audit answers not only what changed but what the person making it was told it would do.
    /// </param>
    /// <exception cref="NameConflictException">Another Metaverse Object Type already has the name or plural name (#3298),
    /// compared ignoring case and leading or trailing spaces; a type never clashes with itself, so keeping its names or
    /// changing only their case is allowed. Nothing is saved or recorded.</exception>
    public async Task UpdateMetaverseObjectTypeAsync(MetaverseObjectType objectType, MetaverseObject? initiatedBy,
        string? changeReason = null, Guid? previewActivityId = null)
    {
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));

        Log.Debug("UpdateMetaverseObjectTypeAsync() called for {ObjectType}", objectType.Name);
        await UpdateMetaverseObjectTypeCoreAsync(objectType,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            () => AuditHelper.SetUpdated(objectType, initiatedBy),
            changeReason, previewActivityId);
    }

    /// <summary>
    /// Updates an existing Metaverse Object Type, audited and tracked as an Activity. API-key initiator overload.
    /// </summary>
    /// <param name="objectType">The object type to update.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the update.</param>
    /// <param name="changeReason">Optional reason for the change, recorded on the audit Activity.</param>
    /// <param name="previewActivityId">
    /// The Configuration Change Preview the caller read before making this change, if any (#827). Recorded on the
    /// Activity so the audit answers not only what changed but what the caller was told it would do.
    /// </param>
    /// <exception cref="NameConflictException">Another Metaverse Object Type already has the name or plural name (#3298).
    /// Nothing is saved or recorded.</exception>
    public async Task UpdateMetaverseObjectTypeAsync(MetaverseObjectType objectType, ApiKey initiatedByApiKey,
        string? changeReason = null, Guid? previewActivityId = null)
    {
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));

        Log.Debug("UpdateMetaverseObjectTypeAsync() called for {ObjectType} (API key initiated)", objectType.Name);
        await UpdateMetaverseObjectTypeCoreAsync(objectType,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            () => AuditHelper.SetUpdated(objectType, initiatedByApiKey),
            changeReason, previewActivityId);
    }

    private async Task UpdateMetaverseObjectTypeCoreAsync(MetaverseObjectType objectType, Func<Activity, Task> recordActivityAsync,
        Action setUpdated, string? changeReason, Guid? previewActivityId)
    {
        await EnsureMetaverseObjectTypeNamesAreUniqueAsync(objectType.Name, objectType.PluralName, objectType.Id);

        var activity = new Activity
        {
            TargetName = objectType.Name,
            TargetType = ActivityTargetType.MetaverseObjectType,
            TargetOperationType = ActivityTargetOperationType.Update,
            PreviewActivityId = previewActivityId
        };

        // An Object Type loaded with change tracking has its rename flushed by the save that records the Activity, so a
        // name raced in since the check is refused by either save; only an Activity that was recorded is failed.
        var activityRecorded = false;
        try
        {
            await recordActivityAsync(activity);
            activityRecorded = true;
            setUpdated();
            await Application.Repository.Metaverse.UpdateMetaverseObjectTypeAsync(objectType);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedObjectTypeNamesAsync(objectType, objectType.Id, activityRecorded ? activity : null, ex);
        }

        await CaptureObjectTypeConfigurationChangeAsync(activity, objectType.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Determines whether a Metaverse Object Type <paramref name="name"/> is available, comparing ignoring case and
    /// leading or trailing spaces (#3298). Backs the real-time create/rename availability check. Supply
    /// <paramref name="excludeObjectTypeId"/> when validating a rename so the type does not clash with its own current
    /// name.
    /// </summary>
    public async Task<bool> IsMetaverseObjectTypeNameAvailableAsync(string name, int? excludeObjectTypeId = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return await FindMetaverseObjectTypeNameClashAsync(name, excludeObjectTypeId) == null;
    }

    /// <summary>
    /// Determines whether a Metaverse Object Type <paramref name="pluralName"/> is available, comparing ignoring case and
    /// leading or trailing spaces (#3298). Supply <paramref name="excludeObjectTypeId"/> when validating a rename.
    /// </summary>
    public async Task<bool> IsMetaverseObjectTypePluralNameAvailableAsync(string pluralName, int? excludeObjectTypeId = null)
    {
        if (string.IsNullOrWhiteSpace(pluralName))
            return false;

        return await FindMetaverseObjectTypePluralNameClashAsync(pluralName, excludeObjectTypeId) == null;
    }

    /// <summary>
    /// The name of the Metaverse Object Type that <paramref name="name"/> clashes with (#3298), as it is stored, or null
    /// when the name is free.
    /// </summary>
    /// <param name="name">The name being given.</param>
    /// <param name="excludeObjectTypeId">The type being renamed, which never clashes with itself; null for a new one.</param>
    public async Task<string?> FindMetaverseObjectTypeNameClashAsync(string? name, int? excludeObjectTypeId) =>
        UniqueNames.FindClash(await Application.Repository.Metaverse.GetMetaverseObjectTypeIdsAndNamesAsync() ?? [],
            name, excludeObjectTypeId);

    /// <summary>
    /// The plural name of the Metaverse Object Type that <paramref name="pluralName"/> clashes with (#3298), as it is
    /// stored, or null when the plural name is free.
    /// </summary>
    /// <param name="pluralName">The plural name being given.</param>
    /// <param name="excludeObjectTypeId">The type being renamed, which never clashes with itself; null for a new one.</param>
    public async Task<string?> FindMetaverseObjectTypePluralNameClashAsync(string? pluralName, int? excludeObjectTypeId) =>
        UniqueNames.FindClash(await Application.Repository.Metaverse.GetMetaverseObjectTypeIdsAndPluralNamesAsync() ?? [],
            pluralName, excludeObjectTypeId);

    /// <summary>
    /// Refuses a Metaverse Object Type name or plural name another type already has (#3298), compared ignoring case and
    /// leading or trailing spaces. The name is checked first.
    /// </summary>
    /// <exception cref="NameConflictException">The name or plural name is taken.</exception>
    public async Task EnsureMetaverseObjectTypeNamesAreUniqueAsync(string? name, string? pluralName, int? excludeObjectTypeId)
    {
        var nameClash = await FindMetaverseObjectTypeNameClashAsync(name, excludeObjectTypeId);
        if (nameClash != null)
            throw NameConflictException.MetaverseObjectType(name ?? string.Empty, nameClash);

        var pluralNameClash = await FindMetaverseObjectTypePluralNameClashAsync(pluralName, excludeObjectTypeId);
        if (pluralNameClash != null)
            throw NameConflictException.MetaverseObjectTypePluralName(pluralName ?? string.Empty, pluralNameClash);
    }

    /// <summary>
    /// Turns the database's refusal of a Metaverse Object Type name or plural name saved by someone else since the check
    /// looked (#3298) into the same refusal the check gives, failing the Activity with it where it was recorded.
    /// </summary>
    private async Task<NameConflictException> RefuseRacedObjectTypeNamesAsync(MetaverseObjectType objectType, int? excludeObjectTypeId,
        Activity? recordedActivity, NameNotUniqueException cause)
    {
        // Name the type that won the race, as it is stored; it may hold the plural name rather than the name. Fall back to
        // the requested name should the winner have gone again.
        NameConflictException conflict;
        if (await FindMetaverseObjectTypeNameClashAsync(objectType.Name, excludeObjectTypeId) is { } nameClash)
            conflict = NameConflictException.MetaverseObjectType(objectType.Name, nameClash, cause);
        else if (await FindMetaverseObjectTypePluralNameClashAsync(objectType.PluralName, excludeObjectTypeId) is { } pluralNameClash)
            conflict = NameConflictException.MetaverseObjectTypePluralName(objectType.PluralName, pluralNameClash, cause);
        else
            conflict = NameConflictException.MetaverseObjectType(objectType.Name, objectType.Name, cause);

        if (recordedActivity != null)
            await Application.Activities.FailActivityWithErrorAsync(recordedActivity, conflict.Detail);
        return conflict;
    }

    /// <summary>
    /// Updates a custom Metaverse Object Type's identity (name, plural name, icon) through the audited path, re-checking
    /// name and plural-name uniqueness ignoring case and leading or trailing spaces (excluding the type itself, #3298).
    /// Built-in types are immutable in their identity (their deletion rules are changed via
    /// <see cref="UpdateMetaverseObjectTypeAsync(MetaverseObjectType, MetaverseObject?, string?, Guid?)"/>). This is the
    /// guarded path the UI edit dialog uses so that the built-in and uniqueness rules hold regardless of the REST
    /// controller.
    /// </summary>
    /// <exception cref="ArgumentException">No object type exists with the given id, or a required name is blank.</exception>
    /// <exception cref="InvalidOperationException">The type is built-in.</exception>
    /// <exception cref="NameConflictException">The new name or plural name is already used.</exception>
    public Task RenameMetaverseObjectTypeAsync(int objectTypeId, string newName, string newPluralName, string? icon, MetaverseObject? initiatedBy, string? changeReason = null) =>
        RenameMetaverseObjectTypeCoreAsync(objectTypeId, newName, newPluralName, icon, objectType => UpdateMetaverseObjectTypeAsync(objectType, initiatedBy, changeReason));

    /// <summary>
    /// Updates a custom Metaverse Object Type's identity through the audited path (API-key initiator overload).
    /// </summary>
    public Task RenameMetaverseObjectTypeAsync(int objectTypeId, string newName, string newPluralName, string? icon, ApiKey initiatedByApiKey, string? changeReason = null) =>
        RenameMetaverseObjectTypeCoreAsync(objectTypeId, newName, newPluralName, icon, objectType => UpdateMetaverseObjectTypeAsync(objectType, initiatedByApiKey, changeReason));

    private async Task RenameMetaverseObjectTypeCoreAsync(int objectTypeId, string newName, string newPluralName, string? icon, Func<MetaverseObjectType, Task> auditedUpdateAsync)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ObjectTypeNameRequired)), nameof(newName));
        if (string.IsNullOrWhiteSpace(newPluralName))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ObjectTypePluralNameRequired)), nameof(newPluralName));

        var objectType = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(objectTypeId, includeChildObjects: false)
            ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ObjectTypeNotFound), objectTypeId.ToString()), nameof(objectTypeId));

        if (objectType.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.ObjectTypeBuiltInCannotRename), objectType.Name));

        var trimmedName = newName.Trim();
        var trimmedPluralName = newPluralName.Trim();

        await EnsureMetaverseObjectTypeNamesAreUniqueAsync(trimmedName, trimmedPluralName, objectTypeId);

        objectType.Name = trimmedName;
        objectType.PluralName = trimmedPluralName;
        objectType.Icon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
        await auditedUpdateAsync(objectType);
    }
    #endregion

    #region metaverse attributes
    public async Task<IList<MetaverseAttribute>?> GetMetaverseAttributesAsync(bool withChangeTracking = false)
    {
        return await Application.Repository.Metaverse.GetMetaverseAttributesAsync(withChangeTracking);
    }

    public async Task<IList<MetaverseAttributeHeader>?> GetMetaverseAttributeHeadersAsync()
    {
        return await Application.Repository.Metaverse.GetMetaverseAttributeHeadersAsync();
    }

    public async Task<PagedResultSet<MetaverseAttributeHeader>> GetMetaverseAttributeHeadersAsync(
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false)
    {
        return await Application.Repository.Metaverse.GetMetaverseAttributeHeadersAsync(
            page, pageSize, searchQuery, sortBy, sortDescending);
    }

    /// <summary>
    /// Gets a window of Metaverse Attribute Headers addressed by absolute offset and count, for virtualised
    /// (infinite-scroll) list views. Shares its filtering, sorting and projection with the paged
    /// <see cref="GetMetaverseAttributeHeadersAsync(int, int, string?, string?, bool)"/> read. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller already
    /// knows the total; the returned total is then null rather than zero.
    /// </summary>
    public async Task<RangeResultSet<MetaverseAttributeHeader>> GetMetaverseAttributeHeadersRangeAsync(
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        AttributeDataType? typeFilter = null,
        AttributePlurality? pluralityFilter = null,
        bool? builtInFilter = null,
        int? objectTypeId = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.Metaverse.GetMetaverseAttributeHeadersRangeAsync(
            offset, count, searchQuery, sortBy, sortDescending, typeFilter, pluralityFilter, builtInFilter,
            objectTypeId, includeTotalCount);
    }

    public async Task<MetaverseAttribute?> GetMetaverseAttributeAsync(int id, bool withChangeTracking = false)
    {
        return await Application.Repository.Metaverse.GetMetaverseAttributeAsync(id, withChangeTracking);
    }

    public async Task<MetaverseAttribute?> GetMetaverseAttributeWithObjectTypesAsync(int id, bool withChangeTracking = false)
    {
        return await Application.Repository.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(id, withChangeTracking);
    }

    public async Task<MetaverseAttribute?> GetMetaverseAttributeAsync(string name, bool withChangeTracking = false)
    {
        return await Application.Repository.Metaverse.GetMetaverseAttributeAsync(name, withChangeTracking);
    }

    /// <summary>
    /// Gets the advisory Standard Mappings held by every Metaverse Attribute bound to a Metaverse Object Type,
    /// for the Attribute Flow editor's hints (#1122). Advisory metadata: it documents how attributes correspond
    /// to SCIM 2.0 and LDAP/AD vocabularies and must never influence what synchronisation flows.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The unique identifier of the Metaverse Object Type.</param>
    public async Task<List<MetaverseAttributeStandardMapping>> GetStandardMappingsForObjectTypeAsync(int metaverseObjectTypeId)
    {
        return await Application.Repository.Metaverse.GetStandardMappingsForObjectTypeAsync(metaverseObjectTypeId);
    }

    /// <summary>
    /// Creates a new Metaverse Attribute.
    /// </summary>
    /// <param name="attribute">The attribute to create.</param>
    /// <param name="initiatedBy">The user who initiated the creation.</param>
    /// <exception cref="NameConflictException">Another Metaverse Attribute already has the name (#3298), compared ignoring
    /// case and leading or trailing spaces. Nothing is saved or recorded.</exception>
    public async Task CreateMetaverseAttributeAsync(MetaverseAttribute attribute, MetaverseObject? initiatedBy, string? changeReason = null)
    {
        if (attribute == null)
            throw new ArgumentNullException(nameof(attribute));

        Log.Debug("CreateMetaverseAttributeAsync() called for {Attribute}", attribute.Name);
        await CreateMetaverseAttributeCoreAsync(attribute,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            () => AuditHelper.SetCreated(attribute, initiatedBy),
            changeReason);
    }

    /// <summary>
    /// Updates an existing Metaverse Attribute.
    /// </summary>
    /// <param name="attribute">The attribute to update.</param>
    /// <param name="initiatedBy">The user who initiated the update.</param>
    /// <exception cref="NameConflictException">Another Metaverse Attribute already has the name (#3298), compared ignoring
    /// case and leading or trailing spaces; an attribute never clashes with itself, so keeping its name or changing only
    /// its case is allowed. Nothing is saved or recorded.</exception>
    public async Task UpdateMetaverseAttributeAsync(MetaverseAttribute attribute, MetaverseObject? initiatedBy, string? changeReason = null)
    {
        if (attribute == null)
            throw new ArgumentNullException(nameof(attribute));

        Log.Debug("UpdateMetaverseAttributeAsync() called for {Attribute}", attribute.Name);
        await UpdateMetaverseAttributeCoreAsync(attribute,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            () => AuditHelper.SetUpdated(attribute, initiatedBy),
            changeReason);
    }

    /// <summary>
    /// Creates a new Metaverse Attribute (initiated by API key).
    /// </summary>
    /// <param name="attribute">The attribute to create.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the creation.</param>
    /// <exception cref="NameConflictException">Another Metaverse Attribute already has the name (#3298). Nothing is saved
    /// or recorded.</exception>
    public async Task CreateMetaverseAttributeAsync(MetaverseAttribute attribute, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        if (attribute == null)
            throw new ArgumentNullException(nameof(attribute));

        Log.Debug("CreateMetaverseAttributeAsync() called for {Attribute} (API key initiated)", attribute.Name);
        await CreateMetaverseAttributeCoreAsync(attribute,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            () => AuditHelper.SetCreated(attribute, initiatedByApiKey),
            changeReason);
    }

    /// <summary>
    /// Updates an existing Metaverse Attribute (initiated by API key).
    /// </summary>
    /// <param name="attribute">The attribute to update.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the update.</param>
    /// <exception cref="NameConflictException">Another Metaverse Attribute already has the name (#3298). Nothing is saved
    /// or recorded.</exception>
    public async Task UpdateMetaverseAttributeAsync(MetaverseAttribute attribute, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        if (attribute == null)
            throw new ArgumentNullException(nameof(attribute));

        Log.Debug("UpdateMetaverseAttributeAsync() called for {Attribute} (API key initiated)", attribute.Name);
        await UpdateMetaverseAttributeCoreAsync(attribute,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            () => AuditHelper.SetUpdated(attribute, initiatedByApiKey),
            changeReason);
    }

    private async Task CreateMetaverseAttributeCoreAsync(MetaverseAttribute attribute, Func<Activity, Task> recordActivityAsync,
        Action setCreated, string? changeReason)
    {
        EnsureAttributeCapability(attribute.Type, attribute.AttributePlurality);
        EnsureContributionModeCompatible(attribute.ContributionMode, attribute.Type, attribute.AttributePlurality);
        await EnsureMetaverseAttributeNameIsUniqueAsync(attribute.Name, excludeAttributeId: null);

        var activity = new Activity
        {
            TargetName = attribute.Name,
            TargetType = ActivityTargetType.MetaverseAttribute,
            TargetOperationType = ActivityTargetOperationType.Create
        };
        await recordActivityAsync(activity);

        setCreated();
        try
        {
            await Application.Repository.Metaverse.CreateMetaverseAttributeAsync(attribute);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedAttributeNameAsync(attribute, excludeAttributeId: null, activity, ex);
        }

        await CaptureAttributeConfigurationChangeAsync(activity, attribute.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    private async Task UpdateMetaverseAttributeCoreAsync(MetaverseAttribute attribute, Func<Activity, Task> recordActivityAsync,
        Action setUpdated, string? changeReason)
    {
        EnsureContributionModeCompatible(attribute.ContributionMode, attribute.Type, attribute.AttributePlurality);
        await EnsureMetaverseAttributeNameIsUniqueAsync(attribute.Name, attribute.Id);

        var activity = new Activity
        {
            TargetName = attribute.Name,
            TargetType = ActivityTargetType.MetaverseAttribute,
            TargetOperationType = ActivityTargetOperationType.Update
        };

        // A rename loads the attribute with change tracking, so the save that records the Activity flushes it, and a
        // name raced in since the check is refused by either save; only an Activity that was recorded is failed.
        var activityRecorded = false;
        try
        {
            await recordActivityAsync(activity);
            activityRecorded = true;
            setUpdated();
            await Application.Repository.Metaverse.UpdateMetaverseAttributeAsync(attribute);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedAttributeNameAsync(attribute, attribute.Id, activityRecorded ? activity : null, ex);
        }

        await CaptureAttributeConfigurationChangeAsync(activity, attribute.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Captures a versioned configuration snapshot of a Metaverse Object Type onto its audit Activity via the shared
    /// ConfigurationChangeCaptureService (which owns the toggle, dedupe-guard, versioning and best-effort behaviours).
    /// The object type is reloaded with its attributes so the snapshot reflects persisted truth rather than the
    /// caller's partial in-memory graph; call it after the change has been persisted.
    /// <para>
    /// Also records on the Activity whether the change leaves anything for a Full Synchronisation (#2973), so the drift
    /// indicator does not prompt for one after a change to the type's deletion settings, which no synchronisation applies.
    /// Nothing synchronises the type's objects by itself, so nothing is recorded as awaiting synchronisation or flagged for
    /// export review; what remains is left for a Full Synchronisation.
    /// </para>
    /// </summary>
    private async Task CaptureObjectTypeConfigurationChangeAsync(Activity activity, int objectTypeId, string? changeReason)
    {
        var outcome = await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.MetaverseObjectType, objectTypeId,
            async hashKey =>
            {
                var persisted = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(objectTypeId, includeChildObjects: true);
                return persisted == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Metaverse Object Type {objectTypeId}");

        activity.ConfigurationChangeNeedsFullSynchronisation = ConfigurationChangeSynchronisationPolicy.NeedsFullSynchronisation(
            outcome, recordsAwaitingSynchronisation: false, flagsExportReview: false);
    }

    /// <summary>
    /// Captures a tombstone snapshot of a Metaverse Object Type onto its delete Activity, before the type is removed.
    /// Matching the Metaverse Attribute deletion behaviour, this does not link the Activity to the object or set a
    /// version: the type is deleted before the Activity completes, so the snapshot is surfaced via the Activity itself
    /// rather than the object's history.
    /// </summary>
    private async Task CaptureObjectTypeConfigurationDeletionAsync(Activity activity, MetaverseObjectType objectType, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            async hashKey =>
            {
                // Reload with associations for a complete tombstone; fall back to the caller's entity if already gone.
                var persisted = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(objectType.Id, includeChildObjects: true) ?? objectType;
                return Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Metaverse Object Type {objectType.Id}");
    }

    /// <summary>
    /// Captures a versioned configuration snapshot of a Metaverse Attribute onto its audit Activity via the shared
    /// ConfigurationChangeCaptureService. The attribute is reloaded with its object type associations so the snapshot
    /// reflects persisted truth; call it after the change has been persisted.
    /// </summary>
    private async Task CaptureAttributeConfigurationChangeAsync(Activity activity, int attributeId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.MetaverseAttribute, attributeId,
            async hashKey =>
            {
                var persisted = await Application.Repository.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(attributeId);
                return persisted == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Metaverse Attribute {attributeId}");
    }

    /// <summary>
    /// Captures a tombstone snapshot of a Metaverse Attribute onto its delete Activity, before the attribute is
    /// removed. Matching the Synchronisation Rule and Schedule deletion behaviour, this does not set
    /// <see cref="Activity.MetaverseAttributeId"/> or a version: the attribute is deleted before the Activity
    /// completes, so the Activity is left unlinked and the snapshot is surfaced via the Activity itself rather than
    /// the object's history.
    /// </summary>
    private async Task CaptureAttributeConfigurationDeletionAsync(Activity activity, MetaverseAttribute attribute, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            async hashKey =>
            {
                // Reload with associations for a complete tombstone; fall back to the caller's entity if already gone.
                var persisted = await Application.Repository.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(attribute.Id) ?? attribute;
                return Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Metaverse Attribute {attribute.Id}");
    }

    /// <summary>
    /// Records a System-attributed Create Activity and version-1 baseline snapshot for a built-in Metaverse Object Type
    /// seeded in the current pass, grouped under the seeding pass's parent Activity. The built-in Metaverse Object Types
    /// and Attributes are persisted together in one cross-referencing repository batch (attributes are bound to object
    /// types), so re-routing that batch through individual audited creates would risk the reference resolution;
    /// recording the baseline after the batch keeps the persistence untouched while still giving each built-in object
    /// type a visible, System-attributed origin in its change history and under System Initialisation (matching the
    /// built-in Predefined Searches and Connector Definitions). Idempotency is the caller's responsibility:
    /// <see cref="SeedingServer"/> only calls this for object types it created this pass, so a restart where they already
    /// exist records nothing and it is safe even when configuration change tracking is disabled.
    /// </summary>
    internal async Task RecordSeededMetaverseObjectTypeBaselineAsync(int objectTypeId, string objectTypeName, Guid parentActivityId)
    {
        var activity = new Activity
        {
            TargetName = objectTypeName,
            TargetType = ActivityTargetType.MetaverseObjectType,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CreatedBuiltInMetaverseObjectType), objectTypeName)
        };
        await Application.Activities.CreateSystemActivityAsync(activity);

        try
        {
            await CaptureObjectTypeConfigurationChangeAsync(activity, objectTypeId,
                "Built-in Metaverse Object Type created automatically by JIM.");
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Records a System-attributed Create Activity and version-1 baseline snapshot for a built-in Metaverse Attribute
    /// seeded in the current pass, grouped under the seeding pass's parent Activity. See
    /// <see cref="RecordSeededMetaverseObjectTypeBaselineAsync"/> for why the baseline is recorded after the shared seed
    /// batch rather than through an individual audited create, and for the caller's idempotency contract.
    /// </summary>
    internal async Task RecordSeededMetaverseAttributeBaselineAsync(int attributeId, string attributeName, Guid parentActivityId)
    {
        var activity = new Activity
        {
            TargetName = attributeName,
            TargetType = ActivityTargetType.MetaverseAttribute,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CreatedBuiltInMetaverseAttribute), attributeName)
        };
        await Application.Activities.CreateSystemActivityAsync(activity);

        try
        {
            await CaptureAttributeConfigurationChangeAsync(activity, attributeId,
                "Built-in Metaverse Attribute created automatically by JIM.");
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }
    #endregion

    #region metaverse attribute uniqueness, rename and bindings (issue #377)
    /// <summary>
    /// Determines whether a Metaverse Attribute name is available, comparing ignoring case and leading or trailing spaces
    /// (#3298), so <c>CostCentre</c> and <c> costCentre</c> cannot coexist. Names are stored and returned as-is; only the
    /// comparison ignores case and spaces. Backs the real-time create/rename availability check.
    /// </summary>
    /// <param name="name">The candidate name.</param>
    /// <param name="excludeAttributeId">Optional attribute id to exclude (the attribute being renamed).</param>
    /// <returns>True if no other attribute already uses the name; otherwise false.</returns>
    public async Task<bool> IsMetaverseAttributeNameUniqueAsync(string name, int? excludeAttributeId = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return await FindMetaverseAttributeNameClashAsync(name, excludeAttributeId) == null;
    }

    /// <summary>
    /// The name of the Metaverse Attribute that <paramref name="name"/> clashes with (#3298), as it is stored, or null
    /// when the name is free.
    /// </summary>
    /// <param name="name">The name being given.</param>
    /// <param name="excludeAttributeId">The attribute being renamed, which never clashes with itself; null for a new one.</param>
    public async Task<string?> FindMetaverseAttributeNameClashAsync(string? name, int? excludeAttributeId) =>
        UniqueNames.FindClash(await Application.Repository.Metaverse.GetMetaverseAttributeIdsAndNamesAsync() ?? [],
            name, excludeAttributeId);

    /// <summary>
    /// Refuses a Metaverse Attribute name another attribute already has (#3298), compared ignoring case and leading or
    /// trailing spaces.
    /// </summary>
    /// <exception cref="NameConflictException">The name is taken.</exception>
    public async Task EnsureMetaverseAttributeNameIsUniqueAsync(string? name, int? excludeAttributeId)
    {
        var clash = await FindMetaverseAttributeNameClashAsync(name, excludeAttributeId);
        if (clash != null)
            throw NameConflictException.MetaverseAttribute(name ?? string.Empty, clash);
    }

    /// <summary>
    /// Turns the database's refusal of a Metaverse Attribute name saved by someone else since the check looked (#3298)
    /// into the same refusal the check gives, failing the Activity with it where it was recorded.
    /// </summary>
    private async Task<NameConflictException> RefuseRacedAttributeNameAsync(MetaverseAttribute attribute, int? excludeAttributeId,
        Activity? recordedActivity, NameNotUniqueException cause)
    {
        // Name the attribute that won the race, as it is stored; fall back to the requested name should it have gone again.
        var clash = await FindMetaverseAttributeNameClashAsync(attribute.Name, excludeAttributeId) ?? attribute.Name;
        var conflict = NameConflictException.MetaverseAttribute(attribute.Name, clash, cause);
        if (recordedActivity != null)
            await Application.Activities.FailActivityWithErrorAsync(recordedActivity, conflict.Detail);
        return conflict;
    }

    /// <summary>
    /// Renames a custom Metaverse Attribute through the audited path. Re-checks uniqueness ignoring case and leading or
    /// trailing spaces (excluding the attribute itself, #3298). Built-in attributes are immutable.
    /// </summary>
    /// <exception cref="ArgumentException">No attribute exists with the given id.</exception>
    /// <exception cref="InvalidOperationException">The attribute is built-in.</exception>
    /// <exception cref="NameConflictException">The new name is already used by another attribute.</exception>
    public Task RenameMetaverseAttributeAsync(int attributeId, string newName, MetaverseObject? initiatedBy, string? changeReason = null) =>
        RenameMetaverseAttributeCoreAsync(attributeId, newName, attribute => UpdateMetaverseAttributeAsync(attribute, initiatedBy, changeReason));

    /// <summary>
    /// Renames a custom Metaverse Attribute through the audited path (API-key initiator overload).
    /// </summary>
    public Task RenameMetaverseAttributeAsync(int attributeId, string newName, ApiKey initiatedByApiKey, string? changeReason = null) =>
        RenameMetaverseAttributeCoreAsync(attributeId, newName, attribute => UpdateMetaverseAttributeAsync(attribute, initiatedByApiKey, changeReason));

    private async Task RenameMetaverseAttributeCoreAsync(int attributeId, string newName, Func<MetaverseAttribute, Task> auditedUpdateAsync)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.AttributeNameRequired)), nameof(newName));

        var attribute = await Application.Repository.Metaverse.GetMetaverseAttributeAsync(attributeId, withChangeTracking: true)
            ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.AttributeNotFound), attributeId.ToString()), nameof(attributeId));

        if (attribute.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.AttributeBuiltInCannotRename), attribute.Name));

        // Checked here as well as by the audited update, so a clash is reported ahead of the Expressions check below.
        await EnsureMetaverseAttributeNameIsUniqueAsync(newName, attributeId);

        // An Expression reads an attribute by name, so a rename leaves every Expression naming the old one reading
        // nothing; it is refused, never rewritten. Names ignore case in Expressions, so a case-only rename breaks none.
        if (!string.Equals(attribute.Name, newName, StringComparison.OrdinalIgnoreCase))
        {
            var readers = await GetMetaverseAttributeExpressionReadersAsync(attribute.Id, attribute.Name);
            if (readers.Count > 0)
                throw new AttributeReadByConfigurationException(
                    ServerMessage.Create(nameof(ServerMessages.AttributeRenameReadByExpressions), attribute.Name), readers);
        }

        attribute.Name = newName;
        await auditedUpdateAsync(attribute);
    }

    /// <summary>
    /// Returns the Expressions that read a Metaverse Attribute by name (#2265): what a rename would leave reading
    /// nothing, and so what refuses one. Scoping Criteria comparing the attribute directly follow a rename and are
    /// not included.
    /// </summary>
    public async Task<IReadOnlyList<AttributeReader>> GetMetaverseAttributeExpressionReadersAsync(int attributeId, string attributeName)
    {
        var index = await Application.ConnectedSystems.GetAttributeReaderIndexAsync();
        return index.ForMetaverseAttribute(attributeId, attributeName, expressionsOnly: true);
    }

    /// <summary>
    /// Replaces the advisory Standard Mappings of a custom Metaverse Attribute through the audited path: mappings
    /// absent from <paramref name="standardMappings"/> are removed, matching ones keep their identity (notes
    /// updated), and new ones are added. Built-in attributes are rejected; their Standard Mappings are maintained
    /// by the built-in schema synchronisation pass.
    /// </summary>
    /// <exception cref="ArgumentException">No attribute exists with the given id, or a mapping is invalid
    /// (no standard, empty counterpart name, or a duplicate standard and counterpart name pair).</exception>
    /// <exception cref="InvalidOperationException">The attribute is built-in.</exception>
    public Task UpdateMetaverseAttributeStandardMappingsAsync(int attributeId, List<MetaverseAttributeStandardMapping> standardMappings, MetaverseObject? initiatedBy, string? changeReason = null) =>
        UpdateMetaverseAttributeStandardMappingsCoreAsync(attributeId, standardMappings, attribute => UpdateMetaverseAttributeAsync(attribute, initiatedBy, changeReason));

    /// <summary>
    /// Replaces the advisory Standard Mappings of a custom Metaverse Attribute (API-key initiator overload).
    /// </summary>
    public Task UpdateMetaverseAttributeStandardMappingsAsync(int attributeId, List<MetaverseAttributeStandardMapping> standardMappings, ApiKey initiatedByApiKey, string? changeReason = null) =>
        UpdateMetaverseAttributeStandardMappingsCoreAsync(attributeId, standardMappings, attribute => UpdateMetaverseAttributeAsync(attribute, initiatedByApiKey, changeReason));

    private async Task UpdateMetaverseAttributeStandardMappingsCoreAsync(int attributeId, List<MetaverseAttributeStandardMapping> standardMappings, Func<MetaverseAttribute, Task> auditedUpdateAsync)
    {
        ArgumentNullException.ThrowIfNull(standardMappings);

        if (standardMappings.Any(m => m.Standard == AttributeStandard.NotSet))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.StandardMappingNeedsStandard)), nameof(standardMappings));
        if (standardMappings.Any(m => string.IsNullOrWhiteSpace(m.CounterpartName)))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.StandardMappingNeedsCounterpart)), nameof(standardMappings));

        var duplicateGroup = standardMappings
            .GroupBy(m => (m.Standard, CounterpartName: m.CounterpartName.Trim()))
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicateGroup != null)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.StandardMappingDuplicate), duplicateGroup.Key.Standard.ToString(), duplicateGroup.Key.CounterpartName), nameof(standardMappings));

        // the mappings are child rows of the attribute, so load the attribute tracked with them included
        var attribute = await Application.Repository.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(attributeId, withChangeTracking: true)
            ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.AttributeNotFound), attributeId.ToString()), nameof(attributeId));

        if (attribute.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.StandardMappingsBuiltInCannotModify), attribute.Name));

        // reconcile in place so retained mappings keep their identity: remove absent, update notes on matches, add new
        var staleMappings = attribute.StandardMappings
            .Where(existing => !standardMappings.Any(requested => MappingKeysMatch(requested, existing)))
            .ToList();
        foreach (var staleMapping in staleMappings)
            attribute.StandardMappings.Remove(staleMapping);

        foreach (var requested in standardMappings)
        {
            var existing = attribute.StandardMappings.SingleOrDefault(m => MappingKeysMatch(requested, m));
            if (existing == null)
            {
                attribute.StandardMappings.Add(new MetaverseAttributeStandardMapping
                {
                    Standard = requested.Standard,
                    CounterpartName = requested.CounterpartName.Trim(),
                    Notes = NormaliseNotes(requested.Notes)
                });
            }
            else
            {
                existing.Notes = NormaliseNotes(requested.Notes);
            }
        }

        await auditedUpdateAsync(attribute);
        return;

        // the duplicate check and the reconcile must agree on identity: (standard, trimmed counterpart name), ordinal
        static bool MappingKeysMatch(MetaverseAttributeStandardMapping requested, MetaverseAttributeStandardMapping existing) =>
            existing.Standard == requested.Standard && string.Equals(existing.CounterpartName, requested.CounterpartName.Trim(), StringComparison.Ordinal);

        static string? NormaliseNotes(string? notes) => string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
    }

    /// <summary>
    /// Binds a custom Metaverse Attribute to a Metaverse Object Type, recorded as an audited Activity. Idempotent.
    /// Built-in attributes cannot have their bindings modified.
    /// </summary>
    public Task BindAttributeToObjectTypeAsync(int attributeId, int metaverseObjectTypeId, MetaverseObject? initiatedBy, string? changeReason = null) =>
        BindAttributeToObjectTypeCoreAsync(attributeId, metaverseObjectTypeId, activity => Application.Activities.CreateActivityAsync(activity, initiatedBy), changeReason);

    /// <summary>
    /// Binds a custom Metaverse Attribute to a Metaverse Object Type (API-key initiator overload).
    /// </summary>
    public Task BindAttributeToObjectTypeAsync(int attributeId, int metaverseObjectTypeId, ApiKey initiatedByApiKey, string? changeReason = null) =>
        BindAttributeToObjectTypeCoreAsync(attributeId, metaverseObjectTypeId, activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey), changeReason);

    private async Task BindAttributeToObjectTypeCoreAsync(int attributeId, int metaverseObjectTypeId, Func<Activity, Task> createActivityAsync, string? changeReason)
    {
        var attribute = await Application.Repository.Metaverse.GetMetaverseAttributeAsync(attributeId)
            ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.AttributeNotFound), attributeId.ToString()), nameof(attributeId));

        if (attribute.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.BindingsBuiltInCannotModify), attribute.Name));

        var activity = new Activity
        {
            TargetName = attribute.Name,
            TargetType = ActivityTargetType.MetaverseAttribute,
            TargetOperationType = ActivityTargetOperationType.Update
        };
        await createActivityAsync(activity);

        try
        {
            await Application.Repository.Metaverse.AddAttributeObjectTypeBindingAsync(attributeId, metaverseObjectTypeId);
            await CaptureAttributeConfigurationChangeAsync(activity, attributeId, changeReason);
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            // Activity execution boundary: any failure must be recorded on the Activity, never escape silently.
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }
    #endregion

    #region metaverse attribute destructive-operation safeguards (issue #377)
    /// <summary>
    /// Evaluates the impact of deleting a Metaverse Attribute without performing any change: the per-Object-Type
    /// counts of Metaverse Objects holding a stored value (the only hard block), and the configuration references
    /// that would be cascade-removed. Backs the preview the UI/API renders to drive the type-the-name confirmation.
    /// </summary>
    public async Task<AttributeDeletionImpact> EvaluateAttributeDeletionAsync(MetaverseAttribute attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);

        var valueCounts = await Application.Repository.Metaverse.GetAttributeValueObjectCountsByTypeAsync(attribute.Id);
        var references = await Application.Repository.Metaverse.GetAttributeReferencesAsync(attribute.Id);
        var readers = (await Application.ConnectedSystems.GetAttributeReaderIndexAsync()).ForMetaverseAttribute(attribute.Id, attribute.Name);

        return new AttributeDeletionImpact
        {
            Readers = readers.ToList(),
            AttributeId = attribute.Id,
            AttributeName = attribute.Name,
            BuiltIn = attribute.BuiltIn,
            TotalObjectsWithValues = valueCounts.Sum(v => v.ObjectCount),
            ObjectTypeValueCounts = valueCounts,
            References = references
        };
    }

    /// <summary>
    /// Deletes a custom Metaverse Attribute, cascade-removing its configuration references (bindings, Attribute Flows,
    /// scoping criteria, Object Matching Rules) in dependency order as one transaction. Stored values are the only
    /// hard block: if any Metaverse Object holds a value, no change is made and the returned impact reports the block.
    /// The cascade is audited as a parent delete Activity with a child Activity per removed reference and one for the
    /// attribute removal itself. Built-in attributes cannot be deleted.
    /// </summary>
    /// <returns>The evaluated impact; <see cref="AttributeDeletionImpact.Deleted"/> is true when the delete happened.</returns>
    public Task<AttributeDeletionImpact> DeleteMetaverseAttributeWithCascadeAsync(MetaverseAttribute attribute, MetaverseObject? initiatedBy, string? changeReason = null) =>
        DeleteMetaverseAttributeWithCascadeCoreAsync(attribute, activity => Application.Activities.CreateActivityAsync(activity, initiatedBy), changeReason);

    /// <summary>
    /// Deletes a custom Metaverse Attribute with reference cascade (API-key initiator overload).
    /// </summary>
    public Task<AttributeDeletionImpact> DeleteMetaverseAttributeWithCascadeAsync(MetaverseAttribute attribute, ApiKey initiatedByApiKey, string? changeReason = null) =>
        DeleteMetaverseAttributeWithCascadeCoreAsync(attribute, activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey), changeReason);

    private async Task<AttributeDeletionImpact> DeleteMetaverseAttributeWithCascadeCoreAsync(MetaverseAttribute attribute, Func<Activity, Task> createActivityAsync, string? changeReason)
    {
        ArgumentNullException.ThrowIfNull(attribute);

        if (attribute.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.AttributeBuiltInCannotDelete), attribute.Name));

        var impact = await EvaluateAttributeDeletionAsync(attribute);

        // Stored values and configuration reading the attribute refuse the delete without making any change; the
        // caller surfaces the counts and names each reader. A reader is never cascade-removed (#2265): a Scoping
        // Criterion removed from under a Synchronisation Rule changes which objects the rule manages.
        if (impact.BlockedByValues || impact.BlockedByReaders)
            return impact;

        Log.Debug("DeleteMetaverseAttributeWithCascadeAsync() removing {Attribute} with {ReferenceCount} reference(s)", attribute.Name, impact.References.Count);

        var parent = new Activity
        {
            TargetName = attribute.Name,
            TargetType = ActivityTargetType.MetaverseAttribute,
            TargetOperationType = ActivityTargetOperationType.Delete
        };
        await createActivityAsync(parent);

        try
        {
            // Capture the tombstone snapshot on the parent before the attribute is removed.
            await CaptureAttributeConfigurationDeletionAsync(parent, attribute, changeReason);

            // One child Activity per removed reference, grouped under the parent, so the audit log shows exactly
            // what was removed, by whom, under the one action.
            foreach (var referenceChild in impact.References.Select(reference => new Activity
                     {
                         ParentActivityId = parent.Id,
                         TargetNameDetail = reference.DescriptionDetail,
                         TargetName = reference.Description,
                         TargetContext = attribute.Name,
                         TargetType = ReferenceActivityTargetType(reference.Kind),
                         TargetOperationType = ActivityTargetOperationType.Delete,
                         MessageDetail = ActivityMessage.MetaverseAttributeReferenceRemoved(reference, attribute.Name)
                     }))
            {
                await createActivityAsync(referenceChild);
                await Application.Activities.CompleteActivityAsync(referenceChild);
            }

            // A child Activity for the attribute/binding removal itself.
            var removalChild = new Activity
            {
                ParentActivityId = parent.Id,
                TargetName = attribute.Name,
                TargetType = ActivityTargetType.MetaverseAttribute,
                TargetOperationType = ActivityTargetOperationType.Delete,
                MessageDetail = ActivityMessage.MetaverseAttributeRemoved(attribute.Name)
            };
            await createActivityAsync(removalChild);
            await Application.Activities.CompleteActivityAsync(removalChild);

            // Execute the cascade in a single transaction that leaves nothing dangling.
            await Application.Repository.Metaverse.CascadeDeleteMetaverseAttributeAsync(attribute.Id);

            await Application.Activities.CompleteActivityAsync(parent);
        }
        catch (Exception ex)
        {
            // Activity execution boundary: any failure must be recorded on the parent Activity, never escape silently.
            await Application.Activities.FailActivityWithErrorAsync(parent, ex);
            throw;
        }

        impact.Deleted = true;
        return impact;
    }

    /// <summary>
    /// Evaluates the impact of unassigning a Metaverse Attribute from a single Metaverse Object Type without making
    /// any change. Metaverse Objects <em>of that type</em> holding a stored value are the only hard block. The impact
    /// carries the type-scoped references (the binding plus any references owned by Synchronisation Rules targeting the
    /// type, and Predefined Searches / Example Data templates belonging to it) that the unassignment would remove.
    /// </summary>
    public async Task<AttributeUnassignImpact> EvaluateAttributeUnassignAsync(int attributeId, int metaverseObjectTypeId)
    {
        var attribute = await Application.Repository.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(attributeId)
            ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.AttributeNotFound), attributeId.ToString()), nameof(attributeId));

        var objectType = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(metaverseObjectTypeId, false);
        var objectsWithValues = await Application.Repository.Metaverse.GetAttributeValueObjectCountByTypeAsync(attributeId, metaverseObjectTypeId);
        var references = await Application.Repository.Metaverse.GetAttributeReferencesForObjectTypeAsync(attributeId, metaverseObjectTypeId);
        var readers = (await Application.ConnectedSystems.GetAttributeReaderIndexAsync()).ForMetaverseAttribute(attributeId, attribute.Name, metaverseObjectTypeId);

        return new AttributeUnassignImpact
        {
            Readers = readers.ToList(),
            AttributeId = attributeId,
            AttributeName = attribute.Name,
            BuiltIn = attribute.BuiltIn,
            MetaverseObjectTypeId = metaverseObjectTypeId,
            MetaverseObjectTypeName = objectType?.Name ?? metaverseObjectTypeId.ToString(),
            MetaverseObjectTypePluralName = objectType?.PluralName ?? string.Empty,
            WasBound = attribute.MetaverseObjectTypes.Any(t => t.Id == metaverseObjectTypeId),
            ObjectsWithValues = objectsWithValues,
            References = references
        };
    }

    /// <summary>
    /// Unassigns (unbinds) a custom Metaverse Attribute from a Metaverse Object Type, cascade-removing the references
    /// scoped to that type (references owned by Synchronisation Rules targeting the type, and Predefined Searches /
    /// Example Data templates belonging to it), in dependency order as one transaction, with source-less-parent repair
    /// applied within that set. Attribute-global references (rules targeting other types, and the Service Settings SSO
    /// mapping) are left untouched. Refused (no change) while any Metaverse Object of that type holds a stored value.
    /// Recorded as a parent unassign Activity with a child Activity per removed reference. Built-ins cannot be unassigned.
    /// </summary>
    /// <returns>The evaluated impact; <see cref="AttributeUnassignImpact.Unassigned"/> is true when the unassignment happened.</returns>
    public Task<AttributeUnassignImpact> UnassignAttributeFromObjectTypeAsync(int attributeId, int metaverseObjectTypeId, MetaverseObject? initiatedBy, string? changeReason = null) =>
        UnassignAttributeFromObjectTypeCoreAsync(attributeId, metaverseObjectTypeId, activity => Application.Activities.CreateActivityAsync(activity, initiatedBy), changeReason);

    /// <summary>
    /// Unassigns a custom Metaverse Attribute from a Metaverse Object Type with type-scoped cascade (API-key initiator).
    /// </summary>
    public Task<AttributeUnassignImpact> UnassignAttributeFromObjectTypeAsync(int attributeId, int metaverseObjectTypeId, ApiKey initiatedByApiKey, string? changeReason = null) =>
        UnassignAttributeFromObjectTypeCoreAsync(attributeId, metaverseObjectTypeId, activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey), changeReason);

    private async Task<AttributeUnassignImpact> UnassignAttributeFromObjectTypeCoreAsync(int attributeId, int metaverseObjectTypeId, Func<Activity, Task> createActivityAsync, string? changeReason)
    {
        var impact = await EvaluateAttributeUnassignAsync(attributeId, metaverseObjectTypeId);

        if (impact.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.AttributeBuiltInCannotUnassign), impact.AttributeName));

        // Nothing bound to remove, or blocked by stored values or by configuration reading the attribute on this
        // type: make no change and report via the impact.
        if (!impact.WasBound || impact.BlockedByValues || impact.BlockedByReaders)
            return impact;

        var parent = new Activity
        {
            TargetName = impact.AttributeName,
            TargetContext = impact.MetaverseObjectTypeName,
            TargetType = ActivityTargetType.MetaverseAttribute,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.MetaverseAttributeUnassigned(impact.AttributeName, impact.MetaverseObjectTypeName)
        };
        await createActivityAsync(parent);

        try
        {
            // One child Activity per removed reference (the binding and each type-scoped cascade reference), grouped
            // under the parent unassign Activity, mirroring the delete cascade audit.
            foreach (var referenceChild in impact.References.Select(reference => new Activity
                     {
                         ParentActivityId = parent.Id,
                         TargetNameDetail = reference.DescriptionDetail,
                         TargetName = reference.Description,
                         TargetContext = impact.AttributeName,
                         TargetType = ReferenceActivityTargetType(reference.Kind),
                         TargetOperationType = ActivityTargetOperationType.Delete,
                         MessageDetail = ActivityMessage.MetaverseReferenceRemovedScoped(ActivityMessage.DescribedReference(reference), impact.MetaverseObjectTypeName)
                     }))
            {
                await createActivityAsync(referenceChild);
                await Application.Activities.CompleteActivityAsync(referenceChild);
            }

            await Application.Repository.Metaverse.CascadeUnassignAttributeFromObjectTypeAsync(attributeId, metaverseObjectTypeId);
            await CaptureAttributeConfigurationChangeAsync(parent, attributeId, changeReason);
            await Application.Activities.CompleteActivityAsync(parent);
        }
        catch (Exception ex)
        {
            // Activity execution boundary: any failure must be recorded on the parent Activity, never escape silently.
            await Application.Activities.FailActivityWithErrorAsync(parent, ex);
            throw;
        }

        impact.Unassigned = true;
        return impact;
    }

    /// <summary>
    /// Evaluates the impact of changing a Metaverse Attribute to a proposed data type and plurality without making any
    /// change. While any Metaverse Object holds a value, only a lossless widening (same type, single-valued to
    /// multi-valued) is allowed; <see cref="AttributeSchemaChangeImpact.BlockedByValues"/> reports any other change.
    /// Proposing the current type and plurality is no change, and is never blocked.
    /// </summary>
    public async Task<AttributeSchemaChangeImpact> EvaluateAttributeSchemaChangeAsync(MetaverseAttribute attribute, AttributeDataType proposedType, AttributePlurality proposedPlurality)
    {
        ArgumentNullException.ThrowIfNull(attribute);

        var total = await Application.Repository.Metaverse.GetAttributeValueObjectCountAsync(attribute.Id);
        return new AttributeSchemaChangeImpact
        {
            AttributeId = attribute.Id,
            AttributeName = attribute.Name,
            BuiltIn = attribute.BuiltIn,
            CurrentType = attribute.Type,
            CurrentPlurality = attribute.AttributePlurality,
            ProposedType = proposedType,
            ProposedPlurality = proposedPlurality,
            TotalObjectsWithValues = total
        };
    }

    /// <summary>
    /// Changes a custom Metaverse Attribute's data type and/or plurality through the audited path. While any Metaverse
    /// Object holds a stored value, only a lossless widening (same type, single-valued to multi-valued) is applied;
    /// any other change is refused with no change made, and the returned impact reports the block. Requesting the
    /// attribute's current type and plurality is a no-op: it succeeds, writes nothing and records no Activity or change
    /// history. Built-in attributes cannot be changed.
    /// </summary>
    /// <returns>The evaluated impact; <see cref="AttributeSchemaChangeImpact.Applied"/> is true when the requested schema is in effect.</returns>
    public Task<AttributeSchemaChangeImpact> ChangeMetaverseAttributeSchemaAsync(int attributeId, AttributeDataType newType, AttributePlurality newPlurality, MetaverseObject? initiatedBy, string? changeReason = null) =>
        ChangeMetaverseAttributeSchemaCoreAsync(attributeId, newType, newPlurality, attribute => UpdateMetaverseAttributeAsync(attribute, initiatedBy, changeReason));

    /// <summary>
    /// Changes a custom Metaverse Attribute's data type and/or plurality (API-key initiator overload).
    /// </summary>
    public Task<AttributeSchemaChangeImpact> ChangeMetaverseAttributeSchemaAsync(int attributeId, AttributeDataType newType, AttributePlurality newPlurality, ApiKey initiatedByApiKey, string? changeReason = null) =>
        ChangeMetaverseAttributeSchemaCoreAsync(attributeId, newType, newPlurality, attribute => UpdateMetaverseAttributeAsync(attribute, initiatedByApiKey, changeReason));

    private async Task<AttributeSchemaChangeImpact> ChangeMetaverseAttributeSchemaCoreAsync(int attributeId, AttributeDataType newType, AttributePlurality newPlurality, Func<MetaverseAttribute, Task> auditedUpdateAsync)
    {
        var attribute = await Application.Repository.Metaverse.GetMetaverseAttributeAsync(attributeId, withChangeTracking: true)
            ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.AttributeNotFound), attributeId.ToString()), nameof(attributeId));

        if (attribute.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.AttributeBuiltInCannotChangeType), attribute.Name));

        EnsureAttributeCapability(newType, newPlurality);
        EnsureContributionModeCompatible(attribute.ContributionMode, newType, newPlurality);

        var impact = await EvaluateAttributeSchemaChangeAsync(attribute, newType, newPlurality);

        // The requested schema is already in effect: report success without writing or auditing a change that did not
        // happen. This follows the capability check above, so a no-op cannot wave through a multi-valued Boolean.
        if (impact.IsUnchanged)
        {
            impact.Applied = true;
            return impact;
        }

        // Stored values block every change except a lossless widening (same type, single-valued to multi-valued);
        // make no change and report the refusal via the impact.
        if (impact.BlockedByValues)
            return impact;

        if (impact.TotalObjectsWithValues > 0)
            Log.Information("ChangeMetaverseAttributeSchemaAsync: widening Metaverse Attribute {AttributeId} to multi-valued while {ObjectCount} Metaverse Object(s) hold values",
                attribute.Id, impact.TotalObjectsWithValues);

        attribute.Type = newType;
        attribute.AttributePlurality = newPlurality;
        await auditedUpdateAsync(attribute);

        impact.Applied = true;
        return impact;
    }

    /// <summary>
    /// Refuses a data type and plurality pair the type cannot hold (a multi-valued Boolean), before anything is created,
    /// changed or audited. The Metaverse schema obeys the same capability rule as the Connected System schema.
    /// </summary>
    private static void EnsureAttributeCapability(AttributeDataType type, AttributePlurality plurality)
    {
        if (!AttributeDataTypeCapabilities.IsPermitted(type, plurality))
            throw new UnsupportedAttributePluralityException(type, plurality);
    }

    /// <summary>
    /// Refuses a contribution mode the attribute's data type or plurality cannot use (#3059), before anything is created,
    /// changed or audited. Only Priority is meaningful for a single-valued attribute, since there is only ever one value.
    /// Accumulate is refused for Reference attributes, because a reference is deleted with the Metaverse Object it points
    /// to (#1019), which would break Accumulate's promise that values are kept; a text attribute recording the source's
    /// identifier for the reference is the supported alternative.
    /// </summary>
    private static void EnsureContributionModeCompatible(AttributeContributionMode mode, AttributeDataType type, AttributePlurality plurality)
    {
        if (AttributeContributionModeRules.IsPermitted(mode, type, plurality))
            return;

        var detail = plurality != AttributePlurality.MultiValued
            ? ServerMessage.Create(nameof(ServerMessages.ContributionModeNeedsMultiValued), mode.ToString())
            : type == AttributeDataType.Reference && mode == AttributeContributionMode.Merge
                ? ServerMessage.Create(nameof(ServerMessages.ContributionModeMergeNotForReference))
            : type == AttributeDataType.Reference
                ? ServerMessage.Create(nameof(ServerMessages.ContributionModeNotForReference), mode.ToString())
                : ServerMessage.Create(nameof(ServerMessages.ContributionModeUnsupported), mode.ToString(), type.ToString());
        throw new UnsupportedContributionModeException(mode, type, plurality, detail);
    }

    /// <summary>
    /// Maps a reference kind to the Activity target type used for the child audit Activity that records its removal.
    /// </summary>
    private static ActivityTargetType ReferenceActivityTargetType(AttributeReferenceKind kind) => kind switch
    {
        AttributeReferenceKind.Binding => ActivityTargetType.MetaverseObjectType,
        AttributeReferenceKind.ObjectMatchingRuleTarget => ActivityTargetType.ObjectMatchingRule,
        AttributeReferenceKind.PredefinedSearchAttribute => ActivityTargetType.PredefinedSearch,
        AttributeReferenceKind.PredefinedSearchCriterion => ActivityTargetType.PredefinedSearch,
        AttributeReferenceKind.ExampleDataTemplateAttribute => ActivityTargetType.ExampleDataTemplate,
        AttributeReferenceKind.ExampleDataTemplateAttributeDependency => ActivityTargetType.ExampleDataTemplate,
        AttributeReferenceKind.ServiceSettingsSsoIdentifier => ActivityTargetType.ServiceSetting,
        _ => ActivityTargetType.SynchronisationRule
    };
    #endregion

    #region metaverse object type destructive-operation safeguards (issue #376)
    /// <summary>
    /// Evaluates the impact of deleting a Metaverse Object Type without making any change: the two hard blocks
    /// (Metaverse Objects of the type, and Synchronisation Rules targeting it, both of which the database would
    /// otherwise silently cascade-delete) and the softer references (Predefined Searches, Example Data Templates and
    /// custom attribute bindings) that are cascade-removed when the deletion proceeds. Backs the preview the UI/API
    /// render to drive the type-the-name confirmation.
    /// </summary>
    public async Task<ObjectTypeDeletionImpact> EvaluateObjectTypeDeletionAsync(MetaverseObjectType objectType)
    {
        ArgumentNullException.ThrowIfNull(objectType);

        var metaverseObjectCount = await Application.Repository.Metaverse.GetMetaverseObjectOfTypeCountAsync(objectType.Id);
        var references = await Application.Repository.Metaverse.GetMetaverseObjectTypeReferencesAsync(objectType.Id);

        return new ObjectTypeDeletionImpact
        {
            ObjectTypeId = objectType.Id,
            ObjectTypeName = objectType.Name,
            BuiltIn = objectType.BuiltIn,
            MetaverseObjectCount = metaverseObjectCount,
            SynchronisationRules = references.Where(r => r.Kind == ObjectTypeReferenceKind.SynchronisationRule).ToList(),
            CascadeReferences = references.Where(r => r.Kind != ObjectTypeReferenceKind.SynchronisationRule).ToList()
        };
    }

    /// <summary>
    /// Deletes a custom Metaverse Object Type, cascade-removing its softer configuration references (Predefined
    /// Searches, Example Data Templates and custom attribute bindings) via the database delete cascade as one
    /// transaction. Two hard blocks refuse the deletion without making any change: Metaverse Objects of the type
    /// (identity data), and Synchronisation Rules targeting the type (deleting the type would otherwise cascade-delete
    /// the whole rule). The delete is audited as a parent delete Activity with a tombstone snapshot. Built-in types can
    /// never be deleted.
    /// </summary>
    /// <returns>The evaluated impact; <see cref="ObjectTypeDeletionImpact.Deleted"/> is true when the delete happened.</returns>
    public Task<ObjectTypeDeletionImpact> DeleteMetaverseObjectTypeAsync(MetaverseObjectType objectType, MetaverseObject? initiatedBy, string? changeReason = null) =>
        DeleteMetaverseObjectTypeCoreAsync(objectType, activity => Application.Activities.CreateActivityAsync(activity, initiatedBy), changeReason);

    /// <summary>
    /// Deletes a custom Metaverse Object Type with reference cascade (API-key initiator overload).
    /// </summary>
    public Task<ObjectTypeDeletionImpact> DeleteMetaverseObjectTypeAsync(MetaverseObjectType objectType, ApiKey initiatedByApiKey, string? changeReason = null) =>
        DeleteMetaverseObjectTypeCoreAsync(objectType, activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey), changeReason);

    private async Task<ObjectTypeDeletionImpact> DeleteMetaverseObjectTypeCoreAsync(MetaverseObjectType objectType, Func<Activity, Task> createActivityAsync, string? changeReason)
    {
        ArgumentNullException.ThrowIfNull(objectType);

        if (objectType.BuiltIn)
            throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.ObjectTypeBuiltInCannotDelete), objectType.Name));

        var impact = await EvaluateObjectTypeDeletionAsync(objectType);

        // Hard blocks: live identity data, or Synchronisation Rules whose target this type is. Refuse without making
        // any change; the caller surfaces the counts.
        if (impact.BlockedByObjects || impact.BlockedBySynchronisationRules)
            return impact;

        Log.Debug("DeleteMetaverseObjectTypeAsync() removing {ObjectType} with {ReferenceCount} cascade reference(s)", objectType.Name, impact.CascadeReferences.Count);

        var parent = new Activity
        {
            TargetName = objectType.Name,
            TargetType = ActivityTargetType.MetaverseObjectType,
            TargetOperationType = ActivityTargetOperationType.Delete
        };
        await createActivityAsync(parent);

        try
        {
            // Capture the tombstone snapshot on the parent before the type is removed.
            await CaptureObjectTypeConfigurationDeletionAsync(parent, objectType, changeReason);

            // One child Activity per cascade-removed reference, grouped under the parent, so the audit log shows exactly
            // what was removed under the one action.
            foreach (var referenceChild in impact.CascadeReferences.Select(reference => new Activity
                     {
                         ParentActivityId = parent.Id,
                         TargetName = reference.Description,
                         TargetContext = objectType.Name,
                         TargetType = ObjectTypeReferenceActivityTargetType(reference.Kind),
                         TargetOperationType = ActivityTargetOperationType.Delete,
                         MessageDetail = ActivityMessage.MetaverseReferenceRemovedScoped(reference.Description, objectType.Name)
                     }))
            {
                await createActivityAsync(referenceChild);
                await Application.Activities.CompleteActivityAsync(referenceChild);
            }

            // A child Activity for the object type removal itself.
            var removalChild = new Activity
            {
                ParentActivityId = parent.Id,
                TargetName = objectType.Name,
                TargetType = ActivityTargetType.MetaverseObjectType,
                TargetOperationType = ActivityTargetOperationType.Delete,
                MessageDetail = ActivityMessage.MetaverseObjectTypeRemoved(objectType.Name)
            };
            await createActivityAsync(removalChild);
            await Application.Activities.CompleteActivityAsync(removalChild);

            // Execute the removal; the database cascade removes the softer references in one transaction.
            await Application.Repository.Metaverse.DeleteMetaverseObjectTypeAsync(objectType.Id);

            await Application.Activities.CompleteActivityAsync(parent);
        }
        catch (Exception ex)
        {
            // Activity execution boundary: any failure must be recorded on the parent Activity, never escape silently.
            await Application.Activities.FailActivityWithErrorAsync(parent, ex);
            throw;
        }

        impact.Deleted = true;
        return impact;
    }

    /// <summary>
    /// Maps a Metaverse Object Type reference kind to the Activity target type used for the child audit Activity that
    /// records its cascade removal.
    /// </summary>
    private static ActivityTargetType ObjectTypeReferenceActivityTargetType(ObjectTypeReferenceKind kind) => kind switch
    {
        ObjectTypeReferenceKind.PredefinedSearch => ActivityTargetType.PredefinedSearch,
        ObjectTypeReferenceKind.ExampleDataTemplate => ActivityTargetType.ExampleDataTemplate,
        ObjectTypeReferenceKind.AttributeBinding => ActivityTargetType.MetaverseAttribute,
        _ => ActivityTargetType.MetaverseObjectType
    };
    #endregion

    #region Metaverse Objects
    public async Task<MetaverseObject?> GetMetaverseObjectAsync(Guid id)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectAsync(id);
    }

    /// <summary>
    /// As <see cref="GetMetaverseObjectAsync"/>, but additionally loads the per-value Attribute Priority
    /// provenance (contributing Connected System and Synchronisation Rule) for single-object read paths.
    /// </summary>
    public async Task<MetaverseObject?> GetMetaverseObjectWithProvenanceAsync(Guid id)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectWithProvenanceAsync(id);
    }

    /// <summary>
    /// Loads a Metaverse Object with attribute loading controlled by the specified strategy.
    /// <see cref="MvoAttributeLoadStrategy.CappedMva"/> caps MVA values and includes per-attribute total counts.
    /// </summary>
    public async Task<MvoDetailResult?> GetMetaverseObjectDetailAsync(Guid id, MvoAttributeLoadStrategy loadStrategy)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Mvo.GetDetail")
            .SetTag("id", id)
            .SetTag("strategy", loadStrategy.ToString());
        return await Application.Repository.Metaverse.GetMetaverseObjectDetailAsync(id, loadStrategy);
    }

    // GetMetaverseObjectProvenanceAsync and GetMetaverseAttributeProvenanceAsync (#399) are implemented in
    // MetaverseServer.Provenance.cs.

    /// <summary>
    /// Returns a page of change-history rows for a Metaverse Object, projected into a flat DTO.
    /// Ordered by change time descending. <paramref name="pageSize"/> is clamped to [1, 100].
    /// </summary>
    public async Task<(List<MvoChangeHistoryDto> Items, int TotalCount)> GetMvoChangeHistoryAsync(Guid metaverseObjectId, int page, int pageSize)
    {
        if (page < 1)
            page = 1;
        if (pageSize < 1)
            pageSize = 1;
        if (pageSize > 100)
            pageSize = 100;

        using var span = Diagnostics.Diagnostics.Database.StartSpan("Mvo.GetChangeHistory")
            .SetTag("id", metaverseObjectId)
            .SetTag("page", page)
            .SetTag("pageSize", pageSize);
        var (items, totalCount) = await Application.Repository.Metaverse.GetMvoChangeHistoryAsync(metaverseObjectId, page, pageSize);
        await MarkGeneratedValuesAsync(metaverseObjectId, items);
        return (items, totalCount);
    }

    /// <summary>
    /// The change a Run Profile Execution Item recorded on its Metaverse Object (#2033), in the shape and with the
    /// Generated Value marking object change history gives it; null when the item recorded none.
    /// </summary>
    /// <param name="runProfileExecutionItemId">The item whose change to read.</param>
    /// <param name="metaverseObjectId">The item's Metaverse Object, when it still exists; Generated Values are named
    /// from its current ownership, so a change on a since-deleted object carries no marking.</param>
    public async Task<MvoChangeHistoryDto?> GetMvoChangeForExecutionItemAsync(Guid runProfileExecutionItemId, Guid? metaverseObjectId)
    {
        var change = await Application.Repository.Metaverse.GetMvoChangeForExecutionItemAsync(runProfileExecutionItemId);
        if (change != null && metaverseObjectId.HasValue)
            await MarkGeneratedValuesAsync(metaverseObjectId.Value, [change]);
        return change;
    }

    /// <summary>
    /// Resolves Metaverse Objects that history records name by id (#2669): each live object, else its latest deletion
    /// record, else nothing but the id. Every id given has an entry.
    /// </summary>
    public async Task<Dictionary<Guid, ResolvedObjectReference>> GetMetaverseObjectReferenceSummariesAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        ArgumentNullException.ThrowIfNull(metaverseObjectIds);
        return await Application.Repository.Metaverse.GetMetaverseObjectReferenceSummariesAsync(metaverseObjectIds);
    }

    /// <summary>
    /// One window of the values recorded by the given Metaverse Object changes (#2498), with the contributing Connected
    /// System resolved and Generated Values named as object change history names them. A change to a large group carries
    /// one value change per member, so the change-history shape caps each attribute's values and this reads the rest.
    /// </summary>
    public async Task<RangeResultSet<MvoChangeValueRow>> GetMvoChangeValueRowsAsync(ChangeValueRowQuery query)
    {
        var result = await Application.Repository.Metaverse.GetMvoChangeValueRowsAsync(query);
        foreach (var rows in result.Results.Where(r => r.MetaverseObjectId.HasValue).GroupBy(r => r.MetaverseObjectId!.Value))
            await MarkGeneratedValuesAsync(rows.Key, rows
                .Where(r => r.AttributeId.HasValue)
                .SelectMany(r => (r.PreviousValue is { } previous ? new[] { r.Value, previous } : [r.Value]).Select(v => (r.AttributeId!.Value, v))));
        return result;
    }

    /// <summary>
    /// A summary of each given Metaverse Object change's value rows (#2498), as <see cref="GetMvoChangeValueRowsAsync"/>
    /// reads them: how many are Sets, Adds and Removes, and the one Synchronisation Rule they agree on.
    /// </summary>
    public async Task<List<ChangeValueSummary>> GetMvoChangeValueSummariesAsync(IReadOnlyCollection<Guid> changeIds)
    {
        return await Application.Repository.Metaverse.GetMvoChangeValueSummariesAsync(changeIds);
    }

    /// <summary>
    /// How many of each attribute's value rows on one Metaverse Object change are Sets, Adds and Removes (#2498), as
    /// <see cref="GetMvoChangeValueRowsAsync"/> reads them.
    /// </summary>
    public async Task<List<ChangeValueAttributeSummary>> GetMvoChangeAttributeValueSummariesAsync(Guid changeId)
    {
        return await Application.Repository.Metaverse.GetMvoChangeAttributeValueSummariesAsync(changeId);
    }

    /// <summary>
    /// Names a Generated Value as one on the Changes tab exactly as the inspector's History does (#399).
    /// </summary>
    private Task MarkGeneratedValuesAsync(Guid metaverseObjectId, List<MvoChangeHistoryDto> changes) =>
        MarkGeneratedValuesAsync(metaverseObjectId, changes
            .SelectMany(i => i.AttributeChanges)
            .Where(ac => ac.AttributeId.HasValue)
            .SelectMany(ac => ac.ValueChanges.Select(vc => (ac.AttributeId!.Value, vc))));

    /// <summary>
    /// Names each given value of <paramref name="metaverseObjectId"/>'s attributes a Generated Value or not; shared by
    /// change history and the window reads over a change's values, so the two name them alike.
    /// </summary>
    private async Task MarkGeneratedValuesAsync(Guid metaverseObjectId, IEnumerable<(int AttributeId, MvoValueChangeDto Value)> values)
    {
        var generatedValues = await GetGeneratedValuesByAttributeAsync(metaverseObjectId);
        if (generatedValues.Count == 0)
            return;

        foreach (var (attributeId, valueChange) in values)
        {
            var ownership = generatedValues.GetValueOrDefault(attributeId);
            valueChange.IsGeneratedValue = ProvenanceLogic.IsGeneratedValueRecord(valueChange.ContributedBySyncRuleId, valueChange.ToDisplayString(), ownership);
        }
    }

    public async Task<MetaverseObjectHeader?> GetMetaverseObjectHeaderAsync(Guid id)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectHeaderAsync(id);
    }

    /// <summary>
    /// Who made a Metaverse Object's earliest and latest changes: its Created By and Last Updated By. Both null when
    /// the object has no change history.
    /// </summary>
    public async Task<(MvoChangeInitiatorSummary? Earliest, MvoChangeInitiatorSummary? Latest)> GetMetaverseObjectChangeInitiatorsAsync(Guid id)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectChangeInitiatorsAsync(id);
    }

    /// <summary>
    /// Updates a Metaverse Object and optionally records the update for audit trail.
    /// When additions/removals are provided and change tracking is enabled, a change record is created automatically.
    /// Callers that only update operational metadata (e.g. deletion dates) can omit additions/removals
    /// to skip change tracking. An update that changes attribute values also flags the object for export scope review.
    /// </summary>
    /// <param name="metaverseObject">The MVO to update.</param>
    /// <param name="additions">Attribute values being added (null to skip change tracking).</param>
    /// <param name="removals">Attribute values being removed (null to skip change tracking).</param>
    /// <param name="initiatedByType">The type of principal initiating the update.</param>
    /// <param name="initiatedById">The ID of the principal initiating the update.</param>
    /// <param name="initiatedByName">The display name of the principal initiating the update.</param>
    /// <param name="changeInitiatorType">The mechanism that initiated the update (e.g. System, User).</param>
    /// <param name="activityId">The Activity the update is made in, which the change record links to.</param>
    public async Task UpdateMetaverseObjectAsync(
        MetaverseObject metaverseObject,
        List<MetaverseObjectAttributeValue>? additions = null,
        List<MetaverseObjectAttributeValue>? removals = null,
        ActivityInitiatorType initiatedByType = ActivityInitiatorType.NotSet,
        Guid? initiatedById = null,
        string? initiatedByName = null,
        MetaverseObjectChangeInitiatorType? changeInitiatorType = null,
        Guid? activityId = null)
    {
        await StageEditOutsideSynchronisationAsync(metaverseObject, additions, removals, initiatedByType, initiatedById,
            initiatedByName, changeInitiatorType, activityId);

        await Application.Repository.Metaverse.UpdateMetaverseObjectAsync(metaverseObject);

        // A direct edit is a write outside any Connected System's synchronisation (#1750 Phase 4, FR 9): nothing has run
        // a derived pass on the new values, so mark the hosting systems of every derived flow reading a changed
        // attribute. After the save, so a hosting run that clears the mark has seen the edit.
        if (additions != null || removals != null)
            await MarkDerivedInputChangesAsync(metaverseObject, (additions ?? []).Concat(removals ?? []).ToList());
    }

    /// <summary>
    /// Everything an edit outside synchronisation sets on the object before it is saved (#3059 shares it with the manual
    /// removal of Accumulate values): the change record, the cached name, and the scope review flag with the record of
    /// what changed, so the next synchronisation delivers the edit. Callers apply additions and removals to
    /// <see cref="MetaverseObject.AttributeValues"/> first.
    /// </summary>
    private async Task StageEditOutsideSynchronisationAsync(
        MetaverseObject metaverseObject,
        List<MetaverseObjectAttributeValue>? additions,
        List<MetaverseObjectAttributeValue>? removals,
        ActivityInitiatorType initiatedByType,
        Guid? initiatedById,
        string? initiatedByName,
        MetaverseObjectChangeInitiatorType? changeInitiatorType,
        Guid? activityId)
    {
        // Record change history if additions/removals are provided
        if (additions != null || removals != null)
        {
            await CreateMetaverseObjectChangeAsync(
                metaverseObject,
                additions ?? new List<MetaverseObjectAttributeValue>(),
                removals ?? new List<MetaverseObjectAttributeValue>(),
                initiatedByType,
                initiatedById,
                initiatedByName,
                ObjectChangeType.Updated,
                changeInitiatorType,
                activityId);
        }

        // Keep the denormalised CachedDisplayName in sync if any naming attribute was affected. It must
        // track every tier of ObjectNaming.MetaverseNameAttributes, not just Display Name: the Metaverse
        // list and its ORDER BY read this column without materialising attribute values, so a narrower
        // gate leaves a Group named only by its Common Name sorting and rendering as though it had no
        // name at all. Callers apply additions/removals to AttributeValues before calling this method,
        // so re-deriving from the current collection handles SET, UPDATE, and DELETE cases.
        var nameAttributeChanged = (additions?.Any(av => ObjectNaming.IsMetaverseNameAttribute(av.Attribute?.Name)) ?? false)
            || (removals?.Any(av => ObjectNaming.IsMetaverseNameAttribute(av.Attribute?.Name)) ?? false);
        if (nameAttributeChanged)
            metaverseObject.CachedDisplayName = ObjectNaming.MetaverseNameFrom(metaverseObject.AttributeValues);

        // A changed attribute value is a write outside any synchronisation, so no synchronisation has visited the object
        // to re-evaluate its export scope or to deliver the new value to the systems that hold the object (#2615): flag
        // it, and record what changed, so the next synchronisation of any Connected System reviews it against every export
        // rule and stages the change. Callers passing no changed values update operational metadata, which cannot move an
        // object into or out of scope or change anything an export carries, so they leave both alone. Set before the save
        // so they are written in the same statement as the edit: the drain's guarded clear then sees the row's version
        // move and keeps the flag and the record for a change it loaded the object before.
        if (additions is { Count: > 0 } || removals is { Count: > 0 })
        {
            metaverseObject.LastUpdated = DateTime.UtcNow;
            metaverseObject.ScopeReviewPending = true;
            RecordUnsynchronisedChanges(metaverseObject, additions, removals);
        }
    }

    /// <summary>
    /// Merges one write's changes into what the Metaverse Object already records as awaiting delivery (#2615): a second
    /// edit before the next synchronisation adds to the first's, it never replaces it.
    /// </summary>
    private static void RecordUnsynchronisedChanges(
        MetaverseObject metaverseObject,
        List<MetaverseObjectAttributeValue>? additions,
        List<MetaverseObjectAttributeValue>? removals)
    {
        MetaverseObjectUnsynchronisedChanges? recorded = null;
        try
        {
            recorded = MetaverseObjectUnsynchronisedChanges.FromJson(metaverseObject.UnsynchronisedChangesJson);
        }
        catch (JsonException ex)
        {
            // A document nothing can read cannot be delivered either way, and failing here would fail the write (a
            // sign-in, say) over a record of an earlier one: start afresh, saying so.
            Log.Warning(ex, "RecordUnsynchronisedChanges: the unsynchronised changes recorded on Metaverse Object {MvoId} cannot be read, " +
                "so they are replaced by this write's; the earlier changes will not be delivered to Connected Systems.", metaverseObject.Id);
        }

        recorded ??= new MetaverseObjectUnsynchronisedChanges();
        recorded.Record(additions, removals);
        metaverseObject.UnsynchronisedChangesJson = recorded.ToJson();
    }

    /// <summary>
    /// Metaverse-Derived Attribute Flows (#1750, plan Phase 4): marks, in one bulk update, the joined Connected System
    /// Objects of every Connected System whose import Synchronisation Rules host a derived flow reading (directly or
    /// transitively) an attribute in <paramref name="changedValues"/>, so each system's next synchronisation, delta
    /// included, re-derives. No system is excluded: outside synchronisation nothing has run any derived pass. A direct
    /// edit of a derived attribute itself needs nothing special: its hosting flow reasserts the value by priority on the
    /// next synchronisation, and its readers are marked here like any other.
    /// <para>
    /// A dependency cycle in the enabled derived flows is logged and marks nothing rather than failing the edit: the
    /// edit is already saved, every hosting synchronisation fails hard on the cycle until it is broken, and this path
    /// serves sign-in (the SSO profile refresh), which must not lock an administrator out of fixing the cycle.
    /// </para>
    /// </summary>
    private async Task MarkDerivedInputChangesAsync(MetaverseObject metaverseObject, List<MetaverseObjectAttributeValue> changedValues)
    {
        const string writerName = "Metaverse Object edit";
        if (changedValues.Count == 0)
            return;

        if (metaverseObject.Type == null)
        {
            Log.Warning("{Writer}: Metaverse Object {MvoId} has no Metaverse Object Type loaded; cannot determine which Connected " +
                "Systems' derived Attribute Flows read its changed attributes, so none are marked.", writerName, metaverseObject.Id);
            return;
        }

        var metaverseObjectTypeId = metaverseObject.Type.Id;
        DerivedFlowGraph? graph;
        try
        {
            // Only the object's own type matters, so only that type's import rules are read (as save-time validation
            // does), with the type's attributes for resolving mv["..."] names.
            var importRules = await Application.Repository.ConnectedSystems.GetImportSyncRulesForMetaverseObjectTypeAsync(metaverseObjectTypeId);
            var metaverseObjectType = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(metaverseObjectTypeId, true);
            graph = DerivedFlowGraphFactory.Create(importRules,
                metaverseObjectType == null ? [] : [metaverseObjectType]);
        }
        catch (DerivedFlowCycleException ex)
        {
            Log.Error("{Writer}: Metaverse Object {MvoId} was updated, but no Connected System was marked for derived Attribute Flow " +
                "re-evaluation because the enabled derived flows contain a dependency cycle: {Message}",
                writerName, metaverseObject.Id, LogSanitiser.Sanitise(ex.Message));
            return;
        }

        var marks = new DerivedInputMarkBatch(graph, writerName);
        marks.Collect(metaverseObject, changedValues);
        await marks.FlushAsync(Application.SyncRepo);
        marks.LogSummary();
    }

    /// <summary>
    /// Creates a MetaverseObjectChange record and adds it to the MVO's Changes collection.
    /// Called internally by CreateMetaverseObjectAsync and UpdateMetaverseObjectAsync.
    /// Also available to ExampleDataServer for batch operations where change records
    /// are attached to MVOs before bulk persistence.
    /// Sync operations use a separate batched approach in SyncTaskProcessorBase.
    /// </summary>
    internal async Task CreateMetaverseObjectChangeAsync(
        MetaverseObject metaverseObject,
        IReadOnlyCollection<MetaverseObjectAttributeValue> additions,
        IReadOnlyCollection<MetaverseObjectAttributeValue> removals,
        ActivityInitiatorType initiatedByType = ActivityInitiatorType.NotSet,
        Guid? initiatedById = null,
        string? initiatedByName = null,
        ObjectChangeType changeType = ObjectChangeType.Updated,
        MetaverseObjectChangeInitiatorType? changeInitiatorType = null,
        Guid? activityId = null)
    {
        // Check if MVO change tracking is enabled
        var changeTrackingEnabled = await Application.ServiceSettings.GetMvoChangeTrackingEnabledAsync();
        if (!changeTrackingEnabled)
            return;

        if (additions.Count == 0 && removals.Count == 0)
            return;

        // Derive change initiator type if not explicitly specified
        var effectiveChangeInitiatorType = changeInitiatorType
            ?? (initiatedByType == ActivityInitiatorType.User
                ? MetaverseObjectChangeInitiatorType.User
                : MetaverseObjectChangeInitiatorType.NotSet);

        // Create MVO change object
        var change = new MetaverseObjectChange
        {
            // The carrier's persister sets the id again once the object has one: a new object has none yet (#2669).
            MetaverseObjectId = metaverseObject.Id,
            ChangeType = changeType,
            ChangeTime = DateTime.UtcNow,
            InitiatedByType = initiatedByType,
            InitiatedById = initiatedById,
            InitiatedByName = initiatedByName,
            ChangeInitiatorType = effectiveChangeInitiatorType,
            ActivityId = activityId
        };

        // Contributor provenance (#1519 follow-up): a value being added here may be a value whose
        // ContributedBySyncRule navigation was never loaded (e.g. a value handed in fresh from a portal
        // edit that only set the FK), so resolve any unloaded names via a single batched lookup.
        var syncRuleNameCache = new SyncRuleNameResolverCache(Application.SyncRepo);
        await syncRuleNameCache.WarmAsync(additions.Concat(removals)
            .Where(av => av.ContributedBySyncRuleId.HasValue && av.ContributedBySyncRule == null)
            .Select(av => av.ContributedBySyncRuleId!.Value));

        // Create attribute change records
        foreach (var addition in additions)
        {
            change.AddAttributeValueChange(addition, ValueChangeType.Add, syncRuleNameCache.Resolve);
        }

        foreach (var removal in removals)
        {
            change.AddAttributeValueChange(removal, ValueChangeType.Remove, syncRuleNameCache.Resolve);
        }

        // Add to MVO's Changes collection
        metaverseObject.Changes.Add(change);
    }

    public async Task<MetaverseObject?> GetMetaverseObjectByTypeAndAttributeAsync(MetaverseObjectType metaverseObjectType, MetaverseAttribute metaverseAttribute, string attributeValue)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectByTypeAndAttributeAsync(metaverseObjectType, metaverseAttribute, attributeValue);
    }

    public async Task<MetaverseObject?> GetMetaverseObjectByTypeAndAttributeAsync(MetaverseObjectType metaverseObjectType, MetaverseAttribute metaverseAttribute, Guid attributeValue)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectByTypeAndAttributeAsync(metaverseObjectType, metaverseAttribute, attributeValue);
    }

    /// <summary>
    /// Gets one row per Connected System Object joined to a Metaverse Object, for the Metaverse Object's
    /// Connections tab (#1519): the object's identity, its Connected System, its role (source/target, derived from
    /// enabled Synchronisation Rules for its Connected System Object Type), its join type, its derived
    /// connection state (D-S7) and when it was last synchronised. Returns an empty list for an unknown
    /// Metaverse Object rather than throwing; callers distinguish "no connections" from "no such object"
    /// via <see cref="GetMetaverseObjectHeaderAsync"/> where that distinction matters.
    /// </summary>
    /// <remarks>
    /// Reads: one query for the joined Connected System Objects (with Type and Connected System),
    /// one for the Metaverse Object's own type (to scope the Synchronisation Rule lookup), one for every
    /// Synchronisation Rule of that Metaverse Object Type (used to derive <c>IsSource</c>/<c>IsTarget</c>
    /// per row without a query per object), and one batched Pending Export lookup
    /// (<see cref="IConnectedSystemRepository.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync"/>)
    /// keyed by every joined object's id. Never a query per object.
    /// </remarks>
    public async Task<List<MetaverseObjectConnection>> GetMetaverseObjectConnectionsAsync(Guid metaverseObjectId)
    {
        var joinedCsos = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsCoreByMetaverseObjectIdAsync(metaverseObjectId);
        if (joinedCsos.Count == 0)
            return [];

        var mvoHeader = await Application.Repository.Metaverse.GetMetaverseObjectHeaderAsync(metaverseObjectId);
        IList<SyncRuleHeader> syncRuleHeaders = mvoHeader != null
            ? await Application.Repository.ConnectedSystems.GetSyncRuleHeadersAsync(mvoHeader.TypeId)
            : new List<SyncRuleHeader>();

        var pendingExportsByCsoId = await Application.Repository.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(
            joinedCsos.Select(cso => cso.Id));

        var connections = new List<MetaverseObjectConnection>(joinedCsos.Count);
        foreach (var cso in joinedCsos)
        {
            var rulesForThisConnection = syncRuleHeaders.Where(sr =>
                sr.ConnectedSystemId == cso.ConnectedSystemId && sr.ConnectedSystemObjectTypeId == cso.TypeId);

            var isSource = false;
            var isTarget = false;
            foreach (var rule in rulesForThisConnection.Where(sr => sr.Enabled))
            {
                if (rule.Direction == SyncRuleDirection.Import)
                    isSource = true;
                else if (rule.Direction == SyncRuleDirection.Export)
                    isTarget = true;
            }

            pendingExportsByCsoId.TryGetValue(cso.Id, out var pendingExport);
            var row = new MetaverseObjectConnection();
            PopulateConnectionRow(row, cso, isSource, isTarget, pendingExport);
            connections.Add(row);
        }

        return connections;
    }

    /// <summary>
    /// Creates a Metaverse Object and optionally records the creation for audit trail.
    /// Change tracking is handled automatically when enabled; callers just pass initiator info. The object is also
    /// flagged for export scope review, as it is created outside any synchronisation.
    /// </summary>
    /// <param name="metaverseObject">The MVO to create.</param>
    /// <param name="initiatedByType">The type of principal initiating the creation.</param>
    /// <param name="initiatedById">The ID of the principal initiating the creation.</param>
    /// <param name="initiatedByName">The display name of the principal initiating the creation.</param>
    /// <param name="changeInitiatorType">The mechanism that initiated the creation (e.g. System, ExampleData).</param>
    /// <param name="activityId">The Activity the creation is made in, which the change record links to.</param>
    public async Task CreateMetaverseObjectAsync(
        MetaverseObject metaverseObject,
        ActivityInitiatorType initiatedByType = ActivityInitiatorType.NotSet,
        Guid? initiatedById = null,
        string? initiatedByName = null,
        MetaverseObjectChangeInitiatorType? changeInitiatorType = null,
        Guid? activityId = null)
    {
        // Record change history if enabled (before persist so EF saves in same transaction)
        if (metaverseObject.AttributeValues.Count > 0)
        {
            await CreateMetaverseObjectChangeAsync(
                metaverseObject,
                metaverseObject.AttributeValues,
                new List<MetaverseObjectAttributeValue>(),
                initiatedByType,
                initiatedById,
                initiatedByName,
                ObjectChangeType.Created,
                changeInitiatorType,
                activityId);
        }

        // Keep the denormalised CachedDisplayName in sync with the canonical attribute value.
        metaverseObject.CachedDisplayName = ObjectNaming.MetaverseNameFrom(metaverseObject.AttributeValues);

        // Created outside any synchronisation, so none has visited it to evaluate its export scope (#2615): flag it, and
        // the next synchronisation of any Connected System reviews it against every export rule, whether the rule that
        // covers it existed before the object or not.
        metaverseObject.ScopeReviewPending = true;

        await Application.Repository.Metaverse.CreateMetaverseObjectAsync(metaverseObject);
    }

    /// <summary>
    /// Creates multiple Metaverse Objects in a single batch operation.
    /// This is more efficient than calling CreateMetaverseObjectAsync for each object.
    /// </summary>
    /// <param name="metaverseObjects">The list of Metaverse Objects to create.</param>
    public async Task CreateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
    {
        await Application.Repository.Metaverse.CreateMetaverseObjectsAsync(metaverseObjects);
    }

    /// <summary>
    /// Removes every Metaverse Object a synchronisation page projected and never published (#2848): at the Worker's start,
    /// nothing is synchronising, so each one still recorded as unpublished was left by a Worker that stopped mid-page. See
    /// <see cref="ISyncRepository.RemoveUnpublishedMetaverseObjectsAsync"/>.
    /// </summary>
    public Task<UnpublishedMetaverseObjectRemoval> RemoveUnpublishedMetaverseObjectsAsync()
        => Application.SyncRepo.RemoveUnpublishedMetaverseObjectsAsync();

    /// <summary>
    /// Updates multiple Metaverse Objects in a single batch operation.
    /// This is more efficient than calling UpdateMetaverseObjectAsync for each object.
    /// </summary>
    /// <param name="metaverseObjects">The list of Metaverse Objects to update.</param>
    public async Task UpdateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
    {
        await Application.Repository.Metaverse.UpdateMetaverseObjectsAsync(metaverseObjects);
    }

    /// <summary>
    /// Deletes a Metaverse Object and optionally records the deletion for audit trail.
    /// Captures the final attribute values on the deletion change record for audit purposes.
    /// </summary>
    /// <param name="metaverseObject">The MVO to delete.</param>
    /// <param name="initiatedByType">The type of principal initiating the deletion.</param>
    /// <param name="initiatedById">The ID of the principal initiating the deletion.</param>
    /// <param name="initiatedByName">The display name of the principal initiating the deletion.</param>
    /// <param name="finalAttributeValues">Pre-captured attribute values to record as the final state.
    /// Required when the sync processor has already recalled attributes from the MVO before deletion.
    /// When null, the method uses the MVO's current attribute values (loading from DB if needed).</param>
    /// <param name="activityId">The Activity the deletion is made in, which the change record links to. It can differ
    /// from the initiator: housekeeping records the principal that scheduled the deletion, in its own Activity.</param>
    public async Task DeleteMetaverseObjectAsync(
        MetaverseObject metaverseObject,
        ActivityInitiatorType initiatedByType = ActivityInitiatorType.NotSet,
        Guid? initiatedById = null,
        string? initiatedByName = null,
        List<MetaverseObjectAttributeValue>? finalAttributeValues = null,
        Guid? activityId = null)
    {
        // Check if MVO change tracking is enabled
        var changeTrackingEnabled = await Application.ServiceSettings.GetMvoChangeTrackingEnabledAsync();

        if (changeTrackingEnabled)
        {
            // Determine the attribute values to capture as final state.
            // The sync processor path passes pre-captured values (snapshotted before attribute recall).
            // The housekeeping path doesn't pass them, so we use the MVO's current values
            // (loading from DB if needed since GetMetaverseObjectsEligibleForDeletionAsync
            // doesn't include AttributeValues).
            var attributesToCapture = finalAttributeValues;
            if (attributesToCapture == null)
            {
                if (metaverseObject.AttributeValues.Count == 0)
                {
                    await Application.Repository.Metaverse.LoadMetaverseObjectAttributeValuesAsync(metaverseObject);
                }
                attributesToCapture = metaverseObject.AttributeValues.ToList();
            }

            // Capture the MVO ID before deletion — EF Core may clear the Id property after SaveChangesAsync.
            var mvoId = metaverseObject.Id;

            // Resolve the name: prefer the MVO's own resolution (computed from AttributeValues), but if
            // attributes were already recalled (sync processor path), derive it from the snapshot.
            var displayName = metaverseObject.Name ?? ObjectNaming.MetaverseNameFrom(attributesToCapture);

            // Create a deletion change record, naming the object by its subject id as every record of it does: a plain
            // id with no foreign key, so it stays once the object is gone (#2669).
            var change = new MetaverseObjectChange
            {
                ChangeType = ObjectChangeType.Deleted,
                ChangeTime = DateTime.UtcNow,
                InitiatedByType = initiatedByType,
                InitiatedById = initiatedById,
                InitiatedByName = initiatedByName,
                ChangeInitiatorType = initiatedByType == ActivityInitiatorType.User
                    ? MetaverseObjectChangeInitiatorType.User
                    : MetaverseObjectChangeInitiatorType.NotSet,
                MetaverseObjectId = mvoId,
                // The redundant deletion column, until it is retired
                DeletedMetaverseObjectId = mvoId,
                DeletedObjectTypeId = metaverseObject.Type?.Id,
                DeletedObjectDisplayName = displayName,
                ActivityId = activityId,
                DeletedByRunProfileExecutionItemId = metaverseObject.DeletingRunProfileExecutionItemId
            };

            // Contributor provenance (#1519 follow-up): the sync processor path passes a snapshot taken
            // before attribute recall, whose values may not have their ContributedBySyncRule navigation
            // loaded; resolve any such ids via a single batched lookup rather than leaving the name null.
            var syncRuleNameCache = new SyncRuleNameResolverCache(Application.SyncRepo);
            await syncRuleNameCache.WarmAsync(attributesToCapture
                .Where(av => av.ContributedBySyncRuleId.HasValue && av.ContributedBySyncRule == null)
                .Select(av => av.ContributedBySyncRuleId!.Value));

            // Capture final attribute values as removals so the deletion change
            // record preserves the final state of the object for audit purposes.
            foreach (var attributeValue in attributesToCapture)
            {
                change.AddAttributeValueChange(attributeValue, ValueChangeType.Remove, syncRuleNameCache.Resolve);
            }

            // Delete the MVO first, then save the change record afterwards.
            // IMPORTANT: The change record intentionally does NOT set MetaverseObject navigation property
            // and is saved AFTER deletion to avoid two problems:
            // 1. Setting MetaverseObject would cause EF Core to track the entity and trigger FK issues
            // 2. Calling SaveChangesAsync before deletion would flush ALL tracked changes in the
            //    change tracker (including pending MVO deletions from the sync batch), causing FK
            //    constraint violations on MetaverseObjectAttributeValues reference FKs.
            // The deletion change record always has null MetaverseObjectId since the MVO no longer
            // exists — GetDeletedMvoChangeHistoryAsync finds related changes via DeletedObjectDisplayName
            // and DeletedObjectTypeId instead.
            // The deletion and its record in one transaction (#2669), so a failure between the two cannot leave the
            // object gone with no record of its going. The transaction is begun on the synchronisation repository,
            // which works on the same database context as the Metaverse repository (both are the one
            // PostgresDataRepository's), so the writes below join it.
            await using var transaction = await Application.SyncRepo.BeginTransactionAsync();
            await Application.Repository.Metaverse.DeleteMetaverseObjectAsync(metaverseObject);

            // Insert the change record via raw SQL, bypassing EF Core's change tracker.
            // Using CreateMetaverseObjectChangeAsync (which calls SaveChangesAsync) would flush
            // ALL tracked entities, including CSOs with stale FK references to the just-deleted MVO,
            // causing FK constraint violations.
            await Application.Repository.Metaverse.CreateMetaverseObjectChangeDirectAsync(change);
            if (transaction != null)
                await transaction.CommitAsync();
            return;
        }

        await Application.Repository.Metaverse.DeleteMetaverseObjectAsync(metaverseObject);
    }

    /// <summary>
    /// Gets Metaverse Objects that are eligible for automatic deletion based on deletion rules.
    /// Returns MVOs where the grace period has elapsed after all connectors were disconnected.
    /// Protected objects (Origin=Internal) are never returned.
    /// </summary>
    /// <param name="maxResults">Maximum number of results to return.</param>
    /// <returns>List of MVOs eligible for deletion.</returns>
    public async Task<List<MetaverseObject>> GetMetaverseObjectsEligibleForDeletionAsync(int maxResults = 100)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsEligibleForDeletionAsync(maxResults);
    }

    public async Task<int> GetMetaverseObjectCountAsync()
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectCountAsync();
    }

    public async Task<int> GetMetaverseObjectOfTypeCountAsync(MetaverseObjectType metaverseObjectType)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectOfTypeCountAsync(metaverseObjectType.Id);
    }

    /// <summary>
    /// How many Metaverse Objects of a type are flagged for review against every export rule at the next synchronisation
    /// of any Connected System (#2615). Zero when none are.
    /// </summary>
    public async Task<int> GetExportReviewPendingCountAsync(int metaverseObjectTypeId)
    {
        var counts = await Application.Repository.Metaverse.GetExportReviewPendingCountsAsync([metaverseObjectTypeId]);
        return counts.GetValueOrDefault(metaverseObjectTypeId);
    }

    /// <summary>
    /// Gets a paginated list of lightweight Metaverse Object headers with only the attributes defined
    /// in the PredefinedSearch projected directly in SQL for optimum performance at scale.
    /// </summary>
    public async Task<PagedResultSet<MetaverseObjectHeader>> GetMetaverseObjectHeadersPagedAsync(
        PredefinedSearch predefinedSearch,
        int page = 1,
        int pageSize = 20,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        int? hasAttributeId = null)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectHeadersPagedAsync(
            predefinedSearch, page, pageSize, searchQuery, sortBy, sortDescending, hasAttributeId);
    }

    /// <summary>
    /// Gets a window of lightweight Metaverse Object headers addressed by absolute offset and count, for virtualised
    /// (infinite-scroll) list views. Shares its query and projection with <see cref="GetMetaverseObjectHeadersPagedAsync"/>.
    /// Pass <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller already
    /// knows the total; the returned total is then null rather than zero.
    /// </summary>
    public async Task<RangeResultSet<MetaverseObjectHeader>> GetMetaverseObjectHeadersRangeAsync(
        PredefinedSearch predefinedSearch,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        int? hasAttributeId = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectHeadersRangeAsync(
            predefinedSearch, offset, count, searchQuery, sortBy, sortDescending, hasAttributeId, includeTotalCount);
    }

    /// <summary>
    /// Gets a paginated list of Metaverse Objects with optional filtering by type, search query, or specific attribute value.
    /// </summary>
    /// <param name="page">The page number (1-based).</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <param name="searchQuery">Optional search query to filter by display name.</param>
    /// <param name="sortDescending">Whether to sort in descending order by created date.</param>
    /// <param name="attributes">Optional list of attribute names to include. DisplayName is always included.</param>
    /// <param name="filterAttributeName">Optional attribute name to filter by (must be used with filterAttributeValue).</param>
    /// <param name="filterAttributeValue">Optional attribute value to filter by (exact match, case-insensitive).</param>
    /// <returns>A paged result set of Metaverse Object headers.</returns>
    public async Task<PagedResultSet<MetaverseObjectHeader>> GetMetaverseObjectsAsync(
        int page = 1,
        int pageSize = 20,
        int? objectTypeId = null,
        string? searchQuery = null,
        bool sortDescending = true,
        IEnumerable<string>? attributes = null,
        string? filterAttributeName = null,
        string? filterAttributeValue = null)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsAsync(
            page, pageSize, objectTypeId, searchQuery, sortDescending, attributes, filterAttributeName, filterAttributeValue);
    }

    /// <summary>
    /// Gets the count of Metaverse Objects with optional filtering by type, search query, or specific attribute value.
    /// Optimised for fast counting without loading entity data.
    /// </summary>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <param name="searchQuery">Optional search query to filter by display name (partial match, case-insensitive).</param>
    /// <param name="filterAttributeName">Optional attribute name to filter by (must be used with filterAttributeValue).</param>
    /// <param name="filterAttributeValue">Optional attribute value to filter by (exact match, case-insensitive).</param>
    /// <returns>The count of matching Metaverse Objects.</returns>
    public async Task<int> GetMetaverseObjectsCountAsync(
        int? objectTypeId = null,
        string? searchQuery = null,
        string? filterAttributeName = null,
        string? filterAttributeValue = null)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsCountAsync(
            objectTypeId, searchQuery, filterAttributeName, filterAttributeValue);
    }

    /// <summary>
    /// Returns a paginated set of attribute values for a specific attribute on a Metaverse Object.
    /// Supports server-side search and pagination for large multi-valued attributes.
    /// </summary>
    public async Task<PagedResultSet<MetaverseObjectAttributeValue>> GetAttributeValuesPagedAsync(
        Guid metaverseObjectId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null)
    {
        return await Application.Repository.Metaverse.GetAttributeValuesPagedAsync(
            metaverseObjectId, attributeName, page, pageSize, searchText);
    }

    /// <summary>
    /// Gets a window of one attribute's values on a Metaverse Object addressed by absolute offset and count, for
    /// a virtualised (infinite-scroll) multi-valued attribute on the object's detail page. Ordered by value id,
    /// and shares its query core with <see cref="GetAttributeValuesPagedAsync"/>. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller
    /// already knows the total; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="metaverseObjectId">The Metaverse Object whose values are wanted.</param>
    /// <param name="attributeName">The attribute whose values are wanted.</param>
    /// <param name="offset">The zero-based index of the first value wanted; negative values read as zero.</param>
    /// <param name="count">How many values are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional case-insensitive search over the stored value and the referenced
    /// object's own values.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window; counting is the
    /// expensive half of a window read, so callers that already hold the total pass false and receive a null total.</param>
    public async Task<RangeResultSet<MetaverseObjectAttributeValue>> GetAttributeValuesRangeAsync(
        Guid metaverseObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.Metaverse.GetAttributeValuesRangeAsync(
            metaverseObjectId, attributeName, offset, count, searchText, includeTotalCount);
    }

    /// <summary>
    /// Marks MVOs as disconnected that will become orphaned when the specified Connected System is deleted,
    /// applying the same mode-aware trigger semantics as the sync engine's disconnect evaluation (#119).
    /// This sets LastConnectorDisconnectedDate so housekeeping will delete them after the grace period, and
    /// records the deleted system as the deletion trigger plus a decision-time policy snapshot on each
    /// marked MVO, consistent with the worker path's MarkMvoForDeletionAsync.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being deleted.</param>
    /// <returns>The number of MVOs marked for deletion.</returns>
    public async Task<int> MarkOrphanedMvosForDeletionAsync(int connectedSystemId)
    {
        Log.Information("MarkOrphanedMvosForDeletionAsync: Finding orphaned MVOs for Connected System {Id}", connectedSystemId);

        // Find MVOs that will become orphaned when this Connected System is deleted
        var orphanedMvos = await Application.Repository.Metaverse.GetMvosOrphanedByConnectedSystemDeletionAsync(connectedSystemId);

        if (orphanedMvos.Count == 0)
        {
            Log.Information("MarkOrphanedMvosForDeletionAsync: No orphaned MVOs found for Connected System {Id}", connectedSystemId);
            return 0;
        }

        Log.Information("MarkOrphanedMvosForDeletionAsync: Found {Count} orphaned MVOs for Connected System {Id}", orphanedMvos.Count, connectedSystemId);

        // Resolve system names once for the event-time name snapshots; the map survives the deletion of
        // the system itself on the stored records.
        var systemNamesById = await Application.Repository.ConnectedSystems.GetConnectedSystemNamesAsync();
        var deletedSystemName = ResolveConnectedSystemName(connectedSystemId, systemNamesById);

        // Mark them as disconnected so housekeeping will delete them after the grace period. The policy
        // facts (rule, mode, sources, grace period) are identical per object type, so one decision-time
        // snapshot serves every MVO in a group; groups additionally split by which listed sources remain
        // connected (only possible in Specific mode) so each snapshot's remaining-source facts are exact.
        var markedCount = 0;
        var groups = orphanedMvos
            .GroupBy(mvo => new
            {
                TypeId = mvo.Type?.Id ?? 0,
                RemainingSourcesKey = string.Join(",", GetRemainingConnectedSourceSystemIds(mvo, connectedSystemId))
            });
        foreach (var group in groups)
        {
            var groupTemplate = group.First();
            var policySnapshotJson = BuildMvoDeletionPolicySnapshotJson(groupTemplate, connectedSystemId, deletedSystemName, systemNamesById);
            var groupMvoIds = group.Select(mvo => mvo.Id).ToList();
            markedCount += await Application.Repository.Metaverse.MarkMvosAsDisconnectedAsync(
                groupMvoIds, connectedSystemId, deletedSystemName, policySnapshotJson);
        }

        Log.Information("MarkOrphanedMvosForDeletionAsync: Marked {Count} MVOs for deletion for Connected System {Id}", markedCount, connectedSystemId);

        return markedCount;
    }

    /// <summary>
    /// The state-convergent zero-join pass (#1605 Functional Requirement 10): finds every Projected
    /// Metaverse Object with no joined Connected System Object at all, no existing deletion marking, and a
    /// type whose Deletion Rule is state-convergent (When Last Connector Disconnected, or When Authoritative
    /// Source Disconnected with no configured trigger sources or in the all-sources trigger mode), and marks
    /// it for deletion with a null triggering system, since there is no specific disconnection event to
    /// attribute the decision to. Always a marking, never an immediate delete, even for a no-grace type:
    /// housekeeping's next tick deletes it (<c>GetMetaverseObjectsEligibleForDeletionAsync</c> treats a null
    /// grace period as immediately eligible), which keeps this pass a pure, idempotent state scan rather
    /// than a second place that flushes deletions.
    /// <para>
    /// Runs metaverse-wide, not scoped to one Connected System: it exists to find historical strays (a clear
    /// that predates this feature, or several disconnections over time) as much as objects the current run
    /// just orphaned. Called from both the post-clear reconciliation sweep and
    /// <see cref="ConnectedSystemServer.ExecuteDeletionAsync"/>, which is why the caller supplies its own
    /// description of what found them for the execution item's detail message.
    /// </para>
    /// </summary>
    /// <param name="activity">The run's Activity: source of the initiator triad recorded on each marking,
    /// and the target of the Run Profile Execution Items this pass records.</param>
    /// <param name="causeDescription">Names the caller for the execution item's detail message, e.g. "the
    /// post-clear reconciliation" or "the Connected System deletion".</param>
    /// <returns>The number of Metaverse Objects marked.</returns>
    public async Task<int> MarkStateConvergentZeroJoinMvosForDeletionAsync(Activity activity, string causeDescription)
    {
        ArgumentNullException.ThrowIfNull(activity);

        const int pageSize = 10_000;
        var markedCount = 0;
        var cursor = Guid.Empty;

        while (true)
        {
            var page = await Application.Repository.Metaverse.GetStateConvergentZeroJoinMetaverseObjectsAsync(cursor, pageSize);
            if (page.Count == 0)
                break;

            cursor = page[^1].Id;

            // The policy facts (rule, mode, grace period) are identical per object type, so one snapshot and
            // one marking call serve every object of that type on this page.
            var executionItems = new List<ActivityRunProfileExecutionItem>();
            foreach (var group in page.GroupBy(mvo => mvo.Type!.Id))
            {
                var groupTemplate = group.First();
                var type = groupTemplate.Type!;
                var gracePeriod = type.DeletionGracePeriod;
                var deletionEligibleDate = gracePeriod.HasValue && gracePeriod.Value > TimeSpan.Zero
                    ? DateTime.UtcNow.Add(gracePeriod.Value)
                    : (DateTime?)null;

                var snapshot = new MvoDeletionPolicySnapshot
                {
                    DeletionRule = type.DeletionRule,
                    TriggerMode = type.DeletionTriggerMode,
                    GracePeriod = gracePeriod,
                    ReasonCode = CausalReasonCode.NoConnectorRemainsStateConvergence,
                    DeletionEligibleDate = deletionEligibleDate
                    // TriggeringSystemId/Name deliberately left null: there is no disconnection event.
                };
                var policySnapshotJson = snapshot.ToJson();

                // Each object is marked with the item recording its marking, so the housekeeping deletion that
                // follows can name the run that scheduled it (#1811).
                var groupItems = group.Select(mvo => (Mvo: mvo, Item: BuildZeroJoinExecutionItem(mvo, causeDescription, policySnapshotJson))).ToList();
                markedCount += await Application.Repository.Metaverse.MarkMvosAsDisconnectedWithNoTriggerAsync(
                    groupItems.Select(pair => (pair.Mvo.Id, pair.Item.Id)).ToList(),
                    activity.InitiatedByType, activity.InitiatedById, activity.InitiatedByName, policySnapshotJson);

                executionItems.AddRange(groupItems.Select(pair => pair.Item));
            }

            if (executionItems.Count > 0)
                await Application.Activities.AddRunProfileExecutionItemsAsync(activity, executionItems);

            if (page.Count < pageSize)
                break;
        }

        Log.Information("MarkStateConvergentZeroJoinMvosForDeletionAsync: Marked {Count} MVO(s) for deletion ({Cause})", markedCount, causeDescription);

        return markedCount;
    }

    /// <summary>
    /// Builds the per-object Run Profile Execution Item for a state-convergent zero-join marking (#1605):
    /// a single MvoDeletionScheduled outcome, mirroring the shape of a synchronisation-triggered deletion
    /// marking but with a detail message naming state convergence rather than a triggering system.
    /// </summary>
    private static ActivityRunProfileExecutionItem BuildZeroJoinExecutionItem(MetaverseObject mvo, string causeDescription, string? policySnapshotJson)
    {
        var item = new ActivityRunProfileExecutionItem
        {
            Id = TimeOrderedIds.New(),
            ObjectChangeType = ObjectChangeType.AttributeFlow,
            DisplayNameSnapshot = mvo.NameOrId,
            ObjectTypeSnapshot = mvo.Type?.Name,
            DeletionPolicySnapshotJson = policySnapshotJson
        };

        item.SyncOutcomes.Add(new ActivityRunProfileExecutionItemSyncOutcome
        {
            OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionScheduled,
            TargetEntityId = mvo.Id,
            TargetEntityDescription = mvo.NameOrId,
            DetailMessage = $"No connector remains; marked by {causeDescription}.",
            Ordinal = 0
        });

        item.OutcomeSummary = $"{ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionScheduled}:1";
        return item;
    }

    /// <summary>
    /// Builds the serialised decision-time deletion policy snapshot (#119) for an MVO marked because its
    /// Connected System is being deleted, mirroring the worker path's snapshot content: the rule, trigger
    /// mode, selected sources, grace period, the deleted system as the triggering system, and the listed
    /// sources still holding a joined CSO after the deletion. Returns null when the MVO carries no Type
    /// (the policy facts cannot be determined).
    /// </summary>
    private static string? BuildMvoDeletionPolicySnapshotJson(
        MetaverseObject mvo,
        int deletedSystemId,
        string deletedSystemName,
        IReadOnlyDictionary<int, string> systemNamesById)
    {
        var type = mvo.Type;
        if (type == null)
            return null;

        var snapshot = new MvoDeletionPolicySnapshot
        {
            DeletionRule = type.DeletionRule,
            TriggerMode = type.DeletionTriggerMode,
            GracePeriod = type.DeletionGracePeriod,
            TriggeringSystemId = deletedSystemId,
            TriggeringSystemName = deletedSystemName,
            // When the deletion becomes due, recorded rather than derived so it survives a later grace
            // period change, matching the worker's disconnect path (#119).
            DeletionEligibleDate = type.DeletionGracePeriod.HasValue && type.DeletionGracePeriod.Value > TimeSpan.Zero
                ? DateTime.UtcNow.Add(type.DeletionGracePeriod.Value)
                : null
        };

        foreach (var sourceSystemId in type.DeletionTriggerConnectedSystemIds ?? [])
        {
            snapshot.SelectedSourceSystemIds.Add(sourceSystemId);
            snapshot.SelectedSourceSystemNames.Add(ResolveConnectedSystemName(sourceSystemId, systemNamesById));
        }

        foreach (var remainingSourceSystemId in GetRemainingConnectedSourceSystemIds(mvo, deletedSystemId))
        {
            snapshot.RemainingConnectedSourceSystemIds.Add(remainingSourceSystemId);
            snapshot.RemainingConnectedSourceSystemNames.Add(ResolveConnectedSystemName(remainingSourceSystemId, systemNamesById));
        }

        return snapshot.ToJson();
    }

    /// <summary>
    /// The listed authoritative sources that still hold a joined CSO to the MVO once the deleted system's
    /// connections are gone, distinct and in stable order. Empty for All mode and
    /// WhenLastConnectorDisconnected markings by construction; in Specific mode other listed sources may
    /// legitimately remain connected.
    /// </summary>
    private static List<int> GetRemainingConnectedSourceSystemIds(MetaverseObject mvo, int deletedSystemId)
    {
        var triggerIds = mvo.Type?.DeletionTriggerConnectedSystemIds;
        if (triggerIds == null || triggerIds.Count == 0)
            return [];

        return mvo.ConnectedSystemObjects
            .Select(cso => cso.ConnectedSystemId)
            .Where(id => id != deletedSystemId && triggerIds.Contains(id))
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    /// <summary>
    /// Resolves a Connected System's display name from the pre-fetched name map, falling back to a stable
    /// placeholder so marking never fails on a missing name.
    /// </summary>
    private static string ResolveConnectedSystemName(int connectedSystemId, IReadOnlyDictionary<int, string> systemNamesById)
        => systemNamesById.TryGetValue(connectedSystemId, out var name)
            ? name
            : $"Connected System {connectedSystemId}";

    /// <summary>
    /// Counts the MVOs that <see cref="MarkOrphanedMvosForDeletionAsync"/> would mark for deletion if the
    /// specified Connected System were deleted, using the same mode-aware predicate, for the Connected
    /// System deletion preview (#119).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being considered for deletion.</param>
    /// <returns>The number of MVOs that would be marked for deletion.</returns>
    public async Task<int> GetMvosOrphanedByConnectedSystemDeletionCountAsync(int connectedSystemId)
    {
        return await Application.Repository.Metaverse.GetMvosOrphanedByConnectedSystemDeletionCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Of the MVOs deleting the specified Connected System would mark for deletion, counts those whose type has a
    /// grace period, so their deletion is scheduled rather than immediate.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being considered for deletion.</param>
    /// <returns>The number of MVOs whose deletion would be scheduled after a grace period.</returns>
    public async Task<int> GetMvosOrphanedByConnectedSystemDeletionWithGracePeriodCountAsync(int connectedSystemId)
    {
        return await Application.Repository.Metaverse.GetMvosOrphanedByConnectedSystemDeletionWithGracePeriodCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Counts the MVOs joined to the specified Connected System that also hold a connector in another one.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being considered for deletion.</param>
    /// <returns>The number of MVOs joined both to this system and to another.</returns>
    public async Task<int> GetMvosJoinedToOtherConnectedSystemsCountAsync(int connectedSystemId)
    {
        return await Application.Repository.Metaverse.GetMvosJoinedToOtherConnectedSystemsCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Quantifies the Metaverse attribute values contributed by ANY of a Connected System's Synchronisation
    /// Rules (by <see cref="MetaverseObjectAttributeValue.ContributedBySyncRuleId"/> provenance) and the
    /// distinct Metaverse Objects holding them, for the Connected System deletion preview's deprovisioning
    /// impact statement (#809). Count queries only.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose contributions are being quantified.</param>
    public async Task<(int ValueCount, int ObjectCount)> GetContributedValueCountsByConnectedSystemAsync(int connectedSystemId)
    {
        return await Application.Repository.Metaverse.GetContributedValueCountsByConnectedSystemAsync(connectedSystemId);
    }

    /// <summary>
    /// Gets MVOs that are pending deletion (have LastConnectorDisconnectedDate set but haven't been deleted yet).
    /// These are MVOs awaiting their grace period to expire before automatic deletion.
    /// </summary>
    /// <param name="page">The page number (1-based).</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <returns>A paged result set of MVOs pending deletion.</returns>
    public async Task<PagedResultSet<MetaverseObject>> GetMetaverseObjectsPendingDeletionAsync(
        int page,
        int pageSize,
        int? objectTypeId = null)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsPendingDeletionAsync(page, pageSize, objectTypeId);
    }

    /// <summary>
    /// Gets a window of MVOs pending deletion addressed by absolute offset and count, for the virtualised
    /// (infinite-scroll) Pending Deletions list. Shares its filter with
    /// <see cref="GetMetaverseObjectsPendingDeletionAsync"/>; ordered soonest-scheduled first (by disconnection
    /// date, ascending) unless <paramref name="sortBy"/> names another sort key ("displayname", "type",
    /// "eligible" or "disconnected"). Pass <paramref name="includeTotalCount"/> as false to skip counting the
    /// whole match set when the caller already knows the total; the returned total is then null rather than zero.
    /// </summary>
    public async Task<RangeResultSet<MetaverseObject>> GetMetaverseObjectsPendingDeletionRangeAsync(
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        int? objectTypeId = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsPendingDeletionRangeAsync(
            offset, count, searchQuery, sortBy, sortDescending, objectTypeId, includeTotalCount);
    }

    /// <summary>
    /// Gets the count of MVOs that are pending deletion.
    /// </summary>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <returns>The count of MVOs pending deletion.</returns>
    public async Task<int> GetMetaverseObjectsPendingDeletionCountAsync(int? objectTypeId = null)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsPendingDeletionCountAsync(objectTypeId);
    }

    /// <summary>
    /// How the MVOs pending deletion divide between deprovisioning, awaiting their grace period and ready for
    /// deletion, counted across the whole match set rather than a window of it. Shares its filter with
    /// <see cref="GetMetaverseObjectsPendingDeletionRangeAsync"/>, so the figures describe exactly the objects
    /// that list holds.
    /// </summary>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    public async Task<PendingDeletionStateCounts> GetMetaverseObjectsPendingDeletionStateCountsAsync(int? objectTypeId = null)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsPendingDeletionStateCountsAsync(objectTypeId);
    }

    /// <summary>
    /// How many Metaverse Objects of a type a change to that type's deletion settings could affect (#1114): its
    /// projected objects carrying a disconnection mark.
    /// </summary>
    public async Task<int> GetMetaverseObjectDeletionCandidateCountAsync(int metaverseObjectTypeId)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectDeletionCandidateCountAsync(metaverseObjectTypeId);
    }

    /// <summary>
    /// Streams those same objects, reduced to the facts a deletion-settings preview needs about each one.
    /// </summary>
    public IAsyncEnumerable<MetaverseObjectDeletionCandidate> StreamMetaverseObjectDeletionCandidates(int metaverseObjectTypeId)
    {
        return Application.Repository.Metaverse.StreamMetaverseObjectDeletionCandidates(metaverseObjectTypeId);
    }

    /// <summary>
    /// Streams every Metaverse Object of a type with the attribute values and Connected System Object joins an
    /// export rule's Scoping Criteria evaluation reads, for previewing a change to that rule's scope (#1436).
    /// </summary>
    public IAsyncEnumerable<MetaverseObject> StreamMetaverseObjectsOfType(int metaverseObjectTypeId)
    {
        return Application.Repository.Metaverse.StreamMetaverseObjectsOfType(metaverseObjectTypeId);
    }

    /// <summary>
    /// How many objects a single fetch of disconnection candidates asks the database for. Bounded because the id
    /// list becomes an <c>IN</c> clause, and a preview's population can run to hundreds of thousands.
    /// </summary>
    private const int DisconnectionCandidateChunkSize = 1000;

    /// <summary>
    /// The named Metaverse Objects, carrying what their type's deletion rule is evaluated against, for deciding
    /// whether a proposed disconnection would leave each one eligible for deletion (#1251).
    /// </summary>
    /// <remarks>
    /// Chunked here rather than by the caller so every caller gets it: the ids come from a preview's evaluated
    /// population, and an unbounded <c>IN</c> list is a query that works in development and times out at customer
    /// scale.
    /// </remarks>
    public async Task<List<MetaverseObjectDisconnectionCandidate>> GetMetaverseObjectDisconnectionCandidatesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        ArgumentNullException.ThrowIfNull(metaverseObjectIds);

        var candidates = new List<MetaverseObjectDisconnectionCandidate>(metaverseObjectIds.Count);
        foreach (var chunk in metaverseObjectIds.Chunk(DisconnectionCandidateChunkSize))
            candidates.AddRange(await Application.Repository.Metaverse.GetMetaverseObjectDisconnectionCandidatesAsync(chunk));

        return candidates;
    }

    /// <summary>
    /// Batch-loads Metaverse Objects by ID with their type and attribute values, untracked, for evaluating
    /// Synchronisation Rule scope in memory (the destructive-toggle preview's outbound walk, #1115; the same
    /// read the Temporal Scope Reconciler performs for its export re-evaluation).
    /// </summary>
    public async Task<List<MetaverseObject>> GetMetaverseObjectsByIdsNoTrackingAsync(IEnumerable<Guid> metaverseObjectIds)
    {
        return await Application.Repository.Metaverse.GetMetaverseObjectsByIdsNoTrackingAsync(metaverseObjectIds);
    }

    /// <summary>
    /// Gets MVO changes where the MVO has been deleted (ChangeType = Deleted and MetaverseObject is null).
    /// Used for the deleted objects browser.
    /// </summary>
    /// <param name="objectTypeId">Optional filter by object type ID.</param>
    /// <param name="fromDate">Optional filter for changes on or after this date.</param>
    /// <param name="toDate">Optional filter for changes on or before this date.</param>
    /// <param name="displayNameSearch">Optional search term for display name.</param>
    /// <param name="page">Page number (1-based).</param>
    /// <param name="pageSize">Number of items per page.</param>
    /// <returns>Paginated list of deleted MVO changes ordered by ChangeTime descending.</returns>
    public async Task<(List<MetaverseObjectChange> Items, int TotalCount)> GetDeletedMvoChangesAsync(
        int? objectTypeId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? displayNameSearch = null,
        int page = 1,
        int pageSize = 50)
    {
        return await Application.Repository.Metaverse.GetDeletedMvoChangesAsync(
            objectTypeId, fromDate, toDate, displayNameSearch, page, pageSize);
    }

    /// <summary>
    /// Gets a window of deleted Metaverse Object changes addressed by absolute offset and count, for the
    /// virtualised (infinite-scroll) Deleted Objects list. Shares its filters with
    /// <see cref="GetDeletedMvoChangesAsync"/>, ordered by deletion time newest first. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller already
    /// knows the total; the returned total is then null rather than zero.
    /// </summary>
    public async Task<RangeResultSet<MetaverseObjectChange>> GetDeletedMvoChangesRangeAsync(
        int offset,
        int count,
        int? objectTypeId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? displayNameSearch = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.Metaverse.GetDeletedMvoChangesRangeAsync(
            offset, count, objectTypeId, fromDate, toDate, displayNameSearch, includeTotalCount);
    }

    /// <summary>
    /// The most attribute conditions one Metaverse Object change search may combine. Each becomes a nested
    /// predicate over the change tables, so the bound keeps a single request's query cost proportionate.
    /// </summary>
    public const int MaxChangeSearchConditions = 10;

    /// <summary>
    /// Searches Metaverse Object changes across every object (#1901), for the Object Changes page, its REST endpoint
    /// and its cmdlet: a window of the changes matching <paramref name="criteria"/>, newest first, addressed by
    /// absolute offset and count. Each attribute condition is checked against its attribute's definition and its
    /// value parsed to that attribute's data type before anything is queried.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The criteria cannot be searched: an attribute that does not exist, a value that is not of its attribute's type,
    /// too many conditions, or a time range that ends before it starts. The message says which, for the administrator.
    /// </exception>
    public async Task<RangeResultSet<MetaverseObjectChangeSearchResult>> SearchMetaverseObjectChangesRangeAsync(
        MetaverseObjectChangeSearchCriteria criteria,
        int offset,
        int count,
        bool includeTotalCount = true)
    {
        var query = await ResolveChangeSearchAsync(criteria);
        return await Application.Repository.Metaverse.SearchMetaverseObjectChangesRangeAsync(query, offset, count, includeTotalCount);
    }

    private async Task<MetaverseObjectChangeSearchQuery> ResolveChangeSearchAsync(MetaverseObjectChangeSearchCriteria criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        if (criteria.FromDate.HasValue && criteria.ToDate.HasValue && criteria.FromDate.Value > criteria.ToDate.Value)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ChangeSearchTimeRangeInverted)));

        if (criteria.AttributeConditions.Count > MaxChangeSearchConditions)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ChangeSearchTooManyConditions), MaxChangeSearchConditions.ToString()));

        var conditions = new List<ResolvedAttributeChangeCondition>();
        foreach (var condition in criteria.AttributeConditions)
        {
            if (!Enum.IsDefined(condition.Operator))
                throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ChangeSearchOperatorUnknown), condition.Operator.ToString()));

            var attribute = await Application.Repository.Metaverse.GetMetaverseAttributeAsync(condition.AttributeId)
                ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ChangeSearchAttributeUnknown), condition.AttributeId.ToString()));

            if (!AttributeChangeConditionParser.TryParse(attribute.Type, condition.Value, out var match, out var error))
                throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ChangeSearchConditionInvalid), attribute.Name, error ?? string.Empty));

            conditions.Add(new ResolvedAttributeChangeCondition
            {
                AttributeId = attribute.Id,
                AttributeType = attribute.Type,
                Operator = condition.Operator,
                Match = match
            });
        }

        return new MetaverseObjectChangeSearchQuery
        {
            FromDate = criteria.FromDate,
            ToDate = criteria.ToDate,
            ObjectTypeId = criteria.ObjectTypeId,
            DisplayNameSearch = string.IsNullOrWhiteSpace(criteria.DisplayNameSearch) ? null : criteria.DisplayNameSearch.Trim(),
            Conditions = conditions,
            MatchMode = Enum.IsDefined(criteria.MatchMode)
                ? criteria.MatchMode
                : throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.ChangeSearchMatchModeUnknown), criteria.MatchMode.ToString()))
        };
    }

    /// <summary>
    /// Gets the full change history for a deleted MVO by its change ID.
    /// </summary>
    /// <param name="changeId">The ID of the MVO change record.</param>
    /// <returns>List of all changes for that MVO ordered by ChangeTime descending.</returns>
    public async Task<List<MvoChangeHistoryDto>> GetDeletedMvoChangeHistoryAsync(Guid changeId)
    {
        return await Application.Repository.Metaverse.GetDeletedMvoChangeHistoryAsync(changeId);
    }

    /// <summary>
    /// Gets the deletion record for a Metaverse Object that no longer exists, keyed on the object's own id.
    /// Backs the Deleted Objects page's deep link, which is reached from a causality view holding the
    /// deleted Metaverse Object's id rather than its change record's.
    /// </summary>
    /// <param name="deletedMetaverseObjectId">The id the Metaverse Object had before it was deleted.</param>
    /// <returns>The Deleted change record, or null when there is none for that id.</returns>
    public async Task<MetaverseObjectChange?> GetDeletedMvoChangeAsync(Guid deletedMetaverseObjectId)
    {
        return await Application.Repository.Metaverse.GetDeletedMvoChangeAsync(deletedMetaverseObjectId);
    }
    #endregion
}
