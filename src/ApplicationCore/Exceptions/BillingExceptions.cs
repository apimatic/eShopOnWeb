using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for billing failures. Messages are safe to show to API callers.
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
        : base($"No subscription plan with handle '{planHandle}' is available.")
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

/// <summary>The billing system understood the request and refused it.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count == 0
            ? "The billing provider rejected the request."
            : "The billing provider rejected the request: " + string.Join(" ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>A billing record with the requested reference already exists.</summary>
public class DuplicateBillingReferenceException : BillingException
{
    public DuplicateBillingReferenceException(string reference)
        : base("A billing record for this request already exists.")
    {
        Reference = reference;
    }

    public string Reference { get; }
}

public class BillingConflictException : BillingException
{
    public BillingConflictException()
        : base("This subscription is already being processed. Please check your subscriptions and try again.")
    {
    }
}

/// <summary>
/// The billing system could not be reached or did not give a usable answer. For writes the outcome
/// may be unknown; repeating the request is safe.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message = "The billing service is temporarily unavailable. Please try again.",
        Exception? innerException = null, TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException()
        : base("Subscription billing is not configured.")
    {
    }
}
