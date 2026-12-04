using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A request the app cannot carry out. Becomes the 4xx/5xx status and reason the endpoint answers with.
/// </summary>
public class MaxioException : Exception
{
    public int StatusCode { get; }

    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// The connection failed (or timed out) before a usable answer: a write may or may not have landed.
/// </summary>
public class MaxioUnknownOutcomeException : MaxioException
{
    public MaxioUnknownOutcomeException(int statusCode, string message, Exception? inner = null) : base(statusCode, message, inner)
    {
    }
}
