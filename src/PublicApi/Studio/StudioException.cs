using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out: becomes an HTTP status with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public bool RetryLater { get; }

    public StudioException(int statusCode, string message, bool retryLater = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryLater = retryLater;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
}
