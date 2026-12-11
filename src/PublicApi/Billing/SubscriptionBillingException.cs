using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>What kind of failure a billing call hit — decides the HTTP status the caller sees.</summary>
public enum SubscriptionBillingErrorKind
{
    /// <summary>The caller's request is invalid (e.g. a plan that is not offered). → 400</summary>
    InvalidRequest,
    /// <summary>The billing provider rejected the caller's request on its merits (validation). → 422</summary>
    Rejected,
    /// <summary>The caller is not known to the store. → 403</summary>
    UnknownShopper,
    /// <summary>The plan catalog could not be read completely, so a plan could not be confirmed. → 503</summary>
    CatalogIncomplete,
    /// <summary>The provider is unreachable, misconfigured for us (auth, family), or answered unreadably. → 502</summary>
    ProviderUnavailable,
    /// <summary>The provider is throttling our account. → 503</summary>
    ProviderBusy,
    /// <summary>The call did not finish within its budget. → 504</summary>
    Timeout,
    /// <summary>A write may have landed but could not be confirmed. Retrying is safe (it converges). → 504</summary>
    OutcomeUnknown,
}

/// <summary>
/// The one failure type the billing integration surfaces. Its message is always caller-safe: it never carries an SDK
/// type name, URL, credential or request body.
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(SubscriptionBillingErrorKind kind, string message,
        HttpStatusCode? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
    }

    public SubscriptionBillingErrorKind Kind { get; }

    /// <summary>The provider's HTTP status, when it answered at all.</summary>
    public HttpStatusCode? ProviderStatusCode { get; }

    public int HttpStatusCode => Kind switch
    {
        SubscriptionBillingErrorKind.InvalidRequest => 400,
        SubscriptionBillingErrorKind.UnknownShopper => 403,
        SubscriptionBillingErrorKind.Rejected => 422,
        SubscriptionBillingErrorKind.CatalogIncomplete => 503,
        SubscriptionBillingErrorKind.ProviderBusy => 503,
        SubscriptionBillingErrorKind.Timeout => 504,
        SubscriptionBillingErrorKind.OutcomeUnknown => 504,
        _ => 502,
    };
}
