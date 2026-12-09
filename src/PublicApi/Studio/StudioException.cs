using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. Carries the HTTP status and a caller-safe reason.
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
    public static StudioException Unprocessable(string message) => new(422, message);
}

/// <summary>
/// A write whose connection failed after Mindbody may have acted. Callers settle it by re-reading.
/// </summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception inner) : base(504, message, inner)
    {
    }
}
