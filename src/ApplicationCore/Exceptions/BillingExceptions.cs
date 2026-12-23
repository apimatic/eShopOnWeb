using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base class for failures while talking to the billing system.</summary>
public class BillingException : Exception
{
    public BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The store's billing settings are missing or were refused. An operator has to fix this.</summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>The billing system understood the request and refused it.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base($"The billing system rejected the request: {string.Join(" ", errors)}")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>The billing system could not be reached, or did not give a usable answer.</summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, bool outcomeUnknown = false, TimeSpan? retryAfter = null,
        Exception? innerException = null) : base(message, innerException)
    {
        OutcomeUnknown = outcomeUnknown;
        RetryAfter = retryAfter;
    }

    /// <summary>True when a write may have been applied; read it back before trying again.</summary>
    public bool OutcomeUnknown { get; }

    public TimeSpan? RetryAfter { get; }
}

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle) : base($"No subscription plan '{planHandle}' is available.")
    {
    }
}

public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which this store does not collect yet.")
    {
    }
}

public class SubscriptionConflictException : BillingException
{
    public SubscriptionConflictException()
        : base("Another request for this subscription is being processed. Check your subscriptions before retrying.")
    {
    }
}
