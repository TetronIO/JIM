// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Asp.Versioning;
using JIM.Web.Extensions.Api;
using JIM.Web.Middleware.Api;
using JIM.Models.Staging;
using JIM.Web.Models.Api;
using JIM.Web.Services;
using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Application.Services;
using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Preview;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Utilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JIM.Web.Controllers.Api;

/// <summary>
/// API controller for managing Metaverse schema and objects.
/// </summary>
/// <remarks>
/// The Metaverse is the central identity store in JIM. This controller provides
/// endpoints for managing Object Types, Attributes, and individual Metaverse Objects.
/// </remarks>
[Route("api/v{version:apiVersion}/[controller]")]
[ApiController]
[ApiVersion("1.0")]
[Authorize(Roles = "Administrator")]
[Produces("application/json")]
public class MetaverseController(ILogger<MetaverseController> logger, JimApplication application) : ApiControllerBase(application, logger)
{
    private readonly ILogger<MetaverseController> _logger = logger;
    private readonly JimApplication _application = application;

    private const string TypeRequiredMessage =
        "Type is required: Text, Number, LongNumber, Decimal, DateTime, Boolean, Guid, Binary or Reference.";

    /// <summary>
    /// List Metaverse Object Types
    /// </summary>
    /// <param name="pagination">Pagination parameters (page, pageSize, sortBy, sortDirection, filter).</param>
    /// <param name="includeChildObjects">Whether to include child object counts in the response.</param>
    /// <returns>A paginated list of Metaverse Object Type headers.</returns>
    [HttpGet("object-types", Name = "GetObjectTypes")]
    [ProducesResponseType(typeof(PaginatedResponse<MetaverseObjectTypeHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectTypesAsync([FromQuery] PaginationRequest pagination, bool includeChildObjects = false)
    {
        _logger.LogTrace("Requested Metaverse Object Types (Page: {Page}, PageSize: {PageSize})", pagination.Page, pagination.PageSize);
        var objectTypes = await _application.Metaverse.GetMetaverseObjectTypesAsync(includeChildObjects);
        var headers = objectTypes.Select(MetaverseObjectTypeHeader.FromEntity).AsQueryable();

        var result = headers
            .ApplySortAndFilter(pagination)
            .ToPaginatedResponse(pagination);

        return Ok(result);
    }

    /// <summary>
    /// Get a Metaverse Object Type
    /// </summary>
    /// <param name="id">The unique identifier of the Object Type.</param>
    /// <param name="includeChildObjects">Whether to include child object details in the response.</param>
    /// <returns>The Object Type details.</returns>
    [HttpGet("object-types/{id:int}", Name = "GetObjectType")]
    [ProducesResponseType(typeof(MetaverseObjectTypeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectTypeAsync(int id, bool includeChildObjects = false)
    {
        _logger.LogTrace("Requested object type: {Id}", id);
        var objectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(id, includeChildObjects);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {id} not found."));

        return Ok(await BuildObjectTypeDetailDtoAsync(objectType));
    }

    /// <summary>
    /// Builds the detail DTO with its deletion-rule configuration advisory (#1570) and deletion source
    /// warnings (#1256) attached, so every surface reading an Object Type (portal, REST consumers,
    /// PowerShell) sees the same advice.
    /// </summary>
    private async Task<MetaverseObjectTypeDetailDto> BuildObjectTypeDetailDtoAsync(MetaverseObjectType objectType)
    {
        var dto = MetaverseObjectTypeDetailDto.FromEntity(objectType);
        dto.DeletionRuleAdvisory = DeletionRuleConfigurationAdvisor.GetAdvisory(
            objectType.DeletionRule, objectType.Id, await _application.ConnectedSystems.GetSyncRulesAsync());
        dto.DeletionSourceWarnings = [.. await _application.Metaverse.GetDeletionSourceGapsAsync(objectType)];
        dto.ExportReviewPendingCount = await _application.Metaverse.GetExportReviewPendingCountAsync(objectType.Id);
        return dto;
    }

    /// <summary>
    /// Create a Metaverse Object Type
    /// </summary>
    /// <param name="request">The Object Type creation request.</param>
    /// <returns>The created Object Type details.</returns>
    /// <response code="201">Object Type created successfully.</response>
    /// <response code="400">Invalid request or validation failed.</response>
    /// <response code="401">User not authenticated.</response>
    /// <response code="409">Another Object Type already has the name or plural name, compared ignoring case and leading or trailing spaces.</response>
    [HttpPost("object-types", Name = "CreateObjectType")]
    [ProducesResponseType(typeof(MetaverseObjectTypeDetailDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateObjectTypeAsync([FromBody] CreateMetaverseObjectTypeRequest request)
    {
        _logger.LogInformation("Creating Metaverse Object Type: {Name}", LogSanitiser.Sanitise(request.Name));

        // Refuse a taken Name or PluralName up front (#3298), before anything else is validated or looked up; the server
        // checks again when it saves.
        try
        {
            await _application.Metaverse.EnsureMetaverseObjectTypeNamesAreUniqueAsync(request.Name, request.PluralName, excludeObjectTypeId: null);
        }
        catch (NameConflictException ex)
        {
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }

        var deletionRule = request.DeletionRule ?? MetaverseObjectType.DefaultDeletionRule;

        // Deletion rule settings share their validation with Update; on create the request's trigger
        // list is both the requested and the effective set (there is no stored state to fall back to).
        var deletionRuleError = await ValidateDeletionRuleSettingsAsync(
            deletionRule,
            request.DeletionGracePeriod,
            requestedTriggerSystemIds: request.DeletionTriggerConnectedSystemIds,
            effectiveTriggerSystemIds: request.DeletionTriggerConnectedSystemIds);
        if (deletionRuleError != null)
            return BadRequest(deletionRuleError);

        var objectType = new MetaverseObjectType
        {
            Name = request.Name,
            PluralName = request.PluralName,
            Icon = request.Icon,
            BuiltIn = false,
            DeletionRule = deletionRule,
            DeletionGracePeriod = (request.DeletionGracePeriod.HasValue && request.DeletionGracePeriod.Value > TimeSpan.Zero)
                ? request.DeletionGracePeriod.Value
                : null,
            DeletionTriggerConnectedSystemIds = request.DeletionTriggerConnectedSystemIds ?? new List<int>(),
            Created = DateTime.UtcNow,
            Attributes = new List<MetaverseAttribute>()
        };

        // Only apply a supplied trigger mode; when omitted the model's property initialiser supplies
        // the safe default for new configurations (AllSourcesDisconnect, #119).
        if (request.DeletionTriggerMode.HasValue)
            objectType.DeletionTriggerMode = request.DeletionTriggerMode.Value;

        // Associate with existing attributes if specified. Look each one up so we surface
        // a clear 400 rather than letting EF raise a confusing FK error inside the create call.
        if (request.AttributeIds != null && request.AttributeIds.Count > 0)
        {
            foreach (var attributeId in request.AttributeIds)
            {
                var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(attributeId);
                if (attribute == null)
                    return BadRequest(ApiErrorResponse.BadRequest($"Attribute with ID {attributeId} not found."));

                objectType.Attributes.Add(attribute);
            }
        }

        var apiKey = await GetCurrentApiKeyAsync();
        try
        {
            if (apiKey != null)
                await _application.Metaverse.CreateMetaverseObjectTypeAsync(objectType, apiKey, request.ChangeReason);
            else
                await _application.Metaverse.CreateMetaverseObjectTypeAsync(objectType, await GetCurrentUserAsync(), request.ChangeReason);
        }
        catch (NameConflictException ex)
        {
            // Another type took the name since the check above.
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }

        _logger.LogInformation("Created Metaverse Object Type: {Id} ({Name})", objectType.Id, LogSanitiser.Sanitise(objectType.Name));

        var result = await _application.Metaverse.GetMetaverseObjectTypeAsync(objectType.Id, includeChildObjects: false);
        return Created($"/api/v1/metaverse/object-types/{objectType.Id}", await BuildObjectTypeDetailDtoAsync(result!));
    }

    /// <summary>
    /// Update a Metaverse Object Type
    /// </summary>
    /// <param name="id">The unique identifier of the Object Type.</param>
    /// <param name="request">The update request containing deletion rule settings.</param>
    /// <returns>The updated Object Type details.</returns>
    /// <response code="200">Object Type updated successfully.</response>
    /// <response code="400">Invalid request or validation failed.</response>
    /// <response code="404">Object Type not found.</response>
    /// <response code="401">User not authenticated.</response>
    /// <response code="409">Another Object Type already has the requested name or plural name, compared ignoring case and leading or trailing spaces.</response>
    [HttpPut("object-types/{id:int}", Name = "UpdateObjectType")]
    [ProducesResponseType(typeof(MetaverseObjectTypeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateObjectTypeAsync(int id, [FromBody] UpdateMetaverseObjectTypeRequest request)
    {
        _logger.LogInformation("Updating Metaverse Object Type: {Id}", id);

        var objectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(id, false);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {id} not found."));

        // Identity fields (Name, PluralName, Icon). Built-in types reject changes to these; only their deletion rules
        // may be changed. Custom types apply the change after a uniqueness re-check (#3298). Icon follows the
        // clearable-field convention: null leaves it unchanged, empty/whitespace clears it.
        var trimmedName = request.Name?.Trim();
        var trimmedPluralName = request.PluralName?.Trim();
        var normalisedIcon = string.IsNullOrWhiteSpace(request.Icon) ? null : request.Icon.Trim();

        var wantsNameChange = !string.IsNullOrEmpty(trimmedName) && trimmedName != objectType.Name;
        var wantsPluralNameChange = !string.IsNullOrEmpty(trimmedPluralName) && trimmedPluralName != objectType.PluralName;
        var wantsIconChange = request.Icon != null && normalisedIcon != objectType.Icon;

        if (objectType.BuiltIn && (wantsNameChange || wantsPluralNameChange || wantsIconChange))
            return BadRequest(ApiErrorResponse.BadRequest("Built-in Metaverse Object Types cannot be renamed or re-iconed; only their deletion rules can be changed."));

        if (wantsNameChange || wantsPluralNameChange)
        {
            // A taken name or plural name is refused before anything changes (#3298). The type never clashes with itself,
            // so changing only the case of its names is allowed.
            try
            {
                await _application.Metaverse.EnsureMetaverseObjectTypeNamesAreUniqueAsync(
                    wantsNameChange ? trimmedName : null, wantsPluralNameChange ? trimmedPluralName : null, objectType.Id);
            }
            catch (NameConflictException ex)
            {
                return Conflict(ApiErrorResponse.Conflict(ex.Message));
            }

            if (wantsNameChange)
                objectType.Name = trimmedName!;
            if (wantsPluralNameChange)
                objectType.PluralName = trimmedPluralName!;
        }

        if (wantsIconChange)
            objectType.Icon = normalisedIcon;

        // Deletion rule settings share their validation with Create; a field the request omits keeps
        // its stored value, so validation runs against the effective (request-or-stored) values.
        var effectiveDeletionRule = request.DeletionRule ?? objectType.DeletionRule;
        var effectiveTriggerIds = request.DeletionTriggerConnectedSystemIds ?? objectType.DeletionTriggerConnectedSystemIds;
        var deletionRuleError = await ValidateDeletionRuleSettingsAsync(
            effectiveDeletionRule,
            request.DeletionGracePeriod,
            requestedTriggerSystemIds: request.DeletionTriggerConnectedSystemIds,
            effectiveTriggerSystemIds: effectiveTriggerIds);
        if (deletionRuleError != null)
            return BadRequest(deletionRuleError);

        // Apply updates; omitted (null) fields leave the stored values unchanged.
        if (request.DeletionRule.HasValue)
            objectType.DeletionRule = request.DeletionRule.Value;

        if (request.DeletionGracePeriod.HasValue)
            objectType.DeletionGracePeriod = request.DeletionGracePeriod.Value == TimeSpan.Zero ? null : request.DeletionGracePeriod.Value;

        if (request.DeletionTriggerConnectedSystemIds != null)
            objectType.DeletionTriggerConnectedSystemIds = request.DeletionTriggerConnectedSystemIds;

        if (request.DeletionTriggerMode.HasValue)
            objectType.DeletionTriggerMode = request.DeletionTriggerMode.Value;

        var apiKey = await GetCurrentApiKeyAsync();
        try
        {
            if (apiKey != null)
                await _application.Metaverse.UpdateMetaverseObjectTypeAsync(objectType, apiKey, request.ChangeReason, request.PreviewActivityId);
            else
                await _application.Metaverse.UpdateMetaverseObjectTypeAsync(objectType, await GetCurrentUserAsync(), request.ChangeReason, request.PreviewActivityId);
        }
        catch (NameConflictException ex)
        {
            // Another type took the name since the check above.
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }

        _logger.LogInformation("Updated Metaverse Object Type: {Id} ({Name}) - DeletionRule: {DeletionRule}, GracePeriod: {GracePeriod}",
            objectType.Id, LogSanitiser.Sanitise(objectType.Name), objectType.DeletionRule.ToString(), objectType.DeletionGracePeriod?.ToString());

        var result = await _application.Metaverse.GetMetaverseObjectTypeAsync(objectType.Id, false);
        return Ok(await BuildObjectTypeDetailDtoAsync(result!));
    }

    /// <summary>
    /// Preview a change to a Metaverse Object Type's deletion rules
    /// </summary>
    /// <remarks>
    /// Answers what a proposed change to the deletion rules would do, without making it (#827/#1114): which
    /// Metaverse Objects would become eligible for deletion, which would stop being eligible, and which would keep
    /// a deletion date that moves.
    ///
    /// Field semantics match the update endpoint exactly: an omitted field previews the stored value. Send the same
    /// body here and then to <c>PUT object-types/{id}</c> and the preview describes precisely what the update does.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with
    /// <c>DELETE /previews/{activityId}</c>. Pass the same Activity id back as <c>PreviewActivityId</c> on the
    /// update to record that this preview informed the change.
    ///
    /// A proposal that cannot be applied comes back with a blocking validation finding and is not evaluated; that
    /// is a 202 with findings, not a 400, because being told what is wrong with it is the point of asking.
    /// </remarks>
    /// <param name="id">The unique identifier of the Object Type.</param>
    /// <param name="request">The proposed deletion settings.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="400">A referenced Connected System does not exist.</response>
    /// <response code="404">Object Type not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("object-types/{id:int}/deletion-settings/preview", Name = "StartObjectTypeDeletionSettingsPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartDeletionSettingsPreviewAsync(int id,
        [FromBody] StartMetaverseObjectTypeDeletionSettingsPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var objectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(id, false);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {id} not found."));

        // Only the references are validated here. Everything else the proposal could be wrong about (an
        // authoritative-source rule with no sources, a negative grace period) is stage 1's job to report as a
        // finding: refusing the request would withhold the very answer the caller asked for. A Connected System id
        // that names nothing is different in kind; there is no coherent proposal to evaluate at all.
        var missingReference = await ValidateTriggerConnectedSystemsExistAsync(request.DeletionTriggerConnectedSystemIds);
        if (missingReference != null)
            return BadRequest(missingReference);

        // Omitted means "keep the stored value", exactly as the update endpoint reads it, so the two describe the
        // same change. Zero is stored as no grace period, so it is previewed as one.
        var gracePeriod = request.DeletionGracePeriod ?? objectType.DeletionGracePeriod;
        var proposal = new MetaverseObjectTypeDeletionSettingsProposal(
            request.DeletionRule ?? objectType.DeletionRule,
            gracePeriod == TimeSpan.Zero ? null : gracePeriod,
            request.DeletionTriggerConnectedSystemIds ?? objectType.DeletionTriggerConnectedSystemIds ?? [],
            request.DeletionTriggerMode ?? objectType.DeletionTriggerMode);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.MetaverseObjectType,
            TargetId = objectType.Id,
            TargetName = objectType.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started deletion settings preview {ActivityId} for Metaverse Object Type {Id}",
            result.ActivityId, objectType.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Validates the deletion rule settings shared by the create and update Object Type endpoints.
    /// </summary>
    /// <param name="effectiveDeletionRule">The deletion rule that will be in force after the operation.</param>
    /// <param name="requestedGracePeriod">The grace period supplied in the request, if any.</param>
    /// <param name="requestedTriggerSystemIds">The trigger Connected System IDs supplied in the request, if any; each is checked for existence.</param>
    /// <param name="effectiveTriggerSystemIds">The trigger Connected System IDs that will be in force after the operation (the requested list, or on update the stored list when the request omits it).</param>
    /// <returns>The error to return as a 400 Bad Request, or null when the settings are valid.</returns>
    private async Task<ApiErrorResponse?> ValidateDeletionRuleSettingsAsync(
        MetaverseObjectDeletionRule effectiveDeletionRule,
        TimeSpan? requestedGracePeriod,
        IReadOnlyCollection<int>? requestedTriggerSystemIds,
        IReadOnlyCollection<int>? effectiveTriggerSystemIds)
    {
        // Negative grace period is never valid; the DB column tolerates it but the semantic is nonsense.
        if (requestedGracePeriod.HasValue && requestedGracePeriod.Value < TimeSpan.Zero)
            return ApiErrorResponse.BadRequest("DeletionGracePeriod cannot be negative.");

        // WhenAuthoritativeSourceDisconnected requires at least one trigger system.
        if (effectiveDeletionRule == MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected &&
            (effectiveTriggerSystemIds == null || effectiveTriggerSystemIds.Count == 0))
        {
            return ApiErrorResponse.BadRequest("WhenAuthoritativeSourceDisconnected deletion rule requires at least one authoritative source to be specified in DeletionTriggerConnectedSystemIds.");
        }

        return await ValidateTriggerConnectedSystemsExistAsync(requestedTriggerSystemIds);
    }

    /// <summary>
    /// Checks that every requested trigger Connected System exists, regardless of rule type, so bad input is
    /// surfaced rather than silently stored as dead ids. Core retrieval: only existence is needed.
    ///
    /// Shared by the create, update and preview paths. The preview path validates only this, because everything
    /// else a proposal can be wrong about is something the preview exists to tell the caller about.
    /// </summary>
    /// <returns>The error to return as a 400 Bad Request, or null when every reference resolves.</returns>
    private async Task<ApiErrorResponse?> ValidateTriggerConnectedSystemsExistAsync(IReadOnlyCollection<int>? requestedTriggerSystemIds)
    {
        if (requestedTriggerSystemIds == null)
            return null;

        foreach (var connectedSystemId in requestedTriggerSystemIds)
        {
            var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
            if (connectedSystem == null)
                return ApiErrorResponse.BadRequest($"Connected System with ID {connectedSystemId} not found.");
        }

        return null;
    }

    /// <summary>
    /// Check whether a Metaverse Object Type name and/or plural name are available
    /// </summary>
    /// <remarks>
    /// Backs the real-time create/edit dialog validator. Comparisons ignore case and leading or trailing spaces. Supply
    /// <paramref name="excludeId"/> when validating an edit so the type does not clash with its own current names.
    /// At least one of <paramref name="name"/> or <paramref name="pluralName"/> must be supplied.
    /// </remarks>
    /// <param name="name">The candidate singular name.</param>
    /// <param name="pluralName">The candidate plural name.</param>
    /// <param name="excludeId">Optional Object Type ID to exclude (the type being edited).</param>
    [HttpGet("object-types/name-availability", Name = "GetObjectTypeNameAvailability")]
    [ProducesResponseType(typeof(MetaverseObjectTypeNameAvailabilityDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectTypeNameAvailabilityAsync([FromQuery] string? name = null, [FromQuery] string? pluralName = null, [FromQuery] int? excludeId = null)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(pluralName))
            return BadRequest(ApiErrorResponse.BadRequest("Supply a name and/or pluralName to check."));

        var response = new MetaverseObjectTypeNameAvailabilityDto();

        if (!string.IsNullOrWhiteSpace(name))
        {
            response.Name = name;
            response.NameAvailable = await _application.Metaverse.IsMetaverseObjectTypeNameAvailableAsync(name, excludeId);
        }

        if (!string.IsNullOrWhiteSpace(pluralName))
        {
            response.PluralName = pluralName;
            response.PluralNameAvailable = await _application.Metaverse.IsMetaverseObjectTypePluralNameAvailableAsync(pluralName, excludeId);
        }

        return Ok(response);
    }

    /// <summary>
    /// Preview the impact of deleting a Metaverse Object Type
    /// </summary>
    /// <remarks>
    /// Returns the two hard blocks (Metaverse Objects of the type, and Synchronisation Rules targeting it) and the
    /// softer references (Predefined Searches, Example Data Templates, attribute bindings) that would be cascade-removed,
    /// with <c>Blocked</c> and <c>RequiresConfirmation</c> flags. No change is made.
    /// </remarks>
    /// <param name="id">The unique identifier of the Object Type.</param>
    [HttpGet("object-types/{id:int}/delete-preview", Name = "GetObjectTypeDeletePreview")]
    [ProducesResponseType(typeof(ObjectTypeDeletionImpact), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectTypeDeletePreviewAsync(int id)
    {
        var objectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(id, false);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {id} not found."));

        var impact = await _application.Metaverse.EvaluateObjectTypeDeletionAsync(objectType);
        return Ok(impact);
    }

    /// <summary>
    /// Delete a Metaverse Object Type
    /// </summary>
    /// <remarks>
    /// Built-in types cannot be deleted (400). Metaverse Objects of the type, or Synchronisation Rules targeting it,
    /// are hard blocks (409 with the impact) and must be removed first. When the deletion would cascade softer
    /// references (Predefined Searches, Example Data Templates, attribute bindings) it requires
    /// <paramref name="confirmationName"/> to exactly match the Object Type's name (400 otherwise). The bound attributes
    /// themselves are not deleted; only their bindings to this type are removed.
    /// </remarks>
    /// <param name="id">The unique identifier of the Object Type.</param>
    /// <param name="confirmationName">Required only when the deletion will cascade references: the Object Type's exact name.</param>
    /// <param name="changeReason">Optional reason for the change, recorded on the audit Activity.</param>
    /// <response code="200">Deleted; returns the impact listing what was removed.</response>
    /// <response code="400">The Object Type is built-in, or a required confirmation name is missing or mismatched.</response>
    /// <response code="404">Object Type not found.</response>
    /// <response code="409">Refused because Metaverse Objects of the type or Synchronisation Rules targeting it exist; returns the blocking impact.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpDelete("object-types/{id:int}", Name = "DeleteObjectType")]
    [ProducesResponseType(typeof(ObjectTypeDeletionImpact), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ObjectTypeDeletionImpact), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteObjectTypeAsync(int id, [FromQuery] string? confirmationName = null, [FromQuery] string? changeReason = null)
    {
        _logger.LogInformation("Deleting Metaverse Object Type: {Id}", id);

        var objectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(id, false);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {id} not found."));

        if (objectType.BuiltIn)
            return BadRequest(ApiErrorResponse.BadRequest("Built-in Metaverse Object Types cannot be deleted."));

        var impact = await _application.Metaverse.EvaluateObjectTypeDeletionAsync(objectType);

        if (impact.Blocked)
            return Conflict(impact);

        if (impact.RequiresConfirmation && !string.Equals(confirmationName, objectType.Name, StringComparison.Ordinal))
            return BadRequest(ApiErrorResponse.BadRequest(
                $"This deletion will cascade-remove references. To confirm, supply confirmationName exactly matching the Object Type name '{objectType.Name}'."));

        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.Metaverse.DeleteMetaverseObjectTypeAsync(objectType, apiKey, changeReason)
            : await _application.Metaverse.DeleteMetaverseObjectTypeAsync(objectType, await GetCurrentUserAsync(), changeReason);

        _logger.LogInformation("Deleted Metaverse Object Type: {Id} ({Name})", id, LogSanitiser.Sanitise(objectType.Name));
        return Ok(result);
    }

    /// <summary>
    /// List Metaverse Attributes
    /// </summary>
    /// <param name="pagination">Pagination parameters (page, pageSize, sortBy, sortDirection, filter).</param>
    /// <returns>A paginated list of Metaverse Attribute headers.</returns>
    [HttpGet("attributes", Name = "GetAttributes")]
    [ProducesResponseType(typeof(PaginatedResponse<MetaverseAttributeHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributesAsync([FromQuery] PaginationRequest pagination)
    {
        _logger.LogTrace("Requested metaverse attributes (Page: {Page}, PageSize: {PageSize})", pagination.Page, pagination.PageSize);
        // The header projection reads each attribute's Object Type bindings; mapping the entities instead would
        // leave them empty, because the untracked entity load does not include the navigation.
        var headers = (await _application.Metaverse.GetMetaverseAttributeHeadersAsync())?.AsQueryable();

        var result = headers != null
            ? headers.ApplySortAndFilter(pagination).ToPaginatedResponse(pagination)
            : PaginatedResponse<MetaverseAttributeHeader>.Create([], 0, pagination.Page, pagination.PageSize);

        return Ok(result);
    }

    /// <summary>
    /// Get a Metaverse Attribute
    /// </summary>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <returns>The Attribute details.</returns>
    [HttpGet("attributes/{id:int}", Name = "GetAttribute")]
    [ProducesResponseType(typeof(MetaverseAttributeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeAsync(int id)
    {
        _logger.LogTrace("Requested attribute: {Id}", id);
        // the detail DTO projects the object type associations and Standard Mappings, so the retrieval must
        // eager-load them; the include-free overload would silently return them empty against a real database.
        var attribute = await _application.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        return Ok(MetaverseAttributeDetailDto.FromEntity(attribute));
    }

    /// <summary>
    /// Create a Metaverse Attribute
    /// </summary>
    /// <param name="request">The Attribute creation request.</param>
    /// <returns>The created Attribute details.</returns>
    /// <response code="201">Attribute created successfully.</response>
    /// <response code="400">Invalid request or validation failed: for example, no Type, or a multi-valued Boolean (a Boolean attribute holds one value).</response>
    /// <response code="401">User not authenticated.</response>
    /// <response code="409">An attribute with the same name, compared ignoring case and leading or trailing spaces, already exists.</response>
    [HttpPost("attributes", Name = "CreateAttribute")]
    [ProducesResponseType(typeof(MetaverseAttributeDetailDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateAttributeAsync([FromBody] CreateMetaverseAttributeRequest request)
    {
        _logger.LogInformation("Creating metaverse attribute: {Name}", LogSanitiser.Sanitise(request.Name));

        // [Required] on a non-nullable enum never fails (an omitted Type binds to NotSet), so refuse it explicitly.
        if (request.Type == AttributeDataType.NotSet)
            return BadRequest(ApiErrorResponse.BadRequest(TypeRequiredMessage));

        // Names are unique ignoring case and leading or trailing spaces (#3298): 'CostCentre' clashes with ' costCentre'.
        // Names are stored as given. Refused up front; the server checks again when it saves.
        try
        {
            await _application.Metaverse.EnsureMetaverseAttributeNameIsUniqueAsync(request.Name, excludeAttributeId: null);
        }
        catch (NameConflictException ex)
        {
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }

        var attribute = new MetaverseAttribute
        {
            Name = request.Name,
            Type = request.Type,
            AttributePlurality = request.AttributePlurality,
            ContributionMode = request.ContributionMode,
            Created = DateTime.UtcNow,
            MetaverseObjectTypes = new List<MetaverseObjectType>()
        };

        // Associate with object types if specified
        if (request.ObjectTypeIds != null && request.ObjectTypeIds.Count > 0)
        {
            foreach (var objectTypeId in request.ObjectTypeIds)
            {
                var objectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(objectTypeId, false);
                if (objectType == null)
                    return BadRequest(ApiErrorResponse.BadRequest($"Object type with ID {objectTypeId} not found."));

                attribute.MetaverseObjectTypes.Add(objectType);
            }
        }

        // Get the current API key for Activity attribution
        var apiKey = await GetCurrentApiKeyAsync();
        try
        {
            if (apiKey != null)
                await _application.Metaverse.CreateMetaverseAttributeAsync(attribute, apiKey, request.ChangeReason);
            else
                await _application.Metaverse.CreateMetaverseAttributeAsync(attribute, await GetCurrentUserAsync(), request.ChangeReason);
        }
        catch (NameConflictException ex)
        {
            // Another attribute took the name since the check above.
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (UnsupportedAttributePluralityException ex)
        {
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        catch (UnsupportedContributionModeException ex)
        {
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        _logger.LogInformation("Created metaverse attribute: {Id} ({Name})", attribute.Id, LogSanitiser.Sanitise(attribute.Name));

        // reload with associations so the response body matches the detail DTO's shape (see GetAttributeAsync)
        var result = await _application.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(attribute.Id);
        // Use Created with explicit URL instead of CreatedAtAction to avoid API versioning route generation issues
        return Created($"/api/v1/metaverse/attributes/{attribute.Id}", MetaverseAttributeDetailDto.FromEntity(result!));
    }

    /// <summary>
    /// Check whether a Metaverse Attribute name is available
    /// </summary>
    /// <remarks>
    /// Backs the real-time create/rename validator. The comparison ignores case and leading or trailing spaces, so
    /// <c>CostCentre</c> is taken if <c>costCentre</c> exists. Supply <paramref name="excludeId"/> when validating a
    /// rename so the attribute does not clash with its own current name.
    /// </remarks>
    /// <param name="name">The candidate name.</param>
    /// <param name="excludeId">Optional attribute ID to exclude (the attribute being renamed).</param>
    [HttpGet("attributes/name-availability", Name = "GetAttributeNameAvailability")]
    [ProducesResponseType(typeof(MetaverseAttributeNameAvailabilityDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeNameAvailabilityAsync([FromQuery] string name, [FromQuery] int? excludeId = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(ApiErrorResponse.BadRequest("A name to check is required."));

        var available = await _application.Metaverse.IsMetaverseAttributeNameUniqueAsync(name, excludeId);
        return Ok(new MetaverseAttributeNameAvailabilityDto { Name = name, Available = available });
    }

    /// <summary>
    /// Update a Metaverse Attribute's name and rendering configuration
    /// </summary>
    /// <remarks>
    /// Renames the attribute (subject to the same uniqueness check as creation, ignoring case and leading or trailing
    /// spaces) and/or updates its rendering hint. Type and plurality are changed via the schema endpoint; Object Type
    /// bindings via the bind / unassign endpoints. Built-in attributes cannot be modified.
    /// </remarks>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="request">The update request.</param>
    /// <response code="200">Attribute updated successfully.</response>
    /// <response code="400">Invalid request, or the attribute is built-in.</response>
    /// <response code="404">Attribute not found.</response>
    /// <response code="409">The requested name is already used by another attribute (compared ignoring case and leading or trailing spaces), or an Expression reads the attribute by its current name; the message names each one.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPatch("attributes/{id:int}", Name = "UpdateAttribute")]
    [ProducesResponseType(typeof(MetaverseAttributeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateAttributeAsync(int id, [FromBody] UpdateMetaverseAttributeRequest request)
    {
        _logger.LogInformation("Updating metaverse attribute: {Id}", id);

        if (string.IsNullOrWhiteSpace(request.Name) && !request.RenderingHint.HasValue && !request.ContributionMode.HasValue && request.StandardMappings == null)
            return BadRequest(ApiErrorResponse.BadRequest("Supply a new Name, RenderingHint, ContributionMode and/or StandardMappings to update."));

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        if (attribute.BuiltIn)
            return BadRequest(ApiErrorResponse.BadRequest("Built-in attributes cannot be modified."));

        // Leaving Accumulate lets the next synchronisation remove values it kept (#3059), so it must be confirmed. Checked
        // before anything is written, so a rename in the same request does not half-apply.
        if (request.ContributionMode is { } requestedMode &&
            AttributeContributionModeRules.CanRemoveValues(attribute.ContributionMode, requestedMode) &&
            !request.ConfirmLeavingAccumulate)
        {
            var impact = await _application.Metaverse.GetContributionModeImpactAsync(id, requestedMode);
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Changing '{attribute.Name}' from Accumulate to {requestedMode} removes, at each Metaverse Object's next synchronisation, " +
                $"the values that no contributor supplies any more, and exports remove them from target systems: at least " +
                $"{impact?.ObjectsLosingValues ?? 0:N0} Metaverse Object(s) will lose values. " +
                $"Set {nameof(UpdateMetaverseAttributeRequest.ConfirmLeavingAccumulate)} to true to make this change."));
        }

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        // Rename via the audited rename path when a different name is supplied (re-checks uniqueness, #3298).
        if (!string.IsNullOrWhiteSpace(request.Name) && !string.Equals(request.Name, attribute.Name, StringComparison.Ordinal))
        {
            try
            {
                if (apiKey != null)
                    await _application.Metaverse.RenameMetaverseAttributeAsync(id, request.Name, apiKey, request.ChangeReason);
                else
                    await _application.Metaverse.RenameMetaverseAttributeAsync(id, request.Name, user, request.ChangeReason);
            }
            catch (NameConflictException ex)
            {
                return Conflict(ApiErrorResponse.Conflict(ex.Message));
            }
            catch (AttributeReadByConfigurationException ex)
            {
                return Conflict(ApiErrorResponse.Conflict(ex.Message));
            }
        }

        // Rendering hint and contribution mode via the generic audited update path, as one change.
        if (request.RenderingHint.HasValue || request.ContributionMode.HasValue)
        {
            var tracked = await _application.Metaverse.GetMetaverseAttributeAsync(id, withChangeTracking: true);
            if (tracked != null)
            {
                if (request.RenderingHint.HasValue)
                    tracked.RenderingHint = request.RenderingHint.Value;
                if (request.ContributionMode.HasValue)
                    tracked.ContributionMode = request.ContributionMode.Value;
                try
                {
                    if (apiKey != null)
                        await _application.Metaverse.UpdateMetaverseAttributeAsync(tracked, apiKey, request.ChangeReason);
                    else
                        await _application.Metaverse.UpdateMetaverseAttributeAsync(tracked, user, request.ChangeReason);
                }
                catch (UnsupportedContributionModeException ex)
                {
                    return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
                }
            }
        }

        // Standard Mappings via the audited replacement path (a supplied list replaces the full set).
        if (request.StandardMappings != null)
        {
            var requestedMappings = request.StandardMappings
                .Select(m => new MetaverseAttributeStandardMapping { Standard = m.Standard, CounterpartName = m.CounterpartName, Notes = m.Notes })
                .ToList();
            try
            {
                if (apiKey != null)
                    await _application.Metaverse.UpdateMetaverseAttributeStandardMappingsAsync(id, requestedMappings, apiKey, request.ChangeReason);
                else
                    await _application.Metaverse.UpdateMetaverseAttributeStandardMappingsAsync(id, requestedMappings, user, request.ChangeReason);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
            }
        }

        _logger.LogInformation("Updated metaverse attribute: {Id}", id);

        var result = await _application.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(id);
        return Ok(MetaverseAttributeDetailDto.FromEntity(result!));
    }

    /// <summary>
    /// Preview the impact of changing an attribute's contribution mode
    /// </summary>
    /// <remarks>
    /// What changing the attribute to the given contribution mode would do to the values Metaverse Objects hold, as each
    /// is next synchronised. Nothing is changed. Leaving Accumulate removes the values no contributor supplies any more,
    /// and must be confirmed when the change is made (`confirmLeavingAccumulate`); moving to Priority keeps only the
    /// highest-priority contributor's values; moving from Priority to Accumulate or Merge adds the values of contributors
    /// the objects do not hold values from yet.
    ///
    /// The counts are read from what JIM holds now, without evaluating any Attribute Flow, so where values would be
    /// removed they are a floor: a value a joined contributor no longer supplies because it changed at its source is not
    /// counted until that contributor is next synchronised.
    /// </remarks>
    /// <param name="id">The attribute.</param>
    /// <param name="mode">The contribution mode being considered.</param>
    /// <response code="200">The impact.</response>
    /// <response code="400">The attribute's data type or plurality cannot use the mode.</response>
    /// <response code="404">No such attribute.</response>
    [HttpGet("attributes/{id:int}/contribution-mode-impact", Name = "GetAttributeContributionModeImpact")]
    [ProducesResponseType(typeof(ContributionModeImpactDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeContributionModeImpactAsync(int id, [FromQuery] AttributeContributionMode mode)
    {
        ContributionModeImpact? impact;
        try
        {
            impact = await _application.Metaverse.GetContributionModeImpactAsync(id, mode);
        }
        catch (UnsupportedContributionModeException ex)
        {
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        return impact == null
            ? NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."))
            : Ok(ContributionModeImpactDto.FromModel(impact));
    }

    /// <summary>
    /// Change a Metaverse Attribute's data type and/or plurality
    /// </summary>
    /// <remarks>
    /// While any Metaverse Object holds a stored value for the attribute, the only change allowed is widening it from
    /// single-valued to multi-valued with its data type unchanged; every stored value is kept. Any other change (a data
    /// type change, or multi-valued to single-valued) is refused with a 409 carrying the blocking impact, and nothing is
    /// changed. Requesting the attribute's current type and plurality is never refused: it returns 200 with the
    /// attribute unchanged, and records no change. Built-in attributes cannot be changed. A Boolean attribute holds one value, so changing to a
    /// multi-valued Boolean is refused with a 400.
    /// </remarks>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="request">The new type and plurality.</param>
    /// <response code="200">Schema changed, or already as requested; returns the attribute.</response>
    /// <response code="400">Invalid request: no Type, a multi-valued Boolean, or the attribute is built-in.</response>
    /// <response code="404">Attribute not found.</response>
    /// <response code="409">Refused because Metaverse Objects hold stored values and the change is not a widening to multi-valued; returns the blocking impact. Nothing was changed. Requesting the current type and plurality never returns 409.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPatch("attributes/{id:int}/schema", Name = "ChangeAttributeSchema")]
    [ProducesResponseType(typeof(MetaverseAttributeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(AttributeSchemaChangeImpact), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ChangeAttributeSchemaAsync(int id, [FromBody] ChangeMetaverseAttributeSchemaRequest request)
    {
        _logger.LogInformation("Changing schema of metaverse attribute: {Id}", id);

        if (request.Type == AttributeDataType.NotSet)
            return BadRequest(ApiErrorResponse.BadRequest(TypeRequiredMessage));

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        if (attribute.BuiltIn)
            return BadRequest(ApiErrorResponse.BadRequest("Built-in attributes cannot be changed."));

        var apiKey = await GetCurrentApiKeyAsync();
        AttributeSchemaChangeImpact impact;
        try
        {
            impact = apiKey != null
                ? await _application.Metaverse.ChangeMetaverseAttributeSchemaAsync(id, request.Type, request.AttributePlurality, apiKey, request.ChangeReason)
                : await _application.Metaverse.ChangeMetaverseAttributeSchemaAsync(id, request.Type, request.AttributePlurality, await GetCurrentUserAsync(), request.ChangeReason);
        }
        catch (UnsupportedAttributePluralityException ex)
        {
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        catch (UnsupportedContributionModeException ex)
        {
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        // Gate on what the server did, not on the stored-value count: a widening is applied while values exist, a
        // request for the current schema is applied as a no-op, and a refused change is never applied.
        if (!impact.Applied)
            return Conflict(impact);

        var result = await _application.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(id);
        return Ok(MetaverseAttributeDetailDto.FromEntity(result!));
    }

    /// <summary>
    /// Preview the impact of deleting a Metaverse Attribute
    /// </summary>
    /// <remarks>
    /// Returns whether stored values block the deletion (with per-Object-Type counts) or, when only configuration
    /// references exist, the list of references that would be cascade-removed. No change is made. Use this to render
    /// the confirmation dialog; the delete itself enforces the same rules server-side.
    /// </remarks>
    /// <param name="id">The unique identifier of the Attribute.</param>
    [HttpGet("attributes/{id:int}/deletion-preview", Name = "GetAttributeDeletionPreview")]
    [ProducesResponseType(typeof(AttributeDeletionImpact), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeDeletionPreviewAsync(int id)
    {
        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        var impact = await _application.Metaverse.EvaluateAttributeDeletionAsync(attribute);
        return Ok(impact);
    }

    /// <summary>
    /// Delete a Metaverse Attribute
    /// </summary>
    /// <remarks>
    /// Stored values block the deletion, and so does any configuration that reads the attribute (a Scoping Criterion,
    /// or an Expression in an Attribute Flow, Object Matching Rule or Example Data Template): either returns a 409 with
    /// the per-Object-Type counts and the readers, and nothing is changed. Readers are never removed for you. When only configuration references exist they are cascade-removed, but only when
    /// <paramref name="confirmationName"/> exactly matches the attribute's name (the server-enforced type-the-name
    /// gate); a missing or mismatched confirmation returns 400. On success the response lists what was removed.
    /// Built-in attributes cannot be deleted.
    /// </remarks>
    /// <param name="id">The unique identifier of the Attribute to delete.</param>
    /// <param name="confirmationName">Required only when the deletion will cascade references: the attribute's exact name.</param>
    /// <param name="changeReason">Optional reason for the deletion, recorded on the audit Activity.</param>
    /// <response code="200">Attribute deleted; returns the impact listing any references removed.</response>
    /// <response code="400">The attribute is built-in, or a required confirmation name is missing or mismatched.</response>
    /// <response code="404">Attribute not found.</response>
    /// <response code="409">Refused because Metaverse Objects hold stored values, or because configuration reads the attribute (a Scoping Criterion, or an Expression in an Attribute Flow, Object Matching Rule or Example Data Template); returns the blocking impact, whose <c>readers</c> name each reader.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpDelete("attributes/{id:int}", Name = "DeleteAttribute")]
    [ProducesResponseType(typeof(AttributeDeletionImpact), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(AttributeDeletionImpact), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteAttributeAsync(int id, [FromQuery] string? confirmationName = null, [FromQuery] string? changeReason = null)
    {
        _logger.LogInformation("Deleting metaverse attribute: {Id}", id);

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        if (attribute.BuiltIn)
            return BadRequest(ApiErrorResponse.BadRequest("Built-in attributes cannot be deleted."));

        var impact = await _application.Metaverse.EvaluateAttributeDeletionAsync(attribute);

        // Stored values, and configuration reading the attribute, block the deletion.
        if (impact.BlockedByValues || impact.BlockedByReaders)
            return Conflict(impact);

        // Cascade deletes require the type-the-name confirmation, enforced here so REST/PowerShell callers cannot
        // accidentally mass-delete referenced attributes.
        if (impact.RequiresConfirmation && !string.Equals(confirmationName, attribute.Name, StringComparison.Ordinal))
            return BadRequest(ApiErrorResponse.BadRequest(
                $"This deletion will remove {impact.References.Count} configuration reference(s). To confirm, supply confirmationName exactly matching the attribute name '{attribute.Name}'."));

        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.Metaverse.DeleteMetaverseAttributeWithCascadeAsync(attribute, apiKey, changeReason)
            : await _application.Metaverse.DeleteMetaverseAttributeWithCascadeAsync(attribute, await GetCurrentUserAsync(), changeReason);

        _logger.LogInformation("Deleted metaverse attribute: {Id} (removed {ReferenceCount} reference(s))", id, result.References.Count);
        return Ok(result);
    }

    /// <summary>
    /// Bind a Metaverse Attribute to a Metaverse Object Type
    /// </summary>
    /// <remarks>
    /// Idempotent. Built-in attributes cannot have their bindings modified.
    /// </remarks>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="objectTypeId">The Metaverse Object Type to bind the attribute to.</param>
    /// <param name="changeReason">Optional reason for the change, recorded on the audit Activity.</param>
    /// <response code="200">Bound successfully; returns the updated attribute.</response>
    /// <response code="400">The attribute is built-in.</response>
    /// <response code="404">Attribute or Object Type not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("attributes/{id:int}/object-types/{objectTypeId:int}", Name = "BindAttributeToObjectType")]
    [ProducesResponseType(typeof(MetaverseAttributeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> BindAttributeToObjectTypeAsync(int id, int objectTypeId, [FromQuery] string? changeReason = null)
    {
        _logger.LogInformation("Binding metaverse attribute {Id} to object type {ObjectTypeId}", id, objectTypeId);

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        if (attribute.BuiltIn)
            return BadRequest(ApiErrorResponse.BadRequest("Built-in attributes cannot have their bindings modified."));

        var objectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(objectTypeId, false);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {objectTypeId} not found."));

        var apiKey = await GetCurrentApiKeyAsync();
        if (apiKey != null)
            await _application.Metaverse.BindAttributeToObjectTypeAsync(id, objectTypeId, apiKey, changeReason);
        else
            await _application.Metaverse.BindAttributeToObjectTypeAsync(id, objectTypeId, await GetCurrentUserAsync(), changeReason);

        var result = await _application.Metaverse.GetMetaverseAttributeWithObjectTypesAsync(id);
        return Ok(MetaverseAttributeDetailDto.FromEntity(result!));
    }

    /// <summary>
    /// Preview the impact of unassigning a Metaverse Attribute from a Metaverse Object Type
    /// </summary>
    /// <remarks>
    /// Returns whether stored values of that type block the unassignment, and the type-scoped references (plus the
    /// binding) that would be removed, with a <c>RequiresConfirmation</c> flag. No change is made.
    /// </remarks>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="objectTypeId">The Metaverse Object Type to unassign from.</param>
    [HttpGet("attributes/{id:int}/object-types/{objectTypeId:int}/unassign-preview", Name = "GetAttributeUnassignPreview")]
    [ProducesResponseType(typeof(AttributeUnassignImpact), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeUnassignPreviewAsync(int id, int objectTypeId)
    {
        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        var impact = await _application.Metaverse.EvaluateAttributeUnassignAsync(id, objectTypeId);
        return Ok(impact);
    }

    /// <summary>
    /// Unassign a Metaverse Attribute from a Metaverse Object Type
    /// </summary>
    /// <remarks>
    /// Stored values held by Metaverse Objects of that type, and configuration evaluating against the type that reads
    /// the attribute, block the unassignment (409 with the count and the readers). When the
    /// unassignment would cascade type-scoped references it requires <paramref name="confirmationName"/> to exactly
    /// match the attribute's name (400 otherwise). Attribute-global references and the attribute itself are untouched.
    /// Built-in attributes cannot be unassigned.
    /// </remarks>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="objectTypeId">The Metaverse Object Type to unassign from.</param>
    /// <param name="confirmationName">Required only when the unassignment will cascade references: the attribute's exact name.</param>
    /// <param name="changeReason">Optional reason for the change, recorded on the audit Activity.</param>
    /// <response code="200">Unassigned; returns the impact listing what was removed.</response>
    /// <response code="400">The attribute is built-in, or a required confirmation name is missing or mismatched.</response>
    /// <response code="404">Attribute not found, or it is not bound to the Object Type.</response>
    /// <response code="409">Refused because Metaverse Objects of the type hold stored values, or because configuration evaluating against the type reads the attribute; returns the blocking impact, whose <c>readers</c> name each reader.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpDelete("attributes/{id:int}/object-types/{objectTypeId:int}", Name = "UnassignAttributeFromObjectType")]
    [ProducesResponseType(typeof(AttributeUnassignImpact), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(AttributeUnassignImpact), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UnassignAttributeFromObjectTypeAsync(int id, int objectTypeId, [FromQuery] string? confirmationName = null, [FromQuery] string? changeReason = null)
    {
        _logger.LogInformation("Unassigning metaverse attribute {Id} from object type {ObjectTypeId}", id, objectTypeId);

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        if (attribute.BuiltIn)
            return BadRequest(ApiErrorResponse.BadRequest("Built-in attributes cannot be unassigned."));

        var impact = await _application.Metaverse.EvaluateAttributeUnassignAsync(id, objectTypeId);

        if (!impact.WasBound)
            return NotFound(ApiErrorResponse.NotFound($"Attribute {id} is not bound to Object Type {objectTypeId}."));

        if (impact.BlockedByValues || impact.BlockedByReaders)
            return Conflict(impact);

        if (impact.RequiresConfirmation && !string.Equals(confirmationName, attribute.Name, StringComparison.Ordinal))
            return BadRequest(ApiErrorResponse.BadRequest(
                $"This unassignment will remove type-scoped references. To confirm, supply confirmationName exactly matching the attribute name '{attribute.Name}'."));

        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.Metaverse.UnassignAttributeFromObjectTypeAsync(id, objectTypeId, apiKey, changeReason)
            : await _application.Metaverse.UnassignAttributeFromObjectTypeAsync(id, objectTypeId, await GetCurrentUserAsync(), changeReason);

        _logger.LogInformation("Unassigned metaverse attribute {Id} from object type {ObjectTypeId}", id, objectTypeId);
        return Ok(result);
    }

    #region Configuration Change History

    /// <summary>
    /// List the change history for a Metaverse Object Type.
    /// </summary>
    /// <param name="id">The unique identifier of the Object Type.</param>
    /// <param name="pagination">Pagination parameters.</param>
    /// <returns>A paged list of change-history entries, newest version first, each with a one-line summary.</returns>
    /// <response code="200">Change history returned (empty if the Object Type has no recorded configuration changes).</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("object-types/{id:int}/change-history", Name = "GetObjectTypeChangeHistory")]
    [ProducesResponseType(typeof(PaginatedResponse<ConfigurationChangeHistoryItem>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectTypeChangeHistoryAsync(int id, [FromQuery] PaginationRequest pagination)
    {
        var result = await _application.ChangeHistory.GetConfigurationChangeHistoryAsync(ActivityTargetType.MetaverseObjectType, id, pagination.Page, pagination.PageSize);
        return Ok(PaginatedResponse<ConfigurationChangeHistoryItem>.Create(result.Results, result.TotalResults, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// Get a single version of a Metaverse Object Type's change history, with its snapshot and the diff against the previous version.
    /// </summary>
    /// <param name="id">The unique identifier of the Object Type.</param>
    /// <param name="changeVersion">The per-object change version to retrieve.</param>
    /// <returns>The change detail: metadata, the snapshot, and the diff against the previous version.</returns>
    /// <response code="200">The change detail.</response>
    /// <response code="404">No change with that version was found for the Object Type.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("object-types/{id:int}/change-history/{changeVersion:int}", Name = "GetObjectTypeChange")]
    [ProducesResponseType(typeof(ConfigurationChangeDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectTypeChangeAsync(int id, int changeVersion)
    {
        var detail = await _application.ChangeHistory.GetConfigurationChangeAsync(ActivityTargetType.MetaverseObjectType, id, changeVersion);
        if (detail == null)
            return NotFound(ApiErrorResponse.NotFound($"No change history found for Metaverse Object Type {id} version {changeVersion}."));
        return Ok(detail);
    }

    /// <summary>
    /// Compare two versions of a Metaverse Object Type's configuration.
    /// </summary>
    /// <param name="id">The unique identifier of the Object Type.</param>
    /// <param name="fromVersion">The earlier version to compare from.</param>
    /// <param name="toVersion">The later version to compare to.</param>
    /// <returns>The structured diff of the later version against the earlier.</returns>
    /// <response code="200">The diff.</response>
    /// <response code="404">One of the requested versions was not found for the Object Type.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("object-types/{id:int}/change-history/compare", Name = "CompareObjectTypeChanges")]
    [ProducesResponseType(typeof(ConfigurationDiff), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CompareObjectTypeChangesAsync(int id, [FromQuery] int fromVersion, [FromQuery] int toVersion)
    {
        var diff = await _application.ChangeHistory.CompareConfigurationChangesAsync(ActivityTargetType.MetaverseObjectType, id, fromVersion, toVersion);
        if (diff == null)
            return NotFound(ApiErrorResponse.NotFound($"Could not compare versions {fromVersion} and {toVersion} for Metaverse Object Type {id}."));
        return Ok(diff);
    }

    /// <summary>
    /// List the change history for a Metaverse Attribute.
    /// </summary>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="pagination">Pagination parameters.</param>
    /// <returns>A paged list of change-history entries, newest version first, each with a one-line summary.</returns>
    /// <response code="200">Change history returned (empty if the Attribute has no recorded configuration changes).</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("attributes/{id:int}/change-history", Name = "GetAttributeChangeHistory")]
    [ProducesResponseType(typeof(PaginatedResponse<ConfigurationChangeHistoryItem>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeChangeHistoryAsync(int id, [FromQuery] PaginationRequest pagination)
    {
        var result = await _application.ChangeHistory.GetConfigurationChangeHistoryAsync(ActivityTargetType.MetaverseAttribute, id, pagination.Page, pagination.PageSize);
        return Ok(PaginatedResponse<ConfigurationChangeHistoryItem>.Create(result.Results, result.TotalResults, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// Get a single version of a Metaverse Attribute's change history, with its snapshot and the diff against the previous version.
    /// </summary>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="changeVersion">The per-object change version to retrieve.</param>
    /// <returns>The change detail: metadata, the snapshot, and the diff against the previous version.</returns>
    /// <response code="200">The change detail.</response>
    /// <response code="404">No change with that version was found for the Attribute.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("attributes/{id:int}/change-history/{changeVersion:int}", Name = "GetAttributeChange")]
    [ProducesResponseType(typeof(ConfigurationChangeDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeChangeAsync(int id, int changeVersion)
    {
        var detail = await _application.ChangeHistory.GetConfigurationChangeAsync(ActivityTargetType.MetaverseAttribute, id, changeVersion);
        if (detail == null)
            return NotFound(ApiErrorResponse.NotFound($"No change history found for Metaverse Attribute {id} version {changeVersion}."));
        return Ok(detail);
    }

    /// <summary>
    /// Compare two versions of a Metaverse Attribute's configuration.
    /// </summary>
    /// <param name="id">The unique identifier of the Attribute.</param>
    /// <param name="fromVersion">The earlier version to compare from.</param>
    /// <param name="toVersion">The later version to compare to.</param>
    /// <returns>The structured diff of the later version against the earlier.</returns>
    /// <response code="200">The diff.</response>
    /// <response code="404">One of the requested versions was not found for the Attribute.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("attributes/{id:int}/change-history/compare", Name = "CompareAttributeChanges")]
    [ProducesResponseType(typeof(ConfigurationDiff), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CompareAttributeChangesAsync(int id, [FromQuery] int fromVersion, [FromQuery] int toVersion)
    {
        var diff = await _application.ChangeHistory.CompareConfigurationChangesAsync(ActivityTargetType.MetaverseAttribute, id, fromVersion, toVersion);
        if (diff == null)
            return NotFound(ApiErrorResponse.NotFound($"Could not compare versions {fromVersion} and {toVersion} for Metaverse Attribute {id}."));
        return Ok(diff);
    }

    #endregion

    #region Attribute Priority

    /// <summary>
    /// Get an Attribute's priority order
    /// </summary>
    /// <remarks>
    /// Returns the ordered list of import contributions to this Metaverse Attribute for a given Metaverse Object
    /// Type (#91), highest priority first. Disabled Synchronisation Rules are included; they hold position but
    /// never contribute during resolution. An empty list means the Attribute has no import contributors.
    /// </remarks>
    /// <param name="metaverseAttributeId">The Metaverse Attribute.</param>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    [HttpGet("attributes/{metaverseAttributeId:int}/priorities/{metaverseObjectTypeId:int}", Name = "GetAttributePriorityOrder")]
    [ProducesResponseType(typeof(AttributePriorityOrderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributePriorityOrderAsync(int metaverseAttributeId, int metaverseObjectTypeId)
    {
        _logger.LogTrace("Requested attribute priority order for Metaverse attribute {AttributeId} on object type {ObjectTypeId}", metaverseAttributeId, metaverseObjectTypeId);

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(metaverseAttributeId);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {metaverseAttributeId} not found."));

        var mappings = await _application.ConnectedSystems.GetAttributePriorityOrderAsync(metaverseObjectTypeId, metaverseAttributeId);
        var dto = AttributePriorityOrderDto.FromEntities(metaverseObjectTypeId, metaverseAttributeId, mappings);

        // The attribute itself, so the mode is reported even when nothing contributes to it.
        dto.ContributionMode = attribute.ContributionMode;
        return Ok(dto);
    }

    /// <summary>
    /// Replace an Attribute's priority order
    /// </summary>
    /// <remarks>
    /// Transactionally renumbers the priorities of all import contributions to this Metaverse Attribute for a
    /// given Metaverse Object Type, and applies each contribution's "Null is a value" flag. The request must
    /// list every current contributing mapping for the Attribute exactly once, in the desired priority order
    /// (highest first). To move a single mapping without restating the whole list, use the move endpoint instead.
    /// Returns the resulting order, with the Connected System Object Types the change recorded as awaiting
    /// synchronisation: the next synchronisation of each one's Connected System, Delta or Full, processes every object
    /// of the type.
    /// </remarks>
    /// <param name="metaverseAttributeId">The Metaverse Attribute.</param>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    /// <param name="request">The contributors in the desired priority order.</param>
    /// <response code="200">Priority order updated successfully; returns the updated order.</response>
    /// <response code="400">The requested order does not match the Attribute's current contributor set.</response>
    /// <response code="404">Metaverse Attribute not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("attributes/{metaverseAttributeId:int}/priorities/{metaverseObjectTypeId:int}", Name = "SetAttributePriorityOrder")]
    [ProducesResponseType(typeof(AttributePriorityOrderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SetAttributePriorityOrderAsync(int metaverseAttributeId, int metaverseObjectTypeId, [FromBody] SetAttributePriorityOrderRequest request)
    {
        _logger.LogInformation("Setting attribute priority order for Metaverse attribute {AttributeId} on object type {ObjectTypeId}", metaverseAttributeId, metaverseObjectTypeId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for attribute priority order update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(metaverseAttributeId);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {metaverseAttributeId} not found."));

        var orderedContributors = request.Contributors
            .Select(c => (c.MappingId, c.NullIsValue))
            .ToList();

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            var updated = apiKey != null
                ? await _application.ConnectedSystems.SetAttributePriorityOrderAsync(metaverseObjectTypeId, metaverseAttributeId, orderedContributors, apiKey)
                : await _application.ConnectedSystems.SetAttributePriorityOrderAsync(metaverseObjectTypeId, metaverseAttributeId, orderedContributors, initiatedBy);

            var dto = AttributePriorityOrderDto.FromEntities(metaverseObjectTypeId, metaverseAttributeId, updated);
            // What the reorder recorded as awaiting synchronisation, with what processing it costs (#2615, #2650).
            dto.AwaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync();
            return Ok(dto);
        }
        catch (ArgumentException ex)
        {
            // The message can name a Synchronisation Rule, which is administrator-supplied text.
            _logger.LogWarning(ex, "Failed to set attribute priority order: {Message}", LogSanitiser.Sanitise(ex.Message));
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Move a mapping to a new priority position
    /// </summary>
    /// <remarks>
    /// Repositions a single contributing mapping to the given 1-based priority position for this Metaverse
    /// Attribute on a given Metaverse Object Type, shuffling the other contributors to keep the list
    /// contiguous, then renumbering all affected rows in one transaction. The caller states only the new position;
    /// the engine keeps the order gap-free and duplicate-free. Optionally also updates the moved mapping's "Null is
    /// a value" flag. Returns the resulting order, so the caller never has to renumber siblings or re-fetch, with the
    /// Connected System Object Types the move recorded as awaiting synchronisation: the next synchronisation of each
    /// one's Connected System, Delta or Full, processes every object of the type.
    /// </remarks>
    /// <param name="metaverseAttributeId">The Metaverse Attribute.</param>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    /// <param name="mappingId">The contributing mapping to move.</param>
    /// <param name="request">The desired position (and optional "Null is a value" flag).</param>
    /// <response code="200">Mapping moved successfully; returns the resulting order.</response>
    /// <response code="400">The mapping is not a contributor to the Attribute.</response>
    /// <response code="404">Metaverse Attribute not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("attributes/{metaverseAttributeId:int}/priorities/{metaverseObjectTypeId:int}/mappings/{mappingId:int}", Name = "MoveAttributePriority")]
    [ProducesResponseType(typeof(AttributePriorityOrderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> MoveAttributePriorityAsync(int metaverseAttributeId, int metaverseObjectTypeId, int mappingId, [FromBody] MoveAttributePriorityRequest request)
    {
        _logger.LogInformation("Moving mapping {MappingId} to position {Position} for Metaverse attribute {AttributeId} on object type {ObjectTypeId}", mappingId, request.Position, metaverseAttributeId, metaverseObjectTypeId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for attribute priority move");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(metaverseAttributeId);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {metaverseAttributeId} not found."));

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            var updated = apiKey != null
                ? await _application.ConnectedSystems.MoveAttributePriorityAsync(metaverseObjectTypeId, metaverseAttributeId, mappingId, request.Position, request.NullIsValue, apiKey)
                : await _application.ConnectedSystems.MoveAttributePriorityAsync(metaverseObjectTypeId, metaverseAttributeId, mappingId, request.Position, request.NullIsValue, initiatedBy);

            var dto = AttributePriorityOrderDto.FromEntities(metaverseObjectTypeId, metaverseAttributeId, updated);
            // What the move recorded as awaiting synchronisation, with what processing it costs (#2615, #2650).
            dto.AwaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync();
            return Ok(dto);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to move mapping in attribute priority order: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    #endregion

    /// <summary>
    /// List Metaverse Objects
    /// </summary>
    /// <remarks>
    /// The DisplayName Attribute is always included in the response. Use the `attributes` parameter
    /// to request additional Attributes to be included. This follows a common pattern in APIs and
    /// PowerShell modules where clients can specify which properties to retrieve.
    ///
    /// Use `?attributes=*` to include all Attributes.
    ///
    /// **Filtering:**
    /// - `search` - Searches display name (partial match, case-insensitive)
    /// - `filterAttributeName` + `filterAttributeValue` - Filters by specific Attribute (exact match, case-insensitive)
    ///
    /// Examples:
    /// - `?attributes=FirstName&amp;attributes=LastName&amp;attributes=Email` - Include specific Attributes
    /// - `?attributes=*` - Include all Attributes
    /// - `?filterAttributeName=Account Name&amp;filterAttributeValue=jsmith` - Find by account name
    /// </remarks>
    /// <param name="pagination">Pagination parameters (page, pageSize, sortBy, sortDirection).</param>
    /// <param name="objectTypeId">Optional Object Type ID to filter by.</param>
    /// <param name="search">Optional search query to filter by display name.</param>
    /// <param name="attributes">Optional list of Attribute names to include in the response. Use "*" for all Attributes. DisplayName is always included.</param>
    /// <param name="filterAttributeName">Optional Attribute name to filter by, ignoring case (must be used with filterAttributeValue).</param>
    /// <param name="filterAttributeValue">Optional Attribute Value to filter by (exact match, case-insensitive).</param>
    /// <returns>A paginated list of Metaverse Object headers.</returns>
    [HttpGet("objects", Name = "GetObjects")]
    [ProducesResponseType(typeof(PaginatedResponse<MetaverseObjectHeaderDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectsAsync(
        [FromQuery] PaginationRequest pagination,
        [FromQuery] int? objectTypeId = null,
        [FromQuery] string? search = null,
        [FromQuery] IEnumerable<string>? attributes = null,
        [FromQuery] string? filterAttributeName = null,
        [FromQuery] string? filterAttributeValue = null)
    {
        _logger.LogDebug("Getting Metaverse Objects (Page: {Page}, PageSize: {PageSize}, TypeId: {TypeId}, Search: {Search}, FilterAttr: {FilterAttr}={FilterValue}, Attributes: {Attributes})",
            pagination.Page, pagination.PageSize, objectTypeId, LogSanitiser.Sanitise(search), LogSanitiser.Sanitise(filterAttributeName), LogSanitiser.Sanitise(filterAttributeValue),
            LogSanitiser.Sanitise(attributes != null ? string.Join(",", attributes) : "DisplayName only"));

        var result = await _application.Metaverse.GetMetaverseObjectsAsync(
            page: pagination.Page,
            pageSize: pagination.PageSize,
            objectTypeId: objectTypeId,
            searchQuery: search,
            sortDescending: pagination.IsDescending,
            attributes: attributes,
            filterAttributeName: filterAttributeName,
            filterAttributeValue: filterAttributeValue);

        var headers = result.Results.Select(MetaverseObjectHeaderDto.FromHeader);

        var response = new PaginatedResponse<MetaverseObjectHeaderDto>
        {
            Items = headers,
            TotalCount = result.TotalResults,
            Page = result.CurrentPage,
            PageSize = result.PageSize
        };

        return Ok(response);
    }

    /// <summary>
    /// Count Metaverse Objects
    /// </summary>
    /// <param name="objectTypeId">Optional Object Type ID to filter by.</param>
    /// <param name="search">Optional search text to filter by display name (partial match, case-insensitive).</param>
    /// <param name="filterAttributeName">Optional Attribute name to filter by (must be used with filterAttributeValue).</param>
    /// <param name="filterAttributeValue">Optional Attribute Value to filter by (exact match, case-insensitive).</param>
    /// <returns>The count of matching Metaverse Objects.</returns>
    [HttpGet("objects/count", Name = "GetObjectsCount")]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectsCountAsync(
        [FromQuery] int? objectTypeId = null,
        [FromQuery] string? search = null,
        [FromQuery] string? filterAttributeName = null,
        [FromQuery] string? filterAttributeValue = null)
    {
        _logger.LogDebug("Getting Metaverse Objects count (TypeId: {TypeId}, Search: {Search}, FilterAttr: {FilterAttr}={FilterValue})",
            objectTypeId, LogSanitiser.Sanitise(search), LogSanitiser.Sanitise(filterAttributeName), LogSanitiser.Sanitise(filterAttributeValue));

        var count = await _application.Metaverse.GetMetaverseObjectsCountAsync(
            objectTypeId, search, filterAttributeName, filterAttributeValue);
        return Ok(count);
    }

    /// <summary>
    /// Search Metaverse Objects using a predefined search
    /// </summary>
    /// <remarks>
    /// Returns only the Attributes configured in the predefined search definition, making it significantly
    /// faster than the general objects endpoint for list views at scale (100k+ objects). Use the general
    /// GET /objects endpoint when you need full object details or custom Attribute selection.
    ///
    /// Set `sortBy` to the name of a Metaverse Attribute, to `object-updated` to sort by when each object last changed, or
    /// leave it out to sort by when each object was created. An object that has never changed sorts as the least recently
    /// updated.
    /// </remarks>
    /// <param name="predefinedSearchUri">The URI identifier of the predefined search (e.g. "users", "groups").</param>
    /// <param name="pagination">Pagination parameters (page, pageSize, sortBy, sortDirection). A predefined search's
    /// default sort applies to the portal only; without sortBy, results are not sorted by it. To get that order, pass
    /// the search's <c>defaultSort</c> attribute name as sortBy (or <c>object-created</c> for Created) with its direction.</param>
    /// <param name="search">Optional search query to filter across all string Attribute Values (case-insensitive).</param>
    /// <param name="hasAttribute">Optional attribute-presence filter: restricts results to Metaverse Objects that hold
    /// a value for the named Metaverse Attribute. The name is matched case-insensitively; an unrecognised name yields
    /// no results.</param>
    /// <returns>A paginated list of Metaverse Object headers with the predefined search Attributes.</returns>
    [HttpGet("objects/search/{predefinedSearchUri}", Name = "SearchObjects")]
    [ProducesResponseType(typeof(PaginatedResponse<MetaverseObjectHeaderDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SearchObjectsAsync(
        [FromRoute] string predefinedSearchUri,
        [FromQuery] PaginationRequest pagination,
        [FromQuery] string? search = null,
        [FromQuery] string? hasAttribute = null)
    {
        _logger.LogDebug("Searching Metaverse Objects via predefined search (Uri: {Uri}, Page: {Page}, PageSize: {PageSize}, Search: {Search}, HasAttribute: {HasAttribute})",
            LogSanitiser.Sanitise(predefinedSearchUri), pagination.Page, pagination.PageSize, LogSanitiser.Sanitise(search), LogSanitiser.Sanitise(hasAttribute));

        var predefinedSearch = await _application.Search.GetPredefinedSearchAsync(predefinedSearchUri);
        if (predefinedSearch == null || !predefinedSearch.IsEnabled)
            return NotFound(ApiErrorResponse.NotFound($"Predefined search '{predefinedSearchUri}' not found."));

        // Resolve the optional attribute-presence filter. An unrecognised name cannot match any object, so return an
        // empty page rather than silently dropping the filter (which would return every object of the type).
        int? hasAttributeId = null;
        if (!string.IsNullOrWhiteSpace(hasAttribute))
        {
            var presenceAttribute = await _application.Metaverse.GetMetaverseAttributeAsync(hasAttribute);
            if (presenceAttribute == null)
                return Ok(new PaginatedResponse<MetaverseObjectHeaderDto>
                {
                    Items = [],
                    TotalCount = 0,
                    Page = pagination.Page,
                    PageSize = pagination.PageSize
                });

            hasAttributeId = presenceAttribute.Id;
        }

        var result = await _application.Metaverse.GetMetaverseObjectHeadersPagedAsync(
            predefinedSearch,
            page: pagination.Page,
            pageSize: pagination.PageSize,
            searchQuery: search,
            sortBy: pagination.SortBy,
            sortDescending: pagination.IsDescending,
            hasAttributeId: hasAttributeId);

        var headers = result.Results.Select(MetaverseObjectHeaderDto.FromHeader);

        var response = new PaginatedResponse<MetaverseObjectHeaderDto>
        {
            Items = headers,
            TotalCount = result.TotalResults,
            Page = result.CurrentPage,
            PageSize = result.PageSize
        };

        return Ok(response);
    }

    /// <summary>
    /// Set a password for an identity
    /// </summary>
    /// <remarks>
    /// Sets a person's password, aimed one of two ways:
    ///
    /// - **Named accounts.** Pass `connectedSystemObjectIds`: the accounts to set the password on, one per
    ///   Connected System. This is the reset case: an administrator or a service desk tool chose the password for
    ///   somebody. By default the password expires at next sign-in, and the call waits up to 10 seconds to report
    ///   what each account did with it. A named account is delivered to even where its system's Password
    ///   Synchronisation is switched off; the caller named the account, which is the decision that switch exists
    ///   to make. `enableAccount` is accepted in this mode only.
    /// - **Every configured system.** Omit `connectedSystemObjectIds`: the password goes to every Connected System
    ///   configured for Password Synchronisation in which the person has an account, including systems switched
    ///   off (held until switched on) and systems where the account does not exist yet (delivered once it does).
    ///   This is the event case: the person's password changed somewhere, and the rest should hold it. By default
    ///   expiry is left to each system's own policy, since a password the person chose should not demand they
    ///   choose another, and the call returns as soon as the change is recorded. "Password never expires" is left
    ///   as each account has it, so `expiryBehaviour` `NeverExpires` is accepted with named accounts only.
    ///
    /// Either way the change is queued, one entry per Connected System, and the Password Delivery Service makes
    /// the first attempt within about a second, whatever the synchronisation engine is doing. A system that is
    /// unavailable delays the password rather than losing it: delivery is retried on its own clock, and a system
    /// that refuses the password parks it for a person to look at rather than retrying into the same refusal.
    ///
    /// The password is encrypted the moment it is received and held only until it is delivered; once a system has
    /// it, JIM's copy for that system is gone. A copy a system refused is kept, still encrypted, so JIM can finish
    /// the job once the cause is dealt with, until the change expires or retention removes it. The password is
    /// never logged, never returned, and never recorded on an Activity. A newer change for the same person and
    /// system replaces an older undelivered one, so only the most recent password is ever sent.
    ///
    /// To choose how long to be held, pass `wait` (seconds, 0 to 30); it overrides either default. The response is
    /// `200` once every target has settled, or `202 Accepted` with what is known when the time runs out; delivery
    /// continues either way. Each target carries its `state` (`Queued`, `Delivering`, `Set`, `Retrying` with
    /// `nextAttemptAt`, `Parked` with the target's `message`, `Held` behind a switched-off system, `Expired`,
    /// `Cancelled`), `settled` says whether anything is still in flight, and `origin` says which way the change
    /// was aimed. Without a wait the same fields are read once as the change is recorded, so they usually read
    /// `Queued`. The Activity named by `activityId` is the durable record either way.
    ///
    /// A propagated change that reaches no system is still recorded and says so, rather than appearing to have
    /// propagated. Named accounts are checked before anything is recorded: an id that is not one of this person's
    /// accounts, an account in a system whose Connector cannot set passwords, two accounts in one system, or an
    /// empty list are all refused with nothing queued.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object whose password this is.</param>
    /// <param name="request">The password, where to aim it, how it should behave once each target holds it, and how long to wait for delivery.</param>
    /// <param name="waiter">Waits on the change's outcomes when the request asks for it.</param>
    /// <response code="200">The change was recorded and, where a wait applied, every target has settled. The body names the Connected Systems it was queued for and where each stands.</response>
    /// <response code="202">A wait applied and ran out with a target still Queued or Delivering. The body carries what is known; delivery continues.</response>
    /// <response code="400">No password was supplied; `wait` is outside 0 to 30; `enableAccount`, or `expiryBehaviour` `NeverExpires`, was supplied without named accounts; or a named account is not this person's, is in a system whose Connector cannot set passwords, shares a Connected System with another, or the list is empty.</response>
    /// <response code="403">The transport is not one JIM will carry a password over.</response>
    /// <response code="404">No such Metaverse Object.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("objects/{id:guid}/password", Name = "SetMetaverseObjectPassword")]
    [RequireSecureTransport]
    [ProducesResponseType(typeof(SetMetaverseObjectPasswordResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SetMetaverseObjectPasswordResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetMetaverseObjectPasswordAsync(
        Guid id,
        [FromBody] SetMetaverseObjectPasswordRequest request,
        [FromServices] IPasswordChangeOutcomeWaiter waiter)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(waiter);

        // Deliberately logs the identity rather than anything about the password. There is nothing about a
        // password value that belongs in a log line, including its length.
        _logger.LogInformation("Setting a password for Metaverse Object {MetaverseObjectId}", id);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for a Metaverse Object password set");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        if (string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(ApiErrorResponse.BadRequest("A password is required."));

        // Checked here as well as by the model's Range attribute so the answer is the same ApiErrorResponse shape
        // as every other refusal from this endpoint, and so nothing is queued before the request is known to be sound.
        if (request.Wait is < SetMetaverseObjectPasswordRequest.MinimumWaitSeconds or > SetMetaverseObjectPasswordRequest.MaximumWaitSeconds)
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                $"wait must be between {SetMetaverseObjectPasswordRequest.MinimumWaitSeconds} and {SetMetaverseObjectPasswordRequest.MaximumWaitSeconds} seconds."));
        }

        var namedAccounts = request.ConnectedSystemObjectIds != null;

        // Refused rather than silently ignored. A propagated password reaches accounts an administrator may have
        // disabled on purpose, so the core enables none of them (it only completes an enable withheld until a
        // new account had a password, #2039); a caller who asked for it would otherwise believe it happened.
        if (!namedAccounts && request.EnableAccount.HasValue)
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                "enableAccount applies only to named accounts. Pass connectedSystemObjectIds to enable the accounts the password is set on; a password propagated to every configured system enables no account, other than a new Active Directory account JIM created disabled until it had a password."));
        }

        var metaverseObject = await _application.Metaverse.GetMetaverseObjectAsync(id);
        if (metaverseObject == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object {id} was not found."));

        // The defaults follow who chose the password. Named accounts mean somebody set it for the person, and a
        // password somebody else chose should be replaced at next sign-in. No accounts named means the person's
        // password changed and JIM is carrying it; demanding they choose another one immediately would defeat the
        // point of propagating the one they just set. Never expires without named accounts is refused by the core
        // (#2159): such a password leaves "Password never expires" as each account has it.
        var expiryBehaviour = request.ExpiryBehaviour
            ?? (namedAccounts ? PasswordExpiryBehaviour.RequireChangeAtNextSignIn : PasswordExpiryBehaviour.ExpiresAccordingToTargetPolicy);

        // Attribution follows whoever authenticated: an administrator at a screen, or the API key an automation
        // presented.
        var displayName = metaverseObject.CachedDisplayName ?? id.ToString();
        var apiKey = await GetCurrentApiKeyAsync();

        PasswordQueueResult result;
        try
        {
            result = await _application.PasswordSynchronisation.SetPasswordAsync(new SetPasswordRequest
            {
                MetaverseObjectId = id,
                DisplayName = displayName,
                Password = request.Password,
                Targets = request.ConnectedSystemObjectIds,
                ExpiryBehaviour = expiryBehaviour,
                EnableAccount = request.EnableAccount,
                InitiatedBy = apiKey == null ? initiatedBy : null,
                InitiatedByApiKey = apiKey
            }, HttpContext.RequestAborted);
        }
        catch (ArgumentException ex)
        {
            // The core's validation: an empty list, an account that is not this person's or whose Connector cannot
            // set passwords, two accounts in one system, a disable (#2162), or Never expires without named accounts
            // (#2159). Nothing was recorded, and the message is written for the caller rather than about JIM's own
            // method signature.
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        // Decision D6: named accounts wait 10 seconds unless told otherwise, a propagated change returns on
        // enqueue unless told otherwise. A change queued for no systems has nothing to wait for either way.
        // Without a wait the states are still read once, so the response has the same shape whichever way it was
        // called; they will usually read Queued.
        var waitSeconds = request.Wait ?? (namedAccounts ? SetMetaverseObjectPasswordRequest.DefaultWaitSecondsForNamedAccounts : 0);
        var wait = TimeSpan.FromSeconds(waitSeconds);
        var outcomes = result.NoTargets
            ? null
            : wait > TimeSpan.Zero
                ? await waiter.WaitForOutcomesAsync(result.ActivityId, wait, HttpContext.RequestAborted)
                : await _application.PasswordSynchronisation.GetChangeOutcomesAsync(result.ActivityId);

        var response = SetMetaverseObjectPasswordResponse.FromResult(result, outcomes);
        return wait > TimeSpan.Zero && !response.Settled
            ? Accepted(response)
            : Ok(response);
    }

    /// <summary>
    /// Get a Metaverse Object
    /// </summary>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <returns>The Metaverse Object details including all Attribute Values.</returns>
    [HttpGet("objects/{id:guid}", Name = "GetObject")]
    [ProducesResponseType(typeof(MetaverseObjectDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectAsync(Guid id)
    {
        _logger.LogTrace("Requested Metaverse Object: {Id}", id);
        // Provenance-loading retrieval so the DTO can surface each value's contributing Connected System
        // and Synchronisation Rule (#931); the lean GetMetaverseObjectAsync is reserved for the sync join
        // hot path and does not load those navigations.
        var obj = await _application.Metaverse.GetMetaverseObjectWithProvenanceAsync(id);
        if (obj == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id} not found."));

        // The joined-object rows carry role and State, which are derived rather than stored (#1519). The
        // derivation lives once in JIM.Application and is what the portal's Connections tab renders; asking it
        // here is what keeps this response, the portal and PowerShell showing the same answer. It costs two
        // batched queries (the type's Synchronisation Rule headers, and the joined objects' Pending Exports),
        // never a query per joined object.
        var connections = await _application.Metaverse.GetMetaverseObjectConnectionsAsync(id);

        // Created By and Last Updated By, read the way the portal's Properties tab reads them (#348).
        var initiators = await _application.Metaverse.GetMetaverseObjectChangeInitiatorsAsync(id);

        return Ok(MetaverseObjectDto.FromEntity(obj, connections, initiators));
    }

    /// <summary>
    /// Explain a Metaverse Object's connections
    /// </summary>
    /// <remarks>
    /// Why the Metaverse Object is connected where it is: for each joined Connected System Object, how it was joined
    /// (method, Synchronisation Rule, date and Activity) and the scoping of every relevant enabled Synchronisation Rule,
    /// evaluated now against current values. With <c>includeNotConnected=true</c>, also why it is not connected
    /// elsewhere: one entry per enabled export Synchronisation Rule whose Connected System holds no object joined to
    /// it, with its reason, a one-line hint, what would change it, and a plain-text summary to paste into a ticket.
    /// Each scoping explanation carries its tree of groups and, flattened, every criterion with a path locating it.
    /// The words are generated by the server and are the ones the portal shows. Values of credential attributes are
    /// withheld.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <param name="includeNotConnected">Also explain the Connected Systems the object is not connected to.</param>
    /// <response code="200">The object's connection explanations.</response>
    /// <response code="404">No such Metaverse Object.</response>
    [HttpGet("objects/{id:guid}/connections", Name = "GetObjectConnections")]
    [ProducesResponseType(typeof(MetaverseObjectConnectionExplanationsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectConnectionsAsync(Guid id, [FromQuery] bool includeNotConnected = false)
    {
        _logger.LogTrace("Requested connection explanations for Metaverse Object: {Id}", id);

        var explanations = await _application.Metaverse.GetMetaverseObjectConnectionExplanationsAsync(id, includeNotConnected);
        if (explanations == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id} not found."));

        return Ok(MetaverseObjectConnectionExplanationsDto.FromModel(explanations));
    }

    /// <summary>
    /// Preview what synchronising a Metaverse Object would do
    /// </summary>
    /// <remarks>
    /// Nothing is changed: the preview evaluates the outbound decisions the Metaverse Object's current state
    /// would produce, and returns what a real synchronisation would do without staging or persisting anything. A
    /// Metaverse Object has no inbound chain of its own (it is never synchronised itself; its Connected
    /// System Objects are), so <c>inbound</c> in the response is always null.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <response code="200">The preview, including any blocking errors it surfaced.</response>
    /// <response code="404">No such Metaverse Object.</response>
    [HttpGet("objects/{id:guid}/sync-preview", Name = "GetMetaverseObjectSyncPreview")]
    [ProducesResponseType(typeof(SyncPreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetMetaverseObjectSyncPreviewAsync(Guid id)
    {
        _logger.LogTrace("Requested Sync Preview for Metaverse Object: {Id}", id);
        var result = await _application.SyncPreview.PreviewSyncForMvoAsync(id);
        if (result.Errors.Any(e => e.Code == SyncPreviewMessageCode.ObjectNotFound))
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id} not found."));

        return Ok(SyncPreviewResponse.FromModel(result));
    }

    /// <summary>
    /// List the change history for a Metaverse Object
    /// </summary>
    /// <remarks>
    /// Returns a paginated list of change records for the specified Metaverse Object,
    /// ordered by change time descending (most recent first). Each row carries the
    /// initiator, Synchronisation Rule, and Run Profile context, plus the per-attribute value changes.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <param name="pagination">Pagination parameters (page, pageSize). Page size is clamped to [1, 100].</param>
    /// <returns>A paginated list of change-history records.</returns>
    [HttpGet("objects/{id:guid}/change-history", Name = "GetObjectChangeHistory")]
    [ProducesResponseType(typeof(PaginatedResponse<MvoChangeHistoryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectChangeHistoryAsync(Guid id, [FromQuery] PaginationRequest pagination)
    {
        _logger.LogTrace("Requested change history for Metaverse Object: {Id}", id);

        // Verify the MVO exists so a missing id returns 404 rather than an empty page.
        var exists = await _application.Metaverse.GetMetaverseObjectHeaderAsync(id);
        if (exists == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id} not found."));

        var (items, totalCount) = await _application.Metaverse.GetMvoChangeHistoryAsync(id, pagination.Page, pagination.PageSize);
        ApiDateValues.CanonicaliseDates(items);
        return Ok(PaginatedResponse<MvoChangeHistoryDto>.Create(items, totalCount, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// List the causal timeline for a Metaverse Object
    /// </summary>
    /// <remarks>
    /// Returns every Run Profile Execution Item about the object, newest first, each with its nearest recorded cause:
    /// the same list the Causality Explorer shows for it. Works for a deleted object too, through the records its
    /// deletion left. Where this deployment records no Metaverse Object changes, the timeline holds only what the
    /// object's joined Connected System Objects recorded, and <c>metaverseObjectChangesNotRecorded</c> says so.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <param name="pagination">Pagination parameters (page, pageSize). Page size is clamped to [1, 100].</param>
    /// <returns>A page of the object's causal timeline, with the object it describes.</returns>
    [HttpGet("objects/{id:guid}/causal-timeline", Name = "GetObjectCausalTimeline")]
    [ProducesResponseType(typeof(CausalTimelineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectCausalTimelineAsync(Guid id, [FromQuery] PaginationRequest pagination)
    {
        _logger.LogTrace("Requested causal timeline for Metaverse Object: {Id}", id);

        var timeline = await _application.Activities.GetCausalTimelineAsync(
            new CausalTimelineSubject(CausalTimelineSubjectKind.MetaverseObject, id), pagination.Page, pagination.PageSize);

        // The header covers the object live and deleted alike, so it is what decides whether the object exists.
        if (timeline.Header == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id} not found."));

        return Ok(CausalTimelineDto.FromModel(timeline));
    }

    /// <summary>
    /// Get the value provenance of every attribute on a Metaverse Object
    /// </summary>
    /// <remarks>
    /// Returns the origin of every attribute holding at least one value (asserted-null rows included): which
    /// Connected System and Synchronisation Rule contributed it, or that no contributor is recorded (#399).
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <response code="200">The provenance of every attribute holding a value.</response>
    /// <response code="404">No such Metaverse Object.</response>
    [HttpGet("objects/{id:guid}/provenance", Name = "GetObjectProvenance")]
    [ProducesResponseType(typeof(MetaverseObjectProvenanceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectProvenanceAsync(Guid id)
    {
        _logger.LogTrace("Requested value provenance for Metaverse Object: {Id}", id);

        var provenance = await _application.Metaverse.GetMetaverseObjectProvenanceAsync(id);
        if (provenance == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id} not found."));

        return Ok(MetaverseObjectProvenanceDto.FromModel(provenance));
    }

    /// <summary>
    /// Get the value provenance of one attribute on a Metaverse Object
    /// </summary>
    /// <remarks>
    /// Returns everything the attribute inspector shows for one attribute on one Metaverse Object (#399):
    /// current values and origin, the contributing Connected System Object, the change that last set the value,
    /// every contributing Synchronisation Rule mapping in priority order with the value it would supply, and the
    /// attribute's change history.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <param name="attributeId">The unique identifier of the Metaverse attribute.</param>
    /// <response code="200">The attribute's provenance.</response>
    /// <response code="404">No such Metaverse Object, or no such attribute.</response>
    [HttpGet("objects/{id:guid}/attributes/{attributeId:int}/provenance", Name = "GetObjectAttributeProvenance")]
    [ProducesResponseType(typeof(MetaverseAttributeProvenanceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectAttributeProvenanceAsync(Guid id, int attributeId)
    {
        _logger.LogTrace("Requested value provenance for Metaverse Object {Id}, attribute {AttributeId}", id, attributeId);

        var provenance = await _application.Metaverse.GetMetaverseAttributeProvenanceAsync(id, attributeId);
        if (provenance == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id}, or attribute {attributeId}, not found."));

        return Ok(MetaverseAttributeProvenanceDto.FromModel(provenance));
    }

    /// <summary>
    /// Remove values from an attribute in Accumulate mode
    /// </summary>
    /// <remarks>
    /// Removes values an attribute in Accumulate mode has kept on a Metaverse Object, such as entries for accounts that
    /// no longer exist. Name the values by their value ids, by their text, or both. The removal is all or nothing.
    ///
    /// A value a Synchronisation Rule still supplies is refused with `409 Conflict`, naming the rule and its Connected
    /// System: that rule's next synchronisation would only add the value back. Change the value at its source, or take
    /// the object out of the rule's scope, first. The same answer is given when JIM cannot tell whether a rule still
    /// supplies the value, because its scope or an expression cannot be evaluated.
    ///
    /// The removal is recorded on the object's change history as yours, under an Activity named by `activityId`, and
    /// reaches the Connected Systems the attribute is exported to at their next synchronisation.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    /// <param name="attributeId">The attribute in Accumulate mode.</param>
    /// <param name="request">The values to remove.</param>
    /// <response code="200">The values were removed.</response>
    /// <response code="400">The attribute is not in Accumulate mode, no value was named, or a named value is not held.</response>
    /// <response code="401">The caller could not be identified.</response>
    /// <response code="404">No such Metaverse Object.</response>
    /// <response code="409">A Synchronisation Rule still supplies a named value, or JIM cannot tell whether it does; nothing was removed.</response>
    [HttpDelete("objects/{id:guid}/attributes/{attributeId:int}/values", Name = "RemoveObjectAttributeValues")]
    [ProducesResponseType(typeof(RemoveMetaverseObjectAttributeValuesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveObjectAttributeValuesAsync(Guid id, int attributeId, [FromBody] RemoveMetaverseObjectAttributeValuesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var initiatedBy = await GetCurrentUserAsync();
        var apiKey = await GetCurrentApiKeyAsync();
        if (initiatedBy == null && apiKey == null)
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var metaverseObject = await _application.Metaverse.GetMetaverseObjectAsync(id);
        if (metaverseObject == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object {id} was not found."));

        var result = await _application.Metaverse.RemoveAccumulatedValuesAsync(metaverseObject, attributeId,
            request.ValueIds ?? [], request.Values ?? [], apiKey == null ? initiatedBy : null, apiKey);

        return result.Outcome switch
        {
            AttributeValueRemovalOutcome.Removed => Ok(RemoveMetaverseObjectAttributeValuesResponse.FromResult(result)),
            AttributeValueRemovalOutcome.SuppliedByContributor or AttributeValueRemovalOutcome.SupplyUndecidable =>
                Conflict(ApiErrorResponse.Conflict(result.Refusal!.ToString())),
            _ => BadRequest(ApiErrorResponse.BadRequest(result.Refusal!.ToString()))
        };
    }

    /// <summary>
    /// List the generated values a Metaverse Object holds
    /// </summary>
    /// <remarks>
    /// The committed Unique Value Generation assignments (#242) this Metaverse Object currently holds, one per
    /// generated attribute: the value, which uniqueness token produced it, the Synchronisation Rule and mapping
    /// responsible, and its state.
    /// Empty when the object holds no generated values.
    /// </remarks>
    /// <param name="id">The unique identifier (GUID) of the Metaverse Object.</param>
    [HttpGet("objects/{id:guid}/generated-values", Name = "GetGeneratedValuesForMetaverseObject")]
    [ProducesResponseType(typeof(IEnumerable<GeneratedValueAssignmentHeaderDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetGeneratedValuesForMetaverseObjectAsync(Guid id)
    {
        _logger.LogTrace("Requested generated values for Metaverse Object: {Id}", id);

        var exists = await _application.Metaverse.GetMetaverseObjectHeaderAsync(id);
        if (exists == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {id} not found."));

        var headers = await _application.UniqueValues.GetAssignmentsForMetaverseObjectAsync(id);
        return Ok(headers.Select(GeneratedValueAssignmentHeaderDto.FromModel));
    }

    /// <summary>
    /// List a Metaverse Attribute's retired generated values
    /// </summary>
    /// <remarks>
    /// The retired values register for an attribute an import Attribute Flow generates (Unique Value Generation):
    /// values JIM issued for it and will never issue again, whichever flow generates it, newest first. A value is
    /// retired when the Metaverse Object that held it is deleted (<c>ObjectDeleted</c>), when another Attribute Flow
    /// takes the attribute over (<c>Superseded</c>), or when the generating Attribute Flow is removed
    /// (<c>Recalled</c>), provided the flow has "Never reuse a value" on (always the case for a Sequence). Optionally
    /// narrowed by <c>search</c>, matched case-insensitively against the value and the name of the object that held
    /// it. Read-only: the only way to forget retired values is "Start again" on a Sequence flow.
    /// </remarks>
    /// <param name="id">The unique identifier of the Metaverse Attribute.</param>
    /// <param name="pagination">Pagination parameters (page, pageSize).</param>
    /// <param name="search">Optional text to match against the value or the holder's name.</param>
    /// <response code="200">A page of the attribute's retired values.</response>
    /// <response code="404">Attribute not found.</response>
    [HttpGet("attributes/{id:int}/retired-generated-values", Name = "GetRetiredGeneratedValuesForMetaverseAttribute")]
    [ProducesResponseType(typeof(PaginatedResponse<RetiredGeneratedValueDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetRetiredGeneratedValuesForMetaverseAttributeAsync(int id, [FromQuery] PaginationRequest pagination, [FromQuery] string? search = null)
    {
        _logger.LogTrace("Requested retired generated values for Metaverse Attribute: {Id}", id);

        var attribute = await _application.Metaverse.GetMetaverseAttributeAsync(id);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {id} not found."));

        var (items, total) = await _application.UniqueValues.GetRetiredValuesAsync(
            id, null, search, pagination.Skip, pagination.PageSize, includeTotalCount: true);

        return Ok(PaginatedResponse<RetiredGeneratedValueDto>.Create(
            items.Select(RetiredGeneratedValueDto.FromModel), total ?? 0, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// List Metaverse Objects pending deletion
    /// </summary>
    /// <remarks>
    /// Returns MVOs that have been disconnected from their last connector and are awaiting
    /// automatic deletion after their grace period expires. Use this endpoint to monitor
    /// identities scheduled for cleanup.
    /// </remarks>
    /// <param name="pagination">Pagination parameters (page, pageSize).</param>
    /// <param name="objectTypeId">Optional Object Type ID to filter by.</param>
    /// <returns>A paginated list of MVOs pending deletion.</returns>
    [HttpGet("pending-deletions", Name = "GetPendingDeletions")]
    [ProducesResponseType(typeof(PaginatedResponse<PendingDeletionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingDeletionsAsync(
        [FromQuery] PaginationRequest pagination,
        [FromQuery] int? objectTypeId = null)
    {
        _logger.LogDebug("Getting pending deletions (Page: {Page}, PageSize: {PageSize}, TypeId: {TypeId})",
            pagination.Page, pagination.PageSize, objectTypeId);

        var result = await _application.Metaverse.GetMetaverseObjectsPendingDeletionAsync(
            page: pagination.Page,
            pageSize: pagination.PageSize,
            objectTypeId: objectTypeId);

        var dtos = result.Results.Select(PendingDeletionDto.FromEntity);

        var response = new PaginatedResponse<PendingDeletionDto>
        {
            Items = dtos,
            TotalCount = result.TotalResults,
            Page = result.CurrentPage,
            PageSize = result.PageSize
        };

        return Ok(response);
    }

    /// <summary>
    /// Count Metaverse Objects pending deletion
    /// </summary>
    /// <param name="objectTypeId">Optional Object Type ID to filter by.</param>
    /// <returns>The count of MVOs pending deletion.</returns>
    [HttpGet("pending-deletions/count", Name = "GetPendingDeletionsCount")]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingDeletionsCountAsync([FromQuery] int? objectTypeId = null)
    {
        _logger.LogDebug("Getting pending deletions count (TypeId: {TypeId})", objectTypeId);
        var count = await _application.Metaverse.GetMetaverseObjectsPendingDeletionCountAsync(objectTypeId);
        return Ok(count);
    }

    /// <summary>
    /// Get pending deletion summary statistics
    /// </summary>
    /// <remarks>
    /// Provides an overview of deletion status including total count and counts by status:
    /// - Deprovisioning: MVOs still connected to other systems, awaiting cascade deletion
    /// - AwaitingGracePeriod: MVOs fully disconnected, waiting for grace period to expire
    /// - ReadyForDeletion: MVOs eligible for deletion (grace period expired, no connectors)
    /// </remarks>
    /// <returns>Summary statistics for pending deletions.</returns>
    [HttpGet("pending-deletions/summary", Name = "GetPendingDeletionsSummary")]
    [ProducesResponseType(typeof(PendingDeletionSummary), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingDeletionsSummaryAsync()
    {
        _logger.LogDebug("Getting pending deletions summary");

        // Counted across the whole match set by the server. This previously read the first hundred pending
        // deletions and counted the states within them, so every figure but the total under-reported the moment
        // more than a hundred objects were awaiting deletion.
        var counts = await _application.Metaverse.GetMetaverseObjectsPendingDeletionStateCountsAsync();

        var summary = new PendingDeletionSummary
        {
            TotalCount = counts.Total,
            DeprovisioningCount = counts.Deprovisioning,
            AwaitingGracePeriodCount = counts.AwaitingGracePeriod,
            ReadyForDeletionCount = counts.ReadyForDeletion
        };

        return Ok(summary);
    }
}
