using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the studio feature cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write whose connection failed after Mindbody may have acted. Callers settle it by re-reading.</summary>
public class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(string message, Exception? inner = null) : base(503, message, inner) { }
}
