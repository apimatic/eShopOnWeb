using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for billing failures. Messages are safe to show to API callers; diagnostic detail
/// belongs in the inner exception and in logs.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The requested plan is not offered.</summary>
public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found.")
    {
    }
}

/// <summary>The plan can only be subscribed to with a payment method, which this application does not capture.</summary>
public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Subscription plan '{planHandle}' requires a payment method and cannot be subscribed to here.")
    {
    }
}

/// <summary>The billing system understood the request and refused it.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(Exception? innerException = null)
        : base("The billing system rejected the request.", innerException)
    {
    }
}

/// <summary>
/// The billing system could not be reached or did not give a usable answer. For writes the outcome is
/// unknown, but repeating the request is safe.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(Exception? innerException = null, TimeSpan? retryAfter = null)
        : base("The billing system is temporarily unavailable. Please try again later.", innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>Billing is missing settings, or its credentials or catalog settings are wrong. Retrying will not help.</summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(Exception? innerException = null)
        : base("Subscription billing is not available because it is not configured correctly.", innerException)
    {
    }
}
