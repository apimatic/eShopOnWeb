using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What went wrong with a subscription-billing call, from the caller's point of view.</summary>
public enum SubscriptionBillingFailure
{
    /// <summary>The requested plan is not one this store offers. The caller can fix it.</summary>
    UnknownPlan,

    /// <summary>The billing provider refused the request (validation). The caller may be able to fix it.</summary>
    Rejected,

    /// <summary>The billing provider could not be reached, timed out, failed, or refused our own credentials.</summary>
    ProviderUnavailable,

    /// <summary>The billing provider is throttling this store. Retry later.</summary>
    Throttled,

    /// <summary>The plan catalog could not be read completely, so the request cannot be validated now.</summary>
    CatalogIncomplete,
}

/// <summary>
/// A subscription-billing failure with a caller-safe <see cref="Exception.Message"/>. Provider and SDK
/// details stay in <see cref="Exception.InnerException"/> for logs and never reach the wire.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(
        SubscriptionBillingFailure failure,
        string message,
        IReadOnlyList<string>? providerErrors = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public SubscriptionBillingFailure Failure { get; }

    /// <summary>Validation messages from the provider, safe to show the caller (only set for <see cref="SubscriptionBillingFailure.Rejected"/>).</summary>
    public IReadOnlyList<string> ProviderErrors { get; }
}
