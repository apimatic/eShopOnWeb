using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The application cannot carry out the request: answered as a 4xx with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    /// <summary>Mindbody's own error code, when the refusal came from Mindbody.</summary>
    public string? MindbodyCode { get; }

    public StudioException(int statusCode, string code, string message, string? mindbodyCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        MindbodyCode = mindbodyCode;
    }
}

/// <summary>A write whose connection failed after Mindbody may have acted. Settled by the caller, never reported as a failure.</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null)
        : base(424, "studio_outcome_unknown", message, null, inner) { }
}
