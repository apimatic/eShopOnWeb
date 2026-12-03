using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; the endpoint answers with <see cref="Status"/> and the reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string? Code { get; }
    /// <summary>True when a write may or may not have reached Mindbody (timeout, dropped connection, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public StudioException(int status, string message, string? code = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }
}
