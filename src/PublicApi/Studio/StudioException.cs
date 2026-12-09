using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the studio feature could not carry out. Becomes an HTTP answer with the reason.</summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string message, Exception? inner = null, bool outcomeUnknown = false)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    /// <summary>True when a write may or may not have reached Mindbody (timeout, dropped connection, 5xx, unreadable answer).</summary>
    public bool OutcomeUnknown { get; }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
    public static StudioException Unprocessable(string message) => new(422, message);
}
