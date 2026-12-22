using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Error body returned by the subscription billing endpoints. Mirrors the Maxio API's own
/// error model ({"errors": [...]}) so callers see a consistent shape whether a failure
/// originated in eShopOnWeb or upstream.
/// </summary>
public class ErrorResponse
{
    public ErrorResponse(IReadOnlyList<string> errors)
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Maps Maxio billing failures onto HTTP results.
/// </summary>
public static class MaxioBillingErrorResults
{
    /// <summary>
    /// Configuration problems are server-side faults: 500.
    /// </summary>
    public static IResult FromConfiguration(MaxioConfigurationException exception)
        => Results.Json(new ErrorResponse(new[] { exception.Message }), statusCode: StatusCodes.Status500InternalServerError);

    /// <summary>
    /// Upstream Maxio failures are mapped onto:
    /// 422 (Maxio rejected the enrollment data), 404 (plan not found),
    /// 504 (Maxio timed out) or 502 (any other upstream failure, including transport errors).
    /// </summary>
    public static IResult FromBilling(MaxioBillingException exception)
    {
        var statusCode = exception switch
        {
            _ when exception.IsTimeout => StatusCodes.Status504GatewayTimeout,
            { StatusCode: StatusCodes.Status422UnprocessableEntity } => StatusCodes.Status422UnprocessableEntity,
            { StatusCode: StatusCodes.Status404NotFound } => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status502BadGateway
        };

        var errors = exception.Errors.Count > 0
            ? exception.Errors
            : new List<string> { exception.Message };

        return Results.Json(new ErrorResponse(errors), statusCode: statusCode);
    }
}