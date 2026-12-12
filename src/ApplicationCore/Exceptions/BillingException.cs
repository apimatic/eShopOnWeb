using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What kind of billing failure occurred — decides the status the caller sees.</summary>
public enum BillingErrorKind
{
    /// <summary>The caller's request is invalid (e.g. a plan the shop does not offer).</summary>
    InvalidRequest,

    /// <summary>The billing provider refused the request on business grounds (validation).</summary>
    Rejected,

    /// <summary>The billing provider is unreachable, misconfigured, or answered unusably.</summary>
    Unavailable,

    /// <summary>The billing provider is throttling this shop; try again shortly.</summary>
    RateLimited,

    /// <summary>The billing provider did not answer in time. A retry of the same request is safe.</summary>
    Timeout,
}

/// <summary>
/// A billing failure carrying only a caller-safe message. Provider/SDK details stay in
/// <see cref="Exception.InnerException"/> for logs.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, Exception? innerException = null,
        IReadOnlyList<string>? providerErrors = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public BillingErrorKind Kind { get; }

    /// <summary>Validation messages the provider returned, safe to show the caller.</summary>
    public IReadOnlyList<string> ProviderErrors { get; }
}
