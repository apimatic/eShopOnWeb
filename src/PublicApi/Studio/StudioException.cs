using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out a request: <see cref="Status"/> (4xx/5xx) and a reason for the caller.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string reason, Exception? inner = null, bool outcomeUnknown = false)
        : base(reason, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }

    /// <summary>True when a write may have been carried out by Mindbody although no usable answer arrived.</summary>
    public bool OutcomeUnknown { get; }

    public int? RetryAfterSeconds { get; init; }
}
