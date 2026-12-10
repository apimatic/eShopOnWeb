using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An outcome the studio feature cannot carry out; the middleware turns it into a status + reason.</summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    /// <summary>True when a write may have been carried out by the provider (transport failure, timeout, refusal).</summary>
    public bool OutcomeUnknown { get; }
}
