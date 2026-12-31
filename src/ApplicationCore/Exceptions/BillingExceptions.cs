using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for failures talking to the billing system.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// Billing is missing settings, or the billing system rejects the ones it was given.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// The billing system could not be reached or could not serve the request right now.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count == 0
            ? "The billing system rejected the request."
            : $"The billing system rejected the request: {string.Join(" ", errors)}")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// A customer or subscription with the same reference already exists.
/// </summary>
public class DuplicateBillingReferenceException : BillingRejectedException
{
    public DuplicateBillingReferenceException(IReadOnlyList<string> errors) : base(errors)
    {
    }
}

/// <summary>
/// The plan insists on a stored card or bank account, which this application does not collect.
/// </summary>
public class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which cannot be provided here yet.")
    {
    }
}

public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscription plan with handle '{planHandle}' exists.")
    {
    }
}
