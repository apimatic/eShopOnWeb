using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. <see cref="StatusCode"/> is what the endpoint answers with
/// (4xx when the caller can act on it) and <see cref="Exception.Message"/> is the reason shown to the caller.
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
    public static StudioException Unavailable(string message, Exception? inner = null) => new(503, message, inner);
}

/// <summary>A write whose connection failed after Mindbody may already have acted.</summary>
public class OutcomeUnknownException : StudioException
{
    public OutcomeUnknownException(Exception? inner = null)
        : base(503, "The studio did not confirm the request in time. Please try again in a moment; it will not be applied twice.", inner)
    {
    }
}
