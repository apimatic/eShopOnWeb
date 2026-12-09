using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the studio integration cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }

    public StudioException(int statusCode, string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>A write whose connection failed after Mindbody may have acted.</summary>
public class StudioUnknownOutcomeException : Exception
{
    public StudioUnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}
