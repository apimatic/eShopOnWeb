using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for subscription billing failures.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public class PlanNotFoundException : BillingException
{
    public PlanNotFoundException(string planHandle) : base($"No subscription plan with handle '{planHandle}' exists.")
    {
    }
}

public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which cannot be collected here.")
    {
    }
}

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base($"The billing system rejected the request: {string.Join("; ", errors)}")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The billing system already holds a record with the reference that was sent.
/// </summary>
public class DuplicateBillingReferenceException : BillingRejectedException
{
    public DuplicateBillingReferenceException(IReadOnlyList<string> errors) : base(errors)
    {
    }
}

public class SubscriptionPendingException : BillingException
{
    public SubscriptionPendingException()
        : base("This subscription is already being processed. Check your subscriptions before trying again.")
    {
    }
}

/// <summary>
/// The billing system could not be reached or did not give a usable answer.
/// For a write, the outcome is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null, TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>
/// Billing settings are missing or wrong. The message is for operators, not shoppers.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}
