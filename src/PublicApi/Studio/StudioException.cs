using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// A request the studio integration could not carry out. StatusCode is the HTTP status the endpoint answers
/// with and Message the reason given to the caller (never SDK text).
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

/// <summary>A write whose connection failed or whose answer was unreadable: the studio may have acted.</summary>
public class OutcomeUnknownException : Exception
{
    public OutcomeUnknownException(string message, Exception? inner) : base(message, inner) { }
}
