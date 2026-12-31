using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public class PlanNotFoundException : BillingException
{
    public PlanNotFoundException(string planHandle)
        : base($"There is no subscription plan with the handle '{planHandle}'.")
    {
    }
}

public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"The plan '{planHandle}' requires a payment method, which can't be collected here yet.")
    {
    }
}

public class UnknownSubscriberException : BillingException
{
    public UnknownSubscriberException() : base("The signed-in user no longer exists.")
    {
    }
}

public class SubscriptionConflictException : BillingException
{
    public SubscriptionConflictException()
        : base("A subscription request for this plan is already being processed. Check your subscriptions before retrying.")
    {
    }
}

/// <summary>
/// The billing system understood the request and refused it. Nothing was created.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count == 0
            ? "The billing system rejected the request."
            : $"The billing system rejected the request: {string.Join("; ", errors)}")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The billing system could not be reached or did not answer usefully. For a write, the outcome is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Billing settings are missing or wrong. The message is for operators and is not shown to shoppers.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}
