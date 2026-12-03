using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out a request: answered as an HTTP status with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    /// <summary>The write may have been applied by Mindbody (connection failed or timed out after sending).</summary>
    public bool OutcomeUnknown { get; }

    /// <summary>Mindbody's own error code, when it gave one.</summary>
    public string? MindbodyCode { get; }

    public StudioException(int statusCode, string message, bool outcomeUnknown = false, string? mindbodyCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
        MindbodyCode = mindbodyCode;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
    public static StudioException Unprocessable(string message) => new(422, message);
}
