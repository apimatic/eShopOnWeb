using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out (4xx with a reason) or a studio outage (5xx). Message is caller-safe.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    /// <summary>Mindbody's own error code when this came from a Mindbody refusal.</summary>
    public string? ProviderCode { get; }
    public bool IsProviderRefusal { get; }
    /// <summary>True when a Mindbody write was sent and may have been applied: the claim must be kept until it is settled.</summary>
    public bool WriteMayHaveLanded { get; }

    public StudioException(int statusCode, string message, string? providerCode = null, bool providerRefusal = false, Exception? inner = null,
        bool writeMayHaveLanded = false)
        : base(message, inner)
    {
        WriteMayHaveLanded = writeMayHaveLanded;
        StatusCode = statusCode;
        ProviderCode = providerCode;
        IsProviderRefusal = providerRefusal;
    }
}

/// <summary>A Mindbody write whose connection failed: it may or may not have been applied.</summary>
public class StudioOutcomeUnknownException : Exception
{
    public StudioOutcomeUnknownException(Exception inner) : base("Mindbody write outcome unknown", inner) { }
}
