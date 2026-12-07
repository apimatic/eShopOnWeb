using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. Becomes a 4xx (or 502/504 for a provider problem) with a reason.
/// </summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string reason, Exception? inner = null, bool unknownOutcome = false)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        UnknownOutcome = unknownOutcome;
    }

    public int StatusCode { get; }

    /// <summary>True when a write may have reached Mindbody although no usable answer came back.</summary>
    public bool UnknownOutcome { get; }
}
