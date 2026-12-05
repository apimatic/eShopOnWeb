using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An error the studio endpoints answer with a status and a reason.</summary>
public class StudioException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public StudioException(HttpStatusCode statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string message) => new(HttpStatusCode.BadRequest, message);
    public static StudioException NotFound(string message) => new(HttpStatusCode.NotFound, message);
    public static StudioException Conflict(string message) => new(HttpStatusCode.Conflict, message);
    public static StudioException Unprocessable(string message) => new((HttpStatusCode)422, message);
}

/// <summary>A write to the studio whose connection failed or whose answer was unreadable: it may have happened.</summary>
public sealed class StudioOutcomeUnknownException : Exception
{
    public StudioOutcomeUnknownException(string message, Exception inner) : base(message, inner) { }
}
