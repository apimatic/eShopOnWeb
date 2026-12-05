using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request: answered as a 4xx with the reason.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }

    public int Status { get; }
}

/// <summary>A 4xx refusal from Mindbody, kept so the caller can try a remedy before giving up.</summary>
public sealed class ProviderRefusalException : StudioException
{
    public ProviderRefusalException(int status, int providerStatus, string? code, string reason, Exception inner)
        : base(status, reason, inner)
    {
        ProviderStatus = providerStatus;
        Code = code;
    }

    public int ProviderStatus { get; }
    public string? Code { get; }
}

/// <summary>A write whose connection failed (or whose answer was unreadable): it may have landed.</summary>
public sealed class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("The studio did not confirm the request.", inner) { }
}
