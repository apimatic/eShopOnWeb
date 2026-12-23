using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for failures of the subscription billing capability. Messages are safe to show to API callers.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyCollection<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
    }
}

/// <summary>
/// The billing system could not be reached or failed, so the outcome of a write is unknown. Safe to retry.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("The billing system is temporarily unavailable. Please try again shortly.", innerException)
    {
    }
}

/// <summary>
/// The integration is missing settings, or the billing system does not accept them. Needs an operator.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(Exception? innerException = null)
        : base("Subscription billing is not available because it is not configured correctly.", innerException)
    {
    }
}

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscription plan found with handle '{planHandle}'.")
    {
    }
}

public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which cannot be captured here.")
    {
    }
}

/// <summary>
/// The caller holds a valid token for a user that does not (or no longer) exist.
/// </summary>
public class SubscriberNotFoundException : BillingException
{
    public SubscriberNotFoundException() : base("The authenticated user no longer exists.")
    {
    }
}
