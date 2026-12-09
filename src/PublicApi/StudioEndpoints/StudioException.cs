using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a request: carries the HTTP status and the reason for the caller.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public int? RetryAfterSeconds { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null, int? retryAfterSeconds = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        RetryAfterSeconds = retryAfterSeconds;
    }
}
