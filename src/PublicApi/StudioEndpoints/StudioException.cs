using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A request the studio integration cannot carry out. Mapped by ExceptionMiddleware to its status code,
/// with the message as the reason.
/// </summary>
public class StudioException : Exception
{
    public StudioException(HttpStatusCode statusCode, string message, Exception? inner = null, bool outcomeUnknown = false)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public HttpStatusCode StatusCode { get; }

    /// <summary>True when a write may have reached the studio but its result could not be read.</summary>
    public bool OutcomeUnknown { get; }

    public static StudioException BadRequest(string message) => new(HttpStatusCode.BadRequest, message);
    public static StudioException NotFound(string message) => new(HttpStatusCode.NotFound, message);
    public static StudioException Conflict(string message) => new(HttpStatusCode.Conflict, message);
}
