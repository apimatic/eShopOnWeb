using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for failures of a billing operation. Messages are safe to show to the shopper;
/// diagnostic detail belongs in the logs.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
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

/// <summary>
/// The plan can only be sold to customers with a payment method, which this application does not collect.
/// </summary>
public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Subscription plan '{planHandle}' requires a payment method, which cannot be provided here.")
    {
    }
}

/// <summary>
/// The billing system understood the request and refused it. Repeating it will not help.
/// </summary>
public class BillingRequestRejectedException : BillingException
{
    public IReadOnlyList<string> Errors { get; }

    public BillingRequestRejectedException(IReadOnlyList<string> errors)
        : base("The billing system declined the request.")
    {
        Errors = errors;
    }
}

/// <summary>
/// The reference supplied for a new record is already used by another one, or by one being created right now.
/// </summary>
public class BillingReferenceConflictException : BillingRequestRejectedException
{
    public BillingReferenceConflictException(IReadOnlyList<string> errors) : base(errors)
    {
    }
}

/// <summary>
/// The billing system could not be reached, is not configured correctly, or failed to process the request.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("The billing system is currently unavailable. Please try again later.", innerException)
    {
    }
}

/// <summary>
/// A create request was sent but no conclusive answer came back, so the record may or may not exist.
/// </summary>
public class BillingOutcomeUnknownException : BillingUnavailableException
{
    public BillingOutcomeUnknownException(Exception? innerException = null) : base(innerException)
    {
    }
}
