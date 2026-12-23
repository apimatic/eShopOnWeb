using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailureKind
{
    /// <summary>The provider refused the request as invalid. The caller can act on it.</summary>
    Rejected,
    /// <summary>The provider is down, unreachable, throttling us or answered with a server error.</summary>
    Unavailable,
    /// <summary>The provider did not answer within the time allowed.</summary>
    Timeout,
    /// <summary>Our own configuration is wrong: credentials refused, or the configured catalog does not exist.</summary>
    Misconfigured,
    /// <summary>The provider answered with something this application could not read or did not expect.</summary>
    InvalidResponse
}

/// <summary>
/// The one failure type the billing-provider integration raises. <see cref="Exception.Message"/> is always
/// safe to show to an API caller: it never carries provider SDK text, URLs or credentials.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(BillingFailureKind kind, string message, int? providerStatusCode = null,
        IReadOnlyList<string>? providerErrors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The HTTP status the provider answered with, when it answered at all.</summary>
    public int? ProviderStatusCode { get; }

    /// <summary>The provider's own validation messages for a <see cref="BillingFailureKind.Rejected"/> request.</summary>
    public IReadOnlyList<string> ProviderErrors { get; }

    /// <summary>
    /// True when the provider answered with a client-error status: it definitely did not carry out the
    /// request. False for everything else (no answer, a timeout, a server error, an unreadable success
    /// body) - after a write, those leave the outcome unknown.
    /// </summary>
    public bool ProviderDidNotAct => ProviderStatusCode is >= 400 and < 500 and not 408;
}
