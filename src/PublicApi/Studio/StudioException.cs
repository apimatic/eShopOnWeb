using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out: becomes a 4xx/5xx answer with a reason.</summary>
public class StudioException : Exception
{
    public HttpStatusCode Status { get; }

    public StudioException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public static StudioException BadRequest(string message) => new(HttpStatusCode.BadRequest, message);
    public static StudioException NotFound(string message) => new(HttpStatusCode.NotFound, message);
    public static StudioException Conflict(string message) => new(HttpStatusCode.Conflict, message);
}

/// <summary>A Mindbody write failed after Mindbody may have acted; the caller must settle the outcome.</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception inner)
        : base(HttpStatusCode.ServiceUnavailable, message, inner) { }
}
