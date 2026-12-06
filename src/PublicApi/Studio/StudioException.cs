using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out: becomes a 4xx (or 5xx for provider failures) with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public int? RetryAfterSeconds { get; }

    public StudioException(int statusCode, string message, int? retryAfterSeconds = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfterSeconds = retryAfterSeconds;
    }
}
