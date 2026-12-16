// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Asp.Versioning;
using JIM.Application;
using JIM.Application.Localisation;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Localisation;
using JIM.Utilities;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JIM.Web.Controllers.Api;

/// <summary>
/// API controller for pausing and resuming synchronisation, and reading whether it is paused (#1619).
/// </summary>
/// <remarks>
/// While synchronisation is paused, JIM starts no synchronisation work on its own: a Schedule that falls due is recorded
/// as skipped, and a Run Profile or Schedule requested through the REST API or PowerShell is refused with <c>409</c> and
/// the error code <c>SYNCHRONISATION_PAUSED</c> unless the request says <c>runWhilePaused=true</c>. Work already running
/// is not stopped.
/// </remarks>
[Route("api/v{version:apiVersion}/synchronisation-state")]
[ApiController]
[ApiVersion("1.0")]
[Authorize(Roles = "Administrator")]
[Produces("application/json")]
public class SynchronisationStateController(ILogger<SynchronisationStateController> logger, JimApplication application) : ApiControllerBase(application, logger)
{
    private readonly ILogger<SynchronisationStateController> _logger = logger;
    private readonly JimApplication _application = application;

    /// <summary>
    /// Get the synchronisation state
    /// </summary>
    /// <returns>Whether synchronisation is on or paused, the pause in force, the runs under way and the next due Schedule.</returns>
    /// <response code="200">The synchronisation state.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="403">The caller is not an Administrator.</response>
    [HttpGet(Name = "GetSynchronisationState")]
    [ProducesResponseType(typeof(SynchronisationStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetAsync()
    {
        _logger.LogTrace("Requested the synchronisation state");
        var state = await _application.SynchronisationState.GetAsync();
        return Ok(SynchronisationStateDto.FromState(state));
    }

    /// <summary>
    /// Pause synchronisation
    /// </summary>
    /// <remarks>
    /// Pauses synchronisation until it is resumed. Work already running finishes; nothing new starts on its own. Records one
    /// Activity naming who paused it and why.
    /// </remarks>
    /// <param name="request">The reason, and optionally how long the pause may last before the portal escalates it.</param>
    /// <returns>The synchronisation state, now paused.</returns>
    /// <response code="200">Synchronisation is now paused.</response>
    /// <response code="400">The reason is missing or longer than 500 characters, or <c>warnAfter</c> is not longer than zero.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="403">The caller is not an Administrator.</response>
    /// <response code="409">Synchronisation is already paused (<c>SYNCHRONISATION_ALREADY_PAUSED</c>); the message names who paused it and why. Nothing is changed.</response>
    [HttpPost("pause", Name = "PauseSynchronisation")]
    [ProducesResponseType(typeof(SynchronisationStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PauseAsync([FromBody] PauseSynchronisationRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        var reason = request?.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            errors["reason"] = ["A reason is required."];
        else if (reason.Length > SynchronisationPause.ReasonMaxLength)
            errors["reason"] = [$"The reason must be {SynchronisationPause.ReasonMaxLength} characters or fewer."];

        if (request?.WarnAfter is { } warnAfter && warnAfter <= TimeSpan.Zero)
            errors["warnAfter"] = ["The warning threshold must be longer than zero."];

        if (errors.Count > 0)
            return BadRequest(ApiErrorResponse.ValidationError("The request is not valid.", errors));

        if (!TryGetInitiatorInfo(out var initiatorType, out var initiatorId, out var initiatorName))
            return UnidentifiedInitiator();

        _logger.LogInformation("Pausing synchronisation: {Reason}", LogSanitiser.Sanitise(reason));

        SynchronisationPauseResult result;
        try
        {
            result = await _application.SynchronisationState.PauseAsync(reason!, request!.WarnAfter, initiatorType, initiatorId, initiatorName);
        }
        catch (ArgumentException ex)
        {
            // The application layer's own validation, a backstop for the checks above.
            return BadRequest(ApiErrorResponse.ValidationError(MessageOf(ex)));
        }

        if (!result.Paused)
        {
            return Conflict(ApiErrorResponse.SynchronisationAlreadyPaused(
                ActivityMessage.SynchronisationPausedRefusal(result.Pause).ToEnglish()));
        }

        return Ok(SynchronisationStateDto.FromState(await _application.SynchronisationState.GetAsync()));
    }

    /// <summary>
    /// Resume synchronisation
    /// </summary>
    /// <remarks>
    /// Ends the pause. Schedules start again at their next due time; runs skipped while paused are not made up. Records one
    /// Activity with how long synchronisation was paused and what the pause held back.
    /// </remarks>
    /// <param name="request">Optional: a note recorded with the resume, at most 500 characters. The body may be omitted.</param>
    /// <returns>The synchronisation state, now on.</returns>
    /// <response code="200">Synchronisation is now on.</response>
    /// <response code="400">The note is longer than 500 characters.</response>
    /// <response code="401">User could not be identified from authentication token.</response>
    /// <response code="403">The caller is not an Administrator.</response>
    /// <response code="409">Synchronisation is not paused (<c>SYNCHRONISATION_NOT_PAUSED</c>). Nothing is changed.</response>
    [HttpPost("resume", Name = "ResumeSynchronisation")]
    [ProducesResponseType(typeof(SynchronisationStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResumeAsync([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ResumeSynchronisationRequest? request = null)
    {
        var note = request?.Note?.Trim();
        if (note is { Length: > ResumeSynchronisationRequest.NoteMaxLength })
        {
            return BadRequest(ApiErrorResponse.ValidationError("The request is not valid.", new Dictionary<string, string[]>
            {
                ["note"] = [$"The note must be {ResumeSynchronisationRequest.NoteMaxLength} characters or fewer."]
            }));
        }

        if (!TryGetInitiatorInfo(out var initiatorType, out var initiatorId, out var initiatorName))
            return UnidentifiedInitiator();

        _logger.LogInformation("Resuming synchronisation");
        var result = await _application.SynchronisationState.ResumeAsync(string.IsNullOrEmpty(note) ? null : note, initiatorType, initiatorId, initiatorName);
        if (!result.Resumed)
            return Conflict(ApiErrorResponse.SynchronisationNotPaused("Synchronisation is not paused."));

        return Ok(SynchronisationStateDto.FromState(await _application.SynchronisationState.GetAsync()));
    }

    private static string MessageOf(Exception exception) => exception.DetailOf()?.ToEnglish() ?? exception.Message;
}
