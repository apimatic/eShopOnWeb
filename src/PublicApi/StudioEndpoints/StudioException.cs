using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the studio feature cannot carry out; carries the status and reason for the caller.</summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string code, string reason, int? retryAfterSeconds = null, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public int? RetryAfterSeconds { get; }
}

/// <summary>A write whose connection failed after Mindbody may have acted.</summary>
public class MindbodyUnknownOutcomeException : Exception
{
    public MindbodyUnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}
