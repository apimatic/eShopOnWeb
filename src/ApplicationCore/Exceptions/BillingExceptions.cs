using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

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
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

public enum BillingFailure
{
    /// <summary>The integration is missing or has invalid settings.</summary>
    Configuration,
    /// <summary>The billing system failed or could not be reached.</summary>
    Upstream,
    /// <summary>No answer in time. A write may or may not have been applied.</summary>
    Timeout,
    /// <summary>The billing system asked us to slow down.</summary>
    RateLimited
}

/// <summary>
/// The billing system could not be used. Messages are safe to show to API callers.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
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
        : base($"Plan '{planHandle}' requires a payment method, which cannot be collected through this API.")
    {
    }
}
