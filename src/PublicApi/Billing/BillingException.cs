using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the API answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A failure of a call to Maxio, already translated for the caller.</summary>
public sealed class MaxioFailure : BillingException
{
    /// <summary>The HTTP status Maxio answered with, or null when nothing usable answered.</summary>
    public int? ProviderStatus { get; }

    /// <summary>True when no usable response arrived (the write may still have landed).</summary>
    public bool Transport { get; }

    /// <summary>True when the body of a 2xx could not be read (the write may still have landed).</summary>
    public bool UnreadableSuccess { get; }

    public bool OutcomeUnknown => Transport || UnreadableSuccess;

    public MaxioFailure(int statusCode, string message, int? providerStatus, bool transport, bool unreadableSuccess, Exception inner)
        : base(statusCode, message, inner)
    {
        ProviderStatus = providerStatus;
        Transport = transport;
        UnreadableSuccess = unreadableSuccess;
    }
}
