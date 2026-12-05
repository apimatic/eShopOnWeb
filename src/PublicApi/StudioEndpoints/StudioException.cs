using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the app cannot carry out; carries the HTTP status and a reason for the caller.</summary>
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
    public static StudioException Unprocessable(string message) => new((HttpStatusCode)422, message);
}

/// <summary>A write whose connection failed after Mindbody may have acted.</summary>
public class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(HttpStatusCode status, string message, Exception inner) : base(status, message, inner) { }
}
