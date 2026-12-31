using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider cannot serve the request right now. Messages are safe to show to the caller.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// A create request may have been applied, either by this attempt or by a concurrent one using the same reference.
/// Look the resource up by its reference before concluding anything.
/// </summary>
public class BillingWriteUnconfirmedException : BillingUnavailableException
{
    public BillingWriteUnconfirmedException(Exception? innerException = null)
        : base("The billing request could not be confirmed. It is safe to try again.", innerException)
    {
    }
}

/// <summary>
/// The billing provider understood the request and refused it.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    /// <summary>The provider's own reasons, for diagnostics. They can concern the merchant's account, so don't show them to shoppers.</summary>
    public IReadOnlyList<string> Reasons { get; }

    public BillingRequestRejectedException(IReadOnlyList<string> reasons)
        : base("The billing provider rejected the request.")
    {
        Reasons = reasons;
    }
}

public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscription plan found with handle '{planHandle}'")
    {
    }
}

public class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Subscription plan '{planHandle}' requires a payment method, which cannot be provided here")
    {
    }
}
