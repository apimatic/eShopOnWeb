using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>How a billing-provider failure should be presented to this API's caller.</summary>
public enum BillingFailureKind
{
    /// <summary>The provider refused the request for a reason the caller can act on (validation, 4xx). → 422</summary>
    Rejected,

    /// <summary>
    /// The provider could not serve us: our credentials/quota (401/403/429), its own 5xx, an unreadable response,
    /// or a connection failure on a read. Not the caller's fault. → 502 / 503
    /// </summary>
    Unavailable,

    /// <summary>The call did not finish inside this API's time budget. → 504</summary>
    Timeout,

    /// <summary>A write was sent but whether the provider applied it could not be established. Settled by reconciliation.</summary>
    OutcomeUnknown,
}

/// <summary>
/// The single exception type the billing integration surfaces. <see cref="Exception.Message"/> is always caller-safe:
/// no SDK type names, URLs, credentials or personal data.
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

    /// <summary>The HTTP status Maxio answered with, when it answered.</summary>
    public int? ProviderStatusCode { get; }

    /// <summary>Maxio's own validation messages (e.g. from a 422), safe to show the caller.</summary>
    public IReadOnlyList<string> ProviderErrors { get; }
}

/// <summary>The requested plan handle is not one the configured product family offers. → 400</summary>
public class UnknownPlanException : Exception
{
    public UnknownPlanException(string message) : base(message) { }
}

/// <summary>Another request for the same user (and plan) is talking to Maxio right now. → 409</summary>
public class BillingOperationInProgressException : Exception
{
    public BillingOperationInProgressException(string message) : base(message) { }
}

/// <summary>The token's user does not exist in the identity store. → 401</summary>
public class BillingUserNotFoundException : Exception
{
    public BillingUserNotFoundException() : base("The authenticated user could not be found.") { }
}
