using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the studio integration cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    /// <summary>True when a write may have reached Mindbody even though no answer was read.</summary>
    public bool OutcomeUnknown { get; }

    public StudioException(int status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }
}
