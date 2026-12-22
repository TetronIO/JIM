// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Asp.Versioning;
using JIM.Web.Extensions.Api;
using JIM.Web.Middleware.Api;
using JIM.Web.Models.Api;
using JIM.Web.Services;
using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Application.Expressions;
using JIM.Application.Servers.Scoping;
using JIM.Application.Interfaces;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Expressions;
using JIM.Models.Interfaces;
using JIM.Application.Services;
using JIM.Models.Activities;
using JIM.Models.Connectors;
using JIM.Models.Activities.DTOs;
using JIM.Models.Logic;
using JIM.Models.Logic.Scoping;
using JIM.Models.Logic.DTOs;
using JIM.Models.Preview;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using JIM.Utilities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace JIM.Web.Controllers.Api;

/// <summary>
/// API controller for managing synchronisation configuration including Connected Systems and Synchronisation Rules.
/// </summary>
/// <remarks>
/// This controller provides endpoints for managing the synchronisation infrastructure:
/// - Connected Systems: External identity stores that sync with the Metaverse
/// - Synchronisation Rules: Configuration for how data flows between Connected Systems and the Metaverse
/// </remarks>
[Route("api/v{version:apiVersion}/[controller]")]
[ApiController]
[ApiVersion("1.0")]
[Authorize(Roles = "Administrator")]
[Produces("application/json")]
public class SynchronisationController(
    ILogger<SynchronisationController> logger,
    JimApplication application,
    IExpressionEvaluator expressionEvaluator,
    ICredentialProtectionService credentialProtection) : ApiControllerBase(application, logger)
{
    private readonly ILogger<SynchronisationController> _logger = logger;
    private readonly JimApplication _application = application;
    private readonly IExpressionEvaluator _expressionEvaluator = expressionEvaluator;
    private readonly ICredentialProtectionService _credentialProtection = credentialProtection;

    #region Connected Systems

    /// <summary>
    /// List Connected Systems
    /// </summary>
    /// <param name="pagination">Pagination parameters (page, pageSize, sortBy, sortDirection, filter).</param>
    /// <returns>A paginated list of Connected System headers.</returns>
    [HttpGet("connected-systems", Name = "GetConnectedSystems")]
    [ProducesResponseType(typeof(PaginatedResponse<ConnectedSystemHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemsAsync([FromQuery] PaginationRequest pagination)
    {
        _logger.LogTrace("Requested Connected Systems (Page: {Page}, PageSize: {PageSize})", pagination.Page, pagination.PageSize);
        // Use GetConnectedSystemHeadersAsync, which counts each system's objects and Pending Exports in the database.
        // The previous implementation used GetConnectedSystemsAsync().Select(FromEntity) which didn't load
        // the PendingExports navigation property, resulting in PendingExportObjectsCount always being 0.
        var headers = await _application.ConnectedSystems.GetConnectedSystemHeadersAsync();

        var result = headers.AsQueryable()
            .ApplySortAndFilter(pagination)
            .ToPaginatedResponse(pagination);

        return Ok(result);
    }

    /// <summary>
    /// Get a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>The Connected System details including configuration and schema.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}", Name = "GetConnectedSystem")]
    [ProducesResponseType(typeof(ConnectedSystemDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested Connected System: {Id}", connectedSystemId);
        var system = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // GetConnectedSystemAsync doesn't load PendingExports or Objects (too expensive for
        // the detail query and can be very large). Compute counts via dedicated queries,
        // matching how the Blazor UI does it.
        var pendingExportCount = await _application.ConnectedSystems.GetPendingExportsCountAsync(connectedSystemId);
        var objectCount = await _application.ConnectedSystems.GetConnectedSystemObjectCountAsync(connectedSystemId);
        var configurationDrift = await _application.ConfigurationDrift.GetConnectedSystemDriftAsync(connectedSystemId);

        return Ok(ConnectedSystemDetailDto.FromEntity(system, pendingExportCount, objectCount, configurationDrift));
    }

    /// <summary>
    /// List Object Types for a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>A list of Object Types with their Attributes.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/object-types", Name = "GetConnectedSystemObjectTypes")]
    [ProducesResponseType(typeof(IEnumerable<ConnectedSystemObjectTypeDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectTypesAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested object types for Connected System: {Id}", connectedSystemId);
        var objectTypes = await _application.ConnectedSystems.GetObjectTypesAsync(connectedSystemId);
        if (objectTypes == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Sibling names resolve a Reference attribute's declared target (#1285) without the entity graph
        // carrying a ReferencedObjectType navigation.
        var objectTypeNamesById = objectTypes.ToDictionary(ot => ot.Id, ot => ot.Name);
        var dtos = objectTypes.Select(objectType => ConnectedSystemObjectTypeDto.FromEntity(objectType, objectTypeNamesById));
        return Ok(dtos);
    }

    /// <summary>
    /// Get a single Object Type for a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Object Type.</param>
    /// <returns>The Object Type with its Attributes.</returns>
    /// <response code="200">The Object Type was found and returned.</response>
    /// <response code="404">Connected System or Object Type not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}", Name = "GetConnectedSystemObjectType")]
    [ProducesResponseType(typeof(ConnectedSystemObjectTypeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectTypeAsync(int connectedSystemId, int objectTypeId)
    {
        _logger.LogTrace("Requested object type {ObjectTypeId} for Connected System {SystemId}", objectTypeId, connectedSystemId);

        // Verify Connected System exists (Core retrieval; we only need existence, not the full graph)
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // GetObjectTypeAsync includes the Attributes and ConnectedSystem navigations
        var objectType = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        if (objectType == null || objectType.ConnectedSystemId != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {objectTypeId} not found in Connected System {connectedSystemId}."));

        return Ok(ConnectedSystemObjectTypeDto.FromEntity(objectType, await _application.ConnectedSystems.GetObjectTypeNamesAsync(connectedSystemId)));
    }

    /// <summary>
    /// Update an Object Type
    /// </summary>
    /// <remarks>
    /// Use this endpoint to update properties of an Object Type, such as:
    /// - Selected: Whether the Object Type is managed by JIM. Deselecting takes it out of management: the next Full
    ///   Import marks its Connected System Objects as deleted, and the following synchronisation disconnects them.
    ///   Deselecting is refused (400) while an enabled Synchronisation Rule is bound to the Object Type.
    /// - RemoveContributedAttributesOnObsoletion: Whether MVO Attributes are removed when CSO is obsoleted
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Object Type.</param>
    /// <param name="request">The update request with new values.</param>
    /// <returns>The updated Object Type details.</returns>
    /// <response code="200">Object Type updated successfully.</response>
    /// <response code="400">Invalid request or validation failed.</response>
    /// <response code="404">Connected System or Object Type not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}", Name = "UpdateConnectedSystemObjectType")]
    [ProducesResponseType(typeof(ConnectedSystemObjectTypeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateConnectedSystemObjectTypeAsync(int connectedSystemId, int objectTypeId, [FromBody] UpdateConnectedSystemObjectTypeRequest request)
    {
        _logger.LogInformation("Updating object type {ObjectTypeId} for Connected System {SystemId}", objectTypeId, connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for object type update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — we only need existence, not the full graph)
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the object type
        var objectType = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        if (objectType == null || objectType.ConnectedSystemId != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {objectTypeId} not found in Connected System {connectedSystemId}."));

        // Apply updates
        if (request.Selected.HasValue)
            objectType.Selected = request.Selected.Value;

        if (request.RemoveContributedAttributesOnObsoletion.HasValue)
            objectType.RemoveContributedAttributesOnObsoletion = request.RemoveContributedAttributesOnObsoletion.Value;

        // Get the current API key for Activity attribution if authenticated via API key
        var apiKey = await GetCurrentApiKeyAsync();
        try
        {
            if (apiKey != null)
                await _application.ConnectedSystems.UpdateObjectTypeAsync(objectType, apiKey);
            else
                await _application.ConnectedSystems.UpdateObjectTypeAsync(objectType, initiatedBy);
        }
        catch (InvalidSettingValuesException ex)
        {
            // the selection was refused: the Connector said the Connected System's settings cannot serve it (a Delta
            // Import Mode the Object Type is not equipped for, say), or the Object Type is being deselected while an
            // enabled Synchronisation Rule still manages it (#1474). Either way the message names what to change.
            _logger.LogInformation("Object type {ObjectTypeId} ({Name}) selection refused: {Reason}", objectType.Id, objectType.Name, ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        _logger.LogInformation("Updated object type {ObjectTypeId} ({Name})", objectType.Id, objectType.Name);

        // Return the updated object type
        var updated = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        return Ok(ConnectedSystemObjectTypeDto.FromEntity(updated!, await _application.ConnectedSystems.GetObjectTypeNamesAsync(connectedSystemId)));
    }

    /// <summary>
    /// Update an Attribute
    /// </summary>
    /// <remarks>
    /// Use this endpoint to update properties of an Attribute, such as:
    /// - Selected: Whether the Attribute is managed by JIM
    /// - IsExternalId: Whether this is the unique identifier for objects
    /// - IsSecondaryExternalId: Whether this is a secondary identifier (e.g., DN for LDAP)
    /// - Type: Overrides the data type schema discovery inferred, where the Connector supports it
    /// - Plurality: Whether the attribute holds one value or several, where the Connector supports it
    ///
    /// A data type override is accepted only where the Connector declares
    /// SupportsUserSelectedAttributeTypes, and only while the attribute is neither referenced by a
    /// Synchronisation Rule nor holding values. A Boolean holds one value, so an override to Boolean also
    /// makes the attribute single-valued. Plurality follows the same rules, where the Connector declares
    /// SupportsUserSelectedAttributePlurality (a delimited file), and a Boolean cannot be made multi-valued.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Object Type.</param>
    /// <param name="attributeId">The unique identifier of the Attribute.</param>
    /// <param name="request">The update request with new values.</param>
    /// <returns>The updated Attribute details.</returns>
    /// <response code="200">Attribute updated successfully.</response>
    /// <response code="400">Invalid request or validation failed.</response>
    /// <response code="404">Connected System, Object Type, or Attribute not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}/attributes/{attributeId:int}", Name = "UpdateConnectedSystemAttribute")]
    [ProducesResponseType(typeof(ConnectedSystemAttributeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateConnectedSystemAttributeAsync(int connectedSystemId, int objectTypeId, int attributeId, [FromBody] UpdateConnectedSystemAttributeRequest request)
    {
        _logger.LogInformation("Updating attribute {AttributeId} for object type {ObjectTypeId} in Connected System {SystemId}", attributeId, objectTypeId, connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for attribute update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — we only need existence, not the full graph)
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the attribute
        var attribute = await _application.ConnectedSystems.GetAttributeAsync(attributeId);
        if (attribute == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {attributeId} not found."));

        // Verify attribute belongs to the specified object type and Connected System
        if (attribute.ConnectedSystemObjectType.Id != objectTypeId ||
            attribute.ConnectedSystemObjectType.ConnectedSystemId != connectedSystemId)
        {
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {attributeId} not found in object type {objectTypeId} of Connected System {connectedSystemId}."));
        }

        // Validate: a credential attribute can never be managed by JIM. It either cannot be read back meaningfully
        // or holds credential material that must never enter the Metaverse; passwords are handled by JIM's
        // dedicated write-only password channel instead of Attribute Flow. Deselecting one stays allowed.
        if (CredentialAttributes.IsCredentialAttribute(attribute.Name) &&
            (request.Selected == true || request.IsExternalId == true || request.IsSecondaryExternalId == true))
        {
            _logger.LogWarning("Attempted to select credential attribute {AttributeId} ({Name})", attributeId, LogSanitiser.Sanitise(attribute.Name));
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Attribute '{attribute.Name}' holds credential material and cannot be managed by JIM. " +
                "Passwords are synchronised through JIM's dedicated password channel, not through Attribute Flow."));
        }

        // Validate: an anchor, or an attribute the Connector cannot work without, must stay selected (#2404).
        if (request.Selected == false && JIM.Application.Servers.ConnectedSystemServer.GetDeselectionRefusal(attribute) is { } deselectionRefusal)
        {
            _logger.LogWarning("Attempted to unselect attribute {AttributeId} ({Name}), which must stay selected", attributeId, LogSanitiser.Sanitise(attribute.Name));
            return BadRequest(ApiErrorResponse.BadRequest(deselectionRefusal));
        }

        // Validate: only text compares with or without case, so only a Text attribute can be declared case-exact.
        // The type checked is the one the attribute will have, so a Type and a CaseExact sent together agree (#2051).
        if (request.CaseExact == true && (request.Type ?? attribute.Type) != AttributeDataType.Text)
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Attribute '{attribute.Name}' is not a Text attribute, so it cannot be declared case-exact. Only text values compare with or without regard to case."));
        }

        // Validate: only a date has a resolution, so only a DateTime attribute can be given one (#2153). The type checked
        // is the one the attribute will have, so a Type and a DateTimeResolution sent together agree.
        if (request.DateTimeResolution.HasValue)
        {
            var resolutionError = JIM.Application.Servers.ConnectedSystemServer.ValidateDateTimeResolution(attribute.Name, request.Type ?? attribute.Type, request.DateTimeResolution.Value);
            if (resolutionError != null)
                return BadRequest(ApiErrorResponse.BadRequest(resolutionError));
        }

        // Validate: a Boolean holds one value (#2153). The type checked is the one the attribute will have, so a Type and
        // a Plurality sent together agree, and nothing is applied when they do not.
        if (request.Plurality.HasValue && !AttributeDataTypeCapabilities.IsPermitted(request.Type ?? attribute.Type, request.Plurality.Value))
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Attribute '{attribute.Name}' cannot be made multi-valued. {AttributeDataTypeCapabilities.MultiValuedBooleanRule}"));
        }

        // Validate and apply a data type override through the one rule set the portal's Schema tab shares
        // (#1354): refused for NotSet, on a Connector whose schema states types definitively, and once the
        // attribute is referenced or holds values. An override to Boolean also makes the attribute
        // single-valued, since a Boolean holds one value (#2153). Nothing is persisted until the save below.
        if (request.Type.HasValue)
        {
            var typeOverride = await _application.ConnectedSystems.OverrideAttributeTypeAsync(connectedSystem, attribute, request.Type.Value);
            if (!typeOverride.Success)
            {
                _logger.LogWarning("Refused a data type override for attribute {AttributeId} ({Name})", attributeId, LogSanitiser.Sanitise(attribute.Name));
                return BadRequest(ApiErrorResponse.BadRequest(typeOverride.ErrorMessage!));
            }
        }

        // Likewise plurality, after the type so it is checked against the type the attribute now has (#2186): refused on
        // a Connector that reads plurality from its schema, and once the attribute is referenced or holds values.
        if (request.Plurality.HasValue)
        {
            var pluralityOverride = await _application.ConnectedSystems.OverrideAttributePluralityAsync(connectedSystem, attribute, request.Plurality.Value);
            if (!pluralityOverride.Success)
            {
                _logger.LogWarning("Refused a plurality override for attribute {AttributeId} ({Name})", attributeId, LogSanitiser.Sanitise(attribute.Name));
                return BadRequest(ApiErrorResponse.BadRequest(pluralityOverride.ErrorMessage!));
            }
        }

        // Apply updates
        if (request.Selected.HasValue)
            attribute.Selected = request.Selected.Value;

        if (request.CaseExact.HasValue)
        {
            attribute.CaseExact = request.CaseExact.Value;

            // Recorded, not inferred from the value differing, for the same reason as a type override: a schema
            // refresh must leave the administrator's declaration alone even where it matches what was discovered.
            attribute.CaseExactSetByAdministrator = true;
        }

        if (request.DateTimeResolution.HasValue)
        {
            attribute.DateTimeResolution = request.DateTimeResolution.Value;

            // The administrator's resolution, which a schema refresh then leaves alone (#2153).
            attribute.DateTimeResolutionSetByAdministrator = true;
        }

        // Get the current API key for Activity attribution if authenticated via API key
        var apiKey = await GetCurrentApiKeyAsync();

        if (request.IsExternalId.HasValue && request.IsExternalId.Value)
        {
            // Clear existing external ID on other attributes in the same object type
            // There can only be one external ID per object type
            var objectType = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
            if (objectType?.Attributes != null)
            {
                foreach (var attr in objectType.Attributes.Where(a => a.IsExternalId && a.Id != attributeId))
                {
                    attr.IsExternalId = false;
                    if (apiKey != null)
                        await _application.ConnectedSystems.UpdateAttributeAsync(attr, apiKey);
                    else
                        await _application.ConnectedSystems.UpdateAttributeAsync(attr, initiatedBy);
                }
            }
            attribute.IsExternalId = true;
            // External ID attributes must always be selected for sync operations to work
            attribute.Selected = true;
        }
        else if (request.IsExternalId.HasValue)
        {
            attribute.IsExternalId = request.IsExternalId.Value;
        }

        if (request.IsSecondaryExternalId.HasValue)
        {
            attribute.IsSecondaryExternalId = request.IsSecondaryExternalId.Value;
            // Secondary External ID attributes must always be selected for sync operations to work
            if (request.IsSecondaryExternalId.Value)
                attribute.Selected = true;
        }

        if (apiKey != null)
            await _application.ConnectedSystems.UpdateAttributeAsync(attribute, apiKey);
        else
            await _application.ConnectedSystems.UpdateAttributeAsync(attribute, initiatedBy);

        _logger.LogInformation("Updated attribute {AttributeId} ({Name})", attribute.Id, attribute.Name);

        // Return the updated attribute
        var updated = await _application.ConnectedSystems.GetAttributeAsync(attributeId);
        return Ok(ConnectedSystemAttributeDto.FromEntity(updated!, await _application.ConnectedSystems.GetObjectTypeNamesAsync(connectedSystemId)));
    }

    /// <summary>
    /// Bulk update Attributes for an Object Type
    /// </summary>
    /// <remarks>
    /// Updates multiple Attributes in a single operation, creating one Activity record for the entire batch rather than individual records per Attribute.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Object Type containing the Attributes.</param>
    /// <param name="request">Dictionary of Attribute updates keyed by Attribute ID.</param>
    /// <returns>Response containing the Activity ID, updated count, updated Attributes, and any errors.</returns>
    /// <response code="200">Attributes updated successfully (may include partial success with errors).</response>
    /// <response code="400">Invalid request or empty Attributes dictionary.</response>
    /// <response code="404">Connected System or Object Type not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}/attributes", Name = "BulkUpdateConnectedSystemAttributes")]
    [ProducesResponseType(typeof(BulkUpdateConnectedSystemAttributesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> BulkUpdateConnectedSystemAttributesAsync(
        int connectedSystemId,
        int objectTypeId,
        [FromBody] BulkUpdateConnectedSystemAttributesRequest request)
    {
        var attributeCount = request.Attributes?.Count ?? 0;
        _logger.LogInformation("Bulk updating {Count} attributes for object type {ObjectTypeId} in Connected System {SystemId}",
            attributeCount, objectTypeId, connectedSystemId);

        // Settle who is calling before looking at what they sent: the identity check must not
        // sit behind a condition the request body controls.
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for bulk attribute update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        if (request.Attributes == null || request.Attributes.Count == 0)
        {
            return BadRequest(ApiErrorResponse.BadRequest("Attributes dictionary cannot be null or empty."));
        }

        // Verify Connected System exists (Core retrieval — BulkUpdateAttributesAsync only reads
        // the Connected System's Id/Name for activity attribution, not its full graph).
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the object type with attributes
        var objectType = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        if (objectType == null || objectType.ConnectedSystemId != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {objectTypeId} not found in Connected System {connectedSystemId}."));

        // A data type override is refused here rather than dropped. Bulk update applies its changes through a
        // single application-layer call that carries only the three selection flags, so honouring Type would
        // need that contract widened; accepting and ignoring it would let a scripted build report success
        // having changed nothing. The single-attribute endpoint applies it, one attribute at a time (#1354).
        var typeOverrides = request.Attributes.Where(kvp => kvp.Value.Type.HasValue).Select(kvp => kvp.Key).ToList();
        if (typeOverrides.Count > 0)
        {
            _logger.LogWarning("Rejected bulk attribute update carrying {Count} data type override(s)", typeOverrides.Count);
            return BadRequest(ApiErrorResponse.BadRequest(
                $"A data type cannot be set through a bulk attribute update ({typeOverrides.Count} attribute(s) requested one). " +
                "Update each attribute individually via PUT connected-systems/{connectedSystemId}/object-types/{objectTypeId}/attributes/{attributeId}."));
        }

        // Plurality likewise, for the same reason (#2186).
        var pluralityOverrides = request.Attributes.Count(kvp => kvp.Value.Plurality.HasValue);
        if (pluralityOverrides > 0)
        {
            _logger.LogWarning("Rejected bulk attribute update carrying {Count} plurality override(s)", pluralityOverrides);
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Plurality cannot be set through a bulk attribute update ({pluralityOverrides} attribute(s) requested one). " +
                "Update each attribute individually via PUT connected-systems/{connectedSystemId}/object-types/{objectTypeId}/attributes/{attributeId}."));
        }

        // Convert request DTOs to the format expected by the server
        var attributeUpdates = request.Attributes.ToDictionary(
            kvp => kvp.Key,
            kvp => (kvp.Value.Selected, kvp.Value.IsExternalId, kvp.Value.IsSecondaryExternalId, kvp.Value.CaseExact, kvp.Value.DateTimeResolution)
        );

        // Get the current API key for Activity attribution if authenticated via API key
        var apiKey = await GetCurrentApiKeyAsync();

        // Call the bulk update method
        var (activity, updated, errors) = apiKey != null
            ? await _application.ConnectedSystems.BulkUpdateAttributesAsync(connectedSystem, objectType, attributeUpdates, apiKey)
            : await _application.ConnectedSystems.BulkUpdateAttributesAsync(connectedSystem, objectType, attributeUpdates, initiatedBy);

        _logger.LogInformation("Bulk update completed: {UpdatedCount} attributes updated, {ErrorCount} errors",
            updated.Count, errors.Count);

        // Build the response
        var objectTypeNamesById = await _application.ConnectedSystems.GetObjectTypeNamesAsync(connectedSystemId);
        var response = new BulkUpdateConnectedSystemAttributesResponse
        {
            ActivityId = activity.Id,
            UpdatedCount = updated.Count,
            UpdatedAttributes = updated.Select(attribute => ConnectedSystemAttributeDto.FromEntity(attribute, objectTypeNamesById)).ToList(),
            Errors = errors.Count > 0
                ? errors.Select(e => new BulkUpdateAttributeError { AttributeId = e.AttributeId, ErrorMessage = e.Error }).ToList()
                : null
        };

        return Ok(response);
    }

    /// <summary>
    /// List the auxiliary classes offered against an Object Type
    /// </summary>
    /// <remarks>
    /// Every auxiliary class the Connected System's schema defines, marked with whether it is merged into this
    /// Object Type, what merging would contribute, and why JIM thinks it relevant: a DIT Content Rule permitting
    /// it, and how many entries the last discovery run saw carrying it.
    ///
    /// Suggestions are never configuration. A class is listed whether or not anything suggests it, and only what
    /// is merged is persisted, so a schema refresh cannot silently change what an Object Type carries.
    ///
    /// The list is empty for an Object Type whose Connected System does not let JIM compose class membership
    /// (Active Directory resolves its own auxiliary classes into each structural class), and for an auxiliary
    /// Object Type, which cannot carry another.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Object Type.</param>
    /// <returns>The auxiliary classes on offer, merged first, then suggested, then the rest by name.</returns>
    /// <response code="200">The auxiliary classes on offer.</response>
    /// <response code="404">Connected System or Object Type not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}/auxiliary-classes", Name = "GetObjectTypeAuxiliaryClasses")]
    [ProducesResponseType(typeof(List<AuxiliaryClassOfferDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetObjectTypeAuxiliaryClassesAsync(int connectedSystemId, int objectTypeId)
    {
        _logger.LogTrace("Requested auxiliary classes for object type {ObjectTypeId} in Connected System {SystemId}", objectTypeId, connectedSystemId);

        var objectType = await GetObjectTypeInConnectedSystemAsync(connectedSystemId, objectTypeId);
        if (objectType == null)
            return ObjectTypeNotFound(connectedSystemId, objectTypeId);

        var schema = await _application.ConnectedSystems.GetObjectTypesAsync(connectedSystemId);
        var latestRun = await _application.ConnectedSystems.GetLatestAuxiliaryClassDiscoveryRunAsync(connectedSystemId);

        var offers = AuxiliaryClassOfferBuilder.Build(objectType, schema, latestRun);
        return Ok(offers.Select(AuxiliaryClassOfferDto.FromEntity).ToList());
    }

    /// <summary>
    /// Set which auxiliary classes an Object Type carries
    /// </summary>
    /// <remarks>
    /// Replaces the whole set: classes named here that were not merged are merged, and classes merged that are not
    /// named here are withdrawn. An empty list withdraws every selection.
    ///
    /// Merged classes contribute their attributes to the Object Type at the next schema refresh, and JIM writes
    /// the class onto an entry when a flow first gives that entry one of the class's attributes.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Object Type the classes are merged into.</param>
    /// <param name="request">The auxiliary classes it should carry, by their own Object Type ids.</param>
    /// <returns>The updated Object Type.</returns>
    /// <response code="200">The auxiliary class selections were applied.</response>
    /// <response code="400">A named Object Type is not an auxiliary class, is in another Connected System, or the target cannot carry one.</response>
    /// <response code="404">Connected System or Object Type not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}/auxiliary-classes", Name = "SetObjectTypeAuxiliaryClasses")]
    [ProducesResponseType(typeof(ConnectedSystemObjectTypeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SetObjectTypeAuxiliaryClassesAsync(
        int connectedSystemId,
        int objectTypeId,
        [FromBody] SetObjectTypeAuxiliaryClassesRequest request)
    {
        _logger.LogInformation("Setting auxiliary classes for object type {ObjectTypeId} in Connected System {SystemId}", objectTypeId, connectedSystemId);

        var unauthorised = await RejectIfUnidentifiedAsync("auxiliary class selection");
        if (unauthorised != null)
            return unauthorised;

        var objectType = await GetObjectTypeInConnectedSystemAsync(connectedSystemId, objectTypeId);
        if (objectType == null)
            return ObjectTypeNotFound(connectedSystemId, objectTypeId);

        var result = await _application.ConnectedSystems.SetObjectTypeExtensionsAsync(
            objectTypeId, request.ObjectTypeIds ?? []);

        if (!result.Success)
            return BadRequest(ApiErrorResponse.BadRequest(result.ErrorMessage!));

        var updated = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        return Ok(ConnectedSystemObjectTypeDto.FromEntity(updated!));
    }

    /// <summary>
    /// Set the Structural Carrier Class of an auxiliary Object Type
    /// </summary>
    /// <remarks>
    /// An entry carries exactly one structural class, so an Object Type that is itself an auxiliary class has to
    /// name the structural class JIM writes alongside it when creating an entry. Until one is named, JIM can
    /// import objects of the type but cannot create them.
    ///
    /// Send a null id to clear the carrier.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the auxiliary Object Type.</param>
    /// <param name="request">The structural Object Type to carry it, or null to clear.</param>
    /// <returns>The updated Object Type.</returns>
    /// <response code="200">The Structural Carrier Class was set or cleared.</response>
    /// <response code="400">The Object Type is not an auxiliary class, or the named carrier is not a structural class in the same Connected System.</response>
    /// <response code="404">Connected System or Object Type not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}/structural-carrier", Name = "SetObjectTypeStructuralCarrier")]
    [ProducesResponseType(typeof(ConnectedSystemObjectTypeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SetObjectTypeStructuralCarrierAsync(
        int connectedSystemId,
        int objectTypeId,
        [FromBody] SetObjectTypeStructuralCarrierRequest request)
    {
        _logger.LogInformation("Setting the structural carrier for object type {ObjectTypeId} in Connected System {SystemId}", objectTypeId, connectedSystemId);

        var unauthorised = await RejectIfUnidentifiedAsync("structural carrier selection");
        if (unauthorised != null)
            return unauthorised;

        var objectType = await GetObjectTypeInConnectedSystemAsync(connectedSystemId, objectTypeId);
        if (objectType == null)
            return ObjectTypeNotFound(connectedSystemId, objectTypeId);

        var result = await _application.ConnectedSystems.SetStructuralCarrierObjectTypeAsync(
            objectTypeId, request.StructuralCarrierObjectTypeId);

        if (!result.Success)
            return BadRequest(ApiErrorResponse.BadRequest(result.ErrorMessage!));

        var updated = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        return Ok(ConnectedSystemObjectTypeDto.FromEntity(updated!));
    }

    /// <summary>
    /// Get the last auxiliary class discovery run
    /// </summary>
    /// <remarks>
    /// Discovery reads a Connected System's entries to find which auxiliary classes they actually carry. The run
    /// returned is the most recent one, whatever its outcome: a cancelled run keeps the partial results it did
    /// gather, because a class it observed is genuinely in use.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>The most recent discovery run and its results.</returns>
    /// <response code="200">The most recent discovery run.</response>
    /// <response code="404">Connected System not found, or no discovery run has been started for it.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/auxiliary-class-discovery", Name = "GetAuxiliaryClassDiscoveryRun")]
    [ProducesResponseType(typeof(AuxiliaryClassDiscoveryRunDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAuxiliaryClassDiscoveryRunAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested the latest auxiliary class discovery run for Connected System {SystemId}", connectedSystemId);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var run = await _application.ConnectedSystems.GetLatestAuxiliaryClassDiscoveryRunAsync(connectedSystemId);
        if (run == null)
            return NotFound(ApiErrorResponse.NotFound($"No auxiliary class discovery run has been started for Connected System {connectedSystemId}."));

        return Ok(AuxiliaryClassDiscoveryRunDto.FromEntity(run));
    }

    /// <summary>
    /// Start an auxiliary class discovery run
    /// </summary>
    /// <remarks>
    /// Reads the Connected System's entries to find which auxiliary classes they carry, and records the counts as
    /// suggestions against each Object Type. It changes no configuration: what an Object Type carries stays
    /// whatever an administrator has merged.
    ///
    /// A quick sample reads a fixed number of entries per Object Type. It is fast, and enough to find the classes
    /// a population uses consistently, but a directory returns entries in its own order, so it cannot prove a
    /// class unused. A full scan reads every entry in scope, requesting only class membership.
    ///
    /// One run at a time per Connected System, because a full scan reads every object and two would double the
    /// load on a directory that is probably still serving authentication.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The scope to read at, and the per-Object-Type sample size for a quick sample.</param>
    /// <returns>The queued task and the Activity carrying its progress.</returns>
    /// <response code="202">The discovery run was queued.</response>
    /// <response code="400">No scope was given, a quick sample had no sample size, or a run is already in progress.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/auxiliary-class-discovery", Name = "StartAuxiliaryClassDiscovery")]
    [ProducesResponseType(typeof(AuxiliaryClassDiscoveryStartedDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartAuxiliaryClassDiscoveryAsync(
        int connectedSystemId,
        [FromBody] StartAuxiliaryClassDiscoveryRequest request)
    {
        _logger.LogInformation("Starting auxiliary class discovery for Connected System {SystemId} at scope {Scope}", connectedSystemId, request.Scope);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for auxiliary class discovery");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var result = await _application.ConnectedSystems.StartAuxiliaryClassDiscoveryAsync(
            connectedSystemId, request.Scope, request.SampleSizePerObjectType, initiatedBy);

        if (!result.Success)
            return BadRequest(ApiErrorResponse.BadRequest(result.ErrorMessage!));

        return Accepted(new AuxiliaryClassDiscoveryStartedDto
        {
            WorkerTaskId = result.WorkerTaskId,
            ActivityId = result.ActivityId
        });
    }

    /// <summary>
    /// The Object Type, only when it belongs to the named Connected System. Null otherwise, so a caller cannot
    /// reach one Connected System's schema through another's route.
    /// </summary>
    private async Task<ConnectedSystemObjectType?> GetObjectTypeInConnectedSystemAsync(int connectedSystemId, int objectTypeId)
    {
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return null;

        var objectType = await _application.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        return objectType?.ConnectedSystemId == connectedSystemId ? objectType : null;
    }

    private IActionResult ObjectTypeNotFound(int connectedSystemId, int objectTypeId)
    {
        return NotFound(ApiErrorResponse.NotFound(
            $"Object type with ID {objectTypeId} not found in Connected System {connectedSystemId}."));
    }

    /// <summary>
    /// Refuses the request when neither a user nor an API key can be identified from it, matching how the other
    /// schema writes on this controller attribute a change.
    /// </summary>
    private async Task<IActionResult?> RejectIfUnidentifiedAsync(string operation)
    {
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy != null || IsApiKeyAuthenticated())
            return null;

        _logger.LogWarning("Could not identify user from JWT claims for {Operation}", operation);
        return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
    }

    /// <summary>
    /// Get a Connected System Object
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="id">The unique identifier (GUID) of the Connected System Object.</param>
    /// <returns>The Connected System Object details with capped MVA values and per-attribute summaries.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/{id:guid}", Name = "GetConnectedSystemObject")]
    [ProducesResponseType(typeof(ConnectedSystemObjectDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectAsync(int connectedSystemId, Guid id)
    {
        _logger.LogTrace("Requested object {ObjectId} for Connected System: {SystemId}", id, connectedSystemId);
        var result = await _application.ConnectedSystems.GetConnectedSystemObjectDetailAsync(
            connectedSystemId, id, CsoAttributeLoadStrategy.CappedMva);
        if (result == null)
            return NotFound(ApiErrorResponse.NotFound($"Object with ID {id} not found in Connected System {connectedSystemId}."));

        var dto = ConnectedSystemObjectDetailDto.FromDetailResult(result);
        if (await _application.ExchangeDelivery.GetRecipientStateAsync(id) is { } recipient)
            dto.ExchangeRecipient = ExchangeRecipientStateDto.FromModel(recipient);

        dto.ExportRuleRelationships = (await _application.ConnectedSystems.GetConnectedSystemObjectExportRuleRelationshipsAsync(id))
            .Select(ConnectedSystemObjectExportRuleRelationshipDto.FromModel)
            .ToList();

        return Ok(dto);
    }

    /// <summary>
    /// Preview what synchronising a Connected System Object would do
    /// </summary>
    /// <remarks>
    /// Nothing is changed: the preview evaluates the inbound chain (scope, join or projection, Attribute
    /// Flow) and the outbound decisions the resulting Metaverse Object state would produce, and returns
    /// what a real synchronisation would do without staging or persisting anything. Where the object would
    /// fall out of scope and disconnect, the preview also walks the destructive cascade: whether the
    /// Metaverse Object would be deleted or scheduled for deletion, and which downstream Connected System
    /// Objects would be deprovisioned.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="id">The unique identifier (GUID) of the Connected System Object.</param>
    /// <response code="200">The preview, including any blocking errors it surfaced.</response>
    /// <response code="404">No such Connected System Object.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/{id:guid}/sync-preview", Name = "GetConnectedSystemObjectSyncPreview")]
    [ProducesResponseType(typeof(SyncPreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectSyncPreviewAsync(int connectedSystemId, Guid id)
    {
        _logger.LogTrace("Requested Sync Preview for object {ObjectId} in Connected System: {SystemId}", id, connectedSystemId);
        var result = await _application.SyncPreview.PreviewSyncForCsoAsync(connectedSystemId, id);
        if (result.Errors.Any(e => e.Code == SyncPreviewMessageCode.ObjectNotFound))
            return NotFound(ApiErrorResponse.NotFound($"Object with ID {id} not found in Connected System {connectedSystemId}."));

        return Ok(SyncPreviewResponse.FromModel(result));
    }

    /// <summary>
    /// Get the password policy JIM discovered on a Connected System
    /// </summary>
    /// <remarks>
    /// What the system itself said it will accept, read during a previous connection. Nothing here opens a new
    /// connection or changes anything.
    ///
    /// Every field is nullable, and a null means JIM could not read that rule rather than that no such rule
    /// exists: a directory withholds what a caller may not see by omitting it rather than refusing. Check
    /// `hasAnyDiscoveredConstraint` before treating the figures as a description of what the system will accept.
    /// Where the directory has policies applying to only some accounts, the figures are a floor rather than a
    /// guarantee; `policyOverrideSignal` says which case this is. `discoveryOutcome` says why nothing was read
    /// when nothing was, and `furtherChecksApply` whether the directory applies checks JIM cannot see.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <response code="200">The discovered policy, or an empty one where nothing has been discovered.</response>
    /// <response code="404">No such Connected System.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/password-policy", Name = "GetConnectedSystemPasswordPolicy")]
    [ProducesResponseType(typeof(ConnectedSystemPasswordPolicyResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetConnectedSystemPasswordPolicyAsync(int connectedSystemId)
    {
        var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var policy = await _application.ConnectedSystems.GetPasswordPolicyAsync(connectedSystemId);

        // A system with nothing discovered is reported as such rather than as a 404: the system exists, and "we
        // could not read its policy" is a different answer from "there is no such system".
        return Ok(ConnectedSystemPasswordPolicyResponse.FromEntity(policy));
    }

    /// <summary>
    /// Get a Connected System's Password Synchronisation configuration
    /// </summary>
    /// <remarks>
    /// Reports the configuration, or JIM's defaults where none has been saved; `configured` says which of the
    /// two you are looking at, and `connectorSupportsPasswordSet` says whether one can be saved at all.
    ///
    /// Nothing here carries a password. Queued password changes are held encrypted in the Password
    /// Synchronisation queue and are never returned by any surface.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <response code="200">The configuration, or JIM's defaults where none has been saved.</response>
    /// <response code="404">No such Connected System.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/password-synchronisation", Name = "GetConnectedSystemPasswordSynchronisation")]
    [ProducesResponseType(typeof(ConnectedSystemPasswordSynchronisationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetConnectedSystemPasswordSynchronisationAsync(int connectedSystemId)
    {
        // The full graph rather than the Core one: naming the target Object Type means reading the system's
        // own Object Types, which Core deliberately does not load.
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var configuration = await _application.ConnectedSystems.GetPasswordSynchronisationAsync(connectedSystemId);

        // An unconfigured system is reported as such rather than as a 404: the system exists, and "Password
        // Synchronisation has not been set up here" is a different answer from "there is no such system".
        return Ok(ConnectedSystemPasswordSynchronisationResponse.FromEntity(connectedSystem, configuration));
    }

    /// <summary>
    /// Create or update a Connected System's Password Synchronisation configuration
    /// </summary>
    /// <remarks>
    /// Every field is optional; an omitted one leaves the stored value unchanged. Sending this against a system
    /// with no configuration creates one, in which case `targetObjectTypeId` is required.
    ///
    /// `enabled` is independent of whether a configuration exists, deliberately. A configured but disabled
    /// system keeps accumulating queued password changes rather than discarding them, and enabling it delivers
    /// what accumulated without further intervention. That is why there is no endpoint to remove a
    /// configuration: removing it would throw the queue away, whereas disabling it is reversible.
    ///
    /// Password Synchronisation can only be configured on a Connected System whose Connector can set passwords.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The settings to change.</param>
    /// <response code="200">The updated configuration.</response>
    /// <response code="400">The Connector cannot set passwords, or the settings cannot be satisfied.</response>
    /// <response code="404">No such Connected System.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/password-synchronisation", Name = "UpdateConnectedSystemPasswordSynchronisation")]
    [ProducesResponseType(typeof(ConnectedSystemPasswordSynchronisationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateConnectedSystemPasswordSynchronisationAsync(
        int connectedSystemId,
        [FromBody] UpdateConnectedSystemPasswordSynchronisationRequest request)
    {
        _logger.LogInformation("Updating the Password Synchronisation configuration of Connected System: {Id}", connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for a Password Synchronisation configuration update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var configuration = connectedSystem.PasswordSynchronisation ??=
            new ConnectedSystemPasswordSynchronisation { ConnectedSystemId = connectedSystem.Id };

        if (request.Enabled.HasValue)
            configuration.Enabled = request.Enabled.Value;

        if (request.TargetObjectTypeId.HasValue)
            configuration.TargetObjectTypeId = request.TargetObjectTypeId.Value;

        if (request.MaxRetries.HasValue)
            configuration.MaxRetries = request.MaxRetries.Value;

        if (request.RetryBackoffBase.HasValue)
            configuration.RetryBackoffBase = request.RetryBackoffBase.Value;


        // Assessed before it is stored, and by the same code the portal's Save is gated on, so the two surfaces
        // accept and refuse exactly the same settings. Every problem it catches would otherwise show up as
        // queued password changes nothing could ever deliver.
        var problems = configuration.Validate(connectedSystem);
        if (problems.Count > 0)
            return BadRequest(ApiErrorResponse.BadRequest(
                $"These Password Synchronisation settings cannot be used: {string.Join(" ", problems)}"));

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.UpdateConnectedSystemAsync(connectedSystem, apiKey, changeReason: request.ChangeReason);
            else
                await _application.ConnectedSystems.UpdateConnectedSystemAsync(connectedSystem, initiatedBy, changeReason: request.ChangeReason);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update the Password Synchronisation configuration: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        _logger.LogInformation("Updated the Password Synchronisation configuration of Connected System: {Id}", connectedSystemId);

        var updated = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        var stored = await _application.ConnectedSystems.GetPasswordSynchronisationAsync(connectedSystemId);
        return Ok(ConnectedSystemPasswordSynchronisationResponse.FromEntity(updated!, stored));
    }

    /// <summary>
    /// Generate a password that satisfies a Connected System's discovered policy
    /// </summary>
    /// <remarks>
    /// Produces a password and returns it. Nothing is set, staged or stored: the value exists in this response
    /// and nowhere else, and JIM cannot give it to you again.
    ///
    /// **This is the only endpoint in JIM whose response body carries a password**, and that is deliberate. What
    /// JIM never does is store a password, or return one nobody asked for; here the caller asked and is the only
    /// party that can use it, so withholding it would make the call pointless. The response is marked
    /// `no-store` so nothing between JIM and the caller keeps a copy.
    ///
    /// Pass the result to the set-password endpoint to apply it. The point of asking JIM rather than inventing
    /// one is that JIM knows what the target demands: `satisfiesDiscoveredPolicy` says whether the result was
    /// checked against a real policy, and is false where there is none to check against rather than where the
    /// password failed one.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <response code="200">The generated password, and what JIM can say about it.</response>
    /// <response code="404">No such Connected System.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/generate-password", Name = "GenerateConnectedSystemPassword")]
    [ProducesResponseType(typeof(GeneratedPasswordResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GenerateConnectedSystemPasswordAsync(int connectedSystemId)
    {
        // Logs that a password was generated and for which system, never anything about the value, including
        // its length.
        _logger.LogInformation("Generating a password against the discovered policy of Connected System {ConnectedSystemId}", connectedSystemId);

        var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var discoveredPolicy = await _application.ConnectedSystems.GetPasswordPolicyAsync(connectedSystemId);
        var generationPolicy = _application.PasswordGenerator.DeriveFrom(discoveredPolicy);

        var password = _application.PasswordGenerator.Generate(generationPolicy);
        var assessment = _application.PasswordGenerator.Assess(generationPolicy, discoveredPolicy);

        // The one response in JIM that must not be kept by anything on its way back to the caller.
        Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
        Response.Headers.Pragma = "no-cache";

        return Ok(GeneratedPasswordResponse.FromGenerated(password, assessment, discoveredPolicy?.HasAnyDiscoveredConstraint == true));
    }


    /// <summary>
    /// Generate one password that satisfies every named Connected System
    /// </summary>
    /// <remarks>
    /// The counterpart of the single-system generate, for setting one password across a person's accounts. JIM
    /// reconciles the systems' discovered policies into one set of rules and generates against that: the longest
    /// minimum length any of them demands, and only the character categories all of them count, since a category
    /// one system does not recognise cannot help satisfy another's complexity rule.
    ///
    /// This is the case that most needs JIM rather than the caller: an administrator would otherwise have to
    /// guess a password acceptable to the strictest of several systems whose policies they cannot see.
    ///
    /// Where no single password can satisfy them all, that is reported as a refusal rather than by handing back
    /// a password that would be accepted on the first account and refused on the second, after the first has
    /// already been changed. A system JIM could read nothing from is named in the response rather than passed
    /// over: the password is about to be set there and JIM cannot promise it will be accepted.
    ///
    /// As with the single-system generate, the response body carries the password, is marked `no-store`, and
    /// nothing about the value is written down or logged.
    /// </remarks>
    /// <param name="request">The Connected Systems the password has to work on.</param>
    /// <response code="200">The generated password, and what JIM can say about it.</response>
    /// <response code="400">No Connected Systems were named, or their policies cannot be reconciled.</response>
    /// <response code="404">One of the named Connected Systems does not exist.</response>
    [HttpPost("connected-systems/generate-password", Name = "GeneratePasswordForSystems")]
    [ProducesResponseType(typeof(GeneratedPasswordResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GeneratePasswordForSystemsAsync([FromBody] GeneratePasswordForSystemsRequest request)
    {
        if (request.ConnectedSystemIds.Count == 0)
            return BadRequest(ApiErrorResponse.BadRequest("At least one Connected System is required."));

        _logger.LogInformation("Generating a password against the reconciled policies of {Count} Connected Systems",
            request.ConnectedSystemIds.Count);

        var policies = new List<PasswordPolicyForSystem>();
        foreach (var connectedSystemId in request.ConnectedSystemIds.Distinct())
        {
            var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
            if (system == null)
                return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

            policies.Add(new PasswordPolicyForSystem
            {
                ConnectedSystemName = system.Name,
                Policy = await _application.ConnectedSystems.GetPasswordPolicyAsync(connectedSystemId)
            });
        }

        var reconciliation = _application.PasswordGenerator.Reconcile(policies);
        if (!reconciliation.IsUsable)
            return BadRequest(ApiErrorResponse.BadRequest(
                "No single password can satisfy every named Connected System: " + string.Join(" ", reconciliation.Conflicts)));

        var password = _application.PasswordGenerator.Generate(reconciliation.Policy);
        var assessment = _application.PasswordGenerator.Assess(reconciliation.Policy, targetPolicy: null);

        Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
        Response.Headers.Pragma = "no-cache";

        return Ok(GeneratedPasswordResponse.FromReconciled(password, assessment, reconciliation));
    }

    /// <summary>
    /// Set the password on a Connected System Object
    /// </summary>
    /// <remarks>
    /// The account-scoped form of Set Password: the same operation as `POST /metaverse/objects/{id}/password` with
    /// this one account named, for callers that hold the account rather than the person. The change is queued and
    /// the Password Delivery Service writes it within about a second, whatever the synchronisation engine is doing;
    /// by default the call waits up to 10 seconds and reports what the account did with the password. The response
    /// is the same per-target shape the Metaverse Object operation returns, with one target.
    ///
    /// The password is encrypted the moment it is received and held only until it is delivered; once the account
    /// has it, JIM's copy is gone. A copy the system refused is kept, still encrypted, so JIM can finish the job
    /// once the cause is dealt with, until the change expires or retention removes it. It is never logged, never
    /// returned, and never recorded on an Activity. A system that was unreachable is retried on its own clock; one
    /// that refused the password parks it, with its own words in the target's `message`, for a person to look at.
    ///
    /// The password is supplied by the caller. To have JIM produce one that satisfies what the Connected System
    /// itself demands, call the generate endpoint first and pass the result here.
    ///
    /// This sets the password on whichever account it is pointed at: an administrator who can call it can take
    /// over any account in this connector space, subject only to what the Connected System's own service
    /// account is permitted to do. The account is delivered to even where the system's Password Synchronisation
    /// is switched off; the caller named the account.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="csoId">The unique identifier (GUID) of the Connected System Object.</param>
    /// <param name="request">The password to set, how to apply it, and how long to wait for delivery.</param>
    /// <param name="waiter">Waits on the change's outcome when the request asks for it.</param>
    /// <response code="200">The change was recorded and, where a wait applied, the account has settled: the target's `state` says whether the password was set, is retrying, or was parked with the system's own reason.</response>
    /// <response code="202">A wait applied and ran out with the account still Queued or Delivering. The body carries what is known; delivery continues.</response>
    /// <response code="400">The password was empty, `wait` is outside 0 to 30, or the Connector cannot set passwords.</response>
    /// <response code="403">The transport is not one JIM will carry a password over.</response>
    /// <response code="404">No such Connected System, no such object within it, or the object is not joined to a Metaverse Object, so there is no Metaverse Object whose password this would be.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/connector-space/{csoId:guid}/password", Name = "SetConnectedSystemObjectPassword")]
    [RequireSecureTransport]
    [ProducesResponseType(typeof(SetMetaverseObjectPasswordResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SetMetaverseObjectPasswordResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetConnectedSystemObjectPasswordAsync(
        int connectedSystemId,
        Guid csoId,
        [FromBody] SetConnectedSystemObjectPasswordRequest request,
        [FromServices] IPasswordChangeOutcomeWaiter waiter)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(waiter);

        // Deliberately logs the object rather than anything about the password. There is nothing about a
        // password value that belongs in a log line, including its length.
        _logger.LogInformation("Setting the password on Connected System Object {CsoId} in Connected System {ConnectedSystemId}", csoId, connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for a Connected System Object password set");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        if (string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(ApiErrorResponse.BadRequest("A password is required."));

        if (request.Wait is < SetMetaverseObjectPasswordRequest.MinimumWaitSeconds or > SetMetaverseObjectPasswordRequest.MaximumWaitSeconds)
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                $"wait must be between {SetMetaverseObjectPasswordRequest.MinimumWaitSeconds} and {SetMetaverseObjectPasswordRequest.MaximumWaitSeconds} seconds."));
        }

        var connectedSystemObject = await _application.ConnectedSystems.GetConnectedSystemObjectAsync(connectedSystemId, csoId);
        if (connectedSystemObject == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System Object {csoId} was not found in Connected System {connectedSystemId}."));

        // A password belongs to a person. An account nobody is joined to has no person whose password this would
        // be, and no queue entry or history to record it under; the caller's move is to join it first.
        if (connectedSystemObject.MetaverseObjectId is not { } metaverseObjectId)
        {
            return NotFound(ApiErrorResponse.NotFound(
                $"Connected System Object {csoId} is not joined to a Metaverse Object, so there is no Metaverse Object whose password this would be. Join it to one first."));
        }

        var metaverseObject = await _application.Metaverse.GetMetaverseObjectAsync(metaverseObjectId);
        if (metaverseObject == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object {metaverseObjectId}, which Connected System Object {csoId} is joined to, was not found."));

        var displayName = metaverseObject.CachedDisplayName ?? metaverseObjectId.ToString();
        var apiKey = await GetCurrentApiKeyAsync();

        PasswordQueueResult result;
        try
        {
            result = await _application.PasswordSynchronisation.SetPasswordAsync(new SetPasswordRequest
            {
                MetaverseObjectId = metaverseObjectId,
                DisplayName = displayName,
                Password = request.Password,
                Targets = [csoId],
                // Requiring a change at next sign-in is the right default for a password somebody else chose.
                ExpiryBehaviour = request.ExpiryBehaviour ?? PasswordExpiryBehaviour.RequireChangeAtNextSignIn,
                EnableAccount = request.EnableAccount,
                InitiatedBy = apiKey == null ? initiatedBy : null,
                InitiatedByApiKey = apiKey
            }, HttpContext.RequestAborted);
        }
        catch (ArgumentException ex)
        {
            // The one thing left for the core to refuse here is a Connector that cannot set passwords; the account
            // and its person were established above.
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        // A named account waits by default (decision D6): the caller is resetting a password and wants to know
        // whether it took. Zero returns on enqueue with the states read once, so the shape is the same either way.
        var wait = TimeSpan.FromSeconds(request.Wait ?? SetMetaverseObjectPasswordRequest.DefaultWaitSecondsForNamedAccounts);
        var outcomes = wait > TimeSpan.Zero
            ? await waiter.WaitForOutcomesAsync(result.ActivityId, wait, HttpContext.RequestAborted)
            : await _application.PasswordSynchronisation.GetChangeOutcomesAsync(result.ActivityId);

        var response = SetMetaverseObjectPasswordResponse.FromResult(result, outcomes);
        return wait > TimeSpan.Zero && !response.Settled
            ? Accepted(response)
            : Ok(response);
    }

    /// <summary>
    /// List the change history for a Connected System Object
    /// </summary>
    /// <remarks>
    /// Returns a paginated list of change records for the specified Connected System Object,
    /// ordered by change time descending (most recent first). Each row carries the initiator
    /// and Run Profile context, plus the per-attribute value changes.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="csoId">The unique identifier (GUID) of the Connected System Object.</param>
    /// <param name="pagination">Pagination parameters (page, pageSize). Page size is clamped to [1, 100].</param>
    /// <returns>A paginated list of change-history records.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/{csoId:guid}/change-history", Name = "GetConnectedSystemObjectChangeHistory")]
    [ProducesResponseType(typeof(PaginatedResponse<CsoChangeHistoryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectChangeHistoryAsync(int connectedSystemId, Guid csoId, [FromQuery] PaginationRequest pagination)
    {
        _logger.LogTrace("Requested change history for CSO {CsoId} in Connected System {SystemId}", csoId, connectedSystemId);

        // Verify the CSO exists in this Connected System so a missing id returns 404 rather than an empty page.
        var cso = await _application.ConnectedSystems.GetConnectedSystemObjectAsync(connectedSystemId, csoId);
        if (cso == null)
            return NotFound(ApiErrorResponse.NotFound($"Object with ID {csoId} not found in Connected System {connectedSystemId}."));

        var (items, totalCount) = await _application.ConnectedSystems.GetCsoChangeHistoryAsync(csoId, pagination.Page, pagination.PageSize);
        ApiDateValues.CanonicaliseDates(items);
        return Ok(PaginatedResponse<CsoChangeHistoryDto>.Create(items, totalCount, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// List the causal timeline for a Connected System Object
    /// </summary>
    /// <remarks>
    /// Returns every Run Profile Execution Item about the object, newest first, each with its nearest recorded cause:
    /// the same list the Causality Explorer shows for it. Works for a deleted object too, through the records its
    /// deletion left. Each row's <c>id</c> is the execution item's, so its full causes and consequences are one call
    /// away on the Activities endpoints.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="csoId">The unique identifier (GUID) of the Connected System Object.</param>
    /// <param name="pagination">Pagination parameters (page, pageSize). Page size is clamped to [1, 100].</param>
    /// <returns>A page of the object's causal timeline, with the object it describes.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/{csoId:guid}/causal-timeline", Name = "GetConnectedSystemObjectCausalTimeline")]
    [ProducesResponseType(typeof(CausalTimelineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectCausalTimelineAsync(int connectedSystemId, Guid csoId, [FromQuery] PaginationRequest pagination)
    {
        _logger.LogTrace("Requested causal timeline for CSO {CsoId} in Connected System {SystemId}", csoId, connectedSystemId);

        var timeline = await _application.Activities.GetCausalTimelineAsync(
            new CausalTimelineSubject(CausalTimelineSubjectKind.ConnectedSystemObject, csoId), pagination.Page, pagination.PageSize);

        // The header covers the object live and deleted alike, so it is what decides whether the object exists; checking
        // its Connected System keeps the route honest, as change history's does.
        if (timeline.Header == null || timeline.Header.ConnectedSystemId != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Object with ID {csoId} not found in Connected System {connectedSystemId}."));

        return Ok(CausalTimelineDto.FromModel(timeline));
    }

    /// <summary>
    /// List Attribute Values for a Connected System Object
    /// </summary>
    /// <remarks>
    /// Use this endpoint to retrieve large multi-valued Attribute data (e.g. group members)
    /// with server-side search and pagination. The CSO detail endpoint caps MVA values;
    /// use this endpoint to page through all values.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="csoId">The unique identifier (GUID) of the Connected System Object.</param>
    /// <param name="attributeName">The Attribute name to retrieve values for.</param>
    /// <param name="page">Page number (1-based). Default: 1.</param>
    /// <param name="pageSize">Number of values per page (1-100). Default: 50.</param>
    /// <param name="search">Optional search text to filter values.</param>
    /// <returns>A paginated set of Attribute Values with total count.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/{csoId:guid}/attributes/{attributeName}/values", Name = "GetAttributeValuesPaged")]
    [ProducesResponseType(typeof(PaginatedResponse<ConnectedSystemObjectAttributeValueDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetAttributeValuesPagedAsync(
        int connectedSystemId,
        Guid csoId,
        string attributeName,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 50;
        if (pageSize > 100) pageSize = 100;

        var result = await _application.ConnectedSystems.GetAttributeValuesPagedAsync(
            csoId, attributeName, page, pageSize, search);

        return Ok(new PaginatedResponse<ConnectedSystemObjectAttributeValueDto>
        {
            Items = result.Results.Select(ConnectedSystemObjectAttributeValueDto.FromEntity),
            TotalCount = result.TotalResults,
            Page = result.CurrentPage,
            PageSize = result.PageSize
        });
    }

    /// <summary>
    /// List the unresolved references on a Connected System Object
    /// </summary>
    /// <remarks>
    /// Returns the object's reference values that could not be linked to another Connected System Object, a page at a
    /// time, each with its likely cause, where the fix lies (JIM's configuration or the Connected System), and the next
    /// step in words. Likely causes are judged against the Connected System's current Container Scope, so they describe
    /// the object as it stands now: widening the scope changes the answer the next time it is asked. Values are ordered
    /// by attribute name, then value.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="csoId">The unique identifier (GUID) of the Connected System Object.</param>
    /// <param name="pagination">Pagination parameters (page, pageSize). Page size is clamped to [1, 100].</param>
    /// <param name="search">Optional case-insensitive search over the value and the attribute name.</param>
    /// <returns>A paginated list of unresolved references with their likely causes.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/{csoId:guid}/unresolved-references", Name = "GetConnectedSystemObjectUnresolvedReferences")]
    [ProducesResponseType(typeof(PaginatedResponse<ConnectedSystemObjectUnresolvedReference>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectUnresolvedReferencesAsync(
        int connectedSystemId,
        Guid csoId,
        [FromQuery] PaginationRequest pagination,
        [FromQuery] string? search = null)
    {
        _logger.LogTrace("Requested unresolved references for CSO {CsoId} in Connected System {SystemId}", csoId, connectedSystemId);

        var context = await _application.ConnectedSystems.GetUnresolvedReferenceContextAsync(connectedSystemId, csoId);
        if (context == null)
            return NotFound(ApiErrorResponse.NotFound($"Object with ID {csoId} not found in Connected System {connectedSystemId}."));

        var window = await _application.ConnectedSystems.GetUnresolvedReferencesRangeAsync(
            context, (pagination.Page - 1) * pagination.PageSize, pagination.PageSize, search, includeTotalCount: true);

        // The total was asked for, so it is always present; paging cannot work without it.
        var totalCount = window.TotalResults ?? throw new InvalidOperationException(
            "The unresolved reference read asked for the total match count and did not receive one.");
        return Ok(PaginatedResponse<ConnectedSystemObjectUnresolvedReference>.Create(window.Results, totalCount, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// Get a summary of the unresolved references on a Connected System Object
    /// </summary>
    /// <remarks>
    /// Returns how many of the object's reference values are unresolved, how they split by likely cause, every distinct
    /// next step with how many values it addresses (most first), and the one change to JIM's configuration that would
    /// address the most of them (null where every cause lies in the Connected System). Judged against the Connected
    /// System's current Container Scope.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="csoId">The unique identifier (GUID) of the Connected System Object.</param>
    /// <returns>The summary of the object's unresolved references.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/{csoId:guid}/unresolved-references/summary", Name = "GetConnectedSystemObjectUnresolvedReferenceSummary")]
    [ProducesResponseType(typeof(ConnectedSystemObjectUnresolvedReferenceSummary), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectUnresolvedReferenceSummaryAsync(int connectedSystemId, Guid csoId)
    {
        _logger.LogTrace("Requested unresolved reference summary for CSO {CsoId} in Connected System {SystemId}", csoId, connectedSystemId);

        var context = await _application.ConnectedSystems.GetUnresolvedReferenceContextAsync(connectedSystemId, csoId);
        if (context == null)
            return NotFound(ApiErrorResponse.NotFound($"Object with ID {csoId} not found in Connected System {connectedSystemId}."));

        return Ok(await _application.ConnectedSystems.GetUnresolvedReferenceSummaryAsync(context));
    }

    /// <summary>
    /// Get a summary of a Connected System's unresolved references
    /// </summary>
    /// <remarks>
    /// Returns how many reference values across the Connected System's Connector Space are unresolved and on how many
    /// Connected System Objects, how they split by likely cause, every distinct next step with how many values and
    /// objects it addresses (most values first), and the one change to JIM's configuration that would address the most
    /// of them (null where every cause lies in the Connected System). Judged against the Connected System's current
    /// Container Scope. This is what the portal shows as "Where they point" on the filtered Connector Space; to list the
    /// objects themselves, filter the Connector Space with hasUnresolvedReferences=true.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>The summary of the Connected System's unresolved references.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/unresolved-references/summary", Name = "GetConnectedSystemUnresolvedReferenceSummary")]
    [ProducesResponseType(typeof(ConnectedSystemUnresolvedReferenceSummary), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemUnresolvedReferenceSummaryAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested unresolved reference summary for Connected System {SystemId}", connectedSystemId);

        var summary = await _application.ConnectedSystems.GetConnectedSystemUnresolvedReferenceSummaryAsync(connectedSystemId);
        if (summary == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        return Ok(summary);
    }

    /// <summary>
    /// Get a deletion preview for a Connected System
    /// </summary>
    /// <remarks>
    /// Call this before deleting a Connected System to understand the impact. The preview includes counts of Connected System Objects, Synchronisation Rules, Metaverse Objects, and Pending Exports that will be affected.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>A preview showing counts of affected objects and any warnings.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/deletion-preview", Name = "GetConnectedSystemDeletionPreview")]
    [ProducesResponseType(typeof(ConnectedSystemDeletionPreview), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemDeletionPreviewAsync(int connectedSystemId)
    {
        _logger.LogInformation("Deletion preview requested for Connected System: {Id}", connectedSystemId);

        var preview = await _application.ConnectedSystems.GetDeletionPreviewAsync(connectedSystemId);
        if (preview == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        return Ok(preview);
    }

    /// <summary>
    /// Get the unresolved reference count for a Connected System
    /// </summary>
    /// <remarks>
    /// An unresolved reference occurs when a reference Attribute (e.g. group 'member') contains a value that could not be matched to another Connected System Object during the last import run. A non-zero count indicates data integrity issues that should be investigated.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>The count of unresolved reference Attribute Values.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/unresolved-references/count", Name = "GetUnresolvedReferenceCount")]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetUnresolvedReferenceCountAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested unresolved reference count for Connected System: {ConnectedSystemId}", connectedSystemId);
        var count = await _application.ConnectedSystems.GetUnresolvedReferenceCountAsync(connectedSystemId);
        return Ok(count);
    }

    /// <summary>
    /// Get the connector space object count for a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">Optional Object Type ID to filter by.</param>
    /// <param name="partitionId">Optional Partition ID to filter by.</param>
    /// <returns>The count of matching Connected System Objects.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space/count", Name = "GetConnectorSpaceCount")]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectorSpaceCountAsync(
        int connectedSystemId,
        [FromQuery] int? objectTypeId = null,
        [FromQuery] int? partitionId = null)
    {
        _logger.LogDebug("Getting connector space count for Connected System {ConnectedSystemId} (TypeId: {TypeId}, PartitionId: {PartitionId})",
            connectedSystemId, objectTypeId, partitionId);
        var count = await _application.ConnectedSystems.GetConnectedSystemObjectCountAsync(
            connectedSystemId, objectTypeId, partitionId);
        return Ok(count);
    }

    /// <summary>
    /// List Connected System Objects
    /// </summary>
    /// <remarks>
    /// Returns lightweight header objects. Use the detail endpoint to retrieve full Attribute values for a specific Connected System Object.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="page">Page number (1-based). Default: 1.</param>
    /// <param name="pageSize">Number of items per page (1-100). Default: 50.</param>
    /// <param name="search">Optional search text to filter by display name or external ID.</param>
    /// <param name="sortBy">Optional property name to sort by.</param>
    /// <param name="sortDescending">Whether to sort descending. Default: true.</param>
    /// <param name="status">Optional Connected System Object status values to filter by. Repeat the parameter for multiple values.</param>
    /// <param name="objectTypeId">Optional Object Type IDs to filter by. Repeat the parameter for multiple values.</param>
    /// <param name="joinType">Optional join type values to filter by. Repeat the parameter for multiple values.</param>
    /// <param name="hasUnresolvedReferences">Optional filter: true for only the objects holding a reference value that
    /// could not be resolved to a Connected System Object, false for only those holding none. Each header's
    /// unresolvedReferenceCount says how many it holds, whether or not this is given.</param>
    /// <returns>A paginated set of Connected System Object headers.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/connector-space", Name = "GetConnectedSystemObjects")]
    [ProducesResponseType(typeof(PaginatedResponse<ConnectedSystemObjectHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemObjectsAsync(
        int connectedSystemId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] bool sortDescending = true,
        [FromQuery] List<ConnectedSystemObjectStatus>? status = null,
        [FromQuery] List<int>? objectTypeId = null,
        [FromQuery] List<ConnectedSystemObjectJoinType>? joinType = null,
        [FromQuery] bool? hasUnresolvedReferences = null)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 50;
        if (pageSize > 100) pageSize = 100;

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var result = await _application.ConnectedSystems.GetConnectedSystemObjectHeadersAsync(
            connectedSystemId, page, pageSize, search, sortBy, sortDescending, status, objectTypeId, joinType, hasUnresolvedReferences);

        return Ok(PaginatedResponse<ConnectedSystemObjectHeader>.Create(
            result.Results, result.TotalResults, result.CurrentPage, result.PageSize));
    }

    #region Pending Exports

    /// <summary>
    /// List Pending Exports for a Connected System
    /// </summary>
    /// <remarks>
    /// Returns lightweight header objects. Use the detail endpoint to retrieve full Attribute change data for a specific Pending Export.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="page">Page number (1-based). Default: 1.</param>
    /// <param name="pageSize">Number of items per page (1-100). Default: 50.</param>
    /// <param name="search">Optional search text to filter by target object, source MVO, or error message.</param>
    /// <param name="failing">When true, returns only the Pending Exports whose last attempt failed. Each is attempted again at every export run; its failingSince says since when it has been failing.</param>
    /// <param name="changeType">Optional: return only the Pending Exports that make this kind of change.</param>
    /// <param name="status">Optional: return only the Pending Exports with this status. A failing Pending Export is Pending; use failing to find those.</param>
    /// <returns>A paginated set of Pending Export headers.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/pending-exports", Name = "GetPendingExports")]
    [ProducesResponseType(typeof(PaginatedResponse<PendingExportHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingExportsAsync(
        int connectedSystemId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] bool failing = false,
        [FromQuery] PendingExportChangeType? changeType = null,
        [FromQuery] PendingExportStatus? status = null)
    {
        if (status == PendingExportStatus.Incomplete)
            return BadRequest(ApiErrorResponse.BadRequest(IncompleteStatusFilterRefusal));

        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 50;
        if (pageSize > 100) pageSize = 100;

        var result = await _application.ConnectedSystems.GetPendingExportHeadersAsync(
            connectedSystemId, page, pageSize,
            statusFilters: status.HasValue ? [status.Value] : null,
            searchQuery: search,
            failingOnly: failing,
            changeTypeFilters: changeType.HasValue ? [changeType.Value] : null);

        return Ok(new PaginatedResponse<PendingExportHeader>
        {
            Items = result.Results,
            TotalCount = result.TotalResults,
            Page = result.CurrentPage,
            PageSize = result.PageSize
        });
    }

    /// <summary>
    /// Why a list or count of Pending Exports filtered by Incomplete is refused (#2919): a Pending Export is Incomplete
    /// only while JIM is still writing it, and no list or count includes one, so the answer could only ever be none.
    /// </summary>
    private const string IncompleteStatusFilterRefusal =
        "Incomplete is not a status Pending Exports can be listed or counted by: a Pending Export is Incomplete only while JIM is still writing it, and is not listed until it is whole.";

    /// <summary>
    /// Get the Pending Export count for a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="changeType">Optional change type to filter by (Create = 0, Update = 1, Delete = 2).</param>
    /// <param name="status">Optional status to filter by (Pending = 0, ExportNotConfirmed = 1, Executing = 2, Exported = 4, Parked = 5).</param>
    /// <param name="failing">When true, counts only the Pending Exports whose last attempt failed.</param>
    /// <returns>The count of matching Pending Export objects.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/pending-exports/count", Name = "GetPendingExportsCount")]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingExportsCountAsync(
        int connectedSystemId,
        [FromQuery] PendingExportChangeType? changeType = null,
        [FromQuery] PendingExportStatus? status = null,
        [FromQuery] bool failing = false)
    {
        if (status == PendingExportStatus.Incomplete)
            return BadRequest(ApiErrorResponse.BadRequest(IncompleteStatusFilterRefusal));

        _logger.LogDebug("Getting Pending Exports count for Connected System {ConnectedSystemId} (ChangeType: {ChangeType}, Status: {Status}, Failing: {Failing})",
            connectedSystemId, changeType, status, failing);
        var count = await _application.ConnectedSystems.GetPendingExportsFilteredCountAsync(
            connectedSystemId, changeType, status, failing);
        return Ok(count);
    }

    /// <summary>
    /// Get a Pending Export
    /// </summary>
    /// <remarks>
    /// Multi-valued Attribute changes are capped at 10 per Attribute. Use the <c>attributeChangeSummaries</c> array to identify truncated Attributes, then call the paged Attribute changes endpoint to retrieve all values.
    /// </remarks>
    /// <param name="pendingExportId">The unique identifier (GUID) of the Pending Export.</param>
    /// <returns>The Pending Export details with capped Attribute changes and per-attribute summaries.</returns>
    [HttpGet("pending-exports/{pendingExportId:guid}", Name = "GetPendingExport")]
    [ProducesResponseType(typeof(PendingExportDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingExportAsync(Guid pendingExportId)
    {
        _logger.LogTrace("Requested Pending Export: {PendingExportId}", pendingExportId);
        var result = await _application.ConnectedSystems.GetPendingExportDetailAsync(pendingExportId);
        if (result == null)
            return NotFound(ApiErrorResponse.NotFound($"Pending Export with ID {pendingExportId} not found."));

        return Ok(PendingExportDetailDto.FromDetailResult(result));
    }

    /// <summary>
    /// List the runs that queued a Pending Export
    /// </summary>
    /// <remarks>
    /// Returns the synchronisation runs that staged the Pending Export, newest first, each as the execution item that
    /// staged it with its nearest recorded cause: why the change is waiting to be exported. Runs whose records history
    /// retention has since removed are counted in <c>notRetainedCount</c> rather than listed.
    /// </remarks>
    /// <param name="pendingExportId">The unique identifier (GUID) of the Pending Export.</param>
    /// <returns>The runs that queued the Pending Export.</returns>
    [HttpGet("pending-exports/{pendingExportId:guid}/queued-by", Name = "GetPendingExportQueuedBy")]
    [ProducesResponseType(typeof(CausalQueuedByDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingExportQueuedByAsync(Guid pendingExportId)
    {
        _logger.LogTrace("Requested queueing runs for Pending Export: {PendingExportId}", pendingExportId);
        var queuedBy = await _application.Activities.GetPendingExportQueuedByAsync(pendingExportId);
        if (queuedBy == null)
            return NotFound(ApiErrorResponse.NotFound($"Pending Export with ID {pendingExportId} not found."));

        return Ok(CausalQueuedByDto.FromModel(queuedBy));
    }

    /// <summary>
    /// List Attribute Value changes for a Pending Export
    /// </summary>
    /// <remarks>
    /// Use this endpoint to page through large multi-valued Attribute changes (e.g. group member additions). The Pending Export detail endpoint caps multi-valued Attribute changes; use this endpoint to retrieve all values for a specific Attribute.
    /// </remarks>
    /// <param name="pendingExportId">The unique identifier (GUID) of the Pending Export.</param>
    /// <param name="attributeName">The Attribute name to retrieve changes for.</param>
    /// <param name="page">Page number (1-based). Default: 1.</param>
    /// <param name="pageSize">Number of changes per page (1-100). Default: 50.</param>
    /// <param name="search">Optional search text to filter changes by value.</param>
    /// <returns>A paginated set of Attribute Value changes with total count.</returns>
    [HttpGet("pending-exports/{pendingExportId:guid}/attribute-changes/{attributeName}/values", Name = "GetPendingExportAttributeChangesPaged")]
    [ProducesResponseType(typeof(PaginatedResponse<PendingExportAttributeValueChangeDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPendingExportAttributeChangesPagedAsync(
        Guid pendingExportId,
        string attributeName,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 50;
        if (pageSize > 100) pageSize = 100;

        var result = await _application.ConnectedSystems.GetPendingExportAttributeChangesPagedAsync(
            pendingExportId, attributeName, page, pageSize, search);

        return Ok(new PaginatedResponse<PendingExportAttributeValueChangeDto>
        {
            Items = result.Results.Select(PendingExportAttributeValueChangeDto.FromEntity),
            TotalCount = result.TotalResults,
            Page = result.CurrentPage,
            PageSize = result.PageSize
        });
    }

    #endregion

    #region Partitions and Containers
    /// <summary>
    /// List Partitions for a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>A list of Partitions with their Containers.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/partitions", Name = "GetConnectedSystemPartitions")]
    [ProducesResponseType(typeof(IEnumerable<ConnectedSystemPartitionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemPartitionsAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested partitions for Connected System: {Id}", connectedSystemId);

        // Core retrieval — partitions are then fetched separately with their own include chain.
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var partitions = await _application.ConnectedSystems.GetConnectedSystemPartitionsAsync(connectedSystem);
        var watermarks = await GetPartitionDeltaImportWatermarksAsync(connectedSystem);
        var dtos = partitions.Select(p => ConnectedSystemPartitionDto.FromEntity(p, watermarks?.GetValueOrDefault(p.Id)));
        return Ok(dtos);
    }

    /// <summary>
    /// Each Partition's current Delta Import watermark, by Partition id (#2715), or null when the Connected System's
    /// Connector keeps none per Partition.
    /// </summary>
    private async Task<Dictionary<int, DescribedPartitionWatermark>?> GetPartitionDeltaImportWatermarksAsync(ConnectedSystem connectedSystem) =>
        (await _application.ConnectedSystems.GetDescribedPartitionWatermarksAsync(connectedSystem))?.ToDictionary(watermark => watermark.PartitionId);

    /// <summary>
    /// Update a Partition
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="partitionId">The unique identifier of the Partition.</param>
    /// <param name="request">The update request with new values.</param>
    /// <returns>The updated Partition details.</returns>
    /// <response code="200">Partition updated successfully.</response>
    /// <response code="404">Connected System or Partition not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/partitions/{partitionId:int}", Name = "UpdateConnectedSystemPartition")]
    [ProducesResponseType(typeof(ConnectedSystemPartitionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateConnectedSystemPartitionAsync(int connectedSystemId, int partitionId, [FromBody] UpdateConnectedSystemPartitionRequest request)
    {
        _logger.LogInformation("Updating partition {PartitionId} for Connected System {SystemId}", partitionId, connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for partition update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — we only need existence, not the full graph)
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the partition with change tracking since we modify and save it
        var partition = await _application.ConnectedSystems.GetConnectedSystemPartitionAsync(partitionId, withChangeTracking: true);
        if (partition == null || partition.ConnectedSystem?.Id != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Partition with ID {partitionId} not found in Connected System {connectedSystemId}."));

        // Apply updates
        if (request.Selected.HasValue)
            partition.Selected = request.Selected.Value;

        // Partition selection is configuration; the server records the change with an Activity and a versioned snapshot.
        var apiKey = await GetCurrentApiKeyAsync();
        if (apiKey != null)
            await _application.ConnectedSystems.UpdateConnectedSystemPartitionAsync(partition, connectedSystemId, apiKey);
        else
            await _application.ConnectedSystems.UpdateConnectedSystemPartitionAsync(partition, connectedSystemId, initiatedBy);

        // Reload to get full entity with relationships, and the watermark as the save left it: deselection removes it.
        var updated = await _application.ConnectedSystems.GetConnectedSystemPartitionAsync(partitionId);
        var watermarks = await GetPartitionDeltaImportWatermarksAsync(connectedSystem);
        return Ok(ConnectedSystemPartitionDto.FromEntity(updated!, watermarks?.GetValueOrDefault(partitionId)));
    }

    /// <summary>
    /// Update a Container
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="containerId">The unique identifier of the Container.</param>
    /// <param name="request">The update request with new values.</param>
    /// <returns>The updated Container details.</returns>
    /// <response code="200">Container updated successfully.</response>
    /// <response code="400">The request would leave the Container both selected and excluded.</response>
    /// <response code="404">Connected System or Container not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/containers/{containerId:int}", Name = "UpdateConnectedSystemContainer")]
    [ProducesResponseType(typeof(ConnectedSystemContainerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateConnectedSystemContainerAsync(int connectedSystemId, int containerId, [FromBody] UpdateConnectedSystemContainerRequest request)
    {
        _logger.LogInformation("Updating container {ContainerId} for Connected System {SystemId}", containerId, connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for container update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — we only need existence, not the full graph)
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the container
        var container = await _application.ConnectedSystems.GetConnectedSystemContainerAsync(containerId);
        if (container == null)
            return NotFound(ApiErrorResponse.NotFound($"Container with ID {containerId} not found."));

        // Verify container belongs to the Connected System (via partition, directly, or through parent container chain)
        var belongsToSystem = ContainerBelongsToConnectedSystem(container, connectedSystemId);
        if (!belongsToSystem)
            return NotFound(ApiErrorResponse.NotFound($"Container with ID {containerId} not found in Connected System {connectedSystemId}."));

        // A Container states one thing about itself, and "manage this" and "do not manage this" cannot both be it.
        // The portal keeps the two apart by construction, so this is the only surface that can ask for both, and it
        // refuses rather than picking one: guessing which half the caller meant is how a branch ends up imported
        // that an administrator excluded. Evaluated against the state the request would leave behind, because a
        // request naming one half against a stored other is just as contradictory as one naming both.
        var wouldBeSelected = request.Selected ?? container.Selected;
        var wouldBeExcluded = request.Excluded ?? container.Excluded;
        if (wouldBeSelected && wouldBeExcluded)
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Container with ID {containerId} cannot be both selected and excluded. Send Selected as false in the same request to replace the selection with an exclusion, or Excluded as false to replace the exclusion with a selection."));
        }

        // Apply updates
        if (request.Selected.HasValue)
            container.Selected = request.Selected.Value;

        if (request.Excluded.HasValue)
            container.Excluded = request.Excluded.Value;

        if (request.Scope.HasValue)
            container.Scope = request.Scope.Value;

        // Container selection is configuration; the server records the change with an Activity and a versioned snapshot.
        var apiKey = await GetCurrentApiKeyAsync();
        if (apiKey != null)
            await _application.ConnectedSystems.UpdateConnectedSystemContainerAsync(container, connectedSystemId, apiKey);
        else
            await _application.ConnectedSystems.UpdateConnectedSystemContainerAsync(container, connectedSystemId, initiatedBy);

        // Reload to get full entity with relationships
        var updated = await _application.ConnectedSystems.GetConnectedSystemContainerAsync(containerId);
        return Ok(ConnectedSystemContainerDto.FromEntity(updated!));
    }

    /// <summary>
    /// Read a Connected System's Container Scope as text (Advanced Mode)
    /// </summary>
    /// <remarks>
    /// One statement per line, in hierarchy order: <c>include</c> or <c>exclude</c>, an optional <c>one-level</c>,
    /// then the Container's path. This is the canonical form, so text read here and sent straight back to
    /// <c>PUT connected-systems/{id}/container-scope-text</c> leaves the scope exactly as it was.
    ///
    /// A Connected System with nothing selected returns empty text rather than nothing at all.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <response code="200">The Container Scope, as text.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/container-scope-text", Name = "GetConnectedSystemContainerScopeText")]
    [ProducesResponseType(typeof(ConnectedSystemContainerScopeTextDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemContainerScopeTextAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested Container Scope text for Connected System: {Id}", connectedSystemId);

        var text = await _application.ConnectedSystems.GetContainerScopeTextAsync(connectedSystemId);
        if (text == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        return Ok(new ConnectedSystemContainerScopeTextDto { Text = text });
    }

    /// <summary>
    /// State a Connected System's Container Scope as text (Advanced Mode)
    /// </summary>
    /// <remarks>
    /// Replaces the whole of Container Scope with what the text states, which is what makes it usable on a
    /// hierarchy too large to click through: a Container the text does not name states nothing, so empty text
    /// clears every selection and exclusion. Partition selection is left alone, except that naming a Container
    /// selects the partition holding it.
    ///
    /// Applied all-or-nothing, because a scope applied halfway takes objects out of import scope without anyone
    /// asking for it. A path naming no Container, a Container named twice, and a statement an ancestor already
    /// makes are each refused with the line that caused them, and nothing is changed. The response reports the
    /// canonical text now in force.
    ///
    /// The change is recorded as one Activity and one versioned configuration snapshot, exactly as saving the tree
    /// in the portal is. Preview what it would cost first with
    /// <c>POST connected-systems/{id}/scope-selection/preview</c>.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The Container Scope to apply.</param>
    /// <response code="200">The Container Scope was applied. The response carries the canonical text.</response>
    /// <response code="400">The text could not be applied. Nothing was changed.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/container-scope-text", Name = "UpdateConnectedSystemContainerScopeText")]
    [ProducesResponseType(typeof(ConnectedSystemContainerScopeTextDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateConnectedSystemContainerScopeTextAsync(int connectedSystemId,
        [FromBody] UpdateConnectedSystemContainerScopeTextRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        _logger.LogInformation("Applying Container Scope text to Connected System {Id}", connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Container Scope text update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.ConnectedSystems.ApplyContainerScopeTextAsync(connectedSystemId, request.Text, apiKey)
            : await _application.ConnectedSystems.ApplyContainerScopeTextAsync(connectedSystemId, request.Text, initiatedBy);

        if (result == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        if (!result.Applied)
        {
            // Every problem at once, each tied to its line: an administrator correcting a scope of any size one
            // round trip at a time is how a half-corrected text gets saved.
            var detail = string.Join(" ", result.Errors.Select(e => $"line {e.LineNumber}: {e.Message}"));
            return BadRequest(ApiErrorResponse.BadRequest(
                $"The Container Scope text could not be applied, so nothing was changed. {detail}"));
        }

        return Ok(new ConnectedSystemContainerScopeTextDto { Text = result.Text });
    }

    /// <summary>
    /// Preview a change to a Connected System's partition and container selection
    /// </summary>
    /// <remarks>
    /// Answers what a proposed selection would do, without making it (#827/#1251): which Connected System Objects
    /// would leave import scope, which of those are joined and would disconnect from their Metaverse Object, which
    /// would come back into scope, and which Metaverse Objects would become eligible for automatic deletion once
    /// the disconnections land.
    ///
    /// This matters because a deselection is silently destructive. The objects beneath a deselected container stop
    /// being searched, so the next Full Import does not return them, so they are marked obsolete, and the following
    /// synchronisation disconnects them and recalls whatever they contributed to the Metaverse.
    ///
    /// Send the whole selection, not one flag: what a deselection costs depends on the rest of the selection, since
    /// an object leaves scope only when nothing else still covers it. Omitted lists preview the stored selection.
    /// Apply the previewed change through <c>PUT connected-systems/{id}/partitions/{partitionId}</c> and
    /// <c>PUT connected-systems/{id}/containers/{containerId}</c>.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with
    /// <c>DELETE /previews/{activityId}</c>.
    ///
    /// A selection that leaves nothing manageable comes back with a validation finding and is still evaluated; that
    /// is the answer the caller asked for, not a reason to refuse the request.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The proposed selection.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="400">A named partition or container does not belong to this Connected System.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/scope-selection/preview", Name = "StartConnectedSystemScopeSelectionPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartConnectedSystemScopeSelectionPreviewAsync(int connectedSystemId,
        [FromBody] StartConnectedSystemScopeSelectionPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var currentSelection = ConnectedSystemScopeSelectionProposal.FromCurrentSelection(connectedSystem);

        // An omitted list means "leave this half of the selection as it stands", for all three: a caller changing
        // only the containers has not asked to lift every exclusion, and reading silence that way would preview
        // objects flooding back into scope. An explicitly empty list is a different statement and is honoured.
        var proposal = new ConnectedSystemScopeSelectionProposal(
            request.SelectedPartitionIds ?? currentSelection.SelectedPartitionIds,
            request.SelectedContainerIds ?? currentSelection.SelectedContainerIds,
            request.ExcludedContainerIds ?? currentSelection.ExcludedContainerIds);

        // An id naming nothing in this hierarchy is different in kind from a selection the preview disagrees with:
        // there is no coherent proposal to evaluate, and silently ignoring it would produce a confident answer to a
        // question the caller did not ask. Everything the selection could be *unwise* about is a validation finding.
        var unknownIds = UnknownScopeSelectionIds(connectedSystem, proposal);
        if (unknownIds != null)
            return BadRequest(unknownIds);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.ConnectedSystem,
            TargetId = connectedSystem.Id,
            TargetName = connectedSystem.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started partition and container selection preview {ActivityId} for Connected System {Id}",
            result.ActivityId, connectedSystem.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Preview deleting a Connected System
    /// </summary>
    /// <remarks>
    /// Answers what deleting the Connected System with <b>Deprovision through synchronisation</b> would do, without
    /// doing it (#134): which Metaverse attribute values would be cleared because no other system contributes them,
    /// which would be taken over by another contributor (with the same value or a different one), which values an
    /// Object Type with recall switched off would keep, which Metaverse Objects would become eligible for deletion,
    /// and what every other Connected System would be sent as a result: corrective updates, and removal of the objects
    /// a recalled value takes out of an export rule's scope. The evaluation is the deprovisioning itself, run read-only,
    /// so it cannot disagree with what the deletion then does.
    ///
    /// <b>Delete immediately and keep contributed data</b> is not previewed separately: it clears none of these values
    /// and sends no exports, and its only per-object consequence is deletion eligibility for objects whose last
    /// connector is this system.
    ///
    /// Evaluation is asynchronous. This returns as soon as the request has been validated, with the Activity id to
    /// poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with <c>DELETE /previews/{activityId}</c>.
    /// Pass the Activity id as <c>previewActivityId</c> when deleting the system, so the deletion's Activity records
    /// what the deletion was expected to do.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">Optional: how much drill-down detail to keep.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/deletion/preview", Name = "StartConnectedSystemDeletionPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartConnectedSystemDeletionPreviewAsync(int connectedSystemId,
        [FromBody] StartConnectedSystemDeletionPreviewRequest? request)
    {
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.ConnectedSystemDeletion,
            TargetId = connectedSystem.Id,
            TargetName = connectedSystem.Name,
            ProposedConfiguration = new ConnectedSystemDeletionProposal(),
            DeltaPersistence = request?.DeltaPersistence ?? ConfigurationChangePreviewDeltaPersistence.Capped,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started deletion impact preview {ActivityId} for Connected System {Id}",
            result.ActivityId, connectedSystem.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Preview a Full Synchronisation of a Connected System
    /// </summary>
    /// <remarks>
    /// Answers what a Full Synchronisation of the Connected System would do, without running it (#1530): every change
    /// it would make to Metaverse Objects, every update, provisioning and deprovisioning it would stage for the other
    /// Connected Systems, the corrections it would make where an export rule enforces state, and how many objects
    /// would not change at all. The evaluation is the synchronisation itself, run read-only over every object in the
    /// order the run meets them, so it cannot disagree with what the run then does. Ask for one after changing
    /// configuration, before running the Full Synchronisation that applies it.
    ///
    /// Every object is evaluated unless <c>maxObjects</c> caps it; a capped preview warns that its counts describe
    /// only the objects it evaluated. The start response's <c>estimatedDuration</c> says how long the evaluation is
    /// expected to take.
    ///
    /// Evaluation is asynchronous. This returns as soon as the request has been validated, with the Activity id to
    /// poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with <c>DELETE /previews/{activityId}</c>.
    /// Pass the Activity id as <c>previewActivityId</c> when executing the Full Synchronisation Run Profile, so the
    /// run's Activity records which preview informed it.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">Optional: a cap on the objects evaluated, and how much drill-down detail to keep.</param>
    /// <response code="202">The preview was started, or its proposal was blocked; check <c>isBlocked</c>. Poll the returned Activity id for results.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/full-synchronisation/preview", Name = "StartConnectedSystemFullSynchronisationPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartConnectedSystemFullSynchronisationPreviewAsync(int connectedSystemId,
        [FromBody] StartConnectedSystemFullSynchronisationPreviewRequest? request)
    {
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.ConnectedSystemFullSynchronisation,
            TargetId = connectedSystem.Id,
            TargetName = connectedSystem.Name,
            ProposedConfiguration = new ConnectedSystemFullSynchronisationProposal(request?.MaxObjects),
            DeltaPersistence = request?.DeltaPersistence ?? ConfigurationChangePreviewDeltaPersistence.Capped,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started Full Synchronisation preview {ActivityId} for Connected System {Id}",
            result.ActivityId, connectedSystem.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Preview a change to a Connected System's schema selection
    /// </summary>
    /// <remarks>
    /// Answers what a proposed schema selection would do, without making it (#827 gap G6, #1475): which Connected
    /// System Objects a deselected Object Type takes out of management, which Metaverse Objects that would leave
    /// eligible for deletion, which attributes would stop being refreshed and on how many objects, and which
    /// Metaverse Objects would have this system's contributed values withdrawn, or kept, when their obsolete objects
    /// are next synchronised.
    ///
    /// Deselecting an Object Type is a cascade that happens later, not on save: the next Full Import obsoletes the
    /// objects already imported from it, and the following synchronisation disconnects the joined ones (#1474).
    /// Deselecting one an enabled Synchronisation Rule still manages is reported as Blocking, because saving it is
    /// refused. The other two levers have no visible effect at all: JIM stops reading an attribute, or changes what
    /// obsoletion withdraws, and everything downstream carries on over data that has stopped moving.
    ///
    /// Every omission means "leave this as it stands". An Object Type the request does not name is left alone, and
    /// a field it does not set keeps that Type's stored value, so a request changing one attribute cannot
    /// accidentally propose deselecting a whole Type.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with
    /// <c>DELETE /previews/{activityId}</c>.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The proposed schema selection.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="400">A named Object Type or attribute does not belong to this Connected System.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/schema-selection/preview", Name = "StartConnectedSystemSchemaPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartConnectedSystemSchemaPreviewAsync(int connectedSystemId,
        [FromBody] StartConnectedSystemSchemaPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var objectTypes = await _application.ConnectedSystems.GetObjectTypesAsync(connectedSystemId) ?? [];
        var stored = ConnectedSystemSchemaProposal.FromCurrentConfiguration(objectTypes);

        // An id naming nothing in this schema is different in kind from a selection the preview disagrees with:
        // there is no coherent proposal to evaluate, and silently ignoring it would produce a confident answer to
        // a question the caller did not ask.
        var unknown = UnknownSchemaSelectionIds(objectTypes, request);
        if (unknown != null)
            return BadRequest(unknown);

        var proposal = MergeSchemaProposal(stored, request);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.ConnectedSystemSchema,
            TargetId = connectedSystem.Id,
            TargetName = connectedSystem.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started schema selection preview {ActivityId} for Connected System {Id}",
            result.ActivityId, connectedSystem.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// The whole proposed schema, built by laying the request's overrides over the stored selection. Every
    /// omission keeps the stored value, at both levels: an Object Type the request does not name is carried
    /// through untouched, and a field it does not set on a Type it does name keeps that Type's setting.
    /// </summary>
    /// <remarks>
    /// Merging here rather than in the adapter is what lets a caller change one flag. The type defaults are the
    /// destructive answers (an omitted <c>selected</c> read as false deselects an Object Type; an omitted
    /// attribute list read as empty deselects every attribute), so silence has to reach the stored value before
    /// anything compares the two.
    /// </remarks>
    private static ConnectedSystemSchemaProposal MergeSchemaProposal(ConnectedSystemSchemaProposal stored,
        StartConnectedSystemSchemaPreviewRequest request)
    {
        var requested = (request.ObjectTypes ?? [])
            .GroupBy(objectType => objectType.ObjectTypeId)
            .ToDictionary(group => group.Key, group => group.Last());

        return new ConnectedSystemSchemaProposal(stored.ObjectTypes
            .Select(storedType => requested.TryGetValue(storedType.ObjectTypeId, out var proposed)
                ? storedType with
                {
                    Selected = proposed.Selected ?? storedType.Selected,
                    RemoveContributedAttributesOnObsoletion = proposed.RemoveContributedAttributesOnObsoletion
                                                              ?? storedType.RemoveContributedAttributesOnObsoletion,
                    SelectedAttributeIds = proposed.SelectedAttributeIds ?? storedType.SelectedAttributeIds
                }
                : storedType)
            .ToList());
    }

    /// <summary>
    /// The error response for a proposal naming an Object Type or attribute this Connected System does not have,
    /// or null when every id in the proposal resolves.
    /// </summary>
    private static ApiErrorResponse? UnknownSchemaSelectionIds(
        IReadOnlyCollection<ConnectedSystemObjectType> objectTypes, StartConnectedSystemSchemaPreviewRequest request)
    {
        foreach (var proposed in request.ObjectTypes ?? [])
        {
            var storedType = objectTypes.FirstOrDefault(objectType => objectType.Id == proposed.ObjectTypeId);
            if (storedType == null)
                return ApiErrorResponse.BadRequest(
                    $"Object Type {proposed.ObjectTypeId} does not belong to this Connected System.");

            if (proposed.SelectedAttributeIds == null)
                continue;

            var knownAttributeIds = storedType.Attributes.Select(attribute => attribute.Id).ToHashSet();
            var unknown = proposed.SelectedAttributeIds.Where(id => !knownAttributeIds.Contains(id)).ToList();
            if (unknown.Count > 0)
                return ApiErrorResponse.BadRequest(
                    $"Attribute(s) {string.Join(", ", unknown.Order())} do not belong to Object Type " +
                    $"{storedType.Name} on this Connected System.");
        }

        return null;
    }

    /// <summary>
    /// The error response for a proposal naming a partition or container this Connected System does not have, or
    /// stating that one Container is both managed and carved out, or null when the proposal is coherent.
    /// </summary>
    private static ApiErrorResponse? UnknownScopeSelectionIds(
        ConnectedSystem connectedSystem, ConnectedSystemScopeSelectionProposal proposal)
    {
        var partitions = connectedSystem.Partitions ?? [];
        var knownPartitionIds = partitions.Select(p => p.Id).ToHashSet();
        var knownContainerIds = partitions
            .Where(p => p.Containers != null)
            .SelectMany(p => FlattenContainerIds(p.Containers!))
            .ToHashSet();

        var unknownPartitions = proposal.SelectedPartitionIds.Where(id => !knownPartitionIds.Contains(id)).ToList();
        if (unknownPartitions.Count > 0)
        {
            return ApiErrorResponse.BadRequest(
                $"Partition ID(s) {string.Join(", ", unknownPartitions)} do not belong to Connected System {connectedSystem.Id}.");
        }

        var proposedExclusions = proposal.ExcludedContainerIds ?? [];
        var unknownContainers = proposal.SelectedContainerIds
            .Concat(proposedExclusions)
            .Where(id => !knownContainerIds.Contains(id))
            .Distinct()
            .ToList();

        if (unknownContainers.Count > 0)
        {
            return ApiErrorResponse.BadRequest(
                $"Container ID(s) {string.Join(", ", unknownContainers)} do not belong to Connected System {connectedSystem.Id}.");
        }

        // A Container is managed or carved out, never both (#1255). The write endpoints refuse the contradiction
        // rather than resolving it, and a preview has even less business picking a winner: it would go on to state
        // a confident object count for a configuration that could not be saved.
        var contradictory = proposedExclusions.Intersect(proposal.SelectedContainerIds).ToList();
        if (contradictory.Count > 0)
        {
            return ApiErrorResponse.BadRequest(
                $"Container ID(s) {string.Join(", ", contradictory)} are named as both selected and excluded. " +
                "A Container states one or the other, so name it in one list only.");
        }

        return null;
    }

    private static IEnumerable<int> FlattenContainerIds(IEnumerable<ConnectedSystemContainer> containers)
    {
        foreach (var container in containers)
        {
            yield return container.Id;

            foreach (var childId in FlattenContainerIds(container.ChildContainers))
                yield return childId;
        }
    }
    #endregion

    #region Capabilities

    /// <summary>
    /// Get a Connected System's detected capabilities
    /// </summary>
    /// <remarks>
    /// Returns the human-readable facts the Connector has detected about the target system, e.g. an LDAP
    /// directory's type, vendor, DNS host name, and paging support. These are discovered from the target
    /// during a previous connection and persisted by JIM; nothing here triggers a new connection. The list is
    /// empty when the Connector does not detect any capabilities, or when no data has been detected yet
    /// (for example, before the first successful connection).
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>An ordered list of detected capability facts.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/capabilities", Name = "GetConnectedSystemCapabilities")]
    [ProducesResponseType(typeof(IEnumerable<ConnectorCapabilityDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemCapabilitiesAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested detected capabilities for Connected System: {Id}", connectedSystemId);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Null means the Connector does not support capability detection; the API flattens that to an empty
        // list (the distinction only matters to the portal, which hides the card entirely).
        var capabilities = await _application.ConnectedSystems.GetConnectedSystemDetectedCapabilitiesAsync(connectedSystemId) ?? [];
        var dtos = capabilities.Select(ConnectorCapabilityDto.FromEntity);
        return Ok(dtos);
    }

    #endregion

    #region Catalogue

    /// <summary>
    /// List the tables and views a Connected System's source contains
    /// </summary>
    /// <remarks>
    /// Reads the source's own catalogue with the Connected System's saved settings, so a script, or an
    /// administrator writing the SQL Connector's Object Types document, can see what there is to choose from.
    /// Purely informational: nothing is written to JIM or to the source.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose source to read.</param>
    /// <returns>One entry per table and view the configured account can see: tables first, then views.</returns>
    /// <response code="200">The tables and views.</response>
    /// <response code="400">The Connector cannot describe what its source contains, or the Connected System's settings are not complete enough to connect.</response>
    /// <response code="404">No Connected System with that identifier exists.</response>
    /// <response code="502">JIM could not read the catalogue, e.g. the database was unreachable or refused the credentials.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/catalogue", Name = "GetConnectedSystemCatalogue")]
    [ProducesResponseType(typeof(IEnumerable<ConnectedSystemCatalogueObjectDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> GetConnectedSystemCatalogueAsync(int connectedSystemId)
    {
        _logger.LogTrace("Reading the catalogue for Connected System: {Id}", connectedSystemId);

        return await ReadCatalogueAsync(connectedSystemId, async () =>
        {
            var objects = await _application.ConnectedSystems.GetCatalogueObjectsAsync(connectedSystemId, cancellationToken: HttpContext?.RequestAborted ?? default);
            return Ok(objects.Select(ConnectedSystemCatalogueObjectDto.FromModel));
        });
    }

    /// <summary>
    /// Describe one table or view in a Connected System's source
    /// </summary>
    /// <remarks>
    /// Returns the object's columns, its primary key in key order, and the foreign keys it declares (one entry per
    /// constraint, a composite key's columns paired in order). A name is matched ignoring case, as schema discovery
    /// matches it. Views declare no keys. Purely informational.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose source to read.</param>
    /// <param name="schema">The schema the table or view is in. Leave it out to find the object by name alone, which is refused where the name is in more than one schema.</param>
    /// <param name="name">The table or view.</param>
    /// <response code="200">The table or view's columns and keys.</response>
    /// <response code="400">No name was given, the name is in more than one schema and none was given, the Connector cannot describe what its source contains, or the settings are not complete enough to connect.</response>
    /// <response code="404">No Connected System with that identifier exists, or the configured account cannot see a table or view of that name.</response>
    /// <response code="502">JIM could not read the catalogue, e.g. the database was unreachable or refused the credentials.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/catalogue/object", Name = "GetConnectedSystemCatalogueObject")]
    [ProducesResponseType(typeof(ConnectedSystemCatalogueObjectDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> GetConnectedSystemCatalogueObjectAsync(int connectedSystemId, [FromQuery] string? schema, [FromQuery] string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(ApiErrorResponse.BadRequest("Name the table or view to describe."));

        _logger.LogTrace("Describing {Name} in the catalogue for Connected System: {Id}", LogSanitiser.Sanitise(name), connectedSystemId);

        return await ReadCatalogueAsync(connectedSystemId, async () =>
        {
            var detail = await _application.ConnectedSystems.GetCatalogueObjectAsync(connectedSystemId, schema, name, cancellationToken: HttpContext?.RequestAborted ?? default);
            if (detail == null)
            {
                var qualified = string.IsNullOrWhiteSpace(schema) ? name : $"{schema}.{name}";
                return NotFound(ApiErrorResponse.NotFound($"The database account cannot see a table or view called '{qualified}'. Check the name, the schema, and the permissions granted to the account JIM connects as."));
            }

            return Ok(ConnectedSystemCatalogueObjectDetailDto.FromModel(detail));
        });
    }

    /// <summary>
    /// Describe the columns a query would return
    /// </summary>
    /// <remarks>
    /// Learns a SELECT statement's result columns from the source without reading a row, as schema discovery does
    /// for an Object Type read from a 'select'. The statement is held to the same rule: a single SELECT or WITH
    /// statement, with no terminating semicolon. Purely informational.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose source to ask.</param>
    /// <param name="request">The statement.</param>
    /// <response code="200">The statement's columns.</response>
    /// <response code="400">No statement was given, it is not a single query, the source would not accept it, the Connector cannot describe what its source contains, or the settings are not complete enough to connect.</response>
    /// <response code="404">No Connected System with that identifier exists.</response>
    /// <response code="502">JIM could not reach the source, e.g. the database was unreachable or refused the credentials.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/catalogue/statement", Name = "DescribeConnectedSystemCatalogueStatement")]
    [ProducesResponseType(typeof(ConnectedSystemCatalogueObjectDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> DescribeConnectedSystemCatalogueStatementAsync(int connectedSystemId, [FromBody] DescribeCatalogueStatementRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Statement))
            return BadRequest(ApiErrorResponse.BadRequest("Supply the statement to describe."));

        _logger.LogTrace("Describing a statement for Connected System: {Id}", connectedSystemId);

        return await ReadCatalogueAsync(connectedSystemId, async () =>
        {
            var detail = await _application.ConnectedSystems.DescribeCatalogueStatementAsync(connectedSystemId, request.Statement, cancellationToken: HttpContext?.RequestAborted ?? default);
            return Ok(ConnectedSystemCatalogueObjectDetailDto.FromModel(detail));
        });
    }

    /// <summary>
    /// The checks and failure mapping every catalogue read shares: an unknown Connected System is a 404, a
    /// Connector with no catalogue and settings the administrator has not finished are a 400, a request the
    /// Connector refuses (an ambiguous name, a statement it will not run) is a 400, and anything else is the
    /// source failing, a 502.
    /// </summary>
    private async Task<IActionResult> ReadCatalogueAsync(int connectedSystemId, Func<Task<IActionResult>> read)
    {
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        if (await _application.ConnectedSystems.GetCatalogueDeclarationAsync(connectedSystemId) == null)
            return BadRequest(ApiErrorResponse.BadRequest(
                $"The '{connectedSystem.ConnectorDefinition.Name}' connector cannot describe what its source contains."));

        try
        {
            return await read();
        }
        catch (InvalidSettingValuesException ex)
        {
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        // Fallback dispatcher: any failure reading the source (unreachable, refused credentials, a malformed
        // response) becomes a 502 rather than the generic 500, and the cancellation exclusion keeps an aborted
        // request propagating rather than being reported as a catalogue failure.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to read the catalogue for Connected System {Id}: {Message}",
                connectedSystemId, LogSanitiser.Sanitise(ex.Message));
            return StatusCode(StatusCodes.Status502BadGateway,
                ApiErrorResponse.BadGateway($"JIM could not read what the source contains: {ex.Message}"));
        }
    }

    #endregion

    #region Directory Servers

    /// <summary>
    /// Discover the directory servers in a Connected System's directory
    /// </summary>
    /// <remarks>
    /// Lists the servers in the Connected System's directory, using its currently saved connectivity settings, so
    /// a value can be chosen for a setting its Connector fills from discovery. A Connector can discover servers for
    /// more than one setting: name the setting with <c>setting</c>, or leave it out for the first. For the LDAP
    /// Connector the first is Preferred Domain Controller, whose servers are the domain controllers in an Active
    /// Directory or Samba AD forest, with the Active Directory Site each belongs to. Purely informational: this never
    /// writes to any setting; only an administrator's own subsequent update of the Connected System does that.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose directory to discover servers in.</param>
    /// <param name="setting">The name of the setting to discover servers for; the Connector's first when left out.</param>
    /// <returns>The discovered directory servers, each naming the setting (by id and name) its host name is a value for.</returns>
    /// <response code="200">The directory servers discovered.</response>
    /// <response code="400">The Connector does not support directory server discovery, does not discover servers for the setting named, or does not support it for this directory (the LDAP Connector discovers only in Active Directory and Samba AD).</response>
    /// <response code="404">No Connected System with that identifier exists.</response>
    /// <response code="502">JIM could not discover directory servers, e.g. the directory was unreachable or refused the credentials.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/directory-servers", Name = "GetConnectedSystemDirectoryServers")]
    [ProducesResponseType(typeof(IEnumerable<ConnectedSystemDirectoryServerDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> GetConnectedSystemDirectoryServersAsync(int connectedSystemId, [FromQuery] string? setting = null)
    {
        _logger.LogTrace("Discovering directory servers for Connected System: {Id}", connectedSystemId);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var discoveries = await _application.ConnectedSystems.GetDirectoryServerDiscoveriesAsync(connectedSystemId);
        if (discoveries.Count == 0)
            return BadRequest(ApiErrorResponse.BadRequest(
                $"The '{connectedSystem.ConnectorDefinition.Name}' connector does not support directory server discovery."));

        var discovery = setting == null ? discoveries[0] : discoveries.FirstOrDefault(d => d.TargetSettingName == setting);
        if (discovery == null)
            return BadRequest(ApiErrorResponse.BadRequest(
                $"The '{connectedSystem.ConnectorDefinition.Name}' connector cannot discover servers for the setting '{setting}'. It can for: {string.Join(", ", discoveries.Select(d => d.TargetSettingName))}."));

        // Each server names the setting it is a value for, by id as well as name, so a caller can set it without
        // knowing which Connector it is talking to (Set-JIMConnectedSystem keys settings by id).
        var targetSettingId = connectedSystem.SettingValues
            .FirstOrDefault(sv => sv.Setting.Name == discovery.TargetSettingName)?.Setting.Id;

        try
        {
            // The forest the discovery names is for the portal's wording; the API returns the servers alone.
            var discovered = await _application.ConnectedSystems.GetConnectedSystemDirectoryServersAsync(connectedSystemId, discovery.TargetSettingName);
            return Ok(discovered.Servers.Select(s => ConnectedSystemDirectoryServerDto.FromModel(s, discovery.TargetSettingName, targetSettingId)));
        }
        catch (NotSupportedException ex)
        {
            // The capability check above passed (the Connector implements IConnectorDirectoryServers), but the
            // Connector itself has refused: e.g. the LDAP Connector only discovers domain controllers for
            // AD-family directories, and the connected directory turned out not to be one.
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        // Fallback dispatcher: any connectivity failure (unreachable directory, refused credentials, a malformed
        // response) becomes a 502 rather than the generic 500 the global exception handler would otherwise
        // return, and the cancellation exclusion keeps a genuinely aborted request propagating rather than
        // being reported as a discovery failure.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to discover directory servers for Connected System {Id}: {Message}",
                connectedSystemId, LogSanitiser.Sanitise(ex.Message));
            return StatusCode(StatusCodes.Status502BadGateway,
                ApiErrorResponse.BadRequest($"JIM could not discover directory servers: {ex.Message}"));
        }
    }

    #endregion

    /// <summary>
    /// Create a Connected System
    /// </summary>
    /// <remarks>
    /// The connector's default settings are applied automatically. Use the Update endpoint to configure settings after creation.
    /// </remarks>
    /// <param name="request">The Connected System creation request.</param>
    /// <returns>The created Connected System details.</returns>
    /// <response code="201">Connected System created successfully.</response>
    /// <response code="400">Invalid request or Connector Definition not found.</response>
    /// <response code="409">There is already a Connected System with that name. Names are compared ignoring case and leading or trailing spaces.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems", Name = "CreateConnectedSystem")]
    [ProducesResponseType(typeof(ConnectedSystemDetailDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateConnectedSystemAsync([FromBody] CreateConnectedSystemRequest request)
    {
        _logger.LogInformation("Creating Connected System: {Name} with connector {ConnectorId}", LogSanitiser.Sanitise(request.Name), request.ConnectorDefinitionId);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Connected System creation");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        if (IsApiKeyAuthenticated())
        {
            _logger.LogInformation("Connected System creation initiated via API key: {ApiKeyName}", LogSanitiser.Sanitise(GetApiKeyName()));
        }

        // Validate the connector definition exists
        var connectorDefinition = await _application.ConnectedSystems.GetConnectorDefinitionAsync(request.ConnectorDefinitionId);
        if (connectorDefinition == null)
            return BadRequest(ApiErrorResponse.BadRequest($"Connector definition with ID {request.ConnectorDefinitionId} not found."));

        // Create the Connected System using the FK ID (not the nav property) to avoid
        // EF Core graph traversal inserting the untracked ConnectorDefinition as a new entity.
        var connectedSystem = new ConnectedSystem
        {
            Name = request.Name,
            Description = request.Description,
            ConnectorDefinitionId = request.ConnectorDefinitionId
        };

        try
        {
            // Get the current API key for Activity attribution if authenticated via API key
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateConnectedSystemAsync(connectedSystem, apiKey, changeReason: request.ChangeReason);
            else
                await _application.ConnectedSystems.CreateConnectedSystemAsync(connectedSystem, initiatedBy, changeReason: request.ChangeReason);

            _logger.LogInformation("Created Connected System: {Id} ({Name})", connectedSystem.Id, LogSanitiser.Sanitise(connectedSystem.Name));

            // Retrieve the created system to get all populated fields
            var created = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystem.Id);
            return CreatedAtRoute("GetConnectedSystem", new { connectedSystemId = connectedSystem.Id }, ConnectedSystemDetailDto.FromEntity(created!));
        }
        catch (Exception ex) when (ex is NameConflictException or NameNotUniqueException)
        {
            _logger.LogWarning("Refused to create Connected System: {Message}", LogSanitiser.Sanitise(ex.Message));
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create Connected System: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Update a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System to update.</param>
    /// <param name="request">The update request with new values.</param>
    /// <returns>The updated Connected System details, with any warnings its settings raised.</returns>
    /// <remarks>
    /// A request that writes settings has them checked before anything is saved: a setting the Connector refuses fails
    /// the request with per-setting errors, and one it only warns about saves, the warning coming back in
    /// <c>settingWarnings</c>.
    /// </remarks>
    /// <response code="200">Connected System updated successfully.</response>
    /// <response code="400">Invalid request.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="409">Another Connected System already has the new name. Names are compared ignoring case and leading or trailing spaces, so changing only a name's case is allowed.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}", Name = "UpdateConnectedSystem")]
    [ProducesResponseType(typeof(ConnectedSystemSaveResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateConnectedSystemAsync(int connectedSystemId, [FromBody] UpdateConnectedSystemRequest request)
    {
        _logger.LogInformation("Updating Connected System: {Id}", connectedSystemId);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Connected System update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Get the existing Connected System with change tracking since we modify and save it
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Apply updates
        if (!string.IsNullOrEmpty(request.Name))
            connectedSystem.Name = request.Name;

        if (request.Description != null)
            connectedSystem.Description = request.Description;

        if (request.MaxExportParallelism.HasValue)
            connectedSystem.MaxExportParallelism = request.MaxExportParallelism.Value;

        if (request.InitialPasswordTimeToLive.HasValue)
            connectedSystem.InitialPasswordTimeToLive = request.InitialPasswordTimeToLive.Value;

        if (request.RequireSecureTransport.HasValue)
            connectedSystem.RequireSecureTransport = request.RequireSecureTransport.Value;

        if (request.UnresolvedReferenceHandling.HasValue)
            connectedSystem.UnresolvedReferenceHandling = request.UnresolvedReferenceHandling.Value;

        // what checking the settings found; only a request that writes settings has them checked
        IList<ConnectorSettingValueValidationResult> settingFindings = [];

        // Update setting values if provided
        if (request.SettingValues != null)
        {
            // A setting whose feature is behind a flag that is off is refused outright, before anything is applied, so an
            // In Development feature cannot be reached by script any more than from the portal (#2021).
            foreach (var settingId in request.SettingValues.Keys)
            {
                var setting = connectedSystem.SettingValues.FirstOrDefault(sv => sv.Setting?.Id == settingId)?.Setting;
                if (setting != null && !await _application.ConnectedSystems.IsSettingAvailableAsync(setting))
                    return BadRequest(ApiErrorResponse.BadRequest($"The setting '{setting.Name}' is not available."));
            }

            foreach (var (settingId, update) in request.SettingValues)
            {
                var settingValue = connectedSystem.SettingValues.FirstOrDefault(sv => sv.Setting?.Id == settingId);
                if (settingValue != null)
                {
                    if (update.StringValue != null)
                    {
                        // For encrypted settings (like Password), encrypt and store in StringEncryptedValue. The
                        // application layer also encrypts any credential it is handed in clear, on validation and on
                        // save, whichever surface saved it (#2680); encrypting here as well is harmless, since an
                        // already-encrypted value is never encrypted again.
                        if (settingValue.Setting?.Type == ConnectedSystemSettingType.StringEncrypted)
                            settingValue.StringEncryptedValue = _credentialProtection.Protect(update.StringValue);
                        else
                            settingValue.StringValue = update.StringValue;
                    }
                    if (update.IntValue.HasValue)
                        settingValue.IntValue = update.IntValue.Value;
                    if (update.CheckboxValue.HasValue)
                        settingValue.CheckboxValue = update.CheckboxValue.Value;
                }
            }

            // the caller is writing settings, so validate before persisting and reject with structured per-setting
            // errors if invalid, mirroring the web form (which also blocks saving an invalid configuration). updates
            // that do not touch settings are not gated on pre-existing setting validity.
            settingFindings = await _application.ConnectedSystems.ValidateConnectedSystemSettingsAsync(connectedSystem, HttpContext?.RequestAborted ?? default);
            var invalidResults = settingFindings.Where(r => !r.IsValid).ToList();
            if (invalidResults.Count > 0)
            {
                _logger.LogInformation("Rejected settings update for Connected System {Id}: {Count} validation error(s)", connectedSystem.Id, invalidResults.Count);
                return BadRequest(ApiErrorResponse.ValidationError(
                    "One or more Connected System settings are invalid.",
                    BuildSettingValidationErrors(invalidResults)));
            }
        }

        try
        {
            // Get the current API key for Activity attribution if authenticated via API key
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.UpdateConnectedSystemAsync(connectedSystem, apiKey, changeReason: request.ChangeReason);
            else
                await _application.ConnectedSystems.UpdateConnectedSystemAsync(connectedSystem, initiatedBy, changeReason: request.ChangeReason);

            _logger.LogInformation("Updated Connected System: {Id} ({Name})", connectedSystem.Id, LogSanitiser.Sanitise(connectedSystem.Name));

            // Retrieve the updated system
            var updated = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
            return Ok(ConnectedSystemSaveResponse.FromSave(updated!, settingFindings));
        }
        catch (Exception ex) when (ex is NameConflictException or NameNotUniqueException)
        {
            _logger.LogWarning("Refused to rename Connected System {Id}: {Message}", connectedSystemId, LogSanitiser.Sanitise(ex.Message));
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update Connected System: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Groups Connected System setting validation failures into the API's field-keyed validation error shape.
    /// Failures tied to a specific setting are keyed by that setting's name; group-level failures (which have no
    /// single owning setting) are collected under the generic "settings" key.
    /// </summary>
    private static Dictionary<string, string[]> BuildSettingValidationErrors(IEnumerable<ConnectorSettingValueValidationResult> invalidResults)
    {
        var errors = new Dictionary<string, List<string>>();
        foreach (var result in invalidResults)
        {
            var key = result.SettingValue?.Setting?.Name ?? "settings";
            var message = result.ErrorMessage ?? "Invalid setting value.";
            if (!errors.TryGetValue(key, out var messages))
            {
                messages = new List<string>();
                errors[key] = messages;
            }
            messages.Add(message);
        }
        return errors.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());
    }

    /// <summary>
    /// Import schema from a Connected System
    /// </summary>
    /// <remarks>
    /// Connects to the external system and retrieves its Object Types and Attributes. This is required before creating Synchronisation Rules. Existing schema configuration will be replaced; Synchronisation Rules referencing removed Object Types or Attributes will need to be updated.
    /// When the import changes how the Connected System classifies a selected Object Type (its class kind, or inheritance involving another selected Object Type), the ImportSchema Activity completes with a warning naming each change: it can change which Object Type existing entries resolve to at the next import. Preview first to see such changes before they are applied.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">Optional. Set <c>disableDependents</c> to apply the refresh with its dependents disabled (#1485).</param>
    /// <returns>The updated Connected System with imported schema.</returns>
    /// <response code="200">Schema imported successfully. When dependents were disabled or removed,
    /// <c>dependentDerivedFlows</c> names any Attribute Flow deriving a Metaverse attribute that doing so left with a
    /// missing input.</response>
    /// <response code="400">Schema import failed (e.g., connection error, invalid settings).</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="409">With <c>removeDependents</c>, refused before anything changed because a Scoping Criterion
    /// or an Expression reads an attribute the Connected System no longer reports; the message names each one.
    /// Change them first, or apply with <c>disableDependents</c>, which keeps the attributes.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/import-schema", Name = "ImportConnectedSystemSchema")]
    [ProducesResponseType(typeof(ConnectedSystemDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ImportConnectedSystemSchemaAsync(int connectedSystemId, [FromBody] ImportConnectedSystemSchemaRequest? request = null)
    {
        _logger.LogInformation("Schema import requested for Connected System: {Id}", connectedSystemId);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for schema import");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        if (request is { DisableDependents: true, RemoveDependents: true })
            return BadRequest(ApiErrorResponse.BadRequest("disableDependents and removeDependents are mutually exclusive; a refresh takes one posture."));

        // Get the Connected System with change tracking since schema import modifies and saves it
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        try
        {
            // Get the current API key for Activity attribution if authenticated via API key
            var apiKey = await GetCurrentApiKeyAsync();
            // The dependents a destructive flavour acts on; the derived flows they leave with a missing input are
            // reported on the response (#1750, FR 3).
            SchemaRefreshDependents? dependents = null;

            if (request is { RemoveDependents: true })
            {
                // The Apply and Remove flavour (#1485): retrieve and merge in memory, detect what the
                // destructive changes invalidate, then apply the schema, delete exactly that configuration and
                // queue the data removal task. Stateless for the same reason as the disable flavour below: the
                // plan is recomputed here so the removals always match the schema being applied. The queued
                // task is observable via the worker tasks API.
                var previewResult = await _application.ConnectedSystems.PreviewConnectedSystemSchemaRefreshAsync(connectedSystem);
                dependents = await _application.ConnectedSystems.DetectSchemaRefreshDependentsAsync(connectedSystemId, previewResult);

                if (apiKey != null)
                    await _application.ConnectedSystems.ApplyConnectedSystemSchemaRefreshWithRemovalAsync(connectedSystem, previewResult, dependents, apiKey);
                else
                    await _application.ConnectedSystems.ApplyConnectedSystemSchemaRefreshWithRemovalAsync(connectedSystem, previewResult, dependents, initiatedBy);
            }
            else if (request is { DisableDependents: true })
            {
                // The Apply and Disable Dependents flavour (#1485): retrieve and merge in memory, detect what
                // the destructive changes invalidate, then apply the schema and disable exactly that, each rule
                // and mapping recording its reason. Stateless by design: the plan is recomputed here rather
                // than carried over from a preview call, so the disables always match the schema being applied.
                var previewResult = await _application.ConnectedSystems.PreviewConnectedSystemSchemaRefreshAsync(connectedSystem);
                dependents = await _application.ConnectedSystems.DetectSchemaRefreshDependentsAsync(connectedSystemId, previewResult);

                if (apiKey != null)
                    await _application.ConnectedSystems.ApplyConnectedSystemSchemaRefreshAsync(connectedSystem, previewResult, dependents, apiKey);
                else
                    await _application.ConnectedSystems.ApplyConnectedSystemSchemaRefreshAsync(connectedSystem, previewResult, dependents, initiatedBy);
            }
            else if (apiKey != null)
                await _application.ConnectedSystems.ImportConnectedSystemSchemaAsync(connectedSystem, apiKey);
            else
                await _application.ConnectedSystems.ImportConnectedSystemSchemaAsync(connectedSystem, initiatedBy);

            _logger.LogInformation("Schema imported for Connected System: {Id} ({Name}), {Count} object types",
                connectedSystemId, connectedSystem.Name, connectedSystem.ObjectTypes?.Count ?? 0);

            // Retrieve the updated system
            var updated = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
            var dto = ConnectedSystemDetailDto.FromEntity(updated!);
            dto.DependentDerivedFlows = dependents?.DependentDerivedFlows ?? [];
            return Ok(dto);
        }
        catch (AttributeReadByConfigurationException ex)
        {
            // Apply and Remove refused before anything persisted (#2265): configuration reads a removed attribute.
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import schema for Connected System: {Id}", connectedSystemId);
            return BadRequest(ApiErrorResponse.BadRequest($"Schema import failed: {ex.Message}"));
        }
    }

    /// <summary>
    /// Preview a schema refresh for a Connected System
    /// </summary>
    /// <remarks>
    /// Connects to the external system, retrieves its schema and reports what a refresh would change, without
    /// persisting anything or recording an Activity. Removals and attribute definition changes are flagged via
    /// <c>hasRemovalsOrDefinitionChanges</c>; a refresh never deletes retained entries. Changes to how the Connected
    /// System classifies a selected Object Type are listed in <c>changedObjectTypeClassifications</c> and flagged via
    /// <c>hasObjectTypeClassificationChanges</c>: applying one can change which Object Type existing entries resolve
    /// to, and by default each object that would change Object Type is refused at the next import and reported as an
    /// Object Type Changed error, unless a Full Import Run Profile with <c>allowObjectTypeChanges</c> enabled carries
    /// the change out. Such a change is not destructive and names no dependents. To commit, call the import-schema
    /// endpoint after reviewing this result.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>A result object describing what a schema refresh would change.</returns>
    /// <response code="200">Schema retrieved and compared successfully.</response>
    /// <response code="400">Schema retrieval failed (e.g., connection error, invalid settings).</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/import-schema/preview", Name = "PreviewConnectedSystemSchemaImport")]
    [ProducesResponseType(typeof(SchemaRefreshResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> PreviewConnectedSystemSchemaImportAsync(int connectedSystemId)
    {
        _logger.LogInformation("Schema refresh preview requested for Connected System: {Id}", connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for schema refresh preview");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // No change tracking: the merge mutates the loaded instance in memory only, and this request discards it
        // after building the response.
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        try
        {
            var result = await _application.ConnectedSystems.PreviewConnectedSystemSchemaRefreshAsync(connectedSystem);
            var dto = SchemaRefreshResultDto.FromModel(result);

            // A destructive diff names its dependents and counts the removal impact (#1485): what committing
            // with disableDependents would disable, or removeDependents would delete, so a caller reviews the
            // whole decision from this one response.
            if (result.HasRemovalsOrDefinitionChanges)
            {
                dto.Dependents = await _application.ConnectedSystems.DetectSchemaRefreshDependentsAsync(connectedSystemId, result);
                dto.RemovalImpact = await _application.ConnectedSystems.ComputeSchemaRefreshRemovalImpactAsync(connectedSystemId, result);
            }

            return Ok(dto);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Deliberately broad, with the cancellation exclusion the fallback-dispatcher rule requires: schema
            // retrieval fails in as many concrete types as there are connectors (file IO, LDAP, SQL, HTTP), and
            // every one of them is a fact about the Connected System's configuration or reachability that the
            // caller must see as a 400 with the reason, not a 500. A cancelled request still propagates.
            _logger.LogError(ex, "Failed to preview schema refresh for Connected System: {Id}", connectedSystemId);
            return BadRequest(ApiErrorResponse.BadRequest($"Schema refresh preview failed: {ex.Message}"));
        }
    }

    /// <summary>
    /// Import hierarchy from a Connected System
    /// </summary>
    /// <remarks>
    /// Connects to the external system and retrieves its Partition and Container hierarchy. Existing selections are preserved where possible using a match-and-merge approach. If previously selected items were removed, the <c>hasSelectedItemsRemoved</c> flag will be set in the response.
    ///
    /// Removing a partition that Run Profiles target would leave them reading every selected partition, so the
    /// optional body's <c>runProfileAction</c> says what to do instead. <c>Disable</c>, the default, applies the
    /// refresh and disables each such Run Profile, naming each in <c>affectedRunProfiles</c>. <c>Cancel</c> applies
    /// nothing and answers 409, naming them.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">Optional: what to do with Run Profiles that target a partition the refresh removes. Omit the body to disable them.</param>
    /// <returns>A result object describing what changed during the hierarchy refresh.</returns>
    /// <response code="200">Hierarchy imported successfully.</response>
    /// <response code="400">Hierarchy import failed (e.g., connection error, invalid settings).</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="409">With <c>runProfileAction</c> set to <c>Cancel</c>, nothing was changed, because the refresh
    /// would remove a partition that Run Profiles target; the body names each one. Send the request again with
    /// <c>Disable</c> to apply the refresh and disable them, or point them at another partition first.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/import-hierarchy", Name = "ImportConnectedSystemHierarchy")]
    [ProducesResponseType(typeof(HierarchyRefreshResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(HierarchyRefreshRefusedResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ImportConnectedSystemHierarchyAsync(int connectedSystemId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ImportConnectedSystemHierarchyRequest? request = null)
    {
        _logger.LogInformation("Hierarchy import requested for Connected System: {Id}", connectedSystemId);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for hierarchy import");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // An existence check only: the refresh loads and saves its own change-tracked copy.
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        try
        {
            // Call the appropriate overload based on authentication method. No body disables the Run Profiles that
            // target a removed partition (#2740), so a script that names no choice never widens one.
            var runProfileAction = request?.RunProfileAction ?? RemovedPartitionRunProfileAction.Disable;
            JIM.Models.Staging.DTOs.HierarchyRefreshResult result;
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                result = await _application.ConnectedSystems.ImportConnectedSystemHierarchyAsync(connectedSystemId, apiKey, runProfileAction);
            else
                result = await _application.ConnectedSystems.ImportConnectedSystemHierarchyAsync(connectedSystemId, initiatedBy, runProfileAction);

            if (!result.Applied)
            {
                _logger.LogInformation("Hierarchy refresh for Connected System {Id} applied nothing: it would remove a partition {Count} Run Profile(s) target",
                    connectedSystemId, result.AffectedRunProfiles.Count);
                return Conflict(HierarchyRefreshRefusedResponse.FromModel(result));
            }

            _logger.LogInformation("Hierarchy imported for Connected System: {Id} ({Name}). Summary: {Summary}. Run Profiles disabled: {Disabled}",
                connectedSystemId, connectedSystem.Name, result.GetSummary(), result.AffectedRunProfiles.Count);

            return Ok(HierarchyRefreshResultDto.FromModel(result));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import hierarchy for Connected System: {Id}", connectedSystemId);
            return BadRequest(ApiErrorResponse.BadRequest($"Hierarchy import failed: {ex.Message}"));
        }
    }

    /// <summary>
    /// Delete a Connected System
    /// </summary>
    /// <remarks>
    /// By default the deletion runs as <b>Deprovision through synchronisation</b> (recommended): the system is
    /// fenced and a background run processes every Connected System Object through the synchronisation engine's
    /// obsoletion semantics (attribute recall with surviving-contributor re-election, Metaverse Object Deletion
    /// Rule evaluation, Pending Export staging) before the deletion completes; the response is always 202
    /// Accepted with tracking IDs. Pass <c>synchronisedDeprovisioning=false</c> for <b>Delete immediately and
    /// keep contributed data</b>: small systems (fewer than 1,000 CSOs) delete synchronously and return 200 OK,
    /// larger systems or systems with a running sync queue and return 202; contributed attribute values are kept
    /// without provenance (they can never be recalled) and downstream systems are not corrected. On a system
    /// whose deprovisioning run failed partway (it remains fenced), re-issuing the default deletes RETRIES the
    /// run, resuming from its checkpoint, and <c>synchronisedDeprovisioning=false</c> FINISHES the deletion
    /// immediately, abandoning the remaining deprovisioning (recorded on the Activity). Use the
    /// deletion-preview endpoint first to understand the impact.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System to delete.</param>
    /// <param name="deleteChangeHistory">Whether to delete change history for the deleted CSOs. Default: false (preserves audit trail).</param>
    /// <param name="changeReason">Optional reason for the deletion, recorded on the audit Activity and the configuration change history tombstone. Supplied as a query parameter because HTTP DELETE bodies are awkward for clients.</param>
    /// <param name="synchronisedDeprovisioning">True (the default) to deprovision through synchronisation; false to delete immediately and keep contributed data.</param>
    /// <param name="previewActivityId">Optional: the deletion impact preview read before deleting (from <c>POST connected-systems/{id}/deletion/preview</c>), recorded on the deletion's Activity so its audit trail says what the deletion was expected to do. Must be a deletion preview of this Connected System. A preview that a later run or configuration change has overtaken is still recorded; the Activity says it was out of date and what overtook it, and the result's <c>warnings</c> say so.</param>
    /// <returns>The result of the deletion request including outcome and tracking IDs.</returns>
    /// <response code="200">Deletion completed immediately (immediate mode, small system only).</response>
    /// <response code="202">Deletion has been queued as a background job; the result carries the Activity and Worker Task ids to track it by. Always the case for the default deprovisioning mode.</response>
    /// <response code="400">Deletion failed, or <c>previewActivityId</c> is not a deletion preview of this Connected System.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpDelete("connected-systems/{connectedSystemId:int}", Name = "DeleteConnectedSystem")]
    [ProducesResponseType(typeof(ConnectedSystemDeletionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ConnectedSystemDeletionResult), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteConnectedSystemAsync(
        int connectedSystemId,
        [FromQuery] bool deleteChangeHistory = false,
        [FromQuery] string? changeReason = null,
        [FromQuery] bool synchronisedDeprovisioning = true,
        [FromQuery] Guid? previewActivityId = null)
    {
        _logger.LogInformation("Deletion requested for Connected System: {Id}, deleteChangeHistory={DeleteHistory}, synchronisedDeprovisioning={Deprovision}",
            connectedSystemId, deleteChangeHistory, synchronisedDeprovisioning);

        // A deletion citing another system's preview, or a preview of a different change, would make its audit trail
        // say the administrator was told something they were not (#134). Checked before anything is fenced.
        if (previewActivityId is { } citedPreviewId &&
            !await _application.ConfigurationChangePreviews.IsConnectedSystemPreviewAsync(citedPreviewId, ConfigurationChangePreviewSurface.ConnectedSystemDeletion, connectedSystemId))
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Activity {citedPreviewId} is not a deletion impact preview of Connected System {connectedSystemId}."));
        }

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for deletion request");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.ConnectedSystems.DeleteAsync(connectedSystemId, apiKey, deleteChangeHistory, changeReason, synchronisedDeprovisioning, previewActivityId)
            : await _application.ConnectedSystems.DeleteAsync(connectedSystemId, initiatedBy, deleteChangeHistory, changeReason, synchronisedDeprovisioning, previewActivityId);

        if (!result.Success)
            return BadRequest(ApiErrorResponse.BadRequest(result.ErrorMessage ?? "Deletion failed."));

        // Return 202 Accepted for queued operations, 200 OK for immediate completion
        if (result.Outcome == DeletionOutcome.QueuedAsBackgroundJob ||
            result.Outcome == DeletionOutcome.QueuedAfterSync)
        {
            return Accepted(result);
        }

        return Ok(result);
    }

    /// <summary>
    /// Clear the connector space for a Connected System
    /// </summary>
    /// <remarks>
    /// Queues the clear as a background task, exactly as the portal does: removing every Connected System
    /// Object and its Attributes from the connector space is tracked by an Activity (target, operation type,
    /// cleared counts on completion) rather than run inline with no audit trail. Typically used before
    /// re-importing data. This is a destructive operation. The response is always 202 Accepted with the
    /// Activity and Worker Task ids for tracking.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System to clear.</param>
    /// <param name="deleteChangeHistory">Whether to delete change history for the cleared CSOs. Default: true (recommended for re-import scenarios).</param>
    /// <param name="pauseSynchronisation">Optional, default <c>false</c>. When <c>true</c>, synchronisation is paused and the clear queued together, in one step: if the clear is refused nothing is paused. When synchronisation is already paused it stays paused as it is, and the clear is still queued. Requires <c>pauseReason</c>.</param>
    /// <param name="pauseReason">Why synchronisation is being paused; required with <c>pauseSynchronisation=true</c>, at most 500 characters. Not accepted without it.</param>
    /// <returns>The queued clear's tracking ids.</returns>
    /// <response code="202">Connector Space clear has been queued.</response>
    /// <response code="400">Clear operation could not be queued, or <c>pauseSynchronisation</c> was <c>true</c> with a missing or over-long <c>pauseReason</c>, or <c>pauseReason</c> was given without <c>pauseSynchronisation</c>.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="404">Connected System not found.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/clear", Name = "ClearConnectorSpace")]
    [ProducesResponseType(typeof(ConnectorSpaceClearResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ClearConnectorSpaceAsync(
        int connectedSystemId,
        [FromQuery] bool deleteChangeHistory = true,
        [FromQuery] bool pauseSynchronisation = false,
        [FromQuery] string? pauseReason = null)
    {
        _logger.LogInformation("Clear connector space requested for Connected System: {Id}, deleteChangeHistory={DeleteHistory}, pauseSynchronisation={Pause}",
            connectedSystemId, deleteChangeHistory, pauseSynchronisation);

        // The reason is validated before anything is looked up or queued, so a bad request changes nothing.
        pauseReason = pauseReason?.Trim();
        if (pauseSynchronisation)
        {
            if (string.IsNullOrEmpty(pauseReason))
                return BadRequest(ApiErrorResponse.ValidationError("pauseReason is required when pauseSynchronisation is true.",
                    new Dictionary<string, string[]> { ["pauseReason"] = ["A reason is required."] }));

            if (pauseReason.Length > SynchronisationPause.ReasonMaxLength)
                return BadRequest(ApiErrorResponse.ValidationError($"pauseReason must be {SynchronisationPause.ReasonMaxLength} characters or fewer.",
                    new Dictionary<string, string[]> { ["pauseReason"] = [$"The reason must be {SynchronisationPause.ReasonMaxLength} characters or fewer."] }));
        }
        else if (!string.IsNullOrEmpty(pauseReason))
        {
            return BadRequest(ApiErrorResponse.ValidationError("pauseReason is only accepted with pauseSynchronisation=true.",
                new Dictionary<string, string[]> { ["pauseReason"] = ["Set pauseSynchronisation to true to pause with a reason."] }));
        }

        // Verify Connected System exists (Core retrieval — we only need existence, not the full graph)
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Clear Connector Space request");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Create and queue the clear task
        // Use API key for attribution when authenticated via API key
        ClearConnectedSystemObjectsWorkerTask workerTask;
        if (initiatedBy != null)
        {
            workerTask = ClearConnectedSystemObjectsWorkerTask.ForUser(connectedSystemId, initiatedBy.Id, initiatedBy.NameOrId, deleteChangeHistory);
        }
        else
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey == null)
            {
                _logger.LogError("Failed to resolve API key for Clear Connector Space request");
                return BadRequest(new { error = "Failed to identify initiating API key" });
            }
            workerTask = ClearConnectedSystemObjectsWorkerTask.ForApiKey(connectedSystemId, apiKey.Id, apiKey.Name, deleteChangeHistory);
        }

        var pausedSynchronisation = false;
        WorkerTaskCreationResult result;
        if (pauseSynchronisation)
        {
            // One transaction: the pause is only kept if the task is queued. Already paused is left as it is.
            var paused = await _application.SynchronisationState.PauseAndQueueAsync(
                pauseReason!, null, workerTask, workerTask.InitiatedByType, workerTask.InitiatedById, workerTask.InitiatedByName);
            result = paused.Task;
            pausedSynchronisation = result.Success && paused.Pause is { Paused: true };
        }
        else
        {
            result = await _application.Tasking.CreateWorkerTaskAsync(workerTask);
        }

        if (!result.Success)
        {
            _logger.LogWarning("Clear Connector Space request blocked: {Error}", LogSanitiser.Sanitise(result.ErrorMessage));
            return BadRequest(ApiErrorResponse.BadRequest(result.ErrorMessage ?? "Validation failed."));
        }

        _logger.LogInformation("Clear Connector Space queued: ConnectedSystem={SystemId}, TaskId={TaskId}, ActivityId={ActivityId}, PausedSynchronisation={Paused}",
            connectedSystemId, workerTask.Id, workerTask.Activity?.Id, pausedSynchronisation);

        var response = new ConnectorSpaceClearResponse
        {
            ActivityId = workerTask.Activity?.Id ?? Guid.Empty,
            TaskId = workerTask.Id,
            Message = $"Connector Space clear for '{connectedSystem.Name}' has been queued." + (pausedSynchronisation ? " Synchronisation has been paused." : string.Empty),
            PausedSynchronisation = pausedSynchronisation
        };

        return Accepted(response);
    }

    /// <summary>
    /// Read the certificate a Connected System's server presents
    /// </summary>
    /// <remarks>
    /// Opens a TLS connection to the endpoint this Connected System is configured for, purely to look at the
    /// certificate the server offers, and refuses it. Nothing is stored: trusting the certificate is a separate,
    /// explicit call. The endpoint comes from the Connected System's own settings and can never be supplied by the
    /// caller.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose server is asked.</param>
    /// <returns>The certificate the server presented and which check it fails.</returns>
    /// <response code="200">The certificate the server is presenting.</response>
    /// <response code="400">The Connected System is not configured to make an encrypted connection, so there is no certificate to look at.</response>
    /// <response code="404">No Connected System with that identifier exists.</response>
    /// <response code="502">The server could not be reached, which is a connectivity problem rather than a certificate one.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/server-certificate", Name = "GetConnectedSystemServerCertificate")]
    [ProducesResponseType(typeof(ServerCertificateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> GetServerCertificateAsync(int connectedSystemId)
    {
        return await ReadServerCertificateAsync(connectedSystemId, draftSettingValues: null);
    }

    /// <summary>
    /// Read the certificate a Connected System's server presents, using settings that have not been saved
    /// </summary>
    /// <remarks>
    /// The same read as the GET, but taking connectivity settings the caller has entered and not yet saved. JIM
    /// refuses to save settings that fail validation, and a certificate JIM does not trust is a validation failure,
    /// so an administrator configuring a new Connected System has an address on screen and nothing in the database;
    /// without this they could never reach the certificate that is blocking them. The endpoint is still derived by
    /// the Connected System's own connector, so no address is ever named directly. Nothing is stored, and the draft
    /// settings are never persisted.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose server is asked.</param>
    /// <param name="request">The unsaved setting values, keyed by Connector Definition Setting id.</param>
    /// <returns>The certificate the server presented and which check it fails.</returns>
    /// <response code="200">The certificate the server is presenting.</response>
    /// <response code="400">The settings do not describe an encrypted connection, so there is no certificate to look at.</response>
    /// <response code="404">No Connected System with that identifier exists.</response>
    /// <response code="502">The server could not be reached, which is a connectivity problem rather than a certificate one.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/server-certificate", Name = "ReadConnectedSystemServerCertificate")]
    [ProducesResponseType(typeof(ServerCertificateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> ReadServerCertificateAsync(int connectedSystemId, [FromBody] ReadServerCertificateRequest request)
    {
        return await ReadServerCertificateAsync(connectedSystemId, ServerCertificateDraftSettings.ToDrafts(request.SettingValues));
    }

    private async Task<IActionResult> ReadServerCertificateAsync(int connectedSystemId, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues)
    {
        _logger.LogDebug("Reading the server certificate for Connected System: {Id}", connectedSystemId);
        var result = await _application.Certificates.ReadServerCertificateAsync(connectedSystemId, draftSettingValues);

        switch (result.Outcome)
        {
            case ServerCertificateReadOutcome.Read:
                return Ok(new ServerCertificateResponse
                {
                    Certificate = result.Diagnostic!,
                    ReadAt = result.ReadAt ?? DateTime.UtcNow
                });
            case ServerCertificateReadOutcome.ConnectedSystemNotFound:
                return NotFound(ApiErrorResponse.NotFound(result.Message ?? $"Connected System with ID {connectedSystemId} not found."));
            case ServerCertificateReadOutcome.ServerUnreachable:
                return StatusCode(StatusCodes.Status502BadGateway, ApiErrorResponse.BadRequest(result.Message ?? "The server could not be reached."));
            default:
                return BadRequest(ApiErrorResponse.BadRequest(result.Message ?? "There is no server certificate to look at."));
        }
    }

    /// <summary>
    /// Trust the certificate a Connected System's server presents
    /// </summary>
    /// <remarks>
    /// Reads the certificate from the server again, checks it against the SHA-256 fingerprint (or SHA-1 thumbprint)
    /// supplied, and adds it to the JIM certificate store through the audited path. One of the two is required and a
    /// mismatch is refused: reading again at the moment of the decision is what makes a certificate that changed
    /// since it was shown detectable rather than waved through. Any certificate in the server's chain can be named:
    /// the server's own, an intermediate certificate authority, or the root (<c>rootFingerprintSha256</c> in the
    /// read), which survives the renewal of everything beneath it. Intermediates JIM had to download, rather than the server sending them, are stored
    /// alongside a certificate above them and listed in <c>storedIntermediates</c>.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose server is asked.</param>
    /// <param name="request">The fingerprint or thumbprint being trusted, and optionally why.</param>
    /// <returns>The outcome, including the certificate as it now sits in the store.</returns>
    /// <response code="201">The certificate was added to the JIM certificate store.</response>
    /// <response code="200">The certificate was already in the store, so there was nothing to do.</response>
    /// <response code="400">Neither a fingerprint nor a thumbprint was supplied, both were, the fingerprint is not a SHA-256 fingerprint, the Connected System is not configured to make an encrypted connection, a certificate authority in the server's chain cannot be relied on (outcome <c>InvalidChain</c>), or the connection accepts only the root of the chain, as Oracle Database over TCPS does, and something else was chosen (outcome <c>RootRequired</c>).</response>
    /// <response code="404">No Connected System with that identifier exists.</response>
    /// <response code="409">The server is presenting a different certificate from the one named, so nothing was trusted.</response>
    /// <response code="502">The server could not be reached to read its certificate again, so nothing was trusted.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/server-certificate/trust", Name = "TrustConnectedSystemServerCertificate")]
    [ProducesResponseType(typeof(TrustServerCertificateResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(TrustServerCertificateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(TrustServerCertificateResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(TrustServerCertificateResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(TrustServerCertificateResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> TrustServerCertificateAsync(int connectedSystemId, [FromBody] TrustServerCertificateRequest request)
    {
        if (!CertificateSelection.TryResolve(request.Thumbprint, request.FingerprintSha256, "a server", out var expectedFingerprint, out var selectionError))
            return BadRequest(ApiErrorResponse.ValidationError(selectionError!));

        _logger.LogInformation("Trusting the server certificate for Connected System: {Id}", connectedSystemId);
        var drafts = ServerCertificateDraftSettings.ToDrafts(request.SettingValues);
        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.Certificates.TrustServerCertificateAsync(connectedSystemId, expectedFingerprint, apiKey, request.ChangeReason, drafts)
            : await _application.Certificates.TrustServerCertificateAsync(connectedSystemId, expectedFingerprint, await GetCurrentUserAsync(), request.ChangeReason, drafts);

        var response = TrustServerCertificateResponse.FromResult(result);

        return result.Outcome switch
        {
            ServerCertificateTrustOutcome.Trusted => StatusCode(StatusCodes.Status201Created, response),
            ServerCertificateTrustOutcome.AlreadyTrusted => Ok(response),
            ServerCertificateTrustOutcome.ThumbprintMismatch => Conflict(response),
            ServerCertificateTrustOutcome.ConnectedSystemNotFound => NotFound(ApiErrorResponse.NotFound(result.Message ?? $"Connected System with ID {connectedSystemId} not found.")),
            ServerCertificateTrustOutcome.ServerUnreachable => StatusCode(StatusCodes.Status502BadGateway, response),
            _ => BadRequest(response)
        };
    }

    #endregion

    #region Connector Definitions

    /// <summary>
    /// List Connector Definitions
    /// </summary>
    /// <returns>A list of all available Connector Definitions.</returns>
    [HttpGet("connector-definitions", Name = "GetConnectorDefinitions")]
    [ProducesResponseType(typeof(IEnumerable<ConnectorDefinitionHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectorDefinitionsAsync()
    {
        _logger.LogTrace("Requested connector definitions");
        var headers = await _application.ConnectedSystems.GetConnectorDefinitionHeadersAsync();
        return Ok(headers);
    }

    /// <summary>
    /// Get a Connector Definition
    /// </summary>
    /// <param name="id">The unique identifier of the Connector Definition.</param>
    /// <returns>The Connector Definition details including all settings and capabilities.</returns>
    [HttpGet("connector-definitions/{id:int}", Name = "GetConnectorDefinition")]
    [ProducesResponseType(typeof(ConnectorDefinitionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectorDefinitionAsync(int id)
    {
        _logger.LogTrace("Requested connector definition: {Id}", id);
        var definition = await _application.ConnectedSystems.GetConnectorDefinitionAsync(id);
        if (definition == null)
            return NotFound(ApiErrorResponse.NotFound($"Connector definition with ID {id} not found."));

        return Ok(await ToAvailableDefinitionDtoAsync(definition));
    }

    /// <summary>
    /// Get a Connector Definition by name
    /// </summary>
    /// <param name="name">The name of the Connector Definition (e.g., "CSV File", "LDAP").</param>
    /// <returns>The Connector Definition details including all settings and capabilities.</returns>
    [HttpGet("connector-definitions/by-name/{name}", Name = "GetConnectorDefinitionByName")]
    [ProducesResponseType(typeof(ConnectorDefinitionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectorDefinitionByNameAsync(string name)
    {
        _logger.LogTrace("Requested connector definition by name: {Name}", LogSanitiser.Sanitise(name));
        var definition = await _application.ConnectedSystems.GetConnectorDefinitionAsync(name);
        if (definition == null)
            return NotFound(ApiErrorResponse.NotFound($"Connector definition with name '{name}' not found."));

        return Ok(await ToAvailableDefinitionDtoAsync(definition));
    }

    /// <summary>
    /// A Connector Definition as an administrator may see it now: without any setting whose feature is behind a flag
    /// that is off (<see cref="ConnectorSetting.FeatureFlagKey"/>).
    /// </summary>
    private async Task<ConnectorDefinitionDto> ToAvailableDefinitionDtoAsync(ConnectorDefinition definition)
    {
        var dto = ConnectorDefinitionDto.FromEntity(definition);
        var unavailable = new HashSet<int>();
        foreach (var setting in definition.Settings.Where(s => s.FeatureFlagKey != null))
        {
            if (!await _application.ConnectedSystems.IsSettingAvailableAsync(setting))
                unavailable.Add(setting.Id);
        }

        dto.Settings.RemoveAll(s => unavailable.Contains(s.Id));
        return dto;
    }

    #endregion

    #region Run Profiles

    /// <summary>
    /// List Run Profiles for a Connected System
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <returns>A list of Run Profiles configured for the Connected System.</returns>
    [HttpGet("connected-systems/{connectedSystemId:int}/run-profiles", Name = "GetRunProfiles")]
    [ProducesResponseType(typeof(IEnumerable<RunProfileDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetRunProfilesAsync(int connectedSystemId)
    {
        _logger.LogTrace("Requested Run Profiles for Connected System: {Id}", connectedSystemId);

        // Core retrieval — we only need to verify existence before listing Run Profiles.
        var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var runProfiles = await _application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(connectedSystemId);
        var dtos = runProfiles.Select(RunProfileDto.FromEntity);
        return Ok(dtos);
    }

    /// <summary>
    /// Execute a Run Profile
    /// </summary>
    /// <remarks>
    /// Queues a synchronisation task for execution by the worker service. Returns 202 Accepted with the Activity ID and Task ID for tracking.
    ///
    /// The body is optional. A Full Synchronisation started after reading its preview can name it as
    /// <c>previewActivityId</c>, and the run's Activity then records that it was informed by that preview. A preview
    /// that a later run or configuration change has overtaken is still recorded: the run queues, its Activity says the
    /// preview was out of date and what overtook it, and the response's <c>warnings</c> say so.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="runProfileId">The unique identifier of the Run Profile to execute.</param>
    /// <param name="request">Optional: the Full Synchronisation preview read before starting the run. Omit the body to run without one.</param>
    /// <param name="runWhilePaused">Optional, default <c>false</c>. While synchronisation is paused a run requested by hand is refused unless this is <c>true</c>; the run is then queued, and its Activity records that it was started while paused, by whom paused it and why.</param>
    /// <returns>The execution response with Activity and task IDs for tracking.</returns>
    /// <response code="202">Run Profile execution has been queued.</response>
    /// <response code="400">The run could not be queued: for example the Run Profile is disabled (the message says why), or <c>previewActivityId</c> is not a completed Full Synchronisation preview of this Connected System cited by a Full Synchronisation Run Profile.</response>
    /// <response code="404">Connected System or Run Profile not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="409">Synchronisation is paused and <c>runWhilePaused</c> was not <c>true</c> (error code <c>SYNCHRONISATION_PAUSED</c>); the message says who paused it, since when and why. Nothing is queued.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/run-profiles/{runProfileId:int}/execute", Name = "ExecuteRunProfile")]
    [ProducesResponseType(typeof(RunProfileExecutionResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ExecuteRunProfileAsync(int connectedSystemId, int runProfileId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ExecuteRunProfileRequest? request = null,
        [FromQuery] bool runWhilePaused = false)
    {
        _logger.LogInformation("Run Profile execution requested: ConnectedSystem={SystemId}, RunProfile={ProfileId}",
            connectedSystemId, runProfileId);

        // Verify Connected System exists (Core retrieval — the sync task only needs the id).
        var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Verify Run Profile exists and belongs to this Connected System
        var runProfiles = await _application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(connectedSystemId);
        var runProfile = runProfiles.FirstOrDefault(rp => rp.Id == runProfileId);
        if (runProfile == null)
            return NotFound(ApiErrorResponse.NotFound($"Run Profile with ID {runProfileId} not found for Connected System {connectedSystemId}."));

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Run Profile execution");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Create and queue the synchronisation task
        // Use API key for attribution when authenticated via API key
        SynchronisationWorkerTask workerTask;
        if (initiatedBy != null)
        {
            workerTask = SynchronisationWorkerTask.ForUser(connectedSystemId, runProfileId, initiatedBy.Id, initiatedBy.NameOrId);
        }
        else
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey == null)
            {
                _logger.LogError("Failed to resolve API key for Run Profile execution");
                return BadRequest(new { error = "Failed to identify initiating API key" });
            }
            workerTask = SynchronisationWorkerTask.ForApiKey(connectedSystemId, runProfileId, apiKey.Id, apiKey.Name);
        }

        // The preview the caller read first (#1530). Whether it describes this run is the tasking server's decision,
        // where every run is queued; a refusal comes back as the 400 below.
        workerTask.PreviewActivityId = request?.PreviewActivityId;

        // Whether a run requested by hand may start while synchronisation is paused (#1619); the tasking server decides.
        workerTask.RunWhilePaused = runWhilePaused;

        var result = await _application.Tasking.CreateWorkerTaskAsync(workerTask);
        if (!result.Success)
        {
            _logger.LogWarning("Run Profile execution blocked: {Error}", LogSanitiser.Sanitise(result.ErrorMessage));
            if (result.Refusal == WorkerTaskRefusal.SynchronisationPaused)
                return Conflict(ApiErrorResponse.SynchronisationPaused(result.ErrorMessage ?? "Synchronisation is paused."));

            return BadRequest(ApiErrorResponse.BadRequest(result.ErrorMessage ?? "Validation failed."));
        }

        _logger.LogInformation("Run Profile execution queued: ConnectedSystem={SystemId}, RunProfile={ProfileId}, TaskId={TaskId}, ActivityId={ActivityId}",
            connectedSystemId, runProfileId, workerTask.Id, workerTask.Activity?.Id);

        var response = new RunProfileExecutionResponse
        {
            ActivityId = workerTask.Activity?.Id ?? Guid.Empty,
            TaskId = workerTask.Id,
            Message = $"Run Profile '{runProfile.Name}' has been queued for execution.",
            // A script is told when the preview it cites was out of date (#2022), with every other warning.
            Warnings = result.CitedPreviewWarning is { } previewWarning ? [.. result.Warnings, previewWarning] : result.Warnings
        };

        return Accepted(response);
    }

    /// <summary>
    /// Create a Run Profile
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The Run Profile creation request.</param>
    /// <returns>The created Run Profile details.</returns>
    /// <response code="201">Run Profile created successfully.</response>
    /// <response code="400">Invalid request, run type not supported by connector, or a setting that is not valid for the Run Type (for example AllowObjectTypeChanges on anything other than a Full Import).</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="409">The Connected System already has a Run Profile with that name. Names are compared ignoring case and leading or trailing spaces.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/run-profiles", Name = "CreateRunProfile")]
    [ProducesResponseType(typeof(RunProfileDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateRunProfileAsync(int connectedSystemId, [FromBody] CreateRunProfileRequest request)
    {
        _logger.LogInformation("Creating Run Profile: {Name} for Connected System {SystemId}", LogSanitiser.Sanitise(request.Name), connectedSystemId);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Run Profile creation");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — partitions are fetched separately below).
        var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // SPEC-1082 D10: Verification Mode only applies to Full Import runs.
        if (request.VerifyImportContentHashes && request.RunType != ConnectedSystemRunType.FullImport)
            return BadRequest(ApiErrorResponse.BadRequest("VerifyImportContentHashes can only be enabled on a Full Import Run Profile."));

        // Create the Run Profile
        var runProfile = new ConnectedSystemRunProfile
        {
            Name = request.Name,
            ConnectedSystemId = connectedSystemId,
            RunType = request.RunType,
            PageSize = request.PageSize,
            FilePath = request.FilePath,
            VerifyImportContentHashes = request.VerifyImportContentHashes,
            AllowObjectTypeChanges = request.AllowObjectTypeChanges,
            MaxCreates = request.Safeguards?.MaxCreates,
            MaxUpdates = request.Safeguards?.MaxUpdates,
            MaxDeletes = request.Safeguards?.MaxDeletes,
            MaxDetectedDeletions = request.Safeguards?.MaxDetectedDeletions,
            MaxDetectedDeletionsPercent = request.Safeguards?.MaxDetectedDeletionsPercent
        };

        // Run Profile Safeguards (#1618) and Allow Object Type Changes (#2049): each is valid on one Run Type only,
        // and a refusal names the offending field.
        var safeguardsError = RunProfileSafeguardsValidator.Validate(runProfile);
        if (safeguardsError != null)
            return BadRequest(ApiErrorResponse.BadRequest(safeguardsError));

        // Set partition if provided
        if (request.PartitionId.HasValue)
        {
            var partitions = await _application.ConnectedSystems.GetConnectedSystemPartitionsAsync(system);
            var partition = partitions.FirstOrDefault(p => p.Id == request.PartitionId.Value);
            if (partition == null)
                return BadRequest(ApiErrorResponse.BadRequest($"Partition with ID {request.PartitionId.Value} not found."));
            runProfile.Partition = partition;
        }

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateConnectedSystemRunProfileAsync(runProfile, apiKey);
            else
                await _application.ConnectedSystems.CreateConnectedSystemRunProfileAsync(runProfile, initiatedBy);

            _logger.LogInformation("Created Run Profile: {Id} ({Name})", runProfile.Id, LogSanitiser.Sanitise(runProfile.Name));

            return CreatedAtRoute("GetRunProfiles", new { connectedSystemId }, RunProfileDto.FromEntity(runProfile));
        }
        catch (RunProfileNameConflictException ex)
        {
            _logger.LogWarning("Refused to create Run Profile: {Message}", LogSanitiser.Sanitise(ex.Message));
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create Run Profile: {Message}", LogSanitiser.Sanitise(ex.Message));
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Update a Run Profile
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="runProfileId">The unique identifier of the Run Profile to update.</param>
    /// <param name="request">The update request with new values.</param>
    /// <returns>The updated Run Profile details.</returns>
    /// <response code="200">Run Profile updated successfully.</response>
    /// <response code="400">Invalid request; a setting that is not valid for the Run Profile's Run Type (for example AllowObjectTypeChanges on anything other than a Full Import); both <c>partitionId</c> and <c>allSelectedPartitions</c>; or <c>enabled</c> true for a Run Profile a hierarchy refresh disabled by removing its partition, without <c>partitionId</c> or <c>allSelectedPartitions</c>.</response>
    /// <response code="404">Connected System or Run Profile not found.</response>
    /// <response code="409">Another Run Profile on the Connected System already has the new name. Names are compared ignoring case and leading or trailing spaces, so changing only a name's case is allowed.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/run-profiles/{runProfileId:int}", Name = "UpdateRunProfile")]
    [ProducesResponseType(typeof(RunProfileDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateRunProfileAsync(int connectedSystemId, int runProfileId, [FromBody] UpdateRunProfileRequest request)
    {
        _logger.LogInformation("Updating Run Profile: {Id} for Connected System {SystemId}", runProfileId, connectedSystemId);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Run Profile update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — partitions are fetched separately below).
        var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the Run Profile
        var runProfiles = await _application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(connectedSystemId);
        var runProfile = runProfiles.FirstOrDefault(rp => rp.Id == runProfileId);
        if (runProfile == null)
            return NotFound(ApiErrorResponse.NotFound($"Run Profile with ID {runProfileId} not found for Connected System {connectedSystemId}."));

        // A Run Profile reads one partition or every selected one, never both (#2740).
        if (request.PartitionId.HasValue && request.AllSelectedPartitions)
            return BadRequest(ApiErrorResponse.BadRequest("Give partitionId or allSelectedPartitions, not both: a Run Profile reads one partition, or every selected partition."));

        // Apply updates
        if (!string.IsNullOrEmpty(request.Name))
            runProfile.Name = request.Name;

        // Omitted leaves it unchanged. Whether enabling is allowed, and why a disabled Run Profile is disabled, is the
        // server's to judge against what is stored.
        if (request.Enabled.HasValue)
            runProfile.Enabled = request.Enabled.Value;

        if (request.PageSize.HasValue)
            runProfile.PageSize = request.PageSize.Value;

        if (request.FilePath != null)
            runProfile.FilePath = request.FilePath;

        // SPEC-1082 D10: Verification Mode only applies to Full Import runs. RunType itself is
        // immutable after create, so validate against the Run Profile's existing RunType.
        if (request.VerifyImportContentHashes.HasValue)
        {
            if (request.VerifyImportContentHashes.Value && runProfile.RunType != ConnectedSystemRunType.FullImport)
                return BadRequest(ApiErrorResponse.BadRequest("VerifyImportContentHashes can only be enabled on a Full Import Run Profile."));

            runProfile.VerifyImportContentHashes = request.VerifyImportContentHashes.Value;
        }

        // Allow Object Type Changes (#2049): omitted leaves the current value unchanged. Validated below with the
        // other Run-Type-specific settings, against the existing RunType.
        if (request.AllowObjectTypeChanges.HasValue)
            runProfile.AllowObjectTypeChanges = request.AllowObjectTypeChanges.Value;

        // Run Profile Safeguards (#1618): when present, the safeguards object replaces ALL members; a
        // null member clears that limit, an absent object leaves every limit unchanged.
        if (request.Safeguards != null)
        {
            runProfile.MaxCreates = request.Safeguards.MaxCreates;
            runProfile.MaxUpdates = request.Safeguards.MaxUpdates;
            runProfile.MaxDeletes = request.Safeguards.MaxDeletes;
            runProfile.MaxDetectedDeletions = request.Safeguards.MaxDetectedDeletions;
            runProfile.MaxDetectedDeletionsPercent = request.Safeguards.MaxDetectedDeletionsPercent;
        }

        // Validated whatever the request carried, not only when it supplied Safeguards: a Run-Type-specific setting
        // can arrive on its own (Allow Object Type Changes does), and the server would refuse the same Run Profile
        // anyway. RunType is immutable after create, so this judges each setting against the existing RunType.
        var safeguardsError = RunProfileSafeguardsValidator.Validate(runProfile);
        if (safeguardsError != null)
            return BadRequest(ApiErrorResponse.BadRequest(safeguardsError));

        // Update partition if provided
        if (request.PartitionId.HasValue)
        {
            var partitions = await _application.ConnectedSystems.GetConnectedSystemPartitionsAsync(system);
            var partition = partitions.FirstOrDefault(p => p.Id == request.PartitionId.Value);
            if (partition == null)
                return BadRequest(ApiErrorResponse.BadRequest($"Partition with ID {request.PartitionId.Value} not found."));
            runProfile.Partition = partition;
        }

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.UpdateConnectedSystemRunProfileAsync(runProfile, apiKey, request.AllSelectedPartitions);
            else
                await _application.ConnectedSystems.UpdateConnectedSystemRunProfileAsync(runProfile, initiatedBy, request.AllSelectedPartitions);

            _logger.LogInformation("Updated Run Profile: {Id} ({Name})", runProfile.Id, LogSanitiser.Sanitise(runProfile.Name));

            return Ok(RunProfileDto.FromEntity(runProfile));
        }
        catch (RunProfileNameConflictException ex)
        {
            _logger.LogWarning("Refused to rename Run Profile {Id}: {Message}", runProfileId, LogSanitiser.Sanitise(ex.Message));
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update Run Profile: {Message}", LogSanitiser.Sanitise(ex.Message));
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Delete a Run Profile
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="runProfileId">The unique identifier of the Run Profile to delete.</param>
    /// <returns>No content on success.</returns>
    /// <response code="204">Run Profile deleted successfully.</response>
    /// <response code="404">Connected System or Run Profile not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpDelete("connected-systems/{connectedSystemId:int}/run-profiles/{runProfileId:int}", Name = "DeleteRunProfile")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteRunProfileAsync(int connectedSystemId, int runProfileId)
    {
        _logger.LogInformation("Deleting Run Profile: {Id} for Connected System {SystemId}", runProfileId, connectedSystemId);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Run Profile deletion");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — we only need existence).
        var system = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (system == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // Get the Run Profile
        var runProfiles = await _application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(connectedSystemId);
        var runProfile = runProfiles.FirstOrDefault(rp => rp.Id == runProfileId);
        if (runProfile == null)
            return NotFound(ApiErrorResponse.NotFound($"Run Profile with ID {runProfileId} not found for Connected System {connectedSystemId}."));

        var apiKey = await GetCurrentApiKeyAsync();
        if (apiKey != null)
            await _application.ConnectedSystems.DeleteConnectedSystemRunProfileAsync(runProfile, apiKey);
        else
            await _application.ConnectedSystems.DeleteConnectedSystemRunProfileAsync(runProfile, initiatedBy);

        _logger.LogInformation("Deleted Run Profile: {Id}", runProfileId);

        return NoContent();
    }

    #endregion

    #region Data Flow

    /// <summary>
    /// List attribute data flows
    /// </summary>
    /// <remarks>
    /// A system-wide map of every attribute data flow, in both directions: what contributes each Metaverse Attribute,
    /// and what each Connected System attribute is written from. One flow per Synchronisation Rule mapping.
    /// <para>
    /// An Import flow reads Connected System attributes and writes a single Metaverse Attribute, so it carries
    /// <c>targetMetaverseAttribute*</c>, its <c>priority</c> and its <c>nullIsValue</c> flag. An Export flow reads
    /// Metaverse Attributes and writes a single Connected System attribute, so it carries
    /// <c>targetConnectedSystemAttribute*</c> and the owning rule's <c>enforceState</c>. The fields that do not apply
    /// to a flow's direction are null rather than defaulted, so a caller never has to guess which are meaningful.
    /// </para>
    /// <para>
    /// Import flows also carry <c>contributorCount</c>: how many flows contribute to the same Metaverse Attribute,
    /// counted across the whole configuration rather than the filtered results, so filtering to one Connected System
    /// does not make a shared attribute look like a sole contributor.
    /// </para>
    /// </remarks>
    /// <param name="pagination">Pagination parameters (page, pageSize, sortBy, sortDirection, filter).</param>
    /// <param name="filter">Direction, Connected System, object type, attribute and free-text filters.</param>
    /// <returns>A paginated list of attribute data flows.</returns>
    [HttpGet("data-flows", Name = "GetDataFlows")]
    [ProducesResponseType(typeof(PaginatedResponse<DataFlowHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetDataFlowsAsync([FromQuery] PaginationRequest pagination, [FromQuery] DataFlowFilterRequest filter)
    {
        _logger.LogTrace("Requested attribute data flows (Page: {Page}, PageSize: {PageSize})", pagination.Page, pagination.PageSize);

        var flows = await _application.ConnectedSystems.GetDataFlowsAsync(filter.ToQuery());

        var result = flows
            .AsQueryable()
            .ApplySortAndFilter(pagination)
            .ToPaginatedResponse(pagination);

        return Ok(result);
    }

    #endregion

    #region Synchronisation Rules

    /// <summary>
    /// List Synchronisation Rules
    /// </summary>
    /// <remarks>
    /// Narrow the list with the <c>connectedSystemIds</c>, <c>directions</c>, <c>actionTypes</c> and
    /// <c>statuses</c> facets, each of which is repeatable. Facets combine with AND, values within a
    /// facet combine with OR, and <c>search</c> narrows whatever the facets left.
    /// </remarks>
    /// <param name="pagination">Pagination parameters (page, pageSize, sortBy, sortDirection, filter).</param>
    /// <param name="filter">Connected System, Direction, Action type, Status and free-text filters.</param>
    /// <returns>A paginated list of Synchronisation Rule headers.</returns>
    [HttpGet("sync-rules", Name = "GetSyncRules")]
    [ProducesResponseType(typeof(PaginatedResponse<SyncRuleHeader>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRulesAsync([FromQuery] PaginationRequest pagination, [FromQuery] SyncRuleFilterRequest filter)
    {
        _logger.LogTrace("Requested Synchronisation Rules (Page: {Page}, PageSize: {PageSize})", pagination.Page, pagination.PageSize);

        // Header tier: a list endpoint has no use for each rule's Attribute Flows, Object Matching
        // Rules and schema graph, and the Synchronisation Rule set is small enough to filter in
        // memory through the shared SyncRuleFilter every JIM surface uses.
        var headers = await _application.ConnectedSystems.GetSyncRuleHeadersAsync();
        var syncRuleFilter = filter.ToFilter();
        var filtered = (syncRuleFilter.IsEmpty ? headers : headers.Where(syncRuleFilter.Matches)).AsQueryable();

        var result = filtered
            .ApplySortAndFilter(pagination)
            .ToPaginatedResponse(pagination);

        // What each rule on the page is waiting on: two reads for the whole page, not one per rule.
        await _application.ConnectedSystems.PopulateSyncRuleReviewStateAsync(result.Items.ToList());

        return Ok(result);
    }

    /// <summary>
    /// Get a Synchronisation Rule
    /// </summary>
    /// <param name="id">The unique identifier of the Synchronisation Rule.</param>
    /// <returns>The Synchronisation Rule details including Attribute Flow configuration.</returns>
    [HttpGet("sync-rules/{id:int}", Name = "GetSyncRule")]
    [ProducesResponseType(typeof(SyncRuleHeader), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleAsync(int id)
    {
        _logger.LogTrace("Requested Synchronisation Rule: {Id}", id);
        var rule = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {id} not found."));

        var header = SyncRuleHeader.FromEntity(rule);
        await _application.ConnectedSystems.PopulateSyncRuleReviewStateAsync([header]);
        return Ok(header);
    }

    /// <summary>
    /// Create a Synchronisation Rule
    /// </summary>
    /// <remarks>
    /// For Import rules, set <c>ProjectToMetaverse</c> to true to create Metaverse Objects from imported data. For Export rules, set <c>ProvisionToConnectedSystem</c> to true to create Connected System Objects.
    /// </remarks>
    /// <param name="request">The Synchronisation Rule creation request.</param>
    /// <returns>The created Synchronisation Rule details.</returns>
    /// <response code="201">Synchronisation Rule created successfully. <c>deletionSourceWarning</c> is set when the new rule projects into a
    /// Metaverse Object Type deleted When Authoritative Source Disconnected from a Connected System that is not one of its
    /// authoritative sources; the rule was created regardless. <c>awaitingSynchronisation</c> names the Connected System
    /// Object Type an enabled import rule makes its Connected System's next synchronisation process in full, with how many
    /// objects that is and about how long it takes.</response>
    /// <response code="400">Invalid request or validation failed.</response>
    /// <response code="409">There is already a Synchronisation Rule with that name. Names are unique across JIM, not only within a Connected System, and are compared ignoring case and leading or trailing spaces.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("sync-rules", Name = "CreateSyncRule")]
    [ProducesResponseType(typeof(SyncRuleSaveResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateSyncRuleAsync([FromBody] CreateSyncRuleRequest request)
    {
        _logger.LogInformation("Creating Synchronisation Rule: {Name}", LogSanitiser.Sanitise(request.Name));

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Synchronisation Rule creation");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Verify Connected System exists (Core retrieval — only used as a FK reference on the new
        // Synchronisation Rule; object types are fetched separately below).
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(request.ConnectedSystemId);
        if (connectedSystem == null)
            return BadRequest(ApiErrorResponse.BadRequest($"Connected System with ID {request.ConnectedSystemId} not found."));

        // Get Connected System Object Type
        var csObjectTypes = await _application.ConnectedSystems.GetObjectTypesAsync(request.ConnectedSystemId);
        var csObjectType = csObjectTypes?.FirstOrDefault(t => t.Id == request.ConnectedSystemObjectTypeId);
        if (csObjectType == null)
            return BadRequest(ApiErrorResponse.BadRequest($"Connected System Object Type with ID {request.ConnectedSystemObjectTypeId} not found."));

        // Get Metaverse Object Type
        var mvObjectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(request.MetaverseObjectTypeId, false);
        if (mvObjectType == null)
            return BadRequest(ApiErrorResponse.BadRequest($"Metaverse Object Type with ID {request.MetaverseObjectTypeId} not found."));

        // Each Out-of-Scope Action belongs to one direction; one sent for the other is refused rather than stored unused.
        if (request.OutboundOutOfScopeAction.HasValue && request.Direction != SyncRuleDirection.Export)
            return BadRequest(ApiErrorResponse.BadRequest("OutboundOutOfScopeAction applies only to an export Synchronisation Rule."));
        if (request.InboundOutOfScopeAction.HasValue && request.Direction != SyncRuleDirection.Import)
            return BadRequest(ApiErrorResponse.BadRequest("InboundOutOfScopeAction applies only to an import Synchronisation Rule."));

        if (request.ReEnableOnReturn.HasValue && request.Direction != SyncRuleDirection.Export)
            return BadRequest(ApiErrorResponse.BadRequest("ReEnableOnReturn applies only to an export Synchronisation Rule."));

        // Create the Synchronisation Rule
        var syncRule = new SyncRule
        {
            Name = request.Name,
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description,
            ConnectedSystem = connectedSystem,
            ConnectedSystemId = request.ConnectedSystemId,
            ConnectedSystemObjectType = csObjectType,
            ConnectedSystemObjectTypeId = request.ConnectedSystemObjectTypeId,
            MetaverseObjectType = mvObjectType,
            MetaverseObjectTypeId = request.MetaverseObjectTypeId,
            Direction = request.Direction,
            ProjectToMetaverse = request.ProjectToMetaverse,
            ProvisionToConnectedSystem = request.ProvisionToConnectedSystem,
            Enabled = request.Enabled,
            EnforceState = request.EnforceState,
            OutboundDeprovisionAction = request.OutboundDeprovisionAction ?? OutboundDeprovisionAction.Disconnect,
            InboundOutOfScopeAction = request.InboundOutOfScopeAction ?? InboundOutOfScopeAction.Disconnect,
            OutboundOutOfScopeAction = request.OutboundOutOfScopeAction ?? OutboundOutOfScopeAction.RecallValues,
            ReEnableOnReturn = request.ReEnableOnReturn ?? true
        };

        var apiKey = await GetCurrentApiKeyAsync();
        bool success;
        try
        {
            success = apiKey != null
                ? await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, changeReason: request.ChangeReason)
                : await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, changeReason: request.ChangeReason);
        }
        catch (Exception ex) when (ex is NameConflictException or NameNotUniqueException)
        {
            _logger.LogWarning("Refused to create Synchronisation Rule: {Message}", LogSanitiser.Sanitise(ex.Message));
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create Synchronisation Rule: {Message}", LogSanitiser.Sanitise(ex.Message));
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        if (!success)
        {
            var validationErrors = syncRule.Validate();
            var errorMessage = string.Join("; ", validationErrors.Select(v => v.Message));
            return BadRequest(ApiErrorResponse.BadRequest($"Synchronisation Rule validation failed: {errorMessage}"));
        }

        _logger.LogInformation("Created Synchronisation Rule: {Id} ({Name})", syncRule.Id, LogSanitiser.Sanitise(syncRule.Name));

        // What the save recorded as awaiting synchronisation, with what processing it costs (#2615).
        var awaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync();

        // Retrieve the created Synchronisation Rule. A new rule had no prior projection, so any projection it carries is
        // new and may need the deletion source warning (#1256).
        var created = await _application.ConnectedSystems.GetSyncRuleAsync(syncRule.Id);
        var deletionSourceWarning = await _application.ConnectedSystems.GetSyncRuleDeletionSourceWarningAsync(syncRule, projectedTypeIdBefore: null);
        var createdResponse = SyncRuleSaveResponse.FromSave(created!, syncRule, deletionSourceWarning, awaitingSynchronisation);
        await _application.ConnectedSystems.PopulateSyncRuleReviewStateAsync([createdResponse]);
        return CreatedAtRoute("GetSyncRule", new { id = syncRule.Id }, createdResponse);
    }

    /// <summary>
    /// Update a Synchronisation Rule
    /// </summary>
    /// <param name="id">The unique identifier of the Synchronisation Rule to update.</param>
    /// <param name="request">The update request with new values.</param>
    /// <returns>The updated Synchronisation Rule details.</returns>
    /// <response code="200">Synchronisation Rule updated. <c>warnings</c> lists any non-blocking warnings the save raised
    /// about the rule's Attribute Flows; <c>dependentDerivedFlows</c> names any Attribute Flow deriving a Metaverse
    /// attribute that the update left with a missing input, for example by disabling the rule; <c>deletionSourceWarning</c>
    /// is set when the update takes the rule into projecting into a Metaverse Object Type deleted When Authoritative Source
    /// Disconnected from a Connected System that is not one of its authoritative sources (the update goes ahead
    /// regardless); <c>awaitingSynchronisation</c> names each Connected System Object Type an import rule's change makes its
    /// Connected System's next synchronisation, Delta or Full, process in full, with how many objects that is and about how
    /// long it takes (empty when the change needs none).</response>
    /// <response code="400">Invalid request or validation failed.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="409">Nothing was saved, for one of two reasons. The change stops one or more configuration test cases passing: the body names each case and what it now gives, and sending the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> goes ahead. Or another Synchronisation Rule already has the new name: the body's <c>message</c> says so. Names are compared ignoring case and leading or trailing spaces, so changing only a name's case is allowed.</response>
    [HttpPut("sync-rules/{id:int}", Name = "UpdateSyncRule")]
    [ProducesResponseType(typeof(SyncRuleSaveResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateSyncRuleAsync(int id, [FromBody] UpdateSyncRuleRequest request)
    {
        _logger.LogInformation("Updating Synchronisation Rule: {Id}", id);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Synchronisation Rule update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Get the existing Synchronisation Rule
        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {id} not found."));

        // What the rule projected into before this update, so the deletion source warning (#1256) is raised only when the
        // update takes it into projecting, not on every save of a rule that already did.
        var projectedTypeIdBefore = DeletionSourceAdvisor.GetProjectedMetaverseObjectTypeId(syncRule);

        // Apply updates
        if (!string.IsNullOrEmpty(request.Name))
            syncRule.Name = request.Name;

        // A null Description means "leave unchanged"; an empty or whitespace-only value clears it.
        if (request.Description != null)
            syncRule.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description;

        if (request.Enabled.HasValue)
            syncRule.Enabled = request.Enabled.Value;

        if (request.ProjectToMetaverse.HasValue)
            syncRule.ProjectToMetaverse = request.ProjectToMetaverse.Value;

        if (request.ProvisionToConnectedSystem.HasValue)
            syncRule.ProvisionToConnectedSystem = request.ProvisionToConnectedSystem.Value;

        if (request.EnforceState.HasValue)
            syncRule.EnforceState = request.EnforceState.Value;

        if (request.InboundOutOfScopeAction.HasValue)
            syncRule.InboundOutOfScopeAction = request.InboundOutOfScopeAction.Value;

        if (request.OutboundDeprovisionAction.HasValue)
            syncRule.OutboundDeprovisionAction = request.OutboundDeprovisionAction.Value;

        if (request.OutboundOutOfScopeAction.HasValue)
        {
            if (syncRule.Direction != SyncRuleDirection.Export)
                return BadRequest(ApiErrorResponse.BadRequest("OutboundOutOfScopeAction applies only to an export Synchronisation Rule."));
            syncRule.OutboundOutOfScopeAction = request.OutboundOutOfScopeAction.Value;
        }

        if (request.ReEnableOnReturn.HasValue)
        {
            if (syncRule.Direction != SyncRuleDirection.Export)
                return BadRequest(ApiErrorResponse.BadRequest("ReEnableOnReturn applies only to an export Synchronisation Rule."));
            syncRule.ReEnableOnReturn = request.ReEnableOnReturn.Value;
        }

        var apiKey = await GetCurrentApiKeyAsync();
        bool success;
        try
        {
            success = apiKey != null
                ? await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, changeReason: request.ChangeReason, previewActivityId: request.PreviewActivityId, configurationTestGate: request.ToConfigurationTestGateOptions())
                : await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, changeReason: request.ChangeReason, previewActivityId: request.PreviewActivityId, configurationTestGate: request.ToConfigurationTestGateOptions());
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (Exception ex) when (ex is NameConflictException or NameNotUniqueException)
        {
            _logger.LogWarning("Refused to rename Synchronisation Rule {Id}: {Message}", id, LogSanitiser.Sanitise(ex.Message));
            return Conflict(ApiErrorResponse.Conflict(ex.Message));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update Synchronisation Rule: {Message}", LogSanitiser.Sanitise(ex.Message));
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        if (!success)
        {
            var validationErrors = syncRule.Validate();
            var errorMessage = string.Join("; ", validationErrors.Select(v => v.Message));
            return BadRequest(ApiErrorResponse.BadRequest($"Synchronisation Rule validation failed: {errorMessage}"));
        }

        _logger.LogInformation("Updated Synchronisation Rule: {Id} ({Name})", syncRule.Id, LogSanitiser.Sanitise(syncRule.Name));

        // What the save recorded as awaiting synchronisation, with what processing it costs (#2615).
        var awaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync();

        // Retrieve the updated Synchronisation Rule; the save's warnings and dependants travel on the instance it saved.
        var updated = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        var deletionSourceWarning = await _application.ConnectedSystems.GetSyncRuleDeletionSourceWarningAsync(syncRule, projectedTypeIdBefore);
        var updatedResponse = SyncRuleSaveResponse.FromSave(updated!, syncRule, deletionSourceWarning, awaitingSynchronisation);

        // The save itself may have made the rule's type await synchronisation; say so in the response to it.
        await _application.ConnectedSystems.PopulateSyncRuleReviewStateAsync([updatedResponse]);
        return Ok(updatedResponse);
    }

    /// <summary>
    /// Preview a Synchronisation Rule behaviour change
    /// </summary>
    /// <remarks>
    /// Answers what changing the rule's behaviour toggles would do before anything is saved: how many objects
    /// would stop having an identity created for them, how many would stop having a Connected System Object created, and how many
    /// would be left free to drift from what JIM holds, along with each of their inverses.
    ///
    /// These are the settings whose consequences are hardest to picture, because none of them names a population.
    /// Disabling a rule reads like pausing it, yet every attribute another rule also contributes changes hands; turning
    /// `provisionToConnectedSystem` on reads like granting a capability and is Connected System Object creation at scale.
    ///
    /// Every omitted toggle is taken from the stored rule, exactly as the update endpoint does, so a caller
    /// proposing one change never silently proposes a second.
    ///
    /// `direction` is accepted and refused with a blocking finding rather than evaluated: a saved rule's Attribute
    /// Flow mappings and Object Matching Rules are written for the direction it has, and would all address the
    /// wrong side after a flip. Create a rule in the direction you need instead.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from `GET /previews/{activityId}`, drill-down rows from
    /// `GET /previews/{activityId}/deltas`, and abandon a running preview with `DELETE /previews/{activityId}`.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The proposed behaviour toggles.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/behaviour/preview", Name = "StartSyncRuleBehaviourPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartSyncRuleBehaviourPreviewAsync(int syncRuleId,
        [FromBody] StartSyncRuleBehaviourPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var proposal = request.ToProposal(syncRule);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleBehaviour,
            TargetId = syncRule.Id,
            TargetName = syncRule.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started behaviour-toggle preview {ActivityId} for Synchronisation Rule {Id}",
            result.ActivityId, syncRule.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Preview what changing a Synchronisation Rule's destructive toggles would do
    /// </summary>
    /// <remarks>
    /// Evaluates a proposed Outbound Deprovision Action and/or Inbound Out-of-Scope Action against the rule's
    /// persisted configuration, without saving either: which joined objects the next synchronisation would
    /// disconnect, keep joined, or remove from the target Connected System, and which Metaverse Objects would
    /// become eligible for deletion once the disconnections land.
    ///
    /// This matters because both toggles are silently destructive. Flipping the Deprovisioning Action to Delete
    /// converts every future scope exit into a deletion in the target system; flipping the Out-of-Scope Action to
    /// Disconnect can mass-disconnect joined objects, recalling what they contributed to the Metaverse.
    ///
    /// Saving the change takes effect at the next synchronisation: an import rule's Connected System processes every
    /// object of the rule's Object Type in its next Delta or Full Synchronisation, and an export rule's change is
    /// applied by the review the save flags, at the next synchronisation of any Connected System.
    ///
    /// An omitted or null field previews the stored rule's value, matching the update endpoint's semantics
    /// exactly. Apply the previewed change through <c>PUT sync-rules/{id}</c>.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with
    /// <c>DELETE /previews/{activityId}</c>.
    ///
    /// A toggle the rule's direction never reads (the Outbound Deprovision Action on an import rule, and the
    /// reverse) comes back with a validation finding saying so and no counted impact; that is the answer the
    /// caller asked for, not a reason to refuse the request.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The proposed toggles.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/destructive-toggles/preview", Name = "StartSyncRuleDestructiveTogglesPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartSyncRuleDestructiveTogglesPreviewAsync(int syncRuleId,
        [FromBody] StartSyncRuleDestructiveTogglesPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        // An omitted toggle means "as the rule stands", so a caller proposing one change is never silently
        // proposing a second; the adapter then reports honestly that the unchanged one changes nothing.
        var proposal = new SyncRuleDestructiveToggleProposal(
            request.OutboundDeprovisionAction ?? syncRule.OutboundDeprovisionAction,
            request.InboundOutOfScopeAction ?? syncRule.InboundOutOfScopeAction);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.SynchronisationRule,
            TargetId = syncRule.Id,
            TargetName = syncRule.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started destructive-toggle preview {ActivityId} for Synchronisation Rule {Id}",
            result.ActivityId, syncRule.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Preview what changing a Synchronisation Rule's Scoping Criteria would do
    /// </summary>
    /// <remarks>
    /// Evaluates a proposed set of Scoping Criteria against the rule's persisted configuration, without saving
    /// either: which objects would leave scope and what that costs each of them, which would enter scope and what
    /// would be created for them, and which Metaverse Objects the departures would leave eligible for deletion.
    ///
    /// This matters because a scope change decides which objects a rule manages at all, while what happens to the
    /// ones that leave is decided by a different setting: an import rule's Out-of-Scope Action can disconnect every
    /// object that goes, and an export rule's Deprovisioning Action can delete them from the target system.
    ///
    /// Omitting <c>criteriaGroups</c> (or sending null) previews the rule's stored criteria, matching the update
    /// endpoints' semantics. Sending an EMPTY array is a real and much larger proposal: it removes every criterion,
    /// handing the rule every object of its type. Apply the previewed change through the Scoping Criteria
    /// endpoints, passing the preview's Activity id so the change records what was read before it.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with
    /// <c>DELETE /previews/{activityId}</c>.
    ///
    /// A criterion naming an attribute the rule's direction cannot read comes back as a blocking validation
    /// finding rather than being evaluated around, because a criterion that can never match would silently make
    /// the previewed scope wider than the one described.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The proposed Scoping Criteria.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/scoping-criteria/preview", Name = "StartSyncRuleScopingPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartSyncRuleScopingPreviewAsync(int syncRuleId,
        [FromBody] StartSyncRuleScopingPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var proposal = request.ToProposal(syncRule);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleScope,
            TargetId = syncRule.Id,
            TargetName = syncRule.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started Scoping Criteria preview {ActivityId} for Synchronisation Rule {Id}",
            result.ActivityId, syncRule.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Preview what changing a Synchronisation Rule's Attribute Flow would write
    /// </summary>
    /// <remarks>
    /// Evaluates a proposed set of Attribute Flow mappings against the rule's persisted configuration, without
    /// saving either, and reports per object and per attribute what the values would become.
    ///
    /// This matters because a changed mapping rewrites an attribute on every object the rule manages, on the next
    /// synchronisation, with no statement of what the values become; an Expression that malforms one case in a
    /// thousand is invisible until it has flowed.
    ///
    /// The evaluation is the synchronisation engine's own, run twice per object (once against the stored
    /// configuration, once against the proposal) and diffed, so Attribute Priority, Missing Input Behaviour and
    /// Expression evaluation are the engine's answers rather than this endpoint's reading of the configuration. A
    /// proposed mapping that would lose Attribute Priority comes back as a validation finding: it would be
    /// evaluated and then write nothing, and reporting the values it produces without saying so would be a
    /// confident statement about a write that never happens.
    ///
    /// Omitting <c>mappings</c> (or sending null) previews the rule's stored mappings, matching the update
    /// endpoints' semantics. Sending an EMPTY array is a real proposal: it removes every mapping, so the rule flows
    /// nothing. Note that removing a mapping changes no value on the next synchronisation; inbound flow contributes
    /// what its mappings produce, so a mapping that no longer exists leaves the values it last wrote in place, and
    /// the preview reports that as a finding rather than as a withdrawal.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with
    /// <c>DELETE /previews/{activityId}</c>. Apply the previewed change through the Attribute Flow endpoints,
    /// passing the preview's Activity id so the change records what was read before it.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The proposed Attribute Flow mappings.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/mappings/preview", Name = "StartSyncRuleAttributeFlowPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartSyncRuleAttributeFlowPreviewAsync(int syncRuleId,
        [FromBody] StartSyncRuleAttributeFlowPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var proposal = request.ToProposal(syncRule);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleAttributeFlow,
            TargetId = syncRule.Id,
            TargetName = syncRule.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started Attribute Flow preview {ActivityId} for Synchronisation Rule {Id}",
            result.ActivityId, syncRule.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Get a Synchronisation Rule's initial password configuration
    /// </summary>
    /// <remarks>
    /// Whether JIM sets an initial password on the accounts this rule provisions, and how it generates one.
    /// A rule with nothing configured reports the setting switched off with JIM's defaults, which is how it behaves.
    ///
    /// No password value is ever returned: passwords are generated at the moment they are set and are not stored.
    /// </remarks>
    /// <param name="id">The unique identifier of the Synchronisation Rule.</param>
    /// <response code="200">The initial password configuration.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    [HttpGet("sync-rules/{id:int}/initial-password", Name = "GetSyncRuleInitialPassword")]
    [ProducesResponseType(typeof(SyncRuleInitialPasswordResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSyncRuleInitialPasswordAsync(int id)
    {
        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {id} not found."));

        // The parked work is reported with the settings that caused it: an administrator scripting a check across
        // every rule wants the answer in the response they were already fetching, not a second call per rule.
        var parkedReasons = await _application.InitialPasswords.GetParkedReasonsAsync(id);
        var attention = await _application.InitialPasswords.GetAttentionBySyncRuleAsync([id]);

        return Ok(SyncRuleInitialPasswordResponse.FromEntity(
            syncRule.InitialPassword, parkedReasons, attention.GetValueOrDefault(id)));
    }

    /// <summary>
    /// Update a Synchronisation Rule's initial password configuration
    /// </summary>
    /// <remarks>
    /// Every field is optional; an omitted one leaves the stored value unchanged. Supplying `customPolicy`
    /// replaces the generator settings as a set rather than merging field by field, because they only make
    /// sense together.
    ///
    /// `staticPassword` is write-only: it is encrypted before it is stored and is never returned. Omit it to
    /// leave the stored password as it is. A rule using the `Static` source with no password stored is refused,
    /// because delivery would park every account it provisions.
    ///
    /// Only Export rules that provision can set an initial password: only an account JIM has just created has
    /// never had one, and resetting an existing account's password is not something a Synchronisation Rule does.
    ///
    /// `enableAccount` applies only to accounts whose enabled state no export has written by the time the password is
    /// delivered: where one has (`userAccountControl` on Active Directory and Samba AD), the Attribute Flow decides.
    /// `false` leaves the account as it was created.
    /// </remarks>
    /// <param name="id">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The settings to change.</param>
    /// <response code="200">The updated initial password configuration.</response>
    /// <response code="400">The rule does not provision, or the settings cannot be satisfied.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPut("sync-rules/{id:int}/initial-password", Name = "UpdateSyncRuleInitialPassword")]
    [RequireSecureTransport]
    [ProducesResponseType(typeof(SyncRuleInitialPasswordResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateSyncRuleInitialPasswordAsync(int id, [FromBody] UpdateSyncRuleInitialPasswordRequest request)
    {
        _logger.LogInformation("Updating the initial password configuration of Synchronisation Rule: {Id}", id);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for a Synchronisation Rule initial password update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {id} not found."));

        var configuration = syncRule.InitialPassword ??= new SyncRuleInitialPassword { SyncRuleId = syncRule.Id };

        if (request.Enabled.HasValue)
            configuration.Enabled = request.Enabled.Value;

        if (request.Source.HasValue)
            configuration.Source = request.Source.Value;

        request.CustomPolicy?.ApplyTo(configuration.CustomPolicy);

        if (request.ExpiryBehaviour.HasValue)
            configuration.ExpiryBehaviour = request.ExpiryBehaviour.Value;

        if (request.EnableAccount.HasValue)
            configuration.EnableAccount = request.EnableAccount.Value;

        // Assessed before it is stored, and against the same discovered policy the generator is checked against.
        // One static password goes to every account this rule provisions, so a value the target refuses is not
        // one account's problem, and the administrator sending it is the person who can fix it.
        if (!string.IsNullOrEmpty(request.StaticPassword))
        {
            var suppliedAssessment = _application.PasswordGenerator.AssessSupplied(
                request.StaticPassword,
                await _application.ConnectedSystems.GetPasswordPolicyAsync(syncRule.ConnectedSystemId));

            // The assessment's problems never quote the password, which is what makes them safe to return here.
            if (!suppliedAssessment.IsUsable)
                return BadRequest(ApiErrorResponse.BadRequest(
                    $"This password cannot be used: {string.Join(" ", suppliedAssessment.Problems)}"));

            configuration.StaticPasswordEncryptedValue = _application.InitialPasswords.ProtectStaticPassword(request.StaticPassword);
            configuration.StaticPasswordSetAt = DateTime.UtcNow;
        }

        // Refused rather than silently accepted: a rule that never creates an account has nothing to give a
        // first password to, and storing the setting anyway would have it do nothing while reading as configured.
        if (configuration.Enabled && !(syncRule.Direction == SyncRuleDirection.Export && syncRule.ProvisionToConnectedSystem == true))
            return BadRequest(ApiErrorResponse.BadRequest(
                "An initial password can only be set by an Export Synchronisation Rule that provisions to the Connected System."));

        // Checked here rather than left to fail per account: an unsatisfiable configuration parks every account
        // it touches, and the administrator saving it is the person who can fix it. The same assessment gates
        // the portal's Save, so the two surfaces accept and refuse exactly the same settings.
        var problems = _application.InitialPasswords.AssessConfiguration(
            configuration, await _application.ConnectedSystems.GetPasswordPolicyAsync(syncRule.ConnectedSystemId));

        if (problems.Count > 0)
            return BadRequest(ApiErrorResponse.BadRequest(
                $"These password settings cannot be satisfied: {string.Join(" ", problems)}"));

        var apiKey = await GetCurrentApiKeyAsync();
        bool success;
        try
        {
            success = apiKey != null
                ? await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, changeReason: request.ChangeReason)
                : await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, changeReason: request.ChangeReason);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update the initial password configuration: {Message}", LogSanitiser.Sanitise(ex.Message));
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }

        if (!success)
        {
            var validationErrors = syncRule.Validate();
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Synchronisation Rule validation failed: {string.Join("; ", validationErrors.Select(v => v.Message))}"));
        }

        _logger.LogInformation("Updated the initial password configuration of Synchronisation Rule: {Id}", id);

        var updated = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        return Ok(SyncRuleInitialPasswordResponse.FromEntity(updated!.InitialPassword));
    }

    /// <summary>
    /// Delete a Synchronisation Rule
    /// </summary>
    /// <remarks>
    /// When the rule still contributes Metaverse attribute values, deleting it withdraws them by default: the
    /// rule is disabled immediately and a recall runs as a queued Worker task (re-electing surviving
    /// contributors and staging resulting exports), with the rule deleted as the task's final step; the
    /// response is 202 Accepted with the deletion's Activity id and the affected counts. An export rule's values are
    /// the attributes it wrote to the Connected System Objects it covers alongside other rules: the recall clears them from those
    /// Connected System Objects, except any another rule covering the object still writes, and the counts are of values and
    /// Connected System Objects. Pass <c>keepContributedValues=true</c> to delete the rule immediately and leave the values in
    /// place; nothing will ever recall them. A rule contributing nothing deletes immediately with 204
    /// either way. Use the contributed-values-summary endpoint first to understand the impact. Both responses name, in
    /// <c>dependentDerivedFlows</c>, any Attribute Flow deriving a Metaverse attribute on another Synchronisation Rule
    /// that the deletion leaves with a missing input; the deletion goes ahead regardless.
    /// </remarks>
    /// <param name="id">The unique identifier of the Synchronisation Rule to delete.</param>
    /// <param name="keepContributedValues">True to keep the Metaverse attribute values the rule contributed
    /// (they remain in place with no provenance and are never recalled); false (the default) to recall them
    /// via a queued Worker task before the rule is deleted.</param>
    /// <param name="changeReason">An optional reason for the deletion, recorded against the change history.</param>
    /// <param name="previewActivityId">Optional: the deletion impact preview read before deleting (from <c>POST sync-rules/{syncRuleId}/deletion/preview</c>), recorded on the deletion's Activity so its audit trail says what the deletion was expected to do. Must be a deletion preview of this Synchronisation Rule made with the same <c>keepContributedValues</c> choice. A preview that a later run or configuration change has overtaken is still recorded; the Activity says it was out of date and what overtook it, and the result's <c>warnings</c> say so.</param>
    /// <returns>What the deletion affected when it completed immediately; a tracking response when a recall was queued.</returns>
    /// <response code="200">Synchronisation Rule deleted (keep chosen, or nothing contributed).</response>
    /// <response code="202">A contributed-values recall was queued; the rule is disabled and will be deleted when the recall completes.</response>
    /// <response code="400"><c>previewActivityId</c> is not a deletion impact preview of this Synchronisation Rule made with the same <c>keepContributedValues</c> choice.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpDelete("sync-rules/{id:int}", Name = "DeleteSyncRule")]
    [ProducesResponseType(typeof(SyncRuleDeletionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SyncRuleDeletionQueuedResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteSyncRuleAsync(int id, [FromQuery] bool keepContributedValues = false, [FromQuery] string? changeReason = null,
        [FromQuery] Guid? previewActivityId = null)
    {
        _logger.LogInformation("Deleting Synchronisation Rule: {Id}", id);

        // Get the current user from the JWT claims (may be null for API key auth)
        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for Synchronisation Rule deletion");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Get the Synchronisation Rule
        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {id} not found."));

        // A deletion citing another rule's preview, a preview of a different change, or a preview of the other option
        // would make its audit trail say the administrator was told something they were not. Checked before the rule
        // is disabled or deleted, because deleting it detaches the Activities that name it.
        if (previewActivityId is { } citedPreviewId &&
            !await _application.ConfigurationChangePreviews.IsSyncRulePreviewAsync(citedPreviewId, ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, id, keepContributedValues))
        {
            return BadRequest(ApiErrorResponse.BadRequest(
                $"Activity {citedPreviewId} is not a deletion impact preview of Synchronisation Rule {id} with keepContributedValues={(keepContributedValues ? "true" : "false")}."));
        }

        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.ConnectedSystems.DeleteSyncRuleAsync(syncRule, apiKey, changeReason, recallContributedValues: !keepContributedValues, previewActivityId: previewActivityId)
            : await _application.ConnectedSystems.DeleteSyncRuleAsync(syncRule, initiatedBy, changeReason, recallContributedValues: !keepContributedValues, previewActivityId: previewActivityId);

        // A queued recall means the rule is disabled but not yet deleted: answer 202 with the deletion Activity
        // so the caller can monitor it (the rule is deleted as the task's final step). This is the same
        // queued-work convention the Connected System deletion and Run Profile execution endpoints use.
        if (result.RecallQueued && result.DeletionActivityId.HasValue)
        {
            _logger.LogInformation(
                "Queued a contributed-values recall for Synchronisation Rule {Id}: {ValueCount} value(s) across {ObjectCount} object(s), Activity {ActivityId}",
                id, result.AffectedValueCount, result.AffectedObjectCount, result.DeletionActivityId.Value);

            return AcceptedAtRoute("GetActivity", new { id = result.DeletionActivityId.Value }, new SyncRuleDeletionQueuedResponse
            {
                ActivityId = result.DeletionActivityId.Value,
                RecallActivityId = result.DeletionActivityId.Value,
                AffectedValueCount = result.AffectedValueCount,
                AffectedObjectCount = result.AffectedObjectCount,
                DependentDerivedFlows = result.DependentDerivedFlows,
                Warnings = [.. result.Warnings]
            });
        }

        _logger.LogInformation("Deleted Synchronisation Rule: {Id}", id);

        return Ok(new SyncRuleDeletionResponse
        {
            AffectedValueCount = result.AffectedValueCount,
            AffectedObjectCount = result.AffectedObjectCount,
            DependentDerivedFlows = result.DependentDerivedFlows,
            Warnings = [.. result.Warnings]
        });
    }

    /// <summary>
    /// Preview what deleting a Synchronisation Rule would do
    /// </summary>
    /// <remarks>
    /// Answers what deleting the Synchronisation Rule would do, without deleting it. Deleting an import rule
    /// withdraws, or with <c>keepContributedValues</c> keeps, the Metaverse attribute values it contributed: the preview
    /// reports which values would be re-elected to another contributor or cleared, what every other Connected System
    /// would then be sent, which Metaverse Objects would become eligible for deletion, and any objects the recall would
    /// hold back (the deletion would then stop and leave the rule disabled). Deleting an export rule withdraws the
    /// changes it has queued and recalls the values it wrote to the Connected System Objects it covers, except any
    /// another rule still writes; the preview names each Connected System Object affected and reports any left managed
    /// by no export rule. The evaluation is the deletion's own, run read-only, so it cannot disagree with what the
    /// deletion then does.
    ///
    /// Pass the same <c>keepContributedValues</c> choice you will delete with: the two options do different things, so
    /// a deletion is only accepted against a preview of the option it uses.
    ///
    /// Evaluation is asynchronous. This returns as soon as the request has been validated, with the Activity id to
    /// poll; read progress and results from <c>GET /previews/{activityId}</c>, drill-down rows from
    /// <c>GET /previews/{activityId}/deltas</c>, and abandon a running preview with <c>DELETE /previews/{activityId}</c>.
    /// Pass the Activity id as <c>previewActivityId</c> when deleting the rule, so the deletion's Activity records
    /// what the deletion was expected to do.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">Optional: whether to preview keeping the contributed values, and how much drill-down detail to keep.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/deletion/preview", Name = "StartSyncRuleDeletionPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartSyncRuleDeletionPreviewAsync(int syncRuleId,
        [FromBody] StartSyncRuleDeletionPreviewRequest? request)
    {
        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            TargetId = syncRule.Id,
            TargetName = syncRule.Name,
            ProposedConfiguration = new SyncRuleDeletionProposal(request?.KeepContributedValues ?? false),
            DeltaPersistence = request?.DeltaPersistence ?? ConfigurationChangePreviewDeltaPersistence.Capped,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started deletion impact preview {ActivityId} for Synchronisation Rule {Id}",
            result.ActivityId, syncRule.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Get a summary of the Metaverse attribute values a Synchronisation Rule contributes
    /// </summary>
    /// <remarks>
    /// Quantifies the values the Synchronisation Rule's Attribute Flow mappings currently contribute to the
    /// Metaverse: per-attribute value and object counts plus totals. Use it before deleting the rule to
    /// understand what a recall would withdraw, or what a keep would leave in place with no provenance.
    /// Count queries only; no value rows are materialised. For an export rule it also reports how many Connected System
    /// Objects the rule manages, and how many of those another export rule would take over on deletion; the rest stay
    /// joined, managed by no export rule, and are never deprovisioned.
    /// </remarks>
    /// <param name="id">The unique identifier of the Synchronisation Rule.</param>
    /// <returns>The contributed-values summary.</returns>
    /// <response code="200">The summary (empty when the rule contributes nothing).</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("sync-rules/{id:int}/contributed-values-summary", Name = "GetSyncRuleContributedValuesSummary")]
    [ProducesResponseType(typeof(ContributedValuesSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleContributedValuesSummaryAsync(int id)
    {
        _logger.LogTrace("Requested the contributed-values summary for Synchronisation Rule: {Id}", id);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(id);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {id} not found."));

        var summary = await _application.ConnectedSystems.GetSyncRuleContributedValuesSummaryAsync(id);
        return Ok(ContributedValuesSummaryDto.FromModel(summary));
    }

    #endregion

    #region Configuration Change History

    /// <summary>
    /// List the change history for a Synchronisation Rule.
    /// </summary>
    /// <param name="id">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="pagination">Pagination parameters.</param>
    /// <returns>A paged list of change-history entries, newest version first, each with a one-line summary.</returns>
    /// <response code="200">Change history returned (empty if the rule has no recorded configuration changes).</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("sync-rules/{id:int}/change-history", Name = "GetSyncRuleChangeHistory")]
    [ProducesResponseType(typeof(PaginatedResponse<ConfigurationChangeHistoryItem>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleChangeHistoryAsync(int id, [FromQuery] PaginationRequest pagination)
    {
        var result = await _application.ChangeHistory.GetConfigurationChangeHistoryAsync(ActivityTargetType.SynchronisationRule, id, pagination.Page, pagination.PageSize);
        return Ok(PaginatedResponse<ConfigurationChangeHistoryItem>.Create(result.Results, result.TotalResults, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// Get a single version of a Synchronisation Rule's change history, with its snapshot and the diff against the previous version.
    /// </summary>
    /// <param name="id">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="changeVersion">The per-object change version to retrieve.</param>
    /// <returns>The change detail: metadata, the redacted snapshot, and the diff against the previous version.</returns>
    /// <response code="200">The change detail.</response>
    /// <response code="404">No change with that version was found for the rule.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("sync-rules/{id:int}/change-history/{changeVersion:int}", Name = "GetSyncRuleChange")]
    [ProducesResponseType(typeof(ConfigurationChangeDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleChangeAsync(int id, int changeVersion)
    {
        var detail = await _application.ChangeHistory.GetConfigurationChangeAsync(ActivityTargetType.SynchronisationRule, id, changeVersion);
        if (detail == null)
            return NotFound(ApiErrorResponse.NotFound($"No change history found for Synchronisation Rule {id} version {changeVersion}."));
        return Ok(detail);
    }

    /// <summary>
    /// Compare two versions of a Synchronisation Rule's configuration.
    /// </summary>
    /// <param name="id">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="fromVersion">The earlier version to compare from.</param>
    /// <param name="toVersion">The later version to compare to.</param>
    /// <returns>The structured diff of the later version against the earlier.</returns>
    /// <response code="200">The diff.</response>
    /// <response code="404">One of the requested versions was not found for the rule.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("sync-rules/{id:int}/change-history/compare", Name = "CompareSyncRuleChanges")]
    [ProducesResponseType(typeof(ConfigurationDiff), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CompareSyncRuleChangesAsync(int id, [FromQuery] int fromVersion, [FromQuery] int toVersion)
    {
        var diff = await _application.ChangeHistory.CompareConfigurationChangesAsync(ActivityTargetType.SynchronisationRule, id, fromVersion, toVersion);
        if (diff == null)
            return NotFound(ApiErrorResponse.NotFound($"Could not compare versions {fromVersion} and {toVersion} for Synchronisation Rule {id}."));
        return Ok(diff);
    }

    /// <summary>
    /// List the change history for a Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="pagination">Pagination parameters.</param>
    /// <returns>A paged list of change-history entries, newest version first, each with a one-line summary.</returns>
    /// <response code="200">Change history returned (empty if the Connected System has no recorded configuration changes).</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/change-history", Name = "GetConnectedSystemChangeHistory")]
    [ProducesResponseType(typeof(PaginatedResponse<ConfigurationChangeHistoryItem>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemChangeHistoryAsync(int connectedSystemId, [FromQuery] PaginationRequest pagination)
    {
        var result = await _application.ChangeHistory.GetConfigurationChangeHistoryAsync(ActivityTargetType.ConnectedSystem, connectedSystemId, pagination.Page, pagination.PageSize);
        return Ok(PaginatedResponse<ConfigurationChangeHistoryItem>.Create(result.Results, result.TotalResults, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// Get a single version of a Connected System's change history, with its snapshot and the diff against the previous version.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="changeVersion">The per-object change version to retrieve.</param>
    /// <returns>The change detail: metadata, the redacted snapshot, and the diff against the previous version.</returns>
    /// <response code="200">The change detail.</response>
    /// <response code="404">No change with that version was found for the Connected System.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/change-history/{changeVersion:int}", Name = "GetConnectedSystemChange")]
    [ProducesResponseType(typeof(ConfigurationChangeDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectedSystemChangeAsync(int connectedSystemId, int changeVersion)
    {
        var detail = await _application.ChangeHistory.GetConfigurationChangeAsync(ActivityTargetType.ConnectedSystem, connectedSystemId, changeVersion);
        if (detail == null)
            return NotFound(ApiErrorResponse.NotFound($"No change history found for Connected System {connectedSystemId} version {changeVersion}."));
        return Ok(detail);
    }

    /// <summary>
    /// Compare two versions of a Connected System's configuration.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="fromVersion">The earlier version to compare from.</param>
    /// <param name="toVersion">The later version to compare to.</param>
    /// <returns>The structured diff of the later version against the earlier.</returns>
    /// <response code="200">The diff.</response>
    /// <response code="404">One of the requested versions was not found for the Connected System.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/change-history/compare", Name = "CompareConnectedSystemChanges")]
    [ProducesResponseType(typeof(ConfigurationDiff), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CompareConnectedSystemChangesAsync(int connectedSystemId, [FromQuery] int fromVersion, [FromQuery] int toVersion)
    {
        var diff = await _application.ChangeHistory.CompareConfigurationChangesAsync(ActivityTargetType.ConnectedSystem, connectedSystemId, fromVersion, toVersion);
        if (diff == null)
            return NotFound(ApiErrorResponse.NotFound($"Could not compare versions {fromVersion} and {toVersion} for Connected System {connectedSystemId}."));
        return Ok(diff);
    }

    /// <summary>
    /// List the change history for a Connector Definition.
    /// </summary>
    /// <param name="id">The unique identifier of the Connector Definition.</param>
    /// <param name="pagination">Pagination parameters.</param>
    /// <returns>A paged list of change-history entries, newest version first, each with a one-line summary.</returns>
    /// <response code="200">Change history returned (empty if the Connector Definition has no recorded configuration changes).</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connector-definitions/{id:int}/change-history", Name = "GetConnectorDefinitionChangeHistory")]
    [ProducesResponseType(typeof(PaginatedResponse<ConfigurationChangeHistoryItem>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectorDefinitionChangeHistoryAsync(int id, [FromQuery] PaginationRequest pagination)
    {
        var result = await _application.ChangeHistory.GetConfigurationChangeHistoryAsync(ActivityTargetType.ConnectorDefinition, id, pagination.Page, pagination.PageSize);
        return Ok(PaginatedResponse<ConfigurationChangeHistoryItem>.Create(result.Results, result.TotalResults, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// Get a single version of a Connector Definition's change history, with its snapshot and the diff against the previous version.
    /// </summary>
    /// <param name="id">The unique identifier of the Connector Definition.</param>
    /// <param name="changeVersion">The per-object change version to retrieve.</param>
    /// <returns>The change detail: metadata, the redacted snapshot, and the diff against the previous version.</returns>
    /// <response code="200">The change detail.</response>
    /// <response code="404">No change with that version was found for the Connector Definition.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connector-definitions/{id:int}/change-history/{changeVersion:int}", Name = "GetConnectorDefinitionChange")]
    [ProducesResponseType(typeof(ConfigurationChangeDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetConnectorDefinitionChangeAsync(int id, int changeVersion)
    {
        var detail = await _application.ChangeHistory.GetConfigurationChangeAsync(ActivityTargetType.ConnectorDefinition, id, changeVersion);
        if (detail == null)
            return NotFound(ApiErrorResponse.NotFound($"No change history found for Connector Definition {id} version {changeVersion}."));
        return Ok(detail);
    }

    /// <summary>
    /// Compare two versions of a Connector Definition's configuration.
    /// </summary>
    /// <param name="id">The unique identifier of the Connector Definition.</param>
    /// <param name="fromVersion">The earlier version to compare from.</param>
    /// <param name="toVersion">The later version to compare to.</param>
    /// <returns>The structured diff of the later version against the earlier.</returns>
    /// <response code="200">The diff.</response>
    /// <response code="404">One of the requested versions was not found for the Connector Definition.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("connector-definitions/{id:int}/change-history/compare", Name = "CompareConnectorDefinitionChanges")]
    [ProducesResponseType(typeof(ConfigurationDiff), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CompareConnectorDefinitionChangesAsync(int id, [FromQuery] int fromVersion, [FromQuery] int toVersion)
    {
        var diff = await _application.ChangeHistory.CompareConfigurationChangesAsync(ActivityTargetType.ConnectorDefinition, id, fromVersion, toVersion);
        if (diff == null)
            return NotFound(ApiErrorResponse.NotFound($"Could not compare versions {fromVersion} and {toVersion} for Connector Definition {id}."));
        return Ok(diff);
    }

    #endregion

    #region Synchronisation Rule Mappings

    /// <summary>
    /// List Attribute Flow Mappings for a Synchronisation Rule
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <returns>A list of Attribute Flow Mappings.</returns>
    [HttpGet("sync-rules/{syncRuleId:int}/mappings", Name = "GetSyncRuleMappings")]
    [ProducesResponseType(typeof(IEnumerable<SyncRuleMappingDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleMappingsAsync(int syncRuleId)
    {
        _logger.LogTrace("Requested mappings for Synchronisation Rule: {Id}", syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var mappings = await _application.ConnectedSystems.GetSyncRuleMappingsAsync(syncRuleId);
        var dtos = mappings.Select(SyncRuleMappingDto.FromEntity).ToList();
        AttachDerivedFlowInfo(dtos, await _application.ConnectedSystems.GetDerivedFlowStepsAsync(syncRule));
        await AttachRetiredValueCountsAsync(dtos);
        await AttachGeneratedValueParticipantsAsync(dtos, mappings, syncRule.ConnectedSystemId);
        await AttachGeneratedValueBuiltValuesAsync(dtos, mappings, syncRule);
        return Ok(dtos);
    }

    /// <summary>
    /// Get an Attribute Flow Mapping
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="mappingId">The unique identifier of the mapping.</param>
    /// <returns>The Attribute Flow Mapping details.</returns>
    [HttpGet("sync-rules/{syncRuleId:int}/mappings/{mappingId:int}", Name = "GetSyncRuleMapping")]
    [ProducesResponseType(typeof(SyncRuleMappingDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleMappingAsync(int syncRuleId, int mappingId)
    {
        _logger.LogTrace("Requested mapping {MappingId} for Synchronisation Rule: {SyncRuleId}", mappingId, syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var mapping = await _application.ConnectedSystems.GetSyncRuleMappingAsync(mappingId);
        if (mapping == null || mapping.SyncRule?.Id != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} not found in Synchronisation Rule {syncRuleId}."));

        var dto = SyncRuleMappingDto.FromEntity(mapping);
        AttachDerivedFlowInfo([dto], await _application.ConnectedSystems.GetDerivedFlowStepsAsync(syncRule));
        await AttachRetiredValueCountsAsync([dto]);
        await AttachGeneratedValueParticipantsAsync([dto], [mapping], syncRule.ConnectedSystemId);
        await AttachGeneratedValueBuiltValuesAsync([dto], [mapping], syncRule);
        return Ok(dto);
    }

    /// <summary>
    /// Fills each generated mapping's <see cref="SyncRuleMappingGenerationDto.Participants"/> (#242, release 3): the
    /// Connected Systems its value is exported to and how each is checked, read once for all of them.
    /// </summary>
    private async Task AttachGeneratedValueParticipantsAsync(IReadOnlyList<SyncRuleMappingDto> dtos, IReadOnlyCollection<SyncRuleMapping> mappings, int hostConnectedSystemId)
    {
        if (dtos.All(d => d.Generation == null))
            return;

        var participants = await _application.ConnectedSystems.GetGeneratedValueParticipantsAsync(mappings, hostConnectedSystemId);
        foreach (var dto in dtos.Where(d => d.Generation != null))
            dto.Generation!.Participants = (participants.GetValueOrDefault(dto.Id) ?? []).Select(GeneratedValueParticipantDto.FromModel).ToList();
    }

    /// <summary>
    /// Fills each Expression mapping's <see cref="SyncRuleMappingDto.BuiltFromGeneratedValue"/> and each import-mode
    /// generated mapping's <see cref="SyncRuleMappingGenerationDto.BuiltValues"/> (Generated Value Forms, #2023).
    /// </summary>
    private async Task AttachGeneratedValueBuiltValuesAsync(IReadOnlyList<SyncRuleMappingDto> dtos, IReadOnlyCollection<SyncRuleMapping> mappings, SyncRule syncRule)
    {
        var builtFrom = await _application.ConnectedSystems.GetBuiltFromGeneratedValuesAsync(syncRule, mappings);
        foreach (var dto in dtos)
            dto.BuiltFromGeneratedValue = builtFrom.TryGetValue(dto.Id, out var described) ? GeneratedValueBuiltValueDto.FromModel(described) : null;

        if (dtos.All(d => d.Generation == null))
            return;

        var builtValues = await _application.ConnectedSystems.GetValuesBuiltFromGeneratedValuesAsync(syncRule, mappings);
        foreach (var dto in dtos.Where(d => d.Generation != null && builtValues.ContainsKey(d.Id)))
            dto.Generation!.BuiltValues = builtValues[dto.Id].Select(GeneratedValueBuiltValueDto.FromModel).ToList();
    }

    /// <summary>
    /// Fills each generated mapping's <see cref="SyncRuleMappingGenerationDto.RetiredValueCount"/> from one grouped
    /// count of the retired values register (#242, Phase 6), however many mappings there are.
    /// </summary>
    private async Task AttachRetiredValueCountsAsync(IReadOnlyList<SyncRuleMappingDto> dtos)
    {
        var generated = dtos.Where(d => d.Generation != null).ToList();
        if (generated.Count == 0)
            return;

        var counts = await _application.UniqueValues.GetRetiredValueCountsAsync(
            generated.Where(d => d.TargetMetaverseAttributeId.HasValue).Select(d => d.TargetMetaverseAttributeId!.Value).Distinct().ToList(),
            generated.Where(d => d.TargetConnectedSystemAttributeId.HasValue).Select(d => d.TargetConnectedSystemAttributeId!.Value).Distinct().ToList());

        foreach (var dto in generated)
        {
            dto.Generation!.RetiredValueCount = counts
                .Where(c => (dto.TargetMetaverseAttributeId.HasValue && c.MetaverseAttributeId == dto.TargetMetaverseAttributeId)
                    || (dto.TargetConnectedSystemAttributeId.HasValue && c.ConnectedSystemObjectTypeAttributeId == dto.TargetConnectedSystemAttributeId))
                .Sum(c => c.Count);
        }
    }

    /// <summary>
    /// List a Connected System attribute's retired generated values
    /// </summary>
    /// <remarks>
    /// The retired values register for an attribute an export Attribute Flow generates (Unique Value Generation):
    /// values JIM issued for it and will never issue again, whichever flow generates it, newest first. Optionally
    /// narrowed by <c>search</c>, matched case-insensitively against the value and the name of the object that held
    /// it. Read-only: the only way to forget retired values is "Start again" on a Sequence flow.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Connected System Object Type.</param>
    /// <param name="attributeId">The unique identifier of the attribute.</param>
    /// <param name="pagination">Pagination parameters (page, pageSize).</param>
    /// <param name="search">Optional text to match against the value or the holder's name.</param>
    /// <response code="200">A page of the attribute's retired values.</response>
    /// <response code="404">Connected System, Object Type or attribute not found.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}/attributes/{attributeId:int}/retired-generated-values", Name = "GetRetiredGeneratedValuesForConnectedSystemAttribute")]
    [ProducesResponseType(typeof(PaginatedResponse<RetiredGeneratedValueDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetRetiredGeneratedValuesForConnectedSystemAttributeAsync(
        int connectedSystemId, int objectTypeId, int attributeId, [FromQuery] PaginationRequest pagination, [FromQuery] string? search = null)
    {
        _logger.LogTrace("Requested retired generated values for attribute {AttributeId} of Connected System {SystemId}", attributeId, connectedSystemId);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var attribute = await _application.ConnectedSystems.GetAttributeAsync(attributeId);
        if (attribute == null ||
            attribute.ConnectedSystemObjectType.Id != objectTypeId ||
            attribute.ConnectedSystemObjectType.ConnectedSystemId != connectedSystemId)
        {
            return NotFound(ApiErrorResponse.NotFound($"Attribute with ID {attributeId} not found in object type {objectTypeId} of Connected System {connectedSystemId}."));
        }

        var (items, total) = await _application.UniqueValues.GetRetiredValuesAsync(
            null, attributeId, search, pagination.Skip, pagination.PageSize, includeTotalCount: true);

        return Ok(PaginatedResponse<RetiredGeneratedValueDto>.Create(
            items.Select(RetiredGeneratedValueDto.FromModel), total ?? 0, pagination.Page, pagination.PageSize));
    }

    /// <summary>
    /// Create an Attribute Flow Mapping
    /// </summary>
    /// <remarks>
    /// For Import rules, specify <c>TargetMetaverseAttributeId</c> and source <c>ConnectedSystemAttributeIds</c>. For Export rules, specify <c>TargetConnectedSystemAttributeId</c> and source <c>MetaverseAttributeIds</c>.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The mapping creation request.</param>
    /// <returns>The created Attribute Flow Mapping.</returns>
    /// <response code="201">Mapping created successfully. The response's <c>warnings</c> lists any non-blocking warnings the save raised,
    /// and its <c>awaitingSynchronisation</c> the Connected System Object Type an import mapping makes its Connected System's next
    /// synchronisation process in full, with how many objects that is and about how long it takes.</response>
    /// <response code="400">Invalid request or validation failed.</response>
    /// <response code="404">Synchronisation Rule or referenced Attributes not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/mappings", Name = "CreateSyncRuleMapping")]
    [ProducesResponseType(typeof(SyncRuleMappingDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateSyncRuleMappingAsync(int syncRuleId, [FromBody] CreateSyncRuleMappingRequest request)
    {
        _logger.LogInformation("Creating mapping for Synchronisation Rule: {SyncRuleId}", syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for mapping creation");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        // Create the mapping using FK ID and nav property (nav property needed for validation;
        // cleared before save by ClearMappingNavigationProperties)
        var mapping = new SyncRuleMapping
        {
            SyncRule = syncRule,
            SyncRuleId = syncRule.Id
        };

        // Validate and set target attribute based on direction
        if (syncRule.Direction == SyncRuleDirection.Import)
        {
            if (!request.TargetMetaverseAttributeId.HasValue)
                return BadRequest(ApiErrorResponse.BadRequest("TargetMetaverseAttributeId is required for import rules."));

            var mvAttr = await _application.Metaverse.GetMetaverseAttributeAsync(request.TargetMetaverseAttributeId.Value);
            if (mvAttr == null)
                return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {request.TargetMetaverseAttributeId} not found."));

            mapping.TargetMetaverseAttributeId = mvAttr.Id;
            mapping.TargetMetaverseAttribute = mvAttr;

            // Inbound value processing applies to import mappings only (#843). The entity carries the
            // defaults (TreatWhitespaceAsNoValue / None); only override when the request supplies a value.
            if (request.InboundValueProcessing.HasValue)
                mapping.InboundValueProcessing = request.InboundValueProcessing.Value;
            if (request.CaseNormalisation.HasValue)
                mapping.CaseNormalisation = request.CaseNormalisation.Value;

            // "Null is a value" is a property of this mapping (#91), set at creation. Priority is left at its
            // safe-addition default (int.MaxValue) so the new contribution never wins until ordered via the
            // attribute-priority-order endpoint.
            if (request.NullIsValue.HasValue)
                mapping.NullIsValue = request.NullIsValue.Value;
        }
        else // Export
        {
            if (!request.TargetConnectedSystemAttributeId.HasValue)
                return BadRequest(ApiErrorResponse.BadRequest("TargetConnectedSystemAttributeId is required for export rules."));

            var csAttr = await _application.ConnectedSystems.GetAttributeAsync(request.TargetConnectedSystemAttributeId.Value);
            if (csAttr == null)
                return NotFound(ApiErrorResponse.NotFound($"Connected System attribute with ID {request.TargetConnectedSystemAttributeId} not found."));

            // Verify attribute belongs to the Synchronisation Rule's object type
            if (csAttr.ConnectedSystemObjectType.Id != syncRule.ConnectedSystemObjectTypeId)
                return BadRequest(ApiErrorResponse.BadRequest($"Attribute {csAttr.Name} does not belong to the Synchronisation Rule's object type."));

            if (CredentialAttributes.IsCredentialAttribute(csAttr.Name))
                return BadRequest(ApiErrorResponse.BadRequest(CredentialAttributeFlowRejection(csAttr.Name)));

            mapping.TargetConnectedSystemAttributeId = csAttr.Id;
            mapping.TargetConnectedSystemAttribute = csAttr;

            // Initial Export Only applies to export mappings only (#223). The entity default is false;
            // only override when the request supplies a value.
            if (request.InitialExportOnly.HasValue)
                mapping.InitialExportOnly = request.InitialExportOnly.Value;
        }

        // Add sources
        foreach (var sourceRequest in request.Sources)
        {
            var source = new SyncRuleMappingSource
            {
                Order = sourceRequest.Order
            };

            // Check if this is an expression-based source
            if (!string.IsNullOrWhiteSpace(sourceRequest.Expression))
            {
                // Expression-based source: refuse one that does not parse before anything is built from it, with the
                // documented "Invalid expression:" message. The application layer checks it again on save
                // (AttributeFlowExpressionValidator, #2055 Phase 3); both use IExpressionEvaluator.Validate, and if the two
                // ever disagree on whether an expression parses, the application layer's check is the one that holds.
                var validationResult = _expressionEvaluator.Validate(sourceRequest.Expression);
                if (!validationResult.IsValid)
                    return BadRequest(ApiErrorResponse.BadRequest($"Invalid expression: {validationResult.ErrorMessage}"));

                source.Expression = sourceRequest.Expression;

                // Missing Input Behaviour applies to expression sources only: an attribute source has no inputs to
                // be missing. Left at the entity default (EvaluateAnyway) when the request omits it, so an existing
                // caller's mappings behave exactly as they did.
                if (sourceRequest.MissingInputBehaviour.HasValue)
                    source.MissingInputBehaviour = sourceRequest.MissingInputBehaviour.Value;
            }
            else if (syncRule.Direction == SyncRuleDirection.Import)
            {
                // Attribute-based import source
                if (!sourceRequest.ConnectedSystemAttributeId.HasValue)
                    return BadRequest(ApiErrorResponse.BadRequest("ConnectedSystemAttributeId or Expression is required for import rule sources."));

                var csAttr = await _application.ConnectedSystems.GetAttributeAsync(sourceRequest.ConnectedSystemAttributeId.Value);
                if (csAttr == null)
                    return NotFound(ApiErrorResponse.NotFound($"Connected System attribute with ID {sourceRequest.ConnectedSystemAttributeId} not found."));

                // Verify attribute belongs to the Synchronisation Rule's object type
                if (csAttr.ConnectedSystemObjectType.Id != syncRule.ConnectedSystemObjectTypeId)
                    return BadRequest(ApiErrorResponse.BadRequest($"Attribute {csAttr.Name} does not belong to the Synchronisation Rule's object type."));

                if (CredentialAttributes.IsCredentialAttribute(csAttr.Name))
                    return BadRequest(ApiErrorResponse.BadRequest(CredentialAttributeFlowRejection(csAttr.Name)));

                source.ConnectedSystemAttributeId = csAttr.Id;
                source.ConnectedSystemAttribute = csAttr;
            }
            else // Export
            {
                // Expression-based or attribute-based export source
                if (!sourceRequest.MetaverseAttributeId.HasValue && string.IsNullOrWhiteSpace(sourceRequest.Expression))
                    return BadRequest(ApiErrorResponse.BadRequest("MetaverseAttributeId or Expression is required for export rule sources."));

                // If attribute-based, validate the attribute exists
                if (sourceRequest.MetaverseAttributeId.HasValue)
                {
                    var mvAttr = await _application.Metaverse.GetMetaverseAttributeAsync(sourceRequest.MetaverseAttributeId.Value);
                    if (mvAttr == null)
                        return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {sourceRequest.MetaverseAttributeId} not found."));

                    source.MetaverseAttributeId = mvAttr.Id;
                    source.MetaverseAttribute = mvAttr;
                }
                // Expression is already set on source from sourceRequest.Expression above
            }

            mapping.Sources.Add(source);
        }

        // Enabled applies to import and export mappings alike (#1537 create-disabled parity: the portal could
        // already create a mapping disabled). The entity default is true; only override when the request
        // supplies a value.
        if (request.Enabled.HasValue)
            mapping.Enabled = request.Enabled.Value;

        // Keep unique (#2023) defaults to true on the entity; the application layer refuses it switched off on a
        // mapping it cannot apply to.
        if (request.KeepUnique.HasValue)
            mapping.KeepUnique = request.KeepUnique.Value;

        // "Generated Value" (Unique Value Generation, #242, Phase 3): the presence of this row is what makes
        // GetSourceType() return GeneratedMapping. Allowed on both import and export rules; server-side
        // validation (SyncRuleMappingGenerationValidator, run inside CreateSyncRuleMappingAsync below) decides
        // whether the token kind, target attribute type and sources actually agree with each other.
        if (request.Generation != null)
            mapping.Generation = request.Generation.ToEntity();

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateSyncRuleMappingAsync(mapping, apiKey);
            else
                await _application.ConnectedSystems.CreateSyncRuleMappingAsync(mapping, initiatedBy);

            _logger.LogInformation("Created mapping {MappingId} for Synchronisation Rule {SyncRuleId}", mapping.Id, syncRuleId);

            // What the save recorded as awaiting synchronisation, with what processing it costs (#2615).
            var awaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync();

            // Retrieve the created mapping to get all populated fields
            var created = await _application.ConnectedSystems.GetSyncRuleMappingAsync(mapping.Id);
            var dto = SyncRuleMappingDto.FromEntity(created!);
            dto.AwaitingSynchronisation = awaitingSynchronisation;
            // The reloaded copy carries no in-memory state, so a save-time sequence skip (plan decision 3) is
            // reported from the original, saved instance the server stamped it on.
            if (dto.Generation != null)
                dto.Generation.SequenceSkippedAhead = mapping.Generation?.SequenceSkippedAhead is { } skip
                    ? new SequenceSkippedAheadDto { From = skip.From, To = skip.To }
                    : null;
            // Likewise the save's non-blocking warnings (#1750), stamped on the saved instance, not the reloaded one.
            dto.Warnings = mapping.SaveWarnings.ToList();
            await AttachGeneratedValueParticipantsAsync([dto], [created!], syncRule.ConnectedSystemId);
            await AttachGeneratedValueBuiltValuesAsync([dto], [created!], syncRule);
            // Only a mapping reading mv["..."] can be a derived flow, so nothing is looked up for any other.
            if (DerivedFlowGraph.ReadsMetaverse(mapping))
                AttachDerivedFlowInfo([dto], await _application.ConnectedSystems.GetDerivedFlowStepsAsync(syncRuleId));
            return CreatedAtRoute("GetSyncRuleMapping", new { syncRuleId, mappingId = mapping.Id }, dto);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create Synchronisation Rule mapping: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Sets each mapping response's <see cref="SyncRuleMappingDto.Derived"/> from the Application layer's step facts,
    /// which carry an entry only for Metaverse-Derived Attribute Flows.
    /// </summary>
    private static void AttachDerivedFlowInfo(IEnumerable<SyncRuleMappingDto> dtos, IReadOnlyDictionary<int, DerivedFlowStepInfo> steps)
    {
        foreach (var dto in dtos)
            dto.Derived = steps.TryGetValue(dto.Id, out var info) ? DerivedFlowInfoDto.FromModel(info) : null;
    }

    /// <summary>
    /// The rejection message used whenever an Attribute Flow names a credential attribute as its source or target.
    /// </summary>
    private static string CredentialAttributeFlowRejection(string attributeName)
    {
        return $"Attribute '{attributeName}' holds credential material and cannot be used in an Attribute Flow. " +
               "Passwords are synchronised through JIM's dedicated password channel, which writes to the Connected System without ever reading the value back into the Metaverse.";
    }

    /// <summary>
    /// Update an Attribute Flow Mapping's settings
    /// </summary>
    /// <remarks>
    /// Changes how an existing Attribute Flow behaves, leaving what it reads and writes alone. Omit a field to
    /// leave that setting as it is. Retargeting a mapping, or swapping its source between an attribute and an
    /// Expression, is not supported here: delete the mapping and create it again.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="mappingId">The unique identifier of the mapping to update.</param>
    /// <param name="request">The settings to change.</param>
    /// <returns>The updated mapping.</returns>
    /// <response code="200">Returns the updated mapping; its <c>warnings</c> lists any non-blocking warnings the save raised,
    /// and its <c>dependentDerivedFlows</c> any Attribute Flow deriving a Metaverse attribute that the update left with a
    /// missing input (the update goes ahead regardless). Its <c>awaitingSynchronisation</c> names the Connected System Object
    /// Type an import mapping's change makes its Connected System's next synchronisation process in full, with how many
    /// objects that is and about how long it takes.</response>
    /// <response code="400">The request named no setting, named one that does not apply to this mapping, carried an invalid Expression,
    /// or excluded a Connected System the generated value is not exported to unchanged (the message names it).</response>
    /// <response code="404">Synchronisation Rule or mapping not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPatch("sync-rules/{syncRuleId:int}/mappings/{mappingId:int}", Name = "UpdateSyncRuleMapping")]
    [ProducesResponseType(typeof(SyncRuleMappingDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateSyncRuleMappingAsync(int syncRuleId, int mappingId, [FromBody] UpdateSyncRuleMappingRequest request)
    {
        _logger.LogInformation("Updating mapping {MappingId} for Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for mapping update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var existing = await _application.ConnectedSystems.GetSyncRuleMappingAsync(mappingId);
        if (existing == null || (existing.SyncRule?.Id ?? existing.SyncRuleId) != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} not found in Synchronisation Rule {syncRuleId}."));

        // Refused here, before anything is applied to the stored mapping, by the same evaluator and with the same
        // message as when the mapping was created. The application layer checks it again on save
        // (AttributeFlowExpressionValidator, #2055 Phase 3); if the two ever disagree on whether an expression parses,
        // the application layer's check is the one that holds.
        if (request.Expression != null)
        {
            var validationResult = _expressionEvaluator.Validate(request.Expression);
            if (!validationResult.IsValid)
                return BadRequest(ApiErrorResponse.BadRequest($"Invalid expression: {validationResult.ErrorMessage}"));
        }

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            var updated = apiKey != null
                ? await _application.ConnectedSystems.UpdateSyncRuleMappingSettingsAsync(mappingId, request.ToSettingsUpdate(), apiKey, request.ToConfigurationTestGateOptions())
                : await _application.ConnectedSystems.UpdateSyncRuleMappingSettingsAsync(mappingId, request.ToSettingsUpdate(), initiatedBy, request.ToConfigurationTestGateOptions());

            if (updated == null)
                return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} not found in Synchronisation Rule {syncRuleId}."));

            _logger.LogInformation("Updated mapping {MappingId} on Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);
            var dto = SyncRuleMappingDto.FromEntity(updated);
            // What the save recorded as awaiting synchronisation, with what processing it costs (#2615).
            dto.AwaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync();
            await AttachGeneratedValueParticipantsAsync([dto], [updated], syncRule.ConnectedSystemId);
            await AttachGeneratedValueBuiltValuesAsync([dto], [updated], syncRule);
            if (DerivedFlowGraph.ReadsMetaverse(updated))
                AttachDerivedFlowInfo([dto], await _application.ConnectedSystems.GetDerivedFlowStepsAsync(syncRuleId));
            return Ok(dto);
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update Synchronisation Rule mapping: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Delete an Attribute Flow Mapping
    /// </summary>
    /// <remarks>
    /// By default, the Metaverse attribute values an import mapping contributed are recalled at the next
    /// synchronisation of the contributing system, Delta or Full (surviving lower-priority contributors are re-elected). Set
    /// <c>keepContributedValues=true</c> to leave them in place instead: their provenance is severed before the
    /// mapping is deleted, permanently exempting them from recall. Use the mapping's
    /// contributed-values-summary endpoint first to understand the impact. For an export mapping, the recall
    /// clears its attribute from the Connected System Objects the rule covers alongside other rules, as a queued Worker task whose
    /// Activity id the response gives in <c>recallActivityId</c>; with <c>keepContributedValues=true</c> the
    /// values stay in place, and JIM no longer manages them.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="mappingId">The unique identifier of the mapping to delete.</param>
    /// <param name="keepContributedValues">True to keep the Metaverse attribute values the mapping contributed
    /// (their provenance is severed, so nothing ever recalls them); false (the default) to leave them to be
    /// recalled at the next synchronisation of the contributing system, Delta or Full.</param>
    /// <returns>What the deletion affected.</returns>
    /// <response code="200">Mapping deleted. The body states the contributed values affected and, in
    /// <c>dependentDerivedFlows</c>, any Attribute Flow deriving a Metaverse attribute that the deletion left with a
    /// missing input (the deletion goes ahead regardless), and in <c>awaitingSynchronisation</c> the Connected System
    /// Object Type an import mapping's deletion makes its Connected System's next synchronisation process in full.</response>
    /// <response code="404">Synchronisation Rule or mapping not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpDelete("sync-rules/{syncRuleId:int}/mappings/{mappingId:int}", Name = "DeleteSyncRuleMapping")]
    [ProducesResponseType(typeof(SyncRuleMappingDeletionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteSyncRuleMappingAsync(int syncRuleId, int mappingId, [FromQuery] bool keepContributedValues = false)
    {
        _logger.LogInformation("Deleting mapping {MappingId} for Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for mapping deletion");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var mapping = await _application.ConnectedSystems.GetSyncRuleMappingAsync(mappingId);
        if (mapping == null || mapping.SyncRule?.Id != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} not found in Synchronisation Rule {syncRuleId}."));

        // Get the current API key for Activity attribution if authenticated via API key
        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.ConnectedSystems.DeleteSyncRuleMappingAsync(mapping, apiKey, keepContributedValues: keepContributedValues)
            : await _application.ConnectedSystems.DeleteSyncRuleMappingAsync(mapping, initiatedBy, keepContributedValues: keepContributedValues);

        _logger.LogInformation("Deleted mapping {MappingId} from Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);

        return Ok(new SyncRuleMappingDeletionResponse
        {
            AffectedValueCount = result.AffectedValueCount,
            AffectedObjectCount = result.AffectedObjectCount,
            ContributedValuesKept = result.ContributedValuesKept,
            RecallActivityId = result.RecallActivityId,
            DependentDerivedFlows = result.DependentDerivedFlows,
            // What the deletion recorded as awaiting synchronisation, with what processing it costs (#2615).
            AwaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync()
        });
    }

    /// <summary>
    /// Get a summary of the Metaverse attribute values an Attribute Flow Mapping contributes
    /// </summary>
    /// <remarks>
    /// Quantifies the values this mapping's (Synchronisation Rule, target Metaverse Attribute) pair currently
    /// contributes. Use it before deleting the mapping to understand what a recall would withdraw at the next
    /// Full Synchronisation, or what a keep would leave in place with no provenance. For an export mapping, it counts
    /// the values of the mapping's attribute on the Connected System Objects the rule covers alongside other rules, which a recall
    /// would clear (<c>holder</c> is <c>ConnectedSystemObjects</c>). Count queries only; no value rows are materialised.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="mappingId">The unique identifier of the mapping.</param>
    /// <returns>The contributed-values summary, scoped to the mapping's target Metaverse Attribute.</returns>
    /// <response code="200">The summary (empty when the mapping contributes nothing).</response>
    /// <response code="404">Synchronisation Rule or mapping not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpGet("sync-rules/{syncRuleId:int}/mappings/{mappingId:int}/contributed-values-summary", Name = "GetSyncRuleMappingContributedValuesSummary")]
    [ProducesResponseType(typeof(ContributedValuesSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleMappingContributedValuesSummaryAsync(int syncRuleId, int mappingId)
    {
        _logger.LogTrace("Requested the contributed-values summary for mapping {MappingId} of Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var mapping = await _application.ConnectedSystems.GetSyncRuleMappingAsync(mappingId);
        if (mapping == null || mapping.SyncRule?.Id != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} not found in Synchronisation Rule {syncRuleId}."));

        // An import mapping's values are in the Metaverse; an export mapping's are on the accounts its rule covers (#2826).
        var summary = await _application.ConnectedSystems.GetSyncRuleMappingContributedValuesSummaryAsync(mapping);
        return Ok(ContributedValuesSummaryDto.FromModel(summary));
    }

    /// <summary>
    /// Get a generated Sequence mapping's counter state
    /// </summary>
    /// <remarks>
    /// The next number a generated Sequence mapping would issue, and how many it has issued so far. Read-only:
    /// nothing is allocated or reserved by calling this. Useful before raising a mapping's Sequence Start, to
    /// see what the save would actually move the counter to. Only meaningful for a generated mapping whose
    /// token kind is Sequence; every other mapping returns 404.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="mappingId">The unique identifier of the mapping.</param>
    [HttpGet("sync-rules/{syncRuleId:int}/mappings/{mappingId:int}/sequence", Name = "GetSyncRuleMappingSequenceState")]
    [ProducesResponseType(typeof(GeneratedValueSequenceStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetSyncRuleMappingSequenceStateAsync(int syncRuleId, int mappingId)
    {
        _logger.LogTrace("Requested sequence state for mapping {MappingId} of Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var mapping = await _application.ConnectedSystems.GetSyncRuleMappingAsync(mappingId);
        if (mapping == null || mapping.SyncRule?.Id != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} not found in Synchronisation Rule {syncRuleId}."));

        var state = await _application.ConnectedSystems.GetGeneratedValueSequenceStateAsync(mappingId);
        if (state == null)
            return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} is not a generated Sequence mapping."));

        return Ok(GeneratedValueSequenceStateDto.FromModel(state));
    }

    /// <summary>
    /// Start a generated mapping's values again
    /// </summary>
    /// <remarks>
    /// For a generated Sequence mapping, moves the target attribute's counter back to the mapping's configured
    /// Sequence Start (the move can go either direction; "back" is the common case, but a lower configured start
    /// is honoured too), and forgets the target attribute's retired values so they can be issued again;
    /// <c>retiredValuesForgotten</c> says how many. Existing values and assignments are left untouched: this is not
    /// a recall, and a number an object still holds is skipped when the counter reaches it. For every other token
    /// kind this is a documented no-op.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="mappingId">The unique identifier of the mapping.</param>
    /// <response code="200">The restart's effect (what, if anything, moved).</response>
    /// <response code="400">The mapping is not a generated mapping.</response>
    /// <response code="404">Synchronisation Rule or mapping not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/mappings/{mappingId:int}/generation/restart", Name = "RestartSyncRuleMappingGeneratedValues")]
    [ProducesResponseType(typeof(GeneratedValueRestartResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> RestartSyncRuleMappingGeneratedValuesAsync(int syncRuleId, int mappingId)
    {
        _logger.LogInformation("Restarting generated values for mapping {MappingId} of Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for generated value restart");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var mapping = await _application.ConnectedSystems.GetSyncRuleMappingAsync(mappingId);
        if (mapping == null || mapping.SyncRule?.Id != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Mapping with ID {mappingId} not found in Synchronisation Rule {syncRuleId}."));

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            var result = apiKey != null
                ? await _application.ConnectedSystems.RestartGeneratedValuesAsync(mappingId, apiKey)
                : await _application.ConnectedSystems.RestartGeneratedValuesAsync(mappingId, initiatedBy);

            _logger.LogInformation("Restarted generated values for mapping {MappingId} of Synchronisation Rule {SyncRuleId}", mappingId, syncRuleId);
            return Ok(GeneratedValueRestartResultDto.FromModel(result));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to restart generated values for mapping {MappingId}: {Message}", mappingId, ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    #endregion

    #region Synchronisation Rule Scoping Criteria

    /// <summary>
    /// List Scoping Criteria groups for a Synchronisation Rule
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <returns>A list of Scoping Criteria groups with their criteria.</returns>
    /// <response code="200">Returns the list of Scoping Criteria groups.</response>
    /// <response code="400">Synchronisation Rule is not an export rule.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    [HttpGet("sync-rules/{syncRuleId:int}/scoping-criteria", Name = "GetScopingCriteriaGroups")]
    [ProducesResponseType(typeof(IEnumerable<SyncRuleScopingCriteriaGroupDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetScopingCriteriaGroupsAsync(int syncRuleId)
    {
        _logger.LogTrace("Requested scoping criteria for Synchronisation Rule: {Id}", syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var dtos = syncRule.ObjectScopingCriteriaGroups
            .Where(g => g.ParentGroup == null) // Only return root groups (children are nested)
            .Select(SyncRuleScopingCriteriaGroupDto.FromEntity);

        return Ok(dtos);
    }

    /// <summary>
    /// Get a Scoping Criteria group
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="groupId">The unique identifier of the criteria group.</param>
    /// <returns>The Scoping Criteria group details.</returns>
    [HttpGet("sync-rules/{syncRuleId:int}/scoping-criteria/{groupId:int}", Name = "GetScopingCriteriaGroup")]
    [ProducesResponseType(typeof(SyncRuleScopingCriteriaGroupDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetScopingCriteriaGroupAsync(int syncRuleId, int groupId)
    {
        _logger.LogTrace("Requested scoping criteria group {GroupId} for Synchronisation Rule: {SyncRuleId}", groupId, syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var group = FindScopingCriteriaGroup(syncRule.ObjectScopingCriteriaGroups, groupId);
        if (group == null)
            return NotFound(ApiErrorResponse.NotFound($"Scoping criteria group with ID {groupId} not found in Synchronisation Rule {syncRuleId}."));

        return Ok(SyncRuleScopingCriteriaGroupDto.FromEntity(group));
    }

    /// <summary>
    /// Create a root Scoping Criteria group
    /// </summary>
    /// <remarks>
    /// Creates a group at the root level. Use the child-groups endpoint to create nested groups.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The criteria group creation request.</param>
    /// <returns>The created Scoping Criteria group.</returns>
    /// <response code="201">Group created successfully.</response>
    /// <response code="400">Invalid request.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/scoping-criteria", Name = "CreateScopingCriteriaGroup")]
    [ProducesResponseType(typeof(SyncRuleScopingCriteriaGroupDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateScopingCriteriaGroupAsync(int syncRuleId, [FromBody] CreateScopingCriteriaGroupRequest request)
    {
        _logger.LogInformation("Creating scoping criteria group for Synchronisation Rule: {SyncRuleId}", syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        if (!Enum.TryParse<SearchGroupType>(request.Type, true, out var groupType))
            return BadRequest(ApiErrorResponse.BadRequest($"Invalid group type '{request.Type}'. Valid values: All, Any."));

        var group = new SyncRuleScopingCriteriaGroup
        {
            Type = groupType,
            Position = request.Position
        };

        syncRule.ObjectScopingCriteriaGroups.Add(group);

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, configurationTestGate: request.ToConfigurationTestGateOptions());
            else
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, configurationTestGate: request.ToConfigurationTestGateOptions());
            _logger.LogInformation("Created scoping criteria group {GroupId} for Synchronisation Rule {SyncRuleId}", group.Id, syncRuleId);
            return CreatedAtRoute("GetScopingCriteriaGroup", new { syncRuleId, groupId = group.Id }, SyncRuleScopingCriteriaGroupDto.FromEntity(group));
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create scoping criteria group: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Create a child Scoping Criteria group
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="parentGroupId">The unique identifier of the parent criteria group.</param>
    /// <param name="request">The criteria group creation request.</param>
    /// <returns>The created Scoping Criteria group.</returns>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/scoping-criteria/{parentGroupId:int}/child-groups", Name = "CreateChildScopingCriteriaGroup")]
    [ProducesResponseType(typeof(SyncRuleScopingCriteriaGroupDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateChildScopingCriteriaGroupAsync(int syncRuleId, int parentGroupId, [FromBody] CreateScopingCriteriaGroupRequest request)
    {
        _logger.LogInformation("Creating child scoping criteria group under {ParentId} for Synchronisation Rule: {SyncRuleId}", parentGroupId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var parentGroup = FindScopingCriteriaGroup(syncRule.ObjectScopingCriteriaGroups, parentGroupId);
        if (parentGroup == null)
            return NotFound(ApiErrorResponse.NotFound($"Parent scoping criteria group with ID {parentGroupId} not found."));

        if (!Enum.TryParse<SearchGroupType>(request.Type, true, out var groupType))
            return BadRequest(ApiErrorResponse.BadRequest($"Invalid group type '{request.Type}'. Valid values: All, Any."));

        var childGroup = new SyncRuleScopingCriteriaGroup
        {
            Type = groupType,
            Position = request.Position,
            ParentGroup = parentGroup
        };

        parentGroup.ChildGroups.Add(childGroup);

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, configurationTestGate: request.ToConfigurationTestGateOptions());
            else
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, configurationTestGate: request.ToConfigurationTestGateOptions());
            _logger.LogInformation("Created child scoping criteria group {GroupId} under {ParentId}", childGroup.Id, parentGroupId);
            return CreatedAtRoute("GetScopingCriteriaGroup", new { syncRuleId, groupId = childGroup.Id }, SyncRuleScopingCriteriaGroupDto.FromEntity(childGroup));
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create child scoping criteria group: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Update a Scoping Criteria group
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="groupId">The unique identifier of the criteria group.</param>
    /// <param name="request">The update request.</param>
    /// <returns>The updated Scoping Criteria group.</returns>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPut("sync-rules/{syncRuleId:int}/scoping-criteria/{groupId:int}", Name = "UpdateScopingCriteriaGroup")]
    [ProducesResponseType(typeof(SyncRuleScopingCriteriaGroupDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateScopingCriteriaGroupAsync(int syncRuleId, int groupId, [FromBody] UpdateScopingCriteriaGroupRequest request)
    {
        _logger.LogInformation("Updating scoping criteria group {GroupId} for Synchronisation Rule: {SyncRuleId}", groupId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var group = FindScopingCriteriaGroup(syncRule.ObjectScopingCriteriaGroups, groupId);
        if (group == null)
            return NotFound(ApiErrorResponse.NotFound($"Scoping criteria group with ID {groupId} not found."));

        if (!string.IsNullOrEmpty(request.Type))
        {
            if (!Enum.TryParse<SearchGroupType>(request.Type, true, out var groupType))
                return BadRequest(ApiErrorResponse.BadRequest($"Invalid group type '{request.Type}'. Valid values: All, Any."));
            group.Type = groupType;
        }

        if (request.Position.HasValue)
            group.Position = request.Position.Value;

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, configurationTestGate: request.ToConfigurationTestGateOptions());
            else
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, configurationTestGate: request.ToConfigurationTestGateOptions());
            _logger.LogInformation("Updated scoping criteria group {GroupId}", groupId);
            return Ok(SyncRuleScopingCriteriaGroupDto.FromEntity(group));
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update scoping criteria group: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Delete a Scoping Criteria group
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="groupId">The unique identifier of the criteria group to delete.</param>
    /// <param name="saveAnyway">Save even though configuration test cases stop passing; Configuration History records which.</param>
    /// <param name="acceptNewResults">Take what the Scope now gives as what each case that stopped passing expects, and save.</param>
    /// <returns>No content on success.</returns>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpDelete("sync-rules/{syncRuleId:int}/scoping-criteria/{groupId:int}", Name = "DeleteScopingCriteriaGroup")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteScopingCriteriaGroupAsync(int syncRuleId, int groupId, [FromQuery] bool saveAnyway = false, [FromQuery] bool acceptNewResults = false)
    {
        _logger.LogInformation("Deleting scoping criteria group {GroupId} for Synchronisation Rule: {SyncRuleId}", groupId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var group = FindScopingCriteriaGroup(syncRule.ObjectScopingCriteriaGroups, groupId);
        if (group == null)
            return NotFound(ApiErrorResponse.NotFound($"Scoping criteria group with ID {groupId} not found."));

        // Remove from parent or root
        if (group.ParentGroup != null)
            group.ParentGroup.ChildGroups.Remove(group);
        else
            syncRule.ObjectScopingCriteriaGroups.Remove(group);

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, configurationTestGate: new ConfigurationTestGateOptions(saveAnyway, acceptNewResults));
            else
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, configurationTestGate: new ConfigurationTestGateOptions(saveAnyway, acceptNewResults));
            _logger.LogInformation("Deleted scoping criteria group {GroupId}", groupId);
            return NoContent();
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to delete scoping criteria group: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Add a criterion to a Scoping Criteria group
    /// </summary>
    /// <remarks>
    /// For Export Synchronisation Rules, provide <c>MetaverseAttributeId</c>. For Import Synchronisation Rules, provide <c>ConnectedSystemAttributeId</c>.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="groupId">The unique identifier of the criteria group.</param>
    /// <param name="request">The criterion creation request.</param>
    /// <returns>The created criterion.</returns>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/scoping-criteria/{groupId:int}/criteria", Name = "CreateScopingCriterion")]
    [ProducesResponseType(typeof(SyncRuleScopingCriteriaDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateScopingCriterionAsync(int syncRuleId, int groupId, [FromBody] CreateScopingCriterionRequest request)
    {
        _logger.LogInformation("Creating criterion in group {GroupId} for Synchronisation Rule: {SyncRuleId}", groupId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var group = FindScopingCriteriaGroup(syncRule.ObjectScopingCriteriaGroups, groupId);
        if (group == null)
            return NotFound(ApiErrorResponse.NotFound($"Scoping criteria group with ID {groupId} not found."));

        var criterion = new SyncRuleScopingCriteria();
        var (error, notFound, connectedObjectType) = await ApplyScopingCriterionRequestAsync(syncRule, criterion, request);
        if (error != null)
            return notFound ? NotFound(ApiErrorResponse.NotFound(error)) : BadRequest(ApiErrorResponse.BadRequest(error));

        group.Criteria.Add(criterion);

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, configurationTestGate: request.ToConfigurationTestGateOptions());
            else
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, configurationTestGate: request.ToConfigurationTestGateOptions());
            _logger.LogInformation("Created criterion {CriterionId} in group {GroupId}", criterion.Id, groupId);
            return CreatedAtRoute("GetScopingCriteriaGroup", new { syncRuleId, groupId }, SyncRuleScopingCriteriaDto.FromEntity(criterion, connectedObjectType));
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create criterion: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Update a criterion in a Scoping Criteria group (full replacement of attribute, operator and value).
    /// </summary>
    /// <remarks>
    /// For Export Synchronisation Rules, provide <c>MetaverseAttributeId</c>. For Import Synchronisation Rules, provide <c>ConnectedSystemAttributeId</c>.
    /// For DateTime attributes set <c>valueMode</c> to <c>Relative</c> and supply <c>relativeCount</c>/<c>relativeUnit</c>/<c>relativeDirection</c> to compare against a date relative to now.
    /// </remarks>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="groupId">The unique identifier of the criteria group.</param>
    /// <param name="criterionId">The unique identifier of the criterion to update.</param>
    /// <param name="request">The new criterion values.</param>
    /// <returns>The updated criterion.</returns>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPut("sync-rules/{syncRuleId:int}/scoping-criteria/{groupId:int}/criteria/{criterionId:int}", Name = "UpdateScopingCriterion")]
    [ProducesResponseType(typeof(SyncRuleScopingCriteriaDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateScopingCriterionAsync(int syncRuleId, int groupId, int criterionId, [FromBody] CreateScopingCriterionRequest request)
    {
        _logger.LogInformation("Updating criterion {CriterionId} in group {GroupId} for Synchronisation Rule: {SyncRuleId}", criterionId, groupId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var group = FindScopingCriteriaGroup(syncRule.ObjectScopingCriteriaGroups, groupId);
        if (group == null)
            return NotFound(ApiErrorResponse.NotFound($"Scoping criteria group with ID {groupId} not found."));

        var criterion = group.Criteria.FirstOrDefault(c => c.Id == criterionId);
        if (criterion == null)
            return NotFound(ApiErrorResponse.NotFound($"Criterion with ID {criterionId} not found in group {groupId}."));

        var (error, notFound, connectedObjectType) = await ApplyScopingCriterionRequestAsync(syncRule, criterion, request);
        if (error != null)
            return notFound ? NotFound(ApiErrorResponse.NotFound(error)) : BadRequest(ApiErrorResponse.BadRequest(error));

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, configurationTestGate: request.ToConfigurationTestGateOptions());
            else
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, configurationTestGate: request.ToConfigurationTestGateOptions());
            _logger.LogInformation("Updated criterion {CriterionId} in group {GroupId}", criterionId, groupId);
            return Ok(SyncRuleScopingCriteriaDto.FromEntity(criterion, connectedObjectType));
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update criterion: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Resolves the attribute, validates and applies a scoping-criterion request onto <paramref name="criterion"/>
    /// (used by both create and update). The attribute is resolved from the Synchronisation Rule's already-tracked
    /// object-type graph so EF does not track a duplicate. Returns (error, notFound) where notFound distinguishes a
    /// 404 (attribute or Object Type not found) from a 400 (bad request); null error means success. A connection
    /// criterion's Object Type is returned too, so the response can name it.
    /// </summary>
    private async Task<(string? error, bool notFound, ConnectedSystemObjectType? connectedObjectType)> ApplyScopingCriterionRequestAsync(
        SyncRule syncRule, SyncRuleScopingCriteria criterion, CreateScopingCriterionRequest request)
    {
        if (!Enum.TryParse<SearchComparisonType>(request.ComparisonType, true, out var comparisonType) || comparisonType == SearchComparisonType.NotSet)
            return ($"Invalid comparison type '{request.ComparisonType}'.", false, null);

        if (request.ConnectedObjectTypeId is { } connectedObjectTypeId)
        {
            // A connection criterion (#2021): which Object Type the identity is joined to. Whether it suits the rule (export
            // only) and its operator (Has / Has no) is validated when the rule is saved, on the path every surface shares.
            if (request.MetaverseAttributeId.HasValue || request.ConnectedSystemAttributeId.HasValue ||
                !string.IsNullOrWhiteSpace(request.Expression) || !string.IsNullOrWhiteSpace(request.CompareAs))
                return ("ConnectedObjectTypeId names a connection to test, so it cannot be combined with an attribute, an Expression or CompareAs.", false, null);

            var connectedObjectType = await _application.ConnectedSystems.GetObjectTypeAsync(connectedObjectTypeId);
            if (connectedObjectType == null)
                return ($"Connected System Object Type with ID {connectedObjectTypeId} not found.", true, null);

            // Named by id: the type belongs to another Connected System's graph, which the save must not track a second copy of.
            criterion.ConnectedObjectType = null;
            criterion.ConnectedObjectTypeId = connectedObjectTypeId;
            criterion.MetaverseAttribute = null;
            criterion.MetaverseAttributeId = null;
            criterion.ConnectedSystemAttribute = null;
            criterion.ConnectedSystemAttributeId = null;
            criterion.Expression = null;
            criterion.CompareAs = null;
            criterion.ComparisonType = comparisonType;
            criterion.ValueMode = DateCriteriaValueMode.Absolute;
            criterion.StringValue = null;
            criterion.IntValue = null;
            criterion.LongValue = null;
            criterion.DecimalValue = null;
            criterion.DateTimeValue = null;
            criterion.BoolValue = null;
            criterion.GuidValue = null;
            criterion.RelativeCount = null;
            criterion.RelativeUnit = null;
            criterion.RelativeDirection = null;
            return (null, false, connectedObjectType);
        }

        // Any other kind replaces a connection the criterion held.
        criterion.ConnectedObjectType = null;
        criterion.ConnectedObjectTypeId = null;

        AttributeDataType attributeType;
        if (!string.IsNullOrWhiteSpace(request.Expression))
        {
            // An expression criterion (#2054): the expression itself is validated when the rule is saved, against the
            // scoped type's schema.
            if (request.MetaverseAttributeId.HasValue || request.ConnectedSystemAttributeId.HasValue)
                return ("Provide either an attribute or an Expression, not both.", false, null);

            // A name only: Enum.TryParse also accepts a number, which would let any integer through as a type.
            if (string.IsNullOrWhiteSpace(request.CompareAs) ||
                int.TryParse(request.CompareAs, out _) ||
                !Enum.TryParse<AttributeDataType>(request.CompareAs, true, out var compareAs) ||
                compareAs is AttributeDataType.NotSet or AttributeDataType.Reference or AttributeDataType.Binary)
                return ($"CompareAs must be one of Text, Number, LongNumber, Decimal, DateTime, Boolean or Guid with an Expression; " +
                        $"'{request.CompareAs}' is not.", false, null);

            criterion.Expression = request.Expression;
            criterion.CompareAs = compareAs;
            criterion.MetaverseAttribute = null;
            criterion.MetaverseAttributeId = null;
            criterion.ConnectedSystemAttribute = null;
            criterion.ConnectedSystemAttributeId = null;
            attributeType = compareAs;
        }
        else if (!string.IsNullOrWhiteSpace(request.CompareAs))
        {
            return ("CompareAs applies only to an Expression; an attribute is compared as its own type.", false, null);
        }
        else if (syncRule.Direction == SyncRuleDirection.Export)
        {
            if (!request.MetaverseAttributeId.HasValue)
                return ("MetaverseAttributeId is required for export Synchronisation Rules.", false, null);

            var mvAttribute = syncRule.MetaverseObjectType?.Attributes
                .FirstOrDefault(a => a.Id == request.MetaverseAttributeId);
            if (mvAttribute == null)
                return ($"Metaverse attribute with ID {request.MetaverseAttributeId} not found on this Synchronisation Rule's Metaverse Object Type.", true, null);

            criterion.MetaverseAttribute = mvAttribute;
            criterion.ConnectedSystemAttribute = null;
            criterion.Expression = null;
            criterion.CompareAs = null;
            attributeType = mvAttribute.Type;
        }
        else
        {
            if (!request.ConnectedSystemAttributeId.HasValue)
                return ("ConnectedSystemAttributeId is required for import Synchronisation Rules.", false, null);

            var csAttribute = syncRule.ConnectedSystemObjectType?.Attributes
                .FirstOrDefault(a => a.Id == request.ConnectedSystemAttributeId);
            if (csAttribute == null)
                return ($"Connected System attribute with ID {request.ConnectedSystemAttributeId} not found in Synchronisation Rule's object type.", true, null);

            criterion.ConnectedSystemAttribute = csAttribute;
            criterion.MetaverseAttribute = null;
            criterion.Expression = null;
            criterion.CompareAs = null;
            attributeType = csAttribute.Type;
        }

        var relativeError = RelativeDateCriterionValidation.Validate(
            request.ValueMode, request.RelativeCount, request.RelativeUnit, request.RelativeDirection,
            attributeType, request.DateTimeValue.HasValue,
            out var valueMode, out var relativeCount, out var relativeUnit, out var relativeDirection);
        if (relativeError != null)
            return (relativeError, false, null);

        criterion.ComparisonType = comparisonType;
        // Omitted keeps the criterion's setting: a new criterion's default (respect case), or what an update finds
        // stored (#2051), so a PUT that does not mention case sensitivity cannot reset it.
        criterion.CaseSensitive = request.CaseSensitive ?? criterion.CaseSensitive;
        criterion.ValueMode = valueMode;

        if (valueMode == DateCriteriaValueMode.Relative)
        {
            criterion.RelativeCount = relativeCount;
            criterion.RelativeUnit = relativeUnit;
            criterion.RelativeDirection = relativeDirection;
            // Relative criteria are DateTime-only; clear the absolute value carriers.
            criterion.StringValue = null;
            criterion.IntValue = null;
            criterion.LongValue = null;
            criterion.DecimalValue = null;
            criterion.DateTimeValue = null;
            criterion.BoolValue = null;
            criterion.GuidValue = null;
        }
        else
        {
            criterion.StringValue = request.StringValue;
            criterion.IntValue = request.IntValue;
            criterion.LongValue = request.LongValue;
            criterion.DecimalValue = request.DecimalValue;
            criterion.DateTimeValue = request.DateTimeValue;
            criterion.BoolValue = request.BoolValue;
            criterion.GuidValue = request.GuidValue;
            criterion.RelativeCount = null;
            criterion.RelativeUnit = null;
            criterion.RelativeDirection = null;
        }

        return (null, false, null);
    }

    /// <summary>
    /// Delete a criterion from a Scoping Criteria group
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="groupId">The unique identifier of the criteria group.</param>
    /// <param name="criterionId">The unique identifier of the criterion to delete.</param>
    /// <param name="saveAnyway">Save even though configuration test cases stop passing; Configuration History records which.</param>
    /// <param name="acceptNewResults">Take what the Scope now gives as what each case that stopped passing expects, and save.</param>
    /// <returns>No content on success.</returns>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpDelete("sync-rules/{syncRuleId:int}/scoping-criteria/{groupId:int}/criteria/{criterionId:int}", Name = "DeleteScopingCriterion")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteScopingCriterionAsync(int syncRuleId, int groupId, int criterionId, [FromQuery] bool saveAnyway = false, [FromQuery] bool acceptNewResults = false)
    {
        _logger.LogInformation("Deleting criterion {CriterionId} from group {GroupId}", criterionId, groupId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var group = FindScopingCriteriaGroup(syncRule.ObjectScopingCriteriaGroups, groupId);
        if (group == null)
            return NotFound(ApiErrorResponse.NotFound($"Scoping criteria group with ID {groupId} not found."));

        var criterion = group.Criteria.FirstOrDefault(c => c.Id == criterionId);
        if (criterion == null)
            return NotFound(ApiErrorResponse.NotFound($"Criterion with ID {criterionId} not found in group {groupId}."));

        group.Criteria.Remove(criterion);

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, apiKey, configurationTestGate: new ConfigurationTestGateOptions(saveAnyway, acceptNewResults));
            else
                await _application.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, initiatedBy, configurationTestGate: new ConfigurationTestGateOptions(saveAnyway, acceptNewResults));
            _logger.LogInformation("Deleted criterion {CriterionId} from group {GroupId}", criterionId, groupId);
            return NoContent();
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to delete criterion: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Recursively finds a Scoping Criteria group by ID within a collection.
    /// </summary>
    private static SyncRuleScopingCriteriaGroup? FindScopingCriteriaGroup(IEnumerable<SyncRuleScopingCriteriaGroup> groups, int groupId)
    {
        foreach (var group in groups)
        {
            if (group.Id == groupId)
                return group;

            var found = FindScopingCriteriaGroup(group.ChildGroups, groupId);
            if (found != null)
                return found;
        }

        return null;
    }

    #endregion

    #region Object Matching Rules

    /// <summary>
    /// List Object Matching Rules for an Object Type
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="objectTypeId">The unique identifier of the Object Type.</param>
    /// <returns>A list of Object Matching Rules.</returns>
    /// <response code="200">Returns the list of Object Matching Rules.</response>
    /// <response code="404">Connected System or Object Type not found.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/object-types/{objectTypeId:int}/matching-rules", Name = "GetObjectMatchingRules")]
    [ProducesResponseType(typeof(IEnumerable<ObjectMatchingRuleDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetObjectMatchingRulesAsync(int connectedSystemId, int objectTypeId)
    {
        _logger.LogInformation("Getting Object Matching Rules for Connected System {SystemId}, object type {TypeId}", connectedSystemId, objectTypeId);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var objectType = connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Id == objectTypeId);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {objectTypeId} not found in Connected System {connectedSystemId}."));

        var rules = objectType.ObjectMatchingRules
            .OrderBy(r => r.Order)
            .Select(ObjectMatchingRuleDto.FromEntity)
            .ToList();

        return Ok(rules);
    }

    /// <summary>
    /// Get an Object Matching Rule
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="ruleId">The unique identifier of the Matching Rule.</param>
    /// <returns>The Object Matching Rule.</returns>
    /// <response code="200">Returns the Object Matching Rule.</response>
    /// <response code="404">Connected System or Matching Rule not found.</response>
    [HttpGet("connected-systems/{connectedSystemId:int}/matching-rules/{ruleId:int}", Name = "GetObjectMatchingRule")]
    [ProducesResponseType(typeof(ObjectMatchingRuleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetObjectMatchingRuleAsync(int connectedSystemId, int ruleId)
    {
        _logger.LogInformation("Getting Object Matching Rule {RuleId} for Connected System {SystemId}", ruleId, connectedSystemId);

        // Core retrieval — the rule itself is loaded via its own repository method below.
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var rule = await _application.ConnectedSystems.GetObjectMatchingRuleAsync(ruleId);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found."));

        // Verify the rule belongs to this Connected System
        if (rule.ConnectedSystemObjectType?.ConnectedSystemId != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found in Connected System {connectedSystemId}."));

        return Ok(ObjectMatchingRuleDto.FromEntity(rule));
    }

    /// <summary>
    /// Preview an Object Matching change
    /// </summary>
    /// <remarks>
    /// Answers what changing a Connected System's Object Matching Rules would do before anything is saved: which
    /// of its unjoined objects would join a different Metaverse Object, which would join instead of projecting a
    /// new identity, which would project instead of joining, and which would match ambiguously and fail.
    ///
    /// This matters because none of those outcomes fails at synchronisation time. A rule matched too loosely
    /// merges a Connected System Object into the wrong identity and takes every value it contributes with it; a rule matched too
    /// tightly projects a duplicate identity beside the right one. Both look like a successful run.
    ///
    /// The evaluation is the matching engine's own, run twice per object (once against the stored rules, once
    /// against the proposal) and diffed, so a match is the engine's answer rather than this endpoint's reading of
    /// the configuration.
    ///
    /// Only objects that are not already joined to a Metaverse Object are evaluated, because only they are ever
    /// matched again. A Connected System Object already joined keeps the Metaverse Object it has, whatever this
    /// change does.
    ///
    /// Omitting `mode` previews the Connected System's stored mode, and omitting `rules` previews its stored
    /// rules, matching the update endpoints' semantics. Sending an EMPTY `rules` array is a real proposal: it
    /// removes every rule, so nothing would ever join.
    ///
    /// Evaluation is asynchronous. This returns as soon as the proposal itself has been validated, with the
    /// Activity id to poll; read progress and results from `GET /previews/{activityId}`, drill-down rows from
    /// `GET /previews/{activityId}/deltas`, and abandon a running preview with `DELETE /previews/{activityId}`.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The proposed Object Matching configuration.</param>
    /// <response code="202">The preview was started. Poll the returned Activity id for results.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User not authenticated.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/matching-rules/preview", Name = "StartObjectMatchingPreview")]
    [ProducesResponseType(typeof(ConfigurationChangePreviewStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> StartObjectMatchingPreviewAsync(int connectedSystemId,
        [FromBody] StartObjectMatchingPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var objectTypes = await _application.ConnectedSystems.GetObjectTypesAsync(connectedSystemId);
        var syncRules = await _application.ConnectedSystems.GetSyncRulesAsync(connectedSystemId, false);
        var proposal = request.ToProposal(connectedSystem, objectTypes, syncRules);

        var apiKey = await GetCurrentApiKeyAsync();
        var user = apiKey == null ? await GetCurrentUserAsync() : null;

        var previewRequest = new ConfigurationChangePreviewRequest
        {
            Surface = ConfigurationChangePreviewSurface.ObjectMatching,
            TargetId = connectedSystem.Id,
            TargetName = connectedSystem.Name,
            ProposedConfiguration = proposal,
            DeltaPersistence = request.DeltaPersistence,
            InitiatedByType = apiKey != null ? ActivityInitiatorType.ApiKey : ActivityInitiatorType.User,
            InitiatedById = apiKey?.Id ?? user?.Id,
            InitiatedByName = apiKey?.Name ?? user?.Name
        };

        var result = await _application.ConfigurationChangePreviews.StartAndDispatchPreviewAsync(previewRequest);

        _logger.LogInformation("Started Object Matching preview {ActivityId} for Connected System {Id}",
            result.ActivityId, connectedSystem.Id);

        return AcceptedAtRoute("GetConfigurationChangePreview", new { activityId = result.ActivityId },
            ConfigurationChangePreviewStartResponse.FromResult(result));
    }

    /// <summary>
    /// Create an Object Matching Rule
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The rule creation request.</param>
    /// <returns>The created Object Matching Rule.</returns>
    /// <response code="201">Object Matching Rule created successfully. <c>awaitingSynchronisation</c> names the Connected System Object
    /// Type the new rule makes its Connected System's next synchronisation process in full, with how many objects that is and
    /// about how long it takes.</response>
    /// <response code="400">Invalid request data.</response>
    /// <response code="404">Connected System or referenced entities not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/matching-rules", Name = "CreateObjectMatchingRule")]
    [ProducesResponseType(typeof(ObjectMatchingRuleDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateObjectMatchingRuleAsync(int connectedSystemId, [FromBody] CreateObjectMatchingRuleRequest request)
    {
        _logger.LogInformation("Creating Object Matching Rule for Connected System {SystemId}", connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for matching rule creation");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var objectType = connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Id == request.ConnectedSystemObjectTypeId);
        if (objectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Object type with ID {request.ConnectedSystemObjectTypeId} not found in Connected System {connectedSystemId}."));

        // Validate Metaverse Object Type exists
        var metaverseObjectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(request.MetaverseObjectTypeId, false);
        if (metaverseObjectType == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse Object Type with ID {request.MetaverseObjectTypeId} not found."));

        // Validate target MV attribute exists
        var mvAttributes = await _application.Metaverse.GetMetaverseAttributesAsync();
        var targetMvAttr = mvAttributes?.FirstOrDefault(a => a.Id == request.TargetMetaverseAttributeId);
        if (targetMvAttr == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {request.TargetMetaverseAttributeId} not found."));

        // Calculate order if not specified
        var order = request.Order ?? (objectType.ObjectMatchingRules.Count > 0
            ? objectType.ObjectMatchingRules.Max(r => r.Order) + 1
            : 0);

        var rule = new ObjectMatchingRule
        {
            Order = order,
            ConnectedSystemObjectTypeId = objectType.Id,
            ConnectedSystemObjectType = objectType,
            MetaverseObjectTypeId = metaverseObjectType.Id,
            MetaverseObjectType = metaverseObjectType,
            TargetMetaverseAttributeId = targetMvAttr.Id,
            TargetMetaverseAttribute = targetMvAttr
        };

        var sourcesError = TryBuildObjectMatchingRuleSources(request.Sources, objectType, ruleId: 0, out var sources);
        if (sourcesError != null)
            return sourcesError;
        rule.Sources.AddRange(sources);

        // Omitted, the setting follows the sources' case-exact declaration, as the portal's does (#2051).
        rule.CaseSensitive = request.CaseSensitive ?? ObjectMatchingDefaults.CaseSensitiveFor(rule.Sources);

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateObjectMatchingRuleAsync(rule, apiKey);
            else
                await _application.ConnectedSystems.CreateObjectMatchingRuleAsync(rule, initiatedBy);

            _logger.LogInformation("Created Object Matching Rule {RuleId} for Connected System {SystemId}", rule.Id, connectedSystemId);

            return CreatedAtRoute("GetObjectMatchingRule",
                new { connectedSystemId, ruleId = rule.Id },
                await ObjectMatchingRuleSaveResponseAsync(rule));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        catch (InvalidDataException ex)
        {
            // The application layer refuses a rule that could never work (#1458) or whose scope the system's
            // matching mode would never consult (#1569); both are the caller's configuration to correct.
            _logger.LogWarning(ex, "Refused Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Update an Object Matching Rule
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="ruleId">The unique identifier of the Matching Rule.</param>
    /// <param name="request">The update request.</param>
    /// <returns>The updated Object Matching Rule.</returns>
    /// <response code="200">Object Matching Rule updated successfully. <c>awaitingSynchronisation</c> names the Connected System Object
    /// Type the change makes its Connected System's next synchronisation process in full, with how many objects that is and
    /// about how long it takes.</response>
    /// <response code="400">Invalid request data.</response>
    /// <response code="404">Connected System or Matching Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPut("connected-systems/{connectedSystemId:int}/matching-rules/{ruleId:int}", Name = "UpdateObjectMatchingRule")]
    [ProducesResponseType(typeof(ObjectMatchingRuleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateObjectMatchingRuleAsync(int connectedSystemId, int ruleId, [FromBody] UpdateObjectMatchingRuleRequest request)
    {
        _logger.LogInformation("Updating Object Matching Rule {RuleId} for Connected System {SystemId}", ruleId, connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for matching rule update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var rule = await _application.ConnectedSystems.GetObjectMatchingRuleAsync(ruleId);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found."));

        // Verify the rule belongs to this Connected System
        if (rule.ConnectedSystemObjectType?.ConnectedSystemId != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found in Connected System {connectedSystemId}."));

        // Update order if specified
        if (request.Order.HasValue)
            rule.Order = request.Order.Value;

        // Update Metaverse Object Type if specified
        if (request.MetaverseObjectTypeId.HasValue)
        {
            var metaverseObjectType = await _application.Metaverse.GetMetaverseObjectTypeAsync(request.MetaverseObjectTypeId.Value, false);
            if (metaverseObjectType == null)
                return NotFound(ApiErrorResponse.NotFound($"Metaverse Object Type with ID {request.MetaverseObjectTypeId} not found."));

            rule.MetaverseObjectTypeId = metaverseObjectType.Id;
            rule.MetaverseObjectType = metaverseObjectType;
        }

        // Update target MV attribute if specified
        if (request.TargetMetaverseAttributeId.HasValue)
        {
            var mvAttributes = await _application.Metaverse.GetMetaverseAttributesAsync();
            var targetMvAttr = mvAttributes?.FirstOrDefault(a => a.Id == request.TargetMetaverseAttributeId.Value);
            if (targetMvAttr == null)
                return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {request.TargetMetaverseAttributeId} not found."));

            rule.TargetMetaverseAttributeId = targetMvAttr.Id;
            rule.TargetMetaverseAttribute = targetMvAttr;
        }

        // Update sources if specified, replacing the existing ones
        if (request.Sources != null)
        {
            var objectType = connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Id == rule.ConnectedSystemObjectTypeId);
            var sourcesError = TryBuildObjectMatchingRuleSources(request.Sources, objectType, rule.Id, out var sources);
            if (sourcesError != null)
                return sourcesError;

            rule.Sources.Clear();
            rule.Sources.AddRange(sources);
        }

        // Update case sensitivity if specified
        if (request.CaseSensitive.HasValue)
            rule.CaseSensitive = request.CaseSensitive.Value;

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.UpdateObjectMatchingRuleAsync(rule, apiKey, request.ToConfigurationTestGateOptions());
            else
                await _application.ConnectedSystems.UpdateObjectMatchingRuleAsync(rule, initiatedBy, request.ToConfigurationTestGateOptions());

            _logger.LogInformation("Updated Object Matching Rule {RuleId} for Connected System {SystemId}", ruleId, connectedSystemId);

            return Ok(await ObjectMatchingRuleSaveResponseAsync(rule));
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        catch (InvalidDataException ex)
        {
            // The application layer refuses a rule edited into a shape that could never work (#1458).
            _logger.LogWarning(ex, "Refused Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Delete an Object Matching Rule
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="ruleId">The unique identifier of the Matching Rule.</param>
    /// <returns>No content on success.</returns>
    /// <response code="204">Object Matching Rule deleted successfully.</response>
    /// <response code="404">Connected System or Matching Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpDelete("connected-systems/{connectedSystemId:int}/matching-rules/{ruleId:int}", Name = "DeleteObjectMatchingRule")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteObjectMatchingRuleAsync(int connectedSystemId, int ruleId)
    {
        _logger.LogInformation("Deleting Object Matching Rule {RuleId} for Connected System {SystemId}", ruleId, connectedSystemId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for matching rule deletion");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Core retrieval — the rule itself is loaded via its own repository method below.
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        var rule = await _application.ConnectedSystems.GetObjectMatchingRuleAsync(ruleId);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found."));

        // Verify the rule belongs to this Connected System
        if (rule.ConnectedSystemObjectType?.ConnectedSystemId != connectedSystemId)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found in Connected System {connectedSystemId}."));

        var apiKey = await GetCurrentApiKeyAsync();
        if (apiKey != null)
            await _application.ConnectedSystems.DeleteObjectMatchingRuleAsync(rule, apiKey);
        else
            await _application.ConnectedSystems.DeleteObjectMatchingRuleAsync(rule, initiatedBy);

        _logger.LogInformation("Deleted Object Matching Rule {RuleId} for Connected System {SystemId}", ruleId, connectedSystemId);

        return NoContent();
    }

    #endregion

    #region Synchronisation Rule Object Matching Rules (Advanced Mode)

    /// <summary>
    /// The response to a create or update of an Object Matching Rule: the rule, with the Connected System Object Types the save
    /// recorded as awaiting synchronisation and what processing them costs (#2615).
    /// </summary>
    private async Task<ObjectMatchingRuleDto> ObjectMatchingRuleSaveResponseAsync(ObjectMatchingRule rule)
    {
        var dto = ObjectMatchingRuleDto.FromEntity(rule);
        dto.AwaitingSynchronisation = await _application.ConnectedSystems.TakeRecordedAwaitingSynchronisationAsync();
        return dto;
    }

    /// <summary>
    /// Builds an Object Matching Rule's sources from a request. Each source names exactly one of a Connected System
    /// attribute on <paramref name="objectType"/> or an expression (#2052); whether the rule they make up is workable
    /// is the application layer's to decide, so an expression is passed through for it to judge.
    /// </summary>
    /// <returns>The response to send instead when a source cannot be built; null when every source was built.</returns>
    private IActionResult? TryBuildObjectMatchingRuleSources(
        IEnumerable<CreateObjectMatchingRuleSourceRequest> requests,
        ConnectedSystemObjectType? objectType,
        int ruleId,
        out List<ObjectMatchingRuleSource> sources)
    {
        sources = [];
        foreach (var sourceRequest in requests)
        {
            var hasExpression = !string.IsNullOrWhiteSpace(sourceRequest.Expression);
            if (sourceRequest.ConnectedSystemAttributeId.HasValue && hasExpression)
                return BadRequest(ApiErrorResponse.BadRequest("A source gives either ConnectedSystemAttributeId or Expression, not both."));

            var source = new ObjectMatchingRuleSource { Order = sourceRequest.Order, ObjectMatchingRuleId = ruleId };
            if (sourceRequest.ConnectedSystemAttributeId is { } attributeId)
            {
                var csAttr = objectType?.Attributes?.FirstOrDefault(a => a.Id == attributeId);
                if (csAttr == null)
                    return NotFound(ApiErrorResponse.NotFound($"Connected System attribute with ID {attributeId} not found in object type."));
                source.ConnectedSystemAttributeId = csAttr.Id;
                source.ConnectedSystemAttribute = csAttr;
            }
            else if (hasExpression)
            {
                source.Expression = sourceRequest.Expression;
            }
            else
            {
                return BadRequest(ApiErrorResponse.BadRequest("Each source must give ConnectedSystemAttributeId or Expression."));
            }

            sources.Add(source);
        }

        return null;
    }

    /// <summary>
    /// List Object Matching Rules for a Synchronisation Rule
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <returns>A list of Object Matching Rules.</returns>
    /// <response code="200">Returns the list of Object Matching Rules.</response>
    /// <response code="404">Synchronisation Rule not found.</response>
    [HttpGet("sync-rules/{syncRuleId:int}/matching-rules", Name = "GetSyncRuleObjectMatchingRules")]
    [ProducesResponseType(typeof(IEnumerable<ObjectMatchingRuleDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSyncRuleObjectMatchingRulesAsync(int syncRuleId)
    {
        _logger.LogInformation("Getting Object Matching Rules for Synchronisation Rule {SyncRuleId}", syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var rules = syncRule.ObjectMatchingRules
            .OrderBy(r => r.Order)
            .Select(ObjectMatchingRuleDto.FromEntity)
            .ToList();

        return Ok(rules);
    }

    /// <summary>
    /// Get an Object Matching Rule for a Synchronisation Rule
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="ruleId">The unique identifier of the Matching Rule.</param>
    /// <returns>The Object Matching Rule.</returns>
    /// <response code="200">Returns the Object Matching Rule.</response>
    /// <response code="404">Synchronisation Rule or Matching Rule not found.</response>
    [HttpGet("sync-rules/{syncRuleId:int}/matching-rules/{ruleId:int}", Name = "GetSyncRuleObjectMatchingRule")]
    [ProducesResponseType(typeof(ObjectMatchingRuleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSyncRuleObjectMatchingRuleAsync(int syncRuleId, int ruleId)
    {
        _logger.LogInformation("Getting Object Matching Rule {RuleId} for Synchronisation Rule {SyncRuleId}", ruleId, syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var rule = syncRule.ObjectMatchingRules.FirstOrDefault(r => r.Id == ruleId);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found on Synchronisation Rule {syncRuleId}."));

        return Ok(ObjectMatchingRuleDto.FromEntity(rule));
    }

    /// <summary>
    /// Create an Object Matching Rule on a Synchronisation Rule
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="request">The rule creation request.</param>
    /// <returns>The created Object Matching Rule.</returns>
    /// <response code="201">Object Matching Rule created successfully. <c>awaitingSynchronisation</c> names the Connected System Object
    /// Type the new rule makes its Connected System's next synchronisation process in full, with how many objects that is and
    /// about how long it takes.</response>
    /// <response code="400">Invalid request data.</response>
    /// <response code="404">Synchronisation Rule or referenced entities not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/matching-rules", Name = "CreateSyncRuleObjectMatchingRule")]
    [ProducesResponseType(typeof(ObjectMatchingRuleDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateSyncRuleObjectMatchingRuleAsync(int syncRuleId, [FromBody] CreateSyncRuleObjectMatchingRuleRequest request)
    {
        _logger.LogInformation("Creating Object Matching Rule for Synchronisation Rule {SyncRuleId}", syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for matching rule creation");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        // Validate target MV attribute exists
        var mvAttributes = await _application.Metaverse.GetMetaverseAttributesAsync();
        var targetMvAttr = mvAttributes?.FirstOrDefault(a => a.Id == request.TargetMetaverseAttributeId);
        if (targetMvAttr == null)
            return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {request.TargetMetaverseAttributeId} not found."));

        // Calculate order if not specified
        var order = request.Order ?? (syncRule.ObjectMatchingRules.Count > 0
            ? syncRule.ObjectMatchingRules.Max(r => r.Order) + 1
            : 0);

        var rule = new ObjectMatchingRule
        {
            Order = order,
            SyncRuleId = syncRule.Id,
            SyncRule = syncRule,
            TargetMetaverseAttributeId = targetMvAttr.Id,
            TargetMetaverseAttribute = targetMvAttr
        };

        // Add sources - for advanced mode, sources read the Synchronisation Rule's object type
        var sourcesError = TryBuildObjectMatchingRuleSources(request.Sources, syncRule.ConnectedSystemObjectType, ruleId: 0, out var sources);
        if (sourcesError != null)
            return sourcesError;
        rule.Sources.AddRange(sources);

        // Omitted, the setting follows the sources' case-exact declaration, as the portal's does (#2051).
        rule.CaseSensitive = request.CaseSensitive ?? ObjectMatchingDefaults.CaseSensitiveFor(rule.Sources);

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.CreateObjectMatchingRuleAsync(rule, apiKey);
            else
                await _application.ConnectedSystems.CreateObjectMatchingRuleAsync(rule, initiatedBy);

            _logger.LogInformation("Created Object Matching Rule {RuleId} for Synchronisation Rule {SyncRuleId}", rule.Id, syncRuleId);

            return CreatedAtRoute("GetSyncRuleObjectMatchingRule",
                new { syncRuleId, ruleId = rule.Id },
                await ObjectMatchingRuleSaveResponseAsync(rule));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to create Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        catch (InvalidDataException ex)
        {
            // The application layer refuses a rule that could never work (#1458) or whose scope the system's
            // matching mode would never consult (#1569); both are the caller's configuration to correct.
            _logger.LogWarning(ex, "Refused Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Update an Object Matching Rule on a Synchronisation Rule
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="ruleId">The unique identifier of the Matching Rule.</param>
    /// <param name="request">The update request.</param>
    /// <returns>The updated Object Matching Rule.</returns>
    /// <response code="200">Object Matching Rule updated successfully. <c>awaitingSynchronisation</c> names the Connected System Object
    /// Type the change makes its Connected System's next synchronisation process in full, with how many objects that is and
    /// about how long it takes.</response>
    /// <response code="400">Invalid request data.</response>
    /// <response code="404">Synchronisation Rule or Matching Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="409">The change stops one or more configuration test cases passing, so nothing was saved; the body names each case and what it now gives. Send the change again with <c>acceptNewResults</c> or <c>saveAnyway</c> to go ahead.</response>
    [HttpPut("sync-rules/{syncRuleId:int}/matching-rules/{ruleId:int}", Name = "UpdateSyncRuleObjectMatchingRule")]
    [ProducesResponseType(typeof(ObjectMatchingRuleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ConfigurationTestGateResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateSyncRuleObjectMatchingRuleAsync(int syncRuleId, int ruleId, [FromBody] UpdateObjectMatchingRuleRequest request)
    {
        _logger.LogInformation("Updating Object Matching Rule {RuleId} for Synchronisation Rule {SyncRuleId}", ruleId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for matching rule update");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var rule = await _application.ConnectedSystems.GetObjectMatchingRuleAsync(ruleId);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found."));

        // Verify the rule belongs to this Synchronisation Rule
        if (rule.SyncRuleId != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found on Synchronisation Rule {syncRuleId}."));

        // Update order if specified
        if (request.Order.HasValue)
            rule.Order = request.Order.Value;

        // Update target MV attribute if specified
        if (request.TargetMetaverseAttributeId.HasValue)
        {
            var mvAttributes = await _application.Metaverse.GetMetaverseAttributesAsync();
            var targetMvAttr = mvAttributes?.FirstOrDefault(a => a.Id == request.TargetMetaverseAttributeId.Value);
            if (targetMvAttr == null)
                return NotFound(ApiErrorResponse.NotFound($"Metaverse attribute with ID {request.TargetMetaverseAttributeId} not found."));

            rule.TargetMetaverseAttributeId = targetMvAttr.Id;
            rule.TargetMetaverseAttribute = targetMvAttr;
        }

        // Update sources if specified, replacing the existing ones
        if (request.Sources != null)
        {
            var sourcesError = TryBuildObjectMatchingRuleSources(request.Sources, syncRule.ConnectedSystemObjectType, rule.Id, out var sources);
            if (sourcesError != null)
                return sourcesError;

            rule.Sources.Clear();
            rule.Sources.AddRange(sources);
        }

        // Update case sensitivity if specified
        if (request.CaseSensitive.HasValue)
            rule.CaseSensitive = request.CaseSensitive.Value;

        try
        {
            var apiKey = await GetCurrentApiKeyAsync();
            if (apiKey != null)
                await _application.ConnectedSystems.UpdateObjectMatchingRuleAsync(rule, apiKey, request.ToConfigurationTestGateOptions());
            else
                await _application.ConnectedSystems.UpdateObjectMatchingRuleAsync(rule, initiatedBy, request.ToConfigurationTestGateOptions());

            _logger.LogInformation("Updated Object Matching Rule {RuleId} for Synchronisation Rule {SyncRuleId}", ruleId, syncRuleId);

            return Ok(await ObjectMatchingRuleSaveResponseAsync(rule));
        }
        catch (ConfigurationTestsRegressedException ex)
        {
            return ConfigurationTestsRegressed(ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Failed to update Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
        catch (InvalidDataException ex)
        {
            // The application layer refuses a rule edited into a shape that could never work (#1458).
            _logger.LogWarning(ex, "Refused Object Matching Rule: {Message}", ex.Message);
            return BadRequest(ApiErrorResponse.BadRequest(ex.Message));
        }
    }

    /// <summary>
    /// Delete an Object Matching Rule from a Synchronisation Rule
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    /// <param name="ruleId">The unique identifier of the Matching Rule.</param>
    /// <returns>No content on success.</returns>
    /// <response code="204">Object Matching Rule deleted successfully.</response>
    /// <response code="404">Synchronisation Rule or Matching Rule not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpDelete("sync-rules/{syncRuleId:int}/matching-rules/{ruleId:int}", Name = "DeleteSyncRuleObjectMatchingRule")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteSyncRuleObjectMatchingRuleAsync(int syncRuleId, int ruleId)
    {
        _logger.LogInformation("Deleting Object Matching Rule {RuleId} from Synchronisation Rule {SyncRuleId}", ruleId, syncRuleId);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for matching rule deletion");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var rule = await _application.ConnectedSystems.GetObjectMatchingRuleAsync(ruleId);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found."));

        // Verify the rule belongs to this Synchronisation Rule
        if (rule.SyncRuleId != syncRuleId)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found on Synchronisation Rule {syncRuleId}."));

        var apiKey = await GetCurrentApiKeyAsync();
        if (apiKey != null)
            await _application.ConnectedSystems.DeleteObjectMatchingRuleAsync(rule, apiKey);
        else
            await _application.ConnectedSystems.DeleteObjectMatchingRuleAsync(rule, initiatedBy);

        _logger.LogInformation("Deleted Object Matching Rule {RuleId} from Synchronisation Rule {SyncRuleId}", ruleId, syncRuleId);

        return NoContent();
    }

    #endregion

    #region Object Matching Mode Switching

    /// <summary>
    /// Switch the Object Matching mode for a Connected System
    /// </summary>
    /// <remarks>
    /// When switching to advanced mode, Matching Rules are copied from Object Types to Synchronisation Rules. When switching to simple mode, Matching Rules are migrated from Synchronisation Rules to Object Types.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    /// <param name="request">The mode switch request.</param>
    /// <returns>The result of the mode switch operation.</returns>
    /// <response code="200">Mode switched successfully.</response>
    /// <response code="400">Mode switch failed.</response>
    /// <response code="404">Connected System not found.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/matching-mode", Name = "SwitchObjectMatchingMode")]
    [ProducesResponseType(typeof(ObjectMatchingModeSwitchResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SwitchObjectMatchingModeAsync(int connectedSystemId, [FromBody] SwitchObjectMatchingModeRequest request)
    {
        _logger.LogInformation("Switching object matching mode for Connected System {SystemId} to {Mode}", connectedSystemId, request.Mode);

        var initiatedBy = await GetCurrentUserAsync();
        if (initiatedBy == null && !IsApiKeyAuthenticated())
        {
            _logger.LogWarning("Could not identify user from JWT claims for matching mode switch");
            return Unauthorized(ApiErrorResponse.Unauthorised("Could not identify user from authentication token."));
        }

        // Get the Connected System with change tracking since matching mode switch modifies and saves it
        var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true);
        if (connectedSystem == null)
            return NotFound(ApiErrorResponse.NotFound($"Connected System with ID {connectedSystemId} not found."));

        // The switch creates Activities, and every Activity must be attributed to a security principal, so an API
        // key caller has to reach the API key overload; handing it a null user fails the attribution check.
        var apiKey = await GetCurrentApiKeyAsync();
        var result = apiKey != null
            ? await _application.ConnectedSystems.SwitchObjectMatchingModeAsync(connectedSystem, request.Mode, apiKey)
            : await _application.ConnectedSystems.SwitchObjectMatchingModeAsync(connectedSystem, request.Mode, initiatedBy);

        if (!result.Success)
        {
            _logger.LogWarning("Failed to switch matching mode for Connected System {SystemId}: {Error}", connectedSystemId, LogSanitiser.Sanitise(result.ErrorMessage));
            return BadRequest(ApiErrorResponse.BadRequest(result.ErrorMessage ?? "Failed to switch object matching mode."));
        }

        _logger.LogInformation("Switched object matching mode for Connected System {SystemId} to {Mode}", connectedSystemId, result.NewMode);

        return Ok(result);
    }

    #endregion

    #region Expression Testing

    /// <summary>
    /// List the expression functions
    /// </summary>
    /// <remarks>
    /// Every built-in function an expression can call, with its signature, parameters, what it returns, a description and
    /// an example: the same list the expression editor's Insert function menu offers. Functions come back grouped by
    /// category, in the order the Expressions reference lists them.
    /// </remarks>
    /// <param name="name">Only functions whose name contains this text, ignoring case.</param>
    /// <param name="category">Only functions in this category.</param>
    /// <returns>The matching functions.</returns>
    /// <response code="200">The matching functions; empty when none match.</response>
    /// <response code="400">The category is not one of the categories.</response>
    /// <response code="401">Authentication required.</response>
    [HttpGet("expression-functions", Name = "GetExpressionFunctions")]
    [ProducesResponseType(typeof(IEnumerable<ExpressionFunctionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public IActionResult GetExpressionFunctions([FromQuery] string? name = null, [FromQuery] ExpressionFunctionCategory? category = null)
    {
        var functions = ExpressionFunctionCatalogue.All.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(name))
        {
            var search = name.Trim();
            functions = functions.Where(f => f.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        if (category is { } wanted)
            functions = functions.Where(f => f.Category == wanted);

        return Ok(functions.Select(ExpressionFunctionDto.FromFunction).ToList());
    }

    /// <summary>
    /// Test an expression with sample Attribute data
    /// </summary>
    /// <remarks>
    /// Given <c>syncRuleId</c> and <c>mappingId</c>, the expression is tested as that Attribute Flow, by the same code a
    /// synchronisation runs: each sample is converted to its attribute's type, then the Attribute Flow's Missing Input
    /// Behaviour, the expression, value processing and conversion to the target attribute's type apply in turn, and
    /// <c>outcome</c> says what the target would be given. Without them, the expression is evaluated alone.
    /// </remarks>
    /// <param name="request">The test expression request containing the expression and sample Attribute Values.</param>
    /// <returns>The result of evaluating the expression.</returns>
    /// <response code="200">Expression evaluated successfully.</response>
    /// <response code="400">Invalid expression or test data.</response>
    /// <response code="401">Authentication required.</response>
    /// <response code="404">The Synchronisation Rule or Attribute Flow was not found.</response>
    [HttpPost("test-expression", Name = "TestExpression")]
    [ProducesResponseType(typeof(TestExpressionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestExpressionAsync([FromBody] TestExpressionRequest request)
    {
        _logger.LogDebug("Testing expression: {Expression}", LogSanitiser.Sanitise(request.Expression));

        // A Generated Value with no base expression has nothing to type, so the expression may be omitted for one;
        // the Attribute Flow path decides.
        var testsAttributeFlow = request.SyncRuleId.HasValue && request.MappingId.HasValue;
        if (string.IsNullOrWhiteSpace(request.Expression) && !testsAttributeFlow)
            return BadRequest(ApiErrorResponse.BadRequest("Expression is required."));

        if (request.SyncRuleId.HasValue != request.MappingId.HasValue)
            return BadRequest(ApiErrorResponse.BadRequest("Give both syncRuleId and mappingId to test the expression as an Attribute Flow, or neither."));

        if (!request.SyncRuleId.HasValue && (request.ConnectedSystemObjectId.HasValue || request.MetaverseObjectId.HasValue))
            return BadRequest(ApiErrorResponse.BadRequest("Values can be loaded from an object only when testing the expression as an Attribute Flow: give syncRuleId and mappingId too."));

        // First validate the expression syntax
        var validationResult = string.IsNullOrWhiteSpace(request.Expression)
            ? ExpressionValidationResult.Success()
            : _expressionEvaluator.Validate(request.Expression);
        if (!validationResult.IsValid)
        {
            return Ok(new TestExpressionResponse
            {
                IsValid = false,
                ErrorMessage = validationResult.ErrorMessage,
                ErrorPosition = validationResult.ErrorPosition
            });
        }

        if (request.SyncRuleId is { } syncRuleId && request.MappingId is { } mappingId)
            return await TestExpressionAsAttributeFlowAsync(request, syncRuleId, mappingId);

        // Build the context from the provided attribute values
        var context = new ExpressionContext(
            TestExpressionSampleValues.ToExpressionAttributes(request.MvAttributes),
            TestExpressionSampleValues.ToExpressionAttributes(request.CsAttributes))
        {
            NowUtc = AsUtc(request.AsOf)
        };

        // Evaluate the expression
        var testResult = _expressionEvaluator.Test(request.Expression, context);

        return Ok(new TestExpressionResponse
        {
            IsValid = testResult.IsValid,
            Result = testResult.Result,
            // The same lines the portal's tester shows, through the same helper, so an expression reads the same on
            // every surface (#2179): the typed Result alone serialises a date in JSON's form and Binary as base64.
            ResultLines = testResult.IsValid ? ExpressionText.ToDisplayLines(testResult.Result) : null,
            ResultType = testResult.ResultType,
            ErrorMessage = testResult.ErrorMessage
        });
    }

    /// <summary>
    /// Tests the request's expression as an Attribute Flow (#2055), through <see cref="AttributeFlowTester"/>: the
    /// evaluation pipeline synchronisation runs.
    /// </summary>
    private async Task<IActionResult> TestExpressionAsAttributeFlowAsync(TestExpressionRequest request, int syncRuleId, int mappingId)
    {
        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var mapping = syncRule.AttributeFlowRules.FirstOrDefault(m => m.Id == mappingId);
        if (mapping == null)
            return NotFound(ApiErrorResponse.NotFound($"Attribute Flow with ID {mappingId} not found on Synchronisation Rule {syncRuleId}."));

        var target = (Name: mapping.TargetMetaverseAttribute?.Name ?? mapping.TargetConnectedSystemAttribute?.Name,
            Type: mapping.TargetMetaverseAttribute?.Type ?? mapping.TargetConnectedSystemAttribute?.Type);
        if (target.Name == null)
            return BadRequest(ApiErrorResponse.BadRequest($"Attribute Flow {mappingId} has no target attribute to test against."));

        // Only a Generated Value with no base expression (its token alone) can be tested without one.
        var generated = mapping.Generation != null;
        if (string.IsNullOrWhiteSpace(request.Expression) && !(generated && AttributeFlowPipeline.GeneratedBaseSource(mapping) == null))
            return BadRequest(ApiErrorResponse.BadRequest("Expression is required."));

        // The expression under test takes the Attribute Flow's own Missing Input Behaviour.
        var source = string.IsNullOrWhiteSpace(request.Expression) ? null : new SyncRuleMappingSource
        {
            Expression = request.Expression,
            MissingInputBehaviour = mapping.Sources.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Expression))?.MissingInputBehaviour
                ?? MissingInputBehaviour.EvaluateAnyway
        };

        var loaded = await LoadTestInputsFromObjectsAsync(request, syncRule);
        if (loaded.Problem != null)
            return loaded.Problem;

        // A sample replaces the loaded value for its attribute, so a real object's values can be edited.
        var samples = TestExpressionSampleValues.ToTestInputs(request.CsAttributes, ExpressionInputSource.ConnectedSystem)
            .Concat(TestExpressionSampleValues.ToTestInputs(request.MvAttributes, ExpressionInputSource.Metaverse))
            .ToList();
        var inputs = samples
            .Concat(loaded.Inputs.Where(fromObject => !samples.Any(sample =>
                sample.Source == fromObject.Source && string.Equals(sample.AttributeName, fromObject.AttributeName, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        var tested = AttributeFlowTester.Test(syncRule, mapping, source, inputs, _expressionEvaluator, AsUtc(request.AsOf));
        var response = new TestExpressionResponse
        {
            TargetAttributeName = target.Name,
            TargetAttributeType = target.Type,
            Inputs = AttributeFlowTester.DescribeInputs(syncRule, request.Expression)
                .Select(input => new TestExpressionInputDto
                {
                    Input = input.Accessor,
                    Type = input.Type,
                    Plurality = input.Plurality,
                    ValueLines = inputs
                        .Where(given => given.Source == input.Source && string.Equals(given.AttributeName, input.AttributeName, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(given => given.Values)
                        .Select(ExpressionText.Describe)
                        .ToList()
                })
                .ToList()
        };

        if (tested.InputErrors.Count > 0)
        {
            response.IsValid = false;
            response.InputErrors = tested.InputErrors;
            response.ErrorMessage = string.Join(" ", tested.InputErrors);
            return Ok(response);
        }

        if (tested.GeneratedBase is { } generatedBase)
            return Ok(DescribeGeneratedBase(response, tested, generatedBase, mapping.Generation!, target.Name));

        var evaluation = tested.Evaluation!;

        var description = AttributeFlowTester.Describe(evaluation, target.Name);
        var expressionResult = evaluation.Source.Result;
        response.IsValid = evaluation.Outcome != AttributeFlowOutcome.Error;
        response.Outcome = evaluation.Outcome;
        response.ErrorReason = evaluation.ErrorReason;
        response.OutcomeDescription = description;
        response.ErrorMessage = evaluation.Outcome == AttributeFlowOutcome.Error ? description : null;
        response.MissingInputs = evaluation.Source.MissingInputs.Count > 0 ? evaluation.Source.MissingInputs : null;
        response.Result = expressionResult;
        response.ResultLines = expressionResult != null ? ExpressionText.ToDisplayLines(expressionResult) : null;
        response.ResultType = expressionResult?.GetType().Name;
        response.ValueLines = evaluation.Outcome == AttributeFlowOutcome.Values ? evaluation.Values.Select(ExpressionText.Describe).ToList() : null;
        response.ValueProcessingSteps = tested.ValueProcessing?.Steps;
        response.ValueProcessingChanged = tested.ValueProcessing?.Changed;
        response.IfInputHasNoValue = tested.IfInputHasNoValue
            .Select(absent => new TestExpressionAbsentInputDto
            {
                Input = absent.Accessor,
                Outcome = absent.Evaluation.Outcome,
                ErrorReason = absent.Evaluation.ErrorReason,
                OutcomeDescription = AttributeFlowTester.Describe(absent.Evaluation, target.Name)
            })
            .ToList();
        return Ok(response);
    }

    /// <summary>
    /// Fills an Attribute Flow test's response for a Generated Value (#242): what its base expression gives generation,
    /// the test having stopped before generation as synchronisation does.
    /// </summary>
    private static TestExpressionResponse DescribeGeneratedBase(TestExpressionResponse response, AttributeFlowTestResult tested,
        GeneratedBaseEvaluation generatedBase, SyncRuleMappingGeneration generation, string targetName)
    {
        var description = AttributeFlowTester.DescribeGeneratedBase(generatedBase, generation, targetName);
        var expressionResult = generatedBase.Source?.Result;
        response.GeneratedValue = true;
        response.IsValid = generatedBase.Outcome != GeneratedBaseOutcome.Error;
        response.BaseOutcome = generatedBase.Outcome;
        response.BaseValue = generatedBase.BaseValue;
        response.ErrorReason = generatedBase.ErrorReason;
        response.OutcomeDescription = description;
        response.ErrorMessage = generatedBase.Outcome == GeneratedBaseOutcome.Error ? description : null;
        response.MissingInputs = generatedBase.Source?.MissingInputs.Count > 0 ? generatedBase.Source.MissingInputs : null;
        response.Result = expressionResult;
        response.ResultLines = expressionResult != null ? ExpressionText.ToDisplayLines(expressionResult) : null;
        response.ResultType = expressionResult?.GetType().Name;
        response.ValueProcessingSteps = tested.ValueProcessing?.Steps;
        response.ValueProcessingChanged = tested.ValueProcessing?.Changed;
        response.IfInputHasNoValue = tested.GeneratedBaseIfInputHasNoValue
            .Select(absent => new TestExpressionAbsentInputDto
            {
                Input = absent.Accessor,
                BaseOutcome = absent.GeneratedBase.Outcome,
                ErrorReason = absent.GeneratedBase.ErrorReason,
                OutcomeDescription = AttributeFlowTester.DescribeGeneratedBase(absent.GeneratedBase, generation, targetName)
            })
            .ToList();
        return response;
    }

    /// <summary>
    /// The inputs an Attribute Flow test takes from real objects (#2055): a Connected System Object of the rule's
    /// Connected System for an import Attribute Flow, with the Metaverse Object it is joined to for any <c>mv[...]</c>
    /// input, and a Metaverse Object for an export Attribute Flow (or to supply an import flow's <c>mv[...]</c> inputs).
    /// </summary>
    private async Task<(IReadOnlyList<AttributeFlowTestInput> Inputs, IActionResult? Problem)> LoadTestInputsFromObjectsAsync(
        TestExpressionRequest request, SyncRule syncRule)
    {
        var inputs = new List<AttributeFlowTestInput>();
        var metaverseObjectId = request.MetaverseObjectId;

        if (request.ConnectedSystemObjectId is { } csoId)
        {
            if (syncRule.Direction == SyncRuleDirection.Export)
                return ([], BadRequest(ApiErrorResponse.BadRequest(
                    "An export Attribute Flow reads the Metaverse Object, so give metaverseObjectId rather than connectedSystemObjectId.")));

            var cso = await _application.ConnectedSystems.GetConnectedSystemObjectAsync(syncRule.ConnectedSystemId, csoId);
            if (cso == null)
                return ([], NotFound(ApiErrorResponse.NotFound(
                    $"Connected System Object with ID {csoId} not found in the Synchronisation Rule's Connected System.")));
            if (cso.TypeId != syncRule.ConnectedSystemObjectType.Id)
                return ([], BadRequest(ApiErrorResponse.BadRequest(
                    $"Connected System Object {csoId} is not a '{syncRule.ConnectedSystemObjectType.Name}', the object type this Synchronisation Rule synchronises.")));

            inputs.AddRange(AttributeFlowTester.InputsFromConnectedSystemObject(cso, syncRule.ConnectedSystemObjectType, request.Expression));

            // A Metaverse-Derived Attribute Flow (#1750) also reads the Metaverse Object the CSO is joined to.
            var readsMetaverse = ExpressionInputResolver.Resolve(request.Expression).Any(input => input.Source == ExpressionInputSource.Metaverse);
            if (metaverseObjectId == null && readsMetaverse && cso.MetaverseObjectId is { } joinedId
                && await _application.Metaverse.GetMetaverseObjectAsync(joinedId) is { } joined)
                inputs.AddRange(AttributeFlowTester.InputsFromMetaverseObject(joined, request.Expression));
        }

        if (metaverseObjectId is { } mvoId)
        {
            var mvo = await _application.Metaverse.GetMetaverseObjectAsync(mvoId);
            if (mvo == null)
                return ([], NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {mvoId} not found.")));

            inputs.AddRange(AttributeFlowTester.InputsFromMetaverseObject(mvo, request.Expression));
        }

        return (inputs, null);
    }

    #endregion

    #region Scope Testing

    /// <summary>
    /// Test a Synchronisation Rule's scoping criteria
    /// </summary>
    /// <remarks>
    /// Evaluates the rule's scoping criteria against an object holding the given values, by the same code a
    /// synchronisation runs, and explains the outcome criterion by criterion. Relative date criteria resolve against
    /// <c>asOf</c> (the current time when omitted), and <c>nextChange</c> says when the outcome would next change as
    /// time passes. Values can be given as samples, loaded from a real object (a Connected System Object for an import
    /// rule, a Metaverse Object for an export rule), or both, a sample replacing the object's value for its attribute.
    /// </remarks>
    /// <param name="syncRuleId">The Synchronisation Rule whose scoping criteria to test.</param>
    /// <param name="request">The values to test, and the instant to test as of.</param>
    /// <response code="200">The scoping criteria were evaluated, or the values could not be used (<c>isValid</c> false).</response>
    /// <response code="400">An object was given for the wrong side of the rule.</response>
    /// <response code="401">Authentication required.</response>
    /// <response code="404">The Synchronisation Rule or object was not found.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/scoping-criteria/test", Name = "TestSyncRuleScope")]
    [ProducesResponseType(typeof(TestScopeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestScopeAsync(int syncRuleId, [FromBody] TestScopeRequest request)
    {
        _logger.LogDebug("Testing the scope of Synchronisation Rule {Id}", syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var exporting = syncRule.Direction == SyncRuleDirection.Export;
        if (exporting && request.ConnectedSystemObjectId.HasValue)
            return BadRequest(ApiErrorResponse.BadRequest(
                "An export rule scopes Metaverse Objects, so give metaverseObjectId rather than connectedSystemObjectId."));
        if (!exporting && request.MetaverseObjectId.HasValue)
            return BadRequest(ApiErrorResponse.BadRequest(
                "An import rule scopes Connected System Objects, so give connectedSystemObjectId rather than metaverseObjectId."));

        IReadOnlyList<AttributeSample> loaded = [];
        if (request.ConnectedSystemObjectId is { } csoId)
        {
            var cso = await _application.ConnectedSystems.GetConnectedSystemObjectAsync(syncRule.ConnectedSystemId, csoId);
            if (cso == null)
                return NotFound(ApiErrorResponse.NotFound(
                    $"Connected System Object with ID {csoId} not found in the Synchronisation Rule's Connected System."));
            if (cso.TypeId != syncRule.ConnectedSystemObjectType.Id)
                return BadRequest(ApiErrorResponse.BadRequest(
                    $"Connected System Object {csoId} is not a '{syncRule.ConnectedSystemObjectType.Name}', the object type this Synchronisation Rule synchronises."));
            loaded = ScopeTester.InputsFromConnectedSystemObject(cso, syncRule);
        }
        else if (request.MetaverseObjectId is { } mvoId)
        {
            var mvo = await _application.Metaverse.GetMetaverseObjectAsync(mvoId);
            if (mvo == null)
                return NotFound(ApiErrorResponse.NotFound($"Metaverse Object with ID {mvoId} not found."));
            loaded = ScopeTester.InputsFromMetaverseObject(mvo, syncRule);
        }

        // A sample replaces the loaded value for its attribute, so a real object's values can be edited.
        var samples = TestExpressionSampleValues.ToAttributeSamples(request.Attributes).ToList();
        var inputs = samples
            .Concat(loaded.Where(fromObject => !samples.Any(sample =>
                string.Equals(sample.AttributeName, fromObject.AttributeName, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        // The connections a connection criterion (#2021) tests: as given, else the named object's own, else none.
        var connectedObjectTypeIds = request.ConnectedObjectTypeIds;
        if (connectedObjectTypeIds == null && exporting && request.MetaverseObjectId is { } objectId)
        {
            var connections = await _application.ExportEvaluation.ReadConnectionsAsync([objectId], [syncRule]);
            connectedObjectTypeIds = connections == null ? [] : [.. connections.JoinedObjectTypeIds(objectId)];
        }
        connectedObjectTypeIds ??= [];

        var asOf = AsUtc(request.AsOf) ?? DateTime.UtcNow;
        var tested = ScopeTester.Test(syncRule, inputs, asOf, connectedObjectTypeIds);
        var response = new TestScopeResponse
        {
            Connections = ScopeTester.DescribeConnections(syncRule)
                .Select(connection => new ConnectionSampleDto
                {
                    ConnectedObjectTypeId = connection.ConnectedObjectTypeId,
                    Description = connection.Description,
                    Connected = connectedObjectTypeIds.Contains(connection.ConnectedObjectTypeId)
                })
                .ToList(),
            IsValid = tested.Explanation != null,
            EvaluatedAt = asOf,
            Inputs = ScopeTester.DescribeInputs(syncRule)
                .Select(input => new AttributeSampleDto
                {
                    Attribute = input.AttributeName,
                    Type = input.Type,
                    Plurality = input.Plurality,
                    ValueLines = inputs
                        .Where(given => string.Equals(given.AttributeName, input.AttributeName, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(given => given.Values)
                        .Select(ExpressionText.Describe)
                        .ToList()
                })
                .ToList()
        };

        if (tested.Explanation is not { } explanation)
        {
            response.InputErrors = tested.InputErrors;
            return Ok(response);
        }

        response.Outcome = explanation.Outcome;
        response.Explanation = ScopingExplanationDto.FromModel(explanation);
        response.NextChange = tested.NextChange is { } change ? new TestScopeChangeDto { At = change.AtUtc, Outcome = change.Outcome } : null;
        return Ok(response);
    }

    /// <summary>
    /// A test's as-of instant in UTC. A time given without an offset is read as UTC, the API's time zone, rather than
    /// the server's local time.
    /// </summary>
    private static DateTime? AsUtc(DateTime? asOf) => asOf is not { } instant
        ? null
        : instant.Kind == DateTimeKind.Local ? instant.ToUniversalTime() : DateTime.SpecifyKind(instant, DateTimeKind.Utc);

    #endregion

    #region Object Matching Testing

    /// <summary>
    /// Test an Object Matching Rule on a Connected System
    /// </summary>
    /// <remarks>
    /// Works out what the rule would compare for an object holding the given values, by the same code a
    /// synchronisation runs: each sample is converted to its attribute's type, then the rule's source attribute or
    /// Expression gives the values, converted to the Metaverse attribute's type. With <c>lookUp</c>, the values are
    /// also looked up in the Metaverse as an import join would look them up, and the response says what a
    /// synchronisation would do: join, no match, or an ambiguous match. Nothing is written. Values can be given as
    /// samples, loaded from a Connected System Object of the rule's Object Type, or both, a sample replacing the
    /// object's value for its attribute.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System the rule belongs to.</param>
    /// <param name="ruleId">The Object Matching Rule to test.</param>
    /// <param name="request">The values to test, and whether to look them up.</param>
    /// <response code="200">The rule was evaluated, or the values could not be used (<c>isValid</c> false).</response>
    /// <response code="400">The Connected System Object is not of the rule's Object Type.</response>
    /// <response code="401">Authentication required.</response>
    /// <response code="404">The Connected System, rule or object was not found.</response>
    [HttpPost("connected-systems/{connectedSystemId:int}/matching-rules/{ruleId:int}/test", Name = "TestObjectMatchingRule")]
    [ProducesResponseType(typeof(TestMatchingRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestConnectedSystemMatchingRuleAsync(int connectedSystemId, int ruleId, [FromBody] TestMatchingRuleRequest request)
    {
        _logger.LogDebug("Testing Object Matching Rule {RuleId} on Connected System {SystemId}", ruleId, connectedSystemId);

        var rule = await _application.ConnectedSystems.GetObjectMatchingRuleAsync(ruleId);
        if (rule?.ConnectedSystemObjectTypeId is not { } objectTypeId
            || await GetObjectTypeInConnectedSystemAsync(connectedSystemId, objectTypeId) is not { } objectType)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found in Connected System {connectedSystemId}."));

        return await TestMatchingRuleAsync(rule, objectType, request);
    }

    /// <summary>
    /// Test an Object Matching Rule on a Synchronisation Rule
    /// </summary>
    /// <remarks>
    /// As the Connected System form, for a rule on a Synchronisation Rule (Synchronisation Rule mode): it reads the
    /// Synchronisation Rule's Connected System Object Type, and a lookup matches against its Metaverse Object Type.
    /// </remarks>
    /// <param name="syncRuleId">The Synchronisation Rule the rule belongs to.</param>
    /// <param name="ruleId">The Object Matching Rule to test.</param>
    /// <param name="request">The values to test, and whether to look them up.</param>
    /// <response code="200">The rule was evaluated, or the values could not be used (<c>isValid</c> false).</response>
    /// <response code="400">The Connected System Object is not of the rule's Object Type.</response>
    /// <response code="401">Authentication required.</response>
    /// <response code="404">The Synchronisation Rule, rule or object was not found.</response>
    [HttpPost("sync-rules/{syncRuleId:int}/matching-rules/{ruleId:int}/test", Name = "TestSyncRuleObjectMatchingRule")]
    [ProducesResponseType(typeof(TestMatchingRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestSyncRuleMatchingRuleAsync(int syncRuleId, int ruleId, [FromBody] TestMatchingRuleRequest request)
    {
        _logger.LogDebug("Testing Object Matching Rule {RuleId} on Synchronisation Rule {SyncRuleId}", ruleId, syncRuleId);

        var syncRule = await _application.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null)
            return NotFound(ApiErrorResponse.NotFound($"Synchronisation Rule with ID {syncRuleId} not found."));

        var rule = syncRule.ObjectMatchingRules.FirstOrDefault(r => r.Id == ruleId);
        if (rule == null)
            return NotFound(ApiErrorResponse.NotFound($"Object Matching Rule with ID {ruleId} not found on Synchronisation Rule {syncRuleId}."));

        // In Synchronisation Rule mode the rule matches against its Synchronisation Rule's Metaverse Object Type, as
        // synchronisation sets it before matching.
        rule.MetaverseObjectType = syncRule.MetaverseObjectType;
        return await TestMatchingRuleAsync(rule, syncRule.ConnectedSystemObjectType, request);
    }

    /// <summary>
    /// Tests <paramref name="rule"/> through the Object Matching tester (#2055), on samples, a real Connected System
    /// Object's values, or both.
    /// </summary>
    private async Task<IActionResult> TestMatchingRuleAsync(ObjectMatchingRule rule, ConnectedSystemObjectType objectType, TestMatchingRuleRequest request)
    {
        ConnectedSystemObject? tested = null;
        IReadOnlyList<AttributeSample> loaded = [];
        if (request.ConnectedSystemObjectId is { } csoId)
        {
            tested = await _application.ConnectedSystems.GetConnectedSystemObjectAsync(objectType.ConnectedSystemId, csoId);
            if (tested == null)
                return NotFound(ApiErrorResponse.NotFound($"Connected System Object with ID {csoId} not found in the rule's Connected System."));
            if (tested.TypeId != objectType.Id)
                return BadRequest(ApiErrorResponse.BadRequest(
                    $"Connected System Object {csoId} is not a '{objectType.Name}', the Object Type this Object Matching Rule reads."));
            loaded = _application.ObjectMatching.TestInputsFromConnectedSystemObject(tested, rule, objectType);
        }

        // A sample replaces the loaded value for its attribute, so a real object's values can be edited.
        var samples = TestExpressionSampleValues.ToAttributeSamples(request.Attributes).ToList();
        var inputs = samples
            .Concat(loaded.Where(fromObject => !samples.Any(sample =>
                string.Equals(sample.AttributeName, fromObject.AttributeName, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        var result = await _application.ObjectMatching.TestAsync(rule, objectType, inputs, request.LookUp, tested);
        var response = new TestMatchingRuleResponse
        {
            IsValid = result.Resolution != null,
            Inputs = _application.ObjectMatching.DescribeTestInputs(rule, objectType)
                .Select(input => new AttributeSampleDto
                {
                    Attribute = input.AttributeName,
                    Type = input.Type,
                    Plurality = input.Plurality,
                    ValueLines = inputs
                        .Where(given => string.Equals(given.AttributeName, input.AttributeName, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(given => given.Values)
                        .Select(ExpressionText.Describe)
                        .ToList()
                })
                .ToList()
        };

        if (result.Resolution is not { } resolution)
        {
            response.InputErrors = result.InputErrors;
            return Ok(response);
        }

        response.Outcome = resolution.Kind;
        response.ValueType = resolution.ValueType;
        response.ValueLines = resolution.Values.Select(ExpressionText.Describe).ToList();
        response.FailureMessage = resolution.FailureMessage;
        response.Lookup = result.Lookup is { } lookup
            ? new TestMatchingRuleLookupDto
            {
                Outcome = lookup.Outcome,
                Description = lookup.Description,
                MetaverseObjectId = lookup.MetaverseObjectId,
                MetaverseObjectName = lookup.MetaverseObjectName,
                Candidates = lookup.Candidates
                    .Select(candidate => new TestMatchingRuleCandidateDto
                    {
                        Id = candidate.CandidateId,
                        Name = candidate.DisplayNameSnapshot,
                        TypeName = candidate.TypeNameSnapshot,
                        MatchedValue = candidate.MatchedValue
                    })
                    .ToList(),
                CandidateTotal = lookup.Candidates.Count > 0 ? lookup.Candidates[0].CandidateTotal : null
            }
            : null;
        return Ok(response);
    }

    #endregion

    #region Private Helpers

    /// <summary>
    /// Checks if a Container belongs to a Connected System, traversing the parent Container chain if necessary.
    /// </summary>
    /// <param name="container">The Container to check.</param>
    /// <param name="connectedSystemId">The Connected System ID to check against.</param>
    /// <returns>True if the Container belongs to the Connected System.</returns>
    private static bool ContainerBelongsToConnectedSystem(ConnectedSystemContainer container, int connectedSystemId)
    {
        // Check if directly connected to the system
        if (container.ConnectedSystem?.Id == connectedSystemId)
            return true;

        // Check if connected via partition
        if (container.Partition?.ConnectedSystem?.Id == connectedSystemId)
            return true;

        // For nested containers, walk up the parent chain
        var current = container.ParentContainer;
        while (current != null)
        {
            if (current.ConnectedSystem?.Id == connectedSystemId)
                return true;
            if (current.Partition?.ConnectedSystem?.Id == connectedSystemId)
                return true;
            current = current.ParentContainer;
        }

        return false;
    }

    #endregion

    /// <summary>
    /// The 409 Conflict a save the save gate refused gets (#2055 Phase 4b): nothing was saved, and the body names each
    /// configuration test case the change stops passing.
    /// </summary>
    private ConflictObjectResult ConfigurationTestsRegressed(ConfigurationTestsRegressedException exception)
    {
        _logger.LogInformation("Refused a change that stops {Count} configuration test case(s) passing", exception.Regressions.Count);
        return Conflict(ConfigurationTestGateResponse.FromException(exception));
    }
}
