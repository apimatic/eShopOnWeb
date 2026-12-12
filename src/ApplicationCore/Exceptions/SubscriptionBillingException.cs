using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What kind of failure a <see cref="SubscriptionBillingException"/> reports.</summary>
public enum SubscriptionBillingFailure
{
    /// <summary>The caller asked for a plan that is not on offer.</summary>
    UnknownPlan,

    /// <summary>The billing provider refused the request; <see cref="SubscriptionBillingException.Details"/> says why.</summary>
    Rejected,

    /// <summary>The plan list could not be read completely, so a plan cannot be confirmed as on offer.</summary>
    CatalogIncomplete,

    /// <summary>The billing provider could not be reached, timed out, was busy, or refused our credentials.</summary>
    ProviderUnavailable,

    /// <summary>The billing provider answered with something that could not be processed.</summary>
    Unexpected,
}

/// <summary>
/// A subscription-billing failure, already translated from the billing provider's SDK. The message is safe to show
/// to a caller: it never carries a provider exception message, URL or credential.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(SubscriptionBillingFailure failure, string message,
        IReadOnlyList<string>? details = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Details = details ?? Array.Empty<string>();
    }

    public SubscriptionBillingFailure Failure { get; }

    /// <summary>The provider's own explanation, when it gave one (for example validation messages).</summary>
    public IReadOnlyList<string> Details { get; }
}
