using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for subscription billing failures.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found.")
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
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRequestRejectedException : BillingException
{
    public IReadOnlyList<string> Errors { get; }

    public BillingRequestRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0
            ? $"The billing system rejected the request: {string.Join(" ", errors)}"
            : "The billing system rejected the request.")
    {
        Errors = errors;
    }
}

/// <summary>
/// The billing system could not be reached or answered abnormally. For a write, the outcome is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Billing settings are missing or wrong. The message is for operators, not for API callers.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message)
        : base(message)
    {
    }
}
