using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. Becomes a 4xx/5xx answer with a reason.
/// </summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    /// <summary>
    /// True when a write may have reached Mindbody although no usable answer came back
    /// (timeout, dropped connection, unreadable 2xx body).
    /// </summary>
    public bool OutcomeUnknown { get; init; }

    /// <summary>True when Mindbody itself refused the call with a 4xx the shopper can act on.</summary>
    public bool ProviderRefused { get; init; }

    /// <summary>True when our staff credentials were refused (401/403 from Mindbody).</summary>
    public bool ProviderAuthFailure { get; init; }
}
