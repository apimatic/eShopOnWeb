using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; becomes a 4xx/5xx with a reason.</summary>
public class StudioException : Exception
{
    public StudioException(HttpStatusCode status, string message, Exception? inner = null, bool outcomeUnknown = false)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public HttpStatusCode Status { get; }

    /// <summary>True when a write may have reached Mindbody although no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }
}
