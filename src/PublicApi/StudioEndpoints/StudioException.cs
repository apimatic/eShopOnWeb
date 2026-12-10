using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a request. Becomes an HTTP answer with <see cref="Status"/> and the message as the reason.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string reason, bool outcomeUnknown = false, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }

    /// <summary>True when a write may have reached Mindbody although no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }
}
