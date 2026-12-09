using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; carries the HTTP status and a reason for the caller.</summary>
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

/// <summary>
/// A write whose connection failed (or whose answer could not be read) after Mindbody may have acted.
/// Callers settle it by re-reading Mindbody before they answer.
/// </summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null)
        : base(503, message, "UnknownOutcome", inner) { }
}
