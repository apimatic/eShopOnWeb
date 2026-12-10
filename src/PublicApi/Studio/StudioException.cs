using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. Carries the HTTP status and a reason; the exception middleware answers with them.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(503, reason, inner);
}

/// <summary>
/// A Mindbody write whose connection failed (or whose answer could not be read) after the provider may have acted.
/// The caller must settle the outcome by re-reading; it is neither success nor failure yet.
/// </summary>
public class MindbodyUnknownOutcomeException : Exception
{
    public MindbodyUnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}
