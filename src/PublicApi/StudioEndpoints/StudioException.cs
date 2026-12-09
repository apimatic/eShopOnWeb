using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the studio feature cannot carry out. Rendered by the ExceptionMiddleware as the status plus a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may or may not have reached Mindbody (timeout / connection failure).</summary>
    public bool OutcomeUnknown { get; init; }

    /// <summary>Mindbody's own error code, when it gave one.</summary>
    public string? ProviderCode { get; init; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string message) => new((int)HttpStatusCode.BadRequest, message);
    public static StudioException NotFound(string message) => new((int)HttpStatusCode.NotFound, message);
    public static StudioException Conflict(string message) => new((int)HttpStatusCode.Conflict, message);
    public static StudioException Unprocessable(string message) => new((int)HttpStatusCode.UnprocessableEntity, message);
    public static StudioException Unavailable(string message, Exception? inner = null) => new((int)HttpStatusCode.ServiceUnavailable, message, inner);
}
