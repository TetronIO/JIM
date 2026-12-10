// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Web.Models.Api;

/// <summary>
/// Standardised error response for API errors.
/// </summary>
public class ApiErrorResponse
{
    /// <summary>
    /// A machine-readable error code.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// A human-readable error message.
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Optional detailed information about the error.
    /// </summary>
    public string? Details { get; set; }

    /// <summary>
    /// Validation errors keyed by field name.
    /// </summary>
    public Dictionary<string, string[]>? ValidationErrors { get; set; }

    /// <summary>
    /// UTC timestamp when the error occurred.
    /// </summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Creates a validation error response.
    /// </summary>
    public static ApiErrorResponse ValidationError(string message, Dictionary<string, string[]>? errors = null)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.ValidationError,
            Message = message,
            ValidationErrors = errors
        };
    }

    /// <summary>
    /// Creates a not found error response.
    /// </summary>
    public static ApiErrorResponse NotFound(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.NotFound,
            Message = message
        };
    }

    /// <summary>
    /// Creates an unauthorised error response.
    /// </summary>
    public static ApiErrorResponse Unauthorised(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.Unauthorised,
            Message = message
        };
    }

    /// <summary>
    /// Creates a forbidden error response.
    /// </summary>
    public static ApiErrorResponse Forbidden(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.Forbidden,
            Message = message
        };
    }

    /// <summary>
    /// Creates a conflict error response.
    /// </summary>
    public static ApiErrorResponse Conflict(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.Conflict,
            Message = message
        };
    }

    /// <summary>
    /// Creates a conflict error response for a request refused because synchronisation is paused. Paired with a 409; the
    /// caller can repeat the request with <c>runWhilePaused=true</c> or wait for synchronisation to be resumed.
    /// </summary>
    public static ApiErrorResponse SynchronisationPaused(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.SynchronisationPaused,
            Message = message
        };
    }

    /// <summary>
    /// Creates a conflict error response for a request to pause synchronisation when it is already paused. Paired with a 409.
    /// </summary>
    public static ApiErrorResponse SynchronisationAlreadyPaused(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.SynchronisationAlreadyPaused,
            Message = message
        };
    }

    /// <summary>
    /// Creates a conflict error response for a request to resume synchronisation when it is not paused. Paired with a 409.
    /// </summary>
    public static ApiErrorResponse SynchronisationNotPaused(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.SynchronisationNotPaused,
            Message = message
        };
    }

    /// <summary>
    /// Creates an internal server error response.
    /// </summary>
    public static ApiErrorResponse InternalError(string message, string? details = null)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.InternalError,
            Message = message,
            Details = details
        };
    }

    /// <summary>
    /// Creates a bad request error response.
    /// </summary>
    public static ApiErrorResponse BadRequest(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.BadRequest,
            Message = message
        };
    }

    /// <summary>
    /// Creates a bad-gateway error response, for a system JIM depends on failing rather than JIM or the request.
    /// Paired with a 502, so the caller can tell "your request was wrong" from "the thing behind JIM was".
    /// </summary>
    public static ApiErrorResponse BadGateway(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.BadGateway,
            Message = message
        };
    }

    /// <summary>
    /// Creates a too-many-requests (rate limited) error response.
    /// </summary>
    public static ApiErrorResponse TooManyRequests(string message)
    {
        return new ApiErrorResponse
        {
            Code = ApiErrorCodes.TooManyRequests,
            Message = message
        };
    }
}

/// <summary>
/// Standard API error codes.
/// </summary>
public static class ApiErrorCodes
{
    public const string ValidationError = "VALIDATION_ERROR";
    public const string NotFound = "NOT_FOUND";
    public const string Unauthorised = "UNAUTHORISED";
    public const string Forbidden = "FORBIDDEN";
    public const string Conflict = "CONFLICT";
    public const string InternalError = "INTERNAL_ERROR";
    public const string BadRequest = "BAD_REQUEST";
    public const string ServiceUnavailable = "SERVICE_UNAVAILABLE";
    /// <summary>
    /// Something JIM depends on failed, rather than JIM or the request: a Connected System that could not be
    /// reached, for example. Distinct from <see cref="BadRequest"/>, because the caller has nothing to fix and
    /// repeating the same request is the right next move.
    /// </summary>
    public const string BadGateway = "BAD_GATEWAY";
    public const string TooManyRequests = "TOO_MANY_REQUESTS";

    /// <summary>
    /// A Run Profile or Schedule was not started because synchronisation is paused and the request did not say to run while
    /// paused. Paired with a 409.
    /// </summary>
    public const string SynchronisationPaused = "SYNCHRONISATION_PAUSED";

    /// <summary>
    /// A request to pause synchronisation found it already paused; the message names who paused it and why. Paired with a 409.
    /// </summary>
    public const string SynchronisationAlreadyPaused = "SYNCHRONISATION_ALREADY_PAUSED";

    /// <summary>
    /// A request to resume synchronisation found it already on. Paired with a 409.
    /// </summary>
    public const string SynchronisationNotPaused = "SYNCHRONISATION_NOT_PAUSED";
}
