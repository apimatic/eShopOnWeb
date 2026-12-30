using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>How a failed call to the billing provider should be treated.</summary>
public enum BillingFailureKind
{
    /// <summary>The provider rejected the request (validation, conflict). The caller can act on it.</summary>
    Rejected,

    /// <summary>The provider says the resource does not exist.</summary>
    NotFound,

    /// <summary>Our own credentials or configuration were refused (401/403, missing credential).</summary>
    Misconfigured,

    /// <summary>The provider is throttling us (429).</summary>
    Throttled,

    /// <summary>
    /// No usable answer: transport failure, timeout or an unreadable success body. On a write the
    /// outcome is unknown — the provider may have acted.
    /// </summary>
    OutcomeUnknown,

    /// <summary>The provider failed (5xx) or answered with something we could not process.</summary>
    ProviderError,
}

/// <summary>
/// The single exception type the billing gateway raises for every SDK failure, so the rest of the
/// application handles one failure type. Messages are caller-safe; the SDK exception is kept as
/// <see cref="Exception.InnerException"/> for logs only.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(
        string operation,
        BillingFailureKind kind,
        string message,
        HttpStatusCode? statusCode = null,
        IReadOnlyList<string>? providerErrors = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Operation = operation;
        Kind = kind;
        StatusCode = statusCode;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    /// <summary>The Maxio operation that failed (e.g. <c>CreateSubscription</c>).</summary>
    public string Operation { get; }

    public BillingFailureKind Kind { get; }

    /// <summary>The provider's HTTP status, when the provider answered.</summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>The provider's own validation messages (e.g. a 422 error list), when it sent any.</summary>
    public IReadOnlyList<string> ProviderErrors { get; }
}

/// <summary>
/// A request this application refuses before (or instead of) calling the billing provider —
/// an unknown plan, a subscription the caller does not own, a subscription that has ended.
/// </summary>
public class SubscriptionRequestException : Exception
{
    public SubscriptionRequestException(HttpStatusCode statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
