using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. The status is the HTTP status the caller gets and the message is the reason.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
}

/// <summary>A write was sent and the connection failed, or its answer was unreadable: the studio may have acted.</summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(Exception inner)
        : base(503, "The studio did not confirm the request in time; please try again.", inner)
    {
    }
}
